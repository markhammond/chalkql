using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.TestModels.Northwind;
using Microsoft.EntityFrameworkCore.TestUtilities;

namespace Chalk.EntityFrameworkCore.Specification.Tests.Query;

/// <summary>The Northwind query suites' fixture over ChalkQL, the rows in process.</summary>
public class NorthwindQueryChalkFixture<TModelCustomizer> : NorthwindQueryRelationalFixture<TModelCustomizer>
    where TModelCustomizer : ITestModelCustomizer, new()
{
    protected override ITestStoreFactory TestStoreFactory => ChalkNorthwindTestStoreFactory.InProcess;

    protected override Type ContextType => typeof(NorthwindChalkContext);
}

/// <summary>The same fixture, the rows in SQLite behind ChalkQL's ADO.NET source.</summary>
public class NorthwindQuerySqliteChalkFixture<TModelCustomizer> : NorthwindQueryChalkFixture<TModelCustomizer>
    where TModelCustomizer : ITestModelCustomizer, new()
{
    protected override ITestStoreFactory TestStoreFactory => ChalkNorthwindTestStoreFactory.Sqlite;
}

/// <summary>
/// The relational Northwind model, with its one raw query written with double quotes: the relational context
/// writes SQL Server's square brackets, which ChalkQL does not read.
/// </summary>
public class NorthwindChalkContext(DbContextOptions options) : NorthwindRelationalContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<CustomerQuery>().ToSqlQuery(
            "SELECT \"c\".\"CustomerID\", \"c\".\"Address\", \"c\".\"City\", \"c\".\"CompanyName\", "
            + "\"c\".\"ContactName\", \"c\".\"ContactTitle\", \"c\".\"Country\", \"c\".\"Fax\", \"c\".\"Phone\", "
            + "\"c\".\"PostalCode\", \"c\".\"Region\" FROM \"Customers\" AS \"c\"");
    }
}
