using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.TestModels.Northwind;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Microsoft.EntityFrameworkCore.TestUtilities.Xunit;
using Xunit.Abstractions;

namespace Chalk.EntityFrameworkCore.Specification.Tests.Query;

public class NorthwindDbFunctionsQueryChalkTest : NorthwindDbFunctionsQueryRelationalTestBase<NorthwindQueryChalkFixture<NoopModelCustomizer>>
{
    public NorthwindDbFunctionsQueryChalkTest(NorthwindQueryChalkFixture<NoopModelCustomizer> fixture, ITestOutputHelper output)
        : base(fixture)
    {
        Fixture.TestSqlLoggerFactory.Clear();
        Fixture.TestSqlLoggerFactory.SetTestOutputHelper(output);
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
