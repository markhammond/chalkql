using System.Globalization;
using System.Text;
using Chalk.Catalog;
using Chalk.Ir;
using Chalk.Sources.Ado;
using Microsoft.Data.Sqlite;

namespace Chalk.EntityFrameworkCore.Specification.Tests;

/// <summary>
/// The same Northwind rows in a SQLite database, behind ChalkQL's ADO.NET source (design 83 §5): the suites' second
/// run, which measures pushdown as well as the provider. ChalkQL writes SQLite's dialect for what it pushes to the
/// database and runs the rest itself, and the answers must be the in-process run's.
/// </summary>
/// <remarks>
/// The tables are created from the in-process source's own descriptions, so the two copies cannot drift: the same
/// column names, the same types under the names ChalkQL's discovery reads back, the primary keys SQL Server's
/// Northwind is clustered on, and the indexes EF Core's model declares. The rows go in in key order, and the source is
/// registered by discovery, as a host registers a real database.
/// </remarks>
internal static class NorthwindSqlite
{
    /// <summary>The indexes EF Core's model declares, and one on each foreign key, as SQL Server's Northwind has.</summary>
    private static readonly (string Table, string Column)[] Indexes =
    [
        ("Customers", "City"), ("Customers", "CompanyName"), ("Customers", "PostalCode"), ("Customers", "Region"),
        ("Employees", "ReportsTo"), ("Orders", "CustomerID"), ("Orders", "EmployeeID"), ("Orders", "OrderDate"),
        ("Order Details", "ProductID"), ("Products", "ProductName"),
    ];

    /// <summary>One connection held for the process: a shared in-memory database lives while something holds it.</summary>
    private static readonly List<SqliteConnection> KeepAlive = [];

    public static AdoSource Build(string sourceId)
    {
        var rows = NorthwindTables.Data();
        var schema = NorthwindTables.Build("described", rows).DescribeSchema();
        var connectionString = $"Data Source=northwind-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var keepAlive = new SqliteConnection(connectionString);
        keepAlive.Open();
        KeepAlive.Add(keepAlive);

        using (var transaction = keepAlive.BeginTransaction())
        {
            foreach (var (name, tableRows) in rows.Tables())
            {
                var table = schema.FindTable(name) ?? throw new InvalidOperationException($"no table '{name}'");
                Execute(keepAlive, transaction, CreateTable(table));
                Insert(keepAlive, transaction, table, tableRows);
            }

            foreach (var (table, column) in Indexes)
            {
                Execute(keepAlive, transaction,
                    $"CREATE INDEX {Quote("ix_" + table.Replace(' ', '_') + "_" + column)} ON {Quote(table)} ({Quote(column)})");
            }

            transaction.Commit();
        }

        return new AdoSourceBuilder(sourceId, () => new SqliteConnection(connectionString))
            .Dialect(DialectProfiles.Sqlite)
            .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite, maxInList: 200))
            .RowCounts(AdoSourceBuilder.RowCountMode.Exact)
            .DiscoverTables()
            .Build();
    }

    private static string CreateTable(TableDescriptor table)
    {
        var sql = new StringBuilder("CREATE TABLE ").Append(Quote(table.Name)).Append(" (");
        for (var i = 0; i < table.Columns.Count; i++)
        {
            var column = table.Columns[i];
            sql.Append(i > 0 ? ", " : string.Empty)
                .Append(Quote(column.Name)).Append(' ').Append(SqlTypeOf(column.Type))
                .Append(column.Type.Nullable ? string.Empty : " NOT NULL");
        }

        if (table.UniqueKeys.Count > 0)
        {
            sql.Append(", PRIMARY KEY (")
                .Append(string.Join(", ", table.UniqueKeys[0].Columns.Select(c => Quote(table.Columns[c].Name))))
                .Append(')');
        }

        return sql.Append(')').ToString();
    }

    private static void Insert(SqliteConnection connection, SqliteTransaction transaction, TableDescriptor table, System.Collections.IEnumerable rows)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"INSERT INTO {Quote(table.Name)} VALUES ({string.Join(", ", table.Columns.Select((_, i) => "$p" + i))})";
        var parameters = table.Columns.Select((_, i) => command.Parameters.Add(new SqliteParameter("$p" + i, null))).ToArray();
        command.Prepare();

        System.Reflection.PropertyInfo[]? properties = null;
        foreach (var row in rows)
        {
            properties ??= table.Columns
                .Select(c => row.GetType().GetProperty(c.Name) ?? throw new InvalidOperationException($"no member '{c.Name}'"))
                .ToArray();
            for (var i = 0; i < properties.Length; i++)
            {
                parameters[i].Value = properties[i].GetValue(row) ?? DBNull.Value;
            }

            command.ExecuteNonQuery();
        }
    }

    /// <summary>The SQL type a column is declared with, under the name ChalkQL's discovery maps back to its type.</summary>
    private static string SqlTypeOf(ChalkType type) => type.Kind switch
    {
        TypeKind.Bool => "BOOLEAN",
        TypeKind.I8 => "TINYINT",
        TypeKind.I16 => "SMALLINT",
        TypeKind.I32 => "INTEGER",
        TypeKind.I64 => "BIGINT",
        TypeKind.Fp32 => "REAL",
        TypeKind.Fp64 => "DOUBLE",
        TypeKind.Decimal => string.Create(CultureInfo.InvariantCulture, $"DECIMAL({type.Precision},{type.Scale})"),
        TypeKind.String => "VARCHAR",
        TypeKind.Binary => "BLOB",
        TypeKind.Timestamp => string.Create(CultureInfo.InvariantCulture, $"TIMESTAMP({type.Precision})"),
        _ => throw new NotSupportedException($"no SQLite spelling for {type.Kind} in the Northwind tables."),
    };

    private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

    private static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
