using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.TestModels.Northwind;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Xunit.Abstractions;

namespace Chalk.EntityFrameworkCore.Specification.Tests.Query;

/// <summary>
/// EF Core's NorthwindFunctionsQuery suite over ChalkQL, the base every run of it derives from. An override asserts a statement
/// ChalkQL or EF Core refuses, or skips a test naming its cause.
/// </summary>
public abstract class NorthwindFunctionsQueryChalkTestBase<TFixture> : NorthwindFunctionsQueryRelationalTestBase<TFixture>
    where TFixture : NorthwindQueryChalkFixture<NoopModelCustomizer>, new()
{
    protected NorthwindFunctionsQueryChalkTestBase(TFixture fixture, ITestOutputHelper output, bool keepsGoldens)
        : base(fixture)
    {
        Fixture.TestSqlLoggerFactory.Clear();
        Fixture.TestSqlLoggerFactory.SetTestOutputHelper(output);
        SqlGoldens.Track(this, Fixture.TestSqlLoggerFactory, keepsGoldens);
    }

    // A decimal's Math.Round to even, .NET's default, has no ChalkQL spelling: ChalkQL's ROUND takes a decimal's
    // midpoint away from zero (D388). It is not translated rather than answered otherwise, and inside a Sum it
    // cannot be left to the client (F350).
    public override Task Sum_over_round_works_correctly_in_projection(bool async)
        => AssertTranslationFailed(() => base.Sum_over_round_works_correctly_in_projection(async));

    public override Task Sum_over_round_works_correctly_in_projection_2(bool async)
        => AssertTranslationFailed(() => base.Sum_over_round_works_correctly_in_projection_2(async));
}

/// <summary>The suite over the rows in process, which keeps the SQL goldens.</summary>
[SqlGoldens]
public class NorthwindFunctionsQueryChalkTest(NorthwindQueryChalkFixture<NoopModelCustomizer> fixture, ITestOutputHelper output)
    : NorthwindFunctionsQueryChalkTestBase<NorthwindQueryChalkFixture<NoopModelCustomizer>>(fixture, output, keepsGoldens: true);

/// <summary>The suite over the same rows in SQLite behind ChalkQL's ADO.NET source.</summary>
[SqlGoldens]
public class NorthwindFunctionsQuerySqliteChalkTest(NorthwindQuerySqliteChalkFixture<NoopModelCustomizer> fixture, ITestOutputHelper output)
    : NorthwindFunctionsQueryChalkTestBase<NorthwindQuerySqliteChalkFixture<NoopModelCustomizer>>(fixture, output, keepsGoldens: false);
