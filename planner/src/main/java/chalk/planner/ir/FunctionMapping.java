package chalk.planner.ir;

import chalk.ir.v1.AggregateFunctionId;
import chalk.ir.v1.FunctionId;
import chalk.ir.v1.WindowFunctionId;
import chalk.planner.ErrorCode;
import chalk.planner.UnsupportedFeatureException;
import chalk.planner.plan.ChalkOperatorTable;
import java.util.LinkedHashMap;
import java.util.Locale;
import java.util.Map;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.sql.SqlAggFunction;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlOperator;

/**
 * Calcite operator → IR {@link FunctionId}. The IR names functions by a stable numeric id rather
 * than a string, so this table is the one place the two vocabularies meet (docs/design/02-ir.md §9).
 *
 * <p>Anything not here is {@link UnsupportedFeatureException} naming the operator, never a guess: a
 * function mapped to the wrong id is a wrong-answer bug the executor cannot detect.
 */
public final class FunctionMapping {
  private FunctionMapping() {}

  /** By {@link SqlKind}, which is how Calcite identifies its built-in operators. */
  private static final Map<SqlKind, FunctionId> BY_KIND = byKind();

  /** By operator name, for the many operators that share {@code SqlKind.OTHER_FUNCTION}. */
  private static final Map<String, FunctionId> BY_NAME = byName();

  /** By operator, where Calcite has another of the same name that isn't ChalkQL's. */
  private static final Map<SqlOperator, FunctionId> BY_OPERATOR =
      Map.of(
          ChalkOperatorTable.BITAND, FunctionId.FUNCTION_ID_BIT_AND,
          ChalkOperatorTable.BITOR, FunctionId.FUNCTION_ID_BIT_OR,
          ChalkOperatorTable.BITXOR, FunctionId.FUNCTION_ID_BIT_XOR,
          ChalkOperatorTable.BITNOT, FunctionId.FUNCTION_ID_BIT_NOT);

  private static Map<SqlKind, FunctionId> byKind() {
    Map<SqlKind, FunctionId> map = new LinkedHashMap<>();
    map.put(SqlKind.EQUALS, FunctionId.FUNCTION_ID_EQ);
    map.put(SqlKind.NOT_EQUALS, FunctionId.FUNCTION_ID_NE);
    map.put(SqlKind.LESS_THAN, FunctionId.FUNCTION_ID_LT);
    map.put(SqlKind.LESS_THAN_OR_EQUAL, FunctionId.FUNCTION_ID_LE);
    map.put(SqlKind.GREATER_THAN, FunctionId.FUNCTION_ID_GT);
    map.put(SqlKind.GREATER_THAN_OR_EQUAL, FunctionId.FUNCTION_ID_GE);
    map.put(SqlKind.IS_DISTINCT_FROM, FunctionId.FUNCTION_ID_IS_DISTINCT_FROM);
    map.put(SqlKind.IS_NOT_DISTINCT_FROM, FunctionId.FUNCTION_ID_IS_NOT_DISTINCT_FROM);

    map.put(SqlKind.AND, FunctionId.FUNCTION_ID_AND);
    map.put(SqlKind.OR, FunctionId.FUNCTION_ID_OR);
    map.put(SqlKind.NOT, FunctionId.FUNCTION_ID_NOT);
    map.put(SqlKind.IS_NULL, FunctionId.FUNCTION_ID_IS_NULL);
    map.put(SqlKind.IS_NOT_NULL, FunctionId.FUNCTION_ID_IS_NOT_NULL);
    map.put(SqlKind.IS_TRUE, FunctionId.FUNCTION_ID_IS_TRUE);
    map.put(SqlKind.IS_NOT_TRUE, FunctionId.FUNCTION_ID_IS_NOT_TRUE);
    map.put(SqlKind.IS_FALSE, FunctionId.FUNCTION_ID_IS_FALSE);
    map.put(SqlKind.IS_NOT_FALSE, FunctionId.FUNCTION_ID_IS_NOT_FALSE);

    map.put(SqlKind.PLUS, FunctionId.FUNCTION_ID_ADD);
    map.put(SqlKind.MINUS, FunctionId.FUNCTION_ID_SUBTRACT);
    map.put(SqlKind.TIMES, FunctionId.FUNCTION_ID_MULTIPLY);
    map.put(SqlKind.DIVIDE, FunctionId.FUNCTION_ID_DIVIDE);
    map.put(SqlKind.MOD, FunctionId.FUNCTION_ID_MODULUS);
    map.put(SqlKind.MINUS_PREFIX, FunctionId.FUNCTION_ID_NEGATE);

    map.put(SqlKind.EXTRACT, FunctionId.FUNCTION_ID_EXTRACT);
    map.put(SqlKind.COALESCE, FunctionId.FUNCTION_ID_COALESCE);
    map.put(SqlKind.NULLIF, FunctionId.FUNCTION_ID_NULLIF);
    map.put(SqlKind.POSITION, FunctionId.FUNCTION_ID_POSITION);
    map.put(SqlKind.TRIM, FunctionId.FUNCTION_ID_TRIM);

    // Lists (D58). ITEM is also how Calcite spells a MAP lookup and a ROW field access; the operand
    // types decide, and RelToIr's type mapping refuses anything but a LIST before this is reached.
    map.put(SqlKind.ITEM, FunctionId.FUNCTION_ID_ITEM);
    return Map.copyOf(map);
  }

  private static Map<String, FunctionId> byName() {
    Map<String, FunctionId> map = new LinkedHashMap<>();
    map.put("ABS", FunctionId.FUNCTION_ID_ABS);
    map.put("ROUND", FunctionId.FUNCTION_ID_ROUND);
    map.put("TRUNCATE", FunctionId.FUNCTION_ID_TRUNCATE);
    map.put("POWER", FunctionId.FUNCTION_ID_POWER);
    map.put("SQRT", FunctionId.FUNCTION_ID_SQRT);
    map.put("LN", FunctionId.FUNCTION_ID_LN);
    map.put("LOG10", FunctionId.FUNCTION_ID_LOG10);
    map.put("EXP", FunctionId.FUNCTION_ID_EXP);
    map.put("SIGN", FunctionId.FUNCTION_ID_SIGN);

    map.put("||", FunctionId.FUNCTION_ID_CONCAT);
    map.put("UPPER", FunctionId.FUNCTION_ID_UPPER);
    map.put("LOWER", FunctionId.FUNCTION_ID_LOWER);
    map.put("SUBSTRING", FunctionId.FUNCTION_ID_SUBSTRING);
    map.put("CHAR_LENGTH", FunctionId.FUNCTION_ID_CHAR_LENGTH);
    map.put("CHARACTER_LENGTH", FunctionId.FUNCTION_ID_CHAR_LENGTH);
    map.put("OCTET_LENGTH", FunctionId.FUNCTION_ID_OCTET_LENGTH);
    map.put("LTRIM", FunctionId.FUNCTION_ID_LTRIM);
    map.put("RTRIM", FunctionId.FUNCTION_ID_RTRIM);
    map.put("REPLACE", FunctionId.FUNCTION_ID_REPLACE);
    map.put("STARTS_WITH", FunctionId.FUNCTION_ID_STARTS_WITH);
    map.put("ENDS_WITH", FunctionId.FUNCTION_ID_ENDS_WITH);

    map.put("CURRENT_TIMESTAMP", FunctionId.FUNCTION_ID_CURRENT_TIMESTAMP);
    // The same instant: ChalkQL has no session time zone, so the local wall clock is UTC's (D337).
    map.put("LOCALTIMESTAMP", FunctionId.FUNCTION_ID_CURRENT_TIMESTAMP);
    map.put("CURRENT_DATE", FunctionId.FUNCTION_ID_CURRENT_DATE);
    map.put("TIMESTAMPDIFF", FunctionId.FUNCTION_ID_TIMESTAMP_DIFF);
    map.put("TIMESTAMPADD", FunctionId.FUNCTION_ID_TIMESTAMP_ADD);
    // Chalk's own, registered in the planner's operator table (D52).
    map.put("TIME_BUCKET", FunctionId.FUNCTION_ID_TIME_BUCKET);

    // Lists (D58). CARDINALITY is standard; ARRAY_TO_STRING lives in the BIG_QUERY library, which a
    // request asks for through PlannerOptions.libraries (D60).
    map.put("CARDINALITY", FunctionId.FUNCTION_ID_CARDINALITY);
    map.put("ARRAY_TO_STRING", FunctionId.FUNCTION_ID_ARRAY_TO_STRING);

    // The entitlement layer's two (step 26, 16-entitlements.md §4), Chalk's own like TIME_BUCKET.
    map.put("FINGERPRINT", FunctionId.FUNCTION_ID_FINGERPRINT);
    map.put("PRESENT", FunctionId.FUNCTION_ID_PRESENT);
    // The pass's own guard round a rule's condition (F302), never a statement's.
    map.put("$CHALK$GUARDED", FunctionId.FUNCTION_ID_GUARDED);
    // The one value of a sub-query, or an error for a second row; the planner's own too.
    map.put("$CHALK$ONE_ROW", FunctionId.FUNCTION_ID_ONE_ROW);
    // F465: a cast's cut to its length, the first characters of a text.
    map.put("$CHALK$CUT", FunctionId.FUNCTION_ID_SUBSTRING);
    return Map.copyOf(map);
  }

  /**
   * The IR id for a scalar operator.
   *
   * @param temporalUnitArgument true when the call carries a {@code FLAG(unit)} argument, which is
   *     what distinguishes {@code FLOOR(ts TO HOUR)} from numeric {@code FLOOR(x)}.
   */
  public static FunctionId scalar(SqlOperator operator, boolean temporalUnitArgument) {
    if (operator.getKind() == SqlKind.FLOOR) {
      return temporalUnitArgument
          ? FunctionId.FUNCTION_ID_FLOOR_TEMPORAL
          : FunctionId.FUNCTION_ID_FLOOR;
    }
    if (operator.getKind() == SqlKind.CEIL) {
      return temporalUnitArgument
          ? FunctionId.FUNCTION_ID_CEIL_TEMPORAL
          : FunctionId.FUNCTION_ID_CEIL;
    }

    if (operator.getKind() == SqlKind.LIKE) {
      return like(operator);
    }

    FunctionId own = BY_OPERATOR.get(operator);
    if (own != null) {
      return own;
    }
    FunctionId byKind = BY_KIND.get(operator.getKind());
    if (byKind != null) {
      return byKind;
    }
    FunctionId byName = BY_NAME.get(operator.getName().toUpperCase(Locale.ROOT));
    if (byName != null) {
      return byName;
    }
    throw new UnsupportedFeatureException(
        ErrorCode.UNSUPPORTED_FUNCTION,
        "function " + operator.getName() + " (" + operator.getKind() + ")",
        switch (operator.getKind()) {
          case BITAND, BITOR, BITXOR, BITNOT ->
              "Write BITAND(a, b), BITOR(a, b), BITXOR(a, b) or BITNOT(a), over whole numbers.";
          default -> "ChalkQL does not implement this function.";
        });
  }

  /**
   * The LIKE family, by name rather than by kind (D316, F154): {@code ILIKE} shares {@code LIKE}'s
   * {@link SqlKind}, and mapping by kind planned it as the case-sensitive {@code LIKE} — a silent
   * wrong answer. A negated form never reaches here ({@code NOT LIKE} becomes {@code NOT(LIKE)} in
   * conversion); any other operator of the kind is refused by name rather than guessed at.
   */
  private static FunctionId like(SqlOperator operator) {
    return switch (operator.getName().toUpperCase(Locale.ROOT)) {
      case "LIKE" -> FunctionId.FUNCTION_ID_LIKE;
      case "ILIKE" -> FunctionId.FUNCTION_ID_ILIKE;
      default ->
          throw new UnsupportedFeatureException(
              ErrorCode.UNSUPPORTED_FUNCTION,
              "the LIKE-kind operator " + operator.getName(),
              "Only LIKE and ILIKE are implemented; another member of the family would be "
                  + "evaluated as one of them, and answer differently.");
    };
  }

  /**
   * The IR id for a scalar call, or null when the IR has none for it. The question the pushdown gate
   * asks (D82): "is this a function the source could be told about at all?" — where an unmapped
   * function is a plain no rather than a planning failure, because the call is perfectly runnable
   * locally.
   */
  public static @org.checkerframework.checker.nullness.qual.Nullable FunctionId tryFunctionOf(
      RexCall call) {
    boolean temporalUnit =
        call.getOperands().size() > 1
            && call.getOperands().get(call.getOperands().size() - 1).getKind() == SqlKind.LITERAL
            && call.getOperands().get(call.getOperands().size() - 1).getType().getSqlTypeName()
                == org.apache.calcite.sql.type.SqlTypeName.SYMBOL;
    try {
      return scalar(call.getOperator(), temporalUnit);
    } catch (UnsupportedFeatureException unmapped) {
      return null;
    }
  }

  /** The aggregate twin of {@link #tryFunctionOf}: null rather than a throw for an unmapped one. */
  public static @org.checkerframework.checker.nullness.qual.Nullable AggregateFunctionId
      tryAggregateOf(org.apache.calcite.rel.core.AggregateCall call) {
    try {
      return aggregate(call.getAggregation());
    } catch (UnsupportedFeatureException unmapped) {
      return null;
    }
  }

  /** The IR id for an aggregate function. */
  public static AggregateFunctionId aggregate(SqlAggFunction function) {
    // $SUM0 shares SqlKind.SUM0; COUNT, MIN, MAX and SUM are unambiguous by kind.
    return switch (function.getKind()) {
      case COUNT -> AggregateFunctionId.AGGREGATE_FUNCTION_ID_COUNT;
      case SUM -> AggregateFunctionId.AGGREGATE_FUNCTION_ID_SUM;
      case SUM0 -> AggregateFunctionId.AGGREGATE_FUNCTION_ID_SUM0;
      // BOOL_AND and BOOL_OR, and the standard's EVERY and SOME, are MIN and MAX over a boolean to
      // Calcite. The IR keeps them apart: what an entitlement lets a caller aggregate depends on
      // which was written (F265).
      case MIN ->
          isBooleanExtremum(function)
              ? AggregateFunctionId.AGGREGATE_FUNCTION_ID_BOOL_AND
              : AggregateFunctionId.AGGREGATE_FUNCTION_ID_MIN;
      case MAX ->
          isBooleanExtremum(function)
              ? AggregateFunctionId.AGGREGATE_FUNCTION_ID_BOOL_OR
              : AggregateFunctionId.AGGREGATE_FUNCTION_ID_MAX;
      case AVG -> AggregateFunctionId.AGGREGATE_FUNCTION_ID_AVG;
      case ANY_VALUE -> AggregateFunctionId.AGGREGATE_FUNCTION_ID_ANY_VALUE;
      case BIT_AND -> throw unsupportedAggregate(function);
      // The holistic family (D57). Calcite maps PostgreSQL's STRING_AGG onto LISTAGG during
      // validation of a GROUP BY, but not over a window, where the kind survives; the two mean the
      // same thing, so both arrive as LISTAGG and AGGREGATE_FUNCTION_ID_STRING_AGG stays reserved.
      case PERCENTILE_CONT -> AggregateFunctionId.AGGREGATE_FUNCTION_ID_PERCENTILE_CONT;
      case PERCENTILE_DISC -> AggregateFunctionId.AGGREGATE_FUNCTION_ID_PERCENTILE_DISC;
      case LISTAGG, STRING_AGG -> AggregateFunctionId.AGGREGATE_FUNCTION_ID_LISTAGG;
      case ARRAY_AGG -> AggregateFunctionId.AGGREGATE_FUNCTION_ID_ARRAY_AGG;
      case MODE -> AggregateFunctionId.AGGREGATE_FUNCTION_ID_MODE;
      // MAX_BY and MIN_BY, and the standard table's ARG_MAX and ARG_MIN (F255).
      case ARG_MAX -> AggregateFunctionId.AGGREGATE_FUNCTION_ID_MAX_BY;
      case ARG_MIN -> AggregateFunctionId.AGGREGATE_FUNCTION_ID_MIN_BY;
      // GROUPING_ID is GROUPING under another name, as Calcite defines both (D338). GROUP_ID never
      // arrives: Calcite numbers a repeated set itself, as a literal in a union of aggregates.
      case GROUPING, GROUPING_ID -> AggregateFunctionId.AGGREGATE_FUNCTION_ID_GROUPING;
      default ->
          switch (function.getName().toUpperCase(Locale.ROOT)) {
            case "APPROX_COUNT_DISTINCT" ->
                AggregateFunctionId.AGGREGATE_FUNCTION_ID_APPROX_COUNT_DISTINCT;
            default -> throw unsupportedAggregate(function);
          };
    };
  }

  /** Whether this MIN or MAX was written as an aggregate of booleans: {@code BOOL_OR}, {@code EVERY}. */
  private static boolean isBooleanExtremum(SqlAggFunction function) {
    return switch (function.getName().toUpperCase(Locale.ROOT)) {
      case "BOOL_AND", "BOOL_OR", "EVERY", "SOME", "BOOLAND_AGG", "BOOLOR_AGG", "LOGICAL_AND", "LOGICAL_OR" ->
          true;
      default -> false;
    };
  }

  /**
   * The IR id for a function that only exists over a window — the ranking family and the navigation
   * family (D48). Returns null for an ordinary aggregate, which {@link #aggregate} then maps: a
   * window's {@code SUM} is the same function as a {@code GROUP BY}'s, and the IR says so by putting
   * both behind {@code WindowCall.function}.
   */
  public static WindowFunctionId windowFunction(SqlAggFunction function) {
    return switch (function.getKind()) {
      case ROW_NUMBER -> WindowFunctionId.WINDOW_FUNCTION_ID_ROW_NUMBER;
      case RANK -> WindowFunctionId.WINDOW_FUNCTION_ID_RANK;
      case DENSE_RANK -> WindowFunctionId.WINDOW_FUNCTION_ID_DENSE_RANK;
      case NTILE -> WindowFunctionId.WINDOW_FUNCTION_ID_NTILE;
      case PERCENT_RANK -> WindowFunctionId.WINDOW_FUNCTION_ID_PERCENT_RANK;
      case CUME_DIST -> WindowFunctionId.WINDOW_FUNCTION_ID_CUME_DIST;
      case LAG -> WindowFunctionId.WINDOW_FUNCTION_ID_LAG;
      case LEAD -> WindowFunctionId.WINDOW_FUNCTION_ID_LEAD;
      case FIRST_VALUE -> WindowFunctionId.WINDOW_FUNCTION_ID_FIRST_VALUE;
      case LAST_VALUE -> WindowFunctionId.WINDOW_FUNCTION_ID_LAST_VALUE;
      case NTH_VALUE -> WindowFunctionId.WINDOW_FUNCTION_ID_NTH_VALUE;
      default -> null;
    };
  }

  private static UnsupportedFeatureException unsupportedAggregate(SqlAggFunction function) {
    return new UnsupportedFeatureException(
        ErrorCode.UNSUPPORTED_FUNCTION,
        "aggregate " + function.getName(),
        "ChalkQL does not implement this aggregate.");
  }
}
