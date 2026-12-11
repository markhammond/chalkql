using Chalk.Sources.Poco;
using Microsoft.EntityFrameworkCore.TestModels.Northwind;

namespace Chalk.EntityFrameworkCore.Specification.Tests;

/// <summary>
/// The suite's own Northwind data (<see cref="NorthwindData"/>) as in-process tables, named as the relational
/// model maps them. A column holds what the provider writes for its property: an unsigned property holds the
/// signed type EF Core's converters store it as, <c>uint</c> as <c>BIGINT</c> and <c>ushort</c> as <c>INTEGER</c>.
/// </summary>
internal static class NorthwindTables
{
    public sealed record CustomerRow(
        string CustomerID, string? CompanyName, string? ContactName, string? ContactTitle, string? Address,
        string? City, string? Region, string? PostalCode, string? Country, string? Phone, string? Fax);

    public sealed record EmployeeRow(
        long EmployeeID, string? LastName, string? FirstName, string? Title, string? TitleOfCourtesy,
        DateTime? BirthDate, DateTime? HireDate, string? Address, string? City, string? Region, string? PostalCode,
        string? Country, string? HomePhone, string? Extension, byte[]? Photo, string? Notes, long? ReportsTo,
        string? PhotoPath);

    public sealed record OrderRow(
        int OrderID, string? CustomerID, long? EmployeeID, DateTime? OrderDate, DateTime? RequiredDate,
        DateTime? ShippedDate, int? ShipVia, decimal? Freight, string? ShipName, string? ShipAddress,
        string? ShipCity, string? ShipRegion, string? ShipPostalCode, string? ShipCountry);

    public sealed record OrderDetailRow(int OrderID, int ProductID, decimal UnitPrice, short Quantity, float Discount);

    public sealed record ProductRow(
        int ProductID, string? ProductName, int? SupplierID, int? CategoryID, string? QuantityPerUnit,
        decimal? UnitPrice, int UnitsInStock, int? UnitsOnOrder, int? ReorderLevel, bool Discontinued);

    public sealed record ProductViewRow(int ProductID, string? ProductName, string? CategoryName);

    public sealed record CustomerQueryWithQueryFilterRow(string? CompanyName, int OrderCount, string? SearchTerm);

    /// <summary>
    /// The tables as SQL Server's Northwind holds them: each clustered on its primary key, so a scan reads rows in
    /// key order, with the indexes EF Core's model declares (and the one its conventions give each foreign key),
    /// and the foreign keys, checked against the data when the source is built.
    /// </summary>
    public static PocoSource Build(string name)
    {
        var data = new NorthwindData();
        return new PocoSourceBuilder(name)
            .AddTable("Customers", data.Customers.OrderBy(c => c.CustomerID, StringComparer.Ordinal).Select(c => new CustomerRow(
                c.CustomerID, c.CompanyName, c.ContactName, c.ContactTitle, c.Address, c.City, c.Region,
                c.PostalCode, c.Country, c.Phone, c.Fax)).ToList(), t => t
                .OrderedBy(c => c.CustomerID)
                .UniqueKey(c => c.CustomerID)
                .Index(c => c.City)
                .Index(c => c.CompanyName)
                .Index(c => c.PostalCode)
                .Index(c => c.Region))
            .AddTable("Employees", data.Employees.OrderBy(e => e.EmployeeID).Select(e => new EmployeeRow(
                e.EmployeeID, e.LastName, e.FirstName, e.Title, e.TitleOfCourtesy, e.BirthDate, e.HireDate,
                e.Address, e.City, e.Region, e.PostalCode, e.Country, e.HomePhone, e.Extension, e.Photo, e.Notes,
                e.ReportsTo, e.PhotoPath)).ToList(), t => t
                .OrderedBy(e => e.EmployeeID)
                .UniqueKey(e => e.EmployeeID)
                .Index(e => e.ReportsTo)
                .ForeignKey(e => e.ReportsTo, to: "Employees", nameof(EmployeeRow.EmployeeID), verify: true))
            .AddTable("Orders", data.Orders.OrderBy(o => o.OrderID).Select(o => new OrderRow(
                o.OrderID, o.CustomerID, o.EmployeeID, o.OrderDate, o.RequiredDate, o.ShippedDate, o.ShipVia,
                o.Freight, o.ShipName, o.ShipAddress, o.ShipCity, o.ShipRegion, o.ShipPostalCode,
                o.ShipCountry)).ToList(), t => t
                .OrderedBy(o => o.OrderID)
                .UniqueKey(o => o.OrderID)
                .Index(o => o.CustomerID)
                .Index(o => o.EmployeeID)
                .Index(o => o.OrderDate)
                .ForeignKey(o => o.CustomerID, to: "Customers", nameof(CustomerRow.CustomerID), verify: true)
                .ForeignKey(o => o.EmployeeID, to: "Employees", nameof(EmployeeRow.EmployeeID), verify: true))
            .AddTable("Order Details", data.OrderDetails.OrderBy(d => d.OrderID).ThenBy(d => d.ProductID).Select(d => new OrderDetailRow(
                d.OrderID, d.ProductID, d.UnitPrice, d.Quantity, d.Discount)).ToList(), t => t
                .OrderedBy(d => d.OrderID).ThenBy(d => d.ProductID)
                .UniqueKey(d => d.OrderID, d => d.ProductID)
                .Index(d => d.ProductID)
                .ForeignKey(d => d.OrderID, to: "Orders", nameof(OrderRow.OrderID), verify: true)
                .ForeignKey(d => d.ProductID, to: "Products", nameof(ProductRow.ProductID), verify: true))
            .AddTable("Products", data.Products.OrderBy(p => p.ProductID).Select(p => new ProductRow(
                p.ProductID, p.ProductName, p.SupplierID, p.CategoryID, p.QuantityPerUnit, p.UnitPrice,
                p.UnitsInStock, p.UnitsOnOrder, p.ReorderLevel, p.Discontinued)).ToList(), t => t
                .OrderedBy(p => p.ProductID)
                .UniqueKey(p => p.ProductID)
                .Index(p => p.ProductName))
            .AddTable("Alphabetical list of products", data.ProductViews.OrderBy(v => v.ProductID).Select(v => new ProductViewRow(
                v.ProductID, v.ProductName, v.CategoryName)).ToList(), t => t
                .OrderedBy(v => v.ProductID)
                .UniqueKey(v => v.ProductID))
            .AddTable("CustomerQueryWithQueryFilter", data.CustomerQueriesWithQueryFilter.Select(q =>
                new CustomerQueryWithQueryFilterRow(q.CompanyName, q.OrderCount, q.SearchTerm)).ToList())
            .Build();
    }
}
