package chalk.planner.plan.rules;

import chalk.ir.v1.Index;
import chalk.ir.v1.IndexKind;
import chalk.planner.plan.ChalkSelectivity;
import chalk.planner.plan.IndexMatcher;
import chalk.planner.plan.PushdownPolicy;
import chalk.planner.plan.rel.ChalkFilter;
import chalk.planner.plan.rel.ChalkIndexLookup;
import chalk.planner.plan.rel.ChalkTableScan;
import com.google.common.collect.ImmutableList;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.plan.RelOptRuleCall;
import org.apache.calcite.plan.RelRule;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexNode;

/**
 * {@code Filter(ChalkTableScan)} → {@code Filter(ChalkIndexLookup)}, or the lookup alone when the
 * index answers the whole condition (D38).
 *
 * <p>One alternative per index that matches anything, registered beside the scan; the scan is never
 * removed, so Volcano chooses by cost and a predicate that selects most of the table keeps its full
 * scan. That is the rev 3 criterion the corpus's 07/08 pair checks.
 */
public final class ChalkIndexLookupRule extends RelRule<ChalkRuleConfig> {
  private final PushdownPolicy policy;

  public ChalkIndexLookupRule(PushdownPolicy policy) {
    this(config(policy), policy);
  }

  private ChalkIndexLookupRule(ChalkRuleConfig config, PushdownPolicy policy) {
    super(config);
    this.policy = policy;
  }

  private static ChalkRuleConfig config(PushdownPolicy policy) {
    return ChalkRuleConfig.of(
        "ChalkIndexLookupRule",
        b ->
            b.operand(ChalkFilter.class)
                .oneInput(b1 -> b1.operand(ChalkTableScan.class).noInputs()),
        config -> new ChalkIndexLookupRule(config, policy));
  }

  @Override
  public boolean matches(RelOptRuleCall call) {
    return policy.allowsIndexLookup();
  }

  @Override
  public void onMatch(RelOptRuleCall call) {
    ChalkFilter filter = call.rel(0);
    ChalkTableScan scan = call.rel(1);

    // D276: a goaled scan belongs to one limit, and its goal was computed for a scan. Converting it
    // here would produce a lookup goaled by that number — which is the wrong number, because a
    // lookup consumes part of the condition the goal was inflated by — and would merge the goaled
    // chain's sets back into the plain ones. ChalkRowGoalRule offers the goaled lookup chains
    // itself, from the plain lookup this rule has already produced, so nothing is lost by
    // declining.
    if (scan.rowGoal() > 0) {
      return;
    }

    List<Index> indexes = scan.chalkTable().indexes();
    if (indexes.isEmpty()) {
      return;
    }

    RexBuilder rexBuilder = scan.getCluster().getRexBuilder();
    List<Integer> projection = scan.projection();

    // F363, D390: a comparison of rows implies a bound on its first value, a >= x, which an index
    // on that value can seek to; the row comparison itself stays, and checks the rows the seek
    // reads. A bound no index consumes is taken back out of what is left over.
    List<RexNode> bounds =
        chalk.planner.plan.RowComparisons.leadingBounds(rexBuilder, filter.getCondition());
    RexNode condition =
        bounds.isEmpty()
            ? filter.getCondition()
            : org.apache.calcite.rex.RexUtil.composeConjunction(
                rexBuilder,
                com.google.common.collect.ImmutableList.<RexNode>builder()
                    .add(filter.getCondition())
                    .addAll(bounds)
                    .build());

    for (Index index : indexes) {
      // The condition is written against the scan's row, so the key has to be stated in the same
      // terms. A key column the scan does not project truncates the usable key (-1).
      List<Integer> keyFields = new ArrayList<>(index.getColumnsCount());
      for (int column : index.getColumnsList()) {
        keyFields.add(projection.indexOf(column));
      }

      // D393: an index searched from a whole key seeks a keyset page's cursor itself. Offered
      // beside the lookup below, not instead of it; the row comparison stays above, unconsumed.
      offerLexicographic(call, filter, scan, index, keyFields, rexBuilder);

      IndexMatcher.Result result =
          IndexMatcher.split(
              condition,
              keyFields,
              scan.getRowType(),
              shape(index.getKind()),
              rexBuilder,
              descending(index));
      if (!result.matched()) {
        continue;
      }

      RexNode consumed = consumed(condition, result.residual(), rexBuilder);
      ChalkSelectivity.Estimate selectivity =
          ChalkSelectivity.of(
              consumed,
              scan.chalkTable(),
              projection,
              scan.getCluster());

      ImmutableList<IndexMatcher.Range> ranges = ImmutableList.copyOf(result.ranges());
      RexNode residual =
          result.residual() == null || bounds.isEmpty()
              ? result.residual()
              : chalk.planner.plan.RowComparisons.without(rexBuilder, result.residual(), bounds);
      // D314: a parameter LIKE the ranges cover only the literal start of, re-checked by the lookup
      // itself rather than by a Filter above it. The selectivity above already counts it: it is
      // consumed, not residual.
      RexNode recheck = result.lookupResidual();

      ChalkIndexLookup lookup =
          ChalkIndexLookup.create(scan, index, ranges, selectivity, false, recheck, consumed);
      offer(call, residual == null ? lookup : ChalkFilter.create(lookup, residual));

      // D283: the same rows in the reverse of the index's key order, offered beside the forward
      // lookup where the index's declared reversal admits these ranges' shape. Same cost; Volcano
      // takes it only when a parent wants that order.
      if (ChalkIndexLookup.canReverse(index, ranges)) {
        ChalkIndexLookup backwards =
            ChalkIndexLookup.create(scan, index, ranges, selectivity, true, recheck, consumed);
        offer(call, residual == null ? backwards : ChalkFilter.create(backwards, residual));
      }
    }
  }

  /**
   * The lookup that starts at a keyset page's cursor (D393, design 90): one lexicographic range from
   * the filter's row comparison and the pins before it, with the whole condition kept as the filter
   * above, so the range only has to hold every row the condition wants. Offered where the index
   * declares it can be searched from a whole key, and read backwards beside it where the index's
   * reversal admits the range.
   */
  private static void offerLexicographic(
      RelOptRuleCall call,
      ChalkFilter filter,
      ChalkTableScan scan,
      Index index,
      List<Integer> keyFields,
      RexBuilder rexBuilder) {
    if (!index.getLexicographicRanges()
        || (index.getKind() != IndexKind.INDEX_KIND_ORDERED
            && index.getKind() != IndexKind.INDEX_KIND_CLUSTERED)) {
      return;
    }
    chalk.planner.plan.LexicographicRanges.Match match =
        chalk.planner.plan.LexicographicRanges.match(
            filter.getCondition(), keyFields, descending(index), scan.getRowType());
    if (match == null) {
      return;
    }

    ChalkSelectivity.Estimate selectivity =
        ChalkSelectivity.of(
            org.apache.calcite.rex.RexUtil.composeConjunction(rexBuilder, match.used()),
            scan.chalkTable(),
            scan.projection(),
            scan.getCluster());
    // The range may hold rows the condition doesn't want, so the lookup says nothing of them.
    ImmutableList<IndexMatcher.Range> ranges = ImmutableList.of(match.range());
    offer(
        call,
        ChalkFilter.create(
            ChalkIndexLookup.create(scan, index, ranges, selectivity, false, null, null),
            filter.getCondition()));
    if (ChalkIndexLookup.canReverse(index, ranges)) {
      offer(
          call,
          ChalkFilter.create(
              ChalkIndexLookup.create(scan, index, ranges, selectivity, true, null, null),
              filter.getCondition()));
    }
  }

  /**
   * Registers {@code rel}, and once more under each ordering it claims when it claims several.
   *
   * <p>Volcano files a rel whose trait set holds several orderings under the subset that requires
   * none ({@code RelTraitSet.simplify}), and a rule climbing from a rel to its parents finds only
   * the parents that subset satisfies. A limit asking for one of those orderings, registered before
   * the lookup — as it is, because the sort rule fires before this one — is then never matched above
   * it, and {@link ChalkRowGoalRule} never offers the lookup below it a goal: a lookup that pins a
   * leading key column, alone or with a filter left above, was costed as if it read its whole
   * range. A copy per ordering is filed under that ordering's subset, where the limit is its parent.
   *
   * <p>The copies cost the same, and the plan is the same whichever is chosen: the IR states a
   * node's orderings from its trait set and from its metadata, a lookup's metadata states every
   * ordering it delivers whatever its trait set holds ({@link ChalkIndexLookup#orderings}), and a
   * filter's states its input's.
   */
  private static void offer(RelOptRuleCall call, RelNode rel) {
    call.transformTo(rel);
    List<org.apache.calcite.rel.RelCollation> collations =
        rel.getTraitSet().getTraits(org.apache.calcite.rel.RelCollationTraitDef.INSTANCE);
    if (collations == null || collations.size() < 2) {
      return;
    }
    for (org.apache.calcite.rel.RelCollation collation : collations) {
      call.transformTo(rel.copy(rel.getTraitSet().replace(collation), rel.getInputs()));
    }
  }

  /**
   * What the index's kind lets it answer. A prefix index answers a {@code LIKE} prefix and nothing
   * else (D282); a hash index the whole key; everything else ranges.
   */
  private static IndexMatcher.Shape shape(IndexKind kind) {
    return switch (kind) {
      case INDEX_KIND_HASH -> IndexMatcher.Shape.EQUALITY;
      case INDEX_KIND_PREFIX -> IndexMatcher.Shape.PREFIX;
      default -> IndexMatcher.Shape.RANGES;
    };
  }

  /**
   * Which of the index's key columns read from the largest key down (D281). A range's bounds are
   * stated in the index's own key order, so a descending column swaps which comparison opens the
   * range; an index that declares no directions is ascending throughout.
   */
  static List<Boolean> descending(Index index) {
    if (index.getDirectionsCount() == 0) {
      return List.of();
    }

    List<Boolean> flags = new ArrayList<>(index.getDirectionsCount());
    for (chalk.ir.v1.SortDirection direction : index.getDirectionsList()) {
      flags.add(
          direction == chalk.ir.v1.SortDirection.SORT_DIRECTION_DESC_NULLS_FIRST
              || direction == chalk.ir.v1.SortDirection.SORT_DIRECTION_DESC_NULLS_LAST);
    }

    return flags;
  }

  /**
   * The part of the condition the ranges enforce, which is what the lookup's row count estimates and
   * what its rows are known to satisfy.
   * Stated as "the whole condition unless the residual is the whole condition" rather than rebuilt
   * from the ranges: the ranges hold bounds, and selectivity is a question about predicates.
   */
  private static RexNode consumed(RexNode condition, RexNode residual, RexBuilder rexBuilder) {
    if (residual == null) {
      return condition;
    }

    List<RexNode> conjuncts =
        new ArrayList<>(org.apache.calcite.plan.RelOptUtil.conjunctions(
            org.apache.calcite.rex.RexUtil.expandSearch(rexBuilder, null, condition)));
    conjuncts.removeAll(org.apache.calcite.plan.RelOptUtil.conjunctions(residual));
    return conjuncts.isEmpty()
        ? rexBuilder.makeLiteral(true)
        : org.apache.calcite.rex.RexUtil.composeConjunction(rexBuilder, conjuncts);
  }
}
