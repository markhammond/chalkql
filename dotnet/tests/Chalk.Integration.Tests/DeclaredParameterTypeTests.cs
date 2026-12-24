using Chalk.Catalog;
using Chalk.Client;
using Chalk.Ir;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// A type declared in <see cref="PrepareOptions.ParameterTypes"/> holds when the statement is checked
/// (D337, F171). Before, the planner used it only to key its cache: Calcite typed a parameter from
/// what was around it, so <c>ts &gt;= ? - INTERVAL '60' SECOND</c> was refused whatever was declared,
/// and a host wrote <c>CAST(? AS TIMESTAMP(9))</c> instead. Since F192 that parameter is inferred the
/// timestamp it is compared with, and a declaration still wins over what is inferred.
/// </summary>
public sealed class DeclaredParameterTypeTests(SharedSidecar sidecar) : IClassFixture<SharedSidecar>
{
    private const string Window = "SELECT id FROM trades WHERE ts >= ? - INTERVAL '60' SECOND ORDER BY id";

    private static readonly DateTime Now = new(2026, 10, 12, 12, 0, 0);

    /// <summary>
    /// The window's parameter is inferred the timestamp it is compared with (F192), and a declared
    /// precision holds over that.
    /// </summary>
    [Fact]
    public async Task A_declared_type_holds_over_the_one_inferred()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await CreateEngineAsync();

        var inferred = await engine.PrepareAsync(Window);
        var prepared = await engine.PrepareAsync(
            Window, new PrepareOptions { ParameterTypes = [ChalkType.Timestamp(6)] });

        Assert.Equal((TypeKind.Timestamp, 9), (inferred.ParameterTypes[0].Kind, inferred.ParameterTypes[0].Precision));
        Assert.Equal([ChalkType.Timestamp(6)], prepared.ParameterTypes);
        Assert.Equal([0L, 1L, 2L], await IdsAsync(engine, inferred, Now));
        Assert.Equal([0L, 1L, 2L], await IdsAsync(engine, prepared, Now));
    }

    /// <summary>The declared nullability holds too: a parameter declared NOT NULL refuses NULL as it is bound.</summary>
    [Fact]
    public async Task A_declared_nullability_holds_when_the_value_is_bound()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await CreateEngineAsync();
        var notNull = await engine.PrepareAsync(
            Window, new PrepareOptions { ParameterTypes = [ChalkType.Timestamp(9)] });
        var nullable = await engine.PrepareAsync(
            Window, new PrepareOptions { ParameterTypes = [ChalkType.Timestamp(9, nullable: true)] });

        var refused = await Assert.ThrowsAsync<ParameterBindingException>(
            () => IdsAsync(engine, notNull, null));

        Assert.Equal(ChalkErrorCodes.ParameterBinding, refused.Code);
        Assert.Empty(await IdsAsync(engine, nullable, null));
    }

    [Fact]
    public async Task A_declared_type_that_does_not_fit_where_the_parameter_stands_is_refused()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await CreateEngineAsync();

        var refused = await Assert.ThrowsAsync<PlanningException>(async () => await engine.PrepareAsync(
            Window, new PrepareOptions { ParameterTypes = [ChalkType.Bool()] }));

        Assert.Equal(ChalkErrorCodes.SqlValidation, refused.Code);
        Assert.Contains("BOOLEAN", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_declaration_without_one_type_per_parameter_is_refused_naming_both_counts()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await CreateEngineAsync();

        var refused = await Assert.ThrowsAsync<PlanningException>(async () => await engine.PrepareAsync(
            Window, new PrepareOptions { ParameterTypes = [ChalkType.Timestamp(9), ChalkType.Int64()] }));

        Assert.Equal(ChalkErrorCodes.ParameterBinding, refused.Code);
        Assert.Contains(
            "The statement has 1 parameter, and 2 types were declared for them.",
            refused.Message,
            StringComparison.Ordinal);
    }

    /// <summary>A row count keeps the type it has always had, and is declared an integer or refused.</summary>
    [Fact]
    public async Task A_row_count_is_declared_an_integer()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await CreateEngineAsync();
        const string Top = "SELECT id FROM trades WHERE ts >= ? ORDER BY id LIMIT ?";

        var prepared = await engine.PrepareAsync(
            Top, new PrepareOptions { ParameterTypes = [ChalkType.Timestamp(9), ChalkType.Int64()] });
        var refused = await Assert.ThrowsAsync<PlanningException>(async () => await engine.PrepareAsync(
            Top, new PrepareOptions { ParameterTypes = [ChalkType.Timestamp(9), ChalkType.String()] }));

        Assert.Equal(ChalkType.Timestamp(9), prepared.ParameterTypes[0]);
        Assert.Equal(ChalkErrorCodes.ParameterBinding, refused.Code);
        Assert.Contains("Parameter 2 is a row count", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A parameter written twice is one parameter and takes one declared type, at both places, as
    /// <see cref="PreparedQuery.Parameters"/> counts it; so does a <c>$1</c> written twice. Declared
    /// BIGINT, it binds a value no INTEGER holds, which the type inferred from <c>id</c> would refuse.
    /// </summary>
    [Fact]
    public async Task A_parameter_written_twice_takes_one_declared_type()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await CreateEngineAsync();

        var named = await engine.PrepareAsync(
            "SELECT id FROM trades WHERE id >= @low AND id < @low + 3 ORDER BY id",
            new PrepareOptions { ParameterTypes = [ChalkType.Int64()] });
        var ordinal = await engine.PrepareAsync(
            "SELECT id FROM trades WHERE id >= $1 AND id < $1 + 3 ORDER BY id",
            new PrepareOptions { ParameterTypes = [ChalkType.Int64()] });

        Assert.Single(named.Parameters);
        Assert.Equal([ChalkType.Int64(), ChalkType.Int64()], named.ParameterTypes);
        Assert.Equal([5L, 6L, 7L], await RowsAsync(engine, named, new { low = 5L }));
        Assert.Empty(await RowsAsync(engine, named, new { low = 5_000_000_000L }));
        Assert.Equal([5L, 6L, 7L], await RowsAsync(engine, ordinal, (IReadOnlyList<object?>)[5L]));

        var inferred = await engine.PrepareAsync("SELECT id FROM trades WHERE id >= @low AND id < @low + 3 ORDER BY id");
        await Assert.ThrowsAsync<ParameterBindingException>(
            () => RowsAsync(engine, inferred, new { low = 5_000_000_000L }));
    }

    /// <summary>
    /// <c>$n</c> parameters take their declared types by number, however the statement orders them:
    /// in <c>ts &gt;= $2 AND id &gt;= $1</c> the first type is <c>$1</c>'s, though <c>$2</c> comes
    /// first in the text.
    /// </summary>
    [Fact]
    public async Task Ordinal_parameters_take_their_declared_types_by_number()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await CreateEngineAsync();

        var prepared = await engine.PrepareAsync(
            "SELECT id FROM trades WHERE ts >= $2 AND id >= $1 ORDER BY id",
            new PrepareOptions { ParameterTypes = [ChalkType.Int64(), ChalkType.Timestamp(6)] });

        Assert.Equal([ChalkType.Timestamp(6), ChalkType.Int64()], prepared.ParameterTypes);
        Assert.Equal([3L, 4L], await RowsAsync(engine, prepared, (IReadOnlyList<object?>)[3L, Now.AddSeconds(-100)]));
    }

    /// <summary>
    /// A list after <c>IN</c> is declared by its element type, which holds for every element of a list
    /// of any length, each length planned when first bound; an empty list still gives no rows for
    /// <c>IN</c> and every row for <c>NOT IN</c>, though the element type is declared NOT NULL.
    /// </summary>
    [Fact]
    public async Task A_list_after_IN_takes_its_element_type_for_every_element()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await CreateEngineAsync();
        var declared = new PrepareOptions { ParameterTypes = [ChalkType.Int64()] };
        var within = await engine.PrepareAsync("SELECT id FROM trades WHERE id IN @ids ORDER BY id", declared);
        var outside = await engine.PrepareAsync("SELECT id FROM trades WHERE id NOT IN @ids ORDER BY id", declared);

        Assert.Equal([2L], await RowsAsync(engine, within, new { ids = new[] { 2L } }));
        Assert.Equal([2L, 7L], await RowsAsync(engine, within, new { ids = new[] { 2L, 5_000_000_000L, 7L } }));
        Assert.Empty(await RowsAsync(engine, within, new { ids = Array.Empty<long>() }));
        Assert.Equal(10, (await RowsAsync(engine, outside, new { ids = Array.Empty<long>() })).Count);
        Assert.Equal(8, (await RowsAsync(engine, outside, new { ids = new[] { 0L, 9L } })).Count);

        var inferred = await engine.PrepareAsync("SELECT id FROM trades WHERE id IN @ids ORDER BY id");
        await Assert.ThrowsAsync<ParameterBindingException>(
            () => RowsAsync(engine, inferred, new { ids = new[] { 2L, 5_000_000_000L, 7L } }));
    }

    /// <summary>
    /// A declaration of one type per occurrence, which a name written twice once needed, is refused at
    /// prepare, naming the statement's parameters as it counts them.
    /// </summary>
    [Fact]
    public async Task A_type_per_occurrence_is_refused_naming_the_parameters()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await CreateEngineAsync();

        var refused = await Assert.ThrowsAsync<PlanningException>(async () => await engine.PrepareAsync(
            "SELECT id FROM trades WHERE id >= @low AND id < @low + 3",
            new PrepareOptions { ParameterTypes = [ChalkType.Int64(), ChalkType.Int64()] }));

        Assert.Equal(ChalkErrorCodes.ParameterBinding, refused.Code);
        Assert.Contains(
            "The statement has 1 parameter (@low), and 2 types were declared for them.",
            refused.Message,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// A parameter written twice is typed at each use: beside <c>0</c> an INTEGER, dividing a DOUBLE a
    /// DOUBLE. A whole number suits both and a fraction does not, so its refusal names both types and
    /// how to give the parameter one (F254); each of those ways then takes the fraction.
    /// </summary>
    [Fact]
    public async Task A_parameter_read_as_two_types_is_refused_naming_both_and_takes_one_when_given_it()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await CreateEngineAsync();
        const string Ratio =
            "SELECT id FROM (SELECT id, CASE WHEN @trigger < 0 THEN drawdown / @trigger END AS ratio FROM trades) AS t "
            + "WHERE ratio >= 1 ORDER BY id";

        var inferred = await engine.PrepareAsync(Ratio);
        var declared = await engine.PrepareAsync(Ratio, new PrepareOptions { ParameterTypes = [ChalkType.Float64()] });
        var cast = await engine.PrepareAsync(Ratio.Replace("@trigger", "CAST(@trigger AS DOUBLE)", StringComparison.Ordinal));

        Assert.Equal([TypeKind.I32, TypeKind.Fp64], inferred.ParameterTypes.Select(t => t.Kind));
        Assert.Equal([4L, 5L, 6L, 7L, 8L, 9L], await RowsAsync(engine, inferred, new { trigger = -2 }));
        var refused = await Assert.ThrowsAsync<ParameterBindingException>(
            () => RowsAsync(engine, inferred, new { trigger = -2.5 }));
        Assert.Contains("an integer type holds no fraction", refused.Message, StringComparison.Ordinal);
        Assert.EndsWith(
            "The statement reads @trigger as I32 and FP64, and a value must suit every use. To give it one type, "
            + "write CAST(@trigger AS …) at each use, or declare it in PrepareOptions.ParameterTypes. [ParameterBinding]",
            refused.Message,
            StringComparison.Ordinal);

        Assert.Equal([5L, 6L, 7L, 8L, 9L], await RowsAsync(engine, declared, new { trigger = -2.5 }));
        Assert.Equal([5L, 6L, 7L, 8L, 9L], await RowsAsync(engine, cast, new { trigger = -2.5 }));
    }

    /// <summary>A list read as two types is given one by declaring it, which is all its refusal offers.</summary>
    [Fact]
    public async Task A_list_read_as_two_types_is_told_to_be_declared()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await CreateEngineAsync();
        const string Either = "SELECT id FROM trades WHERE id IN @values OR drawdown IN @values ORDER BY id";

        var inferred = await engine.PrepareAsync(Either);
        var declared = await engine.PrepareAsync(Either, new PrepareOptions { ParameterTypes = [ChalkType.Float64()] });

        Assert.Equal([2L, 3L], await RowsAsync(engine, inferred, new { values = new[] { 2, 3 } }));
        var refused = await Assert.ThrowsAsync<ParameterBindingException>(
            () => RowsAsync(engine, inferred, new { values = new[] { 2, -1.5 } }));
        Assert.EndsWith(
            "To give it one type, declare it in PrepareOptions.ParameterTypes. [ParameterBinding]",
            refused.Message,
            StringComparison.Ordinal);
        Assert.Equal([2L, 3L], await RowsAsync(engine, declared, new { values = new[] { 2, -1.5 } }));
    }

    /// <summary>
    /// A DOUBLE takes an integer it holds exactly and refuses the next one: 2^53 + 1 would be rounded to
    /// 2^53, and the statement would answer for a value nobody bound.
    /// </summary>
    [Fact]
    public async Task An_integer_a_double_does_not_hold_is_refused()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await CreateEngineAsync();
        var prepared = await engine.PrepareAsync("SELECT id FROM trades WHERE drawdown = @value OR id = 0 ORDER BY id");
        var exact = await engine.PrepareAsync("SELECT id FROM trades WHERE CAST(@value AS DECIMAL(19, 0)) > drawdown ORDER BY id LIMIT 1");

        Assert.Equal([0L, 2L], await RowsAsync(engine, prepared, new { value = -1L }));
        Assert.Equal([0L], await RowsAsync(engine, prepared, new { value = 1L << 53 }));
        var refused = await Assert.ThrowsAsync<ParameterBindingException>(
            () => RowsAsync(engine, prepared, new { value = (1L << 53) + 1 }));
        Assert.Contains("a DOUBLE does not hold this integer exactly", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("9007199254740993", refused.Message, StringComparison.Ordinal);
        Assert.Equal([0L], await RowsAsync(engine, exact, new { value = (1L << 53) + 1 }));
    }

    private static async Task<List<long>> RowsAsync(ChalkEngine engine, PreparedQuery prepared, object parameters)
    {
        var ids = new List<long>();
        await using var execution = parameters is IReadOnlyList<object?> positional
            ? await engine.ExecuteAsync(prepared, positional)
            : await engine.ExecuteAsync(prepared, parameters);
        await foreach (var batch in execution.Batches)
        {
            var column = (Apache.Arrow.Int32Array)batch.Column(0);
            for (var i = 0; i < batch.Length; i++)
            {
                ids.Add(column.GetValue(i)!.Value);
            }

            batch.Dispose();
        }

        return ids;
    }

    /// <summary>
    /// An entry left as <c>default(ChalkType)</c> declares nothing for its parameter, which is typed from
    /// the statement as if no list had been given, while the others hold as declared (D379). A row count
    /// keeps the type it has always had, declared or left open.
    /// </summary>
    [Fact]
    public async Task An_entry_left_open_is_typed_from_the_statement()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var engine = await CreateEngineAsync();
        const string Top = "SELECT id FROM trades WHERE ts >= ? ORDER BY id LIMIT ?";

        var inferred = await engine.PrepareAsync(Top);
        var first = await engine.PrepareAsync(
            Top, new PrepareOptions { ParameterTypes = [ChalkType.Timestamp(6), default] });
        var second = await engine.PrepareAsync(
            Top, new PrepareOptions { ParameterTypes = [default, ChalkType.Int64()] });
        var neither = await engine.PrepareAsync(
            Top, new PrepareOptions { ParameterTypes = [default, default] });

        Assert.Equal([ChalkType.Timestamp(6), inferred.ParameterTypes[1]], first.ParameterTypes);
        Assert.Equal(inferred.ParameterTypes, second.ParameterTypes);
        Assert.Equal(inferred.ParameterTypes, neither.ParameterTypes);
    }

    private async Task<ChalkEngine> CreateEngineAsync() =>
        await ChalkEngine.CreateAsync(new ChalkEngineOptions
        {
            ContextId = "declared-parameters",
            Sources =
            [
                new PocoSourceBuilder("mem")
                    .NamingPolicy(PocoNamingPolicy.SnakeCase)
                    .AddTable("trades", Enumerable.Range(0, 10).Select(i => new Trade(i, Now.AddSeconds(-25 * i), -i / 2.0)).ToArray())
                    .Build(),
            ],
            Planner = sidecar.CreatePlanner(),
        });

    private static async Task<List<long>> IdsAsync(ChalkEngine engine, PreparedQuery prepared, DateTime? now)
    {
        var ids = new List<long>();
        await using var execution = await engine.ExecuteAsync(prepared, (IReadOnlyList<object?>)[now]);
        await foreach (var batch in execution.Batches)
        {
            var column = (Apache.Arrow.Int32Array)batch.Column(0);
            for (var i = 0; i < batch.Length; i++)
            {
                ids.Add(column.GetValue(i)!.Value);
            }

            batch.Dispose();
        }

        return ids;
    }

    public sealed record Trade(int Id, DateTime Ts, double Drawdown);
}
