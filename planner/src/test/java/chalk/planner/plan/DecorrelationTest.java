package chalk.planner.plan;

import static org.assertj.core.api.Assertions.assertThat;
import static org.assertj.core.api.Assertions.assertThatThrownBy;

import chalk.planner.ErrorCode;
import chalk.planner.UnsupportedFeatureException;
import java.util.ArrayList;
import java.util.Collections;
import java.util.IdentityHashMap;
import java.util.List;
import java.util.Set;
import org.apache.calcite.jdbc.CalciteSchema;
import org.apache.calcite.plan.RelOptUtil;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.core.JoinRelType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.schema.impl.AbstractTable;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.tools.Frameworks;
import org.apache.calcite.tools.RelBuilder;
import org.junit.jupiter.api.Test;

/** What Calcite's decorrelator is given, and what is made of its faults. */
class DecorrelationTest {

  /** A tree read in two places is two trees, with the same text, and what stood in one place is as it was. */
  @Test
  void a_node_in_two_places_becomes_two() {
    RelBuilder builder = builder();
    RelNode values = builder.values(new String[] {"a"}, 1, 2).build();
    RelNode scan = builder.scan("T").build();
    RelNode twice = builder.push(scan).filter(builder.isNotNull(builder.field(0))).build();
    RelNode tree =
        builder.push(twice).push(twice).push(values).push(values)
            .join(JoinRelType.INNER).join(JoinRelType.INNER).join(JoinRelType.INNER).build();
    assertThat(repeated(tree)).isNotEmpty();

    RelNode separate = Decorrelation.oneNodeForEachPlace(tree, nodes());

    assertThat(repeated(separate)).isEmpty();
    assertThat(RelOptUtil.toString(separate)).isEqualTo(RelOptUtil.toString(tree));
    assertThat(separate.getInput(0)).isSameAs(twice);
  }

  @Test
  void a_tree_with_nothing_repeated_is_the_same_tree() {
    RelBuilder builder = builder();
    RelNode tree = builder.scan("T").scan("T").join(JoinRelType.INNER).build();
    assertThat(Decorrelation.oneNodeForEachPlace(tree, nodes())).isSameAs(tree);
  }

  /**
   * The JVM throws an exception it made beforehand, with no message and no stack trace, from a method that has
   * thrown it often. The refusal names the sub-query all the same.
   */
  @Test
  void a_fault_with_no_stack_trace_is_named() {
    RuntimeException bare = new RuntimeException(null, null, false, false) {};
    assertThat(bare.getStackTrace()).isEmpty();
    RelNode tree = builder().scan("T").build();

    assertThatThrownBy(() -> Decorrelation.decorrelate(tree, rel -> { throw bare; }))
        .isInstanceOfSatisfying(
            UnsupportedFeatureException.class,
            refusal -> assertThat(refusal.code()).isEqualTo(ErrorCode.UNSUPPORTED_SQL))
        .hasMessageContaining("correlated subquery could not be decorrelated")
        .hasMessageNotContaining("null");
  }

  @Test
  void a_refusal_of_our_own_passes_as_it_is() {
    var refusal = new UnsupportedFeatureException(ErrorCode.UNSUPPORTED_SQL, "a", "b");
    RelNode tree = builder().scan("T").build();
    assertThatThrownBy(() -> Decorrelation.decorrelate(tree, rel -> { throw refusal; })).isSameAs(refusal);
  }

  private static Set<RelNode> nodes() {
    return Collections.newSetFromMap(new IdentityHashMap<>());
  }

  /** The nodes that stand in more than one place. */
  private static List<RelNode> repeated(RelNode tree) {
    List<RelNode> found = new ArrayList<>();
    collect(tree, nodes(), found);
    return found;
  }

  private static void collect(RelNode rel, Set<RelNode> seen, List<RelNode> found) {
    if (!seen.add(rel)) {
      found.add(rel);
    }
    rel.getInputs().forEach(input -> collect(input, seen, found));
  }

  private static RelBuilder builder() {
    var schema = CalciteSchema.createRootSchema(false).plus();
    schema.add(
        "T",
        new AbstractTable() {
          @Override
          public org.apache.calcite.rel.type.RelDataType getRowType(RelDataTypeFactory types) {
            return types.builder().add("A", SqlTypeName.INTEGER).nullable(true).build();
          }
        });
    return RelBuilder.create(Frameworks.newConfigBuilder().defaultSchema(schema).build());
  }
}
