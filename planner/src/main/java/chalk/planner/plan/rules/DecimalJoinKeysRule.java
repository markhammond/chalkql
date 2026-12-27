package chalk.planner.plan.rules;

import chalk.planner.types.DecimalsApart;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.plan.RelOptRuleCall;
import org.apache.calcite.plan.RelOptUtil;
import org.apache.calcite.plan.RelRule;
import org.apache.calcite.rel.core.Join;
import org.apache.calcite.rel.core.JoinRelType;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexUtil;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.util.ImmutableBitSet;

/**
 * A join on two exact numbers that share no DECIMAL of 38 digits (F511), written over keys of one type.
 * Each join that keeps keys reads both sides' as one type, and hashing or merging a {@code DECIMAL(38,
 * 18)} against a {@code DECIMAL(38, 0)} would match digits and not numbers. {@link DecimalsApart#key} is
 * the key: NULL where the shared type cannot hold the value, which then equals nothing on the other side.
 *
 * <p>Only an equality that is a conjunct of the join's condition: there an unknown match and no match are
 * the same, and a NULL key is the first where the values are the second. A mark join tells them apart, so
 * it is left until it has become the semi or anti join it stands for.
 */
public final class DecimalJoinKeysRule extends RelRule<ChalkRuleConfig> {

  public static final DecimalJoinKeysRule INSTANCE =
      new DecimalJoinKeysRule(
          ChalkRuleConfig.of(
              "DecimalJoinKeysRule",
              b -> b.operand(Join.class).anyInputs(),
              DecimalJoinKeysRule::new));

  private DecimalJoinKeysRule(ChalkRuleConfig config) {
    super(config);
  }

  @Override
  public void onMatch(RelOptRuleCall call) {
    Join join = call.rel(0);
    if (join.getJoinType() == JoinRelType.LEFT_MARK) {
      return;
    }
    RexBuilder rex = join.getCluster().getRexBuilder();
    int left = join.getLeft().getRowType().getFieldCount();
    ImmutableBitSet leftFields = ImmutableBitSet.range(left);
    ImmutableBitSet rightFields =
        ImmutableBitSet.range(left, left + join.getRight().getRowType().getFieldCount());

    List<RexNode> conjuncts = new ArrayList<>();
    boolean changed = false;
    for (RexNode conjunct : RelOptUtil.conjunctions(join.getCondition())) {
      RexNode keyed = conjunct;
      if (conjunct.getKind() == SqlKind.EQUALS) {
        RexNode a = ((RexCall) conjunct).getOperands().get(0);
        RexNode b = ((RexCall) conjunct).getOperands().get(1);
        if (DecimalsApart.apart(a.getType(), b.getType())
            && (reads(a, leftFields) && reads(b, rightFields)
                || reads(a, rightFields) && reads(b, leftFields))) {
          RelDataType shared =
              rex.getTypeFactory().leastRestrictive(List.of(a.getType(), b.getType()));
          keyed =
              rex.makeCall(
                  SqlStdOperatorTable.EQUALS,
                  DecimalsApart.key(rex, a, shared),
                  DecimalsApart.key(rex, b, shared));
          changed = true;
        }
      }
      conjuncts.add(keyed);
    }
    if (!changed) {
      return;
    }
    Join written =
        join.copy(
            join.getTraitSet(),
            RexUtil.composeConjunction(rex, conjuncts),
            join.getLeft(),
            join.getRight(),
            join.getJoinType(),
            join.isSemiJoinDone());
    call.transformTo(RelOptUtil.pushDownJoinConditions(written, call.builder()));
  }

  /** Whether {@code node} reads columns, and only of {@code side}. */
  private static boolean reads(RexNode node, ImmutableBitSet side) {
    ImmutableBitSet read = RelOptUtil.InputFinder.bits(node);
    return !read.isEmpty() && side.contains(read);
  }
}
