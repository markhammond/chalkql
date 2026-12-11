using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.TestModels.Northwind;
using Microsoft.EntityFrameworkCore.TestUtilities;
using Microsoft.EntityFrameworkCore.TestUtilities.Xunit;
using Xunit.Abstractions;

namespace Chalk.EntityFrameworkCore.Specification.Tests.Query;

public class NorthwindSetOperationsQueryChalkTest : NorthwindSetOperationsQueryRelationalTestBase<NorthwindQueryChalkFixture<NoopModelCustomizer>>
{
    public NorthwindSetOperationsQueryChalkTest(NorthwindQueryChalkFixture<NoopModelCustomizer> fixture, ITestOutputHelper output)
        : base(fixture)
    {
        Fixture.TestSqlLoggerFactory.Clear();
        Fixture.TestSqlLoggerFactory.SetTestOutputHelper(output);
    }

    public override Task Client_eval_Union_FirstOrDefault(bool async)
        => ChalkRefusals.AssertEfCoreRefuses(() => base.Client_eval_Union_FirstOrDefault(async), "Unable to translate set operation after client projection has been applied");

    [ConditionalTheory(Skip = "ChalkQL sorts NULLs last in ascending order, as PostgreSQL does; the suite expects them first")]
    [MemberData(nameof(IsAsyncData))]
    public override Task Select_Union_different_fields_in_anonymous_with_subquery(bool async)
        => base.Select_Union_different_fields_in_anonymous_with_subquery(async);
}
