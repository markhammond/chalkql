using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.TestModels.Northwind;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Microsoft.EntityFrameworkCore.TestUtilities.Xunit;
using Xunit.Abstractions;

namespace Chalk.EntityFrameworkCore.Specification.Tests.Query;

/// <summary>
/// EF Core's NorthwindGroupByQuery suite over ChalkQL, the base every run of it derives from. An override asserts a statement
/// ChalkQL or EF Core refuses, or skips a test naming its cause.
/// </summary>
public abstract class NorthwindGroupByQueryChalkTestBase<TFixture> : NorthwindGroupByQueryRelationalTestBase<TFixture>
    where TFixture : NorthwindQueryChalkFixture<NoopModelCustomizer>, new()
{
    protected NorthwindGroupByQueryChalkTestBase(TFixture fixture, ITestOutputHelper output, bool keepsGoldens)
        : base(fixture)
    {
        Fixture.TestSqlLoggerFactory.Clear();
        Fixture.TestSqlLoggerFactory.SetTestOutputHelper(output);
        SqlGoldens.Track(this, Fixture.TestSqlLoggerFactory, keepsGoldens);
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

/// <summary>The suite over the rows in process, which keeps the SQL goldens.</summary>
[SqlGoldens]
public class NorthwindGroupByQueryChalkTest(NorthwindQueryChalkFixture<NoopModelCustomizer> fixture, ITestOutputHelper output)
    : NorthwindGroupByQueryChalkTestBase<NorthwindQueryChalkFixture<NoopModelCustomizer>>(fixture, output, keepsGoldens: true);

/// <summary>The suite over the same rows in SQLite behind ChalkQL's ADO.NET source.</summary>
[SqlGoldens]
public class NorthwindGroupByQuerySqliteChalkTest(NorthwindQuerySqliteChalkFixture<NoopModelCustomizer> fixture, ITestOutputHelper output)
    : NorthwindGroupByQueryChalkTestBase<NorthwindQuerySqliteChalkFixture<NoopModelCustomizer>>(fixture, output, keepsGoldens: false);
