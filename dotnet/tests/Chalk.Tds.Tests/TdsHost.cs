using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;
using Chalk.Sessions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Chalk.Tds.Tests;

/// <summary>
/// The endpoint in an ASP.NET Core host, listening on 127.0.0.1 at a port the system picks, or on a Unix
/// socket and no port at all, with a certificate made for the run. Microsoft's SQL Server client connects to it as it would to SQL Server.
/// </summary>
public sealed class TdsHost : IAsyncDisposable
{
    /// <summary>The one user the default login accepts, and the made-up connection key it accepts them with.</summary>
    public const string User = "alice@example.com";

    public static readonly string Key = "cqk_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    private readonly WebApplication _app;
    private readonly X509Certificate2 _certificate;

    private TdsHost(WebApplication app, X509Certificate2 certificate, int port, CapturedLog log)
    {
        _app = app;
        _certificate = certificate;
        Port = port;
        Log = log;
    }

    public int Port { get; }

    public IServiceProvider Services => _app.Services;

    /// <summary>The host's certificate without its key, as a file a client can be told to expect.</summary>
    public string CertificateFile()
    {
        var file = Path.Combine(Path.GetTempPath(), $"chalk-tds-{Guid.NewGuid():N}.cer");
        File.WriteAllText(file, _certificate.ExportCertificatePem());
        return file;
    }

    public CapturedLog Log { get; }

    /// <summary>Every login the host was asked to decide, in order.</summary>
    public required ConcurrentQueue<TdsLoginAttempt> Logins { get; init; }

    /// <summary>Every request the endpoint read, as its kind and its text, in order.</summary>
    public ConcurrentQueue<(string Kind, string Text)> Requests { get; } = new();

    /// <summary>The statements the endpoint's data source holds, by the context each is prepared for.</summary>
    internal StatementCache Statements => _app.Services.GetRequiredService<TdsServer>().DataSource.Statements;

    public static Task<TdsHost> StartAsync(
        ChalkEngine engine, Func<TdsLoginAttempt, TdsLoginResult>? login = null, TimeSpan? loginTimeout = null, int port = 0) =>
        StartAsync((services, options) => services.AddChalkTds(engine, options), login, loginTimeout, port, contexts: false);

    /// <summary>A host whose callers may read SQL Server's own tables.</summary>
    internal static Task<TdsHost> StartWithSystemTablesAsync(
        ChalkEngine engine, Func<TdsLoginAttempt, TdsLoginResult>? login = null, ChalkDataSourceOptions? dataSource = null, string? path = null)
    {
        var logins = new ConcurrentQueue<TdsLoginAttempt>();
        return StartAsync(
            (services, options) => services.AddChalkTds(engine, options),
            new HostLogin(login ?? Default, logins).Alone,
            null,
            logins,
            null,
            path is null ? new IPEndPoint(IPAddress.Loopback, 0) : new UnixDomainSocketEndPoint(path),
            [],
            dataSource,
            systemTables: true);
    }

    /// <summary>
    /// Whether every host here has SQL Server's own tables, which <c>CHALK_TDS_SYSTEM_TABLES=1</c> asks for: how the whole
    /// suite, and the JDBC driver's probes, are run with them and without.
    /// </summary>
    public static bool SystemTablesEverywhere { get; } = Environment.GetEnvironmentVariable("CHALK_TDS_SYSTEM_TABLES") == "1";

    /// <summary>What answers the statements about SQL Server's own tables; null for a host that did not ask for them.</summary>
    internal SystemEngines? SystemTables => _app.Services.GetRequiredService<TdsServer>().SystemTables;

    /// <summary>A host on a Unix socket at <paramref name="path"/>, whose folder the caller made for its user alone. No port is opened.</summary>
    public static Task<TdsHost> StartOnSocketAsync(ChalkEngine engine, string path)
    {
        var logins = new ConcurrentQueue<TdsLoginAttempt>();
        return StartOnSocketAsync(engine, path, new HostLogin(Default, logins).Alone, _ => { }, logins);
    }

    /// <summary>The same, with the modules a deployment has.</summary>
    public static Task<TdsHost> StartOnSocketAsync(
        ChalkEngine engine, string path, ConnectionAuthentication authentication, Action<IServiceCollection> services, ConcurrentQueue<TdsLoginAttempt>? logins = null) =>
        StartAsync(
            (all, options) =>
            {
                services(all);
                all.AddChalkTds(engine, options);
            },
            authentication, null, logins ?? new ConcurrentQueue<TdsLoginAttempt>(), null, path);

    public static Task<TdsHost> StartAsync(EntitledEngine entitled, Func<TdsLoginAttempt, TdsLoginResult> login, int port = 0) =>
        StartAsync((services, options) => services.AddChalkTds(entitled, options), login, null, port, contexts: true);

    /// <summary>
    /// An engine under an access policy, on 127.0.0.1 or on a Unix socket at <paramref name="path"/>. Each
    /// caller's context is the one <paramref name="login"/> gave them, or what <paramref name="contextNow"/>
    /// says when it is asked.
    /// </summary>
    internal static Task<TdsHost> StartAsync(
        EntitledEngine entitled,
        Func<TdsLoginAttempt, TdsLoginResult> login,
        ChalkDataSourceOptions dataSource,
        string? path = null,
        Func<RequestContext?>? contextNow = null,
        bool systemTables = false)
    {
        var logins = new ConcurrentQueue<TdsLoginAttempt>();
        var module = new HostLogin(login, logins);
        return StartAsync(
            (services, options) => services.AddChalkTds(entitled, options),
            module.Alone,
            contextNow is null ? module.ContextFor : (_, _) => ValueTask.FromResult(contextNow()),
            logins,
            null,
            path is null ? new IPEndPoint(IPAddress.Loopback, 0) : new UnixDomainSocketEndPoint(path),
            [],
            dataSource,
            systemTables);
    }

    /// <summary>A host with the modules a deployment has, and the services they need.</summary>
    public static Task<TdsHost> StartWithAsync(
        Action<IServiceCollection, ChalkTdsOptions> endpoint,
        ConnectionAuthentication authentication,
        Action<IServiceCollection> services,
        Func<TdsCaller, CancellationToken, ValueTask<RequestContext?>>? contextFor = null,
        params IPNetwork[] balancers) =>
        StartAsync(
            (all, options) =>
            {
                services(all);
                endpoint(all, options);
            },
            authentication, contextFor, new ConcurrentQueue<TdsLoginAttempt>(), null, 0, balancers);

    private static Task<TdsHost> StartAsync(
        Action<IServiceCollection, ChalkTdsOptions> add, Func<TdsLoginAttempt, TdsLoginResult>? login, TimeSpan? loginTimeout, int port, bool contexts)
    {
        var logins = new ConcurrentQueue<TdsLoginAttempt>();
        var module = new HostLogin(login ?? Default, logins);
        return StartAsync(add, module.Alone, contexts ? module.ContextFor : null, logins, loginTimeout, port);
    }

    private static Task<TdsHost> StartAsync(
        Action<IServiceCollection, ChalkTdsOptions> add,
        ConnectionAuthentication authentication,
        Func<TdsCaller, CancellationToken, ValueTask<RequestContext?>>? contextFor,
        ConcurrentQueue<TdsLoginAttempt> logins,
        TimeSpan? loginTimeout,
        int port,
        params IPNetwork[] balancers) =>
        StartAsync(add, authentication, contextFor, logins, loginTimeout, new IPEndPoint(IPAddress.Loopback, port), balancers);

    private static Task<TdsHost> StartAsync(
        Action<IServiceCollection, ChalkTdsOptions> add,
        ConnectionAuthentication authentication,
        Func<TdsCaller, CancellationToken, ValueTask<RequestContext?>>? contextFor,
        ConcurrentQueue<TdsLoginAttempt> logins,
        TimeSpan? loginTimeout,
        string socket) =>
        StartAsync(add, authentication, contextFor, logins, loginTimeout, new UnixDomainSocketEndPoint(socket), []);

    private static async Task<TdsHost> StartAsync(
        Action<IServiceCollection, ChalkTdsOptions> add,
        ConnectionAuthentication authentication,
        Func<TdsCaller, CancellationToken, ValueTask<RequestContext?>>? contextFor,
        ConcurrentQueue<TdsLoginAttempt> logins,
        TimeSpan? loginTimeout,
        EndPoint listenOn,
        IPNetwork[] balancers,
        ChalkDataSourceOptions? dataSource = null,
        bool systemTables = false)
    {
        var certificate = Certificate();
        var log = new CapturedLog();
        TdsHost? host = null;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Debug);
        builder.Logging.AddProvider(log);
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(listenOn, listen =>
        {
            if (balancers.Length > 0)
            {
                listen.UseProxyProtocol(balancers);
            }

            listen.UseChalkTds();
        }));
        add(builder.Services, new ChalkTdsOptions
        {
            Certificate = certificate,
            LoginTimeout = loginTimeout ?? TimeSpan.FromSeconds(30),
            Authentication = authentication,
            ContextFor = contextFor,
            DataSource = dataSource,
            SystemTables = systemTables || SystemTablesEverywhere,
        });

        var app = builder.Build();
        await app.StartAsync(TestContext.Current.CancellationToken);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        host = new TdsHost(app, certificate, listenOn is IPEndPoint ? new Uri(address).Port : 0, log) { Logins = logins };
        app.Services.GetRequiredService<TdsServer>().Observe = (kind, text) => host.Requests.Enqueue((kind, text));
        return host;
    }

    /// <summary>The login every test without one of its own uses: the one user, with the one key.</summary>
    public static TdsLoginResult Default(TdsLoginAttempt attempt) =>
        attempt.UserName == User && CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(attempt.Password), System.Text.Encoding.UTF8.GetBytes(Key))
            ? TdsLoginResult.Accept("alice")
            : TdsLoginResult.Refuse("The user name or connection key was not accepted.");

    /// <summary>
    /// A connection string for Microsoft's client. It encrypts and, the certificate being made for the run
    /// and signed by nobody, trusts it unseen; pooling is off unless a test is about the pool.
    /// </summary>
    public string ConnectionString(string user = User, string? password = null, bool pooling = false, Action<SqlConnectionStringBuilder>? more = null)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = $"127.0.0.1,{Port}",
            InitialCatalog = "chalk",
            UserID = user,
            Password = password ?? Key,
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = true,
            Pooling = pooling,
            ConnectTimeout = 15,
            ConnectRetryCount = 0,
            ApplicationName = "Chalk.Tds.Tests",
        };
        more?.Invoke(builder);
        return builder.ConnectionString;
    }

    public async Task<SqlConnection> OpenAsync(string user = User, string? password = null, bool pooling = false, Action<SqlConnectionStringBuilder>? more = null)
    {
        var connection = new SqlConnection(ConnectionString(user, password, pooling, more));
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return connection;
    }

    /// <summary>A statement's rows, each as its values in order.</summary>
    public async Task<List<object?[]>> QueryAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var connection = await OpenAsync();
        return await QueryAsync(connection, sql, parameters);
    }

    public static async Task<List<object?[]>> QueryAsync(SqlConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        await using var command = new SqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return await QueryAsync(connection, command);
    }

    /// <summary>Waits until the endpoint has read a request of <paramref name="kind"/>.</summary>
    public async Task SeenAsync(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        while (!Requests.Any(r => r.Kind == kind))
        {
            await Task.Delay(20, ct);
        }
    }

    /// <summary>Waits until the host has logged a line holding <paramref name="text"/>.</summary>
    public async Task LoggedAsync(string text)
    {
        var ct = TestContext.Current.CancellationToken;
        while (!Log.Lines.Any(l => l.Text.Contains(text, StringComparison.Ordinal)))
        {
            await Task.Delay(20, ct);
        }
    }

    public static async Task<List<object?[]>> QueryAsync(SqlConnection connection, SqlCommand command)
    {
        _ = connection;
        var rows = new List<object?[]>();
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++)
            {
                row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            rows.Add(row);
        }

        return rows;
    }

    public async ValueTask DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        await _app.StopAsync(CancellationToken.None);
        await _app.DisposeAsync();
        _certificate.Dispose();
    }

    /// <summary>A certificate made for the run, signed by nobody.</summary>
    internal static X509Certificate2 Certificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), password: null);
    }
}

/// <summary>Every log line the host writes, with its category and any exception, for tests that read them.</summary>
public sealed class CapturedLog : ILoggerProvider
{
    private readonly ConcurrentQueue<(string Category, LogLevel Level, string Text)> _lines = new();

    public IReadOnlyList<(string Category, LogLevel Level, string Text)> Lines => [.. _lines];

    /// <summary>Every line's text, its exception's included, as one string to search.</summary>
    public string All => string.Join("\n", _lines.Select(l => $"{l.Category} {l.Level}: {l.Text}"));

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(CapturedLog owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner._lines.Enqueue((category, logLevel, formatter(state, exception) + (exception is null ? string.Empty : "\n" + exception)));
    }
}
