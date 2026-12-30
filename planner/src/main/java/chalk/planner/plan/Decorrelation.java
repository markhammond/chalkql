package chalk.planner.plan;

import chalk.planner.ErrorCode;
import chalk.planner.UnsupportedFeatureException;
import java.util.ArrayList;
import java.util.Collections;
import java.util.IdentityHashMap;
import java.util.List;
import java.util.Set;
import java.util.function.UnaryOperator;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.logical.LogicalTableScan;
import org.apache.calcite.sql2rel.RelDecorrelator;
import org.apache.calcite.tools.RelBuilder;

/**
 * Calcite's {@code RelDecorrelator}, given a tree it reads correctly, and its faults named.
 *
 * <p><b>One node for each place.</b> {@code RelDecorrelator} keeps where each column of a node went in a map
 * keyed by the node. A pass before it merges equal subtrees, so a table a statement reads twice is one scan with
 * two parents. An aggregate moves its keys to the front of its input and records that under the input, and where
 * that input is also the left side of a join above, the join's condition is then written with the aggregate's
 * columns: {@code m.customer = o.customer} became {@code m.customer = o.id}, and the statement answered with the
 * wrong rows. Where the wrong column was past the end, planning failed instead. So a node that stands in two
 * places is two nodes before the decorrelator sees it.
 *
 * <p><b>A fault is known by where it was caught.</b> It is refused as the sub-query Calcite could not rewrite
 * (F312 (b)), whatever it is. Its stack trace does not say so for long: once a method has thrown an exception
 * such as {@code ArrayIndexOutOfBoundsException} often enough, the JVM compiles it to throw one it made
 * beforehand, with no message and no trace (F588).
 */
final class Decorrelation {
  private Decorrelation() {}

  static RelNode decorrelate(RelNode rel, RelBuilder relBuilder) {
    return decorrelate(rel, tree -> RelDecorrelator.decorrelateQuery(tree, relBuilder));
  }

  /** The same with the decorrelator given, for a test of what is made of its faults. */
  static RelNode decorrelate(RelNode rel, UnaryOperator<RelNode> decorrelator) {
    RelNode separate = oneNodeForEachPlace(rel, Collections.newSetFromMap(new IdentityHashMap<>()));
    try {
      return decorrelator.apply(separate);
    } catch (UnsupportedFeatureException e) {
      throw e;
    } catch (RuntimeException e) {
      throw fault(e);
    }
  }

  /** {@code rel} with every node after the first place it stands in copied. */
  static RelNode oneNodeForEachPlace(RelNode rel, Set<RelNode> seen) {
    List<RelNode> inputs = new ArrayList<>(rel.getInputs().size());
    boolean changed = !seen.add(rel);
    for (RelNode input : rel.getInputs()) {
      RelNode own = oneNodeForEachPlace(input, seen);
      changed |= own != input;
      inputs.add(own);
    }
    return changed ? copy(rel, inputs) : rel;
  }

  private static RelNode copy(RelNode rel, List<RelNode> inputs) {
    // Calcite's own scan gives itself for a copy.
    RelNode own =
        rel instanceof LogicalTableScan scan
            ? LogicalTableScan.create(scan.getCluster(), scan.getTable(), scan.getHints())
            : rel.copy(rel.getTraitSet(), inputs);
    if (own == rel) {
      // Left as it is, it could answer with the wrong rows.
      throw new IllegalStateException("no copy of " + rel.getClass().getName() + " could be made for its second place");
    }
    return own;
  }

  private static UnsupportedFeatureException fault(RuntimeException failure) {
    return new UnsupportedFeatureException(
        ErrorCode.UNSUPPORTED_SQL,
        "correlated subquery could not be decorrelated: Calcite's decorrelator failed on it ("
            + failure.getClass().getSimpleName()
            + (failure.getMessage() == null ? "" : ": " + failure.getMessage())
            + ")",
        "Chalk decorrelates correlated sub-queries into ordinary joins and never re-runs one per "
            + "row. A sub-query nested inside another that reads columns of both queries outside it "
            + "is a shape Calcite's decorrelator does not rewrite; read the inner one in its own "
            + "sub-query of the outer query instead.");
  }
}
