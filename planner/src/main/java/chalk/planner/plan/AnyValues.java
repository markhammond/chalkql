package chalk.planner.plan;

import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.core.Aggregate;
import org.apache.calcite.rel.core.AggregateCall;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.rex.RexSubQuery;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;

/**
 * {@code ANY_VALUE(x)} as the least of its values (D415). Any of them is an answer, and this is one
 * every source and both executors have, that is NULL only where a group has none, and that is the same
 * on every run.
 *
 * <p>It runs after the entitlement pass, which decides by the name the statement wrote.
 */
final class AnyValues {
  private AnyValues() {}

  static RelNode rewrite(RelNode rel) {
    List<RelNode> inputs = new ArrayList<>(rel.getInputs().size());
    boolean changed = false;
    for (RelNode input : rel.getInputs()) {
      RelNode next = rewrite(input);
      changed |= next != input;
      inputs.add(next);
    }
    RelNode result = changed ? rel.copy(rel.getTraitSet(), inputs) : rel;
    result =
        result.accept(
            new RexShuttle() {
              @Override
              public RexNode visitSubQuery(RexSubQuery subQuery) {
                RexSubQuery visited = (RexSubQuery) super.visitSubQuery(subQuery);
                RelNode inner = rewrite(visited.rel);
                return inner == visited.rel ? visited : visited.clone(inner);
              }
            });
    return result instanceof Aggregate aggregate ? least(aggregate) : result;
  }

  private static RelNode least(Aggregate aggregate) {
    List<AggregateCall> calls = new ArrayList<>(aggregate.getAggCallList().size());
    boolean changed = false;
    for (AggregateCall call : aggregate.getAggCallList()) {
      boolean any = call.getAggregation().getKind() == SqlKind.ANY_VALUE;
      changed |= any;
      calls.add(any
              ? AggregateCall.create(
                  call.getParserPosition(),
                  SqlStdOperatorTable.MIN,
                  call.isDistinct(),
                  call.isApproximate(),
                  call.ignoreNulls(),
                  call.rexList,
                  call.getArgList(),
                  call.filterArg,
                  call.distinctKeys,
                  call.getCollation(),
                  call.getType(),
                  call.getName())
              : call);
    }
    return changed
        ? aggregate.copy(
            aggregate.getTraitSet(),
            aggregate.getInput(),
            aggregate.getGroupSet(),
            aggregate.getGroupSets(),
            calls)
        : aggregate;
  }
}
