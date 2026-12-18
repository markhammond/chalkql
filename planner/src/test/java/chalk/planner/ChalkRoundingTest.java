package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;

import chalk.planner.plan.ChalkRexBuilder;
import chalk.planner.plan.ChalkRexExecutor;
import chalk.planner.types.ChalkTypeSystem;
import java.math.BigDecimal;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.jdbc.JavaTypeFactoryImpl;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexLiteral;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexUtil;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.type.SqlTypeName;
import org.junit.jupiter.api.Test;

/**
 * Rounding over constants, folded while planning by Chalk's rule and not Calcite's (F336, F351,
 * D388): a decimal's midpoint away from zero, a double's to even, on its exact value, in a cast to an
 * integer and in {@code ROUND}, and towards zero in {@code TRUNCATE}. Calcite's own evaluation
 * truncates such a cast and rounds a double by its shortest digits, half up.
 */
class ChalkRoundingTest {
  private final RelDataTypeFactory types = new JavaTypeFactoryImpl(ChalkTypeSystem.INSTANCE);
  private final RexBuilder rex = new ChalkRexBuilder(types);
  private final RelDataType integer = types.createSqlType(SqlTypeName.INTEGER);
  private final RelDataType real = types.createSqlType(SqlTypeName.DOUBLE);

  private RexNode decimal(String value) {
    return rex.makeExactLiteral(new BigDecimal(value));
  }

  private RexNode dbl(double value) {
    return rex.makeApproxLiteral(new BigDecimal(value), real);
  }

  private RexNode cast(RexNode operand) {
    return rex.makeAbstractCast(integer, operand, false);
  }

  private RexNode toDecimal(RexNode operand, int precision, int scale) {
    return rex.makeCast(types.createSqlType(SqlTypeName.DECIMAL, precision, scale), operand);
  }

  private RexNode round(RexNode operand, int digits) {
    return rex.makeCall(SqlStdOperatorTable.ROUND, operand, rex.makeExactLiteral(BigDecimal.valueOf(digits)));
  }

  private RexNode round(RexNode operand) {
    return rex.makeCall(SqlStdOperatorTable.ROUND, operand);
  }

  private RexNode truncate(RexNode operand, int digits) {
    return rex.makeCall(SqlStdOperatorTable.TRUNCATE, operand, rex.makeExactLiteral(BigDecimal.valueOf(digits)));
  }

  /** What folding makes of each expression, as a number, or null where it left one as written. */
  private List<BigDecimal> folded(RexNode... expressions) {
    List<RexNode> reduced = new ArrayList<>();
    new ChalkRexExecutor(RexUtil.EXECUTOR).reduce(rex, List.of(expressions), reduced);
    List<BigDecimal> values = new ArrayList<>();
    for (RexNode node : reduced) {
      values.add(node instanceof RexLiteral literal ? literal.getValueAs(BigDecimal.class) : null);
    }
    return values;
  }

  @Test
  void a_constant_cast_to_an_integer_rounds_a_decimal_away_from_zero_and_a_double_to_even() {
    assertThat(folded(
            cast(decimal("1.5")), cast(decimal("-2.5")), cast(decimal("2.5")),
            cast(dbl(1.5)), cast(dbl(-2.5)), cast(dbl(2.5)), cast(dbl(0.49999999999999994))))
        .extracting(v -> v == null ? null : v.stripTrailingZeros().toPlainString())
        .containsExactly("2", "-3", "3", "2", "-2", "2", "0");
  }

  @Test
  void a_constant_round_rounds_a_double_on_its_exact_value_and_to_even() {
    // 655.925 as a double is 655.92499999999995…, so it rounds down where its digits would round up.
    assertThat(folded(round(dbl(655.925), 2), round(dbl(2.5)), round(dbl(0.125), 2), round(dbl(1250), -2)))
        .extracting(v -> v == null ? null : v.doubleValue())
        .containsExactly(655.92, 2.0, 0.12, 1200.0);
    assertThat(folded(round(decimal("655.925"), 2), round(decimal("-2.5")), round(decimal("0.125"), 2)))
        .extracting(v -> v == null ? null : v.stripTrailingZeros().toPlainString())
        .containsExactly("655.93", "-3", "0.13");
  }

  @Test
  void a_constant_truncate_drops_digits_towards_zero() {
    assertThat(folded(truncate(decimal("-1.57"), 1), truncate(dbl(655.925), 2)))
        .extracting(v -> v == null ? null : v.stripTrailingZeros().toPlainString())
        .containsExactly("-1.5", "655.92");
  }

  @Test
  void a_rounding_inside_a_larger_constant_is_folded_and_the_rest_by_calcite() {
    RexNode plusOne =
        rex.makeCall(SqlStdOperatorTable.PLUS, cast(decimal("1.5")), rex.makeExactLiteral(BigDecimal.ONE));
    assertThat(folded(plusOne))
        .extracting(v -> v == null ? null : v.stripTrailingZeros().toPlainString())
        .containsExactly("3");
  }

  @Test
  void a_cast_too_wide_for_its_integer_is_left_for_the_executor_to_refuse() {
    assertThat(folded(cast(dbl(3e10)))).containsExactly((BigDecimal) null);
  }

  /**
   * F352: a constant cast to a DECIMAL rounds into it away from zero, as a column does, and a double
   * from its exact value: 0.3 as a double is 0.29999999999999998889…, and 0.125 and 2.5 are exact
   * midpoints. Calcite made a literal of a double's digits where they fit, and rounded to even.
   */
  @Test
  void a_constant_cast_to_a_decimal_rounds_as_a_column_does() {
    assertThat(folded(
            toDecimal(dbl(0.3), 20, 18), toDecimal(dbl(0.125), 10, 2), toDecimal(dbl(-0.125), 10, 2),
            toDecimal(dbl(2.5), 2, 0), toDecimal(decimal("0.125"), 10, 2), toDecimal(decimal("-0.125"), 10, 2),
            toDecimal(dbl(9007199254740993d), 20, 0), toDecimal(dbl(1.23e-4), 10, 6)))
        .extracting(v -> v == null ? null : v.toPlainString())
        .containsExactly(
            "0.299999999999999989", "0.13", "-0.13", "3", "0.13", "-0.13", "9007199254740992", "0.000123");
  }

  @Test
  void a_cast_of_a_double_literal_to_an_exact_type_stays_a_cast_until_folded() {
    assertThat(toDecimal(dbl(0.3), 20, 18)).isNotInstanceOf(RexLiteral.class);
    assertThat(rex.makeCast(integer, dbl(2.0))).isNotInstanceOf(RexLiteral.class);
    assertThat(toDecimal(decimal("0.3"), 20, 18)).isInstanceOf(RexLiteral.class);
  }

  /** Text that reads as a number casts to a DECIMAL as a text column does; text that doesn't is Calcite's. */
  @Test
  void a_constant_cast_of_text_to_a_decimal_rounds_away_from_zero() {
    RelDataType decimal = types.createSqlType(SqlTypeName.DECIMAL, 10, 2);
    assertThat(folded(
            rex.makeCast(decimal, rex.makeLiteral("0.125")), rex.makeCast(decimal, rex.makeLiteral(" -0.125 ")),
            rex.makeCast(decimal, rex.makeLiteral("1.25e-1"))))
        .extracting(v -> v == null ? null : v.toPlainString())
        .containsExactly("0.13", "-0.13", "0.13");
  }

  @Test
  void a_cast_too_wide_for_its_decimal_is_left_for_the_executor_to_refuse() {
    assertThat(folded(toDecimal(dbl(12345.5), 4, 0), toDecimal(decimal("999.995"), 5, 2)))
        .containsExactly(null, null);
  }
}
