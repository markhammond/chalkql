package chalk.planner.plan;

import java.util.List;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlIdentifier;
import org.apache.calcite.sql.SqlJoin;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlPivot;
import org.apache.calcite.sql.SqlSelect;
import org.apache.calcite.sql.SqlUnpivot;
import org.apache.calcite.sql.SqlUnresolvedFunction;
import org.apache.calcite.sql.util.SqlBasicVisitor;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * SQL Server's names that begin with a database: {@code [chalk].[main].[trades]} for a table, {@code
 * [chalk].[main].[trades].[Id]} for a column of it, and {@code [chalk].[main].[rate](x)} for a function. ChalkQL has schemas and no databases, so a name that
 * begins with the one the client is connected to is read without it. One that begins with another stays
 * as it is written, and the validator finds no such table: a client that asks for another database is
 * never given this one's rows.
 */
final class SqlServerNames {
  private static final int TABLE = 3;
  private static final int FUNCTION = 3;
  private static final int COLUMN = 4;

  private SqlServerNames() {}

  /** Changes the names in {@code statement}, which is as the parser made it. */
  static void withoutDatabase(SqlNode statement, String database) {
    statement.accept(
        new SqlBasicVisitor<Void>() {
          @Override
          public @Nullable Void visit(SqlCall call) {
            if (call instanceof SqlSelect select) {
              tables(select.getFrom());
            }
            if (call.getOperator() instanceof SqlUnresolvedFunction function
                && function.getSqlIdentifier() != null) {
              shorten(function.getSqlIdentifier(), FUNCTION);
            }
            return super.visit(call);
          }

          @Override
          public @Nullable Void visit(SqlIdentifier name) {
            shorten(name, COLUMN);
            return null;
          }

          /** Where a table is named, and nowhere else: three names elsewhere are a schema's, a table's and a column's. */
          private void tables(@Nullable SqlNode from) {
            if (from instanceof SqlIdentifier table) {
              shorten(table, TABLE);
            } else if (from instanceof SqlJoin join) {
              tables(join.getLeft());
              tables(join.getRight());
            } else if (from instanceof SqlPivot pivot) {
              tables(pivot.query);
            } else if (from instanceof SqlUnpivot unpivot) {
              tables(unpivot.query);
            } else if (from instanceof SqlCall call
                && (call.getKind() == SqlKind.AS || call.getKind() == SqlKind.TABLESAMPLE)) {
              tables(call.operand(0));
            }
          }

          private void shorten(SqlIdentifier name, int parts) {
            if (name.names.size() == parts && name.names.get(0).equalsIgnoreCase(database)) {
              SqlIdentifier within = name.getComponent(1, parts);
              name.setNames(
                  List.copyOf(within.names),
                  java.util.stream.IntStream.range(0, parts - 1).mapToObj(within::getComponentParserPosition).toList());
            }
          }
        });
  }
}
