package chalk.planner.plan;

import chalk.planner.ErrorCode;
import chalk.planner.UnsupportedFeatureException;
import java.util.ArrayList;
import java.util.List;
import java.util.Locale;
import java.util.Objects;
import org.apache.calcite.avatica.util.TimeUnit;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlIntervalQualifier;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlLiteral;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlNodeList;
import org.apache.calcite.sql.SqlSelectKeyword;
import org.apache.calcite.sql.fun.SqlInternalOperators;
import org.apache.calcite.sql.fun.SqlLibraryOperators;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.util.SqlShuttle;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * A few functions written out as the database each comes from reads it, before the statement is
 * validated, where Calcite reads it another way.
 */
public final class LibraryForms {
  private LibraryForms() {}

  /** {@code statement} with each of them written out. */
  public static SqlNode writtenOut(SqlNode statement) {
    return Objects.requireNonNull(
        statement.accept(
            new SqlShuttle() {
              @Override
              public @Nullable SqlNode visit(SqlCall call) {
                SqlNode visited = super.visit(call);
                if (!(visited instanceof SqlCall written)) {
                  return visited;
                }
                return switch (written.getKind()) {
                  case GROUP_CONCAT -> groupConcat(written);
                  case STRING_AGG -> stringAgg(written);
                  default -> isDayOfWeek(written) ? dayOfWeek(written) : written;
                };
              }
            }));
  }

  /** {@code DAYOFWEEK(x)}, or JDBC's {@code {fn DAYOFWEEK(x)}}. */
  private static boolean isDayOfWeek(SqlCall call) {
    if (call.operandCount() != 1) {
      return false;
    }
    String name = call.getOperator().getName().toUpperCase(Locale.ROOT);
    return name.equals("DAYOFWEEK") || call.getKind() == SqlKind.JDBC_FN && name.equals("{FN DAYOFWEEK}");
  }

  /**
   * {@code DAYOFWEEK} counts from 1 for a Sunday, as MySQL's and JDBC's do, where {@code EXTRACT(DOW FROM
   * x)} counts from 0, as PostgreSQL's and DuckDB's do. Calcite takes the two for one.
   */
  private static SqlNode dayOfWeek(SqlCall call) {
    SqlParserPos pos = call.getParserPosition();
    return SqlStdOperatorTable.PLUS.createCall(
        pos,
        SqlStdOperatorTable.EXTRACT.createCall(
            pos, new SqlIntervalQualifier(TimeUnit.DOW, null, pos), call.operand(0)),
        SqlLiteral.createExactNumeric("1", pos));
  }

  /** {@code STRING_AGG(x)} puts a comma between the values, as DuckDB's and BigQuery's do. */
  private static SqlNode stringAgg(SqlCall list) {
    List<SqlNode> operands = new ArrayList<>(list.getOperandList());
    if (operands.stream().filter(o -> !(o instanceof SqlNodeList)).count() != 1) {
      return list;
    }
    SqlParserPos pos = list.getParserPosition();
    operands.add(1, comma(pos));
    return list.getOperator().createCall(list.getFunctionQuantifier(), pos, operands);
  }

  /**
   * {@code GROUP_CONCAT} as MySQL reads it. Several values are joined for each row, and a row with a NULL
   * among them is left out: {@code GROUP_CONCAT(name, ';')} is {@code a;,b;}, and only {@code SEPARATOR}
   * names what stands between rows. NULL is the lowest key, first in an ascending order and last in a
   * descending one, which is written out so that nothing after this has a default to choose.
   */
  private static SqlNode groupConcat(SqlCall list) {
    SqlParserPos pos = list.getParserPosition();
    List<SqlNode> values = new ArrayList<>();
    List<SqlNode> operands = new ArrayList<>();
    SqlNode separator = null;
    for (SqlNode operand : list.getOperandList()) {
      if (operand.getKind() == SqlKind.SEPARATOR) {
        separator = operand;
      } else if (operand instanceof SqlNodeList order) {
        List<SqlNode> keys = new ArrayList<>();
        for (SqlNode key : order) {
          keys.add(
              ListOrders.saysWhereNullsGo(key)
                  ? key
                  : (key.getKind() == SqlKind.DESCENDING
                          ? SqlStdOperatorTable.NULLS_LAST
                          : SqlStdOperatorTable.NULLS_FIRST)
                      .createCall(key.getParserPosition(), key));
        }
        operands.add(new SqlNodeList(keys, order.getParserPosition()));
      } else {
        values.add(operand);
      }
    }

    if (list.getFunctionQuantifier() != null
        && list.getFunctionQuantifier().getValue() == SqlSelectKeyword.DISTINCT
        && values.stream().filter(value -> !(value instanceof SqlLiteral)).count() > 1) {
      throw new UnsupportedFeatureException(
          ErrorCode.UNSUPPORTED_SQL,
          "GROUP_CONCAT of the DISTINCT values of more than one column",
          "Rows that differ may read alike once their values are joined. Write GROUP_CONCAT(DISTINCT CONCAT(a, b)) "
              + "for each different text, or list a sub-query with SELECT DISTINCT a, b.");
    }

    operands.add(0, values.size() == 1 ? values.get(0) : SqlLibraryOperators.CONCAT_FUNCTION.createCall(pos, values));
    operands.add(separator != null ? separator : SqlInternalOperators.SEPARATOR.createCall(pos, comma(pos)));
    return list.getOperator().createCall(list.getFunctionQuantifier(), pos, operands);
  }

  private static SqlLiteral comma(SqlParserPos pos) {
    return SqlLiteral.createCharString(",", pos);
  }
}
