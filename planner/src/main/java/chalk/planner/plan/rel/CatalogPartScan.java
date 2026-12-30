package chalk.planner.plan.rel;

import chalk.planner.plan.ChalkConvention;
import com.google.common.collect.ImmutableList;
import java.util.ArrayList;
import java.util.List;
import java.util.Set;
import org.apache.calcite.plan.DeriveMode;
import org.apache.calcite.plan.Convention;
import org.apache.calcite.plan.RelOptAbstractTable;
import org.apache.calcite.plan.RelOptCluster;
import org.apache.calcite.plan.RelOptCost;
import org.apache.calcite.plan.RelOptPlanner;
import org.apache.calcite.plan.RelTraitSet;
import org.apache.calcite.rel.RelCollation;
import org.apache.calcite.rel.RelCollationTraitDef;
import org.apache.calcite.rel.RelCollations;
import org.apache.calcite.rel.RelFieldCollation;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.convert.ConverterRule;
import org.apache.calcite.rel.core.TableScan;
import org.apache.calcite.rel.metadata.RelMetadataQuery;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.rel.type.RelDataTypeField;
import org.apache.calcite.tools.RelBuilder;
import org.apache.calcite.util.ImmutableBitSet;
import org.apache.calcite.util.ImmutableIntList;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * One catalog's part as the rest of the statement sees it while that is planned: a leaf of rows held
 * in memory. How many there are, which columns are unique and their order are known, which decides
 * how the rest is joined; nothing can be pushed into it, since what the catalog is asked is already
 * settled.
 */
public final class CatalogPartScan extends TableScan implements ChalkRel {
  private final Rows rows;
  private final ImmutableIntList projection;

  private CatalogPartScan(
      RelOptCluster cluster, RelTraitSet traits, Rows rows, ImmutableIntList projection) {
    super(
        cluster,
        traits,
        ImmutableList.of(),
        rows.projected(cluster.getTypeFactory(), projection));
    this.rows = rows;
    this.projection = projection;
  }

  public static CatalogPartScan create(RelOptCluster cluster, Rows rows) {
    return create(
        cluster, rows, ImmutableIntList.identity(rows.getRowType().getFieldCount()));
  }

  private static CatalogPartScan create(
      RelOptCluster cluster, Rows rows, ImmutableIntList projection) {
    return new CatalogPartScan(cluster, cluster.traitSetOf(Convention.NONE), rows, projection);
  }

  /**
   * Logical until the search, like any other scan the statement was written over: a rule that keeps a
   * leaf and drops what stood on it, as one that finds a group's key unique does, asks for that.
   */
  @Override
  public void register(RelOptPlanner planner) {
    planner.addRule(ToLocal.RULE);
  }

  private static final class ToLocal extends ConverterRule {
    static final ConverterRule RULE =
        Config.INSTANCE
            .withConversion(
                CatalogPartScan.class, Convention.NONE, ChalkConvention.LOCAL, "CatalogPartScanRule")
            .withRuleFactory(ToLocal::new)
            .toRule(ToLocal.class);

    private ToLocal(Config config) {
      super(config);
    }

    @Override
    public RelNode convert(RelNode rel) {
      CatalogPartScan scan = (CatalogPartScan) rel;
      return scan.copy(
          scan.getCluster()
              .traitSetOf(ChalkConvention.LOCAL)
              .replaceIfs(RelCollationTraitDef.INSTANCE, () -> scan.table.getCollationList()),
          List.of());
    }
  }

  public int ordinal() {
    return rows.ordinal;
  }

  /** The part's columns this leaf hands on, in order. */
  public ImmutableIntList projection() {
    return projection;
  }

  /** The field trimmer's question: this leaf with only the columns something above reads. */
  @Override
  public RelNode project(
      ImmutableBitSet fieldsUsed, Set<RelDataTypeField> extraFields, RelBuilder relBuilder) {
    if (!extraFields.isEmpty()) {
      return super.project(fieldsUsed, extraFields, relBuilder);
    }
    // A row always has a column, so a part read only for how many rows it has keeps its first.
    ImmutableBitSet kept = fieldsUsed.isEmpty() ? ImmutableBitSet.of(0) : fieldsUsed;
    List<Integer> columns = new ArrayList<>(kept.cardinality());
    for (int field : kept) {
      columns.add(projection.get(field));
    }
    return create(getCluster(), rows, ImmutableIntList.copyOf(columns));
  }

  @Override
  public RelNode copy(RelTraitSet traitSet, List<RelNode> inputs) {
    assert inputs.isEmpty();
    return new CatalogPartScan(getCluster(), traitSet, rows, projection);
  }

  @Override
  public DeriveMode getDeriveMode() {
    return DeriveMode.PROHIBITED;
  }

  @Override
  public @Nullable RelOptCost computeSelfCost(RelOptPlanner planner, RelMetadataQuery mq) {
    double count = table.getRowCount();
    return planner.getCostFactory().makeCost(count, count, 0);
  }

  /** What the rest of the statement is told of one part's rows. */
  public static final class Rows extends RelOptAbstractTable {
    private final int ordinal;
    private final ImmutableIntList columns;
    private final double count;
    private final ImmutableList<ImmutableBitSet> keys;
    private final RelCollation order;

    public Rows(
        int ordinal,
        String name,
        RelDataType rowType,
        double count,
        List<ImmutableBitSet> keys,
        RelCollation order) {
      this(
          ordinal,
          name,
          ImmutableIntList.identity(rowType.getFieldCount()),
          rowType,
          count,
          keys,
          order);
    }

    private Rows(
        int ordinal,
        String name,
        ImmutableIntList columns,
        RelDataType rowType,
        double count,
        List<ImmutableBitSet> keys,
        RelCollation order) {
      super(null, name, rowType);
      this.ordinal = ordinal;
      this.columns = columns;
      this.count = count;
      this.keys = ImmutableList.copyOf(keys);
      this.order = order;
    }

    Rows projected(RelDataTypeFactory types, ImmutableIntList projection) {
      if (projection.equals(ImmutableIntList.identity(getRowType().getFieldCount()))) {
        return this;
      }
      RelDataTypeFactory.Builder row = types.builder();
      for (int column : projection) {
        row.add(getRowType().getFieldList().get(column));
      }
      List<ImmutableBitSet> kept = new ArrayList<>();
      for (ImmutableBitSet key : keys) {
        if (projection.containsAll(key.asList())) {
          kept.add(ImmutableBitSet.of(key.asList().stream().map(projection::indexOf).toList()));
        }
      }
      List<RelFieldCollation> prefix = new ArrayList<>();
      for (RelFieldCollation field : order.getFieldCollations()) {
        int at = projection.indexOf(field.getFieldIndex());
        if (at < 0) {
          break;
        }
        prefix.add(field.withFieldIndex(at));
      }
      return new Rows(
          ordinal, name, projection, row.build(), count, kept, RelCollations.of(prefix));
    }

    /** The catalog, the part and the columns: two parts of one catalog are different tables. */
    @Override
    public List<String> getQualifiedName() {
      return ImmutableList.of(name, "part " + ordinal, columns.toString());
    }

    @Override
    public double getRowCount() {
      return count;
    }

    @Override
    public boolean isKey(ImmutableBitSet columns) {
      return keys.stream().anyMatch(columns::contains);
    }

    @Override
    public List<ImmutableBitSet> getKeys() {
      return keys;
    }

    @Override
    public List<RelCollation> getCollationList() {
      return order.getFieldCollations().isEmpty() ? ImmutableList.of() : ImmutableList.of(order);
    }
  }
}
