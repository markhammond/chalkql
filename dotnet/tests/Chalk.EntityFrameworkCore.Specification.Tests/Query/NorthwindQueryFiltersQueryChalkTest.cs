using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.TestModels.Northwind;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Xunit.Abstractions;

namespace Chalk.EntityFrameworkCore.Specification.Tests.Query;

public class NorthwindQueryFiltersQueryChalkTest : NorthwindQueryFiltersQueryTestBase<NorthwindQueryChalkFixture<NorthwindQueryFiltersCustomizer>>
{
    public NorthwindQueryFiltersQueryChalkTest(NorthwindQueryChalkFixture<NorthwindQueryFiltersCustomizer> fixture, ITestOutputHelper output)
        : base(fixture)
    {
        Fixture.TestSqlLoggerFactory.Clear();
        Fixture.TestSqlLoggerFactory.SetTestOutputHelper(output);
    }
}
