using System.Net;
using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Chalk.Tds;

/// <summary>
/// ChalkQL over SQL Server's protocol in an ASP.NET Core host: <c>builder.Services.AddChalkTds(engine, options)</c>,
/// and a Kestrel endpoint of its own, <c>kestrel.Listen(address, listen =&gt; listen.UseChalkTds())</c>.
/// </summary>
/// <remarks>
/// The protocol is not HTTP, so it has a port of its own, and TLS begins inside it: the endpoint is not
/// given Kestrel's HTTPS. The host owns the engine, which the endpoint never disposes.
/// </remarks>
public static class ChalkTdsExtensions
{
    /// <summary>Serves <paramref name="engine"/> over SQL Server's protocol, as <paramref name="options"/> say.</summary>
    public static IServiceCollection AddChalkTds(this IServiceCollection services, ChalkEngine engine, ChalkTdsOptions options)
    {
        ArgumentNullException.ThrowIfNull(engine);
        return Add(services, engine, options, o => engine.AsDataSource(o));
    }

    /// <summary>Serves <paramref name="entitled"/>'s engine under its access policy, as <paramref name="options"/> say.</summary>
    public static IServiceCollection AddChalkTds(this IServiceCollection services, EntitledEngine entitled, ChalkTdsOptions options)
    {
        ArgumentNullException.ThrowIfNull(entitled);
        return Add(services, entitled.Engine, options, o => entitled.AsDataSource(o));
    }

    /// <summary>Hands this Kestrel endpoint's connections to the SQL Server protocol endpoint.</summary>
    public static ListenOptions UseChalkTds(this ListenOptions listen)
    {
        ArgumentNullException.ThrowIfNull(listen);
        listen.UseConnectionHandler<TdsConnectionHandler>();
        return listen;
    }

    private static IServiceCollection Add(
        IServiceCollection services, ChalkEngine engine, ChalkTdsOptions options, Func<ChalkDataSourceOptions, ChalkDataSource> dataSource)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        RefuseSeveralCatalogs(engine);
        if (!options.Certificate.HasPrivateKey)
        {
            throw new ArgumentException("Certificate has no private key, and the server cannot prove itself without one.", nameof(options));
        }

        if (options.StatementTimeout is { } limit && limit <= TimeSpan.Zero)
        {
            throw new ArgumentException("StatementTimeout must be positive, or null for none.", nameof(options));
        }

        if (options.LoginTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentException("LoginTimeout must be positive.", nameof(options));
        }

        options.Authentication.Validate(nameof(options));
        if (services.Any(s => s.ServiceType == typeof(TdsServer)))
        {
            throw new InvalidOperationException("AddChalkTds has been called already.");
        }

        services.AddSingleton(provider => new TdsServer(
            dataSource(TdsServer.Reading(options.DataSource)),
            options,
            provider.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance,
            provider));
        services.AddSingleton<TdsConnectionHandler>();
        return services;
    }

    /// <summary>
    /// A client of this protocol takes a catalog for a database: it asks for the list of them, connects to one
    /// and changes to another. The endpoint has one database, so an engine with several catalogs is refused
    /// here rather than have all of them listed as if they were one.
    /// </summary>
    private static void RefuseSeveralCatalogs(ChalkEngine engine)
    {
        var catalogs = engine.Catalog.Schemas.Select(schema => schema.Catalog).Distinct(StringComparer.Ordinal).ToList();
        if (catalogs.Count > 1)
        {
            throw new NotSupportedException(
                "The SQL Server protocol endpoint serves an engine with one catalog, and this one has "
                + $"{string.Join(", ", catalogs.Select(name => $"'{name}'"))}. Serve an engine made of one of them, or use "
                + "ChalkQL's own API or ADO.NET for a statement over several.");
        }
    }
}

/// <summary>Kestrel's side of a connection: a duplex stream over its pipes, given to a session.</summary>
internal sealed class TdsConnectionHandler(TdsServer server) : ConnectionHandler
{
    public override async Task OnConnectedAsync(ConnectionContext connection)
    {
        var address = (connection.RemoteEndPoint as IPEndPoint)?.Address;
        await using var stream = new DuplexPipeStream(connection.Transport.Input.AsStream(), connection.Transport.Output.AsStream());
        await new TdsSession(server, stream, address).RunAsync(connection.ConnectionClosed).ConfigureAwait(false);
    }
}

/// <summary>One stream that reads from a connection's input and writes to its output.</summary>
internal sealed class DuplexPipeStream(Stream input, Stream output) : Stream
{
    public override bool CanRead => true;

    public override bool CanWrite => true;

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        input.ReadAsync(buffer, cancellationToken);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        output.WriteAsync(buffer, cancellationToken);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        input.ReadAsync(buffer, offset, count, cancellationToken);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        output.WriteAsync(buffer, offset, count, cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);

    public override void Write(byte[] buffer, int offset, int count) => output.Write(buffer, offset, count);

    public override void Flush() => output.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => output.FlushAsync(cancellationToken);

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            input.Dispose();
            output.Dispose();
        }

        base.Dispose(disposing);
    }
}
