package chalk.planner.plan.rules;

import chalk.planner.ErrorCode;
import chalk.planner.UnsupportedFeatureException;
import chalk.planner.plan.ChalkOperatorTable;
import java.util.List;
import java.util.Set;
import org.apache.calcite.plan.RelOptRule;
import org.apache.calcite.plan.RelOptUtil;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.core.CorrelationId;
import org.apache.calcite.rel.core.Filter;
import org.apache.calcite.rel.core.JoinRelType;
import org.apache.calcite.rel.core.Project;
import org.apache.calcite.rel.metadata.RelMetadataQuery;
import org.apache.calcite.rel.rules.SubQueryRemoveRule;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexInputRef;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexSubQuery;
import org.apache.calcite.rex.RexUtil;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.type.SqlTypeUtil;
import org.apache.calcite.tools.RelBuilder;
import org.apache.calcite.util.ImmutableBitSet;

/**
 * Calcite's sub-query rule, with a sub-query that stands for one value read by ChalkQL's own rule:
 * {@code (SELECT name FROM customers c WHERE c.id = o.customer_id)}.
 *
 * <p>SQL gives NULL where the sub-query has no row, its value where it has one, and an error where it has
 * more. Calcite puts an aggregate over it that raises on a second row. Once the sub-query is a join, that
 * aggregate has a group for every value the inner table holds, so it raises for a group no row of the
 * statement asks for: one customer with two addresses failed a statement about another customer.
 *
 * <p>So the aggregate here never raises. It carries the group's least value and how many rows it has, both
 * of which a database can compute, and {@link ChalkOperatorTable#ONE_ROW} above the join gives the value,
 * and raises only for a row that reads a group of two or more. A branch of a {@code CASE} that is not
 * taken reads none.
 *
 * <p>A sub-query that has one row at most needs neither: one that a key pins, by constants or by the outer
 * row's values, is a plain left join. These rules run after the entitlement pass, so a key is unique here
 * only if it is unique in what the caller is shown.
 */
public final class OneValueSubQueryRule extends SubQueryRemoveRule {
  public static final RelOptRule FILTER = new OneValueSubQueryRule(Config.FILTER);
  public static final RelOptRule PROJECT = new OneValueSubQueryRule(Config.PROJECT);
  public static final RelOptRule JOIN = new OneValueSubQueryRule(Config.JOIN);

  private OneValueSubQueryRule(Config config) {
    super(config);
  }

  @Override
  protected RexNode apply(
      RexSubQuery subQuery,
      Set<CorrelationId> variables,
      RelOptUtil.Logic logic,
      RelBuilder builder,
      int inputCount,
      int offset,
      int index) {
    if (subQuery.getKind() != SqlKind.SCALAR_QUERY) {
      return super.apply(subQuery, variables, logic, builder, inputCount, offset, index);
    }
    builder.push(subQuery.rel);
    boolean one = hasOneRowAtMost(subQuery.rel, builder.getCluster().getMetadataQuery());
    if (!one) {
      if (!SqlTypeUtil.isAtomic(subQuery.getType())) {
        throw new UnsupportedFeatureException(
            ErrorCode.UNSUPPORTED_FUNCTION,
            "a subquery that stands for one value of type " + subQuery.getType(),
            "ChalkQL holds such a subquery to one row by its least value, which it does not take of this"
                + " type. Pin the subquery to one row by a key, or end it with LIMIT 1.");
      }
      builder.aggregate(
          builder.groupKey(), builder.min(builder.field(0)), builder.countStar(null));
    }
    builder.join(JoinRelType.LEFT, builder.literal(true), variables);
    RexNode value = field(builder, inputCount, offset);
    return one
        ? value
        : builder.call(ChalkOperatorTable.ONE_ROW, value, field(builder, inputCount, offset + 1));
  }

  /** The field at {@code offset} of the builder's last {@code inputCount} inputs, side by side. */
  private static RexNode field(RelBuilder builder, int inputCount, int offset) {
    int input = 0;
    int before = 0;
    while (offset - before >= builder.peek(inputCount, input).getRowType().getFieldCount()) {
      before += builder.peek(inputCount, input).getRowType().getFieldCount();
      input++;
    }
    return builder.field(inputCount, input, offset - before);
  }

  /** Whether {@code rel} has one row at most, whatever row of the outer query it is asked for. */
  private static boolean hasOneRowAtMost(RelNode rel, RelMetadataQuery mq) {
    if (Boolean.TRUE.equals(mq.areColumnsUnique(rel, ImmutableBitSet.of()))) {
      return true;
    }
    RelNode input = rel.stripped();
    if (input instanceof Project project) {
      return hasOneRowAtMost(project.getInput(), mq);
    }
    ImmutableBitSet.Builder pinned = ImmutableBitSet.builder();
    while (input instanceof Filter filter) {
      for (RexNode conjunct : RelOptUtil.conjunctions(filter.getCondition())) {
        if (conjunct instanceof RexCall equal && equal.getKind() == SqlKind.EQUALS) {
          pin(equal.getOperands(), pinned);
        }
      }
      input = filter.getInput().stripped();
    }
    // An equality keeps no row whose column is NULL, so a key that allows NULLs is as good.
    return !pinned.isEmpty() && Boolean.TRUE.equals(mq.areColumnsUnique(input, pinned.build(), true));
  }

  /** The column an equality holds to one value for the whole sub-query, if it does. */
  private static void pin(List<RexNode> sides, ImmutableBitSet.Builder pinned) {
    for (int side = 0; side < 2; side++) {
      if (sides.get(side) instanceof RexInputRef column && isOneValue(sides.get(1 - side))) {
        pinned.set(column.getIndex());
      }
    }
  }

  /** Whether {@code rex} is the same for every row of the sub-query, which a volatile function is not. */
  private static boolean isOneValue(RexNode rex) {
    return !RexUtil.containsInputRef(rex)
        && RexUtil.isDeterministic(rex)
        && RexUtil.SubQueryFinder.find(rex) == null;
  }
}
