package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;

import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import chalk.planner.plan.SqlConfigs;
import java.util.List;
import java.util.regex.Matcher;
import java.util.regex.Pattern;
import org.junit.jupiter.api.Test;

/**
 * A sort key the keys before it decide is dropped (design 84, D383): by a join's equality, according
 * to the join type, and by a unique key. Each case reads the keys of the statement's top sort after
 * the rewrite stage, which is the order {@code requiredCollation} asks the search for.
 */
class DecidedSortKeysTest {

  private static final String ORDERS_LINES =
      "SELECT o.o_orderkey, l.l_linenumber FROM orders o %s JOIN lineitem l ON o.o_orderkey = l.l_orderkey ";

  @Test
  void an_inner_joins_equality_decides_either_column_from_the_other() {
    assertThat(keys(String.format(ORDERS_LINES, "INNER") + "ORDER BY o.o_orderkey, l.l_orderkey")).isEqualTo(1);
    assertThat(keys(String.format(ORDERS_LINES, "INNER") + "ORDER BY l.l_orderkey, o.o_orderkey")).isEqualTo(1);
    assertThat(
            keys(
                "SELECT o.o_orderkey, l.l_linenumber FROM orders o JOIN lineitem l "
                    + "ON o.o_orderkey IS NOT DISTINCT FROM l.l_orderkey ORDER BY o.o_orderkey, l.l_orderkey"))
        .isEqualTo(1);
  }

  /**
   * Under a left join the left column decides the right one, which is its value or NULL; the right
   * one does not decide the left, since every unmatched row has it NULL and a left value of its own.
   */
  @Test
  void a_left_joins_equality_decides_the_right_column_from_the_left_only() {
    assertThat(keys(String.format(ORDERS_LINES, "LEFT") + "ORDER BY o.o_orderkey, l.l_orderkey")).isEqualTo(1);
    assertThat(keys(String.format(ORDERS_LINES, "LEFT") + "ORDER BY l.l_orderkey, o.o_orderkey")).isEqualTo(2);
  }

  @Test
  void a_right_join_is_the_mirror_and_a_full_join_decides_nothing() {
    assertThat(keys(String.format(ORDERS_LINES, "RIGHT") + "ORDER BY l.l_orderkey, o.o_orderkey")).isEqualTo(1);
    assertThat(keys(String.format(ORDERS_LINES, "RIGHT") + "ORDER BY o.o_orderkey, l.l_orderkey")).isEqualTo(2);
    assertThat(keys(String.format(ORDERS_LINES, "FULL") + "ORDER BY o.o_orderkey, l.l_orderkey")).isEqualTo(2);
    assertThat(keys(String.format(ORDERS_LINES, "FULL") + "ORDER BY l.l_orderkey, o.o_orderkey")).isEqualTo(2);
  }

  /**
   * A left join whose condition reads another left column decides nothing from the equated one alone:
   * two lines of one order can differ on that column, so one matches and the other does not.
   */
  @Test
  void a_left_join_reading_another_left_column_does_not_decide_from_one_column() {
    String join = "SELECT l.l_orderkey, l.l_linenumber FROM lineitem l LEFT JOIN orders o ON l.l_orderkey = o.o_orderkey ";
    assertThat(keys(join + "ORDER BY l.l_orderkey, o.o_orderkey")).isEqualTo(1);
    assertThat(keys(join + "AND l.l_quantity > 10 ORDER BY l.l_orderkey, o.o_orderkey")).isEqualTo(2);
  }

  @Test
  void a_unique_key_among_the_keys_before_decides_every_later_key() {
    assertThat(keys("SELECT symbol, base FROM symbols ORDER BY symbol, base, quote")).isEqualTo(1);
    assertThat(keys("SELECT symbol, base FROM symbols ORDER BY base, quote")).isEqualTo(2);
  }

  @Test
  void a_key_behind_an_expression_is_kept() {
    assertThat(keys(String.format(ORDERS_LINES, "INNER") + "ORDER BY o.o_orderkey, l.l_orderkey + 1")).isEqualTo(2);
  }

  @Test
  void a_fetch_keeps_its_count_over_the_shorter_order() {
    String text =
        logical(String.format(ORDERS_LINES, "LEFT") + "ORDER BY o.o_orderkey, l.l_orderkey FETCH FIRST 5 ROWS ONLY");
    assertThat(sortKeys(text)).isEqualTo(1);
    assertThat(text).contains("fetch=[5]");
  }

  /** The joins a decorrelated sub-query becomes exist only after decorrelation, so the rule runs there too. */
  @Test
  void a_decorrelated_lateral_join_decides_like_the_left_join_it_becomes() {
    assertThat(
            keys(
                "SELECT o.o_orderkey, x.k FROM orders o LEFT JOIN LATERAL "
                    + "(SELECT l.l_orderkey AS k FROM lineitem l WHERE l.l_orderkey = o.o_orderkey) AS x ON TRUE "
                    + "ORDER BY o.o_orderkey, x.k"))
        .isEqualTo(1);
  }

  private static int keys(String sql) {
    return sortKeys(logical(sql));
  }

  /** The number of keys of the first sort in a logical plan's text. */
  private static int sortKeys(String text) {
    String sort =
        text.lines()
            .filter(line -> line.contains("LogicalSort("))
            .findFirst()
            .orElseThrow(() -> new AssertionError("no sort in:\n" + text));
    Matcher key = Pattern.compile("sort\\d+=").matcher(sort);
    int count = 0;
    while (key.find()) {
      count++;
    }
    return count;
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
