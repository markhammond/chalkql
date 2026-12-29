package chalk.planner.plan;

import chalk.ir.v1.SourceKind;
import chalk.planner.catalog.ChalkTable;
import chalk.planner.plan.rel.ChalkFilter;
import chalk.planner.plan.rel.ChalkIndexLookup;
import chalk.planner.plan.rel.ChalkLimit;
import chalk.planner.plan.rel.ChalkPartitionedScan;
import chalk.planner.plan.rel.ChalkTableScan;
import chalk.planner.plan.rel.SourceToLocalConverter;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.Map;
import java.util.Set;
import org.apache.calcite.plan.volcano.RelSubset;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.core.Join;
import org.apache.calcite.rel.core.Project;
import org.apache.calcite.rel.core.TableScan;
import org.apache.calcite.rel.core.Union;
import org.apache.calcite.rel.metadata.RelMetadataQuery;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * What a join made in Chalk fetches from each database, by estimate: the rows a source is asked for,
 * whatever Chalk then filters, groups or unites them into. It is what {@code local_join_max_rows}
 * limits, one source at a time.
 *
 * <p>A source is in this process or it is not, and only its declared kind says which: a database read
 * by a plain scan, for want of capabilities or of leave to push, is fetched as much as one that is
 * sent a query. A read counts towards the nearest join above it, so none counts twice.
 */
final class FetchedRows {
  private final RelMetadataQuery mq;
  private final Map<String, Double> bySource = new LinkedHashMap<>();

  private FetchedRows(RelMetadataQuery mq) {
    this.mq = mq;
  }

  /** The rows {@code join} fetches from each source that isn't in this process, by source id. */
  static Map<String, Double> of(Join join, JoinPolicy policy) {
    // The guess is taken of every table that has no count, so the answer is in rows throughout.
    ChalkTable.PricingScope assumed = ChalkTable.assuming(policy.unknownRowCount());
    try {
      FetchedRows fetched = new FetchedRows(RelMetadataQuery.instance());
      join.getInputs().forEach(input -> fetched.add(input, Double.POSITIVE_INFINITY));
      return fetched.bySource;
    } finally {
      assumed.close();
    }
  }

  /** The rows {@code rel} gives, a table without a count taken to have the policy's number. */
  static double estimate(RelNode rel, JoinPolicy policy) {
    if (tablesOfUnknownSize(rel, null).isEmpty()) {
      return rowsOf(rel, rel.getCluster().getMetadataQuery());
    }
    ChalkTable.PricingScope assumed = ChalkTable.assuming(policy.unknownRowCount());
    try {
      return rowsOf(rel, RelMetadataQuery.instance());
    } finally {
      assumed.close();
    }
  }

  private static double rowsOf(RelNode rel, RelMetadataQuery mq) {
    Double rows = mq.getRowCount(rel);
    return rows == null ? Double.MAX_VALUE : rows;
  }

  /** The tables of {@code source} under {@code rel} that nobody has counted; null is any source. */
  static Set<String> tablesOfUnknownSize(RelNode rel, @Nullable String source) {
    Set<String> found = new LinkedHashSet<>();
    collectUnknown(rel, source, found);
    return found;
  }

  private static void collectUnknown(RelNode rel, @Nullable String source, Set<String> found) {
    RelNode node = resolve(rel);
    ChalkTable table = node instanceof TableScan scan ? scan.getTable().unwrap(ChalkTable.class) : null;
    if (table != null
        && isFetched(table)
        && table.rowCount() == null
        && (source == null || source.equals(table.sourceId()))) {
      found.add(table.schemaName() + "." + table.tableName());
    }
    node.getInputs().forEach(input -> collectUnknown(input, source, found));
  }

  /** @param most how many rows what is above will read before it stops */
  private void add(RelNode rel, double most) {
    RelNode node = resolve(rel);
    if (node instanceof Join) {
      return; // its reads are its own
    }
    if (node instanceof SourceToLocalConverter boundary) {
      count(boundary.sourceId(), node, most);
      return;
    }
    ChalkTable table =
        node instanceof ChalkTableScan scan
            ? scan.chalkTable()
            : node instanceof ChalkIndexLookup lookup ? lookup.chalkTable() : null;
    if (table != null && isFetched(table)) {
      count(table.sourceId(), node, most);
      return;
    }

    double each = Double.POSITIVE_INFINITY;
    if (node instanceof ChalkLimit limit) {
      each = most;
      if (limit.fetchValue() != null && limit.offsetValue() != null) {
        each = Math.min(most, (double) limit.fetchValue() + limit.offsetValue());
      }
    } else if (node instanceof Project
        || node instanceof Union
        || node instanceof ChalkPartitionedScan) {
      each = most;
    } else if (node instanceof ChalkFilter filter && most < Double.POSITIVE_INFINITY) {
      // It reads on until enough rows pass.
      double kept = rowsOf(filter, mq) / Math.max(1, rowsOf(filter.getInput(), mq));
      each = kept > 0 ? most / kept : Double.POSITIVE_INFINITY;
    }
    for (RelNode input : node.getInputs()) {
      add(input, each);
    }
  }

  private void count(String source, RelNode read, double most) {
    bySource.merge(source, Math.min(most, rowsOf(read, mq)), Double::sum);
  }

  private static boolean isFetched(ChalkTable table) {
    return table.sourceKind() == SourceKind.SOURCE_KIND_REMOTE;
  }

  private static RelNode resolve(RelNode rel) {
    if (rel instanceof RelSubset subset) {
      RelNode best = subset.getBest();
      return best != null ? best : subset.getOriginal();
    }
    return rel;
  }
}
