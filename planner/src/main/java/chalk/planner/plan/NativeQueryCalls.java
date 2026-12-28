package chalk.planner.plan;

import chalk.ir.v1.NativeQueryValue;
import chalk.planner.ErrorCode;
import chalk.planner.InvalidArgumentException;
import chalk.planner.UnsupportedFeatureException;
import chalk.planner.catalog.ChalkTable;
import chalk.planner.catalog.UserFunction;
import chalk.planner.entitlement.BoundContext;
import chalk.planner.entitlement.PolicyException;
import chalk.planner.plan.rel.CalledRelOptTable;
import java.util.ArrayList;
import java.util.List;
import java.util.stream.Collectors;
import org.apache.calcite.plan.RelOptTable;
import org.apache.calcite.prepare.Prepare;
import org.apache.calcite.rel.RelHomogeneousShuttle;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.core.TableFunctionScan;
import org.apache.calcite.rel.core.TableScan;
import org.apache.calcite.rel.logical.LogicalTableScan;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexCorrelVariable;
import org.apache.calcite.rex.RexInputRef;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexOver;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.rex.RexSubQuery;
import org.apache.calcite.rex.RexVisitorImpl;
import org.apache.calcite.sql.SqlKind;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * Calls of native queries that take arguments.
 *
 * <p>A statement calls one as a table function, which is how its arguments are checked and given
 * their types. It is a table all the same, with a policy of its own, and the policy step reads
 * scans. So each call becomes a scan of the query before that step, or its policy would be passed
 * over.
 */
public final class NativeQueryCalls {
  private NativeQueryCalls() {}

  /** {@code rel} with every call a scan, and with a query that takes arguments read only so. */
  public static RelNode asScans(RelNode rel, Prepare.CatalogReader reader) {
    return rel.accept(new Rels(reader));
  }

  private static final class Rels extends RelHomogeneousShuttle {
    private final Prepare.CatalogReader reader;

    /** Each call's arguments, at the call's number. */
    private final List<List<Object>> calls = new ArrayList<>();

    private final RexShuttle expressions =
        new RexShuttle() {
          @Override
          public RexNode visitSubQuery(RexSubQuery subQuery) {
            RexSubQuery visited = (RexSubQuery) super.visitSubQuery(subQuery);
            RelNode rel = visited.rel.accept(Rels.this);
            return rel == visited.rel ? visited : visited.clone(rel);
          }
        };

    Rels(Prepare.CatalogReader reader) {
      this.reader = reader;
    }

    @Override
    public RelNode visit(RelNode other) {
      if (other instanceof TableFunctionScan scan && called(scan) != null) {
        return scan(scan);
      }
      if (other instanceof TableScan scan) {
        ChalkTable table = parametrised(scan.getTable());
        if (table != null && CalledRelOptTable.argumentsOf(scan.getTable()) == null) {
          throw new InvalidArgumentException(
              ErrorCode.INVALID_FUNCTION,
              "'" + nameOf(table) + "' is a native query that takes arguments, and this statement "
                  + "reads it without any. Call it: FROM " + nameOf(table) + "("
                  + table.nativeQuery().getParametersList().stream()
                      .map(parameter -> "@" + parameter.getName())
                      .collect(Collectors.joining(", "))
                  + ").");
        }
        return scan;
      }
      return super.visit(other).accept(expressions);
    }

    private RelNode scan(TableFunctionScan scan) {
      UserFunction query = called(scan);
      List<RexNode> arguments = new ArrayList<>();
      for (RexNode argument : ((RexCall) scan.getCall()).getOperands()) {
        requireValue(query, arguments.size(), argument);
        // The validator casts a parameter to the declared type, which it then takes as its own.
        arguments.add(
            argument.isA(SqlKind.CAST)
                    && ((RexCall) argument).getOperands().get(0).getType().equals(argument.getType())
                ? ((RexCall) argument).getOperands().get(0)
                : argument);
      }
      RelOptTable table = reader.getTableForMember(List.of(query.schemaName(), query.name()));
      if (table == null) {
        throw new IllegalStateException("no table for the native query " + query.qualifiedName());
      }
      List<Object> call = List.of(query.qualifiedName(), arguments);
      int number = calls.indexOf(call);
      if (number < 0) {
        number = calls.size();
        calls.add(call);
      }
      return LogicalTableScan.create(
          scan.getCluster(), CalledRelOptTable.of(table, number, arguments), List.of());
    }
  }

  /** The native query a table function's scan calls, or null where it calls something else. */
  public static @Nullable UserFunction called(TableFunctionScan scan) {
    return scan.getCall() instanceof RexCall call
            && call.getOperator() instanceof UserOperators.NativeQueryCall query
        ? query.declaration()
        : null;
  }

  /**
   * Refuses an argument that isn't a value: the query is sent once, before any row is read, so
   * nothing a row holds can be passed to it.
   */
  private static void requireValue(UserFunction query, int parameter, RexNode argument) {
    argument.accept(
        new RexVisitorImpl<Void>(true) {
          @Override
          public Void visitInputRef(RexInputRef ref) {
            throw refuse();
          }

          @Override
          public Void visitCorrelVariable(RexCorrelVariable variable) {
            throw refuse();
          }

          @Override
          public Void visitSubQuery(RexSubQuery subQuery) {
            throw refuse();
          }

          @Override
          public Void visitOver(RexOver over) {
            throw refuse();
          }

          private UnsupportedFeatureException refuse() {
            return new UnsupportedFeatureException(
                ErrorCode.INVALID_FUNCTION,
                "a column or a sub-query as '" + query.parameters().get(parameter).getName() + "' of "
                    + query.qualifiedName(),
                "It is a native query, sent once with the values it is called with. Pass a constant, a "
                    + "parameter, or an expression over them, and join its rows on the rest.");
          }
        });
  }

  /**
   * What the policy step can leave that nothing after it can plan: a policy that reads a query that
   * takes arguments, and a value the request's context doesn't hold. A statement prepared without a
   * value is never given it later, so it is refused here rather than when it runs.
   */
  public static void check(RelNode rel, BoundContext context) {
    if (rel instanceof TableScan scan) {
      ChalkTable table = scan.getTable().unwrap(ChalkTable.class);
      if (table != null && table.nativeQuery() != null) {
        if (parametrised(scan.getTable()) != null
            && CalledRelOptTable.argumentsOf(scan.getTable()) == null) {
          throw new PolicyException(
              ErrorCode.INVALID_ENTITLEMENT,
              "a policy reads '" + nameOf(table) + "', which is a native query that takes arguments, "
                  + "and a policy has none to pass.");
        }
        for (NativeQueryValue value : table.nativeQuery().getValuesList()) {
          requireBound(table, value, context);
        }
      }
    }
    for (RelNode input : rel.getInputs()) {
      check(input, context);
    }
    rel.accept(
        new RexShuttle() {
          @Override
          public RexNode visitSubQuery(RexSubQuery subQuery) {
            check(subQuery.rel, context);
            return super.visitSubQuery(subQuery);
          }
        });
  }

  private static void requireBound(ChalkTable table, NativeQueryValue value, BoundContext context) {
    boolean list = value.getKindCase() == NativeQueryValue.KindCase.CONTEXT_LIST;
    String name = list ? value.getContextList() : value.getContextScalar();
    if (name.isEmpty()) {
      return;
    }
    String reads = "native query '" + nameOf(table) + "' reads @ctx." + name;
    if (!context.isBound(name)) {
      throw new InvalidArgumentException(
          ErrorCode.CONTEXT_REQUIRED,
          reads + ", and this statement was prepared with "
              + (context.isEmpty() ? "no context" : "a context that doesn't bind it")
              + ". Prepare it with a context that does.");
    }
    BoundContext.Relation relation = context.relation(name);
    if (list == (relation == null)
        || (relation != null && (!relation.isList() || relation.columnCount() != 1))) {
      throw new InvalidArgumentException(
          ErrorCode.INVALID_CONTEXT,
          reads + (list ? " as a list of one column" : " as a single value")
              + ", and the context binds it as "
              + (relation == null
                  ? "a single value"
                  : (relation.isList() ? "a list" : "a relation")
                      + " of " + relation.columnCount() + " column(s)")
              + ".");
    }
  }

  /** The native query that takes arguments behind {@code table}, or null. */
  private static @Nullable ChalkTable parametrised(@Nullable RelOptTable table) {
    ChalkTable chalk = table == null ? null : table.unwrap(ChalkTable.class);
    return chalk != null
            && chalk.nativeQuery() != null
            && chalk.nativeQuery().getParametersCount() > 0
        ? chalk
        : null;
  }

  private static String nameOf(ChalkTable table) {
    return table.schemaName() + "." + table.tableName();
  }
}
