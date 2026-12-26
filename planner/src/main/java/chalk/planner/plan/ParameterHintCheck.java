package chalk.planner.plan;

import chalk.ir.v1.DecimalValue;
import chalk.ir.v1.Literal;
import chalk.ir.v1.Type;
import chalk.ir.v1.TypeKind;
import chalk.planner.ir.LiteralConverter;
import chalk.planner.rpc.v1.ParameterHint;
import java.math.BigDecimal;
import java.math.BigInteger;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * A request's hints, checked against the types the statement inferred for its parameters (D284, the
 * wire; design 49 §2).
 *
 * <p>This runs <b>after</b> validation, because the inferred type is what a hint is checked against
 * and there is no inferred type until the statement has validated. It reads the wire messages and
 * produces the map {@link ParameterHints} holds, so the hint class itself is still read by the three
 * places the firewall names and by nothing else.
 *
 * <p>A hint is accepted where the client would bind the same value, and is converted as binding it
 * would convert it (F450): an integer or a decimal to a {@code DOUBLE}, any number to a {@code
 * DECIMAL}, a date to a {@code TIMESTAMP}. The client binds only what the type holds exactly. A hint
 * informs an estimate, so one with more digits than the type is rounded rather than refused. What is
 * refused is a hint the parameter could not be bound to at all — a string for a timestamp, a
 * floating value for a count — and the refusal names the parameter, its type and the hint's type,
 * never the hint's value.
 */
public final class ParameterHintCheck {
  private ParameterHintCheck() {}

  /** A hint this statement's parameters cannot be about. {@code INVALID_REQUEST} to the host. */
  public static final class InvalidHintException extends RuntimeException {
    private static final long serialVersionUID = 1L;

    InvalidHintException(String message) {
      super(message);
    }
  }

  /**
   * The hints as {@link ParameterHints} holds them, refusing any the statement cannot be about.
   *
   * @param hints the request's hints, in the order it sent them
   * @param parameterTypes the IR type of each of the statement's parameters, by ordinal
   */
  public static Map<Integer, ParameterHints.Hint> resolve(
      List<ParameterHint> hints, List<Type> parameterTypes) {
    Map<Integer, ParameterHints.Hint> resolved = new LinkedHashMap<>();
    for (ParameterHint hint : hints) {
      int ordinal = hint.getOrdinal();
      if (ordinal < 0 || ordinal >= parameterTypes.size()) {
        throw new InvalidHintException(
            "a parameter value hint names parameter "
                + ordinal
                + " and this statement has "
                + parameterTypes.size()
                + (parameterTypes.size() == 1 ? " parameter" : " parameters")
                + ". A hint is optional, but a hint for a parameter that is not there is a mistake "
                + "rather than nothing said.");
      }

      Type type = parameterTypes.get(ordinal);
      switch (hint.getValueCase()) {
        case LITERAL -> {
          Literal literal = hint.getLiteral();
          if (literal.getValueCase() == Literal.ValueCase.IS_NULL) {
            // A typed NULL written the long way round: the same statement as `is_null`.
            resolved.put(ordinal, new ParameterHints.Hint(null, type));
            break;
          }

          Family wanted = familyOf(type.getKind());
          Family given = familyOf(kindOf(literal));
          // A client that does not say a hint's type means the parameter's own.
          Literal value =
              hint.hasType()
                  ? converted(literal, hint.getType(), type)
                  : sameFamily(literal, given, wanted);
          if (value == null) {
            throw new InvalidHintException(
                "the value hint for parameter "
                    + ordinal
                    + " is "
                    + (given == wanted ? "a fraction" : given.text)
                    + " and that parameter is "
                    + describe(type)
                    + ", which is "
                    + (given == wanted ? "a whole number" : wanted.text)
                    + ". A hint informs an estimate about the parameter it names, so it has to be a "
                    + "value that parameter could take.");
          }

          resolved.put(ordinal, new ParameterHints.Hint(value, type));
        }
        case IS_NULL -> resolved.put(ordinal, new ParameterHints.Hint(null, type));
        // A hint that says nothing is not a hint, and not an error either: a sparse container is the
        // API's own shape. It is dropped, so only the ordinals the caller said something about are
        // hinted.
        case VALUE_NOT_SET -> resolved.remove(ordinal);
      }
    }

    return resolved;
  }

  /** The hint's value in the parameter's type, or null where the parameter takes no such value. */
  private static @Nullable Literal converted(Literal literal, Type from, Type to) {
    Family given = familyOf(from.getKind());
    return switch (to.getKind()) {
      case TYPE_KIND_I8, TYPE_KIND_I16, TYPE_KIND_I32, TYPE_KIND_I64 ->
          given == Family.EXACT_NUMERIC ? integer(number(literal, from), to.getKind()) : null;
      case TYPE_KIND_FP32, TYPE_KIND_FP64 -> {
        if (given == Family.APPROXIMATE_NUMERIC) {
          yield floating(real(literal), to.getKind());
        }
        yield given == Family.EXACT_NUMERIC
            ? floating(number(literal, from).doubleValue(), to.getKind())
            : null;
      }
      case TYPE_KIND_DECIMAL -> {
        if (given == Family.APPROXIMATE_NUMERIC && Double.isFinite(real(literal))) {
          yield decimal(BigDecimal.valueOf(real(literal)), to.getScale());
        }
        yield given == Family.EXACT_NUMERIC ? decimal(number(literal, from), to.getScale()) : null;
      }
      case TYPE_KIND_DATE -> {
        // As a DateTime at midnight binds to a DATE.
        long day = perSecond(from) * SECONDS_IN_A_DAY;
        long days = literal.getTimestampValue() / day;
        yield given == Family.TIMESTAMP && days * day == literal.getTimestampValue() && days == (int) days
            ? Literal.newBuilder().setDateValue((int) days).build()
            : sameFamily(literal, given, Family.DATE);
      }
      case TYPE_KIND_TIMESTAMP ->
          given == Family.DATE
              ? timestamp(literal.getDateValue() * SECONDS_IN_A_DAY, 0, 1, to, false)
              : given == Family.TIMESTAMP
                  ? timestamp(0, literal.getTimestampValue(), perSecond(from), to, false)
                  : null;
      case TYPE_KIND_TIMESTAMP_TZ ->
          given == Family.TIMESTAMP_TZ
              ? timestamp(0, literal.getTimestampTzValue(), perSecond(from), to, true)
              : null;
      case TYPE_KIND_TIME ->
          // As a TimeSpan within a day binds to a TIME: both count microseconds.
          given == Family.INTERVAL_DAY
                  && literal.getIntervalDayValue() >= 0
                  && literal.getIntervalDayValue() < SECONDS_IN_A_DAY * 1_000_000L
              ? Literal.newBuilder().setTimeValue(literal.getIntervalDayValue()).build()
              : sameFamily(literal, given, Family.TIME);
      case TYPE_KIND_INTERVAL_YEAR -> {
        Literal months =
            given == Family.EXACT_NUMERIC
                ? integer(number(literal, from), TypeKind.TYPE_KIND_I32)
                : null;
        yield months == null
            ? sameFamily(literal, given, Family.INTERVAL_YEAR)
            : Literal.newBuilder().setIntervalYearValue(months.getI32Value()).build();
      }
      default -> sameFamily(literal, given, familyOf(to.getKind()));
    };
  }

  private static final long SECONDS_IN_A_DAY = 86_400L;

  private static @Nullable Literal sameFamily(Literal literal, Family given, Family wanted) {
    return given == wanted ? literal : null;
  }

  private static long perSecond(Type type) {
    return LiteralConverter.unitsPerSecond(type.getPrecision());
  }

  /** An integer's or a decimal's value. */
  private static BigDecimal number(Literal literal, Type type) {
    return switch (literal.getValueCase()) {
      case I8_VALUE -> BigDecimal.valueOf(literal.getI8Value());
      case I16_VALUE -> BigDecimal.valueOf(literal.getI16Value());
      case I32_VALUE -> BigDecimal.valueOf(literal.getI32Value());
      case I64_VALUE -> BigDecimal.valueOf(literal.getI64Value());
      default ->
          new BigDecimal(
              LiteralConverter.fromLittleEndian16(
                  literal.getDecimalValue().getUnscaled().toByteArray()),
              type.getScale());
    };
  }

  private static double real(Literal literal) {
    return literal.getValueCase() == Literal.ValueCase.FP32_VALUE
        ? literal.getFp32Value()
        : literal.getFp64Value();
  }

  /** A whole number, the nearest the type holds; or null for a fraction, which no integer takes. */
  private static @Nullable Literal integer(BigDecimal value, TypeKind kind) {
    if (value.stripTrailingZeros().scale() > 0) {
      return null;
    }

    BigInteger whole = value.toBigInteger();
    int bits =
        switch (kind) {
          case TYPE_KIND_I8 -> 8;
          case TYPE_KIND_I16 -> 16;
          case TYPE_KIND_I32 -> 32;
          default -> 64;
        };
    BigInteger most = BigInteger.ONE.shiftLeft(bits - 1).subtract(BigInteger.ONE);
    long held = whole.min(most).max(most.not()).longValueExact();
    return switch (kind) {
      case TYPE_KIND_I8 -> Literal.newBuilder().setI8Value((int) held).build();
      case TYPE_KIND_I16 -> Literal.newBuilder().setI16Value((int) held).build();
      case TYPE_KIND_I32 -> Literal.newBuilder().setI32Value((int) held).build();
      default -> Literal.newBuilder().setI64Value(held).build();
    };
  }

  private static Literal floating(double value, TypeKind kind) {
    return kind == TypeKind.TYPE_KIND_FP32
        ? Literal.newBuilder().setFp32Value((float) value).build()
        : Literal.newBuilder().setFp64Value(value).build();
  }

  /** The nearest value of {@code scale} the wire's sixteen bytes hold. */
  private static Literal decimal(BigDecimal value, int scale) {
    BigDecimal most = new BigDecimal(BigInteger.ONE.shiftLeft(127).subtract(BigInteger.ONE), scale);
    BigDecimal held = value.min(most).max(most.negate());
    return Literal.newBuilder()
        .setDecimalValue(
            DecimalValue.newBuilder().setUnscaled(LiteralConverter.unscaled(held, scale)))
        .build();
  }

  /** {@code seconds} and {@code units} of {@code perSecond}, counted in the target's units. */
  private static Literal timestamp(long seconds, long units, long perSecond, Type to, boolean zoned) {
    BigInteger wanted = BigInteger.valueOf(perSecond(to));
    BigInteger[] parts =
        BigInteger.valueOf(units).multiply(wanted).divideAndRemainder(BigInteger.valueOf(perSecond));
    BigInteger counted = BigInteger.valueOf(seconds).multiply(wanted).add(parts[0]);
    BigInteger most = BigInteger.valueOf(Long.MAX_VALUE);
    long held = counted.min(most).max(most.negate()).longValueExact();
    return zoned
        ? Literal.newBuilder().setTimestampTzValue(held).build()
        : Literal.newBuilder().setTimestampValue(held).build();
  }

  /** The families a refusal names the parameter's and the hint's types by. */
  private enum Family {
    BOOLEAN("a boolean"),
    EXACT_NUMERIC("an exact number"),
    APPROXIMATE_NUMERIC("a floating-point number"),
    CHARACTER("a string"),
    BINARY("a binary string"),
    DATE("a date"),
    TIME("a time"),
    TIMESTAMP("a timestamp"),
    TIMESTAMP_TZ("a timestamp with a time zone"),
    INTERVAL_DAY("a day-time interval"),
    INTERVAL_YEAR("a year-month interval"),
    UUID("a UUID"),
    LIST("a list"),
    UNKNOWN("a value of no known kind");

    private final String text;

    Family(String text) {
      this.text = text;
    }
  }

  private static Family familyOf(TypeKind kind) {
    return switch (kind) {
      case TYPE_KIND_BOOL -> Family.BOOLEAN;
      case TYPE_KIND_I8, TYPE_KIND_I16, TYPE_KIND_I32, TYPE_KIND_I64, TYPE_KIND_DECIMAL ->
          Family.EXACT_NUMERIC;
      case TYPE_KIND_FP32, TYPE_KIND_FP64 -> Family.APPROXIMATE_NUMERIC;
      case TYPE_KIND_STRING -> Family.CHARACTER;
      case TYPE_KIND_BINARY -> Family.BINARY;
      case TYPE_KIND_DATE -> Family.DATE;
      case TYPE_KIND_TIME -> Family.TIME;
      case TYPE_KIND_TIMESTAMP -> Family.TIMESTAMP;
      case TYPE_KIND_TIMESTAMP_TZ -> Family.TIMESTAMP_TZ;
      case TYPE_KIND_INTERVAL_DAY -> Family.INTERVAL_DAY;
      case TYPE_KIND_INTERVAL_YEAR -> Family.INTERVAL_YEAR;
      case TYPE_KIND_UUID -> Family.UUID;
      case TYPE_KIND_LIST -> Family.LIST;
      default -> Family.UNKNOWN;
    };
  }

  /** The kind a hint's value case is, which is how a hint declares its own type. */
  private static TypeKind kindOf(Literal literal) {
    return switch (literal.getValueCase()) {
      case BOOL_VALUE -> TypeKind.TYPE_KIND_BOOL;
      case I8_VALUE -> TypeKind.TYPE_KIND_I8;
      case I16_VALUE -> TypeKind.TYPE_KIND_I16;
      case I32_VALUE -> TypeKind.TYPE_KIND_I32;
      case I64_VALUE -> TypeKind.TYPE_KIND_I64;
      case FP32_VALUE -> TypeKind.TYPE_KIND_FP32;
      case FP64_VALUE -> TypeKind.TYPE_KIND_FP64;
      case STRING_VALUE -> TypeKind.TYPE_KIND_STRING;
      case BINARY_VALUE -> TypeKind.TYPE_KIND_BINARY;
      case DATE_VALUE -> TypeKind.TYPE_KIND_DATE;
      case TIME_VALUE -> TypeKind.TYPE_KIND_TIME;
      case TIMESTAMP_VALUE -> TypeKind.TYPE_KIND_TIMESTAMP;
      case TIMESTAMP_TZ_VALUE -> TypeKind.TYPE_KIND_TIMESTAMP_TZ;
      case DECIMAL_VALUE -> TypeKind.TYPE_KIND_DECIMAL;
      case UUID_VALUE -> TypeKind.TYPE_KIND_UUID;
      case INTERVAL_DAY_VALUE -> TypeKind.TYPE_KIND_INTERVAL_DAY;
      case INTERVAL_YEAR_VALUE -> TypeKind.TYPE_KIND_INTERVAL_YEAR;
      case LIST_VALUE -> TypeKind.TYPE_KIND_LIST;
      default -> TypeKind.TYPE_KIND_UNSPECIFIED;
    };
  }

  /** The parameter's type as a reader of the refusal would write it: {@code DECIMAL(38,0)}. */
  private static String describe(@Nullable Type type) {
    if (type == null) {
      return "of no known type";
    }

    String name = type.getKind().name().replace("TYPE_KIND_", "");
    return switch (type.getKind()) {
      case TYPE_KIND_DECIMAL -> name + "(" + type.getPrecision() + "," + type.getScale() + ")";
      case TYPE_KIND_TIME, TYPE_KIND_TIMESTAMP, TYPE_KIND_TIMESTAMP_TZ ->
          name + "(" + type.getPrecision() + ")";
      default -> name;
    };
  }
}
