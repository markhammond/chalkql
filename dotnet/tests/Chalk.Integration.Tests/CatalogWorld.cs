using System.Data;
using System.Data.Common;
using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.TestKit;
using Microsoft.Data.Sqlite;
using Npgsql;
using CatalogContext = Chalk.Catalog.CatalogContext;
using CrossSourceJoinPolicy = Chalk.Catalog.CrossSourceJoinPolicy;
using Disclosure = Chalk.Entitlements.Disclosure;
using JoinStrategy = Chalk.Catalog.JoinStrategy;
using SourceCapabilities = Chalk.Catalog.SourceCapabilities;
using SourcePairRule = Chalk.Catalog.SourcePairRule;

namespace Chalk.Integration.Tests;

/// <summary>One database of a <see cref="CatalogWorld"/>: what it holds, says of itself and permits.</summary>
internal sealed record WorldDatabase(string Script)
{
    /// <summary>Its tables' policies, by table.</summary>
    public IReadOnlyDictionary<string, TableEntitlementDescriptor> Policies { get; init; } =
        new Dictionary<string, TableEntitlementDescriptor>();

    /// <summary>How its tables are registered: found, with exact row counts, where nothing says otherwise.</summary>
    public Func<AdoSourceBuilder, AdoSourceBuilder> Tables { get; init; } =
        source => source.RowCounts(AdoSourceBuilder.RowCountMode.Exact).DiscoverTables();

    /// <summary>What it can be asked to do.</summary>
    public SourceCapabilities? Capabilities { get; init; }

    /// <summary>A source to use in the database's place, which nothing records.</summary>
    public Func<ISourceRuntime>? Instead { get; init; }

    public WorldDatabase With(string table, TableEntitlementDescriptor? policy)
    {
        var policies = new Dictionary<string, TableEntitlementDescriptor>(Policies);
        policies.Remove(table);
        if (policy is not null)
        {
            policies[table] = policy;
        }

        return this with { Policies = policies };
    }
}

/// <summary>
/// Three databases, one to a catalog or all in one: <c>db</c> in <c>east</c>, <c>other</c> in
/// <c>west</c> and <c>own</c> in <c>south</c>. The caller sees the members of its <c>tenants</c>, which
/// only <c>east</c>'s policies name, and the firms of its <c>cities</c>, which only <c>west</c>'s do.
/// </summary>
internal sealed record CatalogWorld
{
    public const string Many = "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 4000)";

    /// <summary>The caller's names come with the run, not when the statement is prepared.</summary>
    public bool AtRun { get; init; }

    public JoinStrategy Way { get; init; }

    public long LocalJoinMaxRows { get; init; }

    /// <summary>The engine's own policy, in place of one made of <see cref="Way"/> and the limit.</summary>
    public CrossSourceJoinPolicy? OfTheEngine { get; init; }

    /// <summary>What each statement says of its joins itself, in place of the engine's own policy.</summary>
    public CrossSourceJoinPolicy? OfTheStatement { get; init; }

    /// <summary>What ends the search for each statement's plan early.</summary>
    public PlanningOptions? Planning { get; init; }

    /// <summary>What is said of a statement whose answer its order leaves open.</summary>
    public TotalOrderingPolicy TotalOrdering { get; init; } = new PrepareOptions().TotalOrdering;

    /// <summary>The most memory one execution may hold.</summary>
    public long? MaxBytes { get; init; }

    public bool Apart { get; init; } = true;

    /// <summary>Where they aren't apart, the one catalog all are in is a list of one, with a name.</summary>
    public bool Named { get; init; }

    /// <summary><c>own</c> is in <c>east</c> too, which then has two databases.</summary>
    public bool Together { get; init; }

    public EntitlementsOptions? Options { get; init; }

    public bool Reference { get; init; }

    /// <summary>How much a database is asked to do: nothing by the reference executor and all it can by the other, unless said.</summary>
    public PushdownLevel? Pushdown { get; init; }

    public RequestContext Caller { get; init; } = CallerOf(["acme", "apex"], ["Rome", "Bern", "x"]);

    public WorldDatabase Db { get; init; } = new WorldDatabase(
        $"""
        CREATE TABLE near(name VARCHAR(10) NOT NULL PRIMARY KEY, city VARCHAR(10), code VARCHAR(10));
        INSERT INTO near {Many} SELECT 'f' || i, 'x', 'F' || i FROM n;
        INSERT INTO near VALUES ('acme','Rome','ACME'),('apex','Bern','APEX'),('rival','Oslo','RIVAL');
        CREATE TABLE members(id INTEGER NOT NULL PRIMARY KEY, company VARCHAR(10) NOT NULL, note VARCHAR(20), qty INTEGER, at INTEGER NOT NULL);
        INSERT INTO members VALUES (1,'rival','n1',9,1),(2,'acme','m2',NULL,2),(3,'apex','A3',7,3),(4,'acme','n4',5,4);
        CREATE TABLE teams(id INTEGER NOT NULL PRIMARY KEY, company VARCHAR(10) NOT NULL, label VARCHAR(10));
        INSERT INTO teams VALUES (1,'rival','green'),(2,'acme','red'),(3,'apex','blue');
        CREATE TABLE staff(id INTEGER NOT NULL PRIMARY KEY, company VARCHAR(10) NOT NULL, label VARCHAR(10));
        INSERT INTO staff VALUES (1,'rival','s1'),(2,'acme','s2'),(3,'acme','s3'),(4,'apex','s4');
        """)
    {
        Policies = new Dictionary<string, TableEntitlementDescriptor>
        {
            ["members"] = Members("company IN (@ctx.tenants)"),
            ["staff"] = new() { RowPredicate = "company IN (@ctx.tenants)" },
        },
    };

    public WorldDatabase Other { get; init; } = new WorldDatabase(
        $"""
        CREATE TABLE firms(name VARCHAR(10) NOT NULL PRIMARY KEY, city VARCHAR(10), code VARCHAR(10), rank INTEGER NOT NULL);
        INSERT INTO firms {Many} SELECT 'f' || i, 'x', 'F' || i, i FROM n;
        INSERT INTO firms VALUES ('acme','Rome','ACME',1),('apex','Bern','APEX',2),('rival','Oslo','RIVAL',3);
        CREATE TABLE visits(id INTEGER NOT NULL PRIMARY KEY, member INTEGER NOT NULL, firm VARCHAR(10), fee INTEGER);
        INSERT INTO visits {Many} SELECT i, i, CASE WHEN i < 3 THEN 'acme' WHEN i < 9 THEN 'apex' ELSE 'rival' END, i * 10 FROM n;
        """)
    {
        Policies = new Dictionary<string, TableEntitlementDescriptor>
        {
            ["firms"] = Firms("city IN (@ctx.cities)"),
        },
    };

    public WorldDatabase Own { get; init; } = new(
        """
        CREATE TABLE links(company VARCHAR(10) NOT NULL, label VARCHAR(10));
        INSERT INTO links VALUES ('rival','x'),('acme','red'),('apex','y');
        """);

    /// <summary>The same databases, where every column may be NULL.</summary>
    public CatalogWorld Loosened()
    {
        return this with { Db = Loose(Db), Other = Loose(Other), Own = Loose(Own) };

        static WorldDatabase Loose(WorldDatabase database) =>
            database with { Script = database.Script.Replace(" NOT NULL", string.Empty, StringComparison.Ordinal) };
    }

    /// <summary>
    /// The members <paramref name="admits"/> lets in, whose note is shown whole to acme alone and by
    /// its first letter to the rest, and whose quantity shows in groups of two or more.
    /// </summary>
    public static TableEntitlementDescriptor Members(string admits) => new()
    {
        RowPredicate = admits,
        Columns =
        [
            new()
            {
                Column = 2,
                Rules =
                [
                    new() { When = $"company = 'acme' AND ({admits})", Then = Disclosure.Full },
                    new() { When = admits, Then = Disclosure.Masked },
                ],
                Mask = "SUBSTRING(note, 1, 1)",
            },
            new() { Column = 3, Rules = [new() { When = admits, Then = Disclosure.AggregateOnly }], AggregateOnlyFunctions = ["SUM", "AVG", "COUNT"], MinGroupSize = 2 },
        ],
    };

    /// <summary>The firms <paramref name="admits"/> lets in, whose code is shown by its first letter.</summary>
    public static TableEntitlementDescriptor Firms(string admits) => new()
    {
        RowPredicate = admits,
        Columns = [new() { Column = 2, Rules = [new() { When = admits, Then = Disclosure.Masked }], Mask = "SUBSTRING(code, 1, 1)" }],
    };

    public static RequestContext CallerOf(string[] tenants, string[] cities, int foldMaxRows = RequestContext.DefaultFoldMaxRows) => new()
    {
        Lists = new Dictionary<string, ContextRelation>
        {
            ["tenants"] = Names(tenants),
            ["cities"] = Names(cities),
        },
        FoldMaxRows = foldMaxRows,
    };

    /// <summary>A list of names, of a type an empty one has too.</summary>
    private static ContextRelation Names(string[] names) => new()
    {
        Columns = ["name"], Rows = [.. names.Select(name => (IReadOnlyList<object?>)[name])], ColumnTypes = [ChalkType.String()],
    };

    /// <summary>A PostgreSQL server to keep the databases in, where they aren't SQLite's.</summary>
    public PostgresFixture? Postgres { get; init; }

    /// <summary>All SQLite, or another database, can do, and masks sent to it where a table allows.</summary>
    public static SourceCapabilities Everything(DialectProfileDescriptor? dialect = null)
    {
        var all = AdoCapabilities.For(dialect ?? DialectProfiles.Sqlite, maxInList: 200);
        return new()
        {
            QueryLanguage = all.QueryLanguage,
            PushablePredicates = all.PushablePredicates,
            PushableFunctions = all.PushableFunctions,
            PushableAggregates = all.PushableAggregates,
            SupportsProject = all.SupportsProject,
            SupportsSort = all.SupportsSort,
            SupportsLimit = all.SupportsLimit,
            SupportsOffset = all.SupportsOffset,
            SupportsDistinct = all.SupportsDistinct,
            SupportsGroupBy = all.SupportsGroupBy,
            SupportsHaving = all.SupportsHaving,
            SupportsInnerJoin = all.SupportsInnerJoin,
            SupportsOuterJoin = all.SupportsOuterJoin,
            SupportsSemiAntiJoin = all.SupportsSemiAntiJoin,
            SupportsParameters = all.SupportsParameters,
            SupportsValuesJoin = all.SupportsValuesJoin,
            SupportsRowValueInList = all.SupportsRowValueInList,
            SupportsCase = all.SupportsCase,
            MaxInList = all.MaxInList,
            SupportsMaskPushdown = true,
        };
    }

    /// <summary>The catalog <paramref name="database"/> is in, which is what another may not hear of.</summary>
    public string CatalogOf(string database) =>
        !Apart ? database : database switch { "db" => "east", "other" => "west", _ => Together ? "east" : "south" };

    /// <summary>The engine this describes, and what its databases are asked from then on.</summary>
    public async Task<RunningWorld> StartAsync(IQueryPlanner planner)
    {
        var databases = new List<SqliteConnection>();
        var connections = new Dictionary<string, Func<DbConnection>>();
        var asked = new Dictionary<string, List<string>>();
        var unreachable = new HashSet<string>();

        ISourceRuntime Open(string id, WorldDatabase database)
        {
            var log = asked[id] = [];
            if (database.Instead is { } instead)
            {
                return instead();
            }

            Func<DbConnection> connect;
            if (Postgres is null)
            {
                var text = $"Data Source=catalog-world-{id}-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
                var held = new SqliteConnection(text);
                held.Open();
                databases.Add(held);
                connect = () => new SqliteConnection(text);
            }
            else
            {
                // Without a pool, which would keep a connection open after the test, and with its
                // tables in the schema of the source's name, where a table named alone is looked for.
                var text = Postgres.CreateDatabase($"catalog_world_{id}_{Guid.NewGuid():N}"[..40]) + $";Pooling=false;Search Path={id}";
                connect = () => new NpgsqlConnection(text);
            }

            connections[id] = connect;
            using (var setup = connect())
            {
                setup.Open();
                using var create = setup.CreateCommand();
                create.CommandText = Postgres is null ? database.Script : $"CREATE SCHEMA {id}; {database.Script}";
                create.ExecuteNonQuery();
            }

            var dialect = Postgres is null ? DialectProfiles.Sqlite : DialectProfiles.PostgreSql;
            var source = database.Tables(
                new AdoSourceBuilder(id, () => new AskedConnection(connect(), log, () => !unreachable.Contains(id)), id)
                    .Dialect(dialect)
                    .Capabilities(database.Capabilities ?? Everything(dialect)));
            foreach (var (table, policy) in database.Policies)
            {
                source = source.Entitlement(table, policy);
            }

            return source.Build();
        }

        ISourceRuntime[] sources = [Open("db", Db), Open("other", Other), Open("own", Own)];
        var engine = await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = "catalog-world",
                Sources = Apart || Named ? [] : sources,
                Catalogs = Apart
                    ? [.. sources.GroupBy(s => CatalogOf(s.SourceId)).Select(c => new ChalkCatalog(c.Key, [.. c]))]
                    : Named ? [new ChalkCatalog("all", sources)] : [],
                Planner = planner,
                Execution = new ExecutionOptions
                {
                    Engine = Reference ? ExecutionEngine.Reference : ExecutionEngine.Vectorised,
                    Arena = new ArenaOptions { MaxBytes = MaxBytes },
                },
                JoinPolicy = new Preferring(OfTheEngine, Way, LocalJoinMaxRows),
            },
            TestContext.Current.CancellationToken);
        return new RunningWorld(this, engine, databases, connections, asked, unreachable);
    }

    private sealed class Preferring(CrossSourceJoinPolicy? given, JoinStrategy way, long localJoinMaxRows) : ICrossSourceJoinPolicy
    {
        public CrossSourceJoinPolicy Build(CatalogContext catalog) => given ?? new()
        {
            Pairs = way == JoinStrategy.Unspecified ? [] : [new SourcePairRule { Preferred = way }],
            LocalJoinMaxRows = localJoinMaxRows,
        };
    }
}

/// <summary>What one statement came to: its rows, or why it was refused, and what each database was asked for it.</summary>
internal sealed record WorldAnswer(
    IReadOnlyList<string> Rows, Exception? Refused, IReadOnlyDictionary<string, string> Asked, EntitledQuery? Prepared);

/// <summary>A <see cref="CatalogWorld"/> at work.</summary>
internal sealed class RunningWorld(
    CatalogWorld world,
    ChalkEngine engine,
    List<SqliteConnection> databases,
    Dictionary<string, Func<DbConnection>> connections,
    Dictionary<string, List<string>> asked,
    HashSet<string> unreachable)
    : IAsyncDisposable
{
    public ChalkEngine Engine => engine;

    /// <summary>From here on no connection to <paramref name="database"/> can be made.</summary>
    public void Unreach(string database) => unreachable.Add(database);

    /// <summary>From here on a connection to it can be made again.</summary>
    public void Reach(string database) => unreachable.Remove(database);

    /// <summary>What each database has been asked since the last statement or the last call of this.</summary>
    public IReadOnlyDictionary<string, string> Asked()
    {
        var since = asked.ToDictionary(a => a.Key, a => string.Join('\n', a.Value));
        foreach (var log in asked.Values)
        {
            log.Clear();
        }

        return since;
    }

    /// <summary>Changes what a database holds, past the engine.</summary>
    public async Task ChangeAsync(string database, string script)
    {
        await using var connection = connections[database]();
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = script;
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    public async Task<EntitledQuery> PrepareAsync(string sql) =>
        await engine.WithEntitlements(world.Options)
            .PrepareAsync(
                sql,
                world.AtRun ? world.Caller.Shape() : world.Caller,
                new PrepareOptions
                {
                    Pushdown = world.Pushdown ?? (world.Reference ? PushdownLevel.None : PushdownLevel.Full),
                    JoinPolicy = world.OfTheStatement,
                    Planning = world.Planning,
                    TotalOrdering = world.TotalOrdering,
                },
                TestContext.Current.CancellationToken);

    /// <summary>Prepares and runs <paramref name="sql"/>; its rows are in order of their text.</summary>
    public Task<WorldAnswer> AskAsync(string sql, params object?[] parameters) => AskAsync(() => PrepareAsync(sql), parameters);

    /// <summary>Runs a statement already prepared.</summary>
    public Task<WorldAnswer> AskAsync(EntitledQuery prepared, params object?[] parameters) =>
        AskAsync(() => Task.FromResult(prepared), parameters);

    /// <summary>Runs a statement already prepared with the values <paramref name="caller"/> has for it.</summary>
    public Task<WorldAnswer> RunAsync(EntitledQuery prepared, RequestContext caller) =>
        AskAsync(() => Task.FromResult(prepared), [], caller);

    private async Task<WorldAnswer> AskAsync(Func<Task<EntitledQuery>> prepare, object?[] parameters, RequestContext? caller = null)
    {
        caller ??= world.AtRun ? world.Caller : null;
        var ct = TestContext.Current.CancellationToken;
        foreach (var log in asked.Values)
        {
            log.Clear();
        }

        var rows = new List<string>();
        Exception? refused = null;
        EntitledQuery? statement = null;
        try
        {
            var prepared = statement = await prepare();
            await using var run = caller is not null
                ? await engine.ExecuteAsync(prepared, caller, parameters, ct: ct)
                : await engine.ExecuteAsync(prepared.Query, parameters, ct: ct);
            await foreach (var batch in run.Batches)
            {
                using (batch)
                {
                    rows.AddRange(BatchReader.ToRows(batch).Select(row => string.Join('|', row.Select(Text))));
                }
            }
        }
        catch (Exception thrown) when (thrown is not OperationCanceledException)
        {
            refused = thrown;
        }

        return new WorldAnswer(
            [.. rows.Order(StringComparer.Ordinal)],
            refused,
            asked.ToDictionary(a => a.Key, a => string.Join('\n', a.Value)),
            statement);
    }

    private static string Text(object? value) => Convert.ToString(value ?? "NULL", CultureInfo.InvariantCulture)!;

    public async ValueTask DisposeAsync()
    {
        await engine.DisposeAsync();
        databases.ForEach(database => database.Dispose());
    }
}

/// <summary>A connection that notes every query run on it, with the values bound to it.</summary>
internal sealed class AskedConnection(DbConnection inner, List<string> log, Func<bool>? reachable = null) : DbConnection
{
    [System.Diagnostics.CodeAnalysis.AllowNull]
    public override string ConnectionString { get => inner.ConnectionString; set => inner.ConnectionString = value; }

    public override string Database => inner.Database;

    public override string DataSource => inner.DataSource;

    public override string ServerVersion => inner.ServerVersion;

    public override ConnectionState State => inner.State;

    public override void ChangeDatabase(string databaseName) => inner.ChangeDatabase(databaseName);

    public override void Close() => inner.Close();

    public override void Open()
    {
        if (reachable is not null && !reachable())
        {
            throw new SqliteException("unable to open database file", 14);
        }

        inner.Open();
    }

    public override DataTable GetSchema() => inner.GetSchema();

    public override DataTable GetSchema(string collectionName) => inner.GetSchema(collectionName);

    public override DataTable GetSchema(string collectionName, string?[] restrictionValues) =>
        inner.GetSchema(collectionName, restrictionValues);

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => inner.BeginTransaction(isolationLevel);

    protected override DbCommand CreateDbCommand() => new Asked(inner.CreateCommand(), this, log);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    private sealed class Asked(DbCommand inner, DbConnection owner, List<string> log) : DbCommand
    {
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string CommandText { get => inner.CommandText; set => inner.CommandText = value; }

        public override int CommandTimeout { get => inner.CommandTimeout; set => inner.CommandTimeout = value; }

        public override CommandType CommandType { get => inner.CommandType; set => inner.CommandType = value; }

        public override bool DesignTimeVisible { get => inner.DesignTimeVisible; set => inner.DesignTimeVisible = value; }

        public override UpdateRowSource UpdatedRowSource { get => inner.UpdatedRowSource; set => inner.UpdatedRowSource = value; }

        protected override DbConnection? DbConnection { get; set; } = owner;

        protected override DbParameterCollection DbParameterCollection => inner.Parameters;

        protected override DbTransaction? DbTransaction { get => inner.Transaction; set => inner.Transaction = value; }

        public override void Cancel() => inner.Cancel();

        public override int ExecuteNonQuery()
        {
            Note();
            return inner.ExecuteNonQuery();
        }

        public override object? ExecuteScalar()
        {
            Note();
            return inner.ExecuteScalar();
        }

        public override void Prepare() => inner.Prepare();

        protected override DbParameter CreateDbParameter() => inner.CreateParameter();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            Note();
            return inner.ExecuteReader(behavior);
        }

        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken ct)
        {
            Note();
            return inner.ExecuteReaderAsync(behavior, ct);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        private void Note()
        {
            var bound = inner.Parameters.Cast<DbParameter>()
                .Select(p => $"{p.ParameterName}:{p.DbType}={Convert.ToString(p.Value, CultureInfo.InvariantCulture)}");
            lock (log)
            {
                log.Add($"{inner.CommandText} [{string.Join(", ", bound)}]");
            }
        }
    }
}
