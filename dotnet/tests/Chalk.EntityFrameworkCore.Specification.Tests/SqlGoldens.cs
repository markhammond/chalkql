using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Xunit.Sdk;

namespace Chalk.EntityFrameworkCore.Specification.Tests;

/// <summary>
/// Each test's SQL as goldens, as EF Core's own provider suites pin it with <c>AssertSql</c> (design 83 §5): the
/// statements the provider sent, recorded per suite in <c>Goldens/</c> and compared after every test, so a change to
/// the SQL the provider writes shows as a failing diff even when the answer stays the same.
/// </summary>
/// <remarks>
/// <para>
/// A test's statements are what EF Core's own SQL logger captures between the suite's constructor, which clears it,
/// and the end of the test: every command executed, and every command that failed, refused by ChalkQL included. The
/// synchronous and asynchronous runs of a theory send the same SQL, so both are compared with one golden.
/// </para>
/// <para>
/// Set <c>CHALK_RECORD_SQL=1</c> to write the goldens instead of comparing: a run that records rewrites each suite's
/// file from what its tests sent. Only the in-process run keeps goldens: the SQL EF Core writes does not depend on
/// where ChalkQL reads the rows, and a test of the SQLite run that fails part way would only fail twice. A test that
/// cancels a query part way sends what the cancellation leaves it time to, so it has no golden.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = true)]
public sealed class SqlGoldensAttribute : BeforeAfterTestAttribute
{
    public override void After(MethodInfo methodUnderTest) => SqlGoldens.Check(methodUnderTest);
}

/// <summary>The goldens, their files and the suites that report to them.</summary>
public static class SqlGoldens
{
    private const string Marker = "-- test: ";
    private const string Separator = "-- statement";

    private static readonly bool Recording = Environment.GetEnvironmentVariable("CHALK_RECORD_SQL") == "1";

    private static readonly ConcurrentDictionary<Type, (TestSqlLoggerFactory Log, bool Records)> Suites = new();

    private static readonly ConcurrentDictionary<string, Golden> Files = new(StringComparer.Ordinal);

    /// <summary>Where a suite's statements come from, and whether it is the run that keeps goldens.</summary>
    public static void Track(object suite, TestSqlLoggerFactory log, bool keepsGoldens) =>
        Suites[suite.GetType()] = (log, keepsGoldens);

    internal static void Check(MethodInfo method)
    {
        var type = method.ReflectedType ?? throw new InvalidOperationException("a test method with no type");
        if (!Suites.TryGetValue(type, out var suite)
            || !suite.Records
            || method.Name.EndsWith("_can_be_canceled", StringComparison.Ordinal))
        {
            return;
        }

        var golden = Files.GetOrAdd(NameOf(type), name => Golden.Load(name));
        var sent = suite.Log.SqlStatements.Select(Normalised).ToList();
        if (Recording)
        {
            golden.Record(method.Name, sent);
            return;
        }

        if (!golden.Statements.TryGetValue(method.Name, out var expected))
        {
            throw new XunitException(
                $"{method.Name} has no SQL golden in {golden.Path}; record the goldens with CHALK_RECORD_SQL=1.");
        }

        if (!expected.SequenceEqual(sent, StringComparer.Ordinal))
        {
            throw new XunitException(
                $"{method.Name} sent other SQL than its golden in {golden.Path}." + Environment.NewLine
                + "Expected:" + Environment.NewLine + Text(expected) + Environment.NewLine
                + "Sent:" + Environment.NewLine + Text(sent));
        }
    }

    /// <summary>The suite a test class reports for: <c>NorthwindWhere</c> for both of that suite's runs.</summary>
    private static string NameOf(Type type)
    {
        var name = type.Name;
        foreach (var suffix in new[] { "QuerySqliteChalkTest", "QueryChalkTest", "SqliteChalkTest", "ChalkTest" })
        {
            if (name.EndsWith(suffix, StringComparison.Ordinal))
            {
                return name[..^suffix.Length];
            }
        }

        return name;
    }

    private static string Normalised(string statement) => statement.Replace("\r\n", "\n").Trim();

    private static string Text(IReadOnlyList<string> statements) =>
        statements.Count == 0 ? "(none)" : string.Join("\n" + Separator + "\n", statements);

    /// <summary>One suite's file: per test, the statements it sent, in order.</summary>
    private sealed class Golden
    {
        private readonly object _gate = new();

        private Golden(string path, Dictionary<string, List<string>> statements)
        {
            Path = path;
            Statements = statements;
        }

        public string Path { get; }

        public Dictionary<string, List<string>> Statements { get; }

        public static Golden Load(string suite)
        {
            var path = System.IO.Path.Combine(Directory(), suite + ".sql");
            var statements = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            if (!Recording && File.Exists(path))
            {
                string? test = null;
                var current = new StringBuilder();
                foreach (var line in File.ReadAllLines(path))
                {
                    if (line.StartsWith(Marker, StringComparison.Ordinal))
                    {
                        Flush(statements, test, current);
                        test = line[Marker.Length..];
                        statements[test] = [];
                    }
                    else if (line == Separator)
                    {
                        Flush(statements, test, current);
                    }
                    else
                    {
                        current.Append(line).Append('\n');
                    }
                }

                Flush(statements, test, current);
            }

            return new Golden(path, statements);
        }

        public void Record(string test, List<string> sent)
        {
            lock (_gate)
            {
                if (Statements.TryGetValue(test, out var earlier) && !earlier.SequenceEqual(sent, StringComparer.Ordinal))
                {
                    throw new XunitException(
                        $"{test} sent other SQL in its synchronous run than in its asynchronous one, so it has no single "
                        + "golden.");
                }

                Statements[test] = sent;
                var file = new StringBuilder();
                foreach (var (name, statements) in Statements.OrderBy(e => e.Key, StringComparer.Ordinal))
                {
                    file.Append(Marker).Append(name).Append('\n');
                    foreach (var statement in statements)
                    {
                        file.Append(Separator).Append('\n').Append(statement).Append('\n');
                    }
                }

                System.IO.Directory.CreateDirectory(Directory());
                File.WriteAllText(Path, file.ToString());
            }
        }

        private static void Flush(Dictionary<string, List<string>> statements, string? test, StringBuilder current)
        {
            if (test is not null && current.Length > 0)
            {
                statements[test].Add(current.ToString().Trim());
            }

            current.Clear();
        }

        /// <summary>The project's own <c>Goldens</c> folder, three levels above the test assembly's.</summary>
        private static string Directory() =>
            System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Goldens"));
    }
}
