using System.Data.Common;

namespace Chalk.Data;

/// <summary>
/// ChalkQL's ADO.NET provider factory, for <see cref="DbProviderFactories"/>: register it with
/// <c>DbProviderFactories.RegisterFactory("ChalkQL", ChalkProviderFactory.Instance)</c>.
/// </summary>
/// <remarks>
/// A connection the factory makes has no data source until its connection string names one registered
/// with <see cref="ChalkDataSource.Register(string, ChalkDataSource)"/>, since an engine is built in
/// code, not described by a string.
/// </remarks>
public sealed class ChalkProviderFactory : DbProviderFactory
{
    public static readonly ChalkProviderFactory Instance = new();

    private ChalkProviderFactory()
    {
    }

    public override bool CanCreateDataAdapter => true;

    public override bool CanCreateCommandBuilder => false;

    public override bool CanCreateDataSourceEnumerator => false;

    public override bool CanCreateBatch => false;

    public override DbConnection CreateConnection() => new ChalkConnection();

    public override DbCommand CreateCommand() => new ChalkCommand();

    public override DbParameter CreateParameter() => new ChalkParameter();

    public override DbConnectionStringBuilder CreateConnectionStringBuilder() => new ChalkConnectionStringBuilder();

    public override DbDataAdapter CreateDataAdapter() => new ChalkDataAdapter();

    /// <summary>The data source registered under the name <paramref name="connectionString"/> gives.</summary>
    public override DbDataSource CreateDataSource(string connectionString)
    {
        var name = new ChalkConnectionStringBuilder(connectionString).DataSource;
        if (string.IsNullOrEmpty(name))
        {
            throw new ArgumentException(
                "The connection string names no data source. Give one as Data Source=name, the name it "
                + "was registered under with ChalkDataSource.Register.",
                nameof(connectionString));
        }

        return ChalkDataSource.Find(name)
            ?? throw new ArgumentException(
                $"No ChalkQL data source is registered as '{name}'. Register one with "
                + "ChalkDataSource.Register first.",
                nameof(connectionString));
    }
}
