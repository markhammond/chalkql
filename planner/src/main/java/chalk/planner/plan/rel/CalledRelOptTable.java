package chalk.planner.plan.rel;

import chalk.planner.ReservedNames;
import com.google.common.collect.ImmutableList;
import java.util.List;
import org.apache.calcite.linq4j.tree.Expression;
import org.apache.calcite.plan.RelOptSchema;
import org.apache.calcite.plan.RelOptTable;
import org.apache.calcite.rel.RelCollation;
import org.apache.calcite.rel.RelDistribution;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.RelReferentialConstraint;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeField;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.schema.ColumnStrategy;
import org.apache.calcite.util.ImmutableBitSet;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * A native query as one call reads it: the table, and the arguments the statement passed. Every rel
 * made from the scan keeps the table it was made with, so the arguments reach the SQL sent to the
 * source without any rule knowing of them, as a policy's map does ({@link
 * chalk.planner.entitlement.EntitledRelOptTable}).
 */
public final class CalledRelOptTable implements RelOptTable {
  private final RelOptTable delegate;
  private final int call;
  private final ImmutableList<RexNode> arguments;

  private CalledRelOptTable(RelOptTable delegate, int call, ImmutableList<RexNode> arguments) {
    this.delegate = delegate;
    this.call = call;
    this.arguments = arguments;
  }

  /**
   * @param call the call's number in its statement; calls that pass the same arguments share one
   * @param arguments one per parameter of the query, over the statement's parameters alone
   */
  public static CalledRelOptTable of(RelOptTable delegate, int call, List<RexNode> arguments) {
    return new CalledRelOptTable(delegate, call, ImmutableList.copyOf(arguments));
  }

  /** The arguments {@code table} was called with, or null where it wasn't called. */
  public static @Nullable List<RexNode> argumentsOf(@Nullable RelOptTable table) {
    CalledRelOptTable called = table == null ? null : table.unwrap(CalledRelOptTable.class);
    return called == null ? null : called.arguments;
  }

  /**
   * The name a {@code FROM} finds {@code table} by. A policy is converted over the table it governs,
   * whichever call of it a statement makes.
   */
  public static List<String> declaredName(RelOptTable table) {
    CalledRelOptTable called = table.unwrap(CalledRelOptTable.class);
    return called == null ? table.getQualifiedName() : called.delegate.getQualifiedName();
  }

  /** The table's name after the call's number: two calls with different arguments are two tables. */
  @Override
  public List<String> getQualifiedName() {
    return ImmutableList.<String>builder()
        .add(ReservedNames.CALL + ":" + call)
        .addAll(delegate.getQualifiedName())
        .build();
  }

  @Override
  public double getRowCount() {
    return delegate.getRowCount();
  }

  @Override
  public RelDataType getRowType() {
    return delegate.getRowType();
  }

  @Override
  public @Nullable RelOptSchema getRelOptSchema() {
    return delegate.getRelOptSchema();
  }

  @Override
  public RelNode toRel(ToRelContext context) {
    return org.apache.calcite.rel.logical.LogicalTableScan.create(
        context.getCluster(), this, context.getTableHints());
  }

  @Override
  public @Nullable List<RelCollation> getCollationList() {
    return delegate.getCollationList();
  }

  @Override
  public @Nullable RelDistribution getDistribution() {
    return delegate.getDistribution();
  }

  @Override
  public boolean isKey(ImmutableBitSet columns) {
    return delegate.isKey(columns);
  }

  @Override
  public @Nullable List<ImmutableBitSet> getKeys() {
    return delegate.getKeys();
  }

  @Override
  public @Nullable List<RelReferentialConstraint> getReferentialConstraints() {
    return delegate.getReferentialConstraints();
  }

  @SuppressWarnings("rawtypes")
  @Override
  public @Nullable Expression getExpression(Class clazz) {
    return delegate.getExpression(clazz);
  }

  @Override
  public RelOptTable extend(List<RelDataTypeField> extendedFields) {
    return new CalledRelOptTable(delegate.extend(extendedFields), call, arguments);
  }

  @Override
  public List<ColumnStrategy> getColumnStrategies() {
    return delegate.getColumnStrategies();
  }

  @Override
  public <C> @Nullable C unwrap(Class<C> clazz) {
    return clazz.isInstance(this) ? clazz.cast(this) : delegate.unwrap(clazz);
  }
}
