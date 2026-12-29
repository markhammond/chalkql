package chalk.planner.plan;

import com.google.common.collect.Range;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexLiteral;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.rex.RexUnknownAs;
import org.apache.calcite.rex.RexUtil;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlNodeList;
import org.apache.calcite.sql.SqlOperator;
import org.apache.calcite.sql.SqlSpecialOperator;
import org.apache.calcite.sql.SqlWriter;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.type.OperandTypes;
import org.apache.calcite.sql.type.ReturnTypes;
import org.apache.calcite.util.Sarg;

/**
 * A list or a range of times written for a database with every digit it has.
 *
 * <p>Calcite writes the values of an {@code IN} list or a range with types of its own, whose times keep
 * three digits of a second. {@code ts BETWEEN '… 07.123400' AND '… 07.123499'} was sent as {@code ts >=
 * '… 07.123' AND ts <= '… 07.123'}, which keeps other rows. One with a value finer than a millisecond is
 * written out here first: a list as a list, and anything else as the comparisons it stands for.
 */
public final class FineTimeLists {
  private FineTimeLists() {}

  /** {@code IN} and {@code NOT IN} as calls of a value and its list, which Calcite has only of a query. */
  private static final class InList extends SqlSpecialOperator {
    private final SqlOperator written;

    InList(SqlOperator written) {
      super(
          "$chalk$" + written.getName(),
          SqlKind.OTHER,
          written.getLeftPrec(),
          true,
          ReturnTypes.BOOLEAN_NULLABLE,
          null,
          OperandTypes.VARIADIC);
      this.written = written;
    }

    @Override
    public void unparse(SqlWriter writer, SqlCall call, int leftPrec, int rightPrec) {
      List<org.apache.calcite.sql.SqlNode> operands = call.getOperandList();
      SqlNodeList list = new SqlNodeList(operands.subList(1, operands.size()), SqlParserPos.ZERO);
      written.createCall(SqlParserPos.ZERO, operands.get(0), list).unparse(writer, leftPrec, rightPrec);
    }
  }

  private static final InList IN = new InList(SqlStdOperatorTable.IN);
  private static final InList NOT_IN = new InList(SqlStdOperatorTable.NOT_IN);

  /** Writes out each search among times that has a value finer than a millisecond. */
  public static RexShuttle shuttle(RexBuilder rexBuilder) {
    return new RexShuttle() {
      @Override
      public RexNode visitCall(RexCall call) {
        RexNode visited = super.visitCall(call);
        if (!(visited instanceof RexCall search)
            || search.getKind() != SqlKind.SEARCH
            || !(search.getOperands().get(1) instanceof RexLiteral literal)
            || !(literal.getValue() instanceof Sarg<?> sarg)
            || sarg.rangeSet.asRanges().stream().noneMatch(FineTimeLists::isFine)) {
          return visited;
        }

        boolean listed = sarg.isPoints() || sarg.isComplementedPoints();
        if (!listed || sarg.nullAs != RexUnknownAs.UNKNOWN) {
          return RexUtil.expandSearch(rexBuilder, null, search);
        }

        List<RexNode> operands = new ArrayList<>();
        operands.add(search.getOperands().get(0));
        for (Range<?> point : (sarg.isPoints() ? sarg : sarg.negate()).rangeSet.asRanges()) {
          operands.add(value(rexBuilder, point.lowerEndpoint(), literal.getType()));
        }
        return rexBuilder.makeCall(search.getType(), sarg.isPoints() ? IN : NOT_IN, operands);
      }
    };
  }

  /** One value of a list, with the digits it has and no more, as SQLite compares it as text. */
  private static RexNode value(RexBuilder rexBuilder, Comparable<?> value, RelDataType type) {
    RelDataType own =
        rexBuilder.getTypeFactory().createSqlType(type.getSqlTypeName(), ChalkDatetimes.digits(value));
    return rexBuilder.makeLiteral(value, own, false);
  }

  private static boolean isFine(Range<?> range) {
    return range.hasLowerBound() && ChalkDatetimes.isFine(range.lowerEndpoint())
        || range.hasUpperBound() && ChalkDatetimes.isFine(range.upperEndpoint());
  }
}
