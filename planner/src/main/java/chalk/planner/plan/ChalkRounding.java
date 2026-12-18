package chalk.planner.plan;

import java.math.BigDecimal;
import java.math.RoundingMode;
import java.util.List;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexLiteral;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.rex.RexVisitorImpl;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.sql.type.SqlTypeUtil;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * Chalk's rounding, applied to constants while planning (F336, F351, F352, D388), so that folding
 * gives the answer the executor gives over a column.
 *
 * <p>Chalk rounds a decimal's midpoint away from zero and a double's or a float's to even, on the
 * number's exact value: in a cast to an integer that drops a fraction, in {@code ROUND}, and —
 * towards zero — in {@code TRUNCATE}. A cast to a DECIMAL rounds into it as a DECIMAL does, away
 * from zero, from a double's exact value too, and from the number text reads as. Calcite's own evaluation does otherwise: it truncates
 * a cast to an integer, rounds a double by its shortest decimal digits, half up, and rounds into a
 * DECIMAL to even. So each of the four over constants is folded here, by type, and a fold Chalk
 * cannot make — an operand that is not yet a constant, a NaN, a result too wide for its type, a
 * negative zero a literal cannot hold — is left for the executor. {@link ChalkRexBuilder} keeps a
 * cast of a double literal to an exact type for this to fold.
 */
final class ChalkRounding {
  private ChalkRounding() {}

  /** {@code expression} with every rounding over constants folded by Chalk's rule. */
  static RexNode fold(RexBuilder rexBuilder, RexNode expression) {
    return expression.accept(new Folder(rexBuilder));
  }

  /** Whether {@code expression} still rounds something, which only the executor may evaluate. */
  static boolean roundsSomething(RexNode expression) {
    boolean[] found = {false};
    expression.accept(
        new RexVisitorImpl<Void>(true) {
          @Override
          public Void visitCall(RexCall call) {
            if (isRounding(call)) {
              found[0] = true;
            }
            return super.visitCall(call);
          }
        });
    return found[0];
  }

  private static boolean isRounding(RexCall call) {
    return SourceDialects.castDropsAFraction(call) || castsToDecimal(call) || mode(call) != null;
  }

  /**
   * A cast to a DECIMAL, which rounds into its scale: of a number, or of text that reads as one. Text
   * that does not is left as it was, to Calcite.
   */
  private static boolean castsToDecimal(RexCall call) {
    if (call.getKind() != org.apache.calcite.sql.SqlKind.CAST
        || call.getOperands().size() != 1
        || !SqlTypeUtil.isDecimal(call.getType())) {
      return false;
    }
    RexNode operand = call.getOperands().get(0);
    return SqlTypeUtil.isNumeric(operand.getType())
        || (operand instanceof RexLiteral text && SqlTypeUtil.isCharacter(text.getType()) && number(text) != null);
  }

  /** The number a text literal reads as, spaces either side trimmed, or null where it reads as none. */
  private static @Nullable BigDecimal number(RexLiteral text) {
    String value = text.getValueAs(String.class);
    if (value == null) {
      return null;
    }
    try {
      return new BigDecimal(value.trim());
    } catch (NumberFormatException notANumber) {
      return null;
    }
  }

  /** The rounding {@code ROUND} or {@code TRUNCATE} of a decimal or a floating point asks for, or null. */
  private static @Nullable RoundingMode mode(RexCall call) {
    if (call.getOperands().isEmpty()
        || UserOperators.declarationOf(call.getOperator()) != null) {
      return null;
    }
    RelDataType operand = call.getOperands().get(0).getType();
    boolean approximate = SqlTypeUtil.isApproximateNumeric(operand);
    if (!approximate && !SqlTypeUtil.isDecimal(operand)) {
      return null;
    }
    return switch (call.getOperator().getName()) {
      case "ROUND" -> approximate ? RoundingMode.HALF_EVEN : RoundingMode.HALF_UP;
      case "TRUNCATE" -> RoundingMode.DOWN;
      default -> null;
    };
  }

  private static final class Folder extends RexShuttle {
    private final RexBuilder rexBuilder;

    Folder(RexBuilder rexBuilder) {
      this.rexBuilder = rexBuilder;
    }

    @Override
    public RexNode visitCall(RexCall call) {
      RexNode visited = super.visitCall(call);
      if (!(visited instanceof RexCall rounding) || !isRounding(rounding)) {
        return visited;
      }
      RexNode folded = foldOne(rounding);
      return folded == null ? visited : folded;
    }

    private @Nullable RexNode foldOne(RexCall call) {
      if (!(call.getOperands().get(0) instanceof RexLiteral literal) || literal.isNull()) {
        return null;
      }
      RelDataType from = literal.getType();
      boolean approximate = SqlTypeUtil.isApproximateNumeric(from);
      BigDecimal value = exactValue(literal, approximate);
      if (value == null) {
        return null;
      }

      if (SourceDialects.castDropsAFraction(call)) {
        BigDecimal whole = value.setScale(0, approximate ? RoundingMode.HALF_EVEN : RoundingMode.HALF_UP);
        return fits(whole, call.getType()) ? rexBuilder.makeExactLiteral(whole, call.getType()) : null;
      }

      if (castsToDecimal(call)) {
        // Into the DECIMAL's scale away from zero, as every DECIMAL is rounded; a value too wide for
        // its precision is the executor's to refuse.
        RelDataType type = call.getType();
        BigDecimal rounded = value.setScale(type.getScale(), RoundingMode.HALF_UP);
        return rounded.precision() - rounded.scale() <= type.getPrecision() - type.getScale()
            ? rexBuilder.makeExactLiteral(rounded, type)
            : null;
      }

      RoundingMode mode = mode(call);
      Integer digits = digits(call);
      if (mode == null || digits == null) {
        return null;
      }
      BigDecimal result = value.setScale(digits, mode);
      if (result.signum() == 0 && value.signum() < 0 && approximate) {
        return null;    // -0.0, which no literal holds
      }
      RelDataType type = call.getType();
      if (approximate) {
        double asDouble = type.getSqlTypeName() == SqlTypeName.REAL
            ? result.floatValue()
            : result.doubleValue();
        return rexBuilder.makeApproxLiteral(new BigDecimal(asDouble), type);
      }
      if (result.scale() < type.getScale()) {
        result = result.setScale(type.getScale(), RoundingMode.UNNECESSARY);
      }
      return result.precision() - result.scale() <= type.getPrecision() - type.getScale()
          ? rexBuilder.makeExactLiteral(result, type)
          : null;
    }

    /**
     * The literal's exact value: a double's or a float's binary value, not its shortest digits; the
     * number text reads as.
     */
    private static @Nullable BigDecimal exactValue(RexLiteral literal, boolean approximate) {
      if (SqlTypeUtil.isCharacter(literal.getType())) {
        return number(literal);
      }
      if (approximate) {
        Double value = literal.getValueAs(Double.class);
        if (value == null || value.isNaN() || value.isInfinite()) {
          return null;
        }
        double exact = literal.getType().getSqlTypeName() == SqlTypeName.REAL
            ? (double) value.floatValue()
            : value;
        return new BigDecimal(exact);
      }
      return literal.getValueAs(BigDecimal.class);
    }

    /** The digit count of a {@code ROUND} or {@code TRUNCATE}: none is 0, a literal is itself. */
    private static @Nullable Integer digits(RexCall call) {
      List<RexNode> operands = call.getOperands();
      if (operands.size() == 1) {
        return 0;
      }
      if (operands.get(1) instanceof RexLiteral count && !count.isNull()) {
        BigDecimal n = count.getValueAs(BigDecimal.class);
        return n == null ? null : n.intValueExact();
      }
      return null;
    }

    /** Whether a whole number fits the integer type a cast asks for; one that doesn't raises at run time. */
    private static boolean fits(BigDecimal whole, RelDataType type) {
      long bits = switch (type.getSqlTypeName()) {
        case TINYINT -> 8;
        case SMALLINT -> 16;
        case INTEGER -> 32;
        default -> 64;
      };
      BigDecimal max = BigDecimal.valueOf(2).pow((int) bits - 1);
      return whole.compareTo(max.negate()) >= 0 && whole.compareTo(max) < 0;
    }
  }
}
