using Chalk.Client;
using Chalk.Sources;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// D284 — what a host says it expects a parameter to be worth, and what becomes of it.
/// </summary>
/// <remarks>
/// The resolution half is a pure function over the statement's own parameters and needs no planner.
/// The rest is end to end, because the claim being made is about a plan and about the rows that
/// come back from it.
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed class ParameterHintTests(SharedSidecar sidecar)
{
    private static readonly CorpusFixture Fixture = CorpusFixture.Create(barMinutes: 1_440);

    private const string ByOrdinal = "SELECT symbol, ts FROM bars WHERE symbol = ? AND ts >= ?";
    private const string ByName = "SELECT symbol, ts FROM bars WHERE symbol = @symbol AND ts >= @from";

    // ---- resolution ----

    [Fact]
    public void A_list_hints_by_ordinal_and_is_sparse()
    {
        var hints = Resolve(ByOrdinal, new object?[] { "BTCUSDT", null });

        Assert.Equal([0], hints.Select(h => h.Ordinal));
        Assert.Equal("BTCUSDT", hints[0].Value!.Literal.StringValue);
    }

    [Fact]
    public void A_dictionary_hints_by_name()
    {
        var hints = Resolve(
            ByName, new Dictionary<string, object?> { ["symbol"] = "BTCUSDT" });

        Assert.Equal([0], hints.Select(h => h.Ordinal));
        Assert.Equal("BTCUSDT", hints[0].Value!.Literal.StringValue);
    }

    [Fact]
    public void A_poco_hints_by_property_name()
    {
        var hints = Resolve(ByName, new { from = new DateTime(2026, 1, 2) });

        Assert.Equal([1], hints.Select(h => h.Ordinal));
    }

    /// <summary>
    /// A named parameter that occurs twice is one hint and two placeholders, and the planner numbers
    /// parameters by the placeholders it sees.
    /// </summary>
    [Fact]
    public void A_named_hint_is_expanded_to_every_occurrence()
    {
        var hints = Resolve(
            "SELECT symbol FROM bars WHERE ts >= @t AND ts < @t",
            new Dictionary<string, object?> { ["t"] = new DateTime(2026, 1, 2) });

        Assert.Equal([0, 1], hints.Select(h => h.Ordinal));
    }

    /// <summary>
    /// The one place the hint container and the execution binder read a value differently: a
    /// planning API needs three states where a binding API needs two.
    /// </summary>
    [Fact]
    public void Null_hints_nothing_and_DBNull_hints_sql_null()
    {
        Assert.Empty(Resolve(ByOrdinal, new object?[] { null, null }));

        var hints = Resolve(ByOrdinal, new object?[] { DBNull.Value, null });

        Assert.Equal([0], hints.Select(h => h.Ordinal));
        Assert.Null(hints[0].Value);
    }

    [Fact]
    public void Hinting_nothing_at_all_sends_nothing()
    {
        Assert.Empty(Resolve(ByOrdinal, null));
    }

    /// <summary>A misspelt hint must not quietly become no hint.</summary>
    [Fact]
    public void An_unknown_hint_name_is_refused_by_name()
    {
        var failure = Assert.Throws<ArgumentException>(
            () => Resolve(ByName, new { symbl = "BTCUSDT" }));

        Assert.Contains("@symbl", failure.Message, StringComparison.Ordinal);
        Assert.Contains("the statement has no such parameter", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void More_hints_than_parameters_is_refused()
    {
        var failure = Assert.Throws<ArgumentException>(
            () => Resolve(ByOrdinal, new object?[] { "BTCUSDT", null, 3 }));

        Assert.Contains("3 parameter value hints were given", failure.Message, StringComparison.Ordinal);
    }

    private const string InSymbols = "SELECT symbol FROM bars WHERE symbol IN @symbols";

    /// <summary>
    /// A typical list is hinted element by element, at no fewer than three: a plan for one or two says
    /// more than holds for every length.
    /// </summary>
    [Fact]
    public void A_list_hints_each_of_its_elements()
    {
        var hints = Resolve(InSymbols, new { symbols = new[] { "BTCUSDT", "ETHUSDT" } });

        Assert.Equal([0, 1, 2], hints.Select(h => h.Ordinal));
        Assert.Equal(["BTCUSDT", "ETHUSDT", "BTCUSDT"], hints.Select(h => h.Value!.Literal.StringValue));
    }

    /// <summary>The planner is told a hundred of a long list's values, and its length by the statement.</summary>
    [Fact]
    public void A_long_list_hints_its_first_hundred_elements()
    {
        var hints = Resolve(InSymbols, new { symbols = Enumerable.Range(0, 5_000).Select(i => $"S{i}") });

        Assert.Equal(100, hints.Count);
        Assert.Equal("S99", hints[^1].Value!.Literal.StringValue);
    }

    [Fact]
    public void An_empty_list_is_refused_by_name()
    {
        var failure = Assert.Throws<ParameterBindingException>(
            () => Resolve(InSymbols, new { symbols = Array.Empty<string>() }));

        Assert.StartsWith(
            "an empty list was given as the value hint for parameter @symbols. Hint a typical list, or "
            + "leave the parameter out to hint nothing about it.",
            failure.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void A_list_for_a_parameter_that_takes_none_is_refused_by_name()
    {
        var failure = Assert.Throws<ParameterBindingException>(
            () => Resolve("SELECT symbol FROM bars WHERE symbol = @symbol", new { symbol = new[] { "BTCUSDT" } }));

        Assert.Contains("@symbol", failure.Message, StringComparison.Ordinal);
        Assert.Contains("a list was given as the value hint", failure.Message, StringComparison.Ordinal);
    }

    // ---- end to end ----

    [Fact]
    public async Task A_hinted_prepare_lists_its_hinted_ordinals_and_keeps_nothing_else()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);

        await using var engine = await CreateEngineAsync();
        var prepared = await engine.PrepareAsync(
            "SELECT symbol, ts FROM bars WHERE volume >= @floor LIMIT @take",
            new { floor = 9000L, take = 1 });

        Assert.Equal([0, 1], prepared.HintedParameters);
        Assert.DoesNotContain("9000", prepared.PlanText ?? string.Empty, StringComparison.Ordinal);
    }

    /// <summary>
    /// Invariant 4: execution is planner-free. The prepared plan is the plan, whatever is bound —
    /// so values that contradict the hints run it unchanged and answer the same rows the unhinted
    /// plan answers for those values.
    /// </summary>
    [Fact]
    public async Task Values_that_contradict_the_hints_run_the_prepared_plan_and_answer_the_same_rows()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);

        await using var engine = await CreateEngineAsync();
        const string sql = "SELECT symbol, ts FROM bars WHERE volume >= @floor ORDER BY ts, symbol LIMIT @take";

        var hinted = await engine.PrepareAsync(sql, new { floor = 9000L, take = 1 });
        var unhinted = await engine.PrepareAsync(sql);

        // Values the hints are wrong about in both directions.
        var values = new { floor = 1000L, take = 12 };

        var fromHinted = await RowsAsync(engine, hinted, values);
        var fromUnhinted = await RowsAsync(engine, unhinted, values);

        Assert.NotEmpty(fromHinted);
        Assert.Equal(fromUnhinted.Count, fromHinted.Count);
        for (var i = 0; i < fromHinted.Count; i++)
        {
            Assert.Equal(fromUnhinted[i], fromHinted[i]);
        }
    }

    /// <summary>
    /// Invariant 2: hints change cost, never rows. The corpus pair is one statement recorded twice —
    /// once with hints and once without — and executed with the same bound values; the plans differ
    /// by the row goal the hints bought, and the rows do not differ at all.
    /// </summary>
    [Fact]
    public async Task The_corpus_pair_plans_differently_and_answers_the_same_rows()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);

        await using var engine = await CreateEngineAsync();
        var unhinted = CorpusQueries.LoadM2().Single(q => q.Name == "15_parameterised_bound_unhinted");
        var hinted = CorpusQueries.LoadM2().Single(q => q.Name == "16_parameterised_bound_hinted");

        Assert.Equal(unhinted.Sql, hinted.Sql);
        Assert.Empty(CorpusQueries.ResolvedHints(unhinted));
        Assert.NotEmpty(CorpusQueries.ResolvedHints(hinted));

        var withoutHints = await engine.PrepareAsync(unhinted.Sql, unhinted.PrepareOptions());
        var withHints = await engine.PrepareAsync(hinted.Sql, hinted.PrepareOptions());

        Assert.Empty(withoutHints.HintedParameters);
        Assert.Equal([0, 1], withHints.HintedParameters);

        var (plain, _) = await DifferentialRunner.RunAsync(engine, withoutHints, unhinted);
        var (goaled, _) = await DifferentialRunner.RunAsync(engine, withHints, hinted);
        try
        {
            Assert.Equal(BatchReader.ToStorageRows(plain), BatchReader.ToStorageRows(goaled));
        }
        finally
        {
            foreach (var batch in plain.Concat(goaled))
            {
                batch.Dispose();
            }
        }
    }

    /// <summary>
    /// The other half of the four-way comparison the planner suite pins: two plans goaled at
    /// different numbers, executed with the <em>same</em> bound values, answer the same rows. The
    /// goal is a number the leaf is costed for and never a bound it enforces, so a hint of one and a
    /// hint of ten are two plans and one answer.
    /// </summary>
    [Fact]
    public async Task Two_differently_goaled_plans_answer_the_same_rows()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);

        await using var engine = await CreateEngineAsync();
        const string sql = "SELECT symbol, ts FROM bars WHERE symbol >= @from ORDER BY symbol, ts LIMIT @take";

        var goaledAtOne = await engine.PrepareAsync(sql, new { from = "AAA", take = 1 });
        var goaledAtTen = await engine.PrepareAsync(sql, new { from = "AAA", take = 10 });

        Assert.Equal([0, 1], goaledAtOne.HintedParameters);
        Assert.Equal([0, 1], goaledAtTen.HintedParameters);
        Assert.NotEqual(goaledAtOne.PlanDigest, goaledAtTen.PlanDigest);

        // Neither hint is what is bound: three rows, through both plans.
        var values = new { from = "AAA", take = 3 };
        var fromOne = await RowsAsync(engine, goaledAtOne, values);
        var fromTen = await RowsAsync(engine, goaledAtTen, values);

        Assert.Equal(3, fromOne.Count);
        Assert.Equal(fromTen.Count, fromOne.Count);
        for (var i = 0; i < fromOne.Count; i++)
        {
            Assert.Equal(fromTen[i], fromOne[i]);
        }
    }

    /// <summary>Invariant 3: a hint's value is not in the plan, and not in a refusal either.</summary>
    [Fact]
    public async Task A_hints_value_reaches_no_plan_text_and_no_refusal()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);

        await using var engine = await CreateEngineAsync();
        const long distinctive = 8675309L;

        var prepared = await engine.PrepareAsync(
            "SELECT symbol, ts FROM bars WHERE volume >= @floor",
            new { floor = distinctive },
            new PrepareOptions { IncludePlanText = true });

        Assert.DoesNotContain("8675309", prepared.PlanText ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal([0], prepared.HintedParameters);

        // And the sidecar's own log, which is the other place a value could have been written down.
        Assert.DoesNotContain(
            "8675309", string.Join('\n', sidecar.Sidecar.Diagnostics()), StringComparison.Ordinal);

        var failure = await Assert.ThrowsAsync<PlanningException>(
            () => engine.PrepareAsync(
                "SELECT symbol, ts FROM bars WHERE volume >= @floor",
                new { floor = "8675309" }).AsTask());

        Assert.Contains("the value hint for parameter 0", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("8675309", failure.Message, StringComparison.Ordinal);
    }

    private enum Rank
    {
        Low = 90,
        High = 900,
    }

    /// <summary>
    /// Whatever a parameter binds from may be its hint, and says the same as the value written in the
    /// statement does (F450). A tenth of the rows are at 900 or above in every column, and are measured
    /// as a tenth: a decimal's scale is its own and not the column's.
    /// </summary>
    [Fact]
    public async Task A_hint_is_any_value_the_parameter_binds()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await QuotesAsync();
        (string Where, object[] Hints)[] cases =
        [
            ("id >= @x", [900, 900L, (short)900, (ushort)900, 900u, 900ul, Rank.High]),
            ("price >= @x", [900m, 900.00m, 900, 900L, 900.0, 900f, Rank.High]),
            ("score >= @x", [900.0, 900f, 900, 900L, 900m, 900.00m]),
            ("day >= @x", [Quote.Start.AddDays(900), Quote.Start.AddDays(900).ToDateTime(TimeOnly.MinValue)]),
            ("at_time >= @x", [Quote.Start.AddDays(900).ToDateTime(TimeOnly.MinValue), Quote.Start.AddDays(900)]),
        ];

        foreach (var (where, hints) in cases)
        {
            foreach (var hint in hints)
            {
                var query = await engine.PrepareAsync(
                    $"SELECT id FROM quotes.quotes WHERE {where}", new { x = hint }, new PrepareOptions { IncludePlanText = true });
                var measured = System.Text.RegularExpressions.Regex.Match(query.PlanText ?? string.Empty, @"hint\((0\.\d+)\)");

                Assert.True(measured.Success, $"{where} with a {hint.GetType().Name}: {query.PlanText}");
                Assert.Equal(0.1, double.Parse(measured.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), 2);
                Assert.Equal(101, (await RowsAsync(engine, query, new { x = hint })).Count);
            }
        }
    }

    /// <summary>A range over a DECIMAL column is measured from its statistics, as one over an integer is, and not guessed.</summary>
    [Theory]
    [InlineData("id >= 901")]
    [InlineData("price >= 901")]
    [InlineData("price >= 901.00")]
    [InlineData("score >= 901e0")]
    public async Task A_literal_over_a_decimal_column_is_measured(string where)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await QuotesAsync();

        var query = await engine.PrepareAsync(
            $"SELECT id FROM quotes.quotes WHERE {where}", new PrepareOptions { IncludePlanText = true });

        Assert.Contains("sel=[0.0991]", query.PlanText, StringComparison.Ordinal);
    }

    /// <summary>A hint the parameter could not be bound to is still refused at prepare, naming both types.</summary>
    [Fact]
    public async Task A_hint_the_parameter_could_not_be_bound_to_is_refused()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await QuotesAsync();
        (string Where, object Hint, string Reason)[] cases =
        [
            ("id >= @x", 900.0, "is a floating-point number and that parameter is I32"),
            ("id >= @x", 900.5m, "is a fraction and that parameter is I32"),
            ("price >= @x", "900", "is a string and that parameter is DECIMAL"),
            ("day >= @x", Quote.Start.ToDateTime(new TimeOnly(9, 0)), "is a timestamp and that parameter is DATE"),
            ("at_time >= @x", 900, "is an exact number and that parameter is TIMESTAMP"),
            ("id >= @x", new Version(9, 0), "a Version was given as the value hint for parameter @x"),
        ];

        foreach (var (where, hint, reason) in cases)
        {
            var refused = await Assert.ThrowsAnyAsync<ChalkException>(
                () => engine.PrepareAsync($"SELECT id FROM quotes.quotes WHERE {where}", new { x = hint }).AsTask());

            Assert.Contains(reason, refused.Message, StringComparison.Ordinal);
        }
    }

    // ---- support ----

    private sealed record Quote(int Id, decimal Price, double Score, DateOnly Day, DateTime AtTime)
    {
        public static readonly DateOnly Start = new(2024, 1, 1);
    }

    /// <summary>A thousand rows, each column counting up, with the statistics of every one taken.</summary>
    private async Task<ChalkEngine> QuotesAsync()
    {
        var rows = Enumerable.Range(1, 1_000)
            .Select(i => new Quote(i, i, i, Quote.Start.AddDays(i), Quote.Start.AddDays(i).ToDateTime(TimeOnly.MinValue)))
            .ToList();
        return await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "quotes",
            Planner = sidecar.CreatePlanner(),
            Sources =
            [
                new PocoSourceBuilder("quotes", "quotes").NamingPolicy(PocoNamingPolicy.SnakeCase)
                    .AddTable("quotes", rows, t => t.UniqueKey(r => r.Id)).Build(),
            ],
        });
    }

    private static IReadOnlyList<ParameterValueHint> Resolve(string sql, object? container)
    {
        var rewriter = ParameterRewriter.Parse(sql);
        var expected = ParameterBinder.Expected(rewriter.Parameters, container);
        var rendered = rewriter.Render(ParameterBinder.PrepareShape(rewriter, expected));
        return ParameterBinder.ResolveHints(rewriter.Parameters, rendered.Slots, expected);
    }

    /// <summary>Every row of an execution, as storage values, which is what the assertions compare.</summary>
    private static async Task<List<object?[]>> RowsAsync(
        ChalkEngine engine, PreparedQuery prepared, object values)
    {
        var batches = new List<Apache.Arrow.RecordBatch>();
        await using var execution = await engine.ExecuteAsync(prepared, values);
        await foreach (var batch in execution.Batches)
        {
            batches.Add(batch);
        }

        var rows = BatchReader.ToStorageRows(batches);
        foreach (var batch in batches)
        {
            batch.Dispose();
        }

        return rows;
    }

    private async Task<ChalkEngine> CreateEngineAsync() =>
        await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = CorpusFixture.ContextId,
            Functions = CorpusFunctions.Register,
            Sources = Fixture.Sources,
            Planner = sidecar.CreatePlanner(),
        });
}
