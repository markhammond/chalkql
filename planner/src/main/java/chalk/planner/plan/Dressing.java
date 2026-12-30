package chalk.planner.plan;

import chalk.planner.ErrorCode;
import chalk.planner.UnsupportedFeatureException;
import chalk.planner.catalog.ChalkTable;
import chalk.planner.entitlement.RelRetyper;
import chalk.planner.plan.rel.CatalogPart;
import com.google.common.collect.ImmutableList;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import org.apache.calcite.plan.RelOptCluster;
import org.apache.calcite.plan.RelOptTable;
import org.apache.calcite.plan.ViewExpanders;
import org.apache.calcite.prepare.CalciteCatalogReader;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.core.Aggregate;
import org.apache.calcite.rel.core.Correlate;
import org.apache.calcite.rel.core.CorrelationId;
import org.apache.calcite.rel.core.Filter;
import org.apache.calcite.rel.core.Join;
import org.apache.calcite.rel.core.Project;
import org.apache.calcite.rel.core.SetOp;
import org.apache.calcite.rel.core.Sort;
import org.apache.calcite.rel.core.TableScan;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.rel.type.RelDataTypeField;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexCorrelVariable;
import org.apache.calcite.rex.RexFieldAccess;
import org.apache.calcite.rex.RexInputRef;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.rex.RexSubQuery;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.fun.SqlQuantifyOperator;
import org.apache.calcite.sql.type.SqlTypeUtil;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * A cut statement with some catalogs' bare tables replaced by the tables themselves, and every
 * expression above them typed again: a bare column is always nullable, the real one may not be.
 */
final class Dressing {
  private final @Nullable CalciteCatalogReader tables;
  private final Set<String> catalogs;
  private final RelOptCluster cluster;
  private final RexBuilder rex;
  private final RelDataTypeFactory types;

  /** The row each correlation variable in scope stands for, as it is now typed. */
  private final Map<CorrelationId, RelDataType> outer = new HashMap<>();

  private Dressing(
      RelOptCluster cluster, @Nullable CalciteCatalogReader tables, Set<String> catalogs) {
    this.cluster = cluster;
    this.tables = tables;
    this.catalogs = catalogs;
    this.rex = cluster.getRexBuilder();
    this.types = cluster.getTypeFactory();
  }

  /** {@code cut} over the real tables of {@code catalogs}, every other table left bare. */
  static RelNode of(RelNode cut, CalciteCatalogReader tables, Set<String> catalogs) {
    return new Dressing(cut.getCluster(), tables, catalogs).dress(cut);
  }

  /** {@code rel} over the tables it has, with every expression typed again. */
  static RelNode typed(RelNode rel) {
    return new Dressing(rel.getCluster(), null, Set.of()).dress(rel);
  }

  private RelNode dress(RelNode rel) {
    if (rel instanceof TableScan scan) {
      ChalkTable bare = scan.getTable().unwrap(ChalkTable.class);
      if (bare == null || !catalogs.contains(bare.catalogName())) {
        return scan;
      }
      RelOptTable table = tables.getTableForMember(scan.getTable().getQualifiedName());
      return table.toRel(ViewExpanders.simpleContext(cluster));
    }

    List<RelNode> inputs = new ArrayList<>();
    for (RelNode input : rel.getInputs()) {
      if (rel instanceof Correlate correlate && inputs.size() == 1) {
        outer.put(correlate.getCorrelationId(), inputs.get(0).getRowType());
      }
      inputs.add(dress(input));
    }
    if (!(rel instanceof Correlate) && !rel.getVariablesSet().isEmpty()) {
      RelDataType row = rowOver(inputs);
      rel.getVariablesSet().forEach(id -> outer.put(id, row));
    }
    if (!(rel instanceof Project
        || rel instanceof Filter
        || rel instanceof Join
        || rel instanceof Correlate
        || rel instanceof Aggregate
        || rel instanceof Sort
        || rel instanceof SetOp
        || rel instanceof CatalogPart)) {
      for (int i = 0; i < inputs.size(); i++) {
        if (inputs.get(i) != rel.getInput(i)) {
          throw new UnsupportedFeatureException(
              ErrorCode.UNSUPPORTED_SQL,
              rel.getRelTypeName() + " in a statement over more than one catalog",
              "Run it over one catalog and join its result, or put its sources in one catalog.");
        }
      }
      return rel;
    }
    return RelRetyper.rebuild(rel, inputs, new Retyper(RelRetyper.concatenatedFields(inputs)));
  }

  private RelDataType rowOver(List<RelNode> inputs) {
    if (inputs.size() == 1) {
      return inputs.get(0).getRowType();
    }
    RelDataTypeFactory.Builder row = types.builder();
    RelRetyper.concatenatedFields(inputs).forEach(row::add);
    return row.uniquify().build();
  }

  private final class Retyper extends RexShuttle {
    private final List<RelDataTypeField> fields;

    Retyper(List<RelDataTypeField> fields) {
      this.fields = fields;
    }

    @Override
    public RexNode visitInputRef(RexInputRef ref) {
      RelDataType type = fields.get(ref.getIndex()).getType();
      return type == ref.getType() ? ref : rex.makeInputRef(type, ref.getIndex());
    }

    @Override
    public RexNode visitFieldAccess(RexFieldAccess access) {
      if (access.getReferenceExpr() instanceof RexCorrelVariable variable
          && outer.containsKey(variable.id)) {
        return rex.makeFieldAccess(
            rex.makeCorrel(outer.get(variable.id), variable.id), access.getField().getIndex());
      }
      return super.visitFieldAccess(access);
    }

    @Override
    public RexNode visitSubQuery(RexSubQuery subQuery) {
      RexSubQuery visited = (RexSubQuery) super.visitSubQuery(subQuery);
      RelNode rel = dress(visited.rel);
      ImmutableList<RexNode> operands = ImmutableList.copyOf(visited.getOperands());
      return switch (visited.getKind()) {
        case IN -> RexSubQuery.in(rel, operands);
        case EXISTS -> RexSubQuery.exists(rel);
        case SCALAR_QUERY -> RexSubQuery.scalar(rel);
        case SOME -> RexSubQuery.some(rel, operands, (SqlQuantifyOperator) visited.getOperator());
        default -> visited.clone(rel);
      };
    }

    @Override
    public RexNode visitCall(RexCall call) {
      RexNode visited = super.visitCall(call);
      if (visited == call || !(visited instanceof RexCall after)) {
        return visited;
      }
      RelDataType before = call.getType();
      boolean nullable;
      if (after.getKind() == SqlKind.CAST) {
        nullable = after.getOperands().get(0).getType().isNullable();
      } else {
        try {
          RelDataType derived = rex.deriveReturnType(after.getOperator(), after.getOperands());
          if (!SqlTypeUtil.equalSansNullability(types, derived, before)) {
            return visited;
          }
          nullable = derived.isNullable();
        } catch (RuntimeException | AssertionError underivable) {
          // The bare type stands: nullable, which is never wrong.
          return visited;
        }
      }
      return after.clone(types.createTypeWithNullability(before, nullable), after.getOperands());
    }
  }
}
