package chalk.planner.ir;

import chalk.ir.v1.PredicateShape;
import chalk.ir.v1.SourceCapabilities;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexDynamicParam;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlOperandCountRange;
import org.apache.calcite.sql.SqlOperator;
import org.apache.calcite.sql.SqlSpecialOperator;
import org.apache.calcite.sql.SqlSyntax;
import org.apache.calcite.sql.SqlWriter;
import org.apache.calcite.sql.type.ReturnTypes;
import org.apache.calcite.sql.type.SqlOperandCountRanges;
import org.apache.calcite.sql.type.SqlTypeUtil;

/**
 * One value compared with a list of parameters, sent as the list the statement wrote: {@code x IN
 * (?, ?, ?)}, and {@code x NOT IN (?, ?, ?)} (design 96).
 *
 * <p>Calcite keeps an {@code IN} list of literals as a list and turns one of parameters into {@code
 * x = ? OR x = ? OR x = ?}, which it writes out with nested parentheses past a few elements. The two
 * mean the same, NULLs included, and a database answers the list faster: 1,000 parameters over
 * 200,000 DuckDB rows took 2.8 ms as a list and 61 ms as comparisons (2026-12-24). A list also reads
 * the same at every length, which is what lets the client write a statement planned for one length at
 * another.
 *
 * <p>A list longer than the source's {@code max_in_list} is sent as several, none longer than it.
 */
final class ParameterLists extends RexShuttle {
  private static final SqlOperator IN = new ListOperator("CHALK_PARAMETER_IN", "IN");
  private static final SqlOperator NOT_IN = new ListOperator("CHALK_PARAMETER_NOT_IN", "NOT IN");

  private final RexBuilder rexBuilder;
  private final int longest;

  private ParameterLists(RexBuilder rexBuilder, int longest) {
    this.rexBuilder = rexBuilder;
    this.longest = longest;
  }

  /** The shuttle for a source, which changes nothing where the source takes no {@code IN} list. */
  static RexShuttle of(RexBuilder rexBuilder, SourceCapabilities capabilities) {
    boolean lists =
        capabilities.getPushablePredicatesList().contains(PredicateShape.PREDICATE_SHAPE_IN);
    return new ParameterLists(rexBuilder, lists ? capabilities.getMaxInList() : 0);
  }

  @Override
  public RexNode visitCall(RexCall call) {
    RexNode visited = super.visitCall(call);
    return switch (visited.getKind()) {
      case OR -> listed((RexCall) visited, SqlKind.EQUALS, IN);
      case AND -> listed((RexCall) visited, SqlKind.NOT_EQUALS, NOT_IN);
      default -> visited;
    };
  }

  /** The condition with each run of comparisons of one value with a parameter written as a list. */
  private RexNode listed(RexCall condition, SqlKind comparison, SqlOperator list) {
    List<RexNode> operands = condition.getOperands();
    List<RexNode> written = new ArrayList<>(operands.size());
    for (int i = 0; i < operands.size(); ) {
      int end = i;
      while (end < operands.size()
          && end - i < longest
          && follows(operands.get(i), operands.get(end), comparison)) {
        end++;
      }
      if (end - i < 2) {
        end = i + 1;
        written.add(operands.get(i));
      } else {
        List<RexNode> members = new ArrayList<>(end - i + 1);
        members.add(((RexCall) operands.get(i)).getOperands().get(0));
        for (RexNode each : operands.subList(i, end)) {
          members.add(((RexCall) each).getOperands().get(1));
        }
        written.add(rexBuilder.makeCall(operands.get(i).getType(), list, members));
      }
      i = end;
    }
    if (written.size() == operands.size()) {
      return condition;
    }
    return written.size() == 1 ? written.get(0) : condition.clone(condition.getType(), written);
  }

  /** Whether {@code next} compares the value {@code first} does with a parameter of the same type. */
  private static boolean follows(RexNode first, RexNode next, SqlKind comparison) {
    if (first.getKind() != comparison || next.getKind() != comparison) {
      return false;
    }
    List<RexNode> one = ((RexCall) first).getOperands();
    List<RexNode> other = ((RexCall) next).getOperands();
    return parameter(other.get(1))
        && !parameter(one.get(0))
        && one.get(0).equals(other.get(0))
        && SqlTypeUtil.equalSansNullability(one.get(1).getType(), other.get(1).getType());
  }

  private static boolean parameter(RexNode node) {
    return node instanceof RexDynamicParam
        || node.getKind() == SqlKind.CAST && parameter(((RexCall) node).getOperands().get(0));
  }

  /** {@code x IN (a, b, …)}, whose first operand is {@code x}. */
  private static final class ListOperator extends SqlSpecialOperator {
    private final String keyword;

    ListOperator(String name, String keyword) {
      super(name, SqlKind.OTHER_FUNCTION, 32, true, ReturnTypes.BOOLEAN_NULLABLE, null, null);
      this.keyword = keyword;
    }

    @Override
    public SqlSyntax getSyntax() {
      return SqlSyntax.SPECIAL;
    }

    @Override
    public SqlOperandCountRange getOperandCountRange() {
      return SqlOperandCountRanges.from(3);
    }

    @Override
    public void unparse(SqlWriter writer, SqlCall call, int leftPrec, int rightPrec) {
      call.operand(0).unparse(writer, getLeftPrec(), getRightPrec());
      writer.keyword(keyword);
      SqlWriter.Frame list = writer.startList("(", ")");
      for (int i = 1; i < call.operandCount(); i++) {
        writer.sep(",");
        call.operand(i).unparse(writer, 0, 0);
      }
      writer.endList(list);
    }
  }
}
