using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using Npgsql;

namespace Chalk.Integration.Tests;

/// <summary>
/// Design 88 over PostgreSQL: its string equality is byte-wise under any deterministic collation,
/// so <c>=</c>, <c>&lt;&gt;</c>, <c>IN</c>, joins and <c>EXISTS</c> on string keys, grouping and
/// <c>DISTINCT</c> are sent, while an order between strings stays in Chalk. And a <c>char(n)</c>
/// column, which discovery marks because PostgreSQL's string functions drop the padding Chalk reads
/// back (F326), is sent only what it answers as Chalk does: equality, LIKE and grouping within its
/// own length (§3.3). Every answer is compared with Chalk's
/// over the same rows in process, and each statement says what the database was sent.
/// </summary>
/// <remarks>
/// The texts differ only in case, in how an accent is encoded, and in a trailing space: what a
/// locale orders and a collation could fold. PostgreSQL runs twice, on a database created under
/// en_US.UTF-8 and on the fixture's own.
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed class StringEqualityTests(SharedSidecar sidecar, SharedPostgres postgres)
{
    private sealed record Person(int Id, string Code, string Pad, string Pad2, string Wide, string Seg);

    private sealed record Order(int Id, string Code, double Amount);

    // Pad and Pad2 are char(4) and Wide char(6) in PostgreSQL, which stores and reads them back
    // padded: the rows here hold what PostgreSQL returns, so Chalk over them is what Chalk over
    // PostgreSQL's rows answers. A tab sorts below the space that pads them.
    private static readonly Person[] People =
    [
        new(1, "a", "ab  ", "ab  ", "ab    ", "x"), new(2, "A", "ab  ", "ab  ", "ab    ", "x"),
        new(3, "é", "a b ", "a   ", "a b   ", "y"), new(4, "é", "ab  ", "a\t  ", "ab    ", "y"),
        new(5, "a ", " ab ", " ab ", " ab   ", "z"), new(6, "b", "b   ", "b   ", "b     ", "z"),
    ];

    private static readonly Order[] Orders =
    [
        new(10, "a", 5.0), new(11, "A", 6.0), new(12, "é", 7.0), new(13, "q", 8.0),
    ];

    /// <summary>A statement, and text its remote query must or must not hold.</summary>
    private sealed record Case(string Sql, string? Sent = null, string? Kept = null, bool Ordered = false);

    private static readonly Case[] Equality =
    [
        new("SELECT id FROM people WHERE code = 'a'", Sent: "\"code\" = 'a'"),
        new("SELECT id FROM people WHERE code <> 'a'", Sent: "\"code\" <> 'a'"),
        new("SELECT id FROM people WHERE code IN ('a', 'é')", Sent: "IN ("),
        new("SELECT code, COUNT(*) FROM people GROUP BY code", Sent: "GROUP BY"),
        new("SELECT COUNT(DISTINCT code) FROM people", Sent: "COUNT(DISTINCT"),
        new("SELECT DISTINCT code FROM people", Sent: "\"code\""),
        new("SELECT p.id, o.id FROM people p JOIN orders o ON p.code = o.code", Sent: "JOIN"),
        new("SELECT id FROM people p WHERE EXISTS (SELECT 1 FROM orders o WHERE o.code = p.code)", Sent: "\"orders\""),
        // An order between strings stays: a locale puts 'a' before 'B', where Chalk does not.
        new("SELECT id FROM people WHERE code > 'a'", Kept: "\"code\" >"),
        new("SELECT MIN(code), MAX(code) FROM people", Kept: "MIN("),
        new("SELECT code FROM people ORDER BY code, id", Kept: "ORDER BY", Ordered: true),
    ];

    private static readonly Case[] Padded =
    [
        // Within its own length a char(n) compares, matches and groups as Chalk does (§3.3).
        new("SELECT id FROM people WHERE pad = 'ab  '", Sent: "\"pad\" = 'ab  '"),
        new("SELECT id FROM people WHERE pad IN ('ab  ', 'b   ')", Sent: "IN ("),
        new("SELECT id FROM people WHERE pad = pad2", Sent: "\"pad\" = \"pad2\""),
        new("SELECT p.id, q.id FROM people p JOIN people q ON p.pad = q.pad2", Sent: "JOIN"),
        new("SELECT pad, COUNT(*) FROM people GROUP BY pad", Sent: "GROUP BY"),
        new("SELECT COUNT(DISTINCT pad) FROM people", Sent: "COUNT(DISTINCT"),
        new("SELECT id FROM people WHERE pad LIKE 'ab%'", Sent: "LIKE"),
        // Against another length, or as text, or ordered, or through a function, it is not.
        new("SELECT id FROM people WHERE pad = 'ab'", Kept: "\"pad\" ="),
        new("SELECT id FROM people WHERE pad = wide", Kept: "\"pad\" = \"wide\""),
        new("SELECT id FROM people WHERE pad = seg", Kept: "\"pad\" = \"seg\""),
        new("SELECT id, pad || '|' FROM people", Kept: "||"),
        new("SELECT pad2 FROM people ORDER BY pad2, id", Kept: "ORDER BY", Ordered: true),
        new("SELECT id FROM people WHERE pad = 'ab' AND seg = 'x'", Sent: "\"seg\" = 'x'", Kept: "\"pad\" ="),
        // Read and counted, it is still sent.
        new("SELECT id, pad FROM people WHERE id < 3", Sent: "\"pad\""),
        new("SELECT COUNT(pad) FROM people", Sent: "COUNT("),
    ];

    [Fact]
    public Task String_equality_is_sent_and_order_kept_under_a_locale() =>
        CheckAsync(Equality, locale: true);

    [Fact]
    public Task String_equality_is_sent_and_order_kept_on_the_fixtures_database() =>
        CheckAsync(Equality, locale: false);

    [Fact]
    public Task A_char_column_is_sent_within_its_length_and_kept_otherwise() =>
        CheckAsync(Padded, locale: true);

    private async Task CheckAsync(IReadOnlyList<Case> cases, bool locale)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(postgres.Fixture.SkipReason is not null, postgres.Fixture.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        string connection;
        if (locale)
        {
            var en = await LocaleDatabaseAsync();
            Assert.SkipWhen(en is null, "no en_US.UTF-8 locale on this PostgreSQL server");
            connection = en!;
        }
        else
        {
            connection = postgres.Fixture.CreateDatabase("string_equality_" + Environment.ProcessId);
        }

        await LoadAsync(connection);
        await using var reference = await EngineAsync(
            "poco",
            new PocoSourceBuilder("db").NamingPolicy(PocoNamingPolicy.SnakeCase)
                .AddTable("people", People).AddTable("orders", Orders).Build());
        await using var engine = await EngineAsync(
            locale ? "pg-locale" : "pg",
            new AdoSourceBuilder("db", NpgsqlFactory.Instance, connection)
                .Dialect(DialectProfiles.PostgreSql)
                .Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql))
                .DiscoverTables("public")
                .Build());

        var failures = new List<string>();
        foreach (var test in cases)
        {
            var expected = await AnswerAsync(reference, test.Sql, test.Ordered, ct);
            var answer = await AnswerAsync(engine, test.Sql, test.Ordered, ct);
            if (answer != expected)
            {
                failures.Add($"{test.Sql}: answered {answer} where Chalk answers {expected}");
            }

            var prepared = await engine.PrepareAsync(test.Sql, ct: ct);
            var sent = string.Join(
                " | ",
                PlanWalker.Rels(prepared.Plan.Root)
                    .Where(r => r.KindCase == Rel.KindOneofCase.RemoteQuery)
                    .Select(r => r.RemoteQuery.QueryText));
            if (test.Sent is not null && !sent.Contains(test.Sent, StringComparison.Ordinal))
            {
                failures.Add($"{test.Sql}: expected {test.Sent} to be sent, but was sent {sent}");
            }

            if (test.Kept is not null && sent.Contains(test.Kept, StringComparison.Ordinal))
            {
                failures.Add($"{test.Sql}: expected {test.Kept} to stay in Chalk, but was sent {sent}");
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    private static async Task<string> AnswerAsync(
        ChalkEngine engine, string sql, bool ordered, CancellationToken ct)
    {
        var prepared = await engine.PrepareAsync(sql, ct: ct);
        await using var run = await engine.ExecuteAsync(prepared, ct: ct);
        var rows = new List<string>();
        await foreach (var batch in run.Batches)
        {
            using (batch)
            {
                rows.AddRange(Chalk.Arrow.RecordBatchExtensions.ToRows(batch).Select(row => string.Join(
                    ":",
                    row.Select(v => v is IFormattable f
                        ? f.ToString(null, CultureInfo.InvariantCulture)
                        : "[" + (v?.ToString() ?? "NULL") + "]"))));
            }
        }

        if (!ordered)
        {
            rows.Sort(StringComparer.Ordinal);
        }

        return string.Join(" ", rows);
    }

    private async Task<ChalkEngine> EngineAsync(string id, ISourceRuntime source) =>
        await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "string-equality-" + id,
            Sources = [source],
            Planner = sidecar.CreatePlanner(),
        });

    private static async Task LoadAsync(string connection)
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using (var create = new NpgsqlCommand(
            "DROP TABLE IF EXISTS people; DROP TABLE IF EXISTS orders; "
            + "CREATE TABLE people(id integer NOT NULL, code text NOT NULL, pad char(4) NOT NULL, "
            + "pad2 char(4) NOT NULL, wide char(6) NOT NULL, seg text NOT NULL); "
            + "CREATE TABLE orders(id integer NOT NULL, code text NOT NULL, amount double precision NOT NULL)", db))
        {
            await create.ExecuteNonQueryAsync();
        }

        foreach (var person in People)
        {
            await using var insert = new NpgsqlCommand(
                "INSERT INTO people VALUES (@i, @c, @p, @q, @w, @s)", db);
            insert.Parameters.AddWithValue("i", person.Id);
            insert.Parameters.AddWithValue("c", person.Code);
            insert.Parameters.AddWithValue("p", person.Pad);
            insert.Parameters.AddWithValue("q", person.Pad2);
            insert.Parameters.AddWithValue("w", person.Wide);
            insert.Parameters.AddWithValue("s", person.Seg);
            await insert.ExecuteNonQueryAsync();
        }

        foreach (var order in Orders)
        {
            await using var insert = new NpgsqlCommand("INSERT INTO orders VALUES (@i, @c, @a)", db);
            insert.Parameters.AddWithValue("i", order.Id);
            insert.Parameters.AddWithValue("c", order.Code);
            insert.Parameters.AddWithValue("a", order.Amount);
            await insert.ExecuteNonQueryAsync();
        }
    }

    /// <summary>A database created under en_US.UTF-8, or null where the server has no such locale.</summary>
    private async Task<string?> LocaleDatabaseAsync()
    {
        var fixture = postgres.Fixture;
        var name = "string_equality_locale_" + Environment.ProcessId;
        await using (var admin = new NpgsqlConnection(fixture.ConnectionString))
        {
            await admin.OpenAsync();
            await using var exists = new NpgsqlCommand("SELECT 1 FROM pg_database WHERE datname = @n", admin);
            exists.Parameters.AddWithValue("n", name);
            if (await exists.ExecuteScalarAsync() is null)
            {
                try
                {
                    await using var create = new NpgsqlCommand(
                        $"CREATE DATABASE {name} TEMPLATE template0 ENCODING 'UTF8' LOCALE 'en_US.UTF-8'", admin);
                    await create.ExecuteNonQueryAsync();
                }
                catch (PostgresException)
                {
                    return null;
                }
            }
        }

        var connection = fixture.ConnectionString!.Replace(
            "Database=postgres", "Database=" + name, StringComparison.Ordinal);
        await using var check = new NpgsqlConnection(connection);
        await check.OpenAsync();
        await using var ordered = new NpgsqlCommand("SELECT 'a' < 'B'", check);
        Assert.True((bool)(await ordered.ExecuteScalarAsync())!, "the database's collation is not a locale's");
        return connection;
    }
}
