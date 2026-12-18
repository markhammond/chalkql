package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;

import chalk.ir.v1.DialectProfile;
import chalk.ir.v1.QueryLanguage;
import chalk.ir.v1.SourceCapabilities;
import chalk.planner.plan.PushdownGate;
import chalk.planner.types.ChalkTypeSystem;
import java.math.BigDecimal;
import java.util.List;
import java.util.Set;
import org.apache.calcite.jdbc.JavaTypeFactoryImpl;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.type.SqlTypeName;
import org.junit.jupiter.api.Test;

/**
 * F361: a filter whose condition is a {@code CASE} of conditions, or a test of a condition's truth
 * ({@code IS [NOT] TRUE}, {@code IS [NOT] FALSE}), is sent where the dialect is measured to take it
 * and answer it as Chalk does: PostgreSQL, DuckDB and SQLite. Any other keeps the filter. Each
 * condition is built here as Calcite leaves it, so the gate is asked about exactly that shape.
 */
class ConditionalFilterTest {

  private final RelDataTypeFactory types = new JavaTypeFactoryImpl(ChalkTypeSystem.INSTANCE);
  private final RexBuilder rex = new RexBuilder(types);
  private final RelDataType number =
      types.createTypeWithNullability(types.createSqlType(SqlTypeName.DOUBLE), true);

  private RexNode column(int index) {
    return rex.makeInputRef(number, index);
  }

  private RexNode lessThan(RexNode left, double right) {
    return rex.makeCall(
        SqlStdOperatorTable.LESS_THAN, left, rex.makeApproxLiteral(BigDecimal.valueOf(right)));
  }

  private RexNode greaterThan(RexNode left, double right) {
    return rex.makeCall(
        SqlStdOperatorTable.GREATER_THAN, left, rex.makeApproxLiteral(BigDecimal.valueOf(right)));
  }

  /** {@code CASE WHEN x < 1 THEN y > 2 ELSE z < 3 END}. */
  private RexNode conditional() {
    return rex.makeCall(
        SqlStdOperatorTable.CASE,
        lessThan(column(0), 1),
        greaterThan(column(1), 2),
        lessThan(column(2), 3));
  }

  private static DialectProfile named(String dialect) {
    return TestCatalogs.duckDbProfile().toBuilder().setDialect(dialect).build();
  }

  private static PushdownGate gate(DialectProfile profile) {
    return new PushdownGate(TestCatalogs.fullSqlCapabilities().build(), profile, Set.of());
  }

  private static final List<DialectProfile> MEASURED =
      List.of(TestCatalogs.postgresProfile(), TestCatalogs.duckDbProfile(), TestCatalogs.sqliteProfile());

  private static final List<DialectProfile> UNMEASURED =
      List.of(named("ansi"), named("mssql"), named("mysql"));

  @Test
  void a_conditional_condition_is_sent_where_the_dialect_takes_one() {
    for (DialectProfile profile : MEASURED) {
      assertThat(gate(profile).canPushFilter(conditional())).as(profile.getDialect()).isTrue();
    }
    for (DialectProfile profile : UNMEASURED) {
      assertThat(gate(profile).canPushFilter(conditional())).as(profile.getDialect()).isFalse();
    }
  }

  @Test
  void a_truth_test_is_sent_where_the_dialect_spells_it() {
    var tests =
        List.of(
            SqlStdOperatorTable.IS_TRUE,
            SqlStdOperatorTable.IS_NOT_TRUE,
            SqlStdOperatorTable.IS_FALSE,
            SqlStdOperatorTable.IS_NOT_FALSE);
    for (var test : tests) {
      RexNode condition = rex.makeCall(test, lessThan(column(0), 1));
      for (DialectProfile profile : MEASURED) {
        assertThat(gate(profile).canPushFilter(condition))
            .as(profile.getDialect() + " " + test.getName())
            .isTrue();
      }
      for (DialectProfile profile : UNMEASURED) {
        assertThat(gate(profile).canPushFilter(condition))
            .as(profile.getDialect() + " " + test.getName())
            .isFalse();
      }
    }
  }

  /** Inside AND, OR and NOT too, where a filter's conjuncts and disjuncts are judged one by one. */
  @Test
  void either_is_judged_inside_and_or_and_not() {
    RexNode truth = rex.makeCall(SqlStdOperatorTable.IS_NOT_TRUE, lessThan(column(0), 1));
    RexNode both =
        rex.makeCall(
            SqlStdOperatorTable.OR,
            rex.makeCall(SqlStdOperatorTable.NOT, conditional()),
            rex.makeCall(SqlStdOperatorTable.AND, truth, greaterThan(column(1), 0)));
    assertThat(gate(TestCatalogs.postgresProfile()).canPushFilter(both)).isTrue();
    assertThat(gate(named("mssql")).canPushFilter(both)).isFalse();
  }

  /** A source that does not evaluate a CASE keeps the conditional; one sent a plan takes both. */
  @Test
  void a_source_without_a_case_keeps_it_and_one_sent_a_plan_takes_both() {
    SourceCapabilities noCase =
        TestCatalogs.fullSqlCapabilities().setSupportsCase(false).build();
    assertThat(new PushdownGate(noCase, TestCatalogs.postgresProfile(), Set.of())
            .canPushFilter(conditional()))
        .isFalse();

    SourceCapabilities plans =
        TestCatalogs.fullSqlCapabilities()
            .setQueryLanguage(QueryLanguage.QUERY_LANGUAGE_IR)
            .build();
    PushdownGate planned = new PushdownGate(plans, named("mssql"), Set.of());
    assertThat(planned.canPushFilter(conditional())).isTrue();
    assertThat(planned.canPushFilter(rex.makeCall(SqlStdOperatorTable.IS_NOT_TRUE, lessThan(column(0), 1))))
        .isTrue();
  }
}
