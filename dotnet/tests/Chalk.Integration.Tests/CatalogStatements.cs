namespace Chalk.Integration.Tests;

/// <summary>A statement over a <see cref="CatalogWorld"/> and the rows it gives, or none where it is refused.</summary>
internal sealed record CatalogStatement(string Sql, string[] Rows, params object?[] Parameters);

/// <summary>
/// The statements the catalogs are kept apart over. Each reads two or three of them, and joins, sets,
/// counts or orders one's rows by another's.
/// </summary>
internal static class CatalogStatements
{
    /// <summary>Each kind of join, set and sub-query over two catalogs, and what may be computed over one.</summary>
    public static readonly CatalogStatement[] Telling =
    [
        // A join of each kind.
        new("SELECT m.id, f.city FROM db.members m JOIN other.firms f ON f.name = m.company", ["2|Rome", "3|Bern", "4|Rome"]),
        new("SELECT m.id, f.city FROM other.firms f JOIN db.members m ON f.name = m.company", ["2|Rome", "3|Bern", "4|Rome"]),
        new("SELECT m.id, f.city FROM db.members m, other.firms f WHERE f.name = m.company AND f.city <> 'y'", ["2|Rome", "3|Bern", "4|Rome"]),
        new("SELECT m.id, f.city FROM db.members m LEFT JOIN other.firms f ON f.name = m.company AND f.rank = 2", ["2|NULL", "3|Bern", "4|NULL"]),
        new("SELECT m.id, f.city FROM other.firms f RIGHT JOIN db.members m ON f.name = m.company AND f.rank = 1", ["2|Rome", "3|NULL", "4|Rome"]),
        new("SELECT f.name, m.id FROM (SELECT * FROM other.firms WHERE rank < 3) f LEFT JOIN db.members m ON f.name = m.company", ["acme|2", "acme|4", "apex|3", "f1|NULL", "f2|NULL"]),
        new("SELECT f.name, m.id FROM (SELECT * FROM other.firms WHERE rank < 2) f FULL JOIN db.members m ON f.name = m.company", ["NULL|3", "acme|2", "acme|4", "f1|NULL"]),
        new("SELECT COUNT(*) FROM db.members m CROSS JOIN other.firms f", ["12006"]),
        new("SELECT m.id, f.name FROM db.members m JOIN other.firms f ON f.rank < m.id AND f.rank < 3", ["2|acme", "2|f1", "3|acme", "3|apex", "3|f1", "3|f2", "4|acme", "4|apex", "4|f1", "4|f2"]),
        new("SELECT m.id, f.rank FROM db.members m ASOF JOIN other.firms f MATCH_CONDITION m.id >= f.rank ON f.name = m.company", ["2|1", "3|2", "4|1"]),
        new("SELECT m.id, f.rank FROM db.members m LEFT ASOF JOIN other.firms f MATCH_CONDITION m.id > f.rank ON f.name = m.company", ["2|1", "3|2", "4|1"]),
        new("SELECT m.id, x.city FROM db.members m CROSS JOIN LATERAL (SELECT f.city FROM other.firms f WHERE f.name = m.company) x", ["2|Rome", "3|Bern", "4|Rome"]),
        new("SELECT f.city FROM other.firms f WHERE f.name IN (SELECT company FROM db.members)", ["Bern", "Rome"]),
        new("SELECT f.city FROM other.firms f WHERE EXISTS (SELECT 1 FROM db.staff s WHERE s.company = f.name)", ["Bern", "Rome"]),
        new("SELECT COUNT(*) FROM other.firms f WHERE NOT EXISTS (SELECT 1 FROM db.staff s WHERE s.company = f.name)", ["4000"]),
        new("SELECT COUNT(*) FROM other.firms f WHERE f.name NOT IN (SELECT company FROM db.members)", ["4000"]),
        new("SELECT m.id FROM db.members m WHERE m.company IN (SELECT name FROM other.firms WHERE rank = 2) OR m.id = 4", ["3", "4"]),
        new("SELECT m.id, (SELECT COUNT(*) FROM other.visits v WHERE v.firm = m.company) FROM db.members m", ["2|2", "3|6", "4|2"]),
        new("SELECT m.id, (SELECT MAX(f.city) FROM other.firms f WHERE f.name = m.company) FROM db.members m", ["2|Rome", "3|Bern", "4|Rome"]),
        new("SELECT s.id FROM db.staff s WHERE EXISTS (SELECT 1 FROM other.firms f WHERE f.name = s.company AND f.rank = s.id - 1)", ["2"]),
        new("SELECT m.id FROM db.members m WHERE m.id > (SELECT MIN(rank) FROM other.firms)", ["2", "3", "4"]),
        new("SELECT m.id, m.id = (SELECT MAX(id) FROM db.teams) FROM db.members m WHERE m.id < (SELECT COUNT(*) FROM other.firms)", ["2|False", "3|True", "4|False"]),

        // Two tables of one catalog, joined to each other or only through another's.
        new("SELECT m.id, t.label, f.city FROM db.members m JOIN db.teams t ON t.company = m.company JOIN other.firms f ON f.name = t.company", ["2|red|Rome", "3|blue|Bern", "4|red|Rome"]),
        new("SELECT t.label, f.city FROM db.members m JOIN db.teams t ON t.company = m.company JOIN other.firms f ON f.name = t.company", ["blue|Bern", "red|Rome", "red|Rome"]),
        new("SELECT m.id, f.city FROM db.members m JOIN own.links l ON l.company = m.company JOIN other.firms f ON f.name = l.company", ["2|Rome", "3|Bern", "4|Rome"]),
        new("SELECT m.id, f.city, v.id FROM db.members m JOIN other.firms f ON f.name = m.company JOIN other.visits v ON v.firm = f.name AND v.id < 5", ["2|Rome|1", "2|Rome|2", "3|Bern|3", "3|Bern|4", "4|Rome|1", "4|Rome|2"]),
        new("SELECT m.id, t.id FROM db.members m JOIN other.firms f ON f.name = m.company JOIN db.teams t ON t.label = CASE f.city WHEN 'Rome' THEN 'red' ELSE 'blue' END", ["2|2", "3|3", "4|2"]),
        new("SELECT m.id, f.city FROM db.members m JOIN other.firms f ON f.name = m.company JOIN db.teams t ON t.company = f.name", ["2|Rome", "3|Bern", "4|Rome"]),
        new("SELECT f.city, n.code FROM db.near n JOIN other.firms f ON f.name = n.name JOIN db.members m ON m.company = n.name", ["Bern|APEX", "Rome|ACME", "Rome|ACME"]),
        new("SELECT m.id FROM db.members m LEFT JOIN db.teams t ON t.id = m.id LEFT JOIN other.firms f ON f.name = t.company", ["2", "3", "4"]),
        new("WITH m AS (SELECT id, company FROM db.members) SELECT a.id, f.city FROM m a JOIN m b ON a.id = b.id JOIN other.firms f ON f.name = b.company", ["2|Rome", "3|Bern", "4|Rome"]),
        new("SELECT m.id FROM db.members m JOIN other.firms f ON f.name = m.company WHERE EXISTS (SELECT 1 FROM db.teams t WHERE t.company = m.company AND t.id < 3)", ["2", "4"]),

        // Keys computed from a policy's column, grouped by it, combined or numbered by it.
        new("SELECT m.id, f.city FROM db.members m JOIN other.firms f ON f.name = LOWER(UPPER(m.company))", ["2|Rome", "3|Bern", "4|Rome"]),
        new("SELECT m.id, f.city FROM db.members m JOIN other.firms f ON f.name = COALESCE(m.company, 'none')", ["2|Rome", "3|Bern", "4|Rome"]),
        new("SELECT m.id, f.city FROM db.members m JOIN other.firms f ON f.name = m.company AND f.rank < m.id", ["2|Rome", "3|Bern", "4|Rome"]),
        new("SELECT m.id, f.city || m.company FROM db.members m JOIN other.firms f ON f.rank = m.id AND f.city <> 'x'", ["2|Bernacme"]),
        new("SELECT m.id FROM db.members m JOIN other.firms f ON f.rank = m.id WHERE f.name = m.company OR f.city = 'x'", ["2", "3", "4"]),
        new("SELECT x.n, f.city FROM (SELECT company, COUNT(*) AS n FROM db.members GROUP BY company) x JOIN other.firms f ON f.name = x.company", ["1|Bern", "2|Rome"]),
        new("SELECT f.city FROM (SELECT MIN(company) AS c FROM db.members) x JOIN other.firms f ON f.name = x.c", ["Rome"]),
        new("SELECT f.city, COUNT(*) FROM db.members m JOIN other.firms f ON f.name = m.company GROUP BY f.city", ["Bern|1", "Rome|2"]),
        new("SELECT f.name, COUNT(*) FROM db.members m JOIN other.firms f ON f.name = m.company GROUP BY f.name ORDER BY f.name LIMIT 1", ["acme|2"]),
        new("SELECT f.city, COUNT(*) FROM db.members m JOIN other.firms f ON f.name = m.company GROUP BY f.city HAVING COUNT(*) > 1", ["Rome|2"]),
        new("SELECT DISTINCT f.city FROM db.members m JOIN other.firms f ON f.name = m.company", ["Bern", "Rome"]),
        new("SELECT m.company, SUM(v.fee) FROM db.members m JOIN other.visits v ON v.member = m.id GROUP BY m.company", ["acme|60", "apex|30"]),
        new("SELECT x.id, f.city FROM (SELECT id, company, ROW_NUMBER() OVER (PARTITION BY company ORDER BY id) AS r FROM db.members) x JOIN other.firms f ON f.name = x.company WHERE x.r = 1", ["2|Rome", "3|Bern"]),
        new("SELECT m.id, ROW_NUMBER() OVER (PARTITION BY f.city ORDER BY m.id) FROM db.members m JOIN other.firms f ON f.name = m.company", ["2|1", "3|1", "4|2"]),

        // Set operations, and a limit over them.
        new("SELECT company FROM db.members UNION ALL SELECT name FROM other.firms WHERE rank < 2", ["acme", "acme", "acme", "apex", "f1"]),
        new("SELECT company FROM db.members UNION SELECT name FROM other.firms WHERE rank < 3", ["acme", "apex", "f1", "f2"]),
        new("SELECT f.city FROM (SELECT company AS c FROM db.members UNION SELECT label FROM own.links) x JOIN other.firms f ON f.name = x.c", ["Bern", "Rome"]),
        new("SELECT company FROM db.members INTERSECT SELECT name FROM other.firms", ["acme", "apex"]),
        new("SELECT name FROM other.firms WHERE rank < 5 EXCEPT SELECT company FROM db.members", ["f1", "f2", "f3", "f4"]),
        new("SELECT x, COUNT(*) FROM (SELECT 'm' AS x FROM db.members UNION ALL SELECT 'f' FROM other.firms) u GROUP BY x", ["f|4002", "m|3"]),
        new("SELECT id FROM (SELECT id FROM db.members UNION ALL SELECT id FROM other.visits) u ORDER BY id LIMIT 2", ["1", "2"]),
        new("SELECT id FROM db.members UNION ALL SELECT id FROM other.visits ORDER BY 1 DESC LIMIT 1", ["4000"]),

        // Order, limits and conditions of the statement's own.
        new("SELECT m.id, v.firm FROM db.members m JOIN other.visits v ON v.member = m.id", ["2|acme", "3|apex", "4|apex"]),
        new("SELECT m.id, v.firm FROM db.members m JOIN other.visits v ON v.member = m.id ORDER BY m.id DESC LIMIT 1", ["4|apex"]),
        new("SELECT m.id, v.firm FROM db.members m JOIN other.visits v ON v.member = m.id ORDER BY v.id LIMIT 2 OFFSET 1", ["3|apex", "4|apex"]),
        new("SELECT m.id, v.firm FROM db.members m JOIN other.visits v ON v.member = m.id WHERE m.id = 3", ["3|apex"]),
        new("SELECT m.id, f.city FROM db.members m JOIN other.firms f ON f.name = m.company WHERE m.company = 'apex'", ["3|Bern"]),
        new("SELECT m.id, f.city FROM db.members m JOIN other.firms f ON f.name = m.company WHERE f.name = 'apex'", ["3|Bern"]),
        new("SELECT m.id, f.city FROM db.members m JOIN other.firms f ON f.name = m.company WHERE m.id BETWEEN 2 AND 3 AND f.rank IN (1, 2)", ["2|Rome", "3|Bern"]),
        new("SELECT m.id, v.id FROM db.members m JOIN other.visits v ON v.member = m.id WHERE m.id = ? AND v.fee > ?", ["4|4"], 4, 10),
        new("SELECT m.id FROM db.members m JOIN other.firms f ON f.name = m.company WHERE 1 = 0", []),
        new("SELECT m.id FROM db.members m JOIN other.firms f ON f.name = m.company LIMIT 0", []),
        new("SELECT 1 FROM db.members m JOIN other.firms f ON f.name = m.company", ["1", "1", "1"]),

        // Columns a policy masks or lets out only in groups.
        new("SELECT * FROM db.staff s JOIN other.firms f ON f.name = s.company WHERE s.id > 2", ["3|acme|s3|acme|Rome|A|1", "4|apex|s4|apex|Bern|A|2"]),
        new("SELECT m.id, m.note, f.code FROM db.members m JOIN other.firms f ON f.name = m.company", ["2|m2|A", "3|A|A", "4|n4|A"]),
        new("SELECT m.id, f.name FROM db.members m JOIN other.firms f ON f.code = m.note", ["3|acme", "3|apex"]),
        new("SELECT m.id, f.name FROM db.members m JOIN other.firms f ON f.code = UPPER(SUBSTRING(m.company, 1, 1)) AND f.rank < 3", ["2|acme", "2|apex", "3|acme", "3|apex", "4|acme", "4|apex"]),
        new("SELECT m.id, f.city FROM db.members m JOIN other.firms f ON f.name = m.company WHERE m.note LIKE 'A%'", ["3|Bern"]),
        new("SELECT m.id, f.city FROM db.members m JOIN other.firms f ON f.name = m.company WHERE f.code = 'ACME' OR m.note = 'A' OR m.note = 'A3'", ["3|Bern"]),
        new("SELECT f.city, MAX(m.note), MIN(f.code) FROM db.members m JOIN other.firms f ON f.name = m.company GROUP BY f.city", ["Bern|A|A", "Rome|n4|A"]),
        new("SELECT SUM(m.qty), COUNT(*) FROM db.members m JOIN other.firms f ON f.name = m.company", ["12|3"]),
        new("SELECT f.city, SUM(m.qty) FROM db.members m JOIN other.firms f ON f.name = m.company GROUP BY f.city", ["Bern|NULL", "Rome|NULL"]),
        new("SELECT v.firm, AVG(m.qty) FROM db.members m JOIN other.visits v ON v.member = m.id GROUP BY v.firm", ["acme|NULL", "apex|6"]),
        new("SELECT x.q, f.city FROM (SELECT company, SUM(qty) AS q FROM db.members GROUP BY company) x JOIN other.firms f ON f.name = x.company", ["NULL|Bern", "NULL|Rome"]),

        // A column that is never NULL, asked whether it is: over the table itself nothing is left to join.
        new("SELECT f.name FROM other.firms f JOIN db.teams t ON f.rank = t.id WHERE t.company IS NULL", []),
        new("SELECT f.name FROM other.firms f JOIN db.teams t ON f.rank = t.id AND t.company IS NULL", []),
        new("SELECT COUNT(*) FROM other.firms f JOIN db.teams t ON f.rank = t.id WHERE t.company IS NULL", ["0"]),
        new("SELECT f.name FROM other.firms f LEFT JOIN db.teams t ON f.rank = t.id AND t.company IS NULL WHERE f.rank < 3", ["acme", "apex", "f1", "f2"]),
        new("SELECT f.name FROM other.firms f WHERE f.rank IN (SELECT t.id FROM db.teams t WHERE t.company IS NULL)", []),
        new("SELECT f.name FROM other.firms f WHERE EXISTS (SELECT 1 FROM db.teams t WHERE t.company IS NULL)", []),
        new("SELECT f.name FROM other.firms f WHERE f.rank < 3 AND NOT EXISTS (SELECT 1 FROM db.teams t WHERE t.company IS NULL)", ["acme", "apex", "f1", "f2"]),
        new("SELECT COUNT(*) FROM other.firms f WHERE f.name NOT IN (SELECT t.company FROM db.teams t WHERE t.company IS NULL)", ["4002"]),
        new("SELECT f.name FROM other.firms f WHERE f.rank < 3 UNION ALL SELECT t.label FROM db.teams t WHERE t.company IS NULL", ["acme", "apex", "f1", "f2"]),
        new("SELECT f.rank, m.note FROM other.firms f JOIN db.members m ON f.rank = m.id WHERE m.company IS NULL", []),
        new("SELECT DISTINCT m.note, l.label FROM db.members m JOIN own.links l ON l.label = m.note WHERE m.company IS NULL", []),
    ];

    /// <summary>More of the shapes that turn into a join, a window or a leaf of their own on the way.</summary>
    private static readonly CatalogStatement[] More =
    [
        new("SELECT m.id, f.city FROM db.members m JOIN other.firms f ON f.name = m.company AND m.note = 'A' WHERE f.rank IN (SELECT id FROM own.links l JOIN db.teams t ON t.company = l.company)", ["3|Bern"]),
        new("SELECT f.city, s.company, COUNT(*) FROM db.staff s JOIN other.firms f ON f.name = s.company GROUP BY ROLLUP (f.city, s.company)", ["Bern|NULL|1", "Bern|apex|1", "NULL|NULL|3", "Rome|NULL|2", "Rome|acme|2"]),
        new("SELECT f.city, s.company, COUNT(*) FROM db.staff s JOIN other.firms f ON f.name = s.company GROUP BY GROUPING SETS ((f.city), (s.company), ())", ["Bern|NULL|1", "NULL|NULL|3", "NULL|acme|2", "NULL|apex|1", "Rome|NULL|2"]),
        new("SELECT f.city, COUNT(*) FILTER (WHERE m.id > 2), COUNT(DISTINCT m.company) FROM db.members m JOIN other.firms f ON f.name = m.company GROUP BY f.city", ["Bern|1|1", "Rome|1|1"]),
        new("SELECT f.city, SUM(m.qty) FILTER (WHERE f.rank < 3) FROM db.members m JOIN other.firms f ON f.name = m.company GROUP BY f.city", ["Bern|NULL", "Rome|NULL"]),
        new("SELECT f.city, LISTAGG(s.label, ',') WITHIN GROUP (ORDER BY s.id) FROM db.staff s JOIN other.firms f ON f.name = s.company GROUP BY f.city", ["Bern|s4", "Rome|s2,s3"]),
        new("SELECT s.id, SUM(v.fee) OVER (ORDER BY s.id ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) FROM db.staff s JOIN other.visits v ON v.member = s.id", ["2|20", "3|50", "4|70"]),
        new("SELECT firm FROM other.visits WHERE id < 5 EXCEPT ALL SELECT company FROM db.members", ["apex"]),
        new("SELECT m.id FROM db.members m WHERE m.id > ALL (SELECT rank FROM other.firms WHERE rank < 3)", ["3", "4"]),
        new("SELECT m.id FROM db.members m WHERE m.company = SOME (SELECT firm FROM other.visits WHERE id < 3)", ["2", "4"]),
        new("SELECT s.id FROM db.staff s WHERE (s.id, s.company) IN (SELECT v.id, v.firm FROM other.visits v)", ["2", "4"]),
        new("SELECT s.id, x.id FROM db.staff s, LATERAL (SELECT v.id FROM other.visits v WHERE v.firm = s.company ORDER BY v.id DESC LIMIT 1) x", ["2|2", "3|2", "4|8"]),
        new("SELECT s.id FROM db.staff s WHERE EXISTS (SELECT 1 FROM other.firms f WHERE f.name = s.company AND EXISTS (SELECT 1 FROM db.teams t WHERE t.company = s.company AND t.id = f.rank + 1))", ["2", "3", "4"]),
        new("SELECT f.name FROM other.firms f WHERE f.rank < 4 AND NOT EXISTS (SELECT 1 FROM db.staff s JOIN own.links l ON l.company = s.company WHERE s.company = f.name)", ["f1", "f2", "f3"]),
        new("SELECT s.id FROM db.staff s JOIN other.firms f ON f.name = s.company AND f.rank = (SELECT MIN(id) FROM own.links JOIN db.teams USING (company))", ["2", "3"]),
        new("SELECT s.id, v.k FROM db.staff s JOIN (VALUES (2, 'a'), (4, 'b')) AS v(i, k) ON v.i = s.id JOIN other.firms f ON f.name = s.company", ["2|a", "4|b"]),
        new("SELECT s.id, f.city FROM db.staff s JOIN other.firms f ON f.name = s.company QUALIFY ROW_NUMBER() OVER (PARTITION BY f.city ORDER BY s.id DESC) = 1", ["3|Rome", "4|Bern"]),
        new("SELECT s.id FROM db.staff s WHERE s.id NOT IN (SELECT rank FROM other.firms WHERE rank > 2)", ["2"]),
        new("SELECT s.id FROM db.staff s WHERE s.label NOT IN (SELECT code FROM other.firms WHERE rank < 3)", ["2", "3", "4"]),
        new("SELECT s.id, f.name FROM db.staff s LEFT JOIN other.firms f ON f.name = s.company WHERE f.name IS NULL", []),
        new("SELECT s.id, f.name FROM db.staff s LEFT JOIN other.firms f ON f.name = s.company AND f.rank = 1 WHERE f.name IS NULL OR s.id = 2", ["2|acme", "4|NULL"]),
        new("SELECT s.id, f.name, l.label FROM db.staff s FULL JOIN own.links l ON l.company = s.company LEFT JOIN other.firms f ON f.name = l.company", ["2|acme|red", "3|acme|red", "4|apex|y", "NULL|NULL|x"]),
        new("SELECT CASE WHEN EXISTS (SELECT 1 FROM db.staff WHERE company = 'acme') THEN f.city ELSE 'none' END FROM other.firms f WHERE f.rank = 1", ["Rome", "x"]),
        new("SELECT f.city FROM other.firms f WHERE f.name = (SELECT MIN(company) FROM db.staff) AND f.rank = 1", ["Rome"]),
        new("SELECT s.id FROM db.staff s JOIN other.firms f ON f.name = s.company ORDER BY s.id, f.city LIMIT 2", ["2", "3"]),
        new("SELECT s.id FROM db.staff s JOIN other.firms f ON f.name = s.company AND s.company = 'acme' AND f.name = 'apex'", []),
        new("SELECT s.id, v.id FROM db.staff s JOIN other.visits v ON v.member = s.id AND v.id = s.id AND s.id = 3", ["3|3"]),
        new("SELECT a.id, b.id FROM db.staff a JOIN other.visits v ON v.id = a.id JOIN db.staff b ON b.id = v.member AND b.company = a.company", ["2|2", "3|3", "4|4"]),
        new("SELECT COUNT(*) FROM (SELECT s.id FROM db.staff s UNION SELECT v.id FROM other.visits v WHERE v.id < 10 UNION ALL SELECT t.id FROM db.teams t) x", ["12"]),
        new("SELECT x.c, COUNT(*) FROM (SELECT company AS c FROM db.staff UNION ALL SELECT firm FROM other.visits UNION ALL SELECT label FROM own.links) x WHERE x.c = 'acme' GROUP BY x.c", ["acme|4"]),
        new("SELECT s.id, (SELECT f.city FROM other.firms f WHERE f.name = s.company ORDER BY f.rank LIMIT 1) FROM db.staff s", ["2|Rome", "3|Rome", "4|Bern"]),
        new("SELECT s.id FROM db.staff s WHERE s.company LIKE 'a%' AND s.company IN (SELECT name FROM other.firms WHERE name LIKE '%e')", ["2", "3"]),
        new("SELECT MAX_BY(s.label, f.rank) FROM db.staff s JOIN other.firms f ON f.name = s.company", ["s4"]),
        new("SELECT s.id, f.city FROM db.staff s TABLESAMPLE BERNOULLI(100) JOIN other.firms f ON f.name = s.company", ["2|Rome", "3|Rome", "4|Bern"]),
        new("SELECT s.id, LAG(f.city) OVER (ORDER BY s.id) FROM db.staff s JOIN other.firms f ON f.name = s.company", ["2|NULL", "3|Rome", "4|Rome"]),
        new("SELECT f.city, m.note, COUNT(*) FROM db.members m JOIN other.firms f ON f.name = m.company GROUP BY f.city, m.note", ["Bern|A|1", "Rome|m2|1", "Rome|n4|1"]),
        new("SELECT m.note FROM db.members m JOIN other.firms f ON f.name = m.company ORDER BY f.code, m.note LIMIT 2", ["A", "m2"]),
        new("SELECT COUNT(m.qty), COUNT(DISTINCT m.id) FROM db.members m JOIN other.firms f ON f.name = m.company WHERE m.company = 'acme'", ["NULL|2"]),
        new("SELECT f.city, SUM(m.qty) + COUNT(*) FROM db.members m JOIN other.visits v ON v.member = m.id JOIN other.firms f ON f.name = v.firm GROUP BY f.city", ["Bern|14", "Rome|NULL"]),
        new("SELECT f.city, SUM(m.qty) FROM db.members m JOIN other.firms f ON f.rank < 4 GROUP BY f.city", ["Bern|12", "Rome|12", "x|36"]),
        new("SELECT s.id, (SELECT COUNT(*) FROM other.firms f WHERE f.rank < s.id) FROM db.staff s", ["2|2", "3|4", "4|5"]),
        new("SELECT s.id FROM db.staff s WHERE EXISTS (SELECT 1 FROM other.firms f WHERE f.rank > s.id AND f.name = s.company)", []),
        new("SELECT s.id FROM db.staff s WHERE NOT EXISTS (SELECT 1 FROM other.firms f WHERE f.rank = s.id AND f.city = 'x')", []),
        new("SELECT s.id, x.n FROM db.staff s LEFT JOIN LATERAL (SELECT COUNT(*) AS n FROM other.visits v WHERE v.firm = s.company AND v.id > s.id) x ON TRUE", ["2|0", "3|0", "4|4"]),
        new("SELECT s.id, x.id FROM db.staff s CROSS JOIN LATERAL (SELECT v.id FROM other.visits v JOIN db.teams t ON t.id = v.id WHERE v.firm = s.company) x", ["2|1", "2|2", "3|1", "3|2", "4|3"]),
        new("SELECT f.name, (SELECT MAX(s.id) FROM db.staff s JOIN db.teams t ON t.company = s.company WHERE s.company = f.name) FROM other.firms f WHERE f.rank < 3", ["acme|3", "apex|4", "f1|NULL", "f2|NULL"]),
        new("SELECT s.id FROM db.staff s WHERE s.id IN (SELECT v.id FROM other.visits v WHERE v.firm = s.company AND v.member = s.id)", ["2", "4"]),
        new("SELECT s.id FROM db.staff s WHERE s.id = (SELECT MAX(v.id) FROM other.visits v WHERE v.firm = s.company)", ["2"]),
        new("SELECT s.company, (SELECT SUM(v.fee) FROM other.visits v WHERE v.firm = s.company) - SUM(s.id) FROM db.staff s GROUP BY s.company", ["acme|25", "apex|326"]),
        new("SELECT f.city FROM other.firms f WHERE f.rank < 3 AND f.name IN (SELECT s.company FROM db.staff s WHERE s.id > (SELECT MIN(l) FROM (SELECT CHAR_LENGTH(label) AS l FROM own.links) q))", ["Bern", "Rome"]),
        new("SELECT s.id, f.rank FROM db.staff s JOIN other.firms f ON f.name = s.company OR f.rank = s.id", ["2|1", "2|2", "2|2", "3|1", "3|3", "4|2", "4|4"]),
        new("SELECT s.id, f.rank FROM db.staff s JOIN other.firms f ON f.name = s.company WHERE s.id + f.rank = 4", ["3|1"]),
        new("SELECT s.id, f.name FROM db.staff s JOIN other.firms f ON CAST(s.id AS VARCHAR) = SUBSTRING(f.name, 2) AND f.rank < 9", ["2|f2", "3|f3", "4|f4"]),
        new("SELECT s.id, f.name FROM db.staff s LEFT JOIN other.firms f ON f.name = s.company AND s.id > 2", ["2|NULL", "3|acme", "4|apex"]),
        new("SELECT s.id, f.name FROM db.staff s FULL JOIN (SELECT * FROM other.firms WHERE rank < 3) f ON f.name = s.company AND s.id > 2", ["2|NULL", "3|acme", "4|apex", "NULL|f1", "NULL|f2"]),
        new("SELECT s.id, v.fee FROM db.staff s ASOF JOIN other.visits v MATCH_CONDITION s.id > v.id ON v.firm = s.company", ["2|10", "3|20", "4|30"]),
        new("SELECT v.id, s.id FROM other.visits v LEFT ASOF JOIN db.staff s MATCH_CONDITION v.id >= s.id ON s.company = v.firm WHERE v.id < 10", ["1|NULL", "2|2", "3|NULL", "4|4", "5|4", "6|4", "7|4", "8|4", "9|NULL"]),
        new("SELECT * FROM (SELECT s.id, f.city FROM db.staff s JOIN other.firms f ON f.name = s.company) x JOIN (SELECT v.id AS vid, l.label FROM other.visits v JOIN own.links l ON l.company = v.firm) y ON y.vid = x.id", ["2|Rome|2|red", "3|Rome|3|y", "4|Bern|4|y"]),
        new("WITH a AS (SELECT s.id, f.city FROM db.staff s JOIN other.firms f ON f.name = s.company) SELECT x.id, y.id FROM a x JOIN a y ON x.city = y.city AND x.id < y.id", ["2|3"]),
        new("WITH a AS (SELECT company, COUNT(*) AS n FROM db.staff GROUP BY company), b AS (SELECT firm, COUNT(*) AS n FROM other.visits GROUP BY firm) SELECT a.company, a.n, b.n FROM a JOIN b ON a.company = b.firm", ["acme|2|2", "apex|1|6"]),
        new("SELECT COALESCE(a.c, b.c), a.n, b.n FROM (SELECT company AS c, COUNT(*) AS n FROM db.staff GROUP BY company) a FULL JOIN (SELECT firm AS c, SUM(fee) AS n FROM other.visits WHERE id < 12 GROUP BY firm) b ON a.c = b.c", ["acme|2|30", "apex|1|330", "rival|NULL|300"]),
        new("SELECT s.id FROM db.staff s JOIN other.firms f ON f.name = s.company WHERE s.company IN ('acme', 'none') ORDER BY f.rank DESC, s.id DESC", ["2", "3"]),
        new("SELECT s.id FROM db.staff s JOIN other.firms f ON f.name = s.company WHERE s.company = 'none'", []),
        new("SELECT s.id FROM db.staff s JOIN other.firms f ON f.name = s.company WHERE s.id > 2 AND s.id < 2", []),
        new("SELECT s.id FROM db.staff s JOIN other.firms f ON f.name = s.company WHERE f.city IS NOT NULL AND s.label IS NULL", []),
        new("SELECT COUNT(*) FROM db.staff s JOIN other.firms f ON f.name = s.company WHERE s.id = 99", ["0"]),
        new("SELECT COUNT(*) FROM db.staff WHERE company IN (SELECT name FROM other.firms WHERE FALSE)", ["0"]),
        new("SELECT id FROM db.staff WHERE id < 3 UNION ALL SELECT rank FROM other.firms WHERE FALSE", ["2"]),
        new("SELECT id, label FROM db.staff UNION ALL SELECT rank, code FROM other.firms WHERE rank < 3 AND code = 'A'", ["1|A", "2|A", "2|s2", "3|s3", "4|s4"]),
        new("SELECT company, id FROM db.staff UNION SELECT firm, member FROM other.visits WHERE id < 4 UNION SELECT company, CHAR_LENGTH(label) FROM own.links", ["acme|1", "acme|2", "acme|3", "apex|1", "apex|3", "apex|4", "rival|1"]),
        new("SELECT s.id, f.city, RANK() OVER (ORDER BY f.rank DESC), COUNT(*) OVER (PARTITION BY s.company) FROM db.staff s JOIN other.firms f ON f.name = s.company", ["2|Rome|2|2", "3|Rome|2|2", "4|Bern|1|1"]),
        new("SELECT s.id, CASE WHEN f.rank = 1 THEN s.label ELSE f.code END FROM db.staff s JOIN other.firms f ON f.name = s.company", ["2|s2", "3|s3", "4|A"]),
        new("SELECT COUNT(*), MIN(s.id), MAX(f.rank), AVG(v.fee) FROM db.staff s CROSS JOIN other.firms f JOIN other.visits v ON v.id = s.id WHERE f.rank < 3", ["12|2|2|30"]),
        new("SELECT s.id FROM db.staff s, other.firms f, own.links l, db.teams t WHERE s.company = f.name AND f.name = l.company AND l.company = t.company", ["2", "3", "4"]),
        new("SELECT s.id, t.id, l.label FROM db.staff s JOIN db.teams t ON t.id = s.id JOIN other.firms f ON f.name = s.company JOIN own.links l ON l.company = t.company", ["2|2|red", "3|3|y"]),
        new("SELECT f.city, COUNT(m.qty) FROM db.members m LEFT JOIN other.firms f ON f.name = m.company GROUP BY f.city", ["Bern|NULL", "Rome|NULL"]),
        new("SELECT SUM(x.q) FROM (SELECT m.qty AS q, f.city FROM db.members m JOIN other.firms f ON f.name = m.company) x", ["12"]),
        new("SELECT v.firm, SUM(m.qty) FROM db.members m JOIN other.visits v ON v.member >= m.id AND v.id < 6 GROUP BY v.firm HAVING SUM(m.qty) > 1", ["apex|31"]),
        new("SELECT COUNT(*) FROM db.members m JOIN other.firms f ON f.code = m.note AND f.code = 'A'", ["2"]),
        new("SELECT DISTINCT m.note, f.code FROM db.members m JOIN other.firms f ON f.rank <= m.id AND f.rank < 3", ["A|A", "A|F", "m2|A", "m2|F", "n4|A", "n4|F"]),
        new("SELECT SUM(m.qty) FROM db.members m WHERE m.company IN (SELECT name FROM other.firms)", ["12"]),
        new("SELECT s.id FROM db.staff s JOIN other.firms f ON f.name = s.company FETCH FIRST 1 ROW ONLY", ["2"]),

        // What else may be settled by a column that is never NULL.
        new("SELECT f.name, t.id FROM other.firms f JOIN db.teams t ON f.rank = t.id WHERE t.company IS NOT NULL", ["acme|1", "apex|2", "f1|1", "f2|2", "f3|3"]),
        new("SELECT f.name FROM other.firms f JOIN db.teams t ON f.rank = t.id WHERE t.company IS NULL OR f.city = 'Rome'", ["acme"]),
        new("SELECT f.name FROM other.firms f JOIN db.teams t ON f.rank = t.id WHERE COALESCE(t.company, f.code) = 'acme'", ["apex", "f2"]),
        new("SELECT f.name FROM other.firms f JOIN db.teams t ON f.rank = t.id WHERE CASE WHEN t.company IS NULL THEN f.city ELSE f.name END = 'acme'", ["acme"]),
        new("SELECT f.name FROM other.firms f JOIN db.teams t ON f.rank = t.id WHERE t.company = t.company", ["acme", "apex", "f1", "f2", "f3"]),
        new("SELECT f.name FROM other.firms f JOIN db.teams t ON f.rank = t.id WHERE t.id IS NULL", []),
        new("SELECT f.name FROM other.firms f JOIN db.teams t ON f.rank = t.id WHERE t.company <> t.company", []),

        // Two parts of one catalog among joins enough to be ordered by rule, each with a column of its own first.
        new("SELECT t.k, g.c FROM (SELECT DISTINCT company AS k FROM own.links) t JOIN (SELECT DISTINCT l.company AS k, s.company AS c FROM own.links l JOIN db.staff s ON s.label <> l.company) g ON g.k = t.k JOIN other.firms f ON f.name = g.c WHERE t.k IN (SELECT firm FROM other.visits) AND t.k IN (SELECT company FROM db.members)", ["acme|acme", "acme|apex", "apex|acme", "apex|apex"]),
    ];

    /// <summary>What a statement may say that is typed, rewritten or read ahead of the rest of it.</summary>
    private static readonly CatalogStatement[] Later =
    [
        // A window that counts rows and reads no column of them.
        new("SELECT s.id, COUNT(*) OVER () FROM db.staff s JOIN other.firms f ON f.name = s.company", ["2|3", "3|3", "4|3"]),
        new("SELECT x.n, f.city FROM (SELECT company, COUNT(*) OVER () AS n FROM db.staff) x JOIN other.firms f ON f.name = x.company", ["3|Bern", "3|Rome", "3|Rome"]),
        new("SELECT x.n, COUNT(*) FROM (SELECT COUNT(*) OVER () AS n FROM other.firms) x CROSS JOIN db.teams t GROUP BY x.n", ["4002|12006"]),
        new("SELECT DISTINCT COUNT(*) OVER () FROM other.visits v WHERE v.member IN (SELECT id FROM db.staff)", ["3"]),

        // The first row of a sub-query, for a value.
        new("SELECT s.id, (SELECT v.fee FROM other.visits v WHERE v.firm = s.company ORDER BY v.id DESC FETCH FIRST 1 ROW ONLY) FROM db.staff s", ["2|20", "3|20", "4|80"]),
        new("SELECT s.id FROM db.staff s WHERE s.company = (SELECT f.name FROM other.firms f ORDER BY f.rank, f.name FETCH FIRST 1 ROW ONLY)", ["2", "3"]),
        new("SELECT f.name, (SELECT s.label FROM db.staff s WHERE s.company = f.name ORDER BY s.id DESC FETCH FIRST 1 ROW ONLY) FROM other.firms f WHERE f.rank = 1", ["acme|s3", "f1|NULL"]),

        // A NULL written with no type.
        new("SELECT s.id, NULL AS n, f.city FROM db.staff s JOIN other.firms f ON f.name = s.company", ["2|NULL|Rome", "3|NULL|Rome", "4|NULL|Bern"]),
        new("SELECT s.id, COALESCE(NULL, f.city) FROM db.staff s JOIN other.firms f ON f.name = s.company", ["2|Rome", "3|Rome", "4|Bern"]),
        new("SELECT id, NULL AS c FROM db.staff UNION ALL SELECT NULL, city FROM other.firms WHERE rank = 1", ["2|NULL", "3|NULL", "4|NULL", "NULL|Rome", "NULL|x"]),

        // Lists, whose order and whose NULLs are settled where the statement doesn't.
        new("SELECT LISTAGG(f.city, ',') WITHIN GROUP (ORDER BY f.city) FROM db.staff s LEFT JOIN other.firms f ON f.name = s.company AND f.rank = 1", ["Rome,Rome"]),
        new("SELECT f.city, CARDINALITY(ARRAY_AGG(s.label ORDER BY s.label DESC)) FROM db.staff s RIGHT JOIN other.firms f ON f.name = s.company WHERE f.rank = 1 GROUP BY f.city", ["Rome|2", "x|1"]),

        // Two conditions compared as values, and joins that keep the rows neither side matched.
        new("SELECT s.id FROM db.staff s JOIN other.firms f ON f.name = s.company WHERE (s.label LIKE '%2') = (f.city LIKE 'R%')", ["2", "4"]),
        new("SELECT x.t, x.s, f.city FROM (SELECT t.company AS t, s.label AS s FROM db.teams t FULL JOIN db.staff s ON s.id = t.id) x LEFT JOIN other.firms f ON f.name = x.t", ["NULL|s4|NULL", "acme|s2|Rome", "apex|s3|Bern", "rival|NULL|NULL"]),

        // Bits, texts cut short, a table joined to itself and a key both sides filter.
        new("SELECT s.id, BITAND(s.id, f.rank) FROM db.staff s JOIN other.firms f ON f.name = s.company", ["2|0", "3|1", "4|0"]),
        new("SELECT s.id FROM db.staff s JOIN other.firms f ON f.name = s.company AND f.rank = BITAND(s.id, 1) + 1", ["2"]),
        new("SELECT s.id, f.city FROM db.staff s JOIN other.firms f ON CAST(f.name AS VARCHAR(2)) = CAST(s.company AS VARCHAR(2)) WHERE f.rank < 3", ["2|Rome", "3|Rome", "4|Bern"]),
        new("SELECT s.id, f.city FROM db.staff s JOIN other.firms f ON LEFT(f.name, 3) = LEFT(s.company, 3) AND RIGHT(f.name, 1) = RIGHT(s.company, 1)", ["2|Rome", "3|Rome", "4|Bern"]),
        new("SELECT a.id, b.id FROM db.staff a JOIN db.staff b ON b.id = a.id + 1 JOIN other.firms f ON f.name = b.company AND f.rank <= a.id", ["2|3", "3|4"]),
        new("SELECT s.id FROM (SELECT id, company FROM db.staff WHERE company = 'acme') s JOIN (SELECT name FROM other.firms WHERE name = 'acme') f ON f.name = s.company", ["2", "3"]),
    ];

    public static readonly CatalogStatement[] All = [.. Telling, .. More, .. Later];

    /// <summary>
    /// Statements that say nothing of one catalog to another even when both are one: each side of a union
    /// is asked by itself, and the others have a condition no row satisfies.
    /// </summary>
    public static readonly HashSet<string> NeverCrossing = new(StringComparer.Ordinal)
    {
        "SELECT company FROM db.members UNION ALL SELECT name FROM other.firms WHERE rank < 2",
        "SELECT company FROM db.members UNION SELECT name FROM other.firms WHERE rank < 3",
        "SELECT id FROM (SELECT id FROM db.members UNION ALL SELECT id FROM other.visits) u ORDER BY id LIMIT 2",
        "SELECT id FROM db.members UNION ALL SELECT id FROM other.visits ORDER BY 1 DESC LIMIT 1",
        "SELECT m.id FROM db.members m JOIN other.firms f ON f.name = m.company WHERE 1 = 0",
        "SELECT m.id FROM db.members m JOIN other.firms f ON f.name = m.company LIMIT 0",
        "SELECT s.id FROM db.staff s JOIN other.firms f ON f.name = s.company AND s.company = 'acme' AND f.name = 'apex'",
        "SELECT COUNT(*) FROM (SELECT s.id FROM db.staff s UNION SELECT v.id FROM other.visits v WHERE v.id < 10 UNION ALL SELECT t.id FROM db.teams t) x",
        "SELECT x.c, COUNT(*) FROM (SELECT company AS c FROM db.staff UNION ALL SELECT firm FROM other.visits UNION ALL SELECT label FROM own.links) x WHERE x.c = 'acme' GROUP BY x.c",
        "SELECT s.id FROM db.staff s JOIN other.firms f ON f.name = s.company WHERE s.id > 2 AND s.id < 2",
        "SELECT COUNT(*) FROM db.staff WHERE company IN (SELECT name FROM other.firms WHERE FALSE)",
        "SELECT id FROM db.staff WHERE id < 3 UNION ALL SELECT rank FROM other.firms WHERE FALSE",
        "SELECT id, label FROM db.staff UNION ALL SELECT rank, code FROM other.firms WHERE rank < 3 AND code = 'A'",
        "SELECT id, NULL AS c FROM db.staff UNION ALL SELECT NULL, city FROM other.firms WHERE rank = 1",
        "SELECT COUNT(*) FROM other.firms f JOIN db.teams t ON f.rank = t.id WHERE t.company IS NULL",
        "SELECT f.name FROM other.firms f LEFT JOIN db.teams t ON f.rank = t.id AND t.company IS NULL WHERE f.rank < 3",
        "SELECT f.name FROM other.firms f WHERE f.rank < 3 AND NOT EXISTS (SELECT 1 FROM db.teams t WHERE t.company IS NULL)",
        "SELECT f.name FROM other.firms f JOIN db.teams t ON f.rank = t.id WHERE t.id IS NULL",
        "SELECT f.name FROM other.firms f JOIN db.teams t ON f.rank = t.id WHERE t.company <> t.company",
    };

    /// <summary>
    /// The statements that need not ask every database they name: no row could satisfy their own words,
    /// or in one case those and the policy of the only database left unasked.
    /// </summary>
    public static readonly HashSet<string> Contradicting = new(StringComparer.Ordinal)
    {
        "SELECT m.id FROM db.members m JOIN other.firms f ON f.name = m.company WHERE 1 = 0",
        "SELECT s.id FROM db.staff s JOIN other.firms f ON f.name = s.company AND s.company = 'acme' AND f.name = 'apex'",
        "SELECT s.id FROM db.staff s JOIN other.firms f ON f.name = s.company WHERE s.company = 'none'",
        "SELECT s.id FROM db.staff s JOIN other.firms f ON f.name = s.company WHERE s.id > 2 AND s.id < 2",
        "SELECT COUNT(*) FROM db.staff WHERE company IN (SELECT name FROM other.firms WHERE FALSE)",
        "SELECT id FROM db.staff WHERE id < 3 UNION ALL SELECT rank FROM other.firms WHERE FALSE",
        "SELECT f.name FROM other.firms f JOIN db.teams t ON f.rank = t.id WHERE t.id IS NULL",
        "SELECT f.name FROM other.firms f JOIN db.teams t ON f.rank = t.id WHERE t.company <> t.company",
    };

    /// <summary>
    /// The statements <c>db</c> can answer without being asked, since it says the column is never NULL. Every
    /// other database must be, and what is disclosed is what it would be if the column could be NULL.
    /// </summary>
    public static readonly HashSet<string> Settled = new(StringComparer.Ordinal)
    {
        "SELECT f.name FROM other.firms f JOIN db.teams t ON f.rank = t.id WHERE t.company IS NULL",
        "SELECT f.name FROM other.firms f JOIN db.teams t ON f.rank = t.id AND t.company IS NULL",
        "SELECT COUNT(*) FROM other.firms f JOIN db.teams t ON f.rank = t.id WHERE t.company IS NULL",
        "SELECT f.name FROM other.firms f LEFT JOIN db.teams t ON f.rank = t.id AND t.company IS NULL WHERE f.rank < 3",
        "SELECT f.name FROM other.firms f WHERE f.rank IN (SELECT t.id FROM db.teams t WHERE t.company IS NULL)",
        "SELECT f.name FROM other.firms f WHERE EXISTS (SELECT 1 FROM db.teams t WHERE t.company IS NULL)",
        "SELECT f.name FROM other.firms f WHERE f.rank < 3 AND NOT EXISTS (SELECT 1 FROM db.teams t WHERE t.company IS NULL)",
        "SELECT COUNT(*) FROM other.firms f WHERE f.name NOT IN (SELECT t.company FROM db.teams t WHERE t.company IS NULL)",
        "SELECT f.name FROM other.firms f WHERE f.rank < 3 UNION ALL SELECT t.label FROM db.teams t WHERE t.company IS NULL",
        "SELECT f.rank, m.note FROM other.firms f JOIN db.members m ON f.rank = m.id WHERE m.company IS NULL",
        "SELECT DISTINCT m.note, l.label FROM db.members m JOIN own.links l ON l.label = m.note WHERE m.company IS NULL",
    };

    /// <summary>What a policy refuses, whatever it is joined to.</summary>
    public static readonly string[] Refused =
    [
        "SELECT m.id, m.qty FROM db.members m JOIN other.firms f ON f.name = m.company",
        "SELECT m.id FROM db.members m JOIN other.firms f ON f.name = m.company WHERE m.qty > 5",
        "SELECT m.id FROM db.members m JOIN other.firms f ON f.name = m.company ORDER BY m.qty",
        "SELECT m.id FROM db.members m JOIN other.firms f ON f.rank = m.qty",
        "SELECT m.id FROM other.firms f JOIN db.members m ON f.name = m.company AND f.rank < m.qty + 1",
        "SELECT x.city FROM (SELECT f.city, m.qty * 2 AS q FROM db.members m JOIN other.firms f ON f.name = m.company) x WHERE x.q = 14",
        "SELECT m.qty, COUNT(*) FROM db.members m JOIN other.firms f ON f.name = m.company GROUP BY m.qty",
        "SELECT qty FROM db.members UNION ALL SELECT rank FROM other.firms",
        "SELECT f.city FROM other.firms f WHERE f.rank IN (SELECT qty FROM db.members)",
        "SELECT f.city, (SELECT MAX(m.qty) FROM db.members m WHERE m.id = f.rank) FROM other.firms f",
        "SELECT f.city, SUM(m.qty) OVER (PARTITION BY f.city) FROM db.members m JOIN other.firms f ON f.name = m.company",
    ];
}
