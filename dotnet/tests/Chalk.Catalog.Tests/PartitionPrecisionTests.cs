using Chalk.Ir;

namespace Chalk.Catalog.Tests;

/// <summary>
/// F330: a partitioned table is at least as fine as each of its partitions. Discovery types DuckDB's
/// and PostgreSQL's timestamps at their microseconds, and an in-process or SQLite partition beside
/// them keeps 100 ns: the planner widens a coarser partition to the table's type, which is exact, and
/// registration refuses a partition finer than its table, which would have to be truncated.
/// </summary>
public sealed class PartitionPrecisionTests
{
    [Fact]
    public void A_partitioned_table_as_fine_as_its_finest_partition_is_accepted()
    {
        CatalogValidator.Validate(Catalog(tablePrecision: 9));
    }

    [Fact]
    public void A_partition_finer_than_its_table_is_refused_naming_both()
    {
        var error = Assert.Throws<CatalogValidationException>(() => CatalogValidator.Validate(Catalog(tablePrecision: 6)));

        Assert.Equal(ChalkErrorCodes.InvalidPartitioning, error.Code);
        Assert.Contains("partition 'poco.bars' column 'ts'", error.Message, StringComparison.Ordinal);
        Assert.Contains("finer than the partitioned table's 'ts'", error.Message, StringComparison.Ordinal);
        Assert.Contains("at least as fine as every partition's", error.Message, StringComparison.Ordinal);
    }

    private static CatalogContext Catalog(int tablePrecision) => new()
    {
        ContextId = "partitions",
        Epoch = 1,
        Schemas =
        [
            Source("duck", precision: 6),
            Source("poco", precision: 9),
            new SchemaDescriptor
            {
                SourceId = "federated",
                Name = "federated",
                Kind = SourceKind.Local,
                Tables =
                [
                    new TableDescriptor
                    {
                        Name = "all_bars",
                        RowCount = 2,
                        Columns = Columns(tablePrecision),
                        Partitioning = new PartitioningDescriptor
                        {
                            PartitionColumn = 0,
                            Partitions =
                            [
                                new PartitionDescriptor { Schema = "duck", Table = "bars", Value = "A", HasValue = true },
                                new PartitionDescriptor { Schema = "poco", Table = "bars", Value = "B", HasValue = true },
                            ],
                        },
                    },
                ],
            },
        ],
    };

    private static SchemaDescriptor Source(string name, int precision) => new()
    {
        SourceId = name,
        Name = name,
        Kind = SourceKind.Local,
        Tables = [new TableDescriptor { Name = "bars", RowCount = 1, Columns = Columns(precision) }],
    };

    private static IReadOnlyList<ColumnDescriptor> Columns(int precision) =>
    [
        new ColumnDescriptor { Name = "symbol", Type = ChalkType.String() },
        new ColumnDescriptor { Name = "ts", Type = ChalkType.Timestamp(precision) },
    ];
}
