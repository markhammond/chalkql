package chalk.planner.plan.rel;

import java.util.List;
import org.apache.calcite.plan.Convention;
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
 * Where a statement over several catalogs is cut: the subtree below reads one catalog and is planned
 * alone. Placed from the statement's own words, before any catalog's policy, keys or numbers are in
 * the tree, and taken out with the subtree before a rule runs, so no rule sees it.
 */
public final class CatalogPart extends SingleRel implements DelegatingMetadataRel {
  private final int ordinal;
  private final String catalog;

  private CatalogPart(
      RelOptCluster cluster, RelTraitSet traits, RelNode input, int ordinal, String catalog) {
    super(cluster, traits, input);
    this.ordinal = ordinal;
    this.catalog = catalog;
  }

  public static CatalogPart over(RelNode input, int ordinal, String catalog) {
    return new CatalogPart(
        input.getCluster(),
        input.getCluster().traitSetOf(Convention.NONE),
        input,
        ordinal,
        catalog);
  }

  /** Which part of the statement this is, counted from zero in the order the statement reads them. */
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
    return new CatalogPart(getCluster(), traitSet, sole(inputs), ordinal, catalog);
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
