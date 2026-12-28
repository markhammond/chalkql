package chalk.planner.ir;

import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rex.RexDynamicParam;

/**
 * The placeholder a native query's text has for a list of the request's context: {@code IN
 * (@ctx.desks)}. The executor writes one placeholder for each value the list has when the statement
 * runs, so the plan carries the list's name ({@code ContextList}). It stands in no tree, only in the
 * values sent with the query.
 */
public final class ContextListParam extends RexDynamicParam {
  private final String name;

  ContextListParam(RelDataType type, String name) {
    super(type, chalk.planner.entitlement.BoundParam.BASE);
    this.name = name;
    this.digest = "@ctx." + name;
  }

  /** The name the host bound the list under. */
  public String name() {
    return name;
  }
}
