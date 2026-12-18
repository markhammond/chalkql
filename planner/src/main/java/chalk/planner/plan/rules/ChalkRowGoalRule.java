package chalk.planner.plan.rules;

import chalk.planner.plan.IndexMatcher;
import chalk.planner.plan.PushdownPolicy;
import chalk.planner.plan.RowGoal;
import chalk.planner.plan.rel.ChalkFilter;
import chalk.planner.plan.rel.ChalkIndexLookup;
import chalk.planner.plan.rel.ChalkLimit;
import chalk.planner.plan.rel.ChalkProject;
import chalk.planner.plan.rel.ChalkTableScan;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.plan.RelOptRule;
import org.apache.calcite.plan.RelOptRuleCall;
import org.apache.calcite.plan.RelRule;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.metadata.RelMetadataQuery;
import org.apache.calcite.rex.RexNode;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * D276 — the goaled alternative ({@code docs/design/46-row-goals.md} §2.1).
 *
 * <p>A {@code ChalkLimit} <b>with a fetch</b> over a chain of at most one {@link ChalkProject} and
 * one {@link ChalkFilter} down to a leaf registers the same chain over a <em>goaled copy of the
 * leaf</em>: the same rows, estimated and costed for the ones the limit will actually pull. The goal
 * travels down the chain
 *
 * <pre>
 *   at the limit    offset + fetch, saturating
 *   through Project unchanged            (a projection neither filters nor expands)
 *   through Filter  ceil(goal / sel)     sel from the leaf's own statistics
 *   at the leaf     min(goal, the leaf's own row estimate)
 * </pre>
 *
 * <p>and only the new {@code ChalkLimit} is registered as equivalent to the matched one, so the
 * goaled leaf lands in a set of its own and is reachable only under the limit that asked for it. The
 * rule declines a leaf that already carries a goal, which is what stops it firing on its own output,
 * and a limit with an offset and no fetch, which bounds nothing.
 *
 * <p>Nothing else ever receives a goal. A {@code ChalkTopN}, a {@code ChalkSort}, an aggregate, a
 * join, a window and a set operation consume their input whole or reshape it, so a goal above them
 * says nothing about the leaf below — and the operand shapes here are precisely the list of chains
 * that can produce the first N useful rows without consuming their input.
 *
 * <p>Gated by {@code policy.allowsIndexLookup()}, the gate the index rules use, so a plan at {@code
 * PUSHDOWN_LEVEL_NONE} — the reference executor's — carries no goal at all.
 */
public final class ChalkRowGoalRule extends RelRule<ChalkRuleConfig> {

  /** The nodes between the limit and the leaf, and where each sits in the operand tree. */
  private enum Chain {
    LEAF(-1, -1, 1),
    FILTER(-1, 1, 2),
    PROJECT(1, -1, 2),
    PROJECT_FILTER(1, 2, 3);

    private final int project;
    private final int filter;
    private final int leaf;

    Chain(int project, int filter, int leaf) {
      this.project = project;
      this.filter = filter;
      this.leaf = leaf;
    }
  }

  private final PushdownPolicy policy;
  private final Chain chain;

  private ChalkRowGoalRule(ChalkRuleConfig config, PushdownPolicy policy, Chain chain) {
    super(config);
    this.policy = policy;
    this.chain = chain;
  }

  /**
   * The eight shapes of §2.1: four chains over each of the two leaf kinds. Stated as eight operand
   * trees rather than as one rule that walks whatever it finds, because an operand tree is what
   * Volcano indexes its rule queue by — and because the list of shapes <em>is</em> the claim about
   * which descendants a goal may reach.
   */
  public static List<RelOptRule> rules(PushdownPolicy policy) {
    List<RelOptRule> rules = new ArrayList<>(8);
    for (Class<? extends RelNode> leaf : List.of(ChalkTableScan.class, ChalkIndexLookup.class)) {
      for (Chain chain : Chain.values()) {
        rules.add(rule(policy, chain, leaf));
      }
    }

    return rules;
  }

  private static RelOptRule rule(
      PushdownPolicy policy, Chain chain, Class<? extends RelNode> leaf) {
    ChalkRuleConfig config =
        ChalkRuleConfig.of(
            "ChalkRowGoalRule:" + chain + ":" + leaf.getSimpleName(),
            b -> operands(b, chain, leaf),
            c -> new ChalkRowGoalRule(c, policy, chain));
    return config.toRule();
  }

  private static RelRule.Done operands(
      RelRule.OperandBuilder b, Chain chain, Class<? extends RelNode> leaf) {
    return switch (chain) {
      case LEAF -> b.operand(ChalkLimit.class).oneInput(l -> l.operand(leaf).noInputs());
      case FILTER ->
          b.operand(ChalkLimit.class)
              .oneInput(
                  f ->
                      f.operand(ChalkFilter.class).oneInput(l -> l.operand(leaf).noInputs()));
      case PROJECT ->
          b.operand(ChalkLimit.class)
              .oneInput(
                  p ->
                      p.operand(ChalkProject.class).oneInput(l -> l.operand(leaf).noInputs()));
      case PROJECT_FILTER ->
          b.operand(ChalkLimit.class)
              .oneInput(
                  p ->
                      p.operand(ChalkProject.class)
                          .oneInput(
                              f ->
                                  f.operand(ChalkFilter.class)
                                      .oneInput(l -> l.operand(leaf).noInputs())));
    };
  }

  @Override
  public boolean matches(RelOptRuleCall call) {
    return policy.allowsIndexLookup();
  }

  @Override
  public void onMatch(RelOptRuleCall call) {
    ChalkLimit limit = call.rel(0);
    Long fetch = limit.fetchValue();
    Long offset = limit.offsetValue();
    if (fetch == null || offset == null) {
      // An offset with no fetch states no goal: nothing above bounds how far the input is read. A
      // parameterised bound nothing hinted says no more (D285): the goal would be a number the
      // planner invented, and a goal is a number a leaf is costed for. With a hint there is a
      // number, and the soft-goal contract of design 46 §1 is what makes taking it safe — a goal is
      // never a bound the leaf enforces, so a hint that turns out wrong costs a plan and not a row.
      return;
    }

    long goal = new RowGoal(offset, fetch).required();
    if (goal <= 0) {
      return;
    }

    RelNode leaf = call.rel(chain.leaf);
    if (rowGoalOf(leaf) > 0) {
      // Already goaled. Declining here is what stops the rule firing on its own output.
      return;
    }

    ChalkFilter filter = chain.filter < 0 ? null : call.rel(chain.filter);
    ChalkProject project = chain.project < 0 ? null : call.rel(chain.project);
    RelMetadataQuery mq = call.getMetadataQuery();

    // A projection neither filters nor expands, so the goal passes through it unchanged. A filter
    // does: to see `goal` rows above it, the leaf must be read for `goal / sel` of them. The
    // selectivity is asked of the leaf the operand matched — which *is* this filter's input, and
    // the node ChalkRelMetadata answers for with the table's own statistics rather than a guess
    // about a subset.
    if (filter != null) {
      // D393: over a lookup that starts at the cursor, the row comparison and its pins are what the
      // range already applies, so they cost nothing more above it; only the rest of the condition
      // filters what the lookup reads.
      RexNode filtering = beyondCursor(leaf, filter.getCondition());
      Double selectivity =
          filtering == null ? Double.valueOf(1.0) : mq.getSelectivity(leaf, filtering);
      if (selectivity == null || selectivity <= 0) {
        return;
      }

      Double share = filtering == null ? null : boundShare(leaf, filter.getCondition(), mq);
      Double leafRows = share == null ? null : mq.getRowCount(leaf);
      if (share == null || leafRows == null) {
        goal = inflate(goal, selectivity);
      } else {
        // The rows before the bound, all read and none kept, then the goal at the rest's selectivity.
        double skipped = leafRows * (1.0 - share);
        double read = skipped + Math.ceil(goal / Math.min(1.0, selectivity / share));
        goal = read >= Long.MAX_VALUE ? Long.MAX_VALUE : (long) Math.ceil(read);
      }
    }

    // The goal is capped at the leaf's own estimate (§2.1). A goal at or above it says nothing the
    // leaf did not already know, so the alternative is not offered at all rather than offered at
    // the same cost — two rels of equal cost would make which one is chosen a matter of iteration
    // order, and a plan digest has to be stable.
    Double leafRows = mq.getRowCount(leaf);
    if (leafRows == null || goal >= leafRows) {
      return;
    }

    RelNode goaled = withRowGoal(leaf, goal);
    if (filter != null) {
      goaled = ChalkFilter.create(goaled, filter.getCondition());
    }
    if (project != null) {
      goaled = ChalkProject.create(goaled, project.getProjects(), project.getRowType());
    }

    call.transformTo(ChalkLimit.create(goaled, limit.order(), limit.offset(), limit.fetch()));
  }

  /**
   * The part of {@code condition} that still filters what {@code leaf} reads: all of it, unless the
   * leaf is a lookup that starts at a keyset page's cursor (D393), whose lexicographic range applies
   * the row comparison and the pins before it — then the rest, or null when nothing is left.
   */
  private static @Nullable RexNode beyondCursor(RelNode leaf, RexNode condition) {
    if (!(leaf instanceof ChalkIndexLookup lookup)
        || lookup.ranges().stream().noneMatch(IndexMatcher.Range::lexicographic)) {
      return condition;
    }
    java.util.List<Integer> keyFields = new java.util.ArrayList<>();
    for (int column : lookup.index().getColumnsList()) {
      keyFields.add(lookup.projection().indexOf(column));
    }
    chalk.planner.plan.LexicographicRanges.Match match =
        chalk.planner.plan.LexicographicRanges.match(
            condition, keyFields, ChalkIndexLookupRule.descending(lookup.index()), lookup.getRowType());
    if (match == null) {
      return condition;
    }
    java.util.List<RexNode> rest = chalk.planner.plan.LexicographicRanges.remainder(condition, match);
    return rest.isEmpty()
        ? null
        : org.apache.calcite.rex.RexUtil.composeConjunction(lookup.getCluster().getRexBuilder(), rest);
  }

  /**
   * The share of the leaf's rows past a bound the filter puts on the key the leaf is read in, from
   * the side the read starts on (F363, D390), or null if there is none.
   *
   * <p>{@code goal / sel} assumes the rows the filter keeps are spread through the read. They are not
   * when the filter bounds the leading key from the side the read starts: every row before the bound
   * comes first, and none of them is kept. An ordered read from the start of an index, for keyset
   * paging written {@code (a, b) > (?, ?) ORDER BY a, b LIMIT n}, then reads all of them, where a
   * lookup seeking the bound reads none; costed as spread, the two looked alike. A comparison of the
   * key with a value that reads no column is such a bound, and so is a row comparison whose first
   * value is the key ({@code a >= x} for {@code (a, b) > (x, y)}). A leaf read in no order, or a
   * lookup that already seeks a bound on that side, has none to skip.
   */
  private static @Nullable Double boundShare(RelNode leaf, RexNode condition, RelMetadataQuery mq) {
    com.google.common.collect.ImmutableList<org.apache.calcite.rel.RelCollation> collations =
        mq.collations(leaf);
    if (collations == null) {
      return null;
    }
    org.apache.calcite.rel.RelFieldCollation first = null;
    for (org.apache.calcite.rel.RelCollation collation : collations) {
      if (!collation.getFieldCollations().isEmpty()) {
        first = collation.getFieldCollations().get(0);
        break;
      }
    }
    if (first == null) {
      return null;
    }
    boolean ascending = !first.getDirection().isDescending();
    if (leaf instanceof ChalkIndexLookup lookup) {
      for (IndexMatcher.Range range : lookup.ranges()) {
        if (!(ascending ? range.lower() : range.upper()).isEmpty()) {
          return null;
        }
      }
    }

    org.apache.calcite.rex.RexBuilder rex = leaf.getCluster().getRexBuilder();
    Double share = null;
    for (RexNode conjunct : org.apache.calcite.plan.RelOptUtil.conjunctions(condition)) {
      RexNode bound = boundOn(conjunct, first.getFieldIndex(), ascending, rex);
      if (bound == null) {
        continue;
      }
      Double selectivity = mq.getSelectivity(leaf, bound);
      if (selectivity != null && selectivity > 0 && selectivity < 1 && (share == null || selectivity < share)) {
        share = selectivity;
      }
    }
    return share;
  }

  /** The bound this conjunct puts on {@code field} from the side a read in that direction starts. */
  private static @Nullable RexNode boundOn(
      RexNode conjunct, int field, boolean ascending, org.apache.calcite.rex.RexBuilder rex) {
    if (chalk.planner.plan.RowComparisons.is(conjunct)) {
      org.apache.calcite.rex.RexCall rows = (org.apache.calcite.rex.RexCall) conjunct;
      RexNode key = chalk.planner.plan.RowComparisons.left(rows).get(0);
      return key instanceof org.apache.calcite.rex.RexInputRef ref
              && ref.getIndex() == field
              && startsAt(rows.getKind(), ascending)
          ? chalk.planner.plan.RowComparisons.leadingBound(rex, rows)
          : null;
    }
    if (!(conjunct instanceof org.apache.calcite.rex.RexCall call) || call.getOperands().size() != 2) {
      return null;
    }
    RexNode left = call.getOperands().get(0);
    RexNode right = call.getOperands().get(1);
    org.apache.calcite.sql.SqlKind kind = call.getKind();
    if (!(left instanceof org.apache.calcite.rex.RexInputRef)) {
      RexNode swap = left;
      left = right;
      right = swap;
      kind = kind.reverse();
    }
    return left instanceof org.apache.calcite.rex.RexInputRef ref
            && ref.getIndex() == field
            && !org.apache.calcite.rex.RexUtil.containsInputRef(right)
            && startsAt(kind, ascending)
        ? conjunct
        : null;
  }

  /** Whether a comparison of this kind bounds a key from the side a read in this direction starts. */
  private static boolean startsAt(org.apache.calcite.sql.SqlKind kind, boolean ascending) {
    return switch (kind) {
      case GREATER_THAN, GREATER_THAN_OR_EQUAL -> ascending;
      case LESS_THAN, LESS_THAN_OR_EQUAL -> !ascending;
      default -> false;
    };
  }

  /** {@code ceil(goal / selectivity)}, saturating: a tiny selectivity must not wrap the goal. */
  private static long inflate(long goal, double selectivity) {
    double inflated = Math.ceil(goal / selectivity);
    return inflated >= Long.MAX_VALUE ? Long.MAX_VALUE : (long) inflated;
  }

  private static long rowGoalOf(RelNode leaf) {
    if (leaf instanceof ChalkTableScan scan) {
      return scan.rowGoal();
    }

    return ((ChalkIndexLookup) leaf).rowGoal();
  }

  private static RelNode withRowGoal(RelNode leaf, long goal) {
    if (leaf instanceof ChalkTableScan scan) {
      return scan.withRowGoal(goal);
    }

    return ((ChalkIndexLookup) leaf).withRowGoal(goal);
  }
}
