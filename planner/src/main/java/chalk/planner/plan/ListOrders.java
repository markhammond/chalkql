package chalk.planner.plan;

import chalk.planner.ErrorCode;
import chalk.planner.UnsupportedFeatureException;
import java.util.ArrayList;
import java.util.List;
import java.util.Locale;
import java.util.Set;
import java.util.function.UnaryOperator;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlFunction;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlLiteral;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlNodeList;
import org.apache.calcite.sql.SqlSelectKeyword;
import org.apache.calcite.sql.fun.SqlInternalOperators;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.util.SqlBasicVisitor;
import org.apache.calcite.sql.util.SqlShuttle;
import org.apache.calcite.util.Litmus;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * The order of the values in a list, written out in full: a key of {@code LISTAGG}, {@code STRING_AGG}
 * or {@code ARRAY_AGG} that does not say where NULL goes puts it last, ascending or descending.
 *
 * <p>Calcite would otherwise read a descending key as {@code NULLS FIRST}, as it reads one in a
 * statement's own {@code ORDER BY}. After conversion the two cannot be told apart, so the default is
 * written into the statement before it is validated. {@code NULLS FIRST} and {@code NULLS LAST} are
 * kept as written. A percentile's order is left alone, since it takes no account of NULL.
 *
 * <p>A list of {@code DISTINCT} values has no order but that of the values: any other is refused.
 */
public final class ListOrders {

  private static final Set<String> LISTS = Set.of("LISTAGG", "STRING_AGG", "ARRAY_AGG");

  private ListOrders() {}

  /** Writes the order of every list in the tree out in full, in place. */
  public static void writeOut(SqlNode statement) {
    statement.accept(
        new SqlBasicVisitor<Void>() {
          @Override
          public Void visit(SqlCall call) {
            SqlNodeList order = orderOf(call);
            if (order != null) {
              for (int i = 0; i < order.size(); i++) {
                order.set(i, nullsLast(order.get(i)));
              }
            }
            return super.visit(call);
          }
        });
  }

  /**
   * The statement with the comma MySQL puts between {@code GROUP_CONCAT}'s values where no {@code
   * SEPARATOR} is written. Calcite puts nothing there.
   */
  static SqlNode withCommas(SqlNode statement) {
    return java.util.Objects.requireNonNull(
        statement.accept(
            new SqlShuttle() {
              @Override
              public @Nullable SqlNode visit(SqlCall call) {
                SqlNode visited = super.visit(call);
                if (!(visited instanceof SqlCall list) || list.getKind() != SqlKind.GROUP_CONCAT) {
                  return visited;
                }
                List<SqlNode> operands = new ArrayList<>(list.getOperandList());
                int values = (int) operands.stream().filter(o -> !(o instanceof SqlNodeList)).count();
                if (values != 1) {
                  return visited; // One of them is the separator.
                }
                SqlParserPos pos = list.getParserPosition();
                operands.add(
                    SqlInternalOperators.SEPARATOR.createCall(pos, SqlLiteral.createCharString(",", pos)));
                return list.getOperator().createCall(list.getFunctionQuantifier(), pos, operands);
              }
            }));
  }

  /**
   * Refuses a list of {@code DISTINCT} values in the order of something else. The rows of one value may
   * differ there, so the statement does not say which of them gives the value its place.
   *
   * @param list the call, which holds its own order where {@code order} is null
   * @param qualified a name as the scope resolves it, so that {@code x} and {@code t.x} are one column
   */
  static void refuseAnotherColumn(
      SqlCall list, @Nullable SqlNodeList order, UnaryOperator<SqlNode> qualified) {
    SqlNodeList keys = order != null ? order : orderOf(list);
    if (keys == null
        || !isList(list)
        || list.getFunctionQuantifier() == null
        || list.getFunctionQuantifier().getValue() != SqlSelectKeyword.DISTINCT) {
      return;
    }
    SqlNode value = qualified.apply(list.operand(0));
    for (SqlNode key : keys) {
      if (!qualified.apply(withoutDirection(key)).equalsDeep(value, Litmus.IGNORE)) {
        throw new UnsupportedFeatureException(
            ErrorCode.UNSUPPORTED_SQL,
            "A list of DISTINCT values in the order of another column",
            "The rows of one value may differ there, and nothing says which of them gives its place. Group by "
                + "the value first, and order the list by the MIN or the MAX of that column.");
      }
    }
  }

  private static SqlNode withoutDirection(SqlNode key) {
    return switch (key.getKind()) {
      case NULLS_FIRST, NULLS_LAST, DESCENDING -> withoutDirection(((SqlCall) key).operand(0));
      default -> key;
    };
  }

  /** The keys a list is ordered by, whether {@code WITHIN GROUP} holds them or the call itself does. */
  private static SqlNodeList orderOf(SqlCall call) {
    if (call.getKind() == SqlKind.WITHIN_GROUP) {
      return isList(call.operand(0)) ? call.operand(1) : null;
    }
    int last = call.operandCount() - 1;
    return last > 0 && isList(call) && call.operand(last) instanceof SqlNodeList keys ? keys : null;
  }

  private static boolean isList(SqlNode node) {
    return node instanceof SqlCall call
        && call.getOperator() instanceof SqlFunction function
        && LISTS.contains(function.getName().toUpperCase(Locale.ROOT));
  }

  private static SqlNode nullsLast(SqlNode key) {
    return key.getKind() == SqlKind.NULLS_FIRST || key.getKind() == SqlKind.NULLS_LAST
        ? key
        : SqlStdOperatorTable.NULLS_LAST.createCall(key.getParserPosition(), key);
  }
}
