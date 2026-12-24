package chalk.planner.ir;

import java.util.HexFormat;
import org.apache.calcite.sql.SqlBinaryStringLiteral;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlDialect;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlLiteral;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlSpecialOperator;
import org.apache.calcite.sql.SqlWriter;
import org.apache.calcite.sql.dialect.MssqlSqlDialect;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.util.SqlShuttle;
import org.apache.calcite.util.BitString;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * A byte literal, {@code X'ABCDEF'}, in the form the source's database reads as those bytes. The
 * standard's form means bytes to SQLite and MySQL. To PostgreSQL it is a string of 24 bits, which it
 * won't compare with a {@code BYTEA}. To DuckDB it is the text {@code xABCDEF}, whose characters it
 * compares with the bytes, so a filter kept the wrong rows and said nothing.
 *
 * <p>Measured on 2026-12-24 and 25 on PostgreSQL 16, DuckDB, SQLite, MySQL 8.4 and Oracle 26ai. SQL
 * Server's form is its documented one. A dialect not named here is sent the standard's.
 */
final class ByteLiterals extends SqlShuttle {
  private final SqlDialect dialect;

  private ByteLiterals(SqlDialect dialect) {
    this.dialect = dialect;
  }

  /** {@code statement} with its byte literals as {@code dialect} writes them. */
  static SqlNode written(SqlNode statement, SqlDialect dialect) {
    SqlNode written = statement.accept(new ByteLiterals(dialect));
    return written == null ? statement : written;
  }

  @Override
  public @Nullable SqlNode visit(SqlLiteral literal) {
    if (!(literal instanceof SqlBinaryStringLiteral)) {
      return literal;
    }
    String form = formOf(literal.getValueAs(BitString.class).getAsByteArray());
    return form == null ? literal : new Bytes(form).createCall(literal.getParserPosition());
  }

  /** The bytes in the dialect's own form, or null where that is {@code X'…'}. */
  private @Nullable String formOf(byte[] bytes) {
    HexFormat hex = HexFormat.of().withUpperCase();
    if (dialect instanceof chalk.planner.plan.ChalkSqlDialects.Postgres) {
      return "CAST('\\x" + hex.formatHex(bytes) + "' AS BYTEA)";
    }
    if (dialect instanceof chalk.planner.plan.ChalkSqlDialects.DuckDb) {
      // Each byte is escaped alone: '\xABCD' is the byte AB and the letters CD.
      return "CAST('" + (bytes.length == 0 ? "" : hex.withPrefix("\\x").formatHex(bytes)) + "' AS BLOB)";
    }
    if (dialect instanceof chalk.planner.plan.ChalkSqlDialects.Oracle) {
      return "HEXTORAW('" + hex.formatHex(bytes) + "')";
    }
    return dialect instanceof MssqlSqlDialect ? "0x" + hex.formatHex(bytes) : null;
  }

  /** One literal, already written. */
  private static final class Bytes extends SqlSpecialOperator {
    private final String form;

    Bytes(String form) {
      super("$chalk$bytes", SqlKind.OTHER);
      this.form = form;
    }

    @Override
    public void unparse(SqlWriter writer, SqlCall call, int leftPrec, int rightPrec) {
      writer.literal(form);
    }
  }
}
