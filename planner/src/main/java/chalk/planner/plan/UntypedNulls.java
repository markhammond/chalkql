package chalk.planner.plan;

import com.google.common.collect.ImmutableList;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.core.Aggregate;
import org.apache.calcite.rel.core.AggregateCall;
import org.apache.calcite.rel.core.Filter;
import org.apache.calcite.rel.core.Project;
import org.apache.calcite.rel.core.SetOp;
import org.apache.calcite.rel.core.Values;
import org.apache.calcite.rel.logical.LogicalProject;
import org.apache.calcite.rel.logical.LogicalValues;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.rel.type.RelDataTypeField;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexCorrelVariable;
import org.apache.calcite.rex.RexDynamicParam;
import org.apache.calcite.rex.RexFieldAccess;
import org.apache.calcite.rex.RexInputRef;
import org.apache.calcite.rex.RexLiteral;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexOver;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.rex.RexSubQuery;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.type.SqlTypeName;

/**
 * A NULL that nothing in the statement gives a type, as {@code SELECT id, NULL AS x}, is an INTEGER.
 *
 * <p>SQL gives a NULL the type of what it stands beside, and the validator does so where there is
 * something: the other side of a comparison, another branch of a {@code CASE}, the same column of a
 * {@code UNION}. Where there is nothing, Calcite's type is NULL, which no plan and no result column
 * can have. SQL Server and DuckDB make such a column an integer, and so does this.
 *
 * <p>It runs on the converted statement and not in the validator, since a column of a subquery may
 * be given its type by its use: {@code x || 'a'} is right where {@code x} is an untyped NULL, and has
 * no meaning where it is an integer. So a use inside another expression reads the NULL itself, and
 * only a column that is still untyped when it leaves its query becomes an integer.
 */
final class UntypedNulls {
  private final RexBuilder rex;
  private final RelDataTypeFactory types;
  private final RelDataType integer;
  private final Uses uses = new Uses();

  private UntypedNulls(RexBuilder rex) {
    this.rex = rex;
    this.types = rex.getTypeFactory();
    this.integer = types.createTypeWithNullability(types.createSqlType(SqlTypeName.INTEGER), true);
  }

  /** {@code rel} with every column typed, or {@code rel} itself where every column is. */
  static RelNode type(RelNode rel) {
    return anyIn(rel) ? new UntypedNulls(rel.getCluster().getRexBuilder()).visit(rel) : rel;
  }

  // ---- whether there is one ----

  private static boolean anyIn(RelNode rel) {
    if (untyped(rel.getRowType())) {
      return true;
    }
    for (RelNode input : rel.getInputs()) {
      if (anyIn(input)) {
        return true;
      }
    }
    boolean[] found = new boolean[1];
    rel.accept(
        new RexShuttle() {
          @Override
          public RexNode visitSubQuery(RexSubQuery subQuery) {
            found[0] = found[0] || anyIn(subQuery.rel);
            return found[0] ? subQuery : super.visitSubQuery(subQuery);
          }
        });
    return found[0];
  }

  /** Whether {@code type} is NULL, or a row or a list with one in it. */
  private static boolean untyped(RelDataType type) {
    if (type.isStruct()) {
      return type.getFieldList().stream().anyMatch(field -> untyped(field.getType()));
    }
    RelDataType element = type.getComponentType();
    return isNull(type) || (element != null && untyped(element));
  }

  private static boolean isNull(RelDataType type) {
    return type.getSqlTypeName() == SqlTypeName.NULL;
  }

  private RelDataType typed(RelDataType type) {
    if (!untyped(type)) {
      return type;
    }
    if (isNull(type)) {
      return integer;
    }
    RelDataType typed;
    if (type.isStruct()) {
      RelDataTypeFactory.Builder builder = types.builder();
      for (RelDataTypeField field : type.getFieldList()) {
        builder.add(field.getName(), typed(field.getType()));
      }
      typed = builder.kind(type.getStructKind()).build();
    } else {
      RelDataType element = typed(java.util.Objects.requireNonNull(type.getComponentType()));
      typed =
          type.getSqlTypeName() == SqlTypeName.MULTISET
              ? types.createMultisetType(element, -1)
              : types.createArrayType(element, -1);
    }
    return types.createTypeWithNullability(typed, type.isNullable());
  }

  // ---- relations ----

  private RelNode visit(RelNode rel) {
    List<RelNode> inputs = new ArrayList<>(rel.getInputs().size());
    boolean changed = false;
    for (RelNode input : rel.getInputs()) {
      RelNode next = visit(input);
      if (rel instanceof SetOp) {
        next = as(next, input.getRowType(), typesOf(rel.getRowType()));
      }
      changed |= next != input;
      inputs.add(next);
    }
    if (rel instanceof Project project) {
      List<RexNode> projects = project.getProjects().stream().map(this::column).toList();
      return !changed && projects.equals(project.getProjects())
          ? project
          : LogicalProject.create(
              inputs.get(0),
              project.getHints(),
              projects,
              project.getRowType().getFieldNames(),
              project.getVariablesSet());
    }
    if (rel instanceof Filter filter) {
      RexNode condition = condition(filter.getCondition());
      return !changed && condition == filter.getCondition()
          ? filter
          : filter.copy(filter.getTraitSet(), inputs.get(0), condition);
    }
    if (rel instanceof Aggregate aggregate) {
      return changed ? aggregate(aggregate, inputs.get(0)) : aggregate;
    }
    if (rel instanceof Values values) {
      return values(values);
    }
    // A join's condition, an ASOF join's other one, and a table function's arguments. A use of an
    // untyped column is written as the NULL it is, so none refers to a column that has changed.
    RelNode used = rel.accept(uses);
    return changed ? used.copy(used.getTraitSet(), inputs) : used;
  }

  private RelNode aggregate(Aggregate aggregate, RelNode input) {
    List<AggregateCall> calls = new ArrayList<>(aggregate.getAggCallList().size());
    for (AggregateCall call : aggregate.getAggCallList()) {
      calls.add(
          AggregateCall.create(
              call.getParserPosition(),
              call.getAggregation(),
              call.isDistinct(),
              call.isApproximate(),
              call.ignoreNulls(),
              call.rexList,
              call.getArgList(),
              call.filterArg,
              call.distinctKeys,
              call.getCollation(),
              typed(call.getType()),
              call.getName()));
    }
    return aggregate.copy(
        aggregate.getTraitSet(), input, aggregate.getGroupSet(), aggregate.getGroupSets(), calls);
  }

  private RelNode values(Values values) {
    if (!untyped(values.getRowType())) {
      return values;
    }
    ImmutableList.Builder<ImmutableList<RexLiteral>> rows = ImmutableList.builder();
    for (ImmutableList<RexLiteral> tuple : values.getTuples()) {
      rows.add(
          tuple.stream()
              .map(value -> isNull(value.getType()) ? rex.makeNullLiteral(integer) : value)
              .collect(ImmutableList.toImmutableList()));
    }
    return LogicalValues.create(values.getCluster(), typed(values.getRowType()), rows.build());
  }

  /**
   * {@code rel}, typed, with each column that was a NULL of no type given the type wanted of it: a
   * {@code UNION}'s, or that of what an {@code IN} compares.
   */
  private RelNode as(RelNode rel, RelDataType before, List<RelDataType> wanted) {
    List<RelDataTypeField> fields = before.getFieldList();
    List<RexNode> projects = new ArrayList<>(fields.size());
    boolean changed = false;
    for (int i = 0; i < fields.size(); i++) {
      boolean given = isNull(fields.get(i).getType()) && !untyped(wanted.get(i));
      changed |= given;
      projects.add(
          given
              ? rex.makeNullLiteral(types.createTypeWithNullability(wanted.get(i), true))
              : rex.makeInputRef(rel, i));
    }
    return changed
        ? LogicalProject.create(
            rel, ImmutableList.of(), projects, before.getFieldNames(), java.util.Set.of())
        : rel;
  }

  private static List<RelDataType> typesOf(RelDataType row) {
    return row.getFieldList().stream().map(RelDataTypeField::getType).toList();
  }

  // ---- expressions ----

  /** An expression whose value leaves the query: one of no type can only be NULL. */
  private RexNode column(RexNode expression) {
    RelDataType type = expression.getType();
    if (!untyped(type)) {
      return expression.accept(uses);
    }
    if (expression instanceof RexInputRef reference) {
      return rex.makeInputRef(typed(type), reference.getIndex());
    }
    if (expression instanceof RexSubQuery) {
      return expression.accept(uses);
    }
    if (isNull(type)) {
      if (mayNotBeNull(expression)) {
        throw new chalk.planner.UnsupportedFeatureException(
            chalk.planner.ErrorCode.UNSUPPORTED_TYPE,
            "an expression over a subquery or a parameter, of the type of a bare NULL",
            "Give the NULL a type, as CAST(NULL AS INTEGER).");
      }
      return rex.makeNullLiteral(integer);
    }
    if (expression instanceof RexCall call && !(call instanceof RexOver)) {
      return rex.makeCall(
          typed(type), call.getOperator(), call.getOperands().stream().map(this::column).toList());
    }
    return expression.accept(uses);
  }

  private RexNode condition(RexNode condition) {
    return isNull(condition.getType()) && !mayNotBeNull(condition)
        ? rex.makeNullLiteral(
            types.createTypeWithNullability(types.createSqlType(SqlTypeName.BOOLEAN), true))
        : condition.accept(uses);
  }

  /**
   * Whether a NULL in the expression's place could be wrong: over a subquery it would hide the error
   * that two rows are, and over a parameter the value bound.
   */
  private static boolean mayNotBeNull(RexNode expression) {
    boolean[] found = new boolean[1];
    expression.accept(
        new RexShuttle() {
          @Override
          public RexNode visitSubQuery(RexSubQuery subQuery) {
            found[0] = true;
            return subQuery;
          }

          @Override
          public RexNode visitDynamicParam(RexDynamicParam parameter) {
            found[0] = true;
            return parameter;
          }
        });
    return found[0];
  }

  /** What an expression makes of a column of no type: the NULL it is, typed by the expression. */
  private final class Uses extends RexShuttle {
    @Override
    public RexNode visitInputRef(RexInputRef reference) {
      RelDataType type = reference.getType();
      return isNull(type)
          ? rex.makeNullLiteral(reference.getType())
          : untyped(type) ? rex.makeInputRef(typed(type), reference.getIndex()) : reference;
    }

    @Override
    public RexNode visitFieldAccess(RexFieldAccess access) {
      if (isNull(access.getType())) {
        return rex.makeNullLiteral(access.getType());
      }
      RexNode record = access.getReferenceExpr().accept(this);
      return record == access.getReferenceExpr()
          ? access
          : rex.makeFieldAccess(record, access.getField().getIndex());
    }

    @Override
    public RexNode visitCorrelVariable(RexCorrelVariable variable) {
      return untyped(variable.getType())
          ? rex.makeCorrel(typed(variable.getType()), variable.id)
          : variable;
    }

    /** A subquery's NULL takes the type it is cast to, as by a comparison with a date. */
    @Override
    public RexNode visitCall(RexCall call) {
      if ((call.getKind() == SqlKind.CAST || call.getKind() == SqlKind.SAFE_CAST)
          && call.getOperands().get(0) instanceof RexSubQuery subQuery
          && subQuery.getKind() == SqlKind.SCALAR_QUERY
          && isNull(subQuery.getType())) {
        RelDataType type = call.getType();
        RelNode rel = as(visit(subQuery.rel), subQuery.rel.getRowType(), List.of(type));
        return rex.ensureType(type, RexSubQuery.scalar(rel), true);
      }
      return super.visitCall(call);
    }

    @Override
    public RexNode visitSubQuery(RexSubQuery subQuery) {
      RelNode rel = visit(subQuery.rel);
      if (rel != subQuery.rel && subQuery.getKind() == SqlKind.SCALAR_QUERY) {
        return RexSubQuery.scalar(rel);
      }
      if (rel != subQuery.rel && subQuery.getKind() == SqlKind.ARRAY_QUERY_CONSTRUCTOR) {
        return RexSubQuery.array(rel);
      }
      List<RexNode> operands = subQuery.getOperands();
      List<RelDataType> selected = typesOf(subQuery.rel.getRowType());
      if (operands.size() == selected.size()) {
        rel = as(rel, subQuery.rel.getRowType(), operands.stream().map(RexNode::getType).toList());
        List<RexNode> compared = new ArrayList<>(operands.size());
        for (int i = 0; i < operands.size(); i++) {
          compared.add(compared(operands.get(i), selected.get(i)));
        }
        operands = compared;
      }
      return rel == subQuery.rel && operands.equals(subQuery.getOperands())
          ? subQuery
          : subQuery.clone(subQuery.getType(), operands).clone(rel);
    }

    /** One value an {@code IN} looks for, of the type of what it is looked for in. */
    private RexNode compared(RexNode operand, RelDataType selected) {
      return isNull(operand.getType()) && !mayNotBeNull(operand)
          ? rex.makeNullLiteral(types.createTypeWithNullability(typed(selected), true))
          : operand.accept(this);
    }
  }
}
