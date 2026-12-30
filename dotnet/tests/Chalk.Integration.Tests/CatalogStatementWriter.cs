using System.Text;

namespace Chalk.Integration.Tests;

/// <summary>
/// Writes statements over the tables of a <see cref="CatalogWorld"/>: joins of every kind on whatever
/// columns come up, conditions, sub-queries, table expressions, sets, groups and limits. One seed always
/// writes the same statements, and an order it limits by is over every column, so their rows are too.
/// </summary>
internal sealed class CatalogStatementWriter(Random random)
{
    private sealed record Table(string Name, string Catalog, string[] Text, string[] Whole);

    private static readonly Table[] Tables =
    [
        new("db.members", "db", ["company", "note"], ["id", "at"]),
        new("db.teams", "db", ["company", "label"], ["id"]),
        new("db.staff", "db", ["company", "label"], ["id"]),
        new("db.near", "db", ["name", "city", "code"], []),
        new("other.firms", "other", ["name", "city", "code"], ["rank"]),
        new("other.visits", "other", ["firm"], ["id", "member", "fee"]),
        new("own.links", "own", ["company", "label"], []),
    ];

    private static readonly string[] Texts = ["'acme'", "'apex'", "'rival'", "'A'", "'red'", "'Rome'", "'f3'", "'x'"];

    /// <summary>What a FROM item offers: its columns as written, by type.</summary>
    private sealed record Scope(List<string> Text, List<string> Whole)
    {
        public Scope() : this([], []) { }

        public void Add(Scope other)
        {
            Text.AddRange(other.Text);
            Whole.AddRange(other.Whole);
        }
    }

    private int _alias;

    private T Pick<T>(IReadOnlyList<T> of) => of[random.Next(of.Count)];

    private bool Chance(int percent) => random.Next(100) < percent;

    private string Alias() => "t" + _alias++;

    public string Statement()
    {
        if (Chance(14))
        {
            var kind = Pick(new[] { "UNION ALL", "UNION", "INTERSECT", "EXCEPT" });
            return $"{Single(1, 2)} {kind} {Single(1, 2)}";
        }

        return Block(out _, tables: random.Next(2, 5), outer: null, mixed: true, depth: 0);
    }

    /// <summary>One text column of a small query, for a set operation or IN.</summary>
    private string Single(int least, int most, Scope? outer = null, int depth = 1)
    {
        var from = From(random.Next(least, most + 1), mixed: false, depth, out var scope);
        return $"SELECT {Pick(scope.Text)} {from}{Where(scope, outer, depth)}";
    }

    private string Block(out int width, int tables, Scope? outer, bool mixed, int depth)
    {
        var from = From(tables, mixed, depth, out var scope);
        var where = Where(scope, outer, depth);
        var columns = Enumerable.Range(0, random.Next(1, 4)).Select(_ => Column(scope)).Distinct().ToList();
        width = columns.Count;
        var sql = new StringBuilder("SELECT ");
        if (Chance(28))
        {
            var keys = columns.Take(random.Next(0, 2)).ToList();
            var values = new List<string>(keys);
            values.AddRange(Enumerable.Range(0, random.Next(1, 3)).Select(_ => Aggregate(scope)));
            sql.Append(string.Join(", ", values)).Append(' ').Append(from).Append(where);
            if (keys.Count > 0)
            {
                sql.Append(" GROUP BY ").Append(string.Join(", ", keys));
            }

            if (Chance(25))
            {
                sql.Append(" HAVING COUNT(*) > ").Append(random.Next(0, 3));
            }

            width = values.Count;
            return sql.ToString();
        }

        if (Chance(20))
        {
            sql.Append("DISTINCT ");
        }

        sql.Append(string.Join(", ", columns)).Append(' ').Append(from).Append(where);
        if (Chance(18))
        {
            sql.Append(" ORDER BY ").Append(string.Join(", ", Enumerable.Range(1, columns.Count).Select(i => i + (Chance(30) ? " DESC" : "")))).Append(" LIMIT ").Append(random.Next(1, 6));
        }

        return sql.ToString();
    }

    private string Column(Scope scope) => random.Next(10) switch
    {
        0 => $"UPPER({Pick(scope.Text)})",
        1 => $"COALESCE({Pick(scope.Text)}, 'none')",
        2 when scope.Whole.Count > 0 => $"{Pick(scope.Whole)} + 1",
        3 or 4 or 5 when scope.Whole.Count > 0 => Pick(scope.Whole),
        _ => Pick(scope.Text),
    };

    private string Aggregate(Scope scope) => random.Next(5) switch
    {
        0 => $"MIN({Pick(scope.Text)})",
        1 => $"COUNT(DISTINCT {Pick(scope.Text)})",
        2 when scope.Whole.Count > 0 => $"SUM({Pick(scope.Whole)})",
        3 when scope.Whole.Count > 0 => $"MAX({Pick(scope.Whole)})",
        _ => "COUNT(*)",
    };

    private string From(int count, bool mixed, int depth, out Scope scope)
    {
        scope = new Scope();
        var first = Pick(Tables);
        var sql = new StringBuilder("FROM ").Append(Item(first, depth, out var own));
        scope.Add(own);
        for (var i = 1; i < count; i++)
        {
            var next = i == 1 && mixed ? Pick(Tables.Where(t => t.Catalog != first.Catalog).ToArray()) : Pick(Tables);
            var item = Item(next, depth, out own);
            var kind = random.Next(100) switch { < 55 => "JOIN", < 78 => "LEFT JOIN", < 89 => "RIGHT JOIN", _ => "FULL JOIN" };
            var on = scope.Whole.Count > 0 && own.Whole.Count > 0 && Chance(35)
                ? $"{Pick(own.Whole)} = {Pick(scope.Whole)}"
                : $"{Pick(own.Text)} = {Pick(scope.Text)}";
            scope.Add(own);
            if (Chance(25))
            {
                on += (Chance(80) ? " AND " : " OR ") + Simple(kind == "JOIN" ? scope : own);
            }

            sql.Append(' ').Append(kind).Append(' ').Append(item).Append(" ON ").Append(on);
        }

        return sql.ToString();
    }

    private string Item(Table table, int depth, out Scope scope)
    {
        var alias = Alias();
        if (Chance(80) || depth > 1)
        {
            scope = new Scope([.. table.Text.Select(c => $"{alias}.{c}")], [.. table.Whole.Select(c => $"{alias}.{c}")]);
            return $"{table.Name} {alias}";
        }

        // A table expression: some of the columns, filtered, distinct, grouped, limited or a union.
        var inner = Alias();
        var from = new Scope([.. table.Text.Select(c => $"{inner}.{c}")], [.. table.Whole.Select(c => $"{inner}.{c}")]);
        var text = Pick(from.Text);
        scope = new Scope([$"{alias}.k"], [$"{alias}.n"]);
        switch (random.Next(5))
        {
            case 0:
                return $"(SELECT {text} AS k, COUNT(*) AS n FROM {table.Name} {inner}{Where(from, null, 2)} GROUP BY {text}) {alias}";
            case 1:
                return $"(SELECT DISTINCT {text} AS k, 1 AS n FROM {table.Name} {inner}{Where(from, null, 2)}) {alias}";
            case 2:
                return $"(SELECT {text} AS k, MAX({text}) OVER (PARTITION BY {text}) AS m, 2 AS n FROM {table.Name} {inner}) {alias}";
            case 3:
                var other = Pick(Tables);
                return $"(SELECT {text} AS k, 1 AS n FROM {table.Name} {inner} UNION ALL SELECT {Pick(other.Text)}, 2 FROM {other.Name}) {alias}";
            default:
                return $"(SELECT {text} AS k, 3 AS n FROM {table.Name} {inner}{Where(from, null, 2)} ORDER BY 1 LIMIT {random.Next(1, 5)}) {alias}";
        }
    }

    private string Where(Scope scope, Scope? outer, int depth)
    {
        var parts = new List<string>();
        while (parts.Count < 3 && Chance(depth == 0 ? 60 : 35))
        {
            parts.Add(Condition(scope, depth));
        }

        if (outer is not null)
        {
            parts.Add($"{Pick(scope.Text)} = {Pick(outer.Text)}");
            if (outer.Whole.Count > 0 && scope.Whole.Count > 0 && Chance(25))
            {
                parts.Add($"{Pick(scope.Whole)} < {Pick(outer.Whole)}");
            }
        }

        return parts.Count == 0 ? "" : " WHERE " + string.Join(" AND ", parts);
    }

    private string Condition(Scope scope, int depth)
    {
        if (depth > 1 || Chance(55))
        {
            return Simple(scope);
        }

        var not = Chance(30) ? "NOT " : "";
        var sub = random.Next(5) switch
        {
            0 => $"{Pick(scope.Text)} {not}IN ({Single(1, 2, null, depth + 1)})",
            1 => $"{not}EXISTS ({Single(1, 2, scope, depth + 1)})",
            2 => $"{Pick(scope.Text)} IN ({Single(1, 1, scope, depth + 1)})",
            3 => $"{Pick(scope.Text)} {(Chance(50) ? "=" : ">")} (SELECT MIN({Inner(out var from, out var own)}) {from}{Where(own, Chance(60) ? scope : null, depth + 1)})",
            _ => $"(CASE WHEN EXISTS ({Single(1, 1, Chance(50) ? scope : null, depth + 1)}) THEN 1 ELSE 0 END) = {random.Next(2)}",
        };
        return Chance(15) ? $"({sub} OR {Simple(scope)})" : sub;
    }

    private string Inner(out string from, out Scope own)
    {
        from = From(1, false, 2, out own);
        return Pick(own.Text);
    }

    private string Simple(Scope scope)
    {
        var text = Pick(scope.Text);
        return random.Next(12) switch
        {
            0 or 1 => $"{text} = {Pick(Texts)}",
            2 => $"{text} <> {Pick(Texts)}",
            3 => $"{text} IN ({Pick(Texts)}, {Pick(Texts)})",
            4 => $"{text} LIKE 'a%'",
            5 => $"{text} IS {(Chance(50) ? "NOT " : "")}NULL",
            6 => $"({text} = {Pick(Texts)} OR {Pick(scope.Text)} = {Pick(Texts)})",
            7 => $"NOT ({text} = {Pick(Texts)} AND {Pick(scope.Text)} <> {Pick(Texts)})",
            8 => $"{text} = {Pick(scope.Text)}",
            9 when scope.Whole.Count > 0 => $"{Pick(scope.Whole)} {Pick(new[] { "<", ">", "<=", "=" })} {Pick(scope.Whole)}",
            10 when scope.Whole.Count > 0 => $"{Pick(scope.Whole)} BETWEEN {random.Next(3)} AND {random.Next(2, 9)}",
            _ when scope.Whole.Count > 0 => $"{Pick(scope.Whole)} {Pick(new[] { "<", ">", "=" })} {random.Next(1, 6)}",
            _ => $"UPPER({text}) = 'ACME'",
        };
    }
}
