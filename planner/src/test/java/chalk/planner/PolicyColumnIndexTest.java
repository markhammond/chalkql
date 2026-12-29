package chalk.planner;

import static chalk.planner.TestCatalogs.column;
import static chalk.planner.TestCatalogs.type;
import static org.assertj.core.api.Assertions.assertThat;

import chalk.ir.v1.CatalogContext;
import chalk.ir.v1.Expr;
import chalk.ir.v1.Index;
import chalk.ir.v1.IndexKind;
import chalk.ir.v1.Literal;
import chalk.ir.v1.QueryLanguage;
import chalk.ir.v1.RowCountKind;
import chalk.ir.v1.Schema;
import chalk.ir.v1.SortDirection;
import chalk.ir.v1.SourceCapabilities;
import chalk.ir.v1.SourceKind;
import chalk.ir.v1.Table;
import chalk.ir.v1.TableEntitlement;
import chalk.ir.v1.TypeKind;
import chalk.ir.v1.UniqueKey;
import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.entitlement.BoundContext;
import chalk.planner.entitlement.PolicyOptions;
import chalk.planner.plan.JoinPolicy;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import chalk.planner.plan.SqlConfigs;
import chalk.planner.plan.rel.ChalkIndexLookup;
import chalk.planner.rpc.v1.ContextScalar;
import chalk.planner.rpc.v1.RequestContext;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.plan.RelOptPredicateList;
import org.apache.calcite.rel.RelNode;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.ValueSource;

/**
 * A table whose policy reads a column that the table has an index on (F563).
 *
 * <p>The policy's condition becomes the lookup, and there is no filter left above it. The check that
 * the condition is still in the plan looked only above the lookup, where a projection had dropped the
 * column, and refused the plan. What the lookup itself had to say was worked out from its ranges, and
 * was wrong for a range of more than one column and for a descending one.
 */
class PolicyColumnIndexTest {
  private static final SortDirection UP = SortDirection.SORT_DIRECTION_ASC_NULLS_LAST;
  private static final SortDirection DOWN = SortDirection.SORT_DIRECTION_DESC_NULLS_FIRST;

  /** The policies here ask nothing of the caller, but a policy has to have one. */
  private static final BoundContext CALLER =
      BoundContext.of(
          RequestContext.newBuilder()
              .addScalars(
                  ContextScalar.newBuilder()
                      .setName("user")
                      .setValue(
                          Expr.newBuilder()
                              .setType(type(TypeKind.TYPE_KIND_I32))
                              .setLiteral(Literal.newBuilder().setI32Value(1))))
              .build());

  @ParameterizedTest
  @ValueSource(
      strings = {
        "SELECT id FROM members",
        "SELECT COUNT(*) FROM members",
        "SELECT id FROM members WHERE at > 5",
        "SELECT a.id FROM members a JOIN members b ON b.id = a.at",
      })
  void a_policy_answered_by_an_index_is_still_in_the_plan(String sql) throws Exception {
    for (String policy :
        List.of(
            "company = 'c1'",
            "company IN ('c1', 'c2')",
            "company LIKE 'c1%'",
            "STARTS_WITH(company, 'c1')",
            "company BETWEEN 'c1' AND 'c2'",
            "company = 'c1' AND at > 3")) {
      for (SortDirection company : List.of(UP, DOWN)) {
        for (SortDirection at : List.of(UP, DOWN)) {
          assertThat(lookups(policy, sql, company, at)).as("%s, %s, %s", policy, company, at).isNotEmpty();
        }
      }
    }
  }

  /** The filter's own words, and nothing worked out from the ranges. */
  @Test
  void a_lookup_says_of_its_rows_what_the_filter_said() throws Exception {
    for (SortDirection at : List.of(UP, DOWN)) {
      assertThat(lookups("company = 'c1'", "SELECT id, company, at FROM members WHERE at > 5", UP, at))
          .containsExactly("[=($1, 'c1'), >($2, 5)]");
      assertThat(lookups("company = 'c1'", "SELECT id, company, at FROM members WHERE at <= 5", UP, at))
          .containsExactly("[=($1, 'c1'), <=($2, 5)]");
    }
    assertThat(lookups("company LIKE 'c1%'", "SELECT id, company, at FROM members", UP, UP))
        .containsExactly("[LIKE($1, 'c1%')]");
  }

  /** What each index lookup of the plan says its rows satisfy. */
  private static List<String> lookups(
      String policy, String sql, SortDirection company, SortDirection at) throws Exception {
    try (PlannerPipeline pipeline =
        PlannerPipeline.create(
            new CatalogRegistry().register(catalog(policy, company, at)),
            PushdownPolicy.full(),
            SqlConfigs.DEFAULT_CONFORMANCE,
            List.of(),
            JoinPolicy.DEFAULT,
            CALLER,
            PolicyOptions.DEFAULTS)) {
      RelNode physical = pipeline.plan(sql, true).physical();
      List<String> found = new ArrayList<>();
      collect(physical, found);
      return found;
    }
  }

  private static void collect(RelNode rel, List<String> found) {
    if (rel instanceof ChalkIndexLookup lookup) {
      RelOptPredicateList said =
          rel.getCluster().getMetadataQuery().getPulledUpPredicates(lookup);
      found.add(
          said.pulledUpPredicates.toString().replaceAll(":VARCHAR CHARACTER SET \"UTF-8\"", ""));
    }
    rel.getInputs().forEach(input -> collect(input, found));
  }

  private static CatalogContext catalog(String policy, SortDirection company, SortDirection at) {
    return CatalogContext.newBuilder()
        .setContextId("policy-index")
        .setEpoch(1)
        .addSchemas(
            Schema.newBuilder()
                .setSourceId("mem")
                .setName("main")
                .setKind(SourceKind.SOURCE_KIND_LOCAL)
                .setCapabilities(
                    SourceCapabilities.newBuilder()
                        .setQueryLanguage(QueryLanguage.QUERY_LANGUAGE_NONE)
                        .setSupportsCase(true))
                .addTables(
                    Table.newBuilder()
                        .setName("members")
                        .setRowCount(1_000_000)
                        .setRowCountKind(RowCountKind.ROW_COUNT_KIND_EXACT)
                        .addColumns(column("id", type(TypeKind.TYPE_KIND_I32)))
                        .addColumns(column("company", type(TypeKind.TYPE_KIND_STRING)))
                        .addColumns(column("at", type(TypeKind.TYPE_KIND_I32)))
                        .addColumns(column("name", type(TypeKind.TYPE_KIND_STRING)))
                        .addUniqueKeys(UniqueKey.newBuilder().addColumns(0))
                        .addIndexes(
                            Index.newBuilder()
                                .setName("ix_company_at")
                                .setKind(IndexKind.INDEX_KIND_ORDERED)
                                .addColumns(1)
                                .addColumns(2)
                                .addDirections(company)
                                .addDirections(at))
                        .setEntitlement(
                            TableEntitlement.newBuilder()
                                .setRowPredicate(policy)
                                .setDescriptorHash("11112222333344441111222233334444"))))
        .build();
  }
}
