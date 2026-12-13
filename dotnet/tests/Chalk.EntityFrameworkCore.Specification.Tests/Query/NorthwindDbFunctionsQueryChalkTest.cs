using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.TestModels.Northwind;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Microsoft.EntityFrameworkCore.TestUtilities.Xunit;
using Xunit.Abstractions;

namespace Chalk.EntityFrameworkCore.Specification.Tests.Query;

/// <summary>
/// EF Core's NorthwindDbFunctionsQuery suite over ChalkQL, the base every run of it derives from. An override asserts a statement
/// ChalkQL or EF Core refuses, or skips a test naming its cause.
/// </summary>
public abstract class NorthwindDbFunctionsQueryChalkTestBase<TFixture> : NorthwindDbFunctionsQueryRelationalTestBase<TFixture>
    where TFixture : NorthwindQueryChalkFixture<NoopModelCustomizer>, new()
{
    protected NorthwindDbFunctionsQueryChalkTestBase(TFixture fixture, ITestOutputHelper output, bool keepsGoldens)
        : base(fixture)
    {
        Fixture.TestSqlLoggerFactory.Clear();
        Fixture.TestSqlLoggerFactory.SetTestOutputHelper(output);
        SqlGoldens.Track(this, Fixture.TestSqlLoggerFactory, keepsGoldens);
    }

    // ChalkQL compares strings by code point and names no collations; these are what a host would write.
    protected override string CaseInsensitiveCollation => "NOCASE";

    protected override string CaseSensitiveCollation => "BINARY";

    public override Task Collate_case_insensitive(bool async)
        => ChalkRefusals.AssertRefused(() => base.Collate_case_insensitive(async), "'COLLATE' is a reserved word");

    public override Task Like_identity(bool async)
        => ChalkRefusals.AssertRefused(() => base.Like_identity(async), "LIKE with a pattern that is neither a literal nor a parameter");

    [ConditionalTheory(Skip = "ChalkQL's LIKE compares case-sensitively, as PostgreSQL's does; the suite expects SQL Server's case-insensitive match")]
    [MemberData(nameof(IsAsyncData))]
    public override Task Like_literal(bool async)
        => base.Like_literal(async);

    public override Task Collate_case_sensitive(bool async)
        => ChalkRefusals.AssertRefused(() => base.Collate_case_sensitive(async), "'COLLATE' is a reserved word");

    public override Task Collate_case_sensitive_constant(bool async)
        => ChalkRefusals.AssertRefused(() => base.Collate_case_sensitive_constant(async), "'COLLATE' is a reserved word");
}

/// <summary>The suite over the rows in process, which keeps the SQL goldens.</summary>
[SqlGoldens]
public class NorthwindDbFunctionsQueryChalkTest(NorthwindQueryChalkFixture<NoopModelCustomizer> fixture, ITestOutputHelper output)
    : NorthwindDbFunctionsQueryChalkTestBase<NorthwindQueryChalkFixture<NoopModelCustomizer>>(fixture, output, keepsGoldens: true);

/// <summary>The suite over the same rows in SQLite behind ChalkQL's ADO.NET source.</summary>
[SqlGoldens]
public class NorthwindDbFunctionsQuerySqliteChalkTest(NorthwindQuerySqliteChalkFixture<NoopModelCustomizer> fixture, ITestOutputHelper output)
    : NorthwindDbFunctionsQueryChalkTestBase<NorthwindQuerySqliteChalkFixture<NoopModelCustomizer>>(fixture, output, keepsGoldens: false);
