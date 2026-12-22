using Chalk.Catalog;
using Chalk.Execution.Tests.Harness;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.TestKit;
using Chalk.Tests;
using CatalogContext = Chalk.Catalog.CatalogContext;

namespace Chalk.Execution.Tests;

/// <summary>
/// A pushed query's placeholder computed from the statement's parameters rather than bound from one
/// (design 93): the flag beside a string parameter sent to Oracle, which stores <c>''</c> as NULL, 1
/// when the parameter is <c>''</c>. The executor computes it as it binds, once per execution, and the
/// provider is handed it in its place.
/// </summary>
public sealed class DerivedParameterTests
{
    private static readonly TestTable Facts = new()
    {
        Name = "facts",
        Columns = [("k", ChalkType.String()), ("v", ChalkType.Int64())],
        Rows = [["a", 1L], ["b", 2L]],
    };

    private static readonly TestTable Drivers = new()
    {
        Name = "drivers",
        Columns = [("k", ChalkType.String())],
        Rows = [["a"]],
    };

    /// <summary>
    /// The flag is computed from this execution's value: 1 for <c>''</c>, 0 for any other string and
    /// for NULL; the parameter itself is bound as it is, beside it.
    /// </summary>
    [Theory]
    [InlineData("", 1)]
    [InlineData("b", 0)]
    [InlineData(null, 0)]
    public async Task The_flag_beside_a_string_parameter_is_computed_from_its_value(string? value, int flag)
    {
        var local = new TestSource("mem", "main", Drivers);
        var remote = new FakeRemoteSource("far", Facts);
        var catalog = FakeRemoteSource.Catalog(local, remote);

        object? bound0 = value is null ? null : (object)Utf8String.FromString(value);
        await RunAsync(FlaggedPlan(), local, remote, catalog, [bound0]);

        var bound = Assert.Single(remote.Calls);
        Assert.Equal(2, bound.Length);
        Assert.Equal(value, (string?)bound[0]);
        Assert.Equal(flag, Convert.ToInt32(bound[1], System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>The same prepared plan run twice computes the flag each time, from that run's value.</summary>
    [Fact]
    public async Task The_flag_is_computed_again_for_each_execution()
    {
        var local = new TestSource("mem", "main", Drivers);
        var remote = new FakeRemoteSource("far", Facts);
        var catalog = FakeRemoteSource.Catalog(local, remote);
        var compiled = Compile(FlaggedPlan(), catalog, local, remote);

        foreach (var value in new[] { "", "b", "" })
        {
            await foreach (var batch in compiled.ExecuteAsync(
                [Utf8String.FromString(value)], new ExecutionStats(), arena: null, TestContext.Current.CancellationToken))
            {
                batch.Dispose();
            }
        }

        Assert.Equal([1, 0, 1], remote.Calls.Select(c => Convert.ToInt32(c[1], System.Globalization.CultureInfo.InvariantCulture)));
    }

    /// <summary>An entry that reads a column is no parameter at all, and the plan is refused by name.</summary>
    [Fact]
    public void An_entry_that_reads_a_column_is_refused()
    {
        var local = new TestSource("mem", "main", Drivers);
        var remote = new FakeRemoteSource("far", Facts);
        var catalog = FakeRemoteSource.Catalog(local, remote);
        var plan = IrBuilder.Plan(
            IrBuilder.RemoteQuery(
                "far",
                "SELECT k, v FROM facts WHERE k > ?",
                Facts.RowType(),
                parameters: [IrBuilder.Ref(0, IrBuilder.Str())]),
            parameterTypes: []);

        var failure = Assert.Throws<InvalidPlanException>(() => Compile(plan, catalog, local, remote));

        Assert.Equal("I-IR-4", failure.Invariant);
    }

    /// <summary>
    /// What the planner writes for <c>k &gt; ?</c> sent to Oracle: the parameter, then its flag,
    /// <c>CASE WHEN CHAR_LENGTH(?) = 0 THEN 1 ELSE 0 END</c>.
    /// </summary>
    private static Plan FlaggedPlan()
    {
        var parameter = IrBuilder.Param(0, IrBuilder.Str(nullable: true));
        var flag = IrBuilder.Case(
            IrBuilder.I32(),
            IrBuilder.Lit(0),
            (IrBuilder.Call(
                FunctionId.Eq,
                IrBuilder.Bool(nullable: true),
                IrBuilder.Call(FunctionId.CharLength, IrBuilder.I32(nullable: true), parameter),
                IrBuilder.Lit(0)), IrBuilder.Lit(1)));
        return IrBuilder.Plan(
            IrBuilder.RemoteQuery(
                "far",
                "SELECT k, v FROM facts WHERE k > ? OR ? = 1 AND k IS NOT NULL",
                Facts.RowType(),
                parameters: [parameter, flag]),
            parameterTypes: [IrBuilder.Str(nullable: true)]);
    }

    private static CompiledPlan Compile(
        Plan plan, CatalogContext catalog, TestSource local, FakeRemoteSource remote) =>
        PlanCompiler.Compile(
            plan,
            catalog,
            new Dictionary<string, ISourceRuntime>(StringComparer.Ordinal) { [local.SourceId] = local, [remote.SourceId] = remote },
            new ExecutionSettings { BatchSize = 4096 });

    private static async Task RunAsync(
        Plan plan, TestSource local, FakeRemoteSource remote, CatalogContext catalog, IReadOnlyList<object?> parameters)
    {
        await foreach (var batch in Compile(plan, catalog, local, remote).ExecuteAsync(
            parameters, new ExecutionStats(), arena: null, TestContext.Current.CancellationToken))
        {
            batch.Dispose();
        }
    }
}
