using System.Globalization;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Execution.Maintenance;
using Chalk.Incremental;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using static Chalk.Integration.Tests.CatalogViews;
using Disclosure = Chalk.Entitlements.Disclosure;
using JoinStrategy = Chalk.Catalog.JoinStrategy;

namespace Chalk.Integration.Tests;

/// <summary>
/// An as-of join kept up to date whose right rows have no lasting order: a database's table, another
/// catalog's, a join or groups, or rows the clock moves in and out. A right row is found again by its
/// values, so it can leave as well as arrive, and the join is kept only where no two right rows can tie.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class MaintainedAsOfTests(SharedSidecar sidecar)
{
    private sealed record Ask(int Id, string? Symbol, double? At);

    private sealed record Quote(int Id, string? Symbol, double? At, DateTime Seen, DateTime Due, int Px);

    private sealed record Venue(string Symbol, string Name);

    private static readonly DateTime Open = new(2026, 12, 31, 9, 0, 0);

    private static readonly string[] Rights =
    [
        "(SELECT symbol, at, px FROM quotes WHERE seen > CAST(@now AS TIMESTAMP(9)) - INTERVAL '4' SECOND)",
        "(SELECT q.symbol, q.at, q.px FROM quotes q JOIN venues v ON v.symbol = q.symbol AND v.name = 'open')",
        "(SELECT symbol, at, MAX(px) AS px FROM quotes GROUP BY symbol, at)",
        "(SELECT symbol, at, px FROM quotes WHERE due <= CAST(@now AS TIMESTAMP(9)))",
        "(SELECT symbol, at, px FROM quotes WHERE px > CAST(@floor AS INTEGER))",
    ];

    /// <summary>The one that groups the quotes, of which several may then have one symbol and time.</summary>
    private const int Grouped = 2;

    /// <summary>The one a parameter the view binds again decides the rows of.</summary>
    private const int Rebound = 4;

    public static TheoryData<int, string, string> Joins
    {
        get
        {
            var data = new TheoryData<int, string, string>();
            for (var right = 0; right < Rights.Length; right++)
            {
                foreach (var join in new[] { "", "LEFT" })
                {
                    foreach (var match in new[] { "<=", "<", ">=", ">" })
                    {
                        data.Add(right, join, match);
                    }
                }
            }

            return data;
        }
    }

    /// <summary>
    /// Sixty updates, each after changes to either side or both: quotes put in, taken out, and given
    /// another symbol, time or price, several of one symbol among them, or the whole table replaced; and
    /// the clock moved, or a parameter bound again. A symbol or a time may be NULL, and a time NaN or
    /// either zero. After each the view's rows are the statement's.
    /// </summary>
    [Theory]
    [MemberData(nameof(Joins))]
    public async Task Whatever_changes_the_rows_are_the_statements(int right, string join, string match)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var random = new Random(right + 11);
        double?[] times = [null, double.NaN, -0.0, 0.0, 1, 2, 3, 4, double.NegativeInfinity, double.PositiveInfinity];
        string?[] symbols = [null, "a", "b"];
        var asks = Enumerable.Range(1, 30).ToDictionary(id => id, NewAsk);
        var quotes = new Dictionary<int, Quote>();
        var venues = new Dictionary<string, Venue> { ["a"] = new("a", "open"), ["b"] = new("b", "shut") };
        var now = Open;
        for (var id = 1; id <= 10; id++)
        {
            if (NewQuote(id) is { } quote)
            {
                quotes[id] = quote;
            }
        }

        var desk = new PocoSourceBuilder("desk").NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable("asks", (IReadOnlyList<Ask>)[.. asks.Values], t => t.Keyed(a => a.Id))
            .AddTable("quotes", (IReadOnlyList<Quote>)[.. quotes.Values], t =>
            {
                t.Keyed(q => q.Id);
                if (right != Grouped)
                {
                    t.UniqueKey(q => q.Symbol, q => q.At);
                }
            })
            .AddTable("venues", (IReadOnlyList<Venue>)[.. venues.Values], t => t.Keyed(v => v.Symbol))
            .Build();
        await using var engine = await ChalkEngine.CreateAsync(
            new() { Sources = [desk], Planner = sidecar.CreatePlanner(), Clock = "now" }, Ct);
        await engine.RefreshAsync(r => r.AdvanceClock(new DateTimeOffset(now, TimeSpan.Zero)), Ct);
        var prepared = await engine.PrepareAsync(
            $"SELECT a.id, q.at, q.px FROM asks a {join} ASOF JOIN {Rights[right]} q MATCH_CONDITION q.at {match} a.at ON q.symbol = a.symbol", ct: Ct);
        var clock = right is 0 or 3 ? 0 : -1;
        var floor = 20;
        await using var maintained = await prepared.MaintainAsync(
            Values(), clock, [0], Ct, context: null, rebindableParameters: right == Rebound ? [0] : null);
        Assert.Null(Assert.Single(maintained.States.OfType<AsOfState>()).RightRead);

        var held = new Dictionary<string, string>();
        var moved = 0;
        for (var step = 0; step < 60; step++)
        {
            for (var refresh = step == 0 ? 0 : random.Next(1, 3); refresh > 0; refresh--)
            {
                await ChangeAsync();
            }

            floor = random.Next(3) == 0 ? random.Next(60) : floor;

            var update = await maintained.UpdateAsync(
                Values(), new DateTimeOffset(now, TimeSpan.Zero), engine.Version, whole: false, Ct);
            Assert.Equal(step == 0, update.Restarted);
            var before = Rows(update.Before);
            var after = Rows(update.Now);
            before.ForEach(row => Assert.True(held.Remove(row.Split('|')[0], out var was) && was == row, $"step {step}: {row} was not held"));
            after.ForEach(row => held.Add(row.Split('|')[0], row));
            moved += step > 0 && after.Count + before.Count > 0 ? 1 : 0;

            var rows = new List<string>();
            await using var run = await engine.ExecuteAsync(prepared, Values(), ct: Ct);
            await foreach (var batch in run.Batches)
            {
                using (batch)
                {
                    rows.AddRange(BatchReader.ToRows(batch).Select(row => Text([.. row])));
                }
            }

            Assert.Equal(rows.Order(StringComparer.Ordinal), held.Values.Order(StringComparer.Ordinal));
        }

        Assert.InRange(moved, 20, 60);

        object?[] Values() => right == Rebound ? [floor] : clock < 0 ? [] : [DateTime.SpecifyKind(now, DateTimeKind.Unspecified)];

        Ask NewAsk(int id) => new(id, symbols[random.Next(symbols.Length)], times[random.Next(times.Length)]);

        // A quote whose symbol and time no other has, the zeros being one time, but where they are grouped.
        Quote? NewQuote(int id)
        {
            var quote = new Quote(id, symbols[random.Next(symbols.Length)], times[random.Next(times.Length)], now, now.AddSeconds(random.Next(6)), random.Next(100));
            return right != Grouped && quotes.Values.Any(q => q.Id != id && q.Symbol == quote.Symbol && (q.At == quote.At || (q.At is double.NaN && quote.At is double.NaN)))
                ? null
                : quote;
        }

        async Task ChangeAsync()
        {
            List<Quote> put = [];
            List<Quote> gone = [];
            foreach (var id in Enumerable.Range(1, 16).OrderBy(_ => random.Next()).Take(random.Next(1, 7)))
            {
                if (random.Next(3) == 0)
                {
                    if (quotes.Remove(id, out var removed))
                    {
                        gone.Add(removed);
                    }
                }
                else if (NewQuote(id) is { } quote)
                {
                    quotes[id] = quote;
                    put.Add(quote);
                }
            }

            List<Ask> asked = [.. Enumerable.Range(1, 30).OrderBy(_ => random.Next()).Take(random.Next(4)).Select(NewAsk)];
            asked.ForEach(a => asks[a.Id] = a);
            var flipped = random.Next(4) == 0 ? new Venue("a", venues["a"].Name == "open" ? "shut" : "open") : null;
            now = now.AddSeconds(random.Next(3));
            var replaced = random.Next(5) == 0;
            await engine.RefreshAsync(
                r =>
                {
                    r.AdvanceClock(new DateTimeOffset(now, TimeSpan.Zero));
                    if (replaced)
                    {
                        // Every row another object, in another order.
                        r.Replace(desk, "quotes", (IReadOnlyList<Quote>)[.. quotes.Values.OrderBy(_ => random.Next()).Select(q => q with { })]);
                        gone.Clear();
                        put.Clear();
                    }

                    if (gone.Count > 0)
                    {
                        r.Delete(desk, "quotes", (IReadOnlyList<Quote>)gone);
                    }

                    if (put.Count > 0)
                    {
                        r.Upsert(desk, "quotes", (IReadOnlyList<Quote>)put);
                    }

                    if (asked.Count > 0)
                    {
                        r.Upsert(desk, "asks", (IReadOnlyList<Ask>)asked);
                    }

                    if (flipped is not null)
                    {
                        venues["a"] = flipped;
                        r.Upsert(desk, "venues", (IReadOnlyList<Venue>)[flipped]);
                    }
                },
                Ct);
        }
    }

    /// <summary>
    /// Where the clock, or a parameter the view binds again, decides which rows of an in-process table are
    /// the right side, they come and go out of their order in the table, which decides between two that
    /// tie. So without a unique key within the join's keys and time the view is refused when it is made,
    /// saying why, and with one it is kept. Before, such a view was accepted, and then failed when a row
    /// left, kept the wrong one of two that tied, or lost its matches once the table was replaced.
    /// </summary>
    [Theory]
    [InlineData("WHERE seen > CAST(@now AS TIMESTAMP(9)) - INTERVAL '4' SECOND", "q.symbol = a.symbol", "'symbol' and 'at'")]
    [InlineData("WHERE due <= CAST(@now AS TIMESTAMP(9))", "q.symbol = a.symbol", "'symbol' and 'at'")]
    [InlineData("WHERE due <= CAST(@now AS TIMESTAMP(9)) OR px > 5", "q.symbol = 'a'", "'at'")]
    [InlineData("WHERE px > CAST(@floor AS INTEGER)", "q.symbol = a.symbol", "'symbol' and 'at'")]
    [InlineData("WHERE px > 0", "q.symbol = CAST(@symbol AS VARCHAR)", "'at'")]
    public async Task Where_right_rows_come_and_go_what_may_tie_is_refused(string where, string on, string within)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        foreach (var keyed in new[] { false, true })
        {
            var desk = new PocoSourceBuilder("desk").NamingPolicy(PocoNamingPolicy.SnakeCase)
                .AddTable("asks", (IReadOnlyList<Ask>)[new(1, "a", 3)], t => t.Keyed(a => a.Id))
                .AddTable("quotes", (IReadOnlyList<Quote>)[new(1, "a", 2, Open, Open, 7), new(2, "a", 1, Open, Open, 8)], t =>
                {
                    t.Index(q => q.Symbol, q => q.At);
                    if (keyed)
                    {
                        t.UniqueKey(q => q.Symbol, q => q.At);
                    }
                })
                .Build();
            await using var engine = await ChalkEngine.CreateAsync(
                new() { Sources = [desk], Planner = sidecar.CreatePlanner(), Clock = "now" }, Ct);
            await engine.RefreshAsync(r => r.AdvanceClock(new DateTimeOffset(Open, TimeSpan.Zero)), Ct);
            var sql = $"SELECT a.id AS k, q.px AS v, 0 AS w FROM asks a ASOF JOIN (SELECT symbol, at, px FROM quotes {where}) q MATCH_CONDITION q.at <= a.at ON {on}";
            var bound = new Dictionary<string, object?> { ["floor"] = 5, ["symbol"] = "a" }
                .Where(p => sql.Contains($"@{p.Key}", StringComparison.Ordinal)).ToDictionary();
            var options = Options(ViewMaintenance.Incremental, rebindable: bound.Count == 0 ? null : bound);
            if (keyed)
            {
                await using var view = await engine.MaterializeAsync(sql, options, Ct);
                Assert.Equal(["1|7|0"], Held(view));
                continue;
            }

            var refused = await Assert.ThrowsAsync<StandingViewException>(
                async () => await engine.MaterializeAsync(sql, options, Ct));
            Assert.Equal(ChalkErrorCodes.UnsupportedInView, refused.Code);
            Assert.Contains("the clock, or a parameter the view binds again, changes what its right input holds", refused.Message);
            Assert.Contains($"Declare a unique key within {within} on the table it reads", refused.Message);
        }
    }

    private sealed record Fill(int Id, int Symbol, DateTime Ts);

    private sealed record Print(int Symbol, DateTime Ts, DateTime Seen, int Px);

    private const string Clock = "CAST(@now AS TIMESTAMP(9))";

    public static TheoryData<string, string, string, string> UpToTheClock
    {
        get
        {
            var data = new TheoryData<string, string, string, string>();
            foreach (var (match, join) in new[] { ("<=", "LEFT"), ("<", ""), (">=", ""), (">", "LEFT") })
            {
                data.Add($"SELECT symbol, ts, px FROM prints WHERE ts <= {Clock}", "p.symbol = f.symbol", join, match);
                data.Add($"SELECT symbol, ts, px FROM prints WHERE px <> 7 AND {Clock} - INTERVAL '2' SECOND > ts", "p.symbol = f.symbol", join, match);
                data.Add($"SELECT symbol, ts, px FROM prints WHERE ts <= {Clock}", "p.symbol = 1", join, match);
            }

            return data;
        }
    }

    /// <summary>
    /// The clock lets a print in once the clock reaches the time the join reads it by, so prints of one
    /// symbol and time come in together, in their order in the table, and the first of them is the match,
    /// as in the statement. Prints are added, ahead of the clock and behind it, many of one symbol and
    /// time; or the table is replaced, trimmed, copied or put in another order. The view then computes its
    /// rows from nothing in that update, and in no other but the first.
    /// </summary>
    [Theory]
    [MemberData(nameof(UpToTheClock))]
    public async Task Rows_let_in_up_to_the_clock_tie_as_the_statements_do(string right, string on, string join, string match)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        for (var table = 0; table < 3; table++)
        {
            var random = new Random(table);
            var price = 0;
            var now = Open;
            var prints = Enumerable.Range(0, 30).Select(_ => NewPrint(0, 12)).ToList();
            var fills = Enumerable.Range(1, 12).Select(id => new Fill(id, random.Next(2), Open.AddSeconds(random.Next(-1, 40)))).ToList();
            var desk = new PocoSourceBuilder("desk").NamingPolicy(PocoNamingPolicy.SnakeCase)
                .AddTable("fills", (IReadOnlyList<Fill>)fills, t => t.Keyed(f => f.Id))
                .AddTable("prints", (IReadOnlyList<Print>)prints, t => _ = table switch
                {
                    0 => t,
                    1 => t.AppendOnly(p => p.Ts, TimeSpan.FromHours(1)),
                    _ => t.AsOf(p => p.Ts, TimeSpan.FromHours(1), p => p.Symbol),
                })
                .Build();
            await using var engine = await ChalkEngine.CreateAsync(
                new() { Sources = [desk], Planner = sidecar.CreatePlanner(), Clock = "now" }, Ct);
            await engine.RefreshAsync(r => r.AdvanceClock(new DateTimeOffset(now, TimeSpan.Zero)), Ct);
            var prepared = await engine.PrepareAsync(
                $"SELECT f.id, p.ts, p.px FROM fills f {join} ASOF JOIN ({right}) p MATCH_CONDITION p.ts {match} f.ts ON {on}", ct: Ct);
            await using var maintained = await prepared.MaintainAsync(Values(), 0, [0], Ct);
            Assert.NotNull(Assert.Single(maintained.States.OfType<AsOfState>()).RightRead);

            var held = new Dictionary<string, string>();
            var (tied, restarts) = (0, 0);
            for (var step = 0; step < 40; step++)
            {
                var replaced = step > 0 && random.Next(5) == 0;
                now = now.AddSeconds(step == 0 ? 0 : random.Next(3));
                await engine.RefreshAsync(r => r.AdvanceClock(new DateTimeOffset(now, TimeSpan.Zero)), Ct);
                if (replaced)
                {
                    prints = random.Next(3) switch
                    {
                        0 => [.. prints.Where((_, i) => i % 5 != 0)],
                        1 => [.. prints.Select(p => p with { })],
                        _ => [.. prints.OrderBy(_ => random.Next())],
                    };
                    await engine.RefreshAsync(r => r.Replace(desk, "prints", (IReadOnlyList<Print>)prints), Ct);
                }

                if (step > 0 && random.Next(4) > 0)
                {
                    var seconds = (int)(now - Open).TotalSeconds;
                    Print[] more = [.. Enumerable.Range(0, 4).Select(_ => NewPrint(seconds - 3, seconds + 4))];
                    prints = [.. prints, .. more];
                    await engine.RefreshAsync(r => r.Append(desk, "prints", (IReadOnlyList<Print>)more), Ct);
                }

                var update = await maintained.UpdateAsync(
                    Values(), new DateTimeOffset(now, TimeSpan.Zero), engine.Version, whole: false, Ct);
                Assert.Equal(step == 0 || replaced, update.Restarted);
                restarts += step > 0 && update.Restarted ? 1 : 0;
                if (update.Whole)
                {
                    held.Clear();
                }

                Rows(update.Before).ForEach(row => Assert.True(held.Remove(row.Split('|')[0], out var was) && was == row, $"step {step}: {row} was not held"));
                Rows(update.Now).ForEach(row => held.Add(row.Split('|')[0], row));

                var rows = new List<string>();
                await using var run = await engine.ExecuteAsync(prepared, Values(), ct: Ct);
                await foreach (var batch in run.Batches)
                {
                    using (batch)
                    {
                        rows.AddRange(BatchReader.ToRows(batch).Select(row => Text([.. row])));
                    }
                }

                Assert.Equal(rows.Order(StringComparer.Ordinal), held.Values.Order(StringComparer.Ordinal));
                tied += held.Values.Count(row => prints.FirstOrDefault(p => row.EndsWith($"|{p.Px}", StringComparison.Ordinal)) is { } matched
                    && prints.Count(p => p.Symbol == matched.Symbol && p.Ts == matched.Ts) > 1);
            }

            Assert.InRange(restarts, 2, 20);
            Assert.InRange(tied, 30, 480);

            object?[] Values() => [DateTime.SpecifyKind(now, DateTimeKind.Unspecified)];

            Print NewPrint(int from, int to) =>
                new(random.Next(2), Open.AddSeconds(random.Next(from, to)), Open, ++price);
        }
    }

    /// <summary>
    /// The clock does more here than let rows in by the join's time: it takes rows out, lets them in by
    /// another column, a coarser time or another condition, may turn back, or is in what the join gives.
    /// Each could part two prints of one symbol and time, so each is refused.
    /// </summary>
    [Theory]
    [InlineData($"SELECT symbol, ts, px FROM prints WHERE ts >= {Clock} - INTERVAL '4' SECOND")]
    [InlineData($"SELECT symbol, ts, px FROM prints WHERE ts <= {Clock} AND ts > {Clock} - INTERVAL '4' SECOND")]
    [InlineData($"SELECT symbol, ts, px FROM prints WHERE ts <= {Clock} OR px > 5")]
    [InlineData($"SELECT symbol, ts, px FROM prints WHERE ts = {Clock}")]
    [InlineData($"SELECT symbol, ts, px FROM prints WHERE ts <= {Clock} AND seen <= {Clock}")]
    [InlineData($"SELECT symbol, ts, px FROM prints WHERE ts <= {Clock} - INTERVAL '1' MONTH")]
    [InlineData($"SELECT symbol, CAST(ts AS TIMESTAMP(0)) AS ts, px FROM prints WHERE ts <= {Clock}")]
    [InlineData($"SELECT symbol, ts, EXTRACT(SECOND FROM {Clock}) AS px FROM prints WHERE ts <= {Clock}")]
    [InlineData("SELECT symbol, ts, px FROM prints WHERE ts <= CAST(@upto AS TIMESTAMP(9))")]
    public async Task Rows_the_clock_could_part_are_refused(string right)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var desk = new PocoSourceBuilder("desk").NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable("fills", (IReadOnlyList<Fill>)[new(1, 1, Open)], t => t.Keyed(f => f.Id))
            .AddTable("prints", (IReadOnlyList<Print>)[new(1, Open, Open, 7)], t => t.AppendOnly(p => p.Ts))
            .Build();
        await using var engine = await ChalkEngine.CreateAsync(
            new() { Sources = [desk], Planner = sidecar.CreatePlanner(), Clock = "now" }, Ct);
        await engine.RefreshAsync(r => r.AdvanceClock(new DateTimeOffset(Open, TimeSpan.Zero)), Ct);
        var bound = right.Contains("@upto", StringComparison.Ordinal) ? new Dictionary<string, object?> { ["upto"] = Open } : null;

        var refused = await Assert.ThrowsAsync<StandingViewException>(async () => await engine.MaterializeAsync(
            $"SELECT f.id AS k, p.px AS v, 0 AS w FROM fills f LEFT ASOF JOIN ({right}) p MATCH_CONDITION p.ts <= f.ts ON p.symbol = f.symbol",
            Options(ViewMaintenance.Incremental, rebindable: bound),
            Ct));

        Assert.Equal(ChalkErrorCodes.UnsupportedInView, refused.Code);
        Assert.Contains("Only a condition that the join's own time is at or before the clock keeps that order.", refused.Message);
    }

    /// <summary>
    /// The same as a host has it: a view, under a policy of rows too, of the prints up to the clock, as
    /// it says it or as the fills up to the clock say it for them. A log is trimmed and grows; the view's
    /// rows stay the statement's.
    /// </summary>
    [Theory]
    [InlineData("@now", false)]
    [InlineData("@now", true)]
    [InlineData(Clock, true)]
    [InlineData("CURRENT_TIMESTAMP", false)]
    public async Task A_log_may_be_trimmed_under_a_view_of_its_rows_up_to_the_clock(string clock, bool entitled)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Print At(int second, int px) => new(1, Open.AddSeconds(second), Open, px);
        var policy = new TableEntitlementDescriptor { RowPredicate = "px < @ctx.most" };
        var desk = new PocoSourceBuilder("desk").NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable("fills", (IReadOnlyList<Fill>)[new(1, 1, Open.AddSeconds(1)), new(2, 1, Open.AddSeconds(5)), new(3, 1, Open.AddSeconds(9))], t => t.Keyed(f => f.Id))
            .AddTable("prints", (IReadOnlyList<Print>)[At(0, 10), At(1, 111), At(1, 11), At(1, 12), At(5, 50), At(5, 51)], t =>
            {
                t.AppendOnly(p => p.Ts, TimeSpan.FromHours(1));
                if (entitled)
                {
                    t.Entitlement(policy);
                }
            })
            .Build();
        await using var engine = await ChalkEngine.CreateAsync(
            new() { Sources = [desk], Planner = sidecar.CreatePlanner(), Clock = "now" }, Ct);
        await engine.RefreshAsync(r => r.AdvanceClock(new DateTimeOffset(Open, TimeSpan.Zero)), Ct);
        const string Join = "LEFT ASOF JOIN {1} p MATCH_CONDITION p.ts <= f.ts ON p.symbol = f.symbol";
        const string Select = "SELECT f.id AS k, p.px AS v, 0 AS w FROM {0} f " + Join;
        await using var byPrint = await ViewAsync(string.Format(CultureInfo.InvariantCulture, Select, "fills", $"(SELECT * FROM prints WHERE ts <= {clock})"));
        await using var byFill = await ViewAsync(string.Format(CultureInfo.InvariantCulture, Select, $"(SELECT * FROM fills WHERE ts <= {clock})", "prints"));
        var first = entitled ? "11" : "111";
        await HoldsAsync(0, ["1|10|0", "2|10|0", "3|10|0"], []);
        await HoldsAsync(1, [$"1|{first}|0", $"2|{first}|0", $"3|{first}|0"], [$"1|{first}|0"]);

        // One more of a time already in comes after it, and one ahead of the clock waits.
        await engine.RefreshAsync(r => r.Append(desk, "prints", (IReadOnlyList<Print>)[At(1, 13), At(9, 90)]), Ct);
        await HoldsAsync(2, [$"1|{first}|0", $"2|{first}|0", $"3|{first}|0"], [$"1|{first}|0"]);

        // Trimmed of what the clock has passed but the last, which ties with none now.
        await engine.RefreshAsync(r => r.Replace(desk, "prints", (IReadOnlyList<Print>)[At(1, 13), At(5, 50), At(5, 51), At(9, 90)]), Ct);
        await HoldsAsync(3, ["1|13|0", "2|13|0", "3|13|0"], ["1|13|0"]);
        await HoldsAsync(5, ["1|13|0", "2|50|0", "3|50|0"], ["1|13|0", "2|50|0"]);
        await engine.RefreshAsync(r => r.Append(desk, "prints", (IReadOnlyList<Print>)[At(5, 52), At(9, 91)]), Ct);
        await HoldsAsync(9, ["1|13|0", "2|50|0", "3|90|0"], ["1|13|0", "2|50|0", "3|90|0"]);

        async Task<StandingView<int, Pair>> ViewAsync(string sql)
        {
            if (!entitled)
            {
                return await engine.MaterializeAsync(sql, Options(ViewMaintenance.Incremental), Ct);
            }

            var prepared = await engine.WithEntitlements(new EntitlementsOptions()).PrepareAsync(
                sql,
                new RequestContext { Scalars = new Dictionary<string, object?> { ["most"] = 100 } },
                new PrepareOptions { JoinPolicy = new Chalk.Catalog.CrossSourceJoinPolicy { LocalJoinMaxRows = StandingViews.DefaultLocalJoinMaxRows } },
                Ct);
            return await engine.MaterializeAsync(prepared.Query, Options(ViewMaintenance.Incremental), Ct);
        }

        async Task HoldsAsync(int second, string[] prints, string[] fills)
        {
            await engine.RefreshAsync(r => r.AdvanceClock(new DateTimeOffset(Open.AddSeconds(second), TimeSpan.Zero)), Ct);
            await byPrint.UpdateAsync(Ct);
            await byFill.UpdateAsync(Ct);
            Assert.Equal(prints, Held(byPrint));
            Assert.Equal(fills, Held(byFill));
        }
    }

    private sealed record Moment(int Id, DateTimeOffset Ts);

    /// <summary>A time with an offset is bounded by the clock as one without is.</summary>
    [Fact]
    public async Task A_time_with_an_offset_may_be_up_to_the_clock()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var open = new DateTimeOffset(Open, TimeSpan.Zero);
        var desk = new PocoSourceBuilder("desk").NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable("asks", (IReadOnlyList<Moment>)[new(1, open.AddSeconds(9))], t => t.Keyed(a => a.Id))
            .AddTable("moments", (IReadOnlyList<Moment>)[.. Enumerable.Range(0, 5).Select(at => new Moment(at, open.AddSeconds(at / 2 * 2)))], t => t.AppendOnly(m => m.Ts))
            .Build();
        await using var engine = await ChalkEngine.CreateAsync(
            new() { Sources = [desk], Planner = sidecar.CreatePlanner(), Clock = "now" }, Ct);
        await engine.RefreshAsync(r => r.AdvanceClock(open), Ct);
        await using var view = await engine.MaterializeAsync(
            "SELECT a.id AS k, m.id AS v, 0 AS w FROM asks a ASOF JOIN (SELECT id, ts FROM moments WHERE ts <= @now) m MATCH_CONDITION m.ts <= a.ts ON TRUE",
            Options(ViewMaintenance.Incremental),
            Ct);
        foreach (var (second, first) in new[] { (0, 0), (1, 0), (2, 2), (5, 4) })
        {
            await engine.RefreshAsync(r => r.AdvanceClock(open.AddSeconds(second)), Ct);
            await view.UpdateAsync(Ct);
            Assert.Equal([$"1|{first}|0"], Held(view));
        }
    }

    private static List<string> Rows(Apache.Arrow.RecordBatch batch) =>
        [.. Enumerable.Range(0, batch.Length).Select(row => Text(
            [.. Enumerable.Range(0, batch.ColumnCount).Select(c => Chalk.Arrow.RecordBatchExtensions.ValueAt(batch.Column(c), row))]))];

    private static string Text(object?[] row) =>
        string.Join('|', row.Select(value => Convert.ToString(value ?? "NULL", CultureInfo.InvariantCulture)));

    /// <summary>A third database beside the members' and the visits', of rates by symbol and time.</summary>
    private static CatalogWorld World(PushdownLevel pushdown = PushdownLevel.Full) => new()
    {
        Pushdown = pushdown,
        OfTheStatement = new()
        {
            LocalJoinMaxRows = StandingViews.DefaultLocalJoinMaxRows,
            Pairs = [new() { Allowed = [JoinStrategy.Local], Preferred = JoinStrategy.Local }],
        },
        Own = new WorldDatabase(
            """
            CREATE TABLE rates(symbol VARCHAR(10) NOT NULL, ts INTEGER NOT NULL, px INTEGER, PRIMARY KEY (symbol, ts));
            CREATE TABLE longs(symbol VARCHAR(20) NOT NULL, ts BIGINT NOT NULL, px INTEGER, PRIMARY KEY (symbol, ts));
            CREATE TABLE loose(symbol VARCHAR(10) NOT NULL, ts INTEGER NOT NULL, px INTEGER);
            CREATE TABLE veiled(symbol VARCHAR(10) NOT NULL, ts INTEGER NOT NULL, px INTEGER, PRIMARY KEY (symbol, ts));
            CREATE TABLE dimmed(symbol VARCHAR(10) NOT NULL, ts INTEGER NOT NULL, px INTEGER, PRIMARY KEY (symbol, ts));
            CREATE TABLE claimed(symbol VARCHAR(10) NOT NULL, ts INTEGER NOT NULL, px INTEGER);
            INSERT INTO rates VALUES ('acme',1,10),('acme',4,40),('apex',3,30),('EUR',2,20);
            INSERT INTO claimed VALUES ('acme',1,10);
            INSERT INTO longs SELECT * FROM rates;
            INSERT INTO loose SELECT * FROM rates;
            INSERT INTO veiled SELECT * FROM rates;
            INSERT INTO dimmed SELECT * FROM rates;
            """)
        {
            Policies = new Dictionary<string, TableEntitlementDescriptor>
            {
                ["veiled"] = Masked(0, "SUBSTRING(symbol, 1, 1)"),
                ["dimmed"] = Masked(1, "CASE WHEN ts < 3 THEN 1 ELSE 2 END"),
            },

            // A key the host declares and the database does not have.
            Tables = source => source.RowCounts(AdoSourceBuilder.RowCountMode.Exact)
                .AddTable("claimed", configure: t => t.UniqueKey("symbol", "ts"))
                .DiscoverTables(),
        },
    };

    private static TableEntitlementDescriptor Masked(int column, string mask) => new()
    {
        RowPredicate = "ts > 0",
        Columns = [new() { Column = column, Rules = [new() { When = "ts > 0", Then = Disclosure.Masked }], Mask = mask }],
    };

    private const string Members = "SELECT m.id AS k, r.px AS v, r.ts AS w FROM db.members m LEFT ASOF JOIN";

    /// <summary>
    /// A right input is kept where a unique key is within the join's keys and time: among its columns as
    /// they are or as a wider number, and one held equal to a constant counts, wherever that is applied.
    /// </summary>
    [Theory]
    [InlineData("own.rates r MATCH_CONDITION r.ts <= m.id ON r.symbol = m.company", "2|10|1 3|30|3 4|40|4")]
    [InlineData("own.longs r MATCH_CONDITION r.ts <= m.id ON r.symbol = m.company", "2|10|1 3|30|3 4|40|4")]
    [InlineData("(SELECT symbol, CAST(ts AS BIGINT) AS ts, px FROM own.rates) r MATCH_CONDITION r.ts <= m.id ON r.symbol = m.company", "2|10|1 3|30|3 4|40|4")]
    [InlineData("own.rates r MATCH_CONDITION r.ts <= m.id ON r.symbol = 'EUR'", "2|20|2 3|20|2 4|20|2")]
    [InlineData("(SELECT ts, px FROM own.rates WHERE px > 0 AND symbol = 'EUR') r MATCH_CONDITION r.ts <= m.id ON TRUE", "2|20|2 3|20|2 4|20|2")]
    [InlineData("(SELECT symbol, ts, MAX(px) AS px FROM own.loose GROUP BY symbol, ts) r MATCH_CONDITION r.ts >= m.id ON r.symbol = m.company", "2|40|4 3|30|3 4|40|4")]
    public async Task What_cannot_tie_is_kept(string right, string rows)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        foreach (var pushdown in new[] { PushdownLevel.Full, PushdownLevel.None })
        {
            await using var running = await World(pushdown).StartAsync(sidecar.CreatePlanner());
            var prepared = await running.PrepareAsync($"{Members} {right}");
            await using var view = await running.Engine.MaterializeAsync(prepared.Query, Options(ViewMaintenance.Incremental), Ct);
            Assert.Equal(rows.Split(' '), Held(view));
            Assert.Equal((await running.AskAsync(prepared)).Rows, Held(view));
        }
    }

    /// <summary>
    /// Every other right input is refused, with the columns to declare a key on or to group by: a table
    /// with no such key, a time or a key made of others on the way, a cut text, and one shown under a
    /// mask, of which the refusal says no more than of any other.
    /// </summary>
    [Theory]
    [InlineData("own.loose r MATCH_CONDITION r.ts <= m.id ON r.symbol = m.company", "'symbol' and 'ts'")]
    [InlineData("own.loose r MATCH_CONDITION r.ts <= m.id ON r.symbol = 'EUR'", "'ts'")]
    [InlineData("own.rates r MATCH_CONDITION r.ts <= m.id ON TRUE", "'ts'")]
    [InlineData("own.rates r MATCH_CONDITION r.px <= m.id ON r.symbol = m.company", "'symbol' and 'px'")]
    [InlineData("(SELECT symbol, ts / 2 AS ts, px FROM own.rates) r MATCH_CONDITION r.ts <= m.id ON r.symbol = m.company", "'symbol' and 'ts'")]
    [InlineData("(SELECT CAST(symbol AS VARCHAR(1)) AS symbol, ts, px FROM own.rates) r MATCH_CONDITION r.ts <= m.id ON r.symbol = m.company", null)]
    [InlineData("(SELECT symbol, CAST(ts AS SMALLINT) AS ts, px FROM own.rates) r MATCH_CONDITION r.ts <= m.id ON r.symbol = m.company", "'symbol' and 'ts'")]
    [InlineData("(SELECT ts, px FROM own.rates WHERE symbol = 'EUR' OR px > 0) r MATCH_CONDITION r.ts <= m.id ON TRUE", "'ts'")]
    [InlineData("own.veiled r MATCH_CONDITION r.ts <= m.id ON r.symbol = m.company", "'symbol' and 'ts'")]
    [InlineData("own.dimmed r MATCH_CONDITION r.ts <= m.id ON r.symbol = m.company", "'symbol' and 'ts'")]
    public async Task What_may_tie_is_refused_by_name(string right, string? within)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        foreach (var pushdown in new[] { PushdownLevel.Full, PushdownLevel.None })
        {
            await using var running = await World(pushdown).StartAsync(sidecar.CreatePlanner());
            var prepared = await running.PrepareAsync($"{Members} {right}");
            running.Asked();

            var refused = await Assert.ThrowsAsync<StandingViewException>(
                async () => await running.Engine.MaterializeAsync(prepared.Query, Options(ViewMaintenance.Incremental), Ct));

            Assert.Equal(ChalkErrorCodes.UnsupportedInView, refused.Code);
            var advice = within is null ? "Group the right input by its keys and its time" : $"Declare a unique key within {within} on the table it reads";
            Assert.True(refused.Message.Contains(advice, StringComparison.Ordinal), refused.Message);
            Assert.DoesNotContain("'$", refused.Message);
            Assert.DoesNotContain("SUBSTRING", refused.Message);
            Assert.DoesNotContain("mask", refused.Message, StringComparison.OrdinalIgnoreCase);
            Assert.All(running.Asked(), asked => Assert.Empty(asked.Value));

            // Computed again at each update, it has the statement's rows.
            await using var view = await running.Engine.MaterializeAsync(prepared.Query, Options(ViewMaintenance.Recompute), Ct);
            Assert.Equal((await running.AskAsync(prepared)).Rows, Held(view));
        }
    }

    /// <summary>
    /// A key the host declares and the data breaks: four rows of one symbol and time, two of them alike,
    /// that come in every order and leave again. The view has one of them, the same one as a view made
    /// afresh, whatever came first; each that leaves takes out itself.
    /// </summary>
    [Fact]
    public async Task Where_a_declared_key_is_broken_the_rows_do_not_depend_on_what_came_first()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var running = await World().StartAsync(sidecar.CreatePlanner());
        var prepared = await running.PrepareAsync(
            "SELECT m.id AS k, r.px AS v, r.ts AS w FROM db.members m ASOF JOIN own.claimed r MATCH_CONDITION r.ts <= m.id ON r.symbol = m.company");
        var seen = new Dictionary<string, string>();
        int[] prices = [7, 300, 7, 9];
        foreach (var order in Orders([0, 1, 2, 3]))
        {
            await using var kept = await running.Engine.MaterializeAsync(prepared.Query, Options(ViewMaintenance.Incremental), Ct);
            Assert.Equal(["2|10|1", "4|10|1"], Held(kept));
            var present = new List<int>();
            foreach (var at in order)
            {
                present.Add(prices[at]);
                await running.ChangeAsync("own", $"INSERT INTO claimed VALUES ('acme',2,{prices[at]})");
                await CheckAsync();
            }

            foreach (var at in order)
            {
                present.Remove(prices[at]);
                await running.ChangeAsync(
                    "own", $"DELETE FROM claimed WHERE rowid = (SELECT MIN(rowid) FROM claimed WHERE ts = 2 AND px = {prices[at]})");
                await CheckAsync();
            }

            async Task CheckAsync()
            {
                await RefreshAsync();
                await kept.UpdateAsync(Ct);
                var held = Held(kept);
                var rates = present.Count == 0 ? ["10|1"] : present.Select(px => $"{px}|2").ToArray();
                Assert.Contains(held[0][2..], rates);
                Assert.Equal([$"2|{held[0][2..]}", $"4|{held[0][2..]}"], held);

                // The same rows always give the same one, and a view made now gives it too.
                var rows = string.Join(',', present.Order());
                Assert.Equal(seen.TryGetValue(rows, out var before) ? before : seen[rows] = held[0], held[0]);
                await using var fresh = await running.Engine.MaterializeAsync(prepared.Query, Options(ViewMaintenance.Incremental), Ct);
                Assert.Equal(Held(fresh), held);
            }
        }

        ValueTask<long> RefreshAsync() => running.Engine.RefreshAsync(r => r.Refresh(RefreshTarget.Source("own")), Ct);

        static IEnumerable<int[]> Orders(int[] of) =>
            of.Length == 0 ? [[]] : of.SelectMany(first => Orders([.. of.Where(o => o != first)]).Select(rest => (int[])[first, .. rest]));
    }

    /// <summary>
    /// A table loses the unique key a view of it relies on, and a refresh of its database finds that out:
    /// the next update is refused by name, as making the view would be, and the view gives that reason in
    /// place of rows from then on, as any whose statement no longer holds. One made once the key is back is kept.
    /// </summary>
    [Fact]
    public async Task A_view_whose_unique_key_is_gone_is_refused_its_next_update()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var running = await World().StartAsync(sidecar.CreatePlanner());
        var prepared = await running.PrepareAsync(
            "SELECT m.id AS k, r.px AS v, r.ts AS w FROM db.members m ASOF JOIN own.rates r MATCH_CONDITION r.ts <= m.id ON r.symbol = m.company");
        await using var view = await running.Engine.MaterializeAsync(prepared.Query, Options(ViewMaintenance.Incremental), Ct);
        Assert.Equal(["2|10|1", "3|30|3", "4|40|4"], Held(view));

        await ReplaceAsync("symbol VARCHAR(10) NOT NULL, ts INTEGER NOT NULL, px INTEGER");
        var refused = await Assert.ThrowsAsync<StandingViewException>(async () => await view.UpdateAsync(Ct));
        Assert.Equal(ChalkErrorCodes.UnsupportedInView, refused.Code);
        Assert.Contains("Declare a unique key within 'symbol' and 'ts'", refused.Message);
        Assert.Equal(refused.Message, Assert.Throws<StandingViewException>(() => Held(view)).Message);

        await ReplaceAsync("symbol VARCHAR(10) NOT NULL, ts INTEGER NOT NULL, px INTEGER, PRIMARY KEY (symbol, ts)");
        await using var again = await running.Engine.MaterializeAsync(prepared.Query, Options(ViewMaintenance.Incremental), Ct);
        Assert.Equal(["2|21|2", "4|21|2"], Held(again));

        async Task ReplaceAsync(string columns)
        {
            await running.ChangeAsync(
                "own", $"DROP TABLE rates; CREATE TABLE rates({columns}); INSERT INTO rates VALUES ('acme',1,11),('acme',2,21)");
            await running.Engine.RefreshAsync(r => r.Refresh(RefreshTarget.Source("own")), Ct);
        }
    }

    /// <summary>
    /// An update that fails once the join has taken its changes in, on a rate that cannot be divided by,
    /// or before it has them all, on a database that is not there, keeps the rows the view had. The next
    /// that can be made has the statement's rows, whatever changed in between.
    /// </summary>
    [Fact]
    public async Task A_failed_update_leaves_nothing_of_itself()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var running = await World().StartAsync(sidecar.CreatePlanner());
        var prepared = await running.PrepareAsync(
            "SELECT m.id AS k, 600 / r.px AS v, r.ts AS w FROM db.members m LEFT ASOF JOIN own.rates r MATCH_CONDITION r.ts <= m.id ON r.symbol = m.company");
        await using var view = await running.Engine.MaterializeAsync(prepared.Query, Options(ViewMaintenance.Incremental), Ct);
        string[] first = ["2|60|1", "3|20|3", "4|15|4"];
        Assert.Equal(first, Held(view));

        await running.ChangeAsync("own", "UPDATE rates SET px = 0 WHERE ts = 1; DELETE FROM rates WHERE ts = 4; UPDATE rates SET ts = 2 WHERE ts = 3");
        await RefreshAsync("own");
        await Assert.ThrowsAnyAsync<Exception>(async () => await view.UpdateAsync(Ct));
        Assert.Equal(first, Held(view));

        await running.ChangeAsync("own", "UPDATE rates SET px = 20 WHERE ts = 1; UPDATE rates SET px = 100 WHERE symbol = 'apex'");
        await running.ChangeAsync("db", "INSERT INTO members VALUES (6,'apex','n6',1,1)");
        await RefreshAsync("own", "db");
        running.Unreach("own");
        await Assert.ThrowsAnyAsync<Exception>(async () => await view.UpdateAsync(Ct));
        Assert.Equal(first, Held(view));

        running.Reach("own");
        await view.UpdateAsync(Ct);
        Assert.Equal(["2|30|1", "3|6|2", "4|30|1", "6|6|2"], Held(view));
        Assert.Equal((await running.AskAsync(prepared)).Rows, Held(view));

        await running.ChangeAsync("own", "DELETE FROM rates WHERE symbol = 'acme'; INSERT INTO rates VALUES ('apex',5,60)");
        await RefreshAsync("own");
        await view.UpdateAsync(Ct);
        Assert.Equal(["2|NULL|NULL", "3|6|2", "4|NULL|NULL", "6|10|5"], Held(view));

        ValueTask<long> RefreshAsync(params string[] databases) => running.Engine.RefreshAsync(
            r =>
            {
                foreach (var database in databases)
                {
                    r.Refresh(RefreshTarget.Source(database));
                }
            },
            Ct);
    }
}
