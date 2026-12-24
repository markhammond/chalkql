using Chalk.Client;
using Chalk.Ir;
using Chalk.TestKit;
using static Chalk.TestKit.IrBuilder;
using Expr = Chalk.Ir.Expr;

namespace Chalk.Integration.Tests;

/// <summary>
/// A plan made for lists of some lengths, written for others (D409), as the pure function it is. The
/// four places a list stands in a plan are written; anything else gives the plan up, so that the planner
/// is asked. <see cref="ListParameterPlansTests"/> holds what is written to what the planner makes.
/// </summary>
public sealed class ListLengthsTests
{
    private const string OneList = "SELECT a FROM t WHERE a > @low AND a IN @xs AND a < @high";

    private static readonly RowType Row = IrBuilder.Row(F("a", I64()), F("b", I64()));

    private static readonly Rel Table = Read("t", Row);

    // ---- the four places ----

    [Fact]
    public void An_in_list_takes_the_new_length_and_what_follows_it_moves()
    {
        var plan = Written(
            OneList,
            [Scalar, 3, Scalar],
            [Scalar, 5, Scalar],
            p => Filter(Table, And(Gt(A, p[0]), In(A, Bool(), p[1], p[2], p[3]), Lt(A, p[4]))));

        Assert.Equal("AND(GT($0, ?0), $0 IN (?1, ?2, ?3, ?4, ?5), LT($0, ?6))", Condition(plan));
        Assert.Equal(7, plan!.ParameterTypes.Count);
        Assert.Equal(PlanDigest.Compute(plan), plan.PlanDigest);
    }

    [Fact]
    public void A_shorter_list_is_written_too_down_to_one_element()
    {
        var plan = Written(
            OneList,
            [Scalar, 4, Scalar],
            [Scalar, 1, Scalar],
            p => Filter(Table, And(Gt(A, p[0]), In(A, Bool(), p[1], p[2], p[3], p[4]), Lt(A, p[5]))));

        Assert.Equal("AND(GT($0, ?0), $0 IN (?1), LT($0, ?2))", Condition(plan));
    }

    [Fact]
    public void The_conditions_of_a_not_in_are_written_where_they_stand()
    {
        var plan = Written(
            "SELECT a FROM t WHERE a > @low AND a NOT IN @xs AND a < @high",
            [Scalar, 3, Scalar],
            [Scalar, 2, Scalar],
            p => Filter(Table, And(Gt(A, p[0]), Ne(A, p[1]), Ne(A, p[2]), Ne(A, p[3]), Lt(A, p[4]))));

        Assert.Equal("AND(GT($0, ?0), NE($0, ?1), NE($0, ?2), LT($0, ?3))", Condition(plan));
    }

    /// <summary>An <c>AND</c> or an <c>OR</c> of one condition is no plan: it is the condition.</summary>
    [Fact]
    public void The_conditions_of_a_list_of_one_are_the_condition()
    {
        var plan = Written(
            "SELECT a FROM t WHERE a > @low AND a IN @xs",
            [Scalar, 3],
            [Scalar, 1],
            p => Filter(Table, And(Gt(A, p[0]), Or(Eq(A, p[1]), Eq(A, p[2]), Eq(A, p[3])))));

        Assert.Equal("AND(GT($0, ?0), EQ($0, ?1))", Condition(plan));
    }

    [Fact]
    public void The_ranges_of_an_index_lookup_are_written()
    {
        var plan = Written(
            "SELECT a FROM t WHERE a IN @xs",
            [3],
            [4],
            p => IndexLookup("t", "by_a", Row, p.Select(x => Range([x], [x]))));

        var ranges = plan!.Root.IndexLookup.Ranges;
        Assert.Equal([0u, 1u, 2u, 3u], ranges.Select(r => r.Lower[0].Param.Index));
        Assert.Equal([0u, 1u, 2u, 3u], ranges.Select(r => r.Upper[0].Param.Index));
    }

    [Fact]
    public void A_databases_query_is_written_with_its_parameters_and_its_bounds()
    {
        var plan = Written(
            "SELECT a FROM t WHERE a IN @xs AND b = @b LIMIT @n",
            [3, Scalar, Scalar],
            [5, Scalar, Scalar],
            p => RemoteQuery(
                "db",
                "SELECT \"a?\" FROM t WHERE a IN (?, ?, ?) AND b = ? AND c <> '?, ?' LIMIT ?",
                Row,
                parameters: p,
                renderedBounds: [4],
                pushedPlan: Filter(Table, And(In(A, Bool(), p[0], p[1], p[2]), Eq(B, p[3])))));

        var query = plan!.Root.RemoteQuery;
        Assert.Equal(
            "SELECT \"a?\" FROM t WHERE a IN (?, ?, ?, ?, ?) AND b = ? AND c <> '?, ?' LIMIT ?", query.QueryText);
        Assert.Equal(Enumerable.Range(0, 7).Select(i => (uint)i), query.Parameters.Select(p => p.Param.Index));
        Assert.Equal([6u], query.RenderedBounds);
        Assert.Equal("AND($0 IN (?0, ?1, ?2, ?3, ?4), EQ($1, ?5))", query.PushedPlan.Filter.Condition.ToPlanText());
    }

    /// <summary>A database that spells a bound at the front of its query puts it before the list.</summary>
    [Fact]
    public void A_bound_written_before_the_list_stays_first()
    {
        var plan = Written(
            "SELECT a FROM t WHERE a IN @xs LIMIT @n",
            [3, Scalar],
            [2, Scalar],
            p => RemoteQuery(
                "db",
                "SELECT TOP (?) a FROM t WHERE a IN (?, ?, ?)",
                Row,
                parameters: [p[3], p[0], p[1], p[2]],
                renderedBounds: [0]));

        var query = plan!.Root.RemoteQuery;
        Assert.Equal("SELECT TOP (?) a FROM t WHERE a IN (?, ?)", query.QueryText);
        Assert.Equal([2u, 0u, 1u], query.Parameters.Select(p => p.Param.Index));
        Assert.Equal([0u], query.RenderedBounds);
    }

    /// <summary>A string sent to Oracle has a flag beside it that says whether it is empty.</summary>
    [Fact]
    public void An_element_may_fill_two_placeholders_of_a_databases_query()
    {
        var plan = Written(
            "SELECT a FROM t WHERE a IN @xs",
            [3],
            [2],
            p => RemoteQuery(
                "db",
                "SELECT a FROM t WHERE (a = ? AND ? = 0) OR (a = ? AND ? = 0) OR (a = ? AND ? = 0)",
                Row,
                parameters: p.SelectMany(x => new[] { x, IsEmpty(x) })));

        var query = plan!.Root.RemoteQuery;
        Assert.Equal("SELECT a FROM t WHERE (a = ? AND ? = 0) OR (a = ? AND ? = 0)", query.QueryText);
        Assert.Equal(["?0", "EQ(?0, 0)", "?1", "EQ(?1, 0)"], query.Parameters.Select(p => p.ToPlanText()));
    }

    [Fact]
    public void A_list_written_twice_and_two_lists_are_each_written()
    {
        var plan = Written(
            "SELECT a FROM t WHERE a IN @xs AND b IN @ys AND b NOT IN @xs",
            [3, 4],
            [2, 1],
            p => Filter(
                Table,
                And(
                    In(A, Bool(), p[0], p[1], p[2]),
                    In(B, Bool(), p[3], p[4], p[5], p[6]),
                    Ne(B, p[7]),
                    Ne(B, p[8]),
                    Ne(B, p[9]))));

        Assert.Equal("AND($0 IN (?0, ?1), $1 IN (?2), NE($1, ?3), NE($1, ?4))", Condition(plan));
    }

    // ---- what gives the plan up ----

    /// <summary>One element reads as an equality, which says more than a list does.</summary>
    [Fact]
    public void A_plan_for_one_element_is_written_for_no_other_length() =>
        Assert.Null(Written("SELECT a FROM t WHERE a IN @xs", [1], [3], p => Filter(Table, Eq(A, p[0]))));

    /// <summary>An element of its own, outside the run, is one no other length has a place for.</summary>
    [Fact]
    public void An_element_used_alone_gives_the_plan_up() =>
        Assert.Null(Written(
            "SELECT a FROM t WHERE a IN @xs",
            [3],
            [4],
            p => Filter(Filter(Table, In(A, Bool(), p[0], p[1], p[2])), Gt(A, p[0]))));

    [Fact]
    public void A_run_with_an_element_missing_gives_the_plan_up() =>
        Assert.Null(Written(
            "SELECT a FROM t WHERE a IN @xs", [3], [4], p => Filter(Table, In(A, Bool(), p[0], p[2]))));

    [Fact]
    public void Siblings_that_differ_in_more_than_the_element_give_the_plan_up() =>
        Assert.Null(Written(
            "SELECT a FROM t WHERE a IN @xs", [3], [4], p => Filter(Table, Or(Eq(A, p[0]), Eq(A, p[1]), Gt(A, p[2])))));

    /// <summary>Only alternatives and conditions repeat: one more argument to a function is another call.</summary>
    [Fact]
    public void Elements_that_are_a_functions_arguments_give_the_plan_up() =>
        Assert.Null(Written(
            "SELECT a FROM t WHERE a IN @xs",
            [3],
            [4],
            p => Filter(Table, Eq(A, Call(FunctionId.Coalesce, I64(), p[0], p[1], p[2])))));

    /// <summary>Past a few comparisons a database's query nests them, which reads differently at each length.</summary>
    [Fact]
    public void A_query_whose_elements_are_set_apart_differently_gives_the_plan_up() =>
        Assert.Null(Written(
            "SELECT a FROM t WHERE a IN @xs",
            [3],
            [4],
            p => RemoteQuery("db", "SELECT a FROM t WHERE a = ? OR (a = ? OR a = ?)", Row, parameters: p)));

    /// <summary>A longer list than a database takes is not written into its query, and is into one here.</summary>
    [Fact]
    public void A_list_longer_than_a_database_takes_gives_the_plan_up()
    {
        Rel Pushed(Expr[] p) => RemoteQuery(
            "db",
            "SELECT a FROM t WHERE a IN (?, ?, ?)",
            Row,
            parameters: p,
            pushedPlan: Filter(Table, In(A, Bool(), p)));

        Assert.NotNull(Written("SELECT a FROM t WHERE a IN @xs", [3], [4], Pushed, most: 4));
        Assert.Null(Written("SELECT a FROM t WHERE a IN @xs", [3], [5], Pushed, most: 4));
        Assert.NotNull(Written(
            "SELECT a FROM t WHERE a IN @xs", [3], [5], p => Filter(Table, In(A, Bool(), p)), most: 4));
    }

    // ---- the parts ----

    private const int Scalar = PlaceholderSlot.Scalar;

    private static readonly Expr A = Ref(Row, 0);

    private static readonly Expr B = Ref(Row, 1);

    private static Expr And(params Expr[] args) => Call(FunctionId.And, Bool(), args);

    private static Expr Or(params Expr[] args) => Call(FunctionId.Or, Bool(), args);

    private static Expr Eq(Expr x, Expr y) => Call(FunctionId.Eq, Bool(), x, y);

    private static Expr Ne(Expr x, Expr y) => Call(FunctionId.Ne, Bool(), x, y);

    private static Expr Gt(Expr x, Expr y) => Call(FunctionId.Gt, Bool(), x, y);

    private static Expr Lt(Expr x, Expr y) => Call(FunctionId.Lt, Bool(), x, y);

    private static Expr IsEmpty(Expr x) => Eq(x, Lit(0L));

    private static string Condition(Plan? plan) => plan!.Root.Filter.Condition.ToPlanText();

    /// <summary>
    /// The plan <paramref name="root"/> makes of the placeholders of <paramref name="sql"/> at
    /// <paramref name="from"/>, written for <paramref name="to"/>.
    /// </summary>
    private static Plan? Written(
        string sql, IReadOnlyList<int> from, IReadOnlyList<int> to, Func<Expr[], Rel> root, int most = 0)
    {
        var rewriter = ParameterRewriter.Parse(sql);
        var (planned, wanted) = (rewriter.Render(from).Slots, rewriter.Render(to).Slots);
        var plan = new Plan { Root = root([.. planned.Select((_, i) => Param(i, I64()))]) };
        plan.ParameterTypes.AddRange(planned.Select(_ => I64()));
        var before = plan.Clone();

        var written = ListLengths.Write(plan, planned, wanted, source => source == "db" ? most : 0);

        Assert.Equal(before, plan);
        return written;
    }
}
