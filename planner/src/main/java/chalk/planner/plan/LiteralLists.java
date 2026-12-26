package chalk.planner.plan;

import com.google.common.collect.Range;
import com.google.common.collect.RangeSet;
import com.google.common.collect.TreeRangeSet;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.HashSet;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import org.apache.calcite.plan.RelOptCluster;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexExecutor;
import org.apache.calcite.rex.RexLiteral;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.rex.RexSubQuery;
import org.apache.calcite.rex.RexUnknownAs;
import org.apache.calcite.rex.RexUtil;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.type.SqlTypeUtil;
import org.apache.calcite.util.Sarg;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * A long list of literals, {@code x IN (1, 2, …)} or {@code x NOT IN (1, 2, …)}, gathered into the one
 * condition Calcite would make of it, before its rules read it (design 96).
 *
 * <p>Calcite writes the list as a comparison for each element and its simplifier gathers them again, one
 * at a time, copying what it has each time: 1,000 literals took a second to plan and 3,000 took nine
 * (2026-12-24). Gathered in one pass, the plan is the same and the time grows with the list. A list
 * shorter than {@link #LONG} is left to Calcite. A literal written in another type than the value's
 * arrives as a cast, and is evaluated first, as Calcite's own rule evaluates it.
 */
final class LiteralLists {
  /** The shortest list gathered here: Calcite's own threshold for a long {@code IN} list. */
  static final int LONG = 20;

  private LiteralLists() {}

  /** {@code rel} with every long list of literals in it gathered, sub-queries included. */
  static RelNode gather(RelNode rel) {
    List<RelNode> inputs = new ArrayList<>(rel.getInputs().size());
    boolean changed = false;
    for (RelNode input : rel.getInputs()) {
      RelNode next = gather(input);
      changed |= next != input;
      inputs.add(next);
    }
    RelNode result = changed ? rel.copy(rel.getTraitSet(), inputs) : rel;
    return result.accept(new Gathering(rel.getCluster()));
  }

  private static final class Gathering extends RexShuttle {
    private final RexBuilder rexBuilder;
    private final @Nullable RexExecutor executor;

    Gathering(RelOptCluster cluster) {
      this.rexBuilder = cluster.getRexBuilder();
      this.executor = cluster.getPlanner().getExecutor();
    }

    @Override
    public RexNode visitSubQuery(RexSubQuery subQuery) {
      RexSubQuery visited = (RexSubQuery) super.visitSubQuery(subQuery);
      RelNode inner = gather(visited.rel);
      return inner == visited.rel ? visited : visited.clone(inner);
    }

    @Override
    public RexNode visitCall(RexCall call) {
      RexNode visited = super.visitCall(call);
      if (!(visited instanceof RexCall condition) || condition.getOperands().size() < LONG) {
        return visited;
      }
      return switch (condition.getKind()) {
        case OR -> gathered(condition, SqlKind.EQUALS);
        case AND -> gathered(condition, SqlKind.NOT_EQUALS);
        default -> visited;
      };
    }

    private RexNode gathered(RexCall condition, SqlKind comparison) {
      Map<RexNode, List<RexNode>> lists = new HashMap<>();
      for (RexNode operand : condition.getOperands()) {
        if (comparesLiteral(operand, comparison)) {
          lists.computeIfAbsent(value(operand), value -> new ArrayList<>()).add(literal(operand));
        }
      }
      Map<RexNode, RexNode> searches = new HashMap<>();
      lists.forEach(
          (value, literals) -> {
            List<RexLiteral> read = literals.size() < LONG ? null : read(literals);
            if (read != null) {
              searches.put(value, search(value, read, comparison == SqlKind.NOT_EQUALS));
            }
          });
      if (searches.isEmpty()) {
        return condition;
      }

      // Each list stands where its first element did.
      Set<RexNode> placed = new HashSet<>();
      List<RexNode> written = new ArrayList<>();
      for (RexNode operand : condition.getOperands()) {
        RexNode search = comparesLiteral(operand, comparison) ? searches.get(value(operand)) : null;
        if (search == null) {
          written.add(operand);
        } else if (placed.add(search)) {
          written.add(search);
        }
      }
      return written.size() == 1 ? written.get(0) : condition.clone(condition.getType(), written);
    }

    private static RexNode value(RexNode comparison) {
      return ((RexCall) comparison).getOperands().get(0);
    }

    private static RexNode literal(RexNode comparison) {
      return ((RexCall) comparison).getOperands().get(1);
    }

    private static boolean comparesLiteral(RexNode node, SqlKind comparison) {
      if (node.getKind() != comparison || RexUtil.isConstant(value(node))) {
        return false;
      }
      RexNode constant = literal(node);
      if (constant.getKind() == SqlKind.CAST) {
        constant = ((RexCall) constant).getOperands().get(0);
      }
      return constant instanceof RexLiteral literal && !literal.isNull();
    }

    /** The literals, any cast evaluated, or null where they are not all of one kind. */
    private @Nullable List<RexLiteral> read(List<RexNode> literals) {
      List<RexNode> read = literals;
      if (literals.stream().anyMatch(each -> !(each instanceof RexLiteral))) {
        if (executor == null) {
          return null;
        }
        read = new ArrayList<>(literals.size());
        executor.reduce(rexBuilder, literals, read);
      }
      RelDataType first = read.get(0).getType();
      List<RexLiteral> result = new ArrayList<>(read.size());
      for (RexNode each : read) {
        if (!(each instanceof RexLiteral literal)
            || literal.isNull()
            || !SqlTypeUtil.inSameFamily(first, literal.getType())) {
          return null;
        }
        result.add(literal);
      }
      return result;
    }

    @SuppressWarnings({"rawtypes", "unchecked"})
    private RexNode search(RexNode value, List<RexLiteral> literals, boolean negated) {
      RangeSet<Comparable> points = TreeRangeSet.create();
      Set<RelDataType> types = new LinkedHashSet<>();
      for (RexLiteral literal : literals) {
        points.add(Range.singleton(literal.getValueAs(Comparable.class)));
        types.add(literal.getType());
      }
      Sarg<?> sarg = Sarg.of(RexUnknownAs.UNKNOWN, points);
      return rexBuilder.makeCall(
          SqlStdOperatorTable.SEARCH,
          value,
          rexBuilder.makeSearchArgumentLiteral(
              negated ? sarg.negate() : sarg,
              rexBuilder.getTypeFactory().leastRestrictive(new ArrayList<>(types))));
    }
  }
}
