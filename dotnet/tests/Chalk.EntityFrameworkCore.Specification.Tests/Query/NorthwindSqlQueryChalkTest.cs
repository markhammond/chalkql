using System.Data.Common;
using Chalk.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.TestModels.Northwind;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Xunit.Abstractions;

namespace Chalk.EntityFrameworkCore.Specification.Tests.Query;

public class NorthwindSqlQueryChalkTest : NorthwindSqlQueryTestBase<NorthwindQueryChalkFixture<NoopModelCustomizer>>
{
    public NorthwindSqlQueryChalkTest(NorthwindQueryChalkFixture<NoopModelCustomizer> fixture, ITestOutputHelper output)
        : base(fixture)
    {
        Fixture.TestSqlLoggerFactory.Clear();
        Fixture.TestSqlLoggerFactory.SetTestOutputHelper(output);
    }

    protected override DbParameter CreateDbParameter(string name, object value)
        => new ChalkParameter { ParameterName = name, Value = value };
}
