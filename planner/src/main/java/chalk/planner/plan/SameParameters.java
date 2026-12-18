package chalk.planner.plan;

import java.util.List;
import org.apache.calcite.rel.RelHomogeneousShuttle;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeField;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexDynamicParam;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.rex.RexSubQuery;

/**
 * A parameter the statement wrote more than once, planned as one parameter (F365).
 *
 * <p>The client renders an {@code @name} or {@code $n} as one {@code ?} for each place it is written,
 * and binds every one of them to the parameter's one value (D27); the request says which {@code ?}
 * each repeats. Planned as a parameter of its own, each was a value the planner could not know equal
 * to the others, so {@code a > @v OR (a = @v AND b > @w)} was not the row comparison it is, and
 * {@code tenant_id = @t AND (tenant_id, id) > (@t, @last)} did not drop its pinned pair. Each
 * repetition is written as the parameter it repeats, where both places gave it the same type: a
 * repetition of another type converts the same value differently, and stays a parameter of its own.
 * The statement keeps one {@code ?} for each place, and the plan one type for each, so binding is
 * unchanged; only the plan's expressions read the first.
 */
public final class SameParameters {

  private SameParameters() {}

  /**
   * {@code rel} with each repeated parameter written as the one it repeats, or {@code rel} itself
   * where nothing repeats.
   *
   * @param parameters the statement's parameter row type, one field for each {@code ?}
   * @param sameAs for each {@code ?}, the index of the first {@code ?} bound to the same value; empty
   *     where none is
   */
  public static RelNode unify(RelNode rel, RelDataType parameters, List<Integer> sameAs) {
    List<RelDataTypeField> fields = parameters.getFieldList();
    int[] target = new int[fields.size()];
    boolean repeats = false;
    for (int i = 0; i < target.length; i++) {
      target[i] = i;
      if (i >= sameAs.size()) {
        continue;
      }
      int first = sameAs.get(i);
      if (first >= 0 && first < i && fields.get(first).getType().equals(fields.get(i).getType())) {
        target[i] = target[first];
        repeats = true;
      }
    }
    if (!repeats) {
      return rel;
    }
    return rel.accept(new Rels(rel.getCluster().getRexBuilder(), target));
  }

  /** Every rel's expressions, subqueries' included. */
  private static final class Rels extends RelHomogeneousShuttle {
    private final Expressions expressions;

    Rels(RexBuilder rex, int[] target) {
      this.expressions = new Expressions(rex, target, this);
    }

    @Override
    public RelNode visit(RelNode other) {
      return super.visit(other).accept(expressions);
    }
  }

  private static final class Expressions extends RexShuttle {
    private final RexBuilder rex;
    private final int[] target;
    private final Rels rels;

    Expressions(RexBuilder rex, int[] target, Rels rels) {
      this.rex = rex;
      this.target = target;
      this.rels = rels;
    }

    @Override
    public RexNode visitDynamicParam(RexDynamicParam parameter) {
      int index = parameter.getIndex();
      if (parameter.getClass() != RexDynamicParam.class
          || index < 0
          || index >= target.length
          || target[index] == index) {
        return parameter;
      }
      return rex.makeDynamicParam(parameter.getType(), target[index]);
    }

    @Override
    public RexNode visitSubQuery(RexSubQuery subQuery) {
      RexSubQuery visited = (RexSubQuery) super.visitSubQuery(subQuery);
      RelNode rel = visited.rel.accept(rels);
      return rel == visited.rel ? visited : visited.clone(rel);
    }
  }
}
