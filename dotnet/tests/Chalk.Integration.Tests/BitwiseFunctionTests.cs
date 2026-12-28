using System.Data.Common;
using System.Globalization;
using Chalk.Arrow;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.EntityFrameworkCore;
using Chalk.Entitlements;
using Chalk.Execution;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.DuckDb;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Chalk.Integration.Tests;

/// <summary>
/// <c>BITAND</c>, <c>BITOR</c>, <c>BITXOR</c> and <c>BITNOT</c> over whole numbers: the same answers from
/// .NET objects, under each executor, and from SQLite, DuckDB and PostgreSQL, which are sent their own
/// operators. In every clause, with parameters, in a policy, through ADO.NET and through EF Core.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class BitwiseFunctionTests(SharedSidecar sidecar, SharedPostgres postgres) : IDisposable
{
    [Flags]
    public enum Rights
    {
        None = 0,
        Read = 1,
        Write = 2,
        Share = 4,
    }

    public sealed class User
    {
        public int Id { get; init; }

        public short? Small { get; init; }

        public Rights? Flags { get; init; }

        public long? Big { get; init; }

        public string? Email { get; init; }
    }

    private sealed record Row(int Id, short? Small, int? Flags, long? Big, string? Email);

    private static readonly Row[] Rows =
    [
        new(1, 1, 1, 1, "a@x"),
        new(2, -7, 4, -7, "b@x"),
        new(3, 5, 5, 4294967296, "c@x"),
        new(4, 0, 0, 0, null),
        new(5, 32767, 7, 9223372036854775807, "e@x"),
        new(6, -32768, -1, -9223372036854775807, "f@x"),
        new(7, null, null, null, "g@x"),
    ];

    private static readonly string Table =
        "CREATE TABLE users(id INTEGER NOT NULL PRIMARY KEY, small SMALLINT, flags INTEGER, big BIGINT, email VARCHAR(20));"
        + string.Concat(Rows.Select(r => string.Create(
            CultureInfo.InvariantCulture,
            $"INSERT INTO users VALUES ({r.Id}, {Text(r.Small)}, {Text(r.Flags)}, {Text(r.Big)}, {(r.Email is null ? "NULL" : $"'{r.Email}'")});")));

    private static int _databases;
    private readonly List<string> _files = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Places => ["poco", "poco-reference", "sqlite", "duckdb", "postgresql"];

    public void Dispose() => _files.ForEach(File.Delete);

    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_selected_value_is_what_csharp_works_out(string place)
    {
        await using var engine = await EngineAsync(place);
        foreach (var (call, expected) in new (string, Func<Row, long?>)[]
        {
            ("BITAND(flags, 4)", r => r.Flags & 4),
            ("BITOR(flags, 4)", r => r.Flags | 4),
            ("BITXOR(flags, 4)", r => r.Flags ^ 4),
            ("BITNOT(flags)", r => ~r.Flags),
            ("BITAND(big, -2)", r => r.Big & -2),
            ("BITXOR(big, 9223372036854775807)", r => r.Big ^ 9223372036854775807),
            ("BITNOT(big)", r => ~r.Big),

            // Two types: the answer is of the wider, and a narrow negative keeps its sign.
            ("BITAND(small, 4)", r => r.Small & 4),
            ("BITOR(small, 65536)", r => (int?)r.Small | 65536),
            ("BITAND(small, flags)", r => r.Small & r.Flags),
            ("BITOR(small, big)", r => (long?)r.Small | r.Big),
            ("BITXOR(big, flags)", r => r.Big ^ r.Flags),
            ("BITNOT(small)", r => (short?)~r.Small),

            // One inside another, and inside other functions.
            ("BITAND(BITOR(flags, 1), BITNOT(small))", r => (r.Flags | 1) & ~(int?)r.Small),
            ("BITAND(flags, 4) + BITAND(id, 1) * 2", r => (r.Flags & 4) + ((r.Id & 1) * 2)),
            ("BITAND(id + 1, id * 2)", r => (r.Id + 1) & (r.Id * 2)),
            ("COALESCE(BITAND(flags, 4), -1)", r => (r.Flags & 4) ?? -1),
            ("BITAND(flags, NULL)", _ => null),
            ("BITXOR(6, 12)", _ => 10),
        })
        {
            var values = await ValuesAsync(engine, $"SELECT id, {call} AS b FROM users");

            Assert.Equal((call, string.Join(" ", Rows.Select(r => Text(expected(r))))), (call, values));
        }
    }

    /// <summary>In every clause a statement has, and the database is asked to do the work where it can.</summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task Every_clause_takes_one(string place)
    {
        await using var engine = await EngineAsync(place);
        foreach (var (sql, expected) in new[]
        {
            ("SELECT id FROM users WHERE BITAND(flags, 4) <> 0", "2 3 5 6"),
            ("SELECT id FROM users WHERE BITAND(flags, 5) = 5 AND BITNOT(id) < -3", "3 5 6"),
            ("SELECT id FROM users WHERE BITAND(flags, 4) = 0 OR flags IS NULL", "1 4 7"),
            ("SELECT id FROM users WHERE BITOR(flags, 1) IN (1, 5)", "1 2 3 4"),
            ("SELECT id FROM users WHERE NOT BITAND(flags, 1) = 1", "2 4"),
            ("SELECT u.id FROM users u JOIN users v ON BITAND(u.flags, 4) = v.id", "2 3 5 6"),
            ("SELECT u.id FROM users u JOIN users v ON BITAND(u.id, 3) = v.id AND v.flags = 1", "1 5"),
            ("SELECT BITAND(id, 1) FROM users GROUP BY BITAND(id, 1)", "0 1"),
            ("SELECT BITAND(id, 3) FROM users GROUP BY BITAND(id, 3) HAVING MAX(BITAND(flags, 1)) = 1", "1 2 3"),
            ("SELECT SUM(BITAND(flags, 4)) FROM users", "16"),
            ("SELECT DISTINCT BITAND(id, 2) FROM users", "0 2"),
            ("SELECT id FROM users WHERE id IN (SELECT BITAND(flags, 6) FROM users)", "4 6"),
            ("SELECT CASE WHEN BITAND(id, 1) = 1 THEN id ELSE 0 END FROM users WHERE id < 4", "0 1 3"),
        })
        {
            Assert.Equal((sql, expected), (sql, string.Join(" ", (await FirstAsync(engine, sql)).Order())));
        }

        var ordered = await FirstAsync(engine, "SELECT id FROM users WHERE id < 5 ORDER BY BITXOR(id, 3), id LIMIT 3");
        Assert.Equal([3, 2, 1], ordered);
    }

    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_parameter_is_a_mask_like_any_other(string place)
    {
        await using var engine = await EngineAsync(place);
        foreach (var (condition, expected) in new[]
        {
            ("BITAND(flags, @mask) = @mask", "3 5 6"),
            ("BITAND(@mask, flags) <> 0", "1 2 3 5 6"),
            ("BITAND(flags, BITNOT(@mask)) <> 0", "5 6"),
            ("BITAND(big, @mask) = 4", ""),
            ("BITXOR(flags, @mask) = 0", "3"),
        })
        {
            var statement = await engine.PrepareAsync($"SELECT id FROM users WHERE {condition}", ct: Ct);

            Assert.Equal((condition, expected), (condition, await IdsAsync(await engine.ExecuteAsync(statement, new { mask = 5 }, ct: Ct))));
        }
    }

    /// <summary>Sent as the database's own operator; SQLite has none for <c>BITXOR</c>, so ChalkQL works that out.</summary>
    [Theory]
    [InlineData("sqlite", "(\"flags\" & 4) = 4", "(\"flags\" | 4) = 4", null, "(~ \"flags\") = 4")]
    [InlineData("duckdb", "(\"flags\" & 4) = 4", "(\"flags\" | 4) = 4", "XOR(\"flags\", 4) = 4", "(~ \"flags\") = 4")]
    [InlineData("postgresql", "(\"flags\" & 4) = 4", "(\"flags\" | 4) = 4", "(\"flags\" # 4) = 4", "(~ \"flags\") = 4")]
    public async Task The_database_is_asked_in_its_own_words(string place, string and, string or, string? xor, string not)
    {
        await using var engine = await EngineAsync(place);
        foreach (var (call, condition) in new[] { ("BITAND(flags, 4)", and), ("BITOR(flags, 4)", or), ("BITXOR(flags, 4)", xor), ("BITNOT(flags)", not) })
        {
            var sent = Assert.Single(PeopleSources.Sent(await engine.PrepareAsync($"SELECT id FROM users WHERE {call} = 4", ct: Ct)));
            if (condition is null)
            {
                Assert.DoesNotContain("WHERE", sent, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains("WHERE " + condition, sent, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>
    /// A row condition, a rule and a mask over flags, and each caller's own mask in it. Nothing in a
    /// bitwise function can fail, so a statement's own is sent to the database beside the policy's.
    /// </summary>
    [Theory]
    [MemberData(nameof(Places))]
    public async Task A_policy_tests_flags(string place)
    {
        var policy = new TableEntitlementDescriptor
        {
            RowPredicate = "BITAND(flags, @ctx.mask) <> 0",
            Columns =
            [
                new()
                {
                    Column = 3,
                    Rules = [new DisclosureRule { When = "BITAND(flags, @ctx.mask) <> 0", Then = Disclosure.Masked }],
                    Otherwise = Disclosure.None,
                    Mask = "BITAND(big, 1)",
                },
                new()
                {
                    Column = 4,
                    Rules = [new DisclosureRule { When = "BITAND(flags, @ctx.mask) <> 0 AND BITAND(id, 1) = 1", Then = Disclosure.Full }],
                    Otherwise = Disclosure.None,
                },
            ],
        };
        await using var engine = await EngineAsync(place, policy);
        var entitled = engine.WithEntitlements();
        const string Sql = "SELECT id, email, big FROM users WHERE BITAND(flags, 1) = 1";
        var shared = await entitled.PrepareAsync(Sql, Caller(4).Shape(), ct: Ct);
        foreach (var (mask, expected) in new[]
        {
            (4, "3:c@x:0 5:e@x:1 6::1"),
            (1, "1:a@x:1 3:c@x:0 5:e@x:1 6::1"),
            (2, "5:e@x:1 6::1"),
            (0, ""),
        })
        {
            var own = await entitled.PrepareAsync(Sql, Caller(mask), ct: Ct);
            foreach (var run in new[] { await engine.ExecuteAsync(own.Query, ct: Ct), await engine.ExecuteAsync(shared.Query, Caller(mask), ct: Ct) })
            {
                var rows = (await RowsAsync(run)).Select(r => $"{r[0]}:{r[1]}:{r[2]}").Order(StringComparer.Ordinal);
                Assert.Equal((mask, expected), (mask, string.Join(" ", rows)));
            }

            foreach (var sent in PeopleSources.Sent(shared.Query))
            {
                Assert.Contains("(\"flags\" & 1) = 1", sent, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task Ado_net_reads_the_type_the_operands_have()
    {
        await using var engine = await EngineAsync("sqlite");
        await using var source = engine.AsDataSource();
        await using var connection = await source.OpenConnectionAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, BITAND(small, 5), BITOR(flags, big), BITNOT(small) FROM users WHERE BITAND(flags, @mask) = @mask ORDER BY id";
        var mask = command.CreateParameter();
        (mask.ParameterName, mask.Value) = ("mask", 5);
        command.Parameters.Add(mask);

        await using var reader = await command.ExecuteReaderAsync(Ct);

        Assert.Equal([typeof(int), typeof(int), typeof(long), typeof(short)], Enumerable.Range(0, 4).Select(reader.GetFieldType));
        List<(int, int, long, short)> rows = [];
        while (await reader.ReadAsync(Ct))
        {
            rows.Add((reader.GetInt32(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt16(3)));
        }

        Assert.Equal([(3, 5, 4294967301, -6), (5, 5, 9223372036854775807, -32768), (6, 0, -1, 32767)], rows);
    }

    /// <summary>C#'s operators over whole numbers, and <c>HasFlag</c> on a column of a <c>[Flags]</c> enum.</summary>
    [Theory]
    [InlineData("poco")]
    [InlineData("sqlite")]
    [InlineData("postgresql")]
    public async Task Ef_core_writes_them_for_csharps_operators(string place)
    {
        await using var engine = await EngineAsync(place);
        await using var source = engine.AsDataSource();
        await using var db = new UsersContext(new DbContextOptionsBuilder<UsersContext>().UseChalk(source).Options);
        var wanted = Rights.Read | Rights.Share;

        async Task<string> Ids(IQueryable<User> users) =>
            string.Join(" ", (await users.Select(u => u.Id).ToListAsync(Ct)).Order());

        Assert.Equal("2 3 5 6", await Ids(db.Users.Where(u => u.Flags!.Value.HasFlag(Rights.Share))));
        Assert.Equal("3 5 6", await Ids(db.Users.Where(u => u.Flags!.Value.HasFlag(wanted))));

        // NULL is not zero, to C#, so the seventh is among them.
        Assert.Equal("1 2 3 5 6 7", await Ids(db.Users.Where(u => (u.Flags & wanted) != 0)));
        Assert.Equal("4 6", await Ids(db.Users.Where(u => (u.Id & 4) == 4 && (u.Id | 6) == 6)));
        Assert.Equal("2", await Ids(db.Users.Where(u => (u.Id ^ 1) == 3)));
        Assert.Equal("5", await Ids(db.Users.Where(u => ~u.Id == -6)));
        Assert.Equal([0L, 3L], await db.Users.Where(u => u.Id < 3).OrderBy(u => u.Id).Select(u => (u.Big!.Value & 3) ^ u.Id).ToListAsync(Ct));
        Assert.Contains("BITAND(", db.Users.Where(u => u.Flags!.Value.HasFlag(wanted)).ToQueryString(), StringComparison.Ordinal);
    }

    private sealed class UsersContext(DbContextOptions<UsersContext> options) : DbContext(options)
    {
        public DbSet<User> Users => Set<User>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<User>(user =>
        {
            user.ToTable("users");
            foreach (var property in user.Metadata.GetProperties())
            {
                property.SetColumnName(property.Name.ToLowerInvariant());
            }
        });
    }

    private static RequestContext Caller(int mask) => new()
    {
        Scalars = new Dictionary<string, object?>(StringComparer.Ordinal) { ["mask"] = mask },
    };

    private static string Text(object? value) => value is null ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture)!;

    private static async Task<string> ValuesAsync(ChalkEngine engine, string sql) => string.Join(
        " ",
        (await RowsAsync(await engine.ExecuteAsync(await engine.PrepareAsync(sql, ct: Ct), ct: Ct)))
            .OrderBy(r => Convert.ToInt32(r[0], CultureInfo.InvariantCulture)).Select(r => Text(r[1])));

    private static async Task<List<long>> FirstAsync(ChalkEngine engine, string sql) =>
        [.. (await RowsAsync(await engine.ExecuteAsync(await engine.PrepareAsync(sql, ct: Ct), ct: Ct))).Select(r => Convert.ToInt64(r[0], CultureInfo.InvariantCulture))];

    private static async Task<string> IdsAsync(QueryExecution run) =>
        string.Join(" ", (await RowsAsync(run)).Select(r => Convert.ToInt32(r[0], CultureInfo.InvariantCulture)).Order());

    private static async Task<List<object?[]>> RowsAsync(QueryExecution run)
    {
        await using (run)
        {
            List<object?[]> rows = [];
            await foreach (var batch in run.Batches.WithCancellation(Ct))
            {
                using (batch)
                {
                    rows.AddRange(batch.ToRows());
                }
            }

            return rows;
        }
    }

    private async Task<ChalkEngine> EngineAsync(string place, TableEntitlementDescriptor? policy = null)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(place == "postgresql" && postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        AdoSourceBuilder Ado(AdoSourceBuilder builder, DialectProfileDescriptor profile)
        {
            builder.Dialect(profile).Capabilities(AdoCapabilities.For(profile)).DiscoverTables();
            return policy is null ? builder : builder.Entitlement("users", policy);
        }

        ISourceRuntime source;
        switch (place)
        {
            case "sqlite":
            {
                var file = await CreateAsync(new SqliteConnection("Data Source=" + NewFile(place) + ";Pooling=false"));
                source = Ado(new AdoSourceBuilder("db", SqliteFactory.Instance, file, "main"), DialectProfiles.Sqlite).Build();
                break;
            }

            case "duckdb":
            {
                var file = await CreateAsync(new DuckDBConnection("DataSource=" + NewFile(place)));
                source = Ado(DuckDbSources.AddDuckDbSource("db", file, "main"), DialectProfiles.DuckDb).Build();
                break;
            }

            case "postgresql":
            {
                var database = postgres.Fixture.CreateDatabase($"bits_{Environment.ProcessId}_{Interlocked.Increment(ref _databases)}") + ";Pooling=false";
                await CreateAsync(new NpgsqlConnection(database));
                source = Ado(new AdoSourceBuilder("db", NpgsqlFactory.Instance, database, "public"), DialectProfiles.PostgreSql).Build();
                break;
            }

            default:
                source = new PocoSourceBuilder("db", "main").NamingPolicy(PocoNamingPolicy.SnakeCase)
                    .AddTable("users", Rows, t =>
                    {
                        t.UniqueKey(r => r.Id);
                        if (policy is not null)
                        {
                            t.Entitlement(policy);
                        }
                    })
                    .Build();
                break;
        }

        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                ContextId = "bits-" + place,
                Sources = [source],
                Planner = sidecar.CreatePlanner(),
                Execution = new ExecutionOptions { Engine = place == "poco-reference" ? ExecutionEngine.Reference : ExecutionEngine.Vectorised },
            },
            Ct);
    }

    private static async Task<string> CreateAsync(DbConnection connection)
    {
        await using (connection)
        {
            var text = connection.ConnectionString;
            await connection.OpenAsync(Ct);
            await using var create = connection.CreateCommand();
            create.CommandText = Table;
            await create.ExecuteNonQueryAsync(Ct);
            return text;
        }
    }

    private string NewFile(string place)
    {
        var path = Path.Combine(Path.GetTempPath(), $"chalk-bits-{Guid.NewGuid():N}.{place}");
        _files.Add(path);
        return path;
    }
}
