package chalk.planner.entitlement;

import java.util.ArrayList;
import java.util.List;
import java.util.function.UnaryOperator;
import org.apache.calcite.plan.RelOptPredicateList;
import org.apache.calcite.plan.RelOptUtil;
import org.apache.calcite.plan.Strong;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.rules.ReduceExpressionsRule;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexInputRef;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.rex.RexSimplify;
import org.apache.calcite.rex.RexUtil;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.util.ImmutableBitSet;

/**
 * A condition as the optimiser writes it, for {@link TaintCheck} to compare with the plan.
 *
 * <p>The optimiser works out what it can of a filter: {@code id < 10 + 25} becomes {@code id < 35},
 * {@code COALESCE(org_id, 0) = 3} becomes {@code org_id = 3}, and a comparison with a {@code CASE}
 * becomes one for each branch. It keeps the same rows and no longer reads as the policy wrote it. So
 * the policy's condition is put through what the optimiser puts a filter through, {@link
 * ReduceExpressionsRule}'s own function and the simplifier, rather than through a second account of
 * them that could fall behind.
 *
 * <p>A subclass only because that function is protected. It is no rule, and nothing registers it.
 */
abstract class AsPlanned extends ReduceExpressionsRule<ReduceExpressionsRule.Config> {
  /** Enough for any condition seen to settle; one that has not is compared as far as it came. */
  private static final int MAX_ROUNDS = 10;

  private AsPlanned(ReduceExpressionsRule.Config config) {
    super(config);
  }

  /**
   * What {@code condition} comes to for rows of which each of {@code given} is true, as conjuncts. A
   * row that satisfies {@code given} satisfies all of them exactly where it satisfies {@code
   * condition}; one for which it is unknown is a row it does not keep.
   *
   * @param in a node of the plan, for its type factory and its executor
   * @param present the columns that hold a value in every such row
   * @param simplify the simplifier, with nothing assumed
   */
  static List<RexNode> conjuncts(
      RelNode in,
      RexNode condition,
      List<RexNode> given,
      ImmutableBitSet present,
      RexSimplify simplify) {
    RelOptPredicateList known = RelOptPredicateList.of(in.getCluster().getRexBuilder(), given);
    RexSimplify assuming = simplify.withPredicates(known);
    // First as the optimiser goes, and then as the check compares: the marks and casts that are put
    // right here decide which of a comparison's two CASEs the optimiser opens.
    RexNode planned = settled(in, condition, known, assuming, UnaryOperator.identity());
    RexNode settled =
        settled(in, planned, known, assuming, node -> retyped(in, node, present));
    return RelOptUtil.conjunctions(settled);
  }

  /** {@code condition} reduced and simplified until neither changes it, {@code put} right each time. */
  private static RexNode settled(
      RelNode in,
      RexNode condition,
      RelOptPredicateList known,
      RexSimplify assuming,
      UnaryOperator<RexNode> put) {
    RexNode settled = put.apply(condition);
    for (int round = 0; round < MAX_ROUNDS; round++) {
      List<RexNode> reduced = new ArrayList<>(List.of(settled));
      reduceExpressions(
          in,
          reduced,
          known,
          /* unknownAsFalse= */ true,
          /* matchNullability= */ true,
          /* treatDynamicCallsAsConstant= */ false);
      RexNode next = put.apply(assuming.simplifyUnknownAsFalse(put.apply(reduced.get(0))));
      if (next.equals(settled)) {
        break;
      }
      settled = next;
    }
    return settled;
  }

  /** The columns that hold a value in every row for which each of {@code given} is true. */
  static ImmutableBitSet present(RelNode in, List<RexNode> given) {
    RexBuilder rexBuilder = in.getCluster().getRexBuilder();
    // A range says NULL is outside it in a way Strong does not read; written out, it does.
    List<RexNode> terms =
        given.stream().map(term -> RexUtil.expandSearch(rexBuilder, null, term)).toList();
    ImmutableBitSet.Builder present = ImmutableBitSet.builder();
    for (int column : RelOptUtil.InputFinder.bits(terms, null)) {
      ImmutableBitSet missing = ImmutableBitSet.of(column);
      if (terms.stream().anyMatch(term -> Strong.isNotTrue(term, missing))) {
        present.set(column);
      }
    }
    return present.build();
  }

  /**
   * {@code condition} with what may be NULL worked out again from its columns and parameters,
   * without the casts that say only whether a value may be, and with each comparison one way round.
   *
   * <p>Such a cast gives back the value it is given. The policy's condition has them where a column or
   * a parameter was read as the other kind, and the plan has lost some of them. Where the simplifier
   * drops one it leaves the call above marked as never NULL: {@code c <> 2} from under {@code c IS NOT
   * NULL}, which is unknown where {@code c} is NULL. Asked next whether a row can fail it, the
   * simplifier would believe the mark.
   *
   * @param present the columns that hold a value in every row in question
   */
  static RexNode retyped(RelNode in, RexNode condition, ImmutableBitSet present) {
    RexBuilder rexBuilder = in.getCluster().getRexBuilder();
    RelDataTypeFactory types = rexBuilder.getTypeFactory();
    return condition.accept(
        new RexShuttle() {
          @Override
          public RexNode visitInputRef(RexInputRef column) {
            return present.get(column.getIndex()) && column.getType().isNullable()
                ? rexBuilder.makeInputRef(
                    types.createTypeWithNullability(column.getType(), false), column.getIndex())
                : column;
          }

          @Override
          public RexNode visitCall(RexCall call) {
            RexNode visited = super.visitCall(call);
            if (RexUtil.isNullabilityCast(types, visited)) {
              return ((RexCall) visited).getOperands().get(0);
            }
            if (!(visited instanceof RexCall now) || now.isA(SqlKind.CAST)) {
              return visited;
            }
            RelDataType type =
                types.createTypeWithNullability(now.getType(), mayBeNull(rexBuilder, now));
            return oneWayRound(
                rexBuilder,
                type.equals(now.getType()) ? now : now.clone(type, now.getOperands()));
          }
        });
  }

  /** Whether {@code call} may be NULL, by its operands. Where in doubt it may be, which is safe. */
  private static boolean mayBeNull(RexBuilder rexBuilder, RexCall call) {
    boolean anOperandMayBe =
        call.getOperands().stream().anyMatch(operand -> operand.getType().isNullable());
    return switch (call.getKind()) {
      case EQUALS, NOT_EQUALS, LESS_THAN, LESS_THAN_OR_EQUAL, GREATER_THAN, GREATER_THAN_OR_EQUAL,
              PLUS, MINUS, TIMES ->
          anOperandMayBe;
      case AND, OR, NOT, CASE, SEARCH ->
          rexBuilder.makeCall(call.getOperator(), call.getOperands()).getType().isNullable();
      default ->
          call.getType().isNullable()
              || anOperandMayBe && Strong.policy(call) != Strong.Policy.NOT_NULL;
    };
  }

  /** {@code 3 < b} as {@code b > 3}, and {@code c = b} as {@code b = c}. */
  private static RexNode oneWayRound(RexBuilder rexBuilder, RexCall call) {
    if (!call.isA(SqlKind.COMPARISON) || call.getOperator().reverse() == null) {
      return call;
    }
    RexNode left = call.getOperands().get(0);
    RexNode right = call.getOperands().get(1);
    boolean turned =
        RexUtil.isConstant(left) == RexUtil.isConstant(right)
            ? left.toString().compareTo(right.toString()) > 0
            : RexUtil.isConstant(left);
    return turned
        ? rexBuilder.makeCall(call.getType(), call.getOperator().reverse(), List.of(right, left))
        : call;
  }
}
