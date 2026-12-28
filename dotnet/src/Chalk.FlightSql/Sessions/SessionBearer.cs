using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;

namespace Chalk.FlightSql.Sessions;

/// <summary>What a session bearer names: the connection, the sign-in and the key it was issued for, and to whom.</summary>
internal sealed class Bearer
{
    /// <summary>The connection the handshake made: what limits, tickets and handles are bound to.</summary>
    public required string Connection { get; init; }

    public required string SignIn { get; init; }

    public required string Key { get; init; }

    public required string Subject { get; init; }

    public required string UserName { get; init; }

    public required string Address { get; init; }

    /// <summary>The sign-in's own end: a bearer never outlives the sign-in it was issued under.</summary>
    public required DateTimeOffset Expires { get; init; }
}

/// <summary>
/// Seals and opens session bearers (design 92 §5.5 step 5). A bearer is a sealed ticket, not a secret of
/// its own: every call it comes with is checked again against the sign-in and the key it names.
/// </summary>
internal sealed class SessionBearers(IDataProtectionProvider protection)
{
    private const byte Version = 1;
    private const string Prefix = "cqb_";

    private readonly IDataProtector _protector = protection.CreateProtector("Chalk.FlightSql", "session bearer", "first format");

    public string Seal(Bearer bearer)
    {
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Version);
            writer.Write(bearer.Connection);
            writer.Write(bearer.SignIn);
            writer.Write(bearer.Key);
            writer.Write(bearer.Subject);
            writer.Write(bearer.UserName);
            writer.Write(bearer.Address);
            writer.Write(bearer.Expires.ToUnixTimeMilliseconds());
        }

        return Prefix + Base64Url.EncodeToString(_protector.Protect(buffer.ToArray()));
    }

    /// <summary>The bearer sealed in <paramref name="text"/>, or null when this server did not seal it.</summary>
    public Bearer? Open(string text)
    {
        if (!text.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var bytes = _protector.Unprotect(Base64Url.DecodeFromChars(text.AsSpan(Prefix.Length)));
            using var reader = new BinaryReader(new MemoryStream(bytes), Encoding.UTF8);
            if (reader.ReadByte() != Version)
            {
                return null;
            }

            return new Bearer
            {
                Connection = reader.ReadString(),
                SignIn = reader.ReadString(),
                Key = reader.ReadString(),
                Subject = reader.ReadString(),
                UserName = reader.ReadString(),
                Address = reader.ReadString(),
                Expires = DateTimeOffset.FromUnixTimeMilliseconds(reader.ReadInt64()),
            };
        }
        catch (Exception e) when (e is CryptographicException or FormatException or EndOfStreamException or ArgumentException or IOException)
        {
            return null;
        }
    }
}
