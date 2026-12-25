package chalk.planner.ir;

import java.util.List;
import org.apache.calcite.avatica.util.ByteString;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.fun.SqlLibraryOperators;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.sql.type.SqlTypeUtil;
import org.apache.calcite.sql2rel.SqlRexContext;
import org.apache.calcite.sql2rel.SqlRexConvertlet;

/**
 * {@code CONCAT} as the {@code ||} it stands for (F349). Three functions share the name. MySQL's and
 * BigQuery's is NULL if any argument is, as {@code ||} is. PostgreSQL's and SQL Server's reads a NULL as no
 * text, so {@code CONCAT(symbol, NULL, '!')} is {@code COALESCE(symbol, '') || '' || '!'}, and is never
 * NULL. Oracle's takes two arguments and does the same, but is NULL where both are.
 *
 * <p>Before, all three were planned as MySQL's, so under the other libraries the answer was NULL where the
 * database whose library it is answers text. And each was sent to a database by the name, so MySQL's {@code
 * CONCAT} over a SQLite table was answered by SQLite's, which skips a NULL. {@code ||} means one thing in
 * every database it is sent to; MySQL's dialect writes it as MySQL's {@code CONCAT}.
 *
 * <p>Binary values are joined as bytes, as {@code ||} joins them. The validator refuses one beside a text.
 */
final class ConcatConvertlet implements SqlRexConvertlet {
  static final ConcatConvertlet INSTANCE = new ConcatConvertlet();

  private ConcatConvertlet() {}

  static boolean applies(SqlCall call) {
    return call.getOperator() == SqlLibraryOperators.CONCAT_FUNCTION
        || call.getKind() == SqlKind.CONCAT_WITH_NULL
        || call.getKind() == SqlKind.CONCAT2;
  }

  @Override
  public RexNode convertCall(SqlRexContext cx, SqlCall call) {
    RexBuilder rexBuilder = cx.getRexBuilder();
    boolean skipsNull = call.getOperator() != SqlLibraryOperators.CONCAT_FUNCTION;
    List<RexNode> values = call.getOperandList().stream().map(cx::convertExpression).toList();

    boolean bytes = values.stream().anyMatch(v -> SqlTypeUtil.isBinary(v.getType()));
    RelDataType kind =
        rexBuilder.getTypeFactory().createSqlType(bytes ? SqlTypeName.VARBINARY : SqlTypeName.VARCHAR);
    RexNode empty =
        bytes ? rexBuilder.makeBinaryLiteral(ByteString.EMPTY) : rexBuilder.makeLiteral("", kind, false);
    RexNode joined = null;
    for (RexNode value : values) {
      RexNode written =
          SqlTypeUtil.isCharacter(value.getType()) || SqlTypeUtil.isBinary(value.getType())
              ? value
              : rexBuilder.makeCast(
                  rexBuilder.getTypeFactory().createTypeWithNullability(kind, value.getType().isNullable()),
                  value);
      RexNode part =
          skipsNull && value.getType().isNullable()
              ? rexBuilder.makeCall(SqlStdOperatorTable.COALESCE, written, empty)
              : written;
      joined = joined == null ? part : rexBuilder.makeCall(SqlStdOperatorTable.CONCAT, joined, part);
    }

    RelDataType type = cx.getValidator().getValidatedNodeType(call);
    if (call.getKind() == SqlKind.CONCAT2 && values.stream().allMatch(v -> v.getType().isNullable())) {
      RelDataType nullable = rexBuilder.getTypeFactory().createTypeWithNullability(type, true);
      joined =
          rexBuilder.makeCall(
              nullable,
              SqlStdOperatorTable.CASE,
              List.of(
                  rexBuilder.makeCall(
                      SqlStdOperatorTable.AND,
                      values.stream().map(v -> rexBuilder.makeCall(SqlStdOperatorTable.IS_NULL, v)).toList()),
                  rexBuilder.makeNullLiteral(nullable),
                  rexBuilder.ensureType(nullable, joined, false)));
    }
    return rexBuilder.ensureType(type, joined, false);
  }
}
