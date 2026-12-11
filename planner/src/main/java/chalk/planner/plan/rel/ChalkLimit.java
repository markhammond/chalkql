package chalk.planner.plan.rel;

import chalk.planner.plan.ChalkConvention;
import com.google.common.collect.ImmutableList;
import java.util.List;
import org.apache.calcite.plan.DeriveMode;
import org.apache.calcite.plan.RelOptCluster;
import org.apache.calcite.plan.RelOptCost;
import org.apache.calcite.plan.RelOptPlanner;
import org.apache.calcite.plan.RelTraitSet;
import org.apache.calcite.rel.RelCollation;
import org.apache.calcite.rel.RelCollationTraitDef;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.RelWriter;
import org.apache.calcite.rel.SingleRel;
import org.apache.calcite.rel.metadata.RelMdCollation;
import org.apache.calcite.rel.metadata.RelMetadataQuery;
import org.apache.calcite.rex.RexDynamicParam;
import org.apache.calcite.rex.RexLiteral;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.util.Pair;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * Skip {@code offset} rows then emit at most {@code fetch}. Maps to the IR's {@code Fetch}.
 *
 * <p>{@code order} is the {@code ORDER BY} whose first rows it keeps, which its input already
 * delivers, and empty for a {@code LIMIT} the statement gave no order (design 73). It is written onto
 * the IR's {@code Fetch} for a reader that must know the rows were chosen by an order — a view — and
 * is the statement's, never the input's: a goaled scan's declared order is not an {@code ORDER BY}.
 *
 * <p>A {@link SingleRel} rather than a {@code Sort} with an empty collation, so that the input's
 * ordering survives in the trait set — the IR says {@code Fetch} preserves input order and
 * collations, and a {@code Sort} node would advertise "no ordering" instead.
 */
public final class ChalkLimit extends SingleRel implements ChalkRel {
  private final RelCollation order;
  private final @Nullable RexNode offset;
  private final @Nullable RexNode fetch;

  private ChalkLimit(
      RelOptCluster cluster,
      RelTraitSet traitSet,
      RelNode input,
      RelCollation order,
      @Nullable RexNode offset,
      @Nullable RexNode fetch) {
    super(cluster, traitSet, input);
    this.order = order;
    this.offset = offset;
    this.fetch = fetch;
  }

  public static ChalkLimit create(
      RelNode input, RelCollation order, @Nullable RexNode offset, @Nullable RexNode fetch) {
    RelOptCluster cluster = input.getCluster();
    RelMetadataQuery mq = cluster.getMetadataQuery();
    RelTraitSet traits =
        cluster
            .traitSetOf(ChalkConvention.LOCAL)
            .replaceIfs(RelCollationTraitDef.INSTANCE, () -> RelMdCollation.limit(mq, input));
    return new ChalkLimit(cluster, traits, input, order, offset, fetch);
  }

  /** The {@code ORDER BY} whose first rows this keeps; empty for a {@code LIMIT} with none. */
  public RelCollation order() {
    return order;
  }

  public @Nullable RexNode offset() {
    return offset;
  }

  public @Nullable RexNode fetch() {
    return fetch;
  }

  /**
   * How many rows this limit skips: the literal the statement wrote, the hint the request carried
   * for a parameterised one, or <b>null</b> for a parameterised offset nothing hinted — a number the
   * planner cannot see (D285).
   *
   * <p>No offset at all is zero and not null: "skip none" is known.
   */
  public @Nullable Long offsetValue() {
    // Boxed on both arms on purpose: a ternary mixing `long` and `Long` unboxes the whole
    // expression, and an unhinted parameterised offset answers null.
    return offset == null ? Long.valueOf(0L) : boundValue(offset, getCluster());
  }

  /**
   * The bound: the literal, the hint, or null — which here means either "no bound" or "a bound the
   * planner cannot see". Both are the same answer to every question this rel is asked, because an
   * unhinted parameterised bound bounds nothing an estimate may rely on.
   */
  public @Nullable Long fetchValue() {
    return fetch == null ? null : boundValue(fetch, getCluster());
  }

  /**
   * A bound's value: a literal's, a hinted parameter's, or null.
   *
   * <p>This is one of the three readers of {@link chalk.planner.plan.ParameterHints} (design 49 §3).
   * A hint moves a cost and never a row: the {@code RexNode} stays in the tree whatever it answers,
   * the IR carries the parameter, and the executor reads the value that is actually bound.
   */
  static @Nullable Long boundValue(RexNode bound, RelOptCluster cluster) {
    if (bound instanceof RexLiteral literal) {
      return RexLiteral.longValue(literal);
    }

    if (bound instanceof RexDynamicParam parameter) {
      return chalk.planner.plan.ParameterHints.of(cluster).boundAt(parameter.getIndex());
    }

    return null;
  }

  @Override
  public RelNode copy(RelTraitSet traitSet, List<RelNode> inputs) {
    return new ChalkLimit(getCluster(), traitSet, onlyInput(inputs), order, offset, fetch);
  }

  @Override
  public RelWriter explainTerms(RelWriter pw) {
    return super.explainTerms(pw)
        .itemIf("order", order, !order.getFieldCollations().isEmpty())
        .itemIf("offset", offset, offset != null)
        .itemIf("fetch", fetch, fetch != null);
  }

  /**
   * The input's rows, narrowed by whichever bounds the planner can see.
   *
   * <p>A parameterised bound with no hint is its input: it bounds nothing the planner can see, so
   * claiming it does would price a plan for rows nobody promised (D285, design 49 §4). A hinted one
   * is the hint, which is the whole of what a hint buys here.
   */
  @Override
  public double estimateRowCount(RelMetadataQuery mq) {
    double rows = mq.getRowCount(getInput());
    Long skip = offsetValue();
    Long limit = fetchValue();
    if (skip == null || (fetch != null && limit == null)) {
      return rows;
    }

    return limit == null ? Math.max(rows - skip, 0) : Math.min(rows, skip + limit);
  }

  @Override
  public @Nullable RelOptCost computeSelfCost(RelOptPlanner planner, RelMetadataQuery mq) {
    double rows = estimateRowCount(mq);
    return planner.getCostFactory().makeCost(rows, rows, 0);
  }

  /**
   * A parent's required ordering goes down only where it keeps this limit's rows (F315). Which rows
   * a limit keeps is decided by the order they arrive in, so its input must arrive in {@code order}:
   * a requirement {@code order} already satisfies asks the input for {@code order}, and one that
   * refines it (its keys first, then more) goes down as it is, since that is still {@code order}
   * with its ties broken. Any other is refused, and Volcano sorts above the limit instead. Passing
   * it regardless kept the first rows of the parent's order: {@code ORDER BY k FETCH FIRST 5} under
   * {@code ORDER BY k DESC} answered the last five. A limit the statement gave no order keeps any
   * rows, so every requirement goes down.
   */
  @Override
  public @Nullable Pair<RelTraitSet, List<RelTraitSet>> passThroughTraits(RelTraitSet required) {
    RelCollation wanted = required.getCollation();
    if (wanted == null || wanted.getFieldCollations().isEmpty()) {
      return null;
    }

    if (order.getFieldCollations().isEmpty() || wanted.satisfies(order)) {
      return passing(wanted);
    }

    return order.satisfies(wanted) ? passing(order) : null;
  }

  /**
   * A limit does <b>not</b> derive from its input, and this is not an optimisation left on the
   * table (F113).
   *
   * <p>Derivation registers a copy of this node, over a differently-ordered child, in the same
   * {@code RelSet}. For a {@code Filter} or a {@code Project} that is sound: swap the child for an
   * equivalent one in another order and the node still produces the same rows. For a limit it is
   * not: which rows come out is decided by the order they arrive in. A {@code ChalkLimit} that
   * {@link ChalkSortRule} put over an input converted to {@code (volume, symbol, ts)} means "the
   * first five by that order"; a derived twin over the plain scan means "the first five rows",
   * Volcano may satisfy the set's collation by sorting <em>above</em> it, and
   * {@code Sort(Limit(Scan))} is not {@code Limit(Sort(Scan))}.
   *
   * <p>It cost nothing while a top-N was mispriced at its output row count, because the top-N won
   * anyway; the moment {@code ChalkTopN} started costing its heap pass, the derived twin became the
   * cheapest plan in the set and the answers changed.
   *
   * <p>Pushing a requirement <em>down</em> stays where it is sound: {@link #passThroughTraits} sorts
   * the input, then takes the first n, for a requirement that keeps the limit's own order.
   */
  @Override
  public DeriveMode getDeriveMode() {
    return DeriveMode.PROHIBITED;
  }

  private Pair<RelTraitSet, List<RelTraitSet>> passing(RelCollation collation) {
    RelTraitSet traits = traitSet.replace(collation);
    return Pair.of(traits, ImmutableList.of(traits));
  }

  private static RelNode onlyInput(List<RelNode> inputs) {
    if (inputs.size() != 1) {
      throw new IllegalArgumentException("ChalkLimit takes exactly one input");
    }
    return inputs.get(0);
  }
}
