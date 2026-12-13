using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.TestModels.Northwind;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Xunit.Abstractions;

namespace Chalk.EntityFrameworkCore.Specification.Tests.Query;

/// <summary>
/// EF Core's NorthwindQueryFiltersQuery suite over ChalkQL, the base every run of it derives from. An override asserts a statement
/// ChalkQL or EF Core refuses, or skips a test naming its cause.
/// </summary>
public abstract class NorthwindQueryFiltersQueryChalkTestBase<TFixture> : NorthwindQueryFiltersQueryTestBase<TFixture>
    where TFixture : NorthwindQueryChalkFixture<NorthwindQueryFiltersCustomizer>, new()
{
    protected NorthwindQueryFiltersQueryChalkTestBase(TFixture fixture, ITestOutputHelper output, bool keepsGoldens)
        : base(fixture)
    {
        Fixture.TestSqlLoggerFactory.Clear();
        Fixture.TestSqlLoggerFactory.SetTestOutputHelper(output);
        SqlGoldens.Track(this, Fixture.TestSqlLoggerFactory, keepsGoldens);
    }
}

/// <summary>The suite over the rows in process, which keeps the SQL goldens.</summary>
[SqlGoldens]
public class NorthwindQueryFiltersQueryChalkTest(NorthwindQueryChalkFixture<NorthwindQueryFiltersCustomizer> fixture, ITestOutputHelper output)
    : NorthwindQueryFiltersQueryChalkTestBase<NorthwindQueryChalkFixture<NorthwindQueryFiltersCustomizer>>(fixture, output, keepsGoldens: true);

/// <summary>The suite over the same rows in SQLite behind ChalkQL's ADO.NET source.</summary>
[SqlGoldens]
public class NorthwindQueryFiltersQuerySqliteChalkTest(NorthwindQuerySqliteChalkFixture<NorthwindQueryFiltersCustomizer> fixture, ITestOutputHelper output)
    : NorthwindQueryFiltersQueryChalkTestBase<NorthwindQuerySqliteChalkFixture<NorthwindQueryFiltersCustomizer>>(fixture, output, keepsGoldens: false);
