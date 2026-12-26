using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Grpc.Core;
using Microsoft.AspNetCore.DataProtection;

namespace Chalk.FlightSql;

/// <summary>What a sealed ticket or handle stands for.</summary>
internal enum SealedKind : byte
{
    /// <summary>A ticket for a statement's result: <c>CommandStatementQuery</c>.</summary>
    Statement = 1,

    /// <summary>A prepared statement's handle.</summary>
    Prepared = 2,

    /// <summary>A ticket for a prepared statement's result, with the parameters bound when it was asked for.</summary>
    PreparedResult = 3,

    /// <summary>A ticket for a metadata call's result: the command itself.</summary>
    Metadata = 4,
}

/// <summary>What a ticket or handle carries, sealed so that a client can neither read nor alter it.</summary>
internal sealed class SealedItem
{
    public required SealedKind Kind { get; init; }

    /// <summary>A random identifier: a prepared statement's key in the server's table.</summary>
    public required string Id { get; init; }

    public required string Subject { get; init; }

    public required string Connection { get; init; }

    public required DateTimeOffset Expires { get; init; }

    /// <summary>The statement's text, or empty for a metadata ticket.</summary>
    public string Sql { get; init; } = string.Empty;

    /// <summary>A metadata ticket's command, packed as Flight SQL packs it; empty otherwise.</summary>
    public byte[] Command { get; init; } = [];

    /// <summary>For a prepared statement's result, the binding it was asked for with; 0 for none.</summary>
    public long Binding { get; init; }

    /// <summary>Whether the statement takes parameters, so that a result asked for without them is refused.</summary>
    public bool TakesParameters { get; init; }
}

/// <summary>
/// Seals and opens the tickets and handles the endpoint hands out (design 92 §3.1).
/// </summary>
/// <remarks>
/// <para>
/// Each is self-describing: it carries the statement's text, the subject and connection it was issued to,
/// and an expiry, protected with ASP.NET Core Data Protection. The server's table of prepared statements is
/// a cache over that, so after a restart, or on another instance sharing the key ring, a statement is
/// prepared again from its handle. Bound parameter values are never sealed: they are held in that table
/// only.
/// </para>
/// <para>
/// A ticket or handle opens only for the subject and the connection it was issued to, and only before it
/// expires. It is written as base64url text, since some clients carry a handle as a string.
/// </para>
/// </remarks>
internal sealed class Handles(IDataProtectionProvider protection, TimeProvider clock)
{
    private const byte Version = 1;

    private readonly IDataProtector _protector = protection.CreateProtector("Chalk.FlightSql", "statements", "first format");

    /// <summary>A new random identifier, for a prepared statement or a connection.</summary>
    public static string NewId() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));

    public byte[] Seal(SealedItem item)
    {
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Version);
            writer.Write((byte)item.Kind);
            writer.Write(item.Id);
            writer.Write(item.Subject);
            writer.Write(item.Connection);
            writer.Write(item.Expires.ToUnixTimeMilliseconds());
            writer.Write(item.Sql);
            writer.Write(item.Command.Length);
            writer.Write(item.Command);
            writer.Write(item.Binding);
            writer.Write(item.TakesParameters);
        }

        var sealedBytes = _protector.Protect(buffer.ToArray());
        return Encoding.ASCII.GetBytes(Base64Url.EncodeToString(sealedBytes));
    }

    /// <summary>
    /// The item sealed in <paramref name="sealedText"/>, when it was issued to <paramref name="caller"/>, is
    /// of one of the <paramref name="kinds"/> and has not expired (unless <paramref name="allowExpired"/>, for
    /// closing what has); refused otherwise, with a status that says which, and never with what it held.
    /// </summary>
    public SealedItem Open(ReadOnlySpan<byte> sealedText, Caller caller, string what, bool allowExpired, params SealedKind[] kinds)
    {
        SealedItem item;
        try
        {
            var protectedBytes = Base64Url.DecodeFromChars(Encoding.ASCII.GetString(sealedText));
            using var reader = new BinaryReader(new MemoryStream(_protector.Unprotect(protectedBytes)), Encoding.UTF8);
            if (reader.ReadByte() != Version)
            {
                throw new FormatException("an unknown version");
            }

            item = new SealedItem
            {
                Kind = (SealedKind)reader.ReadByte(),
                Id = reader.ReadString(),
                Subject = reader.ReadString(),
                Connection = reader.ReadString(),
                Expires = DateTimeOffset.FromUnixTimeMilliseconds(reader.ReadInt64()),
                Sql = reader.ReadString(),
                Command = reader.ReadBytes(reader.ReadInt32()),
                Binding = reader.ReadInt64(),
                TakesParameters = reader.ReadBoolean(),
            };
        }
        catch (Exception e) when (e is CryptographicException or FormatException or EndOfStreamException or ArgumentException or IOException)
        {
            throw Errors.Refuse(
                StatusCode.InvalidArgument,
                $"The {what} was not issued by this server, or was altered, or the server's key ring has changed since.");
        }

        if (Array.IndexOf(kinds, item.Kind) < 0)
        {
            throw Errors.Refuse(StatusCode.InvalidArgument, $"This is not a {what}.");
        }

        if (!string.Equals(item.Subject, caller.Subject, StringComparison.Ordinal)
            || !string.Equals(item.Connection, caller.Connection, StringComparison.Ordinal))
        {
            throw Errors.Refuse(StatusCode.PermissionDenied, $"The {what} was issued to another connection.");
        }

        if (!allowExpired && item.Expires <= clock.GetUtcNow())
        {
            throw Errors.Refuse(StatusCode.FailedPrecondition, $"The {what} has expired. Prepare the statement again.");
        }

        return item;
    }
}
