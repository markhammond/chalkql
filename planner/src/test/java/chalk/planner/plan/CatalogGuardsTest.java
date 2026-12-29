package chalk.planner.plan;

import static org.assertj.core.api.Assertions.assertThat;
import static org.assertj.core.api.Assertions.assertThatThrownBy;

import chalk.ir.v1.Expr;
import chalk.ir.v1.Literal;
import chalk.planner.InvalidArgumentException;
import chalk.planner.UnsupportedFeatureException;
import chalk.planner.entitlement.BoundContext;
import chalk.planner.rpc.v1.ContextScalar;
import chalk.planner.rpc.v1.RequestContext;
import java.util.LinkedHashSet;
import java.util.Set;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.core.JoinRelType;
import org.apache.calcite.tools.Frameworks;
import org.apache.calcite.tools.RelBuilder;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.EnumSource;

/** What planning a statement over several catalogs refuses by name rather than get quietly wrong. */
class CatalogGuardsTest {
  /** An anti join keeps the rows its condition fails, so no part of that may become a filter below. */
  @ParameterizedTest
  @EnumSource(
      value = JoinRelType.class,
      names = {"SEMI", "ANTI"})
  void a_join_the_cut_does_not_expect_is_refused_by_its_kind(JoinRelType kind) {
    assertThatThrownBy(() -> StatementForm.cut(join(kind)))
        .isInstanceOf(UnsupportedFeatureException.class)
        .hasMessageContaining("a join of the kind " + kind);
  }

  @ParameterizedTest
  @EnumSource(
      value = JoinRelType.class,
      names = {"INNER", "LEFT", "RIGHT", "FULL"})
  void a_join_a_statement_writes_is_cut(JoinRelType kind) {
    assertThat(StatementForm.cut(join(kind)).getRowType()).isEqualTo(join(kind).getRowType());
  }

  /** Past its slots, one catalog's value would be read as the next catalog's. */
  @Test
  void a_catalog_with_more_values_than_slots_is_refused_by_name() {
    Set<String> names = new LinkedHashSet<>();
    RequestContext.Builder caller = RequestContext.newBuilder();
    for (int i = 0; i < 10_000; i++) {
      caller.addScalars(scalar(names, "v" + i));
    }
    assertThat(BoundContext.of(caller.build()).ofCatalog("east", 1, names).scalars()).hasSize(10_000);

    caller.addScalars(scalar(names, "one_more"));
    assertThatThrownBy(() -> BoundContext.of(caller.build()).ofCatalog("east", 1, names))
        .isInstanceOf(InvalidArgumentException.class)
        .hasMessageContaining("catalog 'east'")
        .hasMessageContaining("10001");
  }

  private static ContextScalar scalar(Set<String> names, String name) {
    names.add(name);
    return ContextScalar.newBuilder()
        .setName(name)
        .setValue(Expr.newBuilder().setLiteral(Literal.newBuilder().setStringValue("x")))
        .build();
  }

  private static RelNode join(JoinRelType kind) {
    RelBuilder b =
        RelBuilder.create(
            Frameworks.newConfigBuilder().defaultSchema(Frameworks.createRootSchema(true)).build());
    return b.values(new String[] {"x"}, 1, 2)
        .values(new String[] {"y"}, 1, 3)
        .join(
            kind,
            b.and(
                b.equals(b.field(2, 0, "x"), b.field(2, 1, "y")),
                b.greaterThan(b.field(2, 0, "x"), b.literal(1))))
        .build();
  }
}
