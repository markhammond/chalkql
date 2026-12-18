package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;

import org.junit.jupiter.api.Test;

/**
 * A lookup that pins a leading key column reads the rest of the key in order, and a limit above it
 * sees that, whatever else the range bounds and whatever filter is left above the lookup.
 */
class PinnedPrefixOrderTest {

  /**
   * {@code tenant = ? AND client > ?} is the range {@code (?0, ?1)} to {@code [?0]}: the lower
   * side's first column is an equality, so the tenant is pinned and the lookup is in client order —
   * read for the limit, not sorted for it.
   */
  @Test
  void a_pinned_column_with_a_bound_after_it_is_read_in_order() {
    String text =
        LexicographicRangeTest.plan(
            "SELECT client, id FROM orders_pinned WHERE tenant = ? AND client > ?"
                + " ORDER BY tenant, client, id LIMIT 20");

    assertThat(text).contains("ChalkLimit(").doesNotContain("ChalkTopN").doesNotContain("ChalkSort");
  }

  /**
   * A filter left right under the limit does not hide the lookup below it: the lookup is costed for
   * the rows the limit pulls. (With a projection between the two, it always was.)
   */
  @Test
  void a_pinned_lookup_under_a_filter_gets_a_row_goal() {
    String text =
        LexicographicRangeTest.plan(
            "SELECT * FROM orders_pinned WHERE tenant = ? AND qty > 0"
                + " ORDER BY tenant, client, id LIMIT 20");

    assertThat(text).contains("index=[ix_pinned_tenant_client_id]").contains("goal=[");
  }
}
