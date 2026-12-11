using Xunit;

namespace Chalk.EntityFrameworkCore.Specification.Tests;

/// <summary>
/// What the suites expect where ChalkQL refuses a statement: a refusal that names the shape, never an internal
/// error and never an answer. A test that asserts one fails the day ChalkQL plans the statement, which is when it
/// should become an ordinary test again.
/// </summary>
internal static class ChalkRefusals
{
    public static async Task AssertRefused(Func<Task> query, string naming)
    {
        var refusal = await Assert.ThrowsAnyAsync<ChalkException>(query);
        Assert.Contains(naming, refusal.Message, StringComparison.Ordinal);
    }

    public static async Task AssertEfCoreRefuses(Func<Task> query, string naming)
    {
        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(query);
        Assert.Contains(naming, refusal.Message, StringComparison.Ordinal);
    }
}
