using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.TestModels.Northwind;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Microsoft.EntityFrameworkCore.TestUtilities.Xunit;
using Xunit.Abstractions;

namespace Chalk.EntityFrameworkCore.Specification.Tests.Query;

public class NorthwindSelectQueryChalkTest : NorthwindSelectQueryRelationalTestBase<NorthwindQueryChalkFixture<NoopModelCustomizer>>
{
    public NorthwindSelectQueryChalkTest(NorthwindQueryChalkFixture<NoopModelCustomizer> fixture, ITestOutputHelper output)
        : base(fixture)
    {
        Fixture.TestSqlLoggerFactory.Clear();
        Fixture.TestSqlLoggerFactory.SetTestOutputHelper(output);
    }

    [ConditionalTheory(Skip = "SQL leaves tied rows in no order: the suite expects the order its data holds them in")]
    [MemberData(nameof(IsAsyncData))]
    public override Task Reverse_after_orderBy_and_take(bool async)
        => base.Reverse_after_orderBy_and_take(async);

    public override Task Projection_when_arithmetic_mixed_subqueries(bool async)
        => ChalkRefusals.AssertRefused(() => base.Projection_when_arithmetic_mixed_subqueries(async), "function ^ (BITXOR) is not supported");

    public override Task SelectMany_with_collection_being_correlated_subquery_which_references_non_mapped_properties_from_inner_and_outer_entity(bool async)
        => ChalkRefusals.AssertEfCoreRefuses(() => base.SelectMany_with_collection_being_correlated_subquery_which_references_non_mapped_properties_from_inner_and_outer_entity(async), "failed. Either the query source is not an entity type");

    public override Task SelectMany_with_collection_being_correlated_subquery_which_references_inner_and_outer_entity(bool async)
        => ChalkRefusals.AssertRefused(() => base.SelectMany_with_collection_being_correlated_subquery_which_references_inner_and_outer_entity(async), "correlated subquery could not be decorrelated");

    public override Task Set_operation_in_pending_collection(bool async)
        => ChalkRefusals.AssertRefused(() => base.Set_operation_in_pending_collection(async), "a LATERAL sub-query that constrains");

    [ConditionalTheory(Skip = "A first row taken with no order is any row in SQL: the suite expects the row its data holds first")]
    [MemberData(nameof(IsAsyncData))]
    public override Task Client_projection_with_string_initialization_with_scalar_subquery(bool async)
        => base.Client_projection_with_string_initialization_with_scalar_subquery(async);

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
}
