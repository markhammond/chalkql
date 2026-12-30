package chalk.planner.plan;

import chalk.planner.ErrorCode;
import chalk.planner.InvalidArgumentException;
import java.math.BigDecimal;
import org.apache.calcite.runtime.CalciteContextException;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlNumericLiteral;
import org.apache.calcite.sql.SqlSelect;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.util.SqlBasicVisitor;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * Refuses part of a row, on the validated statement: {@code LIMIT 1.5}, {@code LAG(x, 1.5)}. What such a
 * number counts is rows, and a database that takes one rounds it where another cuts it. {@code 2.0} is 2.
 */
public final class RowCounts {
  private RowCounts() {}

  /** Throws a positioned validation error for the first number of rows that is not whole. */
  public static void check(SqlNode statement) {
    statement.accept(
        new SqlBasicVisitor<Void>() {
          @Override
          public @Nullable Void visit(SqlCall call) {
            if (call instanceof SqlSelect select) {
              whole(select.getFetch(), "LIMIT");
              whole(select.getOffset(), "OFFSET");
            }
            switch (call.getKind()) {
              case LAG, LEAD, NTH_VALUE -> {
                if (call.operandCount() > 1) {
                  whole(call.operand(1), call.getOperator().getName());
                }
              }
              default -> {}
            }
            return super.visit(call);
          }
        });
  }

  private static void whole(@Nullable SqlNode count, String of) {
    if (count instanceof SqlNumericLiteral literal && !isWhole(literal.bigDecimalValue())) {
      SqlParserPos pos = count.getParserPosition();
      String message = of + " counts rows, so " + literal.toValue() + " has to be a whole number";
      throw new CalciteContextException(
          message,
          new InvalidArgumentException(ErrorCode.SQL_VALIDATION, message),
          pos.getLineNum(),
          pos.getColumnNum(),
          pos.getEndLineNum(),
          pos.getEndColumnNum());
    }
  }

  /** Whether {@code number} has nothing after its point. */
  public static boolean isWhole(@Nullable BigDecimal number) {
    return number == null || number.stripTrailingZeros().scale() <= 0;
  }
}
