package chalk.planner.ir;

import chalk.ir.v1.Cast;
import chalk.ir.v1.CastFailure;
import chalk.ir.v1.DynamicParam;
import chalk.ir.v1.EnumArg;
import chalk.ir.v1.Expr;
import chalk.ir.v1.FieldRef;
import chalk.ir.v1.FunctionId;
import chalk.ir.v1.IfClause;
import chalk.ir.v1.IfThen;
import chalk.ir.v1.InList;
import chalk.ir.v1.ListValue;
import chalk.ir.v1.Literal;
import chalk.ir.v1.ScalarCall;
import chalk.ir.v1.Type;
import chalk.ir.v1.TypeKind;
import chalk.planner.ErrorCode;
import chalk.planner.UnsupportedFeatureException;
import chalk.planner.types.TypeMapper;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexCorrelVariable;
import org.apache.calcite.rex.RexDynamicParam;
import org.apache.calcite.rex.RexFieldAccess;
import org.apache.calcite.rex.RexInputRef;
import org.apache.calcite.rex.RexLiteral;
import org.apache.calcite.rex.RexLocalRef;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexOver;
import org.apache.calcite.rex.RexPatternFieldRef;
import org.apache.calcite.rex.RexRangeRef;
import org.apache.calcite.rex.RexSubQuery;
import org.apache.calcite.rex.RexTableInputRef;
import org.apache.calcite.rex.RexUtil;
import org.apache.calcite.rex.RexVisitorImpl;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.type.SqlTypeName;

/**
 * {@code RexNode} → IR {@code Expr} (docs/design/03-planner.md §5.2).
 *
 * <p>Extends {@link RexVisitorImpl} rather than implementing {@code RexVisitor}: 1.41 added
 * {@code visitNodeAndFieldIndex} to the interface and 1.42 added lambdas, so the impl class is what
 * insulates this from the next addition (V9).
 */
public final class RexToIr extends RexVisitorImpl<Expr> {
  private final TypeMapper types;
  private final RexBuilder rexBuilder;

  /**
   * How deep inside a pushed subtree the conversion is (D84, step 22). A native user function is
   * refused everywhere but here: inside {@code RemoteQuery.pushed_plan} it names work the source
   * does, which is exactly where it belongs.
   */
  private int pushedDepth;

  public RexToIr(TypeMapper types, RexBuilder rexBuilder) {
    super(true);
    this.types = types;
    this.rexBuilder = rexBuilder;
  }

  /** Marks the start and end of a pushed subtree; see {@link #pushedDepth}. */
  public void enterPushed() {
    pushedDepth++;
  }

  public void exitPushed() {
    pushedDepth--;
  }

  /** Converts one expression. */
  public Expr convert(RexNode node) {
    Expr expr = node.accept(this);
    if (expr == null) {
      throw new UnsupportedFeatureException(
          ErrorCode.INTERNAL,
          "expression " + node, "The visitor produced nothing, which is a planner bug.");
    }
    return expr;
  }

  @Override
  public Expr visitInputRef(RexInputRef ref) {
    return Expr.newBuilder()
        .setType(types.toIr(ref.getType()))
        .setFieldRef(FieldRef.newBuilder().setIndex(ref.getIndex()))
        .build();
  }

  @Override
  public Expr visitLiteral(RexLiteral literal) {
    if (literal.getType().getSqlTypeName() == SqlTypeName.SYMBOL) {
      // A SYMBOL literal is a unit flag — EXTRACT(HOUR FROM …), FLOOR(… TO HOUR). It is not a value
      // and only ever appears as a direct argument of the functions that take one (I-IR-10).
      Object value = literal.getValue();
      return Expr.newBuilder()
          .setEnumArg(EnumArg.newBuilder().setValue(String.valueOf(value)))
          .build();
    }
    Type type = types.toIr(literal.getType());
    return Expr.newBuilder().setType(type).setLiteral(LiteralConverter.convert(literal, type)).build();
  }

  @Override
  public Expr visitDynamicParam(RexDynamicParam param) {
    if (param instanceof ContextListParam list) {
      return Expr.newBuilder()
          .setType(types.toIr(param.getType()))
          .setContextList(chalk.ir.v1.ContextList.newBuilder().setName(list.name()))
          .build();
    }
    DynamicParam.Builder builder = DynamicParam.newBuilder();
    if (param instanceof chalk.planner.entitlement.BoundParam bound) {
      // A named bound value rather than one of the statement's own (D209): the executor reads it
      // from the request's context, so the plan carries the name and not an index into a list this
      // parameter is not in.
      builder.setBoundKey(bound.key());
    } else {
      builder.setIndex(param.getIndex());
    }
    return Expr.newBuilder().setType(types.toIr(param.getType())).setParam(builder).build();
  }

  @Override
  public Expr visitCall(RexCall call) {
    Type type = types.toIr(call.getType());
    if (chalk.planner.plan.RowComparisons.is(call)) {
      return rowComparison(call, type);
    }

    // The last characters of a text, which the IR says as a SUBSTRING from there (D414).
    if (chalk.planner.plan.TextCut.isLast(call)) {
      return convert(chalk.planner.plan.TextCut.expandLast(rexBuilder, call));
    }

    // Oracle's ADD_MONTHS, which the IR says as the sums it stands for (F509).
    if (chalk.planner.plan.OracleMonths.is(call)) {
      return convert(chalk.planner.plan.OracleMonths.expand(rexBuilder, call));
    }

    switch (call.getKind()) {
      case CAST, SAFE_CAST -> {
        Expr count = intervalCount(call, type);
        if (count != null) {
          return count;
        }
        // Calcite follows a constant's FORMAT when it works the cast out. Nothing here would.
        if (call.getOperands().size() > 1 && !RexLiteral.isNullLiteral(call.getOperands().get(1))) {
          throw new UnsupportedFeatureException(
              ErrorCode.UNSUPPORTED_CAST,
              "CAST with a FORMAT, over anything but a constant",
              "The cast would be made without it. A date or a time casts to and from text as "
                  + "2024-03-31 and 2024-03-31 10:20:30; EXTRACT and SUBSTRING give its parts.");
        }
        return Expr.newBuilder()
            .setType(type)
            .setCast(
                Cast.newBuilder()
                    .setInput(convert(call.getOperands().get(0)))
                    .setOnFailure(
                        call.getKind() == SqlKind.SAFE_CAST
                            ? CastFailure.CAST_FAILURE_NULL
                            : CastFailure.CAST_FAILURE_ERROR))
            .build();
      }
      case CASE -> {
        return caseExpr(call, type);
      }
      case SEARCH -> {
        // Never emit SEARCH: expand the Sarg into comparisons the way RexUtil does, then let the
        // OR-folding below turn a set of points back into a single InList. A constant is written in the
        // operand's type, so one with more places is fitted to it first (F511).
        RexNode fitted = chalk.planner.plan.ColumnTypeComparisons.fitted(rexBuilder, call);
        return fitted == call
            ? convert(RexUtil.expandSearch(rexBuilder, null, call))
            : convert(fitted);
      }
      case IN -> {
        return inList(call, type);
      }
      case OR -> {
        Expr folded = foldOrIntoInList(call, type);
        return folded != null ? folded : withLists(call, type, SqlKind.EQUALS);
      }
      case AND -> {
        return withLists(call, type, SqlKind.NOT_EQUALS);
      }
      case ARRAY_VALUE_CONSTRUCTOR -> {
        return arrayLiteral(call, type);
      }
      case ITEM -> {
        // `arr[i]` on a LIST. Calcite spells a MAP lookup and a ROW field access the same way; the
        // type mapper has already refused those, because neither operand type reaches the IR.
        return scalarCall(call, type);
      }
      // D291: a COMPOSITE is produced by a client-bodied function and by nothing else, so there is no
      // constructor to lower one from; a MAP is not a type the IR has at all.
      case ROW ->
          throw new UnsupportedFeatureException(
              ErrorCode.UNSUPPORTED_SQL,
              "the ROW constructor",
              "A composite comes from a function: a client-bodied user function returns one, and SQL "
                  + "takes it apart with .field or carries it whole. Select the values as columns "
                  + "of their own.");
      case MAP_VALUE_CONSTRUCTOR ->
          throw new UnsupportedFeatureException(
              ErrorCode.UNSUPPORTED_SQL,
              "constructor " + call.getKind(),
              "The IR's non-scalar types are LIST and COMPOSITE.");
      default -> {
        if (chalk.planner.plan.ChalkKeySet.is(call)) {
          return keySet(call, type);
        }
        if (chalk.planner.plan.ChalkContextMembership.is(call)) {
          return contextMembership(call, type);
        }
        return scalarCall(call, type);
      }
    }
  }

  /**
   * A membership over a context list the executor holds (F161): the list's name, and each key in
   * the list's column order, already at the type it is compared in.
   */
  private Expr contextMembership(RexCall call, Type type) {
    chalk.ir.v1.ContextMembership.Builder membership =
        chalk.ir.v1.ContextMembership.newBuilder()
            .setList(chalk.planner.plan.ChalkContextMembership.list(call));
    for (RexNode column : chalk.planner.plan.ChalkContextMembership.columns(call)) {
      membership.addColumns(convert(column));
    }
    return Expr.newBuilder().setType(type).setContextMembership(membership).build();
  }

  /**
   * A lookup join's key set (M5, D105): {@code column IN (<the keys this call carries>)}. The IR
   * spells it as an {@code InList} whose single option is a {@code KeySetParam}, so every consumer
   * that already understands an {@code IN} list — the validator, the printer, an IR-language source
   * — understands this too, and only the executor has to know that the option stands for a set.
   *
   * <p>A key set over several columns (F50) is a {@code KeySetMatch} instead: the value being
   * matched is a tuple and the IR has no tuple, so the node holds the columns — each with its own
   * type, which is also how the executor knows what to bind into each position of a key row.
   */
  private Expr keySet(RexCall call, Type type) {
    if (call.getOperands().size() > 1) {
      chalk.ir.v1.KeySetMatch.Builder match =
          chalk.ir.v1.KeySetMatch.newBuilder()
              .setKeySet(chalk.ir.v1.KeySetParam.newBuilder().setSlot(0));
      for (RexNode column : call.getOperands()) {
        match.addColumns(convert(column));
      }
      return Expr.newBuilder().setType(type).setKeySetMatch(match).build();
    }

    RexNode column = call.getOperands().get(0);
    Expr key = convert(column);
    return Expr.newBuilder()
        .setType(type)
        .setInList(
            chalk.ir.v1.InList.newBuilder()
                .setValue(key)
                .addOptions(
                    Expr.newBuilder()
                        .setType(key.getType())
                        .setKeySet(chalk.ir.v1.KeySetParam.newBuilder().setSlot(0))))
        .build();
  }

  /**
   * {@code ARRAY[…]} of constants becomes a {@code ListValue} literal (D58). A constructor over
   * anything else is refused: the IR has no node that builds a list per row, and quietly producing
   * one would be a wrong answer rather than a missing feature.
   */
  private Expr arrayLiteral(RexCall call, Type type) {
    if (type.getKind() != TypeKind.TYPE_KIND_LIST) {
      throw new UnsupportedFeatureException(
          ErrorCode.UNSUPPORTED_SQL,
          "ARRAY constructor of " + call.getType(),
          "A list is one level deep and holds scalars.");
    }

    ListValue.Builder elements = ListValue.newBuilder();
    for (RexNode operand : call.getOperands()) {
      if (!(operand instanceof RexLiteral literal)) {
        throw new UnsupportedFeatureException(
            ErrorCode.UNSUPPORTED_SQL,
            "ARRAY constructor over " + operand,
            "An ARRAY constructor builds a list only from constants.");
      }

      elements.addElements(LiteralConverter.convert(literal, type.getElement()));
    }

    return Expr.newBuilder()
        .setType(type)
        .setLiteral(Literal.newBuilder().setListValue(elements))
        .build();
  }

  /**
   * {@code CAST((a - b) <unit> AS integer)}, the count of whole units from {@code b} to {@code a},
   * as the IR's {@code TIMESTAMP_DIFF(unit, b, a)} (D337, F175). The IR's interval types keep no
   * unit, so the cast alone could not say which unit it counts; the subtraction's interval
   * qualifier says, and its end unit is the one counted, truncated toward zero. Null for any other
   * cast.
   */
  private @org.checkerframework.checker.nullness.qual.Nullable Expr intervalCount(
      RexCall cast, Type type) {
    RexNode operand = cast.getOperands().get(0);
    org.apache.calcite.sql.SqlIntervalQualifier qualifier = operand.getType().getIntervalQualifier();
    if (qualifier == null
        || !SqlTypeName.INT_TYPES.contains(cast.getType().getSqlTypeName())
        || !(operand instanceof RexCall difference)
        || difference.getKind() != SqlKind.MINUS
        || difference.getOperands().size() != 2
        || !SqlTypeName.DATETIME_TYPES.contains(
            difference.getOperands().get(0).getType().getSqlTypeName())) {
      return null;
    }

    Expr unit =
        Expr.newBuilder()
            .setEnumArg(EnumArg.newBuilder().setValue(qualifier.timeUnitRange.endUnit == null
                ? qualifier.timeUnitRange.startUnit.name()
                : qualifier.timeUnitRange.endUnit.name()))
            .build();
    return Expr.newBuilder()
        .setType(type)
        .setCall(
            ScalarCall.newBuilder()
                .setFunction(FunctionId.FUNCTION_ID_TIMESTAMP_DIFF)
                .addArgs(unit)
                .addArgs(convert(difference.getOperands().get(1)))
                .addArgs(convert(difference.getOperands().get(0))))
        .build();
  }

  /**
   * Two rows compared (F363, D390): one call over the left row's values then the right row's, each
   * pair harmonised as a comparison's two operands are, so the executors compare each as they
   * would on its own. The IR has no row type; a row is only ever compared, so it needs none.
   */
  private Expr rowComparison(RexCall call, Type type) {
    List<RexNode> left = chalk.planner.plan.RowComparisons.left(call);
    List<RexNode> right = chalk.planner.plan.RowComparisons.right(call);
    List<Expr> lefts = new ArrayList<>(left.size());
    List<Expr> rights = new ArrayList<>(right.size());
    for (int i = 0; i < left.size(); i++) {
      List<Expr> pair =
          OperandCoercion.harmonise(
              FunctionId.FUNCTION_ID_LT, List.of(convert(left.get(i)), convert(right.get(i))));
      lefts.add(pair.get(0));
      rights.add(pair.get(1));
    }
    FunctionId function =
        switch (call.getKind()) {
          case LESS_THAN -> FunctionId.FUNCTION_ID_ROW_LT;
          case LESS_THAN_OR_EQUAL -> FunctionId.FUNCTION_ID_ROW_LE;
          case GREATER_THAN -> FunctionId.FUNCTION_ID_ROW_GT;
          default -> FunctionId.FUNCTION_ID_ROW_GE;
        };
    return Expr.newBuilder()
        .setType(type)
        .setCall(ScalarCall.newBuilder().setFunction(function).addAllArgs(lefts).addAllArgs(rights))
        .build();
  }

  /** Functions over text alone. Calcite takes a binary value for some of them. */
  private static final java.util.Set<FunctionId> TEXT_ONLY =
      java.util.EnumSet.of(
          FunctionId.FUNCTION_ID_UPPER,
          FunctionId.FUNCTION_ID_LOWER,
          FunctionId.FUNCTION_ID_CHAR_LENGTH,
          FunctionId.FUNCTION_ID_TRIM,
          FunctionId.FUNCTION_ID_LTRIM,
          FunctionId.FUNCTION_ID_RTRIM,
          FunctionId.FUNCTION_ID_REPLACE,
          FunctionId.FUNCTION_ID_LIKE,
          FunctionId.FUNCTION_ID_ILIKE);

  private Expr scalarCall(RexCall call, Type type) {
    chalk.planner.catalog.UserFunction declared =
        chalk.planner.plan.UserOperators.declarationOf(call.getOperator());
    if (declared != null) {
      return userCall(call, type, declared);
    }

    boolean temporalUnit =
        call.getOperands().stream()
            .anyMatch(operand -> operand.getType().getSqlTypeName() == SqlTypeName.SYMBOL);
    FunctionId function = FunctionMapping.scalar(call.getOperator(), temporalUnit);

    if (TEXT_ONLY.contains(function)
        && call.getOperands().stream()
            .anyMatch(o -> org.apache.calcite.sql.type.SqlTypeUtil.isBinary(o.getType()))) {
      throw new UnsupportedFeatureException(
          ErrorCode.UNSUPPORTED_FUNCTION,
          call.getOperator().getName() + " over a binary value",
          "It reads characters, and databases disagree on whether bytes are any. SUBSTRING, LEFT,"
              + " RIGHT, POSITION, OVERLAY, LENGTH and || count and join bytes.");
    }

    // D312: the statement's own LIKEs were checked at validation, with positions; this catches a
    // pattern that became a literal only once constants were folded, wherever the call will run.
    if (function == FunctionId.FUNCTION_ID_LIKE || function == FunctionId.FUNCTION_ID_ILIKE) {
      chalk.planner.plan.LikePatterns.checkCall(call);
    }

    List<Expr> args = new ArrayList<>(call.getOperands().size());
    for (RexNode operand : call.getOperands()) {
      args.add(convert(operand));
    }
    args = OperandCoercion.harmonise(function, args);
    args = OperandCoercion.temporalAtResultPrecision(function, type, args);

    ScalarCall.Builder builder = ScalarCall.newBuilder().setFunction(function);
    builder.addAllArgs(args);
    // V52: harmonising the operands can leave the call's declared type narrower than they are, and
    // the executor takes its kernel's width from the call's type. Compute at the operands' width and
    // cast back to what the row type declares, which is exact.
    Expr computed =
        Expr.newBuilder()
            .setType(OperandCoercion.resultOf(function, type, args))
            .setCall(builder)
            .build();
    return OperandCoercion.narrowed(computed, type);
  }

  /**
   * A call to a function the catalog declared (D78). Only a client body can reach here: a SQL body
   * was inlined before validation and a native one is pushed into its own source, so a native call
   * that arrives is a plan that would have to evaluate it locally — refused with the message §2
   * names, because the source is the only thing that knows what the function means.
   */
  private Expr userCall(RexCall call, Type type, chalk.planner.catalog.UserFunction declared) {
    if (declared.isNative() && pushedDepth == 0) {
      throw new UnsupportedFeatureException(
          ErrorCode.UNSUPPORTED_SQL,
          "native function "
              + declared.schemaName()
              + "."
              + declared.name()
              + " cannot be evaluated outside source "
              + declared.schemaName(),
          "A native function is implemented by its own source, so a plan that would evaluate it "
              + "anywhere else has nothing to call. This happens when an argument comes from another "
              + "source, or when the request turned pushdown off.");
    }
    if (declared.isSqlBodied()) {
      throw new UnsupportedFeatureException(
          ErrorCode.INTERNAL,
          "SQL-bodied function " + declared.qualifiedName() + " survived inlining",
          "A SQL body is substituted into the statement before validation; reaching the IR means "
              + "the inliner missed it, which is a planner bug.");
    }

    ScalarCall.Builder builder = ScalarCall.newBuilder().setUserFunction(declared.qualifiedName());
    for (RexNode operand : call.getOperands()) {
      builder.addArgs(convert(operand));
    }
    return Expr.newBuilder().setType(type).setCall(builder).build();
  }

  private Expr caseExpr(RexCall call, Type type) {
    List<RexNode> operands = call.getOperands();
    IfThen.Builder ifThen = IfThen.newBuilder();
    int i = 0;
    List<Expr> results = new ArrayList<>();
    List<RexNode> conditions = new ArrayList<>();
    for (; i + 1 < operands.size(); i += 2) {
      conditions.add(operands.get(i));
      results.add(branch(operands.get(i + 1), type));
    }
    // Calcite's CASE always carries an ELSE as the odd trailing operand.
    Expr elseBranch =
        i < operands.size()
            ? branch(operands.get(i), type)
            : nullLiteral(type);
    results.add(elseBranch);

    List<Expr> harmonised = OperandCoercion.harmoniseTo(type, results);
    for (int c = 0; c < conditions.size(); c++) {
      ifThen.addClauses(
          IfClause.newBuilder()
              .setCondition(convert(conditions.get(c)))
              .setResult(harmonised.get(c)));
    }
    ifThen.setElseBranch(harmonised.get(harmonised.size() - 1));
    return Expr.newBuilder().setType(type).setIfThen(ifThen).build();
  }

  /** One result of a CASE. An UNPIVOT ends its own in a NULL of no type, which is a NULL of the CASE's. */
  private Expr branch(RexNode result, Type type) {
    return result.getType().getSqlTypeName() == SqlTypeName.NULL ? nullLiteral(type) : convert(result);
  }

  private Expr inList(RexCall call, Type type) {
    List<RexNode> operands = call.getOperands();
    Expr value = convert(operands.get(0));
    List<Expr> options = new ArrayList<>(operands.size() - 1);
    for (int i = 1; i < operands.size(); i++) {
      Expr option = convert(operands.get(i));
      if (option.getKindCase() != Expr.KindCase.LITERAL
          && option.getKindCase() != Expr.KindCase.PARAM) {
        throw new UnsupportedFeatureException(
            ErrorCode.UNSUPPORTED_SQL,
            "IN with a computed option",
            "The IR carries only constant IN lists; the planner rewrites the rest to OR.");
      }
      options.add(option);
    }
    List<Expr> harmonised = OperandCoercion.harmoniseTo(value.getType(), options);
    return Expr.newBuilder()
        .setType(type)
        .setInList(InList.newBuilder().setValue(value).addAllOptions(harmonised))
        .build();
  }

  /**
   * {@code OR(x = c1, x = c2, …)} with one shared left operand and constant right operands becomes a
   * single {@code InList}, which the executor evaluates as one hash probe per row rather than n
   * comparisons (D29). Returns null when the shape does not match.
   */
  private Expr foldOrIntoInList(RexCall call, Type type) {
    if (call.getOperands().size() < 2) {
      return null;
    }
    RexNode shared = null;
    List<Expr> options = new ArrayList<>(call.getOperands().size());
    for (RexNode operand : call.getOperands()) {
      if (!(operand instanceof RexCall eq) || eq.getKind() != SqlKind.EQUALS) {
        return null;
      }
      RexNode left = eq.getOperands().get(0);
      RexNode right = eq.getOperands().get(1);
      if (!(right instanceof RexLiteral) && !(right instanceof RexDynamicParam)) {
        return null;
      }
      // Compare by digest, not identity: Calcite rebuilds equivalent RexNodes freely.
      if (shared == null) {
        shared = left;
      } else if (!shared.equals(left)) {
        return null;
      }
      if (chalk.planner.types.DecimalsApart.apart(left.getType(), right.getType())
          && !chalk.planner.types.DecimalsApart.holds(left.getType(), right.getType())) {
        // F511: a list is compared in its value's type, which would round this one.
        return null;
      }
      options.add(convert(right));
    }
    Expr value = convert(shared);
    List<Expr> harmonised = OperandCoercion.harmoniseTo(value.getType(), options);
    return Expr.newBuilder()
        .setType(type)
        .setInList(InList.newBuilder().setValue(value).addAllOptions(harmonised))
        .build();
  }

  /**
   * An {@code AND} with each {@code x <> a AND x <> b} in it as {@code NOT (x IN (a, b))}, and an {@code
   * OR} with each {@code x = a OR x = b} as {@code x IN (a, b)}: the executor looks a value up in a list
   * once, however long the list, and compares it with each of several conditions in turn. The two mean the
   * same, NULLs and NaN included.
   *
   * <p>Only what ChalkQL evaluates itself: a source that reads the plan is sent the conditions it said it
   * takes. A value that may differ from one call to the next is compared as written.
   */
  private Expr withLists(RexCall call, Type type, SqlKind comparison) {
    if (pushedDepth > 0) {
      return scalarCall(call, type);
    }

    Map<RexNode, Listed> lists = new HashMap<>();
    List<Object> conditions = new ArrayList<>(call.getOperands().size());
    for (RexNode operand : call.getOperands()) {
      Expr constant = constantCompared(operand, comparison);
      if (constant == null) {
        conditions.add(operand);
        continue;
      }
      Listed list = lists.get(((RexCall) operand).getOperands().get(0));
      if (list == null) {
        list = new Listed((RexCall) operand);
        lists.put(list.first.getOperands().get(0), list);
        conditions.add(list);
      }
      list.nullable |= operand.getType().isNullable();
      list.options.add(constant);
    }
    if (conditions.size() == call.getOperands().size()) {
      return scalarCall(call, type);
    }

    List<Expr> args = new ArrayList<>(conditions.size());
    for (Object condition : conditions) {
      args.add(
          condition instanceof Listed list
              ? listed(list, type, comparison == SqlKind.NOT_EQUALS)
              : convert((RexNode) condition));
    }
    return args.size() == 1
        ? args.get(0)
        : Expr.newBuilder()
            .setType(type)
            .setCall(
                ScalarCall.newBuilder()
                    .setFunction(FunctionMapping.scalar(call.getOperator(), false))
                    .addAllArgs(args))
            .build();
  }

  /** One value and the constants a condition compares it with, in the order written. */
  private static final class Listed {
    private final RexCall first;
    private final List<Expr> options = new ArrayList<>();
    private boolean nullable;

    Listed(RexCall first) {
      this.first = first;
    }
  }

  private Expr listed(Listed list, Type type, boolean negated) {
    if (list.options.size() == 1) {
      return convert(list.first);
    }
    Type answer = type.toBuilder().setNullable(list.nullable).build();
    Expr in =
        Expr.newBuilder()
            .setType(answer)
            .setInList(
                InList.newBuilder()
                    .setValue(convert(list.first.getOperands().get(0)))
                    .addAllOptions(list.options))
            .build();
    return negated
        ? Expr.newBuilder()
            .setType(answer)
            .setCall(ScalarCall.newBuilder().setFunction(FunctionId.FUNCTION_ID_NOT).addArgs(in))
            .build()
        : in;
  }

  /**
   * The constant {@code condition} compares a value with, where a list of the value's own type can hold
   * it, or null.
   */
  private Expr constantCompared(RexNode condition, SqlKind comparison) {
    if (condition.getKind() != comparison) {
      return null;
    }
    RexNode value = ((RexCall) condition).getOperands().get(0);
    RexNode constant = ((RexCall) condition).getOperands().get(1);
    if (!(constant instanceof RexLiteral || constant instanceof RexDynamicParam)
        || value instanceof RexLiteral
        || value instanceof RexDynamicParam
        || !RexUtil.isDeterministic(value)) {
      return null;
    }
    Expr option = convert(constant);
    return OperandCoercion.compatible(types.toIr(value.getType()), option.getType()) ? option : null;
  }

  private static Expr nullLiteral(Type type) {
    return Expr.newBuilder()
        .setType(type.toBuilder().setNullable(true))
        .setLiteral(chalk.ir.v1.Literal.newBuilder().setIsNull(true))
        .build();
  }

  // ---- everything below should not survive the Hep pre-pass in M1 ----

  @Override
  public Expr visitLocalRef(RexLocalRef ref) {
    throw unsupported("RexLocalRef", "Chalk never builds RexPrograms.");
  }

  @Override
  public Expr visitOver(RexOver over) {
    throw unsupported(
        "window function " + over.getAggOperator().getName(),
        "A window function is planned as a window operator, and this one reached an expression.");
  }

  @Override
  public Expr visitCorrelVariable(RexCorrelVariable variable) {
    throw unsupported(
        "correlation variable",
        "A correlated sub-query is planned as a join, and this one was not.");
  }

  @Override
  public Expr visitRangeRef(RexRangeRef ref) {
    throw unsupported("RexRangeRef", "The IR addresses fields individually.");
  }

  /**
   * A field of a COMPOSITE (D291): a {@code FieldAccess} by position over the composite's expression — a
   * user call, a column that carries one, or another field access's input. Typed by the IR's rule,
   * which is the field's own type made nullable when the composite is: Calcite's builder types it so,
   * and where a rewrite typed one narrower, the IR's rule wins (I-IR-22).
   *
   * <p>A correlation variable's field — {@code $cor0.symbol} — is a correlated reference that survived
   * decorrelation, which is refused as it always was: Chalk plans a correlated sub-query only as a
   * join (D67).
   */
  /**
   * The user call a field access reads, with every cast on its arguments that changes nothing but
   * nullability taken off (D293, ADR 0077).
   *
   * <p>The validator's type coercion wraps a user function's arguments in casts to the declared
   * parameter types, and the entitlement pass can widen one to nullable when it puts a sanitiser in
   * a column's place. Calcite removes such a cast from a call that stands alone and does not reach
   * inside a field access. Left there, {@code f(x).a} and {@code f(x)} lower to two different
   * expressions, and the executor, which shares a call only between equal expressions, would run
   * the function twice per row. A windowed call is a {@code RexOver} and is left as it is: its
   * composite is a measure column.
   */
  private RexNode sameCallEitherSpelling(RexNode reference) {
    if (!(reference instanceof RexCall call)
        || reference instanceof org.apache.calcite.rex.RexOver
        || chalk.planner.plan.UserOperators.declarationOf(call.getOperator()) == null) {
      return reference;
    }
    List<RexNode> operands = new ArrayList<>(call.getOperands().size());
    boolean changed = false;
    for (RexNode operand : call.getOperands()) {
      RexNode bare = operand;
      while (bare instanceof RexCall cast
          && cast.getKind() == SqlKind.CAST
          && cast.getOperands().size() == 1
          && onlyNullabilityDiffers(cast.getOperands().get(0).getType(), cast.getType())) {
        bare = cast.getOperands().get(0);
      }
      changed |= bare != operand;
      operands.add(bare);
    }
    return changed ? call.clone(call.getType(), operands) : call;
  }

  /** Whether {@code from} is {@code to}, or {@code to} made nullable: a cast that moves no value. */
  private boolean onlyNullabilityDiffers(
      org.apache.calcite.rel.type.RelDataType from, org.apache.calcite.rel.type.RelDataType to) {
    if (from.isNullable() && !to.isNullable()) {
      return false;
    }
    org.apache.calcite.rel.type.RelDataTypeFactory factory = rexBuilder.getTypeFactory();
    return factory
        .createTypeWithNullability(from, true)
        .equals(factory.createTypeWithNullability(to, true));
  }

  @Override
  public Expr visitFieldAccess(RexFieldAccess access) {
    RexNode reference = access.getReferenceExpr();
    if (reference instanceof RexCorrelVariable) {
      throw unsupported(
          "field access of a correlation variable",
          "A correlated reference survived decorrelation; Chalk plans a correlated sub-query only "
              + "as a join.");
    }

    Expr input = convert(sameCallEitherSpelling(reference));
    Type composite = input.getType();
    if (composite.getKind() != TypeKind.TYPE_KIND_COMPOSITE) {
      throw unsupported(
          "field access over " + reference.getType(),
          "A field is read from a COMPOSITE: a client-bodied user function's result or an"
              + " in-process table's column.");
    }

    int index = access.getField().getIndex();
    if (index < 0 || index >= composite.getFieldsCount()) {
      throw unsupported(
          "field " + access.getField().getName() + " of " + reference.getType(),
          "The field is not one of the composite's own, which is a planner bug.");
    }

    Type field = composite.getFields(index).getType();
    Type type = composite.getNullable() ? field.toBuilder().setNullable(true).build() : field;
    return Expr.newBuilder()
        .setType(type)
        .setFieldAccess(
            chalk.ir.v1.FieldAccess.newBuilder().setInput(input).setIndex(index))
        .build();
  }

  @Override
  public Expr visitSubQuery(RexSubQuery subQuery) {
    throw unsupported("subquery", "A sub-query is planned as a join, and this one was not.");
  }

  @Override
  public Expr visitTableInputRef(RexTableInputRef ref) {
    throw unsupported("RexTableInputRef", "It only appears in materialised-view matching.");
  }

  @Override
  public Expr visitPatternFieldRef(RexPatternFieldRef ref) {
    throw unsupported("MATCH_RECOGNIZE pattern reference", "MATCH_RECOGNIZE is not supported.");
  }

  private static UnsupportedFeatureException unsupported(String feature, String detail) {
    return new UnsupportedFeatureException(ErrorCode.UNSUPPORTED_SQL, feature, detail);
  }

  /** The IR type kind of an expression, for the coercion pass. */
  static TypeKind kindOf(Expr expr) {
    return expr.hasType() ? expr.getType().getKind() : TypeKind.TYPE_KIND_UNSPECIFIED;
  }
}
