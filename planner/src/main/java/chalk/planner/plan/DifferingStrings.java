package chalk.planner.plan;

import chalk.planner.catalog.ChalkTable;
import chalk.planner.plan.rel.ProjectedRelOptTable;
import java.util.List;
import java.util.Set;
import org.apache.calcite.plan.RelOptUtil;
import org.apache.calcite.rel.RelFieldCollation;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.core.Aggregate;
import org.apache.calcite.rel.core.AggregateCall;
import org.apache.calcite.rel.metadata.RelColumnOrigin;
import org.apache.calcite.rel.metadata.RelMetadataQuery;
import org.apache.calcite.rex.RexInputRef;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.type.SqlTypeUtil;

/**
 * Columns whose source treats their strings otherwise than Chalk, whatever its dialect profile says
 * (design 88, F326): a PostgreSQL {@code char(n)}, whose string functions drop the padding Chalk
 * reads back; a {@code citext}, which ignores case; a column under a nondeterministic collation.
 * The catalog marks one with {@code Column.strings_differ_in_source}.
 *
 * <p>Every string operation on such a column stays in Chalk: a comparison, a {@code LIKE}, a
 * string function, a cast, a grouping key, a {@code DISTINCT}, an aggregate other than a plain
 * {@code COUNT}, a sort key. Reading the column is not an operation on it, so a bare reference is
 * still sent and the column is fetched as it always was; Chalk does the rest over what it fetched.
 *
 * <p>A field is traced to its column through {@code RelMetadataQuery.getColumnOrigins}, as the
 * taint check traces one, through a pushed-down projection included. Only a string field is traced,
 * so a source with no marked column pays one type test per field an operation reads.
 */
public final class DifferingStrings {
  private DifferingStrings() {}

  /** Whether {@code expression}, over {@code input}'s row, operates on a marked column. */
  public static boolean operatedOn(RelNode input, RexNode expression, RelMetadataQuery mq) {
    if (expression instanceof RexInputRef) {
      return false; // read, not operated on
    }
    for (int field : RelOptUtil.InputFinder.bits(expression)) {
      if (differs(input, field, mq)) {
        return true;
      }
    }
    return false;
  }

  /** Whether any of {@code expressions} does. */
  public static boolean operatedOn(
      RelNode input, List<? extends RexNode> expressions, RelMetadataQuery mq) {
    for (RexNode expression : expressions) {
      if (operatedOn(input, expression, mq)) {
        return true;
      }
    }
    return false;
  }

  /**
   * Whether {@code aggregate} groups by a marked column, or aggregates or orders one in any way
   * but counting it: a {@code COUNT} that is not {@code DISTINCT} only asks whether a value is
   * there, which no source answers otherwise.
   */
  public static boolean operatedOn(Aggregate aggregate, RelMetadataQuery mq) {
    RelNode input = aggregate.getInput();
    for (int key : aggregate.getGroupSet()) {
      if (differs(input, key, mq)) {
        return true;
      }
    }
    for (AggregateCall call : aggregate.getAggCallList()) {
      boolean counts = call.getAggregation().getKind() == SqlKind.COUNT && !call.isDistinct();
      if (!counts) {
        for (int argument : call.getArgList()) {
          if (differs(input, argument, mq)) {
            return true;
          }
        }
      }
      for (RelFieldCollation field : call.getCollation().getFieldCollations()) {
        if (differs(input, field.getFieldIndex(), mq)) {
          return true;
        }
      }
    }
    return false;
  }

  /** Whether any of {@code fields} of {@code input}, sort keys say, is a marked column. */
  public static boolean anyDiffers(RelNode input, List<RelFieldCollation> fields, RelMetadataQuery mq) {
    for (RelFieldCollation field : fields) {
      if (differs(input, field.getFieldIndex(), mq)) {
        return true;
      }
    }
    return false;
  }

  /**
   * Whether field {@code index} of {@code input} comes from a marked column. A field whose origin
   * the metadata cannot name is taken as unmarked: the same reading the taint check makes, and the
   * one every source with no marked column needs.
   */
  public static boolean differs(RelNode input, int index, RelMetadataQuery mq) {
    if (index < 0 || index >= input.getRowType().getFieldCount()) {
      return false;
    }
    if (!SqlTypeUtil.inCharFamily(input.getRowType().getFieldList().get(index).getType())) {
      return false;
    }
    Set<RelColumnOrigin> origins = mq.getColumnOrigins(input, index);
    if (origins == null) {
      return false;
    }
    for (RelColumnOrigin origin : origins) {
      ChalkTable table = origin.getOriginTable().unwrap(ChalkTable.class);
      if (table == null) {
        continue;
      }
      int ordinal = ordinalOf(origin);
      if (ordinal >= 0
          && ordinal < table.descriptor().getColumnsCount()
          && table.column(ordinal).getStringsDifferInSource()) {
        return true;
      }
    }
    return false;
  }

  /** An origin's ordinal in the table's own numbering, seeing through a pushed-down projection. */
  private static int ordinalOf(RelColumnOrigin origin) {
    ProjectedRelOptTable projected = origin.getOriginTable().unwrap(ProjectedRelOptTable.class);
    int ordinal = origin.getOriginColumnOrdinal();
    if (projected != null && ordinal >= 0 && ordinal < projected.projection().size()) {
      return projected.projection().get(ordinal);
    }
    return ordinal;
  }
}
