package chalk.planner.plan.rel;

import chalk.planner.plan.ChalkConvention;
import java.util.List;
import org.apache.calcite.plan.RelOptCluster;
import org.apache.calcite.plan.RelOptCost;
import org.apache.calcite.plan.RelOptPlanner;
import org.apache.calcite.plan.RelTraitSet;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.RelWriter;
import org.apache.calcite.rel.SingleRel;
import org.apache.calcite.rel.metadata.DelegatingMetadataRel;
import org.apache.calcite.rel.metadata.RelMetadataQuery;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * One catalog's part of a finished plan. The subtree below was planned alone; the plan writes it as
 * a shared plan the executor computes whole before anything else runs, and each use of it as a
 * reference to that.
 */
public final class ChalkCatalogPart extends SingleRel implements ChalkRel, DelegatingMetadataRel {
  private final int ordinal;
  private final String catalog;

  private ChalkCatalogPart(
      RelOptCluster cluster, RelTraitSet traits, RelNode input, int ordinal, String catalog) {
    super(cluster, traits, input);
    this.ordinal = ordinal;
    this.catalog = catalog;
  }

  public static ChalkCatalogPart create(RelNode input, int ordinal, String catalog) {
    return new ChalkCatalogPart(
        input.getCluster(),
        input.getTraitSet().replace(ChalkConvention.LOCAL),
        input,
        ordinal,
        catalog);
  }

  public int ordinal() {
    return ordinal;
  }

  public String catalog() {
    return catalog;
  }

  @Override
  public RelNode getMetadataDelegateRel() {
    return getInput();
  }

  @Override
  public RelNode copy(RelTraitSet traitSet, List<RelNode> inputs) {
    return new ChalkCatalogPart(getCluster(), traitSet, sole(inputs), ordinal, catalog);
  }

  @Override
  public RelWriter explainTerms(RelWriter pw) {
    return super.explainTerms(pw).item("catalog", catalog).item("part", ordinal);
  }

  @Override
  public @Nullable RelOptCost computeSelfCost(RelOptPlanner planner, RelMetadataQuery mq) {
    return planner.getCostFactory().makeTinyCost();
  }
}
