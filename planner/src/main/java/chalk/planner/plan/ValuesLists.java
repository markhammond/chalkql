package chalk.planner.plan;

import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlNodeList;
import org.apache.calcite.sql.SqlOperator;
import org.apache.calcite.sql.fun.SqlQuantifyOperator;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.util.SqlShuttle;
import org.apache.calcite.util.Util;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * A comparison with a list of values written as a {@code VALUES} table, written as the list it is
 * (F367): {@code x = ANY (VALUES (a), (b))} and {@code x IN (VALUES (a), (b))} are {@code x IN (a,
 * b)}, {@code x <> ALL (…)} and {@code x NOT IN (…)} are {@code x NOT IN (a, b)}, and any other
 * comparison is the {@code OR} of its comparisons with each value under {@code ANY}, the {@code AND}
 * under {@code ALL}, which is how SQL defines a comparison quantified over a table that is not empty.
 *
 * <p>Read as a sub-query, a parameter in a {@code VALUES} row had nothing to take a type from, and
 * the statement was refused as an illegal use of a dynamic parameter; and typed with a cast, the
 * comparison was planned as a join with the rows, which no database is sent, so the whole table was
 * read. As a list, each parameter takes the type of the value it is compared with, and the
 * comparison is sent as an {@code IN} list is. Applied to the statement as written, before it is
 * validated, wherever a {@code VALUES} table of single values stands beside {@code IN}, {@code ANY},
 * {@code SOME} or {@code ALL}. The {@code OR} and {@code AND} forms repeat the value compared, so they
 * are written only where that value is a column, a literal or a parameter; any other is left as a
 * sub-query.
 */
public final class ValuesLists {

  private ValuesLists() {}

  /** The statement with every comparison with a {@code VALUES} list written as the list. */
  public static SqlNode rewrite(SqlNode statement) {
    SqlNode rewritten = statement.accept(new Lists());
    return rewritten == null ? statement : rewritten;
  }

  private static final class Lists extends SqlShuttle {
    @Override
    public @Nullable SqlNode visit(SqlCall call) {
      SqlNode visited = super.visit(call);
      if (!(visited instanceof SqlCall comparison)) {
        return visited;
      }
      SqlNode list = asList(comparison);
      return list == null ? comparison : list;
    }
  }

  /** The comparison written over its list, or null where it is not one over a {@code VALUES} list. */
  private static @Nullable SqlNode asList(SqlCall call) {
    SqlKind kind = call.getKind();
    if (kind != SqlKind.IN && kind != SqlKind.NOT_IN && kind != SqlKind.SOME && kind != SqlKind.ALL) {
      return null;
    }
    if (call.operandCount() != 2 || call.operand(1).getKind() != SqlKind.VALUES) {
      return null;
    }
    SqlNode value = call.operand(0);
    if (value.getKind() == SqlKind.ROW) {
      return null;
    }
    List<SqlNode> values = new ArrayList<>();
    for (SqlNode row : ((SqlCall) call.operand(1)).getOperandList()) {
      if (row.getKind() != SqlKind.ROW || ((SqlCall) row).operandCount() != 1) {
        return null;
      }
      values.add(((SqlCall) row).operand(0));
    }
    if (values.isEmpty()) {
      return null;
    }

    SqlParserPos pos = call.getParserPosition();
    SqlNodeList items = new SqlNodeList(values, call.operand(1).getParserPosition());
    if (kind == SqlKind.IN) {
      return SqlStdOperatorTable.IN.createCall(pos, value, items);
    }
    if (kind == SqlKind.NOT_IN) {
      return SqlStdOperatorTable.NOT_IN.createCall(pos, value, items);
    }

    SqlQuantifyOperator quantified = (SqlQuantifyOperator) call.getOperator();
    boolean all = kind == SqlKind.ALL;
    if (!all && quantified.comparisonKind == SqlKind.EQUALS) {
      return SqlStdOperatorTable.IN.createCall(pos, value, items);
    }
    if (all && quantified.comparisonKind == SqlKind.NOT_EQUALS) {
      return SqlStdOperatorTable.NOT_IN.createCall(pos, value, items);
    }
    if (!repeatable(value)) {
      return null;
    }
    SqlOperator compare = comparison(quantified.comparisonKind);
    SqlNode combined = null;
    for (SqlNode each : values) {
      SqlNode term = compare.createCall(pos, value, each);
      combined =
          combined == null
              ? term
              : (all ? SqlStdOperatorTable.AND : SqlStdOperatorTable.OR).createCall(pos, combined, term);
    }
    return combined;
  }

  /** Whether {@code value} may be written more than once: a column, a literal or a parameter. */
  private static boolean repeatable(SqlNode value) {
    return switch (value.getKind()) {
      case IDENTIFIER, LITERAL, DYNAMIC_PARAM -> true;
      default -> false;
    };
  }

  private static SqlOperator comparison(SqlKind kind) {
    return switch (kind) {
      case EQUALS -> SqlStdOperatorTable.EQUALS;
      case NOT_EQUALS -> SqlStdOperatorTable.NOT_EQUALS;
      case LESS_THAN -> SqlStdOperatorTable.LESS_THAN;
      case LESS_THAN_OR_EQUAL -> SqlStdOperatorTable.LESS_THAN_OR_EQUAL;
      case GREATER_THAN -> SqlStdOperatorTable.GREATER_THAN;
      case GREATER_THAN_OR_EQUAL -> SqlStdOperatorTable.GREATER_THAN_OR_EQUAL;
      default -> throw Util.unexpected(kind);
    };
  }
}
