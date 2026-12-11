package chalk.planner.plan;

import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.plan.RelOptUtil;
import org.apache.calcite.rel.RelHomogeneousShuttle;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.core.Aggregate;
import org.apache.calcite.rel.core.Correlate;
import org.apache.calcite.rel.core.JoinRelType;
import org.apache.calcite.rel.core.Project;
import org.apache.calcite.rex.RexLiteral;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.tools.RelBuilder;

/**
 * An aggregate that groups only by constants, over a sub-query that holds a correlation of its own,
 * written as the existence test it is, so that Calcite's decorrelator never sees it (F309).
 *
 * <p>Calcite's sub-query rules write {@code EXISTS (q)} taken as a value as a left join to
 * {@code SELECT DISTINCT TRUE FROM q}: an aggregate grouping by the constant {@code TRUE}, which is
 * one row when {@code q} has rows and none when it has none, and the join's {@code IS NULL} test then
 * reads "no row" as {@code NOT EXISTS}. The constant key is what makes an empty {@code q} give no row;
 * an aggregate with no keys gives one row even over nothing.
 *
 * <p>{@code RelDecorrelator.decorrelateRel(Aggregate)} drops constant group keys when it rewrites an
 * aggregate whose input it decorrelated, and puts them back above as projected literals. Its own
 * comment says why that is safe: the correlation variables the input passes up become keys in their
 * place. When the correlation is entirely <em>inside</em> {@code q}, nothing is passed up, every key
 * is dropped, and the aggregate becomes one with no keys: one row whatever {@code q} holds, so
 * {@code NOT EXISTS} is false and {@code EXISTS} is true even when {@code q} is empty. EF Core writes
 * {@code All(…)} as exactly this, {@code NOT EXISTS (… WHERE NOT EXISTS (correlated))}.
 *
 * <p>So before decorrelation such an aggregate is written as {@code SELECT TRUE WHERE EXISTS (q)}: a
 * one-row table semi-joined to {@code q} on {@code TRUE}, projecting the constants. One row when
 * {@code q} has rows and none when it has none, as the aggregate was, and there is no aggregate left
 * for the decorrelator to drop a key from. The semi-join itself reads nothing of a row outside it, so
 * the decorrelator rewrites only the correlation inside {@code q}.
 *
 * <p>Only the shape the defect needs is touched: keys that are all literals of the input's
 * projection, no aggregate call, an input that holds a correlation the decorrelator will rewrite, and
 * an input that uses no variable from outside itself. An input that does use one passes it up as a
 * key, which is the case the decorrelator's comment describes, and an input with no correlation is
 * not rewritten by it at all; both are left as they are.
 */
final class ConstantKeyAggregates {
  private ConstantKeyAggregates() {}

  /** {@code rel} with every such aggregate written as an existence test. */
  static RelNode rewrite(RelNode rel, RelBuilder relBuilder) {
    return rel.accept(
        new RelHomogeneousShuttle() {
          @Override
          public RelNode visit(RelNode other) {
            RelNode visited = super.visit(other);
            return visited instanceof Aggregate aggregate && isConstantKeyed(aggregate)
                ? existenceInstead(aggregate, relBuilder)
                : visited;
          }
        });
  }

  private static boolean isConstantKeyed(Aggregate aggregate) {
    if (aggregate.getGroupType() != Aggregate.Group.SIMPLE
        || !aggregate.getAggCallList().isEmpty()
        || aggregate.getGroupSet().isEmpty()
        || !(aggregate.getInput() instanceof Project project)) {
      return false;
    }
    for (int key : aggregate.getGroupSet()) {
      if (!(project.getProjects().get(key) instanceof RexLiteral)) {
        return false;
      }
    }
    return holdsCorrelation(project.getInput())
        && RelOptUtil.getVariablesUsed(project.getInput()).isEmpty();
  }

  /** {@code SELECT <constants> FROM (VALUES (0)) WHERE EXISTS (q)}, as a semi-join. */
  private static RelNode existenceInstead(Aggregate aggregate, RelBuilder relBuilder) {
    Project project = (Project) aggregate.getInput();
    List<RexNode> constants = new ArrayList<>();
    List<String> names = new ArrayList<>();
    int position = 0;
    for (int key : aggregate.getGroupSet()) {
      constants.add(project.getProjects().get(key));
      names.add(aggregate.getRowType().getFieldNames().get(position++));
    }
    relBuilder.values(new String[] {"one_row"}, 0);
    relBuilder.push(project.getInput());
    relBuilder.join(JoinRelType.SEMI, relBuilder.literal(true));
    relBuilder.project(constants, names, true);
    return relBuilder.build();
  }

  private static boolean holdsCorrelation(RelNode rel) {
    if (rel instanceof Correlate || !rel.getVariablesSet().isEmpty()) {
      return true;
    }
    for (RelNode input : rel.getInputs()) {
      if (holdsCorrelation(input)) {
        return true;
      }
    }
    return false;
  }
}
