using Apache.Arrow;
using Chalk.Catalog;
using Chalk.Ir;

namespace Chalk.Sources.Ado.Tests;

/// <summary>
/// <see cref="AdoProviderTraits.WholeDecimalsAsIntegers"/>: a provider that reports an integer as a
/// <c>decimal</c>, as ODP.NET does an Oracle <c>COUNT</c>, <c>SUM</c> or <c>NUMBER(19)</c>, is read
/// into a declared integer column, checked, when it says so; otherwise the decimal is the contract
/// error it always was.
/// </summary>
public sealed class WholeDecimalsTests
{
    private static readonly IReadOnlyList<ColumnDescriptor> Columns =
    [
        new() { Name = "id", Type = ChalkType.Int64() },
        new() { Name = "v", Type = ChalkType.Int64() },
    ];

    private static readonly AdoProviderTraits Declared = new() { WholeDecimalsAsIntegers = true };

    /// <summary>The host's path: a query whose integers arrive as decimals is read as the integers they are.</summary>
    [Fact]
    public async Task Whole_decimals_are_read_as_the_declared_integers()
    {
        var provider = new FakeProvider { Rows = [[1m, 42m], [2m, -7m], [3m, 9_223_372_036_854_775_807m]] };

        var rows = await ReadAsync(provider, Declared);

        Assert.Equal([(1L, 42L), (2L, -7L), (3L, long.MaxValue)], rows);
    }

    /// <summary>A value with a fraction is not an integer, and fails the scan naming the column and the value.</summary>
    [Fact]
    public async Task A_decimal_with_a_fraction_fails_naming_the_column_and_the_value()
    {
        var provider = new FakeProvider { Rows = [[1m, 1.5m]] };

        var failure = await Assert.ThrowsAsync<SourceContractException>(() => ReadAsync(provider, Declared));

        Assert.Contains("'v'", failure.Message, StringComparison.Ordinal);
        Assert.Contains("1.5", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>A whole number the declared integer can't hold fails the same way, rather than wrapping.</summary>
    [Fact]
    public async Task A_decimal_past_the_integers_range_fails_naming_the_column_and_the_value()
    {
        var provider = new FakeProvider { Rows = [[1m, 9_223_372_036_854_775_808m]] };

        var failure = await Assert.ThrowsAsync<SourceContractException>(() => ReadAsync(provider, Declared));

        Assert.Contains("9223372036854775808", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>Undeclared, a decimal in an integer column is the contract error it always was.</summary>
    [Fact]
    public async Task Undeclared_a_decimal_in_an_integer_column_is_a_contract_error()
    {
        var provider = new FakeProvider { Rows = [[1m, 42m]] };

        var failure = await Assert.ThrowsAsync<SourceContractException>(() => ReadAsync(provider, traits: null));

        Assert.Contains("produced a Decimal", failure.Message, StringComparison.Ordinal);
    }

    private static async Task<List<(long Id, long V)>> ReadAsync(FakeProvider provider, AdoProviderTraits? traits)
    {
        var builder = new AdoSourceBuilder("fake", provider.Connect, "main").Dialect(DialectProfiles.Ansi);
        if (traits is not null)
        {
            builder.Provider(traits);
        }

        var source = builder.AddTable("t", Columns).Build();
        var request = new RemoteQueryRequest
        {
            QueryText = "SELECT id, v FROM t",
            PushedPlan = new Rel(),
            Parameters = [],
            ParameterTypes = [],
            OutputSchema = ArrowTypeMapping.ToArrowSchema(Columns),
            BatchSize = 4,
        };

        using var arena = new ExecutionArena();
        var rows = new List<(long, long)>();
        await foreach (var batch in source.ExecuteQueryAsync(
            request, new ScanContext { Stats = new ExecutionStats(), Arena = arena }, TestContext.Current.CancellationToken))
        {
            using (batch)
            {
                var ids = (Int64Array)batch.Column(0);
                var values = (Int64Array)batch.Column(1);
                for (var i = 0; i < batch.Length; i++)
                {
                    rows.Add((ids.GetValue(i)!.Value, values.GetValue(i)!.Value));
                }
            }
        }

        return rows;
    }
}
