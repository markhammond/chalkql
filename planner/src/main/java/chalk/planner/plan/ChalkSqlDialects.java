package chalk.planner.plan;

import java.math.BigDecimal;
import org.apache.calcite.avatica.util.TimeUnit;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.sql.SqlAbstractDateTimeLiteral;
import org.apache.calcite.sql.SqlBasicTypeNameSpec;
import org.apache.calcite.sql.SqlBinaryOperator;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlFunction;
import org.apache.calcite.sql.SqlFunctionCategory;
import org.apache.calcite.sql.SqlCharStringLiteral;
import org.apache.calcite.sql.SqlDataTypeSpec;
import org.apache.calcite.sql.SqlDialect;
import org.apache.calcite.sql.SqlIntervalLiteral;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlLiteral;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlSyntax;
import org.apache.calcite.sql.SqlWriter;
import org.apache.calcite.sql.dialect.DuckDBSqlDialect;
import org.apache.calcite.sql.dialect.SqliteSqlDialect;
import org.apache.calcite.sql.fun.SqlLibraryOperators;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.type.InferTypes;
import org.apache.calcite.sql.type.OperandTypes;
import org.apache.calcite.sql.type.ReturnTypes;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.sql.type.SqlTypeUtil;
import org.apache.calcite.util.NlsString;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * The two dialects Chalk defines (§1, V33).
 *
 * <p>V33 asked which {@code SqlDialect}s Calcite 1.42 ships and what Chalk's SQLite and DuckDB
 * dialects would have to be derived from. The answer, read off the 1.42 jar: Calcite ships
 * <b>39</b> dialects and both {@code SqliteSqlDialect} and {@code DuckDBSqlDialect} are among them,
 * so neither has to be written from scratch. What each still needs is one override, and they are
 * not the same override:
 *
 * <ul>
 *   <li>{@code SqliteSqlDialect} already spells a fetch as {@code LIMIT … OFFSET …}. Chalk's
 *       subclass exists only to carry the profile's context and to be named in a plan.
 *   <li>{@code DuckDBSqlDialect} does <b>not</b> override {@code unparseOffsetFetch}, so it inherits
 *       the ANSI {@code OFFSET n ROWS FETCH NEXT m ROWS ONLY}. DuckDB's own documented spelling is
 *       {@code LIMIT … OFFSET …}, and that is what Chalk's subclass emits.
 * </ul>
 */
public final class ChalkSqlDialects {
  private ChalkSqlDialects() {}

  /**
   * DuckDB's integer division, {@code //} (F27, ADR 0027). Reached only through {@link
   * SourceDialects#integerDivision}, which substitutes it for a {@code DIVIDE} whose result type is
   * an integer kind when the target is DuckDB.
   *
   * <p>DuckDB is the one dialect Chalk pushes to whose {@code /} is <b>real</b> division: measured
   * on 1.5.1, {@code 5 / 2} is {@code 2.5} and {@code -7 / 3} is {@code -2.3333333333333335}, both
   * DOUBLE, where SQLite, PostgreSQL and Chalk itself answer {@code 2} and {@code -2}. Its
   * {@code //} is the operator that means what they mean: {@code -7 // 3} is {@code -2} and
   * {@code 7 // -3} is {@code -2}, so it truncates towards zero as SQL and Chalk do, and it answers
   * in the operands' own type ({@code INTEGER // INTEGER} is INTEGER, {@code BIGINT // BIGINT} is
   * BIGINT).
   *
   * <p>The precedence is {@code /}'s, which is also {@code //}'s in DuckDB — measured:
   * {@code 1 + 6 // 3} is 3 and {@code 12 // 3 * 2} is 8, so it binds like {@code *} and
   * associates left. It is declared here anyway rather than relied upon, because
   * {@link SqlSyntax#BINARY} groups the <em>operands</em> by it.
   */
  public static final SqlBinaryOperator INTEGER_DIVIDE =
      new SqlBinaryOperator(
          "//",
          SqlKind.OTHER,
          60,
          true,
          ReturnTypes.ARG0_NULLABLE,
          InferTypes.FIRST_KNOWN,
          OperandTypes.NUMERIC_NUMERIC);

  /**
   * MySQL's integer division, {@code a DIV b} (F334). MySQL's {@code /} over two integers answers a
   * DECIMAL ({@code -7 / 3} is -2.3333), so a pushed predicate matched other rows than Chalk's; its
   * {@code DIV} truncates towards zero as Chalk does ({@code -7 DIV 3} is -2, {@code 7 DIV -3} -2,
   * {@code -7 DIV -3} 2) and keeps an INT an INT, measured on MySQL 8.4.13 and 9.7.4. It binds as
   * {@code *} and {@code /} do, left to right ({@code 2 * 7 DIV 2} is 7, {@code 7 DIV 2 * 2} 6),
   * which is the precedence it is declared with. The substitution is {@link
   * SourceDialects#integerDivision}'s, as {@link #INTEGER_DIVIDE}'s is for DuckDB.
   */
  public static final SqlBinaryOperator MYSQL_DIV =
      new SqlBinaryOperator(
          "DIV",
          SqlKind.OTHER,
          60,
          true,
          ReturnTypes.ARG0_NULLABLE,
          InferTypes.FIRST_KNOWN,
          OperandTypes.NUMERIC_NUMERIC);

  /**
   * Oracle's integer division, written {@code TRUNC(a / b)} (F391, design 93). Oracle's {@code /}
   * divides two integers exactly, so {@code WHERE o_custkey / 3 = 2} matched 9 rows there where
   * Chalk matches 23, and a projected quotient came back with 40 digits; {@code TRUNC} cuts it
   * towards zero as Chalk's division does ({@code TRUNC(-7 / 3)} is -2, {@code TRUNC(7 / -3)} -2,
   * {@code TRUNC(-7 / -3)} 2, measured on 26ai). A function, so it is bracketed whatever surrounds
   * it. The substitution is {@link SourceDialects#integerDivision}'s.
   */
  public static final SqlFunction ORACLE_INTEGER_DIVIDE =
      new SqlFunction(
          "$chalk$oracle_integer_divide",
          SqlKind.OTHER_FUNCTION,
          ReturnTypes.ARG0_NULLABLE,
          InferTypes.FIRST_KNOWN,
          OperandTypes.NUMERIC_NUMERIC,
          SqlFunctionCategory.NUMERIC) {
        @Override
        public void unparse(SqlWriter writer, SqlCall call, int leftPrec, int rightPrec) {
          SqlWriter.Frame frame = writer.startFunCall("TRUNC");
          SqlStdOperatorTable.DIVIDE
              .createCall(SqlParserPos.ZERO, call.operand(0), call.operand(1))
              .unparse(writer, 0, 0);
          writer.endFunCall(frame);
        }
      };

  /**
   * A double rounded half to even, as Chalk rounds one cast to an integer (D388 c), written {@code
   * ROUND(TO_BINARY_DOUBLE(x))} for Oracle (design 93, decision e). Oracle's {@code ROUND} of a binary
   * double to a whole number rounds half to even on the exact value: over 25,054 doubles it matched
   * Chalk on every one, where {@code CAST(x AS NUMBER(38, 0))} rounds half away from zero. {@code
   * TO_BINARY_DOUBLE} makes a float, or a double Oracle holds as a NUMBER, the binary double the cast
   * reads. Reached through {@code SourceSql}, which wraps a cast of a double or a float to an
   * integer in it.
   */
  /**
   * Oracle's {@code TO_CHAR} over an {@code NVARCHAR2}, its conversion to the database character set
   * (design 93). The call keeps its operand's type, so nothing above it changes: the value read is
   * the same string, ordered by code point.
   */
  public static final SqlFunction ORACLE_TO_CHAR =
      new SqlFunction(
          "$chalk$oracle_to_char",
          SqlKind.OTHER_FUNCTION,
          ReturnTypes.ARG0,
          null,
          OperandTypes.CHARACTER,
          SqlFunctionCategory.STRING) {
        @Override
        public void unparse(SqlWriter writer, SqlCall call, int leftPrec, int rightPrec) {
          SqlWriter.Frame frame = writer.startFunCall("TO_CHAR");
          call.operand(0).unparse(writer, 0, 0);
          writer.endFunCall(frame);
        }
      };

  /**
   * A day-time interval parameter as {@code CAST(? AS INTERVAL)}, for PostgreSQL and DuckDB (F501). The
   * type is written without its fields, which PostgreSQL would cut the value to and DuckDB does not read.
   */
  public static final SqlFunction INTERVAL_PARAMETER =
      new SqlFunction(
          "$chalk$interval_parameter",
          SqlKind.OTHER_FUNCTION,
          ReturnTypes.ARG0,
          null,
          OperandTypes.ANY,
          SqlFunctionCategory.TIMEDATE) {
        @Override
        public void unparse(SqlWriter writer, SqlCall call, int leftPrec, int rightPrec) {
          SqlWriter.Frame frame = writer.startFunCall("CAST");
          call.operand(0).unparse(writer, 0, 0);
          writer.keyword("AS");
          writer.keyword("INTERVAL");
          writer.endFunCall(frame);
        }
      };

  public static final SqlFunction ORACLE_ROUND_HALF_EVEN =
      new SqlFunction(
          "$chalk$oracle_round_half_even",
          SqlKind.OTHER_FUNCTION,
          ReturnTypes.ARG0_NULLABLE,
          null,
          OperandTypes.NUMERIC,
          SqlFunctionCategory.NUMERIC) {
        @Override
        public void unparse(SqlWriter writer, SqlCall call, int leftPrec, int rightPrec) {
          SqlWriter.Frame round = writer.startFunCall("ROUND");
          SqlWriter.Frame binary = writer.startFunCall("TO_BINARY_DOUBLE");
          call.operand(0).unparse(writer, 0, 0);
          writer.endFunCall(binary);
          writer.endFunCall(round);
        }
      };

  /**
   * A cast to a character type, without the character set.
   *
   * <p>Calcite's default spells one as {@code CAST(x AS VARCHAR CHARACTER SET "UTF-8")}, which is
   * SQL:2011 and which none of the engines Chalk pushes to parses. Chalk has one encoding — UTF-8,
   * end to end — so the clause carries no information any source could act on, and the precision
   * goes with it: Chalk cuts to a length it was asked for itself, in a call of its own ({@link
   * TextCut}, F465), and a cast the planner added to a type that has one must not cut.
   *
   * <p>A {@code CHAR} is written {@code VARCHAR} (F482): without its length it is one character long
   * in PostgreSQL, so {@code CAST(name AS CHAR(4))} gave {@code S} for {@code SMITH}.
   *
   * <p>It is reached most often by an entitlement's placeholder, which is a typed NULL of a string
   * column (D161), and by any statement that casts to a string.
   *
   * <p>A binary type is each dialect's own ({@link #named}).
   */
  private static @Nullable SqlNode castSpec(RelDataType type) {
    if (!SqlTypeUtil.inCharFamily(type)) {
      return null;
    }
    return new SqlDataTypeSpec(
        new SqlBasicTypeNameSpec(SqlTypeName.VARCHAR, SqlParserPos.ZERO), SqlParserPos.ZERO);
  }

  /**
   * A database's own name for bytes of any length (D416). {@code VARBINARY} is none of these
   * databases' by that meaning: PostgreSQL and Oracle have no such type, SQLite reads the name as a
   * number's, and SQL Server cuts to 30 bytes where no length follows it. The gate sends such a cast of
   * a NULL or of bytes only, and a length the statement writes is cut by {@link TextCut}.
   */
  private static SqlNode named(String bytes, RelDataType type) {
    return new SqlDataTypeSpec(
        new org.apache.calcite.sql.SqlAlienSystemTypeNameSpec(bytes, type.getSqlTypeName(), SqlParserPos.ZERO),
        SqlParserPos.ZERO);
  }

  /**
   * SQLite's {@code GLOB}: a pattern match that compares characters exactly, where its {@code LIKE}
   * ignores the case of ASCII letters. Reached only through {@link Sqlite#unparseCall}, for
   * {@code STARTS_WITH} and {@code ENDS_WITH}. The precedence is {@code LIKE}'s, which is also
   * {@code GLOB}'s in SQLite; the call is bracketed anyway, for V54's reason.
   */
  static final SqlBinaryOperator GLOB =
      new SqlBinaryOperator(
          "GLOB",
          SqlKind.OTHER,
          32,
          true,
          ReturnTypes.BOOLEAN_NULLABLE,
          InferTypes.FIRST_KNOWN,
          OperandTypes.STRING_STRING);

  /** {@code [}, {@code *} and {@code ?} as GLOB reads them literally: each inside a bracket. */
  private static final String[][] GLOB_ESCAPES = {{"[", "[[]"}, {"*", "[*]"}, {"?", "[?]"}};

  /** {@code !}, {@code %} and {@code _} as {@code LIKE … ESCAPE '!'} reads them literally. */
  private static final String[][] LIKE_ESCAPES = {{"!", "!!"}, {"%", "!%"}, {"_", "!_"}};

  /** Whether the call is {@code STARTS_WITH} or {@code ENDS_WITH}, which these dialects rewrite. */
  private static boolean isAffixTest(SqlCall call) {
    return call.getOperator() == SqlLibraryOperators.STARTS_WITH
        || call.getOperator() == SqlLibraryOperators.ENDS_WITH;
  }

  /**
   * The pattern that matches what {@code STARTS_WITH(s, text)} or {@code ENDS_WITH(s, text)} does
   * (F323): the text with every character the pattern language treats specially escaped, and the
   * wildcard after it or before it.
   *
   * <p>A literal is escaped here, so the database is handed a literal pattern, and a prefix one is
   * what its planner can answer from an index. Anything else — a parameter, a column, an
   * expression — is escaped in the SQL itself, with one {@code REPLACE} per special character. The
   * escape character comes first in {@code escapes}, so the escapes the later replacements write
   * are not escaped again.
   */
  private static SqlNode affixPattern(
      SqlCall call, String wildcard, String[][] escapes) {
    boolean prefix = call.getOperator() == SqlLibraryOperators.STARTS_WITH;
    SqlNode text = call.operand(1);
    if (text instanceof SqlCharStringLiteral literal) {
      NlsString value = literal.getValueAs(NlsString.class);
      String escaped = value.getValue();
      for (String[] escape : escapes) {
        escaped = escaped.replace(escape[0], escape[1]);
      }
      return SqlLiteral.createCharString(
          prefix ? escaped + wildcard : wildcard + escaped,
          value.getCharsetName(),
          literal.getParserPosition());
    }
    SqlNode escaped = text;
    for (String[] escape : escapes) {
      escaped =
          SqlStdOperatorTable.REPLACE.createCall(
              SqlParserPos.ZERO,
              escaped,
              SqlLiteral.createCharString(escape[0], SqlParserPos.ZERO),
              SqlLiteral.createCharString(escape[1], SqlParserPos.ZERO));
    }
    SqlNode any = SqlLiteral.createCharString(wildcard, SqlParserPos.ZERO);
    return SqlStdOperatorTable.CONCAT.createCall(
        SqlParserPos.ZERO, prefix ? escaped : any, prefix ? any : escaped);
  }

  /**
   * SQLite, with temporal literals spelled the way SQLite reads them.
   *
   * <p>Calcite's own {@code SqliteSqlDialect} already handles the fetch clause and the join types.
   * What it does not handle is that <b>SQLite has no temporal literal syntax at all</b>:
   * {@code DATE '1995-01-01'} is a parse error there, not a date. SQLite's documented answer is to
   * store and compare temporal values as ISO-8601 text, which is what every mainstream driver
   * writes — Microsoft.Data.Sqlite stores a {@code DateTime} as {@code '1995-06-01 00:00:00'} — and
   * text comparison of ISO-8601 is chronological, so a range predicate over such a column is exact.
   *
   * <p>That is an assumption about the <em>data</em>, not only about the engine, and it is one the
   * conformance kit's temporal probe checks: a database that stores dates as Julian day numbers or
   * Unix epochs will fail it, and its host should not declare range predicates pushable.
   */
  public static final class Sqlite extends SqliteSqlDialect {
    public Sqlite(Context context) {
      super(context);
    }

    /**
     * No literal in {@code GROUP BY} (F316): SQLite reads an integer there as a column position, so
     * a constant grouping key written {@code GROUP BY 2} groups by the second column, or fails when
     * that is an aggregate. Calcite then groups on the constant through a one-row sub-query joined
     * in, {@code FROM t, (SELECT 2 AS "k") AS "t0" GROUP BY "t0"."k"}, which groups every row into
     * one group and no row into none, as the constant does. Calcite's PostgreSQL dialect already
     * says the same.
     */
    @Override
    public boolean supportsGroupByLiteral() {
      return false;
    }

    /**
     * {@code FULL JOIN} as written. Calcite says no for a SQLite whose version it isn't told, and
     * writes two left joins instead, the second one's unmatched rows picked by {@code a.id <> b.id}:
     * never true of a row with no {@code a}, so every row found only on the right was lost where the
     * keys can't be NULL. SQLite has taken {@code FULL JOIN} since 3.39 (2022), as it has the
     * {@code RIGHT JOIN} it is sent.
     */
    @Override
    public boolean supportsJoinType(org.apache.calcite.rel.core.JoinRelType joinType) {
      return joinType == org.apache.calcite.rel.core.JoinRelType.FULL
          || super.supportsJoinType(joinType);
    }

    @Override
    public void unparseDateTimeLiteral(
        SqlWriter writer, SqlAbstractDateTimeLiteral literal, int leftPrec, int rightPrec) {
      writer.literal("'" + literal.toFormattedString() + "'");
    }

    /**
     * {@code MOD(a, b)} is spelled {@code a % b} (V53, ADR 0024).
     *
     * <p>SQLite has a {@code mod()} function, and it is the wrong one: it is one of the optional
     * <em>floating-point</em> math functions, so it answers in REAL and computes through a double.
     * Measured on the pinned e_sqlite3 3.53.3, and the same on 3.49.1:
     * {@code typeof(mod(10, 7))} is {@code 'real'}, and
     * {@code mod(9223372036854775807, 7)} is <b>1</b> where the answer is 0 — the dividend does not
     * survive the double. Pushing {@code MOD} as a call therefore returned a Double for a column
     * Chalk had declared I32 (the scan contract caught that) and would have returned a wrong
     * <em>value</em> for a wide BIGINT (nothing would have caught that).
     *
     * <p>SQLite's {@code %} operator is the right one on all three counts: it casts its operands to
     * INTEGER, answers in INTEGER, is exact at 64 bits ({@code 9223372036854775807 % 7} is 0), and
     * takes the sign of the dividend as SQL and Chalk do.
     *
     * <p><b>The parentheses are not decoration (V54).</b> Calcite's own dialects substitute a
     * binary operator for {@code MOD} by handing the caller's {@code leftPrec}/{@code rightPrec}
     * straight to {@link SqlSyntax#BINARY} — but {@code SqlCall.unparse} has already decided, from
     * <em>{@code MOD}'s</em> precedence, that no parentheses are needed, and {@code MOD} binds like
     * an atom while {@code %} binds like {@code *}. Written that way,
     * {@code MOD(a, 7) * MOD(b, 3)} comes out as {@code a % 7 * b % 3}, which SQLite reads
     * left-associatively as {@code ((a % 7) * b) % 3} — a silently wrong answer, and exactly the
     * hazard §5 D exists to catch. It was caught here, by the golden in
     * {@code corpus/plans/m7-pushdown/15_sqlite_operator_substitution.sql}, which is what that
     * golden is for. Bracketing the substituted call is unconditional and cheap, and it makes the
     * emitted SQL independent of how the surrounding operators bind.
     *
     * <p>{@code STARTS_WITH(s, 'ab')} is spelled {@code (s GLOB 'ab*')}, and {@code ENDS_WITH} with
     * the {@code *} first (F323). SQLite has neither function, and its {@code LIKE} ignores the case
     * of ASCII letters unless the connection says otherwise, which is why no LIKE shape is claimed
     * for it; {@code GLOB} compares characters exactly, as Chalk does, and SQLite answers a literal
     * prefix one from an index. {@code [}, {@code *} and {@code ?} in the text are bracketed so
     * that they match themselves; for an {@code ENDS_WITH} whose text is not a literal, they are
     * bracketed in the SQL, with {@code REPLACE}.
     *
     * <p>A {@code STARTS_WITH} whose prefix is not a literal — a parameter, mostly — is spelled as a
     * range instead, {@code (s >= ? AND s < ? || CAST(X'FF' AS VARCHAR))}, because SQLite answers a
     * {@code GLOB} over a computed pattern by reading the whole table, and a range from an index
     * (D386, the owner's sentinel). The upper bound is the prefix followed by the byte {@code FF},
     * the largest there is, which UTF-8 never uses: every character's encoding begins with a byte
     * from {@code 00} to {@code F4}, so every string that starts with the prefix sorts below the
     * bound, U+10FFFF and whatever follows it included, and every other string at or above the
     * prefix sorts above it. So the range is exact for UTF-8 text where SQLite compares it byte by
     * byte, which is what its {@code BINARY} collation does and what the profile's binary string
     * collation claims. Text that is not UTF-8 and has {@code FF} right after the prefix is the one
     * thing outside it, where {@code GLOB} would match it. The prefix is written twice, and a
     * parameter is bound twice.
     */
    @Override
    public void unparseCall(SqlWriter writer, SqlCall call, int leftPrec, int rightPrec) {
      if (call.getKind() == SqlKind.MOD) {
        SqlWriter.Frame frame = writer.startList("(", ")");
        SqlSyntax.BINARY.unparse(writer, SqlStdOperatorTable.PERCENT_REMAINDER, call, 0, 0);
        writer.endList(frame);
        return;
      }

      // SQLite has no exclusive or, so BITXOR never reaches it.
      if (call.getOperator() != ChalkOperatorTable.BITXOR && unparseBits(writer, call, "")) {
        return;
      }

      if (call.getOperator() == SqlLibraryOperators.STARTS_WITH
          && !(call.operand(1) instanceof SqlCharStringLiteral)) {
        SqlNode text = call.operand(0);
        SqlNode prefix = call.operand(1);
        SqlNode pastEveryCharacter =
            SqlStdOperatorTable.CONCAT.createCall(
                SqlParserPos.ZERO,
                prefix,
                SqlStdOperatorTable.CAST.createCall(
                    SqlParserPos.ZERO,
                    SqlLiteral.createBinaryString(new byte[] {(byte) 0xFF}, SqlParserPos.ZERO),
                    new SqlDataTypeSpec(
                        new SqlBasicTypeNameSpec(
                            org.apache.calcite.sql.type.SqlTypeName.VARCHAR, SqlParserPos.ZERO),
                        SqlParserPos.ZERO)));
        SqlCall range =
            SqlStdOperatorTable.AND.createCall(
                SqlParserPos.ZERO,
                SqlStdOperatorTable.GREATER_THAN_OR_EQUAL.createCall(SqlParserPos.ZERO, text, prefix),
                SqlStdOperatorTable.LESS_THAN.createCall(
                    SqlParserPos.ZERO, text, pastEveryCharacter));
        SqlWriter.Frame frame = writer.startList("(", ")");
        range.unparse(writer, 0, 0);
        writer.endList(frame);
        return;
      }

      // OCTET_LENGTH is only in SQLite 3.43 and later; LENGTH of a blob is its bytes in every version.
      if (call.getOperator() == SqlStdOperatorTable.OCTET_LENGTH) {
        SqlWriter.Frame bytes = writer.startFunCall("LENGTH");
        call.operand(0).unparse(writer, 0, 0);
        writer.endFunCall(bytes);
        return;
      }

      if (isAffixTest(call)) {
        SqlCall glob =
            GLOB.createCall(SqlParserPos.ZERO, call.operand(0), affixPattern(call, "*", GLOB_ESCAPES));
        SqlWriter.Frame frame = writer.startList("(", ")");
        SqlSyntax.BINARY.unparse(writer, GLOB, glob, 0, 0);
        writer.endList(frame);
        return;
      }

      super.unparseCall(writer, call, leftPrec, rightPrec);
    }

    /** A cast is written as the plan has it (F303): see {@link Ansi#supportsImplicitTypeCoercion}. */
    @Override
    public boolean supportsImplicitTypeCoercion(RexCall call) {
      return false;
    }

    @Override
    public @Nullable SqlNode getCastSpec(RelDataType type) {
      if (SqlTypeUtil.isBinary(type)) {
        return named("BLOB", type);
      }
      SqlNode chalk = castSpec(type);
      return chalk != null ? chalk : super.getCastSpec(type);
    }

    /**
     * No interval (F238). SQLite has no interval type and no interval literal: it does date
     * arithmetic with {@code datetime(ts, '+6 hours')} over text, so {@code ts + INTERVAL '6' HOUR}
     * is a syntax error there. The pushdown gate asks this before it hands a source an interval, and
     * the arithmetic stays in Chalk.
     */
    @Override
    public boolean supportsDataType(RelDataType type) {
      return !org.apache.calcite.sql.type.SqlTypeUtil.isInterval(type) && super.supportsDataType(type);
    }

    @Override
    public String toString() {
      return "ChalkSqliteSqlDialect";
    }
  }

  /**
   * A bitwise function written as the operator these databases have for it (D434), {@code (a & b)},
   * {@code (a | b)}, {@code (~ a)} and {@code xor} for the fourth; false for any other call. The call
   * is bracketed, and so is any operand that is more than a name, a value or a function: MySQL alone
   * binds {@code &} tighter than {@code |}, and its {@code ^} tighter than {@code *}. The space after
   * {@code ~} is needed: PostgreSQL reads {@code ~-5} as an operator {@code ~-}.
   */
  private static boolean unparseBits(SqlWriter writer, SqlCall call, String xor) {
    org.apache.calcite.sql.SqlOperator operator = call.getOperator();
    String sign =
        operator == ChalkOperatorTable.BITAND
            ? "&"
            : operator == ChalkOperatorTable.BITOR
                ? "|"
                : operator == ChalkOperatorTable.BITXOR
                    ? xor
                    : operator == ChalkOperatorTable.BITNOT ? "~" : null;
    if (sign == null) {
      return false;
    }
    int tight = SqlStdOperatorTable.UPPER.getLeftPrec() - 1;
    SqlWriter.Frame frame = writer.startList("(", ")");
    if (call.operandCount() == 2) {
      call.operand(0).unparse(writer, tight, tight);
    }
    writer.print(sign);
    writer.setNeedWhitespace(true);
    call.operand(call.operandCount() - 1).unparse(writer, tight, tight);
    writer.endList(frame);
    return true;
  }

  /**
   * {@code TRUNCATE(x [, n])} written {@code TRUNC(x [, n])}, as PostgreSQL and DuckDB name it: neither
   * has a {@code TRUNCATE}. Which calls are sent is {@link SourceDialects#truncatesAsChalkDoes}'s.
   */
  private static void unparseTrunc(SqlWriter writer, SqlCall call) {
    SqlWriter.Frame frame = writer.startFunCall("TRUNC");
    for (SqlNode operand : call.getOperandList()) {
      writer.sep(",");
      operand.unparse(writer, 0, 0);
    }
    writer.endFunCall(frame);
  }

  /**
   * An interval's literal as PostgreSQL and DuckDB both read one (F429): {@code INTERVAL '-3' MONTH}, its
   * sign inside the text and one plain unit after it.
   *
   * <p>Calcite writes the sign before the text, {@code INTERVAL -'3' MONTH}, a syntax error in both, and
   * {@code '1-2' YEAR TO MONTH}, which DuckDB has not. Worse, it counts the text of {@code INTERVAL '3'
   * QUARTER} in months and still writes the unit as {@code QUARTER}: {@code '9' QUARTER}, which PostgreSQL
   * refuses and DuckDB reads as 27 months, and {@code INTERVAL '2' WEEK} the same way as 14 weeks. So the
   * unit is taken from the interval's type, which is what the text counts, and an interval of several
   * fields is written in months or in seconds. The length is the same: no interval written here is added
   * where a day is not 24 hours, since a timestamp with a time zone is moved in UTC ({@link
   * UtcTimestamps}). Measured on both on 2026-12-23.
   */
  private static void unparseInterval(SqlWriter writer, SqlIntervalLiteral literal) {
    SqlIntervalLiteral.IntervalValue value =
        literal.getValueAs(SqlIntervalLiteral.IntervalValue.class);
    org.apache.calcite.sql.type.SqlTypeName type = value.getIntervalQualifier().typeName();
    String text = value.getIntervalLiteral().trim();
    TimeUnit unit = type.getStartUnit();
    BigDecimal length;
    if (type.getStartUnit() == type.getEndUnit()) {
      length = new BigDecimal(text);
    } else {
      unit = type.getEndUnit() == TimeUnit.MONTH ? TimeUnit.MONTH : TimeUnit.SECOND;
      // A unit's multiplier counts months for a year, and milliseconds for a day and what is shorter.
      length = BigDecimal.ZERO;
      TimeUnit field = type.getStartUnit();
      for (String part : text.split("[ :-]")) {
        length = length.add(new BigDecimal(part).multiply(field.multiplier));
        field = next(field);
      }
      length = length.divide(unit.multiplier);
    }

    writer.keyword("INTERVAL");
    writer.literal("'" + (value.getSign() < 0 ? length.negate() : length).toPlainString() + "'");
    writer.keyword(unit.name());
  }

  /** The unit of the field after one of this, in an interval of several: {@code DAY TO SECOND}. */
  private static TimeUnit next(TimeUnit unit) {
    return switch (unit) {
      case YEAR -> TimeUnit.MONTH;
      case DAY -> TimeUnit.HOUR;
      case HOUR -> TimeUnit.MINUTE;
      default -> TimeUnit.SECOND;
    };
  }

  /**
   * {@code TIMESTAMP WITH TIME ZONE} in a cast, for PostgreSQL and DuckDB (F427). Calcite spells the
   * type {@code TIMESTAMP(p) WITH LOCAL TIME ZONE}, a syntax error in both. PostgreSQL takes the
   * precision, and DuckDB, which keeps six digits, refuses one. Null for any other type.
   */
  private static @Nullable SqlNode zonedCastSpec(RelDataType type, boolean withPrecision) {
    if (!UtcTimestamps.isInstant(type)) {
      return null;
    }
    return new SqlDataTypeSpec(
        new SqlBasicTypeNameSpec(
            org.apache.calcite.sql.type.SqlTypeName.TIMESTAMP_TZ,
            withPrecision ? type.getPrecision() : RelDataType.PRECISION_NOT_SPECIFIED,
            SqlParserPos.ZERO),
        SqlParserPos.ZERO);
  }

  /**
   * An instant's literal with its zone, {@code TIMESTAMP WITH TIME ZONE '2026-02-01 01:00:00+00:00'}
   * (F427), or false for any other literal. Calcite writes {@code WITH LOCAL TIME ZONE}, which neither
   * PostgreSQL nor DuckDB parses, and no zone, which both would read in the session's.
   */
  private static boolean unparseInstant(SqlWriter writer, SqlAbstractDateTimeLiteral literal) {
    if (literal.getTypeName()
        != org.apache.calcite.sql.type.SqlTypeName.TIMESTAMP_WITH_LOCAL_TIME_ZONE) {
      return false;
    }
    writer.literal("TIMESTAMP WITH TIME ZONE '" + literal.toFormattedString() + "+00:00'");
    return true;
  }

  /** DuckDB, with the fetch spelled the way DuckDB documents it. */
  public static final class DuckDb extends DuckDBSqlDialect {
    public DuckDb(Context context) {
      super(context);
    }

    /**
     * No literal in {@code GROUP BY} (F316): DuckDB reads an integer there as a column position, as
     * SQLite does ("Binder Error: GROUP BY clause cannot contain aggregates!" for a constant key
     * beside a {@code SUM}). See {@link Sqlite#supportsGroupByLiteral()}.
     */
    @Override
    public boolean supportsGroupByLiteral() {
      return false;
    }

    /**
     * {@code LIMIT count OFFSET start}. Calcite's own {@code DuckDBSqlDialect} inherits the ANSI
     * {@code FETCH NEXT n ROWS ONLY} from {@code SqlDialect}; this is the same clause DuckDB
     * actually documents, and the same one {@code SqliteSqlDialect} emits, so the two dialects'
     * goldens differ only where the engines differ.
     */
    @Override
    public void unparseOffsetFetch(SqlWriter writer, @Nullable SqlNode offset, @Nullable SqlNode fetch) {
      unparseFetchUsingLimit(writer, offset, fetch);
    }

    /**
     * An integer {@code DIVIDE} is spelled {@code a // b}, bracketed (F27, ADR 0027).
     *
     * <p>The substitution itself is {@link SourceDialects#integerDivision}'s, made on the pushed
     * subtree where the result type is still known; by the time a {@code SqlCall} reaches a writer
     * there is no type on it to decide from. What is left here is the same job {@link Sqlite}'s
     * {@code MOD} override does: emit the substitute, and bracket it.
     *
     * <p><b>The parentheses are V54's, for V54's reason.</b> {@link SqlSyntax#BINARY} groups the
     * <em>operands</em> by the operator it is handed, and {@code SqlCall.unparse} has already
     * decided about the call's own parentheses from that operator's precedence. Bracketing the
     * substituted call unconditionally makes the emitted SQL independent of both — of how the
     * surrounding operators bind, and of whether a future DuckDB gives {@code //} a precedence it
     * does not have today. It costs one pair of parentheses that a reader can see in the golden.
     */
    @Override
    public void unparseCall(SqlWriter writer, SqlCall call, int leftPrec, int rightPrec) {
      if (call.getOperator() == SqlStdOperatorTable.TRUNCATE) {
        unparseTrunc(writer, call);
        return;
      }

      // DuckDB's ^ is a power; its exclusive or is a function, XOR(a, b).
      if (call.getOperator() == ChalkOperatorTable.BITXOR) {
        SqlWriter.Frame frame = writer.startFunCall("XOR");
        for (SqlNode operand : call.getOperandList()) {
          writer.sep(",");
          operand.unparse(writer, 0, 0);
        }
        writer.endFunCall(frame);
        return;
      }
      if (unparseBits(writer, call, "")) {
        return;
      }

      if (call.getOperator() == INTEGER_DIVIDE) {
        SqlWriter.Frame frame = writer.startList("(", ")");
        SqlSyntax.BINARY.unparse(writer, INTEGER_DIVIDE, call, 0, 0);
        writer.endList(frame);
        return;
      }

      super.unparseCall(writer, call, leftPrec, rightPrec);
    }

    /** A cast is written as the plan has it (F303): see {@link Ansi#supportsImplicitTypeCoercion}. */
    @Override
    public boolean supportsImplicitTypeCoercion(RexCall call) {
      return false;
    }

    @Override
    public @Nullable SqlNode getCastSpec(RelDataType type) {
      if (SqlTypeUtil.isBinary(type)) {
        return named("BLOB", type);
      }
      SqlNode zoned = zonedCastSpec(type, false);
      SqlNode chalk = zoned != null ? zoned : castSpec(type);
      return chalk != null ? chalk : super.getCastSpec(type);
    }

    @Override
    public void unparseDateTimeLiteral(
        SqlWriter writer, SqlAbstractDateTimeLiteral literal, int leftPrec, int rightPrec) {
      if (!unparseInstant(writer, literal)) {
        super.unparseDateTimeLiteral(writer, literal, leftPrec, rightPrec);
      }
    }

    @Override
    public void unparseSqlIntervalLiteral(
        SqlWriter writer, SqlIntervalLiteral literal, int leftPrec, int rightPrec) {
      unparseInterval(writer, literal);
    }

    @Override
    public String toString() {
      return "ChalkDuckDbSqlDialect";
    }
  }

  /** PostgreSQL, with the same cast spelling: it does not take a character set in a cast either. */
  public static final class Postgres extends org.apache.calcite.sql.dialect.PostgresqlSqlDialect {
    public Postgres(Context context) {
      super(context);
    }

    /**
     * The aggregate as it is. Calcite writes a {@code MAX} of a boolean as {@code BOOL_OR} here, and for
     * one with a {@code FILTER} it writes {@code BOOL_AND(MAX(x))}, which PostgreSQL refuses. The
     * aggregate already has PostgreSQL's name by the time it is written ({@link
     * SourceDialects#booleanExtremum}), its {@code FILTER} with it.
     */
    @Override
    public SqlNode rewriteMaxMinExpr(SqlNode aggregate, org.apache.calcite.rel.type.RelDataType type) {
      return aggregate;
    }

    /**
     * A two-operand {@code LIKE} written with {@code ESCAPE ''} (D315, F150). PostgreSQL's LIKE
     * takes a backslash as its escape when no ESCAPE clause names one, and Chalk's — the SQL
     * standard's, and Calcite's — has no escape character at all, so {@code 'KB\_%'} would match
     * {@code KB_1} there and {@code KB\x1} here. {@code ESCAPE ''} is PostgreSQL's own spelling
     * of "no escape character". Every LIKE-kind operator is covered — {@code NOT LIKE} and the
     * case-insensitive pair share the default — and a call that names its escape is written as it
     * is.
     *
     * <p>{@code STARTS_WITH(s, 'ab')} is spelled {@code (s LIKE 'ab%' ESCAPE '!')}, and
     * {@code ENDS_WITH} with the {@code %} first (F323). PostgreSQL has a {@code starts_with} but
     * no {@code ends_with}, and the LIKE is the form an index can answer a prefix from: one built
     * with the C collation or {@code text_pattern_ops}. Its LIKE matches code points under any
     * deterministic collation (D315), which is the condition the PostgreSQL preset claims the two
     * functions under. {@code !} is the escape rather than a backslash, so the SQL reads the same
     * whatever {@code standard_conforming_strings} says; {@code !}, {@code %} and {@code _} in the
     * text are escaped with it, a parameter's in the SQL, with {@code REPLACE}.
     */
    @Override
    public void unparseCall(SqlWriter writer, SqlCall call, int leftPrec, int rightPrec) {
      if (call.getOperator() == SqlStdOperatorTable.TRUNCATE) {
        unparseTrunc(writer, call);
        return;
      }

      if (unparseBits(writer, call, "#")) {
        return;
      }

      if (isAffixTest(call)) {
        SqlCall like =
            SqlStdOperatorTable.LIKE.createCall(
                SqlParserPos.ZERO,
                call.operand(0),
                affixPattern(call, "%", LIKE_ESCAPES),
                SqlLiteral.createCharString("!", SqlParserPos.ZERO));
        SqlWriter.Frame frame = writer.startList("(", ")");
        super.unparseCall(writer, like, 0, 0);
        writer.endList(frame);
        return;
      }

      if (call.getOperator() instanceof org.apache.calcite.sql.fun.SqlLikeOperator
          && call.getKind() == SqlKind.LIKE
          && call.operandCount() == 2) {
        SqlCall escaped =
            call.getOperator()
                .createCall(
                    call.getParserPosition(),
                    call.operand(0),
                    call.operand(1),
                    org.apache.calcite.sql.SqlLiteral.createCharString("", SqlParserPos.ZERO));
        super.unparseCall(writer, escaped, leftPrec, rightPrec);
        return;
      }

      super.unparseCall(writer, call, leftPrec, rightPrec);
    }

    /** A cast is written as the plan has it (F303): see {@link Ansi#supportsImplicitTypeCoercion}. */
    @Override
    public boolean supportsImplicitTypeCoercion(RexCall call) {
      return false;
    }

    @Override
    public @Nullable SqlNode getCastSpec(RelDataType type) {
      if (SqlTypeUtil.isBinary(type)) {
        return named("BYTEA", type);
      }
      SqlNode zoned = zonedCastSpec(type, true);
      SqlNode chalk = zoned != null ? zoned : castSpec(type);
      return chalk != null ? chalk : super.getCastSpec(type);
    }

    @Override
    public void unparseDateTimeLiteral(
        SqlWriter writer, SqlAbstractDateTimeLiteral literal, int leftPrec, int rightPrec) {
      if (!unparseInstant(writer, literal)) {
        super.unparseDateTimeLiteral(writer, literal, leftPrec, rightPrec);
      }
    }

    @Override
    public void unparseSqlIntervalLiteral(
        SqlWriter writer, SqlIntervalLiteral literal, int leftPrec, int rightPrec) {
      unparseInterval(writer, literal);
    }

    @Override
    public String toString() {
      return "ChalkPostgresqlSqlDialect";
    }
  }

  /**
   * MySQL: Calcite's stock dialect with the spellings MySQL reads differently from the SQL standard
   * written its own way (design 89). Everything else is the stock dialect's answer, and the checks
   * that ask whether a dialect is MySQL's still see it as one.
   */
  public static final class MySql extends org.apache.calcite.sql.dialect.MysqlSqlDialect {
    private static final java.util.Set<org.apache.calcite.sql.SqlOperator> BITWISE =
        java.util.Set.of(
            ChalkOperatorTable.BITAND,
            ChalkOperatorTable.BITOR,
            ChalkOperatorTable.BITXOR,
            ChalkOperatorTable.BITNOT);

    public MySql(Context context) {
      super(context);
    }

    /**
     * {@code a || b} is written {@code CONCAT(a, b)} (F335), a chain as one call. Without {@code
     * PIPES_AS_CONCAT} in {@code sql_mode}, which MySQL's default leaves out, {@code ||} is a
     * logical OR: projected it answered 0 or 1, and {@code a || '-' || b = 'a-b'} parsed as an OR
     * whose {@code =} binds tighter, matching no row Chalk matches. MySQL's {@code CONCAT} is NULL
     * when an argument is, as {@code ||} is.
     *
     * <p>A two-operand {@code LIKE} is written with {@code ESCAPE ''} (F337), as PostgreSQL's is
     * (D315). MySQL's LIKE takes a backslash as its escape when no ESCAPE clause names one, and
     * Chalk's has none, so {@code LIKE 'a\%'} matched {@code a\%b} in Chalk and nothing in MySQL.
     * MySQL reads {@code ESCAPE ''} as no escape character (measured on 8.4 and 9.7). A call that
     * names its escape is written as it is.
     */
    @Override
    public void unparseCall(SqlWriter writer, SqlCall call, int leftPrec, int rightPrec) {
      if (BITWISE.contains(call.getOperator())) {
        // MySQL computes in an unsigned 64 bits, where BITNOT(0) is 18446744073709551615.
        SqlWriter.Frame cast = writer.startFunCall("CAST");
        unparseBits(writer, call, "^");
        writer.sep("AS");
        writer.literal("SIGNED");
        writer.endFunCall(cast);
        return;
      }

      if (call.getOperator() == SqlStdOperatorTable.CONCAT) {
        java.util.List<SqlNode> parts = new java.util.ArrayList<>();
        concatenated(call, parts);
        super.unparseCall(
            writer,
            SqlLibraryOperators.CONCAT_FUNCTION.createCall(call.getParserPosition(), parts),
            leftPrec,
            rightPrec);
        return;
      }

      if (call.getOperator() instanceof org.apache.calcite.sql.fun.SqlLikeOperator
          && call.getKind() == SqlKind.LIKE
          && call.operandCount() == 2) {
        SqlCall escaped =
            call.getOperator()
                .createCall(
                    call.getParserPosition(),
                    call.operand(0),
                    call.operand(1),
                    SqlLiteral.createCharString("", SqlParserPos.ZERO));
        super.unparseCall(writer, escaped, leftPrec, rightPrec);
        return;
      }

      super.unparseCall(writer, call, leftPrec, rightPrec);
    }

    /** The operands of a chain of {@code ||}, in order. */
    private static void concatenated(SqlNode node, java.util.List<SqlNode> parts) {
      if (node instanceof SqlCall call && call.getOperator() == SqlStdOperatorTable.CONCAT) {
        for (SqlNode operand : call.getOperandList()) {
          concatenated(operand, parts);
        }
        return;
      }

      parts.add(node);
    }

    /** A binary type is {@code BINARY} in a MySQL cast, which has no {@code VARBINARY}. */
    @Override
    public @Nullable SqlNode getCastSpec(RelDataType type) {
      return SqlTypeUtil.isBinary(type) ? named("BINARY", type) : super.getCastSpec(type);
    }

    @Override
    public String toString() {
      return "ChalkMysqlSqlDialect";
    }
  }

  /**
   * Oracle, 18c and later (design 93, D402): Calcite's stock dialect, which already writes by the
   * server's major version — a boolean literal as a condition before 23, {@code OFFSET … FETCH}
   * from 12 — with the spellings Oracle refuses or reads otherwise written its own way.
   */
  public static final class Oracle extends org.apache.calcite.sql.dialect.OracleSqlDialect {
    /** The widest {@code VARCHAR2} every Oracle takes, under {@code MAX_STRING_SIZE = STANDARD}. */
    static final int MAX_VARCHAR2 = 4000;

    public Oracle(Context context) {
      super(context);
    }

    /**
     * {@code CHAR_LENGTH(s)} is written {@code LENGTH(s)} (F393): Oracle has no {@code CHAR_LENGTH}
     * (ORA-00904), and its {@code LENGTH} counts characters ({@code LENGTH('café')} is 4, measured on
     * 26ai).
     */
    @Override
    public void unparseCall(SqlWriter writer, SqlCall call, int leftPrec, int rightPrec) {
      // TRUNCATE is Oracle's TRUNC, which cuts a NUMBER towards zero as Chalk does.
      if (call.getOperator() == SqlStdOperatorTable.TRUNCATE) {
        unparseTrunc(writer, call);
        return;
      }

      if (call.getKind() == SqlKind.CHAR_LENGTH) {
        SqlWriter.Frame frame = writer.startFunCall("LENGTH");
        call.operand(0).unparse(writer, 0, 0);
        writer.endFunCall(frame);
        return;
      }

      // Bytes cast to bytes are the bytes. A RAW must have a length, and any would be a limit.
      if (call.getKind() == SqlKind.CAST
          && call.operand(1) instanceof SqlDataTypeSpec spec
          && spec.getTypeName().getSimple().equals(RAW)
          && !org.apache.calcite.sql.SqlUtil.isNullLiteral(call.operand(0), false)) {
        call.operand(0).unparse(writer, leftPrec, rightPrec);
        return;
      }

      super.unparseCall(writer, call, leftPrec, rightPrec);
    }

    /** The widest {@code RAW} every Oracle takes. */
    private static final String RAW = "RAW(2000)";

    /**
     * Casts in Oracle's own types (F393). A string is a {@code VARCHAR2} of at most 4,000 bytes:
     * Calcite's {@code VARCHAR(65536)} is past every Oracle's limit (ORA-00910). A double is a
     * {@code BINARY_DOUBLE} and a float a {@code BINARY_FLOAT}, Oracle's IEEE types: the stock
     * dialect's {@code DOUBLE PRECISION} is a decimal {@code FLOAT(126)}, which would compute in
     * decimal what Chalk computes in binary.
     */
    @Override
    public @Nullable SqlNode getCastSpec(RelDataType type) {
      String spelled =
          switch (type.getSqlTypeName()) {
            case VARCHAR, CHAR -> "VARCHAR2("
                + (type.getPrecision() > 0 && type.getPrecision() <= MAX_VARCHAR2 ? type.getPrecision() : MAX_VARCHAR2)
                + ")";
            case DOUBLE -> "BINARY_DOUBLE";
            case REAL, FLOAT -> "BINARY_FLOAT";
            case BINARY, VARBINARY -> RAW;
            default -> null;
          };
      if (spelled == null) {
        return super.getCastSpec(type);
      }
      return new SqlDataTypeSpec(
          new org.apache.calcite.sql.SqlAlienSystemTypeNameSpec(spelled, type.getSqlTypeName(), SqlParserPos.ZERO),
          SqlParserPos.ZERO);
    }

    /** A cast is written as the plan has it (F303): see {@link Ansi#supportsImplicitTypeCoercion}. */
    @Override
    public boolean supportsImplicitTypeCoercion(RexCall call) {
      return false;
    }

    @Override
    public String toString() {
      return "ChalkOracleSqlDialect";
    }
  }

  /**
   * SQL Server, whose bytes of any length are {@code VARBINARY(MAX)}: a cast to {@code VARBINARY} alone
   * keeps 30. The form is its documented one; ChalkQL has not been measured on SQL Server.
   */
  public static final class SqlServer extends org.apache.calcite.sql.dialect.MssqlSqlDialect {
    public SqlServer(Context context) {
      super(context);
    }

    @Override
    public @Nullable SqlNode getCastSpec(RelDataType type) {
      return SqlTypeUtil.isBinary(type) ? named("VARBINARY(MAX)", type) : super.getCastSpec(type);
    }
  }

  /** Whether a dialect is one Chalk defined, for diagnostics. */
  /** ANSI, keeping the plan's casts (F303). */
  public static final class Ansi extends org.apache.calcite.sql.dialect.AnsiSqlDialect {
    public Ansi(Context context) {
      super(context);
    }

    /**
     * A cast in a comparison is written out (F303). Calcite's writer drops a {@code CAST} of a
     * character value compared with something not cast wherever the dialect says it coerces
     * implicitly, which by default it says of every character value: {@code CAST(level AS INTEGER) <= 2}
     * went out as {@code level <= 2}. DuckDB and PostgreSQL refuse that; SQLite compares it as text,
     * where {@code '10' <= '2'} is true, and answers wrongly without a word. No dialect Chalk builds
     * claims it: a profile's {@code implicit_coercion_matches} is about where a cast must be added,
     * and a cast the plan already has is never taken away. A stock Calcite dialect, built for a preset
     * Chalk does not tune, keeps Calcite's own answer.
     */
    @Override
    public boolean supportsImplicitTypeCoercion(RexCall call) {
      return false;
    }
  }

  public static boolean isChalkDefined(SqlDialect dialect) {
    return dialect instanceof Sqlite || dialect instanceof DuckDb;
  }
}
