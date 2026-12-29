package chalk.planner.plan;

import java.math.BigDecimal;
import java.util.ArrayList;
import java.util.List;
import java.util.Set;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.core.Project;
import org.apache.calcite.rel.core.Window;
import org.apache.calcite.rel.logical.LogicalProject;
import org.apache.calcite.rel.logical.LogicalWindow;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.rel.type.RelDataTypeField;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexInputRef;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.sql.SqlAggFunction;

/**
 * A window whose rows have no columns, given one to stand on.
 *
 * <p>{@code SELECT COUNT(*) OVER () FROM t} reads nothing of {@code t}, so the window's input is pruned to a
 * projection of no columns. No executor runs one, no database is sent one, and Calcite's trimmer fails on one. A
 * constant is put in it, and taken off again above the window.
 */
final class WindowsOverNothing {
  private WindowsOverNothing() {}

  static RelNode rewrite(RelNode rel) {
    List<RelNode> inputs = new ArrayList<>(rel.getInputs().size());
    boolean changed = false;
    for (RelNode input : rel.getInputs()) {
      RelNode next = rewrite(input);
      changed |= next != input;
      inputs.add(next);
    }
    RelNode result = changed ? rel.copy(rel.getTraitSet(), inputs) : rel;
    return result instanceof LogicalWindow window && window.getInput().getRowType().getFieldCount() == 0
        ? overAConstant(window)
        : result;
  }

  private static RelNode overAConstant(LogicalWindow window) {
    RexBuilder rexBuilder = window.getCluster().getRexBuilder();
    RelNode below = window.getInput() instanceof Project project ? project.getInput() : window.getInput();
    RelNode constant =
        LogicalProject.create(
            below, List.of(), List.of(rexBuilder.makeExactLiteral(BigDecimal.ZERO)), List.of("DUMMY"), Set.of());

    // With no columns to read, all a window reads is its own constants, which are numbered after the columns.
    RexShuttle shift =
        new RexShuttle() {
          @Override
          public RexNode visitInputRef(RexInputRef ref) {
            return new RexInputRef(ref.getIndex() + 1, ref.getType());
          }
        };
    List<Window.Group> groups = new ArrayList<>(window.groups.size());
    for (Window.Group group : window.groups) {
      List<Window.RexWinAggCall> calls = new ArrayList<>(group.aggCalls.size());
      for (Window.RexWinAggCall call : group.aggCalls) {
        calls.add(
            new Window.RexWinAggCall(
                call.getParserPosition(),
                (SqlAggFunction) call.getOperator(),
                call.getType(),
                shift.visitList(call.getOperands()),
                call.ordinal,
                call.distinct,
                call.ignoreNulls));
      }
      groups.add(
          new Window.Group(
              group.keys,
              group.isRows,
              group.lowerBound.accept(shift),
              group.upperBound.accept(shift),
              group.exclude,
              group.orderKeys,
              calls));
    }

    RelDataTypeFactory.Builder type = window.getCluster().getTypeFactory().builder();
    type.addAll(constant.getRowType().getFieldList());
    type.addAll(window.getRowType().getFieldList());
    RelDataType rowType = type.uniquify().build();
    RelNode counted =
        LogicalWindow.create(window.getTraitSet(), window.getHints(), constant, window.constants, rowType, groups);

    List<RexNode> kept = new ArrayList<>();
    for (RelDataTypeField field : rowType.getFieldList().subList(1, rowType.getFieldCount())) {
      kept.add(new RexInputRef(field.getIndex(), field.getType()));
    }
    return LogicalProject.create(counted, List.of(), kept, window.getRowType().getFieldNames(), Set.of());
  }
}
