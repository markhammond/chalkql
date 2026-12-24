using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using Chalk.Client;
using Chalk.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Chalk.Tds.Tests;

/// <summary>
/// The endpoint with no listener: each connection is a pair of streams in memory, one end given to a
/// session of the server's and the other to the test's own client. No port is opened.
/// </summary>
internal sealed class MemoryHost : IAsyncDisposable
{
    private readonly TdsServer _server;
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<Task> _sessions = [];
    private readonly ILoggerFactory _loggers;

    private MemoryHost(TdsServer server, CapturedLog log, ILoggerFactory loggers)
    {
        _server = server;
        _loggers = loggers;
        Log = log;
        server.Observe = (kind, text) => Requests.Enqueue((kind, text));
    }

    public CapturedLog Log { get; }

    public required ConcurrentQueue<TdsLoginAttempt> Logins { get; init; }

    public ConcurrentQueue<(string Kind, string Text)> Requests { get; } = new();

    public static MemoryHost Start(ChalkEngine engine, Func<TdsLoginAttempt, TdsLoginResult>? login = null, TimeSpan? loginTimeout = null)
    {
        var log = new CapturedLog();
        var loggers = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Debug).AddProvider(log));
        var logins = new ConcurrentQueue<TdsLoginAttempt>();
        var options = new ChalkTdsOptions
        {
            Certificate = TdsHost.Certificate(),
            LoginTimeout = loginTimeout ?? TimeSpan.FromSeconds(30),
            Authentication = new HostLogin(login ?? TdsHost.Default, logins).Alone,
        };
        return new MemoryHost(new TdsServer(engine.AsDataSource(TdsServer.Reading(null)), options, loggers, new ServiceCollection().BuildServiceProvider()), log, loggers) { Logins = logins };
    }

    /// <summary>A new connection: the server's session is started on one end, and the other is returned.</summary>
    public Stream Connect()
    {
        var toServer = new Pipe();
        var toClient = new Pipe();
        var serverEnd = new DuplexPipeStream(toServer.Reader.AsStream(), toClient.Writer.AsStream());
        var clientEnd = new DuplexPipeStream(toClient.Reader.AsStream(), toServer.Writer.AsStream());
        _sessions.Add(Task.Run(async () =>
        {
            await using (serverEnd)
            {
                await new TdsSession(_server, serverEnd, IPAddress.Parse("203.0.113.7")).RunAsync(_stopping.Token);
            }
        }));
        return clientEnd;
    }

    /// <summary>A client that has opened a connection: the pre-login exchange and TLS are done.</summary>
    public async Task<RawClient> OpenAsync() => await RawClient.OverAsync(Connect());

    /// <summary>A client that has logged in.</summary>
    public async Task<RawClient> LoggedInAsync()
    {
        var client = await OpenAsync();
        await client.LoginAsync();
        return client;
    }

    /// <summary>Waits until the endpoint has read a request of <paramref name="kind"/>.</summary>
    public async Task SeenAsync(string kind)
    {
        while (!Requests.Any(r => r.Kind == kind))
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Waits until every session the host started has ended.</summary>
    public Task EndedAsync() => Task.WhenAll(_sessions).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        try
        {
            await Task.WhenAll(_sessions).WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or TimeoutException)
        {
        }

        await _server.DisposeAsync();
        _server.Options.Certificate.Dispose();
        _loggers.Dispose();
        _stopping.Dispose();
    }
}
