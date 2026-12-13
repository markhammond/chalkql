package chalk.planner.plan;

import chalk.planner.ErrorCode;
import chalk.planner.UnsupportedFeatureException;
import chalk.planner.plan.rel.SourceToLocalConverter;
import java.util.Locale;
import org.apache.calcite.plan.volcano.RelSubset;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.core.Join;
import org.apache.calcite.rel.metadata.RelMetadataQuery;

/**
 * What a federated plan may not be, refused on the physical tree (D104).
 *
 * <p>The check has to run <em>after</em> optimisation, because it is about which alternative cost
 * chose. A rule cannot know: at the time it fires, its inputs are {@code RelSubset}s and whether a
 * side will end up as a remote query or a local scan has not been decided.
 *
 * <p><b>The local-join guardrail.</b> {@code CrossSourceJoinPolicy.local_join_max_rows} caps what a
 * plan may fetch across a boundary into a local join, a nested loop's inner side included. Zero is
 * unlimited, which is the default; a host that sets it is saying "I would rather be told than wait".
 *
 * <p>A second rule refused any remote query on a nested loop's inner side (D105), on the reasoning
 * that a streaming nested loop re-reads that side per outer row. No such loop exists: the executor's
 * nested loop reads its inner side once and holds it, as a hash join holds its build side, and that
 * is now the IR's contract (D384). The rule went with it, and so did what it refused: a cross join,
 * a comparison join or a decorrelated null-safe join over a database query (F320), a cross-source
 * join with a selective local side (F33), and one whose local table was empty at prepare (F279).
 */
public final class CrossSourceSupport {
  private CrossSourceSupport() {}

  /** Refuses a physical plan that breaks the guardrail, naming the join and the estimate. */
  public static void check(RelNode physical, JoinPolicy policy) {
    RelMetadataQuery mq = physical.getCluster().getMetadataQuery();
    walk(physical, policy, mq);
  }

  private static void walk(RelNode rel, JoinPolicy policy, RelMetadataQuery mq) {
    RelNode node = resolve(rel);
    if (node instanceof Join join
        && !(node instanceof chalk.planner.plan.rel.ChalkLookupJoin)
        && !(node instanceof chalk.planner.plan.rel.ChalkAdaptiveJoin)) {
      checkGuardrail(join, policy, mq);
    }
    for (RelNode input : node.getInputs()) {
      walk(input, policy, mq);
    }
  }

  /**
   * A local join over one or two remote boundaries fetches both sides in full. When the policy caps
   * that, the sum of what would be fetched is what it is capped against — not the join's output,
   * because a join that returns nothing can still have pulled sixty thousand rows to find out.
   */
  private static void checkGuardrail(Join join, JoinPolicy policy, RelMetadataQuery mq) {
    long ceiling = policy.localJoinMaxRows();
    if (ceiling <= 0) {
      return;
    }

    double fetched = 0;
    for (RelNode input : join.getInputs()) {
      if (chalk.planner.plan.rel.SourceCosts.isRemote(input)) {
        Double rows = mq.getRowCount(resolve(input));
        fetched += rows == null ? policy.unknownRowCount() : rows;
      }
    }
    if (fetched <= ceiling) {
      return;
    }

    throw new UnsupportedFeatureException(
        ErrorCode.CROSS_SOURCE_JOIN_REFUSED,
        "a local cross-source join over " + Math.round(fetched) + " fetched rows",
        String.format(
            Locale.ROOT,
            "The plan would fetch about %d rows into a local %s to join %s, and the join policy's "
                + "local_join_max_rows is %d. Raise it, narrow the query, or allow a lookup or "
                + "broadcast strategy for this pair of sources.",
            Math.round(fetched),
            join.getClass().getSimpleName(),
            describe(join),
            ceiling));
  }

  private static String describe(Join join) {
    String left = sourceOf(join.getLeft());
    String right = sourceOf(join.getRight());
    return "'" + left + "' to '" + right + "'";
  }

  private static String sourceOf(RelNode rel) {
    RelNode node = resolve(rel);
    if (node instanceof SourceToLocalConverter boundary) {
      return boundary.sourceId();
    }
    if (node instanceof org.apache.calcite.rel.SingleRel single) {
      return sourceOf(single.getInput());
    }
    if (node instanceof org.apache.calcite.rel.core.TableScan scan) {
      chalk.planner.catalog.ChalkTable table =
          scan.getTable().unwrap(chalk.planner.catalog.ChalkTable.class);
      return table == null ? "?" : table.sourceId();
    }
    for (RelNode input : node.getInputs()) {
      String found = sourceOf(input);
      if (!"?".equals(found)) {
        return found;
      }
    }
    return "?";
  }

  private static RelNode resolve(RelNode rel) {
    if (rel instanceof RelSubset subset) {
      RelNode best = subset.getBest();
      return best != null ? best : subset.getOriginal();
    }
    return rel;
  }
}
