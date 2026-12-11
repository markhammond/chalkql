package chalk.planner.plan.rules;

import java.util.ArrayList;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import org.apache.calcite.plan.RelOptRuleCall;
import org.apache.calcite.plan.RelOptUtil;
import org.apache.calcite.plan.RelRule;
import org.apache.calcite.rel.RelCollation;
import org.apache.calcite.rel.RelCollations;
import org.apache.calcite.rel.RelFieldCollation;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.core.Filter;
import org.apache.calcite.rel.core.Join;
import org.apache.calcite.rel.core.Project;
import org.apache.calcite.rel.core.Sort;
import org.apache.calcite.rel.metadata.RelMetadataQuery;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexInputRef;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.util.ImmutableBitSet;

/**
 * A sort key the keys before it decide, dropped (design 84, D383).
 *
 * <p>A key is decided when, within every group of rows that agree on the keys before it, it has one
 * value: it then never decides an order SQL defines, nor which rows a {@code FETCH} keeps, and its
 * direction does not matter. Dropping it shortens the order {@code requiredCollation} asks the search
 * for, and a sort whose input already delivers the shorter order goes. EF Core orders a collection by
 * the parent's key and again by the child's copy of it, {@code ORDER BY o1."OrderID", o0."OrderID"}
 * over {@code LEFT JOIN … ON o1."OrderID" = o0."OrderID"}: the second key adds nothing, and without
 * it a merge join's order is the answer's, as it is on SQL Server, with no sort to reorder its ties.
 *
 * <p>What decides a key, and only that:
 *
 * <ul>
 *   <li><b>A join's equality between two columns</b>, {@code =} or {@code IS NOT DISTINCT FROM}, by
 *       join type. An inner join's row satisfies it, so each column decides the other. Under a left
 *       join the left columns the condition reads decide each right column it equates to one of them:
 *       every left row agreeing on them has the same matches, so the right column is that value, or
 *       NULL on every such row when nothing matches. The right column does not decide the left one,
 *       since every unmatched row has it NULL and a left value of its own, and a single left column
 *       does not decide when the condition reads another, which can match one of two rows sharing it
 *       and not the other. A right join is the mirror; a full join decides nothing.
 *   <li><b>A unique key</b> of the sort's input among the keys before a key decides every later key.
 * </ul>
 *
 * <p>Followed through projections that pass a column through and through filters, which remove rows
 * and keep every dependency, and through an outer join's NULL-extended side where its NULL rows cannot
 * break a dependency; not through an expression, a cast, an aggregate, a set operation, a
 * window or a correlate. Calcite's functional-dependency metadata is not read: it records an outer
 * join's equality as deciding both ways.
 */
public final class DecidedSortKeysRule extends RelRule<ChalkRuleConfig> {

  public static final DecidedSortKeysRule INSTANCE =
      new DecidedSortKeysRule(
          ChalkRuleConfig.of(
              "DecidedSortKeysRule",
              b -> b.operand(Sort.class).anyInputs(),
              DecidedSortKeysRule::new));

  private DecidedSortKeysRule(ChalkRuleConfig config) {
    super(config);
  }

  @Override
  public void onMatch(RelOptRuleCall call) {
    Sort sort = call.rel(0);
    List<RelFieldCollation> keys = sort.getCollation().getFieldCollations();
    if (keys.size() < 2) {
      return;
    }

    List<Arrow> arrows = arrows(sort.getInput());
    RelMetadataQuery mq = call.getMetadataQuery();
    List<RelFieldCollation> kept = new ArrayList<>();
    Set<Integer> before = new HashSet<>();
    for (RelFieldCollation key : keys) {
      if (!kept.isEmpty()
          && (closure(before, arrows).contains(key.getFieldIndex())
              || Boolean.TRUE.equals(
                  mq.areColumnsUnique(sort.getInput(), ImmutableBitSet.of(before), false)))) {
        continue;
      }
      kept.add(key);
      before.add(key.getFieldIndex());
    }
    if (kept.size() == keys.size()) {
      return;
    }

    RelCollation shorter = RelCollations.of(kept);
    call.transformTo(
        sort.copy(sort.getTraitSet().replace(shorter), sort.getInput(), shorter, sort.offset, sort.fetch));
  }

  /** The columns a set decides, it included: every arrow whose determinant it holds, to a fixed point. */
  private static Set<Integer> closure(Set<Integer> columns, List<Arrow> arrows) {
    Set<Integer> decided = new HashSet<>(columns);
    boolean grew = true;
    while (grew) {
      grew = false;
      for (Arrow arrow : arrows) {
        if (!decided.contains(arrow.dependent()) && decided.containsAll(arrow.determinant())) {
          decided.add(arrow.dependent());
          grew = true;
        }
      }
    }
    return decided;
  }

  /**
   * {@code determinant} decides {@code dependent}, over a rel's output columns. A {@code copy} is a
   * column equal to its one determinant on every row, NULL with it included: two places a projection
   * passes one column to, or the two sides of an inner join's equality.
   */
  private record Arrow(Set<Integer> determinant, int dependent, boolean copy) {
    static Arrow of(int determinant, int dependent) {
      return new Arrow(Set.of(determinant), dependent, false);
    }

    static Arrow copy(int determinant, int dependent) {
      return new Arrow(Set.of(determinant), dependent, true);
    }
  }

  /** What decides what among {@code rel}'s output columns, as far as §1 of design 84 follows it. */
  static List<Arrow> arrows(RelNode node) {
    RelNode rel = node.stripped();
    if (rel instanceof Filter filter) {
      return arrows(filter.getInput());
    }
    if (rel instanceof Sort sort) {
      return arrows(sort.getInput());
    }
    if (rel instanceof Project project) {
      return throughProject(project);
    }
    if (rel instanceof Join join) {
      return throughJoin(join);
    }
    return List.of();
  }

  private static List<Arrow> throughProject(Project project) {
    // Each input column a projection passes through, to the first place it lands; a column passed
    // through twice lands in places that decide each other.
    Map<Integer, Integer> first = new HashMap<>();
    List<Arrow> result = new ArrayList<>();
    List<RexNode> projects = project.getProjects();
    for (int i = 0; i < projects.size(); i++) {
      if (projects.get(i) instanceof RexInputRef ref) {
        Integer earlier = first.putIfAbsent(ref.getIndex(), i);
        if (earlier != null) {
          result.add(Arrow.copy(earlier, i));
          result.add(Arrow.copy(i, earlier));
        }
      }
    }
    // What each determinant decides is followed to its closure first, so that a chain through a
    // column the projection leaves out still reaches the columns it keeps.
    List<Arrow> input = arrows(project.getInput());
    List<Arrow> copies = input.stream().filter(Arrow::copy).toList();
    Set<Set<Integer>> determinants = new HashSet<>();
    for (Arrow arrow : input) {
      determinants.add(arrow.determinant());
    }
    for (int column : first.keySet()) {
      determinants.add(Set.of(column));
    }
    for (Set<Integer> determinant : determinants) {
      if (!first.keySet().containsAll(determinant)) {
        continue;
      }
      Set<Integer> landed = new HashSet<>();
      for (int column : determinant) {
        landed.add(first.get(column));
      }
      Set<Integer> copied = determinant.size() == 1 ? closure(determinant, copies) : Set.of();
      for (int dependent : closure(determinant, input)) {
        Integer place = first.get(dependent);
        if (place != null && !determinant.contains(dependent)) {
          result.add(new Arrow(landed, place, copied.contains(dependent)));
        }
      }
    }
    return result;
  }

  private static List<Arrow> throughJoin(Join join) {
    int leftCount = join.getLeft().getRowType().getFieldCount();
    List<int[]> equalities = new ArrayList<>();
    Set<Integer> leftRead = new HashSet<>();
    Set<Integer> rightRead = new HashSet<>();
    for (RexNode conjunct : RelOptUtil.conjunctions(join.getCondition())) {
      for (int column : RelOptUtil.InputFinder.bits(conjunct)) {
        (column < leftCount ? leftRead : rightRead).add(column);
      }
      if ((conjunct.getKind() == SqlKind.EQUALS || conjunct.getKind() == SqlKind.IS_NOT_DISTINCT_FROM)
          && conjunct instanceof RexCall call
          && call.getOperands().get(0) instanceof RexInputRef a
          && call.getOperands().get(1) instanceof RexInputRef b) {
        int l = Math.min(a.getIndex(), b.getIndex());
        int r = Math.max(a.getIndex(), b.getIndex());
        if (l < leftCount && r >= leftCount) {
          equalities.add(new int[] {l, r});
        }
      }
    }

    List<Arrow> result = new ArrayList<>();
    switch (join.getJoinType()) {
      case INNER -> {
        result.addAll(arrows(join.getLeft()));
        for (Arrow arrow : arrows(join.getRight())) {
          result.add(shifted(arrow, leftCount));
        }
        for (int[] equality : equalities) {
          result.add(Arrow.copy(equality[0], equality[1]));
          result.add(Arrow.copy(equality[1], equality[0]));
        }
      }
      case LEFT -> {
        result.addAll(arrows(join.getLeft()));
        for (Arrow arrow : survivingNullExtension(arrows(join.getRight()), join.getRight())) {
          result.add(shifted(arrow, leftCount));
        }
        for (int[] equality : equalities) {
          result.add(new Arrow(leftRead, equality[1], false));
        }
      }
      case RIGHT -> {
        for (Arrow arrow : arrows(join.getRight())) {
          result.add(shifted(arrow, leftCount));
        }
        result.addAll(survivingNullExtension(arrows(join.getLeft()), join.getLeft()));
        for (int[] equality : equalities) {
          result.add(new Arrow(rightRead, equality[0], false));
        }
      }
      case SEMI, ANTI -> result.addAll(arrows(join.getLeft()));
      default -> {
        // A full join decides nothing.
      }
    }
    return result;
  }

  /**
   * The arrows of an outer join's NULL-extended side that its NULL rows cannot break: a copy, NULL
   * whenever its determinant is, and an arrow whose determinant the side never holds NULL in, so that
   * the NULL rows are a group of their own. Any other could see its determinant NULL beside a value on
   * one row and beside NULL on a NULL-extended one.
   */
  private static List<Arrow> survivingNullExtension(List<Arrow> arrows, RelNode side) {
    var fields = side.getRowType().getFieldList();
    List<Arrow> result = new ArrayList<>();
    for (Arrow arrow : arrows) {
      if (arrow.copy()
          || arrow.determinant().stream().noneMatch(c -> fields.get(c).getType().isNullable())) {
        result.add(arrow);
      }
    }
    return result;
  }

  private static Arrow shifted(Arrow arrow, int by) {
    Set<Integer> determinant = new HashSet<>();
    for (int column : arrow.determinant()) {
      determinant.add(column + by);
    }
    return new Arrow(determinant, arrow.dependent() + by, arrow.copy());
  }
}
