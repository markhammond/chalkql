using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.TestModels.Northwind;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Microsoft.EntityFrameworkCore.TestUtilities.Xunit;
using Xunit.Abstractions;

namespace Chalk.EntityFrameworkCore.Specification.Tests.Query;

/// <summary>
/// EF Core's NorthwindSelectQuery suite over ChalkQL, the base every run of it derives from. An override asserts a statement
/// ChalkQL or EF Core refuses, or skips a test naming its cause.
/// </summary>
public abstract class NorthwindSelectQueryChalkTestBase<TFixture> : NorthwindSelectQueryRelationalTestBase<TFixture>
    where TFixture : NorthwindQueryChalkFixture<NoopModelCustomizer>, new()
{
    protected NorthwindSelectQueryChalkTestBase(TFixture fixture, ITestOutputHelper output, bool keepsGoldens)
        : base(fixture)
    {
        Fixture.TestSqlLoggerFactory.Clear();
        Fixture.TestSqlLoggerFactory.SetTestOutputHelper(output);
        SqlGoldens.Track(this, Fixture.TestSqlLoggerFactory, keepsGoldens);
    }


    public override Task Projection_when_arithmetic_mixed_subqueries(bool async)
        => ChalkRefusals.AssertRefused(() => base.Projection_when_arithmetic_mixed_subqueries(async), "function ^ (BITXOR) is not supported");

    public override Task SelectMany_with_collection_being_correlated_subquery_which_references_non_mapped_properties_from_inner_and_outer_entity(bool async)
        => ChalkRefusals.AssertEfCoreRefuses(() => base.SelectMany_with_collection_being_correlated_subquery_which_references_non_mapped_properties_from_inner_and_outer_entity(async), "failed. Either the query source is not an entity type");

    public override Task SelectMany_with_collection_being_correlated_subquery_which_references_inner_and_outer_entity(bool async)
        => ChalkRefusals.AssertRefused(() => base.SelectMany_with_collection_being_correlated_subquery_which_references_inner_and_outer_entity(async), "correlated subquery could not be decorrelated");

    public override Task Set_operation_in_pending_collection(bool async)
        => ChalkRefusals.AssertRefused(() => base.Set_operation_in_pending_collection(async), "a LATERAL sub-query that constrains");


    public override Task Select_nested_collection_multi_level5(bool async)
        => ChalkRefusals.AssertRefused(() => base.Select_nested_collection_multi_level5(async), "correlated subquery could not be decorrelated");

    public override Task Select_nested_collection_multi_level6(bool async)
        => ChalkRefusals.AssertRefused(() => base.Select_nested_collection_multi_level6(async), "correlated subquery could not be decorrelated");

    public override Task Select_nested_collection_deep_distinct_no_identifiers(bool async)
        => ChalkRefusals.AssertRefused(() => base.Select_nested_collection_deep_distinct_no_identifiers(async), "a LATERAL sub-query that constrains");

    public override Task Correlated_collection_after_distinct_with_complex_projection_not_containing_original_identifier(bool async)
        => ChalkRefusals.AssertEfCoreRefuses(() => base.Correlated_collection_after_distinct_with_complex_projection_not_containing_original_identifier(async), "Unable to translate a collection subquery in a projection");

    public override Task Collection_projection_selecting_outer_element_followed_by_take(bool async)
        => ChalkRefusals.AssertRefused(() => base.Collection_projection_selecting_outer_element_followed_by_take(async), "a LATERAL sub-query that constrains");

    public override Task Member_binding_after_ctor_arguments_fails_with_client_eval(bool async)
        => AssertTranslationFailed(() => base.Member_binding_after_ctor_arguments_fails_with_client_eval(async));

#nullable disable // EF Core's own test, copied with its order named, is written without annotations.
    // EF Core's test takes the first order whose customer starts with F, with no order, so any such
    // order is a first row of the statement. StartsWith is answered from the index on
    // Orders.CustomerID wherever there is one (design 88 §5, and SQLite's GLOB), and that index's first
    // row is FAMIA's order 10347, where a scan in key order gives FOLKO's 10264. So the first row is
    // named, by OrderID, the order EF Core's expected results come in.
    public override Task Take_on_top_level_and_on_collection_projection_with_outer_apply(bool async)
        => AssertFirstOrDefault(
            async,
            ss =>
                ss.Set<Order>()
                    .Where(o => o.CustomerID.StartsWith("F"))
                    .OrderBy(o => o.OrderID)
                    .Select(o => new Order
                    {
                        OrderID = o.OrderID,
                        OrderDate = o.OrderDate,
                        OrderDetails = o.OrderDetails.Select(e => new OrderDetail
                            {
                                OrderID = e.OrderID,
                                Product = e.Product,
                                UnitPrice = e.UnitPrice
                            })
                            .OrderByDescending(e => e.OrderID)
                            .Skip(0)
                            .Take(10)
                            .ToList()
                    }));
#nullable restore
}

/// <summary>The suite over the rows in process, which keeps the SQL goldens.</summary>
[SqlGoldens]
public class NorthwindSelectQueryChalkTest(NorthwindQueryChalkFixture<NoopModelCustomizer> fixture, ITestOutputHelper output)
    : NorthwindSelectQueryChalkTestBase<NorthwindQueryChalkFixture<NoopModelCustomizer>>(fixture, output, keepsGoldens: true);

/// <summary>The suite over the same rows in SQLite behind ChalkQL's ADO.NET source.</summary>
[SqlGoldens]
public class NorthwindSelectQuerySqliteChalkTest(NorthwindQuerySqliteChalkFixture<NoopModelCustomizer> fixture, ITestOutputHelper output)
    : NorthwindSelectQueryChalkTestBase<NorthwindQuerySqliteChalkFixture<NoopModelCustomizer>>(fixture, output, keepsGoldens: false)
{
#nullable disable // EF Core's own tests, copied with their order named, are written without annotations.
    // A first row taken with no ORDER BY is any row SQL likes, and SQLite promises no scan order, so here
    // the first row is named: by OrderID, the order EF Core's expected results come in. The in-process run
    // keeps EF Core's unordered form, which its clustered tables answer in key order.

    public override Task Client_projection_with_string_initialization_with_scalar_subquery(bool async)
        => AssertQuery(
            async,
            ss => ss.Set<Customer>()
                .Where(c => c.CustomerID.StartsWith("F"))
                .Select(c => new
                {
                    c.CustomerID,
                    Order = c.Orders.OrderBy(o => o.OrderID).FirstOrDefault(o => o.OrderID < 11000).OrderDate,
                    InterpolatedString = $"test{c.City}",
                    NonInterpolatedString = "test" + c.City,
                    Collection = new List<string>
                    {
                        $"{c.CustomerID}@test1.com",
                        $"{c.CustomerID}@test2.com",
                        $"{c.CustomerID}@test3.com",
                        $"{c.CustomerID}@test4.com"
                    }
                }),
            ss => ss.Set<Customer>()
                .Where(c => c.CustomerID.StartsWith("F"))
                .Select(c => new
                {
                    c.CustomerID,
                    Order = c.Orders.OrderBy(o => o.OrderID).FirstOrDefault(o => o.OrderID < 11000).MaybeScalar(e => e.OrderDate),
                    InterpolatedString = $"test{c.City}",
                    NonInterpolatedString = "test" + c.City,
                    Collection = new List<string>
                    {
                        $"{c.CustomerID}@test1.com",
                        $"{c.CustomerID}@test2.com",
                        $"{c.CustomerID}@test3.com",
                        $"{c.CustomerID}@test4.com"
                    }
                }),
            elementSorter: e => e.CustomerID,
            elementAsserter: (e, a) =>
            {
                AssertEqual(e.CustomerID, a.CustomerID);
                AssertEqual(e.Order, a.Order);
                AssertEqual(e.InterpolatedString, a.InterpolatedString);
                AssertEqual(e.NonInterpolatedString, a.NonInterpolatedString);
                AssertCollection(e.Collection, a.Collection, ordered: true);
            });

    // The filter runs in SQLite now that StartsWith is sent, as GLOB 'F*', and SQLite answers it from the
    // index on Orders.CustomerID: its first row is then FAMIA's order 10347, where a scan in key order
    // gives FOLKO's 10264. Both are a first row of the statement EF Core writes.
    public override Task Take_on_top_level_and_on_collection_projection_with_outer_apply(bool async)
        => AssertFirstOrDefault(
            async,
            ss =>
                ss.Set<Order>()
                    .Where(o => o.CustomerID.StartsWith("F"))
                    .OrderBy(o => o.OrderID)
                    .Select(o => new Order
                    {
                        OrderID = o.OrderID,
                        OrderDate = o.OrderDate,
                        OrderDetails = o.OrderDetails.Select(e => new OrderDetail
                            {
                                OrderID = e.OrderID,
                                Product = e.Product,
                                UnitPrice = e.UnitPrice
                            })
                            .OrderByDescending(e => e.OrderID)
                            .Skip(0)
                            .Take(10)
                            .ToList()
                    }));
#nullable restore
}
