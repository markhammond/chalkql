using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.TestModels.Northwind;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Microsoft.EntityFrameworkCore.TestUtilities.Xunit;
using Xunit.Abstractions;

namespace Chalk.EntityFrameworkCore.Specification.Tests.Query;

/// <summary>
/// EF Core's NorthwindAggregateOperatorsQuery suite over ChalkQL, the base every run of it derives from. An override asserts a statement
/// ChalkQL or EF Core refuses, or skips a test naming its cause.
/// </summary>
public abstract class NorthwindAggregateOperatorsQueryChalkTestBase<TFixture> : NorthwindAggregateOperatorsQueryRelationalTestBase<TFixture>
    where TFixture : NorthwindQueryChalkFixture<NoopModelCustomizer>, new()
{
    protected NorthwindAggregateOperatorsQueryChalkTestBase(TFixture fixture, ITestOutputHelper output, bool keepsGoldens)
        : base(fixture)
    {
        Fixture.TestSqlLoggerFactory.Clear();
        Fixture.TestSqlLoggerFactory.SetTestOutputHelper(output);
        SqlGoldens.Track(this, Fixture.TestSqlLoggerFactory, keepsGoldens);
    }

    protected override void ClearLog() => Fixture.TestSqlLoggerFactory.Clear();


    [ConditionalTheory(Skip = "CAST(REAL AS DECIMAL) keeps the REAL's binary value, as SQL does, where .NET rounds a float to seven digits first")]
    [MemberData(nameof(IsAsyncData))]
    public override Task Type_casting_inside_sum(bool async)
        => base.Type_casting_inside_sum(async);


    public override Task Multiple_collection_navigation_with_FirstOrDefault_chained(bool async)
        => ChalkRefusals.AssertRefused(() => base.Multiple_collection_navigation_with_FirstOrDefault_chained(async), "a LATERAL sub-query that constrains");


    [ConditionalTheory(Skip = "Averages of DOUBLE values cast to DECIMAL(28, 10) differ from .NET's in the tenth decimal place")]
    [MemberData(nameof(IsAsyncData))]
    public override Task Average_over_nested_subquery(bool async)
        => base.Average_over_nested_subquery(async);

    public override Task Contains_with_local_tuple_array_closure(bool async)
        => AssertTranslationFailed(() => base.Contains_with_local_tuple_array_closure(async));

    public override Task Contains_with_local_anonymous_type_array_closure(bool async)
        => AssertTranslationFailed(() => base.Contains_with_local_anonymous_type_array_closure(async));
}

/// <summary>The suite over the rows in process, which keeps the SQL goldens.</summary>
[SqlGoldens]
public class NorthwindAggregateOperatorsQueryChalkTest(NorthwindQueryChalkFixture<NoopModelCustomizer> fixture, ITestOutputHelper output)
    : NorthwindAggregateOperatorsQueryChalkTestBase<NorthwindQueryChalkFixture<NoopModelCustomizer>>(fixture, output, keepsGoldens: true);
