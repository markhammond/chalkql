package chalk.planner.plan;

import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexDynamicParam;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlSpecialOperator;
import org.apache.calcite.sql.SqlWriter;
import org.apache.calcite.sql.type.InferTypes;
import org.apache.calcite.sql.type.OperandTypes;
import org.apache.calcite.sql.type.ReturnTypes;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.sql.type.SqlTypeUtil;

/**
 * What a {@code TIMESTAMP WITH TIME ZONE} is on a calendar, written so the database answers it in UTC,
 * as ChalkQL does (F426).
 *
 * <p>ChalkQL has no session time zone: such a timestamp is an instant, and its date, its wall clock
 * and the day after it are read in UTC. PostgreSQL and DuckDB read them in the session's time zone,
 * which is the server's or the machine's unless somebody set it. Sent as written, {@code CAST(zoned
 * AS DATE)} for 1 February 02:30 UTC came back as 31 January from a session in New York, {@code
 * zoned > at_time} compared with a wall clock five hours away, and {@code zoned + INTERVAL '1' DAY}
 * across a change of the clocks came back an hour out. {@code AT TIME ZONE 'UTC'} says the zone in
 * the statement, so the answer no longer depends on the session:
 *
 * <pre>{@code
 * CAST((zoned AT TIME ZONE 'UTC') AS DATE)
 * zoned > (at_time AT TIME ZONE 'UTC')
 * (((zoned AT TIME ZONE 'UTC') + INTERVAL '1' DAY) AT TIME ZONE 'UTC')
 * }</pre>
 *
 * <p>In both databases it turns an instant into its wall clock in the zone and a wall clock into the
 * instant it is there, so one spelling is written for both directions. A comparison keeps the column
 * bare and converts the other side, so an index on the column still answers it.
 *
 * <p>{@link #readsAZone} is the one description of what needs this. {@link #shuttle} rewrites it for a
 * dialect that is measured to read the form ({@link SourceDialects#readsInstantsInUtc}), and {@link
 * PushdownGate} keeps it in ChalkQL for every other.
 */
public final class UtcTimestamps {
  private UtcTimestamps() {}

  /**
   * {@code (x AT TIME ZONE 'UTC')}. Bracketed whole, and its operand bracketed where that is an
   * operator's call: {@code AT TIME ZONE} binds tighter than {@code +} does.
   */
  private static final class AtUtc extends SqlSpecialOperator {
    AtUtc(String name) {
      super(
          name,
          SqlKind.OTHER,
          90,
          true,
          ReturnTypes.ARG0,
          InferTypes.FIRST_KNOWN,
          OperandTypes.DATETIME);
    }

    @Override
    public void unparse(SqlWriter writer, SqlCall call, int leftPrec, int rightPrec) {
      SqlWriter.Frame frame = writer.startList("(", ")");
      call.operand(0).unparse(writer, getLeftPrec(), getRightPrec());
      writer.keyword("AT TIME ZONE");
      writer.literal("'UTC'");
      writer.endList(frame);
    }
  }

  /** An instant's wall clock in UTC: a {@code TIMESTAMP} from a {@code TIMESTAMP WITH TIME ZONE}. */
  private static final AtUtc WALL_CLOCK = new AtUtc("$chalk$utc_wall_clock");

  /** The instant a wall clock is in UTC: a {@code TIMESTAMP WITH TIME ZONE} from a {@code TIMESTAMP}. */
  private static final AtUtc INSTANT = new AtUtc("$chalk$utc_instant");

  /** Whether this is a {@code TIMESTAMP WITH TIME ZONE}. */
  public static boolean isInstant(RelDataType type) {
    return type.getSqlTypeName() == SqlTypeName.TIMESTAMP_WITH_LOCAL_TIME_ZONE;
  }

  /** Whether this is a date or a wall clock: what an instant can be compared with only in a zone. */
  private static boolean isCalendar(RelDataType type) {
    return type.getSqlTypeName() == SqlTypeName.DATE || type.getSqlTypeName() == SqlTypeName.TIMESTAMP;
  }

  /**
   * Whether a database reads its session's time zone to answer this call: an instant cast to a date, a
   * time or a wall clock, or one of those to an instant; an instant moved by days, months or years; or
   * an instant compared with a date or a wall clock, or subtracted from one.
   */
  public static boolean readsAZone(RexNode node) {
    if (!(node instanceof RexCall call)) {
      return false;
    }
    List<RexNode> operands = call.getOperands();
    if (call.getKind() == SqlKind.CAST) {
      RelDataType from = operands.get(0).getType();
      return isInstant(call.getType()) != isInstant(from)
          && SqlTypeUtil.isDatetime(call.getType())
          && SqlTypeUtil.isDatetime(from);
    }
    return movesByTheCalendar(call) || mixesTheTwo(call);
  }

  /**
   * Whether this cast reads or makes an instant and gives it fewer digits of a second than it had, {@code
   * CAST(zoned AS TIMESTAMP(0))}. ChalkQL cuts the digits; PostgreSQL rounds them, and DuckDB rounds a
   * wall clock's and keeps an instant's. So no database is sent one.
   */
  static boolean cutsAnInstantsDigits(RexCall cast) {
    RelDataType from = cast.getOperands().get(0).getType();
    RelDataType to = cast.getType();
    return (isInstant(from) || isInstant(to))
        && SqlTypeUtil.isDatetime(from)
        && SqlTypeUtil.isDatetime(to)
        && from.getSqlTypeName() != SqlTypeName.DATE
        && to.getSqlTypeName() != SqlTypeName.DATE
        && to.getPrecision() < from.getPrecision();
  }

  /** An instant plus or minus an interval that counts days, months or years. Hours are the same anywhere. */
  private static boolean movesByTheCalendar(RexCall call) {
    return isInstant(call.getType())
        && (call.getKind() == SqlKind.PLUS || call.getKind() == SqlKind.MINUS)
        && call.getOperands().stream().anyMatch(o -> countsDays(o.getType()));
  }

  private static boolean countsDays(RelDataType type) {
    return switch (type.getSqlTypeName()) {
      case INTERVAL_YEAR,
              INTERVAL_YEAR_MONTH,
              INTERVAL_MONTH,
              INTERVAL_DAY,
              INTERVAL_DAY_HOUR,
              INTERVAL_DAY_MINUTE,
              INTERVAL_DAY_SECOND ->
          true;
      default -> false;
    };
  }

  /**
   * An instant compared with a date or a wall clock, or one subtracted from the other. The planner casts
   * a comparison's sides to one type ({@link ChalkTypeCoercion}), as it does each pair of a comparison
   * of rows, so what reaches here is a subtraction, and any comparison made after that.
   */
  private static boolean mixesTheTwo(RexCall call) {
    if (!(call.isA(SqlKind.COMPARISON) || call.getKind() == SqlKind.MINUS)
        || call.getOperands().size() != 2) {
      return false;
    }
    RelDataType left = call.getOperands().get(0).getType();
    RelDataType right = call.getOperands().get(1).getType();
    return (isInstant(left) && isCalendar(right)) || (isCalendar(left) && isInstant(right));
  }

  /**
   * Rewrites every call {@link #readsAZone} names to read UTC. Each keeps the type it had, so nothing
   * above it moves.
   */
  public static RexShuttle shuttle(RexBuilder rexBuilder) {
    return new RexShuttle() {
      @Override
      public RexNode visitCall(RexCall call) {
        RexNode visited = super.visitCall(call);
        if (!(visited instanceof RexCall read) || !readsAZone(read)) {
          return visited;
        }
        if (read.getKind() == SqlKind.CAST) {
          return cast(read, rexBuilder);
        }
        return movesByTheCalendar(read) ? moved(read, rexBuilder) : aligned(read, rexBuilder);
      }
    };
  }

  private static RexNode cast(RexCall cast, RexBuilder rexBuilder) {
    RexNode operand = cast.getOperands().get(0);
    if (isInstant(cast.getType())) {
      return instant(operand, cast.getType(), rexBuilder);
    }
    RexNode wallClock = wallClock(operand, rexBuilder);
    return SqlTypeUtil.equalSansNullability(
            rexBuilder.getTypeFactory(), wallClock.getType(), cast.getType())
        ? wallClock
        : cast.clone(cast.getType(), List.of(wallClock));
  }

  /** {@code instant + interval}: the wall clock in UTC moved, and read back as an instant. */
  private static RexNode moved(RexCall sum, RexBuilder rexBuilder) {
    List<RexNode> operands = new ArrayList<>(sum.getOperands().size());
    for (RexNode operand : sum.getOperands()) {
      operands.add(isInstant(operand.getType()) ? wallClock(operand, rexBuilder) : operand);
    }
    RexNode moved = sum.clone(wallClockOf(sum.getType(), rexBuilder.getTypeFactory()), operands);
    return rexBuilder.makeCall(sum.getType(), INSTANT, List.of(moved));
  }

  /** The call with its date or wall clock as the instant it is, beside the one that is an instant already. */
  private static RexNode aligned(RexCall call, RexBuilder rexBuilder) {
    List<RexNode> aligned = new ArrayList<>(2);
    for (RexNode side : call.getOperands()) {
      aligned.add(
          isInstant(side.getType())
              ? side
              : instant(side, instantOf(side.getType(), rexBuilder.getTypeFactory()), rexBuilder));
    }
    return call.clone(call.getType(), aligned);
  }

  /**
   * An instant's wall clock in UTC. A parameter is cast to its own type first: a database that infers a
   * parameter's type from where it stands could take one here for a wall clock, and convert the other way.
   */
  private static RexNode wallClock(RexNode instant, RexBuilder rexBuilder) {
    RexNode typed =
        instant instanceof RexDynamicParam
            ? rexBuilder.makeAbstractCast(instant.getType(), instant, false)
            : instant;
    return rexBuilder.makeCall(
        wallClockOf(instant.getType(), rexBuilder.getTypeFactory()), WALL_CLOCK, List.of(typed));
  }

  /** The instant a date or a wall clock is in UTC, with the digits of {@code type}. */
  private static RexNode instant(RexNode calendar, RelDataType type, RexBuilder rexBuilder) {
    RelDataType wallClock =
        rexBuilder
            .getTypeFactory()
            .createTypeWithNullability(
                wallClockOf(type, rexBuilder.getTypeFactory()), calendar.getType().isNullable());
    boolean asItIs =
        calendar.getType().getSqlTypeName() == SqlTypeName.TIMESTAMP
            && calendar.getType().getPrecision() <= type.getPrecision()
            && !(calendar instanceof RexDynamicParam);
    return rexBuilder.makeCall(
        type,
        INSTANT,
        List.of(asItIs ? calendar : rexBuilder.makeAbstractCast(wallClock, calendar, false)));
  }

  private static RelDataType wallClockOf(RelDataType instant, RelDataTypeFactory types) {
    return types.createTypeWithNullability(
        types.createSqlType(SqlTypeName.TIMESTAMP, instant.getPrecision()), instant.isNullable());
  }

  private static RelDataType instantOf(RelDataType calendar, RelDataTypeFactory types) {
    int precision =
        calendar.getSqlTypeName() == SqlTypeName.TIMESTAMP ? calendar.getPrecision() : 0;
    return types.createTypeWithNullability(
        types.createSqlType(SqlTypeName.TIMESTAMP_WITH_LOCAL_TIME_ZONE, precision),
        calendar.isNullable());
  }
}
