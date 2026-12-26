package chalk.planner.plan;

import chalk.planner.types.ChalkTypeSystem;
import java.math.BigDecimal;
import java.math.MathContext;
import java.util.List;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexLiteral;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlDialect;
import org.apache.calcite.sql.SqlFunction;
import org.apache.calcite.sql.SqlFunctionCategory;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlLiteral;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlNodeList;
import org.apache.calcite.sql.SqlWriter;
import org.apache.calcite.sql.dialect.MysqlSqlDialect;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.type.OperandTypes;
import org.apache.calcite.sql.type.ReturnTypes;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.sql.type.SqlTypeUtil;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * DECIMAL arithmetic whose exact answer has more places than the type ChalkQL declares for it, written so
 * a database rounds it as ChalkQL does (F340), and a division by a constant written as a multiplication
 * (F377).
 *
 * <p><b>A rounded result.</b> ChalkQL types DECIMAL arithmetic as SQL Server does. Past 38 digits the scale
 * gives way: {@code DECIMAL(28, 10) * 2} is a {@code DECIMAL(38, 9)}, and ChalkQL rounds it into nine
 * places, half away from zero. A database keeps the tenth, so a value read back was refused, and a filter,
 * a grouping or a sum over one gave other rows and other totals with nothing said. A database measured to
 * compute the exact answer and to round a cast as ChalkQL does is sent {@code CAST(a * 2 AS DECIMAL(38,
 * 9))}, at each step of a longer sum, since ChalkQL rounds each. ChalkQL computes it for any other.
 *
 * <p><b>A division by a constant</b> such as 4 or 0.8, whose reciprocal has a finite number of places, is
 * the product with that reciprocal, which a database computes exactly where its own division would not:
 * {@code a / 4} is sent as {@code CAST(a * 0.25 AS DECIMAL(p, s))}. One by 3 has no such form.
 *
 * <p>Measured on PostgreSQL 16.13, DuckDB 1.5.1, and MySQL 8.4.13 and 9.7.4, on 2026-12-20 and 2026-12-23:
 *
 * <ul>
 *   <li>PostgreSQL computes any product, sum or difference exactly, and raises where a cast does not fit.
 *   <li>DuckDB computes a product exactly in at most 38 digits and raises past them, but refuses one of
 *       more than 38 places whatever its values, so that one is ChalkQL's. A sum or difference whose scale
 *       gave way raises for operands ChalkQL adds, so that is ChalkQL's too.
 *   <li>MySQL computes exactly in at most 65 digits and 30 places. Its cast does not raise where the value
 *       does not fit: it answers the largest value the type holds, with a warning. So a cast that might not
 *       fit carries a term that is zero in range and overflows {@code BIGINT} arithmetic past it.
 *   <li>SQLite computes a DECIMAL as a double and its cast does not round, so nothing here is sent to it.
 * </ul>
 */
public final class DecimalResults {
  private DecimalResults() {}

  private static final SqlParserPos POS = SqlParserPos.ZERO;

  /** The most digits DuckDB's DECIMAL holds. */
  private static final int DUCKDB_DIGITS = 38;

  /** The most digits MySQL computes a DECIMAL in. */
  private static final int MYSQL_DIGITS = 65;

  /** The most places MySQL's DECIMAL has. */
  private static final int MYSQL_PLACES = 30;

  /** A value past this many whole digits is past MySQL's {@code BIGINT}, which is how one is made to raise. */
  private static final int PAST_BIGINT = 19;

  // ---------------------------------------------------------------- which arithmetic

  /**
   * Whether this is a DECIMAL sum, difference or product whose exact answer may have more places than its
   * declared type, so that ChalkQL rounds it.
   */
  public static boolean rounds(RexCall call) {
    return isExactArithmetic(call)
        && (call.getKind() == SqlKind.TIMES
            || call.getKind() == SqlKind.PLUS
            || call.getKind() == SqlKind.MINUS)
        && exactPlaces(call) > call.getType().getScale();
  }

  /** Whether this is a division of exact numbers whose answer is a DECIMAL. */
  public static boolean divides(RexCall call) {
    return isExactArithmetic(call) && call.getKind() == SqlKind.DIVIDE;
  }

  private static boolean isExactArithmetic(RexCall call) {
    return call.getOperands().size() == 2
        && SqlTypeUtil.isDecimal(call.getType())
        && SqlTypeUtil.isExactNumeric(call.getOperands().get(0).getType())
        && SqlTypeUtil.isExactNumeric(call.getOperands().get(1).getType());
  }

  private static int exactPlaces(RexCall call) {
    int left = places(call.getOperands().get(0).getType());
    int right = places(call.getOperands().get(1).getType());
    return call.getKind() == SqlKind.TIMES ? left + right : Math.max(left, right);
  }

  private static int places(RelDataType type) {
    return SqlTypeUtil.isDecimal(type) ? type.getScale() : 0;
  }

  /** The digits before the point that a value of this type can have. */
  private static int wholeDigits(RelDataType type) {
    return type.getPrecision() - places(type);
  }

  /**
   * The type whose values are all this operand can have: its own, or that of what a cast has only widened.
   * {@code STDDEV_POP} squares {@code CAST(price AS DECIMAL(38, 6))}, which still has the eleven whole
   * digits {@code price} has.
   */
  private static RelDataType held(RexNode operand) {
    RexNode held = operand;
    while (held instanceof RexCall cast
        && cast.getKind() == SqlKind.CAST
        && SqlTypeUtil.isExactNumeric(cast.getType())
        && SqlTypeUtil.isExactNumeric(cast.getOperands().get(0).getType())
        && places(cast.getOperands().get(0).getType()) <= places(cast.getType())
        && wholeDigits(cast.getOperands().get(0).getType()) <= wholeDigits(cast.getType())) {
      held = cast.getOperands().get(0);
    }
    return held.getType();
  }

  /** The largest value a DECIMAL or an integer of this many digits and places can be. */
  private static BigDecimal largest(RelDataType type) {
    return BigDecimal.TEN.pow(wholeDigits(type)).subtract(BigDecimal.ONE.movePointLeft(places(type)));
  }

  /**
   * The number a division by a constant is a multiplication by, or null where the divisor is not a constant
   * or its reciprocal never ends: 0.25 for 4, 1.25 for 0.8, null for 3. It has at least one place, so a
   * database multiplies an integer by it as a DECIMAL and not as an integer that could overflow.
   */
  static @Nullable BigDecimal reciprocal(RexCall call) {
    if (!divides(call)
        || !(call.getOperands().get(1) instanceof RexLiteral divisor)
        || divisor.isNull()) {
      return null;
    }
    BigDecimal value = divisor.getValueAs(BigDecimal.class);
    if (value == null || value.signum() == 0) {
      return null;
    }
    try {
      BigDecimal exact = BigDecimal.ONE.divide(value, MathContext.UNLIMITED).stripTrailingZeros();
      exact = exact.setScale(Math.max(1, exact.scale()));
      return Math.max(exact.precision(), exact.scale()) <= ChalkTypeSystem.MAX_DECIMAL_PRECISION
          ? exact
          : null;
    } catch (ArithmeticException endless) {
      return null;
    }
  }

  // ---------------------------------------------------------------- what each database is sent

  /**
   * Whether this dialect answers this {@link #rounds rounded} result as ChalkQL does once it is written as
   * {@link #shuttle} writes it.
   */
  static boolean isWritten(SqlDialect dialect, RexCall call) {
    if (dialect instanceof ChalkSqlDialects.Postgres) {
      return true;
    }
    int places = exactPlaces(call);
    if (dialect instanceof ChalkSqlDialects.DuckDb) {
      return call.getKind() == SqlKind.TIMES && places <= DUCKDB_DIGITS;
    }
    return dialect instanceof MysqlSqlDialect && mysqlHolds(call, wholeDigits(call), places, null);
  }

  /** Whether this dialect is sent this division as a multiplication, and answers it as ChalkQL does. */
  static boolean multipliesInstead(SqlDialect dialect, RexCall call) {
    BigDecimal by = reciprocal(call);
    if (by == null) {
      return false;
    }
    RelDataType dividend = call.getOperands().get(0).getType();
    int places = places(dividend) + by.scale();
    int whole = wholeDigits(held(call.getOperands().get(0))) + Math.max(0, by.precision() - by.scale());
    if (dialect instanceof ChalkSqlDialects.Postgres) {
      return true;
    }
    if (dialect instanceof ChalkSqlDialects.DuckDb) {
      return whole + places <= DUCKDB_DIGITS;
    }
    return dialect instanceof MysqlSqlDialect && mysqlHolds(call, whole, places, by);
  }

  /**
   * Whether this dialect may be sent this {@link #rounds rounded} result, or this {@link #divides
   * division}, to compute by its own rule, where the host accepts one ({@code DecimalArithmetic}): cast
   * into its declared type, it differs from ChalkQL's in its digits and in nothing else. So not one the
   * dialect would refuse, clamp or raise for where ChalkQL answers, nor one it answers as ChalkQL does
   * already.
   */
  static boolean isWrittenItsOwnWay(SqlDialect dialect, RexCall call) {
    boolean divides = divides(call);
    if (!divides && !rounds(call)) {
      return false;
    }
    if (divides
        ? SourceDialects.writesDecimalDivisionExactly(dialect) || multipliesInstead(dialect, call)
        : isWritten(dialect, call)) {
      return false;
    }
    if (dialect instanceof ChalkSqlDialects.DuckDb) {
      return divides; // As doubles. A product or a sum it does not answer exactly, it refuses or raises for.
    }
    if (dialect instanceof MysqlSqlDialect) {
      // At four places more than the dividend has, or at thirty.
      return mysqlHolds(call, wholeDigits(call), Math.min(exactPlaces(call), MYSQL_PLACES), null);
    }
    return true;
  }

  private static int wholeDigits(RexCall call) {
    if (call.getKind() == SqlKind.DIVIDE) {
      // Divided by the least there is: 0.01 for a DECIMAL(5, 2), a hundred times as much.
      return wholeDigits(held(call.getOperands().get(0))) + places(call.getOperands().get(1).getType());
    }
    int left = wholeDigits(held(call.getOperands().get(0)));
    int right = wholeDigits(held(call.getOperands().get(1)));
    return call.getKind() == SqlKind.TIMES ? left + right : Math.max(left, right) + 1;
  }

  /** Whether MySQL computes this exactly, and either holds every answer or can be made to raise. */
  private static boolean mysqlHolds(RexCall call, int whole, int places, @Nullable BigDecimal by) {
    RelDataType declared = call.getType();
    return places <= MYSQL_PLACES
        && whole + places <= MYSQL_DIGITS
        && declared.getScale() <= MYSQL_PLACES
        && (wholeDigits(declared) >= PAST_BIGINT || !mayNotFit(call, by));
  }

  /** Whether some value the operands' types allow is past what the declared type holds, once rounded. */
  private static boolean mayNotFit(RexCall call, @Nullable BigDecimal by) {
    BigDecimal left = largest(held(call.getOperands().get(0)));
    BigDecimal most;
    if (by != null) {
      most = left.multiply(by.abs());
    } else if (call.getKind() == SqlKind.DIVIDE) {
      most = left.movePointRight(places(call.getOperands().get(1).getType()));
    } else {
      BigDecimal right = largest(held(call.getOperands().get(1)));
      most = call.getKind() == SqlKind.TIMES ? left.multiply(right) : left.add(right);
    }
    return most.compareTo(firstPast(call.getType())) >= 0;
  }

  /** The smallest value that rounds past the largest of this type: 999.995 for a {@code DECIMAL(5, 2)}. */
  private static BigDecimal firstPast(RelDataType type) {
    return BigDecimal.TEN
        .pow(wholeDigits(type))
        .subtract(new BigDecimal("0.5").movePointLeft(type.getScale()));
  }

  // ---------------------------------------------------------------- how it is written

  /**
   * Rewrites each {@link #rounds rounded} result, and each division that is a multiplication, into {@link
   * Rounded}, carrying the same type, so nothing above it moves. The gate has sent only those {@link
   * #isWritten} and {@link #multipliesInstead} allow, and those {@link #isWrittenItsOwnWay} does where the
   * host accepts them; a division left as it is has another form ({@code ExactDecimalDivision}).
   */
  public static RexShuttle shuttle(RexBuilder rexBuilder, SqlDialect dialect) {
    boolean clamps = dialect instanceof MysqlSqlDialect;
    return new RexShuttle() {
      @Override
      public RexNode visitCall(RexCall call) {
        RexNode visited = super.visitCall(call);
        if (!(visited instanceof RexCall arithmetic)) {
          return visited;
        }
        // A host's own cast of the result to its type is the cast already written.
        if (arithmetic.getKind() == SqlKind.CAST
            && arithmetic.getOperands().get(0) instanceof RexCall inner
            && inner.getOperator() instanceof Rounded
            && SqlTypeUtil.equalSansNullability(
                rexBuilder.getTypeFactory(), arithmetic.getType(), inner.getType())) {
          return rexBuilder.makeCall(arithmetic.getType(), inner.getOperator(), inner.getOperands());
        }

        BigDecimal by = multipliesInstead(dialect, arithmetic) ? reciprocal(arithmetic) : null;
        if (by == null
            && !(rounds(arithmetic) && isWritten(dialect, arithmetic))
            && !isWrittenItsOwnWay(dialect, arithmetic)) {
          return visited;
        }
        List<RexNode> operands = arithmetic.getOperands();
        SqlKind kind = arithmetic.getKind();
        if (by != null) {
          kind = SqlKind.TIMES;
          operands =
              List.of(
                  operands.get(0),
                  rexBuilder.makeExactLiteral(
                      by,
                      rexBuilder
                          .getTypeFactory()
                          .createSqlType(
                              SqlTypeName.DECIMAL, Math.max(by.precision(), by.scale()), by.scale())));
        }
        RelDataType bigint =
            clamps && mayNotFit(arithmetic, by)
                ? rexBuilder.getTypeFactory().createSqlType(SqlTypeName.BIGINT)
                : null;
        RelDataType real = rexBuilder.getTypeFactory().createSqlType(SqlTypeName.DOUBLE);
        return rexBuilder.makeCall(
            arithmetic.getType(), new Rounded(kind, arithmetic.getType(), bigint, real), operands);
      }
    };
  }

  /** {@code CAST(a * b AS DECIMAL(p, s))}, of a sum, a difference, a product or a quotient. */
  private static final class Rounded extends SqlFunction {
    private final SqlKind arithmetic;
    private final RelDataType declared;
    private final @Nullable RelDataType raisingIn;
    private final RelDataType real;

    Rounded(SqlKind arithmetic, RelDataType declared, @Nullable RelDataType raisingIn, RelDataType real) {
      // The type in the name, as operators are equal by name: two calls over the same operands are then
      // one call only where they round into the same scale.
      super(
          "$chalk$rounded_" + arithmetic + "(" + declared.getPrecision() + ", " + declared.getScale() + ")",
          SqlKind.OTHER_FUNCTION,
          ReturnTypes.explicit(declared),
          null,
          OperandTypes.NUMERIC_NUMERIC,
          SqlFunctionCategory.NUMERIC);
      this.arithmetic = arithmetic;
      this.declared = declared;
      this.raisingIn = raisingIn;
      this.real = real;
    }

    @Override
    public void unparse(SqlWriter writer, SqlCall call, int leftPrec, int rightPrec) {
      SqlDialect dialect = writer.getDialect();
      if (dialect instanceof ChalkSqlDialects.Sqlite) {
        inSqlite(call, dialect).unparse(writer, leftPrec, rightPrec);
        return;
      }
      SqlNode exact = arithmetic(call.getOperandList());
      SqlNode cast = SqlStdOperatorTable.CAST.createCall(POS, exact, dialect.getCastSpec(declared));
      if (raisingIn != null) {
        cast = SqlStdOperatorTable.PLUS.createCall(POS, cast, raising(exact, dialect, raisingIn));
      }
      cast.unparse(writer, leftPrec, rightPrec);
    }

    private SqlNode arithmetic(List<SqlNode> operands) {
      return switch (arithmetic) {
        case PLUS -> SqlStdOperatorTable.PLUS.createCall(POS, operands);
        case MINUS -> SqlStdOperatorTable.MINUS.createCall(POS, operands);
        case DIVIDE -> SqlStdOperatorTable.DIVIDE.createCall(POS, operands);
        default -> SqlStdOperatorTable.MULTIPLY.createCall(POS, operands);
      };
    }

    /**
     * {@code ROUND(CAST(a AS DOUBLE) / b, s)}: SQLite's cast into a DECIMAL rounds nothing. It keeps a
     * DECIMAL with no fraction as an integer, and divides two integers as integers: 10.00 / 3 is 3 there,
     * so the dividend is made a double first.
     */
    private SqlNode inSqlite(SqlCall call, SqlDialect dialect) {
      SqlNode first = SqlStdOperatorTable.CAST.createCall(POS, call.operand(0), dialect.getCastSpec(real));
      return SqlStdOperatorTable.ROUND.createCall(
          POS,
          arithmetic(List.of(first, call.operand(1))),
          SqlLiteral.createExactNumeric(Integer.toString(declared.getScale()), POS));
    }

    /**
     * The term that raises where a clamping cast would not: {@code CASE WHEN ABS(x) >= 999.995 THEN CAST(x
     * AS SIGNED) * 2 ELSE 0 END}. A value past a type of {@value #PAST_BIGINT} whole digits or more is past
     * {@code BIGINT} too, so its cast to one is clamped to the largest there is, and twice that is out of
     * range, which MySQL refuses (1690). In range the term is 0, and a NULL stays NULL.
     */
    private SqlNode raising(SqlNode exact, SqlDialect dialect, RelDataType bigint) {
      SqlNode past =
          SqlStdOperatorTable.GREATER_THAN_OR_EQUAL.createCall(
              POS,
              SqlStdOperatorTable.ABS.createCall(POS, exact),
              SqlLiteral.createExactNumeric(firstPast(declared).toPlainString(), POS));
      SqlNode overflow =
          SqlStdOperatorTable.MULTIPLY.createCall(
              POS,
              SqlStdOperatorTable.CAST.createCall(POS, exact, dialect.getCastSpec(bigint)),
              SqlLiteral.createExactNumeric("2", POS));
      return SqlStdOperatorTable.CASE.createCall(
          null,
          POS,
          null,
          new SqlNodeList(List.of(past), POS),
          new SqlNodeList(List.of(overflow), POS),
          SqlLiteral.createExactNumeric("0", POS));
    }
  }
}
