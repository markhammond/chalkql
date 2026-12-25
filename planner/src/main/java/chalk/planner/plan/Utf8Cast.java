package chalk.planner.plan;

import java.nio.ByteBuffer;
import java.nio.charset.CharacterCodingException;
import java.nio.charset.StandardCharsets;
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
import org.apache.calcite.rex.RexVisitorImpl;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.type.SqlTypeUtil;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * A cast between bytes and text (D416): the bytes are the text's UTF-8, both ways. Bytes that are not
 * UTF-8 have no text, so {@code CAST} of them fails and {@code SAFE_CAST} is NULL.
 *
 * <p>Calcite's own evaluation writes the bytes' hexadecimal digits instead, so a constant is worked out
 * here, and one that cannot be is left for the executor, which raises or answers NULL.
 */
public final class Utf8Cast {
  private Utf8Cast() {}

  /** Whether {@code node} is a cast of bytes to text or of text to bytes. */
  public static boolean is(RexNode node) {
    return decodes(node) || encodes(node);
  }

  /** Whether {@code node} is a cast of bytes to text, which fails where they are not UTF-8. */
  public static boolean decodes(RexNode node) {
    return isCast(node) && SqlTypeUtil.isBinary(operand(node).getType()) && SqlTypeUtil.isCharacter(node.getType());
  }

  /** Whether {@code node} is a cast of text to bytes, which cannot fail. */
  public static boolean encodes(RexNode node) {
    return isCast(node) && SqlTypeUtil.isCharacter(operand(node).getType()) && SqlTypeUtil.isBinary(node.getType());
  }

  private static boolean isCast(RexNode node) {
    return node.getKind() == SqlKind.CAST || node.getKind() == SqlKind.SAFE_CAST;
  }

  private static RexNode operand(RexNode cast) {
    return ((RexCall) cast).getOperands().get(0);
  }

  /** {@code expression} with each such cast of a constant worked out, its operand first by {@code executor}. */
  static RexNode fold(RexBuilder rex, RexNode expression, RexExecutor executor) {
    return expression.accept(
        new RexShuttle() {
          @Override
          public RexNode visitCall(RexCall call) {
            RexNode visited = super.visitCall(call);
            if (!is(visited) || !RexUtil.isConstant(visited)) {
              return visited;
            }
            RexNode value = operand(visited);
            if (!(value instanceof RexLiteral)) {
              List<RexNode> answers = new ArrayList<>(1);
              executor.reduce(rex, List.of(value), answers);
              value = answers.get(0);
            }
            if (!(value instanceof RexLiteral constant)) {
              return visited;
            }
            RelDataType type = visited.getType();
            if (constant.isNull()) {
              return rex.makeNullLiteral(type);
            }
            if (encodes(visited)) {
              byte[] bytes = constant.getValueAs(String.class).getBytes(StandardCharsets.UTF_8);
              return fits(type, bytes.length) ? rex.makeLiteral(new ByteString(bytes), type, true) : visited;
            }
            String text = decoded(constant.getValueAs(ByteString.class).getBytes());
            return text != null && fits(type, text.length()) ? rex.makeLiteral(text, type, true) : visited;
          }
        });
  }

  private static boolean fits(RelDataType type, int length) {
    return type.getPrecision() == RelDataType.PRECISION_NOT_SPECIFIED || length <= type.getPrecision();
  }

  /** The text, or null where the bytes are not UTF-8: a new decoder reports what a String would replace. */
  private static @Nullable String decoded(byte[] bytes) {
    try {
      return StandardCharsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(bytes)).toString();
    } catch (CharacterCodingException notUtf8) {
      return null;
    }
  }

  /** Whether {@code expression} holds a cast {@link #fold} left, which only the executor can answer. */
  static boolean castsSomething(RexNode expression) {
    boolean[] found = new boolean[1];
    expression.accept(
        new RexVisitorImpl<Void>(true) {
          @Override
          public Void visitCall(RexCall call) {
            found[0] |= is(call);
            return super.visitCall(call);
          }
        });
    return found[0];
  }
}
