using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.TestModels.Northwind;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Microsoft.EntityFrameworkCore.TestUtilities.Xunit;
using Xunit.Abstractions;

namespace Chalk.EntityFrameworkCore.Specification.Tests.Query;

public class NorthwindSplitIncludeNoTrackingQueryChalkTest : NorthwindSplitIncludeNoTrackingQueryTestBase<NorthwindQueryChalkFixture<NoopModelCustomizer>>
{
    public NorthwindSplitIncludeNoTrackingQueryChalkTest(NorthwindQueryChalkFixture<NoopModelCustomizer> fixture, ITestOutputHelper output)
        : base(fixture)
    {
        Fixture.TestSqlLoggerFactory.Clear();
        Fixture.TestSqlLoggerFactory.SetTestOutputHelper(output);
    }

    [ConditionalTheory(Skip = "F312 (c): Calcite's field trimmer fails on a derived table trimmed to no columns, refused with Calcite's message")]
    [MemberData(nameof(IsAsyncData))]
    public override Task Include_collection_GroupBy_Select(bool async)
        => base.Include_collection_GroupBy_Select(async);
}
