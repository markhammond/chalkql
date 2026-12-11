using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.TestModels.Northwind;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Microsoft.EntityFrameworkCore.TestUtilities.Xunit;
using Xunit.Abstractions;

namespace Chalk.EntityFrameworkCore.Specification.Tests.Query;

public class NorthwindGroupByQueryChalkTest : NorthwindGroupByQueryRelationalTestBase<NorthwindQueryChalkFixture<NoopModelCustomizer>>
{
    public NorthwindGroupByQueryChalkTest(NorthwindQueryChalkFixture<NoopModelCustomizer> fixture, ITestOutputHelper output)
        : base(fixture)
    {
        Fixture.TestSqlLoggerFactory.Clear();
        Fixture.TestSqlLoggerFactory.SetTestOutputHelper(output);
    }

    public override Task Complex_query_with_groupBy_in_subquery4(bool async)
        => ChalkRefusals.AssertRefused(() => base.Complex_query_with_groupBy_in_subquery4(async), "a LATERAL sub-query that constrains");

    public override Task GroupBy_with_aggregate_containing_complex_where(bool async)
        => ChalkRefusals.AssertRefused(() => base.GroupBy_with_aggregate_containing_complex_where(async), "Aggregate expression is illegal in WHERE clause");

    public override Task GroupBy_aggregate_from_multiple_query_in_same_projection_2(bool async)
        => ChalkRefusals.AssertRefused(() => base.GroupBy_aggregate_from_multiple_query_in_same_projection_2(async), "an aggregate of an outer query's column inside a sub-query");

    public override Task AsEnumerable_in_subquery_for_GroupBy(bool async)
        => ChalkRefusals.AssertRefused(() => base.AsEnumerable_in_subquery_for_GroupBy(async), "a LATERAL sub-query that constrains");
}
