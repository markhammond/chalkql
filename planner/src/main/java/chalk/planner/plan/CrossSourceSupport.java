package chalk.planner.plan;

import chalk.planner.ErrorCode;
import chalk.planner.UnsupportedFeatureException;
import chalk.planner.plan.rel.SourceToLocalConverter;
import java.util.Locale;
import java.util.Set;
import org.apache.calcite.plan.volcano.RelSubset;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.core.Join;

/**
 * What a federated plan may not be, refused on the physical tree (D104).
 *
 * <p>The check has to run <em>after</em> optimisation, because it is about which alternative cost
 * chose. A rule cannot know: at the time it fires, its inputs are {@code RelSubset}s and whether a
 * side will end up as a remote query or a local scan has not been decided.
 *
 * <p><b>The local-join guardrail.</b> {@code CrossSourceJoinPolicy.local_join_max_rows} caps what one
 * join made here may fetch from any one database, a nested loop's inner side included. Each database
 * is counted by itself ({@link FetchedRows}), so what one may be asked for never depends on another,
 * and a table in this process is never fetched. Zero is unlimited, which is the default; a host that
 * sets it is saying "I would rather be told than wait".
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

  /** Refuses a physical plan that breaks the guardrail, naming the join, the source and the estimate. */
  public static void check(RelNode physical, JoinPolicy policy) {
    if (policy.localJoinMaxRows() > 0) {
      walk(physical, policy);
    }
  }

  private static void walk(RelNode rel, JoinPolicy policy) {
    RelNode node = resolve(rel);
    if (node instanceof Join join
        && !(node instanceof chalk.planner.plan.rel.ChalkLookupJoin)
        && !(node instanceof chalk.planner.plan.rel.ChalkAdaptiveJoin)) {
      checkGuardrail(join, policy);
    }
    for (RelNode input : node.getInputs()) {
      walk(input, policy);
    }
  }

  /**
   * A join made here fetches what it reads of each database in full. That is what is capped, and not
   * the join's output, because a join that returns nothing can still have pulled sixty thousand rows
   * to find out.
   */
  private static void checkGuardrail(Join join, JoinPolicy policy) {
    long ceiling = policy.localJoinMaxRows();
    FetchedRows.of(join, policy)
        .forEach(
            (source, rows) -> {
              if (rows > ceiling) {
                throw refusal(join, source, Math.round(rows), policy);
              }
            });
  }

  private static UnsupportedFeatureException refusal(
      Join join, String source, long rows, JoinPolicy policy) {
    Set<String> unknown = FetchedRows.tablesOfUnknownSize(join, source);
    String guessed =
        unknown.isEmpty()
            ? ""
            : String.format(
                Locale.ROOT,
                " Nobody has counted %s, which is taken to have %d rows (unknown_row_count_assumption);"
                    + " a row count of its own may be all this needs.",
                String.join(" or ", unknown),
                policy.unknownRowCount());
    return new UnsupportedFeatureException(
        ErrorCode.CROSS_SOURCE_JOIN_REFUSED,
        "a local cross-source join over " + rows + " fetched rows of one source",
        String.format(
            Locale.ROOT,
            "The plan would fetch about %d rows from '%s' into a local %s to join %s, and the join "
                + "policy's local_join_max_rows is %d for each source. Raise it, narrow the query, or "
                + "allow a lookup or broadcast strategy for this pair of sources.%s",
            rows,
            source,
            join.getClass().getSimpleName(),
            describe(join),
            policy.localJoinMaxRows(),
            guessed));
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
