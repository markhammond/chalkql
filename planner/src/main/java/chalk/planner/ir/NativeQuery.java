package chalk.planner.ir;

import java.util.List;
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
 * joining the text's own would let a {@code -- comment} in it take the rest of the statement.
 */
final class NativeQuery extends SqlSpecialOperator {
  /** Begins a text to be copied as it is. A catalog whose text holds either mark is refused. */
  static final char OPEN = '\u0001';

  /** Ends it. */
  static final char CLOSE = '\u0002';

  private final String text;
  private final List<String> columns;

  private NativeQuery(String text, List<String> columns) {
    // It writes its own brackets: bound tighter than anything, it is given no others.
    super("NATIVE_QUERY", SqlKind.OTHER, 200, true, null, null, null);
    this.text = text;
    this.columns = List.copyOf(columns);
  }

  /** The query as a table called {@code name}, giving {@code columns} to what reads it. */
  static SqlNode of(String text, String name, List<String> columns) {
    return SqlStdOperatorTable.AS.createCall(
        SqlParserPos.ZERO,
        new SqlBasicCall(new NativeQuery(text, columns), List.of(), SqlParserPos.ZERO),
        new SqlIdentifier(name, SqlParserPos.ZERO));
  }

  /** The columns a statement reads from it, by name, in the plan's order. */
  List<String> columns() {
    return columns;
  }

  /** The line break ends a comment on the text's last line, which would take the bracket with it. */
  @Override
  public void unparse(SqlWriter writer, SqlCall call, int leftPrec, int rightPrec) {
    writer.print("(" + OPEN + text + "\n" + CLOSE + ")");
    writer.setNeedWhitespace(true);
  }
}
