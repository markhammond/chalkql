package chalk.planner.plan.rules;

import chalk.planner.entitlement.Leakproof;
import org.apache.calcite.plan.RelOptRuleCall;
import org.apache.calcite.rel.core.Aggregate;
import org.apache.calcite.rel.core.AggregateCall;
import org.apache.calcite.rel.core.Project;
import org.apache.calcite.rel.rules.AggregateCaseToFilterRule;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.sql.SqlKind;

/**
 * {@code SUM(CASE WHEN c THEN x END)} as {@code SUM(x) FILTER (WHERE c)}, where {@code x} cannot
 * raise (F534).
 *
 * <p>Calcite's rule moves {@code x} into the projection below the aggregate, where it is evaluated
 * for every row, and the statement wrote it to be evaluated only where {@code c} holds:
 * {@code SUM(CASE WHEN amount <> 0 THEN 100 / amount END)} divided by zero. So an aggregate with such
 * a call keeps its {@code CASE}s as they were written, wherever they are evaluated.
 */
public final class CaseToFilterRule extends AggregateCaseToFilterRule {
  public static final CaseToFilterRule INSTANCE = new CaseToFilterRule();

  private CaseToFilterRule() {
    super(Config.DEFAULT);
  }

  @Override
  public boolean matches(RelOptRuleCall call) {
    Aggregate aggregate = call.rel(0);
    Project project = call.rel(1);
    for (AggregateCall measure : aggregate.getAggCallList()) {
      for (int argument : measure.getArgList()) {
        if (guardsWhatCanRaise(project.getProjects().get(argument))) {
          return false;
        }
      }
    }
    return super.matches(call);
  }

  private static boolean guardsWhatCanRaise(RexNode argument) {
    if (argument.getKind() != SqlKind.CASE) {
      return false;
    }
    for (RexNode operand : ((RexCall) argument).getOperands()) {
      if (!Leakproof.is(operand)) {
        return true;
      }
    }
    return false;
  }
}
