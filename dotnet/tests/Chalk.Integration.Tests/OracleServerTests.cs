using System.Text;
using Apache.Arrow;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.Conformance;
using Chalk.Sources.Oracle;
using Chalk.TestKit;
using Oracle.ManagedDataAccess.Client;
using CatalogContext = Chalk.Catalog.CatalogContext;

namespace Chalk.Integration.Tests;

/// <summary>
/// The Oracle source against a server (design 93): 26ai Free here, and 18c and 21c Express Edition
/// in CI, each through <see cref="OracleSources.Builder(string, string, string)"/> as a host builds
/// it. The release it reads, its discovery, the kit, time limits, and one statement per thing Oracle
/// might answer differently from ChalkQL, each run with everything pushed and again with nothing.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class OracleServerTests(SharedSidecar sidecar, SharedOracle oracle)
{
    private const string Table = "probe";

    /// <summary>The first release Oracle states costs <c>FETCH NEXT n ROWS ONLY</c> for its first rows.</summary>
    private const int FirstRowsCostedFrom = 19;

    /// <summary>
    /// The first release measured to answer <c>? = 1 OR x = ?</c> through an index on <c>x</c>. 21c reads
    /// the table for it, and for <c>? IS NULL OR x = ?</c> written by hand, which ChalkQL sends no longer.
    /// </summary>
    private const int OptionalFilterSeeksFrom = 23;

    /// <summary>
    /// The statements, each named for the difference it looks for, with its parameters. Two of the
    /// MySQL probes are left out as not about Oracle's answers: <c>CONCAT</c> in a predicate, which
    /// ChalkQL doesn't plan, and a division by zero, which ChalkQL refuses as Oracle does.
    /// </summary>
    private static readonly (string Name, string Sql, object?[]? Parameters)[] Probes =
    [
        ("a backslash in a literal", "SELECT id FROM ora.probe WHERE s = 'C:\\temp'", null),
        ("a literal ending in a backslash", "SELECT id FROM ora.probe WHERE s = 'x\\' OR id = 1", null),
        ("a backslash in a LIKE pattern", "SELECT id FROM ora.probe WHERE s LIKE 'a\\%'", null),
        ("LIKE with ESCAPE", "SELECT id FROM ora.probe WHERE s LIKE 'a!%%' ESCAPE '!'", null),
        ("|| in a predicate", "SELECT id FROM ora.probe WHERE s || '-' || t = 'a-b'", null),
        ("|| in the select list", "SELECT id, s || t AS st FROM ora.probe", null),
        ("trailing space in =", "SELECT id FROM ora.probe WHERE s = 'pad'", null),
        ("trailing space in GROUP BY", "SELECT s, COUNT(*) AS n FROM ora.probe GROUP BY s", null),
        ("trailing space in DISTINCT", "SELECT DISTINCT s FROM ora.probe", null),
        ("trailing space in a join", "SELECT a.id, b.id AS bid FROM ora.probe a JOIN ora.probe b ON a.s = b.s", null),
        ("tab against the padding", "SELECT id FROM ora.probe WHERE s < 'pad'", null),
        ("ORDER BY a string with NULLs", "SELECT id, s FROM ora.probe ORDER BY s, id", null),
        ("ORDER BY DESC NULLS FIRST", "SELECT id, s FROM ora.probe ORDER BY s DESC NULLS FIRST, id", null),
        ("integer division in a predicate", "SELECT id FROM ora.probe WHERE i / 3 = 2", null),
        ("integer division projected", "SELECT id, i / 3 AS q FROM ora.probe", null),
        ("MOD of a negative", "SELECT id, MOD(i, 3) AS m FROM ora.probe", null),
        ("BITAND", "SELECT id, BITAND(i, 6) AS b, BITAND(i, -2) AS m FROM ora.probe", null),
        ("BITAND at the edges", "SELECT id, BITAND(CAST(i AS BIGINT), 9223372036854775807) AS b, BITAND(CAST(i AS BIGINT), -9223372036854775807) AS m FROM ora.probe", null),
        ("BITAND in a predicate", "SELECT id FROM ora.probe WHERE BITAND(i, 1) = 1", null),
        ("BITAND with a parameter", "SELECT id FROM ora.probe WHERE BITAND(i, ?) <> 0", [4]),
        ("the other bitwise functions", "SELECT id, BITOR(i, 6) AS o, BITXOR(i, 6) AS x, BITNOT(i) AS n FROM ora.probe", null),
        ("SUM of an integer", "SELECT SUM(i) AS s FROM ora.probe", null),
        ("AVG of an integer", "SELECT AVG(i) AS a FROM ora.probe", null),
        ("SUM of a decimal", "SELECT SUM(n) AS s FROM ora.probe", null),
        ("decimal times an integer", "SELECT id, n * 2 AS n2 FROM ora.probe", null),
        ("an integer times a decimal", "SELECT id, i * 1.5 AS v, 0.25 - i AS w FROM ora.probe", null),
        ("an integer divided by a decimal", "SELECT id, i / 2.5 AS v FROM ora.probe", null),
        ("a decimal divided by an integer", "SELECT id, 2.5 / NULLIF(i, 0) AS v FROM ora.probe", null),
        ("MOD of an integer by a decimal", "SELECT id, MOD(i, 2.5) AS v, i % -0.75 AS w FROM ora.probe", null),
        ("MOD of a decimal", "SELECT id, MOD(n, 0.0825) AS v, MOD(n, 7) AS w FROM ora.probe", null),
        ("decimals of two scales", "SELECT id, n * 0.0825 AS v, n + 0.0000001 AS w, n / 0.0825 AS x FROM ora.probe", null),
        ("an integer times a decimal in a predicate", "SELECT id FROM ora.probe WHERE i * 1.5 > 10 AND MOD(i, 2.5) < 3", null),
        ("a sum of an integer times a decimal", "SELECT SUM(i * 1.5) AS v, SUM(n * 0.0825) FILTER (WHERE i * 0.5 > 1) AS w FROM ora.probe", null),
        ("a comparison projected", "SELECT id, i > 5 AS big FROM ora.probe", null),
        ("decimals that share no type", "SELECT id FROM ora.probe WHERE CAST(n AS DECIMAL(38, 18)) < CAST(i AS DECIMAL(38, 0))", null),
        ("equal decimals that share no type", "SELECT id FROM ora.probe WHERE CAST(n AS DECIMAL(38, 18)) = CAST(n AS DECIMAL(38, 0))", null),
        ("a list of decimals that share no type", "SELECT id FROM ora.probe WHERE CAST(n AS DECIMAL(38, 18)) IN (CAST(i AS DECIMAL(38, 0)), CAST(n AS DECIMAL(38, 0)))", null),
        ("NULLIF of decimals that share no type", "SELECT id FROM ora.probe WHERE NULLIF(CAST(n AS DECIMAL(38, 18)), CAST(n AS DECIMAL(38, 0))) IS NULL", null),
        ("a join on decimals that share no type", "SELECT a.id, b.id AS bid FROM ora.probe a JOIN ora.probe b ON CAST(a.n AS DECIMAL(38, 18)) = CAST(b.n AS DECIMAL(38, 0))", null),
        ("a sum against a finer constant", "SELECT id FROM ora.probe GROUP BY id HAVING SUM(n) > 1.00000000005", null),
        ("two sums of different scales", "SELECT id FROM ora.probe GROUP BY id HAVING SUM(n) > SUM(i * 1.5)", null),
        ("a choice of decimals that share no type", "SELECT id, COALESCE(CAST(n AS DECIMAL(38, 18)), CAST(i AS DECIMAL(38, 0))) AS v FROM ora.probe", null),
        ("a choice of two sums of different scales", "SELECT id, CASE WHEN id = 1 THEN SUM(i) ELSE SUM(n * 1.5) END AS v FROM ora.probe GROUP BY id", null),
        ("a union of decimals that share no type", "SELECT CAST(n AS DECIMAL(38, 18)) AS v FROM ora.probe WHERE id < 4 UNION ALL SELECT CAST(i AS DECIMAL(38, 0)) FROM ora.probe WHERE id > 3", null),
        ("a computed decimal against a parameter", "SELECT id FROM ora.probe WHERE i * 1.5 > ? AND i * 1.5 IN (?, ?, 15)", [1.5m, 3m, 7.5m]),
        ("a boolean column", "SELECT id FROM ora.probe WHERE flag", null),
        ("a boolean column projected", "SELECT id, flag FROM ora.probe", null),
        ("CHAR_LENGTH of a multibyte string", "SELECT id FROM ora.probe WHERE CHAR_LENGTH(s) = 4", null),
        ("UPPER", "SELECT id, UPPER(s) AS u FROM ora.probe", null),
        ("SUBSTRING", "SELECT id, SUBSTRING(s FROM 2 FOR 2) AS sub FROM ora.probe", null),
        ("POSITION", "SELECT id, POSITION('a' IN s) AS p FROM ora.probe", null),
        ("TRIM", "SELECT id, TRIM(s) AS t FROM ora.probe", null),
        ("CAST to VARCHAR", "SELECT id, CAST(i AS VARCHAR) AS v FROM ora.probe", null),
        ("CAST to VARCHAR(n)", "SELECT id, CAST(s AS VARCHAR(2)) AS v FROM ora.probe", null),
        ("CAST to CHAR(n)", "SELECT id, CAST(s AS CHAR(4)) AS v FROM ora.probe", null),
        ("CAST to VARCHAR(0)", "SELECT id, CAST(s AS VARCHAR(0)) AS v FROM ora.probe", null),
        ("CAST a number to VARCHAR(n)", "SELECT id, CAST(i AS VARCHAR(2)) AS v FROM ora.probe", null),
        ("CAST an emoji to VARCHAR(n)", "SELECT id, CAST('a\U0001F600bc' AS VARCHAR(2)) AS v FROM ora.probe", null),
        ("CAST a combining accent to VARCHAR(n)", "SELECT id, CAST(s || 'e\u0301x' AS VARCHAR(3)) AS v FROM ora.probe", null),
        ("CAST to VARCHAR(n) in a predicate", "SELECT id FROM ora.probe WHERE CAST(s AS VARCHAR(3)) = 'pad'", null),
        ("CAST to VARCHAR(n) equal to an empty string", "SELECT id FROM ora.probe WHERE CAST(s AS VARCHAR(3)) = ''", null),
        ("LEFT and RIGHT", "SELECT id, LEFT(s, 2) AS l, RIGHT(s, 2) AS r FROM ora.probe", null),
        ("LEFT and RIGHT in a predicate", "SELECT id FROM ora.probe WHERE LEFT(s, 1) = 'p' AND RIGHT(s, 1) = 'd'", null),
        ("LEFT of a column's length", "SELECT id FROM ora.probe WHERE LEFT(s, id) = 'a'", null),
        ("CAST a parameter to VARCHAR(n)", "SELECT id FROM ora.probe WHERE s = CAST(? AS VARCHAR(3))", ["pads"]),
        ("CAST an emoji parameter to VARCHAR(n)", "SELECT id, CAST(? AS VARCHAR(2)) AS v FROM ora.probe", ["a\U0001F600bc"]),
        ("CAST to INTEGER", "SELECT id, CAST(n AS INTEGER) AS v FROM ora.probe", null),
        ("CAST to DOUBLE", "SELECT id, CAST(i AS DOUBLE) AS v FROM ora.probe", null),
        ("CAST a string to a date", "SELECT id FROM ora.probe WHERE d = CAST('2026-03-01' AS DATE)", null),
        ("IS NOT DISTINCT FROM", "SELECT id FROM ora.probe WHERE s IS NOT DISTINCT FROM t", null),
        ("EXTRACT", "SELECT id, EXTRACT(YEAR FROM d) AS y, EXTRACT(MONTH FROM ts) AS m FROM ora.probe", null),
        ("a date plus an interval", "SELECT id FROM ora.probe WHERE d + INTERVAL '1' DAY = DATE '2026-03-02'", null),
        ("a timestamp literal with micros", "SELECT id FROM ora.probe WHERE ts > TIMESTAMP '2026-01-01 00:00:00.000001'", null),
        ("FLOOR of a timestamp", "SELECT id, FLOOR(ts TO HOUR) AS h FROM ora.probe", null),
        ("LIMIT and OFFSET", "SELECT id FROM ora.probe ORDER BY id LIMIT 3 OFFSET 2", null),
        ("FULL JOIN", "SELECT a.id, b.id AS bid FROM ora.probe a FULL JOIN ora.probe b ON a.i = b.i + 100", null),
        ("a window", "SELECT id, ROW_NUMBER() OVER (ORDER BY id) AS r FROM ora.probe", null),
        ("COUNT DISTINCT", "SELECT COUNT(DISTINCT s) AS n FROM ora.probe", null),
        ("CASE", "SELECT id, CASE WHEN i > 0 THEN 'pos' WHEN i < 0 THEN 'neg' ELSE 'zero' END AS c FROM ora.probe", null),
        ("COALESCE", "SELECT id, COALESCE(s, 'none') AS c FROM ora.probe", null),
        ("an empty string", "SELECT id FROM ora.probe WHERE s = ''", null),
        ("IN over strings", "SELECT id FROM ora.probe WHERE s IN ('a', 'café', 'pad')", null),
        ("not equal to an empty string", "SELECT id FROM ora.probe WHERE s <> ''", null),
        ("|| with a NULL", "SELECT id, s || t AS st FROM ora.probe WHERE id IN (1, 3, 8, 11)", null),
        ("a SUBSTRING past the end", "SELECT id FROM ora.probe WHERE SUBSTRING(s FROM 10) IS NULL", null),
        ("TRIM to nothing", "SELECT id, TRIM(s) AS t FROM ora.probe WHERE id = 1", null),
        ("CHAR_LENGTH of an empty literal", "SELECT id, CHAR_LENGTH(s || '') AS n FROM ora.probe WHERE id IN (1, 11)", null),
        ("a row value greater than", "SELECT id FROM ora.probe WHERE (i, id) > (5, 1)", null),
        ("a row value in a keyset page", "SELECT id, i FROM ora.probe WHERE (i, id) > (0, 0) ORDER BY i, id FETCH FIRST 3 ROWS ONLY", null),
        ("a decimal quotient", "SELECT id, n / 3 AS q FROM ora.probe", null),
        ("an integer quotient of negatives", "SELECT id, i / -4 AS q FROM ora.probe", null),
        ("ORDER BY ASC NULLS FIRST", "SELECT id, s FROM ora.probe ORDER BY s ASC NULLS FIRST, id", null),
        ("a parameter", "SELECT id FROM ora.probe WHERE i > ?", [3L]),
        ("an empty-string parameter", "SELECT id FROM ora.probe WHERE s = ?", [""]),
        ("not equal to an empty-string parameter", "SELECT id FROM ora.probe WHERE s <> ?", [""]),
        ("a string parameter", "SELECT id FROM ora.probe WHERE s = ?", ["a"]),
        ("less than a string parameter", "SELECT id FROM ora.probe WHERE s < ?", ["b"]),
        ("LIKE an empty-string parameter", "SELECT id FROM ora.probe WHERE s LIKE ?", [""]),
        ("distinct from an empty-string parameter", "SELECT id FROM ora.probe WHERE s IS DISTINCT FROM ?", [""]),
        ("not distinct from a string parameter", "SELECT id FROM ora.probe WHERE s IS NOT DISTINCT FROM ?", ["pad"]),
        ("not distinct from an empty-string parameter", "SELECT id FROM ora.probe WHERE s IS NOT DISTINCT FROM ?", [""]),
        ("a list of string parameters", "SELECT id FROM ora.probe WHERE s IN (?, ?, ?)", ["a", "café", "pad"]),
        ("a list with an empty string and a NULL", "SELECT id FROM ora.probe WHERE s IN (?, ?, ?)", ["a", "", null]),
        ("a list of empty strings", "SELECT id FROM ora.probe WHERE s IN (?, ?)", ["", ""]),
        ("a list with an empty string, or id 11", "SELECT id FROM ora.probe WHERE s IN (?, ?) OR id = 11", ["", "a"]),
        ("a list with an empty literal", "SELECT id FROM ora.probe WHERE s IN ('a', '', 'pad')", null),
        ("not in a list of string parameters", "SELECT id FROM ora.probe WHERE s NOT IN (?, ?)", ["a", "pad"]),
        ("not in a list with an empty string", "SELECT id FROM ora.probe WHERE s NOT IN (?, ?)", ["a", ""]),
        ("not in a list with a NULL", "SELECT id FROM ora.probe WHERE s NOT IN (?, ?)", ["a", null]),
        ("not in a list of literals", "SELECT id FROM ora.probe WHERE s NOT IN ('a', 'pad', 'café')", null),
        ("not in a list with an empty literal", "SELECT id FROM ora.probe WHERE s NOT IN ('a', '')", null),
        ("NOT over a list and another condition", "SELECT id FROM ora.probe WHERE NOT (s IN (?, ?) AND i > 0)", ["", "a"]),
        ("a list as a value", "SELECT id, s IN (?, ?) AS listed FROM ora.probe", ["", "a"]),
        ("a list in CASE", "SELECT id, CASE WHEN s IN (?, ?) THEN 'y' ELSE 'n' END AS listed FROM ora.probe", ["", "a"]),
        ("a list that is not true", "SELECT id FROM ora.probe WHERE (s IN (?, ?)) IS NOT TRUE", ["", "a"]),
        ("NOT LIKE an empty-string parameter", "SELECT id FROM ora.probe WHERE s NOT LIKE ?", [""]),
        ("NOT less than an empty-string parameter", "SELECT id FROM ora.probe WHERE NOT (s < ?)", [""]),
        ("at or below an empty-string parameter, or id 1", "SELECT id FROM ora.probe WHERE s <= ? OR id = 1", [""]),
        ("an outer join on an empty-string parameter", "SELECT a.id, b.id AS bid FROM ora.probe a LEFT JOIN ora.probe b ON a.id = b.id AND b.s = ?", [""]),
        ("an outer join on a string parameter", "SELECT a.id, b.id AS bid FROM ora.probe a LEFT JOIN ora.probe b ON a.id = b.id AND b.s = ?", ["a"]),
        ("an optional filter switched off by NULL, a value", "SELECT id FROM ora.probe WHERE ? IS NULL OR s = ?", ["a", "a"]),
        ("an optional filter switched off by NULL, NULL", "SELECT id FROM ora.probe WHERE ? IS NULL OR s = ?", [null, null]),
        ("an optional filter switched off by NULL, an empty string", "SELECT id FROM ora.probe WHERE ? IS NULL OR s = ?", ["", ""]),
        ("an optional filter switched off by an empty string, a value", "SELECT id FROM ora.probe WHERE ? = '' OR s = ?", ["a", "a"]),
        ("an optional filter switched off by an empty string, NULL", "SELECT id FROM ora.probe WHERE ? = '' OR s = ?", [null, null]),
        ("an optional filter switched off by an empty string, an empty string", "SELECT id FROM ora.probe WHERE ? = '' OR s = ?", ["", ""]),
        ("an optional filter switched off by either, a value", "SELECT id FROM ora.probe WHERE COALESCE(CAST(? AS VARCHAR), '') = '' OR s LIKE ?", ["a", "a%"]),
        ("an optional filter switched off by either, NULL", "SELECT id FROM ora.probe WHERE COALESCE(CAST(? AS VARCHAR), '') = '' OR s LIKE ?", [null, null]),
        ("an optional filter switched off by either, an empty string", "SELECT id FROM ora.probe WHERE COALESCE(CAST(? AS VARCHAR), '') = '' OR s LIKE ?", ["", ""]),
        ("NOT an optional filter, a value", "SELECT id FROM ora.probe WHERE NOT (? = '' OR i > 5)", ["a"]),
        ("NOT an optional filter, NULL", "SELECT id FROM ora.probe WHERE NOT (? = '' OR i > 5)", [null]),
        ("NOT an optional filter, an empty string", "SELECT id FROM ora.probe WHERE NOT (? = '' OR i > 5)", [""]),
        ("a filter on a parameter alone, a value", "SELECT id FROM ora.probe WHERE ? <> ''", ["a"]),
        ("a filter on a parameter alone, NULL", "SELECT id FROM ora.probe WHERE ? <> ''", [null]),
        ("a filter on a parameter alone, an empty string", "SELECT id FROM ora.probe WHERE ? <> ''", [""]),
        ("a filter on a parameter in CASE, a value", "SELECT id FROM ora.probe WHERE CASE WHEN ? = '' THEN i > 5 ELSE s = 'a' END", ["a"]),
        ("a filter on a parameter in CASE, NULL", "SELECT id FROM ora.probe WHERE CASE WHEN ? = '' THEN i > 5 ELSE s = 'a' END", [null]),
        ("a filter on a parameter in CASE, an empty string", "SELECT id FROM ora.probe WHERE CASE WHEN ? = '' THEN i > 5 ELSE s = 'a' END", [""]),
        ("above a string parameter, a value", "SELECT id FROM ora.probe WHERE s > ?", ["pad"]),
        ("above a string parameter, NULL", "SELECT id FROM ora.probe WHERE s > ?", [null]),
        ("above a string parameter, an empty string", "SELECT id FROM ora.probe WHERE s > ?", [""]),
        ("above a string parameter, or id 1, NULL", "SELECT id FROM ora.probe WHERE s > ? OR id = 1", [null]),
        ("above a string parameter, or id 1, an empty string", "SELECT id FROM ora.probe WHERE s > ? OR id = 1", [""]),
        ("NOT above a string parameter, a value", "SELECT id FROM ora.probe WHERE NOT (s > ?)", ["pad"]),
        ("NOT above a string parameter, NULL", "SELECT id FROM ora.probe WHERE NOT (s > ?)", [null]),
        ("NOT above a string parameter, an empty string", "SELECT id FROM ora.probe WHERE NOT (s > ?)", [""]),
        ("a keyset page after one string, a value", "SELECT id, s FROM ora.probe WHERE s > ? ORDER BY s, id FETCH FIRST 3 ROWS ONLY", ["a"]),
        ("a keyset page after one string, NULL", "SELECT id, s FROM ora.probe WHERE s > ? ORDER BY s, id FETCH FIRST 3 ROWS ONLY", [null]),
        ("a keyset page after one string, an empty string", "SELECT id, s FROM ora.probe WHERE s > ? ORDER BY s, id FETCH FIRST 3 ROWS ONLY", [""]),
        ("no match for an empty-string parameter", "SELECT a.id FROM ora.probe a WHERE NOT EXISTS (SELECT 1 FROM ora.probe b WHERE b.id = a.id AND b.s = ?)", [""]),
        ("a boolean parameter", "SELECT id FROM ora.probe WHERE flag = ?", [true]),
        ("NOT a boolean column", "SELECT id FROM ora.probe WHERE NOT flag", null),
        ("a boolean column in CASE", "SELECT id, CASE WHEN flag THEN 'y' ELSE 'n' END AS f FROM ora.probe", null),
        ("a double parameter keeps its last digit", "SELECT id FROM ora.probe WHERE id = 1 AND ? > CAST(0.3 AS DOUBLE)", [0.1 + 0.2]),
        ("a timestamp parameter to the microsecond", "SELECT id FROM ora.probe WHERE ts = ?", [new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Unspecified).AddTicks(10)]),
        ("a keyset page from parameters", "SELECT id, i FROM ora.probe WHERE (i, id) > (?, ?) ORDER BY i, id FETCH FIRST 3 ROWS ONLY", [5L, 1L]),
        ("a keyset page over a string cursor", "SELECT id, s FROM ora.probe WHERE (s, id) > (?, ?) ORDER BY s, id FETCH FIRST 3 ROWS ONLY", ["a", 0L]),
        ("a keyset page from an empty-string cursor", "SELECT id, s FROM ora.probe WHERE (s, id) > (?, ?) ORDER BY s, id FETCH FIRST 3 ROWS ONLY", ["", 0L]),
        ("a keyset page from a NULL cursor", "SELECT id, s FROM ora.probe WHERE (s, id) > (?, ?) ORDER BY s, id FETCH FIRST 3 ROWS ONLY", [null, 0L]),
        ("at or above a string parameter", "SELECT id FROM ora.probe WHERE s >= ?", ["pad"]),
        ("at or above an empty-string parameter", "SELECT id FROM ora.probe WHERE s >= ?", [""]),
        ("at or above a NULL parameter", "SELECT id FROM ora.probe WHERE s >= ?", [null]),
        ("at or above a NULL parameter, or id 1", "SELECT id FROM ora.probe WHERE s >= ? OR id = 1", [null]),
        ("an optional filter on a number", "SELECT id FROM ora.probe WHERE $1 IS NULL OR i = $1", [7L]),
        ("an optional filter on a number, left out", "SELECT id FROM ora.probe WHERE $1 IS NULL OR i = $1", [null]),
        ("an optional filter on a decimal", "SELECT id FROM ora.probe WHERE n > $1 OR $1 IS NULL", [1.5m]),
        ("an optional filter on a decimal, left out", "SELECT id FROM ora.probe WHERE n > $1 OR $1 IS NULL", [null]),
        ("an optional filter on a date", "SELECT id FROM ora.probe WHERE $1 IS NULL OR d >= $1", [new DateOnly(2026, 3, 2)]),
        ("an optional filter on a date, left out", "SELECT id FROM ora.probe WHERE $1 IS NULL OR d >= $1", [null]),
        ("an optional filter on a timestamp", "SELECT id FROM ora.probe WHERE $1 IS NULL OR ts < $1", [new DateTime(2026, 2, 1)]),
        ("an optional filter on a timestamp, left out", "SELECT id FROM ora.probe WHERE $1 IS NULL OR ts < $1", [null]),
        ("an optional filter on a boolean", "SELECT id FROM ora.probe WHERE $1 IS NULL OR flag = $1", [true]),
        ("an optional filter on a boolean, left out", "SELECT id FROM ora.probe WHERE $1 IS NULL OR flag = $1", [null]),
        ("an optional filter on a string", "SELECT id FROM ora.probe WHERE $1 IS NULL OR s = $1", ["pad"]),
        ("an optional filter on a string, left out", "SELECT id FROM ora.probe WHERE $1 IS NULL OR s = $1", [null]),
        ("a number or the column's own", "SELECT id FROM ora.probe WHERE i = COALESCE(?, i)", [7L]),
        ("a date or the column's own", "SELECT id FROM ora.probe WHERE d = COALESCE(?, d)", [new DateOnly(2026, 3, 1)]),
        ("a date or the column's own, left out", "SELECT id FROM ora.probe WHERE d = COALESCE(?, d)", [null]),
        ("a parameter among numbers", "SELECT id FROM ora.probe WHERE $1 IN (7, 8) AND i = $1", [7L]),
        ("a parameter in UPPER", "SELECT id FROM ora.probe WHERE UPPER(s) = UPPER(?)", ["Pad"]),
        ("an empty string in UPPER", "SELECT id FROM ora.probe WHERE UPPER(s) = UPPER(?)", [""]),
        ("a NULL in UPPER", "SELECT id FROM ora.probe WHERE UPPER(s) = UPPER(?)", [null]),
        ("a prefix made of a parameter", "SELECT id FROM ora.probe WHERE s LIKE ? || '%'", ["pa"]),
        ("a prefix made of an empty string", "SELECT id FROM ora.probe WHERE s LIKE ? || '%'", [""]),
        ("a prefix made of a NULL", "SELECT id FROM ora.probe WHERE s LIKE ? || '%'", [null]),
        ("a parameter trimmed", "SELECT id FROM ora.probe WHERE s = TRIM(?)", [" pad "]),
        ("a parameter trimmed to nothing", "SELECT id FROM ora.probe WHERE s = TRIM(?)", ["  "]),
        ("a parameter's length", "SELECT id FROM ora.probe WHERE CHAR_LENGTH(?) = 0", [""]),
        ("a string or none", "SELECT id FROM ora.probe WHERE s = COALESCE(NULLIF(?, ''), 'pad')", [""]),
        ("a number or none", "SELECT id FROM ora.probe WHERE i = COALESCE(NULLIF(?, 0), 7)", [0]),
        ("a division by a number or none", "SELECT id FROM ora.probe WHERE i / NULLIF(?, 0) = 1", [7]),
    ];

    /// <summary>
    /// The rows, in Oracle's spelling: a backslash is no escape there, and <c>''</c> is stored as
    /// NULL. <c>s</c> holds a backslash four ways, a percent sign, the two pads, a tab, an accent, an
    /// empty string and a NULL; <c>i</c> holds negatives for division and modulus. Before 23ai the
    /// flag is a <c>NUMBER(1)</c>.
    /// </summary>
    private static readonly string[] Seed =
    [
        "(1, 'a', 'b', 7, TRUE, DATE '2026-03-01', TIMESTAMP '2026-01-01 00:00:00.000001', 1.500000)",
        "(2, 'C:\\temp', 'x', -7, FALSE, DATE '2026-03-02', TIMESTAMP '2026-01-01 01:30:00.000000', -2.250000)",
        "(3, 'x\\', NULL, 6, TRUE, DATE '2027-01-01', TIMESTAMP '2026-02-01 00:00:00.500000', 0.000001)",
        "(4, 'a%b', 'b', -6, NULL, DATE '2026-03-01', NULL, 100.000000)",
        "(5, 'a\\%b', '', 8, FALSE, NULL, TIMESTAMP '2026-01-01 00:00:00.000000', NULL)",
        "(6, 'pad', 'pad', 105, TRUE, DATE '2026-03-01', TIMESTAMP '2026-06-01 12:00:00.000000', 3.333333)",
        "(7, 'pad ', 'pad', 0, FALSE, DATE '2026-03-01', TIMESTAMP '2026-06-01 12:00:00.000000', 0.000000)",
        "(8, 'pad' || CHR(9), NULL, 1, TRUE, DATE '2026-03-01', NULL, 1.000000)",
        "(9, 'café', 'cafe', -1, TRUE, DATE '2026-03-01', NULL, 2.000000)",
        "(10, '', NULL, 3, FALSE, DATE '2026-03-01', NULL, 5.000000)",
        "(11, NULL, NULL, NULL, NULL, NULL, NULL, NULL)",
        "(12, 'a', 'a', 5, TRUE, DATE '2026-03-01', NULL, 7.000000)",
    ];

    /// <summary>
    /// The profile follows the server: its release, and from 23ai SQL booleans. The rest is the
    /// preset's.
    /// </summary>
    [Fact]
    public async Task The_source_follows_the_server_s_release()
    {
        var (server, connectionString) = await ProbeTableAsync("chalk_release");

        var source = Probe(connectionString);

        Assert.Equal((uint)server.Major, source.Profile.DatabaseMajorVersion);
        Assert.Equal(server.Major >= 23, source.Profile.HasBoolean);
        Assert.Equal(StringCollation.Binary, source.Profile.StringCollation);
    }

    /// <summary>
    /// Every probe agrees with ChalkQL's own answer, and a keyset page is sent whole: its row-value
    /// predicate, its order and its row limit.
    /// </summary>
    [Fact]
    public async Task The_probes_agree_with_chalkql()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var (_, connectionString) = await ProbeTableAsync("chalk_probe");
        var source = Probe(connectionString);

        await using var pushing = await EngineAsync(ExecutionEngine.Vectorised, source);
        await using var reference = await EngineAsync(ExecutionEngine.Reference, source);
        var catalog = new CatalogContext { ContextId = "oracle-probe", Schemas = [source.DescribeSchema()] };

        var disagreements = new List<string>();
        foreach (var (name, sql, parameters) in Probes)
        {
            var (outcome, sent) = await ProbeAsync(sql, parameters, pushing, reference, catalog);
            if (outcome is not null)
            {
                disagreements.Add($"{name}: {outcome}\n  {sql}\n  sent: {string.Join(" | ", sent)}");
            }

            if (name.StartsWith("a keyset page", StringComparison.Ordinal))
            {
                var page = Assert.Single(sent);
                Assert.Contains("WHERE", page, StringComparison.Ordinal);
                Assert.Contains("ORDER BY", page, StringComparison.Ordinal);
                Assert.Contains("FETCH NEXT 3 ROWS ONLY", page, StringComparison.Ordinal);
            }

            if (name == "BITAND in a predicate")
            {
                Assert.Contains("BITAND(\"i\", 1) = 1", Assert.Single(sent), StringComparison.Ordinal);
            }

            if (name == "CAST to VARCHAR(n) in a predicate")
            {
                Assert.Contains("SUBSTR(\"s\", 1, 3) = 'pad'", Assert.Single(sent), StringComparison.Ordinal);
            }
        }

        Assert.True(disagreements.Count == 0, string.Join("\n", disagreements));
    }

    /// <summary>
    /// Bytes to Oracle (D416, D417). <c>HEXTORAW</c> is the literal's form, a RAW compares and joins byte by
    /// byte, and a cast is sent as the bytes alone, since a RAW has a length that would refuse or cut a
    /// longer value. Its <c>LENGTH</c>, <c>SUBSTR</c> and <c>INSTR</c> read a RAW's hexadecimal digits, so ChalkQL
    /// works those out. No bytes are NULL to Oracle, so <c>X''</c> is not sent.
    /// </summary>
    [Fact]
    public async Task Bytes_answer_as_chalkql_does()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var server = oracle.Fixture;
        Assert.SkipWhen(server.SkipReason is not null, server.SkipReason ?? string.Empty);
        var connectionString = server.CreateSchema("chalk_bytes");
        await ExecuteAsync(connectionString, TestContext.Current.CancellationToken,
            "CREATE TABLE \"codes\" (\"id\" NUMBER(9) NOT NULL PRIMARY KEY, \"b\" RAW(2000))",
            "INSERT INTO \"codes\" VALUES (1, HEXTORAW('ABCDEF'))",
            "INSERT INTO \"codes\" VALUES (2, HEXTORAW('AB'))",
            "INSERT INTO \"codes\" VALUES (3, HEXTORAW('616263'))",
            "INSERT INTO \"codes\" VALUES (4, HEXTORAW('00CD00'))",
            "INSERT INTO \"codes\" VALUES (5, NULL)",
            "INSERT INTO \"codes\" VALUES (6, UTL_RAW.COPIES(HEXTORAW('CD'), 1500))");

        var source = OracleSources.Builder("ora", connectionString, "ora").DiscoverTables("chalk_bytes").Build();
        await using var pushing = await EngineAsync(ExecutionEngine.Vectorised, source);
        await using var reference = await EngineAsync(ExecutionEngine.Reference, source);
        var catalog = new CatalogContext { ContextId = "oracle-bytes", Schemas = [source.DescribeSchema()] };

        (string Sql, object?[]? Parameters, string? Sent)[] probes =
        [
            ("SELECT id FROM ora.codes WHERE b = X'ABCDEF'", null, "HEXTORAW('ABCDEF')"),
            ("SELECT id FROM ora.codes WHERE b > X'AB'", null, "HEXTORAW('AB')"),
            ("SELECT id FROM ora.codes WHERE b IN (X'AB', X'616263')", null, "HEXTORAW"),
            ("SELECT id FROM ora.codes WHERE b = ?", [new byte[] { 0xAB }], "WHERE"),
            ("SELECT id FROM ora.codes WHERE b = X''", null, null),
            ("SELECT id, COALESCE(b, X'FF') AS c FROM ora.codes", null, null),
            ("SELECT id, CAST(b AS BLOB) AS c FROM ora.codes", null, null),
            ("SELECT id FROM ora.codes WHERE CAST(b AS BLOB) = X'AB'", null, "WHERE \"b\" = "),
            ("SELECT id, CASE WHEN id = 1 THEN NULL ELSE b END AS c FROM ora.codes", null, null),
            ("SELECT id, OCTET_LENGTH(b) AS n FROM ora.codes", null, null),
            ("SELECT id FROM ora.codes WHERE OCTET_LENGTH(b) = 3", null, null),
            ("SELECT id FROM ora.codes WHERE b || X'01' = X'AB01'", null, null),
            ("SELECT id, SUBSTRING(b FROM 2 FOR 1) AS s FROM ora.codes", null, null),
            ("SELECT id, POSITION(X'CD' IN b) AS p FROM ora.codes", null, null),
            ("SELECT id, OVERLAY(b PLACING X'0102' FROM 2) AS o FROM ora.codes", null, null),
            ("SELECT id FROM ora.codes WHERE LEFT(b, 1) = X'AB'", null, null),
            ("SELECT MIN(b) AS lo, MAX(b) AS hi, COUNT(DISTINCT b) AS n FROM ora.codes", null, null),
            ("SELECT id, CAST(CASE WHEN id = 3 THEN b END AS VARCHAR) AS t FROM ora.codes", null, null),
        ];
        var disagreements = new List<string>();
        foreach (var (sql, parameters, form) in probes)
        {
            var (outcome, sent) = await ProbeAsync(sql, parameters, pushing, reference, catalog);
            var text = string.Join(" | ", sent);
            if (outcome is not null)
            {
                disagreements.Add($"{sql}: {outcome}\n  sent: {text}");
            }
            else if (form is not null && !text.Contains(form, StringComparison.Ordinal))
            {
                disagreements.Add($"{sql}: sent without {form}\n  sent: {text}");
            }
        }

        Assert.True(disagreements.Count == 0, string.Join("\n", disagreements));
    }

    /// <summary>
    /// Discovery reads <c>ALL_TAB_COLUMNS</c>: exact NUMBERs, a DATE as TIMESTAMP(0), a CHAR padded,
    /// and a table with a CLOB refused naming it, unless the host registers that table by hand.
    /// </summary>
    [Fact]
    public async Task Discovery_reads_oracle_s_own_types()
    {
        var server = oracle.Fixture;
        Assert.SkipWhen(server.SkipReason is not null, server.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        var connectionString = server.CreateSchema("chalk_discovery");
        var flag = server.Major >= 23 ? "BOOLEAN" : "NUMBER(1)";
        await ExecuteAsync(connectionString, ct,
            "CREATE TABLE \"typed\" (\"small\" NUMBER(4) NOT NULL, \"wide\" NUMBER(10), \"key\" NUMBER(19), "
            + "\"money\" NUMBER(18,6), \"whole\" INTEGER, \"x\" BINARY_DOUBLE, \"s\" VARCHAR2(20), \"c\" CHAR(4), "
            + $"\"d\" DATE, \"ts\" TIMESTAMP(3), \"r\" RAW(16), \"flag\" {flag})",
            "CREATE TABLE \"notes\" (\"id\" NUMBER(9) NOT NULL, \"body\" CLOB)");

        var refusal = Assert.Throws<CatalogValidationException>(
            () => OracleSources.Builder("ora", connectionString, "ora").DiscoverTables("chalk_discovery").Build());
        Assert.Contains("Column 'body' is declared CLOB", refusal.Message, StringComparison.Ordinal);

        var source = OracleSources.Builder("ora", connectionString, "ora")
            .AddTable("notes", [new ColumnDescriptor { Name = "id", Type = ChalkType.Int32() }], "chalk_discovery.notes")
            .DiscoverTables("chalk_discovery")
            .Build();
        var typed = source.DescribeSchema().FindTable("typed")!;
        string Kind(string column) => typed.Columns.Single(c => c.Name == column).Type.ToString();

        Assert.Equal(ChalkType.Int16(nullable: false).ToString(), Kind("small"));
        Assert.Equal(ChalkType.Int64(nullable: true).ToString(), Kind("wide"));
        Assert.Equal(ChalkType.Decimal(19, 0, nullable: true).ToString(), Kind("key"));
        Assert.Equal(ChalkType.Decimal(18, 6, nullable: true).ToString(), Kind("money"));
        Assert.Equal(ChalkType.Decimal(38, 0, nullable: true).ToString(), Kind("whole"));
        Assert.Equal(ChalkType.Float64(nullable: true).ToString(), Kind("x"));
        Assert.Equal(ChalkType.Timestamp(0, nullable: true).ToString(), Kind("d"));
        Assert.Equal(ChalkType.Timestamp(3, nullable: true).ToString(), Kind("ts"));
        Assert.Equal(ChalkType.Binary(nullable: true).ToString(), Kind("r"));
        Assert.Equal(
            (server.Major >= 23 ? ChalkType.Bool(nullable: true) : ChalkType.Int16(nullable: true)).ToString(),
            Kind("flag"));
        Assert.Equal(4, typed.Columns.Single(c => c.Name == "c").PaddedLength);
    }

    /// <summary>
    /// An NVARCHAR2 answers as ChalkQL does with everything sent. Oracle holds it as UTF-16, where 😀
    /// sorts before U+E000, so discovery marks it and an order, a range, a keyset page, MIN, MAX, a
    /// LIKE with <c>_</c> and a function go through TO_CHAR, while equality, IN and a LIKE of
    /// <c>%</c> alone are sent over the column as stored.
    /// </summary>
    [Fact]
    public async Task National_strings_answer_as_chalkql_does()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var server = oracle.Fixture;
        Assert.SkipWhen(server.SkipReason is not null, server.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        var connectionString = server.CreateSchema("chalk_national");
        await ExecuteAsync(connectionString, ct, "CREATE TABLE \"names\" (\"id\" NUMBER(9) NOT NULL PRIMARY KEY, \"n\" NVARCHAR2(40))");
        string?[] values = ["a", "z", "\u00E9", "\u4E00", "\uE000", "\uFFFD", "\U0001F600", null, "ab", "a\U0001F600"];
        await using (var connection = new OracleConnection(connectionString))
        {
            await connection.OpenAsync(ct);
            for (var i = 0; i < values.Length; i++)
            {
                await using var insert = connection.CreateCommand();
                insert.CommandText = "INSERT INTO \"names\" VALUES (:1, :2)";
                insert.Parameters.Add(new OracleParameter("1", i + 1));
                insert.Parameters.Add(new OracleParameter("2", OracleDbType.NVarchar2) { Value = (object?)values[i] ?? DBNull.Value });
                await insert.ExecuteNonQueryAsync(ct);
            }
        }

        var source = OracleSources.Builder("ora", connectionString, "ora").DiscoverTables("chalk_national").Build();
        Assert.True(source.DescribeSchema().FindTable("names")!.Columns.Single(c => c.Name == "n").Utf16InSource);
        await using var pushing = await EngineAsync(ExecutionEngine.Vectorised, source);
        await using var reference = await EngineAsync(ExecutionEngine.Reference, source);
        var catalog = new CatalogContext { ContextId = "oracle-national", Schemas = [source.DescribeSchema()] };

        (string Sql, object?[]? Parameters, bool Converted)[] probes =
        [
            ("SELECT id, n FROM ora.names ORDER BY n, id", null, true),
            ("SELECT id FROM ora.names WHERE n > ?", ["\uFFFD"], true),
            ("SELECT id, n FROM ora.names WHERE (n, id) > (?, ?) ORDER BY n, id FETCH FIRST 3 ROWS ONLY", ["\uE000", 0L], true),
            ("SELECT MIN(n) AS lo, MAX(n) AS hi FROM ora.names", null, true),
            ("SELECT id FROM ora.names WHERE n LIKE '_'", null, true),
            ("SELECT id FROM ora.names WHERE n LIKE ?", ["a_"], true),
            ("SELECT id, CHAR_LENGTH(n) AS c, UPPER(n) AS u FROM ora.names", null, true),
            ("SELECT id FROM ora.names WHERE n = ?", ["\U0001F600"], false),
            ("SELECT id FROM ora.names WHERE n IN ('a', '\u4E00')", null, false),
            ("SELECT id FROM ora.names WHERE n LIKE 'a%'", null, false),
        ];
        var disagreements = new List<string>();
        foreach (var (sql, parameters, converted) in probes)
        {
            var (outcome, sent) = await ProbeAsync(sql, parameters, pushing, reference, catalog);
            var text = string.Join(" | ", sent);
            if (outcome is not null)
            {
                disagreements.Add($"{sql}: {outcome}\n  sent: {text}");
            }
            else if (sent.Count == 0 || text.Contains("TO_CHAR", StringComparison.Ordinal) != converted)
            {
                disagreements.Add($"{sql}: sent {(converted ? "without" : "with")} TO_CHAR\n  sent: {text}");
            }
        }

        Assert.True(disagreements.Count == 0, string.Join("\n", disagreements));
    }

    /// <summary>
    /// F442: a list of strings is sent to Oracle as one <c>IN</c> list, as a list of numbers is, so a
    /// hinted one is planned once for every length. An empty string or a NULL in it matches no row.
    /// </summary>
    [Fact]
    public async Task A_list_of_strings_is_one_list_and_one_plan()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var server = oracle.Fixture;
        Assert.SkipWhen(server.SkipReason is not null, server.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        var connectionString = server.CreateSchema("chalk_codes");
        await ExecuteAsync(connectionString, ct,
            "CREATE TABLE \"codes\" (\"id\" NUMBER(9) NOT NULL PRIMARY KEY, \"code\" VARCHAR2(12))",
            "INSERT INTO \"codes\" SELECT level, CASE WHEN MOD(level, 10) > 0 THEN 'c' || MOD(level, 700) END FROM dual CONNECT BY level <= 3000");
        string? CodeOf(int id) => id % 10 > 0 ? "c" + id % 700 : null;

        var planner = new ListParameterPlansTests.CountingPlanner(sidecar.CreatePlanner());
        await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "oracle-codes",
            Sources = [OracleSources.Builder("ora", connectionString, "ora").DiscoverTables("chalk_codes").Build()],
            Planner = planner,
        });
        var prepared = await engine.PrepareAsync(
            "SELECT id FROM ora.codes WHERE code IN @codes", new { codes = new[] { "c1", "c2", "c3" } }, ct: ct);
        var plans = planner.Plans;

        foreach (var length in new[] { 1, 3, 40, 900 })
        {
            string?[] codes = [.. Enumerable.Range(0, length).Select(i => i switch { 1 => "", 2 => null, _ => "c" + i * 3 })];
            await using var execution = await engine.ExecuteAsync(prepared, new { codes }, ct: ct);
            var ids = new List<long>();
            await foreach (var batch in execution.Batches)
            {
                ids.AddRange(BatchReader.ToRows(batch).Select(r => Convert.ToInt64(r[0], System.Globalization.CultureInfo.InvariantCulture)));
                batch.Dispose();
            }

            var expected = Enumerable.Range(1, 3000)
                .Where(id => CodeOf(id) is { } code && codes.Contains(code)).Select(id => (long)id);
            Assert.Equal(expected, ids.Order());
            var sent = Assert.Single(PlanWalker.Rels(execution.Plan), r => r.KindCase == Rel.KindOneofCase.RemoteQuery).RemoteQuery;
            if (length > 1)
            {
                Assert.Contains($"\"code\" IN ({string.Join(", ", Enumerable.Repeat("?", length))})", sent.QueryText, StringComparison.Ordinal);
            }

            Assert.Equal(length, sent.Parameters.Count);
        }

        Assert.Equal(plans, planner.Plans);
    }

    /// <summary>
    /// Design 95 (F412, F445): a page after a string cursor seeks, over one key or two, and whether or
    /// not it reads a column outside the index. Its leading bound is written with <c>NVL</c> rather than
    /// beside its flag in an OR, and Oracle runs the page as an index range scan; with the OR it read
    /// every row past the cursor or before it. The plan is read from <c>V$SQL_PLAN</c> as SYSTEM.
    /// </summary>
    /// <remarks>
    /// From 19c. An earlier release runs <c>FETCH NEXT n ROWS ONLY</c> as a filter on
    /// <c>ROW_NUMBER()</c> and doesn't cost the statement for its first rows, so whether it seeks is up
    /// to its estimate of all the rows past the cursor (F435). Oracle states that 19c includes the
    /// optimizer fix, 22174392. The rows are asked of every release.
    /// </remarks>
    [Theory]
    [InlineData("SELECT w, id FROM ora.pages WHERE (w, id) > (?, ?) ORDER BY w, id FETCH FIRST 10 ROWS ONLY", 10)]
    [InlineData("SELECT w, id, qty FROM ora.pages WHERE (w, id) > (?, ?) ORDER BY w, id FETCH FIRST 11 ROWS ONLY", 11)]
    [InlineData("SELECT w, id FROM ora.pages WHERE w > ? ORDER BY w FETCH FIRST 12 ROWS ONLY", 12)]
    [InlineData("SELECT w, id, qty FROM ora.pages WHERE w > ? ORDER BY w FETCH FIRST 13 ROWS ONLY", 13)]
    public async Task A_page_after_a_string_cursor_seeks(string sql, int rows)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var (server, connectionString) = await PagesAsync($"chalk_seek{rows}");
        await using var engine = await EngineAsync(ExecutionEngine.Vectorised, Pages(connectionString, $"chalk_seek{rows}"));
        var prepared = await engine.PrepareAsync(sql, new PrepareOptions { Pushdown = PushdownLevel.Full });
        var two = sql.Contains("(w, id)", StringComparison.Ordinal);

        // Near the start and further in: what is read must not follow the cursor's depth either way.
        foreach (var cursor in new[] { 500, 37_500 })
        {
            object?[] parameters = two ? ["k" + cursor.ToString("D7", Invariant), (long)cursor] : ["k" + cursor.ToString("D7", Invariant)];
            Assert.Equal(Enumerable.Range(cursor + 1, rows).Select(i => (long)i), await IdsAsync(engine, prepared, parameters, at: 1));
            if (server.Major < FirstRowsCostedFrom)
            {
                continue;
            }

            var (plan, gets, _) = await ReadAgainAsync(
                server, $"chalk_seek{rows}", $"FETCH NEXT {rows} ROWS ONLY", () => IdsAsync(engine, prepared, parameters, at: 1));

            // A seek reads a handful of blocks; reading the index from its start, or a union sorted, reads
            // every block to one side of the cursor.
            Assert.True(
                plan.Contains("INDEX RANGE SCAN", StringComparison.Ordinal)
                    && !plan.Contains("FULL", StringComparison.Ordinal)
                    && !plan.Contains("UNION", StringComparison.Ordinal)
                    && !plan.Contains("SORT ORDER BY", StringComparison.Ordinal)
                    && gets < 50,
                $"cursor {cursor}; plan: {plan}; buffer gets: {gets}");
        }
    }

    /// <summary>
    /// F443: an optional filter over a string is Oracle's to answer. One left out by NULL is sent alone
    /// or not at all (F492), and an index answers it on every release. For any other switch ChalkQL
    /// computes the half that switches it off, so Oracle sends the rows asked for and not the whole
    /// table, and from 23ai reads them through the index.
    /// </summary>
    [Theory]
    [InlineData("SELECT id, qty FROM ora.pages WHERE @w IS NULL OR w = @w", "chalk_opt1", true)]
    [InlineData("SELECT id, qty FROM ora.pages WHERE @w = '' OR w = @w", "chalk_opt2", false)]
    [InlineData("SELECT id, qty FROM ora.pages WHERE COALESCE(CAST(@w AS VARCHAR), '') = '' OR w = @w", "chalk_opt3", false)]
    public async Task An_optional_filter_reads_only_its_rows(string sql, string schema, bool alone)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var (server, connectionString) = await PagesAsync(schema);
        await using var engine = await EngineAsync(ExecutionEngine.Vectorised, Pages(connectionString, schema));
        var ct = TestContext.Current.CancellationToken;
        var prepared = await engine.PrepareAsync(sql, new { w = "k0000007" }, ct: ct);

        async Task<List<long>> With(string? w)
        {
            await using var execution = await engine.ExecuteAsync(prepared, new { w }, ct: ct);
            var text = Assert.Single(PlanWalker.Rels(execution.Plan), r => r.KindCase == Rel.KindOneofCase.RemoteQuery).RemoteQuery.QueryText;
            Assert.Equal(!alone, text.Contains("? = 1 OR", StringComparison.Ordinal));
            Assert.Equal(!alone || w is not null, text.Contains("WHERE", StringComparison.Ordinal));
            return await IdsOfAsync(execution, at: 0);
        }

        Assert.Equal([37_500L], await With("k0037500"));
        Assert.Equal([], await With("none"));
        var (plan, gets, sent) = await ReadAgainAsync(server, schema, "\"w\" =", () => With("k0037500"));
        Assert.Equal(1, sent);
        Assert.True(gets < 50 || (!alone && server.Major < OptionalFilterSeeksFrom), $"plan: {plan}; buffer gets: {gets}");

        // Switched off, or left on by a value that is not the switch, as ChalkQL answers for each.
        Assert.Equal(sql.Contains("= '' OR", StringComparison.Ordinal) ? 50_000 : 0, (await With("")).Count);
        Assert.Equal(sql.Contains("@w = ''", StringComparison.Ordinal) ? 0 : 50_000, (await With(null)).Count);
    }

    /// <summary>
    /// F443 with a list: a condition over a list of parameters alone is computed too, and a plan made for
    /// one length of the list answers for the others.
    /// </summary>
    [Fact]
    public async Task A_condition_over_a_list_of_parameters_is_computed_for_every_length()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var (_, connectionString) = await PagesAsync("chalk_optlist");
        await using var engine = await EngineAsync(ExecutionEngine.Vectorised, Pages(connectionString, "chalk_optlist"));
        var ct = TestContext.Current.CancellationToken;
        var prepared = await engine.PrepareAsync(
            "SELECT id FROM ora.pages WHERE id <= 60 AND (CAST(@me AS VARCHAR) IN @names OR w = @me)",
            new { me = "k0000007", names = new[] { "a", "b", "c" } }, ct: ct);

        foreach (var length in new[] { 1, 2, 3, 25, 60 })
        {
            string?[] names = [.. Enumerable.Range(0, length).Select(i => i == 1 ? "" : "n" + i)];
            foreach (var (me, expected) in new (string?, int)[] { ("n0", 60), ("k0000007", 1), ("", length > 1 ? 60 : 0), (null, 0) })
            {
                await using var execution = await engine.ExecuteAsync(prepared, new { me, names }, ct: ct);
                Assert.True(
                    expected == (await IdsOfAsync(execution, at: 0)).Count,
                    $"{length} names, me {me ?? "NULL"}: expected {expected}");
            }
        }
    }

    private static readonly System.Globalization.CultureInfo Invariant = System.Globalization.CultureInfo.InvariantCulture;

    /// <summary>50,000 rows under an index on <c>(w, id)</c>, with <c>qty</c> outside it.</summary>
    private async Task<(OracleFixture Server, string ConnectionString)> PagesAsync(string schema)
    {
        var server = oracle.Fixture;
        Assert.SkipWhen(server.SkipReason is not null, server.SkipReason ?? string.Empty);
        var connectionString = server.CreateSchema(schema);
        await ExecuteAsync(connectionString, TestContext.Current.CancellationToken,
            "CREATE TABLE \"pages\" (\"w\" VARCHAR2(20) NOT NULL, \"id\" NUMBER(9) NOT NULL PRIMARY KEY, \"qty\" NUMBER(9) NOT NULL)",
            "INSERT INTO \"pages\" SELECT 'k' || TO_CHAR(level, 'FM0000000'), level, MOD(level, 97) FROM dual CONNECT BY level <= 50000",
            "CREATE INDEX \"pages_w_id\" ON \"pages\" (\"w\", \"id\")",
            $"BEGIN DBMS_STATS.GATHER_TABLE_STATS('\"{schema}\"', '\"pages\"'); END;");
        return (server, connectionString);
    }

    private static AdoSource Pages(string connectionString, string schema) =>
        OracleSources.Builder("ora", connectionString, "ora").DiscoverTables(schema).Build();

    /// <summary>
    /// An interval bound is the one written out: Oracle too takes a plain number beside a date for days,
    /// and a count of months is a plain number. A month before 31 March, which Oracle's own interval has
    /// no answer for, is the last of February.
    /// </summary>
    [Fact]
    public async Task An_interval_bound_is_as_long_as_one_written_out()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var (_, connectionString) = await ProbeTableAsync("chalk_interval");
        await using var engine = await EngineAsync(ExecutionEngine.Vectorised, Probe(connectionString));
        var ct = TestContext.Current.CancellationToken;
        foreach (var (where, value, written, type) in new (string, object, string, ChalkType)[]
        {
            ("d > DATE '2026-03-31' - @x", 1, "INTERVAL '1' MONTH", ChalkType.IntervalYear(nullable: true)),
            ("d + @x > DATE '2027-03-15'", 13, "INTERVAL '13' MONTH", ChalkType.IntervalYear(nullable: true)),
            ("ts > TIMESTAMP '2026-01-15 00:00:00' + @x", 2, "INTERVAL '2' MONTH", ChalkType.IntervalYear(nullable: true)),
            ("ts > TIMESTAMP '2026-01-15 00:00:00' - @x", -2, "INTERVAL -'2' MONTH", ChalkType.IntervalYear(nullable: true)),
            ("ts > TIMESTAMP '2026-01-03 00:00:00' - @x", TimeSpan.FromHours(47), "INTERVAL '47' HOUR", ChalkType.IntervalDay(nullable: true)),
            ("ts > TIMESTAMP '2025-12-31 00:00:00' - @x", TimeSpan.FromHours(-25), "INTERVAL -'25' HOUR", ChalkType.IntervalDay(nullable: true)),
            ("d + @x > DATE '2026-03-02'", TimeSpan.FromDays(1), "INTERVAL '1' DAY", ChalkType.IntervalDay(nullable: true)),
        })
        {
            var literal = await engine.PrepareAsync($"SELECT id FROM ora.probe WHERE {where.Replace("@x", written, StringComparison.Ordinal)} ORDER BY id", ct: ct);
            var bound = await engine.PrepareAsync($"SELECT id FROM ora.probe WHERE {where} ORDER BY id", new PrepareOptions { ParameterTypes = [type] }, ct);
            var expected = await IdsAsync(engine, literal, [], at: 0);

            Assert.NotEmpty(expected);
            Assert.Equal((where, string.Join(",", expected)), (where, string.Join(",", await IdsAsync(engine, bound, [value], at: 0))));
            Assert.Empty(await IdsAsync(engine, bound, [null], at: 0));
        }
    }

    /// <summary>
    /// F520: a bound moved by an interval is found through the column's index, whichever of Oracle's types
    /// the column has. Its DATE holds a time and is discovered as a TIMESTAMP(0), so the bound was sent as
    /// a timestamp, and Oracle converted the column to compare: 50,000 rows were read for 20. The plan is
    /// read from <c>V$SQL_PLAN</c> as SYSTEM.
    /// </summary>
    [Theory]
    [InlineData("chalk_moved1", "d", "discovered", "INTERVAL '1' DAY")]
    [InlineData("chalk_moved2", "s", "discovered", "INTERVAL '1' DAY")]
    [InlineData("chalk_moved3", "ts", "discovered", "INTERVAL '1' DAY")]
    [InlineData("chalk_moved4", "d", "declared", "INTERVAL '1' DAY")]
    [InlineData("chalk_moved5", "d", "discovered", "INTERVAL '1' MONTH")]
    [InlineData("chalk_moved6", "s", "discovered", "INTERVAL '1' MONTH")]
    [InlineData("chalk_moved7", "ts", "discovered", "INTERVAL '1' MONTH")]
    [InlineData("chalk_moved8", "d", "declared", "INTERVAL '1' MONTH")]
    [InlineData("chalk_moved9", "d", "discovered", "@n")]
    public async Task A_bound_moved_by_an_interval_seeks(string schema, string column, string table, string interval)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var server = oracle.Fixture;
        Assert.SkipWhen(server.SkipReason is not null, server.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        var connectionString = server.CreateSchema(schema);

        // A row a minute from the start of 2026: the last is at 17:20 on 4 February.
        await ExecuteAsync(connectionString, ct,
            "CREATE TABLE \"stamps\" (\"id\" NUMBER(9) NOT NULL PRIMARY KEY, \"d\" DATE NOT NULL, \"s\" TIMESTAMP(0) NOT NULL, \"ts\" TIMESTAMP(6) NOT NULL, \"note\" VARCHAR2(100))",
            "INSERT INTO \"stamps\" SELECT n, m, m, m, RPAD('n', 100, 'n') FROM (SELECT level AS n, DATE '2026-01-01' + NUMTODSINTERVAL(level, 'MINUTE') AS m FROM dual CONNECT BY level <= 50000)",
            "CREATE INDEX \"stamps_d\" ON \"stamps\" (\"d\")",
            "CREATE INDEX \"stamps_s\" ON \"stamps\" (\"s\")",
            "CREATE INDEX \"stamps_ts\" ON \"stamps\" (\"ts\")",
            $"BEGIN DBMS_STATS.GATHER_TABLE_STATS('\"{schema}\"', '\"stamps\"'); END;");
        var source = OracleSources.Builder("ora", connectionString, "ora");
        var isDate = table == "declared";
        await using var engine = await EngineAsync(
            ExecutionEngine.Vectorised,
            (isDate
                ? source.AddTable("stamps", [new ColumnDescriptor { Name = "id", Type = ChalkType.Int32() }, new ColumnDescriptor { Name = "d", Type = ChalkType.Date() }])
                : source.DiscoverTables(schema)).Build());

        var byMonth = interval != "INTERVAL '1' DAY";
        var after = isDate ? new DateTime(2026, 2, 4) : new DateTime(2026, 2, 4, 17, 0, 0);
        var bound = byMonth ? after.AddMonths(1) : after.AddDays(1);
        object value = isDate ? DateOnly.FromDateTime(bound) : bound;
        var options = interval == "@n"
            ? new PrepareOptions { ParameterTypes = [ChalkType.Timestamp(0, nullable: true), ChalkType.IntervalYear(nullable: true)] }
            : null;
        var prepared = await engine.PrepareAsync($"SELECT id FROM ora.stamps WHERE {column} > @x - {interval}", options, ct);
        object?[] parameters = interval == "@n" ? [value, 1] : [value];
        var from = (int)(after - new DateTime(2026, 1, 1)).TotalMinutes + 1;

        Assert.Equal(Enumerable.Range(from, 50_001 - from).Select(i => (long)i), (await IdsAsync(engine, prepared, parameters, at: 0)).Order());
        var (plan, _, sent) = await ReadAgainAsync(server, schema, $"\"{column}\" >", () => IdsAsync(engine, prepared, parameters, at: 0), "stamps");
        Assert.Equal(50_001 - from, sent);
        Assert.True(plan.Contains("INDEX RANGE SCAN", StringComparison.Ordinal) && !plan.Contains("FULL", StringComparison.Ordinal), "plan: " + plan);
    }

    /// <summary>Dates at the ends of months, a timestamp to the microsecond, and a DATE with a time of day.</summary>
    private static readonly (int Id, DateTime? At, int? Months)[] Moves =
    [
        (1, new DateTime(2026, 1, 31, 23, 59, 59, 999).AddTicks(9990), 1),
        (2, new DateTime(2024, 2, 29, 12, 30, 0), 12),
        (3, new DateTime(2026, 2, 28, 0, 0, 0), 1),
        (4, new DateTime(2024, 2, 28, 6, 0, 0, 123), 1),
        (5, new DateTime(2026, 3, 31, 1, 0, 0), -1),
        (6, new DateTime(2025, 11, 30, 4, 5, 6), 3),
        (7, new DateTime(1969, 12, 31, 23, 59, 59, 500), -10),
        (8, new DateTime(1900, 3, 31, 1, 2, 3), -1),
        (9, new DateTime(9999, 11, 30, 0, 0, 0), -1),
        (10, new DateTime(2026, 8, 31, 8, 0, 0), 0),
        (11, new DateTime(2026, 5, 31, 8, 0, 0), null),
        (12, null, 3),
    ];

    private async Task<string> MovesAsync(string schema)
    {
        var server = oracle.Fixture;
        Assert.SkipWhen(server.SkipReason is not null, server.SkipReason ?? string.Empty);
        var connectionString = server.CreateSchema(schema);
        await ExecuteAsync(connectionString, TestContext.Current.CancellationToken,
        [
            "CREATE TABLE \"moves\" (\"id\" NUMBER(9) NOT NULL PRIMARY KEY, \"d\" DATE, \"ts\" TIMESTAMP(6), \"clock\" DATE, \"n\" NUMBER(9))",
            .. Moves.Select(m => m.At is { } at
                ? $"INSERT INTO \"moves\" VALUES ({m.Id}, DATE '{at:yyyy-MM-dd}', TIMESTAMP '{at:yyyy-MM-dd HH:mm:ss.ffffff}', "
                    + $"TO_DATE('{at:yyyy-MM-dd HH:mm:ss}', 'YYYY-MM-DD HH24:MI:SS'), {m.Months?.ToString(Invariant) ?? "NULL"})"
                : $"INSERT INTO \"moves\" VALUES ({m.Id}, NULL, NULL, NULL, {m.Months})"),
        ]);
        return connectionString;
    }

    private static AdoSource MovesSource(string connectionString) =>
        OracleSources.Builder("ora", connectionString, "ora")
            .AddTable(
                "moves",
                [
                    new() { Name = "id", Type = ChalkType.Int32() },
                    new() { Name = "d", Type = ChalkType.Date(nullable: true) },
                    new() { Name = "ts", Type = ChalkType.Timestamp(6, nullable: true) },
                    new() { Name = "clock", Type = ChalkType.Timestamp(0, nullable: true) },
                    new() { Name = "n", Type = ChalkType.Int32(nullable: true) },
                ],
                configure: t => t.UniqueKey("id"))
            .Build();

    /// <summary>
    /// A date and an interval of months is the same day of that month, or its last, as it is over every
    /// other source. Oracle's own sum is ORA-01839 where there is no such day, and one such row failed the
    /// statement. It is sent <c>ADD_MONTHS</c>, less the days that goes past where Oracle's rule differs.
    /// </summary>
    [Fact]
    public async Task Months_move_a_date_as_they_do_everywhere()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync(ExecutionEngine.Vectorised, MovesSource(await MovesAsync("chalk_months")));
        (string Written, Func<int?, int?> Months)[] sums =
        [
            ("{0} + INTERVAL '1' MONTH", _ => 1),
            ("{0} - INTERVAL '1' MONTH", _ => -1),
            ("INTERVAL '2' MONTH + {0}", _ => 2),
            ("{0} - INTERVAL '1' YEAR", _ => -12),
            ("{0} - INTERVAL '1-2' YEAR TO MONTH", _ => -14),
            ("{0} - INTERVAL '3' QUARTER", _ => -9),
            ("{0} + n * INTERVAL '1' MONTH", n => n),
            ("{0} - n * INTERVAL '1' YEAR", n => -12 * n),
            ("TIMESTAMPADD(MONTH, n, {0})", n => n),
            ("TIMESTAMPADD(QUARTER, -1, {0})", _ => -3),
        ];
        foreach (var (written, months) in sums)
        {
            // After 9999 there is no date, so that row is left out where it goes on.
            var rows = Moves.Where(m => m.At is not { Year: 9999 } || months(m.Months) < 0).ToArray();
            string Of(string column) => string.Format(Invariant, written, column);
            await AgreesAsync(
                engine,
                $"SELECT id, {Of("d")}, {Of("ts")}, {Of("clock")} FROM ora.moves WHERE id IN ({string.Join(", ", rows.Select(m => m.Id))}) ORDER BY id",
                [],
                rows.Select(m => (object?[])
                [
                    m.Id,
                    m.At is { } day && months(m.Months) is { } a ? DateOnly.FromDateTime(day.AddMonths(a)) : null,
                    m.At is { } at && months(m.Months) is { } b ? at.AddMonths(b) : null,
                    m.At is { } clock && months(m.Months) is { } c ? Second(clock).AddMonths(c) : null,
                ]));
        }

        // In a filter, with the count, the date and both a parameter, and none.
        var end = new DateOnly(2026, 3, 31);
        await AgreesAsync(engine, "SELECT id FROM ora.moves WHERE ts - INTERVAL '1' MONTH < TIMESTAMP '2026-03-01 00:00:00' ORDER BY id", [],
            Moves.Where(m => m.At?.AddMonths(-1) < new DateTime(2026, 3, 1)).Select(m => (object?[])[m.Id]));
        await AgreesAsync(engine, "SELECT id FROM ora.moves WHERE d > CAST(? AS DATE) - INTERVAL '1' MONTH ORDER BY id", [end],
            Moves.Where(m => m.At is { } at && DateOnly.FromDateTime(at) > end.AddMonths(-1)).Select(m => (object?[])[m.Id]));
        await AgreesAsync(engine, "SELECT id FROM ora.moves WHERE d > CAST(? AS DATE) - n * INTERVAL '1' MONTH ORDER BY id", [end],
            Moves.Where(m => m.At is { } at && m.Months is { } n && DateOnly.FromDateTime(at) > end.AddMonths(-n)).Select(m => (object?[])[m.Id]));
        await AgreesAsync(engine, "SELECT id FROM ora.moves WHERE ts > CAST(? AS TIMESTAMP(6)) - CAST(? AS INTERVAL MONTH) ORDER BY id", [new DateTime(2026, 3, 31, 1, 0, 0), 1],
            Moves.Where(m => m.At > new DateTime(2026, 2, 28, 1, 0, 0)).Select(m => (object?[])[m.Id]));
        await AgreesAsync(engine, "SELECT id FROM ora.moves WHERE d > CAST(? AS DATE) - n * INTERVAL '1' MONTH ORDER BY id", [null], []);
        await AgreesAsync(engine, "SELECT id FROM ora.moves WHERE ts > CAST(? AS TIMESTAMP(6)) - CAST(? AS INTERVAL MONTH) ORDER BY id", [null, null], []);

        // A timestamp with a time zone moves in UTC, which Oracle isn't asked to do.
        await AgreesAsync(engine, "SELECT id, CAST(CAST(ts AS TIMESTAMP(6) WITH LOCAL TIME ZONE) + INTERVAL '1' MONTH AS TIMESTAMP(6)) FROM ora.moves WHERE id < 9 ORDER BY id", [],
            Moves.Where(m => m.Id < 9).Select(m => (object?[])[m.Id, m.At?.AddMonths(1)]), sent: null);
    }

    /// <summary>
    /// <c>ADD_MONTHS</c> with Oracle's library named is sent to Oracle as written, and it is what ChalkQL
    /// answers itself: the last day of a month stays the last day, and a fraction of a second is cut.
    /// </summary>
    [Fact]
    public async Task Its_own_add_months_is_sent_and_is_chalkql_s()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var connectionString = await MovesAsync("chalk_add_months");
        await using var pushing = await EngineAsync(ExecutionEngine.Vectorised, MovesSource(connectionString));
        await using var reference = await EngineAsync(ExecutionEngine.Reference, MovesSource(connectionString));
        foreach (var (sql, parameters) in new (string, object?[])[]
        {
            ("SELECT id, ADD_MONTHS(d, n), ADD_MONTHS(ts, n), ADD_MONTHS(clock, n) FROM ora.moves ORDER BY id", []),
            ("SELECT id, ADD_MONTHS(d, -1), ADD_MONTHS(ts, -1), ADD_MONTHS(clock, -13) FROM ora.moves ORDER BY id", []),
            ("SELECT id, ADD_MONTHS(d, n * CAST(1.5 AS DECIMAL(10, 2))), ADD_MONTHS(d, 1.9), ADD_MONTHS(ts, -1.9) FROM ora.moves WHERE id < 9 ORDER BY id", []),
            ("SELECT id FROM ora.moves WHERE ADD_MONTHS(d, 1) = DATE '2026-03-31' ORDER BY id", []),
            ("SELECT id FROM ora.moves WHERE ADD_MONTHS(ts, n) > TIMESTAMP '2026-02-28 23:59:58.5' ORDER BY id", []),
            ("SELECT id FROM ora.moves WHERE ADD_MONTHS(d, ?) > DATE '2026-03-28' ORDER BY id", [-2]),
            ("SELECT id FROM ora.moves WHERE ADD_MONTHS(d, ?) > DATE '2026-03-28' ORDER BY id", [null]),
            ("SELECT id FROM ora.moves WHERE d = ADD_MONTHS(CAST(? AS DATE), n) ORDER BY id", [new DateOnly(2026, 1, 31)]),
            ("SELECT ADD_MONTHS(d, 1) AS m, COUNT(*) AS c FROM ora.moves WHERE id < 9 GROUP BY ADD_MONTHS(d, 1) ORDER BY m", []),
            ("SELECT id, ADD_MONTHS(ADD_MONTHS(d, 1), 1) FROM ora.moves WHERE id < 9 ORDER BY id", []),
            ("SELECT ADD_MONTHS(DATE '9999-12-31', n) FROM ora.moves WHERE id = 5", []),
        })
        {
            var options = new PrepareOptions { Libraries = [SqlLibrary.Oracle] };
            var sent = await pushing.PrepareAsync(sql, options);
            var kept = await reference.PrepareAsync(sql, new PrepareOptions { Libraries = [SqlLibrary.Oracle], Pushdown = PushdownLevel.None });
            var answered = await TextsAsync(pushing, sent, parameters);

            Assert.Equal((sql, string.Join("\n", await TextsAsync(reference, kept, parameters))), (sql, string.Join("\n", answered)));
            Assert.Contains("ADD_MONTHS(", Sent(sent), StringComparison.Ordinal);
            Assert.DoesNotContain("GREATEST", Sent(sent), StringComparison.Ordinal);
        }

        var last = await pushing.PrepareAsync("SELECT ADD_MONTHS(d, 1), ADD_MONTHS(ts, 1) FROM ora.moves WHERE id IN (1, 3) ORDER BY id", new PrepareOptions { Libraries = [SqlLibrary.Oracle] });
        Assert.Equal(["2026-02-28|2026-02-28 23:59:59.000000", "2026-03-31|2026-03-31 00:00:00.000000"], await TextsAsync(pushing, last, []));
    }

    private static DateTime Second(DateTime at) => at.AddTicks(-(at.Ticks % TimeSpan.TicksPerSecond));

    /// <summary>Holds a statement to the rows it should give, and to its sum having gone to Oracle.</summary>
    private static async Task AgreesAsync(
        ChalkEngine engine, string sql, object?[] parameters, IEnumerable<object?[]> expected, string? sent = "ADD_MONTHS(")
    {
        var prepared = await engine.PrepareAsync(sql, ct: TestContext.Current.CancellationToken);
        Assert.Equal(
            (sql, string.Join("\n", expected.Select(row => string.Join("|", row.Select(Text))))),
            (sql, string.Join("\n", await TextsAsync(engine, prepared, parameters))));
        if (sent is null)
        {
            Assert.DoesNotContain("ADD_MONTHS", Sent(prepared), StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains(sent, Sent(prepared), StringComparison.Ordinal);
        }
    }

    private static string Sent(PreparedQuery prepared) =>
        Assert.Single(PlanWalker.Rels(prepared.Plan.Root), r => r.KindCase == Rel.KindOneofCase.RemoteQuery).RemoteQuery.QueryText;

    private static async Task<List<string>> TextsAsync(ChalkEngine engine, PreparedQuery prepared, object?[] parameters)
    {
        await using var execution = await engine.ExecuteAsync(prepared, parameters);
        var rows = new List<string>();
        await foreach (var batch in execution.Batches)
        {
            rows.AddRange(BatchReader.ToRows(batch).Select(row => string.Join("|", row.Select(Text))));
            batch.Dispose();
        }

        return rows;
    }

    private static string Text(object? value) => value switch
    {
        null => "null",
        DateOnly day => day.ToString("yyyy-MM-dd", Invariant),
        DateTime at => at.ToString("yyyy-MM-dd HH:mm:ss.ffffff", Invariant),
        var other => Convert.ToString(other, Invariant)!,
    };

    private static async Task<List<long>> IdsAsync(ChalkEngine engine, PreparedQuery prepared, object?[] parameters, int at)
    {
        await using var execution = await engine.ExecuteAsync(prepared, parameters);
        return await IdsOfAsync(execution, at);
    }

    private static async Task<List<long>> IdsOfAsync(QueryExecution execution, int at)
    {
        var ids = new List<long>();
        await foreach (var batch in execution.Batches)
        {
            ids.AddRange(BatchReader.ToRows(batch).Select(r => Convert.ToInt64(r[at], Invariant)));
            batch.Dispose();
        }

        return ids;
    }

    /// <summary>
    /// The plan of the schema's statement whose text holds <paramref name="text"/>, and the blocks one
    /// more run of it reads. The first run's count includes what Oracle reads to parse the statement,
    /// which depends on what ran before it, so only a later run is counted.
    /// </summary>
    private static async Task<(string Plan, long Gets, long Sent)> ReadAgainAsync(
        OracleFixture server, string schema, string text, Func<Task> run, string table = "pages")
    {
        var statement =
            $"FROM v$sql s WHERE s.parsing_schema_name = '{schema}' "
            + $"AND s.sql_text LIKE '%\"{table}\"%{text}%' AND s.sql_text NOT LIKE '%v$sql%'";
        long Total(string count) => long.Parse(server.Query($"SELECT SUM(s.{count}) " + statement).Trim(), Invariant);
        var (gets, sent) = (Total("buffer_gets"), Total("rows_processed"));
        await run();
        (gets, sent) = (Total("buffer_gets") - gets, Total("rows_processed") - sent);
        var plan = server.Query(
            "SELECT LISTAGG(p.operation || ' ' || p.options, ', ') WITHIN GROUP (ORDER BY p.id) "
            + "FROM v$sql_plan p WHERE (p.sql_id, p.child_number) IN (SELECT s.sql_id, s.child_number " + statement + ")");
        return (plan, gets, sent);
    }

    /// <summary>
    /// The kit, against the source the builder makes, passes: what the profile claims is what the
    /// server does.
    /// </summary>
    [Fact]
    public async Task The_kit_passes()
    {
        var server = oracle.Fixture;
        Assert.SkipWhen(server.SkipReason is not null, server.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;
        var connectionString = server.CreateSchema("chalk_kit");

        var source = OracleSources.Builder("kit", connectionString, "kit")
            .AddTable(ConformanceDataset.DefaultTable, ConformanceDataset.Columns, configure: t => t.UniqueKey("id"))
            .Build();
        var report = await SourceConformance.RunAsync(source, new ConformanceOptions
        {
            Server = server.ServerVersion,
            Seed = async (seed, token) =>
            {
                await ExecuteAsync(connectionString, token,
                    $"BEGIN EXECUTE IMMEDIATE 'DROP TABLE \"{seed.Table}\"'; EXCEPTION WHEN OTHERS THEN NULL; END;",
                    $"CREATE TABLE \"{seed.Table}\" (\"id\" NUMBER(19) NOT NULL, \"text_value\" VARCHAR2(64), "
                    + "\"text_other\" VARCHAR2(64), \"int_value\" NUMBER(19), \"decimal_value\" NUMBER(18,6), "
                    + "\"ts_value\" TIMESTAMP(9), \"date_value\" DATE)");
                await ExecuteAsync(connectionString, token, [.. seed.Inserts]);
            },
        }, ct);

        Assert.True(report.Passed, report.ToString());
    }

    /// <summary>
    /// ChalkQL's own limit reaches Oracle as a cancelled call, ORA-01013, and a profile's
    /// <c>CPU_PER_CALL</c> as ORA-02393: both are time limits, not failures.
    /// </summary>
    [Fact]
    public async Task Time_limits_are_time_limits()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var server = oracle.Fixture;
        Assert.SkipWhen(server.SkipReason is not null, server.SkipReason ?? string.Empty);
        var ct = TestContext.Current.CancellationToken;

        var slow = server.CreateSchema("chalk_slow");
        await SlowViewAsync(slow, ct);
        Assert.IsType<SourceTimeoutException>(await OutcomeAsync(slow, TimeSpan.FromSeconds(1), ct));

        server.Execute(
            "BEGIN EXECUTE IMMEDIATE 'DROP PROFILE \"chalk_cpu\" CASCADE'; EXCEPTION WHEN OTHERS THEN NULL; END;\n/\n"
            + "CREATE PROFILE \"chalk_cpu\" LIMIT CPU_PER_CALL 100;");
        var limited = server.CreateSchema("chalk_cpu_limit");
        server.Execute("ALTER USER \"chalk_cpu_limit\" PROFILE \"chalk_cpu\";");
        await SlowViewAsync(limited, ct);
        Assert.IsType<SourceTimeoutException>(await OutcomeAsync(limited, queryTimeout: null, ct));
    }

    private async Task<(OracleFixture Server, string ConnectionString)> ProbeTableAsync(string schema)
    {
        var server = oracle.Fixture;
        Assert.SkipWhen(server.SkipReason is not null, server.SkipReason ?? string.Empty);
        var connectionString = server.CreateSchema(schema);
        var booleans = server.Major >= 23;
        var statements = new List<string>
        {
            $"CREATE TABLE \"{Table}\" (\"id\" NUMBER(19) NOT NULL PRIMARY KEY, \"s\" VARCHAR2(64), \"t\" VARCHAR2(64), "
                + $"\"i\" NUMBER(19), \"flag\" {(booleans ? "BOOLEAN" : "NUMBER(1)")}, \"d\" DATE, \"ts\" TIMESTAMP(6), \"n\" NUMBER(18,6))",
        };
        statements.AddRange(Seed.Select(row =>
            $"INSERT INTO \"{Table}\" VALUES " + (booleans ? row : row.Replace("TRUE", "1").Replace("FALSE", "0"))));
        await ExecuteAsync(connectionString, TestContext.Current.CancellationToken, [.. statements]);
        return (server, connectionString);
    }

    /// <summary>The probe table, registered by hand: <c>flag</c> is a boolean whatever the release.</summary>
    private static AdoSource Probe(string connectionString) =>
        OracleSources.Builder("ora", connectionString, "ora")
            .AddTable(
                Table,
                [
                    new() { Name = "id", Type = ChalkType.Int64() },
                    new() { Name = "s", Type = ChalkType.String(nullable: true) },
                    new() { Name = "t", Type = ChalkType.String(nullable: true) },
                    new() { Name = "i", Type = ChalkType.Int64(nullable: true) },
                    new() { Name = "flag", Type = ChalkType.Bool(nullable: true) },
                    new() { Name = "d", Type = ChalkType.Date(nullable: true) },
                    new() { Name = "ts", Type = ChalkType.Timestamp(6, nullable: true) },
                    new() { Name = "n", Type = ChalkType.Decimal(18, 6, nullable: true) },
                ],
                configure: t => t.UniqueKey("id"))
            .Build();

    /// <summary>Null when the two agree; otherwise how they don't. And the SQL sent.</summary>
    private static async Task<(string? Outcome, IReadOnlyList<string> Sent)> ProbeAsync(
        string sql, object?[]? parameters, ChalkEngine pushing, ChalkEngine reference, CatalogContext catalog)
    {
        PreparedQuery pushed;
        PreparedQuery kept;
        try
        {
            pushed = await pushing.PrepareAsync(sql, new PrepareOptions { Pushdown = PushdownLevel.Full });
            kept = await reference.PrepareAsync(sql, new PrepareOptions { Pushdown = PushdownLevel.None });
        }
        catch (Exception refused)
        {
            return ("NOT PLANNED: " + refused.Message, []);
        }

        var sent = PlanWalker.Rels(pushed.Plan.Root)
            .Where(r => r.KindCase == Rel.KindOneofCase.RemoteQuery)
            .Select(r => r.RemoteQuery.QueryText.ReplaceLineEndings(" "))
            .ToList();
        IReadOnlyList<RecordBatch>? expected = null;
        IReadOnlyList<RecordBatch>? actual = null;
        try
        {
            expected = await RunAsync(reference, kept, parameters);
            actual = await RunAsync(pushing, pushed, parameters);
            ResultComparer.AssertEquivalent(expected, actual, DifferentialRunner.ComparisonFor(pushed.Plan, catalog));
            return (null, sent);
        }
        catch (Exception failed)
        {
            return (failed.GetType().Name + ": " + failed.Message.ReplaceLineEndings(" "), sent);
        }
        finally
        {
            if (expected is not null)
            {
                DifferentialRunner.Dispose(expected);
            }

            if (actual is not null)
            {
                DifferentialRunner.Dispose(actual);
            }
        }
    }

    private static async Task<IReadOnlyList<RecordBatch>> RunAsync(
        ChalkEngine engine, PreparedQuery prepared, object?[]? parameters)
    {
        await using var execution = await engine.ExecuteAsync(prepared, parameters);
        var batches = new List<RecordBatch>();
        await foreach (var batch in execution.Batches)
        {
            batches.Add(batch);
        }

        return batches;
    }

    /// <summary>A view whose one read burns CPU: a cross join of <c>all_objects</c> with itself.</summary>
    private static Task SlowViewAsync(string connectionString, CancellationToken ct) =>
        ExecuteAsync(connectionString, ct,
            "CREATE TABLE \"items\" (\"id\" NUMBER(9) NOT NULL PRIMARY KEY)",
            "INSERT INTO \"items\" VALUES (1)",
            "CREATE VIEW \"waits\" AS SELECT \"id\" FROM \"items\" WHERE "
            + "(SELECT COUNT(*) FROM all_objects a CROSS JOIN all_objects b) >= 0");

    private async Task<Exception?> OutcomeAsync(string connectionString, TimeSpan? queryTimeout, CancellationToken ct)
    {
        var source = OracleSources.Builder("ora", connectionString, "ora")
            .Options(new SourceOptions { QueryTimeout = queryTimeout })
            .AddTable("waits", [new ColumnDescriptor { Name = "id", Type = ChalkType.Int32() }])
            .Build();
        await using var engine = await EngineAsync(ExecutionEngine.Vectorised, source);
        try
        {
            var prepared = await engine.PrepareAsync("SELECT id FROM ora.waits", ct: ct);
            await using var run = await engine.ExecuteAsync(prepared, ct: ct);
            await foreach (var batch in run.Batches)
            {
                batch.Dispose();
            }
        }
        catch (Exception failure)
        {
            return failure;
        }

        return null;
    }

    private static async Task ExecuteAsync(string connectionString, CancellationToken ct, params string[] statements)
    {
        await using var connection = new OracleConnection(connectionString);
        await connection.OpenAsync(ct);
        foreach (var sql in statements)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(ct);
        }
    }

    private async Task<ChalkEngine> EngineAsync(ExecutionEngine engine, ISourceRuntime source) =>
        await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "oracle-server",
            Sources = [source],
            Planner = sidecar.CreatePlanner(),
            Execution = new ExecutionOptions { Engine = engine, BatchSize = 4096 },
        });
}
