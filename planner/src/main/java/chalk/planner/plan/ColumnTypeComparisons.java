package chalk.planner.plan;

import com.google.common.collect.BoundType;
import com.google.common.collect.Range;
import com.google.common.collect.RangeSet;
import com.google.common.collect.TreeRangeSet;
import java.math.BigDecimal;
import java.math.RoundingMode;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexLiteral;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.rex.RexUnknownAs;
import org.apache.calcite.rex.RexUtil;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.sql.type.SqlTypeUtil;
import org.apache.calcite.util.Sarg;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * A comparison of an expression with a constant, written over the expression itself (F362, D389).
 *
 * <p>SQL compares two numbers in a type both fit, so Calcite casts a column up to its constant's
 * type: {@code trade_count >= 2.5} over an INTEGER becomes {@code CAST(trade_count AS DECIMAL(11,
 * 1)) >= 2.5}, and the constant cannot move to the column's type, since 2.5 has no INTEGER. A
 * database then compares a computed value, and none of PostgreSQL, SQLite and DuckDB uses an index
 * or a column's statistics for it (measured 2026-12-18): PostgreSQL and SQLite scan, DuckDB
 * evaluates the cast row by row. And {@code FLOOR(x) = k} is a computed value however it is cast.
 *
 * <p>Where the cast loses nothing, every value of the column has the same place among the
 * constant's values as among its own, so the comparison is the same over the column with the
 * constant moved to the column's type, rounding it the way the comparison points: {@code
 * trade_count >= 2.5} is {@code trade_count >= 3}, {@code trade_count > 2.5} is {@code trade_count
 * > 2} (as {@code >= 3}), and {@code trade_count = 2.5} holds for no value. {@code FLOOR(x)} and
 * {@code CEIL(x)} are steps, so a comparison with one is a range of {@code x}: {@code FLOOR(x) = k}
 * is {@code x >= k AND x < k + 1}. Each condition is read as the ranges of its operand it holds for
 * ({@link Sarg}), mapped through the cast or the step to the operand inside, fitted to that
 * operand's type, and written back as comparisons, or as a {@code SEARCH} where it is several
 * ranges. A NULL operand answers as it did: the ranges carry the condition's {@code nullAs}.
 *
 * <p>A constant with more places than its operand is fitted to the operand's type with no cast to take
 * off, which is so where the two share no type (F511): {@code SUM(price) > 100.005} over a {@code DECIMAL(38, 2)} is
 * {@code SUM(price) >= 100.01}.
 *
 * <p>Left as written: a cast that may lose something (a BIGINT or a fraction to a double, a wider
 * type to a narrower), a comparison with a parameter, whose value is not known while planning, and
 * {@code FLOOR(x) <> k} over a double, true for a NaN, which no range of {@code x} holds.
 */
public final class ColumnTypeComparisons {

  private ColumnTypeComparisons() {}

  /** The condition with each such comparison written over its operand, or itself if none was. */
  public static RexNode rewrite(RexBuilder rex, RexNode condition) {
    return condition.accept(new Shuttle(rex));
  }

  /**
   * A {@code SEARCH} with any constant that has more places than its operand fitted to the operand's
   * type, or itself where none has: what a filter's has had already, for one in a {@code SELECT} list.
   */
  public static RexNode fitted(RexBuilder rex, RexCall search) {
    Condition condition = condition(search);
    Condition fitted = condition == null ? null : fitted(condition);
    return fitted == null ? search : write(rex, fitted);
  }

  private static final class Shuttle extends RexShuttle {
    private final RexBuilder rex;

    Shuttle(RexBuilder rex) {
      this.rex = rex;
    }

    @Override
    public RexNode visitCall(RexCall call) {
      RexNode visited = super.visitCall(call);
      if (!(visited instanceof RexCall inner)) {
        return visited;
      }
      RexNode reduced = reduce(rex, inner);
      return reduced != null ? reduced : visited;
    }
  }

  /**
   * A condition on one expression: the ranges of its values the condition holds for, what a NULL
   * gives, whether it came from {@code <>}, whose ranges leave out a double's NaN, and whether one of
   * its constants has more places than the operand's type, which holds no such number.
   */
  private record Condition(
      RexNode operand,
      RangeSet<BigDecimal> ranges,
      RexUnknownAs nullAs,
      boolean notEquals,
      boolean finer) {}

  private static @Nullable RexNode reduce(RexBuilder rex, RexCall call) {
    Condition condition = condition(call);
    if (condition == null) {
      return null;
    }
    Condition peeled = condition;
    for (Condition next = peel(peeled); next != null; next = peel(peeled)) {
      peeled = next;
    }
    if (peeled == condition) {
      peeled = fitted(condition);
    }
    return peeled == null ? null : write(rex, peeled);
  }

  /** The condition with its constants fitted to its operand's type, or null where they are already. */
  private static @Nullable Condition fitted(Condition condition) {
    RangeSet<BigDecimal> fitted =
        condition.finer() ? fit(condition.ranges(), condition.operand().getType()) : null;
    return fitted == null
        ? null
        : new Condition(
            condition.operand(), fitted, condition.nullAs(), condition.notEquals(), false);
  }

  private static RexNode write(RexBuilder rex, Condition peeled) {
    RelDataType type =
        rex.getTypeFactory().createTypeWithNullability(peeled.operand().getType(), false);
    return RexUtil.sargRef(
        SqlParserPos.ZERO,
        rex,
        peeled.operand(),
        Sarg.of(peeled.nullAs(), peeled.ranges()),
        type,
        RexUnknownAs.UNKNOWN);
  }

  // --------------------------------------------------------------------- reading a condition

  private static @Nullable Condition condition(RexCall call) {
    if (call.getKind() == SqlKind.SEARCH) {
      return search(call);
    }
    if (call.getOperands().size() != 2) {
      return null;
    }
    SqlKind kind = call.getKind();
    RexNode left = call.getOperands().get(0);
    RexNode right = call.getOperands().get(1);
    RexNode operand;
    RexLiteral literal;
    if (right instanceof RexLiteral r && !(left instanceof RexLiteral)) {
      operand = left;
      literal = r;
    } else if (left instanceof RexLiteral l && !(right instanceof RexLiteral)) {
      operand = right;
      literal = l;
      kind = kind.reverse();
    } else {
      return null;
    }
    if (!SqlTypeUtil.isNumeric(operand.getType())
        || !SqlTypeUtil.isNumeric(literal.getType())
        || literal.isNull()) {
      return null;
    }
    BigDecimal value = value(literal);
    if (value == null) {
      return null;
    }
    RangeSet<BigDecimal> ranges = TreeRangeSet.create();
    switch (kind) {
      case EQUALS -> ranges.add(Range.singleton(value));
      case NOT_EQUALS -> {
        ranges.add(Range.lessThan(value));
        ranges.add(Range.greaterThan(value));
      }
      case LESS_THAN -> ranges.add(Range.lessThan(value));
      case LESS_THAN_OR_EQUAL -> ranges.add(Range.atMost(value));
      case GREATER_THAN -> ranges.add(Range.greaterThan(value));
      case GREATER_THAN_OR_EQUAL -> ranges.add(Range.atLeast(value));
      default -> {
        return null;
      }
    }
    return new Condition(
        operand,
        ranges,
        RexUnknownAs.UNKNOWN,
        kind == SqlKind.NOT_EQUALS,
        finer(ranges, operand.getType()) || finer(literal.getType(), operand.getType()));
  }

  private static @Nullable Condition search(RexCall call) {
    RexNode operand = call.getOperands().get(0);
    if (!SqlTypeUtil.isNumeric(operand.getType())
        || !(call.getOperands().get(1) instanceof RexLiteral literal)) {
      return null;
    }
    Sarg<?> sarg = literal.getValueAs(Sarg.class);
    if (sarg == null) {
      return null;
    }
    boolean approximate = SqlTypeUtil.isApproximateNumeric(literal.getType());
    RangeSet<BigDecimal> ranges = TreeRangeSet.create();
    for (Range<?> range : sarg.rangeSet.asRanges()) {
      BigDecimal lower = null;
      BigDecimal upper = null;
      if (range.hasLowerBound()) {
        lower = exact(range.lowerEndpoint(), approximate);
        if (lower == null) {
          return null;
        }
      }
      if (range.hasUpperBound()) {
        upper = exact(range.upperEndpoint(), approximate);
        if (upper == null) {
          return null;
        }
      }
      Range<BigDecimal> exact =
          range(
              lower,
              range.hasLowerBound() ? range.lowerBoundType() : null,
              upper,
              range.hasUpperBound() ? range.upperBoundType() : null);
      if (exact != null) {
        ranges.add(exact);
      }
    }
    return new Condition(
        operand,
        ranges,
        sarg.nullAs,
        false,
        finer(ranges, operand.getType()));
  }

  /**
   * Whether a bound has more places than an exact type. The values are read and not the constant's
   * type, since Calcite writes a list of constants in the operand's type and leaves each its places.
   */
  private static boolean finer(RangeSet<BigDecimal> ranges, RelDataType type) {
    if (!SqlTypeUtil.isExactNumeric(type)) {
      return false;
    }
    int places = scale(type);
    for (Range<BigDecimal> range : ranges.asRanges()) {
      if ((range.hasLowerBound() && scale(range.lowerEndpoint()) > places)
          || (range.hasUpperBound() && scale(range.upperEndpoint()) > places)) {
        return true;
      }
    }
    return false;
  }

  private static boolean finer(RelDataType constant, RelDataType type) {
    return SqlTypeUtil.isExactNumeric(type)
        && SqlTypeUtil.isExactNumeric(constant)
        && scale(constant) > scale(type);
  }

  /**
   * A literal's value. A double's is the value it holds, not the digits it was written with: a
   * literal written with more digits than a double keeps is a different number from its digits,
   * and rounding it towards a whole number could land on the other side of one.
   */
  private static @Nullable BigDecimal value(RexLiteral literal) {
    if (SqlTypeUtil.isApproximateNumeric(literal.getType())) {
      Double value = literal.getValueAs(Double.class);
      return value == null || value.isNaN() || value.isInfinite() ? null : new BigDecimal(value);
    }
    return literal.getValueAs(BigDecimal.class);
  }

  private static @Nullable BigDecimal exact(Object bound, boolean approximate) {
    if (!(bound instanceof BigDecimal value)) {
      return null;
    }
    if (!approximate) {
      return value;
    }
    double held = value.doubleValue();
    return Double.isFinite(held) ? new BigDecimal(held) : null;
  }

  // --------------------------------------------------------------------- moving the condition in

  /** The condition one step in: through a cast that loses nothing, or through FLOOR or CEIL. */
  private static @Nullable Condition peel(Condition condition) {
    if (!(condition.operand() instanceof RexCall call) || call.getOperands().size() != 1) {
      return null;
    }
    RexNode inner = call.getOperands().get(0);
    RangeSet<BigDecimal> moved;
    switch (call.getKind()) {
      case CAST -> {
        if (!lossless(inner.getType(), call.getType())) {
          return null;
        }
        moved = condition.ranges();
      }
      case FLOOR, CEIL -> {
        if (!SqlTypeUtil.isNumeric(inner.getType())
            || (condition.notEquals() && SqlTypeUtil.isApproximateNumeric(inner.getType()))) {
          return null;
        }
        moved = TreeRangeSet.create();
        for (Range<BigDecimal> range : condition.ranges().asRanges()) {
          Range<BigDecimal> step = call.getKind() == SqlKind.FLOOR ? floor(range) : ceil(range);
          if (step != null) {
            moved.add(step);
          }
        }
      }
      default -> {
        return null;
      }
    }
    RangeSet<BigDecimal> fitted = fit(moved, inner.getType());
    return fitted == null
        ? null
        : new Condition(inner, fitted, condition.nullAs(), condition.notEquals(), false);
  }

  /**
   * The values of {@code x} whose {@code FLOOR} is in the range: {@code FLOOR(x) >= L} is {@code x
   * >= CEIL(L)}, {@code FLOOR(x) > L} is {@code x >= FLOOR(L) + 1}, {@code FLOOR(x) <= U} is {@code
   * x < FLOOR(U) + 1}, and {@code FLOOR(x) < U} is {@code x < CEIL(U)}.
   */
  private static @Nullable Range<BigDecimal> floor(Range<BigDecimal> range) {
    BigDecimal lower = null;
    BigDecimal upper = null;
    if (range.hasLowerBound()) {
      BigDecimal at = range.lowerEndpoint();
      lower = range.lowerBoundType() == BoundType.CLOSED ? up(at) : down(at).add(BigDecimal.ONE);
    }
    if (range.hasUpperBound()) {
      BigDecimal at = range.upperEndpoint();
      upper = range.upperBoundType() == BoundType.CLOSED ? down(at).add(BigDecimal.ONE) : up(at);
    }
    return range(
        lower,
        lower == null ? null : BoundType.CLOSED,
        upper,
        upper == null ? null : BoundType.OPEN);
  }

  /**
   * The values of {@code x} whose {@code CEIL} is in the range: {@code CEIL(x) >= L} is {@code x >
   * CEIL(L) - 1}, {@code CEIL(x) > L} is {@code x > FLOOR(L)}, {@code CEIL(x) <= U} is {@code x <=
   * FLOOR(U)}, and {@code CEIL(x) < U} is {@code x <= CEIL(U) - 1}.
   */
  private static @Nullable Range<BigDecimal> ceil(Range<BigDecimal> range) {
    BigDecimal lower = null;
    BigDecimal upper = null;
    if (range.hasLowerBound()) {
      BigDecimal at = range.lowerEndpoint();
      lower = range.lowerBoundType() == BoundType.CLOSED ? up(at).subtract(BigDecimal.ONE) : down(at);
    }
    if (range.hasUpperBound()) {
      BigDecimal at = range.upperEndpoint();
      upper = range.upperBoundType() == BoundType.CLOSED ? down(at) : up(at).subtract(BigDecimal.ONE);
    }
    return range(
        lower,
        lower == null ? null : BoundType.OPEN,
        upper,
        upper == null ? null : BoundType.CLOSED);
  }

  private static BigDecimal up(BigDecimal value) {
    return value.setScale(0, RoundingMode.CEILING);
  }

  private static BigDecimal down(BigDecimal value) {
    return value.setScale(0, RoundingMode.FLOOR);
  }

  // --------------------------------------------------------------------- fitting to a type

  /** Why a bound fits a type, or what it says once it cannot. */
  private enum Fit {
    VALUE,
    NO_BOUND,
    NOTHING,
    CANNOT
  }

  private record Bound(Fit fit, @Nullable BigDecimal value, @Nullable BoundType type) {}

  /**
   * The ranges written in {@code type}'s values. An exact type rounds a bound it cannot hold the
   * way the bound points, a lower one up and an upper one down, both then closed; a bound beyond
   * the type's values is no bound, or leaves nothing of its range. A double or a float holds only
   * the whole numbers the steps give it, and only below 2^53 or 2^24; anything else is not fitted.
   */
  private static @Nullable RangeSet<BigDecimal> fit(RangeSet<BigDecimal> ranges, RelDataType type) {
    RangeSet<BigDecimal> fitted = TreeRangeSet.create();
    for (Range<BigDecimal> range : ranges.asRanges()) {
      Bound lower = range.hasLowerBound() ? lower(range, type) : null;
      Bound upper = range.hasUpperBound() ? upper(range, type) : null;
      if ((lower != null && lower.fit() == Fit.CANNOT) || (upper != null && upper.fit() == Fit.CANNOT)) {
        return null;
      }
      if ((lower != null && lower.fit() == Fit.NOTHING) || (upper != null && upper.fit() == Fit.NOTHING)) {
        continue;
      }
      boolean hasLower = lower != null && lower.fit() == Fit.VALUE;
      boolean hasUpper = upper != null && upper.fit() == Fit.VALUE;
      Range<BigDecimal> written =
          range(
              hasLower ? lower.value() : null,
              hasLower ? lower.type() : null,
              hasUpper ? upper.value() : null,
              hasUpper ? upper.type() : null);
      if (written != null) {
        fitted.add(written);
      }
    }
    return fitted;
  }

  private static Bound lower(Range<BigDecimal> range, RelDataType type) {
    BigDecimal at = range.lowerEndpoint();
    BoundType bound = range.lowerBoundType();
    if (SqlTypeUtil.isApproximateNumeric(type)) {
      return holds(type, at) ? new Bound(Fit.VALUE, at, bound) : new Bound(Fit.CANNOT, null, null);
    }
    BigDecimal max = max(type);
    if (at.compareTo(max) > 0 || (at.compareTo(max) == 0 && bound == BoundType.OPEN)) {
      return new Bound(Fit.NOTHING, null, null);
    }
    if (at.compareTo(max.negate().subtract(minExtra(type))) < 0) {
      return new Bound(Fit.NO_BOUND, null, null);
    }
    int scale = scale(type);
    if (scale(at) <= scale) {
      return new Bound(Fit.VALUE, at.setScale(scale, RoundingMode.UNNECESSARY), bound);
    }
    BigDecimal rounded = at.setScale(scale, RoundingMode.CEILING);
    return rounded.compareTo(max) > 0
        ? new Bound(Fit.NOTHING, null, null)
        : new Bound(Fit.VALUE, rounded, BoundType.CLOSED);
  }

  private static Bound upper(Range<BigDecimal> range, RelDataType type) {
    BigDecimal at = range.upperEndpoint();
    BoundType bound = range.upperBoundType();
    if (SqlTypeUtil.isApproximateNumeric(type)) {
      return holds(type, at) ? new Bound(Fit.VALUE, at, bound) : new Bound(Fit.CANNOT, null, null);
    }
    BigDecimal min = max(type).negate().subtract(minExtra(type));
    if (at.compareTo(min) < 0 || (at.compareTo(min) == 0 && bound == BoundType.OPEN)) {
      return new Bound(Fit.NOTHING, null, null);
    }
    if (at.compareTo(max(type)) > 0) {
      return new Bound(Fit.NO_BOUND, null, null);
    }
    int scale = scale(type);
    if (scale(at) <= scale) {
      return new Bound(Fit.VALUE, at.setScale(scale, RoundingMode.UNNECESSARY), bound);
    }
    BigDecimal rounded = at.setScale(scale, RoundingMode.FLOOR);
    return rounded.compareTo(min) < 0
        ? new Bound(Fit.NOTHING, null, null)
        : new Bound(Fit.VALUE, rounded, BoundType.CLOSED);
  }

  /** Whether a double (or a float) holds this number exactly. */
  private static boolean holds(RelDataType type, BigDecimal value) {
    if (type.getSqlTypeName() == SqlTypeName.REAL) {
      float held = value.floatValue();
      return Float.isFinite(held) && new BigDecimal(held).compareTo(value) == 0;
    }
    double held = value.doubleValue();
    return Double.isFinite(held) && new BigDecimal(held).compareTo(value) == 0;
  }

  // --------------------------------------------------------------------- what a type holds

  /**
   * Whether every value of {@code from} is a value of {@code to}, so a comparison in {@code to}
   * places it exactly as one in {@code from} would. Only an exact type is asked: a whole number
   * small enough for a double's 53 bits or a float's 24 goes into one exactly, a fraction does not.
   */
  static boolean lossless(RelDataType from, RelDataType to) {
    if (!SqlTypeUtil.isExactNumeric(from) || !SqlTypeUtil.isNumeric(to)) {
      return false;
    }
    BigDecimal largest = max(from);
    BigDecimal smallest = largest.negate().subtract(minExtra(from));
    if (SqlTypeUtil.isExactNumeric(to)) {
      return scale(to) >= scale(from)
          && max(to).compareTo(largest) >= 0
          && max(to).negate().subtract(minExtra(to)).compareTo(smallest) <= 0;
    }
    if (scale(from) != 0) {
      return false;
    }
    BigDecimal limit =
        to.getSqlTypeName() == SqlTypeName.REAL
            ? BigDecimal.valueOf(1L << 24)
            : BigDecimal.valueOf(1L << 53);
    return largest.compareTo(limit) <= 0 && smallest.negate().compareTo(limit) <= 0;
  }

  /** The largest value of an exact type. */
  private static BigDecimal max(RelDataType type) {
    return switch (type.getSqlTypeName()) {
      case TINYINT -> BigDecimal.valueOf(Byte.MAX_VALUE);
      case SMALLINT -> BigDecimal.valueOf(Short.MAX_VALUE);
      case INTEGER -> BigDecimal.valueOf(Integer.MAX_VALUE);
      case BIGINT -> BigDecimal.valueOf(Long.MAX_VALUE);
      default ->
          BigDecimal.TEN.pow(type.getPrecision()).subtract(BigDecimal.ONE).movePointLeft(scale(type));
    };
  }

  /** How far an integer type reaches below the negative of its largest value: one, by two's complement. */
  private static BigDecimal minExtra(RelDataType type) {
    return SqlTypeUtil.isDecimal(type) ? BigDecimal.ZERO : BigDecimal.ONE;
  }

  private static int scale(RelDataType type) {
    return SqlTypeUtil.isDecimal(type) ? type.getScale() : 0;
  }

  /** The digits a number needs after the point. */
  private static int scale(BigDecimal value) {
    return Math.max(value.stripTrailingZeros().scale(), 0);
  }

  private static @Nullable Range<BigDecimal> range(
      @Nullable BigDecimal lower,
      @Nullable BoundType lowerType,
      @Nullable BigDecimal upper,
      @Nullable BoundType upperType) {
    if (lower == null && upper == null) {
      return Range.all();
    }
    if (lower == null) {
      return Range.upTo(upper, upperType);
    }
    if (upper == null) {
      return Range.downTo(lower, lowerType);
    }
    int order = lower.compareTo(upper);
    if (order > 0 || (order == 0 && (lowerType == BoundType.OPEN || upperType == BoundType.OPEN))) {
      return null;
    }
    return Range.range(lower, lowerType, upper, upperType);
  }
}
