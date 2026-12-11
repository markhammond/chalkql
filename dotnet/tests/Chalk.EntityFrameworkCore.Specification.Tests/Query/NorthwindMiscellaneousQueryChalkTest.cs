using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.TestModels.Northwind;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Microsoft.EntityFrameworkCore.TestUtilities.Xunit;
using Xunit.Abstractions;

namespace Chalk.EntityFrameworkCore.Specification.Tests.Query;

public class NorthwindMiscellaneousQueryChalkTest : NorthwindMiscellaneousQueryRelationalTestBase<NorthwindQueryChalkFixture<NoopModelCustomizer>>
{
    public NorthwindMiscellaneousQueryChalkTest(NorthwindQueryChalkFixture<NoopModelCustomizer> fixture, ITestOutputHelper output)
        : base(fixture)
    {
        Fixture.TestSqlLoggerFactory.Clear();
        Fixture.TestSqlLoggerFactory.SetTestOutputHelper(output);
    }

    [ConditionalTheory(Skip = "ChalkQL's sort is not stable (02-ir.md §4): a collection ordered by its parent only, whose elements tie on the sort key, leaves the sort in another order than the clustered one it arrived in")]
    [MemberData(nameof(IsAsyncData))]
    public override Task Projection_skip_collection_projection(bool async)
        => base.Projection_skip_collection_projection(async);

    [ConditionalTheory(Skip = "ChalkQL's sort is not stable (02-ir.md §4): a collection ordered by its parent only, whose elements tie on the sort key, leaves the sort in another order than the clustered one it arrived in")]
    [MemberData(nameof(IsAsyncData))]
    public override Task Projection_take_collection_projection(bool async)
        => base.Projection_take_collection_projection(async);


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

    [ConditionalTheory(Skip = "ChalkQL's sort is not stable (02-ir.md §4): a collection ordered by its parent only, whose elements tie on the sort key, leaves the sort in another order than the clustered one it arrived in")]
    [MemberData(nameof(IsAsyncData))]
    public override Task Projection_skip_take_collection_projection(bool async)
        => base.Projection_skip_take_collection_projection(async);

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
