package chalk.planner.ir;

import java.util.List;
import org.apache.calcite.sql.SqlIdentifier;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.parser.SqlParserPos;

/**
 * A table in a {@code FROM}, by the name its source knows it by (F273).
 *
 * <p>A type of its own because {@code "sales"."deals"} has the two parts of a qualified column, and a
 * rewrite of the columns of a table called {@code sales} must leave the table {@code deals} in the
 * schema {@code sales} alone.
 */
final class TableName extends SqlIdentifier {
  TableName(List<String> parts, SqlParserPos position) {
    super(parts, position);
  }

  @Override
  public SqlNode clone(SqlParserPos position) {
    return new TableName(names, position);
  }
}
