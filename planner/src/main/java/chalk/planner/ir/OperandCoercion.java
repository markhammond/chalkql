package chalk.planner.ir;

import chalk.ir.v1.Cast;
import chalk.ir.v1.CastFailure;
import chalk.ir.v1.Expr;
import chalk.ir.v1.FunctionId;
import chalk.ir.v1.Type;
import chalk.ir.v1.TypeKind;
import chalk.planner.types.ChalkTypeSystem;
import java.util.ArrayList;
import java.util.EnumSet;
import java.util.List;
import java.util.Set;

/**
 * Operand homogeneity, I-IR-2 (docs/design/03-planner.md §5.3).
 *
 * <p>Calcite's validator already coerces most cases; this pass makes the guarantee unconditional, so
 * the executor's kernels can be closed over a single type at plan compilation and never need a
 * mixed-type path. {@code PlanValidator} on the client checks the same rule, so a gap here fails
 * loudly at plan receipt rather than quietly at run time.
 */
public final class OperandCoercion {
  private OperandCoercion() {}

  /** Calls whose value operands must share a kind. */
  private static final Set<FunctionId> HOMOGENEOUS =
      EnumSet.of(
          FunctionId.FUNCTION_ID_EQ,
          FunctionId.FUNCTION_ID_NE,
          FunctionId.FUNCTION_ID_LT,
          FunctionId.FUNCTION_ID_LE,
          FunctionId.FUNCTION_ID_GT,
          FunctionId.FUNCTION_ID_GE,
          FunctionId.FUNCTION_ID_IS_DISTINCT_FROM,
          FunctionId.FUNCTION_ID_IS_NOT_DISTINCT_FROM,
          FunctionId.FUNCTION_ID_ADD,
          FunctionId.FUNCTION_ID_SUBTRACT,
          FunctionId.FUNCTION_ID_MULTIPLY,
          FunctionId.FUNCTION_ID_DIVIDE,
          FunctionId.FUNCTION_ID_MODULUS,
          FunctionId.FUNCTION_ID_POWER,
          FunctionId.FUNCTION_ID_BIT_AND,
          FunctionId.FUNCTION_ID_BIT_OR,
          FunctionId.FUNCTION_ID_BIT_XOR,
          FunctionId.FUNCTION_ID_NULLIF,
          FunctionId.FUNCTION_ID_COALESCE);

  /**
   * Widening order for the numeric kinds. Anything outside this list is only compatible with itself,
   * which is what makes a STRING/I64 comparison an error rather than a silent conversion.
   */
  private static final List<TypeKind> NUMERIC_WIDTH =
      List.of(
          TypeKind.TYPE_KIND_I8,
          TypeKind.TYPE_KIND_I16,
          TypeKind.TYPE_KIND_I32,
          TypeKind.TYPE_KIND_I64,
          TypeKind.TYPE_KIND_DECIMAL,
          TypeKind.TYPE_KIND_FP32,
          TypeKind.TYPE_KIND_FP64);

  /**
   * Coerces a call's arguments if the function requires homogeneous operands.
   *
   * <p>DECIMAL arithmetic takes each DECIMAL as it is, at its own precision and scale, and an integer as
   * the DECIMAL that holds every value of its type (F453). The kernels read each operand's scale, and
   * the call's type says what the answer is rounded to, so a shared type would add nothing, and could
   * take digits away: no type of 38 digits holds both a {@code DECIMAL(28, 18)} and a
   * {@code DECIMAL(28, 2)}. {@code POWER} is computed over doubles, so each operand is cast to one.
   *
   * <p>A comparison of two such DECIMALs takes them as they are too, and compares them exactly (F511).
   * Any other comparison shares a type, which the executors compare digit for digit.
   */
  public static List<Expr> harmonise(FunctionId function, List<Expr> args) {
    if (!HOMOGENEOUS.contains(function) || args.size() < 2) {
      return args;
    }
    // Temporal arithmetic against an interval is heterogeneous by definition
    // (TIMESTAMP + INTERVAL_DAY -> TIMESTAMP), so it is exempt (docs/design/02-ir.md §6).
    if (args.stream().anyMatch(a -> isInterval(kindOf(a)))) {
      return args;
    }
    Type target = leastRestrictive(args);
    if (target == null) {
      return args;
    }
    if (function == FunctionId.FUNCTION_ID_POWER) {
      return harmoniseTo(DOUBLE, args);
    }
    return target.getKind() == TypeKind.TYPE_KIND_DECIMAL
            && (ARITHMETIC.contains(function)
                || function != FunctionId.FUNCTION_ID_COALESCE && apart(args))
        ? eachAsDecimal(args)
        : harmoniseTo(target, args);
  }

  private static final Type DOUBLE = Type.newBuilder().setKind(TypeKind.TYPE_KIND_FP64).build();

  /** Whether no DECIMAL of 38 digits holds every value of these types: see {@code DecimalsApart}. */
  private static boolean apart(List<Expr> args) {
    int whole = 0;
    int places = 0;
    for (Expr arg : args) {
      Type type = asDecimal(arg.getType());
      whole = Math.max(whole, type.getPrecision() - type.getScale());
      places = Math.max(places, type.getScale());
    }
    return whole + places > ChalkTypeSystem.MAX_DECIMAL_PRECISION;
  }

  private static List<Expr> eachAsDecimal(List<Expr> args) {
    List<Expr> result = new ArrayList<>(args.size());
    for (Expr arg : args) {
      result.add(coerce(arg, asDecimal(arg.getType())));
    }
    return result;
  }

  /** The DECIMAL that holds every value of an exact type: a DECIMAL is its own. */
  private static Type asDecimal(Type type) {
    int digits =
        switch (type.getKind()) {
          case TYPE_KIND_I8 -> 3;
          case TYPE_KIND_I16 -> 5;
          case TYPE_KIND_I32 -> 10;
          case TYPE_KIND_I64 -> 19;
          default -> 0;
        };
    return digits == 0
        ? type
        : type.toBuilder()
            .setKind(TypeKind.TYPE_KIND_DECIMAL)
            .setPrecision(digits)
            .setScale(0)
            .build();
  }

  /**
   * Temporal arithmetic with its timestamp operand at the result's precision (F310).
   *
   * <p>{@link #harmonise} leaves {@code TIMESTAMP + INTERVAL} alone, since the operands are of
   * different kinds by definition. But Calcite can give the sum a finer precision than the timestamp
   * it adds to: {@code TIMESTAMP(0) + INTERVAL MICROSECOND} is a {@code TIMESTAMP(6)}, which is what
   * {@code TIMESTAMPADD(MICROSECOND, n, TIMESTAMP '2000-01-01 00:00:00')} becomes when {@code n} is not
   * a constant. A timestamp's value is a count of units at its own precision (02-ir.md §3), and the
   * executor reads the operand at the precision of the call, so a precision-0 literal's milliseconds
   * were read as microseconds: the year 2000 became January 1970. Casting the operand to the result's
   * precision first is exact, since the result is never coarser than the operand.
   */
  public static List<Expr> temporalAtResultPrecision(
      FunctionId function, Type declared, List<Expr> args) {
    if ((function != FunctionId.FUNCTION_ID_ADD && function != FunctionId.FUNCTION_ID_SUBTRACT)
        || (declared.getKind() != TypeKind.TYPE_KIND_TIMESTAMP
            && declared.getKind() != TypeKind.TYPE_KIND_TIMESTAMP_TZ)
        || args.stream().noneMatch(a -> isInterval(kindOf(a)))) {
      return args;
    }
    List<Expr> result = new ArrayList<>(args.size());
    for (Expr arg : args) {
      result.add(kindOf(arg) == declared.getKind() ? coerce(arg, declared) : arg);
    }
    return result;
  }

  /** Arithmetic, whose result must be the kind its harmonised operands share. */
  private static final Set<FunctionId> ARITHMETIC =
      EnumSet.of(
          FunctionId.FUNCTION_ID_ADD,
          FunctionId.FUNCTION_ID_SUBTRACT,
          FunctionId.FUNCTION_ID_MULTIPLY,
          FunctionId.FUNCTION_ID_DIVIDE,
          FunctionId.FUNCTION_ID_MODULUS);

  /**
   * The type an arithmetic call produces once its operands have been harmonised.
   *
   * <p><b>V52, ADR 0024.</b> Calcite infers {@code MOD}'s type from its <em>second</em> argument —
   * {@code SqlStdOperatorTable.MOD} returns {@code ARG1_NULLABLE} — so {@code MOD(BIGINT, INTEGER)}
   * is an INTEGER while {@link #harmonise} widens both operands to BIGINT. The executor closes its
   * kernel over one type at compilation (I-IR-2's whole purpose) and takes it from the result, so it
   * read a 64-bit column as 32-bit lanes: wrong values, and a zero divisor out of the high half.
   * Every other arithmetic operator already gets the wider type from Calcite, which is why nothing
   * but MOD ever showed it.
   *
   * <p>Widening the result rather than narrowing an operand is the only safe direction: {@code a % b}
   * is bounded by {@code |b|} and always fits the wider type, where a cast of {@code a} down to the
   * narrower one could overflow. The call is then cast back to what the row type declares, which is
   * exact for the same reason — see {@link #narrowed}.
   */
  public static Type resultOf(FunctionId function, Type declared, List<Expr> args) {
    if (!ARITHMETIC.contains(function) || args.size() < 2) {
      return declared;
    }

    TypeKind operands = kindOf(args.get(0));
    if (operands != kindOf(args.get(1))) {
      return declared;
    }

    int declaredWidth = NUMERIC_WIDTH.indexOf(declared.getKind());
    int operandWidth = NUMERIC_WIDTH.indexOf(operands);
    if (declaredWidth < 0 || operandWidth <= declaredWidth) {
      return declared;
    }

    return declared.toBuilder()
        .setKind(operands)
        .setPrecision(args.get(0).getType().getPrecision())
        .setScale(args.get(0).getType().getScale())
        .build();
  }

  /**
   * The call, cast back to what the row type declares if {@link #resultOf} widened it (V52). The
   * narrowing is exact: the widening only ever happens for {@code MOD}, whose value is bounded by
   * its second operand's original width.
   */
  public static Expr narrowed(Expr call, Type declared) {
    return compatible(call.getType(), declared) ? call : coerce(call, declared);
  }

  /** Coerces every expression to the target's kind, scale and precision. */
  public static List<Expr> harmoniseTo(Type target, List<Expr> exprs) {
    List<Expr> result = new ArrayList<>(exprs.size());
    for (Expr expr : exprs) {
      result.add(coerce(expr, target));
    }
    return result;
  }

  private static Expr coerce(Expr expr, Type target) {
    if (!expr.hasType() || compatible(expr.getType(), target)) {
      return expr;
    }
    Type castType =
        target.toBuilder().setNullable(expr.getType().getNullable() || target.getNullable()).build();
    return Expr.newBuilder()
        .setType(castType)
        .setCast(Cast.newBuilder().setInput(expr).setOnFailure(CastFailure.CAST_FAILURE_ERROR))
        .build();
  }

  /** Nullability may differ; kind, DECIMAL scale and temporal precision may not (I-IR-2). */
  static boolean compatible(Type left, Type right) {
    if (left.getKind() != right.getKind()) {
      return false;
    }
    if (left.getKind() == TypeKind.TYPE_KIND_DECIMAL) {
      return left.getScale() == right.getScale() && left.getPrecision() == right.getPrecision();
    }
    if (isTemporal(left.getKind())) {
      return left.getPrecision() == right.getPrecision();
    }
    return true;
  }

  /**
   * The type every operand can widen to, or null when they already agree or cannot be reconciled —
   * in which case the operands are left alone and {@code PlanValidator} reports the real problem
   * with the expression's path, rather than this pass inventing a conversion.
   */
  private static Type leastRestrictive(List<Expr> args) {
    Type widest = args.get(0).getType();
    for (Expr arg : args) {
      Type type = arg.getType();
      if (compatible(widest, type)) {
        continue;
      }
      if (type.getKind() == TypeKind.TYPE_KIND_DECIMAL
          && widest.getKind() == TypeKind.TYPE_KIND_DECIMAL) {
        widest = holdingBoth(widest, type);
        continue;
      }
      if (type.getKind() == widest.getKind()) {
        // Same kind, different precision: take the wider.
        widest =
            widest.toBuilder()
                .setPrecision(Math.max(widest.getPrecision(), type.getPrecision()))
                .build();
        continue;
      }
      if (isInstantAndWallClock(widest.getKind(), type.getKind())) {
        // F428: a wall clock beside an instant is the instant it is in UTC, as the planner casts it in a
        // comparison. A subtraction reaches here without that cast.
        widest =
            widest.toBuilder()
                .setKind(TypeKind.TYPE_KIND_TIMESTAMP_TZ)
                .setPrecision(Math.max(widest.getPrecision(), type.getPrecision()))
                .build();
        continue;
      }
      int left = NUMERIC_WIDTH.indexOf(widest.getKind());
      int right = NUMERIC_WIDTH.indexOf(type.getKind());
      if (left < 0 || right < 0) {
        return null;
      }
      widest = right > left ? merge(type, widest) : merge(widest, type);
    }
    return widest;
  }

  /** Widens {@code wider} enough to hold {@code narrower}; only DECIMAL carries a scale. */
  private static Type merge(Type wider, Type narrower) {
    return wider.getKind() == TypeKind.TYPE_KIND_DECIMAL
        ? holdingBoth(wider, asDecimal(narrower))
        : wider;
  }

  /**
   * The DECIMAL with the whole digits of whichever has more and the places of whichever has more. Taking
   * the larger precision and the larger scale apart loses whole digits: {@code DECIMAL(7, 2)} and
   * {@code DECIMAL(4, 4)} need nine digits, not seven. Past 38 digits the places are kept, so a value
   * that does not fit is refused where rounding one could answer a comparison wrongly.
   */
  private static Type holdingBoth(Type left, Type right) {
    int scale = Math.max(left.getScale(), right.getScale());
    int whole =
        Math.max(left.getPrecision() - left.getScale(), right.getPrecision() - right.getScale());
    return left.toBuilder()
        .setPrecision(Math.min(ChalkTypeSystem.MAX_DECIMAL_PRECISION, whole + scale))
        .setScale(scale)
        .build();
  }

  private static TypeKind kindOf(Expr expr) {
    return expr.hasType() ? expr.getType().getKind() : TypeKind.TYPE_KIND_UNSPECIFIED;
  }

  private static boolean isInterval(TypeKind kind) {
    return kind == TypeKind.TYPE_KIND_INTERVAL_DAY || kind == TypeKind.TYPE_KIND_INTERVAL_YEAR;
  }

  private static boolean isInstantAndWallClock(TypeKind left, TypeKind right) {
    return (left == TypeKind.TYPE_KIND_TIMESTAMP_TZ && right == TypeKind.TYPE_KIND_TIMESTAMP)
        || (left == TypeKind.TYPE_KIND_TIMESTAMP && right == TypeKind.TYPE_KIND_TIMESTAMP_TZ);
  }

  private static boolean isTemporal(TypeKind kind) {
    return kind == TypeKind.TYPE_KIND_DATE
        || kind == TypeKind.TYPE_KIND_TIME
        || kind == TypeKind.TYPE_KIND_TIMESTAMP
        || kind == TypeKind.TYPE_KIND_TIMESTAMP_TZ;
  }
}
