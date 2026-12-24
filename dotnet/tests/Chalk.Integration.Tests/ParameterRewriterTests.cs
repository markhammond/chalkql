using Chalk.Client;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// The D27 / D29 rewrite, tested as the pure function it is — no planner, no sidecar. Calcite knows
/// only positional <c>?</c> (V13), so everything a host may write about parameters is decided here.
/// </summary>
public sealed class ParameterRewriterTests
{
    private static string Render(string sql)
    {
        var rewriter = ParameterRewriter.Parse(sql);
        return rewriter.Render(rewriter.PrepareShape()).Sql;
    }

    // ---- SQL Server's dialect ----

    /// <summary>
    /// A name between brackets is skipped whole in SQL Server's dialect, so nothing in it is a parameter,
    /// a comment or the start of a literal; and the literal after it is found where it is.
    /// </summary>
    [Theory]
    [InlineData("SELECT [it's], 'a @b' FROM [t] WHERE [x] = @p", "SELECT [it's], 'a @b' FROM [t] WHERE [x] = ?")]
    [InlineData("SELECT [a@b] FROM [t] WHERE [x] = @p", "SELECT [a@b] FROM [t] WHERE [x] = ?")]
    [InlineData("SELECT [a]]@b] FROM [t] WHERE [x] = @p", "SELECT [a]]@b] FROM [t] WHERE [x] = ?")]
    [InlineData("SELECT [-- c], [/* d] FROM [t] WHERE [x] = @p", "SELECT [-- c], [/* d] FROM [t] WHERE [x] = ?")]
    [InlineData("SELECT '[' FROM [t] WHERE [x] = @p", "SELECT '[' FROM [t] WHERE [x] = ?")]
    public void A_bracketed_name_holds_no_parameter_in_sql_servers_dialect(string sql, string expected)
    {
        var rewriter = ParameterRewriter.Parse(sql, StatementDialect.SqlServer);

        Assert.Equal(["p"], rewriter.Parameters.Select(p => p.Name));
        Assert.Equal(expected, rewriter.Render(rewriter.PrepareShape()).Sql);
    }

    /// <summary>In ChalkQL's own SQL a bracket is not a quote, and a parameter between two is still one.</summary>
    [Fact]
    public void A_bracket_is_not_a_quote_in_chalkqls_dialect() =>
        Assert.Equal("SELECT ARRAY[?]", Render("SELECT ARRAY[@p]"));

    // ---- styles ----

    [Fact]
    public void Positional_parameters_pass_through_and_each_one_is_its_own()
    {
        var rewriter = ParameterRewriter.Parse("SELECT * FROM bars WHERE symbol = ? AND ts >= ?");

        Assert.Equal(ParameterStyle.Positional, rewriter.Style);
        Assert.Equal(2, rewriter.Parameters.Count);
        Assert.Equal("SELECT * FROM bars WHERE symbol = ? AND ts >= ?", Render(rewriter));
    }

    [Fact]
    public void Named_parameters_become_question_marks_in_order()
    {
        var rewriter = ParameterRewriter.Parse(
            "SELECT * FROM bars WHERE symbol = @symbol AND ts >= @from AND ts < @to");

        Assert.Equal(ParameterStyle.Named, rewriter.Style);
        Assert.Equal(["symbol", "from", "to"], rewriter.Parameters.Select(p => p.Name));
        Assert.Equal(
            "SELECT * FROM bars WHERE symbol = ? AND ts >= ? AND ts < ?",
            Render(rewriter));
    }

    [Fact]
    public void A_recurring_named_parameter_is_one_logical_parameter_bound_once()
    {
        var rewriter = ParameterRewriter.Parse(
            "SELECT * FROM bars WHERE ts >= @since AND (trade_count IS NULL OR ts < @since)");

        Assert.Single(rewriter.Parameters);
        Assert.Equal(2, rewriter.Parameters[0].Occurrences.Count);
        Assert.Equal(2, rewriter.OccurrenceCount);
    }

    [Fact]
    public void A_recurring_ordinal_is_one_logical_parameter_bound_once()
    {
        var rewriter = ParameterRewriter.Parse(
            "SELECT * FROM bars WHERE ts >= $1 AND symbol = $2 AND ts < $1");

        Assert.Equal(ParameterStyle.Ordinal, rewriter.Style);
        Assert.Equal(2, rewriter.Parameters.Count);
        Assert.Equal([1, 2], rewriter.Parameters.Select(p => p.Ordinal));
        Assert.Equal(
            "SELECT * FROM bars WHERE ts >= ? AND symbol = ? AND ts < ?",
            Render(rewriter));
    }

    [Fact]
    public void Named_parameters_are_case_insensitive()
    {
        var rewriter = ParameterRewriter.Parse("SELECT * FROM bars WHERE a = @Since AND b = @since");

        Assert.Single(rewriter.Parameters);
    }

    [Fact]
    public void A_statement_with_no_parameters_has_style_none()
    {
        var rewriter = ParameterRewriter.Parse("SELECT * FROM bars");

        Assert.Equal(ParameterStyle.None, rewriter.Style);
        Assert.Empty(rewriter.Parameters);
    }

    // ---- negatives ----

    [Fact]
    public void Mixing_styles_names_both_offenders()
    {
        var error = Assert.Throws<ArgumentException>(
            () => ParameterRewriter.Parse("SELECT * FROM bars WHERE a = ? AND b = @name"));

        Assert.Contains("mixes parameter styles", error.Message, StringComparison.Ordinal);
        Assert.Contains("?", error.Message, StringComparison.Ordinal);
        Assert.Contains("@name", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_ordinal_gap_is_rejected()
    {
        var error = Assert.Throws<ArgumentException>(
            () => ParameterRewriter.Parse("SELECT * FROM bars WHERE a = $1 AND b = $3"));

        Assert.Contains("$3", error.Message, StringComparison.Ordinal);
        Assert.Contains("$2", error.Message, StringComparison.Ordinal);
    }

    // ---- what is not a parameter ----

    [Fact]
    public void A_name_inside_a_string_literal_is_left_alone()
    {
        var rewriter = ParameterRewriter.Parse("SELECT '@notaparam' AS s FROM bars WHERE a = @real");

        Assert.Equal(["real"], rewriter.Parameters.Select(p => p.Name));
        Assert.Equal("SELECT '@notaparam' AS s FROM bars WHERE a = ?", Render(rewriter));
    }

    [Fact]
    public void A_doubled_quote_inside_a_string_literal_does_not_end_it()
    {
        var rewriter = ParameterRewriter.Parse("SELECT 'it''s @notaparam' FROM bars WHERE a = @real");

        Assert.Single(rewriter.Parameters);
        Assert.Equal("real", rewriter.Parameters[0].Name);
    }

    [Fact]
    public void A_quoted_identifier_is_left_alone()
    {
        var rewriter = ParameterRewriter.Parse("SELECT \"@col\" FROM bars WHERE a = @real");

        Assert.Single(rewriter.Parameters);
        Assert.Equal("SELECT \"@col\" FROM bars WHERE a = ?", Render(rewriter));
    }

    [Fact]
    public void A_line_comment_containing_a_question_mark_is_ignored()
    {
        var rewriter = ParameterRewriter.Parse("SELECT a -- what about ? and @name\nFROM bars WHERE b = ?");

        Assert.Single(rewriter.Parameters);
        Assert.Equal(ParameterStyle.Positional, rewriter.Style);
    }

    [Fact]
    public void A_block_comment_is_ignored()
    {
        var rewriter = ParameterRewriter.Parse("SELECT a /* ? @name $1 */ FROM bars WHERE b = @only");

        Assert.Single(rewriter.Parameters);
        Assert.Equal("only", rewriter.Parameters[0].Name);
    }

    [Fact]
    public void A_dollar_not_followed_by_digits_is_not_a_parameter()
    {
        var rewriter = ParameterRewriter.Parse("SELECT 'a$b' FROM bars WHERE c = @x");

        Assert.Single(rewriter.Parameters);
        Assert.Equal("x", rewriter.Parameters[0].Name);
    }

    // ---- list parameters (D29) ----

    [Fact]
    public void A_parameter_in_an_in_position_accepts_a_list()
    {
        var rewriter = ParameterRewriter.Parse(
            "SELECT * FROM bars WHERE symbol IN @symbols AND ts < @before");

        Assert.True(rewriter.Parameters[0].AcceptsList);
        Assert.False(rewriter.Parameters[1].AcceptsList);
    }

    [Fact]
    public void A_parameter_that_appears_outside_an_in_position_does_not_accept_a_list()
    {
        var rewriter = ParameterRewriter.Parse(
            "SELECT * FROM bars WHERE symbol IN @s OR base = @s");

        Assert.False(rewriter.Parameters[0].AcceptsList);
    }

    /// <summary>
    /// Asking whether there is a list is not using it as one value (F452). The answer is part of the
    /// shape, so the test is written as a constant and takes no placeholder.
    /// </summary>
    [Theory]
    [InlineData(2, "1", "(?, ?)")]
    [InlineData(0, "1", "(?) IS FALSE")]
    [InlineData(PlaceholderSlot.NoList, "CAST(NULL AS INTEGER)", "(?)")]
    public void A_list_may_be_tested_for_null(int shape, string tested, string listed)
    {
        var rewriter = ParameterRewriter.Parse(
            "SELECT * FROM bars WHERE @s IS NULL OR symbol IN @s OR @s /* x */ Is\n not NULL");

        Assert.True(rewriter.Parameters[0].AcceptsList);
        Assert.True(rewriter.Parameters[0].OptionalList);
        Assert.Equal(
            $"SELECT * FROM bars WHERE {tested} IS NULL OR symbol IN {listed} OR {tested} /* x */ Is\n not NULL",
            rewriter.Render([shape]).Sql);
    }

    [Theory]
    [InlineData("SELECT * FROM bars WHERE @s IS NULL OR symbol = @s")]
    [InlineData("SELECT * FROM bars WHERE @s IS NULL")]
    [InlineData("SELECT * FROM bars WHERE @s IS NOT DISTINCT FROM symbol OR symbol IN @s")]
    [InlineData("SELECT * FROM bars WHERE @s IS NULLABLE OR symbol IN @s")]
    public void A_parameter_tested_for_null_and_not_a_list_is_as_it_was(string sql)
    {
        var rewriter = ParameterRewriter.Parse(sql);

        Assert.False(rewriter.Parameters[0].AcceptsList);
        Assert.Equal(sql.Replace("@s", "?", StringComparison.Ordinal), rewriter.Render([PlaceholderSlot.Scalar]).Sql);
    }

    /// <summary>
    /// One value that is tested and used has a shape for NULL and one for a value, in which the test is
    /// answered (F492), wherever it is the whole of a condition. In <c>a || @s IS NULL</c> it is not, and
    /// an <c>AND</c> that ends a range starts none.
    /// </summary>
    [Theory]
    [InlineData("@s IS NULL OR symbol = @s", "# IS NULL OR symbol = ?")]
    [InlineData("$1 is /* so */ not null AND symbol = $1", "# is /* so */ not null AND symbol = ?")]
    [InlineData("symbol = @s OR (NOT @s IS NULL)", "symbol = ? OR (NOT # IS NULL)")]
    [InlineData("base || @s IS NULL OR @s IS NULL OR symbol = @s", "base || ? IS NULL OR # IS NULL OR symbol = ?")]
    [InlineData("n BETWEEN 1 AND @s IS NULL OR @s IS NULL OR n = @s", "n BETWEEN 1 AND ? IS NULL OR # IS NULL OR n = ?")]
    [InlineData("n BETWEEN 1 AND @s AND @s IS NULL", "n BETWEEN 1 AND ? AND # IS NULL")]
    [InlineData(
        "n BETWEEN (SELECT 1 WHERE a AND b) AND @s IS NULL OR @s IS NULL",
        "n BETWEEN (SELECT 1 WHERE a AND b) AND ? IS NULL OR # IS NULL", false)]
    [InlineData(
        "n BETWEEN CASE WHEN a AND @s IS NULL THEN 1 ELSE @s END AND @s IS NULL",
        "n BETWEEN CASE WHEN a AND # IS NULL THEN 1 ELSE ? END AND ? IS NULL")]
    [InlineData("n BETWEEN (a BETWEEN 1 AND 2) AND 3 AND @s IS NULL OR n = @s", "n BETWEEN (a BETWEEN 1 AND 2) AND 3 AND # IS NULL OR n = ?")]
    public void One_value_may_be_tested_for_null(string where, string expected, bool optional = true)
    {
        var rewriter = ParameterRewriter.Parse("SELECT * FROM bars WHERE " + where);

        Assert.False(rewriter.Parameters[0].AcceptsList);
        Assert.Equal(optional, rewriter.Parameters[0].OptionalValue);
        foreach (var (shape, tested) in new[]
        {
            (PlaceholderSlot.Scalar, "?"), (PlaceholderSlot.SomeValue, "1"), (PlaceholderSlot.NoValue, "CAST(NULL AS INTEGER)"),
        })
        {
            Assert.Equal(
                "SELECT * FROM bars WHERE " + expected.Replace("#", tested, StringComparison.Ordinal), rewriter.Render([shape]).Sql);
        }
    }

    /// <summary>A parameter only tested, or one of the <c>?</c> style, whose every use is another, has one shape.</summary>
    [Theory]
    [InlineData("SELECT * FROM bars WHERE @s IS NULL")]
    [InlineData("SELECT * FROM bars WHERE ? IS NULL OR symbol = ?")]
    [InlineData("SELECT * FROM bars WHERE symbol = @s")]
    [InlineData("SELECT * FROM bars WHERE @s IS NULL OR symbol IN @s")]
    public void Any_other_value_is_not_optional(string sql) =>
        Assert.All(ParameterRewriter.Parse(sql).Parameters, p => Assert.False(p.OptionalValue));

    [Theory]
    [InlineData(1, "SELECT * FROM bars WHERE symbol IN (?)")]
    [InlineData(2, "SELECT * FROM bars WHERE symbol IN (?, ?)")]
    [InlineData(3, "SELECT * FROM bars WHERE symbol IN (?, ?, ?)")]
    public void A_list_expands_to_that_many_placeholders(int length, string expected)
    {
        var rewriter = ParameterRewriter.Parse("SELECT * FROM bars WHERE symbol IN @symbols");

        var rendered = rewriter.Render([length]);

        Assert.Equal(expected, rendered.Sql);
        Assert.Equal(length, rendered.Slots.Count);
    }

    /// <summary>
    /// <c>x IN (NULL)</c> is NULL for every x, so <c>IS FALSE</c> yields FALSE — the SQL result of an
    /// empty <c>IN</c> list — without ever touching the left operand.
    /// </summary>
    [Fact]
    public void An_empty_in_list_becomes_a_test_that_is_always_false()
    {
        var rewriter = ParameterRewriter.Parse("SELECT COUNT(*) FROM bars WHERE symbol IN @symbols");

        var rendered = rewriter.Render([0]);

        Assert.Equal("SELECT COUNT(*) FROM bars WHERE symbol IN (?) IS FALSE", rendered.Sql);
        Assert.Single(rendered.Slots);
    }

    /// <summary>And <c>NOT IN</c> of an empty list is TRUE, by the same three-valued reasoning.</summary>
    [Fact]
    public void An_empty_not_in_list_becomes_a_test_that_is_always_true()
    {
        var rewriter = ParameterRewriter.Parse("SELECT COUNT(*) FROM bars WHERE symbol NOT IN @symbols");

        var rendered = rewriter.Render([0]);

        Assert.Equal("SELECT COUNT(*) FROM bars WHERE symbol NOT IN (?) IS NOT FALSE", rendered.Sql);
    }

    [Fact]
    public void A_list_works_in_every_style()
    {
        Assert.Equal(
            "SELECT * FROM bars WHERE symbol IN (?, ?)",
            ParameterRewriter.Parse("SELECT * FROM bars WHERE symbol IN ?").Render([2]).Sql);
        Assert.Equal(
            "SELECT * FROM bars WHERE symbol IN (?, ?)",
            ParameterRewriter.Parse("SELECT * FROM bars WHERE symbol IN $1").Render([2]).Sql);
        Assert.Equal(
            "SELECT * FROM bars WHERE symbol IN (?, ?)",
            ParameterRewriter.Parse("SELECT * FROM bars WHERE symbol IN @s").Render([2]).Sql);
    }

    // ---- binder classification ----

    [Theory]
    [InlineData("BTCUSDT", false)]
    [InlineData(42, false)]
    [InlineData(null, false)]
    public void A_scalar_is_not_a_list(object? value, bool expected) =>
        Assert.Equal(expected, ParameterBinder.IsList(value));

    [Fact]
    public void A_string_bound_to_an_in_parameter_is_a_scalar_not_seven_characters()
    {
        Assert.False(ParameterBinder.IsList("BTCUSDT"));
        Assert.False(ParameterBinder.IsList(new byte[] { 1, 2, 3 }));
        Assert.True(ParameterBinder.IsList(new[] { "BTCUSDT", "ETHUSDT" }));
        Assert.True(ParameterBinder.IsList(new List<int> { 1, 2 }));
    }

    [Fact]
    public void Binding_a_list_to_a_non_in_parameter_names_the_parameter()
    {
        var rewriter = ParameterRewriter.Parse("SELECT * FROM bars WHERE symbol = @symbols");

        var error = Assert.Throws<ParameterBindingException>(
            () => ParameterBinder.ShapeOf(rewriter.Parameters, [new[] { "a", "b" }]));
        Assert.Equal(ChalkErrorCodes.ParameterBinding, error.Code);

        Assert.Contains("@symbols", error.Message, StringComparison.Ordinal);
        Assert.Contains("not in an IN position", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_name_at_bind_time_names_it()
    {
        var rewriter = ParameterRewriter.Parse("SELECT * FROM bars WHERE symbol = @symbol");

        var error = Assert.Throws<ArgumentException>(
            () => ParameterBinder.ResolveNamed(
                rewriter.Parameters,
                new Dictionary<string, object?> { ["nope"] = 1 }));

        Assert.Contains("@symbol", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_extra_bound_value_is_reported_rather_than_ignored()
    {
        var rewriter = ParameterRewriter.Parse("SELECT * FROM bars WHERE symbol = @symbol");

        var error = Assert.Throws<ArgumentException>(
            () => ParameterBinder.ResolveNamed(
                rewriter.Parameters,
                new Dictionary<string, object?> { ["symbol"] = "BTC", ["extra"] = 1 }));

        Assert.Contains("@extra", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_anonymous_object_binds_by_property_name()
    {
        var rewriter = ParameterRewriter.Parse(
            "SELECT * FROM bars WHERE symbol = @symbol AND ts >= @since");

        var values = ParameterBinder.ResolveNamed(
            rewriter.Parameters,
            new { symbol = "BTCUSDT", since = new DateTime(2026, 1, 3) });

        Assert.Equal("BTCUSDT", values[0]);
        Assert.Equal(new DateTime(2026, 1, 3), values[1]);
    }

    [Fact]
    public void A_wrong_positional_count_is_reported_before_execution()
    {
        var rewriter = ParameterRewriter.Parse("SELECT * FROM bars WHERE a = ? AND b = ?");

        var error = Assert.Throws<ArgumentException>(
            () => ParameterBinder.ResolvePositional(rewriter.Parameters, ["only one"], ParameterStyle.Positional));

        Assert.Contains("2 '?' placeholders", error.Message, StringComparison.Ordinal);
    }

    // ---- the corpus is the source of truth for the five rewritten queries ----

    [Theory]
    [InlineData("31_params_named")]
    [InlineData("32_params_ordinal_reuse")]
    [InlineData("33_params_list_in")]
    [InlineData("34_params_list_empty_in")]
    [InlineData("35_params_list_empty_not_in")]
    public void The_rewriter_reproduces_the_checked_in_planner_sql(string name)
    {
        var query = CorpusQueries.Load().Single(q => q.Name == name);

        Assert.True(query.IsRewritten, $"{name} should have a twin in corpus/queries/m1-rewritten");
        Assert.Equal(Normalise(query.PlannerSql), Normalise(Render(query.Sql)));
    }

    private static string Render(ParameterRewriter rewriter) =>
        rewriter.Render(rewriter.PrepareShape()).Sql;

    private static string Normalise(string sql) =>
        string.Join(' ', sql.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // ---- which ? repeats which (F365) ----

    [Fact]
    public void A_name_written_twice_says_its_second_place_repeats_its_first()
    {
        var rewriter = ParameterRewriter.Parse(
            "SELECT * FROM bars WHERE ts > @ts OR (ts = @ts AND symbol > @symbol)");
        var rendered = rewriter.Render(rewriter.PrepareShape());

        Assert.Equal([0, 0, 2], ParameterBinder.SameAs(rendered.Slots)!);
        Assert.Equal([0, 0, 2], ParameterBinder.ForPlaceholders(new PrepareOptions(), rewriter.Parameters, rendered.Slots).ParameterSameAs);
    }

    [Fact]
    public void An_ordinal_written_twice_repeats_too()
    {
        var rewriter = ParameterRewriter.Parse("SELECT * FROM bars WHERE ts > $2 OR (ts = $2 AND symbol > $1)");

        Assert.Equal([0, 0, 2], ParameterBinder.SameAs(rewriter.Render(rewriter.PrepareShape()).Slots)!);
    }

    [Fact]
    public void Parameters_each_written_once_repeat_nothing()
    {
        Assert.Null(SameAs("SELECT * FROM bars WHERE ts > ? OR (ts = ? AND symbol > ?)"));
        Assert.Null(SameAs("SELECT * FROM bars WHERE ts > @ts AND symbol > @symbol"));

        var once = ParameterRewriter.Parse("SELECT * FROM bars WHERE ts > @ts");
        var options = ParameterBinder.ForPlaceholders(
            new PrepareOptions(), once.Parameters, once.Render(once.PrepareShape()).Slots);
        Assert.Null(options.ParameterSameAs);
    }

    private static int[]? SameAs(string sql)
    {
        var rewriter = ParameterRewriter.Parse(sql);
        return ParameterBinder.SameAs(rewriter.Render(rewriter.PrepareShape()).Slots);
    }
}
