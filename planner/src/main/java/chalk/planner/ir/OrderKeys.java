package chalk.planner.ir;

import com.google.common.collect.ImmutableList;
import java.util.HashSet;
import java.util.Set;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlIdentifier;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlNodeList;
import org.apache.calcite.sql.SqlSelect;
import org.apache.calcite.sql.util.SqlBasicVisitor;
import org.apache.calcite.sql.util.SqlShuttle;

/**
 * An {@code ORDER BY} that reads the column it was given, and not a new one of the same name.
 *
 * <p>Calcite writes a sort key as its column's bare name. In {@code SELECT -"id" AS "id", "id" AS "k"
 * FROM "staff" ORDER BY "id"} that is the new {@code id} to a database, which sorts the rows
 * backwards and says nothing. Such a key is written {@code "staff"."id"}, which no new column can be
 * taken for.
 *
 * <p>Only {@code ORDER BY} looks among the new columns first. {@code WHERE}, {@code GROUP BY},
 * {@code HAVING} and a window's {@code ORDER BY} find the table's column: measured on SQLite, DuckDB,
 * PostgreSQL 16 and MySQL 8.4. SQLite, DuckDB and MySQL ignore a name's case, so a new {@code ID}
 * hides {@code id} as well.
 *
 * <p>Calcite writes the key's position instead, {@code ORDER BY 2}, where its dialect says that the
 * database sorts by a new name. Its dialects for DuckDB, SQLite and PostgreSQL say they do not.
 */
final class OrderKeys extends SqlBasicVisitor<Void> {
  /** {@code statement}, with every such key in it and in its sub-queries qualified, in place. */
  static SqlNode qualified(SqlNode statement) {
    statement.accept(new OrderKeys());
    return statement;
  }

  @Override
  public Void visit(SqlCall call) {
    if (call instanceof SqlSelect select && select.getOrderList() != null) {
      Set<String> hidden = hidden(select.getSelectList());
      Set<String> tables = new HashSet<>();
      SourceSql.SourceRelToSqlConverter.collectBound(select.getFrom(), tables);
      // The columns of a join are qualified already.
      if (!hidden.isEmpty() && tables.size() == 1) {
        select.setOrderBy(
            (SqlNodeList)
                select.getOrderList().accept(new Qualify(tables.iterator().next(), hidden)));
      }
    }
    return super.visit(call);
  }

  /** The names, in lower case, that a new column has and that are not that column itself. */
  private static Set<String> hidden(SqlNodeList items) {
    Set<String> names = new HashSet<>();
    for (SqlNode item : items) {
      if (item.getKind() == SqlKind.AS
          && ((SqlCall) item).operand(1) instanceof SqlIdentifier given
          && !(((SqlCall) item).operand(0) instanceof SqlIdentifier column
              && last(column).equalsIgnoreCase(given.getSimple()))) {
        names.add(lower(given.getSimple()));
      }
    }
    return names;
  }

  private static String last(SqlIdentifier name) {
    return name.names.get(name.names.size() - 1);
  }

  private static String lower(String name) {
    return name.toLowerCase(java.util.Locale.ROOT);
  }

  private static final class Qualify extends SqlShuttle {
    private final String table;
    private final Set<String> hidden;

    Qualify(String table, Set<String> hidden) {
      this.table = table;
      this.hidden = hidden;
    }

    @Override
    public SqlNode visit(SqlIdentifier name) {
      return name.isSimple() && !name.isStar() && hidden.contains(lower(name.getSimple()))
          ? new SqlIdentifier(
              ImmutableList.of(table, name.getSimple()), name.getParserPosition())
          : name;
    }

    @Override
    public SqlNode visit(SqlCall call) {
      return call.getKind() == SqlKind.SELECT ? call : super.visit(call);
    }
  }
}
