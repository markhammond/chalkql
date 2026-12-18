using Chalk.Client;

namespace Chalk.Integration.Tests;

/// <summary>
/// <see cref="ChalkMath"/>: a double or a float rounded to digits on its exact value, as .NET 11's <c>Math.Round</c>
/// rounds it, on any runtime (D388). .NET 10 scales by a power of ten first.
/// </summary>
public sealed class ChalkMathTests
{
    [Fact]
    public void The_runtime_is_asked_whether_it_rounds_exactly()
    {
        Assert.Equal(Environment.Version.Major >= 11, ChalkMath.RuntimeRoundsExactly);
        if (!ChalkMath.RuntimeRoundsExactly)
        {
            // What .NET 10 answers, which ChalkMath does not.
            Assert.Equal(655.93, Math.Round(655.925, 2, MidpointRounding.AwayFromZero));
            Assert.Equal(0.2, Math.Round(0.15, 1));
            Assert.Equal(0.3, Math.Round(0.3, 1, MidpointRounding.ToZero));
        }
    }

    [Fact]
    public void A_double_rounds_on_its_exact_value_in_every_mode()
    {
        // 655.925 is 655.92499999999995…, 0.15 is 0.14999999999999999…, 0.3 is 0.29999999999999998…, and -0.45
        // is -0.45000000000000001….
        Assert.Equal(655.92, ChalkMath.Round(655.925, 2, MidpointRounding.AwayFromZero));
        Assert.Equal(655.93, ChalkMath.Round(655.935, 2, MidpointRounding.AwayFromZero));
        Assert.Equal(0.1, ChalkMath.Round(0.15, 1));
        Assert.Equal(-0.5, ChalkMath.Round(-0.45, 1));
        Assert.Equal(0.2, ChalkMath.Round(0.3, 1, MidpointRounding.ToZero));
        Assert.Equal(0.3, ChalkMath.Round(0.3, 1, MidpointRounding.ToPositiveInfinity));
        Assert.Equal(0.12, ChalkMath.Round(0.125, 2));
        Assert.Equal(0.13, ChalkMath.Round(0.125, 2, MidpointRounding.AwayFromZero));
    }

    [Fact]
    public void Its_answers_are_dotnet_11s()
    {
        Assert.Equal(655.92, ChalkMath.Round(655.925, 2, MidpointRounding.AwayFromZero));
        Assert.Equal(1111111111111111.5, ChalkMath.Round(1111111111111111.5, 1, MidpointRounding.AwayFromZero));
        Assert.Equal(1.5, ChalkMath.Round(1.5, 16, MidpointRounding.ToEven));
        Assert.Equal(0.1, ChalkMath.Round(0.1, 1000));
        Assert.True(double.IsNaN(ChalkMath.Round(double.NaN, 2)));
        Assert.Equal(double.NegativeInfinity, ChalkMath.Round(double.NegativeInfinity, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => ChalkMath.Round(1.5, -1));
        Assert.Throws<ArgumentException>(() => ChalkMath.Round(1.5, 1, (MidpointRounding)42));
    }

    [Fact]
    public void A_float_rounds_on_its_exact_value()
    {
        // 0.15f is 0.15000000596…, above the midpoint, and 0.45f is 0.44999998808…, below it.
        Assert.Equal(0.2f, ChalkMath.Round(0.15f, 1));
        Assert.Equal(0.4f, ChalkMath.Round(0.45f, 1, MidpointRounding.AwayFromZero));
        Assert.Equal(1.5f, ChalkMath.Round(1.5f, 9));
        Assert.Throws<ArgumentOutOfRangeException>(() => ChalkMath.Round(1.5f, -1));
    }
}
