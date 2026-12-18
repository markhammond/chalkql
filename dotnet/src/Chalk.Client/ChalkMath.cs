using Chalk.Execution.Numeric;

namespace Chalk.Client;

/// <summary>
/// A double or a float rounded to a number of decimal digits on its exact value, as .NET 11's
/// <c>Math.Round</c> rounds it, on every runtime (D388). .NET 10 and earlier compute
/// <c>Round(value × 10ⁿ) / 10ⁿ</c>, whose scaling moves a value that lies just off a decimal boundary onto it
/// or across it: <c>Math.Round(655.925, 2, MidpointRounding.AwayFromZero)</c> is 655.93 there, where the double
/// is exactly 655.92499999999995… and rounds to 655.92, and <c>Math.Round(0.3, 1, MidpointRounding.ToZero)</c>
/// is 0.3, where the double is 0.29999999999999998… and truncates to 0.2.
/// </summary>
/// <remarks>
/// ChalkQL's <c>ROUND</c> and <c>TRUNCATE</c> round so on every runtime, and the EF Core provider puts these in
/// the place of <c>Math.Round</c> in a query (<c>UseChalkExactRounding</c>). A host may call them itself, in
/// LINQ or in a function it registers. They take what .NET 11's take: any digit count from 0, a count at or past
/// the type's precision leaving the value as it is, and NaN and the infinities as they are; a negative count
/// is refused, as there.
/// </remarks>
public static class ChalkMath
{
    /// <summary>
    /// Whether this runtime's own <c>Math.Round</c> rounds a double to digits on its exact value, as .NET 11 and
    /// later do. Asked once, of the runtime itself rather than its version number.
    /// </summary>
    public static bool RuntimeRoundsExactly { get; } =
        Math.Round(655.925, 2, MidpointRounding.AwayFromZero) == 655.92;

    /// <summary><paramref name="value"/> to <paramref name="digits"/> fractional digits, a midpoint to even.</summary>
    public static double Round(double value, int digits) => Round(value, digits, MidpointRounding.ToEven);

    /// <summary><paramref name="value"/> to <paramref name="digits"/> fractional digits, by <paramref name="mode"/>.</summary>
    public static double Round(double value, int digits, MidpointRounding mode)
    {
        Check(digits, mode);
        return ExactRounding.Round(value, digits, mode);
    }

    /// <summary><paramref name="value"/> to <paramref name="digits"/> fractional digits, a midpoint to even.</summary>
    public static float Round(float value, int digits) => Round(value, digits, MidpointRounding.ToEven);

    /// <summary><paramref name="value"/> to <paramref name="digits"/> fractional digits, by <paramref name="mode"/>.</summary>
    public static float Round(float value, int digits, MidpointRounding mode)
    {
        Check(digits, mode);
        return ExactRounding.Round(value, digits, mode);
    }

    private static void Check(int digits, MidpointRounding mode)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(digits);
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentException($"{mode} is not a MidpointRounding.", nameof(mode));
        }
    }
}
