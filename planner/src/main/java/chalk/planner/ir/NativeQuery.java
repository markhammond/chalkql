package chalk.planner.ir;

import chalk.ir.v1.NativeQueryValue;
import chalk.planner.catalog.ChalkTable;
import chalk.planner.entitlement.BoundParam;
import chalk.planner.plan.rel.CalledRelOptTable;
import chalk.planner.types.TypeMapper;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.plan.RelOptTable;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.sql.SqlBasicCall;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlIdentifier;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlSpecialOperator;
import org.apache.calcite.sql.SqlWriter;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.parser.SqlParserPos;

/**
 * A table that is a query in its source's own SQL, as a {@code FROM} writes it: {@code (<text>)
 * AS "name"}.
 *
 * <p>The text is never parsed. It is written between two marks no statement can hold, and {@link
 * SourceSql#generate} takes the marks out once every other line of the statement has been joined:
 * joining the text's own would let a {@code -- comment} in it take the rest of the statement. Each
 * value the text takes is a placeholder between two pieces of it.
 */
final class NativeQuery extends SqlSpecialOperator {
  /** Begins a text to be copied as it is. A catalog whose text holds either mark is refused. */
  static final char OPEN = '\u0001';

  /** Ends it. */
  static final char CLOSE = '\u0002';

  private final List<String> pieces;
  private final int firstValue;
  private final List<String> columns;

  private NativeQuery(List<String> pieces, int firstValue, List<String> columns) {
    // It writes its own brackets: bound tighter than anything, it is given no others.
    super("NATIVE_QUERY", SqlKind.OTHER, 200, true, null, null, null);
    this.pieces = List.copyOf(pieces);
    this.firstValue = firstValue;
    this.columns = List.copyOf(columns);
  }

  /**
   * The query as a table called {@code name}, giving {@code columns} to what reads it.
   *
   * @param firstValue the index of its first value's placeholder; the rest follow in the text's order
   */
  static SqlNode of(List<String> pieces, int firstValue, String name, List<String> columns) {
    return SqlStdOperatorTable.AS.createCall(
        SqlParserPos.ZERO,
        new SqlBasicCall(new NativeQuery(pieces, firstValue, columns), List.of(), SqlParserPos.ZERO),
        new SqlIdentifier(name, SqlParserPos.ZERO));
  }

  /**
   * What goes at each cut of the text: the argument the statement passed, or a value of its context.
   * The context's own are read when the statement runs, even where the policy step has put a value of
   * the same name into the plan: a text's value is never written into a plan.
   */
  static List<RexNode> values(ChalkTable table, RelOptTable read, RelDataTypeFactory typeFactory) {
    List<NativeQueryValue> declared = table.nativeQuery().getValuesList();
    if (declared.isEmpty()) {
      return List.of();
    }
    TypeMapper types = new TypeMapper(typeFactory);
    List<RexNode> arguments = CalledRelOptTable.argumentsOf(read);
    List<RexNode> values = new ArrayList<>(declared.size());
    for (NativeQueryValue value : declared) {
      values.add(
          switch (value.getKindCase()) {
            case PARAMETER -> {
              if (arguments == null) {
                throw new IllegalStateException(
                    "native query '" + table.tableName() + "' takes arguments and is read without a call");
              }
              yield arguments.get(value.getParameter());
            }
            case CONTEXT_SCALAR -> BoundParam.named(types.toCalcite(value.getType()), value.getContextScalar());
            case CONTEXT_LIST -> new ContextListParam(types.toCalcite(value.getType()), value.getContextList());
            default -> throw new IllegalStateException(
                "native query '" + table.tableName() + "' takes a value from nowhere");
          });
    }
    return values;
  }

  /** The columns a statement reads from it, by name, in the plan's order. */
  List<String> columns() {
    return columns;
  }

  /** The line break ends a comment on the text's last line, which would take the bracket with it. */
  @Override
  public void unparse(SqlWriter writer, SqlCall call, int leftPrec, int rightPrec) {
    writer.print("(" + OPEN + pieces.get(0));
    for (int i = 1; i < pieces.size(); i++) {
      writer.print(String.valueOf(CLOSE));
      writer.setNeedWhitespace(false);
      writer.dynamicParam(firstValue + i - 1);
      writer.setNeedWhitespace(false);
      writer.print(OPEN + pieces.get(i));
    }
    writer.print("\n" + CLOSE + ")");
    writer.setNeedWhitespace(true);
  }
}
