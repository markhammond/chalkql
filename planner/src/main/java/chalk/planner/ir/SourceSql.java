package chalk.planner.ir;

import chalk.ir.v1.DialectProfile;
import chalk.planner.catalog.ChalkTable;
import chalk.planner.plan.SourceConvention;
import chalk.planner.plan.SourceDialects;
import chalk.planner.plan.rel.ProjectedRelOptTable;
import chalk.planner.plan.rel.SourceScan;
import com.google.common.collect.ImmutableList;
import java.util.ArrayList;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import org.apache.calcite.plan.RelOptTable;
import org.apache.calcite.rel.RelCollations;
import org.apache.calcite.rel.RelFieldCollation;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.core.Join;
import org.apache.calcite.rel.core.JoinRelType;
import org.apache.calcite.rel.core.TableScan;
import org.apache.calcite.rel.rel2sql.RelToSqlConverter;
import org.apache.calcite.rel.rel2sql.SqlImplementor;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeField;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexInputRef;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlDialect;
import org.apache.calcite.sql.SqlIdentifier;
import org.apache.calcite.sql.SqlJoin;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlLiteral;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlNodeList;
import org.apache.calcite.sql.SqlOperator;
import org.apache.calcite.sql.SqlSelect;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.SqlWriterConfig;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.sql.type.SqlTypeUtil;
import org.apache.calcite.sql.util.SqlShuttle;
import org.apache.calcite.sql.util.SqlString;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * Generated SQL for a pushed subtree (§2). Calcite's {@code RelToSqlConverter} does the work; the
 * only thing Chalk adds is the table name, because a {@code SourceScan}'s qualified name is Chalk's
 * schema name for the source, not the name the source knows the table by.
 *
 * <p>Two facts about the converter that the JDBC-adapter template does not make obvious and that
 * matter here (recorded in ADR 0020):
 *
 * <ul>
 *   <li><b>Dynamic parameters.</b> {@code SqlImplementor} converts a {@code RexDynamicParam} into a
 *       {@code SqlDynamicParam}, which every dialect unparses as {@code ?}. So a source that takes
 *       parameters gets positional {@code ?} placeholders, and one that does not never sees a
 *       {@code RexDynamicParam} in an expression at all, because
 *       {@link chalk.planner.plan.PushdownGate} refuses to push one. Which parameter each
 *       placeholder stands for is read off the writer ({@link Generated#placeholders}) rather than
 *       assumed from the numbering: a dialect that spells a bound as {@code TOP (?)} writes that
 *       placeholder before the statement's own.
 *   <li><b>Casts and quoting.</b> The converter emits a cast wherever the rel tree has a {@code
 *       CAST}, spelled through {@code SqlDialect.getCastSpec}, and quotes every identifier with the
 *       dialect's quote string. Both therefore follow the profile, which is what {@link
 *       SourceDialects} exists to arrange.
 * </ul>
 */
public final class SourceSql {
  private SourceSql() {}

  /**
   * The SQL for {@code pushed}, and what its {@code ?} placeholders stand for in the order they
   * appear in it.
   *
   * <p>{@code placeholders} is the writer's own record: every {@code SqlWriter.dynamicParam(i)}
   * call the unparse made, in order, each carrying the {@code RexDynamicParam} index it was given
   * — and a {@code 0} for a key set, which writes its one placeholder through the same method
   * (see {@link chalk.planner.plan.ChalkKeySet}). Reading it off the writer is what makes
   * "placeholder order" a fact about the text rather than a hope about the converter: a dialect
   * that spells a bound at the <em>front</em> of the statement puts that placeholder first, and
   * the parameter order the source binds has to say so.
   */
  /**
   * The SQL, the parameter index each placeholder in it is for, in the order the text writes them,
   * and the placeholders that are computed from the statement's parameters rather than bound from
   * one (design 93): each index there names the expression to compute, over the statement's own
   * parameters. A value a native query's text takes is one too, and may be a value of the context.
   */
  public record Generated(String sql, List<Integer> placeholders, Map<Integer, RexNode> derived) {
    public Generated(String sql, List<Integer> placeholders) {
      this(sql, placeholders, Map.of());
    }
  }

  /**
   * Where a derived placeholder's index starts: past any statement's own parameters, so the two
   * never meet. A flag for parameter {@code i} is {@code DERIVED_BASE + i}.
   */
  static final int DERIVED_BASE = 1 << 20;

  /** Where the index of a condition computed from the parameters starts (F443), past every flag. */
  private static final int COMPUTED_BASE = 2 * DERIVED_BASE;

  /** Where the index of a value a native query's text takes starts, past every condition. */
  private static final int NATIVE_BASE = 3 * DERIVED_BASE;

  /**
   * The SQL for {@code pushed}, in its source's dialect. {@code sendsLists} is whether a value
   * compared with a list of parameters may be written as an {@code IN} list ({@link ParameterLists}).
   */
  public static Generated generate(RelNode pushed, SourceConvention convention, boolean sendsLists) {
    DialectProfile profile = convention.profile();
    SqlDialect dialect = SourceDialects.of(profile);
    Map<Integer, RexNode> derived = new java.util.TreeMap<>();
    RelNode written = SourceRelToSqlConverter.forDialect(pushed, dialect, derived);
    if (sendsLists) {
      written =
          SourceRelToSqlConverter.substitute(
              written,
              rel -> ParameterLists.of(rel.getCluster().getRexBuilder(), convention.capabilities()));
    }
    if (SourceDialects.bindsDecimalsAsText(dialect)) {
      written =
          SourceRelToSqlConverter.substitute(
              written,
              // A LIMIT's count is a whole number, and is one wherever it stands.
              rel ->
                  rel instanceof org.apache.calcite.rel.core.Sort
                      ? new RexShuttle()
                      : new SourceRelToSqlConverter.TypedDecimals(rel.getCluster().getRexBuilder()));
    }
    SqlImplementor.Result result = new SourceRelToSqlConverter(dialect, derived, profile.getSupportsNullOrderingClause())
            .visitRoot(written);
    // Never a star (F35): the source would answer with its physical columns in its own order.
    SqlNode node =
        ByteLiterals.written(
            OrderKeys.qualified(SelectStar.named(result.asStatement(), pushed)), dialect);

    SqlString sql =
        node.toSqlString(
            config ->
                config
                    .withDialect(dialect)
                    .withLineFolding(SqlWriterConfig.LineFolding.WIDE)
                    .withFoldLength(Integer.MAX_VALUE)
                    .withIndentation(0)
                    .withClauseStartsLine(false)
                    .withSelectListItemsOnSeparateLines(false));

    // Calcite hands back a null list rather than an empty one for a statement with no placeholder.
    List<Integer> placeholders = sql.getDynamicParameters();
    return new Generated(
        singleLine(sql.getSql()), placeholders == null ? List.of() : placeholders, Map.copyOf(derived));
  }

  /**
   * The query text on one line: a wire value and a golden file, not something a person reads in a
   * terminal, and a golden that differed by line breaks between platforms would be a false failure.
   *
   * <p>Written as a scanner rather than a regular expression because a regular expression over the
   * finished text would also rewrite the inside of a string literal — turning
   * {@code WHERE name = 'John\n Smith'} into a different predicate, which is a wrong-answer bug
   * rather than a formatting one. Quoted identifiers are skipped for the same reason, and so is a
   * {@link NativeQuery}, whose marks are taken out here.
   */
  public static String singleLine(String sql) {
    StringBuilder out = new StringBuilder(sql.length());
    boolean pendingSpace = false;
    for (int i = 0; i < sql.length(); i++) {
      char c = sql.charAt(i);
      if (c == '\'' || c == '"' || c == '`') {
        if (pendingSpace) {
          out.append(' ');
          pendingSpace = false;
        }
        i = copyQuoted(sql, i, c, out);
        continue;
      }
      int close = c == NativeQuery.OPEN ? sql.indexOf(NativeQuery.CLOSE, i) : -1;
      if (close >= 0) {
        out.append(sql, i + 1, close);
        i = close;
        continue;
      }
      if (Character.isWhitespace(c)) {
        pendingSpace = out.length() > 0;
        continue;
      }
      if (pendingSpace) {
        out.append(' ');
        pendingSpace = false;
      }
      out.append(c);
    }
    return out.toString();
  }

  /**
   * Copies the quoted run starting at {@code start} verbatim, doubled quotes included, and returns
   * the index of its closing quote.
   */
  private static int copyQuoted(String sql, int start, char quote, StringBuilder out) {
    out.append(quote);
    int i = start + 1;
    while (i < sql.length()) {
      char c = sql.charAt(i);
      out.append(c);
      if (c == quote) {
        if (i + 1 < sql.length() && sql.charAt(i + 1) == quote) {
          out.append(quote);
          i += 2;
          continue;
        }
        return i;
      }
      i++;
    }
    return i - 1;
  }

  /**
   * The converter, with one override: a scan names the table the way the <em>source</em> does.
   * Chalk's schema name is how a query addresses the source from outside; inside the source's own
   * query it would be wrong, and often would not exist.
   */
  public static final class SourceRelToSqlConverter extends RelToSqlConverter {
    // Public, and so is its visit method: Calcite dispatches to it reflectively, and a public
    // method on a package-private class is not callable that way.
    public SourceRelToSqlConverter(SqlDialect dialect) {
      this(dialect, new java.util.HashMap<>(), true);
    }

    /**
     * The same, putting each value a native query's text takes into {@code derived}, by its index,
     * for a database that takes {@code NULLS FIRST} and {@code NULLS LAST} or does not.
     */
    SourceRelToSqlConverter(
        SqlDialect dialect, Map<Integer, RexNode> derived, boolean takesNullOrder) {
      super(dialect);
      this.derived = derived;
      this.takesNullOrder = takesNullOrder;
    }

    private final Map<Integer, RexNode> derived;

    private final boolean takesNullOrder;

    /** How many values the native queries written so far take. */
    private int nativeValues;

    /**
     * An aggregate as Calcite writes it, with one repair (F57): where the dialect answers an integer
     * {@code SUM} in a wider type than its argument — DuckDB's {@code HUGEINT}, PostgreSQL's
     * {@code BIGINT} and {@code NUMERIC} — the measure is cast back to the type the plan declares
     * for it, so the column the source returns is the column the scan contract reads. A
     * {@code SUM0} arrives here as {@code COALESCE(SUM(x), 0)} and is cast whole. Every other
     * dialect keeps its argument's type and is left as written.
     */
    @Override
    public Result visit(org.apache.calcite.rel.core.Aggregate aggregate) {
      org.apache.calcite.rel.core.Aggregate e = spelled(aggregate);
      if (groupsByParameter(e)) {
        readAsTable = e.getInput();
      }
      Result result = super.visit(e);
      if (!SourceDialects.widensIntegerSums(dialect)) {
        return result;
      }
      SqlSelect select = result.asSelect();
      SqlNodeList items = select.getSelectList();
      if (items == null) {
        return result;
      }
      int keys = e.getGroupCount();
      List<org.apache.calcite.rel.core.AggregateCall> calls = e.getAggCallList();
      for (int i = 0; i < calls.size(); i++) {
        org.apache.calcite.rel.core.AggregateCall call = calls.get(i);
        SqlKind kind = call.getAggregation().getKind();
        if ((kind != SqlKind.SUM && kind != SqlKind.SUM0) || !SqlTypeUtil.isIntType(call.getType())) {
          continue;
        }
        int index = keys + i;
        if (index >= items.size()) {
          continue;
        }
        SqlNode item = items.get(index);
        SqlNode alias = null;
        SqlNode measure = item;
        if (item.getKind() == SqlKind.AS) {
          alias = ((SqlCall) item).operand(1);
          measure = ((SqlCall) item).operand(0);
        }
        SqlNode cast =
            SqlStdOperatorTable.CAST.createCall(POS, measure, dialect.getCastSpec(call.getType()));
        if (SourceDialects.clampsIntegerSumCasts(dialect)) {
          cast = guarded(cast, measure, dialect, e.getCluster().getTypeFactory());
        }
        items.set(index, alias == null ? cast : SqlStdOperatorTable.AS.createCall(POS, cast, alias));
      }
      return result;
    }

    /**
     * A sort that says nothing of NULL for a key that is never NULL, where the database has no clause
     * to say it with or the dialect would write an expression in its place: {@code ORDER BY "id" IS
     * NULL, "id"} may keep a database from reading the rows in an index's order.
     */
    @Override
    public Result visit(org.apache.calcite.rel.core.Sort sort) {
      List<RelDataTypeField> fields = sort.getInput().getRowType().getFieldList();
      List<RelFieldCollation> keys = new ArrayList<>();
      for (RelFieldCollation key : sort.getCollation().getFieldCollations()) {
        boolean needless =
            !fields.get(key.getFieldIndex()).getType().isNullable()
                && key.nullDirection != RelFieldCollation.NullDirection.UNSPECIFIED
                && (!takesNullOrder
                    || SourceDialects.placesNulls(
                        dialect,
                        key.nullDirection == RelFieldCollation.NullDirection.FIRST,
                        key.getDirection().isDescending()));
        keys.add(needless ? key.withNullDirection(RelFieldCollation.NullDirection.UNSPECIFIED) : key);
      }
      return super.visit(
          keys.equals(sort.getCollation().getFieldCollations())
              ? sort
              : org.apache.calcite.rel.logical.LogicalSort.create(
                  sort.getInput(), RelCollations.of(keys), sort.offset, sort.fetch));
    }

    /** The rows an aggregate being written reads by name, from a sub-query of their own. */
    private @Nullable RelNode readAsTable;

    /**
     * Whether an aggregate groups by an expression with a parameter in it (F496). Written in one
     * select, the expression stands in both {@code SELECT} and {@code GROUP BY}, each with a {@code
     * ?} of its own, and a database that takes them for two values refuses the first as not grouped.
     * So the expression is computed once, in a sub-query, and grouped by its name.
     */
    private static boolean groupsByParameter(org.apache.calcite.rel.core.Aggregate e) {
      if (!(e.getInput() instanceof org.apache.calcite.rel.core.Project project)) {
        return false;
      }
      for (int key : e.getGroupSet()) {
        if (org.apache.calcite.rex.RexUtil.containsDynamicParam(project.getProjects().get(key))) {
          return true;
        }
      }
      return false;
    }

    @Override
    protected Result dispatch(RelNode e) {
      if (e != readAsTable) {
        return super.dispatch(e);
      }
      readAsTable = null;
      Result rows = super.dispatch(e).resetAlias();
      String name = qualifierOf(rows);
      return name == null
          ? rows
          : result(
              wrap(rows.asSelect(), name),
              ImmutableList.of(SqlImplementor.Clause.FROM),
              name,
              e.getRowType(),
              com.google.common.collect.ImmutableMap.of(name, e.getRowType()));
    }

    /** The aggregate with each least or greatest boolean under the name this dialect has for it (F265). */
    private org.apache.calcite.rel.core.Aggregate spelled(org.apache.calcite.rel.core.Aggregate e) {
      List<org.apache.calcite.rel.core.AggregateCall> calls = new ArrayList<>(e.getAggCallList());
      boolean changed = false;
      for (int i = 0; i < calls.size(); i++) {
        org.apache.calcite.rel.core.AggregateCall call = calls.get(i);
        if (!SourceDialects.isBooleanExtremum(call)) {
          continue;
        }
        org.apache.calcite.sql.SqlAggFunction spelling = SourceDialects.booleanExtremum(dialect, call);
        if (spelling != null && spelling != call.getAggregation()) {
          calls.set(i, call.withFunction(spelling));
          changed = true;
        }
      }
      return changed
          ? e.copy(e.getTraitSet(), e.getInput(), e.getGroupSet(), e.getGroupSets(), calls)
          : e;
    }

    /**
     * A sum's cast back that fails where the sum is out of {@code BIGINT}'s range, as Chalk's own sum
     * does, for a dialect whose cast would clamp it (F338): {@code CAST(m AS SIGNED) + CASE WHEN m >
     * 9223372036854775807 THEN 9223372036854775807 WHEN m < -9223372036854775808 THEN
     * -9223372036854775807 ELSE 0 END}. In range the added term is 0 and the cast is exact, a bound
     * included; past either bound the clamped cast plus the term overflows {@code BIGINT}
     * arithmetic, which MySQL refuses ("BIGINT value is out of range", 1690). No rows, or only NULLs,
     * stay NULL. Measured on 8.4.13 and 9.7.4, grouped and not. A sum declared narrower than
     * {@code BIGINT} arrives as one and is narrowed by the reader, checked.
     */
    private static SqlNode guarded(
        SqlNode cast, SqlNode measure, SqlDialect dialect, org.apache.calcite.rel.type.RelDataTypeFactory types) {
      SqlNode bigint =
          dialect.getCastSpec(types.createSqlType(org.apache.calcite.sql.type.SqlTypeName.BIGINT));
      SqlNode max = SqlLiteral.createExactNumeric("9223372036854775807", POS);
      SqlNode min = SqlLiteral.createExactNumeric("-9223372036854775808", POS);
      SqlNode term =
          SqlStdOperatorTable.CASE.createCall(
              null,
              POS,
              null,
              new SqlNodeList(
                  List.of(
                      SqlStdOperatorTable.GREATER_THAN.createCall(POS, measure, max),
                      SqlStdOperatorTable.LESS_THAN.createCall(POS, measure, min)),
                  POS),
              new SqlNodeList(
                  List.of(
                      SqlStdOperatorTable.CAST.createCall(POS, max, bigint),
                      SqlStdOperatorTable.CAST.createCall(
                          POS, SqlLiteral.createExactNumeric("-9223372036854775807", POS), bigint)),
                  POS),
              SqlLiteral.createExactNumeric("0", POS));
      return SqlStdOperatorTable.PLUS.createCall(POS, cast, term);
    }

    @Override
    public Result visit(TableScan scan) {
      ChalkTable table = scan.getTable().unwrap(ChalkTable.class);
      if (table != null && table.nativeQuery() != null) {
        int first = NATIVE_BASE + nativeValues;
        List<RexNode> values =
            NativeQuery.values(table, scan.getTable(), scan.getCluster().getTypeFactory());
        for (RexNode value : values) {
          derived.put(NATIVE_BASE + nativeValues++, value);
        }
        return result(
            NativeQuery.of(
                table.nativeQuery().getTextList(), first, table.tableName(), scan.getRowType().getFieldNames()),
            ImmutableList.of(Clause.FROM),
            scan,
            null);
      }
      return result(
          new TableName(remoteName(scan.getTable()), SqlParserPos.ZERO), ImmutableList.of(Clause.FROM), scan, null);
    }

    /**
     * The subtree this converter is given, with the dialect's own operator substituted wherever the
     * standard one would mean something else there (F27, ADR 0027).
     *
     * <p>Five substitutions today: a {@code DIVIDE} whose result type is an integer kind, on a
     * dialect whose {@code /} is real division; one whose result type is a DECIMAL, on a dialect
     * whose {@code /} rounds at a scale of its own (F377, {@link ExactDecimalDivision}); DECIMAL arithmetic
     * ChalkQL rounds (F340, {@link chalk.planner.plan.DecimalResults}); what a dialect
     * would read in its session's time zone (F426, {@link chalk.planner.plan.UtcTimestamps}); and a
     * timestamp's digits it would round (F430, {@link chalk.planner.plan.TimestampDigits}). They are made here rather than in the dialect because only the rel tree knows the type — a
     * {@code SqlCall} carries none — and on the way in rather than by overriding a visit method
     * because {@code SqlImplementor.visitRoot} is final and every {@code Project}, {@code Filter}
     * and {@code Join} would otherwise need its own override.
     *
     * <p>The rewrite is total over the subtree: a division in a projection reaches the client as
     * the declared type, and one folded inside a predicate — which never reaches the client, and
     * whose wrong answer would therefore be silent — is evaluated the way Chalk evaluates it.
     */
    public static RelNode forDialect(RelNode pushed, SqlDialect dialect) {
      return forDialect(pushed, dialect, new java.util.HashMap<>());
    }

    /** The same, putting each derived placeholder it writes into {@code derived}, by its index. */
    public static RelNode forDialect(RelNode pushed, SqlDialect dialect, Map<Integer, RexNode> derived) {
      // A guarded rule condition (F302) is written as the condition: the guard is the client's, and
      // the gate sent only a condition that cannot raise.
      RelNode unguarded = substitute(pushed, rel -> new Unguarded());
      // F509: months, in the forms Oracle answers as ChalkQL does. Its own ADD_MONTHS is sent to it as
      // written, and to any other database as the sums it stands for.
      RelNode months =
          substitute(
              unguarded,
              rel ->
                  dialect instanceof chalk.planner.plan.ChalkSqlDialects.Oracle
                      ? chalk.planner.plan.OracleMonths.shuttle(rel.getCluster().getRexBuilder(), dialect)
                      : chalk.planner.plan.OracleMonths.expander(rel.getCluster().getRexBuilder()));
      // F501: a parameter that is an interval, written so that the database reads it as one.
      RelNode intervals =
          SourceDialects.takesIntervalParameters(dialect)
              ? substitute(
                  months,
                  rel -> new IntervalParameters(
                      rel.getCluster().getRexBuilder(),
                      SourceDialects.castsIntervalParameters(dialect),
                      dialect))
              : months;
      SqlOperator integerDivision = SourceDialects.integerDivision(dialect);
      RelNode divided =
          integerDivision == null
              ? intervals
              : substitute(
                  intervals,
                  rel -> new IntegerDivision(integerDivision, rel.getCluster().getRexBuilder()));
      // F340, F377: a DECIMAL result cast into its declared scale, and a division by such a constant
      // multiplied by its reciprocal. Before the exact division, which writes every other.
      RelNode scaled =
          substitute(
              divided,
              rel -> chalk.planner.plan.DecimalResults.shuttle(rel.getCluster().getRexBuilder(), dialect));
      // F377: a DECIMAL quotient written to be computed exactly and rounded once into its scale.
      RelNode exact =
          SourceDialects.writesDecimalDivisionExactly(dialect)
              ? substitute(
                  scaled, rel -> ExactDecimalDivision.shuttle(rel.getCluster().getRexBuilder()))
              : scaled;

      // Design 93: Oracle rounds a double cast to an integer half to even only through ROUND of a
      // binary double, so the cast is written over it.
      RelNode rounded =
          dialect instanceof chalk.planner.plan.ChalkSqlDialects.Oracle
              ? substitute(exact, rel -> new RoundedHalfEven(rel.getCluster().getRexBuilder()))
              : exact;
      // Design 93: comparisons with an empty string, written to answer as Chalk does where the
      // database stores '' as NULL.
      RelNode emptied =
          SourceDialects.storesEmptyStringAsNull(dialect)
              ? substitute(
                  rounded,
                  rel ->
                      new EmptyStrings(
                          rel.getCluster().getRexBuilder(), derived, topLevel(rel), keeping(rel)))
              : rounded;

      // Design 93: before 23, Oracle tests a column of booleans, a NUMBER(1), by comparing it.
      RelNode tested =
          SourceDialects.takesAConditionAsAValue(dialect)
              ? emptied
              : substitute(
                  emptied,
                  rel -> new BooleanConditions(
                      rel.getCluster().getRexBuilder(),
                      rel instanceof org.apache.calcite.rel.core.Filter
                          || rel instanceof org.apache.calcite.rel.core.Join));

      // F426: a TIMESTAMP WITH TIME ZONE read on a calendar, in UTC rather than the session's zone.
      RelNode inUtc =
          SourceDialects.readsInstantsInUtc(dialect)
              ? substitute(
                  tested,
                  rel -> chalk.planner.plan.UtcTimestamps.shuttle(rel.getCluster().getRexBuilder()))
              : tested;

      // F430: a timestamp cast to fewer digits, cut rather than rounded. After the zones, whose casts of
      // an instant are by then casts of its wall clock.
      RelNode cut =
          SourceDialects.cutsDigits(dialect)
              ? substitute(
                  inUtc,
                  rel -> chalk.planner.plan.TimestampDigits.shuttle(rel.getCluster().getRexBuilder()))
              : inUtc;
      // After the cut, so that a value cut to milliseconds is not written out.
      RelNode listed =
          substitute(
              cut, rel -> chalk.planner.plan.FineTimeLists.shuttle(rel.getCluster().getRexBuilder()));

      // Design 93: a UTF-16 column ordered, searched or transformed through the dialect's conversion
      // to a character set that orders by code point; compared for equality as stored.
      SqlOperator conversion = SourceDialects.utf16Conversion(dialect);
      RelNode converted = conversion == null ? listed : Utf16Converted.apply(listed, conversion);

      return substitute(converted, rel -> new Coalesced(rel.getCluster().getRexBuilder()));
    }

    /**
     * A column its source holds as UTF-16 ({@code Column.utf16_in_source}, design 93), written
     * through the dialect's conversion wherever Chalk's answer depends on its order or its characters:
     * a range, a {@code LIKE} whose pattern has a {@code _} or isn't a literal, a function, a sort key,
     * {@code MIN} or {@code MAX}. Equality, {@code IS [NOT] DISTINCT FROM}, {@code IS [NOT] NULL} and a
     * literal {@code LIKE} pattern of {@code %} alone keep the column as stored, so an index still
     * answers them: UTF-16 equality is code-point equality, and {@code %} matches whole characters.
     * A sort key or an aggregate's argument is converted in the projection under it, which reads the
     * same string.
     */
    private static final class Utf16Converted extends RexShuttle {
      private final RexBuilder rexBuilder;
      private final SqlOperator conversion;
      private final java.util.BitSet fields;

      private Utf16Converted(RexBuilder rexBuilder, SqlOperator conversion, java.util.BitSet fields) {
        this.rexBuilder = rexBuilder;
        this.conversion = conversion;
        this.fields = fields;
      }

      static RelNode apply(RelNode pushed, SqlOperator conversion) {
        RelNode operands =
            substitute(
                pushed,
                rel -> new Utf16Converted(rel.getCluster().getRexBuilder(), conversion, utf16Fields(rel)));
        return keys(operands, conversion);
      }

      /** The UTF-16 fields among those {@code rel}'s expressions read: its inputs' fields, in order. */
      private static java.util.BitSet utf16Fields(RelNode rel) {
        java.util.BitSet utf16 = new java.util.BitSet();
        org.apache.calcite.rel.metadata.RelMetadataQuery mq = rel.getCluster().getMetadataQuery();
        int offset = 0;
        for (RelNode input : rel.getInputs()) {
          for (int i = 0; i < input.getRowType().getFieldCount(); i++) {
            if (chalk.planner.plan.DifferingStrings.utf16(input, i, mq)) {
              utf16.set(offset + i);
            }
          }
          offset += input.getRowType().getFieldCount();
        }
        return utf16;
      }

      @Override
      public RexNode visitCall(RexCall call) {
        boolean asStored =
            chalk.planner.plan.DifferingStrings.equalityAsStored(call) || likeOfPercentAlone(call);
        List<RexNode> operands = new ArrayList<>(call.getOperands().size());
        boolean changed = false;
        for (RexNode operand : call.getOperands()) {
          RexNode next =
              operand instanceof RexInputRef ref
                  ? (!asStored && fields.get(ref.getIndex()) ? converted(ref) : ref)
                  : operand.accept(this);
          changed |= next != operand;
          operands.add(next);
        }
        return changed ? call.clone(call.getType(), operands) : call;
      }

      private RexNode converted(RexInputRef ref) {
        return rexBuilder.makeCall(ref.getType(), conversion, List.of(ref));
      }

      /** {@code column LIKE 'literal'} with no {@code _}: whole characters either side. */
      private static boolean likeOfPercentAlone(RexCall call) {
        if (call.getKind() != SqlKind.LIKE || !(call.getOperands().get(0) instanceof RexInputRef)) {
          return false;
        }
        String pattern =
            call.getOperands().get(1) instanceof org.apache.calcite.rex.RexLiteral literal
                ? literal.getValueAs(String.class)
                : null;
        return pattern != null && pattern.indexOf('_') < 0;
      }

      /** Sort keys and aggregate arguments over a UTF-16 column, converted beneath. */
      private static RelNode keys(RelNode rel, SqlOperator conversion) {
        RelNode rewritten = rel;
        List<RelNode> inputs = rel.getInputs();
        if (!inputs.isEmpty()) {
          List<RelNode> next = new ArrayList<>(inputs.size());
          boolean changed = false;
          for (RelNode input : inputs) {
            RelNode keyed = keys(input, conversion);
            changed |= keyed != input;
            next.add(keyed);
          }
          if (changed) {
            rewritten = rel.copy(rel.getTraitSet(), next);
          }
        }
        org.apache.calcite.rel.metadata.RelMetadataQuery mq = rel.getCluster().getMetadataQuery();
        java.util.BitSet keys = new java.util.BitSet();
        if (rewritten instanceof org.apache.calcite.rel.core.Sort sort) {
          for (org.apache.calcite.rel.RelFieldCollation field : sort.getCollation().getFieldCollations()) {
            if (chalk.planner.plan.DifferingStrings.utf16(sort.getInput(), field.getFieldIndex(), mq)) {
              keys.set(field.getFieldIndex());
            }
          }
        } else if (rewritten instanceof org.apache.calcite.rel.core.Aggregate aggregate) {
          for (org.apache.calcite.rel.core.AggregateCall call : aggregate.getAggCallList()) {
            if (call.getAggregation().getKind() != SqlKind.COUNT) {
              for (int argument : call.getArgList()) {
                if (chalk.planner.plan.DifferingStrings.utf16(aggregate.getInput(), argument, mq)) {
                  keys.set(argument);
                }
              }
            }
            for (org.apache.calcite.rel.RelFieldCollation field : call.getCollation().getFieldCollations()) {
              if (chalk.planner.plan.DifferingStrings.utf16(aggregate.getInput(), field.getFieldIndex(), mq)) {
                keys.set(field.getFieldIndex());
              }
            }
          }
        }
        if (keys.isEmpty()) {
          return rewritten;
        }
        RelNode input = rewritten.getInput(0);
        return rewritten.copy(rewritten.getTraitSet(), List.of(underConversion(input, keys, conversion)));
      }

      /**
       * {@code input} with {@code fields} read through the conversion: a projection's bare references
       * rewritten in place, any other input under a projection of its own. The row type is unchanged.
       */
      private static RelNode underConversion(RelNode input, java.util.BitSet fields, SqlOperator conversion) {
        RexBuilder rexBuilder = input.getCluster().getRexBuilder();
        if (input instanceof org.apache.calcite.rel.core.Project project) {
          List<RexNode> projects = new ArrayList<>(project.getProjects());
          boolean changed = false;
          for (int i = fields.nextSetBit(0); i >= 0; i = fields.nextSetBit(i + 1)) {
            if (projects.get(i) instanceof RexInputRef ref) {
              projects.set(i, rexBuilder.makeCall(ref.getType(), conversion, List.of(ref)));
              changed = true;
            }
          }
          return changed
              ? project.copy(project.getTraitSet(), project.getInput(), projects, project.getRowType())
              : project;
        }
        List<RexNode> projects = new ArrayList<>(input.getRowType().getFieldCount());
        for (int i = 0; i < input.getRowType().getFieldCount(); i++) {
          RexNode ref = rexBuilder.makeInputRef(input, i);
          projects.add(fields.get(i) ? rexBuilder.makeCall(ref.getType(), conversion, List.of(ref)) : ref);
        }
        return org.apache.calcite.rel.logical.LogicalProject.create(
            input, List.of(), projects, input.getRowType(), java.util.Set.of());
      }
    }

    /**
     * A column of booleans tested as a condition, written {@code flag <> 0} for a database whose SQL
     * has no {@code BOOLEAN} (Oracle before 23, design 93), where the column is a {@code NUMBER(1)}
     * and a bare {@code WHERE flag} is refused. {@code <> 0} reads the column as the reader does, any
     * value but 0 true; a NULL is unknown either way. A condition is a filter's or a join's, an
     * operand of {@code AND}, {@code OR} or {@code NOT} in one, or a {@code CASE}'s {@code WHEN}.
     */
    private static final class BooleanConditions extends RexShuttle {
      private final RexBuilder rexBuilder;

      /** Whether the expression being visited stands where a condition goes. */
      private boolean condition;

      BooleanConditions(RexBuilder rexBuilder, boolean conditions) {
        this.rexBuilder = rexBuilder;
        this.condition = conditions;
      }

      @Override
      public RexNode visitInputRef(org.apache.calcite.rex.RexInputRef ref) {
        if (condition && ref.getType().getSqlTypeName() == org.apache.calcite.sql.type.SqlTypeName.BOOLEAN) {
          return rexBuilder.makeCall(
              SqlStdOperatorTable.NOT_EQUALS, ref, rexBuilder.makeExactLiteral(java.math.BigDecimal.ZERO));
        }
        return ref;
      }

      @Override
      public RexNode visitCall(RexCall call) {
        boolean outer = condition;
        boolean logical =
            call.getKind() == SqlKind.AND || call.getKind() == SqlKind.OR || call.getKind() == SqlKind.NOT;
        int last = call.getOperands().size() - 1;
        List<RexNode> operands = new ArrayList<>(call.getOperands().size());
        boolean changed = false;
        try {
          for (int i = 0; i < call.getOperands().size(); i++) {
            condition =
                logical
                    ? outer
                    : call.getKind() == SqlKind.CASE && i < last && i % 2 == 0;
            RexNode operand = call.getOperands().get(i);
            RexNode visited = operand.accept(this);
            changed |= visited != operand;
            operands.add(visited);
          }
        } finally {
          condition = outer;
        }
        return changed ? call.clone(call.getType(), operands) : call;
      }
    }

    /**
     * A comparison with an empty string, or with a string parameter that may be one, written for a
     * database that stores {@code ''} as NULL so that it answers as Chalk does, NULLs included and
     * under {@code NOT} too (design 93, decision d). No value the database holds is {@code ''}, so:
     *
     * <ul>
     *   <li>{@code x = ''}, {@code x < ''}, {@code x <= ''} and {@code x LIKE ''} are {@code x <> x}:
     *       unknown where {@code x} is NULL and false elsewhere;
     *   <li>{@code x <> ''}, {@code x > ''} and {@code x >= ''} are {@code x = x}: unknown where it
     *       is NULL and true elsewhere;
     *   <li>{@code x IS DISTINCT FROM ''} is true, and {@code IS NOT DISTINCT FROM ''} false.
     * </ul>
     *
     * <p>A parameter's value isn't known here, so the comparison is written beside a flag, a
     * placeholder Chalk computes from the parameter as it binds, 1 when it is {@code ''}: {@code x =
     * ?} as {@code (x = ? AND (f = 0 OR x IS NULL))}, which a flag of 1 makes false for every value
     * {@code x} holds; {@code x > ?} as {@code (x > ? OR (f = 1 AND x IS NOT NULL))}, which a flag of
     * 1 makes true for every one. Both keep the comparison itself as one side, so an index on
     * {@code x} still answers it, a keyset page's cursor included.
     *
     * <p>The flag is left out where it would change no row (F442). {@code x = ?}, {@code x < ?},
     * {@code x <= ?} and {@code x LIKE ?} are unknown in the database for {@code ''} and false in
     * Chalk, and a filter or a join drops a row for either, through any {@code AND} and {@code OR}.
     * Under a {@code NOT} or as a value the two differ, and the flag stays. So a list of string
     * parameters in a filter is one {@code IN} list, as a list of numbers is, and so is a list of
     * literals anywhere, unless one of them is {@code ''}.
     *
     * <p>A condition over the parameters alone, such as {@code ? IS NULL} or {@code ? = ''}, is
     * computed by Chalk as it binds and sent as {@code ? = 1} (F443), so an optional filter, {@code ?
     * IS NULL OR x = ?}, is the database's to answer.
     */
    private static final class EmptyStrings extends RexShuttle {
      private final RexBuilder rexBuilder;
      private final Map<Integer, RexNode> derived;
      private final Set<RexNode> topLevel;
      private final Set<RexNode> keeping;

      EmptyStrings(
          RexBuilder rexBuilder,
          Map<Integer, RexNode> derived,
          Set<RexNode> topLevel,
          Set<RexNode> keeping) {
        this.rexBuilder = rexBuilder;
        this.derived = derived;
        this.topLevel = topLevel;
        this.keeping = keeping;
      }

      @Override
      public RexNode visitCall(RexCall call) {
        if (chalk.planner.plan.PushdownGate.answeredByParameters(call)) {
          return rexBuilder.makeCall(
              SqlStdOperatorTable.EQUALS,
              computed(call),
              rexBuilder.makeExactLiteral(java.math.BigDecimal.ONE));
        }
        boolean standsAlone = topLevel.contains(call);
        if (call.getKind() == SqlKind.SEARCH
            && org.apache.calcite.sql.type.SqlTypeUtil.inCharFamily(call.getOperands().get(0).getType())) {
          if (listOfNonEmpty(call)) {
            return super.visitCall(call);
          }
          return org.apache.calcite.rex.RexUtil.expandSearch(rexBuilder, null, call).accept(this);
        }
        RexNode visited = super.visitCall(call);
        if (visited.getKind() == SqlKind.AND || visited.getKind() == SqlKind.OR) {
          // A comparison written below is an AND or an OR itself; a condition stays flat.
          return org.apache.calcite.rex.RexUtil.flatten(rexBuilder, visited);
        }
        if (!(visited instanceof RexCall comparison)
            || !chalk.planner.plan.PushdownGate.comparedForEmptyStrings(comparison)) {
          return visited;
        }

        SqlKind kind = comparison.getKind();
        RexNode x = comparison.getOperands().get(0);
        RexNode value = comparison.getOperands().get(1);
        if (special(x)) {
          // The value on the left: mirror the comparison so it is on the right.
          RexNode swap = x;
          x = value;
          value = swap;
          kind = kind.reverse();
          comparison = (RexCall) rexBuilder.makeCall(
              comparison.getType(), mirrored(comparison.getOperator(), kind), List.of(x, value));
        }

        boolean trueForEveryValue =
            kind == SqlKind.NOT_EQUALS || kind == SqlKind.GREATER_THAN || kind == SqlKind.GREATER_THAN_OR_EQUAL;
        if (chalk.planner.plan.PushdownGate.isEmptyText(value)) {
          return switch (kind) {
            case IS_DISTINCT_FROM -> rexBuilder.makeLiteral(true);
            case IS_NOT_DISTINCT_FROM -> rexBuilder.makeLiteral(false);
            default -> rexBuilder.makeCall(
                trueForEveryValue ? SqlStdOperatorTable.EQUALS : SqlStdOperatorTable.NOT_EQUALS, x, x);
          };
        }

        if (keeping.contains(call) && falseForEmpty(kind)) {
          return comparison;
        }

        RexNode flag = flag((org.apache.calcite.rex.RexDynamicParam) value);
        RexNode one = rexBuilder.makeExactLiteral(java.math.BigDecimal.ONE);
        if (standsAlone && (kind == SqlKind.GREATER_THAN_OR_EQUAL || kind == SqlKind.GREATER_THAN)) {
          // Design 95 (F412): a top-level x >= ? drives an index, and the flag's OR would stop it. Written
          // x >= NVL(?, CASE WHEN f = 1 THEN CHR(0) END): the parameter when it is set; U+0000, below
          // every non-null string, when it is '' (bound as NULL, flag 1), as Chalk's x >= '' holds for
          // every non-null x; and NULL, unknown as in Chalk, when it is NULL (flag 0). Measured to seek.
          // F445: x > ? is that bound and (x <> ? OR f = 1), which takes the parameter itself out again.
          // Beside x > ? OR f = 1 instead, Oracle runs the two sides apart and sorts every row past it.
          RelDataType text = rexBuilder.getTypeFactory().createTypeWithNullability(value.getType(), true);
          RexNode floor =
              rexBuilder.makeCall(
                  text,
                  SqlStdOperatorTable.CASE,
                  List.of(
                      rexBuilder.makeCall(SqlStdOperatorTable.EQUALS, flag, one),
                      rexBuilder.makeCall(
                          text,
                          org.apache.calcite.sql.fun.SqlLibraryOperators.CHR,
                          List.of(rexBuilder.makeExactLiteral(java.math.BigDecimal.ZERO))),
                      rexBuilder.makeNullLiteral(text)));
          RexNode bound =
              rexBuilder.makeCall(
                  comparison.getType(),
                  SqlStdOperatorTable.GREATER_THAN_OR_EQUAL,
                  List.of(
                      x,
                      rexBuilder.makeCall(
                          text, org.apache.calcite.sql.fun.SqlLibraryOperators.NVL, List.of(value, floor))));
          return kind == SqlKind.GREATER_THAN_OR_EQUAL
              ? bound
              : rexBuilder.makeCall(
                  SqlStdOperatorTable.AND,
                  bound,
                  rexBuilder.makeCall(
                      SqlStdOperatorTable.OR,
                      rexBuilder.makeCall(SqlStdOperatorTable.NOT_EQUALS, x, value),
                      rexBuilder.makeCall(SqlStdOperatorTable.EQUALS, flag, one)));
        }
        RexNode zero = rexBuilder.makeExactLiteral(java.math.BigDecimal.ZERO);
        return switch (kind) {
          case IS_DISTINCT_FROM -> rexBuilder.makeCall(
              SqlStdOperatorTable.OR, comparison, rexBuilder.makeCall(SqlStdOperatorTable.EQUALS, flag, one));
          case IS_NOT_DISTINCT_FROM -> rexBuilder.makeCall(
              SqlStdOperatorTable.AND, comparison, rexBuilder.makeCall(SqlStdOperatorTable.EQUALS, flag, zero));
          default -> trueForEveryValue
              ? rexBuilder.makeCall(
                  SqlStdOperatorTable.OR,
                  comparison,
                  rexBuilder.makeCall(
                      SqlStdOperatorTable.AND,
                      rexBuilder.makeCall(SqlStdOperatorTable.EQUALS, flag, one),
                      rexBuilder.makeCall(SqlStdOperatorTable.IS_NOT_NULL, x)))
              : rexBuilder.makeCall(
                  SqlStdOperatorTable.AND,
                  comparison,
                  rexBuilder.makeCall(
                      SqlStdOperatorTable.OR,
                      rexBuilder.makeCall(SqlStdOperatorTable.EQUALS, flag, zero),
                      rexBuilder.makeCall(SqlStdOperatorTable.IS_NULL, x)));
        };
      }

      /** Whether a comparison of this kind with {@code ''} is false for every value but NULL. */
      private static boolean falseForEmpty(SqlKind kind) {
        return switch (kind) {
          case EQUALS, LESS_THAN, LESS_THAN_OR_EQUAL, LIKE -> true;
          default -> false;
        };
      }

      /** Whether {@code search} is an {@code IN} or a {@code NOT IN} list with no {@code ''} in it. */
      private static boolean listOfNonEmpty(RexCall search) {
        org.apache.calcite.util.Sarg<?> sarg =
            ((org.apache.calcite.rex.RexLiteral) search.getOperands().get(1))
                .getValueAs(org.apache.calcite.util.Sarg.class);
        if (sarg == null || !(sarg.isPoints() || sarg.isComplementedPoints())) {
          return false;
        }
        for (com.google.common.collect.Range<?> range : sarg.rangeSet.asRanges()) {
          if (range.hasLowerBound() && emptyText(range.lowerEndpoint())
              || range.hasUpperBound() && emptyText(range.upperEndpoint())) {
            return false;
          }
        }
        return true;
      }

      private static boolean emptyText(Comparable<?> endpoint) {
        return !(endpoint instanceof org.apache.calcite.util.NlsString text) || text.getValue().isEmpty();
      }

      private static boolean special(RexNode node) {
        return chalk.planner.plan.PushdownGate.isEmptyText(node)
            || chalk.planner.plan.PushdownGate.isTextParameter(node);
      }

      private static org.apache.calcite.sql.SqlOperator mirrored(
          org.apache.calcite.sql.SqlOperator operator, SqlKind kind) {
        return switch (kind) {
          case LESS_THAN -> SqlStdOperatorTable.LESS_THAN;
          case LESS_THAN_OR_EQUAL -> SqlStdOperatorTable.LESS_THAN_OR_EQUAL;
          case GREATER_THAN -> SqlStdOperatorTable.GREATER_THAN;
          case GREATER_THAN_OR_EQUAL -> SqlStdOperatorTable.GREATER_THAN_OR_EQUAL;
          default -> operator;
        };
      }

      /**
       * The answer to {@code condition}, which reads parameters alone: a placeholder Chalk computes as it
       * binds, 1 where it is true, 0 where it is false and NULL where it is unknown.
       */
      private RexNode computed(RexCall condition) {
        RelDataType integer =
            rexBuilder.getTypeFactory().createTypeWithNullability(
                rexBuilder.getTypeFactory().createSqlType(org.apache.calcite.sql.type.SqlTypeName.INTEGER), true);
        RexNode answer =
            rexBuilder.makeCall(
                integer,
                SqlStdOperatorTable.CASE,
                List.of(
                    condition,
                    rexBuilder.makeExactLiteral(java.math.BigDecimal.ONE, integer),
                    rexBuilder.makeCall(SqlStdOperatorTable.NOT, condition),
                    rexBuilder.makeExactLiteral(java.math.BigDecimal.ZERO, integer),
                    rexBuilder.makeNullLiteral(integer)));
        int index = COMPUTED_BASE;
        while (derived.containsKey(index) && !derived.get(index).equals(answer)) {
          index++;
        }
        derived.put(index, answer);
        return rexBuilder.makeDynamicParam(integer, index);
      }

      /**
       * The flag for {@code parameter}: a placeholder Chalk computes as it binds, {@code CASE WHEN
       * CHAR_LENGTH(?) = 0 THEN 1 ELSE 0 END} over the parameter, 1 for {@code ''} and 0 for any other
       * value or NULL.
       */
      private RexNode flag(org.apache.calcite.rex.RexDynamicParam parameter) {
        int index = DERIVED_BASE + parameter.getIndex();
        RelDataType integer =
            rexBuilder.getTypeFactory().createSqlType(org.apache.calcite.sql.type.SqlTypeName.INTEGER);
        derived.computeIfAbsent(
            index,
            i -> rexBuilder.makeCall(
                SqlStdOperatorTable.CASE,
                rexBuilder.makeCall(
                    SqlStdOperatorTable.EQUALS,
                    rexBuilder.makeCall(SqlStdOperatorTable.CHAR_LENGTH, parameter),
                    rexBuilder.makeExactLiteral(java.math.BigDecimal.ZERO)),
                rexBuilder.makeExactLiteral(java.math.BigDecimal.ONE, integer),
                rexBuilder.makeExactLiteral(java.math.BigDecimal.ZERO, integer)));
        return rexBuilder.makeDynamicParam(integer, index);
      }
    }

    /**
     * A year-month interval parameter as so many months, {@code ? * INTERVAL '1' MONTH} (F501): it is
     * bound as a plain number, which beside a date a database reads as days. A day-time one is bound as
     * an interval, and is cast to one where the dialect has to be told. A date or a timestamp an interval
     * moves is cast for every dialect ({@link SourceDialects#movedParameter}).
     */
    private static final class IntervalParameters extends RexShuttle {
      private final RexBuilder rexBuilder;
      private final boolean cast;
      private final SqlDialect dialect;

      IntervalParameters(RexBuilder rexBuilder, boolean cast, SqlDialect dialect) {
        this.rexBuilder = rexBuilder;
        this.cast = cast;
        this.dialect = dialect;
      }

      @Override
      public RexNode visitCall(RexCall call) {
        RexNode visited = super.visitCall(call);
        if (!(visited instanceof RexCall moved)
            || (moved.getKind() != SqlKind.PLUS && moved.getKind() != SqlKind.MINUS)
            || moved.getOperands().stream().noneMatch(o -> SqlTypeUtil.isInterval(o.getType()))) {
          return visited;
        }
        List<RexNode> operands = new ArrayList<>();
        for (RexNode operand : moved.getOperands()) {
          operands.add(
              operand instanceof org.apache.calcite.rex.RexDynamicParam parameter
                      && isDateOrWallClock(operand)
                  ? SourceDialects.movedParameter(rexBuilder, parameter, dialect)
                  : operand);
        }
        return moved.clone(moved.getType(), operands);
      }

      /** An instant is written with its time zone, and so with its type, already (F426). */
      private static boolean isDateOrWallClock(RexNode node) {
        SqlTypeName type = node.getType().getSqlTypeName();
        return type == SqlTypeName.DATE || type == SqlTypeName.TIMESTAMP;
      }

      @Override
      public RexNode visitDynamicParam(org.apache.calcite.rex.RexDynamicParam parameter) {
        org.apache.calcite.rel.type.RelDataType type = parameter.getType();
        if (SqlTypeName.YEAR_INTERVAL_TYPES.contains(type.getSqlTypeName())) {
          org.apache.calcite.rel.type.RelDataTypeFactory types = rexBuilder.getTypeFactory();
          org.apache.calcite.rel.type.RelDataType integer =
              types.createTypeWithNullability(
                  types.createSqlType(SqlTypeName.INTEGER), type.isNullable());
          RexNode months = rexBuilder.makeDynamicParam(integer, parameter.getIndex());
          return rexBuilder.makeCall(
              type,
              SqlStdOperatorTable.MULTIPLY,
              List.of(
                  cast ? rexBuilder.makeAbstractCast(integer, months, false) : months,
                  rexBuilder.makeIntervalLiteral(
                      java.math.BigDecimal.ONE,
                      new org.apache.calcite.sql.SqlIntervalQualifier(
                          org.apache.calcite.avatica.util.TimeUnit.MONTH,
                          null,
                          org.apache.calcite.sql.parser.SqlParserPos.ZERO))));
        }
        return cast && SqlTypeName.DAY_INTERVAL_TYPES.contains(type.getSqlTypeName())
            ? rexBuilder.makeCall(
                type, chalk.planner.plan.ChalkSqlDialects.INTERVAL_PARAMETER, List.of(parameter))
            : parameter;
      }
    }

    /**
     * A cast of a double or a float to an integer, over {@link
     * chalk.planner.plan.ChalkSqlDialects#ORACLE_ROUND_HALF_EVEN}: the cast then finds a whole number,
     * rounded half to even as Chalk rounds it.
     */
    private static final class RoundedHalfEven extends RexShuttle {
      private final RexBuilder rexBuilder;

      RoundedHalfEven(RexBuilder rexBuilder) {
        this.rexBuilder = rexBuilder;
      }

      @Override
      public RexNode visitCall(RexCall call) {
        RexNode visited = super.visitCall(call);
        if (!(visited instanceof RexCall cast)
            || cast.getKind() != SqlKind.CAST
            || cast.getOperands().size() != 1
            || !SqlTypeUtil.isIntType(cast.getType())
            || !SqlTypeUtil.isApproximateNumeric(cast.getOperands().get(0).getType())) {
          return visited;
        }
        RexNode operand = cast.getOperands().get(0);
        return rexBuilder.makeCast(
            cast.getType(),
            rexBuilder.makeCall(operand.getType(), chalk.planner.plan.ChalkSqlDialects.ORACLE_ROUND_HALF_EVEN, List.of(operand)));
      }
    }

    /**
     * A DECIMAL parameter written {@code CAST(? AS DECIMAL(p, s))}, for a database whose driver sends one
     * as text (F512). SQLite reads such a text as a number beside a column, whose declared type says to,
     * and beside nothing else: every number is less than every text there, so {@code price * 1.5 > ?} kept
     * no row. The cast says it everywhere, and SQLite still seeks its index with it (measured on 3.51). A
     * look-up's keys are only ever compared with a column.
     */
    private static final class TypedDecimals extends RexShuttle {
      private final RexBuilder rexBuilder;

      TypedDecimals(RexBuilder rexBuilder) {
        this.rexBuilder = rexBuilder;
      }

      @Override
      public RexNode visitDynamicParam(org.apache.calcite.rex.RexDynamicParam parameter) {
        return SqlTypeUtil.isDecimal(parameter.getType())
            ? rexBuilder.makeAbstractCast(parameter.getType(), parameter, false)
            : parameter;
      }

      @Override
      public RexNode visitCall(RexCall call) {
        boolean typed =
            call.getKind() == SqlKind.CAST
                && call.getOperands().get(0) instanceof org.apache.calcite.rex.RexDynamicParam
                && SqlTypeUtil.isDecimal(call.getType());
        return typed ? call : super.visitCall(call);
      }
    }

    /**
     * {@code CASE WHEN a IS NOT NULL THEN a ELSE b END} written as {@code COALESCE(a, b)} (F364).
     *
     * <p>Calcite writes every {@code COALESCE} as the {@code CASE} it stands for when it converts the
     * statement, and a database matches an index expression by its form: PostgreSQL passed over its
     * index on {@code (COALESCE(discount, 0), id)} for the {@code CASE} and read the whole table,
     * 12,576 buffers against 24 (measured 2026-12-18). SQL defines {@code COALESCE} as that {@code
     * CASE}, and every SQL database has it. {@code COALESCE(a, b, c)} is a {@code CASE} with a branch
     * for each value but the last, and is written back whole. A branch whose value is cast only to say
     * it is not NULL there is written without the cast, which a database's {@code COALESCE} knows
     * itself; a cast to another type is kept, as {@code COALESCE(CAST(a AS t), b)}, which is NULL
     * exactly where {@code a} is.
     */
    private static final class Coalesced extends RexShuttle {
      private final RexBuilder rexBuilder;

      Coalesced(RexBuilder rexBuilder) {
        this.rexBuilder = rexBuilder;
      }

      @Override
      public RexNode visitCall(RexCall call) {
        RexNode visited = super.visitCall(call);
        if (!(visited instanceof RexCall branches) || branches.getKind() != SqlKind.CASE) {
          return visited;
        }
        List<RexNode> operands = branches.getOperands();
        if (operands.size() < 3 || operands.size() % 2 == 0) {
          return visited;
        }
        List<RexNode> values = new ArrayList<>(operands.size() / 2 + 1);
        for (int i = 0; i + 1 < operands.size(); i += 2) {
          RexNode value = valueTested(operands.get(i), operands.get(i + 1));
          if (value == null) {
            return visited;
          }
          values.add(value);
        }
        values.add(operands.get(operands.size() - 1));
        return rexBuilder.makeCall(branches.getType(), SqlStdOperatorTable.COALESCE, values);
      }

      /**
       * The value a branch {@code WHEN a IS NOT NULL THEN a} gives, or null where the branch is any
       * other.
       */
      private @Nullable RexNode valueTested(
          RexNode when, RexNode then) {
        if (when.getKind() != SqlKind.IS_NOT_NULL) {
          return null;
        }
        RexNode tested = ((RexCall) when).getOperands().get(0);
        if (then.equals(tested)) {
          return tested;
        }
        if (then.getKind() == SqlKind.CAST
            && ((RexCall) then).getOperator() == SqlStdOperatorTable.CAST
            && ((RexCall) then).getOperands().get(0).equals(tested)) {
          return org.apache.calcite.rex.RexUtil.isNullabilityCast(rexBuilder.getTypeFactory(), then)
              ? tested
              : then;
        }
        return null;
      }
    }

    /** {@code $chalk$guarded(condition)} written as the condition. */
    private static final class Unguarded extends RexShuttle {
      @Override
      public RexNode visitCall(RexCall call) {
        RexNode visited = super.visitCall(call);
        return visited instanceof RexCall guarded
                && guarded.getOperator() == chalk.planner.plan.ChalkOperatorTable.GUARDED
            ? guarded.getOperands().get(0)
            : visited;
      }
    }

    /**
     * The subtree with {@code shuttle} applied to every rel's expressions, bottom up. Calcite has
     * no "apply a {@code RexShuttle} to a whole tree" helper: {@code RelNode.accept(RexShuttle)}
     * rewrites one node's own expressions and leaves its inputs alone.
     */
    /** The top-level conjuncts of a filter's or a join's condition, by identity; empty for any other node. */
    private static Set<RexNode> topLevel(RelNode rel) {
      RexNode condition =
          rel instanceof org.apache.calcite.rel.core.Filter filter
              ? filter.getCondition()
              : rel instanceof Join join ? join.getCondition() : null;
      Set<RexNode> conjuncts = java.util.Collections.newSetFromMap(new java.util.IdentityHashMap<>());
      if (condition != null) {
        conjuncts.addAll(org.apache.calcite.plan.RelOptUtil.conjunctions(condition));
      }
      return conjuncts;
    }

    /**
     * The conditions a filter's or a join's condition is made of through {@code AND} and {@code OR}, by
     * identity; empty for any other node. A row is dropped alike where one is false and where it is
     * unknown, since neither {@code AND} nor {@code OR} turns either into true.
     */
    private static Set<RexNode> keeping(RelNode rel) {
      Set<RexNode> conditions = java.util.Collections.newSetFromMap(new java.util.IdentityHashMap<>());
      java.util.ArrayDeque<RexNode> next = new java.util.ArrayDeque<>(topLevel(rel));
      while (!next.isEmpty()) {
        RexNode condition = next.pop();
        conditions.add(condition);
        if (condition.getKind() == SqlKind.AND || condition.getKind() == SqlKind.OR) {
          next.addAll(((RexCall) condition).getOperands());
        }
      }
      return conditions;
    }

    private static RelNode substitute(
        RelNode rel, java.util.function.Function<RelNode, RexShuttle> shuttle) {
      RelNode rewritten = rel;
      List<RelNode> inputs = rel.getInputs();
      if (!inputs.isEmpty()) {
        List<RelNode> substituted = new ArrayList<>(inputs.size());
        boolean changed = false;
        for (RelNode input : inputs) {
          RelNode next = substitute(input, shuttle);
          changed |= next != input;
          substituted.add(next);
        }
        if (changed) {
          rewritten = rel.copy(rel.getTraitSet(), substituted);
        }
      }

      return rewritten.accept(shuttle.apply(rel));
    }

    /**
     * Rewrites {@code a / b} into the dialect's integer-division operator wherever the call's
     * result type is an integer kind.
     *
     * <p>The new call carries the <em>same</em> type rather than inferring one, so nothing above it
     * — a cast, a comparison, the row type the client was promised — can move underneath the
     * substitution. Only {@link SqlStdOperatorTable#DIVIDE} is matched: {@code DIVIDE_INTEGER} is
     * Calcite's internal interval operator and shares the kind.
     */
    private static final class IntegerDivision extends RexShuttle {
      private final SqlOperator operator;
      private final RexBuilder rexBuilder;

      IntegerDivision(SqlOperator operator, RexBuilder rexBuilder) {
        this.operator = operator;
        this.rexBuilder = rexBuilder;
      }

      @Override
      public RexNode visitCall(RexCall call) {
        RexNode visited = super.visitCall(call);
        if (!(visited instanceof RexCall divide)
            || divide.getOperator() != SqlStdOperatorTable.DIVIDE
            || divide.getOperands().size() != 2
            || !SqlTypeUtil.isIntType(divide.getType())) {
          return visited;
        }

        return rexBuilder.makeCall(divide.getType(), operator, divide.getOperands());
      }
    }

    /**
     * A semi-join or an anti-join, which the converter writes as a correlated {@code EXISTS} over
     * the right side — Calcite's own rendering, with one repair: the reference back to the outer
     * row keeps a qualifier that names it (F72, F83; ADR 0059).
     *
     * <p>Calcite builds the join condition against the left side's qualified context, which spells
     * the outer row's columns {@code "t"."id"}, and then — because {@code "t"} is the alias of the
     * left <em>result</em> rather than of anything bound at that moment — replaces each such
     * reference with the left select list's own expression for that field. That expression is
     * written in the left select's scope, so its column references are <b>bare</b>:
     * {@code "t"."id"} becomes {@code "id"}, and {@code "t"."first_name"} becomes
     * {@code CAST("first_name" AS VARCHAR)}. A bare name inside the generated {@code EXISTS} is
     * resolved by the sub-query's own {@code FROM} first, so a right side that happens to expose a
     * column of the same name <b>captures</b> it: the membership test silently becomes a test the
     * outer row is not in, and the semi-join stops filtering. That is a wrong answer in the wide
     * direction, and the two findings this repairs are exactly it — an {@code IN (SELECT …)} over a
     * second occurrence of the entitled table whose row predicate folded to TRUE, and the
     * {@code IN}/{@code = ANY} spellings of a semi-join over a table that carries an {@code id}.
     *
     * <p>The repair is to keep the qualifier wherever one is bound. Three shapes, and the
     * difference between them is only whether the left's {@code FROM} already names itself:
     *
     * <ul>
     *   <li>The condition's qualifier is <b>already bound</b> by the left's {@code FROM} — a bare
     *       scan, whose reference reads {@code "members"."id"} — so nothing is substituted, which
     *       is what Calcite does too.
     *   <li>The left's {@code FROM} is a <b>single item</b>. The qualifier is bound onto it at the
     *       end of this method ({@code FROM "members" AS "t"}), so the substituted expression's
     *       bare column references are qualified with it and the sub-query can no longer capture
     *       them. An item that already has an alias ({@code (SELECT …) AS "t"}) keeps it, and the
     *       expressions are qualified with that one instead: a second alias, {@code AS "t" AS
     *       "t1"}, is SQL no database parses (F317).
     *   <li>The left's {@code FROM} is a <b>join</b>. No qualifier is bound — Calcite does not
     *       alias a join — but a join's select list is written against its inputs' own aliases and
     *       is therefore already qualified, so the substitution alone is sound. A join whose
     *       select list is still a star has it spelled out, each column qualified by its side,
     *       because a {@code Project} above the semi-join would otherwise write the join's field
     *       names bare, {@code "CustomerID0"} among them, which the database cannot resolve
     *       (F318).
     * </ul>
     *
     * <p>Everything else is Calcite's method as it stands, reproduced rather than delegated to
     * because the substitution it performs is not reachable from a subclass.
     */
    @Override
    protected SqlImplementor.Result visitAntiOrSemiJoin(Join join) {
      SqlImplementor.Result left = visitInput(join, 0).resetAlias();
      SqlImplementor.Result right = visitInput(join, 1).resetAlias();
      SqlSelect select = left.asSelect();
      SqlNode condition =
          convertConditionToSqlNode(
              join.getCondition(), left.qualifiedContext(), right.qualifiedContext());
      // F321: a select that limits, groups or windows its rows is read as a sub-query, under the
      // name the condition already reads it by. A WHERE added to it would run before the limit or
      // the grouping, which asks another question.
      String leftName = qualifierOf(left);
      if (shapesItsRows(select) && leftName != null) {
        select = wrap(select, leftName);
      }

      SqlNode from = select.getFrom();
      String outer = outerQualifier(left, from);
      String named = aliasOf(from);
      if (outer != null) {
        boolean binds = from != null && from.getKind() != SqlKind.JOIN;
        condition =
            condition.accept(
                new OuterRow(
                    outer,
                    join.getLeft().getRowType(),
                    select.getSelectList(),
                    binds ? (named != null ? named : outer) : null));
      }
      if (from != null && from.getKind() == SqlKind.JOIN && isStar(select.getSelectList())) {
        select.setSelectList(columnsOfJoin(left, join.getLeft().getRowType()));
      }

      SqlNode rightFrom = right.asFrom();
      String rightName = qualifierOf(right);
      if (rightFrom instanceof SqlSelect inner && shapesItsRows(inner) && rightName != null) {
        rightFrom = as(inner, rightName); // F321, the inner side's
      }
      SqlSelect exists;
      if (rightFrom.getKind() == SqlKind.SELECT) {
        exists = (SqlSelect) rightFrom;
        exists.setSelectList(new SqlNodeList(ImmutableList.of(one()), POS));
        if (exists.getWhere() != null) {
          condition = SqlStdOperatorTable.AND.createCall(POS, exists.getWhere(), condition);
        }
        exists.setWhere(condition);
      } else {
        exists =
            new SqlSelect(
                POS,
                null,
                new SqlNodeList(ImmutableList.of(one()), POS),
                rightFrom,
                condition,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null);
      }

      SqlNode test = SqlStdOperatorTable.EXISTS.createCall(POS, exists);
      if (join.getJoinType() == JoinRelType.ANTI) {
        test = SqlStdOperatorTable.NOT.createCall(POS, test);
      }
      if (select.getWhere() != null) {
        test = SqlStdOperatorTable.AND.createCall(POS, select.getWhere(), test);
      }
      select.setWhere(test);
      if (outer != null && named == null && from != null && from.getKind() != SqlKind.JOIN) {
        select.setFrom(as(from, outer));
        if (from instanceof SqlIdentifier table) {
          // F322: what this select already says of the table by its own name, from a semi-join
          // under this one, it now says by the alias, or the name no longer binds.
          Requalify renamed = new Requalify(table.names.get(table.names.size() - 1), outer);
          select.setWhere(select.getWhere().accept(renamed));
          select.setSelectList((SqlNodeList) select.getSelectList().accept(renamed));
        }
      }
      return result(select, ImmutableList.of(SqlImplementor.Clause.FROM), join, null);
    }

    /**
     * Whether a select decides which rows it keeps after its {@code WHERE} does: a limit, an offset,
     * a grouping, a {@code HAVING}, a {@code DISTINCT} or a window function (F321). A condition added
     * to such a select's {@code WHERE} would run first.
     */
    private static boolean shapesItsRows(SqlSelect select) {
      return select.getFetch() != null
          || select.getOffset() != null
          || (select.getGroup() != null && !select.getGroup().isEmpty())
          || select.getHaving() != null
          || select.isDistinct()
          || select.getQualify() != null
          || (select.getSelectList() != null && windowed(select.getSelectList()));
    }

    /** Whether an expression holds a window function outside any nested select. */
    private static boolean windowed(SqlNode node) {
      if (node instanceof SqlCall call) {
        if (call.getKind() == SqlKind.OVER) {
          return true;
        }
        if (call.getKind() == SqlKind.SELECT) {
          return false;
        }
        for (SqlNode operand : call.getOperandList()) {
          if (operand != null && windowed(operand)) {
            return true;
          }
        }
      }
      if (node instanceof SqlNodeList list) {
        for (SqlNode item : list) {
          if (item != null && windowed(item)) {
            return true;
          }
        }
      }
      return false;
    }

    /** {@code SELECT * FROM (select) AS name}: the select's rows, read under that name. */
    private SqlSelect wrap(SqlSelect select, String name) {
      return new SqlSelect(
          POS,
          null,
          SqlNodeList.SINGLETON_STAR,
          as(select, name),
          null,
          null,
          null,
          null,
          null,
          null,
          null,
          null,
          null);
    }

    /** The name a result's columns are qualified by, or null when they are not qualified. */
    private static String qualifierOf(SqlImplementor.Result result) {
      if (result.qualifiedContext().field(0) instanceof SqlIdentifier identifier
          && identifier.names.size() == 2) {
        return identifier.names.get(0);
      }
      return null;
    }

    /**
     * Every {@code "from"."column"} as {@code "to"."column"}, in nested selects too, except where a
     * nested select binds {@code from} itself and its references mean its own.
     */
    private static final class Requalify extends SqlShuttle {
      private final String from;
      private final String to;

      Requalify(String from, String to) {
        this.from = from;
        this.to = to;
      }

      @Override
      public SqlNode visit(SqlIdentifier identifier) {
        if (identifier instanceof TableName
            || identifier.names.size() != 2
            || !from.equals(identifier.names.get(0))) {
          return identifier;
        }
        return new SqlIdentifier(
            ImmutableList.of(to, identifier.names.get(1)), identifier.getParserPosition());
      }

      @Override
      public SqlNode visit(SqlCall call) {
        if (call instanceof SqlSelect nested) {
          Set<String> bound = new HashSet<>();
          collectBound(nested.getFrom(), bound);
          if (bound.contains(from)) {
            return call;
          }
        }
        return super.visit(call);
      }
    }

    /** The alias a {@code FROM} item already carries, or null when it carries none. */
    private static String aliasOf(SqlNode from) {
      if (from != null
          && from.getKind() == SqlKind.AS
          && ((SqlCall) from).operand(1) instanceof SqlIdentifier alias) {
        return alias.getSimple();
      }
      return null;
    }

    private static boolean isStar(SqlNodeList list) {
      return list == null
          || (list.size() == 1 && list.get(0) instanceof SqlIdentifier only && only.isStar());
    }

    /**
     * A join's columns, each qualified by the side it comes from and named after the left row's
     * field: {@code "t"."CustomerID", "t0"."CustomerID" AS "CustomerID0"}. What a {@code Project}
     * above the semi-join reads its columns from (F318).
     */
    private static SqlNodeList columnsOfJoin(SqlImplementor.Result left, RelDataType row) {
      SqlImplementor.Context sides = left.qualifiedContext();
      List<SqlNode> items = new ArrayList<>(row.getFieldCount());
      for (RelDataTypeField field : row.getFieldList()) {
        SqlNode column = sides.field(field.getIndex());
        boolean named =
            column instanceof SqlIdentifier identifier
                && identifier.names.get(identifier.names.size() - 1).equals(field.getName());
        items.add(
            named
                ? column
                : SqlStdOperatorTable.AS.createCall(
                    POS, column, new SqlIdentifier(field.getName(), POS)));
      }
      return new SqlNodeList(items, POS);
    }

    /** The {@code 1} a generated {@code EXISTS} selects. */
    private static SqlNode one() {
      return SqlLiteral.createExactNumeric("1", POS);
    }

    /**
     * The qualifier the join condition uses for the outer row, when it is one the left's
     * {@code FROM} does not already bind — and null when it is, because then the condition already
     * reads the way it must and there is nothing to substitute.
     */
    private static String outerQualifier(SqlImplementor.Result left, SqlNode from) {
      SqlNode field = left.qualifiedContext().field(0);
      if (!(field instanceof SqlIdentifier identifier) || identifier.names.size() != 2) {
        return null;
      }

      String qualifier = identifier.names.get(0);
      Set<String> bound = new HashSet<>();
      collectBound(from, bound);
      return bound.contains(qualifier) ? null : qualifier;
    }

    /** The names a {@code FROM} binds: an alias, a table's own name, or both sides of a join. */
    static void collectBound(SqlNode from, Set<String> into) {
      if (from == null) {
        return;
      }
      if (from instanceof SqlJoin sqlJoin) {
        collectBound(sqlJoin.getLeft(), into);
        collectBound(sqlJoin.getRight(), into);
        return;
      }
      if (from.getKind() == SqlKind.AS) {
        SqlCall as = (SqlCall) from;
        if (as.operand(1) instanceof SqlIdentifier alias) {
          into.add(alias.getSimple());
        }
        return;
      }
      if (from instanceof SqlIdentifier identifier) {
        into.add(identifier.names.get(identifier.names.size() - 1));
      }
    }

    /**
     * The outer row's columns, substituted the way Calcite substitutes them and then qualified so
     * the generated sub-query cannot capture them.
     */
    private static final class OuterRow extends SqlShuttle {
      private final String qualifier;
      private final RelDataType leftType;
      private final SqlNodeList selectList;
      private final String binds;

      OuterRow(String qualifier, RelDataType leftType, SqlNodeList selectList, String binds) {
        this.qualifier = qualifier;
        this.leftType = leftType;
        this.selectList = selectList;
        this.binds = binds;
      }

      @Override
      public SqlNode visit(SqlIdentifier identifier) {
        if (identifier instanceof TableName
            || identifier.names.size() != 2
            || !qualifier.equals(identifier.names.get(0))) {
          return identifier;
        }
        // A star stands for the whole row and has no per-field expression to put in its place: the
        // column is the bound item's own, read under the name that binds it (F317).
        if (selectList.get(0) instanceof SqlIdentifier first && first.isStar()) {
          return binds == null
              ? identifier
              : new SqlIdentifier(
                  ImmutableList.of(binds, identifier.names.get(1)), identifier.getParserPosition());
        }

        RelDataTypeField field = leftType.getField(identifier.names.get(1), false, false);
        if (field == null || field.getIndex() >= selectList.size()) {
          return identifier;
        }

        SqlNode item = selectList.get(field.getIndex());
        if (item.getKind() == SqlKind.AS) {
          item = ((SqlCall) item).operand(0);
        }

        SqlNode substituted = item.clone(identifier.getParserPosition());
        return binds == null ? substituted : substituted.accept(new Qualify(binds));
      }
    }

    /**
     * Every bare column reference in one expression, qualified with the alias the expression's own
     * relation is bound by. A nested query is left alone: its names are resolved in its own scope.
     */
    private static final class Qualify extends SqlShuttle {
      private final String alias;

      Qualify(String alias) {
        this.alias = alias;
      }

      @Override
      public SqlNode visit(SqlIdentifier identifier) {
        if (identifier.names.size() != 1 || identifier.isStar()) {
          return identifier;
        }
        return new SqlIdentifier(
            ImmutableList.of(alias, identifier.names.get(0)), identifier.getParserPosition());
      }

      @Override
      public SqlNode visit(SqlCall call) {
        return call.getKind() == SqlKind.SELECT ? call : super.visit(call);
      }
    }

  }

  /**
   * The name the source knows this table by. Chalk's schema is a federation-level name (A4) and is
   * never written. The source's own schema is written where the catalog says it, as the scan writes
   * it (F273): without it, a table of the same name in the connection's default schema answered.
   */
  static List<String> remoteName(RelOptTable table) {
    ChalkTable known = table.unwrap(ChalkTable.class);
    if (known != null) {
      return known.remoteName();
    }
    List<String> qualified = table.getQualifiedName();
    return List.of(qualified.get(qualified.size() - 1));
  }

  /** Whether this subtree reads only one table — the shape the corpus's simplest goldens have. */
  public static boolean isSingleTable(RelNode rel) {
    if (rel instanceof SourceScan) {
      return true;
    }
    if (rel.getInputs().size() != 1) {
      return false;
    }
    return isSingleTable(rel.getInput(0));
  }

  /** The pruned projection of the scan at the bottom, or null when there is more than one. */
  public static ProjectedRelOptTable projectionOf(RelNode rel) {
    if (rel instanceof SourceScan scan) {
      return scan.getTable().unwrap(ProjectedRelOptTable.class);
    }
    for (RelNode input : rel.getInputs()) {
      ProjectedRelOptTable found = projectionOf(input);
      if (found != null) {
        return found;
      }
    }
    return null;
  }
}
