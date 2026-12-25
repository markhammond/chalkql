package chalk.planner.plan;

import java.math.BigDecimal;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexExecutor;
import org.apache.calcite.rex.RexLiteral;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.rex.RexUtil;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlFunction;
import org.apache.calcite.sql.SqlFunctionCategory;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlWriter;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.type.OperandTypes;
import org.apache.calcite.sql.type.ReturnTypes;

/**
 * {@code $chalk$cut(text, 1, n)}, the first {@code n} characters of a text: what {@code
 * CAST(x AS VARCHAR(n))} does after it casts (F465). A character is a code point, as it is for {@code
 * CHAR_LENGTH}.
 *
 * <p>It is {@code SUBSTRING(text, 1, n)} in the IR and wherever it is written as SQL. It is an operator
 * of its own because the planner knows more of it than of a {@code SUBSTRING}: it cannot raise, and
 * a database cuts from the first character as Chalk does, where its {@code SUBSTRING} from any other
 * may not agree. So {@link PushdownGate} sends it to a dialect it was measured on, whether or not the
 * source declares {@code SUBSTRING}, and a statement or a mask that writes {@code SUBSTRING} is sent
 * by that declaration, as before. Its name is reserved, so no statement writes it.
 */
public final class TextCut {
  private TextCut() {}

  public static final SqlFunction OPERATOR =
      new SqlFunction(
          "$chalk$cut",
          SqlKind.OTHER_FUNCTION,
          ReturnTypes.VARCHAR_NULLABLE,
          null,
          OperandTypes.VARIADIC,
          SqlFunctionCategory.STRING) {
        @Override
        public void unparse(SqlWriter writer, SqlCall call, int leftPrec, int rightPrec) {
          SqlCall written =
              SqlStdOperatorTable.SUBSTRING.createCall(call.getParserPosition(), call.getOperandList());
          writer.getDialect().unparseCall(writer, written, leftPrec, rightPrec);
        }
      };

  /** The first {@code length} characters of {@code text}, as a value of the cast's {@code type}. */
  public static RexNode make(RexBuilder rex, RelDataType type, RexNode text, int length) {
    return rex.makeCall(
        type,
        OPERATOR,
        List.of(
            text,
            rex.makeExactLiteral(BigDecimal.ONE),
            rex.makeExactLiteral(BigDecimal.valueOf(length))));
  }

  public static boolean is(RexNode node) {
    return node instanceof RexCall call && call.getOperator() == OPERATOR;
  }

  /** How many characters {@code cut} keeps. */
  static int length(RexCall cut) {
    return ((RexLiteral) cut.getOperands().get(2)).getValueAs(Integer.class);
  }

  /** The first {@code length} code points of {@code text}. */
  public static String cut(String text, int length) {
    return text.codePointCount(0, text.length()) <= length
        ? text
        : text.substring(0, text.offsetByCodePoints(0, length));
  }

  /**
   * {@code expression} with each cut of a constant worked out, its text first by {@code executor}.
   * Calcite has no function for a cut, and it counts UTF-16 units: it would cut {@code 'a😀'} again
   * as a literal of {@code VARCHAR(2)}, to half a character. So a text that is longer than {@code n}
   * by that count is left for the executor.
   */
  static RexNode fold(RexBuilder rex, RexNode expression, RexExecutor executor) {
    return expression.accept(
        new RexShuttle() {
          @Override
          public RexNode visitCall(RexCall call) {
            RexNode visited = super.visitCall(call);
            if (!is(visited) || !RexUtil.isConstant(visited)) {
              return visited;
            }
            RexCall cut = (RexCall) visited;
            RexNode text = cut.getOperands().get(0);
            if (!(text instanceof RexLiteral)) {
              List<RexNode> answers = new ArrayList<>(1);
              executor.reduce(rex, List.of(text), answers);
              text = answers.get(0);
            }
            if (!(text instanceof RexLiteral constant)) {
              return visited;
            }
            if (constant.isNull()) {
              return rex.makeNullLiteral(cut.getType());
            }
            String kept = cut(constant.getValueAs(String.class), length(cut));
            return kept.length() <= length(cut)
                ? rex.makeLiteral(kept, cut.getType(), true)
                : visited;
          }
        });
  }

  /** Whether {@code expression} holds a cut {@link #fold} left, which only the executor can answer. */
  static boolean cutsSomething(RexNode expression) {
    boolean[] found = new boolean[1];
    expression.accept(
        new org.apache.calcite.rex.RexVisitorImpl<Void>(true) {
          @Override
          public Void visitCall(RexCall call) {
            found[0] |= is(call);
            return super.visitCall(call);
          }
        });
    return found[0];
  }
}
