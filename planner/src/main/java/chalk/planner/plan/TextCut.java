package chalk.planner.plan;

import java.math.BigDecimal;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.avatica.util.ByteString;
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
import org.apache.calcite.sql.type.SqlTypeUtil;

/**
 * {@code $chalk$cut(text, 1, n)}, the first {@code n} characters of a text: what {@code
 * CAST(x AS VARCHAR(n))} does after it casts (F465). A character is a code point, as it is for {@code
 * CHAR_LENGTH}. Of a binary value it is the first {@code n} bytes, and what is said here of characters
 * is so of its bytes.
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

  /**
   * {@code $chalk$last(text, n)}, the last {@code n} characters: {@code RIGHT(text, n)} of a length
   * known while planning. The IR has no such function, and it is given as {@link #expandLast} says. A
   * database is sent its own form, which counts back from the end and reads the text once.
   */
  public static final SqlFunction LAST =
      new SqlFunction(
          "$chalk$last",
          SqlKind.OTHER_FUNCTION,
          ReturnTypes.VARCHAR_NULLABLE,
          null,
          OperandTypes.VARIADIC,
          SqlFunctionCategory.STRING) {
        @Override
        public void unparse(SqlWriter writer, SqlCall call, int leftPrec, int rightPrec) {
          boolean fromTheEnd = writer.getDialect() instanceof ChalkSqlDialects.Sqlite;
          SqlWriter.Frame arguments = writer.startFunCall(fromTheEnd ? "SUBSTR" : "RIGHT");
          call.operand(0).unparse(writer, 0, 0);
          writer.sep(",", true);
          if (fromTheEnd) {
            writer.print("-");
          }
          call.operand(1).unparse(writer, 0, 0);
          writer.endFunCall(arguments);
        }
      };

  /** The first {@code length} characters of {@code text}, as a value of {@code type}. */
  public static RexNode make(RexBuilder rex, RelDataType type, RexNode text, int length) {
    return rex.makeCall(
        type,
        OPERATOR,
        List.of(
            text,
            rex.makeExactLiteral(BigDecimal.ONE),
            rex.makeExactLiteral(BigDecimal.valueOf(length))));
  }

  /** The last {@code length} characters of {@code text}, as a value of {@code type}. */
  public static RexNode makeLast(RexBuilder rex, RelDataType type, RexNode text, int length) {
    return rex.makeCall(
        type, LAST, List.of(text, rex.makeExactLiteral(BigDecimal.valueOf(length))));
  }

  /** Whether {@code node} keeps the first or the last characters of a text. */
  public static boolean is(RexNode node) {
    return node instanceof RexCall call && (call.getOperator() == OPERATOR || isLast(call));
  }

  public static boolean isLast(RexCall call) {
    return call.getOperator() == LAST;
  }

  /** How many characters {@code cut} keeps. */
  static int length(RexCall cut) {
    return ((RexLiteral) cut.getOperands().get(cut.getOperands().size() - 1))
        .getValueAs(Integer.class);
  }

  /**
   * {@code SUBSTRING(text, CHAR_LENGTH(text) + 1 - n, n)}. A start before the first character counts
   * against the length, so a text shorter than {@code n} is whole.
   */
  public static RexNode expandLast(RexBuilder rex, RexCall last) {
    RexNode text = last.getOperands().get(0);
    RexNode start =
        rex.makeCall(
            SqlStdOperatorTable.PLUS,
            rex.makeCall(lengthOf(text.getType()), text),
            rex.makeExactLiteral(BigDecimal.valueOf(1L - length(last))));
    return rex.makeCall(
        last.getType(), SqlStdOperatorTable.SUBSTRING, List.of(text, start, last.getOperands().get(1)));
  }

  /** What counts a value of {@code type} as a cut does: its characters, or a binary value's bytes. */
  public static SqlFunction lengthOf(RelDataType type) {
    return SqlTypeUtil.isBinary(type)
        ? SqlStdOperatorTable.OCTET_LENGTH
        : SqlStdOperatorTable.CHAR_LENGTH;
  }

  /** The bytes of {@code value} that {@code cut} keeps. */
  private static ByteString kept(RexCall cut, ByteString value) {
    int length = Math.min(length(cut), value.length());
    return isLast(cut) ? value.substring(value.length() - length) : value.substring(0, length);
  }

  /** The code points of {@code text} that {@code cut} keeps. */
  private static String kept(RexCall cut, String text) {
    int length = length(cut);
    if (text.codePointCount(0, text.length()) <= length) {
      return text;
    }
    return isLast(cut)
        ? text.substring(text.offsetByCodePoints(text.length(), -length))
        : text.substring(0, text.offsetByCodePoints(0, length));
  }

  /**
   * {@code expression} with each cut of a constant worked out, its text first by {@code executor}.
   * Calcite has no function for a cut, and it counts UTF-16 units: it would cut {@code 'a😀'} again
   * as a literal of {@code VARCHAR(2)}, to half a character. So a text that is longer than its type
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
            if (SqlTypeUtil.isBinary(constant.getType())) {
              return rex.makeLiteral(kept(cut, constant.getValueAs(ByteString.class)), cut.getType(), true);
            }
            String kept = kept(cut, constant.getValueAs(String.class));
            int room = cut.getType().getPrecision();
            return room == RelDataType.PRECISION_NOT_SPECIFIED || kept.length() <= room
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
