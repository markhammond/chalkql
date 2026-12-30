package chalk.planner.plan;

import com.google.common.collect.ImmutableList;
import java.util.List;
import java.util.Map;
import org.apache.calcite.sql.SqlAggFunction;
import org.apache.calcite.sql.SqlBasicCall;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlFunction;
import org.apache.calcite.sql.SqlFunctionCategory;
import org.apache.calcite.sql.SqlIdentifier;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlOperator;
import org.apache.calcite.sql.SqlOperatorTable;
import org.apache.calcite.sql.SqlSyntax;
import org.apache.calcite.sql.fun.SqlBasicAggFunction;
import org.apache.calcite.sql.fun.SqlLibrary;
import org.apache.calcite.sql.fun.SqlLibraryOperatorTableFactory;
import org.apache.calcite.sql.fun.SqlLibraryOperators;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.type.OperandTypes;
import org.apache.calcite.sql.type.ReturnTypes;
import org.apache.calcite.sql.type.SqlTypeFamily;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.sql.type.SqlTypeTransforms;
import org.apache.calcite.sql.util.SqlBasicVisitor;
import org.apache.calcite.sql.util.SqlOperatorTables;
import org.apache.calcite.sql.validate.SqlNameMatcher;
import org.apache.calcite.util.Optionality;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * The functions Chalk adds to the standard operator table (D52,
 * {@code 13-window-functions.md} §2 and §3).
 *
 * <p>Three of Chalk's own. {@code TIME_BUCKET(INTERVAL size, value [, origin])} is the tumbling-window
 * function: the start of the bucket of width {@code size} that contains {@code value}, with buckets
 * aligned to {@code origin} — 1970-01-01T00:00:00 when it is not given. PostgreSQL's {@code date_bin}
 * semantics, and the same thing Calcite's own {@code TUMBLE} table function computes row by row,
 * which is why {@link chalk.planner.plan.rules.ChalkTumbleRule} can rewrite one into the other.
 */
public final class ChalkOperatorTable {
  private ChalkOperatorTable() {}

  /**
   * {@code TIME_BUCKET(INTERVAL size, DATE | TIMESTAMP | TIMESTAMP_TZ value [, origin])}, returning
   * the value's own type. The interval comes first so the reading matches Calcite's {@code TUMBLE}
   * and PostgreSQL's {@code date_bin}, both of which put the width before the value.
   */
  public static final SqlFunction TIME_BUCKET =
      new SqlFunction(
          "TIME_BUCKET",
          SqlKind.OTHER_FUNCTION,
          ReturnTypes.ARG1_NULLABLE,
          null,
          OperandTypes.or(
              OperandTypes.family(SqlTypeFamily.DATETIME_INTERVAL, SqlTypeFamily.DATETIME),
              OperandTypes.family(
                  SqlTypeFamily.DATETIME_INTERVAL, SqlTypeFamily.DATETIME, SqlTypeFamily.DATETIME)),
          SqlFunctionCategory.TIMEDATE);

  /**
   * {@code FINGERPRINT(STRING value, STRING key)}, returning 32 lower-case hex characters — the
   * first 16 bytes of the HMAC-SHA-256 of the value's UTF-8 bytes keyed with the key's
   * (16-entitlements.md §4). NULL in, NULL out.
   *
   * <p>It is a <em>stable pseudonym</em>, which is what makes it worth shipping: equal values
   * fingerprint equally under one key, so an equality join on the token joins masked rows across
   * tenancies without either value being disclosed. No dialect has it, so it never pushes (§3.8).
   */
  public static final SqlFunction FINGERPRINT =
      new SqlFunction(
          "FINGERPRINT",
          SqlKind.OTHER_FUNCTION,
          ReturnTypes.explicit(SqlTypeName.VARCHAR, 32)
              .andThen(SqlTypeTransforms.TO_NULLABLE),
          null,
          OperandTypes.STRING_STRING,
          SqlFunctionCategory.STRING);

  /**
   * {@code PRESENT(value)}, returning whether there is a value at all: not NULL, and for a string
   * not empty. Never NULL itself, which is the point — it is what a consumer asks when a constant
   * mask has hidden whether the column held anything (§1).
   */
  public static final SqlFunction PRESENT =
      new SqlFunction(
          "PRESENT",
          SqlKind.OTHER_FUNCTION,
          ReturnTypes.BOOLEAN_NOT_NULL,
          null,
          OperandTypes.ANY,
          SqlFunctionCategory.SYSTEM);

  /**
   * {@code $chalk$guarded(condition)}: the condition's own answer, or NULL for a row where evaluating
   * it raised (F302, design 82). The entitlement pass puts it round a rule's condition in the
   * sanitising projection, after the fold, so that a condition with no answer does not apply its
   * rule. It is the pass's and in no operator table a statement resolves against, and the reserved
   * {@code $chalk$} prefix keeps a statement or a descriptor from naming it. Dynamic, as far as the
   * planner knows, so that nothing evaluates it while planning, which it could not: it is the
   * executor's. It is deterministic, so projections still merge across it.
   */
  public static final SqlFunction GUARDED =
      new SqlFunction(
          "$chalk$guarded",
          SqlKind.OTHER_FUNCTION,
          ReturnTypes.BOOLEAN_NULLABLE,
          null,
          OperandTypes.BOOLEAN,
          SqlFunctionCategory.SYSTEM) {
        @Override
        public boolean isDynamicFunction() {
          return true;
        }
      };

  /**
   * {@code $chalk$one_row(value, rows)}: the value of a sub-query that stands for one, given how many rows
   * it has for this row of the outer query. NULL where it has none, and an error where it has more than
   * one. The planner writes it above the sub-query's outer join, where it raises only for rows the
   * statement asks for. Calcite moves an expression to the inner side of such a join only where it knows a
   * NULL there makes the expression NULL, which it does not know of this. A statement cannot name it.
   * Dynamic, as {@link #GUARDED} is, so that nothing evaluates it while planning.
   */
  public static final SqlFunction ONE_ROW =
      new SqlFunction(
          "$chalk$one_row",
          SqlKind.OTHER_FUNCTION,
          ReturnTypes.ARG0_FORCE_NULLABLE,
          null,
          OperandTypes.ANY_ANY,
          SqlFunctionCategory.SYSTEM) {
        @Override
        public boolean isDynamicFunction() {
          return true;
        }
      };

  /**
   * {@code ILIKE} and {@code NOT ILIKE}, always (D316). Calcite keeps them in its POSTGRESQL library,
   * but Chalk defines what ILIKE means itself — LIKE with both sides folded as LOWER folds — so it is
   * not PostgreSQL's to lend, and asking for that library would bring every other PostgreSQL function
   * with it (and refuse a catalog whose user functions share a name with one).
   */
  /**
   * {@code LEAST(a, …)} and {@code GREATEST(a, …)} over any comparable kind (D337, design 63 §6).
   * NULL arguments are skipped, as PostgreSQL and DuckDB skip them: the result is NULL only when every
   * argument is, so it is nullable only when every argument is. The planner writes each as the
   * comparisons it stands for ({@code chalk.planner.ir.ExtremumConvertlet}), so the executors need
   * nothing of their own and a source that runs a {@code CASE} runs it.
   */
  public static final SqlFunction LEAST = extremum("LEAST", SqlKind.LEAST);

  /** See {@link #LEAST}. */
  public static final SqlFunction GREATEST = extremum("GREATEST", SqlKind.GREATEST);

  private static SqlFunction extremum(String name, SqlKind kind) {
    return new SqlFunction(
        name,
        kind,
        binding -> {
          java.util.List<org.apache.calcite.rel.type.RelDataType> types =
              binding.collectOperandTypes();
          org.apache.calcite.rel.type.RelDataType common =
              binding.getTypeFactory().leastRestrictive(types);
          if (common == null) {
            throw binding.newError(
                org.apache.calcite.util.Static.RESOURCE.typeNotComparableNear(
                    String.valueOf(types.get(0)), String.valueOf(types.get(types.size() - 1))));
          }
          boolean everyNullable =
              types.stream().allMatch(org.apache.calcite.rel.type.RelDataType::isNullable);
          return binding.getTypeFactory().createTypeWithNullability(common, everyNullable);
        },
        org.apache.calcite.sql.type.InferTypes.FIRST_KNOWN,
        OperandTypes.SAME_VARIADIC,
        SqlFunctionCategory.SYSTEM);
  }

  /**
   * {@code LEFT(x, n)}, the first {@code n} characters of a text or bytes of a binary value, and
   * {@code RIGHT(x, n)}, the last (D414). They need no library, as {@code ILIKE} does not: the
   * databases that have them agree, but on a negative {@code n}, which is refused. The planner writes
   * each as what it stands for ({@code chalk.planner.ir.LeftRightConvertlet}).
   */
  public static final SqlFunction LEFT = endOf("LEFT");

  /** See {@link #LEFT}. */
  public static final SqlFunction RIGHT = endOf("RIGHT");

  private static SqlFunction endOf(String name) {
    return new SqlFunction(
        name,
        SqlKind.OTHER_FUNCTION,
        ReturnTypes.ARG0_NULLABLE_VARYING,
        (binding, returnType, operandTypes) -> {
          org.apache.calcite.rel.type.RelDataTypeFactory types = binding.getTypeFactory();
          operandTypes[0] = types.createTypeWithNullability(types.createSqlType(SqlTypeName.VARCHAR), true);
          operandTypes[1] = types.createTypeWithNullability(types.createSqlType(SqlTypeName.INTEGER), true);
        },
        OperandTypes.or(
            OperandTypes.family(SqlTypeFamily.CHARACTER, SqlTypeFamily.INTEGER),
            OperandTypes.family(SqlTypeFamily.BINARY, SqlTypeFamily.INTEGER)),
        SqlFunctionCategory.STRING);
  }

  /**
   * {@code LENGTH(x)}: the characters of a text, or the bytes of a binary value (D415). It needs no
   * library, though MySQL's counts a text's bytes.
   */
  public static final SqlFunction LENGTH = lengthOf("LENGTH");

  /** {@code OCTET_LENGTH(x)}: the bytes of a binary value, or of a text's UTF-8 (D416). */
  public static final SqlFunction OCTET_LENGTH = lengthOf("OCTET_LENGTH");

  private static SqlFunction lengthOf(String name) {
    return new SqlFunction(
        name,
        SqlKind.OTHER_FUNCTION,
        ReturnTypes.INTEGER_NULLABLE,
        (binding, returnType, operandTypes) ->
            operandTypes[0] =
                binding
                    .getTypeFactory()
                    .createTypeWithNullability(
                        binding.getTypeFactory().createSqlType(SqlTypeName.VARCHAR), true),
        OperandTypes.or(OperandTypes.CHARACTER, OperandTypes.BINARY),
        SqlFunctionCategory.NUMERIC);
  }

  /**
   * {@code TRUNC(x [, digits])} over numbers, the name PostgreSQL, DuckDB, SQLite and Oracle give
   * {@code TRUNCATE} (D415).
   */
  public static final SqlFunction TRUNC =
      new SqlFunction(
          "TRUNC",
          SqlKind.OTHER_FUNCTION,
          SqlStdOperatorTable.TRUNCATE.getReturnTypeInference(),
          null,
          SqlStdOperatorTable.TRUNCATE.getOperandTypeChecker(),
          SqlFunctionCategory.NUMERIC);

  /**
   * {@code BITAND(a, b)}, {@code BITOR(a, b)}, {@code BITXOR(a, b)} and {@code BITNOT(a)}, over whole
   * numbers and in the wider one's type (D434). Calcite's functions of these names take bytes as well,
   * and give a parameter no type. The operators {@code &}, {@code |} and {@code ^} aren't ChalkQL's:
   * {@code 1 | 3 & 4} is 1 in MySQL and 0 in PostgreSQL, DuckDB and SQLite, and {@code ^} is a power in
   * two of them.
   */
  public static final SqlFunction BITAND = bitwise("BITAND");

  /** See {@link #BITAND}. */
  public static final SqlFunction BITOR = bitwise("BITOR");

  /** See {@link #BITAND}. */
  public static final SqlFunction BITXOR = bitwise("BITXOR");

  /** See {@link #BITAND}. */
  public static final SqlFunction BITNOT =
      new SqlFunction(
          "BITNOT",
          SqlKind.OTHER_FUNCTION,
          ReturnTypes.ARG0_NULLABLE,
          org.apache.calcite.sql.type.InferTypes.RETURN_TYPE,
          OperandTypes.INTEGER,
          SqlFunctionCategory.NUMERIC);

  private static SqlFunction bitwise(String name) {
    return new SqlFunction(
        name,
        SqlKind.OTHER_FUNCTION,
        ReturnTypes.LEAST_RESTRICTIVE,
        org.apache.calcite.sql.type.InferTypes.FIRST_KNOWN,
        OperandTypes.INTEGER_INTEGER,
        SqlFunctionCategory.NUMERIC);
  }

  /**
   * {@code DATE_TRUNC('month', x)}, as PostgreSQL and DuckDB have it (D415): the start of the unit
   * that holds {@code x}, in {@code x}'s own type. {@code DATE_TRUNC(x, MONTH)} is BigQuery's, and
   * stays that library's.
   */
  public static final SqlFunction DATE_TRUNC = new DateTrunc();

  /**
   * ChalkQL's {@code DATE_TRUNC}, beside BigQuery's of the same name, whose unit is a word and comes
   * last. Calcite chooses by name and count alone, so it would give every call to this one. A call
   * with a unit for its second operand is the library's where the request named it, and is refused
   * where it did not.
   */
  private static final class DateTrunc extends SqlFunction {
    DateTrunc() {
      super(
          "DATE_TRUNC",
          SqlKind.OTHER_FUNCTION,
          ReturnTypes.ARG1_NULLABLE,
          null,
          OperandTypes.family(SqlTypeFamily.CHARACTER, SqlTypeFamily.DATETIME),
          SqlFunctionCategory.TIMEDATE);
    }

    @Override
    public boolean checkOperandTypes(
        org.apache.calcite.sql.SqlCallBinding binding, boolean throwOnFailure) {
      if (!(binding.operand(1) instanceof org.apache.calcite.sql.SqlIntervalQualifier)) {
        return super.checkOperandTypes(binding, throwOnFailure);
      }
      java.util.List<org.apache.calcite.sql.SqlOperator> named = new java.util.ArrayList<>();
      binding
          .getValidator()
          .getOperatorTable()
          .lookupOperatorOverloads(
              getNameAsId(),
              null,
              SqlSyntax.FUNCTION,
              named,
              org.apache.calcite.sql.validate.SqlNameMatchers.withCaseSensitive(false));
      for (org.apache.calcite.sql.SqlOperator other : named) {
        if (other != this) {
          ((org.apache.calcite.sql.SqlBasicCall) binding.getCall()).setOperator(other);
          return other.checkOperandTypes(asCalled(binding), throwOnFailure);
        }
      }
      if (throwOnFailure) {
        throw binding.newValidationSignatureError();
      }
      return false;
    }

    /** Asked straight after {@link #checkOperandTypes}, which may have made the call a library's. */
    @Override
    public org.apache.calcite.rel.type.RelDataType inferReturnType(
        org.apache.calcite.sql.SqlOperatorBinding binding) {
      return binding instanceof org.apache.calcite.sql.SqlCallBinding written
              && written.getCall().getOperator() != this
          ? written.getCall().getOperator().inferReturnType(asCalled(written))
          : super.inferReturnType(binding);
    }

    private static org.apache.calcite.sql.SqlCallBinding asCalled(
        org.apache.calcite.sql.SqlCallBinding binding) {
      return new org.apache.calcite.sql.SqlCallBinding(
          binding.getValidator(), binding.getScope(), binding.getCall());
    }
  }

  /**
   * {@code ARRAY_AGG}, which is NULL over no rows. Calcite's is never NULL over a column that is not. It
   * may be NULL here in a {@code GROUP BY} too: with an order of its own, the converter types it again and
   * does not see its {@code FILTER}.
   */
  public static final SqlAggFunction ARRAY_AGG =
      SqlBasicAggFunction.create(
              SqlKind.ARRAY_AGG,
              ReturnTypes.andThen(
                  ReturnTypes::stripOrderBy, ReturnTypes.TO_ARRAY.andThen(SqlTypeTransforms.FORCE_NULLABLE)),
              OperandTypes.ANY)
          .withFunctionType(SqlFunctionCategory.SYSTEM)
          .withSyntax(SqlSyntax.ORDERED_FUNCTION)
          .withAllowsNullTreatment(true);

  private static final ImmutableList<org.apache.calcite.sql.SqlOperator> OWN =
      ImmutableList.of(
          LEAST,
          GREATEST,
          LEFT,
          RIGHT,
          TIME_BUCKET,
          FINGERPRINT,
          PRESENT,
          org.apache.calcite.sql.fun.SqlLibraryOperators.ILIKE,
          org.apache.calcite.sql.fun.SqlLibraryOperators.NOT_ILIKE,
          // F308: FunctionMapping maps these four and the executor runs them, so they are ChalkQL's
          // own, as ILIKE is, rather than a dialect library a request must ask for (D60).
          org.apache.calcite.sql.fun.SqlLibraryOperators.LTRIM,
          org.apache.calcite.sql.fun.SqlLibraryOperators.RTRIM,
          org.apache.calcite.sql.fun.SqlLibraryOperators.STARTS_WITH,
          org.apache.calcite.sql.fun.SqlLibraryOperators.ENDS_WITH,
          // F265: likewise the executors' own. The standard's EVERY and SOME are the same two.
          org.apache.calcite.sql.fun.SqlLibraryOperators.BOOL_AND,
          org.apache.calcite.sql.fun.SqlLibraryOperators.BOOL_OR,
          // F255: the standard table's ARG_MAX and ARG_MIN under the names most databases give them.
          org.apache.calcite.sql.fun.SqlLibraryOperators.MAX_BY,
          org.apache.calcite.sql.fun.SqlLibraryOperators.MIN_BY,
          // D415: a function every database that has it means the same by needs no library. LENGTH
          // is the one exception: it counts characters, and MySQL's counts bytes.
          TRUNC,
          DATE_TRUNC,
          org.apache.calcite.sql.fun.SqlLibraryOperators.POW,
          LENGTH,
          org.apache.calcite.sql.fun.SqlLibraryOperators.IFNULL,
          org.apache.calcite.sql.fun.SqlLibraryOperators.NVL,
          org.apache.calcite.sql.fun.SqlLibraryOperators.IF,
          org.apache.calcite.sql.fun.SqlLibraryOperators.STRING_AGG,
          ARRAY_AGG);

  /** The precision of {@code CURRENT_TIMESTAMP} and {@code LOCALTIMESTAMP} when none is written. */
  public static final int DEFAULT_TIMESTAMP_PRECISION = 6;

  /**
   * {@code CURRENT_TIMESTAMP} and {@code LOCALTIMESTAMP} as ChalkQL types them (D337): a timestamp
   * of precision 6 when none is written, the SQL standard's default and PostgreSQL's, rather than
   * Calcite's 0, which truncates to the second; and any precision up to the type system's 9 when
   * one is. Both read the execution's one instant as a UTC wall clock: ChalkQL has no session time
   * zone, so the two are the same value.
   */
  private static final class StandardTimestamp
      extends org.apache.calcite.sql.fun.SqlAbstractTimeFunction {
    StandardTimestamp(String name) {
      super(name, SqlTypeName.TIMESTAMP);
    }

    @Override
    public org.apache.calcite.rel.type.RelDataType inferReturnType(
        org.apache.calcite.sql.SqlOperatorBinding binding) {
      int precision = DEFAULT_TIMESTAMP_PRECISION;
      if (binding.getOperandCount() == 1) {
        Integer written = binding.getOperandLiteralValue(0, Integer.class);
        int max = binding.getTypeFactory().getTypeSystem().getMaxPrecision(SqlTypeName.TIMESTAMP);
        if (written == null || written < 0 || written > max) {
          throw binding.newError(
              org.apache.calcite.util.Static.RESOURCE.argumentMustBeValidPrecision(
                  getName(), 0, max));
        }
        precision = written;
      }
      return binding.getTypeFactory().createSqlType(SqlTypeName.TIMESTAMP, precision);
    }
  }

  /** {@code CURRENT_TIMESTAMP}, as {@link StandardTimestamp} types it. */
  public static final SqlFunction CURRENT_TIMESTAMP = new StandardTimestamp("CURRENT_TIMESTAMP");

  /**
   * {@code CURRENT_TIME} and {@code LOCALTIME} as ChalkQL types them (F191): the time of day of the
   * execution's one instant, read as a UTC wall clock as {@code CURRENT_TIMESTAMP} reads it, so the
   * two are the same value. A time of precision 6 when none is written, as a timestamp's is (D337),
   * rather than the standard's 0, which truncates to the second; and any precision up to TIME's 6
   * when one is. The planner writes each as {@code CAST(CURRENT_TIMESTAMP(p) AS TIME(p))}
   * ({@code chalk.planner.ir.TimeOfDayConvertlet}), so the executors need nothing of their own and
   * no source is sent either.
   */
  private static final class StandardTime extends org.apache.calcite.sql.fun.SqlAbstractTimeFunction {
    StandardTime(String name) {
      super(name, SqlTypeName.TIME);
    }

    @Override
    public org.apache.calcite.rel.type.RelDataType inferReturnType(
        org.apache.calcite.sql.SqlOperatorBinding binding) {
      int precision = DEFAULT_TIMESTAMP_PRECISION;
      if (binding.getOperandCount() == 1) {
        Integer written = binding.getOperandLiteralValue(0, Integer.class);
        int max = binding.getTypeFactory().getTypeSystem().getMaxPrecision(SqlTypeName.TIME);
        if (written == null || written < 0 || written > max) {
          throw binding.newError(
              org.apache.calcite.util.Static.RESOURCE.argumentMustBeValidPrecision(
                  getName(), 0, max));
        }
        precision = written;
      }
      return binding.getTypeFactory().createSqlType(SqlTypeName.TIME, precision);
    }
  }

  /** {@code CURRENT_TIME}, as {@link StandardTime} types it. */
  public static final SqlFunction CURRENT_TIME = new StandardTime("CURRENT_TIME");

  /** {@code LOCALTIME}: the same, as {@code LOCALTIMESTAMP} is {@code CURRENT_TIMESTAMP}. */
  public static final SqlFunction LOCALTIME = new StandardTime("LOCALTIME");

  /**
   * {@code PERCENTILE_CONT}, whose answer lies between two values and so is a {@code DOUBLE} over any
   * number, as PostgreSQL's and SQL Server's is. Calcite gives it the type of the column, and half way
   * between 2 and 3 is no INTEGER. Over no rows it is NULL, whether or not the column can be. The parser
   * names Calcite's itself, so {@link #asOwn} puts this one in its place.
   */
  public static final SqlAggFunction PERCENTILE_CONT =
      percentile(
          SqlKind.PERCENTILE_CONT,
          binding ->
              binding
                  .getTypeFactory()
                  .createTypeWithNullability(
                      binding.getTypeFactory().createSqlType(SqlTypeName.DOUBLE),
                      binding.getCollationType().isNullable() || mayBeOfNothing(binding)));

  /** {@code PERCENTILE_DISC}, in the column's own type. Over no rows it too is NULL, which Calcite's is not. */
  public static final SqlAggFunction PERCENTILE_DISC =
      percentile(
          SqlKind.PERCENTILE_DISC,
          binding ->
              binding
                  .getTypeFactory()
                  .createTypeWithNullability(
                      binding.getCollationType(),
                      binding.getCollationType().isNullable() || mayBeOfNothing(binding)));

  /** {@code NTH_VALUE}, which is NULL where the frame has fewer rows than it counts to. Calcite says never. */
  public static final SqlAggFunction NTH_VALUE =
      SqlBasicAggFunction.create(
              SqlKind.NTH_VALUE,
              ReturnTypes.ARG0.andThen(SqlTypeTransforms.FORCE_NULLABLE),
              OperandTypes.ANY_NUMERIC)
          .withFunctionType(SqlFunctionCategory.NUMERIC)
          .withOver(true)
          .withAllowsNullTreatment(true);

  private static SqlAggFunction percentile(
      SqlKind kind, org.apache.calcite.sql.type.SqlReturnTypeInference type) {
    return SqlBasicAggFunction.create(kind, type, OperandTypes.UNIT_INTERVAL_NUMERIC_LITERAL)
        .withFunctionType(SqlFunctionCategory.SYSTEM)
        .withGroupOrder(Optionality.MANDATORY)
        .withPercentile(true)
        .withAllowsFraming(false);
  }

  /**
   * The three the parser names itself, where it leaves every other function to be looked up, by Calcite's
   * operator for each.
   */
  private static final Map<SqlOperator, SqlOperator> NAMED_BY_THE_PARSER =
      Map.of(
          SqlStdOperatorTable.PERCENTILE_CONT, PERCENTILE_CONT,
          SqlStdOperatorTable.PERCENTILE_DISC, PERCENTILE_DISC,
          SqlLibraryOperators.ARRAY_AGG, ARRAY_AGG);

  /** Makes each call of one of those three a call of ChalkQL's, in place. */
  static void asOwn(SqlNode statement) {
    statement.accept(
        new SqlBasicVisitor<Void>() {
          @Override
          public @Nullable Void visit(SqlCall call) {
            SqlOperator own = NAMED_BY_THE_PARSER.get(call.getOperator());
            if (own != null) {
              ((SqlBasicCall) call).setOperator(own);
            }
            return super.visit(call);
          }
        });
  }

  /** Whether an aggregate may be asked of no rows: a statement's one group, or what a filter leaves. */
  private static boolean mayBeOfNothing(org.apache.calcite.sql.SqlOperatorBinding binding) {
    return binding.hasEmptyGroup() || binding.hasFilter();
  }

  /**
   * Chained before the standard table, so a statement resolves these rather than Calcite's: a
   * chain answers a name with every table's operator in order, and the first is the one used.
   */
  private static final ImmutableList<org.apache.calcite.sql.SqlOperator> BEFORE_THE_STANDARDS =
      ImmutableList.of(
          CURRENT_TIMESTAMP,
          new StandardTimestamp("LOCALTIMESTAMP"),
          CURRENT_TIME,
          LOCALTIME,
          OCTET_LENGTH,
          BITAND,
          BITOR,
          BITXOR,
          BITNOT);

  /**
   * The standard table with {@link #NTH_VALUE} in the place of its own. It can't be chained before, as
   * {@link #BEFORE_THE_STANDARDS} are: where a name finds two aggregates, the validator takes neither.
   */
  private static final SqlOperatorTable STANDARD =
      new SqlOperatorTable() {
        @Override
        public void lookupOperatorOverloads(
            SqlIdentifier name,
            @Nullable SqlFunctionCategory category,
            SqlSyntax syntax,
            List<SqlOperator> found,
            SqlNameMatcher matcher) {
          SqlStdOperatorTable.instance()
              .lookupOperatorOverloads(name, category, syntax, found, matcher);
          found.replaceAll(this::own);
        }

        @Override
        public List<SqlOperator> getOperatorList() {
          return SqlStdOperatorTable.instance().getOperatorList().stream().map(this::own).toList();
        }

        private SqlOperator own(SqlOperator operator) {
          return operator == SqlStdOperatorTable.NTH_VALUE ? NTH_VALUE : operator;
        }
      };

  /** Just Chalk's own operators, for the clash check a user function is registered through. */
  public static SqlOperatorTable chalkOperators() {
    return SqlOperatorTables.of(OWN);
  }

  /** The standard table with Chalk's functions chained after it. */
  public static SqlOperatorTable instance() {
    return instance(ImmutableList.of());
  }

  /**
   * The same, plus the dialect libraries this request asked for (D60,
   * {@code 14-windows-ii.md} §6). {@code STRING_AGG} and {@code ARRAY_AGG} live in POSTGRESQL,
   * {@code ARRAY_TO_STRING} in BIG_QUERY, and a host that wants them says so per statement rather
   * than the planner deciding for everyone.
   *
   * <p>The libraries come last, so a dialect can never shadow a standard operator: the chain returns
   * the first table that resolves a name.
   */
  public static SqlOperatorTable instance(List<SqlLibrary> libraries) {
    return instance(libraries, chalk.planner.catalog.UserFunctions.EMPTY);
  }

  /**
   * The same, plus the functions the catalog declares (D77). They come <em>last</em>, after the
   * standard table, Chalk's own and the request's libraries, so a built-in always wins — which is
   * safe only because {@code UserFunctions} refuses a clash at registration rather than shadowing
   * one here.
   */
  public static SqlOperatorTable instance(
      List<SqlLibrary> libraries, chalk.planner.catalog.UserFunctions functions) {
    SqlOperatorTable table =
        SqlOperatorTables.chain(
            SqlOperatorTables.of(BEFORE_THE_STANDARDS),
            STANDARD,
            SqlOperatorTables.of(OWN));
    if (!libraries.isEmpty()) {
      table = SqlOperatorTables.chain(table, libraryTable(libraries));
    }
    if (!functions.isEmpty()) {
      table = SqlOperatorTables.chain(table, functions.operatorTable());
    }
    return table;
  }

  /**
   * Calcite's table of these libraries' functions, with two put right.
   *
   * <p>Redshift's {@code CONCAT} (F349): Calcite gives it Oracle's, which skips a NULL; Redshift documents
   * that a NULL argument makes it NULL, as MySQL's does.
   *
   * <p>Oracle's {@code ADD_MONTHS} (F509): Calcite gives it Spark's, which keeps the day of the month, where
   * Oracle's keeps the last day of a month the last ({@link OracleMonths}). Where both libraries are named,
   * or all of them, it is Oracle's.
   */
  private static SqlOperatorTable libraryTable(List<SqlLibrary> libraries) {
    SqlOperatorTable table = SqlLibraryOperatorTableFactory.INSTANCE.getOperatorTable(libraries);
    boolean oracle = SqlLibrary.expand(libraries).contains(SqlLibrary.ORACLE);
    if (!oracle && !libraries.contains(SqlLibrary.REDSHIFT)) {
      return table;
    }
    return SqlOperatorTables.of(
        table.getOperatorList().stream().map(op -> asTheLibraryHasIt(op, oracle)).distinct().toList());
  }

  private static SqlOperator asTheLibraryHasIt(SqlOperator operator, boolean oracle) {
    if (oracle) {
      return operator == SqlLibraryOperators.ADD_MONTHS ? OracleMonths.ADD_MONTHS : operator;
    }
    return operator == SqlLibraryOperators.CONCAT2 ? SqlLibraryOperators.CONCAT_FUNCTION : operator;
  }

  /**
   * A stable summary for {@code PlannerConfig.configHash()}. The libraries are <em>not</em> part of
   * it: like the conformance level they are a per-request option, and a client that asks for one
   * puts it in its own cache key (D60).
   */
  public static String summary() {
    return "operators=std+TIME_BUCKET+FINGERPRINT+PRESENT+ILIKE+BOOL_AND+BOOL_OR+MAX_BY+MIN_BY+ORDINARY+BITWISE+PERCENTILES+NTH_VALUE+ARRAY_AGG";
  }
}
