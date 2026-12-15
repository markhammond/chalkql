package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;
import static org.assertj.core.api.Assertions.assertThatThrownBy;

import chalk.ir.v1.CatalogContext;
import chalk.ir.v1.Plan;
import chalk.ir.v1.Rel;
import chalk.ir.v1.Schema;
import chalk.ir.v1.Table;
import chalk.ir.v1.TypeKind;
import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.catalog.InvalidCatalogException;
import chalk.planner.catalog.RegisteredCatalog;
import chalk.planner.ir.IrVersionGate;
import chalk.planner.ir.RelToIr;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import java.util.ArrayList;
import java.util.List;
import org.junit.jupiter.api.Test;

/**
 * F330: a partitioned table is at least as fine as each of its partitions. Discovery types DuckDB's
 * and PostgreSQL's timestamps at their microseconds, beside in-process and SQLite partitions that
 * keep 100 ns: a coarser partition is widened to the table's type above what was sent to its source,
 * and a partition finer than its table is refused at registration.
 */
class PartitionPrecisionTest {

  /**
   * The partitions in source {@code a} keep six digits under a table of nine. Each is widened in the
   * plan, as a set operation's input is, so every partition has the table's row type (I-IR-4), and
   * the bound above the partitions still reaches their queries: the widening is above them.
   */
  @Test
  void a_coarser_partition_is_widened_above_what_its_source_is_sent() throws Exception {
    RegisteredCatalog catalog = new CatalogRegistry().register(catalog(6, 9));
    try (PlannerPipeline pipeline = PlannerPipeline.create(catalog, PushdownPolicy.full())) {
      PlannerPipeline.Result result =
          pipeline.plan(
              "SELECT symbol, ts FROM federated.bars_by_symbol ORDER BY symbol, ts LIMIT 4", false);
      Plan plan =
          new RelToIr(
                  new chalk.planner.types.TypeMapper(
                      result.physical().getCluster().getTypeFactory()),
                  result.physical().getCluster().getRexBuilder(),
                  org.apache.calcite.rel.metadata.RelMetadataQuery.instance(),
                  IrVersionGate.current())
              .toPlan(result.physical(), result.parameterRowType(), "test", 1L);

      Rel scan = find(plan.getRoot());
      assertThat(scan).as("a PartitionedScan").isNotNull();
      List<Rel> partitions = scan.getPartitionedScan().getPartitionsList();
      assertThat(partitions).hasSize(5);
      chalk.ir.v1.Type table = scan.getRowType().getFields(1).getType();
      for (Rel partition : partitions) {
        chalk.ir.v1.Type ts = partition.getRowType().getFields(1).getType();
        assertThat(ts.getKind()).isEqualTo(TypeKind.TYPE_KIND_TIMESTAMP);
        assertThat(ts.getPrecision()).as("every partition in the table's type").isEqualTo(table.getPrecision());
      }

      // Source a's three partitions are cast, and each still sends the bound.
      List<Rel> widened = partitions.stream().filter(Rel::hasProject).toList();
      assertThat(widened).hasSize(3);
      for (Rel partition : widened) {
        List<String> sent = new ArrayList<>();
        remote(partition, sent);
        assertThat(sent).singleElement().asString().contains("ORDER BY").contains("LIMIT 4");
      }
    }
  }

  @Test
  void a_partition_finer_than_its_table_is_refused() {
    assertThatThrownBy(() -> new CatalogRegistry().register(catalog(9, 6)))
        .isInstanceOf(InvalidCatalogException.class)
        .hasMessageContaining("keeps 9 fractional digits, finer than the partitioned table's 6")
        .hasMessageContaining("at least as fine as every partition's");
  }

  /**
   * The partitioned DuckDB catalog with source {@code a}'s partitions' {@code ts} at {@code inA}
   * digits and the partitioned table's at {@code table}; source {@code b}'s keep nine.
   */
  private static CatalogContext catalog(int inA, int table) {
    CatalogContext base = TestCatalogs.withPartitions(TestCatalogs.duckDbProfile());
    CatalogContext.Builder catalog = base.toBuilder().clearSchemas();
    for (Schema schema : base.getSchemasList()) {
      Schema.Builder rewritten = schema.toBuilder().clearTables();
      for (Table t : schema.getTablesList()) {
        if (schema.getName().equals("a")) {
          rewritten.addTables(withTimestamp(t, inA));
        } else if (schema.getName().equals("federated")) {
          rewritten.addTables(withTimestamp(t, table));
        } else {
          rewritten.addTables(t);
        }
      }
      catalog.addSchemas(rewritten);
    }
    return catalog.build();
  }

  private static Table withTimestamp(Table table, int precision) {
    Table.Builder builder = table.toBuilder();
    for (int i = 0; i < builder.getColumnsCount(); i++) {
      if (builder.getColumns(i).getName().equals("ts")) {
        builder.setColumns(
            i,
            builder.getColumns(i).toBuilder()
                .setType(builder.getColumns(i).getType().toBuilder().setPrecision(precision)));
      }
    }
    return builder.build();
  }

  private static Rel find(Rel rel) {
    if (rel.hasPartitionedScan()) {
      return rel;
    }
    for (Rel child : children(rel)) {
      Rel found = find(child);
      if (found != null) {
        return found;
      }
    }
    return null;
  }

  private static void remote(Rel rel, List<String> sent) {
    if (rel.hasRemoteQuery()) {
      sent.add(rel.getRemoteQuery().getQueryText());
      return;
    }
    for (Rel child : children(rel)) {
      remote(child, sent);
    }
  }

  private static List<Rel> children(Rel rel) {
    List<Rel> children = new ArrayList<>();
    for (com.google.protobuf.Descriptors.FieldDescriptor field : rel.getAllFields().keySet()) {
      Object value = rel.getField(field);
      if (value instanceof com.google.protobuf.Message message) {
        collect(message, children);
      }
    }
    return children;
  }

  private static void collect(com.google.protobuf.Message message, List<Rel> into) {
    if (message instanceof Rel rel) {
      into.add(rel);
      return;
    }
    for (var entry : message.getAllFields().entrySet()) {
      Object value = entry.getValue();
      if (value instanceof com.google.protobuf.Message nested) {
        collect(nested, into);
      } else if (value instanceof List<?> list) {
        for (Object item : list) {
          if (item instanceof com.google.protobuf.Message nested) {
            collect(nested, into);
          }
        }
      }
    }
  }
}
