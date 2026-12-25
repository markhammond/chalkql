package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;

import chalk.planner.plan.ChalkRexBuilder;
import chalk.planner.plan.ChalkRexExecutor;
import chalk.planner.types.ChalkTypeSystem;
import java.math.BigDecimal;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.avatica.util.TimeUnit;
import org.apache.calcite.jdbc.JavaTypeFactoryImpl;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexLiteral;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexUtil;
import org.apache.calcite.sql.SqlIntervalQualifier;
import org.apache.calcite.sql.SqlOperator;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.util.TimestampString;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.CsvSource;

/**
 * A constant timestamp moved by a constant interval while planning is the timestamp the executor gives
 * over a column. Calcite works both out in whole milliseconds, so every digit past the third was lost.
 */
class ChalkDatetimesTest {
  private final RelDataTypeFactory types = new JavaTypeFactoryImpl(ChalkTypeSystem.INSTANCE);
  private final RexBuilder rex = new ChalkRexBuilder(types);

  private RexNode timestamp(String text, int precision) {
    return rex.makeTimestampLiteral(new TimestampString(text), precision);
  }

  private RexNode interval(String count, TimeUnit unit) {
    return rex.makeIntervalLiteral(new BigDecimal(count), new SqlIntervalQualifier(unit, null, SqlParserPos.ZERO));
  }

  private RexNode reduced(RexNode expression) {
    List<RexNode> values = new ArrayList<>();
    new ChalkRexExecutor(RexUtil.EXECUTOR).reduce(rex, List.of(expression), values);
    return values.get(0);
  }

  @ParameterizedTest
  @CsvSource({
    "2026-01-31 23:59:59.123456, 6, +, 1, MONTH, 2026-02-28 23:59:59.123456",
    "2024-02-29 00:00:00.000001, 6, -, 48, MONTH, 2020-02-29 00:00:00.000001",
    "2024-02-29 00:00:00.123456789, 9, +, 12, YEAR, 2025-02-28 00:00:00.123456789",
    "2026-01-31 23:59:59.123456, 6, +, 86400000, DAY, 2026-02-01 23:59:59.123456",
    "1969-12-31 23:59:59.999999, 6, +, 1, SECOND, 1970-01-01 00:00:00.000999",
    "2026-01-31 00:00:00.000001, 6, -, 1, SECOND, 2026-01-30 23:59:59.999001",
    "2026-01-31 10:00:00, 0, +, 1, MONTH, 2026-02-28 10:00:00",
  })
  void a_constant_timestamp_keeps_its_digits(
      String from, int precision, String sign, String count, TimeUnit unit, String expected) {
    SqlOperator plus = sign.equals("+") ? SqlStdOperatorTable.DATETIME_PLUS : SqlStdOperatorTable.MINUS_DATE;
    RexNode start = timestamp(from, precision);

    RexNode moved = reduced(rex.makeCall(start.getType(), plus, List.of(start, interval(count, unit))));

    assertThat(moved).isInstanceOf(RexLiteral.class);
    assertThat(moved.getType()).isEqualTo(start.getType());
    assertThat(((RexLiteral) moved).getValueAs(TimestampString.class)).hasToString(expected);
  }

  private RexNode times(RexNode interval, String by, String divisor) {
    RexNode product =
        rex.makeCall(interval.getType(), SqlStdOperatorTable.MULTIPLY, List.of(rex.makeExactLiteral(new BigDecimal(by)), interval));
    return rex.makeCall(
        interval.getType(), SqlStdOperatorTable.DIVIDE, List.of(product, rex.makeExactLiteral(new BigDecimal(divisor))));
  }

  /** {@code TIMESTAMPADD(MICROSECOND, 5, ts)} is written with five milliseconds divided by a thousand, which came to none. */
  @Test
  void a_part_of_a_millisecond_is_left_for_the_executor() {
    assertThat(reduced(times(interval("1", TimeUnit.SECOND), "5", "1000"))).isNotInstanceOf(RexLiteral.class);
    assertThat(reduced(times(interval("1000", TimeUnit.SECOND), "1", "3"))).isNotInstanceOf(RexLiteral.class);
    assertThat(reduced(times(interval("1000", TimeUnit.SECOND), "1", "0"))).isNotInstanceOf(RexLiteral.class);
  }

  @ParameterizedTest
  @CsvSource({"86400000, 1, 2, 43200000", "1, 5000, 1000, 5", "-1000, 3, 4, -750", "86400000, 0.5, 1, 43200000"})
  void an_interval_scaled_to_whole_milliseconds_is_a_constant(String length, String by, String divisor, String expected) {
    RexNode scaled = reduced(times(interval(length, TimeUnit.SECOND), by, divisor));

    assertThat(scaled).isInstanceOf(RexLiteral.class);
    assertThat(((RexLiteral) scaled).getValueAs(BigDecimal.class)).isEqualByComparingTo(expected);
  }

  /** A year no literal can be written with, and text the planner does not read here, are left as well. */
  @Test
  void what_cannot_be_folded_is_left_as_written() {
    RexNode last = timestamp("9999-12-31 00:00:00.000001", 6);
    RexNode text =
        rex.makeAbstractCast(
            types.createSqlType(SqlTypeName.TIMESTAMP, 6), rex.makeLiteral("2026-01-31 23:59:59.123456"), false);

    for (RexNode from : List.of(last, text)) {
      RexNode sum = rex.makeCall(from.getType(), SqlStdOperatorTable.DATETIME_PLUS, List.of(from, interval("1", TimeUnit.MONTH)));
      assertThat(reduced(sum)).isEqualTo(sum);
    }
  }
}
