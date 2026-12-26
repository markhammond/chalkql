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
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexInputRef;
import org.apache.calcite.rex.RexLiteral;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.type.SqlTypeUtil;
import org.apache.calcite.util.NlsString;
import org.checkerframework.checker.nullness.qual.Nullable;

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

  /**
   * Whether {@code expression}, over {@code input}'s row, operates on a marked column. A comparison
   * that design 88 §3.3 lets through for a {@code char(n)} is not counted: see {@link #padded}.
   */
  public static boolean operatedOn(RelNode input, RexNode expression, RelMetadataQuery mq) {
    return operatedOn(input, expression, mq, true);
  }

  /**
   * The same, for a dialect that does or doesn't convert a UTF-16 column (design 93,
   * {@code Column.utf16_in_source}) to a character set that orders by code point. Where it does, the
   * SQL written converts what needs it and the column is no obstacle; where it doesn't, anything but
   * an equality over the column as stored counts.
   */
  public static boolean operatedOn(
      RelNode input, RexNode expression, RelMetadataQuery mq, boolean convertsUtf16) {
    if (expression instanceof RexInputRef) {
      return false; // read, not operated on
    }
    if (expression instanceof RexCall call) {
      SqlKind kind = call.getKind();
      if (kind == SqlKind.AND || kind == SqlKind.OR || kind == SqlKind.NOT) {
        for (RexNode operand : call.getOperands()) {
          if (operatedOn(input, operand, mq, convertsUtf16)) {
            return true;
          }
        }
        return false;
      }
      if (padded(input, call, mq)) {
        return false;
      }
    }
    for (int field : RelOptUtil.InputFinder.bits(expression)) {
      if (differs(input, field, mq)) {
        return true;
      }
    }
    if (!convertsUtf16 && !equalityAsStored(expression)) {
      for (int field : RelOptUtil.InputFinder.bits(expression)) {
        if (utf16(input, field, mq)) {
          return true;
        }
      }
    }
    return false;
  }

  /**
   * The comparisons a UTF-16 column answers as Chalk does as stored: equality, its negation and
   * {@code IS [NOT] DISTINCT FROM}, an {@code IN} or a {@code NOT IN} list, and {@code IS [NOT]
   * NULL}, over bare columns, literals and parameters.
   */
  public static boolean equalityAsStored(RexNode expression) {
    if (!(expression instanceof RexCall call)) {
      return false;
    }
    switch (call.getKind()) {
      case EQUALS, NOT_EQUALS, IS_DISTINCT_FROM, IS_NOT_DISTINCT_FROM, IS_NULL, IS_NOT_NULL -> {}
      case SEARCH -> {
        if (!(call.getOperands().get(1) instanceof RexLiteral literal)) {
          return false;
        }
        org.apache.calcite.util.Sarg<?> sarg = literal.getValueAs(org.apache.calcite.util.Sarg.class);
        if (!sarg.isPoints() && !sarg.isComplementedPoints()) {
          return false;
        }
      }
      default -> {
        return false;
      }
    }
    for (RexNode operand : call.getOperands()) {
      if (!(operand instanceof RexInputRef
          || operand instanceof RexLiteral
          || operand instanceof org.apache.calcite.rex.RexDynamicParam)) {
        return false;
      }
    }
    return true;
  }

  /** Whether any of {@code expressions} does. */
  public static boolean operatedOn(
      RelNode input, List<? extends RexNode> expressions, RelMetadataQuery mq) {
    return operatedOn(input, expressions, mq, true);
  }

  /** The same, for a dialect that does or doesn't convert a UTF-16 column. */
  public static boolean operatedOn(
      RelNode input, List<? extends RexNode> expressions, RelMetadataQuery mq, boolean convertsUtf16) {
    for (RexNode expression : expressions) {
      if (operatedOn(input, expression, mq, convertsUtf16)) {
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
    return operatedOn(aggregate, mq, true);
  }

  /**
   * The same, for a dialect that does or doesn't convert a UTF-16 column: grouping by one and
   * counting it are equality; any other aggregate of it, and ordering within one, need the
   * conversion.
   */
  public static boolean operatedOn(Aggregate aggregate, RelMetadataQuery mq, boolean convertsUtf16) {
    RelNode input = aggregate.getInput();
    if (!convertsUtf16) {
      for (AggregateCall call : aggregate.getAggCallList()) {
        if (call.getAggregation().getKind() != SqlKind.COUNT) {
          for (int argument : call.getArgList()) {
            if (utf16(input, argument, mq)) {
              return true;
            }
          }
        }
        for (RelFieldCollation field : call.getCollation().getFieldCollations()) {
          if (utf16(input, field.getFieldIndex(), mq)) {
            return true;
          }
        }
      }
    }
    // Grouping is equality, and a char(n) groups as Chalk does within its one length (§3.3).
    for (int key : aggregate.getGroupSet()) {
      if (differs(input, key, mq) && paddedLength(input, key, mq) <= 0) {
        return true;
      }
    }
    for (AggregateCall call : aggregate.getAggCallList()) {
      boolean count = call.getAggregation().getKind() == SqlKind.COUNT;
      if (!(count && !call.isDistinct())) {
        for (int argument : call.getArgList()) {
          // COUNT(DISTINCT padded) is grouping again; anything else orders or transforms.
          boolean distinctPadded =
              count && call.isDistinct() && paddedLength(input, argument, mq) > 0;
          if (differs(input, argument, mq) && !distinctPadded) {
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
    return anyDiffers(input, fields, mq, true);
  }

  /** The same, a UTF-16 column counting where the dialect doesn't convert one: an order needs it. */
  public static boolean anyDiffers(
      RelNode input, List<RelFieldCollation> fields, RelMetadataQuery mq, boolean convertsUtf16) {
    for (RelFieldCollation field : fields) {
      if (differs(input, field.getFieldIndex(), mq)
          || (!convertsUtf16 && utf16(input, field.getFieldIndex(), mq))) {
        return true;
      }
    }
    return false;
  }

  /**
   * Whether field {@code index} of {@code input} comes from a column its source holds as UTF-16
   * ({@code Column.utf16_in_source}, design 93), through any origin the metadata names.
   */
  public static boolean utf16(RelNode input, int index, RelMetadataQuery mq) {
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
      int ordinal = ordinalOf(origin);
      if (table != null
          && ordinal >= 0
          && ordinal < table.descriptor().getColumnsCount()
          && table.column(ordinal).getUtf16InSource()) {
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

  /**
   * A comparison a {@code char(n)} answers as Chalk does (design 88 §3.3). The source's equality
   * ignores trailing spaces and Chalk's compares the padded values it reads back; when every side
   * is padded to the same n they agree, and they disagree as soon as one side is not: a
   * {@code char(6)}, a {@code text}, a literal of another length, a parameter. So:
   *
   * <ul>
   *   <li>{@code =} and {@code <>} where every operand is a padded column of one length n or a
   *       literal of exactly n characters, at least one being a column;
   *   <li>a points-only {@code SEARCH} (an {@code IN} list) over such a column, every point exactly n
   *       characters long;
   *   <li>{@code LIKE} over such a column: PostgreSQL matches the padded value, as Chalk does.
   * </ul>
   *
   * <p>An order between such values is none of these: PostgreSQL orders them without their
   * trailing spaces, so {@code 'a'} sorts before {@code 'a\t'} there and after it by code point.
   */
  private static boolean padded(RelNode input, RexCall call, RelMetadataQuery mq) {
    switch (call.getKind()) {
      case EQUALS, NOT_EQUALS -> {
        int length = -1;
        for (RexNode operand : call.getOperands()) {
          int n = operand instanceof RexInputRef ref ? paddedLength(input, ref.getIndex(), mq) : -1;
          if (n > 0) {
            if (length > 0 && length != n) {
              return false;
            }
            length = n;
          } else if (characterText(operand) == null) {
            return false;
          }
        }
        if (length <= 0) {
          return false;
        }
        for (RexNode operand : call.getOperands()) {
          String text = characterText(operand);
          if (text != null && text.codePointCount(0, text.length()) != length) {
            return false;
          }
        }
        return true;
      }
      case SEARCH -> {
        if (!(call.getOperands().get(0) instanceof RexInputRef ref)
            || !(call.getOperands().get(1) instanceof RexLiteral literal)) {
          return false;
        }
        int length = paddedLength(input, ref.getIndex(), mq);
        org.apache.calcite.util.Sarg<?> sarg = literal.getValueAs(org.apache.calcite.util.Sarg.class);
        if (length <= 0 || sarg == null || !sarg.isPoints()) {
          return false;
        }
        for (com.google.common.collect.Range<?> range : sarg.rangeSet.asRanges()) {
          Object point = range.lowerEndpoint();
          String text = point instanceof NlsString nls ? nls.getValue() : null;
          if (text == null || text.codePointCount(0, text.length()) != length) {
            return false;
          }
        }
        return true;
      }
      case LIKE -> {
        if (!"LIKE".equals(call.getOperator().getName())
            || !(call.getOperands().get(0) instanceof RexInputRef ref)
            || paddedLength(input, ref.getIndex(), mq) <= 0) {
          return false;
        }
        for (RexNode operand : call.getOperands().subList(1, call.getOperands().size())) {
          for (int field : RelOptUtil.InputFinder.bits(operand)) {
            if (differs(input, field, mq)) {
              return false;
            }
          }
        }
        return true;
      }
      default -> {
        return false;
      }
    }
  }

  /** A character literal's text, or null. */
  private static @Nullable String characterText(RexNode node) {
    return node instanceof RexLiteral literal && SqlTypeUtil.inCharFamily(literal.getType())
        ? literal.getValueAs(String.class)
        : null;
  }

  /**
   * The padded length every origin of field {@code index} shares (design 88 §3.3), or -1 where a
   * field is not a marked {@code char(n)} through and through: unmarked, marked for another reason,
   * of mixed lengths, or of no origin the metadata can name.
   */
  static int paddedLength(RelNode input, int index, RelMetadataQuery mq) {
    if (index < 0 || index >= input.getRowType().getFieldCount()) {
      return -1;
    }
    Set<RelColumnOrigin> origins = mq.getColumnOrigins(input, index);
    if (origins == null || origins.isEmpty()) {
      return -1;
    }
    int length = -1;
    for (RelColumnOrigin origin : origins) {
      ChalkTable table = origin.getOriginTable().unwrap(ChalkTable.class);
      int ordinal = ordinalOf(origin);
      if (table == null || ordinal < 0 || ordinal >= table.descriptor().getColumnsCount()) {
        return -1;
      }
      chalk.ir.v1.Column column = table.column(ordinal);
      int n = column.getStringsDifferInSource() ? column.getPaddedLength() : 0;
      if (n <= 0 || (length > 0 && length != n)) {
        return -1;
      }
      length = n;
    }
    return length;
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
