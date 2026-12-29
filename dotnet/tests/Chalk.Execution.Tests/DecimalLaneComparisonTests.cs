using System.Globalization;
using Chalk.Execution.Numeric;

namespace Chalk.Execution.Tests;

/// <summary>
/// Two DECIMAL lanes of different scales, compared exactly (F511). A shared scale would need more than 38
/// digits for the pairs here, so one of the two would be rounded to it.
/// </summary>
public sealed class DecimalLaneComparisonTests
{
    [Theory]
    [InlineData("0.6", 18, "1", 0, -1)]
    [InlineData("1", 18, "1", 0, 0)]
    [InlineData("1.000000000000000001", 18, "1", 0, 1)]
    [InlineData("0.999999999999999999", 18, "1", 0, -1)]
    [InlineData("-0.6", 18, "-1", 0, 1)]
    [InlineData("-1.000000000000000001", 18, "-1", 0, -1)]
    [InlineData("-0.4", 18, "0", 0, -1)]
    [InlineData("0.4", 18, "0", 0, 1)]
    [InlineData("0", 18, "0", 0, 0)]
    [InlineData("100.00", 2, "100.0000000000000000000000000000000050", 34, -1)]
    [InlineData("99999999999999999999.999999999999999999", 18, "99999999999999999999999999999999999999", 0, -1)]
    [InlineData("-99999999999999999999.999999999999999999", 18, "-99999999999999999999999999999999999999", 0, 1)]
    [InlineData("0.99999999999999999999999999999999999999", 38, "1", 0, -1)]
    [InlineData("-0.00000000000000000000000000000000000001", 38, "0", 0, -1)]
    [InlineData("0.5", 38, "99999999999999999999999999999999999999", 0, -1)]
    public void The_finer_side_is_not_rounded(string finer, int finerScale, string coarser, int coarserScale, int order)
    {
        if (finerScale < coarserScale)
        {
            (finer, finerScale, coarser, coarserScale, order) = (coarser, coarserScale, finer, finerScale, -order);
        }

        Span<byte> left = stackalloc byte[16];
        Span<byte> right = stackalloc byte[16];
        Decimals.WriteUnscaled(left, Unscaled(finer, finerScale));
        Decimals.WriteUnscaled(right, Unscaled(coarser, coarserScale));

        Assert.Equal(order, Math.Sign(Decimals.CompareFiner(left, right, Decimals.Pow10(finerScale - coarserScale))));
    }

    /// <summary>A number's digits at a scale, past what a .NET decimal holds.</summary>
    private static Int128 Unscaled(string text, int scale)
    {
        var point = text.IndexOf('.', StringComparison.Ordinal);
        var places = point < 0 ? 0 : text.Length - point - 1;
        return Int128.Parse(text.Replace(".", string.Empty, StringComparison.Ordinal), CultureInfo.InvariantCulture)
            * Decimals.Pow10(scale - places);
    }
}
