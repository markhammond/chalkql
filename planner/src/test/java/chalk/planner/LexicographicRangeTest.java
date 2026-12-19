package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;

import chalk.ir.v1.CatalogContext;
import chalk.ir.v1.Column;
import chalk.ir.v1.Index;
import chalk.ir.v1.IndexKind;
import chalk.ir.v1.IndexReversal;
import chalk.ir.v1.QueryLanguage;
import chalk.ir.v1.Schema;
import chalk.ir.v1.SortDirection;
import chalk.ir.v1.SourceCapabilities;
import chalk.ir.v1.SourceKind;
import chalk.ir.v1.Table;
import chalk.ir.v1.Type;
import chalk.ir.v1.TypeKind;
import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.catalog.RegisteredCatalog;
import chalk.planner.diag.PlanText;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import chalk.planner.plan.SqlConfigs;
import java.util.List;
import org.junit.jupiter.api.Test;

/**
 * D393, design 90: an in-process index that can be searched from a whole key starts a keyset page
 * at its cursor. The lookup carries one lexicographic range, and the row comparison stays in the
 * filter above it.
 */
class LexicographicRangeTest {

  @Test
  void a_page_in_one_direction_starts_at_its_cursor() {
    String text = plan("SELECT client, id FROM orders WHERE (client, id) > (?, ?) ORDER BY client, id LIMIT 20");

    assertThat(text)
        .contains("index=[ix_client_id], ranges=[[lexicographic([?0, ?1], +inf]]]")
        .contains("ChalkFilter(condition=[>(ROW($0, $1), ROW(?0, ?1))])")
        .doesNotContain("reverse=[true]");
  }

  /** Relay's {@code last}/{@code before}: the index read backwards from the cursor. */
  @Test
  void a_backward_page_reads_back_from_its_cursor() {
    String text =
        plan(
            "SELECT client, id FROM orders WHERE (client, id) < (?, ?)"
                + " ORDER BY client DESC, id DESC LIMIT 20");

    assertThat(text)
        .contains("index=[ix_client_id], ranges=[[lexicographic[-inf, [?0, ?1])]]")
        .contains("reverse=[true]");
  }

  /**
   * A mixed order's swapped row over an index whose second column descends: its second pair points
   * down that column, which is after the cursor in that index.
   */
  @Test
  void a_mixed_order_seeks_the_index_that_descends() {
    String text =
        plan(
            "SELECT client, id FROM orders WHERE (client, ?) > (?, id)"
                + " ORDER BY client, id DESC LIMIT 20");

    assertThat(text).contains("index=[ix_client_id_desc], ranges=[[lexicographic([?1, ?0], +inf]]]");
  }

  /** A pinned tenant before the row: every key of that tenant from the cursor on. */
  @Test
  void a_pinned_tenant_bounds_the_range_on_both_sides() {
    String text =
        plan(
            "SELECT client, id FROM orders WHERE tenant = ? AND (client, id) > (?, ?)"
                + " ORDER BY tenant, client, id LIMIT 20");

    assertThat(text)
        .contains("index=[ix_tenant_client_id], ranges=[[lexicographic([?0, ?1, ?2], [?0]]]");
  }

  /**
   * A leading bound written beside the row at the cursor's first value, as a host writing the
   * comparisons out often keeps it, is applied by the range: the page still starts at its cursor.
   */
  @Test
  void a_leading_bound_beside_the_row_still_starts_at_the_cursor() {
    String text =
        plan(
            "SELECT client, id FROM orders WHERE client >= 'CEDAR' AND (client, id) > ('CEDAR', 5)"
                + " ORDER BY client, id LIMIT 20");

    assertThat(text).contains("index=[ix_client_id], ranges=[[lexicographic(").contains("goal=[20]");
  }

  /** The same in a mixed order, the swapped row over the index that descends. */
  @Test
  void a_leading_bound_beside_a_swapped_row_still_starts_at_the_cursor() {
    String text =
        plan(
            "SELECT client, id FROM orders WHERE client >= 'CEDAR' AND (client, 5) > ('CEDAR', id)"
                + " ORDER BY client, id DESC LIMIT 20");

    assertThat(text).contains("index=[ix_client_id_desc], ranges=[[lexicographic(").contains("goal=[20]");
  }

  /** Inclusive on the cursor's side, as {@code >=} asks. */
  @Test
  void at_or_after_the_cursor_includes_it() {
    assertThat(plan("SELECT client, id FROM orders WHERE (client, id) >= (?, ?) ORDER BY client, id LIMIT 20"))
        .contains("ranges=[[lexicographic[[?0, ?1], +inf]]]");
  }

  /** An index that does not declare it is sent today's leading bound, as before. */
  @Test
  void an_index_that_does_not_declare_it_seeks_the_first_value() {
    String text =
        plan(
            "SELECT client, id FROM orders_plain WHERE (client, id) > (?, ?) ORDER BY client, id LIMIT 20");

    assertThat(text).doesNotContain("lexicographic").contains("ranges=[[[[?0], +inf]]]");
  }

  /** A pair pointing against the index leaves no lexicographic range on it. */
  @Test
  void a_pair_against_the_index_order_gets_no_lexicographic_range() {
    String text =
        plan(
            "SELECT client, id FROM orders_desc_only WHERE (client, id) > (?, ?)"
                + " ORDER BY client, id LIMIT 20");

    assertThat(text).doesNotContain("lexicographic");
  }

  /** The IR says so, and states the range in the index's own terms. */
  @Test
  void the_ir_marks_the_range_lexicographic() {
    chalk.ir.v1.IndexRange range =
        lookupRange("SELECT client, id FROM orders WHERE (client, id) > (?, ?) ORDER BY client, id LIMIT 20");

    assertThat(range.getLexicographic()).isTrue();
    assertThat(range.getLowerCount()).isEqualTo(2);
    assertThat(range.getLowerInclusive()).isFalse();
    assertThat(range.getUpperCount()).isZero();
  }

  /** A range of D37's kind leaves it unset. */
  @Test
  void the_ir_leaves_an_ordinary_range_unmarked() {
    chalk.ir.v1.IndexRange range =
        lookupRange("SELECT client, id FROM orders_plain WHERE client = ? ORDER BY client, id LIMIT 20");

    assertThat(range.getLexicographic()).isFalse();
  }

  static String plan(String sql) {
    try (PlannerPipeline pipeline = pipeline()) {
      return PlanText.withAttributes(pipeline.plan(sql, false).physical());
    } catch (Exception e) {
      throw new AssertionError("planning failed for: " + sql, e);
    }
  }

  private static PlannerPipeline pipeline() {
    RegisteredCatalog catalog = new CatalogRegistry().register(catalog());
    return PlannerPipeline.create(catalog, PushdownPolicy.full(), SqlConfigs.DEFAULT_CONFORMANCE);
  }

  /** The IR plan for {@code sql}, as the planner sends it. */
  static chalk.ir.v1.Plan ir(String sql) {
    try (PlannerPipeline pipeline = pipeline()) {
      PlannerPipeline.Result result = pipeline.plan(sql, false);
      return new chalk.planner.ir.RelToIr(
              new chalk.planner.types.TypeMapper(result.physical().getCluster().getTypeFactory()),
              result.physical().getCluster().getRexBuilder(),
              org.apache.calcite.rel.metadata.RelMetadataQuery.instance(),
              chalk.planner.ir.IrVersionGate.current())
          .toPlan(result.physical(), result.parameterRowType(), "test", 1L);
    } catch (Exception e) {
      throw new AssertionError("planning failed for: " + sql, e);
    }
  }

  private static chalk.ir.v1.IndexRange lookupRange(String sql) {
    chalk.ir.v1.Plan plan = ir(sql);
    chalk.ir.v1.IndexLookup lookup = find(plan.getRoot());
    if (lookup == null) {
      throw new AssertionError("no index lookup in: " + sql);
    }
    return lookup.getRanges(0);
  }

  private static chalk.ir.v1.@org.checkerframework.checker.nullness.qual.Nullable IndexLookup find(
      com.google.protobuf.Message message) {
    if (message instanceof chalk.ir.v1.IndexLookup lookup) {
      return lookup;
    }
    for (Object value : message.getAllFields().values()) {
      for (Object item : value instanceof List<?> list ? list : List.of(value)) {
        if (item instanceof com.google.protobuf.Message child) {
          chalk.ir.v1.IndexLookup found = find(child);
          if (found != null) {
            return found;
          }
        }
      }
    }
    return null;
  }

  static CatalogContext catalog() {
    return CatalogContext.newBuilder()
        .setContextId("lexicographic")
        .setEpoch(1)
        .addSchemas(
            Schema.newBuilder()
                .setSourceId("mem")
                .setName("main")
                .setKind(SourceKind.SOURCE_KIND_LOCAL)
                .setCapabilities(
                    SourceCapabilities.newBuilder()
                        .setQueryLanguage(QueryLanguage.QUERY_LANGUAGE_NONE)
                        .setSupportsCase(true)
                        .build())
                .setDialectProfile(chalk.ir.v1.DialectProfile.getDefaultInstance())
                .addTables(
                    orders("orders")
                        .addIndexes(index("ix_client_id", true, List.of(), 0, 1))
                        .addIndexes(
                            index(
                                "ix_client_id_desc",
                                true,
                                List.of(
                                    SortDirection.SORT_DIRECTION_ASC_NULLS_LAST,
                                    SortDirection.SORT_DIRECTION_DESC_NULLS_FIRST),
                                0,
                                1))
                        .addIndexes(index("ix_tenant_client_id", true, List.of(), 3, 0, 1))
                        .build())
                .addTables(
                    orders("orders_plain")
                        .addIndexes(
                            index("ix_plain_client_id", true, List.of(), 0, 1).toBuilder()
                                .setLexicographicRanges(false)
                                .build())
                        .build())
                .addTables(
                    orders("orders_pinned")
                        .addIndexes(
                            index("ix_pinned_tenant_client_id", true, List.of(), 3, 0, 1))
                        .build())
                .addTables(
                    orders("orders_desc_only")
                        .addIndexes(
                            index(
                                "ix_only_desc",
                                true,
                                List.of(
                                    SortDirection.SORT_DIRECTION_ASC_NULLS_LAST,
                                    SortDirection.SORT_DIRECTION_DESC_NULLS_FIRST),
                                0,
                                1))
                        .build()))
        .build();
  }

  private static Table.Builder orders(String name) {
    return Table.newBuilder()
        .setName(name)
        .setRowCount(1_000_000)
        .setRowCountKind(chalk.ir.v1.RowCountKind.ROW_COUNT_KIND_EXACT)
        .addColumns(column("client", TypeKind.TYPE_KIND_STRING))
        .addColumns(column("id", TypeKind.TYPE_KIND_I64))
        .addColumns(column("qty", TypeKind.TYPE_KIND_I32))
        .addColumns(column("tenant", TypeKind.TYPE_KIND_I32));
  }

  private static Column column(String name, TypeKind kind) {
    return Column.newBuilder()
        .setName(name)
        .setType(Type.newBuilder().setKind(kind).build())
        .build();
  }

  private static Index index(
      String name, boolean unique, List<SortDirection> directions, int... columns) {
    Index.Builder index =
        Index.newBuilder()
            .setName(name)
            .setKind(IndexKind.INDEX_KIND_ORDERED)
            .setUnique(unique)
            .setReversal(IndexReversal.INDEX_REVERSAL_ANY)
            .setLexicographicRanges(true)
            .addAllDirections(directions);
    for (int column : columns) {
      index.addColumns(column);
    }
    return index.build();
  }
}
