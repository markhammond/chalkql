package chalk.planner.plan;

import chalk.planner.entitlement.Leakproof;
import chalk.planner.plan.rel.ChalkHashAggregate;
import chalk.planner.plan.rel.ChalkProject;
import chalk.planner.plan.rel.SourceRels.SourceAggregate;
import chalk.planner.plan.rel.SourceRels.SourceProject;
import com.google.common.collect.ImmutableList;
import java.util.ArrayList;
import java.util.BitSet;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import org.apache.calcite.rel.RelCollation;
import org.apache.calcite.rel.RelCollations;
import org.apache.calcite.rel.RelFieldCollation;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.core.Aggregate;
import org.apache.calcite.rel.core.AggregateCall;
import org.apache.calcite.rel.core.Project;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexInputRef;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;

/**
 * An aggregate's argument is evaluated only for the rows its {@code FILTER} keeps (F534).
 *
 * <p>Calcite puts both in the projection below the aggregate, so {@code SUM(100 / amount) FILTER
 * (WHERE amount <> 0)} divided for every row and failed on the rows the filter leaves out, and a
 * host's function there was called for them. SQL applies the filter first. So an argument that can
 * raise, or that calls a host's function, is written as {@code CASE WHEN <filter> THEN <argument>
 * END}, which the executor evaluates for the rows that take the branch and no other. The filter
 * itself stays: it is what leaves the other rows out of the aggregate.
 *
 * <p>DuckDB plans the same projection and fails the same way, so what it is sent is guarded too
 * (F536, {@link SourceDialects#evaluatesWhatAFilterLeavesOut}). Another database is sent the
 * {@code FILTER} as it is.
 *
 * <p>It runs on the finished plan, after the entitlement checks: it adds nothing to what a node reads
 * or a database is sent but the filter's own condition, which was there already.
 */
final class FilteredArguments {
  private FilteredArguments() {}

  static RelNode guard(RelNode rel) {
    List<RelNode> inputs = new ArrayList<>(rel.getInputs().size());
    boolean changed = false;
    for (RelNode input : rel.getInputs()) {
      RelNode next = guard(input);
      changed |= next != input;
      inputs.add(next);
    }
    RelNode result = changed ? rel.copy(rel.getTraitSet(), inputs) : rel;
    if (result instanceof ChalkHashAggregate aggregate
        && aggregate.getInput() instanceof ChalkProject project) {
      return guard(aggregate, project);
    }
    if (result instanceof SourceAggregate aggregate
        && aggregate.getInput() instanceof SourceProject project
        && sentGuarded(aggregate)) {
      return guard(aggregate, project);
    }
    return result;
  }

  /** Whether the database that runs {@code aggregate} needs its arguments guarded, and has a CASE. */
  private static boolean sentGuarded(SourceAggregate aggregate) {
    return aggregate.getConvention() instanceof SourceConvention source
        && source.isSql()
        && SourceDialects.evaluatesWhatAFilterLeavesOut(SourceDialects.of(source.profile()))
        && (!source.capabilities().hasSupportsCase() || source.capabilities().getSupportsCase());
  }

  private static RelNode guard(Aggregate aggregate, Project project) {
    // What is read for every row: a column among these is evaluated for each of them as it is.
    BitSet everyRow = aggregate.getGroupSet().toBitSet();
    for (AggregateCall call : aggregate.getAggCallList()) {
      if (call.filterArg >= 0) {
        everyRow.set(call.filterArg);
      } else {
        call.getArgList().forEach(everyRow::set);
        call.getCollation().getKeys().forEach(everyRow::set);
      }
    }

    Guarded columns = new Guarded(project, everyRow);
    List<AggregateCall> calls = new ArrayList<>(aggregate.getAggCallList().size());
    for (AggregateCall call : aggregate.getAggCallList()) {
      calls.add(call.filterArg < 0 ? call : guard(call, columns));
    }
    return columns.places.isEmpty()
        ? aggregate
        : aggregate.copy(
            aggregate.getTraitSet(),
            columns.project(),
            aggregate.getGroupSet(),
            aggregate.getGroupSets(),
            calls);
  }

  private static AggregateCall guard(AggregateCall call, Guarded columns) {
    List<Integer> arguments = new ArrayList<>(call.getArgList().size());
    for (int argument : call.getArgList()) {
      arguments.add(columns.under(call.filterArg, argument));
    }
    List<RelFieldCollation> order = new ArrayList<>();
    for (RelFieldCollation key : call.getCollation().getFieldCollations()) {
      order.add(key.withFieldIndex(columns.under(call.filterArg, key.getFieldIndex())));
    }
    RelCollation collation = order.isEmpty() ? call.getCollation() : RelCollations.of(order);
    return call.withArgList(ImmutableList.copyOf(arguments)).withCollation(collation);
  }

  /**
   * The projection's columns with the guarded ones among them: each in the place of the argument it
   * guards, which nothing else then evaluates, or after the rest where that place is taken.
   */
  private static final class Guarded {
    private final Project project;
    private final BitSet taken;
    private final RexBuilder rex;
    private final List<RexNode> expressions;
    private final Map<List<Integer>, Integer> places = new HashMap<>();

    Guarded(Project project, BitSet everyRow) {
      this.project = project;
      this.taken = everyRow;
      this.rex = project.getCluster().getRexBuilder();
      this.expressions = new ArrayList<>(project.getProjects());
    }

    /** The column holding {@code argument} for the rows {@code filter} keeps, and NULL elsewhere. */
    int under(int filter, int argument) {
      RexNode value = project.getProjects().get(argument);
      if (value instanceof RexInputRef || Leakproof.is(value)) {
        return argument;
      }
      return places.computeIfAbsent(
          List.of(filter, argument),
          key -> {
            RelDataType type =
                project
                    .getCluster()
                    .getTypeFactory()
                    .createTypeWithNullability(value.getType(), true);
            RexNode guarded =
                rex.makeCall(
                    type,
                    SqlStdOperatorTable.CASE,
                    List.of(project.getProjects().get(filter), value, rex.makeNullLiteral(type)));
            if (taken.get(argument)) {
              expressions.add(guarded);
              return expressions.size() - 1;
            }
            taken.set(argument);
            expressions.set(argument, guarded);
            return argument;
          });
    }

    RelNode project() {
      List<String> names = project.getRowType().getFieldNames();
      RelDataTypeFactory.Builder row = project.getCluster().getTypeFactory().builder();
      for (int i = 0; i < expressions.size(); i++) {
        row.add(i < names.size() ? names.get(i) : "$filtered" + i, expressions.get(i).getType());
      }
      return project.copy(project.getTraitSet(), project.getInput(), expressions, row.build());
    }
  }
}
