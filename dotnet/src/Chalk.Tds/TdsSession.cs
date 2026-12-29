using System.Data;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Claims;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.Sessions;
using Microsoft.Extensions.Logging;

namespace Chalk.Tds;

/// <summary>What every connection of the endpoint shares: the data source statements run through, and the options.</summary>
internal sealed class TdsServer : IAsyncDisposable
{
    public TdsServer(ChalkDataSource dataSource, ChalkTdsOptions options, ILoggerFactory loggers, IServiceProvider services)
    {
        DataSource = dataSource;
        Options = options;
        Services = services;
        Log = loggers.CreateLogger(TdsErrors.Log.Category);
        StatementLog = loggers.CreateLogger(TdsErrors.Log.Statements);
        Catalog = new CallerCatalog(dataSource, (schema, table, reason) => TdsErrors.Log.TableNotListed(Log, schema, table, reason));
        Authenticator = new ConnectionAuthenticator(options.Authentication, options.Environment, services);
        if (options.SystemTables)
        {
            SystemTables = new SystemEngines(dataSource, Catalog);
            if (SystemTables.HostHasItsOwn)
            {
                TdsErrors.Log.SystemTablesNotServed(Log);
            }
        }
    }

    public ChalkDataSource DataSource { get; }

    public ChalkTdsOptions Options { get; }

    public ILogger Log { get; }

    /// <summary>What each caller may be told there is.</summary>
    public CallerCatalog Catalog { get; }

    /// <summary>
    /// What answers statements that read SQL Server's own tables; null unless the host asks for it, and nothing is then
    /// made or kept.
    /// </summary>
    public SystemEngines? SystemTables { get; }

    /// <summary>Where statements are logged, redacted.</summary>
    public ILogger StatementLog { get; }

    public IServiceProvider Services { get; }

    /// <summary>
    /// A statement's text as it may be logged, for one that never was prepared: most often one that does not
    /// parse, which is when a person asks for help with it. When the text cannot be redacted it is not logged.
    /// </summary>
    public async Task<string> RedactedAsync(string sql)
    {
        var prepare = DataSource.Options.Prepare;
        if (prepare.IncludeRedactedSql is false)
        {
            return "(its text is not logged: the host asked for none)";
        }

        try
        {
            // The statement is over, and its own time limit with it.
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            return (await DataSource.Engine.RedactSqlAsync(sql, prepare.Conformance, prepare.Dialect, limit.Token).ConfigureAwait(false)).Sql;
        }
        catch (Exception)
        {
            return "(its text could not be redacted, and is not logged)";
        }
    }

    /// <summary>Decides each login, and each request after it, by the host's modules.</summary>
    public ConnectionAuthenticator Authenticator { get; }

    /// <summary>
    /// The host's data source options, for statements a client of this protocol wrote: in SQL Server's SQL,
    /// with its function library. The host's own conformance level stands when it chose one.
    /// </summary>
    internal static ChalkDataSourceOptions Reading(ChalkDataSourceOptions? options)
    {
        options ??= new ChalkDataSourceOptions();
        var prepare = options.Prepare;
        return options with
        {
            Prepare = prepare with
            {
                Dialect = StatementDialect.SqlServer,
                // Asked for unless the host says no: a statement is logged in no other form.
                IncludeRedactedSql = prepare.IncludeRedactedSql ?? true,
                Conformance = prepare.Conformance == SqlConformance.Default ? SqlConformance.SqlServer2008 : prepare.Conformance,
                Libraries = prepare.Libraries.Contains(SqlLibrary.Mssql) ? prepare.Libraries : [.. prepare.Libraries, SqlLibrary.Mssql],
            },
        };
    }

    /// <summary>For tests and for recording what a client sends: each request as it arrived. Never set in a deployment.</summary>
    internal Action<string, string>? Observe { get; set; }

    public async ValueTask DisposeAsync()
    {
        if (SystemTables is not null)
        {
            await SystemTables.DisposeAsync().ConfigureAwait(false);
        }

        await DataSource.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// One client's connection: the pre-login exchange, TLS, the login, and then its requests, one at a time,
/// until it closes.
/// </summary>
internal sealed class TdsSession(TdsServer server, Stream socket, IPAddress? address)
{
    private const uint Tds74 = 0x7400_0004;

    private readonly PrefixedStream _socket = new(socket);
    private readonly TdsTransport _transport = new(Stream.Null);
    private readonly Dictionary<int, PreparedStatement> _prepared = [];
    private int _nextHandle = 1;
    private SessionSettings _settings = new();
    private SslStream? _tls;
    private string _subject = string.Empty;
    private string _database = "chalk";
    private RequestContext? _context;
    private AuthenticatedConnection? _connection;
    private string _serverName = string.Empty;
    private readonly SystemEngines.Lease? _system = server.SystemTables?.Hold();

    /// <summary>The caller logged in with their Windows sign-in, and not with a connection key.</summary>
    private bool _windows;

    /// <summary>The client may still answer the sign-in token its login was accepted with: some always do.</summary>
    private bool _tokenMayFollow;

    public async Task RunAsync(CancellationToken stopping)
    {
        try
        {
            // The login has a time limit of its own: a connection that sends nothing is not kept.
            using (var login = CancellationTokenSource.CreateLinkedTokenSource(stopping))
            {
                login.CancelAfter(server.Options.LoginTimeout);
                try
                {
                    if (!await LogInAsync(login.Token).ConfigureAwait(false))
                    {
                        return;
                    }
                }
                catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
                {
                    TdsErrors.Log.Closed(server.Log, address, "it did not log in in time");
                    return;
                }
            }

            _transport.MaxMessageLength = TdsTransport.AfterLogin;
            await ServeAsync(stopping).ConfigureAwait(false);
            TdsErrors.Log.Closed(server.Log, address, "the client closed it");
        }
        catch (Exception e) when (e is TdsProtocolException or IOException or AuthenticationException or OperationCanceledException or ObjectDisposedException)
        {
            TdsErrors.Log.Closed(server.Log, address, e is TdsProtocolException ? e.Message : e.GetType().Name);
        }
        catch (TdsStreamBroken broken)
        {
            var correlation = Guid.NewGuid();
            TdsErrors.Log.Internal(server.Log, correlation, broken.InnerException!);
            TdsErrors.Log.Closed(server.Log, address, "a row could not be written");
        }
        finally
        {
            if (_system is not null)
            {
                await _system.DisposeAsync().ConfigureAwait(false);
            }

            if (_tls is not null)
            {
                await _tls.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    // ------------------------------------------------------------------ logging in

    private async Task<bool> LogInAsync(CancellationToken ct)
    {
        // The first byte says which way the client encrypts: a TLS handshake record at once (TDS 8.0,
        // "strict"), or a pre-login message, with the TLS handshake inside TDS packets after it (TDS 7.x).
        var opening = await _socket.PeekAsync(ct).ConfigureAwait(false);
        if (opening is null)
        {
            return false;
        }

        if (ProxyHeader.Begins([opening.Value]))
        {
            throw new TdsProtocolException(
                "It began with a PROXY protocol header, which is believed only from a balancer the endpoint was told of: name this address in UseProxyProtocol.");
        }

        var tls = opening == TlsHandshakeRecord
            ? await TlsFirstAsync(ct).ConfigureAwait(false)
            : await TlsAfterPreLoginAsync(ct).ConfigureAwait(false);
        if (tls is null)
        {
            return false;
        }

        var message = await _transport.ReadMessageAsync(ct).ConfigureAwait(false);
        if (message is null)
        {
            return false;
        }

        if (message.Type != TdsMessageType.Login)
        {
            throw new TdsProtocolException("The client did not log in after the TLS handshake.");
        }

        var login = Login7.Parse(message.Payload);
        var writer = new TdsWriter();
        _serverName = login.ServerName;
        _database = login.Database.Length == 0 ? _database : login.Database;
        string? refusal = null;
        // The number a client knows a failed login by, and asks its user for other credentials on. A refusal
        // the person can put right without other credentials has a number of its own, so that they are shown
        // what it says and not asked for a password that was right.
        var number = CredentialsRefused;
        NegotiateCredential? signIn = null;
        if (login.Federated)
        {
            refusal = "This server does not take a Microsoft account: choose another authentication kind in the client.";
        }
        else
        {
            ConnectionCredential credential = login.Integrated
                ? signIn = new NegotiateCredential(login.Sspi)
                : new PasswordCredential(login.UserName, login.Password);
            var decision = await server.Authenticator.LogInAsync(
                new ConnectionAttempt
                {
                    Credential = credential,
                    Address = address,
                    Environment = server.Options.Environment,
                    ServerName = login.ServerName,
                    TlsServerName = string.IsNullOrEmpty(tls.TargetHostName) ? null : tls.TargetHostName,
                    Database = login.Database,
                    Application = login.AppName,
                    Services = server.Services,
                },
                AdmitAsync,
                ct).ConfigureAwait(false);
            refusal = decision.Message;
            number = decision.Refusal is LoginRefusal.NotIdentified ? CredentialsRefused : TdsErrors.Number;
            _connection = decision.Connection;
            _subject = decision.Connection?.Subject ?? string.Empty;
            _windows = login.Integrated;
        }

        if (refusal is not null || _connection is null)
        {
            TdsErrors.Log.LoginRefused(server.Log, address, refusal ?? "no decision");
            writer.Error(number, 1, 14, refusal ?? SessionMessages.KeyNotAccepted, server.Options.ServerName);
            writer.Done(TdsWriter.DoneError);
            await _transport.WriteResponseAsync(writer.Buffer, final: true, ct).ConfigureAwait(false);
            return false;
        }

        if (signIn is not null)
        {
            _tokenMayFollow = true;
            if (!signIn.Last.IsEmpty)
            {
                writer.SignInToken(signIn.Last.Span);
            }
        }

        var packetSize = Math.Clamp(login.PacketSize, 512, 32_767);
        writer.EnvironmentChange(1, _database, "master");
        writer.CollationChange();
        writer.EnvironmentChange(2, "us_english", string.Empty);
        writer.LoginAcknowledged(Math.Min(login.TdsVersion, Tds74), server.Options.ServerName, server.Options.ReportedVersion);
        writer.EnvironmentChange(4, packetSize.ToString(System.Globalization.CultureInfo.InvariantCulture), "4096");
        if (login.HasExtension)
        {
            writer.NoFeatures();
        }

        writer.Done(TdsWriter.DoneFinal);
        await _transport.WriteResponseAsync(writer.Buffer, final: true, ct).ConfigureAwait(false);
        _transport.PacketSize = packetSize;
        TdsErrors.Log.LoginAccepted(server.Log, _subject, address, login.ServerName);
        return true;
    }

    private const int CredentialsRefused = 18456;

    /// <summary>The request context a caller runs with, as the host has it now; or the refusal of a caller it gives none.</summary>
    private async ValueTask<string?> AdmitAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        if (server.Options.ContextFor is not { } contextFor)
        {
            return null;
        }

        _context = await contextFor(
            new TdsCaller
            {
                User = user,
                Subject = user.FindFirst("sub")!.Value,
                Address = address,
                Environment = server.Options.Environment,
                ServerName = _serverName,
                Database = _database,
            },
            ct).ConfigureAwait(false);
        return _context is null ? SessionMessages.NoRequestContext : null;
    }

    private const byte TlsHandshakeRecord = 0x16;

    /// <summary>TDS 7.x: the pre-login exchange in the clear, then TLS, its handshake inside TDS packets.</summary>
    private async Task<SslStream?> TlsAfterPreLoginAsync(CancellationToken ct)
    {
        _transport.Stream = _socket;
        var first = await _transport.ReadMessageAsync(ct).ConfigureAwait(false);
        if (first is null)
        {
            return null;
        }

        if (first.Type != TdsMessageType.PreLogin)
        {
            throw new TdsProtocolException("The connection did not begin with a pre-login message.");
        }

        // Encryption is always used. A client that offered it gets "on"; one that did not is told it is
        // required, and one that cannot encrypt closes the connection itself on hearing so.
        var client = PreLogin.Parse(first.Payload);
        var answer = client.Encryption == PreLogin.EncryptOn ? PreLogin.EncryptOn : PreLogin.EncryptRequired;
        await _transport.WriteMessageAsync(
            TdsMessageType.Response, PreLogin.Response(answer, server.Options.ReportedVersion), ct).ConfigureAwait(false);
        if (client.Encryption == PreLogin.EncryptNotSupported)
        {
            TdsErrors.Log.LoginRefused(server.Log, address, "the client does not encrypt");
            return null;
        }

        var handshake = new TdsHandshakeStream(_socket);
        var tls = new SslStream(handshake, leaveInnerStreamOpen: false);
        _tls = tls;
        await tls.AuthenticateAsServerAsync(
            new SslServerAuthenticationOptions
            {
                ServerCertificate = server.Options.Certificate,
                ClientCertificateRequired = false,
                // TDS 7.x carries the handshake inside its own packets, which TLS 1.2 suits and TLS 1.3 does not.
                EnabledSslProtocols = SslProtocols.Tls12,
            },
            ct).ConfigureAwait(false);
        handshake.Complete();
        _transport.Stream = tls;
        server.Observe?.Invoke("tls", $"after the pre-login exchange, {tls.SslProtocol}");
        return tls;
    }

    /// <summary>TDS 8.0: TLS from the first byte, and the pre-login exchange inside it.</summary>
    private async Task<SslStream?> TlsFirstAsync(CancellationToken ct)
    {
        var tls = new SslStream(_socket, leaveInnerStreamOpen: false);
        _tls = tls;
        await tls.AuthenticateAsServerAsync(
            new SslServerAuthenticationOptions
            {
                ServerCertificate = server.Options.Certificate,
                ClientCertificateRequired = false,
                ApplicationProtocols = [new SslApplicationProtocol("tds/8.0")],
            },
            ct).ConfigureAwait(false);
        _transport.Stream = tls;

        var first = await _transport.ReadMessageAsync(ct).ConfigureAwait(false);
        if (first is null)
        {
            return null;
        }

        if (first.Type != TdsMessageType.PreLogin)
        {
            throw new TdsProtocolException("The connection did not begin with a pre-login message.");
        }

        // Nothing is left to negotiate: the connection is encrypted already, and the answer says the
        // protocol's own encryption is not in use.
        await _transport.WriteMessageAsync(
            TdsMessageType.Response,
            PreLogin.Response(PreLogin.EncryptNotSupported, server.Options.ReportedVersion),
            ct).ConfigureAwait(false);
        server.Observe?.Invoke("tls", $"from the first byte, {tls.SslProtocol}");
        return tls;
    }

    // ------------------------------------------------------------------ requests

    private async Task ServeAsync(CancellationToken stopping)
    {
        var reading = _transport.ReadMessageAsync(stopping).AsTask();
        while (true)
        {
            var request = await reading.ConfigureAwait(false);
            if (request is null)
            {
                return;
            }

            if (_tokenMayFollow)
            {
                _tokenMayFollow = false;
                if (request.Type == TdsMessageType.Sspi)
                {
                    // The client's answer to the last token, which holds nothing: the login is done.
                    reading = _transport.ReadMessageAsync(stopping).AsTask();
                    continue;
                }
            }

            if (request.Type == TdsMessageType.Attention)
            {
                // Nothing was running: acknowledge, as a client that cancels late expects.
                var idle = new TdsWriter();
                idle.Done(TdsWriter.DoneAttention);
                await _transport.WriteResponseAsync(idle.Buffer, final: true, stopping).ConfigureAwait(false);
                reading = _transport.ReadMessageAsync(stopping).AsTask();
                continue;
            }

            // While the request runs, the client may send one thing: an attention, to cancel it.
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            var writer = new TdsWriter();
            // On another thread: a source may block the thread that reads it, and this one has to read on.
            var work = Task.Run(() => AnswerAsync(request, writer, cancel.Token), CancellationToken.None);
            reading = _transport.ReadMessageAsync(stopping).AsTask();
            var attention = false;
            if (await Task.WhenAny(work, reading).ConfigureAwait(false) == reading)
            {
                TdsMessage? interrupting;
                try
                {
                    interrupting = await reading.ConfigureAwait(false);
                }
                catch
                {
                    // The connection failed under the statement, as when its client is closed: the
                    // statement is stopped before the failure goes on, so that nothing runs for nobody.
                    await cancel.CancelAsync().ConfigureAwait(false);
                    server.Observe?.Invoke("dropped", "the connection failed");
                    await Abandoned(work).ConfigureAwait(false);
                    throw;
                }

                await cancel.CancelAsync().ConfigureAwait(false);
                if (interrupting is null)
                {
                    server.Observe?.Invoke("dropped", "the client closed the connection");
                    await Abandoned(work).ConfigureAwait(false);
                    return;
                }

                if (interrupting.Type != TdsMessageType.Attention)
                {
                    server.Observe?.Invoke("dropped", "a second request while one was running");
                    await Abandoned(work).ConfigureAwait(false);
                    throw new TdsProtocolException("The client sent a second request while one was running.");
                }

                attention = true;
                server.Observe?.Invoke("attention", string.Empty);
                reading = _transport.ReadMessageAsync(stopping).AsTask();
            }

            var answered = await work.ConfigureAwait(false);
            if (attention)
            {
                // As SQL Server does it: what the statement had to say ends first, as a message of its own, and
                // the acknowledgement is the next. A client may read for the second message once it has the
                // first, and Microsoft's JDBC driver waits for ever when both are in one.
                // The first carries no error mark: with one, Microsoft's .NET client reports a severe error in
                // place of the cancel. Either client reports the cancel from the acknowledgement it asked for.
                if (!answered)
                {
                    writer.Done(TdsWriter.DoneFinal, token: request.Type == TdsMessageType.Rpc ? (byte)0xFE : (byte)0xFD);
                }

                await _transport.WriteResponseAsync(writer.Buffer, final: true, stopping).ConfigureAwait(false);
                writer.Done(TdsWriter.DoneAttention);
            }

            await _transport.WriteResponseAsync(writer.Buffer, final: true, stopping).ConfigureAwait(false);
        }
    }

    /// <summary>Waits for a statement nobody will read the answer of, whatever it ends with.</summary>
    private static async Task Abandoned(Task work)
    {
        try
        {
            await work.ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or TdsStreamBroken or TdsProtocolException or ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Answers one request into <paramref name="writer"/>, sending whole packets as they fill; the caller sends
    /// what is left. False when it was stopped before its answer's end, which the caller then writes.
    /// </summary>
    private async Task<bool> AnswerAsync(TdsMessage request, TdsWriter writer, CancellationToken ct)
    {
        if (request.ResetsConnection)
        {
            _prepared.Clear();
            _settings = new SessionSettings();
            writer.ResetAcknowledged();
        }

        try
        {
            // The login is checked again before anything runs: a key revoked or a sign-in ended since.
            if (await server.Authenticator.AgainAsync(_connection!, address, AdmitAsync, ct).ConfigureAwait(false) is { } unwelcome)
            {
                TdsErrors.Log.RequestRefused(server.Log, _subject, address, unwelcome);
                throw new TdsRefusal(unwelcome);
            }

            switch (request.Type)
            {
                case TdsMessageType.Batch:
                    var sql = TdsRequests.Batch(request.Payload);
                    server.Observe?.Invoke("batch", sql);
                    await RunAsync(sql, [], writer, inProcedure: false, ct).ConfigureAwait(false);
                    break;

                case TdsMessageType.Rpc:
                    await CallAsync(TdsRequests.Rpc(request.Payload), writer, ct).ConfigureAwait(false);
                    break;

                case TdsMessageType.TransactionManager:
                    throw new TdsRefusal("Transactions are not supported: ChalkQL has no statements that change data, and each statement reads the tables as they stand when it starts.");

                case TdsMessageType.BulkLoad:
                    throw new TdsRefusal("Bulk load is not supported: ChalkQL has no statements that change data.");

                default:
                    throw new TdsProtocolException($"A request of type 0x{request.Type:X2} is not one this server reads.");
            }

            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // An attention, or the connection going away: the caller finishes the response.
            return false;
        }
        catch (Exception failure) when (failure is not TdsProtocolException and not IOException and not TdsStreamBroken)
        {
            var message = TdsErrors.MessageFor(failure, server.Log);
            server.Observe?.Invoke("error", message);
            writer.Error(TdsErrors.Number, 1, 16, message, server.Options.ServerName);
            writer.Done(TdsWriter.DoneError, token: request.Type == TdsMessageType.Rpc ? (byte)0xFE : (byte)0xFD);
            return true;
        }
    }

    private async Task CallAsync(TdsRpc call, TdsWriter writer, CancellationToken ct)
    {
        var parameters = call.Parameters;
        server.Observe?.Invoke("call", call.Name ?? $"procedure {call.Number}");
        // A statement's handle goes back through the call's first parameter, after any rows.
        int? handle = null;
        switch (call.Procedure)
        {
            case TdsRpc.ExecuteSql:
                await RunAsync(Text(parameters, 0, "statement"), Values(parameters, 2, TdsRequests.DeclaredNames(Declarations(parameters))), writer, inProcedure: true, ct).ConfigureAwait(false);
                break;

            case TdsRpc.PrepareAndExecute:
            {
                var statement = Text(parameters, 2, "statement");
                var names = TdsRequests.DeclaredNames(Declarations(parameters));
                handle = Keep(new PreparedStatement(statement, names));
                await RunAsync(statement, Values(parameters, 3, names), writer, inProcedure: true, ct).ConfigureAwait(false);
                break;
            }

            case TdsRpc.Prepare:
                handle = Keep(new PreparedStatement(
                    Text(parameters, 2, "statement"), TdsRequests.DeclaredNames(Declarations(parameters))));
                break;

            case TdsRpc.Execute:
            {
                if (parameters.Count == 0 || parameters[0].Value is not int held || !_prepared.TryGetValue(held, out var statement))
                {
                    throw new TdsRefusal("The prepared statement's handle is not one this connection holds. Prepare the statement again.");
                }

                await RunAsync(statement.Text, Values(parameters, 1, statement.Names), writer, inProcedure: true, ct).ConfigureAwait(false);
                break;
            }

            case TdsRpc.Unprepare:
                if (parameters.Count > 0 && parameters[0].Value is int closing)
                {
                    _prepared.Remove(closing);
                }

                break;

            default:
            {
                var asked = new ProcedureCall(
                    call.Name is { } name ? ProcedureCall.NameOf(name) : $"number {call.Number}",
                    [.. parameters.Select(p => new ProcedureArgument(p.Name, p.Value))]);
                WriteAnswer(await SystemProcedures.CallAsync(asked, Asking, ct).ConfigureAwait(false), writer, inProcedure: true);
                break;
            }
        }

        writer.ReturnStatus(0);
        if (handle is { } issued)
        {
            writer.ReturnedInt(parameters[0].Name, issued);
        }

        writer.Done(TdsWriter.DoneFinal, token: 0xFE);
    }

    private int Keep(PreparedStatement statement)
    {
        if (_prepared.Count >= 256)
        {
            throw new TdsRefusal("This connection holds 256 prepared statements, the most it may. Close one first.");
        }

        var handle = _nextHandle++;
        _prepared[handle] = statement;
        server.Observe?.Invoke("prepare", statement.Text);
        return handle;
    }

    private static string Text(IReadOnlyList<TdsParameter> parameters, int at, string what) =>
        parameters.Count > at && parameters[at].Value is string text
            ? text
            : throw new TdsRefusal($"The procedure call carries no {what}.");

    /// <summary>What a call says its statement's parameters are, each as its name and its type; null when it says nothing.</summary>
    private static string? Declarations(IReadOnlyList<TdsParameter> parameters) =>
        parameters.Count > 1 ? parameters[1].Value as string : null;

    /// <summary>
    /// The values a call gives its statement's parameters, from the call's parameter at <paramref name="from"/>
    /// on. One that arrives without a name, as Microsoft's JDBC driver sends them all, is for the parameter
    /// declared in its place.
    /// </summary>
    private static IReadOnlyList<TdsParameter> Values(IReadOnlyList<TdsParameter> parameters, int from, IReadOnlyList<string> names)
    {
        var values = new List<TdsParameter>();
        for (var i = from; i < parameters.Count; i++)
        {
            var value = parameters[i];
            var place = i - from;
            values.Add(
                value.Name.Length > 0 ? value
                : place < names.Count ? value with { Name = names[place] }
                : throw new TdsRefusal($"The call gives value {place + 1} without a name, and declares {names.Count} parameters."));
        }

        return values;
    }

    /// <summary>A statement a client prepared: its text, and its parameters' names in the order they were declared.</summary>
    private sealed record PreparedStatement(string Text, IReadOnlyList<string> Names);

    /// <summary>Who asks what there is: this connection's caller, about the database it named.</summary>
    private CatalogSession Asking => new(server.Catalog, server.Options, _database, _subject, _context) { ParametersOf = ParametersOfAsync };

    private async Task<IReadOnlyList<Client.ParameterDescriptor>> ParametersOfAsync(string sql, CancellationToken ct)
    {
        sql = AfterSettings(sql, keep: false);
        var system = await SystemAsync(sql, ct).ConfigureAwait(false);
        system?.Caller.Enter();
        await using var connection = system?.Connect() ?? Connect();
        await using var command = Command(system?.Sql ?? sql, connection);
        return await command.DescribeParametersAsync(ct).ConfigureAwait(false);
    }

    /// <summary>A statement that reads SQL Server's own tables: its text as ChalkQL reads it, the engine that answers it, and whom for.</summary>
    private sealed record SystemRun(string Sql, ChalkDataSource Engine, SystemCaller Caller)
    {
        /// <summary>A connection to that engine. It has no policy, and no more in it than the caller may see.</summary>
        public ChalkConnection Connect()
        {
            var connection = Engine.CreateConnection();
            connection.Open();
            return connection;
        }
    }

    /// <summary>The statement as one that reads SQL Server's own tables; null when it is not, or the host has not asked for them.</summary>
    private async ValueTask<SystemRun?> SystemAsync(string sql, CancellationToken ct)
    {
        if (_system is null || server.SystemTables!.Read(sql, _database) is not { } text)
        {
            return null;
        }

        var (engine, rows) = await _system.ForAsync(_context, ct).ConfigureAwait(false);
        server.Observe?.Invoke("system", text);
        return new SystemRun(text, engine, new SystemCaller(rows, _subject, _windows, _database, server.Options));
    }

    /// <summary>A connection to the engine that runs statements as this connection's caller.</summary>
    private ChalkConnection Connect()
    {
        var connection = server.DataSource.CreateConnection();
        connection.Open();
        connection.Context = _context;
        return connection;
    }

    /// <summary>A command for a client's statement, whose names may begin with the database the client is connected to.</summary>
    private ChalkCommand Command(string sql, ChalkConnection connection) => new(sql, connection)
    {
        CommandTimeout = StatementSeconds,
        // Said only where the text has it, so that one plan serves clients that call the database different names.
        Database = sql.Contains(_database, StringComparison.OrdinalIgnoreCase) ? _database : null,
    };

    /// <summary>How long a statement may take, as a command counts it; 0 for no limit.</summary>
    private int StatementSeconds => server.Options.StatementTimeout is { } limit ? (int)Math.Max(1, Math.Ceiling(limit.TotalSeconds)) : 0;

    /// <summary>Says that a result's count of rows is one, unless the client asked not to be told.</summary>
    private ushort Counted => _settings.NoCount ? TdsWriter.DoneFinal : TdsWriter.DoneCount;

    /// <summary>Writes a result the endpoint made itself.</summary>
    private void WriteAnswer(CatalogAnswer answer, TdsWriter writer, bool inProcedure)
    {
        server.Observe?.Invoke("answered", answer.Name);
        TdsErrors.Log.CatalogAnswered(server.StatementLog, _subject, _connection!.Id, answer.Name);
        var (columns, batch) = answer.Build();
        using (batch)
        {
            TdsTypes.WriteColumns(writer, columns);
            var rows = Math.Min(batch.Length, _settings.RowLimit ?? int.MaxValue);
            for (var row = 0; row < rows; row++)
            {
                TdsTypes.WriteRow(writer, columns, batch, row);
            }

            if (inProcedure)
            {
                writer.Done((ushort)(TdsWriter.DoneMore | Counted), rows, token: 0xFF);
            }
            else
            {
                writer.Done(Counted, rows);
            }
        }
    }

    /// <summary>Runs one statement and writes its result: its columns, its rows as they are produced, and how many there were.</summary>
    private async Task RunAsync(string sql, IReadOnlyList<TdsParameter> values, TdsWriter writer, bool inProcedure, CancellationToken ct)
    {
        // What a statement gives, asked for without running it: its columns, and no rows.
        if (JdbcDriver.Described(sql) is { } described)
        {
            await RunAsync(AfterSettings(described, keep: false), values, CommandBehavior.SchemaOnly, writer, inProcedure, ct).ConfigureAwait(false);
            return;
        }

        if (inProcedure)
        {
            server.Observe?.Invoke("statement", sql);
        }

        var before = _settings;
        try
        {
            sql = AfterSettings(sql, keep: true);
            if (_settings.Read(sql, _database) is { } change)
            {
                Set(change, writer, inProcedure);
                return;
            }

            // What there is, the endpoint answers itself, whichever way the client asks.
            if (await CatalogAdapters.AnswerAsync(sql, values, Asking, ct).ConfigureAwait(false) is { } answer)
            {
                WriteAnswer(answer, writer, inProcedure);
                return;
            }

            await RunAsync(sql, values, CommandBehavior.Default, writer, inProcedure, ct).ConfigureAwait(false);
        }
        catch (ChalkException unread) when (unread.Code == ChalkErrorCodes.SqlSyntax)
        {
            // A text SQL Server cannot read it runs no part of, the settings before the mistake included.
            _settings = before;
            throw;
        }
        finally
        {
            if (inProcedure)
            {
                // What a call sets, SQL Server puts back when the call ends.
                _settings = before;
            }
        }
    }

    /// <summary>
    /// The statement in a text that begins with settings, as <c>SET NOCOUNT ON; SELECT 1</c> does, with nothing but
    /// spaces where they were, so that a message still says where in the client's text something is. Each setting is
    /// one this server takes, or the whole is refused.
    /// </summary>
    /// <param name="sql">What the client sent.</param>
    /// <param name="keep">Whether the connection goes on with them, and not only the statement is wanted.</param>
    private string AfterSettings(string sql, bool keep)
    {
        var settings = _settings;
        var taken = new List<SessionSettings.Change>();
        var begins = 0;
        while (SessionSettings.Before(sql, begins) is { } leading)
        {
            var change = settings.Read(leading.Setting, _database)
                ?? throw new TdsRefusal("A setting is not one this server takes, or not as it is written here.");
            taken.Add(change);
            settings = change.Settings;
            begins = leading.Next;
        }

        if (begins > 0)
        {
            sql = string.Create(sql.Length, (sql, begins), static (to, from) =>
            {
                from.sql.CopyTo(to);
                foreach (ref var c in to[..from.begins])
                {
                    c = char.IsWhiteSpace(c) ? c : ' ';
                }
            });
        }

        if (keep)
        {
            taken.ForEach(Took);
            _settings = settings;
        }

        return sql;
    }

    private void Took(SessionSettings.Change change)
    {
        server.Observe?.Invoke("setting", change.Name);
        TdsErrors.Log.SettingRead(server.StatementLog, _subject, _connection!.Id, change.Name);
    }

    /// <summary>Goes on with the settings a statement leaves the connection with. It has no rows to give.</summary>
    private void Set(SessionSettings.Change change, TdsWriter writer, bool inProcedure)
    {
        if (inProcedure && change.Settings != _settings)
        {
            // SQL Server puts such a setting back when the call ends, so it would limit nothing. One that leaves
            // things as they were, as USE does here with its one database, has nothing to put back.
            throw new TdsRefusal("A setting is a statement of its own here. Send it as text to run, and not as a prepared statement or one with parameters.");
        }

        Took(change);
        _settings = change.Settings;
        if (inProcedure)
        {
            writer.Done(TdsWriter.DoneMore, token: 0xFF);
        }
        else
        {
            writer.Done(TdsWriter.DoneFinal);
        }
    }

    /// <summary>
    /// Starts a statement. What is wrong with the statement is said first, and then which of its parameters was
    /// sent no value: the engine's own words for that are for a .NET host, and a client would not be given them.
    /// </summary>
    private static async Task<ChalkDataReader> ReadAsync(
        ChalkCommand command, StatementParameters uses, IReadOnlyList<TdsParameter> values, CommandBehavior behavior, CancellationToken ct)
    {
        try
        {
            return await command.ExecuteReaderAsync(behavior, ct).ConfigureAwait(false);
        }
        catch (ArgumentException) when (uses.Lacks(values) is { } lacks)
        {
            throw new TdsRefusal(lacks);
        }
    }

    private async Task RunAsync(
        string sql, IReadOnlyList<TdsParameter> values, CommandBehavior behavior, TdsWriter writer, bool inProcedure, CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        long rows = 0;
        string? redacted = null;
        long Elapsed() => (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        try
        {
            var system = await SystemAsync(sql, ct).ConfigureAwait(false);
            system?.Caller.Enter();
            await using var connection = system?.Connect() ?? Connect();
            await using var command = Command(system?.Sql ?? sql, connection);
            // SQL Server converts a parameter from the type it was sent as, and only a conversion needs to know it: a
            // statement with none is planned once, however its numbers are sent.
            var converts = sql.Contains("CAST", StringComparison.OrdinalIgnoreCase) || sql.Contains("CONVERT", StringComparison.OrdinalIgnoreCase);
            var uses = StatementParameters.Of(sql);
            foreach (var value in values.Where(uses.Takes))
            {
                command.Parameters.Add(new ChalkParameter(value.Name, value.Value) { ChalkType = converts ? value.Sent : null });
            }

            await using var reader = await ReadAsync(command, uses, values, behavior, ct).ConfigureAwait(false);
            redacted = reader.RedactedSql;
            var columns = reader.GetColumnSchema().Cast<ChalkDbColumn>()
                .Select(c => system is null ? TdsTypes.Column(c.ColumnName, c.ChalkType) : TdsTypes.SystemColumn(c.ColumnName, c.ChalkType))
                .ToList();
            TdsTypes.WriteColumns(writer, columns);
            // Past the client's own limit nothing more is read, and what the statement still has to do is stopped.
            var most = _settings.RowLimit ?? long.MaxValue;
            while (rows < most && await reader.ReadBatchAsync(ct).ConfigureAwait(false) is { } batch)
            {
                try
                {
                    TdsTypes.Check(columns, batch);
                    for (var row = 0; row < batch.Length && rows < most; row++)
                    {
                        try
                        {
                            TdsTypes.WriteRow(writer, columns, batch, row);
                        }
                        catch (Exception failure)
                        {
                            // Part of a row is written, and nothing a client could read can follow it.
                            throw new TdsStreamBroken(failure);
                        }

                        rows++;
                        if (writer.Buffer.WrittenCount >= _transport.PacketSize)
                        {
                            // The socket's back-pressure is the reader's pace. A packet once begun is finished,
                            // so that a cancel never leaves half a packet behind.
                            await _transport.WriteResponseAsync(writer.Buffer, final: false, CancellationToken.None).ConfigureAwait(false);
                            ct.ThrowIfCancellationRequested();
                        }
                    }
                }
                finally
                {
                    batch.Dispose();
                }
            }

            if (inProcedure)
            {
                writer.Done((ushort)(TdsWriter.DoneMore | Counted), rows, token: 0xFF);
            }
            else
            {
                writer.Done(Counted, rows);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (server.StatementLog.IsEnabled(LogLevel.Information))
            {
                TdsErrors.Log.StatementStopped(
                    server.StatementLog, _subject, _connection!.Id, Elapsed(), rows, redacted ?? await server.RedactedAsync(sql).ConfigureAwait(false));
            }

            throw;
        }
        catch (Exception failure)
        {
            if (server.StatementLog.IsEnabled(LogLevel.Warning))
            {
                // The code and not the message, which can quote a value the statement holds.
                TdsErrors.Log.StatementFailed(
                    server.StatementLog, _subject, _connection!.Id, (failure as ChalkException)?.Code ?? failure.GetType().Name,
                    Elapsed(), redacted ?? await server.RedactedAsync(sql).ConfigureAwait(false));
            }

            throw;
        }

        if (server.StatementLog.IsEnabled(LogLevel.Information))
        {
            TdsErrors.Log.StatementRan(
                server.StatementLog, _subject, _connection!.Id, rows, Elapsed(), redacted ?? await server.RedactedAsync(sql).ConfigureAwait(false));
        }
    }
}

/// <summary>A row failed part-way through being written: the response cannot go on, and the connection is closed.</summary>
internal sealed class TdsStreamBroken(Exception inner) : Exception("A row could not be written.", inner);
