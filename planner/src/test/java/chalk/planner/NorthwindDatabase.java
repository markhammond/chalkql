package chalk.planner;

import static chalk.planner.TestCatalogs.column;
import static chalk.planner.TestCatalogs.decimal;
import static chalk.planner.TestCatalogs.nullable;
import static chalk.planner.TestCatalogs.type;

import chalk.ir.v1.Plan;
import chalk.ir.v1.Rel;
import chalk.ir.v1.RowCountKind;
import chalk.ir.v1.TypeKind;
import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.catalog.RegisteredCatalog;
import chalk.planner.ir.IrVersionGate;
import chalk.planner.ir.RelToIr;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import chalk.ir.v1.CatalogContext;
import chalk.ir.v1.Schema;
import chalk.ir.v1.SourceKind;
import chalk.ir.v1.Table;
import chalk.ir.v1.UniqueKey;
import java.util.ArrayList;
import java.util.List;

/**
 * EF Core's Northwind tables in one database behind ChalkQL's ADO.NET source, as discovery
 * describes them: the primary keys as unique keys, exact row counts and no declared order. What the
 * SQLite run of EF Core's Northwind suites plans over, so its statements can be planned here as EF
 * Core writes them and the SQL ChalkQL would send the database read back.
 */
final class NorthwindDatabase {
  private NorthwindDatabase() {}

  /** The SQL of every query the plan sends the database, and the physical plan. */
  record Pushed(List<String> queries, String planText) {}

  static Pushed pushed(String sql) {
    return pushed(TestCatalogs.sqliteProfile(), sql);
  }

  /** The same, with the database written to in another dialect. */
  static Pushed pushed(chalk.ir.v1.DialectProfile profile, String sql) {
    RegisteredCatalog catalog = new CatalogRegistry().register(catalog(profile));
    try (PlannerPipeline pipeline = PlannerPipeline.create(catalog, PushdownPolicy.full())) {
      PlannerPipeline.Result result = pipeline.plan(sql, true);
      Plan plan =
          new RelToIr(
                  new chalk.planner.types.TypeMapper(
                      result.physical().getCluster().getTypeFactory()),
                  result.physical().getCluster().getRexBuilder(),
                  org.apache.calcite.rel.metadata.RelMetadataQuery.instance(),
                  IrVersionGate.current())
              .toPlan(result.physical(), result.parameterRowType(), "test", 1L);
      List<String> queries = new ArrayList<>();
      collect(plan.getRoot(), queries);
      return new Pushed(queries, result.physicalPlanText());
    } catch (Exception failure) {
      throw new AssertionError("planning failed for: " + sql, failure);
    }
  }

  private static void collect(Rel rel, List<String> into) {
    if (rel.getKindCase() == Rel.KindCase.REMOTE_QUERY) {
      into.add(rel.getRemoteQuery().getQueryText());
      return;
    }
    for (Rel input : IrNodes.inputs(rel)) {
      collect(input, into);
    }
  }

  static CatalogContext catalog(chalk.ir.v1.DialectProfile profile) {
    return CatalogContext.newBuilder()
        .setContextId("northwind")
        .addSchemas(
            Schema.newBuilder()
                .setSourceId("northwind")
                .setName("main")
                .setKind(SourceKind.SOURCE_KIND_REMOTE)
                .setDialect(profile.getDialect())
                .setCapabilities(TestCatalogs.fullSqlCapabilities().build())
                .setDialectProfile(profile)
                .addTables(customers())
                .addTables(orders())
                .addTables(orderDetails())
                .addTables(products()))
        .build();
  }

  private static Table customers() {
    Table.Builder table =
        table("Customers", 91).addColumns(column("CustomerID", type(TypeKind.TYPE_KIND_STRING)));
    for (String name :
        List.of(
            "CompanyName", "ContactName", "ContactTitle", "Address", "City", "Region",
            "PostalCode", "Country", "Phone", "Fax")) {
      table.addColumns(column(name, nullable(TypeKind.TYPE_KIND_STRING)));
    }
    return table.addUniqueKeys(UniqueKey.newBuilder().addColumns(0)).build();
  }

  private static Table orders() {
    return table("Orders", 830)
        .addColumns(column("OrderID", type(TypeKind.TYPE_KIND_I32)))
        .addColumns(column("CustomerID", nullable(TypeKind.TYPE_KIND_STRING)))
        .addColumns(column("EmployeeID", nullable(TypeKind.TYPE_KIND_I64)))
        .addColumns(
            column("OrderDate", TestCatalogs.nullablePrecise(TypeKind.TYPE_KIND_TIMESTAMP, 3)))
        .addUniqueKeys(UniqueKey.newBuilder().addColumns(0))
        .build();
  }

  private static Table orderDetails() {
    return table("Order Details", 2155)
        .addColumns(column("OrderID", type(TypeKind.TYPE_KIND_I32)))
        .addColumns(column("ProductID", type(TypeKind.TYPE_KIND_I32)))
        .addColumns(column("UnitPrice", decimal(18, 2, false)))
        .addColumns(column("Quantity", type(TypeKind.TYPE_KIND_I16)))
        .addColumns(column("Discount", type(TypeKind.TYPE_KIND_FP32)))
        .addUniqueKeys(UniqueKey.newBuilder().addColumns(0).addColumns(1))
        .build();
  }

  private static Table products() {
    return table("Products", 77)
        .addColumns(column("ProductID", type(TypeKind.TYPE_KIND_I32)))
        .addColumns(column("ProductName", nullable(TypeKind.TYPE_KIND_STRING)))
        .addColumns(column("SupplierID", nullable(TypeKind.TYPE_KIND_I32)))
        .addColumns(column("UnitPrice", decimal(18, 2, true)))
        .addColumns(column("UnitsInStock", type(TypeKind.TYPE_KIND_I32)))
        .addColumns(column("Discontinued", type(TypeKind.TYPE_KIND_BOOL)))
        .addUniqueKeys(UniqueKey.newBuilder().addColumns(0))
        .build();
  }

  private static Table.Builder table(String name, long rows) {
    return Table.newBuilder()
        .setName(name)
        .setRowCount(rows)
        .setRowCountKind(RowCountKind.ROW_COUNT_KIND_EXACT);
  }
}
