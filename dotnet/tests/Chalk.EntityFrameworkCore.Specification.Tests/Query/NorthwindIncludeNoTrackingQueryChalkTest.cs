using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.TestModels.Northwind;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Microsoft.EntityFrameworkCore.TestUtilities.Xunit;
using Xunit.Abstractions;

namespace Chalk.EntityFrameworkCore.Specification.Tests.Query;

public class NorthwindIncludeNoTrackingQueryChalkTest : NorthwindIncludeNoTrackingQueryTestBase<NorthwindQueryChalkFixture<NoopModelCustomizer>>
{
    public NorthwindIncludeNoTrackingQueryChalkTest(NorthwindQueryChalkFixture<NoopModelCustomizer> fixture, ITestOutputHelper output)
        : base(fixture)
    {
        Fixture.TestSqlLoggerFactory.Clear();
        Fixture.TestSqlLoggerFactory.SetTestOutputHelper(output);
    }

    public override Task Include_collection_with_last_no_orderby(bool async)
        => ChalkRefusals.AssertEfCoreRefuses(() => base.Include_collection_with_last_no_orderby(async), "Queries performing 'Last' operation must have a deterministic sort order");
}
