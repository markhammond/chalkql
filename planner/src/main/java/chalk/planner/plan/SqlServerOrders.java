package chalk.planner.plan;

import chalk.planner.ErrorCode;
import chalk.planner.UnsupportedFeatureException;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.rel.RelCollation;
import org.apache.calcite.rel.RelCollations;
import org.apache.calcite.rel.RelFieldCollation;
import org.apache.calcite.rel.RelHomogeneousShuttle;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.RelRoot;
import org.apache.calcite.rel.core.Aggregate;
import org.apache.calcite.rel.core.AggregateCall;
import org.apache.calcite.rel.core.Sort;
import org.apache.calcite.rel.type.RelDataTypeField;
import org.apache.calcite.rex.RexFieldCollation;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.rex.RexSubQuery;
import org.apache.calcite.sql.SqlKind;

/**
 * The orders of a statement in SQL Server's SQL, with a key that is never NULL ordered as ChalkQL orders
 * it. {@link SqlServerForms} puts NULL before every value, and where no NULL can be that says nothing
 * about the rows; but a table's declared order and an index put it after, and a sort that asked for the
 * other place would read neither. A parser cannot tell the two keys apart, so it is done here, on the
 * converted tree, whose types can.
 */
final class SqlServerOrders {
  private SqlServerOrders() {}

  static RelRoot asDeclared(RelRoot root) {
    return root.withRel(root.rel.accept(new Rels()))
        .withCollation(asDeclared(root.collation, root.rel.getRowType().getFieldList()));
  }

  private static RelCollation asDeclared(RelCollation order, List<RelDataTypeField> fields) {
    List<RelFieldCollation> keys = new ArrayList<>();
    for (RelFieldCollation key : order.getFieldCollations()) {
      keys.add(
          fields.get(key.getFieldIndex()).getType().isNullable()
              ? key
              : key.withNullDirection(key.getDirection().defaultNullDirection()));
    }
    return keys.equals(order.getFieldCollations()) ? order : RelCollations.of(keys);
  }

  /** Every sort, and every window an expression has, a subquery's included. */
  private static final class Rels extends RelHomogeneousShuttle {
    private final Windows windows = new Windows(this);

    @Override
    public RelNode visit(RelNode other) {
      RelNode visited = super.visit(other).accept(windows);
      if (visited instanceof Aggregate aggregate) {
        return ordered(aggregate);
      }
      if (!(visited instanceof Sort sort)) {
        return visited;
      }
      RelCollation order = asDeclared(sort.getCollation(), sort.getInput().getRowType().getFieldList());
      return order == sort.getCollation()
          ? sort
          : sort.copy(sort.getTraitSet().replace(order), sort.getInput(), order, sort.offset, sort.fetch);
    }
  }

  /**
   * The aggregates that join texts in an order. The executors put a NULL key after every value whatever the
   * order says, so an order that wants it elsewhere is refused where its key can be NULL.
   */
  private static RelNode ordered(Aggregate aggregate) {
    List<RelDataTypeField> fields = aggregate.getInput().getRowType().getFieldList();
    List<AggregateCall> calls = new ArrayList<>();
    for (AggregateCall call : aggregate.getAggCallList()) {
      RelCollation order = asDeclared(call.collation, fields);
      for (RelFieldCollation key : order.getFieldCollations()) {
        if (key.nullDirection != key.getDirection().defaultNullDirection()) {
          throw new UnsupportedFeatureException(
              ErrorCode.UNSUPPORTED_FUNCTION,
              "STRING_AGG in an order with a key that can be NULL",
              "SQL Server puts NULL before every value there, and ChalkQL would put it after. Order by"
                  + " ISNULL(…), with a value for NULL that sorts where you want it.");
        }
      }
      calls.add(order == call.collation ? call : call.withCollation(order));
    }
    return calls.equals(aggregate.getAggCallList())
        ? aggregate
        : aggregate.copy(
            aggregate.getTraitSet(), aggregate.getInput(), aggregate.getGroupSet(), aggregate.getGroupSets(), calls);
  }

  private static final class Windows extends RexShuttle {
    private final Rels rels;

    Windows(Rels rels) {
      this.rels = rels;
    }

    @Override
    protected List<RexFieldCollation> visitFieldCollations(List<RexFieldCollation> keys, boolean[] update) {
      List<RexFieldCollation> declared = new ArrayList<>();
      for (RexFieldCollation key : super.visitFieldCollations(keys, update)) {
        if (key.left.getType().isNullable()
            || !(key.right.contains(SqlKind.NULLS_FIRST) || key.right.contains(SqlKind.NULLS_LAST))) {
          declared.add(key);
          continue;
        }
        if (update != null) {
          update[0] = true;
        }
        declared.add(
            new RexFieldCollation(
                key.left,
                key.right.contains(SqlKind.DESCENDING) ? java.util.Set.of(SqlKind.DESCENDING) : java.util.Set.of()));
      }
      return declared;
    }

    @Override
    public RexNode visitSubQuery(RexSubQuery subQuery) {
      RexSubQuery visited = (RexSubQuery) super.visitSubQuery(subQuery);
      RelNode rel = visited.rel.accept(rels);
      return rel == visited.rel ? visited : visited.clone(rel);
    }
  }
}
