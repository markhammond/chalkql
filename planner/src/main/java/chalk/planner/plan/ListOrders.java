package chalk.planner.plan;

import java.util.Locale;
import java.util.Set;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlFunction;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlNodeList;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.util.SqlBasicVisitor;

/**
 * The order of the values in a list, written out in full: a key of {@code LISTAGG}, {@code STRING_AGG}
 * or {@code ARRAY_AGG} that does not say where NULL goes puts it last, ascending or descending.
 *
 * <p>Calcite would otherwise read a descending key as {@code NULLS FIRST}, as it reads one in a
 * statement's own {@code ORDER BY}. After conversion the two cannot be told apart, so the default is
 * written into the statement before it is validated. {@code NULLS FIRST} and {@code NULLS LAST} are
 * kept as written. A percentile's order is left alone, since it takes no account of NULL.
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
