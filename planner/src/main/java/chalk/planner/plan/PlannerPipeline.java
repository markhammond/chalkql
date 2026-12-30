package chalk.planner.plan;

import chalk.planner.catalog.RegisteredCatalog;
import chalk.planner.diag.RuleTrace;
import chalk.planner.plan.rel.ChalkProject;
import chalk.planner.types.ChalkTypeSystem;
import com.google.common.collect.ImmutableList;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.plan.Contexts;
import org.apache.calcite.plan.Convention;
import org.apache.calcite.plan.ConventionTraitDef;
import org.apache.calcite.plan.RelOptCluster;
import org.apache.calcite.plan.RelOptPlanner;
import org.apache.calcite.plan.RelOptRule;
import org.apache.calcite.plan.RelOptUtil;
import org.apache.calcite.plan.RelTraitDef;
import org.apache.calcite.plan.RelTraitSet;
import org.apache.calcite.plan.hep.HepMatchOrder;
import org.apache.calcite.plan.hep.HepPlanner;
import org.apache.calcite.plan.hep.HepProgram;
import org.apache.calcite.plan.hep.HepProgramBuilder;
import org.apache.calcite.plan.volcano.VolcanoPlanner;
import org.apache.calcite.rel.RelCollation;
import org.apache.calcite.rel.RelCollationTraitDef;
import org.apache.calcite.rel.RelCollations;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.RelRoot;
import org.apache.calcite.rel.core.Correlate;
import org.apache.calcite.rel.core.RelFactories;
import org.apache.calcite.rel.core.Sort;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.rel.type.RelDataTypeField;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexUtil;
import org.apache.calcite.runtime.ImmutablePairList;
import org.apache.calcite.sql.SqlExplainFormat;
import org.apache.calcite.sql.SqlExplainLevel;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.fun.SqlLibrary;
import org.apache.calcite.sql.parser.SqlParseException;
import org.apache.calcite.sql.validate.SqlConformanceEnum;
import org.apache.calcite.sql.validate.SqlValidatorUtil;
import org.apache.calcite.sql2rel.RelDecorrelator;
import org.apache.calcite.tools.FrameworkConfig;
import org.apache.calcite.tools.Frameworks;
import org.apache.calcite.tools.Programs;
import org.apache.calcite.tools.RelBuilder;
import org.apache.calcite.tools.RelConversionException;
import org.apache.calcite.tools.ValidationException;
import org.apache.calcite.util.mapping.Mappings;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * parse → validate → SqlToRel → Hep pre-pass → Volcano, per docs/design/03-planner.md §4.
 *
 * <p>One instance per request. Nothing mutable is shared between requests except the catalog
 * registry, and every {@code RexBuilder} and {@code RelOptCluster} is per request, which is half of
 * what makes plans deterministic (§6).
 *
 * <p>Volcano stays behind this class rather than leaking into the service, so D6 — replacing it with
 * a heuristic optimiser — stays a drop-in change.
 */
public final class PlannerPipeline implements AutoCloseable {
  private final ChalkPlanner planner;
  private final PushdownPolicy policy;
  private final List<RelOptRule> volcanoRules;
  private final RuleTrace ruleTrace = new RuleTrace();
  private boolean ruleTraceInstalled;

  /**
   * The flag this request's optimiser reads at every rule match (D235). One per pipeline, handed to
   * Volcano through the framework context because {@code RelOptPlanner.setCancelFlag} is deprecated
   * and ignored — {@code AbstractRelOptPlanner} takes its flag from {@code Context} and from nowhere
   * else. The Hep planners this pipeline builds take no context, so each has a flag of its own and
   * none of them can be ended by this one (D238).
   */
  private final org.apache.calcite.util.CancelFlag cancelFlag;

  /**
   * What this request's parameters are expected to be worth (D284). One holder per pipeline, in the
   * framework context beside the cancel flag, empty until {@link #parameterHints} puts a request's
   * hints in it — and set again, per request, for a pipeline a narrowing re-enters.
   */
  private final ParameterHints parameterHints;
  private TotalOrdering.Policy totalOrdering = TotalOrdering.Policy.OFF;
  private boolean keyedResult;

  /** This run's governor, or null for a run no option can end early (D235). */
  private chalk.planner.diag.@Nullable PlanningGovernor governor;

  /** What a refusal raised in this run is told of, once the pass has decided it (D329). */
  private @Nullable RefusalModel refusalModel;

  /**
   * The listener that carries whichever governor this run has. One per pipeline and registered once,
   * because Calcite's listener list cannot have an entry removed and a narrowing re-enters the
   * pipeline that converted the statement (D233): registering each run's governor directly would
   * leave the first one listening and every later one deaf.
   */
  private final chalk.planner.diag.PlanningGovernor.Slot governorSlot =
      new chalk.planner.diag.PlanningGovernor.Slot();

  private boolean governorInstalled;

  /** Enough to build a second planner with decorrelation off; see {@link #decorrelationFailure}. */
  private final RegisteredCatalog catalog;

  private final SqlConformanceEnum conformance;

  /** Whose SQL the statement is written in: how its text is read, and nothing else's. */
  private final StatementDialect dialect;

  /** The database a statement may write before a schema, or empty. */
  private String statementDatabase = "";

  private final List<SqlLibrary> libraries;
  private final JoinPolicy joinPolicy;

  /**
   * This request's execution context (step 26, 16-entitlements.md §2). {@code BoundContext.EMPTY}
   * for every request that binds none, which is every request against a catalog without
   * entitlements: an empty context installs no {@code ctx} schema and folds nothing.
   */
  private final chalk.planner.entitlement.BoundContext context;

  /**
   * This request's default schema — the catalog's, or a fresh root of it plus the per-request
   * {@code ctx} schema. This is the schema the <b>statement</b> is parsed, validated and converted
   * over, so an entitled table publishes here the row type a statement sees: a column any rule can
   * withhold or mask to NULL is nullable whatever the source stores (F58, §1, D161).
   */
  private final org.apache.calcite.schema.SchemaPlus defaultSchema;

  /**
   * The same schema with every column exactly as the catalog declares it. The entitlement pass
   * converts each descriptor through a catalog reader of its own over this one (§3.2): a mask is
   * evaluated over the leaf's <em>raw</em> row (§1), and the scan beneath the leaf reads that row —
   * so the descriptor's expressions must be typed by it and not by the disclosed row above (F58).
   */
  private final org.apache.calcite.schema.SchemaPlus declaredSchema;

  /** This request's entitlement choices (§6); the defaults when the client said nothing. */
  private final chalk.planner.entitlement.PolicyOptions policyOptions;

  /**
   * Volcano's two programs. Program 0 enumerates join orders; program 1 does not, because the Hep
   * pre-pass has already chosen one and re-exploring would be factorial (D44). Which one runs is a
   * property of the query, not of the pipeline, so both are registered and {@link #plan} picks.
   */
  private static final int PROGRAM_ENUMERATE_JOINS = 0;
  private static final int PROGRAM_FIXED_JOIN_ORDER = 1;

  private PlannerPipeline(
      ChalkPlanner planner,
      PushdownPolicy policy,
      List<RelOptRule> volcanoRules,
      RegisteredCatalog catalog,
      SqlConformanceEnum conformance,
      StatementDialect dialect,
      List<SqlLibrary> libraries,
      JoinPolicy joinPolicy,
      chalk.planner.entitlement.BoundContext context,
      org.apache.calcite.schema.SchemaPlus defaultSchema,
      org.apache.calcite.schema.SchemaPlus declaredSchema,
      chalk.planner.entitlement.PolicyOptions policyOptions,
      org.apache.calcite.util.CancelFlag cancelFlag,
      ParameterHints parameterHints) {
    this.planner = planner;
    this.policy = policy;
    this.volcanoRules = volcanoRules;
    this.catalog = catalog;
    this.conformance = conformance;
    this.dialect = dialect;
    this.libraries = libraries;
    this.joinPolicy = joinPolicy;
    this.context = context;
    this.defaultSchema = defaultSchema;
    this.declaredSchema = declaredSchema;
    this.policyOptions = policyOptions;
    this.cancelFlag = cancelFlag;
    this.parameterHints = parameterHints;
  }

  /** The outcome of a planning run, plus everything the diagnostics need. */
  public record Result(
      RelNode physical,
      RelDataType parameterRowType,
      long logicalDigest,
      String logicalPlanText,
      String physicalPlanText,
      List<String> rulesFired,
      List<String> stages,
      List<chalk.planner.entitlement.DisclosureMap> entitledLeaves,
      List<chalk.planner.entitlement.PolicyExplain.Table> explained,
      List<chalk.planner.rpc.v1.ReportedDisclosure> columnDisclosures,
      java.util.Set<String> pushedRowPredicates,
      List<String> requiredRelations,
      List<String> requiredScalars,
      boolean omitDegraded,
      long parseMicros,
      long validateMicros,
      long convertMicros,
      long optimizeMicros,
      PlanningState planningState,
      TotalOrdering.@Nullable Assessment totalOrdering,
      List<chalk.planner.plan.rel.ChalkCatalogPart> catalogParts) {}

  /**
   * How this run's optimiser ended, and what the governor saw while it ran (D237).
   *
   * <p>{@code governed} is false for a run no option could end early: there was no listener, no
   * sample was taken and no cost was read, so the counts and the costs are absent rather than zero
   * by coincidence.
   */
  public record PlanningState(
      chalk.planner.diag.PlanningGovernor.Termination termination,
      boolean governed,
      long evaluations,
      long looks,
      int evaluationInterval,
      long runningElapsedNanos,
      long queuedElapsedNanos,
      long slices,
      org.apache.calcite.plan.@Nullable RelOptCost firstCost,
      org.apache.calcite.plan.@Nullable RelOptCost bestCost,
      List<org.apache.calcite.plan.RelOptCost> samples) {

    /** What a run with no governor reports: it finished, and nothing was measured. */
    public static final PlanningState UNGOVERNED =
        new PlanningState(
            chalk.planner.diag.PlanningGovernor.Termination.CONVERGED,
            false,
            0L,
            0L,
            0,
            0L,
            0L,
            0L,
            null,
            null,
            ImmutableList.of());
  }

  /** The pipeline's stage names, in the order {@link #plan} runs them (step 26, §0). */
  public static final String STAGE_PARSE = "parse";

  public static final String STAGE_VALIDATE = "validate";
  public static final String STAGE_SQL_TO_REL = "sql-to-rel";
  public static final String STAGE_ENTITLEMENTS = "entitlements";
  public static final String STAGE_HEP = "hep";
  public static final String STAGE_VOLCANO = "volcano";
  public static final String STAGE_ROOT_PROJECT = "root-project";

  /**
   * What the pass after the search says when it made ASOF joins seek (F198), with how many. A plan
   * it leaves alone does not name it.
   */
  public static final String STAGE_ASOF_SEEKS = "as-of seeks after search";

  /**
   * What the ordinals this request hinted are named by in the stage list (D284). The ordinals only:
   * a hint's value is not diagnostics, and a caller reading a log should never find one there.
   */
  public static final String STAGE_PARAMETER_HINTS = "parameter hints";

  /**
   * What a narrowing that used the hint says in place of parse, validation and conversion (D233).
   * The base plan's digest follows it, so a reader sees which plan this one started from.
   */
  public static final String STAGE_NARROWED_FROM = "narrowed from";

  /** A pipeline for one request, in the SQL dialect that request asked for (D34). */
  public static PlannerPipeline create(
      RegisteredCatalog catalog, PushdownPolicy policy, SqlConformanceEnum conformance) {
    return create(catalog, policy, conformance, ImmutableList.of());
  }

  /**
   * A pipeline for one request, in that request's dialect (D34) and with that request's function
   * libraries (D60).
   */
  public static PlannerPipeline create(
      RegisteredCatalog catalog,
      PushdownPolicy policy,
      SqlConformanceEnum conformance,
      List<SqlLibrary> libraries) {
    return create(catalog, policy, conformance, libraries, JoinPolicy.of(catalog.joinPolicy()));
  }

  /**
   * The same, with the cross-source join policy this request will be planned under (D104): the
   * catalog's, with the request's merged over it. It reaches the pipeline rather than the rules
   * because {@link RuleSets#volcano} instantiates {@code CrossSourceJoinRule} from it, and it is
   * read again after optimisation for the local-join guardrail.
   */
  public static PlannerPipeline create(
      RegisteredCatalog catalog,
      PushdownPolicy policy,
      SqlConformanceEnum conformance,
      List<SqlLibrary> libraries,
      JoinPolicy joinPolicy) {
    return create(
        catalog,
        policy,
        conformance,
        libraries,
        joinPolicy,
        chalk.planner.entitlement.BoundContext.EMPTY);
  }

  /**
   * The same, with this request's execution context (step 26, D152). A non-empty context puts the
   * per-request {@code ctx} schema beside the catalog's own, so a descriptor's unfolded list or
   * relation resolves; an empty one changes nothing at all, which is what §0's zero-cost property
   * means at this level.
   */
  public static PlannerPipeline create(
      RegisteredCatalog catalog,
      PushdownPolicy policy,
      SqlConformanceEnum conformance,
      List<SqlLibrary> libraries,
      JoinPolicy joinPolicy,
      chalk.planner.entitlement.BoundContext context) {
    return create(
        catalog,
        policy,
        conformance,
        libraries,
        joinPolicy,
        context,
        chalk.planner.entitlement.PolicyOptions.DEFAULTS);
  }

  /**
   * The same, with whatever this request's extensions contributed (step 26c, D212). The pipeline
   * asks the slate for the contributions it knows how to use and takes the default for the rest, so
   * the RPC layer above hands this through without knowing what any extension is.
   */
  public static PlannerPipeline create(
      RegisteredCatalog catalog,
      PushdownPolicy policy,
      SqlConformanceEnum conformance,
      List<SqlLibrary> libraries,
      JoinPolicy joinPolicy,
      chalk.planner.entitlement.BoundContext context,
      chalk.planner.ext.PlanExtensionContext extensions) {
    return create(
        catalog, policy, conformance, StatementDialect.CHALKQL, libraries, joinPolicy, context, extensions);
  }

  /** The same, for a statement written in {@code dialect}. */
  public static PlannerPipeline create(
      RegisteredCatalog catalog,
      PushdownPolicy policy,
      SqlConformanceEnum conformance,
      StatementDialect dialect,
      List<SqlLibrary> libraries,
      JoinPolicy joinPolicy,
      chalk.planner.entitlement.BoundContext context,
      chalk.planner.ext.PlanExtensionContext extensions) {
    return create(
        catalog,
        policy,
        conformance,
        dialect,
        libraries,
        joinPolicy,
        context,
        extensions.getOrDefault(
            chalk.planner.entitlement.PolicyOptions.class,
            chalk.planner.entitlement.PolicyOptions.DEFAULTS));
  }

  /**
   * The same, with this request's entitlement choices (step 26, §6): the star policy, what an
   * undisclosed column becomes, what a placeholder holds and the group-size floor for a column whose
   * entitlement names none. They change what the caller is handed, never what the rewrite
   * guarantees.
   */
  public static PlannerPipeline create(
      RegisteredCatalog catalog,
      PushdownPolicy policy,
      SqlConformanceEnum conformance,
      List<SqlLibrary> libraries,
      JoinPolicy joinPolicy,
      chalk.planner.entitlement.BoundContext context,
      chalk.planner.entitlement.PolicyOptions policyOptions) {
    return create(
        catalog, policy, conformance, StatementDialect.CHALKQL, libraries, joinPolicy, context, policyOptions);
  }

  /** The same, for a statement written in {@code dialect}. */
  public static PlannerPipeline create(
      RegisteredCatalog catalog,
      PushdownPolicy policy,
      SqlConformanceEnum conformance,
      StatementDialect dialect,
      List<SqlLibrary> libraries,
      JoinPolicy joinPolicy,
      chalk.planner.entitlement.BoundContext context,
      chalk.planner.entitlement.PolicyOptions policyOptions) {
    catalog.functions().checkAgainst(libraries);
    List<RelOptRule> rules = RuleSets.volcano(policy, catalog.sourceConventions(), joinPolicy);
    org.apache.calcite.schema.SchemaPlus defaultSchema =
        defaultSchema(catalog, context, policyOptions.placeholders());
    org.apache.calcite.schema.SchemaPlus declaredSchema =
        declaredSchema(catalog, context, policyOptions.placeholders(), defaultSchema);
    org.apache.calcite.util.CancelFlag cancelFlag =
        new org.apache.calcite.util.CancelFlag(new java.util.concurrent.atomic.AtomicBoolean());
    ParameterHints parameterHints = new ParameterHints();
    return new PlannerPipeline(
        // Chalk's own driver rather than Frameworks.getPlanner: Calcite's PlannerImpl, less the
        // structured-type flattener, which would split a composite-valued call into a call per field
        // (D292, ChalkPlanner).
        new ChalkPlanner(
            config(
                catalog,
                policy,
                conformance,
                dialect,
                libraries,
                true,
                joinPolicy,
                defaultSchema,
                cancelFlag,
                parameterHints),
            SqlConfigs.parser(conformance)),
        policy,
        rules,
        catalog,
        conformance,
        dialect,
        ImmutableList.copyOf(libraries),
        joinPolicy,
        context,
        defaultSchema,
        declaredSchema,
        policyOptions,
        cancelFlag,
        parameterHints);
  }

  /**
   * The schema this request's <b>statement</b> is written over, with the per-request {@code ctx}
   * schema beside it when bound: the catalog's, with an entitled table's withholdable columns
   * nullable under this request's placeholder policy (F58).
   */
  private static org.apache.calcite.schema.SchemaPlus defaultSchema(
      RegisteredCatalog catalog,
      chalk.planner.entitlement.BoundContext context,
      chalk.planner.rpc.v1.PlaceholderPolicy placeholders) {
    chalk.planner.entitlement.ContextSchema contextSchema =
        chalk.planner.entitlement.ContextSchema.of(context);
    return contextSchema == null
        ? catalog.defaultSchema(placeholders)
        : catalog.defaultSchemaWith(
            placeholders, chalk.planner.entitlement.BoundContext.SCHEMA, contextSchema);
  }

  /**
   * The same over the <b>declared</b> catalog, which is what the entitlement pass converts each
   * descriptor through (§3.2, F58). The very same object as {@link #defaultSchema} whenever the
   * catalog widens nothing, so a catalog without an entitlement builds one root and not two.
   */
  private static org.apache.calcite.schema.SchemaPlus declaredSchema(
      RegisteredCatalog catalog,
      chalk.planner.entitlement.BoundContext context,
      chalk.planner.rpc.v1.PlaceholderPolicy placeholders,
      org.apache.calcite.schema.SchemaPlus disclosed) {
    if (catalog.defaultSchema(placeholders) == catalog.defaultSchema()) {
      // The catalog widens nothing under this policy, so the two trees are the same tree — and the
      // root just built for the context is the one both halves resolve through.
      return disclosed;
    }
    chalk.planner.entitlement.ContextSchema contextSchema =
        chalk.planner.entitlement.ContextSchema.of(context);
    return contextSchema == null
        ? catalog.defaultSchema()
        : catalog.defaultSchemaWith(chalk.planner.entitlement.BoundContext.SCHEMA, contextSchema);
  }

  /** The same, in the default dialect. */
  public static PlannerPipeline create(RegisteredCatalog catalog, PushdownPolicy policy) {
    return create(catalog, policy, SqlConfigs.DEFAULT_CONFORMANCE);
  }

  private static FrameworkConfig config(
      RegisteredCatalog catalog,
      PushdownPolicy policy,
      SqlConformanceEnum conformance,
      StatementDialect dialect,
      List<SqlLibrary> libraries,
      boolean decorrelate) {
    return config(
        catalog,
        policy,
        conformance,
        dialect,
        libraries,
        decorrelate,
        JoinPolicy.DEFAULT,
        catalog.defaultSchema(),
        new org.apache.calcite.util.CancelFlag(new java.util.concurrent.atomic.AtomicBoolean()),
        new ParameterHints());
  }

  private static FrameworkConfig config(
      RegisteredCatalog catalog,
      PushdownPolicy policy,
      SqlConformanceEnum conformance,
      StatementDialect dialect,
      List<SqlLibrary> libraries,
      boolean decorrelate,
      JoinPolicy joinPolicy,
      org.apache.calcite.schema.SchemaPlus defaultSchema,
      org.apache.calcite.util.CancelFlag cancelFlag,
      ParameterHints parameterHints) {
    return Frameworks.newConfigBuilder()
        // The cancel flag beside the connection config: this is the only way in, because
        // AbstractRelOptPlanner reads its flag from the Context at construction and ignores
        // setCancelFlag entirely (D235). The hint holder travels the same way and for the same
        // reason: the context is the one thing every rel's cluster can reach, and putting the hints
        // anywhere a rule could see them would be the firewall undone (D284, ADR 0074).
        .context(Contexts.of(SqlConfigs.connectionConfig(), cancelFlag, parameterHints))
        .parserConfig(SqlConfigs.parser(conformance, dialect))
        .sqlValidatorConfig(SqlConfigs.validator(conformance))
        .sqlToRelConverterConfig(SqlConfigs.sqlToRel().withDecorrelationEnabled(decorrelate))
        // The standard convertlets, plus the one that turns an inlined strict body's guard into a
        // CASE over the arguments that can actually be null (D78). Nothing else in the pipeline
        // needs a convertlet of its own, and no other path converts a statement the inliner
        // rewrote: the entitlement descriptor converter has its own, standard, table.
        .convertletTable(chalk.planner.ir.SqlBodyInliner.CONVERTLETS)
        .defaultSchema(defaultSchema)
        .typeSystem(
            dialect == StatementDialect.SQL_SERVER ? ChalkTypeSystem.SQL_SERVER : ChalkTypeSystem.INSTANCE)
        // The standard operators plus Chalk's own (D52): TIME_BUCKET, which is both a function a
        // host may call directly and what the TUMBLE table function is rewritten into; plus the
        // dialect libraries this request asked for (D60), and last the functions this catalog
        // declares (D77).
        .operatorTable(ChalkOperatorTable.instance(libraries, catalog.functions()))
        .traitDefs(traitDefs())
        // Without an executor, ReduceExpressionsRule folds nothing (V10). The wrapper is what keeps
        // a client-bodied user function out of the folder: Calcite would try to compile one and
        // fail, and there is nothing in the planner that could evaluate it anyway (V32).
        .executor(new ChalkRexExecutor(RexUtil.EXECUTOR))
        .programs(
            Programs.of(
                org.apache.calcite.tools.RuleSets.ofList(
                    RuleSets.volcano(policy, catalog.sourceConventions(), joinPolicy))),
            Programs.of(
                org.apache.calcite.tools.RuleSets.ofList(
                    RuleSets.volcano(
                        policy,
                        /* enumerateJoinOrders= */ false,
                        catalog.sourceConventions(),
                        joinPolicy))))
        .build();
  }

  public PushdownPolicy policy() {
    return policy;
  }

  /**
   * Whether a governor has ever been registered on this pipeline's optimiser (D235). False for every
   * request whose options cannot end a search early, which is what the zero-cost assertion reads.
   */
  public boolean governorInstalled() {
    return governorInstalled;
  }

  /** This request's execution context (step 26); {@code BoundContext.EMPTY} when none was bound. */
  public chalk.planner.entitlement.BoundContext boundContext() {
    return context;
  }

  /**
   * What this request's parameters are expected to be worth, for the whole of this request (D284).
   *
   * <p>Called once per request, between the front half and the pass, because a hint is checked
   * against the type the <em>statement</em> inferred for its parameter and there is no such type
   * until the statement has validated. A hint the statement cannot be about is refused here, naming
   * the parameter and the two types and never the value.
   *
   * <p>A narrowing re-enters a pipeline that planned another request, so this is also where the
   * previous request's hints stop applying. The cluster's metadata query is dropped first: an
   * estimate computed under one request's hints is cached on that cluster, and answering the next
   * request out of it would make a hint reach a request that never sent one. The retained front half
   * — the validated statement and the converted tree — reads no hint at all, which is why it is safe
   * to re-enter under any hints, and is the firewall doing double duty (ADR 0074).
   */
  /**
   * Whether this request wants to know if its statement is totally ordered, and to have it refused
   * if it is not (design 86, D385). Per request: a narrowing re-enters a pipeline another request
   * set, so every caller that plans through the service sets it, and one that does not plans with it
   * off.
   */
  public void totalOrdering(TotalOrdering.Policy policy) {
    this.totalOrdering = policy == null ? TotalOrdering.Policy.OFF : policy;
  }

  /**
   * Whether the result is read by key, as a standing view reads it, so that its key decides its order
   * and only what leaves rows open counts (design 86 §8 k). Per request, as {@link #totalOrdering} is.
   */
  public void keyedResult(boolean keyed) {
    this.keyedResult = keyed;
  }

  public void parameterHints(
      List<chalk.planner.rpc.v1.ParameterHint> hints, Front front) {
    RelOptCluster cluster = front.root().rel.getCluster();
    cluster.invalidateMetadataQuery();
    parameterHints.set(
        ParameterHintCheck.resolve(hints, irParameterTypes(front.parameterRowType(), cluster)));
  }

  /** The statement's inferred parameter types, as the IR spells them, by ordinal. */
  private static List<chalk.ir.v1.Type> irParameterTypes(
      RelDataType parameterRowType, RelOptCluster cluster) {
    chalk.planner.types.TypeMapper types =
        new chalk.planner.types.TypeMapper(cluster.getTypeFactory());
    List<chalk.ir.v1.Type> irTypes = new ArrayList<>(parameterRowType.getFieldCount());
    for (org.apache.calcite.rel.type.RelDataTypeField field : parameterRowType.getFieldList()) {
      irTypes.add(types.toIr(field.getType()));
    }

    return irTypes;
  }

  /** The parser configuration this request plans under, which the context fold parses with. */
  public org.apache.calcite.sql.parser.SqlParser.Config parserConfig() {
    return SqlConfigs.parser(conformance, dialect);
  }

  public List<RelOptRule> volcanoRules() {
    return volcanoRules;
  }

  /**
   * The source a schema's tables belong to, or null for a schema this catalog does not have: what a
   * pair rule of the join policy names, for a refusal that has to name one (F139).
   */
  private @Nullable String sourceOfSchema(String schemaName) {
    for (chalk.ir.v1.Schema schema : catalog.descriptor().getSchemasList()) {
      if (schema.getName().equalsIgnoreCase(schemaName)) {
        return schema.getSourceId();
      }
    }
    return null;
  }

  /**
   * The gate this request decides pushdown with for one source, or null for a source this catalog
   * does not have — which is what lets a refusal name the shape the host declared and did not (F46).
   */
  private @Nullable PushdownGate gateFor(String sourceId) {
    for (SourceConvention convention : catalog.sourceConventions()) {
      if (convention.sourceId().equals(sourceId)) {
        return policy.gateFor(convention);
      }
    }
    return null;
  }

  /**
   * What the front half produced, kept so that a <em>narrowing</em> can start from it (§2.1, D233).
   *
   * <p>The statement's own text holds no context reference — {@code @ctx} is the descriptor's
   * vocabulary, folded inside the pass — so parse, validation and conversion are a function of the
   * statement and the catalog alone and give the same tree whatever this request binds. That is what
   * makes the tree reusable, and it is why the identity D233 asks for holds by construction: a
   * narrowing runs the very same pass over the very same tree, with the union of the bindings.
   */
  public record Front(
      SqlNode validated,
      RelRoot root,
      RelDataType parameterRowType,
      chalk.planner.entitlement.StarProvenance stars,
      List<Integer> setPatternParameters,
      org.apache.calcite.rel.metadata.RelMetadataProvider metadataProvider,
      long parseMicros,
      long validateMicros,
      long convertMicros,
      String sql,
      java.util.List<chalk.ir.v1.Type> declaredParameterTypes,
      java.util.List<Integer> parameterSameAs,
      java.util.Set<String> catalogs) {

    /** Puts the cluster back as conversion left it, whatever was planned on it since. */
    void start() {
      if (metadataProvider != null) {
        root.rel.getCluster().setMetadataProvider(metadataProvider);
        root.rel.getCluster().invalidateMetadataQuery();
      }
    }
  }

  /** Says which database a statement in SQL Server's SQL may write before a schema; empty for none. */
  public void statementDatabase(String name) {
    statementDatabase = name;
  }

  /** Runs the whole pipeline. */
  public Result plan(String sql, boolean includePlanText)
      throws SqlParseException, ValidationException, RelConversionException {
    return plan(sql, includePlanText, ImmutableList.of());
  }

  /** The same, with what the caller expects this statement's parameters to be worth (D284). */
  public Result plan(
      String sql, boolean includePlanText, List<chalk.planner.rpc.v1.ParameterHint> hints)
      throws SqlParseException, ValidationException, RelConversionException {
    return plan(sql, includePlanText, hints, List.of());
  }

  /**
   * The same, planning each parameter the statement wrote more than once as one (F365).
   *
   * @param parameterSameAs for each {@code ?}, the index of the first {@code ?} bound to the same
   *     value; empty where nothing repeats
   */
  public Result plan(
      String sql,
      boolean includePlanText,
      List<chalk.planner.rpc.v1.ParameterHint> hints,
      List<Integer> parameterSameAs)
      throws SqlParseException, ValidationException, RelConversionException {
    Front front = front(sql, List.of(), parameterSameAs);
    parameterHints(hints, front);
    return finish(front, context, includePlanText);
  }

  /**
   * Parse, validate and convert — the half a narrowing skips when the sidecar retained it (D233).
   */
  public Front front(String sql) throws SqlParseException, ValidationException, RelConversionException {
    return front(sql, java.util.List.of());
  }

  /**
   * The same, holding each parameter to the type the request declared for it, if it declared any
   * (D337).
   */
  public Front front(String sql, java.util.List<chalk.ir.v1.Type> declaredParameterTypes)
      throws SqlParseException, ValidationException, RelConversionException {
    return front(sql, declaredParameterTypes, java.util.List.of());
  }

  /**
   * The same, planning each parameter the statement wrote more than once as one parameter where its
   * places share a type (F365).
   *
   * @param parameterSameAs for each {@code ?}, the index of the first {@code ?} bound to the same
   *     value, as the request carries it; empty where nothing repeats
   */
  public Front front(
      String sql,
      java.util.List<chalk.ir.v1.Type> declaredParameterTypes,
      java.util.List<Integer> parameterSameAs)
      throws SqlParseException, ValidationException, RelConversionException {
    long t0 = System.nanoTime();
    SqlNode parsed = planner.parse(sql);
    if (dialect == StatementDialect.SQL_SERVER && !statementDatabase.isEmpty()) {
      SqlServerNames.withoutDatabase(parsed, statementDatabase);
    }

    // Everything below assumes a query, and both parsers read statements that are none: an INSERT, and
    // under BABEL a CREATE TABLE or a BEGIN. Refused here by name (D259, F407, ADR 0039 §2).
    QueriesOnly.check(parsed);

    // Read before a function's body is put in its place: a body is ChalkQL's SQL, patterns and all.
    List<Integer> setPatternParameters =
        dialect == StatementDialect.SQL_SERVER ? SqlServerPatterns.parameters(parsed) : List.of();

    long t1 = System.nanoTime();
    // The star policy and the star provenance, on the parse tree and before validation (§3.11,
    // D160). Before, and not merely early: the validator expands a select list *in place*, so after
    // it there is no star left in the tree to see. The policy is review discipline — a star is
    // expanded and resolved before the rewrite either way — and the provenance is the one bit Omit
    // needs, which is whether the statement named a column itself.
    chalk.planner.entitlement.StarProvenance stars = chalk.planner.entitlement.StarProvenance.NONE;
    if (catalog.hasEntitlements()) {
      chalk.planner.entitlement.StarProvenance.check(
          parsed, policyOptions.star(), entitledNames());
      stars = chalk.planner.entitlement.StarProvenance.of(parsed);
    }
    // A declared parameter type holds at validation, rather than one Calcite infers from what is
    // around the parameter (D337). Read from the statement as written, before a body is inlined.
    planner.declareParameterTypes(
        DeclaredParameters.of(
            parsed,
            dialect == StatementDialect.SQL_SERVER
                ? SqlServerConversions.declared(parsed, declaredParameterTypes)
                : declaredParameterTypes,
            new chalk.planner.types.TypeMapper(planner.getTypeFactory())));
    planner.repeatParameters(parameterSameAs);
    // The statement's own words, for a refusal that names an expression (D296). Nothing is read
    // from it unless a refusal asks.
    StatementText text = StatementText.of(sql, parserConfig(), catalog.functions());
    // An ASOF join's condition on one input becomes a filter on that input (D337). After the star
    // policy has read the statement as written, since the filter is written as a star select.
    AsofConditions.rewrite(parsed, text);
    // SQL bodies are inlined before validation, so a call to one disappears into ordinary algebra
    // and everything downstream — the validator, the optimiser, pushdown — sees only what the body
    // is made of (D78, docs/design/17-user-defined-functions.md §2).
    // A comparison with a VALUES list is the list (F367), so its parameters take a type and it is
    // sent as an IN list is, rather than planned as a join with the rows.
    SqlNode inlined =
        chalk.planner.ir.SqlBodyInliner.inline(ValuesLists.rewrite(parsed), catalog.functions());
    SqlNode validated;
    try {
      validated = planner.validate(inlined);
    } catch (ValidationException e) {
      // Calcite's own type checks can stop at a misplaced composite first — a composite value IN a subquery
      // reads to it as a row of the composite's fields, a comparison with a scalar has no signature —
      // and the refusal by name below should not depend on which of the two reached it (D291).
      CompositeSupport.checkUnvalidated(inlined, planner.validator(), text);
      throw e;
    }
    RelDataType parameterRowType = planner.getParameterRowType();
    if (dialect == StatementDialect.SQL_SERVER) {
      SqlServerConversions.checkSettled(validated);
    }

    // The one LATERAL shape the general decorrelator gets wrong, refused here and not later: it is a
    // question about the statement's own text, and `Planner.rel` decorrelates unconditionally, so
    // after conversion there is no correlate left to ask (ADR 0026).
    LateralCorrelationSupport.check(validated);

    // A malformed LIKE escape, or a literal pattern malformed under one, refused with its position
    // (D312). The rules are Calcite's runtime's; a pattern that is a literal only after folding is
    // checked again where the plan is written.
    LikeEscapeCheck.check(validated);

    // Part of a row, which LIMIT, OFFSET and a window's offsets cannot count.
    RowCounts.check(validated);

    // Text compared with a number, a date or a time that it cannot be read as, refused with its
    // position and what it meets (F278); before, the cast that can never succeed reached the
    // literal conversion as an internal assertion.
    TextLiteralCheck.check(validated, java.util.Objects.requireNonNull(planner.validator()));

    // Where a composite value may not stand — a sort, grouping or partition key, a comparison, a CASE
    // or COALESCE result beside a scalar or a composite of another type (D295), a built-in
    // aggregate's argument — refused on the validated statement, while every expression
    // still has its validated type and before conversion can fold a comparison away or build a sort
    // nothing can execute (D291, ADR 0077).
    CompositeSupport.check(validated, java.util.Objects.requireNonNull(planner.validator()), text);

    long t2 = System.nanoTime();
    RelRoot converted = convert(sql, validated);
    if (dialect == StatementDialect.SQL_SERVER) {
      converted = SqlServerOrders.asDeclared(converted);
    }
    RelNode unified = SameParameters.unify(converted.rel, parameterRowType, parameterSameAs);
    if (catalog.functions().anyNativeQuery()) {
      // Before the policy step, which reads scans: a call left as one would keep its policy from it.
      unified =
          NativeQueryCalls.asScans(
              unified,
              (org.apache.calcite.prepare.Prepare.CatalogReader)
                  java.util.Objects.requireNonNull(planner.validator()).getCatalogReader());
    }
    RelRoot root = converted.withRel(unified);
    long t3 = System.nanoTime();
    return new Front(
        validated,
        root,
        parameterRowType,
        stars,
        setPatternParameters,
        // What conversion left in force, so that a narrowing starts the pass from the same state a
        // fresh conversion would (D233). Calcite keeps the handler provider in a *thread* local that
        // conversion sets; a narrowing runs on whichever thread the call arrived on and would
        // otherwise find none, and a re-entered cluster would still be carrying the provider the
        // previous run's optimiser installed. Both are settled by restoring this one.
        root.rel.getCluster().getMetadataProvider(),
        micros(t0, t1),
        micros(t1, t2),
        micros(t2, t3),
        sql,
        declaredParameterTypes,
        parameterSameAs,
        catalog.catalogNames().isEmpty()
            ? java.util.Set.of()
            : StatementForm.catalogsNamed(
                validated,
                java.util.Objects.requireNonNull(planner.validator()),
                root.rel));
  }

  /**
   * The pass, the optimiser and everything after them, over a front half this pipeline produced
   * (D233). {@code context} is a parameter rather than the field, because a narrowing runs this half
   * again with the union of the bindings and nothing else about the request changes.
   */
  public Result finish(Front front, chalk.planner.entitlement.BoundContext context, boolean includePlanText)
      throws RelConversionException {
    return finish(front, context, includePlanText, null);
  }

  /**
   * The same, saying in the stage list which plan's front half this one started from (D233).
   *
   * @param narrowedFrom the base plan's digest as text, or null for a plan built from SQL
   */
  public Result finish(
      Front front,
      chalk.planner.entitlement.BoundContext context,
      boolean includePlanText,
      @Nullable String narrowedFrom)
      throws RelConversionException {
    return finish(front, context, includePlanText, narrowedFrom, null);
  }

  /**
   * The same, under this request's planning options (D234). A narrowing is governed exactly as a
   * prepare is: the retained pipeline gets this run's governor, and a stop or a cancel ends its
   * search the same way (D238).
   *
   * @param governor what may end this run's search early, or null for a run that runs to completion
   */
  public Result finish(
      Front front,
      chalk.planner.entitlement.BoundContext context,
      boolean includePlanText,
      @Nullable String narrowedFrom,
      chalk.planner.diag.@Nullable PlanningGovernor governor)
      throws RelConversionException {
    return finish(front, context, includePlanText, narrowedFrom, governor, null);
  }

  /**
   * The same, rendering the plan text with this statement's literals redacted (D262). A
   * <em>second</em> rendering, selected by the request: a null redactor is the one the corpus
   * goldens are recorded through, and it goes through {@code RelOptUtil.dumpPlan} unchanged.
   *
   * @param redactor what turns each literal into its pseudonym, or null for the plain rendering
   */
  public Result finish(
      Front front,
      chalk.planner.entitlement.BoundContext context,
      boolean includePlanText,
      @Nullable String narrowedFrom,
      chalk.planner.diag.@Nullable PlanningGovernor governor,
      chalk.planner.redact.@Nullable PlanTextRedactor redactor)
      throws RelConversionException {
    // A refusal raised once the pass has decided the statement's columns takes the result the
    // statement would have had with it, so a host can still return the table model (D329). The
    // statement's own columns, whatever stage refused it: disclosure siblings and Omit's trimming
    // are for a result that runs.
    refusalModel = null;
    try {
      return run(front, context, includePlanText, narrowedFrom, governor, redactor);
    } catch (chalk.planner.entitlement.PolicyException refused) {
      RefusalModel model = refusalModel;
      org.apache.calcite.rel.RelNode tree = refused.tree();
      if (model == null && tree != null) {
        // Refused inside the pass, which rewrote the statement to say what it would have returned.
        model = new RefusalModel(front.root().fields, tree, refused.flow());
      }
      throw model == null ? refused : model.attach(refused);
    }
  }

  /**
   * The output columns and disclosures a refusal is told of: the fields the caller would have been
   * given, over the tree whose row type they index, and the flow that labels them.
   */
  private record RefusalModel(
      ImmutablePairList<Integer, String> fields,
      RelNode tree,
      List<chalk.planner.entitlement.Disclosed> flow) {

    chalk.planner.entitlement.PolicyException attach(
        chalk.planner.entitlement.PolicyException refused) {
      chalk.planner.types.TypeMapper types =
          new chalk.planner.types.TypeMapper(tree.getCluster().getTypeFactory());
      chalk.ir.v1.RowType.Builder output = chalk.ir.v1.RowType.newBuilder();
      List<RelDataTypeField> row = tree.getRowType().getFieldList();
      for (int i = 0; i < fields.size(); i++) {
        output.addFields(
            chalk.ir.v1.Field.newBuilder()
                .setName(fields.rightList().get(i))
                .setType(types.toIr(row.get(fields.leftList().get(i)).getType())));
      }
      return refused.withOutput(
          output.build(),
          chalk.planner.entitlement.DisclosureReport.columns(fields.leftList(), flow));
    }
  }

  private Result run(
      Front front,
      chalk.planner.entitlement.BoundContext context,
      boolean includePlanText,
      @Nullable String narrowedFrom,
      chalk.planner.diag.@Nullable PlanningGovernor governor,
      chalk.planner.redact.@Nullable PlanTextRedactor redactor)
      throws RelConversionException {
    this.governor = governor;
    long t3start = System.nanoTime();
    front.start();
    SqlNode validated = front.validated();
    RelRoot root = front.root();
    RelDataType parameterRowType = front.parameterRowType();
    chalk.planner.entitlement.StarProvenance stars = front.stars();
    // The *unprojected* relation is what gets optimised, as Calcite's own Prepare does. The root
    // projection is applied afterwards, by rootProject: the required collation below is stated over
    // this row, so projecting first would leave it pointing at a column the row no longer has
    // (ADR 0014).
    RelNode logical = root.rel;
    GroupingSetsSupport.check(logical);

    // The stages that actually ran. A narrowing that hit says which plan it started from in their
    // place, because parse, validation and conversion are exactly what it did not do (D233).
    List<String> stages =
        narrowedFrom == null
            ? new ArrayList<>(List.of(STAGE_PARSE, STAGE_VALIDATE, STAGE_SQL_TO_REL))
            : new ArrayList<>(List.of(STAGE_NARROWED_FROM + " " + narrowedFrom));

    // The entitlement rewrite (step 26, 16-entitlements.md §3), between SqlToRelConverter and the
    // Hep pre-pass and installed only when the registered catalog carries an entitlement. For every
    // other catalog this is one boolean and the stage list does not name it, which is §0's zero-cost
    // property at this level and is what the zero-cost class asserts.
    List<chalk.planner.entitlement.DisclosureMap> entitledLeaves = ImmutableList.of();
    List<chalk.planner.entitlement.PolicyExplain.Table> explained = ImmutableList.of();
    List<chalk.planner.entitlement.Disclosed> flow = ImmutableList.of();
    chalk.planner.entitlement.EntitlementPass.Siblings siblings = null;
    java.util.Map<String, RexNode> rowPredicates = java.util.Map.of();
    List<chalk.planner.entitlement.TaintCheck.ThroughEvidence> throughJoins = ImmutableList.of();
    if (catalog.hasEntitlements()) {
      // A request that binds nothing at all against an entitled catalog has told the planner
      // neither the values nor the shape, and a policy's @ctx names would then be read as columns.
      // Refusing it by name is the fail-closed answer, and it now names both ways out (§2, D209).
      if (context.isEmpty() && !context.shapeOnly()) {
        throw new chalk.planner.entitlement.PolicyException(
            chalk.planner.ErrorCode.CONTEXT_REQUIRED,
            "this catalog carries an entitlement and the request binds no execution context, so"
                + " there is nothing for the policy's @ctx names to resolve against. Prepare with a"
                + " context — the primary mode — or with a shape-only one and bind the values at"
                + " execution.");
      }
      stages.add(STAGE_ENTITLEMENTS);
      chalk.planner.entitlement.EntitlementPass.Result rewritten = policyStep(logical, context);
      logical = rewritten.rel();
      entitledLeaves = rewritten.leaves();
      explained = rewritten.explained();
      flow = rewritten.disclosures();
      siblings = rewritten.siblings();
      rowPredicates = rewritten.rowPredicates();
      throughJoins = rewritten.throughJoins();
      refusalModel = new RefusalModel(root.fields, logical, flow);
      // Clause 1 of the taint check, here and not later: the Hep pass below rewrites AVG into SUM
      // and COUNT (RuleSets.REDUCE_AVERAGES), and a physical check against a host's list of
      // AVG alone would refuse a correct plan (§3.10).
      chalk.planner.entitlement.TaintCheck.logical(logical);
    }

    if (catalog.hasNativeQueryValues()) {
      NativeQueryCalls.check(logical, context);
    }

    // D415: ANY_VALUE as MIN, once the pass has read the name the statement wrote.
    logical = AnyValues.rewrite(logical);

    // The statement's identity, before any rule (D342): the rules below read statistics in two
    // places, and this must not move with them.
    long logicalDigest = LogicalDigest.of(logical, context);

    // A statement over several catalogs is planned a catalog at a time. What ran above judged it as
    // one catalog's, so it is refused for whatever that would refuse; its plan is made below. How
    // many it is over is read from its words: the tree above may read none of a table because of what
    // is known of a column, and that may not decide whether another catalog is asked.
    CatalogParts parts = null;
    PlannerPipeline search = this;
    if (front.catalogs().size() > 1) {
      parts = CatalogParts.of(this, front, context, flow);
      search = parts.pipeline();
      root = parts.root();
      logical = AnyValues.rewrite(parts.rest());
      if (parts.policy() != null) {
        flow = parts.policy().disclosures();
        explained = parts.policy().explained();
        entitledLeaves = parts.policy().leaves();
        siblings = parts.policy().siblings();
        rowPredicates = parts.policy().rowPredicates();
        throughJoins = parts.policy().throughJoins();
        refusalModel = new RefusalModel(root.fields, logical, flow);
      }
    }

    // Which of this request's parameters were planned against a value the caller expected (D284).
    // The ordinals and nothing else: a hint's value never reaches a stage list, a log line, an
    // exception, the plan text or a digest. A request that sent none adds nothing here, so every
    // stage list recorded before hints existed reads exactly as it did.
    if (!parameterHints.isEmpty()) {
      stages.add(
          STAGE_PARAMETER_HINTS
              + " "
              + parameterHints.ordinals().stream()
                  .map(String::valueOf)
                  .collect(java.util.stream.Collectors.joining(", ")));
    }

    long t3 = System.nanoTime();
    stages.add(STAGE_HEP);
    // The pass is part of the front half the split above measures, so it is charged to `convert`.
    long passMicros = micros(t3start, t3);
    // The Hep pre-pass decorrelates too — SqlToRelConverter only decorrelates the top-level query —
    // so the same failure can surface here (see convert above).
    try {
      logical = hep(logical);
    } catch (AssertionError e) {
      throw decorrelationFailure(e);
    } catch (RuntimeException e) {
      if (thrownByDecorrelator(e)) {
        throw decorrelatorFault(e);
      }
      throw e;
    }

    // What this milestone cannot express, refused on the logical tree so a caller gets UNSUPPORTED
    // naming the feature rather than Volcano's "cannot plan" (13-window-functions.md §9,
    // 14-windows-ii.md §1 and §8).
    WindowSupport.check(logical);
    CorrelateSupport.check(logical);

    // Chalk's own metadata handlers, in front of Calcite's defaults. ADR 0001 left this chain out
    // of M1 because an empty one is behaviourally identical to no chain; from M2 it carries the
    // Selectivity handler that decides whether an index lookup is worth choosing, so it is no longer
    // empty (11-m2-index-support.md §4).
    //
    // setMetadataProvider also points this thread's RelMetadataQueryBase.THREAD_PROVIDERS at a
    // Janino provider over the chain, which is what makes `RelMetadataQuery.instance()` — the one
    // RelToIr is handed — see the same handlers as the optimiser did. The provider is a constant,
    // so the generated dispatch compiles once per process rather than once per request.
    logical.getCluster().setMetadataProvider(ChalkRelMetadata.SOURCE);
    logical.getCluster().invalidateMetadataQuery();

    // Whether the statement is totally ordered, when the request asked (design 86, D385): what a
    // declared order can fix is stabilised first, so every plan the search could choose answers it
    // alike, and what is left is reported, or refused under REQUIRE. On the logical tree, after
    // decorrelation and before the search, so it is about the statement and the catalog and a plan
    // swap cannot change it.
    TotalOrdering.@Nullable Assessment ordering = null;
    if (totalOrdering != TotalOrdering.Policy.OFF) {
      logical = TotalOrdering.stabilise(logical, logical.getCluster().getMetadataQuery());
      logical.getCluster().invalidateMetadataQuery();
      ordering =
          TotalOrdering.assess(
              logical,
              requiredCollation(root, logical),
              keyedResult,
              parts == null ? List.of() : parts.open(),
              logical.getCluster().getMetadataQuery());
      if (totalOrdering == TotalOrdering.Policy.REQUIRE && !ordering.total()) {
        throw new TotalOrdering.NotTotallyOrderedException(ordering);
      }
    }
    String logicalText = includePlanText ? explain(logical, redactor) : "";

    RelOptPlanner optPlanner = logical.getCluster().getPlanner();
    if (optPlanner instanceof VolcanoPlanner volcano) {
      // Top-down from step 17 (D47). Bottom-up Volcano puts a physical alternative in the RelSubset
      // its traits satisfy and nowhere else, so an index lookup or a merge join whose ordering is
      // not the one a parent inherited is invisible to that parent (ADR 0015 V-M2-6). Top-down asks
      // each physical rel what it can pass down and what it delivers instead, which is what makes
      // ordering-dependent operators findable. Pinned rather than left to a system property,
      // because it changes which alternatives are explored and therefore the golden plans.
      volcano.setTopDownOpt(true);
    }
    if (includePlanText && !search.ruleTraceInstalled) {
      // Once per pipeline, whatever it is re-entered with: the planner's listener is a multicast and
      // a second registration would count every rule twice (D233). It is the searching pipeline's: a
      // statement over several catalogs is searched by a pipeline of this run's own.
      optPlanner.addListener(search.ruleTrace);
      search.ruleTraceInstalled = true;
    }
    search.ruleTrace.reset();

    // The governor, on the same terms and for the same reason (D235). The *slot* is registered once
    // and points at this run's governor; `attach` is what clears the previous run's cancel flag,
    // counts and samples.
    search.governorSlot.set(governor);
    if (governor != null) {
      search.installGovernor(optPlanner);
      if (optPlanner instanceof VolcanoPlanner volcano) {
        governor.attach(volcano, cancelFlag);
      }
    } else {
      // A run with no governor must not inherit the flag a previous run of a retained pipeline
      // raised, or its very first rule match would throw.
      cancelFlag.clearCancel();
    }

    // The root's required traits must include the ordering the query asks for. Without it the
    // sort's RelSet is merged with its input's and Volcano is free to pick the unsorted member —
    // ORDER BY would silently disappear. This mirrors Calcite's own Prepare.getDesiredRootTraitSet.
    RelTraitSet required =
        logical
            .getCluster()
            .traitSet()
            .replace(ChalkConvention.LOCAL)
            .replace(requiredCollation(root, logical))
            .simplify();
    RelNode optimised;
    try {
      optimised = search.planner.transform(programFor(logical), required, logical);
    } catch (RelOptPlanner.CannotPlanException cannotPlan) {
      // The flag was raised before the root held anything to build from, so there is no plan and
      // saying "not enough rules" would be a lie (D235). Everything else this can mean — a query
      // this milestone's rules genuinely cannot plan — is re-thrown untouched.
      if (governor != null && governor.raised()) {
        throw new PlanningAbortedException(governor, cannotPlan);
      }
      throw cannotPlan;
    } finally {
      if (governor != null) {
        governor.detach();
      }
    }

    // The fences over entitled leaves have done the search's work once it has chosen (F288): what is
    // above each runs over the rows the entitlement admitted. Each stays, as the root of a quarantine
    // (F302, design 82): the IR marks the subtree it stood over, and the executor treats a data error
    // raised beneath as making the policy's decision for its row indeterminate.

    // ASOF joins priced again on the final plan's numbers (F198): the search priced each seek once,
    // at estimates that can be far from these, and a plain join chosen on them reads a whole table.
    int seeksAfterSearch = 0;
    if (policy.allowsIndexLookup()) {
      AsOfSeeks.Result seeks = AsOfSeeks.reprice(optimised);
      optimised = seeks.plan();
      seeksAfterSearch = seeks.swapped();
    }

    if (parts != null) {
      optimised = parts.graft(optimised);
      checkAlone(parts.plans(), rowPredicates, throughJoins);
    }

    // What the caller is told (§3.12), computed on the optimised tree before the root projection,
    // because Omit edits the field list that projection is built from.
    ImmutablePairList<Integer, String> fields = root.fields;
    List<chalk.planner.rpc.v1.ReportedDisclosure> disclosures = ImmutableList.of();
    java.util.Set<String> pushed = java.util.Set.of();
    boolean omitDegraded = false;
    if (!entitledLeaves.isEmpty()) {
      // Clauses 2, 3 and 4, on the optimised tree and before the root projection: what is being
      // proved is that the optimiser moved the policy about without losing it (§3.10).
      optimised.getCluster().invalidateMetadataQuery();
      chalk.planner.entitlement.TaintCheck.physical(
          optimised,
          entitledLeaves,
          rowPredicates,
          throughJoins,
          optimised.getCluster().getMetadataQuery(),
          optimised.getCluster().getRexBuilder(),
          rexExecutor());

      chalk.planner.entitlement.RedactionPolicy.Result trimmed =
          chalk.planner.entitlement.RedactionPolicy.apply(
              fields,
              flow,
              stars.widened(validated, fields.size()),
              policyOptions,
              context.shapeOnly());
      fields = trimmed.fields();
      omitDegraded = trimmed.degraded();
      // The sibling disclosure columns, beside the ones that survived Omit and in their order
      // (§3.12, D207). After the trim, so a column the caller never sees takes no sibling with it.
      if (siblings != null) {
        fields =
            chalk.planner.entitlement.DisclosureColumns.extend(
                fields, siblings.at(), siblings.present(), policyOptions.disclosureColumnSuffix());
      }
      disclosures = chalk.planner.entitlement.DisclosureReport.columns(fields.leftList(), flow);
      pushed =
          chalk.planner.entitlement.DisclosureReport.pushedRowPredicates(
              optimised, rowPredicates, throughJoins);
    }

    RelNode physical = rootProject(optimised, fields);

    // The two refusals that can only be made on the *physical* tree: a remote query on the inner
    // side of a nested loop, and a local join that would pull more rows across a boundary than the
    // policy allows (D105, D104). Both name the join and what it would have cost.
    CrossSourceSupport.check(physical, joinPolicy);

    // And the entitlement's own refusal of the same kind (D199): a table whose host declared
    // PUSHDOWN_REQUIRED may not have its row predicate evaluated locally. It is here beside the
    // others because it too is about which alternative cost chose.
    chalk.planner.entitlement.PushdownRequired.check(
        physical,
        rowPredicates,
        throughJoins,
        pushed,
        this::gateFor,
        new chalk.planner.entitlement.PushdownRequired.Exchanges(joinPolicy, this::sourceOfSchema));

    // Last, once every check has read the plan as it was chosen (F534).
    physical = FilteredArguments.guard(physical);

    long t4 = System.nanoTime();
    PlanningState state = planningState(governor);
    // The stage says how the search ended when it did not simply finish, and says nothing extra when
    // it did — so every plan recorded before this existed keeps the stage list it had.
    stages.add(stageForVolcano(state));
    // Named only when it changed the plan, so every plan it leaves alone keeps the stage list it had.
    if (seeksAfterSearch > 0) {
      stages.add(STAGE_ASOF_SEEKS + " " + seeksAfterSearch);
    }
    stages.add(STAGE_ROOT_PROJECT);
    if (parts != null) {
      // The plan is out of it, and it is the largest thing the plan's cluster holds.
      optPlanner.clear();
    }
    return new Result(
        physical,
        parameterRowType,
        logicalDigest,
        logicalText,
        includePlanText ? explainWithCost(physical, redactor) : "",
        search.ruleTrace.rulesFired(),
        ImmutableList.copyOf(stages),
        entitledLeaves,
        explained,
        disclosures,
        pushed,
        required(physical, parts, chalk.planner.entitlement.DisclosureReport::requiredRelations),
        required(physical, parts, chalk.planner.entitlement.DisclosureReport::requiredScalars),
        omitDegraded,
        // What *this* request spent. A narrowing that started from a retained tree did not parse,
        // validate or convert anything, and saying so is the point of measuring at all (D233); what
        // it did do in that half is the entitlement pass, which is charged to `convert` either way.
        narrowedFrom == null ? front.parseMicros() : 0L,
        narrowedFrom == null ? front.validateMicros() : 0L,
        (narrowedFrom == null ? front.convertMicros() : 0L) + passMicros,
        micros(t3, t4),
        state,
        ordering,
        parts == null
            ? ImmutableList.of()
            : parts.plans().stream()
                .map(FilteredArguments::guard)
                .map(chalk.planner.plan.rel.ChalkCatalogPart.class::cast)
                .toList());
  }

  /** The names a plan binds, its catalogs' parts included, which run whether it reads them or not. */
  private static List<String> required(
      RelNode physical,
      @Nullable CatalogParts parts,
      java.util.function.Function<RelNode, List<String>> names) {
    if (parts == null) {
      return names.apply(physical);
    }
    java.util.Set<String> all = new java.util.LinkedHashSet<>(names.apply(physical));
    parts.plans().forEach(part -> all.addAll(names.apply(part)));
    return List.copyOf(all);
  }

  // ------------------------------------------------------------------ a statement over catalogs

  /**
   * This request over bare tables, for {@link CatalogParts}: a planner of its own whose statement
   * knows only names and types, sharing this one's rules, hints and cancel flag. The policy step and
   * the tables a part is dressed in are the real ones.
   */
  PlannerPipeline overBareTables() {
    PlannerPipeline bare =
        new PlannerPipeline(
            new ChalkPlanner(
                config(
                    catalog,
                    policy,
                    conformance,
                    dialect,
                    libraries,
                    true,
                    joinPolicy,
                    catalog.bareSchema(),
                    cancelFlag,
                    parameterHints),
                SqlConfigs.parser(conformance)),
            policy,
            volcanoRules,
            catalog,
            conformance,
            dialect,
            libraries,
            joinPolicy,
            context,
            defaultSchema,
            declaredSchema,
            policyOptions,
            cancelFlag,
            parameterHints);
    bare.statementDatabase(statementDatabase);
    bare.totalOrdering(totalOrdering);
    return bare;
  }

  private void installGovernor(RelOptPlanner optPlanner) {
    if (!governorInstalled) {
      optPlanner.addListener(governorSlot);
      governorInstalled = true;
    }
  }

  /** What may end this run early, for {@link CatalogParts}. */
  chalk.planner.diag.@Nullable PlanningGovernor governor() {
    return governor;
  }

  /** {@code cut} over the real tables of {@code catalogs}. */
  RelNode dressed(RelNode cut, java.util.Set<String> catalogs) {
    org.apache.calcite.schema.SchemaPlus root = defaultSchema;
    while (root.getParentSchema() != null) {
      root = root.getParentSchema();
    }
    return Dressing.of(
        cut,
        new org.apache.calcite.prepare.CalciteCatalogReader(
            org.apache.calcite.jdbc.CalciteSchema.from(root),
            org.apache.calcite.jdbc.CalciteSchema.from(defaultSchema).path(null),
            cut.getCluster().getTypeFactory(),
            SqlConfigs.connectionConfig()),
        catalogs);
  }

  /** The policy step over {@code logical}, or null where no table of any catalog has a policy. */
  chalk.planner.entitlement.EntitlementPass.@Nullable Result policyStep(
      RelNode logical, chalk.planner.entitlement.BoundContext context) {
    if (!catalog.hasEntitlements()) {
      return null;
    }
    return chalk.planner.entitlement.EntitlementPass.apply(
        logical,
        scopes(logical, context),
        policyOptions,
        catalog.descriptor().getAssociationsList(),
        rexExecutor());
  }

  private chalk.planner.entitlement.EntitlementPass.Scopes scopes(
      RelNode logical, chalk.planner.entitlement.BoundContext context) {
    if (catalog.catalogNames().isEmpty()) {
      return chalk.planner.entitlement.EntitlementPass.Scopes.of(
          descriptorConverter(logical, context), context);
    }
    java.util.Map<String, chalk.planner.entitlement.EntitlementPass.Scopes> byCatalog =
        new java.util.HashMap<>();
    List<String> names = catalog.catalogNames();
    for (int i = 0; i < names.size(); i++) {
      chalk.planner.entitlement.BoundContext own =
          context.ofCatalog(names.get(i), i, catalog.contextNames(names.get(i)));
      byCatalog.put(
          names.get(i),
          chalk.planner.entitlement.EntitlementPass.Scopes.of(
              descriptorConverter(logical, own), own));
    }
    return new chalk.planner.entitlement.EntitlementPass.Scopes() {
      @Override
      public chalk.planner.entitlement.DescriptorConverter converter(
          chalk.planner.catalog.ChalkTable table) {
        return byCatalog.get(table.catalogName()).converter(table);
      }

      @Override
      public chalk.planner.entitlement.BoundContext context(
          chalk.planner.catalog.ChalkTable table) {
        return byCatalog.get(table.catalogName()).context(table);
      }
    };
  }

  /** That every value a native query reads is bound, as is checked of a statement over one catalog. */
  void checkNativeQueries(RelNode logical, chalk.planner.entitlement.BoundContext context) {
    if (catalog.hasNativeQueryValues()) {
      NativeQueryCalls.check(logical, context);
    }
  }

  /**
   * One catalog's part, optimised by itself, and in full whatever may end this run early: only a call
   * that went away ends it ({@link chalk.planner.diag.PlanningGovernor.Slot#setPart}).
   *
   * @param open is given what the part leaves open of the rows it answers with, where that was asked
   */
  RelNode planPart(
      RelNode part,
      chalk.planner.diag.@Nullable PlanningGovernor governor,
      List<TotalOrdering.Reason> open)
      throws RelConversionException {
    RelNode logical = AnyValues.rewrite(part);
    try {
      logical = hep(logical);
    } catch (AssertionError e) {
      throw decorrelationFailure(e);
    } catch (RuntimeException e) {
      if (thrownByDecorrelator(e)) {
        throw decorrelatorFault(e);
      }
      throw e;
    }
    WindowSupport.check(logical);
    CorrelateSupport.check(logical);
    RelOptCluster cluster = logical.getCluster();
    cluster.setMetadataProvider(ChalkRelMetadata.SOURCE);
    cluster.invalidateMetadataQuery();
    if (totalOrdering != TotalOrdering.Policy.OFF) {
      // Here and not over the whole statement, where a part is rows of no known origin.
      logical = TotalOrdering.stabilise(logical, cluster.getMetadataQuery());
      cluster.invalidateMetadataQuery();
      open.addAll(TotalOrdering.openRows(logical, cluster.getMetadataQuery()));
    }
    if (cluster.getPlanner() instanceof VolcanoPlanner volcano) {
      volcano.setTopDownOpt(true);
    }
    // A run of a kept pipeline that was ended early leaves the flag up, and this one starts here.
    cancelFlag.clearCancel();
    governorSlot.setPart(governor, cancelFlag);
    if (governor != null) {
      installGovernor(cluster.getPlanner());
    }
    RelNode optimised;
    try {
      optimised =
          planner.transform(
              programFor(logical),
              cluster.traitSet().replace(ChalkConvention.LOCAL).simplify(),
              logical);
    } catch (RelOptPlanner.CannotPlanException cannotPlan) {
      if (governor != null && governor.cancelled()) {
        throw new PlanningAbortedException(governor, cannotPlan);
      }
      throw cannotPlan;
    }
    if (governor != null && governor.cancelled()) {
      throw new PlanningAbortedException(governor, null);
    }
    return policy.allowsIndexLookup() ? AsOfSeeks.reprice(optimised).plan() : optimised;
  }

  /** {@code logical} without its sub-queries and without the columns nothing in it reads. */
  static RelNode trimmed(RelNode logical) {
    RelNode reduced =
        rewrite(
            logical,
            ImmutableList.of(
                chalk.planner.plan.rules.OneValueSubQueryRule.FILTER,
                chalk.planner.plan.rules.OneValueSubQueryRule.PROJECT,
                chalk.planner.plan.rules.OneValueSubQueryRule.JOIN));
    RelBuilder relBuilder = RelFactories.LOGICAL_BUILDER.create(reduced.getCluster(), null);
    if (hasCorrelation(reduced)) {
      reduced = ConstantKeyAggregates.rewrite(reduced, relBuilder);
      reduced = RelDecorrelator.decorrelateQuery(reduced, relBuilder);
    }
    reduced =
        rewrite(
            reduced,
            ImmutableList.of(
                org.apache.calcite.rel.rules.CoreRules.MARK_TO_SEMI_OR_ANTI_JOIN_RULE,
                org.apache.calcite.rel.rules.CoreRules.FILTER_MERGE,
                org.apache.calcite.rel.rules.CoreRules.FILTER_PROJECT_TRANSPOSE,
                org.apache.calcite.rel.rules.CoreRules.PROJECT_MERGE,
                org.apache.calcite.rel.rules.CoreRules.PROJECT_REMOVE));
    return new ChalkFieldTrimmer(relBuilder).trim(reduced);
  }

  /**
   * What is checked of a whole plan, of each catalog's part by itself: it is asked whether or not the
   * rest still reads it, so nothing the rest dropped goes unchecked.
   */
  private void checkAlone(
      List<chalk.planner.plan.rel.ChalkCatalogPart> parts,
      java.util.Map<String, RexNode> rowPredicates,
      List<chalk.planner.entitlement.TaintCheck.ThroughEvidence> throughJoins) {
    for (chalk.planner.plan.rel.ChalkCatalogPart part : parts) {
      part.getCluster().invalidateMetadataQuery();
      chalk.planner.entitlement.TaintCheck.part(
          part,
          rowPredicates,
          throughJoins,
          part.getCluster().getMetadataQuery(),
          part.getCluster().getRexBuilder(),
          rexExecutor());
      CrossSourceSupport.check(part, joinPolicy);
      chalk.planner.entitlement.PushdownRequired.check(
          part,
          rowPredicates,
          throughJoins,
          chalk.planner.entitlement.DisclosureReport.pushedRowPredicates(
              part, rowPredicates, throughJoins),
          this::gateFor,
          new chalk.planner.entitlement.PushdownRequired.Exchanges(
              joinPolicy, this::sourceOfSchema));
    }
  }

  /** What the governor saw, or {@link PlanningState#UNGOVERNED} for a run that had none. */
  private static PlanningState planningState(
      chalk.planner.diag.@Nullable PlanningGovernor governor) {
    if (governor == null) {
      return PlanningState.UNGOVERNED;
    }
    chalk.planner.diag.PlanningGovernor.Termination reason = governor.termination();
    return new PlanningState(
        // A governed run that nothing ended is a run that finished: CONVERGED, with its last sample.
        reason == null ? chalk.planner.diag.PlanningGovernor.Termination.CONVERGED : reason,
        true,
        governor.evaluations(),
        governor.looks(),
        governor.evaluationInterval(),
        governor.runningElapsedNanos(),
        governor.queuedElapsedNanos(),
        governor.slices(),
        governor.firstCost(),
        governor.bestCost(),
        governor.samples());
  }

  /** {@code volcano}, and how the search ended when something ended it early (D235). */
  public static String stageForVolcano(PlanningState state) {
    if (!state.governed()
        || state.termination() == chalk.planner.diag.PlanningGovernor.Termination.CONVERGED) {
      return STAGE_VOLCANO;
    }
    return STAGE_VOLCANO + " " + state.termination().name().toLowerCase(java.util.Locale.ROOT).replace('_', ' ');
  }

  /**
   * A search the governor ended before the root held any complete plan (D235). There is no plan to
   * return and nothing is wrong with the statement; what the caller gets is the reason and the
   * state.
   */
  public static final class PlanningAbortedException extends RuntimeException {
    private static final long serialVersionUID = 1L;

    private final transient PlanningState state;

    PlanningAbortedException(
        chalk.planner.diag.PlanningGovernor governor, @Nullable Throwable cause) {
      super(
          "planning was ended before the optimiser had a complete plan ("
              + String.valueOf(governor.termination())
                  .toLowerCase(java.util.Locale.ROOT)
                  .replace('_', ' ')
              + " after "
              + governor.evaluations()
              + " rule evaluations). Raise the time budget, or prepare without one.",
          cause);
      this.state =
          new PlanningState(
              chalk.planner.diag.PlanningGovernor.Termination.ABORTED,
              true,
              governor.evaluations(),
              governor.looks(),
              governor.evaluationInterval(),
              governor.runningElapsedNanos(),
              governor.queuedElapsedNanos(),
              governor.slices(),
              governor.firstCost(),
              governor.bestCost(),
              governor.samples());
    }

    /** The state, with {@code ABORTED} for its reason and whatever the governor had measured. */
    public PlanningState state() {
      return state;
    }
  }

  /**
   * {@code SqlToRel}, with Calcite's decorrelation failures turned into a message a caller can act
   * on (D67).
   *
   * <p>Both of Calcite 1.42's decorrelators check their own result through {@code Litmus.THROW} —
   * so unconditionally, not under {@code -ea} — and both can produce a tree whose row type differs
   * from the query's by a nullability. Chalk runs the general one (V26), which decorrelates every
   * lateral shape the corpus asks for except a non-{@code COUNT} aggregate on the <em>inner</em>
   * side of a {@code CROSS JOIN LATERAL}: there it widens the measure to nullable over an inner
   * join that cannot produce a NULL, and the first rule that merges the projection back together
   * disagrees with it. That is D67's case, reported as {@code UNSUPPORTED} rather than as an
   * internal error.
   */
  private RelRoot convert(String sql, SqlNode validated)
      throws SqlParseException, ValidationException, RelConversionException {
    RelRoot converted;
    try {
      converted = planner.rel(validated);
    } catch (AssertionError e) {
      throw decorrelationFailure(e);
    } catch (RuntimeException e) {
      throw refusalWithin(e).or(() -> outerAggregate(e)).orElseThrow(() -> e);
    }
    // Before the policy step and the writing of a source's SQL, neither of which knows a NULL type.
    return converted.withRel(UntypedNulls.type(converted.rel));
  }

  /** A refusal of ours, which the converter wraps in an error of its own where the call is within another. */
  private static java.util.Optional<chalk.planner.UnsupportedFeatureException> refusalWithin(
      RuntimeException failure) {
    for (Throwable cause = failure; cause != null; cause = cause.getCause()) {
      if (cause instanceof chalk.planner.UnsupportedFeatureException refusal) {
        return java.util.Optional.of(refusal);
      }
    }
    return java.util.Optional.empty();
  }

  /**
   * An aggregate of an outer query's column inside a sub-query, refused naming it (F312 (d)).
   *
   * <p>SQL evaluates {@code MIN(o.x)} written inside a sub-query over another table in the
   * <em>outer</em> query, per group of it, when {@code o} is the outer query's grouped table: EF Core
   * writes {@code (SELECT COUNT(*) + MIN(o."OrderID") FROM "Employees" …)} for a group's aggregate
   * beside a query of its own. Calcite's converter does not place the aggregate there and fails its
   * own assertion that {@code o.x} is a group expression, which reached the caller as an internal
   * error.
   */
  private static java.util.Optional<chalk.planner.UnsupportedFeatureException> outerAggregate(
      RuntimeException failure) {
    for (Throwable cause = failure; cause != null; cause = cause.getCause()) {
      if (cause instanceof AssertionError
          && String.valueOf(cause.getMessage()).contains("is not a group expr")) {
        return java.util.Optional.of(
            new chalk.planner.UnsupportedFeatureException(
                chalk.planner.ErrorCode.UNSUPPORTED_SQL,
                "an aggregate of an outer query's column inside a sub-query ("
                    + cause.getMessage()
                    + ")",
                "SQL computes such an aggregate in the outer query, per group, and Chalk's converter "
                    + "does not. Compute it in the outer query's own select list and refer to it "
                    + "from there."));
      }
    }
    return java.util.Optional.empty();
  }

  /**
   * The failure, as {@code UNSUPPORTED} naming the shape. The correlate itself is gone by the time
   * this is reached — a decorrelator that rewrote the tree and then failed its own check has
   * already removed it — so the message names the construct and the way out of it rather than the
   * correlation's columns; a correlate that <em>survives</em> is a different path, and
   * {@link CorrelateSupport} names that one exactly.
   */
  private static chalk.planner.UnsupportedFeatureException decorrelationFailure(
      AssertionError failure) {
    String detail = String.valueOf(failure.getMessage());
    int newline = detail.indexOf('\n');
    return new chalk.planner.UnsupportedFeatureException(
        chalk.planner.ErrorCode.UNSUPPORTED_SQL,
        "correlated subquery could not be decorrelated: a LATERAL or correlated sub-query whose "
            + "decorrelated form Calcite cannot re-type ("
            + (newline < 0 ? detail : detail.substring(0, newline))
            + ")",
        "Chalk decorrelates LATERAL and correlated sub-queries into ordinary joins and never "
            + "re-runs the right side per left row. An aggregate "
            + "on the inner side of a CROSS JOIN LATERAL is the shape Calcite 1.42 cannot rewrite; "
            + "LEFT JOIN LATERAL (…) ON TRUE decorrelates cleanly and means the same thing when "
            + "every left row has a match.");
  }

  /** Whether Calcite's decorrelator itself threw, rather than a rule or Chalk's own code. */
  private static boolean thrownByDecorrelator(RuntimeException failure) {
    for (StackTraceElement frame : failure.getStackTrace()) {
      if (frame.getClassName().startsWith("org.apache.calcite.sql2rel.RelDecorrelator")) {
        return true;
      }
    }
    return false;
  }

  /**
   * A fault inside Calcite's decorrelator, refused as the correlated sub-query it could not rewrite
   * (F312 (b)). Top-1 sub-queries nested two deep, the inner one reading a column of each query
   * outside it, end in a {@code NullPointerException} in its value generator
   * ({@code cm.mapCorToCorRel}); that reached the caller as an internal error.
   */
  private static chalk.planner.UnsupportedFeatureException decorrelatorFault(
      RuntimeException failure) {
    return new chalk.planner.UnsupportedFeatureException(
        chalk.planner.ErrorCode.UNSUPPORTED_SQL,
        "correlated subquery could not be decorrelated: Calcite's decorrelator failed on it ("
            + failure.getClass().getSimpleName()
            + ": "
            + failure.getMessage()
            + ")",
        "Chalk decorrelates correlated sub-queries into ordinary joins and never re-runs one per "
            + "row. A sub-query nested inside another that reads columns of both queries outside it "
            + "is a shape Calcite's decorrelator does not rewrite; read the inner one in its own "
            + "sub-query of the outer query instead.");
  }

  /**
   * The unoptimised relational tree: parse, validate, {@code SqlToRel}, and nothing else.
   *
   * <p>This is the tree {@link DistinctStrategy} is asked about, before any rule has run, which is
   * why it is reachable: a test that asserts which strategy a query gets needs the same input the
   * pipeline gives it. One call per pipeline, like {@link #plan}.
   */
  public RelNode logical(String sql)
      throws SqlParseException, ValidationException, RelConversionException {
    return planner
        .rel(
            planner.validate(
                chalk.planner.ir.SqlBodyInliner.inline(planner.parse(sql), catalog.functions())))
        .rel;
  }

  /**
   * What ordering the finished plan must deliver.
   *
   * <p>{@code RelRoot.collation} is fixed before the Hep pre-pass, and the pre-pass can legitimately
   * weaken it: {@code SORT_REMOVE_CONSTANT_KEYS} drops a key the WHERE clause pins to a constant. If
   * the root is still a {@code Sort} its collation is the authority, because it is the one the rest
   * of the tree was rewritten against. Otherwise the pre-pass removed the sort altogether, and what
   * the query asked for is the honest requirement even if satisfying it costs a sort nobody needs.
   *
   * <p>Either way the collation is stated over the unprojected root row, which is the row being
   * optimised — that is the whole point of projecting afterwards (ADR 0014).
   */
  private static RelCollation requiredCollation(RelRoot root, RelNode afterHep) {
    if (root.collation.getFieldCollations().isEmpty()) {
      return RelCollations.EMPTY;
    }
    return afterHep instanceof Sort sort ? sort.getCollation() : root.collation;
  }

  /**
   * The final projection: the SELECT list's columns, in its order, under its names.
   *
   * <p>Two things are being fixed here at once, which is why they share one place (ADR 0014).
   *
   * <ul>
   *   <li><b>Columns the SELECT list drops.</b> {@code ORDER BY volume} over {@code SELECT symbol,
   *       ts} needs {@code volume} in the row the {@code Sort} sees and out of the row the client
   *       gets, so the projection has to come after the sort — and therefore after optimisation,
   *       because the ordering is a required root trait.
   *   <li><b>Names the optimiser threw away.</b> {@code ProjectRemoveRule} compares indexes and
   *       types and not names, so a rename-only {@code Project} is trivial to it and disappears,
   *       leaving the catalog's spelling where the query's should be (ADR 0001 §3). A pure rename
   *       over a {@code Project} is applied in place, because a {@code Project} already defines its
   *       own output row; anything else gets the projection on top, which is what a rename is.
   * </ul>
   *
   * <p>Nothing is added when the indexes are already the identity and the names already agree, which
   * is every corpus query, so no recorded plan changes shape.
   */
  private static RelNode rootProject(RelNode optimised, ImmutablePairList<Integer, String> fields) {
    RelDataType produced = optimised.getRowType();
    boolean refTrivial = Mappings.isIdentity(fields.leftList(), produced.getFieldCount());
    if (refTrivial && fields.rightList().equals(produced.getFieldNames())) {
      return optimised;
    }

    RelDataTypeFactory typeFactory = optimised.getCluster().getTypeFactory();
    List<RelDataType> types = new ArrayList<>(fields.size());
    for (int index : fields.leftList()) {
      types.add(produced.getFieldList().get(index).getType());
    }

    // A row type's field names have to be distinct — Calcite's Project asserts it, and a client
    // reading columns by name could not tell two `symbol`s apart anyway. `SELECT s.symbol, t.symbol`
    // is legal SQL and only becomes writable once there are joins, so the second one is renamed the
    // way Calcite renames its own duplicates: `symbol0`. Nothing changes when the names are already
    // distinct, which is every query without a join (ADR 0016).
    List<String> names = SqlValidatorUtil.uniquify(fields.rightList(), /* caseSensitive= */ true);
    RelDataType rowType = typeFactory.createStructType(types, names);

    if (refTrivial && optimised instanceof ChalkProject project) {
      return project.copy(
          project.getTraitSet(), project.getInput(), project.getProjects(), rowType);
    }

    RexBuilder rexBuilder = optimised.getCluster().getRexBuilder();
    List<RexNode> projects = new ArrayList<>(fields.size());
    for (int index : fields.leftList()) {
      projects.add(rexBuilder.makeInputRef(optimised, index));
    }
    return ChalkProject.create(optimised, projects, rowType);
  }

  /**
   * The Hep pre-pass: deterministic, bottom-up, in the order {@link RuleSets#hep} lists.
   *
   * <p>Which list depends on one property of the query: whether its {@code DISTINCT} aggregates are
   * small enough for the executor's native single pass or big enough to be worth a join (D54). The
   * choice is made here, on the tree as it arrives, because it decides whether an expansion rule
   * runs at all rather than which of two rewrites wins.
   *
   * <p>What a join's sides make of each other is inferred once those rules have finished, and not by
   * one of them: {@link InferredPredicates} says why, and {@link #orderJoins} is the same argument
   * about a different pair (F66).
   */
  private static RelNode hep(RelNode rel) {
    HepProgramBuilder builder = new HepProgramBuilder();
    builder.addMatchOrder(HepMatchOrder.BOTTOM_UP);
    builder.addRuleCollection(RuleSets.hep(DistinctStrategy.of(rel)));
    HepProgram program = builder.build();

    HepPlanner hepPlanner = new HepPlanner(program);
    chalk.planner.diag.HepTransformations.attach(hepPlanner);
    hepPlanner.setRoot(LiteralLists.gather(rel));
    RelNode reduced = InferredPredicates.infer(hepPlanner.findBestExp());

    RelBuilder relBuilder = RelFactories.LOGICAL_BUILDER.create(reduced.getCluster(), null);

    // Decorrelate whatever the subquery rules turned into a Correlate. From step 17 this is what
    // makes IN / EXISTS / scalar sub-queries into joins the optimiser can cost; before that it
    // existed so a correlated subquery produced a clear UNSUPPORTED rather than a Volcano failure.
    //
    // Only when there is something to do. `RelDecorrelator.decorrelateQuery` runs its
    // remove-correlation rules unconditionally, and on a tree the general decorrelator has already
    // rewritten (V26) those rules can change a column's nullability and then fail Hep's own
    // type check — which is a failure about nothing, since there is no correlation left.
    if (hasCorrelation(reduced)) {
      // F309: an aggregate grouping by constants over a sub-query that holds its own correlation
      // loses its emptiness in the decorrelator, so it goes in as a fetch of the first row instead.
      reduced = ConstantKeyAggregates.rewrite(reduced, relBuilder);
      reduced = RelDecorrelator.decorrelateQuery(reduced, relBuilder);
    }

    // What decorrelation just produced: LEFT MARK joins to turn into semi/anti joins, and the
    // filters and projects that follow from doing so.
    reduced = rewrite(reduced, RuleSets.afterDecorrelation());
    reduced = rewrite(reduced, RuleSets.decidedSortKeys());

    // F311: the decorrelator writes a correlated `ORDER BY … FETCH FIRST n` as a filter on
    // ROW_NUMBER, a window function in a projection it builds after the pre-pass's window rule has
    // run. Unconverted, it reaches RexToIr as an expression and is refused; a sub-query standing
    // alone in a select list escaped only because nothing else merged into its projection.
    if (containsOver(reduced)) {
      reduced = rewrite(reduced, RuleSets.windows());
    }

    // Before the trimmer, which fails over a projection of no columns.
    reduced = WindowsOverNothing.rewrite(reduced);

    // Too many joins for Volcano to enumerate: fix an order heuristically first (D44).
    reduced = orderJoins(reduced);

    // Trim columns nothing reads. This is also what puts a Project directly above each scan, which
    // is what ChalkProjectScanRule needs in order to prune the scan itself. Chalk's own trimmer,
    // because Calcite's keeps every column that defines an input's collation and for a catalog that
    // declares one that is every table's ordering key in every scan (F114).
    reduced = new ChalkFieldTrimmer(relBuilder).trim(reduced);

    // Last, so that nothing above can put one back: LITERAL_AGG written as the projected literal it
    // means (F71). The sub-query rules of `RuleSets.hep` are the only thing in the pipeline that
    // emits it, and this runs after every phase of them and after the trim; Volcano's pinned list
    // and the pushdown rules carry no rule that produces one, so what reaches `RelToIr` — and what
    // the taint check, the cross-source check and the pushdown check all read — is free of it.
    return LiteralAggregates.rewrite(reduced);
  }

  /**
   * The descriptor converter for this request (§3.2): a catalog reader, a validator and a
   * {@code SqlToRelConverter} over the query's own cluster, so every expression the pass drops onto
   * a leaf indexes that leaf's row type.
   */
  private chalk.planner.entitlement.DescriptorConverter descriptorConverter(
      RelNode logical, chalk.planner.entitlement.BoundContext context) {
    return new chalk.planner.entitlement.DescriptorConverter(
        logical.getCluster(),
        // The declared catalog: a mask is evaluated over the leaf's raw row (§1), and the scan
        // beneath the leaf reads exactly that row, so every RexInputRef the descriptor yields must
        // be typed by the column the source stores and not by the disclosed one above it (F58).
        declaredSchema,
        ChalkOperatorTable.instance(libraries, catalog.functions()),
        SqlConfigs.validator(conformance),
        // ChalkQL's own quoting, whatever the statement is written in: a policy is the host's text.
        SqlConfigs.parser(conformance),
        SqlConfigs.sqlToRel(),
        SqlConfigs.connectionConfig(),
        context);
  }

  /**
   * The folder the pass simplifies with. The same wrapper the framework config installs (V32): a
   * client-bodied user function in a mask must not be handed to Calcite's compiler, which would try
   * to compile it and fail over something there is nothing here to evaluate anyway.
   */
  private static org.apache.calcite.rex.RexExecutor rexExecutor() {
    return new ChalkRexExecutor(RexUtil.EXECUTOR);
  }

  /** The catalog's entitled tables, as the star policy asks about them by name (§3.11). */
  private chalk.planner.entitlement.StarProvenance.EntitledNames entitledNames() {
    return new chalk.planner.entitlement.StarProvenance.EntitledNames() {
      @Override
      public String entitledTable(org.apache.calcite.sql.SqlIdentifier identifier) {
        return entitled(identifier, false);
      }

      @Override
      public String entitledCall(org.apache.calcite.sql.SqlIdentifier function) {
        return entitled(function, true);
      }

      private String entitled(org.apache.calcite.sql.SqlIdentifier identifier, boolean called) {
        List<String> names = identifier.names;
        String table = names.get(names.size() - 1);
        for (chalk.ir.v1.Schema schema : catalog.descriptor().getSchemasList()) {
          for (chalk.ir.v1.Table declared : schema.getTablesList()) {
            if (declared.hasEntitlement()
                && declared.getName().equalsIgnoreCase(table)
                && (!called || declared.getNativeQuery().getParametersCount() > 0)) {
              return schema.getName() + "." + declared.getName();
            }
          }
        }
        return null;
      }

      @Override
      public boolean any() {
        return catalog.hasEntitlements();
      }
    };
  }

  /** Which Volcano program this tree gets: the one that reorders joins, or the one that does not. */
  private static int programFor(RelNode logical) {
    return JoinOrdering.needsHeuristicOrdering(logical)
        ? PROGRAM_FIXED_JOIN_ORDER
        : PROGRAM_ENUMERATE_JOINS;
  }

  /**
   * The heuristic join-ordering pass (D44). Above {@link JoinOrdering#VOLCANO_MAX_JOINS} joins,
   * {@code JOIN_COMMUTE} and {@code JOIN_ASSOCIATE} would explore a space that grows factorially, so
   * the joins are collapsed into a {@code MultiJoin} and {@code LoptOptimizeJoinRule} picks a
   * left-deep order from the M2 statistics before Volcano ever sees them.
   *
   * <p>Below the threshold this does nothing at all, which keeps every M1 and M2 plan and every
   * small join query on the exhaustive path.
   */
  private static RelNode orderJoins(RelNode rel) {
    if (!JoinOrdering.needsHeuristicOrdering(rel)) {
      return rel;
    }

    // One phase per rule, not one collection of them: JOIN_TO_MULTI_JOIN and MULTI_JOIN_OPTIMIZE
    // are inverses, and in a single Hep collection they undo each other forever — TPC-H Q5 never
    // finished planning. A HepProgram's phases run to fixpoint in order, so collapsing finishes
    // before optimising starts and the collapsing rule is gone by then.
    HepProgramBuilder builder = new HepProgramBuilder();
    builder.addMatchOrder(HepMatchOrder.BOTTOM_UP);
    for (RelOptRule rule : RuleSets.joinOrdering()) {
      builder.addRuleInstance(rule);
    }

    return JoinOrdering.order(rel, joins -> {
      HepPlanner planner = new HepPlanner(builder.build());
      chalk.planner.diag.HepTransformations.attach(planner);
      planner.setRoot(joins);
      return planner.findBestExp();
    });
  }

  /** Whether anything under {@code rel} is still correlated. */
  private static boolean containsOver(RelNode rel) {
    if (rel instanceof org.apache.calcite.rel.core.Project project
        && org.apache.calcite.rex.RexOver.containsOver(project.getProjects(), null)) {
      return true;
    }
    for (RelNode input : rel.getInputs()) {
      if (containsOver(input)) {
        return true;
      }
    }
    return false;
  }

  private static boolean hasCorrelation(RelNode rel) {
    if (rel instanceof Correlate || !rel.getVariablesSet().isEmpty()) {
      return true;
    }

    for (RelNode input : rel.getInputs()) {
      if (hasCorrelation(input)) {
        return true;
      }
    }

    return false;
  }

  /** One deterministic bottom-up Hep pass over {@code rules}. */
  private static RelNode rewrite(RelNode rel, List<RelOptRule> rules) {
    HepProgramBuilder builder = new HepProgramBuilder();
    builder.addMatchOrder(HepMatchOrder.BOTTOM_UP);
    builder.addRuleCollection(rules);
    HepPlanner planner = new HepPlanner(builder.build());
    chalk.planner.diag.HepTransformations.attach(planner);
    planner.setRoot(rel);
    return planner.findBestExp();
  }

  /** {@code RelOptUtil.dumpPlan} with attributes, for diagnostics only. */
  public static String explain(RelNode rel) {
    return explain(rel, null);
  }

  /**
   * The same, with this statement's literals as pseudonyms when a redaction asked for it (D262).
   * A null redactor is {@code RelOptUtil.dumpPlan} itself, byte for byte, which is what the corpus
   * goldens are recorded through.
   */
  public static String explain(RelNode rel, chalk.planner.redact.@Nullable PlanTextRedactor redactor) {
    return redactor == null
        ? RelOptUtil.dumpPlan("", rel, SqlExplainFormat.TEXT, SqlExplainLevel.EXPPLAN_ATTRIBUTES)
        : redactor.explain(rel, SqlExplainLevel.EXPPLAN_ATTRIBUTES);
  }

  /**
   * The same with the estimates: {@code ALL_ATTRIBUTES} prints each node's row count and cumulative
   * cost, and it is the level at which a {@code ChalkFilter} and a {@code ChalkIndexLookup} add
   * their {@code sel=} item — so a reader can see both what the planner thought a predicate would
   * select and whether it measured that or guessed it ({@code 11-m2-index-support.md} §4).
   */
  public static String explainWithCost(RelNode rel) {
    return explainWithCost(rel, null);
  }

  /** The same, redacted (D262); a null redactor is the plain rendering, byte for byte. */
  public static String explainWithCost(
      RelNode rel, chalk.planner.redact.@Nullable PlanTextRedactor redactor) {
    return redactor == null
        ? RelOptUtil.dumpPlan("", rel, SqlExplainFormat.TEXT, SqlExplainLevel.ALL_ATTRIBUTES)
        : redactor.explain(rel, SqlExplainLevel.ALL_ATTRIBUTES);
  }

  @SuppressWarnings({"rawtypes", "unchecked"})
  private static List<RelTraitDef> traitDefs() {
    return (List) ImmutableList.of(ConventionTraitDef.INSTANCE, RelCollationTraitDef.INSTANCE);
  }

  private static long micros(long from, long to) {
    return (to - from) / 1_000L;
  }

  /**
   * Lets go of the optimiser's search space, keeping the converted tree and the cluster that owns it
   * (D233).
   *
   * <p>A retained pipeline would otherwise hold the whole {@code RelSet} graph of the last plan it
   * produced, which is by far the largest thing in it and is of no use to a narrowing: the next run
   * through this pipeline clears the planner before it adds its rules anyway, which is exactly what
   * this does early. What a narrowing needs is the tree and the type factory that interned its row
   * types, and those stay.
   */
  public void releaseSearchSpace(Front front) {
    RelOptPlanner optPlanner = front.root().rel.getCluster().getPlanner();
    optPlanner.clear();
    front.root().rel.getCluster().invalidateMetadataQuery();
  }

  @Override
  public void close() {
    planner.close();
  }
}
