package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;

import chalk.planner.plan.ChalkRexExecutor;
import chalk.planner.types.ChalkTypeSystem;
import java.math.BigDecimal;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.jdbc.JavaTypeFactoryImpl;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexLiteral;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexUtil;
import org.apache.calcite.sql.SqlOperator;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.type.SqlTypeName;
import org.junit.jupiter.api.Test;

/**
 * A constant NULL is NULL to the planner, also where the optimiser marked the expression around it as
 * never NULL. {@code COALESCE(b, a) < 2} is rewritten with such a mark on {@code b}, and where a filter
 * says {@code b IS NULL} the NULL is put in its place. Calcite's evaluation reads it as 0.
 */
class ConstantNullsTest {
  private static final RexBuilder REX = new RexBuilder(new JavaTypeFactoryImpl(ChalkTypeSystem.INSTANCE));
  private static final RelDataType INTEGER = REX.getTypeFactory().createSqlType(SqlTypeName.INTEGER);
  private static final RelDataType BIGINT = REX.getTypeFactory().createSqlType(SqlTypeName.BIGINT);
  private static final RelDataType BOOLEAN = REX.getTypeFactory().createSqlType(SqlTypeName.BOOLEAN);
  private static final RexNode TWO = REX.makeExactLiteral(BigDecimal.TWO, INTEGER);
  private static final RexNode NULL = REX.makeNullLiteral(INTEGER);

  @Test
  void a_null_marked_never_null_is_null() {
    RexNode marked = never(INTEGER, NULL);
    for (RexNode expression :
        List.of(
            marked,
            call(SqlStdOperatorTable.LESS_THAN, marked, TWO),
            call(SqlStdOperatorTable.EQUALS, TWO, marked),
            call(SqlStdOperatorTable.PLUS, marked, TWO),
            call(SqlStdOperatorTable.LESS_THAN, never(BIGINT, NULL), TWO),
            call(SqlStdOperatorTable.NOT, call(SqlStdOperatorTable.LESS_THAN, marked, TWO)),
            // The mark on the comparison alone, as where the cast under it is gone.
            REX.makeCall(BOOLEAN, SqlStdOperatorTable.NOT_EQUALS, List.of(NULL, TWO)),
            // A NULL that is itself worked out.
            call(
                SqlStdOperatorTable.LESS_THAN,
                never(INTEGER, call(SqlStdOperatorTable.CASE, REX.makeLiteral(false), TWO, NULL)),
                TWO))) {
      RexNode value = valueOf(expression);

      assertThat(RexUtil.isNullLiteral(value, /* allowCast= */ true)).as("%s is %s", expression, value).isTrue();
      assertThat(value.getType()).isEqualTo(expression.getType());
    }
  }

  @Test
  void what_is_not_null_has_the_value_and_type_it_had() {
    RexNode mayBe = REX.makeAbstractCast(NULL.getType(), TWO, false);
    RexNode three = call(SqlStdOperatorTable.PLUS, never(INTEGER, mayBe), REX.makeExactLiteral(BigDecimal.ONE, INTEGER));

    assertThat(valueOf(three)).isEqualTo(REX.makeExactLiteral(BigDecimal.valueOf(3), INTEGER));
    assertThat(RexLiteral.booleanValue(valueOf(call(SqlStdOperatorTable.IS_NULL, NULL)))).isTrue();
    assertThat(
            RexLiteral.booleanValue(
                valueOf(
                    call(
                        SqlStdOperatorTable.IS_NOT_TRUE,
                        call(SqlStdOperatorTable.LESS_THAN, never(INTEGER, NULL), TWO)))))
        .isTrue();
  }

  private static RexNode never(RelDataType type, RexNode value) {
    return REX.makeAbstractCast(type, value, false);
  }

  private static RexNode call(SqlOperator operator, RexNode... operands) {
    return REX.makeCall(operator, operands);
  }

  private static RexNode valueOf(RexNode expression) {
    List<RexNode> values = new ArrayList<>();
    new ChalkRexExecutor(RexUtil.EXECUTOR).reduce(REX, List.of(expression), values);
    assertThat(values).hasSize(1);
    return values.get(0);
  }
}
