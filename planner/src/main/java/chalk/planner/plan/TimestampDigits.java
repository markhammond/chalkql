package chalk.planner.plan;

import java.util.List;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlFunction;
import org.apache.calcite.sql.SqlFunctionCategory;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlWriter;
import org.apache.calcite.sql.type.OperandTypes;
import org.apache.calcite.sql.type.ReturnTypes;
import org.apache.calcite.sql.type.SqlTypeName;

/**
 * A timestamp cast to fewer digits of a second, written so the database cuts it, as ChalkQL does (F430).
 *
 * <p>ChalkQL cuts the digits a cast drops, towards the past (F253): {@code CAST(ts AS TIMESTAMP)}, which
 * is {@code TIMESTAMP(0)}, of 12:00:00.987654 is 12:00:00. PostgreSQL and DuckDB round it to 12:00:01, so
 * a value read back was a second late and a filter kept other rows. {@code DATE_TRUNC} cuts in both, and
 * to the past before 1970 as well, measured on 2026-12-23. It has a unit for whole seconds and one for
 * milliseconds; ChalkQL makes a cast to 1, 2, 4 or 5 digits itself.
 *
 * <p>Six digits are the most either database keeps in a {@code TIMESTAMP}, so a cast to six or more drops
 * none there and is sent as written. DuckDB's {@code TIMESTAMP_NS} is the exception: it is cast to six
 * digits by cutting, but towards 1970, so nanoseconds before then come back a microsecond late.
 */
public final class TimestampDigits {
  private TimestampDigits() {}

  /** The most digits of a second PostgreSQL and DuckDB keep in a {@code TIMESTAMP}. */
  private static final int KEPT = 6;

  /** {@code DATE_TRUNC('second', ts)} and {@code DATE_TRUNC('milliseconds', ts)}. */
  private static final class Cut extends SqlFunction {
    private final String unit;

    Cut(String unit) {
      super(
          "$chalk$cut_to_" + unit,
          SqlKind.OTHER_FUNCTION,
          ReturnTypes.ARG0,
          null,
          OperandTypes.DATETIME,
          SqlFunctionCategory.TIMEDATE);
      this.unit = unit;
    }

    @Override
    public void unparse(SqlWriter writer, SqlCall call, int leftPrec, int rightPrec) {
      SqlWriter.Frame frame = writer.startFunCall("DATE_TRUNC");
      writer.sep(",");
      writer.literal("'" + unit + "'");
      writer.sep(",");
      call.operand(0).unparse(writer, 0, 0);
      writer.endFunCall(frame);
    }
  }

  private static final Cut SECOND = new Cut("second");
  private static final Cut MILLISECOND = new Cut("milliseconds");

  /** Whether this cast gives a time or a timestamp fewer digits of a second than its type had. */
  public static boolean drops(RexCall cast) {
    RelDataType from = cast.getOperands().get(0).getType();
    RelDataType to = cast.getType();
    return hasDigits(from) && hasDigits(to) && to.getPrecision() < from.getPrecision();
  }

  private static boolean hasDigits(RelDataType type) {
    return type.getSqlTypeName() == SqlTypeName.TIME || isTimestamp(type);
  }

  private static boolean isTimestamp(RelDataType type) {
    return type.getSqlTypeName() == SqlTypeName.TIMESTAMP || UtcTimestamps.isInstant(type);
  }

  /**
   * Whether PostgreSQL and DuckDB answer this cast, one that {@link #drops} digits, as ChalkQL does once
   * it is written as {@link #shuttle} writes it. A time of day is not: {@code DATE_TRUNC} takes none.
   */
  static boolean isWritten(RexCall cast) {
    int digits = cast.getType().getPrecision();
    return isTimestamp(cast.getOperands().get(0).getType())
        && isTimestamp(cast.getType())
        && (digits == 0 || digits == 3 || digits >= KEPT);
  }

  /** Whether the database would have digits to drop, which it would round. */
  static boolean isCut(RexCall cast) {
    return drops(cast) && isWritten(cast) && cast.getType().getPrecision() < KEPT;
  }

  /**
   * Rewrites a cast of a {@code TIMESTAMP} to seconds or milliseconds into {@code DATE_TRUNC}, keeping its
   * type. Applied after {@link UtcTimestamps#shuttle}, which leaves each cast of an instant as one of its
   * wall clock.
   */
  public static RexShuttle shuttle(RexBuilder rexBuilder) {
    return new RexShuttle() {
      @Override
      public RexNode visitCall(RexCall call) {
        RexNode visited = super.visitCall(call);
        if (!(visited instanceof RexCall cast)
            || cast.getKind() != SqlKind.CAST
            || cast.getType().getSqlTypeName() != SqlTypeName.TIMESTAMP
            || !isCut(cast)) {
          return visited;
        }
        return rexBuilder.makeCall(
            cast.getType(),
            cast.getType().getPrecision() == 0 ? SECOND : MILLISECOND,
            List.of(cast.getOperands().get(0)));
      }
    };
  }
}
