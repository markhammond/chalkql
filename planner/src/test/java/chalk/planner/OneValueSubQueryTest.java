package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;
import static org.assertj.core.api.Assertions.assertThatThrownBy;

import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import chalk.planner.plan.SqlConfigs;
import java.util.List;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.ValueSource;

/**
 * A sub-query that stands for one value, as it is planned: a plain left join where a key pins it to a row,
 * and otherwise its least value and its count, which are read above the join. {@code orders} has the key
 * {@code o_orderkey} and {@code lineitem} the key {@code l_orderkey, l_linenumber}.
 */
class OneValueSubQueryTest {

  @ParameterizedTest
  @ValueSource(
      strings = {
        "SELECT (SELECT o.o_orderdate FROM orders o WHERE o.o_orderkey = l.l_orderkey) FROM lineitem l",
        "SELECT (SELECT o.o_orderdate FROM orders o WHERE l.l_orderkey = o.o_orderkey AND o.o_custkey > 5) FROM lineitem l",
        "SELECT (SELECT o.o_orderdate FROM orders o WHERE o.o_orderkey = 7) FROM lineitem l",
        "SELECT (SELECT o.o_orderdate FROM orders o WHERE o.o_orderkey = ?) FROM lineitem l",
        "SELECT (SELECT i.l_tax + 1 FROM lineitem i WHERE i.l_orderkey = o.o_orderkey AND i.l_linenumber = 1) FROM orders o",
        "SELECT (SELECT i.l_tax FROM lineitem i WHERE i.l_orderkey = 1 LIMIT 1) FROM orders o",
      })
  void one_pinned_to_a_row_is_a_plain_left_join(String sql) {
    assertThat(logical(sql)).doesNotContain("one_row", "Aggregate");
  }

  @ParameterizedTest
  @ValueSource(
      strings = {
        "SELECT (SELECT o.o_orderdate FROM orders o WHERE o.o_custkey = l.l_partkey) FROM lineitem l",
        // Half of a key, a range of one, one or another of its values, and what a key is computed to be.
        "SELECT (SELECT i.l_tax FROM lineitem i WHERE i.l_orderkey = o.o_orderkey) FROM orders o",
        "SELECT (SELECT o.o_orderdate FROM orders o WHERE o.o_orderkey > 7) FROM lineitem l",
        "SELECT (SELECT o.o_orderdate FROM orders o WHERE o.o_orderkey = 7 OR o.o_orderkey = 8) FROM lineitem l",
        "SELECT (SELECT o.o_orderdate FROM orders o WHERE o.o_orderkey + 0 = l.l_orderkey) FROM lineitem l",
        // An equality of two of the sub-query's own columns holds neither to one value.
        "SELECT (SELECT o.o_orderdate FROM orders o WHERE o.o_orderkey = o.o_custkey) FROM lineitem l",
      })
  void any_other_has_its_rows_counted(String sql) {
    assertThat(logical(sql)).contains("one_row").containsPattern("MIN\\(").contains("COUNT()");
  }

  /** The count is read above the join, or a value the statement never asks for would fail it. */
  @Test
  void the_count_is_read_above_the_join() {
    String plan = logical("SELECT (SELECT o.o_orderdate FROM orders o WHERE o.o_custkey = l.l_partkey) FROM lineitem l");

    assertThat(plan.indexOf("one_row")).isNotNegative().isLessThan(plan.indexOf("Join"));
    assertThat(plan.lastIndexOf("one_row")).isLessThan(plan.indexOf("Join"));
  }

  /** An aggregate over no keys has one row already. */
  @Test
  void an_aggregate_is_not_counted() {
    assertThat(logical("SELECT (SELECT MAX(o.o_orderdate) FROM orders o WHERE o.o_custkey = l.l_partkey) FROM lineitem l"))
        .doesNotContain("one_row");
  }

  @Test
  void a_statement_cannot_name_the_function() {
    assertThatThrownBy(() -> logical("SELECT \"$chalk$one_row\"(o_custkey, 1) FROM orders"))
        .hasMessageContaining("$chalk$one_row");
  }

  private static String logical(String sql) {
    try (PlannerPipeline pipeline =
        PlannerPipeline.create(
            new CatalogRegistry().register(TestCatalogs.corpus()),
            PushdownPolicy.full(),
            SqlConfigs.DEFAULT_CONFORMANCE,
            List.of())) {
      return pipeline.plan(sql, true).logicalPlanText();
    } catch (RuntimeException failure) {
      throw failure;
    } catch (Exception failure) {
      throw new IllegalStateException("planning failed for: " + sql, failure);
    }
  }
}
