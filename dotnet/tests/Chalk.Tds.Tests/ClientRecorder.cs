using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Sources;
using Chalk.Sources.Poco;
using static Chalk.Tds.Tests.Desk;

namespace Chalk.Tds.Tests;

/// <summary>
/// Serves the endpoint on 127.0.0.1 for a person to point a client at, Excel above all, and writes down
/// every request the client sends and every failure it is sent back: how the statements a client's SQL
/// Server connector sends by itself are learnt, so that the endpoint answers them as recorded and none is
/// guessed.
/// </summary>
/// <remarks>
/// <para>
/// Runs only when <c>CHALK_TDS_RECORD</c> names a folder. The folder is given <c>user.txt</c> and
/// <c>key.txt</c>, the user name and a key made for it on the first run and kept for the next, so that a
/// client which remembers them connects again; <c>requests.log</c>, one line per login, request and failure;
/// <c>statements</c>, each distinct statement exactly as it arrived, in a file named by its digest; and
/// <c>host.log</c>, the host's own log. No password is written anywhere but <c>key.txt</c>.
/// </para>
/// <para>
/// It listens on the port <c>CHALK_TDS_RECORD_PORT</c> names, 14330 without one, until a file named
/// <c>stop</c> appears in the folder or <c>CHALK_TDS_RECORD_MINUTES</c> pass, 30 without it.
/// </para>
/// <para>
/// <c>CHALK_TDS_RECORD_DATA=catalog</c> serves two schemas with keys, relations and indexes, and more rows than a
/// tool shows at first, for a client that browses what there is. <c>policy</c> serves the same under an access policy,
/// to the users <c>ann</c> and <c>bob</c>, with the one key: see <see cref="PolicyAsync"/>.
/// <c>CHALK_TDS_SYSTEM_TABLES=1</c> gives them SQL Server's own tables too.
/// </para>
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed class ClientRecorder(SharedSidecar sidecar)
{
    public const string User = "excel@example.com";

    [Fact]
    public async Task Serve_and_record_what_a_client_sends()
    {
        var folder = Environment.GetEnvironmentVariable("CHALK_TDS_RECORD");
        Assert.SkipWhen(string.IsNullOrEmpty(folder), "Recording runs only when CHALK_TDS_RECORD names a folder.");
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Directory.CreateDirectory(folder!);
        var port = int.Parse(Environment.GetEnvironmentVariable("CHALK_TDS_RECORD_PORT") ?? "14330", CultureInfo.InvariantCulture);
        var minutes = double.Parse(Environment.GetEnvironmentVariable("CHALK_TDS_RECORD_MINUTES") ?? "30", CultureInfo.InvariantCulture);
        var key = KeyIn(folder!);
        var requests = Path.Combine(folder!, "requests.log");
        var stop = Path.Combine(folder!, "stop");
        File.Delete(stop);

        var data = Environment.GetEnvironmentVariable("CHALK_TDS_RECORD_DATA");
        await using var engine = data is "catalog" or "policy" ? await CatalogEngineAsync(sidecar, 1_000) : await TradesAsync();
        await using var host = data == "policy"
            ? await TdsHost.StartAsync(await PolicyAsync(engine), attempt => Login(attempt, ContextOf), port)
            : await TdsHost.StartAsync(engine, attempt => Login(attempt, user => user == User ? RequestContext.Empty : null), port: port);
        TdsLoginResult Login(TdsLoginAttempt attempt, Func<string, RequestContext?> contextOf)
        {
            var context = contextOf(attempt.UserName);
            var accepted = context is not null && CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(attempt.Password), Encoding.UTF8.GetBytes(key));
            Append(requests, "login", $"{(accepted ? "accepted" : "refused")} user={attempt.UserName} server={attempt.ServerName} "
                + $"tls-server-name={attempt.TlsServerName ?? "(none)"} database={attempt.Database} application={attempt.Application}");
            return accepted
                ? TdsLoginResult.Accept(attempt.UserName == User ? "excel" : attempt.UserName, context)
                : TdsLoginResult.Refuse("The user name or connection key was not accepted.");
        }

        Append(requests, "listening", $"127.0.0.1,{port} for {minutes} minutes");

        var until = DateTime.UtcNow.AddMinutes(minutes);
        var written = 0;
        var logged = 0;
        while (DateTime.UtcNow < until && !File.Exists(stop))
        {
            foreach (var (kind, text) in host.Requests.Skip(written).ToList())
            {
                Append(requests, kind, text);
                written++;
                if (kind is "batch" or "statement")
                {
                    // The statement exactly as it arrived, line endings and all: the log above reflows it.
                    var statements = Directory.CreateDirectory(Path.Combine(folder!, "statements")).FullName;
                    var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12];
                    var file = Path.Combine(statements, $"{kind}-{digest}.sql");
                    if (!File.Exists(file))
                    {
                        await File.WriteAllTextAsync(file, text, Ct);
                    }
                }
            }

            var lines = host.Log.Lines;
            if (lines.Count > logged)
            {
                await File.AppendAllLinesAsync(
                    Path.Combine(folder!, "host.log"), lines.Skip(logged).Select(l => $"{l.Category} {l.Level}: {l.Text}"), Ct);
                logged = lines.Count;
            }

            await Task.Delay(200, Ct);
        }

        Append(requests, "stopped", File.Exists(stop) ? "asked to" : "time is up");
    }

    /// <summary>
    /// Each of the two sees the trades in one currency, their price masked and their bytes not at all, and the price of a
    /// fill for aggregates only. The currencies are Ann's alone, so that the relation to them is too.
    /// </summary>
    private static async Task<EntitledEngine> PolicyAsync(ChalkEngine engine)
    {
        const string Theirs = "\"Symbol\" = @ctx.symbol";
        const string Leads = "@ctx.lead";
        int Column(string table, string column) => engine.Catalog.Schemas[0].FindTable(table)!.Columns.ToList().FindIndex(c => c.Name == column);
        await engine.RefreshAsync(
            refresh => refresh
                .Entitle(RefreshTarget.Table("main", "trades"), new()
                {
                    RowPredicate = Theirs,
                    Columns =
                    [
                        new ColumnEntitlementDescriptor { Column = Column("trades", "Price"), Mask = "0", Rules = [new DisclosureRule { When = Theirs, Then = Disclosure.Masked }] },
                        new ColumnEntitlementDescriptor { Column = Column("trades", "Blob") },
                    ],
                })
                .Entitle(RefreshTarget.Table("main", "fills"), new()
                {
                    Columns =
                    [
                        new ColumnEntitlementDescriptor
                        {
                            Column = Column("fills", "Price"), Otherwise = Disclosure.AggregateOnly, AggregateOnlyFunctions = ["COUNT", "SUM", "SUM0"], MinGroupSize = 1,
                        },
                    ],
                })
                .Entitle(RefreshTarget.Table("main", "currencies"), new()
                {
                    Columns = [.. new[] { 0, 1 }.Select(c => new ColumnEntitlementDescriptor { Column = c, Rules = [new DisclosureRule { When = Leads, Then = Disclosure.Full }] })],
                }),
            Ct);
        return engine.WithEntitlements();
    }

    private static RequestContext? ContextOf(string user) => user switch
    {
        "ann" => RequestContext.Empty.With("symbol", "JPY").With("lead", true),
        "bob" => RequestContext.Empty.With("symbol", "GBP").With("lead", false),
        _ => null,
    };

    private async Task<ChalkEngine> TradesAsync()
    {
        var source = new PocoSourceBuilder("main")
            .AddTable("trades", Trades(200), t => t.UniqueKey(x => x.Id))
            .AddTable("currencies", Currencies, t => t.UniqueKey(x => x.Code))
            .Build();
        return await ChalkEngine.CreateAsync(new ChalkEngineOptions { Sources = [source], Planner = sidecar.CreatePlanner() }, Ct);
    }

    public sealed record Currency(string Code, string Name);

    private static readonly Currency[] Currencies = [new("EUR", "Euro"), new("GBP", "Pound sterling"), new("JPY", "Yen"), new("CHF", "Swiss franc")];

    /// <summary>The folder's key: made on the first run, readable by its owner alone, and kept.</summary>
    private static string KeyIn(string folder)
    {
        var file = Path.Combine(folder, "key.txt");
        if (!File.Exists(file))
        {
            File.WriteAllText(Path.Combine(folder, "user.txt"), User);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using var stream = new FileStream(file, options);
            stream.Write(Encoding.UTF8.GetBytes(
                "cqk_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_')));
        }

        return File.ReadAllText(file).Trim();
    }

    private static void Append(string file, string kind, string text) =>
        File.AppendAllText(
            file,
            $"{DateTime.UtcNow:HH:mm:ss.fff} {kind}: {text.ReplaceLineEndings("\n    ")}{Environment.NewLine}");
}
