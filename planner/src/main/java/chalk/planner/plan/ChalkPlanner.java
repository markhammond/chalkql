// Derived from Apache Calcite's org.apache.calcite.prepare.PlannerImpl (Apache License 2.0,
// Copyright 2012-2026 The Apache Software Foundation), and identical to it but for the one step it
// omits: the structured-type flattener. See NOTICE.
package chalk.planner.plan;

import static java.util.Objects.requireNonNull;

import chalk.planner.types.ChalkTypeFactory;
import com.google.common.collect.ImmutableList;
import java.io.Reader;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.adapter.java.JavaTypeFactory;
import org.apache.calcite.avatica.util.Quoting;
import org.apache.calcite.config.CalciteConnectionConfig;
import org.apache.calcite.config.CalciteConnectionConfigImpl;
import org.apache.calcite.config.CalciteConnectionProperty;
import org.apache.calcite.config.CalciteSystemProperty;
import org.apache.calcite.jdbc.CalciteSchema;
import org.apache.calcite.plan.Context;
import org.apache.calcite.plan.ConventionTraitDef;
import org.apache.calcite.plan.RelOptCluster;
import org.apache.calcite.plan.RelOptCostFactory;
import org.apache.calcite.plan.RelOptPlanner;
import org.apache.calcite.plan.RelOptTable;
import org.apache.calcite.plan.RelOptUtil;
import org.apache.calcite.plan.RelTraitDef;
import org.apache.calcite.plan.RelTraitSet;
import org.apache.calcite.plan.volcano.VolcanoPlanner;
import org.apache.calcite.prepare.CalciteCatalogReader;
import org.apache.calcite.prepare.CalciteSqlValidator;
import org.apache.calcite.rel.RelCollationTraitDef;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.RelRoot;
import org.apache.calcite.rel.metadata.CachingRelMetadataProvider;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeSystem;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexExecutor;
import org.apache.calcite.runtime.CalciteContextException;
import org.apache.calcite.runtime.Hook;
import org.apache.calcite.schema.SchemaPlus;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlOperatorTable;
import org.apache.calcite.sql.parser.SqlParseException;
import org.apache.calcite.sql.parser.SqlParser;
import org.apache.calcite.sql.util.SqlOperatorTables;
import org.apache.calcite.sql.validate.SqlConformance;
import org.apache.calcite.sql.validate.SqlDelegatingConformance;
import org.apache.calcite.sql.validate.SqlValidator;
import org.apache.calcite.sql2rel.RelDecorrelator;
import org.apache.calcite.sql2rel.SqlRexConvertletTable;
import org.apache.calcite.sql2rel.SqlToRelConverter;
import org.apache.calcite.sql2rel.TopDownGeneralDecorrelator;
import org.apache.calcite.tools.FrameworkConfig;
import org.apache.calcite.tools.Planner;
import org.apache.calcite.tools.Program;
import org.apache.calcite.tools.RelBuilder;
import org.apache.calcite.tools.ValidationException;
import org.apache.calcite.util.Pair;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * Chalk's planner driver (D292, ADR 0077): parse, validate and convert exactly as Calcite's own
 * {@code PlannerImpl} does, and never run the structured-type flattener.
 *
 * <p>{@code PlannerImpl} converts with {@code convertQuery}, then calls {@code flattenTypes} on the
 * result, then decorrelates. Flattened, a composite-valued call is split into one call per field —
 * {@code ROW(f(x).category, f(x).confidence)} — and a composite-valued aggregate into a two-column
 * {@code Aggregate} whose references are then out of range. Unflattened, every tree is what the IR
 * wants: one call, one composite column, field accesses over it (design 51 §0). The flattener did
 * nothing for Chalk before composite values existed, so nothing is lost by not running it.
 *
 * <p>Why a class and not a line: every member the flattening step touches is private to {@code
 * PlannerImpl} — its validator, catalog reader, cluster planner and state — and {@code transform}
 * refuses to run until {@code rel()} has moved the state on, so neither a subclass nor a converter of
 * Chalk's own beside it can skip the step. So this is {@code PlannerImpl}, member for member: the same
 * state machine, the same type factory and Volcano planner with Calcite's default rules registered,
 * the same catalog reader and validator, the same choice of decorrelator from the connection config,
 * the same {@code transform}. What differs is that {@link #rel} and {@link #expandView} — the two
 * places {@code PlannerImpl} flattens — do not.
 *
 * <p>{@link #expandView} is where a SQL-bodied table function's expansion is converted, from inside
 * the statement's own conversion. Flattening that subtree and not the tree it is spliced into would
 * leave the driver half-flattened, and would keep alive the one reason {@code ChalkPartitionedScan}
 * implemented Calcite's self-flattening interface: an expansion that reads a partitioned table.
 *
 * <p>One member is Chalk's own and adds nothing to the conversion: {@link #validator()}, which hands
 * the pipeline the validator of the statement just validated, so that a check which needs an
 * expression's validated type ({@code CompositeSupport}) can ask before anything is converted or folded.
 */
public final class ChalkPlanner implements Planner, RelOptTable.ViewExpander {
  private final SqlOperatorTable operatorTable;
  private final ImmutableList<Program> programs;
  private final @Nullable RelOptCostFactory costFactory;
  private final Context context;
  private final CalciteConnectionConfig connectionConfig;
  private final RelDataTypeSystem typeSystem;

  /** Null means "use the default trait definitions". Raw, as {@code FrameworkConfig} hands it over. */
  @SuppressWarnings("rawtypes")
  private final @Nullable ImmutableList<RelTraitDef> traitDefs;

  private final SqlParser.Config parserConfig;

  /** What {@link #expandView} reads a function's SQL body with. */
  private final SqlParser.Config bodyParserConfig;

  private final SqlValidator.Config sqlValidatorConfig;
  private final SqlToRelConverter.Config sqlToRelConverterConfig;
  private final SqlRexConvertletTable convertletTable;

  private State state;

  // set in STATE_1_RESET
  @SuppressWarnings("unused")
  private boolean open;

  // set in STATE_2_READY
  private final @Nullable SchemaPlus defaultSchema;
  private @Nullable JavaTypeFactory typeFactory;
  private @Nullable RelOptPlanner planner;
  private final @Nullable RexExecutor executor;

  // set in STATE_3_PARSED
  private QuotedNames quotedNames = QuotedNames.NONE;

  // set in STATE_4_VALIDATE
  private @Nullable SqlValidator validator;

  /**
   * The type each parameter was declared, by ordinal, null where the validator infers it (D337).
   * Set for each statement before it is validated.
   */
  private List<@Nullable RelDataType> declaredParameterTypes = List.of();
  private List<Integer> parameterSameAs = List.of();
  private ParameterUses parameterUses = new ParameterUses(List.of());
  private @Nullable SqlNode validatedSqlNode;

  /**
   * Creates a driver over a framework config, as {@code Frameworks.getPlanner} creates Calcite's.
   *
   * @param bodyParserConfig what a function's SQL body is read with. A body is the host's own text, in
   *     ChalkQL's SQL, whatever the statement that calls it is written in.
   */
  public ChalkPlanner(FrameworkConfig config, SqlParser.Config bodyParserConfig) {
    this.bodyParserConfig = bodyParserConfig;
    this.costFactory = config.getCostFactory();
    this.defaultSchema = config.getDefaultSchema();
    this.operatorTable = config.getOperatorTable();
    this.programs = config.getPrograms();
    this.parserConfig = config.getParserConfig();
    this.sqlValidatorConfig = config.getSqlValidatorConfig();
    this.sqlToRelConverterConfig = config.getSqlToRelConverterConfig();
    this.state = State.STATE_0_CLOSED;
    this.traitDefs = config.getTraitDefs();
    this.convertletTable = config.getConvertletTable();
    this.executor = config.getExecutor();
    this.context = config.getContext();
    this.connectionConfig = connConfig(context, parserConfig);
    this.typeSystem = config.getTypeSystem();
    reset();
  }

  /**
   * Gets a user-defined config and appends default connection values, exactly as {@code
   * PlannerImpl} does.
   */
  private static CalciteConnectionConfig connConfig(
      Context context, SqlParser.Config parserConfig) {
    CalciteConnectionConfigImpl config =
        context
            .maybeUnwrap(CalciteConnectionConfigImpl.class)
            .orElse(CalciteConnectionConfig.DEFAULT);
    if (!config.isSet(CalciteConnectionProperty.CASE_SENSITIVE)) {
      config =
          config.set(
              CalciteConnectionProperty.CASE_SENSITIVE,
              String.valueOf(parserConfig.caseSensitive()));
    }
    if (!config.isSet(CalciteConnectionProperty.CONFORMANCE)) {
      config =
          config.set(
              CalciteConnectionProperty.CONFORMANCE, String.valueOf(parserConfig.conformance()));
    }
    return config;
  }

  /** Makes sure that the state is at least the given state. */
  private void ensure(State state) {
    if (state == this.state) {
      return;
    }
    if (state.ordinal() < this.state.ordinal()) {
      throw new IllegalArgumentException("cannot move to " + state + " from " + this.state);
    }
    state.from(this);
  }

  @Override
  public RelTraitSet getEmptyTraitSet() {
    return requireNonNull(planner, "planner").emptyTraitSet();
  }

  @Override
  public void close() {
    open = false;
    typeFactory = null;
    state = State.STATE_0_CLOSED;
  }

  @Override
  public void reset() {
    ensure(State.STATE_0_CLOSED);
    open = true;
    state = State.STATE_1_RESET;
  }

  @SuppressWarnings("rawtypes")
  private void ready() {
    switch (state) {
      case STATE_0_CLOSED:
        reset();
        break;
      default:
        break;
    }
    ensure(State.STATE_1_RESET);

    typeFactory = new ChalkTypeFactory(typeSystem);
    RelOptPlanner planner = this.planner = new VolcanoPlanner(costFactory, context);
    RelOptUtil.registerDefaultRules(
        planner, connectionConfig.materializationsEnabled(), Hook.ENABLE_BINDABLE.get(false));
    planner.setExecutor(executor);

    state = State.STATE_2_READY;

    // If the caller specified its own trait definitions, register those instead of the defaults.
    if (this.traitDefs == null) {
      planner.addRelTraitDef(ConventionTraitDef.INSTANCE);
      if (CalciteSystemProperty.ENABLE_COLLATION_TRAIT.value()) {
        planner.addRelTraitDef(RelCollationTraitDef.INSTANCE);
      }
    } else {
      for (RelTraitDef def : this.traitDefs) {
        planner.addRelTraitDef(def);
      }
    }
  }

  @Override
  public SqlNode parse(final Reader reader) throws SqlParseException {
    switch (state) {
      case STATE_0_CLOSED:
      case STATE_1_RESET:
        ready();
        break;
      default:
        break;
    }
    ensure(State.STATE_2_READY);
    String sql = read(reader);
    ReservedWords.Parsed<SqlNode> parsed =
        ReservedWords.parse(
            sql,
            parserConfig,
            this::catalogName,
            text -> SqlParser.create(text, parserConfig).parseStmt());
    SqlNode sqlNode = parsed.node();
    String ambiguous =
        ReservedWords.ambiguity(
            sqlNode, word -> columnOfNamedTable(sqlNode, word), parserConfig.quoting());
    if (ambiguous == null) {
      ambiguous = ReservedWords.ambiguousLabel(sqlNode, parsed.labels(), parserConfig.quoting());
    }
    if (ambiguous != null) {
      throw new SqlParseException(ambiguous + ".", sqlNode.getParserPosition(), null, null, null);
    }
    // SQL Server ignores the case of a name in brackets, and its clients count on that.
    quotedNames = parserConfig.quoting() == Quoting.BRACKET ? QuotedNames.NONE : QuotedNames.of(sqlNode);
    state = State.STATE_3_PARSED;
    return sqlNode;
  }

  private static String read(Reader reader) throws SqlParseException {
    try {
      StringBuilder text = new StringBuilder();
      char[] buffer = new char[4096];
      for (int n; (n = reader.read(buffer)) >= 0; ) {
        text.append(buffer, 0, n);
      }
      return text.toString();
    } catch (java.io.IOException e) {
      throw new SqlParseException(
          "the statement could not be read: " + e.getMessage(), null, null, null, e);
    }
  }

  /**
   * A schema's, table's or column's name anywhere in the catalog, in the catalog's spelling, matched
   * without regard to case; or null where it names none. What a reserved word is quoted as.
   */
  private @Nullable String catalogName(String word) {
    return catalogName(CalciteSchema.from(rootSchema(requireNonNull(defaultSchema, "defaultSchema"))), word);
  }

  private @Nullable String catalogName(CalciteSchema schema, String word) {
    for (var sub : schema.getSubSchemaMap().entrySet()) {
      if (sub.getKey().equalsIgnoreCase(word)) {
        return sub.getKey();
      }
      String found = catalogName(sub.getValue(), word);
      if (found != null) {
        return found;
      }
    }
    for (String table : schema.getTableNames()) {
      if (table.equalsIgnoreCase(word)) {
        return table;
      }
      String column = column(schema, table, word);
      if (column != null) {
        return column;
      }
    }
    return null;
  }

  /**
   * A column, matched without regard to case, of a catalog table this statement names; or null.
   * A table is taken as named where an identifier ends in its name, or in its schema's and its own.
   */
  private @Nullable String columnOfNamedTable(SqlNode statement, String word) {
    List<List<String>> identifiers = new ArrayList<>();
    statement.accept(
        new org.apache.calcite.sql.util.SqlBasicVisitor<Void>() {
          @Override
          public Void visit(org.apache.calcite.sql.SqlIdentifier id) {
            identifiers.add(id.names);
            return null;
          }
        });
    return columnOfNamedTable(
        CalciteSchema.from(rootSchema(requireNonNull(defaultSchema, "defaultSchema"))), identifiers, word);
  }

  private @Nullable String columnOfNamedTable(
      CalciteSchema schema, List<List<String>> identifiers, String word) {
    for (var sub : schema.getSubSchemaMap().values()) {
      String found = columnOfNamedTable(sub, identifiers, word);
      if (found != null) {
        return found;
      }
    }
    for (String table : schema.getTableNames()) {
      for (List<String> names : identifiers) {
        int n = names.size();
        boolean named =
            n > 0
                && names.get(n - 1).equalsIgnoreCase(table)
                && (n == 1 || names.get(n - 2).equalsIgnoreCase(schema.getName()));
        if (named) {
          String column = column(schema, table, word);
          if (column != null) {
            return column;
          }
        }
      }
    }
    return null;
  }

  private @Nullable String column(CalciteSchema schema, String table, String word) {
    CalciteSchema.TableEntry entry = schema.getTable(table, true);
    if (entry == null) {
      return null;
    }
    for (String column : entry.getTable().getRowType(requireNonNull(typeFactory, "typeFactory")).getFieldNames()) {
      if (column.equalsIgnoreCase(word)) {
        return column;
      }
    }
    return null;
  }

  @Override
  public SqlNode validate(SqlNode sqlNode) throws ValidationException {
    ensure(State.STATE_3_PARSED);
    this.parameterUses = new ParameterUses(parameterSameAs);
    this.validator = createSqlValidator(createCatalogReader(), quotedNames);
    try {
      validatedSqlNode = validator.validate(parameterUses.matchable(sqlNode));
      parameterUses.settle(validatedSqlNode, validator);
      ParameterUses.check(validatedSqlNode, validator);
    } catch (RuntimeException e) {
      throw new ValidationException(e);
    }
    state = State.STATE_4_VALIDATED;
    return validatedSqlNode;
  }

  /**
   * The validator the last {@link #validate} used, and with it the type of every node it reached: the
   * whole statement's when validation succeeded, what it had derived before it stopped when it did
   * not. Null before the first call. Not a {@code PlannerImpl} member: the pipeline reads it between
   * validation and conversion.
   */
  /**
   * Holds the next statement's parameters to these types when it is validated, by ordinal; a null
   * leaves that parameter's type to be inferred, as an empty list leaves all of them (D337).
   */
  public void declareParameterTypes(List<@Nullable RelDataType> types) {
    this.declaredParameterTypes = java.util.Collections.unmodifiableList(new java.util.ArrayList<>(types));
  }

  /**
   * Says which parameters of the next statement are one parameter the statement wrote more than once,
   * for a use that gives its parameter no type to take another's (F447).
   *
   * @param sameAs for each {@code ?}, the index of the first {@code ?} bound to the same value; empty
   *     where nothing repeats
   */
  public void repeatParameters(List<Integer> sameAs) {
    this.parameterSameAs = List.copyOf(sameAs);
  }

  public @Nullable SqlValidator validator() {
    return validator;
  }

  @Override
  public Pair<SqlNode, RelDataType> validateAndGetType(SqlNode sqlNode)
      throws ValidationException {
    final SqlNode validatedNode = this.validate(sqlNode);
    final RelDataType type =
        requireNonNull(this.validator, "validator").getValidatedNodeType(validatedNode);
    return Pair.of(validatedNode, type);
  }

  @Override
  public RelDataType getParameterRowType() {
    if (state.ordinal() < State.STATE_4_VALIDATED.ordinal()) {
      throw new RuntimeException("Need to call #validate() first");
    }

    return ParameterUses.rowType(
        requireNonNull(validatedSqlNode, "validatedSqlNode"),
        requireNonNull(validator, "validator"),
        getTypeFactory());
  }

  @SuppressWarnings("deprecation")
  @Override
  public final RelNode convert(SqlNode sql) {
    return rel(sql).rel;
  }

  /**
   * {@code PlannerImpl.rel} without {@code flattenTypes}: convert, then decorrelate with the
   * decorrelator the connection config names — Chalk turns on the general one (V26).
   */
  @Override
  public RelRoot rel(SqlNode sql) {
    ensure(State.STATE_4_VALIDATED);
    SqlNode validatedSqlNode =
        requireNonNull(
            this.validatedSqlNode, "validatedSqlNode is null. Need to call #validate() first");
    final RexBuilder rexBuilder = createRexBuilder();
    final RelOptCluster cluster =
        RelOptCluster.create(requireNonNull(planner, "planner"), rexBuilder);
    final SqlToRelConverter.Config config =
        sqlToRelConverterConfig
            .withTrimUnusedFields(false)
            .withTopDownGeneralDecorrelationEnabled(
                connectionConfig.topDownGeneralDecorrelationEnabled());
    final SqlToRelConverter sqlToRelConverter =
        new SqlToRelConverter(
            this, validator, createCatalogReader(), cluster, convertletTable, config);
    RelRoot root = sqlToRelConverter.convertQuery(validatedSqlNode, false, true);
    // PlannerImpl flattens here. Chalk does not: a composite value stays one value (D292).
    final RelBuilder relBuilder = config.getRelBuilderFactory().create(cluster, null);
    if (config.isTopDownGeneralDecorrelationEnabled()) {
      root = root.withRel(TopDownGeneralDecorrelator.decorrelateQuery(root.rel, relBuilder));
    } else {
      root = root.withRel(RelDecorrelator.decorrelateQuery(root.rel, relBuilder));
    }
    state = State.STATE_5_CONVERTED;
    return root;
  }

  /**
   * {@code PlannerImpl.expandView} without {@code flattenTypes}: a SQL-bodied table function's
   * expansion, converted as the statement around it is (D292).
   */
  @Override
  public RelRoot expandView(
      RelDataType rowType,
      String queryString,
      List<String> schemaPath,
      @Nullable List<String> viewPath) {
    RelOptPlanner planner = this.planner;
    if (planner == null) {
      ready();
      planner = requireNonNull(this.planner, "planner");
    }
    SqlNode sqlNode;
    try {
      // As the body's own text was read, whose unquoted names this one leaves unquoted.
      sqlNode =
          ReservedWords.parse(
                  queryString,
                  bodyParserConfig,
                  word -> null,
                  text -> SqlParser.create(text, bodyParserConfig).parseQuery())
              .node();
    } catch (SqlParseException e) {
      throw new RuntimeException("parse failed", e);
    }

    final CalciteCatalogReader catalogReader =
        createCatalogReader().withSchemaPath(schemaPath);
    final SqlValidator validator = createSqlValidator(catalogReader, QuotedNames.of(sqlNode));

    final RexBuilder rexBuilder = createRexBuilder();
    final RelOptCluster cluster = RelOptCluster.create(planner, rexBuilder);
    final SqlToRelConverter.Config config =
        sqlToRelConverterConfig
            .withTrimUnusedFields(false)
            .withTopDownGeneralDecorrelationEnabled(
                connectionConfig.topDownGeneralDecorrelationEnabled());
    final SqlToRelConverter sqlToRelConverter =
        new SqlToRelConverter(this, validator, catalogReader, cluster, convertletTable, config);

    RelRoot root = sqlToRelConverter.convertQuery(sqlNode, true, false);
    // PlannerImpl flattens here too; see the class comment.
    final RelBuilder relBuilder = config.getRelBuilderFactory().create(cluster, null);
    if (config.isTopDownGeneralDecorrelationEnabled()) {
      return root.withRel(TopDownGeneralDecorrelator.decorrelateQuery(root.rel, relBuilder));
    }
    return root.withRel(RelDecorrelator.decorrelateQuery(root.rel, relBuilder));
  }

  // CalciteCatalogReader is stateless; no need to store one
  private CalciteCatalogReader createCatalogReader() {
    SchemaPlus defaultSchema = requireNonNull(this.defaultSchema, "defaultSchema");
    final SchemaPlus rootSchema = rootSchema(defaultSchema);

    return new CalciteCatalogReader(
        CalciteSchema.from(rootSchema),
        CalciteSchema.from(defaultSchema).path(null),
        getTypeFactory(),
        connectionConfig);
  }

  /**
   * The conformance level without its checked arithmetic. At two levels, BigQuery's and SQL Server's,
   * Calcite writes integer arithmetic with operators of their own that raise on overflow. ChalkQL
   * raises on overflow at every level, so the ordinary operators say the same thing, and they are the
   * ones the executors, the policies and the pushdown rules know.
   */
  private static SqlConformance uncheckedArithmetic(SqlConformance level) {
    return level.checkedArithmetic()
        ? new SqlDelegatingConformance(level) {
          @Override
          public boolean checkedArithmetic() {
            return false;
          }
        }
        : level;
  }

  /**
   * @param quoted the quoted names of what it will validate, as the parser read them
   */
  private SqlValidator createSqlValidator(CalciteCatalogReader catalogReader, QuotedNames quoted) {
    final SqlOperatorTable opTab = SqlOperatorTables.chain(operatorTable, catalogReader);
    final List<@Nullable RelDataType> declared = declaredParameterTypes;
    final ParameterUses parameterUses = this.parameterUses;
    return new CalciteSqlValidator(
        opTab,
        catalogReader,
        getTypeFactory(),
        sqlValidatorConfig
            .withDefaultNullCollation(connectionConfig.defaultNullCollation())
            .withLenientOperatorLookup(connectionConfig.lenientOperatorLookup())
            .withConformance(uncheckedArithmetic(sqlValidatorConfig.conformance()))
            .withIdentifierExpansion(true)) {
      private final ParameterBesideInterval besideInterval = new ParameterBesideInterval();
      private final ParameterInText inText = new ParameterInText(getTypeFactory());

      @Override
      public SqlNode validate(SqlNode written) {
        SqlNode statement = LibraryForms.writtenOut(written);
        ListOrders.writeOut(statement);
        ChalkOperatorTable.asOwn(statement);
        inText.read(statement);
        SqlNode validated;
        try {
          validated = super.validate(statement);
        } catch (CalciteContextException e) {
          throw quoted.explained(e);
        }
        quoted.check(validated, this);
        return validated;
      }

      /**
       * Calcite lets a list of {@code DISTINCT} values be ordered by anything, and hands on a {@code
       * WITHIN DISTINCT} that nothing here follows.
       */
      @Override
      public void validateAggregateParams(
          org.apache.calcite.sql.SqlCall aggregate,
          @Nullable SqlNode filter,
          org.apache.calcite.sql.@Nullable SqlNodeList distinct,
          org.apache.calcite.sql.@Nullable SqlNodeList order,
          org.apache.calcite.sql.validate.SqlValidatorScope scope) {
        super.validateAggregateParams(aggregate, filter, distinct, order, scope);
        if (filter != null
            && aggregate.getOperator() instanceof org.apache.calcite.sql.SqlAggFunction function
            && chalk.planner.ir.FunctionMapping.windowFunction(function) != null) {
          throw new chalk.planner.UnsupportedFeatureException(
              chalk.planner.ErrorCode.UNSUPPORTED_SQL,
              "FILTER on " + function.getName(),
              "FILTER chooses the rows an aggregate, such as SUM or MAX, is over. "
                  + "Keep the rows wanted in a sub-query with WHERE, and put the window over that.");
        }
        if (distinct != null) {
          throw new chalk.planner.UnsupportedFeatureException(
              chalk.planner.ErrorCode.UNSUPPORTED_SQL,
              "WITHIN DISTINCT",
              "Every row would be counted. Keep one row for each key in a sub-query with GROUP BY, "
                  + "and aggregate that.");
        }
        ListOrders.refuseAnotherColumn(aggregate, order, node -> expand(node, scope));
      }

      /** An aggregate that says what becomes of NULL is validated without its parameters. */
      @Override
      public void validateCall(
          org.apache.calcite.sql.SqlCall call,
          org.apache.calcite.sql.validate.SqlValidatorScope scope) {
        super.validateCall(call, scope);
        if (call.getOperator() instanceof org.apache.calcite.sql.SqlNullTreatmentOperator
            && call.operand(0) instanceof org.apache.calcite.sql.SqlCall aggregate) {
          ListOrders.refuseAnotherColumn(aggregate, null, node -> expand(node, scope));
        }
      }

      private final java.util.Set<SqlNode> lookedWithin =
          java.util.Collections.newSetFromMap(new java.util.IdentityHashMap<>());

      /**
       * A parameter the host declared a type for takes that type, rather than one inferred from
       * what is around it (D337); one beside an interval takes the datetime type its arithmetic is
       * compared with (F192). Calcite's own inference stands for every other parameter.
       */
      @Override
      protected void inferUnknownTypes(
          RelDataType inferredType,
          org.apache.calcite.sql.validate.SqlValidatorScope scope,
          org.apache.calcite.sql.SqlNode node) {
        RelDataType type = typeOf(node);
        if (type == null) {
          type = parameterUses.settled(node);
        }
        if (type != null) {
          setValidatedNodeType(node, type);
          return;
        }
        if (node instanceof org.apache.calcite.sql.SqlDynamicParam
            && inferredType.equals(getUnknownType())
            && getValidatedNodeTypeIfKnown(node) != null) {
          // What stands around it says nothing, and what stands beside it already has.
          return;
        }
        if (node instanceof org.apache.calcite.sql.SqlCall call) {
          besideInterval.infer(
              call,
              inferredType,
              operand -> typeOrNull(scope, operand),
              parameter -> declaredType(parameter) != null);
        }
        if (node.getKind() == org.apache.calcite.sql.SqlKind.CAST_NOT_NULL) {
          // COALESCE(?, id) is CASE WHEN ? IS NOT NULL THEN <this>(?) ELSE id END by now. Calcite's
          // mark that a value is not NULL asks its operand for no type, and it is the branch's (F447).
          inferUnknownTypes(
              inferredType, scope, ((org.apache.calcite.sql.SqlCall) node).operand(0));
          return;
        }
        if (node instanceof org.apache.calcite.sql.fun.SqlCase branches) {
          inferConditions(scope, branches);
          inferWithinBranches(scope, branches);
        }
        if (node instanceof org.apache.calcite.sql.SqlCall comparison) {
          inferWithinOperands(scope, comparison);
          inferAcrossRows(scope, comparison);
          inferFromList(scope, comparison);
          parameterUses.tested(comparison, use -> typeOf(use) == null);
        }
        super.inferUnknownTypes(inferredType, scope, node);
        if (having != null && node == having.getHaving()) {
          having = null;
          convertAsGrouped(scope, node);
        }
      }

      /**
       * A parameter in an expression to sort by takes its type from beside it, as it does elsewhere
       * (F494). Calcite infers one only where it rewrites the expression, as it does an alias, so
       * {@code ORDER BY COALESCE(?, id)} was validated with a parameter of no type.
       */
      @Override
      protected void validateOrderList(org.apache.calcite.sql.SqlSelect select) {
        org.apache.calcite.sql.SqlNodeList order = select.getOrderList();
        if (order != null
            && (holdsParameter(order) || select.isDistinct() || select.getGroup() != null)) {
          org.apache.calcite.sql.validate.SqlValidatorScope scope = getOrderScope(select);
          List<SqlNode> items = new ArrayList<>();
          for (SqlNode item : order) {
            SqlNode expanded = expand(item, scope);
            inferUnknownTypes(getUnknownType(), scope, expanded);
            convertAsGrouped(scope, org.apache.calcite.sql.SqlUtil.stripOrderModifiers(expanded));
            items.add(expanded);
          }
          select.setOrderBy(
              new org.apache.calcite.sql.SqlNodeList(items, order.getParserPosition()));
        }
        super.validateOrderList(select);
      }

      /** The {@code HAVING} being validated, until its types are inferred. */
      private org.apache.calcite.sql.@Nullable SqlSelect having;

      @Override
      protected void validateHavingClause(org.apache.calcite.sql.SqlSelect select) {
        having = select;
        super.validateHavingClause(select);
      }

      /**
       * An expression repeated from {@code GROUP BY} or {@code SELECT DISTINCT} has its values converted
       * before it is looked for there (F497). Calcite writes the conversions a call needs into the call:
       * {@code qty IN (3, NULL)} becomes {@code qty IN (3, CAST(NULL AS INTEGER))}. It did so to the
       * grouped copy first and to this one only after comparing the two, so it refused a statement whose
       * expressions are written alike: "Expression 'qty' is not being grouped".
       */
      private void convertAsGrouped(
          org.apache.calcite.sql.validate.SqlValidatorScope scope, SqlNode repeated) {
        if (!(repeated instanceof org.apache.calcite.sql.SqlCall)) {
          return;
        }
        try {
          deriveType(scope, repeated);
        } catch (org.apache.calcite.runtime.CalciteException refusal) {
          // Calcite says what is wrong with it, once it has compared the two.
        }
      }

      /**
       * A parameter on the left of {@code IN} takes the type of what it is looked for in (F447): the
       * type a list's values share, or a query's one column. Calcite takes the first operand that has
       * a type, and asked a list for its own, which it has not. A list of parameters alone says
       * nothing, and the parameter is refused as any other without a type is.
       */
      private void inferFromList(
          org.apache.calcite.sql.validate.SqlValidatorScope scope,
          org.apache.calcite.sql.SqlCall call) {
        if ((call.getKind() != org.apache.calcite.sql.SqlKind.IN
                && call.getKind() != org.apache.calcite.sql.SqlKind.NOT_IN)
            || !(call.operand(0) instanceof org.apache.calcite.sql.SqlDynamicParam parameter)
            || typeOf(parameter) != null) {
          return;
        }

        SqlNode among = call.operand(1);
        RelDataType type;
        if (among instanceof org.apache.calcite.sql.SqlNodeList list) {
          type = sharedType(scope, list.getList());
        } else {
          type = typeOrNull(scope, among);
          if (type != null && type.isStruct()) {
            type = type.getFieldCount() == 1 ? type.getFieldList().get(0).getType() : null;
          }
        }

        if (type == null) {
          throw newValidationError(
              parameter, org.apache.calcite.util.Static.RESOURCE.dynamicParamIllegal());
        }
        inferUnknownTypes(type, scope, parameter);
      }

      /** The type these values share, the parameters among them aside; or null where they share none. */
      private @Nullable RelDataType sharedType(
          org.apache.calcite.sql.validate.SqlValidatorScope scope, List<SqlNode> values) {
        List<RelDataType> types = new ArrayList<>();
        for (SqlNode value : values) {
          if (holdsParameter(value) || org.apache.calcite.sql.SqlUtil.isNullLiteral(value, true)) {
            continue;
          }
          RelDataType type = typeOrNull(scope, value);
          if (type != null
              && type.getSqlTypeName() != org.apache.calcite.sql.type.SqlTypeName.UNKNOWN) {
            types.add(type);
          }
        }
        return types.isEmpty() ? null : getTypeFactory().leastRestrictive(types);
      }

      /**
       * A parameter in one row of a row comparison takes the type of the value it is paired with in
       * the other, as it would compared with that value alone (F363, D390): in {@code (a, ?) > (?,
       * b)} the first takes {@code b}'s type and the second {@code a}'s. Calcite infers one row's
       * parameters from the other row whole, so a parameter beside a column in the same row had no
       * type, and {@code (a, $2) > ($1, b)}, the form keyset paging takes over a mixed order, was
       * refused as an illegal use of a dynamic parameter. A pair of two parameters is left to
       * Calcite, which refuses it as before: nothing says what either is.
       */
      private void inferAcrossRows(
          org.apache.calcite.sql.validate.SqlValidatorScope scope,
          org.apache.calcite.sql.SqlCall comparison) {
        switch (comparison.getKind()) {
          case LESS_THAN, LESS_THAN_OR_EQUAL, GREATER_THAN, GREATER_THAN_OR_EQUAL, EQUALS,
              NOT_EQUALS -> {}
          default -> {
            return;
          }
        }
        if (comparison.operandCount() != 2
            || comparison.operand(0).getKind() != org.apache.calcite.sql.SqlKind.ROW
            || comparison.operand(1).getKind() != org.apache.calcite.sql.SqlKind.ROW) {
          return;
        }
        List<SqlNode> left = ((org.apache.calcite.sql.SqlCall) comparison.operand(0)).getOperandList();
        List<SqlNode> right =
            ((org.apache.calcite.sql.SqlCall) comparison.operand(1)).getOperandList();
        if (left.size() != right.size()) {
          return;
        }
        for (int i = 0; i < left.size(); i++) {
          pairedWith(scope, left.get(i), right.get(i));
          pairedWith(scope, right.get(i), left.get(i));
        }
      }

      /** The parameter takes its partner's type, where it has none and its partner has one. */
      private void pairedWith(
          org.apache.calcite.sql.validate.SqlValidatorScope scope, SqlNode parameter, SqlNode partner) {
        if (!(parameter instanceof org.apache.calcite.sql.SqlDynamicParam)
            || partner instanceof org.apache.calcite.sql.SqlDynamicParam
            || org.apache.calcite.sql.SqlUtil.isNullLiteral(partner, true)) {
          return;
        }
        RelDataType type = typeOrNull(scope, partner);
        if (type != null && type.getSqlTypeName() != org.apache.calcite.sql.type.SqlTypeName.UNKNOWN) {
          inferUnknownTypes(type, scope, parameter);
        }
      }

      /**
       * A parameter inside a call that is a {@code CASE} branch, as in {@code CASE WHEN ? < 0 THEN
       * drawdown / ? END}, takes the type its call infers for it from the operands beside it, as it
       * would outside the {@code CASE}. Calcite derives a {@code CASE}'s type from its branches before
       * it infers the parameters within them, so the division was derived with a parameter of no
       * type and refused. A branch that is a bare parameter is left to the {@code CASE}'s own
       * inference, and a branch whose call cannot type its parameters is left as it was.
       */
      private void inferWithinBranches(
          org.apache.calcite.sql.validate.SqlValidatorScope scope,
          org.apache.calcite.sql.fun.SqlCase branches) {
        List<org.apache.calcite.sql.SqlNode> results = new java.util.ArrayList<>(branches.getThenOperands().getList());
        results.add(branches.getElseOperand());
        for (org.apache.calcite.sql.SqlNode result : results) {
          if (!(result instanceof org.apache.calcite.sql.SqlCall call)
              || result instanceof org.apache.calcite.sql.fun.SqlCase
              || !holdsParameter(call)) {
            continue;
          }

          try {
            inferUnknownTypes(getUnknownType(), scope, call);
          } catch (org.apache.calcite.runtime.CalciteException untyped) {
            // The CASE's own inference has its say, as before.
          }
        }
      }

      /**
       * The parameters of a {@code CASE}'s conditions take their types before the {@code CASE} is
       * asked for its own, as it is where it is an operand (F451): in {@code price / CASE WHEN ? = 0
       * THEN 1 ELSE 2 END} the arithmetic asked first, and the planner failed on a parameter of no type.
       *
       * <p>{@code NULLIF(?, 0)} is {@code CASE WHEN ? = 0 THEN NULL ELSE ? END} by now, and its result
       * takes the type its condition gave the same parameter. Beside nothing but the NULL, it was of
       * type NULL.
       */
      private void inferConditions(
          org.apache.calcite.sql.validate.SqlValidatorScope scope,
          org.apache.calcite.sql.fun.SqlCase branches) {
        RelDataType truth =
            getTypeFactory().createSqlType(org.apache.calcite.sql.type.SqlTypeName.BOOLEAN);
        for (SqlNode condition : branches.getWhenOperands()) {
          if (holdsParameter(condition)) {
            inferUnknownTypes(truth, scope, condition);
          }
        }

        if (branches.getElseOperand() instanceof org.apache.calcite.sql.SqlDynamicParam value
            && branches.getWhenOperands().size() == 1
            && branches.getWhenOperands().get(0) instanceof org.apache.calcite.sql.SqlCall test
            && test.getKind() == org.apache.calcite.sql.SqlKind.EQUALS
            && test.operand(0) instanceof org.apache.calcite.sql.SqlDynamicParam tested
            && tested.getIndex() == value.getIndex()) {
          inferUnknownTypes(getValidatedNodeType(tested), scope, value);
        }
      }

      /**
       * A parameter in arithmetic takes its type from beside it before what stands around the
       * arithmetic asks for the arithmetic's own (F436). In {@code qty * ? > 100} Calcite types the
       * comparison by its first operand that has a type, and asked the product for one while its
       * parameter had none, so the statement was refused; {@code 100 < qty * ?} was not. The same
       * goes for any call that takes its first known operand's type: more arithmetic, {@code
       * BETWEEN}, {@code IN}, {@code CAST}.
       *
       * <p>What can't be typed from within is left to its context, as it was, and so is a parameter
       * an interval is added to, which may be a datetime (F192). Each operand is looked into once,
       * since a call around this one looks into it too, and would double the work at every level of a
       * long sum.
       */
      private void inferWithinOperands(
          org.apache.calcite.sql.validate.SqlValidatorScope scope,
          org.apache.calcite.sql.SqlCall call) {
        boolean paired =
            call.operandCount() == 2
                && (call.getKind() == org.apache.calcite.sql.SqlKind.MOD || isBitwise(call));
        if (!paired
            && call.getOperator().getOperandTypeInference()
                != org.apache.calcite.sql.type.InferTypes.FIRST_KNOWN) {
          return;
        }

        inferWithin(scope, call.getOperandList());
        if (paired) {
          // MOD(qty, ?) is as much arithmetic as qty / ?, though Calcite infers nothing for it.
          pairedWith(scope, turnedOver(call.operand(0)), call.operand(1));
          pairedWith(scope, turnedOver(call.operand(1)), call.operand(0));
        }
      }

      /** By name: a function Calcite has as well is not resolved to ChalkQL's yet. */
      private static boolean isBitwise(org.apache.calcite.sql.SqlCall call) {
        return switch (call.getOperator().getName().toUpperCase(java.util.Locale.ROOT)) {
          case "BITAND", "BITOR", "BITXOR" -> true;
          default -> false;
        };
      }

      /** What a {@code BITNOT} turns over: {@code BITAND(flags, BITNOT(?))} clears the flags given. */
      private static SqlNode turnedOver(SqlNode operand) {
        return operand instanceof org.apache.calcite.sql.SqlCall call
                && call.operandCount() == 1
                && call.getOperator().getName().equalsIgnoreCase("BITNOT")
            ? turnedOver(call.operand(0))
            : operand;
      }

      private void inferWithin(
          org.apache.calcite.sql.validate.SqlValidatorScope scope, List<SqlNode> operands) {
        for (SqlNode operand : operands) {
          if (!(operand instanceof org.apache.calcite.sql.SqlCall within)
              || within.isA(org.apache.calcite.sql.SqlKind.QUERY)
              || !holdsParameter(within)
              || !lookedWithin.add(within)) {
            continue;
          }
          if (within.getKind() == org.apache.calcite.sql.SqlKind.ROW) {
            inferWithin(scope, within.getOperandList());
            continue;
          }

          if (ParameterBesideInterval.movesByInterval(within, node -> typeOrNull(scope, node))) {
            // The number of intervals may still be arithmetic with a parameter of its own.
            inferWithin(scope, within.getOperandList());
            continue;
          }

          try {
            inferUnknownTypes(getUnknownType(), scope, within);
          } catch (org.apache.calcite.runtime.CalciteException | UnsupportedOperationException untyped) {
            // Its context has its say, as before.
          }
        }
      }

      private boolean holdsParameter(org.apache.calcite.sql.SqlNode node) {
        try {
          node.accept(
              new org.apache.calcite.sql.util.SqlBasicVisitor<Void>() {
                @Override
                public Void visit(org.apache.calcite.sql.SqlDynamicParam parameter) {
                  throw org.apache.calcite.util.Util.FoundOne.NULL;
                }
              });
          return false;
        } catch (org.apache.calcite.util.Util.FoundOne found) {
          return true;
        }
      }

      /**
       * The same, where a type is derived before any is inferred: an argument of a function call,
       * whose types choose the function's overload, is derived first, and a parameter in one would
       * otherwise be of no type yet.
       */
      @Override
      public RelDataType deriveType(
          org.apache.calcite.sql.validate.SqlValidatorScope scope,
          org.apache.calcite.sql.SqlNode expr) {
        RelDataType type = typeOf(expr);
        if (type != null) {
          setValidatedNodeType(expr, type);
          return type;
        }
        if (expr instanceof org.apache.calcite.sql.fun.SqlCase branches) {
          inferConditions(scope, branches);
        }
        RelDataType derived;
        try {
          derived = super.deriveType(scope, expr);
        } catch (org.apache.calcite.runtime.CalciteContextException refusal) {
          throw ChalkTypeCoercion.explained(this, expr, refusal);
        }
        // TIMESTAMPDIFF counts in a BIGINT, as MySQL's does, rather than Calcite's INTEGER, which
        // runs out of microseconds after about 35 minutes (D337).
        if (expr.getKind() == org.apache.calcite.sql.SqlKind.TIMESTAMP_DIFF
            && derived.getSqlTypeName() == org.apache.calcite.sql.type.SqlTypeName.INTEGER) {
          derived =
              getTypeFactory()
                  .createTypeWithNullability(
                      getTypeFactory()
                          .createSqlType(org.apache.calcite.sql.type.SqlTypeName.BIGINT),
                      derived.isNullable());
          setValidatedNodeType(expr, derived);
        }
        // A date or a time moved by an interval, whose type Calcite takes from the first alone.
        RelDataType moved =
            MovedDates.typeOf(expr, derived, operand -> deriveType(scope, operand), getTypeFactory());
        if (moved != null) {
          derived = moved;
          setValidatedNodeType(expr, derived);
        }
        return derived;
      }

      private @Nullable RelDataType declaredType(org.apache.calcite.sql.SqlNode node) {
        return node instanceof org.apache.calcite.sql.SqlDynamicParam param
                && param.getIndex() < declared.size()
            ? declared.get(param.getIndex())
            : null;
      }

      /** A parameter's declared type, or else the one F192's rule or F451's gave it. */
      private @Nullable RelDataType typeOf(org.apache.calcite.sql.SqlNode node) {
        RelDataType type = declaredType(node);
        if (type == null) {
          type = besideInterval.typeOf(node);
        }
        return type != null ? type : inText.typeOf(node);
      }

      /**
       * The type of a node that holds no parameter, or null where it has none on its own. Asked only
       * of the operands beside arithmetic that holds a parameter, to find a datetime among them, so
       * a node that cannot be typed alone simply is not one.
       */
      private @Nullable RelDataType typeOrNull(
          org.apache.calcite.sql.validate.SqlValidatorScope scope,
          org.apache.calcite.sql.SqlNode node) {
        try {
          return deriveType(scope, node);
        } catch (org.apache.calcite.runtime.CalciteException | UnsupportedOperationException none) {
          return null;
        }
      }
    };
  }

  private static SchemaPlus rootSchema(SchemaPlus schema) {
    for (; ; ) {
      SchemaPlus parentSchema = schema.getParentSchema();
      if (parentSchema == null) {
        return schema;
      }
      schema = parentSchema;
    }
  }

  // RexBuilder is stateless; no need to store one
  private RexBuilder createRexBuilder() {
    return new ChalkRexBuilder(getTypeFactory());
  }

  @Override
  public JavaTypeFactory getTypeFactory() {
    return requireNonNull(typeFactory, "typeFactory");
  }

  @SuppressWarnings("deprecation")
  @Override
  public RelNode transform(int ruleSetIndex, RelTraitSet requiredOutputTraits, RelNode rel) {
    ensure(State.STATE_5_CONVERTED);
    rel.getCluster()
        .setMetadataProvider(
            new CachingRelMetadataProvider(
                requireNonNull(rel.getCluster().getMetadataProvider(), "metadataProvider"),
                rel.getCluster().getPlanner()));
    Program program = programs.get(ruleSetIndex);
    return program.run(
        requireNonNull(planner, "planner"),
        rel,
        requiredOutputTraits,
        ImmutableList.of(),
        ImmutableList.of());
  }

  /** Stage of a statement in the query-preparation lifecycle, as {@code PlannerImpl} has them. */
  private enum State {
    STATE_0_CLOSED {
      @Override
      void from(ChalkPlanner planner) {
        planner.close();
      }
    },
    STATE_1_RESET {
      @Override
      void from(ChalkPlanner planner) {
        planner.ensure(STATE_0_CLOSED);
        planner.reset();
      }
    },
    STATE_2_READY {
      @Override
      void from(ChalkPlanner planner) {
        STATE_1_RESET.from(planner);
        planner.ready();
      }
    },
    STATE_3_PARSED,
    STATE_4_VALIDATED,
    STATE_5_CONVERTED;

    /** Moves the planner from its current state to this one. */
    void from(ChalkPlanner planner) {
      throw new IllegalArgumentException("cannot move from " + planner.state + " to " + this);
    }
  }
}
