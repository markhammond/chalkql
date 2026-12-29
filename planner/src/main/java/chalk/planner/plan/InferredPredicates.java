package chalk.planner.plan;

import java.util.ArrayList;
import java.util.HashSet;
import java.util.IdentityHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import org.apache.calcite.plan.RelOptPredicateList;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.core.Join;
import org.apache.calcite.rel.core.RelFactories;
import org.apache.calcite.rel.metadata.RelMetadataQuery;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexInputRef;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.tools.RelBuilder;

/**
 * What one side of a join must satisfy, put on the other side too: {@code a.k = b.k} and
 * {@code a.k = 1} make {@code b.k = 1}, so the scan of {@code b} reads one key and not the table.
 *
 * <p>Calcite has a rule for it, {@code JOIN_PUSH_TRANSITIVE_PREDICATES}, and this asks the same
 * metadata. The rule runs until it has nothing to add, and there are statements for which it always
 * has (F562): {@code a.k LIKE 'a%'}, where {@code b.k} may be null and {@code a.k} may not. The
 * condition it copies to {@code b} and back is the one {@code a} has, but typed as one that may be
 * null, so it is not equal to it, and is added again. One planning worker was then busy until the
 * process was killed.
 *
 * <p>So this visits each join once, from the leaves up, which is all that is of use: a condition put
 * on a side is seen by the joins above it, and not by the ones below. And it adds no condition that
 * the side already has but for whether it may be null.
 *
 * <p>It runs after {@link RuleSets#hep} has finished, and not among those rules, because one of them
 * takes away a condition that it can prove, and the two would undo each other for ever (F66). What it
 * infers still reaches the leaves: {@link RuleSets#afterDecorrelation} pushes and merges filters.
 */
final class InferredPredicates {
  private final RelMetadataQuery mq;
  private final RelBuilder builder;
  private final RexShuttle nullable;

  /** A relation read in two places is one relation, and stays one. */
  private final Map<RelNode, RelNode> visited = new IdentityHashMap<>();

  private InferredPredicates(RelNode root) {
    this.mq = root.getCluster().getMetadataQuery();
    this.builder = RelFactories.LOGICAL_BUILDER.create(root.getCluster(), null);
    this.nullable = new Nullable(root.getCluster().getTypeFactory());
  }

  static RelNode infer(RelNode root) {
    return new InferredPredicates(root).visit(root);
  }

  private RelNode visit(RelNode rel) {
    RelNode done = visited.get(rel);
    if (done != null) {
      return done;
    }

    List<RelNode> inputs = new ArrayList<>(rel.getInputs().size());
    for (RelNode input : rel.getInputs()) {
      inputs.add(visit(input));
    }

    done = inputs.equals(rel.getInputs()) ? rel : rel.copy(rel.getTraitSet(), inputs);
    if (done instanceof Join join) {
      done = infer(join);
    }
    visited.put(rel, done);
    return done;
  }

  private RelNode infer(Join join) {
    RelOptPredicateList inferred = mq.getPulledUpPredicates(join);
    RelNode left = with(join.getLeft(), inferred.leftInferredPredicates);
    RelNode right = with(join.getRight(), inferred.rightInferredPredicates);
    return left == join.getLeft() && right == join.getRight()
        ? join
        : join.copy(
            join.getTraitSet(), join.getCondition(), left, right, join.getJoinType(), join.isSemiJoinDone());
  }

  /** {@code side}, filtered by those of {@code inferred} that it doesn't already satisfy. */
  private RelNode with(RelNode side, List<RexNode> inferred) {
    if (inferred.isEmpty()) {
      return side;
    }

    Set<RexNode> known = new HashSet<>();
    for (RexNode predicate : mq.getPulledUpPredicates(side).pulledUpPredicates) {
      known.add(predicate.accept(nullable));
    }

    List<RexNode> added = new ArrayList<>(inferred.size());
    for (RexNode predicate : inferred) {
      if (known.add(predicate.accept(nullable))) {
        added.add(predicate);
      }
    }
    return added.isEmpty() ? side : builder.push(side).filter(added).build();
  }

  /** An expression with every part of it one that may be null, to compare it with another by. */
  private static final class Nullable extends RexShuttle {
    private final RelDataTypeFactory types;

    Nullable(RelDataTypeFactory types) {
      this.types = types;
    }

    @Override
    public RexNode visitInputRef(RexInputRef ref) {
      return new RexInputRef(ref.getIndex(), nullable(ref.getType()));
    }

    @Override
    public RexNode visitCall(RexCall call) {
      // An OVER and a sub-query are calls of their own classes, and hold what a clone would lose.
      return call.getClass() == RexCall.class
          ? call.clone(nullable(call.getType()), visitList(call.getOperands(), new boolean[1]))
          : call;
    }

    private RelDataType nullable(RelDataType type) {
      return types.createTypeWithNullability(type, true);
    }
  }
}
