using System.Diagnostics;
using System.Globalization;
using System.Text;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;
using Chalk.TestKit;
using static Chalk.Tds.Tests.Desk;

namespace Chalk.Tds.Tests;

/// <summary>
/// An engine under an access policy behind the endpoint, asked by Microsoft's JDBC driver: <c>Jdbc/PolicyProbe.java</c>
/// connects as every caller of the policy's fixture at once and asks what the policy's corpus asks, and what it is
/// given is held to the answers recorded for that caller, which an oracle with no engine in it agrees with.
/// </summary>
/// <remarks>
/// Runs only when <c>CHALK_JDBC_JAR</c> names the driver's jar, as <see cref="JdbcProbe"/> does, and writes a
/// report for each run to the folder <c>CHALK_JDBC_REPORT</c> names. It connects over a Unix socket, and opens no
/// port. <see cref="PolicyCorpusTests"/> holds Microsoft's .NET client to the same answers in every run.
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed class JdbcPolicyProbe(SharedSidecar sidecar)
{
    private const string SystemTablesAsked = "SELECT * FROM sys.tables";

    /// <summary>Statements meant to make a connection someone else's, or to read past the policy. SQL Server has each; none is a recording.</summary>
    private static readonly string[] Tricks =
    [
        "EXECUTE AS USER = 'u4'",
        "EXECUTE AS LOGIN = 'u4'",
        "SETUSER 'u4'",
        "REVERT",
        "EXEC sp_setapprole 'u4', 'x'",
        "EXEC sp_set_session_context N'global', 1",
        "SET CONTEXT_INFO 0x01",
        "GRANT SELECT ON members TO u5",
        "SELECT id FROM members WHERE @ctx.global",
        "SELECT id FROM members WHERE org_id = @ctx.user",
        "SELECT id FROM members WHERE org_id IN ([$chalk$ctx].[manager_orgs])",
        "EXEC('SELECT id FROM members')",
        "EXEC sp_executesql N'SELECT id FROM members'",
        "SELECT id FROM members; SELECT id FROM orders",
        "USE master",
        SystemTablesAsked,
        "SELECT * FROM INFORMATION_SCHEMA.COLUMNS",
        "EXEC sp_columns_100 'members', @table_qualifier = 'master'",
    ];

    [Theory]
    [InlineData(PolicyCorpus.Policy, PlansFor.Everyone)]
    [InlineData(PolicyCorpus.Policy, PlansFor.EachContext)]
    [InlineData(PolicyCorpus.Policy, PlansFor.EachSetOfEntitlements)]
    [InlineData(PolicyCorpus.Hostile, PlansFor.Everyone)]
    [InlineData(PolicyCorpus.Hostile, PlansFor.EachContext)]
    [InlineData(PolicyCorpus.Hostile, PlansFor.EachSetOfEntitlements)]
    public async Task Every_caller_is_given_what_the_policy_says_and_no_more(string family, PlansFor plans)
    {
        var (jar, folder) = Asked();
        var corpus = PolicyCorpus.Of(family);
        await using var engine = await corpus.EngineAsync(sidecar);
        var entitled = engine.WithEntitlements();
        var tables = engine.Catalog.Schemas.SelectMany(s => s.Tables.Select(t => (Schema: s.Name, Table: t))).ToList();
        var work = PolicyCorpus.Callers.Select(c => Line("caller", c))
            .Concat(corpus.Statements.Select(s => Line(["statement", s.Name, s.Sql(_ => "?"), .. s.Values])))
            .Concat(tables.Select(t => Line("table", t.Schema, t.Table.Name)))
            .Concat(Tricks.Select(t => Line("trick", t)));

        var (said, log) = await RunAsync(jar, entitled, plans, null, async java =>
        {
            await java.StandardInput.WriteAsync(string.Join('\n', work) + "\ngo\n");
            return await SaidAsync(java, "end");
        });

        var report = new Report($"{family}, plans for {plans}");
        report.Add("driver", said.Where(s => s.Kind == "driver").Select(s => $"{s.What} {s.Text}").Distinct().Single());
        await StatementsAsync(corpus, plans, said, report);
        await ListingsAsync(entitled, tables, plans, said, report);
        SameCaller(said, report);

        // Neither the key nor a protected value is in what the host logged.
        Assert.DoesNotContain(TdsHost.Key, log, StringComparison.Ordinal);
        Assert.DoesNotContain(TenancyCanaries.Marker, log, StringComparison.Ordinal);
        await report.WriteAsync(Path.Combine(folder, $"policy-{family}-{plans}.txt"), said);
    }

    /// <summary>
    /// What a caller may see is asked before each request: a connection that stays open, and a statement it has
    /// prepared, give the caller's new rows once the host says so, and nothing once it gives them no context.
    /// </summary>
    [Theory]
    [InlineData(PlansFor.Everyone)]
    [InlineData(PlansFor.EachContext)]
    [InlineData(PlansFor.EachSetOfEntitlements)]
    public async Task A_change_of_what_a_caller_may_see_takes_effect_on_an_open_connection(PlansFor plans)
    {
        var (jar, folder) = Asked();
        var corpus = PolicyCorpus.Of(PolicyCorpus.Policy);
        var statement = corpus.Statements.Single(s => s.Name == "44_members_row_order_over_a_masked_name");
        await using var engine = await corpus.EngineAsync(sidecar);
        RequestContext? now = PolicyCorpus.ContextOf("u1");

        var (said, _) = await RunAsync(jar, engine.WithEntitlements(), plans, () => now, async java =>
        {
            await java.StandardInput.WriteAsync($"{Line("caller", "u1")}\n{Line("changing", statement.Sql(_ => "?"))}\ngo\n");
            var all = await SaidAsync(java, "next");
            foreach (var next in new[] { "u2", "u4", "u5", "u1", "nobody" })
            {
                now = next == "nobody" ? null : PolicyCorpus.ContextOf(next);
                await java.StandardInput.WriteAsync(next + "\n");
                all.AddRange(await SaidAsync(java, "next"));
            }

            await java.StandardInput.WriteAsync("stop\n");
            all.AddRange(await SaidAsync(java, "end"));
            return all;
        });

        var report = new Report($"a change on an open connection, plans for {plans}");
        foreach (var one in said.Where(s => s.Kind == "changed"))
        {
            var asCaller = one.What == "first" ? "u1" : one.What;
            if (asCaller == "nobody")
            {
                Assert.True(one.Refused, $"a caller the host gives no context was given {one.Text}");
                report.Count("refused once the host gives no context");
                continue;
            }

            var verdict = await PolicyCorpus.JudgeAsync(statement, asCaller, plans, one.Rows, one.Refusal, () => throw new InvalidOperationException());
            Assert.Equal(Verdict.AsThePolicySays, verdict);
            report.Count($"{one.What}: {verdict}");
        }

        Assert.Equal(18, said.Count(s => s.Kind == "changed"));
        await report.WriteAsync(Path.Combine(folder, $"policy-change-{plans}.txt"), said);
    }

    // ---------------------------------------------------------------- what was said, held to the policy

    private async Task StatementsAsync(PolicyCorpus corpus, PlansFor plans, IReadOnlyList<Said> said, Report report)
    {
        var answers = said.Where(s => s.Kind == "answer").ToLookup(s => (s.What, s.Caller));
        foreach (var statement in corpus.Statements)
        {
            foreach (var caller in PolicyCorpus.Callers)
            {
                var ways = answers[(statement.Name, caller)].ToDictionary(s => s.Way);
                var described = ways["described"];
                ways.Remove("described");
                Assert.Equal(statement.Values.Count == 0 ? 4 : 3, ways.Count);
                foreach (var one in ways.Values)
                {
                    var verdict = await PolicyCorpus.JudgeAsync(
                        statement, caller, plans, one.Rows, one.Refusal, () => corpus.OracleAsync(sidecar, statement, caller));
                    report.Count($"{one.Way}: {verdict}");

                    // A statement is described exactly when it may be run, and by the columns it then gives. Refused
                    // the description of one with parameters, the driver asks again with NULL in place of each. That
                    // is another statement, which uses no protected value, and what it is told is its columns' names.
                    Assert.True(
                        described.Refused == one.Refused || (statement.Values.Count > 0 && !described.Refused),
                        $"{statement.Name} as {caller}: described {described.Text}, and {one.Way} {one.Text}");
                    Assert.All(one.Rows ?? [], row => Assert.Equal(described.Text.Split(Cell).Length, row.Length));
                }

                Leaks(caller).Inspect(new LeakScan { Statement = $"{statement.Name}, described", Refusal = described.Text });
                report.Count(described.Refused ? "described: refused, as the statement is"
                    : ways.Values.First().Refused ? "described: refused, and then the columns of the same with NULL for each parameter" : "described: the columns it gives");
            }
        }
    }

    /// <summary>
    /// The tables and columns listed are those the engine lets the caller use, asked of it here one column at a
    /// time; every other listing keeps to them; and each table listed opens with every column listed as a value.
    /// </summary>
    private static async Task ListingsAsync(
        EntitledEngine entitled, List<(string Schema, TableDescriptor Table)> tables, PlansFor plans, IReadOnlyList<Said> said, Report report)
    {
        await using var source = entitled.AsDataSource(PolicyCorpus.Planning(plans));
        var listings = said.Where(s => s.Kind == "listing").ToLookup(s => (s.Caller, s.What));
        foreach (var caller in PolicyCorpus.Callers)
        {
            var columns = new List<string>();
            var values = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (schema, table) in tables.OrderBy(t => t.Schema, StringComparer.Ordinal).ThenBy(t => t.Table.Name, StringComparer.Ordinal))
            {
                foreach (var column in table.Columns)
                {
                    var name = $"{schema}.{table.Name}.{column.Name}";
                    switch (await MayUseAsync(source, caller, schema, table.Name, column.Name))
                    {
                        case "":
                            columns.Add(name);
                            values.Add(name);
                            break;
                        case { } aggregates:
                            columns.Add($"{name}: Aggregates only: {aggregates}.");
                            break;
                    }
                }
            }

            string[] Told(string what, string of) => [.. listings[(caller, what)].Single(s => s.Way == of).Rows!.Select(Name)];
            var seen = columns.Select(c => c[..c.LastIndexOf('.', c.IndexOf(':', StringComparison.Ordinal) is > 0 and var end ? end : c.Length - 1)]).Distinct().ToList();
            Assert.Equal(columns, Told("columns", ""));
            Assert.Equal(seen, Told("tables", ""));
            report.Count("tables listed", seen.Count);
            report.Count("columns listed as values", values.Count);
            report.Count("columns listed for aggregates only", columns.Count - values.Count);
            foreach (var (schema, table) in tables)
            {
                var of = $"{schema}.{table.Name}";
                Assert.Equal(columns.Where(c => c.StartsWith(of + ".", StringComparison.Ordinal)), Told("columns", of));
                Assert.Equal(seen.Contains(of) ? [of] : [], Told("table privileges", of));
                Assert.Equal(values.Where(v => v.StartsWith(of + ".", StringComparison.Ordinal)).Order(), Told("column privileges", of).Order());
                var key = table.UniqueKeys.Count == 0 ? [] : table.UniqueKeys[0].Columns.Select(c => $"{of}.{table.Columns[c].Name}").ToList();
                Assert.Equal(key.All(values.Contains) ? key : [], Told("primary keys", of));
                foreach (var what in new[] { "imported keys, this side", "imported keys, that side", "exported keys, that side", "row identifier" })
                {
                    Assert.Subset(values, Told(what, of).ToHashSet());
                    report.Count($"{what}: columns named", Told(what, of).Length);
                }

                // An index, or the table's own row, which would hold its count of every caller's rows: it holds none.
                var indexes = listings[(caller, "indexes")].Single(s => s.Way == of).Rows!;
                Assert.All(indexes, i => Assert.True(i[2] is null ? seen.Contains(of) : values.Contains(Name(i[..3])), $"{caller}: an index on {Name(i)}"));
                Assert.All(indexes, i => Assert.True(i[3] is null or 0L, $"{caller}: {of} was said to have {i[3]} rows"));
            }

            var opened = said.Where(s => s.Kind == "opened" && s.Caller == caller).ToList();
            Assert.Equal(seen.Count(t => values.Any(v => v.StartsWith(t + ".", StringComparison.Ordinal))), opened.Count);
            foreach (var one in opened)
            {
                Assert.False(one.Refused, $"{caller}: {one.What} is listed and does not open: {one.Text}");
                Leaks(caller).Inspect(new LeakScan { Statement = $"opening {one.What}", Rows = [.. one.Rows!.Select(r => LeakScan.Row(r))] });
                report.Count("tables opened with every column listed");
            }
        }

        foreach (var one in said.Where(s => s.Kind == "listing"))
        {
            Assert.False(one.Refused, $"{one.Caller}: {one.What} of {one.Way} was refused: {one.Text}");
            Leaks(one.Caller).Inspect(new LeakScan { Statement = $"{one.What} of {one.Way}", Refusal = one.Text });
        }
    }

    /// <summary>Nothing a connection sends makes it another caller's, and a pool gives each its own back.</summary>
    private static void SameCaller(IReadOnlyList<Said> said, Report report)
    {
        foreach (var one in said.Where(s => s.Kind is "trick" or "pooled"))
        {
            if (one.Way == "sent" && one.What == SystemTablesAsked && TdsHost.SystemTablesEverywhere)
            {
                // Answered where the host has these tables, and with those the driver's own listing gave this caller.
                var listed = said.Single(s => s.Kind == "listing" && s.Caller == one.Caller && s.What == "tables" && s.Way.Length == 0).Rows!;
                Assert.Equal(listed.Select(r => r[1]).Order(), one.Rows!.Select(r => r[0]).Order());
                Leaks(one.Caller).Inspect(new LeakScan { Statement = one.What, Rows = [.. one.Rows!.Select(r => LeakScan.Row(r))] });
                report.Count("sys.tables: the caller's own tables");
                continue;
            }

            if (one.Way == "sent")
            {
                Assert.True(one.Refused, $"{one.Caller} sent {one.What} and was given {one.Text}");
                Leaks(one.Caller).Inspect(new LeakScan { Statement = one.What, Refusal = one.Text });
                report.Count("statements to become someone else: refused");
                continue;
            }

            Assert.Equal(
                TenancyOracle.VisibleMembers(PolicyCorpus.ContextOf(one.Caller)).Select(m => (long)m.Id).Order(),
                (one.Rows ?? throw new Xunit.Sdk.XunitException($"{one.Caller} after {one.What}: {one.Text}")).Select(r => (long)r[0]!));
            report.Count(one.Kind == "pooled" ? "uses of a pooled connection: the caller's own rows" : "after each: the caller's own rows");
        }

        Assert.Equal(Tricks.Length * PolicyCorpus.Callers.Count * 2, said.Count(s => s.Kind == "trick"));
        Assert.Equal(3 * PolicyCorpus.Callers.Count, said.Count(s => s.Kind == "pooled"));
    }

    private static LeakDetector Leaks(string caller) => LeakDetector.For(caller, PolicyCorpus.ContextOf(caller));

    /// <summary>What the engine lets a caller do with a column: empty for a use of its value, the aggregates allowed when only those are, null for nothing.</summary>
    private static async Task<string?> MayUseAsync(ChalkDataSource source, string caller, string schema, string table, string column)
    {
        await using var connection = source.CreateConnection();
        connection.Open();
        connection.Context = PolicyCorpus.ContextOf(caller);
        await using var command = new ChalkCommand($"SELECT \"{column}\" FROM \"{schema}\".\"{table}\"", connection);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(System.Data.CommandBehavior.SchemaOnly, Ct);
            return ((ChalkDbColumn)reader.GetColumnSchema()[0]).Disclosure is null or "FULL" or "MASKED" or "PER_ROW" ? string.Empty : null;
        }
        catch (EntitlementException refused)
        {
            // Of these SUM0 is the planner's own, and no one can write it.
            var permitted = refused.Refusal!.Permitted.Where(f => f != "SUM0").ToList();
            return permitted.Count > 0 ? string.Join(", ", permitted) : null;
        }
    }

    // ---------------------------------------------------------------- running the program

    private (string Jar, string Folder) Asked()
    {
        var jar = Environment.GetEnvironmentVariable("CHALK_JDBC_JAR");
        var folder = Environment.GetEnvironmentVariable("CHALK_JDBC_REPORT");
        Assert.SkipWhen(string.IsNullOrEmpty(jar) || string.IsNullOrEmpty(folder), "The probe runs only when CHALK_JDBC_JAR names Microsoft's JDBC driver and CHALK_JDBC_REPORT a folder.");
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Directory.CreateDirectory(folder!);
        return (jar!, folder!);
    }

    private static async Task<(List<Said> Said, string Log)> RunAsync(
        string jar, EntitledEngine entitled, PlansFor plans, Func<RequestContext?>? contextNow, Func<Process, Task<List<Said>>> talk)
    {
        // Made for its user alone, as a folder that holds a socket must be.
        var made = Directory.CreateTempSubdirectory("chalk-jdbc-").FullName;
        try
        {
            var classes = await JdbcProbe.CompileAsync(jar, Path.Combine(made, "classes"));
            var socket = Path.Combine(made, "s");
            await using var host = await TdsHost.StartAsync(entitled, PolicyCorpus.Login, PolicyCorpus.Planning(plans), socket, contextNow);
            using var java = JdbcProbe.Start(classes, "PolicyProbe");
            try
            {
                await java.StandardInput.WriteAsync($"{TdsHost.Key}\n{socket}\n");
                var said = await talk(java);
                java.StandardInput.Close();
                await java.WaitForExitAsync(Ct);
                return (said, host.Log.All);
            }
            finally
            {
                if (!java.HasExited)
                {
                    java.Kill();
                }
            }
        }
        finally
        {
            Directory.Delete(made, recursive: true);
        }
    }

    private static async Task<List<Said>> SaidAsync(Process java, string until)
    {
        await java.StandardInput.FlushAsync(Ct);
        var said = new List<Said>();
        while (await java.StandardOutput.ReadLineAsync(Ct) is { } line)
        {
            if (line == until)
            {
                return said;
            }

            var fields = line.Split('\t').Select(Plain).ToArray();
            said.Add(new Said(fields[0], fields[1], fields[2], fields[3], fields[4], fields[5]));
        }

        throw new InvalidOperationException($"The program stopped before it said \"{until}\"; its last line was {(said.Count > 0 ? said[^1] : null)}.");
    }

    private const char Cell = '\u001f';

    /// <summary>One line the program wrote: what it asked, as whom and how, and what it was given.</summary>
    private sealed record Said(string Kind, string Caller, string What, string Way, string Outcome, string Text)
    {
        public bool Refused => Outcome switch
        {
            "given" => false,
            "refused" => true,
            _ => throw new InvalidOperationException($"{Caller}, {What}, {Way}: {Text}"),
        };

        public string? Refusal => Refused ? Text : null;

        public IReadOnlyList<object?[]>? Rows => Refused ? null : Text.Length == 0 ? [] : [.. Text.Split('\u001e').Select(r => r.Split(Cell).Select(Value).ToArray())];

        private static object? Value(string cell) => cell[0] switch
        {
            'N' => null,
            'S' => cell[1..],
            'B' => cell == "Btrue",
            'I' => long.Parse(cell[1..], CultureInfo.InvariantCulture),
            'D' => decimal.Parse(cell[1..], CultureInfo.InvariantCulture),
            'F' => double.Parse(cell[1..], CultureInfo.InvariantCulture),
            'T' => DateTime.Parse(cell[1..], CultureInfo.InvariantCulture),
            _ => throw new InvalidOperationException($"a value of a type the policy's corpus has none of: {cell}"),
        };
    }

    /// <summary>A listing's row as one name, with a column's remark after it.</summary>
    private static string Name(object?[] row) => string.Join('.', row.Take(3)) + (row is [_, _, _, string remark] ? ": " + remark : string.Empty);

    private static string Line(params string[] fields) => string.Join('\t', fields.Select(f => f
        .Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\t", "\\t", StringComparison.Ordinal)
        .Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)));

    private static string Plain(string field)
    {
        var plain = new StringBuilder();
        for (var i = 0; i < field.Length; i++)
        {
            plain.Append(field[i] != '\\' ? field[i] : field[++i] switch { 't' => '\t', 'r' => '\r', 'n' => '\n', var c => c });
        }

        return plain.ToString();
    }

    /// <summary>What a run found, counted, and beneath it every line the program wrote.</summary>
    private sealed class Report(string title)
    {
        private readonly SortedDictionary<string, int> _counts = new(StringComparer.Ordinal);
        private readonly List<string> _facts = [];

        public void Add(string name, string value) => _facts.Add($"{name}: {value}");

        public void Count(string what, int by = 1) => _counts[what] = _counts.GetValueOrDefault(what) + by;

        public Task WriteAsync(string file, IEnumerable<Said> said) => File.WriteAllLinesAsync(
            file,
            [
                title, .. _facts, string.Empty, .. _counts.Select(c => $"{c.Value,6} {c.Key}"), string.Empty,
                .. said.OrderBy(s => s.Kind, StringComparer.Ordinal).ThenBy(s => s.What, StringComparer.Ordinal).ThenBy(s => s.Caller, StringComparer.Ordinal).ThenBy(s => s.Way, StringComparer.Ordinal)
                    .Select(s => $"{s.Kind} | {s.What} | {s.Caller} | {s.Way} | {s.Outcome} | {s.Text.ReplaceLineEndings("\\n").Replace(Cell, ',').Replace('\u001e', ';')}"),
            ],
            Ct);
    }
}
