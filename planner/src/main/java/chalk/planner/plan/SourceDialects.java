package chalk.planner.plan;

import chalk.ir.v1.DialectProfile;
import chalk.ir.v1.IdentifierCasing;
import chalk.ir.v1.IdentifierQuoting;
import chalk.planner.types.ChalkTypeSystem;
import com.google.common.collect.ImmutableList;
import java.lang.reflect.Constructor;
import java.util.ArrayList;
import java.util.EnumSet;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;
import org.apache.calcite.avatica.util.Casing;
import org.apache.calcite.config.NullCollation;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexLiteral;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.sql.SqlDialect;
import org.apache.calcite.sql.SqlIdentifier;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlLiteral;
import org.apache.calcite.sql.SqlNodeList;
import org.apache.calcite.sql.SqlOperator;
import org.apache.calcite.sql.SqlSelect;
import org.apache.calcite.sql.dialect.PostgresqlSqlDialect;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.sql.type.SqlTypeUtil;
import org.apache.calcite.sql.validate.SqlConformanceEnum;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * The {@code SqlDialect} a source's SQL is generated with (D82, §2), built from its {@link
 * DialectProfile}.
 *
 * <p>V33's answer, verified against the 1.42 jar rather than assumed: Calcite ships <b>39</b>
 * dialects, and {@code SqliteSqlDialect} and {@code DuckDBSqlDialect} are both among them — the
 * design expected Chalk to write those two from scratch and it does not have to. What Chalk defines
 * is two thin subclasses ({@link ChalkSqlDialects}) and the {@code SqlDialect.Context} every dialect
 * is constructed with, so the profile's identifier quoting, casing, case sensitivity, conformance
 * and null placement reach the generated SQL rather than the dialect's own defaults. That is the
 * whole of "the profile's fields override the preset".
 *
 * <p>D249 (design 31, ADR 0032) widens {@link #of} beyond the four tuned presets: a name that is one
 * of Calcite's own {@code SqlDialect.DatabaseProduct} constants gets that product's stock dialect
 * class, over the same per-profile {@link SqlDialect.Context} the tuned ones are built from. {@link
 * #presets()} is the same resolution run over every {@code DatabaseProduct}, for {@code GetInfo}
 * (D248) rather than for one profile.
 */
public final class SourceDialects {
  private SourceDialects() {}

  /** The tuned presets' own {@code DatabaseProduct}s, so {@link #presets()} does not list them twice. */
  private static final Set<SqlDialect.DatabaseProduct> TUNED_PRODUCTS =
      EnumSet.of(
          SqlDialect.DatabaseProduct.SQLITE,
          SqlDialect.DatabaseProduct.DUCKDB,
          SqlDialect.DatabaseProduct.POSTGRESQL,
          SqlDialect.DatabaseProduct.ORACLE);

  /** The dialect for one source. Never null; an unknown name is ANSI. */
  public static SqlDialect of(DialectProfile profile) {
    SqlDialect.Context context = contextFor(profile);
    String name = profile.getDialect().toLowerCase(Locale.ROOT);
    return switch (name) {
      case "sqlite" -> new ChalkSqlDialects.Sqlite(context.withDatabaseProduct(
          SqlDialect.DatabaseProduct.SQLITE));
      case "duckdb" -> new ChalkSqlDialects.DuckDb(context.withDatabaseProduct(
          SqlDialect.DatabaseProduct.DUCKDB));
      case "postgresql", "postgres" -> new ChalkSqlDialects.Postgres(context.withDatabaseProduct(
          SqlDialect.DatabaseProduct.POSTGRESQL));
      case "ansi" -> new ChalkSqlDialects.Ansi(context);
      case "mysql" -> new ChalkSqlDialects.MySql(context.withDatabaseProduct(
          SqlDialect.DatabaseProduct.MYSQL));
      case "oracle" -> new ChalkSqlDialects.Oracle(context.withDatabaseProduct(
          SqlDialect.DatabaseProduct.ORACLE));
      default -> {
        SqlDialect.DatabaseProduct product = parseProduct(name);
        SqlDialect stock = product == null ? null : stockDialect(product, context);
        yield stock != null ? stock : new ChalkSqlDialects.Ansi(context);
      }
    };
  }

  /**
   * Every preset {@link #of} accepts, for {@code GetInfo} (D248) rather than for one profile: the
   * four tuned ones, then every other {@code DatabaseProduct} {@link #of} can actually build —
   * {@link #stockDialect} is the same resolution {@code of}'s {@code default} arm runs, so this list
   * and what {@code of} does for a name in it can never disagree. Computed once: nothing here reads
   * a profile, and Calcite's own dialect constructors run to answer the constructibility question,
   * so a lazily-cached list beats redoing that on every {@code GetInfo} call.
   */
  public static List<DialectPreset> presets() {
    return PRESETS;
  }

  private static final List<DialectPreset> PRESETS = computePresets();

  private static List<DialectPreset> computePresets() {
    List<DialectPreset> presets = new ArrayList<>();
    presets.add(new DialectPreset("sqlite", "SQLITE", true, List.of()));
    presets.add(new DialectPreset("duckdb", "DUCKDB", true, List.of()));
    presets.add(new DialectPreset("postgresql", "POSTGRESQL", true, List.of("postgres")));
    presets.add(new DialectPreset("oracle", "ORACLE", true, List.of()));
    presets.add(new DialectPreset("ansi", "", true, List.of()));
    for (SqlDialect.DatabaseProduct product : SqlDialect.DatabaseProduct.values()) {
      // The tuned three are already listed above, under the name the profile actually spells; an
      // untuned product's own preset name is its enum constant, lower case ("big_query" for
      // BIG_QUERY, D249's example), never a spelling a host would have to guess.
      if (TUNED_PRODUCTS.contains(product)) {
        continue;
      }
      // JETHRO excluded here (V196, ADR 0032): Calcite's own default factory for it throws rather
      // than returning an instance to build a preset from, so it is not a name this sidecar accepts
      // — the same as any other name stockDialect cannot resolve.
      if (stockDialect(product, SqlDialect.EMPTY_CONTEXT) == null) {
        continue;
      }
      presets.add(
          new DialectPreset(product.name().toLowerCase(Locale.ROOT), product.name(), false, List.of()));
    }
    return List.copyOf(presets);
  }

  /** One name {@link #of} accepts, and what {@code GetInfo} (D248) says about it. */
  public record DialectPreset(String name, String databaseProduct, boolean tuned, List<String> aliases) {}

  /**
   * Whether {@code name} is one of the presets {@link #presets()} lists — a tuned preset (aliases
   * included), {@code ansi}, or a {@code DatabaseProduct} this build can actually construct — rather
   * than a name {@link #of} would silently plan as ANSI (D256). Empty is not covered here: it is
   * ANSI by its own rule (D249) and untouched by D256, so a caller checking a profile's {@code
   * dialect} decides separately what to do with an empty one.
   */
  public static boolean isAccepted(String name) {
    String lower = name.toLowerCase(Locale.ROOT);
    if (lower.equals("sqlite")
        || lower.equals("duckdb")
        || lower.equals("postgresql")
        || lower.equals("postgres")
        || lower.equals("ansi")) {
      return true;
    }
    SqlDialect.DatabaseProduct product = parseProduct(lower);
    return product != null && stockDialect(product, SqlDialect.EMPTY_CONTEXT) != null;
  }

  /** The accepted preset names, in {@link #presets()}'s order — for a message naming what would
   * have worked (D256). */
  public static List<String> presetNames() {
    return PRESETS.stream().map(DialectPreset::name).toList();
  }

  /**
   * {@code name} as a {@code DatabaseProduct} constant — case-insensitively, {@code -} and {@code _}
   * both accepted (D249, so {@code "BIG-QUERY"} and {@code "big_query"} both reach {@code
   * BIG_QUERY}) — or null when it is neither.
   */
  private static SqlDialect.@Nullable DatabaseProduct parseProduct(String name) {
    try {
      return SqlDialect.DatabaseProduct.valueOf(name.toUpperCase(Locale.ROOT).replace('-', '_'));
    } catch (IllegalArgumentException notAProduct) {
      return null;
    }
  }

  /**
   * Calcite's stock dialect for {@code product}, built over {@code context} exactly as the tuned
   * presets are — or, when that product's dialect class has no public {@code (Context)}
   * constructor, Calcite's own context-free default for it; or null when even that cannot be
   * produced.
   *
   * <p>V195 (ADR 0032), verified on the pinned snapshot rather than assumed as D249 asked: Calcite
   * has 40 {@code DatabaseProduct} constants, and every one but {@code JETHRO} has a dialect class
   * with a public {@code (Context)} constructor — {@code UNKNOWN} and {@code SQLSTREAM} included,
   * both by the bare {@code SqlDialect} class itself, which has one — so the context-free fallback
   * this method still carries is untested by anything this sidecar ships today; it stays because a
   * future Calcite upgrade is exactly the kind of change that would start needing it, silently, if
   * it were not here.
   *
   * <p>V196 (ADR 0032): {@code JETHRO.getDialect()} itself throws {@code RuntimeException("Jethro
   * does not support simple creation")} — Calcite's own comment on {@code JethroDataSqlDialect} says
   * a real one needs a live connection's {@code JethroInfoCache}, which nothing here has — so this
   * method returns null for it before ever reaching the constructor question, and {@link #of} and
   * {@link #presets()} both treat {@code "jethro"} as a name they do not accept, the same as any
   * other unmatched name.
   */
  private static @Nullable SqlDialect stockDialect(
      SqlDialect.DatabaseProduct product, SqlDialect.Context context) {
    if (product == SqlDialect.DatabaseProduct.MSSQL) {
      return new ChalkSqlDialects.SqlServer(context.withDatabaseProduct(product));
    }
    SqlDialect sample;
    try {
      sample = product.getDialect();
    } catch (RuntimeException calciteRefuses) {
      return null;
    }
    Class<? extends SqlDialect> dialectClass = sample.getClass();
    try {
      Constructor<? extends SqlDialect> constructor = dialectClass.getConstructor(SqlDialect.Context.class);
      return constructor.newInstance(context.withDatabaseProduct(product));
    } catch (ReflectiveOperationException noPublicContextConstructor) {
      return sample;
    }
  }

  /**
   * Whether a {@code FULL JOIN} may be sent to this dialect (F339): only as written. For a dialect
   * that says it has none, Calcite writes one as two left joins, and that is another join. Where the
   * keys can't be NULL it loses every row found only on the right, and MySQL refuses it for the
   * column names it repeats ({@code ERROR 1060}). Such a dialect's join stays in Chalk.
   */
  public static boolean writesFullJoin(SqlDialect dialect) {
    return dialect.supportsJoinType(org.apache.calcite.rel.core.JoinRelType.FULL);
  }

  /**
   * The operator this dialect spells an <em>integer</em> division with, or null where {@code /}
   * over two integers already is one (F27, ADR 0027).
   *
   * <p>Measured on 2026-09-11: SQLite 3.53.3 and PostgreSQL 16 both answer {@code -7 / 3 = -2} in
   * an integer type, truncating towards zero exactly as Chalk does, so nothing is substituted for
   * them and nothing about their generated SQL changes. DuckDB 1.5.1 answers
   * {@code -2.3333333333333335} in a DOUBLE — its {@code /} is real division whatever the operands
   * are — and {@link ChalkSqlDialects#INTEGER_DIVIDE} is the operator that means there what
   * {@code /} means everywhere else.
   *
   * <p>Substituting on the <em>result type</em> rather than on the operand types is the point: it
   * is the type Chalk declared for the column the expression produces, so the substitution happens
   * exactly where a DOUBLE would otherwise have to satisfy it — in a projection that reaches the
   * client, and in a predicate that never does, where the wrong answer would have been silent.
   */
  /**
   * Whether this dialect's {@code SUM} over an integer answers in a wider type than its argument
   * (F57): DuckDB sums any integer into a {@code HUGEINT}, and PostgreSQL sums a 32-bit integer
   * into a 64-bit one and a 64-bit one into a {@code NUMERIC}. MySQL sums any exact integer into a
   * {@code DECIMAL}: {@code SUM} of a {@code BIGINT} is {@code DECIMAL(41,0)} (F338, measured on
   * 8.4.13 and 9.7.4). The scan contract reads a column by the type the plan declares, so the writer
   * casts such a sum back to the aggregate's own type where this is true (D388 (b)); SQLite and the
   * ANSI rendering keep the argument's type and need nothing.
   */
  public static boolean widensIntegerSums(SqlDialect dialect) {
    return dialect instanceof ChalkSqlDialects.DuckDb
        || dialect instanceof ChalkSqlDialects.Postgres
        || dialect instanceof org.apache.calcite.sql.dialect.MysqlSqlDialect;
  }

  /**
   * Whether this dialect's cast of a sum back to an integer clamps a value out of range rather than
   * failing (F338). MySQL's {@code CAST(x AS SIGNED)} of a {@code DECIMAL} beyond {@code BIGINT}
   * answers the nearest bound, with only a warning, even under a strict {@code sql_mode}, since that
   * governs writes, not a {@code SELECT} (measured on 8.4.13 and 9.7.4): a sum of 1.8e19 came back as
   * 9223372036854775807. Where Chalk, PostgreSQL and DuckDB raise an overflow, that would be a silent
   * wrong answer, so the writer guards the cast there.
   */
  public static boolean clampsIntegerSumCasts(SqlDialect dialect) {
    return dialect instanceof org.apache.calcite.sql.dialect.MysqlSqlDialect;
  }

  public static @Nullable SqlOperator integerDivision(SqlDialect dialect) {
    if (dialect instanceof ChalkSqlDialects.DuckDb) {
      return ChalkSqlDialects.INTEGER_DIVIDE;
    }
    // F391: Oracle's `/` divides two integers exactly; TRUNC of the quotient is Chalk's division.
    if (dialect instanceof ChalkSqlDialects.Oracle) {
      return ChalkSqlDialects.ORACLE_INTEGER_DIVIDE;
    }
    // F334: MySQL's `/` divides two integers as decimals; its DIV truncates as Chalk's division does.
    return dialect instanceof org.apache.calcite.sql.dialect.MysqlSqlDialect ? ChalkSqlDialects.MYSQL_DIV : null;
  }

  /**
   * Whether this call is a cast to an integer of a value that can carry a fraction — a decimal with
   * a scale, or a floating-point number (F336). Chalk rounds a decimal half away from zero and a
   * double or a float half to even (D388); {@link #castsToIntegerAsChalkDoes} says whether a dialect
   * is sent it.
   */
  public static boolean castDropsAFraction(RexCall call) {
    if (call.getKind() != SqlKind.CAST
        || call.getOperands().size() != 1
        || !SqlTypeUtil.isIntType(call.getType())) {
      return false;
    }
    RelDataType from = call.getOperands().get(0).getType();
    return SqlTypeUtil.isApproximateNumeric(from)
        || (SqlTypeUtil.isDecimal(from) && from.getScale() > 0);
  }

  /**
   * Whether this dialect casts a {@code from} that can carry a fraction to an integer as Chalk does,
   * so the cast may be sent as written (F336, D388). Chalk rounds a decimal half away from zero and
   * a double or a float half to even. Measured on 2026-12-16: PostgreSQL 16.13 and DuckDB (through
   * DuckDB.NET 1.5.5) cast both so. SQLite truncates, so the cast stays here, as it does for every
   * dialect Chalk has not measured.
   */
  public static boolean castsToIntegerAsChalkDoes(SqlDialect dialect, RelDataType from) {
    // Oracle casts a NUMBER half away from zero, as Chalk does a decimal, and is sent a double's cast
    // over ROUND of a binary double, half to even, as Chalk does a double (design 93).
    return dialect instanceof ChalkSqlDialects.Postgres
        || dialect instanceof ChalkSqlDialects.DuckDb
        || dialect instanceof ChalkSqlDialects.Oracle;
  }

  /**
   * Whether this dialect's {@code SUBSTRING(x, 1, n)} keeps the first {@code n} code points, as
   * Chalk's does (F465). Measured on 2026-12-24 on SQLite 3.53, DuckDB, PostgreSQL 16, MySQL 8.4 and
   * Oracle 26ai: characters past the first 65,536, combining marks and joined emoji, a text shorter
   * than n, an empty one, and n = 0.
   */
  public static boolean cutsTextAsChalkDoes(SqlDialect dialect) {
    return dialect instanceof ChalkSqlDialects.Sqlite
        || dialect instanceof ChalkSqlDialects.DuckDb
        || dialect instanceof ChalkSqlDialects.Postgres
        || dialect instanceof ChalkSqlDialects.MySql
        || dialect instanceof ChalkSqlDialects.Oracle;
  }

  /**
   * Whether this dialect answers a function over binary values as Chalk does, which counts and joins
   * their bytes. Measured on 2026-12-24 on PostgreSQL 16, MySQL 8.4, SQLite 3.53 and DuckDB. DuckDB has
   * no {@code SUBSTRING} or {@code POSITION} of a blob. Oracle's functions read the hexadecimal digits
   * of a {@code RAW}, and it answers none of these alike. SQLite's {@code ||} of two blobs is a text, and
   * its {@code SUBSTR} of an empty blob is NULL. A function that picks one of its values changes none,
   * and is sent anywhere.
   */
  public static boolean answersOverBytesAsChalkDoes(
      SqlDialect dialect, chalk.ir.v1.FunctionId id) {
    boolean postgres = dialect instanceof ChalkSqlDialects.Postgres;
    boolean mysql = dialect instanceof ChalkSqlDialects.MySql;
    boolean sqlite = dialect instanceof ChalkSqlDialects.Sqlite;
    boolean duckdb = dialect instanceof ChalkSqlDialects.DuckDb;
    return switch (id) {
      case FUNCTION_ID_COALESCE, FUNCTION_ID_NULLIF -> true;
      case FUNCTION_ID_OCTET_LENGTH -> postgres || mysql || sqlite || duckdb;
      case FUNCTION_ID_CONCAT -> postgres || mysql || duckdb;
      case FUNCTION_ID_POSITION -> postgres || mysql || sqlite;
      case FUNCTION_ID_SUBSTRING -> postgres || mysql;
      default -> false;
    };
  }

  /**
   * Whether this dialect's {@code MIN} and {@code MAX} of binary values were measured to be Chalk's.
   * PostgreSQL 16 has neither.
   */
  public static boolean hasAnExtremumOfBytes(SqlDialect dialect) {
    return measuredOverBytes(dialect) && !(dialect instanceof ChalkSqlDialects.Postgres);
  }

  /** Whether the dialect writes a UUID as text as Chalk does: 36 characters, in lower case. */
  public static boolean writesUuidAsChalkDoes(SqlDialect dialect) {
    return dialect instanceof ChalkSqlDialects.Postgres || dialect instanceof ChalkSqlDialects.DuckDb;
  }

  /**
   * Whether this dialect's {@code MIN} and {@code MAX} of a {@code UUID} were measured to be ChalkQL's,
   * which orders them by their bytes. PostgreSQL 16 has neither, and SQL Server has both, but orders a
   * {@code UNIQUEIDENTIFIER} by its last six bytes first.
   */
  public static boolean hasAnExtremumOfUuids(SqlDialect dialect) {
    return dialect instanceof ChalkSqlDialects.DuckDb;
  }

  /**
   * Whether functions over binary values were measured on this dialect's database, so that {@link
   * #answersOverBytesAsChalkDoes} is what it does and not a default. Of any other, only the host knows
   * ({@code binary_functions_count_bytes}).
   */
  public static boolean measuredOverBytes(SqlDialect dialect) {
    return dialect instanceof ChalkSqlDialects.Postgres
        || dialect instanceof ChalkSqlDialects.MySql
        || dialect instanceof ChalkSqlDialects.Sqlite
        || dialect instanceof ChalkSqlDialects.DuckDb
        || dialect instanceof ChalkSqlDialects.Oracle;
  }

  /**
   * Whether this dialect can be sent the last {@code length} characters of a text (D414), as {@code
   * RIGHT(x, n)} or SQLite's {@code SUBSTR(x, -n)}. Measured on 2026-12-24 as {@link
   * #cutsTextAsChalkDoes} was. In SQLite {@code SUBSTR(x, -0)} is the whole text, and an {@code n}
   * near 2^31 gives an empty one; its texts hold a billion bytes at most, by default. Oracle has no
   * {@code RIGHT}, and its {@code SUBSTR(x, -n)} is NULL where the text is shorter than {@code n}.
   */
  public static boolean keepsLastCharactersAsChalkDoes(SqlDialect dialect, int length) {
    if (dialect instanceof ChalkSqlDialects.Sqlite) {
      return length > 0 && length <= 1_000_000_000;
    }
    return !(dialect instanceof ChalkSqlDialects.Oracle);
  }

  /**
   * Whether this call is a cast of a double or a float to a DECIMAL, which no dialect is sent (F354).
   * Chalk casts the number's exact value, rounded into the scale half away from zero (F135).
   * PostgreSQL 16.13 and DuckDB (through DuckDB.NET 1.5.5), measured on 2026-12-17, cast its decimal
   * digits instead: {@code 655.925E0} to DECIMAL(10, 2) is 655.93 there and 655.92 here, the double
   * being 655.92499999999995…, and {@code 0.3E0} to DECIMAL(20, 18) is 0.3 there and
   * 0.299999999999999989 here. A dialect Chalk has not measured is not trusted with it either.
   */
  public static boolean castsADoubleToDecimal(RexCall call) {
    return call.getKind() == SqlKind.CAST
        && call.getOperands().size() == 1
        && SqlTypeUtil.isDecimal(call.getType())
        && SqlTypeUtil.isApproximateNumeric(call.getOperands().get(0).getType());
  }

  /**
   * Whether this call is a division or a {@code MOD} whose divisor may be zero (F348). A divisor
   * cannot be zero when it is a constant other than zero, a NULL, or {@code NULLIF(x, 0)}, which
   * Calcite writes {@code CASE WHEN x = 0 THEN NULL ELSE x END} and which is NULL where {@code x} is
   * zero; a cast of one of those is one too. Anything else, a column or a parameter, may be zero.
   */
  public static boolean divisorMayBeZero(RexCall call) {
    return (call.getKind() == SqlKind.DIVIDE || call.getKind() == SqlKind.MOD)
        && call.getOperands().size() == 2
        && !cannotBeZero(call.getOperands().get(1));
  }

  private static boolean cannotBeZero(RexNode divisor) {
    RexNode d = withoutCasts(divisor);
    if (d instanceof RexLiteral literal) {
      if (literal.isNull()) {
        return true;
      }
      java.math.BigDecimal value = literal.getValueAs(java.math.BigDecimal.class);
      return value != null && value.signum() != 0;
    }
    if (d instanceof RexCall nullIf
        && nullIf.getKind() == SqlKind.CASE
        && nullIf.getOperands().size() == 3
        && withoutCasts(nullIf.getOperands().get(1)) instanceof RexLiteral then
        && then.isNull()
        && nullIf.getOperands().get(0) instanceof RexCall test
        && test.getKind() == SqlKind.EQUALS) {
      RexNode left = withoutCasts(test.getOperands().get(0));
      RexNode right = withoutCasts(test.getOperands().get(1));
      RexNode otherwise = withoutCasts(nullIf.getOperands().get(2));
      return (isZero(right) && left.equals(otherwise)) || (isZero(left) && right.equals(otherwise));
    }
    return false;
  }

  private static boolean isZero(RexNode node) {
    if (!(node instanceof RexLiteral literal) || literal.isNull()) {
      return false;
    }
    java.math.BigDecimal value = literal.getValueAs(java.math.BigDecimal.class);
    return value != null && value.signum() == 0;
  }

  private static RexNode withoutCasts(RexNode node) {
    RexNode d = node;
    while (d instanceof RexCall cast && cast.getKind() == SqlKind.CAST && cast.getOperands().size() == 1) {
      d = cast.getOperands().get(0);
    }
    return d;
  }

  /**
   * Whether this dialect answers a zero divisor in this division or {@code MOD} as Chalk does, so
   * one whose divisor may be zero may be sent (F348). Chalk raises an error for an integer or a
   * DECIMAL and answers an infinity or NaN for a double, as IEEE 754 does. Measured on 2026-12-17:
   * PostgreSQL 16.13 raises for every type, as Chalk does for an integer and a DECIMAL but not a
   * double; DuckDB 1.5.1 answers NULL for an integer division and a {@code MOD} and an infinity or
   * NaN for a double's division, as Chalk does for that alone; SQLite and MySQL answer NULL for
   * every type. Elsewhere such a division stays with Chalk, so a zero divisor is answered as Chalk
   * answers it, wherever the column lives.
   */
  public static boolean answersAZeroDivisorAsChalkDoes(SqlDialect dialect, RexCall call) {
    boolean approximate = SqlTypeUtil.isApproximateNumeric(call.getType());
    if (dialect instanceof ChalkSqlDialects.Postgres) {
      return !approximate;
    }
    // Oracle raises ORA-01476 on a NUMBER divided by zero, as Chalk raises; its MOD(x, 0) is x.
    if (dialect instanceof ChalkSqlDialects.Oracle) {
      return !approximate && call.getKind() == SqlKind.DIVIDE;
    }
    return dialect instanceof ChalkSqlDialects.DuckDb && approximate && call.getKind() == SqlKind.DIVIDE;
  }

  /**
   * Whether a division whose result is a DECIMAL is written for this dialect in an exact form,
   * which answers the quotient rounded once, half away from zero, into the scale ChalkQL declared
   * for it (F377), rather than as {@code /}. PostgreSQL's {@code numeric} {@code /} rounds at a
   * scale of its own choosing, at least 16 significant digits, seldom ChalkQL's: measured on
   * 2026-12-20 against PostgreSQL 16.13, its quotient rounded once more into ChalkQL's scale was
   * wrong in 2,170 of 7,594 cases, and the exact form, built on its {@code div} (see {@code
   * ExactDecimalDivision}), in none. Its {@code div} raises on a zero divisor, as its {@code /}
   * does, so {@link #answersAZeroDivisorAsChalkDoes} holds for the form too. No other dialect has such a
   * form: DuckDB and SQLite divide as doubles, and MySQL at four places more than the dividend has.
   */
  public static boolean writesDecimalDivisionExactly(SqlDialect dialect) {
    return dialect instanceof ChalkSqlDialects.Postgres || dialect instanceof ChalkSqlDialects.Oracle;
  }

  /** Whether an aggregate is the least or the greatest of its booleans, however it is spelled (F265). */
  public static boolean isBooleanExtremum(org.apache.calcite.rel.core.AggregateCall call) {
    SqlKind kind = call.getAggregation().getKind();
    return (kind == SqlKind.MIN || kind == SqlKind.MAX)
        && call.getType().getSqlTypeName() == SqlTypeName.BOOLEAN;
  }

  /**
   * How this dialect spells the least or the greatest of some booleans, or null where that is not known
   * (F265). PostgreSQL has {@code bool_and} and {@code bool_or} and no {@code MIN} or {@code MAX} of a
   * boolean. DuckDB has all four. SQLite and MySQL store a boolean as 0 or 1 and have {@code MIN} and
   * {@code MAX} alone. A NULL is skipped, and no rows answer NULL, in all of them, as in ChalkQL.
   */
  public static org.apache.calcite.sql.SqlAggFunction booleanExtremum(
      SqlDialect dialect, org.apache.calcite.rel.core.AggregateCall call) {
    boolean max = call.getAggregation().getKind() == SqlKind.MAX;
    if (dialect instanceof ChalkSqlDialects.Postgres) {
      return max
          ? org.apache.calcite.sql.fun.SqlLibraryOperators.BOOL_OR
          : org.apache.calcite.sql.fun.SqlLibraryOperators.BOOL_AND;
    }
    if (dialect instanceof ChalkSqlDialects.DuckDb
        || dialect instanceof ChalkSqlDialects.Sqlite
        || dialect instanceof org.apache.calcite.sql.dialect.MysqlSqlDialect) {
      return max
          ? org.apache.calcite.sql.fun.SqlStdOperatorTable.MAX
          : org.apache.calcite.sql.fun.SqlStdOperatorTable.MIN;
    }
    return null;
  }

  /**
   * Whether this database works out an aggregate's argument for the rows its {@code FILTER} leaves out
   * too (F536), so that {@code SUM(CAST(name AS INTEGER)) FILTER (WHERE id > 100)} fails on a name the
   * filter would have dropped. DuckDB does: it computes the argument in a projection below the
   * aggregate. Measured on 2026-12-28 on 1.5.5, and read in the source of 2.0.1. PostgreSQL 16 and
   * SQLite apply the filter first.
   */
  public static boolean evaluatesWhatAFilterLeavesOut(SqlDialect dialect) {
    return dialect instanceof ChalkSqlDialects.DuckDb;
  }

  /**
   * Whether this dialect writes an interval's literal in the unit its text counts (F429): {@code INTERVAL
   * '9' MONTH} for three quarters, where Calcite writes {@code '9' QUARTER}. PostgreSQL's and DuckDB's
   * do, and are measured to read every interval written so.
   */
  public static boolean writesTheUnitAnIntervalCounts(SqlDialect dialect) {
    return dialect instanceof ChalkSqlDialects.Postgres || dialect instanceof ChalkSqlDialects.DuckDb;
  }

  /**
   * Whether this dialect is sent a parameter of an interval type (F501). A year-month interval is bound
   * as its count of months, a plain number, and a date less a number is a date so many <em>days</em>
   * earlier in PostgreSQL, DuckDB and Oracle: one month was taken as one day, and no error said so. Each
   * is sent the parameter written as the interval it is ({@code SourceSql}). Any other dialect is not
   * sent one, since what it would read a number or a {@code TimeSpan} as is not measured.
   */
  public static boolean takesIntervalParameters(SqlDialect dialect) {
    return dialect instanceof ChalkSqlDialects.Postgres
        || dialect instanceof ChalkSqlDialects.DuckDb
        || dialect instanceof ChalkSqlDialects.Oracle;
  }

  /**
   * Whether this dialect has to be told that a parameter is an interval (F501). DuckDB chooses an
   * operator before it knows a parameter's type, and {@code TIMESTAMP - ?} could take a timestamp as
   * well. PostgreSQL knows the type of a value, and a NULL comes without one.
   */
  public static boolean castsIntervalParameters(SqlDialect dialect) {
    return dialect instanceof ChalkSqlDialects.Postgres || dialect instanceof ChalkSqlDialects.DuckDb;
  }

  /**
   * A date or a timestamp parameter that an interval moves, told its type (F501): {@code CAST(? AS
   * TIMESTAMP(6)) - INTERVAL '1' DAY}. DuckDB binds a NULL without a type, and has a {@code +} of an
   * interval for a date, a time, a timestamp and another interval: "Could not choose a best candidate
   * function". PostgreSQL's plans and Oracle's are the same with it.
   *
   * <p>A {@code TIMESTAMP(0)} is a {@code DATE} to Oracle (F520), whose own {@code DATE} holds a time to
   * the second and is discovered as that type. A timestamp less an interval is a timestamp, and to compare
   * a {@code DATE} column with one Oracle converts the column, so its index is not used. No part of the
   * value is lost, since one bound to a {@code TIMESTAMP(0)} is cut to the second already (F253).
   */
  public static RexNode movedParameter(
      RexBuilder rex, org.apache.calcite.rex.RexDynamicParam parameter, SqlDialect dialect) {
    RelDataType type = parameter.getType();
    boolean oracleDate =
        dialect instanceof ChalkSqlDialects.Oracle
            && type.getSqlTypeName() == SqlTypeName.TIMESTAMP
            && type.getPrecision() == 0;
    return rex.makeAbstractCast(
        oracleDate
            ? rex.getTypeFactory()
                .createTypeWithNullability(
                    rex.getTypeFactory().createSqlType(SqlTypeName.DATE), type.isNullable())
            : type,
        parameter,
        false);
  }

  /**
   * Whether a {@code TIMESTAMP WITH TIME ZONE} is read in UTC by this dialect once {@code AT TIME ZONE
   * 'UTC'} is written beside it (F426, {@link UtcTimestamps}). PostgreSQL and DuckDB both turn an
   * instant into its wall clock there and a wall clock into its instant, measured on 2026-12-23 with
   * sessions in New York on either side of a change of the clocks. Every other dialect is left to
   * read its session's time zone, so nothing that would is sent to it.
   */
  public static boolean readsInstantsInUtc(SqlDialect dialect) {
    return dialect instanceof ChalkSqlDialects.Postgres || dialect instanceof ChalkSqlDialects.DuckDb;
  }

  /**
   * Whether this dialect has dates, times and timestamps to cast to (F431). SQLite has not: it takes any
   * name for a type, reads {@code DATE} and {@code TIMESTAMP(3)} as a number's, and answers the number a
   * text begins with. Every other dialect ChalkQL writes has them.
   */
  public static boolean hasDatetimeTypes(SqlDialect dialect) {
    return !(dialect instanceof ChalkSqlDialects.Sqlite);
  }

  /**
   * Whether a cast of a timestamp to fewer digits of a second is cut by this dialect as ChalkQL cuts it
   * (F430), once written as {@link TimestampDigits} writes it: PostgreSQL's and DuckDB's to whole
   * seconds, to milliseconds, and to the six digits they keep. Both round the cast itself, and so may a
   * dialect ChalkQL has not measured, so ChalkQL makes any other.
   */
  public static boolean cutsDigitsAsChalkDoes(SqlDialect dialect, RexCall cast) {
    return cutsDigits(dialect) && TimestampDigits.isWritten(cast);
  }

  /** Whether {@link TimestampDigits} writes this dialect's casts of a timestamp to fewer digits. */
  public static boolean cutsDigits(SqlDialect dialect) {
    return dialect instanceof ChalkSqlDialects.Postgres || dialect instanceof ChalkSqlDialects.DuckDb;
  }

  /**
   * Whether this dialect answers this DECIMAL arithmetic as ChalkQL does, in the form it is sent (F340,
   * F377). A sum, a difference or a product whose exact answer fits its declared type is sent as written.
   * One ChalkQL rounds is sent where {@link DecimalResults} can write the rounding. A division is sent as
   * the multiplication it is where the divisor is such a constant, and otherwise only where {@link
   * #writesDecimalDivisionExactly}. Anything else is ChalkQL's, so a dialect it has not measured is sent
   * none of these.
   */
  public static boolean answersDecimalArithmeticAsChalkDoes(SqlDialect dialect, RexCall call) {
    if (DecimalResults.divides(call)) {
      return writesDecimalDivisionExactly(dialect) || DecimalResults.multipliesInstead(dialect, call);
    }
    return !DecimalResults.rounds(call) || DecimalResults.isWritten(dialect, call);
  }

  /**
   * Whether this dialect answers this DECIMAL arithmetic by its own rule, with other digits than ChalkQL's
   * and nothing else different, in the form {@link DecimalResults} writes. It is sent where the host
   * accepts it ({@code DecimalPushdown}).
   */
  public static boolean answersDecimalArithmeticItsOwnWay(SqlDialect dialect, RexCall call) {
    return DecimalResults.isWrittenItsOwnWay(dialect, call);
  }

  /**
   * Whether this call is a cast to a DECIMAL that may drop digits, which must be rounded into the
   * DECIMAL's scale (F355): from a DECIMAL of a larger scale, or from text. A double's is
   * {@link #castsADoubleToDecimal}'s.
   */
  public static boolean castRoundsIntoADecimal(RexCall call) {
    if (call.getKind() != SqlKind.CAST
        || call.getOperands().size() != 1
        || !SqlTypeUtil.isDecimal(call.getType())) {
      return false;
    }
    RelDataType from = call.getOperands().get(0).getType();
    return (SqlTypeUtil.isDecimal(from) && from.getScale() > call.getType().getScale())
        || SqlTypeUtil.isCharacter(from);
  }

  /**
   * Whether this dialect has this bitwise function and answers it as Chalk does (D434), so it may be
   * sent. Measured on 2026-12-28, each integer type's bounds and both signs included, against PostgreSQL
   * 16.13, DuckDB (through DuckDB.NET 1.5.5), SQLite (through Microsoft.Data.Sqlite) and MySQL 8.4 and 9.7,
   * whose answer is unsigned until it is cast. SQLite has no exclusive or, and Oracle only {@code BITAND}.
   * A dialect Chalk has not measured may spell one otherwise, or answer it unsigned.
   */
  public static boolean answersBitsAsChalkDoes(SqlDialect dialect, SqlOperator bitwise) {
    if (dialect instanceof ChalkSqlDialects.Oracle) {
      return bitwise == ChalkOperatorTable.BITAND;
    }
    if (dialect instanceof ChalkSqlDialects.Sqlite) {
      return bitwise != ChalkOperatorTable.BITXOR;
    }
    return dialect instanceof ChalkSqlDialects.Postgres
        || dialect instanceof ChalkSqlDialects.DuckDb
        || dialect instanceof ChalkSqlDialects.MySql;
  }

  /**
   * Whether this dialect rounds into a DECIMAL's scale half away from zero, as Chalk does, so a cast
   * that drops digits may be sent (F355). Measured on 2026-12-17: PostgreSQL 16.13 and DuckDB 1.5.1
   * (and through DuckDB.NET 1.5.5) round a DECIMAL and text alike — 0.125 to two places is 0.13,
   * -0.125 is -0.13, 0.4999 is 0.50. SQLite does not round at all: its DECIMAL is a number of
   * NUMERIC affinity, and a cast leaves 0.4999 as it is. A dialect Chalk has not measured may round
   * otherwise.
   */
  public static boolean roundsIntoADecimalAsChalkDoes(SqlDialect dialect) {
    return dialect instanceof ChalkSqlDialects.Postgres
        || dialect instanceof ChalkSqlDialects.DuckDb
        || dialect instanceof ChalkSqlDialects.Oracle;
  }

  /**
   * Whether this dialect's driver sends a DECIMAL parameter as text, which the database then compares as
   * text wherever nothing says it is a number (F512). Microsoft.Data.Sqlite does, since SQLite has no
   * decimal: a double would lose digits.
   */
  public static boolean bindsDecimalsAsText(SqlDialect dialect) {
    return dialect instanceof ChalkSqlDialects.Sqlite;
  }

  /**
   * Whether this dialect takes the remainder of a DECIMAL (F510). SQLite's {@code %} cuts both of its
   * operands to integers first, so {@code 7 % 2.5} is 1 there and not 2, and {@code 7 % 0.75} is a division
   * by zero, which is NULL there and not 0.25.
   */
  public static boolean takesARemainderOfDecimals(SqlDialect dialect) {
    return !(dialect instanceof ChalkSqlDialects.Sqlite);
  }

  /**
   * Whether this dialect answers this {@code TRUNCATE} as Chalk does, so it may be sent, written
   * {@code trunc} (D388). Measured on 2026-12-17 against PostgreSQL 16.13 and DuckDB (through
   * DuckDB.NET 1.5.5): both truncate a decimal to any digit count exactly, a negative count and one
   * past the scale included, and a double to no digits, NaN and the infinities as they are. Not sent:
   * a double to a digit count, which PostgreSQL has no function for and DuckDB scales by a power of
   * ten first ({@code trunc(0.3E0, 1)} is 0.3 there, and 0.2 by the exact value, as Chalk has it); a
   * float or an integer, which PostgreSQL answers as a double, losing a BIGINT's digits past 2^53;
   * and a digit count that is not an INTEGER, which neither has a function for. SQLite has no
   * {@code trunc}, and a dialect Chalk has not measured may spell or answer it otherwise.
   */
  public static boolean truncatesAsChalkDoes(SqlDialect dialect, RexCall call) {
    RelDataType value = call.getOperands().get(0).getType();
    if (dialect instanceof ChalkSqlDialects.Oracle) {
      // Oracle's TRUNC of a NUMBER cuts towards zero; a double's isn't measured.
      return SqlTypeUtil.isDecimal(value)
          && (call.getOperands().size() == 1
              || call.getOperands().get(1).getType().getSqlTypeName() == SqlTypeName.INTEGER);
    }
    if (!(dialect instanceof ChalkSqlDialects.Postgres || dialect instanceof ChalkSqlDialects.DuckDb)) {
      return false;
    }
    if (call.getOperands().size() == 1) {
      return SqlTypeUtil.isDecimal(value) || value.getSqlTypeName() == SqlTypeName.DOUBLE;
    }
    return SqlTypeUtil.isDecimal(value)
        && call.getOperands().get(1).getType().getSqlTypeName() == SqlTypeName.INTEGER;
  }

  /**
   * Whether this dialect is sent a comparison of two rows as written, {@code ROW(ts, id) >
   * ROW(?, ?)} (F363, D390). Measured on 2026-12-18 against PostgreSQL 16.13: it compares rows as
   * SQL defines it and ChalkQL does, left to right with a NULL in the deciding pair leaving the
   * answer unknown, and answers one from a B-tree index on the same columns by seeking straight to
   * the row: 4 buffers and 0.05 ms for a page deep inside one of ten tenants over two million rows,
   * where the comparisons of values it stands for read 732 buffers, 190,001 index entries filtered,
   * in 17.6 ms. SQLite seeks its index as well either way, and DuckDB filters the row comparison
   * above its scan where it pushes the first value's bound into it, so both are sent the
   * comparisons of values; a dialect ChalkQL has not measured is too.
   */
  /**
   * Whether the source's database stores the empty string as NULL (design 93): Oracle, where {@code
   * ''} is NULL, {@code s <> ''} matches no row, and {@code 'x' || NULL} is {@code 'x'}. The gate
   * then sends an empty string or a string parameter only as a comparison's operand, which {@code
   * SourceSql} writes so that it answers as Chalk does, and keeps what could produce one.
   */
  public static boolean storesEmptyStringAsNull(SqlDialect dialect) {
    return dialect instanceof ChalkSqlDialects.Oracle;
  }

  /**
   * The function that converts a UTF-16 column ({@code Column.utf16_in_source}) to a character set
   * whose order is code point order, or null where the dialect has none (design 93). Oracle's {@code
   * TO_CHAR} converts an {@code NVARCHAR2} to the database character set, AL32UTF8, which the build
   * checks: measured, {@code ORDER BY TO_CHAR(n)} orders as Chalk does where {@code ORDER BY n}
   * puts a character beyond U+FFFF before U+E000.
   */
  public static org.apache.calcite.sql.@org.checkerframework.checker.nullness.qual.Nullable SqlOperator
      utf16Conversion(SqlDialect dialect) {
    return dialect instanceof ChalkSqlDialects.Oracle ? ChalkSqlDialects.ORACLE_TO_CHAR : null;
  }

  /**
   * Whether a condition may stand as a value — a boolean in a select list, or a column of booleans
   * tested bare (design 93): false for Oracle before 23, whose SQL has no {@code BOOLEAN}, so a
   * projected comparison and a bare {@code WHERE flag} are both refused there. Calcite's Oracle
   * dialect answers the same question by the server's version.
   */
  public static boolean takesAConditionAsAValue(SqlDialect dialect) {
    return !(dialect instanceof ChalkSqlDialects.Oracle oracle) || oracle.supportBooleanCaseWhen();
  }

  /**
   * Whether a time, or a date and a time, is kept as the text it came in, as SQLite's are: compared there,
   * {@code '09:04:07'} is not {@code '09:04:07.000000'}, so what reads one stays with Chalk.
   */
  static boolean keepsTimesAsWritten(SqlDialect dialect) {
    return dialect instanceof ChalkSqlDialects.Sqlite;
  }

  public static boolean comparesRowsAsChalkDoes(SqlDialect dialect) {
    return dialect instanceof ChalkSqlDialects.Postgres;
  }

  /**
   * Whether this dialect takes a {@code CASE} whose answers are conditions as a condition itself,
   * {@code WHERE CASE WHEN x < 1 THEN y = 1 ELSE y = 2 END}, and answers it as Chalk does (F361).
   * Measured on 2026-12-18 against PostgreSQL 16.13, DuckDB (through DuckDB.NET 1.5.5) and SQLite
   * (through Microsoft.Data.Sqlite, whose conditions are numbers): a NULL condition falls to the
   * next branch, and a NULL answer keeps no row, in each. SQL Server has no boolean value for a
   * {@code CASE} to answer and refuses the statement, and a dialect Chalk has not measured may too.
   */
  public static boolean takesAConditionalAsACondition(SqlDialect dialect) {
    return dialect instanceof ChalkSqlDialects.Postgres
        || dialect instanceof ChalkSqlDialects.DuckDb
        || dialect instanceof ChalkSqlDialects.Sqlite;
  }

  /**
   * Whether this dialect spells and answers {@code IS [NOT] TRUE} and {@code IS [NOT] FALSE} as
   * Chalk does (F361), so a filter that holds one may be sent. Measured on 2026-12-18 against
   * PostgreSQL 16.13, DuckDB (through DuckDB.NET 1.5.5) and SQLite (through Microsoft.Data.Sqlite):
   * each takes the four as written, and a NULL operand is neither true nor false, so
   * {@code (x < 1) IS NOT TRUE} keeps a row whose {@code x} is NULL. SQL Server has no such test, and
   * a dialect Chalk has not measured may spell it otherwise.
   */
  public static boolean testsTruthAsChalkDoes(SqlDialect dialect) {
    return dialect instanceof ChalkSqlDialects.Postgres
        || dialect instanceof ChalkSqlDialects.DuckDb
        || dialect instanceof ChalkSqlDialects.Sqlite;
  }

  // ------------------------------------------------------- can this dialect write an offset (F121)

  /** The answer per dialect class, measured once: it is a property of the unparser, not of a profile. */
  private static final Map<Class<?>, Boolean> RENDERS_OFFSET = new ConcurrentHashMap<>();

  /** A number no generated statement would contain for another reason, so finding it is proof. */
  private static final String OFFSET_PROBE = "987654321";

  private static final String FETCH_PROBE = "123456789";

  /**
   * Whether this dialect's unparser actually writes an {@code OFFSET} it is given (F121).
   *
   * <p><b>Measured, not listed.</b> Calcite's SQL Server dialect spells a bound as
   * {@code TOP (n)} and writes <em>nothing at all</em> for the offset beside it — its
   * {@code unparseOffsetFetch} is empty, because {@code TOP} has no skip — so a
   * {@code Sort(offset, fetch)} handed to it comes back as a query that returns the first
   * {@code fetch} rows instead of the {@code fetch} rows after {@code offset}. That is a wrong
   * answer in the quiet direction, and it is not SQL Server's alone to be: any dialect Calcite
   * ships or a later version adds could do the same.
   *
   * <p>So the question is put to the dialect rather than to a table of product names: a select
   * carrying two distinctive numbers is unparsed, and the dialect renders an offset if and only if
   * the offset's number is in what comes back. {@link PushdownGate#supportsOffset} is false where
   * it is not, and the offset stays local — the same answer, computed here, exactly as for a source
   * that declares no offset support.
   */
  public static boolean rendersOffset(SqlDialect dialect) {
    return RENDERS_OFFSET.computeIfAbsent(dialect.getClass(), ignored -> measureOffset(dialect));
  }

  private static boolean measureOffset(SqlDialect dialect) {
    SqlParserPos pos = SqlParserPos.ZERO;
    SqlIdentifier column = new SqlIdentifier("x", pos);
    SqlIdentifier table = new SqlIdentifier("t", pos);
    SqlSelect select =
        new SqlSelect(
            pos,
            null,
            new SqlNodeList(ImmutableList.of(column), pos),
            table,
            null,
            null,
            null,
            null,
            null,
            new SqlNodeList(ImmutableList.of(column), pos),
            SqlLiteral.createExactNumeric(OFFSET_PROBE, pos),
            SqlLiteral.createExactNumeric(FETCH_PROBE, pos),
            null);

    return select.toSqlString(config -> config.withDialect(dialect)).getSql().contains(OFFSET_PROBE);
  }

  /**
   * Whether the dialect has its own way to put NULLs first or last where the database's default is
   * the other, with no {@code NULLS FIRST} or {@code NULLS LAST}: {@code x IS NULL, x} for MySQL, and
   * a {@code CASE} before the key for SQL Server.
   */
  public static boolean placesNulls(SqlDialect dialect, boolean first, boolean descending) {
    SqlIdentifier key = new SqlIdentifier("x", SqlParserPos.ZERO);
    return dialect.emulateNullDirection(key, first, descending) != null;
  }

  /**
   * The context every dialect is built from: the profile's own answers where it has one, and
   * Calcite's ANSI defaults where it does not. The type system is Chalk's, so a cast the converter
   * emits is spelled with the precision Chalk's IR carries rather than the dialect's default.
   */
  private static SqlDialect.Context contextFor(DialectProfile profile) {
    SqlDialect.Context context =
        SqlDialect.EMPTY_CONTEXT
            .withDatabaseProduct(SqlDialect.DatabaseProduct.UNKNOWN)
            .withIdentifierQuoteString(quote(profile.getQuoting()))
            .withQuotedCasing(casing(profile.getQuotedCasing()))
            .withUnquotedCasing(casing(profile.getUnquotedCasing()))
            .withCaseSensitive(profile.getCaseSensitiveIdentifiers())
            .withNullCollation(nullCollation(profile))
            .withDataTypeSystem(ChalkTypeSystem.INSTANCE);
    // The server's major version, where the profile knows it: Calcite's Oracle dialect writes
    // booleans, a boolean CASE and OFFSET … FETCH by it (design 93).
    if (profile.getDatabaseMajorVersion() > 0) {
      context = context.withDatabaseMajorVersion(profile.getDatabaseMajorVersion());
    }
    SqlConformanceEnum conformance = conformance(profile);
    return conformance == null ? context : context.withConformance(conformance);
  }

  /**
   * The quote character. Null — Calcite's "no quoting at all" — only when the profile says so
   * explicitly; an unspecified quoting on a SQL source is refused by the catalog validator, so
   * reaching the default here means an IR source whose SQL is never generated.
   */
  private static String quote(IdentifierQuoting quoting) {
    return switch (quoting) {
      case IDENTIFIER_QUOTING_NONE -> null;
      case IDENTIFIER_QUOTING_BACK_TICK -> "`";
      case IDENTIFIER_QUOTING_BRACKET -> "[";
      default -> "\"";
    };
  }

  private static Casing casing(IdentifierCasing casing) {
    return switch (casing) {
      case IDENTIFIER_CASING_TO_UPPER -> Casing.TO_UPPER;
      case IDENTIFIER_CASING_TO_LOWER -> Casing.TO_LOWER;
      default -> Casing.UNCHANGED;
    };
  }

  /**
   * Where the source puts NULLs without an explicit clause. Only consulted when the source has no
   * clause to be explicit with — {@link PushdownGate} has already refused a sort whose placement
   * would not be honoured — but the dialect needs it to decide whether to emit one at all.
   */
  private static NullCollation nullCollation(DialectProfile profile) {
    return switch (profile.getDefaultNullCollation()) {
      case NULL_COLLATION_LOW -> NullCollation.LOW;
      case NULL_COLLATION_FIRST -> NullCollation.FIRST;
      case NULL_COLLATION_LAST -> NullCollation.LAST;
      default -> NullCollation.HIGH;
    };
  }

  /**
   * What SQL the source accepts. Null keeps the dialect's own default conformance. A name Calcite
   * does not have was refused at registration, by the catalog validator.
   */
  private static SqlConformanceEnum conformance(DialectProfile profile) {
    return profile.getConformance().isEmpty()
        ? null
        : SqlConfigs.named(SqlConformanceEnum.class, profile.getConformance(), "conformance level");
  }
}
