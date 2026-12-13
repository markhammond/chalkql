using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.TestModels.Northwind;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Microsoft.EntityFrameworkCore.TestUtilities.Xunit;
using Xunit.Abstractions;

namespace Chalk.EntityFrameworkCore.Specification.Tests.Query;

/// <summary>
/// EF Core's NorthwindMiscellaneousQuery suite over ChalkQL, the base every run of it derives from. An override asserts a statement
/// ChalkQL or EF Core refuses, or skips a test naming its cause.
/// </summary>
public abstract class NorthwindMiscellaneousQueryChalkTestBase<TFixture> : NorthwindMiscellaneousQueryRelationalTestBase<TFixture>
    where TFixture : NorthwindQueryChalkFixture<NoopModelCustomizer>, new()
{
    protected NorthwindMiscellaneousQueryChalkTestBase(TFixture fixture, ITestOutputHelper output, bool keepsGoldens)
        : base(fixture)
    {
        Fixture.TestSqlLoggerFactory.Clear();
        Fixture.TestSqlLoggerFactory.SetTestOutputHelper(output);
        SqlGoldens.Track(this, Fixture.TestSqlLoggerFactory, keepsGoldens);
    }




    public override Task Max_on_empty_sequence_throws(bool async)
        => ChalkRefusals.AssertEfCoreRefuses(() => base.Max_on_empty_sequence_throws(async), "Nullable object must have a value.");

    [ConditionalTheory(Skip = "ChalkQL sorts NULLs last in ascending order, as PostgreSQL does: the customer with no orders sorts last, where the suite expects it first")]
    [MemberData(nameof(IsAsyncData))]
    public override Task Entity_equality_orderby_subquery(bool async)
        => base.Entity_equality_orderby_subquery(async);

    public override Task Client_code_using_instance_method_throws(bool async)
        => ChalkRefusals.AssertEfCoreRefuses(() => base.Client_code_using_instance_method_throws(async), "The client projection contains a reference to a constant expression");

    public override Task Complex_nested_query_doesnt_try_binding_to_grandparent_when_parent_returns_complex_result(bool async)
        => ChalkRefusals.AssertRefused(() => base.Complex_nested_query_doesnt_try_binding_to_grandparent_when_parent_returns_complex_result(async), "a LATERAL sub-query that constrains");

    public override Task Select_expression_datetime_add_month(bool async)
        => ChalkRefusals.AssertRefused(() => base.Select_expression_datetime_add_month(async), "month arithmetic is not implemented");

    public override Task Select_expression_date_add_year(bool async)
        => ChalkRefusals.AssertRefused(() => base.Select_expression_date_add_year(async), "month arithmetic is not implemented");

    public override Task Subquery_with_navigation_inside_inline_collection(bool async)
        => ChalkRefusals.AssertRefused(() => base.Subquery_with_navigation_inside_inline_collection(async), "correlated subquery could not be decorrelated");


    public override Task Client_code_using_instance_in_anonymous_type(bool async)
        => ChalkRefusals.AssertEfCoreRefuses(() => base.Client_code_using_instance_in_anonymous_type(async), "The client projection contains a reference to a constant expression");


    public override Task Collection_navigation_equal_to_null_for_subquery_using_ElementAtOrDefault_parameter(bool async)
        => ChalkRefusals.AssertRefused(() => base.Collection_navigation_equal_to_null_for_subquery_using_ElementAtOrDefault_parameter(async), "correlated subquery could not be decorrelated");

    [ConditionalTheory(Skip = "The test creates a store of its own, and ChalkQL has no schema to create: its tables are its sources' own")]
    [MemberData(nameof(IsAsyncData))]
    public override Task Throws_on_concurrent_query_list(bool async)
        => base.Throws_on_concurrent_query_list(async);

    [ConditionalTheory(Skip = "The test creates a store of its own, and ChalkQL has no schema to create: its tables are its sources' own")]
    [MemberData(nameof(IsAsyncData))]
    public override Task Throws_on_concurrent_query_first(bool async)
        => base.Throws_on_concurrent_query_first(async);

    public override Task Client_code_using_instance_in_static_method(bool async)
        => ChalkRefusals.AssertEfCoreRefuses(() => base.Client_code_using_instance_in_static_method(async), "The client projection contains a reference to a constant expression");

    public override Task Entity_equality_through_subquery_composite_key(bool async)
        => ChalkRefusals.AssertEfCoreRefuses(() => base.Entity_equality_through_subquery_composite_key(async), "Cannot translate '==' on a subquery expression of entity type");

    public override Task Where_nanosecond_and_microsecond_component(bool async)
        => AssertTranslationFailed(() => base.Where_nanosecond_and_microsecond_component(async));

    public override Task Client_code_unknown_method(bool async)
        => AssertTranslationFailed(() => base.Client_code_unknown_method(async));

    public override Task Query_expression_with_to_string_and_contains(bool async)
        => AssertTranslationFailed(() => base.Query_expression_with_to_string_and_contains(async));
}

/// <summary>The suite over the rows in process, which keeps the SQL goldens.</summary>
[SqlGoldens]
public class NorthwindMiscellaneousQueryChalkTest(NorthwindQueryChalkFixture<NoopModelCustomizer> fixture, ITestOutputHelper output)
    : NorthwindMiscellaneousQueryChalkTestBase<NorthwindQueryChalkFixture<NoopModelCustomizer>>(fixture, output, keepsGoldens: true);

/// <summary>The suite over the same rows in SQLite behind ChalkQL's ADO.NET source.</summary>
[SqlGoldens]
public class NorthwindMiscellaneousQuerySqliteChalkTest(NorthwindQuerySqliteChalkFixture<NoopModelCustomizer> fixture, ITestOutputHelper output)
    : NorthwindMiscellaneousQueryChalkTestBase<NorthwindQuerySqliteChalkFixture<NoopModelCustomizer>>(fixture, output, keepsGoldens: false)
{
#nullable disable // EF Core's own tests, copied with their order named, are written without annotations.
    // A first row taken with no ORDER BY is any row SQL likes, and SQLite promises no scan order, so here
    // the first row is named: by OrderID, the order EF Core's expected results come in. The in-process run
    // keeps EF Core's unordered form, which its clustered tables answer in key order.

    public override Task First_on_collection_in_projection(bool async)
        => AssertQuery(
            async,
            ss => ss.Set<Customer>().Where(c => c.CustomerID.StartsWith("F")).OrderBy(c => c.CustomerID)
                .Select(c => new
                {
                    c.CustomerID,
                    OrderDate = c.Orders.Any() ? c.Orders.OrderBy(o => o.OrderID).First().OrderDate : default
                }),
            assertOrder: true,
            elementAsserter: (e, a) =>
            {
                Assert.Equal(e.CustomerID, a.CustomerID);
                Assert.Equal(e.OrderDate, a.OrderDate);
            });

    public override Task FirstOrDefault_with_predicate_nested(bool async)
        => AssertQuery(
            async,
            ss => ss.Set<Customer>().Where(c => c.CustomerID.StartsWith("F")).OrderBy(c => c.CustomerID)
                .Select(x => new TestDto
                {
                    CustomerID = x.CustomerID,
                    OrderDate = x.Orders.OrderBy(o => o.OrderID).FirstOrDefault(t => t.OrderID == t.OrderID).OrderDate
                }),
            ss => ss.Set<Customer>().Where(c => c.CustomerID.StartsWith("F")).OrderBy(c => c.CustomerID)
                .Select(x => new TestDto
                {
                    CustomerID = x.CustomerID,
                    OrderDate = x.Orders.OrderBy(o => o.OrderID)
                        .FirstOrDefault(t => t.OrderID == t.OrderID)
                        .MaybeScalar(e => e.OrderDate)
                }),
            assertOrder: true,
            elementAsserter: (e, a) =>
            {
                Assert.Equal(e.CustomerID, a.CustomerID);
                Assert.Equal(e.OrderDate, a.OrderDate);
            });
#nullable restore
}
