package chalk.planner.ir;

import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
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
import org.apache.calcite.sql.SqlWriter;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.type.OperandTypes;
import org.apache.calcite.sql.type.ReturnTypes;
import org.apache.calcite.sql.type.SqlTypeUtil;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * A division whose result is a DECIMAL, written so the database answers the exact quotient rounded
 * once, half away from zero, into the declared scale, as ChalkQL does (F377).
 *
 * <p>PostgreSQL's {@code numeric} division picks a scale of its own, enough for at least 16
 * significant digits and no fewer places than either operand has, and rounds there. ChalkQL types
 * a quotient as SQL Server does, DECIMAL(p, s) with s = max(6, s1 + p2 + 1), reduced past 38
 * digits, and rounds it to s. The two scales seldom agree, so a quotient sent as {@code a / b}
 * came back rounded at PostgreSQL's scale: a predicate on it compared other values, a GROUP BY
 * split or merged other groups, and a value read back had more places than its type or was
 * rounded twice. So PostgreSQL is sent
 *
 * <pre>{@code
 * CAST(DIV(a * 10^(s+1), b) * 10^-(s+1) AS DECIMAL(p, s))
 * }</pre>
 *
 * <p>{@code DIV} truncates towards zero and is exact at any precision, also over a dividend with
 * a fraction, which {@code a * 10^(s+1)} has where the scale was reduced below a's. That is the
 * quotient cut after s + 1 places, and the cast rounds it into s places half away from zero, as
 * PostgreSQL's cast into a DECIMAL does (F355). Cutting first changes nothing: the digit after the
 * s-th place is 5 or more exactly when what lies past that place is half a unit or more. Each
 * operand is written once, so a division nested in another does not double in length, and a
 * parameter is bound once. Measured on PostgreSQL 16.13 (2026-12-20): 7,594 quotients, 1,004 of
 * them exact midpoints of either sign, others either side of one, reduced scales and integer
 * operands among them, each equal to the exact quotient rounded half away from zero, where
 * {@code a / b} rounded once more into s places was wrong in 2,170. {@code DIV} by zero raises
 * "division by zero", as {@code /} does and as ChalkQL does, and a NULL operand answers NULL.
 *
 * <p>The powers of ten are exact literals. A dividend PostgreSQL would read as an integer, an
 * integer column or a literal with no fraction, is cast to a DECIMAL first, since its product with
 * a power of ten would be an {@code integer} or a {@code bigint} and could overflow. A divisor
 * needs no cast: PostgreSQL has {@code div} only over {@code numeric} and casts an integer to one.
 */
final class ExactDecimalDivision extends SqlFunction {
  private static final SqlParserPos POS = SqlParserPos.ZERO;

  /** PostgreSQL's {@code div(numeric, numeric)}: the quotient truncated towards zero. */
  private static final SqlFunction DIV =
      new SqlFunction(
          "DIV",
          SqlKind.OTHER_FUNCTION,
          ReturnTypes.ARG0,
          null,
          OperandTypes.NUMERIC_NUMERIC,
          SqlFunctionCategory.NUMERIC);

  private final RelDataType quotient;
  private final @Nullable RelDataType dividendCast;

  private ExactDecimalDivision(RelDataType quotient, @Nullable RelDataType dividendCast) {
    // The declared type in the name, as operators are equal by name: two calls over the same
    // operands are then one call only where they round into the same scale.
    super(
        "$chalk$exact_decimal_divide(" + quotient.getPrecision() + ", " + quotient.getScale() + ")",
        SqlKind.OTHER_FUNCTION,
        ReturnTypes.explicit(quotient),
        null,
        OperandTypes.NUMERIC_NUMERIC,
        SqlFunctionCategory.NUMERIC);
    this.quotient = quotient;
    this.dividendCast = dividendCast;
  }

  /**
   * Rewrites every {@code a / b} whose result type is a DECIMAL into a call of this operator,
   * carrying the same type, so nothing above it moves. Only {@link SqlStdOperatorTable#DIVIDE} over
   * two exact numbers is matched: an integer quotient is {@code IntegerDivision}'s, and a double's
   * is not a DECIMAL.
   *
   * <p>A cast of the quotient to its own type is dropped, since the form already ends in that
   * cast: an {@code AVG} is written as one, {@code CAST(SUM(x) / COUNT(x) AS …)}, and was sent cast
   * twice. The call takes the cast's type, which may differ only in nullability, so nothing above it
   * moves either. A cast to another type stays: ChalkQL rounds the quotient at its own type first.
   */
  static RexShuttle shuttle(RexBuilder rexBuilder) {
    return new RexShuttle() {
      @Override
      public RexNode visitCall(RexCall call) {
        RexNode visited = super.visitCall(call);
        if (visited instanceof RexCall cast
            && cast.getKind() == SqlKind.CAST
            && cast.getOperands().get(0) instanceof RexCall exact
            && exact.getOperator() instanceof ExactDecimalDivision
            && SqlTypeUtil.equalSansNullability(rexBuilder.getTypeFactory(), cast.getType(), exact.getType())) {
          return rexBuilder.makeCall(cast.getType(), exact.getOperator(), exact.getOperands());
        }

        if (!(visited instanceof RexCall divide)
            || divide.getOperator() != SqlStdOperatorTable.DIVIDE
            || divide.getOperands().size() != 2
            || !SqlTypeUtil.isDecimal(divide.getType())) {
          return visited;
        }
        RexNode dividend = divide.getOperands().get(0);
        RexNode divisor = divide.getOperands().get(1);
        if (!SqlTypeUtil.isExactNumeric(dividend.getType())
            || !SqlTypeUtil.isExactNumeric(divisor.getType())) {
          return visited;
        }
        RelDataTypeFactory types = rexBuilder.getTypeFactory();
        return rexBuilder.makeCall(
            divide.getType(),
            new ExactDecimalDivision(divide.getType(), castFor(dividend, types)),
            divide.getOperands());
      }
    };
  }

  /**
   * The DECIMAL a dividend is cast to so PostgreSQL reads it as a {@code numeric}, or null where it
   * already does: an integer to a DECIMAL that holds every value of its type, and a literal with no
   * fraction, which is written without a decimal point, to its own type.
   */
  private static @Nullable RelDataType castFor(RexNode operand, RelDataTypeFactory types) {
    RelDataType type = operand.getType();
    if (!SqlTypeUtil.isDecimal(type)) {
      return types.decimalOf(type);
    }
    return operand instanceof RexLiteral && type.getScale() == 0 ? type : null;
  }

  @Override
  public void unparse(SqlWriter writer, SqlCall call, int leftPrec, int rightPrec) {
    SqlNode exact = form(writer.getDialect(), call.operand(0), call.operand(1));
    exact.unparse(writer, leftPrec, rightPrec);
  }

  /** The exact form of {@code dividend / divisor}, as the class comment writes it. */
  private SqlNode form(SqlDialect dialect, SqlNode dividend, SqlNode divisor) {
    if (dialect instanceof chalk.planner.plan.ChalkSqlDialects.Oracle) {
      // Oracle divides NUMBERs to 38 digits, exactly for a quotient any DECIMAL Chalk holds, and
      // its cast rounds half away from zero, measured at midpoints of both signs (design 93).
      return SqlStdOperatorTable.CAST.createCall(
          POS, SqlStdOperatorTable.DIVIDE.createCall(POS, dividend, divisor), dialect.getCastSpec(quotient));
    }

    SqlNode a =
        dividendCast == null
            ? dividend
            : SqlStdOperatorTable.CAST.createCall(POS, dividend, dialect.getCastSpec(dividendCast));
    int places = quotient.getScale() + 1;
    SqlNode cut =
        times(
            DIV.createCall(
                POS, times(a, SqlLiteral.createExactNumeric(powerOfTen(places), POS)), divisor),
            SqlLiteral.createExactNumeric(inversePowerOfTen(places), POS));
    return SqlStdOperatorTable.CAST.createCall(POS, cut, dialect.getCastSpec(quotient));
  }

  private static SqlNode times(SqlNode left, SqlNode right) {
    return SqlStdOperatorTable.MULTIPLY.createCall(POS, left, right);
  }

  /** 10^places, written out: {@code 1000000} for 6. */
  private static String powerOfTen(int places) {
    return "1" + "0".repeat(places);
  }

  /** 10^-places, written out: {@code 0.000001} for 6; places is at least 1. */
  private static String inversePowerOfTen(int places) {
    return "0." + "0".repeat(places - 1) + "1";
  }
}
