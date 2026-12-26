using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources.Ado;
using Chalk.TestKit;
using Npgsql;

namespace Chalk.Integration.Tests;

/// <summary>
/// F377: a division whose result is a DECIMAL answers alike in ChalkQL and in PostgreSQL. ChalkQL
/// types a quotient as SQL Server does and rounds the exact quotient once, half away from zero, into
/// that scale; PostgreSQL's <c>/</c> rounds at a scale of its own. So PostgreSQL is sent
/// <c>CAST(DIV(a * 10^(s+1), b) * 10^-(s+1) AS DECIMAL(p, s))</c>, or a multiplication where the divisor
/// is a constant such as 4096, and each statement here answers
/// the same in process, under both executors, as pushed, and as written down: midpoints of either
/// sign, a scale reduced past 38 digits and one reduced below the dividend's, a constant, a column,
/// an integer and a parameter as divisor, an integer dividend, a predicate, a join condition, a
/// GROUP BY on a quotient, a sum of quotients, an average by group and a HAVING on one. NULL in is
/// NULL out, and a zero divisor is an error everywhere.
/// </summary>
/// <remarks>
/// Before, a projected quotient came back with more places than its type and the scan contract
/// refused it, and a predicate on one compared PostgreSQL's rounding with no error at all. Every
/// value is kept within the 28 digits a <see cref="decimal"/> holds, as the reader reads a DECIMAL
/// through one.
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed class PostgresDecimalDivisionTests(SharedSidecar sidecar, SharedPostgres postgres)
{
    /// <summary>
    /// The rows: x numeric(11,1), y and z numeric(6,1), m numeric(18,6), n integer, big numeric(28,10),
    /// rate numeric(28,8), wide numeric(38,20), two numeric(10,2). Only row 7 has a zero, in z.
    /// </summary>
    private const string Rows =
        "INSERT INTO quotients VALUES"
        + " (1, 1, 1.0, 512.0, 7.0, 0.000001, 4096, 0.0000024691, 200, 1.234567890123456789, 2.00),"
        + " (2, 1, -1.0, 512.0, 7.0, 0.000002, -4096, -0.0000024691, 200, -1.234567890123456789, 2.00),"
        + " (3, 2, 1.0, -512.0, 7.0, -0.000001, 4096, 0.0000024692, 200, 1.00000000000000000099, 2.00),"
        + " (4, 2, -1.0, -512.0, 7.0, -0.000002, 6, 1, 3, 1.23456789012345678901, 2.00),"
        + " (5, 3, NULL, 512.0, 7.0, NULL, NULL, NULL, 200, NULL, 2.00),"
        + " (6, 3, 1.0, NULL, 7.0, NULL, 1, 1, NULL, 1, NULL),"
        + " (7, 4, 5.0, 3.0, 0.0, 0.000001, 4096, 2, 3, 1, 3.00)";

    /// <summary>Each statement and its answer, rows sorted, columns joined with <c>:</c>.</summary>
    private static readonly (string Sql, string Answer)[] Statements =
    [
        // DECIMAL(19,8): 1/512 is 0.001953125, a midpoint, and rounds away from zero either side.
        ("SELECT id, x / y FROM quotients",
            "1:0.00195313 2:-0.00195313 3:-0.00195313 4:0.00195313 5:NULL 6:NULL 7:1.66666667"),

        // DECIMAL(29,17) over a constant: 0.000001/4096 is 0.000000000244140625.
        ("SELECT id, m / 4096 FROM quotients",
            "1:0.00000000024414063 2:0.00000000048828125 3:-0.00000000024414063 4:-0.00000000048828125"
            + " 5:NULL 6:NULL 7:0.00000000024414063"),

        // DECIMAL(29,17) again over an integer column; and an integer over a DECIMAL, DECIMAL(18,7),
        // where 6/-512 is -0.01171875, a midpoint.
        ("SELECT id, m / n FROM quotients",
            "1:0.00000000024414063 2:-0.00000000048828125 3:-0.00000000024414063 4:-0.00000033333333333"
            + " 5:NULL 6:NULL 7:0.00000000024414063"),
        ("SELECT id, n / y FROM quotients",
            "1:8.0000000 2:-8.0000000 3:-8.0000000 4:-0.0117188 5:NULL 6:NULL 7:1365.3333333"),

        // DECIMAL(38,12), the scale reduced past 38 digits from 39: 0.0000024691/200 is 0.0000000123455.
        ("SELECT id, big / rate FROM quotients",
            "1:0.000000012346 2:-0.000000012346 3:0.000000012346 4:0.333333333333 5:NULL 6:NULL"
            + " 7:0.666666666667"),

        // DECIMAL(38,18), below the dividend's 20 places: 1.00000000000000000099/2 is 0.500000000000000000495.
        ("SELECT id, wide / two FROM quotients",
            "1:0.617283945061728395 2:-0.617283945061728395 3:0.500000000000000000 4:0.617283945061728395"
            + " 5:NULL 6:NULL 7:0.333333333333333333"),

        // A predicate and a join condition compare the rounded quotient: row 3's is 0.5, not more.
        ("SELECT id FROM quotients WHERE x / y = 0.00195313", "1 4"),
        ("SELECT id FROM quotients WHERE wide / two > 0.5", "1 4"),
        ("SELECT a.id, b.id FROM quotients a JOIN quotients b ON a.id = b.id AND a.wide / b.two > 0.5",
            "1:1 4:4"),

        // Rows 1 and 3 are one group at 12 places.
        ("SELECT big / rate, COUNT(*) FROM quotients GROUP BY big / rate",
            "-0.000000012346:1 0.000000012346:2 0.333333333333:1 0.666666666667:1 NULL:2"),

        // A sum of rounded quotients, and averages: DECIMAL(38,6) of m, DECIMAL(38,10) of big.
        ("SELECT SUM(m / 4096) FROM quotients", "0.00000000024414063"),
        ("SELECT grp, AVG(m), AVG(big) FROM quotients GROUP BY grp",
            "1:0.000002:0.0000000000 2:-0.000002:0.5000012346 3:NULL:1.0000000000 4:0.000001:2.0000000000"),
        ("SELECT grp FROM quotients GROUP BY grp HAVING AVG(m) = 0.000002", "1"),
    ];

    [Fact]
    public async Task A_decimal_quotient_answers_alike_in_process_and_in_postgresql()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        var connection = await DatabaseAsync("decimal_division_" + Environment.ProcessId, ct);
        await using var vectorised = await EngineAsync(connection, ExecutionEngine.Vectorised);
        await using var reference = await EngineAsync(connection, ExecutionEngine.Reference);

        var failures = new List<string>();
        foreach (var (sql, answer) in Statements)
        {
            foreach (var (name, engine, pushdown) in Paths(vectorised, reference))
            {
                var got = await AnswerAsync(engine, sql, pushdown, [], ct);
                if (got != answer)
                {
                    failures.Add($"{name}: {sql} answered {got} where {answer} was expected");
                }
            }

            var sent = await SentAsync(vectorised, sql, ct);
            // By 4096, whose reciprocal ends, it is a multiplication; by anything else, the exact form.
            var form = sql.Contains("/ 4096", StringComparison.Ordinal) ? "* 0.000244140625" : "DIV(";
            if (!sent.Contains(form, StringComparison.Ordinal) || sent.Contains(" / ", StringComparison.Ordinal))
            {
                failures.Add($"{sql} was not sent its division in the exact form: {sent}");
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>
    /// A parameter as divisor is bound once, since the form writes each operand once. The parameter
    /// is typed as m is, DECIMAL(18,6), and the quotient is a DECIMAL(38,20).
    /// </summary>
    [Fact]
    public async Task A_parameter_divisor_is_bound_once_and_answers_alike()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        var connection = await DatabaseAsync("decimal_division_param_" + Environment.ProcessId, ct);
        await using var vectorised = await EngineAsync(connection, ExecutionEngine.Vectorised);
        await using var reference = await EngineAsync(connection, ExecutionEngine.Reference);

        const string sql = "SELECT id, m / ? FROM quotients WHERE id IN (1, 4)";
        const string answer = "1:0.00000033333333333333 4:-0.00000066666666666667";
        foreach (var (name, engine, pushdown) in Paths(vectorised, reference))
        {
            var got = await AnswerAsync(engine, sql, pushdown, [3m], ct);
            Assert.True(got == answer, $"{name}: {sql} answered {got} where {answer} was expected");
        }

        var sent = await SentAsync(vectorised, sql, ct);
        Assert.Contains("DIV(\"m\" * ", sent, StringComparison.Ordinal);
        Assert.Equal(1, sent.Count(c => c == '?'));
    }

    /// <summary>
    /// A zero divisor is an error in process and in PostgreSQL, whose <c>DIV</c> raises "division by
    /// zero" as its <c>/</c> does; a NULL dividend over it is not reached here, row 7 being the only zero.
    /// </summary>
    [Fact]
    public async Task A_zero_divisor_is_an_error_in_process_and_in_postgresql()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        var connection = await DatabaseAsync("decimal_division_zero_" + Environment.ProcessId, ct);
        await using var vectorised = await EngineAsync(connection, ExecutionEngine.Vectorised);
        await using var reference = await EngineAsync(connection, ExecutionEngine.Reference);

        const string sql = "SELECT id, x / z FROM quotients";
        foreach (var (name, engine, pushdown) in Paths(vectorised, reference))
        {
            var answer = await AnswerAsync(engine, sql, pushdown, [], ct);
            Assert.True(answer.StartsWith("ERROR", StringComparison.Ordinal), $"{name}: {sql} answered {answer}");
            Assert.Contains("zero", answer, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("DIV(\"x\" * ", await SentAsync(vectorised, sql, ct), StringComparison.Ordinal);
    }

    /// <summary>In process under each executor, nothing pushed; and pushed, under the vectorised one.</summary>
    private static (string Name, ChalkEngine Engine, PushdownLevel Pushdown)[] Paths(
        ChalkEngine vectorised, ChalkEngine reference) =>
    [
        ("vectorised in process", vectorised, PushdownLevel.None),
        ("reference in process", reference, PushdownLevel.None),
        ("pushed to PostgreSQL", vectorised, PushdownLevel.Full),
    ];

    private static async Task<string> SentAsync(ChalkEngine engine, string sql, CancellationToken ct)
    {
        var prepared = await engine.PrepareAsync(sql, ct: ct);
        return string.Join(
            " | ",
            PlanWalker.Rels(prepared.Plan.Root)
                .Where(r => r.KindCase == Rel.KindOneofCase.RemoteQuery)
                .Select(r => r.RemoteQuery.QueryText));
    }

    private static async Task<string> AnswerAsync(
        ChalkEngine engine, string sql, PushdownLevel pushdown, object?[] values, CancellationToken ct)
    {
        try
        {
            var prepared = await engine.PrepareAsync(sql, new PrepareOptions { Pushdown = pushdown }, ct);
            await using var run = await engine.ExecuteAsync(prepared, values, ct: ct);
            var rows = new List<string>();
            await foreach (var batch in run.Batches)
            {
                using (batch)
                {
                    rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(row => string.Join(
                        ":",
                        row.Select(v => v is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture) : v?.ToString() ?? "NULL"))));
                }
            }

            rows.Sort(StringComparer.Ordinal);
            return string.Join(" ", rows);
        }
        catch (ChalkException failure)
        {
            return "ERROR " + failure.Message;
        }
    }

    private async Task<ChalkEngine> EngineAsync(string connection, ExecutionEngine executor) =>
        await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "pg-decimal-division-" + executor,
            Sources =
            [
                new AdoSourceBuilder("db", NpgsqlFactory.Instance, connection)
                    .Dialect(DialectProfiles.PostgreSql)
                    .Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql))
                    .DiscoverTables("public")
                    .Build(),
            ],
            Planner = sidecar.CreatePlanner(),
            Execution = new ExecutionOptions { Engine = executor },
        });

    /// <summary>
    /// A database of its own holding the rows: created by the fixture where it started the server,
    /// and through Npgsql where <c>CHALK_TEST_POSTGRES</c> named one, which the fixture cannot create
    /// a database on.
    /// </summary>
    private async Task<string> DatabaseAsync(string name, CancellationToken ct)
    {
        var fixture = postgres.Fixture;
        string connection;
        if (fixture.IsEphemeral)
        {
            connection = fixture.CreateDatabase(name);
        }
        else
        {
            await using (var admin = new NpgsqlConnection(fixture.ConnectionString))
            {
                await admin.OpenAsync(ct);
                await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {name}", admin);
                await drop.ExecuteNonQueryAsync(ct);
                await using var create = new NpgsqlCommand($"CREATE DATABASE {name}", admin);
                await create.ExecuteNonQueryAsync(ct);
            }

            connection = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = name }.ConnectionString;
        }

        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync(ct);
        await using var setup = new NpgsqlCommand(
            "DROP TABLE IF EXISTS quotients;"
            + " CREATE TABLE quotients(id integer NOT NULL, grp integer NOT NULL, x numeric(11,1), y numeric(6,1),"
            + " z numeric(6,1), m numeric(18,6), n integer, big numeric(28,10), rate numeric(28,8),"
            + " wide numeric(38,20), two numeric(10,2));"
            + Rows,
            db);
        await setup.ExecuteNonQueryAsync(ct);
        return connection;
    }
}
