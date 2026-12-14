using System.Data.Common;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Incremental;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Chalk.Sources.Poco;
using Chalk.TestKit;
using DuckDB.NET.Data;

namespace Chalk.Integration.Tests;

/// <summary>
/// What a standing view refuses when it is made (D339, <c>docs/design/64-incremental-views.md</c> §6),
/// each refusal as a host meets it — its code and what it says to do — and what it admits beside it.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class StandingViewCheckTests(SharedSidecar sidecar) : IDisposable
{
    private sealed record Trade(int Seq, int Book, double Price, decimal Qty, DateTime Ts);

    private sealed record Tick(int Seq, int Book);

    private struct Key
    {
        public long Book;
    }

    private struct Row
    {
        public long Value;
    }

    private static readonly DateTime Open = new(2026, 10, 12, 9, 0, 0, DateTimeKind.Utc);

    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        foreach (var owned in _owned)
        {
            owned.Dispose();
        }
    }

    // ---- floating point ----

    /// <summary>
    /// A SUM over DOUBLE accumulates in floating point, so it is refused, naming the column and saying
    /// how to stay exact or to opt in; opted in, it is admitted.
    /// </summary>
    [Fact]
    public async Task A_floating_point_sum_is_refused_unless_the_view_opts_in()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync();
        const string Notional = "SELECT book, SUM(price) AS notional FROM trades GROUP BY book";

        var refused = await RefusedAsync(engine, Notional);
        Assert.Equal(ChalkErrorCodes.InexactAccumulation, refused.Code);
        Assert.Contains("column 'notional', computed by a SUM over a DOUBLE value", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Cast the value to DECIMAL", refused.Message, StringComparison.Ordinal);

        await using var view = await engine.MaterializeAsync(Notional, Options(ViewExactness.EqualUpToRounding));
        Assert.Equal(2, view.Count);
    }

    /// <summary>An AVG over DOUBLE accumulates too, and a SUM over a window does.</summary>
    [Theory]
    [InlineData("SELECT book, AVG(price) AS mean FROM trades GROUP BY book")]
    [InlineData("SELECT seq AS book, SUM(price) OVER (ORDER BY seq) AS so_far FROM trades")]
    public async Task Every_floating_point_accumulation_is_refused(string sql)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync();

        Assert.Equal(ChalkErrorCodes.InexactAccumulation, (await RefusedAsync(engine, sql)).Code);
    }

    /// <summary>
    /// COUNT, MIN and MAX over DOUBLE do no arithmetic, and a sum over DECIMAL is exact: each is
    /// admitted without an opt-in.
    /// </summary>
    [Theory]
    [InlineData("SELECT book, COUNT(price) AS n FROM trades GROUP BY book")]
    [InlineData("SELECT book, CAST(MAX(price) AS BIGINT) AS top FROM trades GROUP BY book")]
    [InlineData("SELECT book, CAST(SUM(qty) AS BIGINT) AS qty FROM trades GROUP BY book")]
    [InlineData("SELECT book, CAST(SUM(CAST(price AS DECIMAL(18, 4))) AS BIGINT) AS notional FROM trades GROUP BY book")]
    public async Task Exact_columns_need_no_opt_in(string sql)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync();

        await using var view = await engine.MaterializeAsync(sql, Options());
        Assert.Equal(2, view.Count);
    }

    // ---- functions ----

    /// <summary>A host function declared STABLE or VOLATILE is refused, naming it and its volatility.</summary>
    [Theory]
    [InlineData("stable_lots", "STABLE")]
    [InlineData("volatile_lots", "VOLATILE")]
    public async Task A_host_function_that_is_not_immutable_is_refused(string function, string volatility)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync();

        var refused = await RefusedAsync(engine, $"SELECT book, SUM({function}(seq)) AS lots FROM trades GROUP BY book");

        Assert.Equal(ChalkErrorCodes.NondeterministicFunction, refused.Code);
        Assert.Contains($"{function}, a host function declared {volatility}", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A host function that said nothing is immutable by default and admitted, unless the view asks
    /// for an explicit declaration; one registered with Immutable() is admitted either way.
    /// </summary>
    [Fact]
    public async Task An_explicit_declaration_is_asked_for_only_by_the_view_that_wants_one()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync();
        const string Default = "SELECT book, SUM(default_lots(seq)) AS lots FROM trades GROUP BY book";
        const string Declared = "SELECT book, SUM(pure_lots(seq)) AS lots FROM trades GROUP BY book";

        await using (await engine.MaterializeAsync(Default, Options()))
        {
        }

        var refused = await RefusedAsync(engine, Default, Options(requireExplicitImmutable: true));
        Assert.Equal(ChalkErrorCodes.NondeterministicFunction, refused.Code);
        Assert.Contains("does not say Immutable()", refused.Message, StringComparison.Ordinal);

        await using var view = await engine.MaterializeAsync(Declared, Options(requireExplicitImmutable: true));
        Assert.Equal(2, view.Count);
    }

    // ---- the clock ----

    /// <summary>On an engine without a clock, a view that reads the current time is refused when made.</summary>
    [Fact]
    public async Task The_current_time_needs_a_clock()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync(clock: null);

        var refused = await RefusedAsync(
            engine, "SELECT book, COUNT(*) AS n FROM trades WHERE ts <= CURRENT_TIMESTAMP GROUP BY book");

        Assert.Equal(ChalkErrorCodes.ClockRequired, refused.Code);
        Assert.Contains("Name one with ChalkEngineOptions.Clock", refused.Message, StringComparison.Ordinal);
    }

    // ---- order ----

    /// <summary>
    /// A keyed result has no order: an ORDER BY without a LIMIT is refused, as is a LIMIT the input's
    /// order would choose rows for. A LIMIT ordered by the key is admitted.
    /// </summary>
    [Theory]
    [InlineData("SELECT book, COUNT(*) AS n FROM trades GROUP BY book ORDER BY book", "with no LIMIT")]
    [InlineData("SELECT book, COUNT(*) AS n FROM trades GROUP BY book LIMIT 1", "with no ORDER BY")]
    [InlineData("SELECT book, COUNT(*) AS n FROM trades GROUP BY book ORDER BY n LIMIT 1", "does not order by the view's key")]
    [InlineData(
        "SELECT book, n FROM (SELECT book, COUNT(*) AS n FROM trades GROUP BY book ORDER BY book LIMIT 1) WHERE n > 0",
        "a LIMIT before its last step")]
    public async Task An_order_a_keyed_result_cannot_keep_is_refused(string sql, string says)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync();

        var refused = await RefusedAsync(engine, sql);

        Assert.Equal(ChalkErrorCodes.UnsupportedInView, refused.Code);
        Assert.Contains(says, refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_limit_ordered_by_the_key_is_admitted()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync();

        await using var view = await engine.MaterializeAsync(
            "SELECT book, COUNT(*) AS n FROM trades GROUP BY book ORDER BY book LIMIT 1", Options());

        Assert.Equal(1, view.Count);
    }

    /// <summary>
    /// A LIMIT whose ORDER BY the table's declared order already gives is planned as a FETCH over the
    /// ordered read, with no sort. The FETCH records the order it keeps, so the LIMIT is admitted.
    /// </summary>
    [Fact]
    public async Task A_limit_the_tables_own_order_serves_is_admitted()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync();

        await using var view = await engine.MaterializeAsync(
            "SELECT seq, book FROM ticks ORDER BY seq LIMIT 2", Options(key: "seq"), TestContext.Current.CancellationToken);

        var limit = Last(view.Statement.Plan.Root);
        Assert.Equal(Rel.KindOneofCase.Fetch, limit.KindCase);
        Assert.Single(limit.Fetch.Order);
        Assert.Equal(2, view.Count);
    }

    /// <summary>
    /// The newest rows of a table ordered the other way need a sort, and with few rows the planner
    /// prices a SORT under a FETCH below a TOPN. The FETCH records the order, so it is admitted too.
    /// </summary>
    [Fact]
    public async Task A_limit_over_a_sort_is_admitted()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync();

        await using var view = await engine.MaterializeAsync(
            "SELECT seq, book FROM ticks ORDER BY seq DESC LIMIT 100", Options(key: "seq"), TestContext.Current.CancellationToken);

        var limit = Last(view.Statement.Plan.Root);
        Assert.Equal(Rel.KindOneofCase.Fetch, limit.KindCase);
        Assert.Equal(Rel.KindOneofCase.Sort, Last(limit.Fetch.Input).KindCase);
        Assert.Equal(4, view.Count);
    }

    /// <summary>
    /// A statement that orders by a column it does not select is planned with a projection above its
    /// TOPN. The check looks through it, carrying the key, and admits a LIMIT that orders by the key.
    /// </summary>
    [Fact]
    public async Task A_limit_under_a_projection_is_admitted()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync();

        await using var view = await engine.MaterializeAsync(
            "SELECT book, n FROM (SELECT book, COUNT(*) AS n, MAX(price) AS hi FROM trades GROUP BY book) "
            + "ORDER BY hi DESC, book LIMIT 1",
            Options(),
            TestContext.Current.CancellationToken);

        Assert.Equal(Rel.KindOneofCase.Project, view.Statement.Plan.Root.KindCase);
        Assert.Equal(Rel.KindOneofCase.TopN, Last(view.Statement.Plan.Root).KindCase);
        Assert.Equal(1, view.Count);
    }

    // ---- sources ----

    /// <summary>
    /// A source over a database changes outside the engine's refreshes, so a view over it is refused,
    /// saying to load what the view needs into an in-process table.
    /// </summary>
    [Fact]
    public async Task A_database_source_is_refused()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        Assert.SkipWhen(RemoteFixture.SkipReason is not null, RemoteFixture.SkipReason ?? string.Empty);
        await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            Sources = [Books()],
            Planner = sidecar.CreatePlanner(),
        }, TestContext.Current.CancellationToken);

        var refused = await RefusedAsync(engine, "SELECT book, COUNT(*) AS n FROM books GROUP BY book");

        Assert.Equal(ChalkErrorCodes.SourceOutsideEpochs, refused.Code);
        Assert.Contains("source 'db'", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Load what the view needs into an in-process table", refused.Message, StringComparison.Ordinal);
    }

    // ---- total ordering (design 86 §8 k) ----

    private static readonly PrepareOptions Require = new() { TotalOrdering = TotalOrderingPolicy.Require };

    /// <summary>
    /// A view keeps one row per key and has no order of its own, so its key decides the order:
    /// <see cref="TotalOrderingPolicy.Require"/> admits a grouped view with no ORDER BY, which it would
    /// refuse as a statement, and the view's statement says its rows and order are total.
    /// </summary>
    [Fact]
    public async Task Require_judges_a_view_on_its_rows_and_its_key_orders_it()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync();
        const string Grouped = "SELECT book, COUNT(*) AS n FROM trades GROUP BY book";

        var asStatement = await Assert.ThrowsAnyAsync<ChalkException>(
            () => engine.PrepareAsync(Grouped, Require, TestContext.Current.CancellationToken).AsTask());
        Assert.Equal(ChalkErrorCodes.NotTotallyOrdered, asStatement.Code);
        Assert.Contains("UnorderedResult", asStatement.Message, StringComparison.Ordinal);

        await using var view = await engine.MaterializeAsync(Grouped, Options(prepare: Require), TestContext.Current.CancellationToken);
        var ordering = view.Statement.TotalOrdering!;
        Assert.True(ordering.IsTotal);
        Assert.Empty(ordering.Reasons);
    }

    /// <summary>
    /// What leaves a view's rows open is still refused under <see cref="TotalOrderingPolicy.Require"/>:
    /// a ROW_NUMBER, or a LISTAGG, with no order over a table that declares none. Recomputed, such a
    /// view and its twin could disagree for no reason in the data.
    /// </summary>
    [Theory]
    [InlineData("SELECT seq AS book, ROW_NUMBER() OVER (PARTITION BY book) AS n FROM trades", "TiedWindow at ROW_NUMBER")]
    [InlineData("SELECT book, LISTAGG(CAST(seq AS VARCHAR), ',') AS n FROM trades GROUP BY book", "UnorderedAggregate")]
    public async Task Require_refuses_a_view_whose_rows_are_open(string sql, string reason)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync();

        var refused = await Assert.ThrowsAnyAsync<ChalkException>(async () =>
            await engine.MaterializeAsync(sql, Options(prepare: Require), TestContext.Current.CancellationToken));

        Assert.Equal(ChalkErrorCodes.NotTotallyOrdered, refused.Code);
        Assert.Contains(reason, refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("UnorderedResult", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Over a table that declares its order by a unique key, the same open ROW_NUMBER is stabilised by
    /// that order, and the view is admitted under <see cref="TotalOrderingPolicy.Require"/>.
    /// </summary>
    [Fact]
    public async Task Require_admits_a_view_whose_open_row_a_declared_order_stabilises()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync();

        await using var view = await engine.MaterializeAsync(
            "SELECT seq AS book, ROW_NUMBER() OVER (PARTITION BY book) AS n FROM ticks",
            Options(prepare: Require),
            TestContext.Current.CancellationToken);

        Assert.True(view.Statement.TotalOrdering!.IsTotal);
    }

    /// <summary>
    /// Under <see cref="TotalOrderingPolicy.Report"/>, a view's statement reports no order-only reason;
    /// the same statement prepared on its own reports UnorderedResult.
    /// </summary>
    [Fact]
    public async Task Report_on_a_view_reports_what_leaves_rows_open_only()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync();
        var report = new PrepareOptions { TotalOrdering = TotalOrderingPolicy.Report };
        const string Open = "SELECT seq AS book, ROW_NUMBER() OVER (PARTITION BY book) AS n FROM trades";

        var asStatement = await engine.PrepareAsync(Open, report, TestContext.Current.CancellationToken);
        Assert.Equal(
            [TotalOrderingReasons.TiedWindow, TotalOrderingReasons.UnorderedResult],
            asStatement.TotalOrdering!.Reasons.Select(r => r.Kind).Order(StringComparer.Ordinal));

        await using var view = await engine.MaterializeAsync(Open, Options(prepare: report), TestContext.Current.CancellationToken);
        var ordering = view.Statement.TotalOrdering!;
        Assert.Equal([TotalOrderingReasons.TiedWindow], ordering.Reasons.Select(r => r.Kind));
        Assert.True(ordering.Order);
        Assert.False(ordering.Rows);
    }

    /// <summary>
    /// A view over a statement the host prepared is judged as the view reads it when the statement was
    /// prepared with the view's key as its <see cref="PrepareOptions.ResultKey"/>: admitted under
    /// <see cref="TotalOrderingPolicy.Require"/>, and total.
    /// </summary>
    [Fact]
    public async Task A_view_over_a_prepared_statement_is_judged_by_its_result_key()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync();
        var prepared = await engine.PrepareAsync(
            "SELECT book, COUNT(*) AS n FROM trades GROUP BY book",
            Require with { ResultKey = ["book"] },
            TestContext.Current.CancellationToken);

        await using var view = await engine.MaterializeAsync(prepared, Options(), TestContext.Current.CancellationToken);

        Assert.True(view.Statement.TotalOrdering!.IsTotal);
    }

    /// <summary>
    /// A statement judged for total ordering without the view's key, or with another key, is refused
    /// when the view is made: its verdict would count an order the view does not have, or a key it
    /// does not keep. One with no policy is made as before.
    /// </summary>
    [Fact]
    public async Task A_view_refuses_a_statement_judged_without_its_key()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync();
        const string Grouped = "SELECT book, COUNT(*) AS n FROM trades GROUP BY book";
        var ct = TestContext.Current.CancellationToken;

        var unkeyed = await engine.PrepareAsync(Grouped, new PrepareOptions { TotalOrdering = TotalOrderingPolicy.Report }, ct);
        var noKey = await Assert.ThrowsAsync<ArgumentException>(async () => await engine.MaterializeAsync(unkeyed, Options(), ct));
        Assert.Contains("PrepareOptions.ResultKey set to the view's key (book)", noKey.Message, StringComparison.Ordinal);

        var otherKey = await engine.PrepareAsync(Grouped, Require with { ResultKey = ["n"] }, ct);
        var mismatch = await Assert.ThrowsAsync<ArgumentException>(async () => await engine.MaterializeAsync(otherKey, Options(), ct));
        Assert.Contains("prepared with ResultKey (n), and the view's key is (book)", mismatch.Message, StringComparison.Ordinal);

        await using var plain = await engine.MaterializeAsync(await engine.PrepareAsync(Grouped, ct: ct), Options(), ct);
        Assert.Null(plain.Statement.TotalOrdering);
    }

    /// <summary>A <see cref="PrepareOptions.ResultKey"/> must name columns of the result.</summary>
    [Fact]
    public async Task A_result_key_names_columns_of_the_result()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await EngineAsync();

        var refused = await Assert.ThrowsAsync<ArgumentException>(async () => await engine.PrepareAsync(
            "SELECT book, COUNT(*) AS n FROM trades GROUP BY book",
            new PrepareOptions { ResultKey = ["desk"] },
            TestContext.Current.CancellationToken));

        Assert.Contains("ResultKey names 'desk', which is not a column of the result", refused.Message, StringComparison.Ordinal);
    }

    // ---- the scaffolding ----

    private static ViewOptions<Key, Row> Options(
        ViewExactness exactness = ViewExactness.Exact,
        bool requireExplicitImmutable = false,
        string key = "book",
        PrepareOptions? prepare = null) => new()
    {
        Prepare = prepare,
        Key = [key],
        LocalJoinMaxRows = StandingViews.DefaultLocalJoinMaxRows,
        Map = static (in ViewRow row, out Key key, out Row value) =>
        {
            key = new Key { Book = row.GetInt64(0) };
            value = new Row { Value = row.GetValue(1) is { } cell ? Convert.ToInt64(cell, System.Globalization.CultureInfo.InvariantCulture) : 0 };
        },
        Exactness = exactness,
        RequireExplicitImmutable = requireExplicitImmutable,
    };

    /// <summary>The step beneath a plan's projections: where a LIMIT the view keeps stands.</summary>
    private static Rel Last(Rel rel)
    {
        while (rel.KindCase == Rel.KindOneofCase.Project)
        {
            rel = rel.Project.Input;
        }

        return rel;
    }

    private static async Task<StandingViewException> RefusedAsync(
        ChalkEngine engine, string sql, ViewOptions<Key, Row>? options = null) =>
        await Assert.ThrowsAsync<StandingViewException>(async () =>
            await engine.MaterializeAsync(sql, options ?? Options(), TestContext.Current.CancellationToken));

    private async Task<ChalkEngine> EngineAsync(string? clock = "now")
    {
        var desk = new PocoSourceBuilder("desk")
            .NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable(
                "trades",
                (IReadOnlyList<Trade>)
                [
                    new(1, 1, 1.5, 2m, Open),
                    new(2, 2, 2.5, 3m, Open.AddSeconds(1)),
                    new(3, 1, 3.5, 4m, Open.AddSeconds(2)),
                ],
                t => t.AppendOnly(x => x.Ts))
            .AddTable(
                "ticks",
                (IReadOnlyList<Tick>) [new(1, 1), new(2, 2), new(3, 1), new(4, 2)],
                t => t.OrderedBy(x => x.Seq).UniqueKey(x => x.Seq))
            .AddFunction("default_lots", f => f.Scalar<int, long>("seq").Strict().Client())
            .AddFunction("pure_lots", f => f.Scalar<int, long>("seq").Strict().Immutable().Client())
            .AddFunction("stable_lots", f => f.Scalar<int, long>("seq").Strict().Stable().Client())
            .AddFunction("volatile_lots", f => f.Scalar<int, long>("seq").Strict().Volatile().Client())
            .Build();

        return await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            Sources = [desk],
            Planner = sidecar.CreatePlanner(),
            Clock = clock,
            Functions = registry =>
            {
                registry.AddScalar<int, long>("default_lots", static seq => seq * 10L);
                registry.AddScalar<int, long>("pure_lots", static seq => seq * 10L);
                registry.AddScalar<int, long>("stable_lots", static seq => seq * 10L);
                registry.AddScalar<int, long>("volatile_lots", static seq => seq * 10L);
            },
        }, TestContext.Current.CancellationToken);
    }

    /// <summary>A table of books in DuckDB, declared rather than discovered.</summary>
    private ISourceRuntime Books()
    {
        var file = DuckDbFile.Create("standing-view-checks");
        _owned.Add(file);
        using (var connection = new DuckDBConnection(file.ConnectionString))
        {
            connection.Open();
            Execute(connection, "CREATE TABLE \"books\" (\"book\" INTEGER NOT NULL PRIMARY KEY)");
            Execute(connection, "INSERT INTO \"books\" VALUES (1), (2)");
        }

        return new AdoSourceBuilder("db", () => new DuckDBConnection(file.ConnectionString), "db")
            .Dialect(DialectProfiles.DuckDb)
            .Options(TestTimeouts.SourceOptions)
            .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
            .RowCounts(AdoSourceBuilder.RowCountMode.Exact)
            .AddTable("books", [new ColumnDescriptor { Name = "book", Type = ChalkType.Int32() }])
            .Build();
    }

    private static void Execute(DbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
