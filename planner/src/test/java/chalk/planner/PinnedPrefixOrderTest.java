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

  /**
   * A lookup that answers the whole condition, with nothing between it and the limit, is costed for
   * the rows the limit pulls too.
   */
  @Test
  void a_bare_pinned_lookup_gets_a_row_goal() {
    String text =
        LexicographicRangeTest.plan(
            "SELECT * FROM orders_pinned WHERE tenant = ? ORDER BY tenant, client, id LIMIT 20");

    assertThat(text)
        .contains("ChalkLimit(")
        .contains("index=[ix_pinned_tenant_client_id], ranges=[[[[?0], [?0]]]]")
        .contains("goal=[20]")
        .doesNotContain("ChalkFilter")
        .doesNotContain("ChalkTopN")
        .doesNotContain("ChalkSort");
  }

  /**
   * Beside an index that is in the order without pinning anything, the lookup that pins the tenant
   * is chosen. Without its goal, reading the other index and filtering the tenant out looked
   * cheaper, though it reads past every other tenant's rows to fill the page.
   */
  @Test
  void a_bare_pinned_lookup_beats_reading_another_index_in_order() {
    String text =
        LexicographicRangeTest.plan(
            "SELECT * FROM orders WHERE tenant = ? ORDER BY tenant, client, id LIMIT 20");

    assertThat(text)
        .contains("index=[ix_tenant_client_id], ranges=[[[[?0], [?0]]]]")
        .contains("goal=[20]")
        .doesNotContain("ChalkFilter");
  }

  /** And read backwards, for the same order descending. */
  @Test
  void a_bare_pinned_lookup_read_backwards_gets_a_row_goal() {
    String text =
        LexicographicRangeTest.plan(
            "SELECT * FROM orders_pinned WHERE tenant = ?"
                + " ORDER BY tenant DESC, client DESC, id DESC LIMIT 20");

    assertThat(text).contains("reverse=[true]").contains("goal=[20]").doesNotContain("ChalkTopN");
  }

  /**
   * With fewer columns, the projection goes into the lookup and the limit is right above it again.
   */
  @Test
  void a_bare_pinned_lookup_of_some_columns_gets_a_row_goal() {
    String text =
        LexicographicRangeTest.plan(
            "SELECT client, id FROM orders_pinned WHERE tenant = ? ORDER BY tenant, client, id LIMIT 20");

    assertThat(text).contains("projection=[[0, 1, 3]]").contains("goal=[20]");
  }

  /** A projection under the limit leaves the lookup below it a goal as well. */
  @Test
  void a_pinned_lookup_under_a_projection_gets_a_row_goal() {
    String text =
        LexicographicRangeTest.plan(
            "SELECT id, client, tenant, qty FROM orders_pinned WHERE tenant = ?"
                + " ORDER BY tenant, client, id LIMIT 20");

    assertThat(text).contains("ChalkProject(").contains("goal=[20]");
  }

  /**
   * The lookup states every ordering it delivers, whichever of them the limit asked for: the key,
   * the key after the pinned tenant, and the key with the tenant moved to the end.
   */
  @Test
  void the_ir_states_every_ordering_of_a_goaled_lookup() {
    chalk.ir.v1.Plan plan =
        LexicographicRangeTest.ir(
            "SELECT * FROM orders_pinned WHERE tenant = ? ORDER BY tenant, client, id LIMIT 20");

    chalk.ir.v1.Rel lookup = plan.getRoot().getFetch().getInput();
    assertThat(lookup.hasIndexLookup()).isTrue();
    assertThat(lookup.getIndexLookup().getRowGoal()).isEqualTo(20);
    assertThat(lookup.getCollationsList())
        .extracting(PinnedPrefixOrderTest::columns)
        .containsExactlyInAnyOrder("3,0,1", "0,1", "0,1,3");
  }

  private static String columns(chalk.ir.v1.Collation collation) {
    return collation.getFieldsList().stream()
        .map(field -> String.valueOf(field.getExpr().getFieldRef().getIndex()))
        .collect(java.util.stream.Collectors.joining(","));
  }
}
