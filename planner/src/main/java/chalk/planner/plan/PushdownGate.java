package chalk.planner.plan;

import chalk.ir.v1.AggregateFunctionId;
import chalk.ir.v1.DecimalPushdown;
import chalk.ir.v1.DialectProfile;
import chalk.ir.v1.FunctionId;
import chalk.ir.v1.NullCollation;
import chalk.ir.v1.PredicateShape;
import chalk.ir.v1.QueryLanguage;
import chalk.ir.v1.SourceCapabilities;
import chalk.ir.v1.StringCollation;
import chalk.planner.ir.FunctionMapping;
import chalk.planner.rpc.v1.DisabledCapability;
import java.util.EnumSet;
import java.util.List;
import java.util.Set;
import org.apache.calcite.rel.RelCollation;
import org.apache.calcite.rel.RelFieldCollation;
import org.apache.calcite.rel.core.AggregateCall;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexDynamicParam;
import org.apache.calcite.rex.RexInputRef;
import org.apache.calcite.rex.RexLiteral;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.util.Sarg;

/**
 * The one place that answers "may this be pushed into that source?" (D82, D89). Every rule in {@link
 * chalk.planner.plan.rules.PushdownRules} asks this and nothing else, so a third-party adapter never
 * touches the planner and the drift rules cannot be forgotten in one rule and remembered in another.
 *
 * <p>Two kinds of answer live here and they are deliberately not mixed:
 *
 * <ul>
 *   <li><b>What the descriptor allows.</b> Nothing undeclared is pushed. An empty descriptor pushes
 *       nothing at all, which is every source's default. {@code supports_case} is the one field
 *       whose absence means <em>yes</em> (D273, {@link #supportsCase}), and it is not an exception
 *       to the sentence above: a conditional needs a projection or a predicate to live in, and both
 *       of those still have to be declared before anything is pushed at all.
 *   <li><b>What the semantics allow, whatever the descriptor claims (D89).</b> String equality,
 *       {@code LIKE}, string ranges, string {@code ORDER BY} and {@code DISTINCT}/{@code GROUP BY}
 *       over strings only under a binary collation; a sort only when the source honours the plan's
 *       null placement; a comparison only when the source's precision does not truncate either side;
 *       never a {@code CURRENT_*} or any function whose value depends on where it runs; an
 *       approximation only where the profile permits it. These are refusals the descriptor cannot
 *       override, because getting them wrong is a wrong answer rather than a slow one.
 * </ul>
 */
public final class PushdownGate {
  private final SourceCapabilities capabilities;
  private final DialectProfile profile;
  private final Set<DisabledCapability> disabled;
  private final Set<PredicateShape> shapes;
  private final Set<FunctionId> pushableFunctions;
  private final Set<FunctionId> unsupportedFunctions;
  private final Set<AggregateFunctionId> pushableAggregates;

  /** The schema whose source this gate speaks for; a native function belongs to exactly one (D78). */
  private final String schemaName;

  /** Lower-cased {@code native_functions}, the names this source runs itself. */
  private final Set<String> nativeFunctions;

  /** Whether this profile's dialect writes an {@code OFFSET} (F121); measured on first use. */
  private @org.checkerframework.checker.nullness.qual.Nullable Boolean rendersOffset;

  /** Whether the source's own DECIMAL arithmetic is accepted here, where its digits differ from Chalk's. */
  private final boolean sourcesOwnDecimals;

  /**
   * The gate everything outside an aggregate is asked, when this one speaks for an aggregate's arguments;
   * otherwise null.
   */
  private final @org.checkerframework.checker.nullness.qual.Nullable PushdownGate outside;

  /** This profile's dialect, built on first use: building one resolves a product reflectively. */
  private org.apache.calcite.sql.@org.checkerframework.checker.nullness.qual.Nullable SqlDialect dialect;

  public PushdownGate(
      SourceCapabilities capabilities, DialectProfile profile, Set<DisabledCapability> disabled) {
    this(capabilities, profile, disabled, "");
  }

  public PushdownGate(
      SourceCapabilities capabilities,
      DialectProfile profile,
      Set<DisabledCapability> disabled,
      String schemaName) {
    this.capabilities = capabilities;
    this.profile = profile;
    this.schemaName = schemaName;
    this.nativeFunctions = new java.util.HashSet<>();
    for (String name : capabilities.getNativeFunctionsList()) {
      this.nativeFunctions.add(name.toLowerCase(java.util.Locale.ROOT));
    }
    this.disabled = disabled.isEmpty() ? EnumSet.noneOf(DisabledCapability.class) : EnumSet.copyOf(disabled);
    this.shapes = setOf(capabilities.getPushablePredicatesList(), PredicateShape.class);
    this.pushableFunctions = setOf(capabilities.getPushableFunctionsList(), FunctionId.class);
    this.unsupportedFunctions = setOf(capabilities.getUnsupportedFunctionsList(), FunctionId.class);
    this.pushableAggregates =
        setOf(capabilities.getPushableAggregatesList(), AggregateFunctionId.class);
    this.sourcesOwnDecimals = profile.getDecimalPushdown() == DecimalPushdown.DECIMAL_PUSHDOWN_ALL;
    this.outside = null;
  }

  /** The gate for what an aggregate reads, over the one for everything else. */
  private PushdownGate(PushdownGate outside) {
    this.capabilities = outside.capabilities;
    this.profile = outside.profile;
    this.schemaName = outside.schemaName;
    this.nativeFunctions = outside.nativeFunctions;
    this.disabled = outside.disabled;
    this.shapes = outside.shapes;
    this.pushableFunctions = outside.pushableFunctions;
    this.unsupportedFunctions = outside.unsupportedFunctions;
    this.pushableAggregates = outside.pushableAggregates;
    this.sourcesOwnDecimals = true;
    this.outside = outside;
  }

  /**
   * The gate an aggregate's arguments are asked, where the host accepts the source's own DECIMAL
   * arithmetic in an aggregate and nowhere else, which is the default; otherwise null, and this gate
   * answers for them too. It differs in one thing: arithmetic whose digits the source answers otherwise is
   * pushable, wherever nothing but the digits of a number can come of it. A condition, an integer or a text
   * made from such a number is asked of this gate, since there a digit decides more than a digit.
   */
  public @org.checkerframework.checker.nullness.qual.Nullable PushdownGate insideAggregates() {
    return switch (profile.getDecimalPushdown()) {
      case DECIMAL_PUSHDOWN_UNSPECIFIED, DECIMAL_PUSHDOWN_AGGREGATES ->
          capabilities.getQueryLanguage() == QueryLanguage.QUERY_LANGUAGE_SQL ? new PushdownGate(this) : null;
      default -> null;
    };
  }

  private static <E extends Enum<E>> Set<E> setOf(List<E> values, Class<E> type) {
    Set<E> set = EnumSet.noneOf(type);
    set.addAll(values);
    return set;
  }

  public SourceCapabilities capabilities() {
    return capabilities;
  }

  public DialectProfile profile() {
    return profile;
  }

  private boolean off(DisabledCapability capability) {
    return disabled.contains(capability);
  }

  // ---------------------------------------------------------------- predicates

  /** Whether a whole {@code WHERE} may be pushed: every conjunct's shape and every expression. */
  public boolean canPushFilter(RexNode condition) {
    return !off(DisabledCapability.DISABLED_CAPABILITY_FILTER) && predicate(condition);
  }

  private boolean predicate(RexNode node) {
    if (RowComparisons.is(node)) {
      // F363, D390: sent as written where the dialect compares rows as ChalkQL does, and only if
      // the source would take each comparison of values the row comparison stands for.
      return comparesRows()
          && shapes.contains(PredicateShape.PREDICATE_SHAPE_RANGE)
          && predicate(RowComparisons.expandForCheck((RexCall) node));
    }
    if (emptyStringIsNull() && answeredByParameters(node)) {
      // F443: SourceSql sends the answer, a placeholder ChalkQL computes, compared with 1.
      return shapes.contains(PredicateShape.PREDICATE_SHAPE_EQ) && supportsParameters();
    }
    return switch (node.getKind()) {
      case AND -> shapes.contains(PredicateShape.PREDICATE_SHAPE_AND) && allPredicates(node);
      case OR -> shapes.contains(PredicateShape.PREDICATE_SHAPE_OR) && allPredicates(node);
      case NOT -> shapes.contains(PredicateShape.PREDICATE_SHAPE_NOT) && allPredicates(node);
      case EQUALS, NOT_EQUALS ->
          shapes.contains(PredicateShape.PREDICATE_SHAPE_EQ) && comparison((RexCall) node);
      case LESS_THAN, LESS_THAN_OR_EQUAL, GREATER_THAN, GREATER_THAN_OR_EQUAL ->
          shapes.contains(PredicateShape.PREDICATE_SHAPE_RANGE) && comparison((RexCall) node);
      case IS_NULL, IS_NOT_NULL ->
          shapes.contains(PredicateShape.PREDICATE_SHAPE_IS_NULL) && allPushable(node);
      case CASE -> conditionalCondition((RexCall) node);
      case IS_TRUE, IS_NOT_TRUE, IS_FALSE, IS_NOT_FALSE -> truthTest((RexCall) node);
      case IN -> inList(node);
      case SEARCH -> search((RexCall) node);
      case LIKE -> like((RexCall) node);
      case INPUT_REF -> true;
      case LITERAL -> true;
      default -> ChalkKeySet.is(node) ? keySet(node) : booleanFunction(node);
    };
  }

  /**
   * A conditional whose answer is itself the condition (F361). Calcite makes one of a comparison with
   * a {@code CASE}: {@code CASE WHEN x < TRUNCATE(x) THEN TRUNCATE(x) - 1 ELSE TRUNCATE(x) END = k}
   * becomes {@code CASE WHEN x < TRUNCATE(x) THEN TRUNCATE(x) - 1 = k ELSE TRUNCATE(x) = k END}.
   * Every operand is a condition and is judged as one. The conditional is sent where the source
   * evaluates a {@code CASE} and its dialect is measured to take one as a condition
   * ({@link SourceDialects#takesAConditionalAsACondition}): SQL Server, for one, has no boolean value
   * for a {@code CASE} to answer, whatever a profile says, and refuses the statement.
   */
  private boolean conditionalCondition(RexCall call) {
    return supportsCase() && measuredOrNotSql(SourceDialects.takesAConditionalAsACondition(dialect()))
        && allPredicates(call);
  }

  /**
   * {@code IS [NOT] TRUE} and {@code IS [NOT] FALSE} (F361), which Calcite makes of a conditional
   * that answers a constant: {@code CASE WHEN x < 1 THEN 1 ELSE 2 END = 2} becomes
   * {@code (x < 1) IS NOT TRUE}, true where {@code x} is NULL. Sent where the dialect is measured to
   * spell and answer it ({@link SourceDialects#testsTruthAsChalkDoes}), and its operand is a
   * condition the source takes.
   */
  private boolean truthTest(RexCall call) {
    return measuredOrNotSql(SourceDialects.testsTruthAsChalkDoes(dialect())) && allPredicates(call);
  }

  /**
   * Whether this source is sent a comparison of two rows as written, {@code (ts, id) > (?, ?)}
   * (F363, D390): a SQL source whose dialect is measured to answer it as ChalkQL does
   * ({@link SourceDialects#comparesRowsAsChalkDoes}). Any other source is sent the comparisons of
   * values it stands for ({@link RowComparisons#expand}), and a source sent a plan is too: another
   * executor need not know ChalkQL's row comparison.
   */
  public boolean comparesRows() {
    return capabilities.getQueryLanguage() == QueryLanguage.QUERY_LANGUAGE_SQL
        && SourceDialects.comparesRowsAsChalkDoes(dialect());
  }

  /** A dialect's measured answer, asked only of a source that is sent SQL; a plan has no spelling. */
  private boolean measuredOrNotSql(boolean measured) {
    return capabilities.getQueryLanguage() != QueryLanguage.QUERY_LANGUAGE_SQL || measured;
  }

  /**
   * A function whose answer is itself the condition (F323): {@code WHERE STARTS_WITH(s, 'ab')}, or
   * a host's native function that answers a boolean. There is no predicate shape for one, and it
   * needs none: what a source declares for it is the function, and on that declaration alone the
   * same call is sent inside a comparison or in a select list. So it is asked exactly what it is
   * asked there, by {@link #pushable}.
   *
   * <p>Until F323 such a condition fell through to the end of {@link #predicate} and stayed in
   * Chalk, and a native one was refused outright, since nothing in Chalk can call it. A rule
   * condition's guard (F302) is not a function a source declares and is left as it was.
   */
  private boolean booleanFunction(RexNode node) {
    return node instanceof RexCall call
        && call.getOperator() instanceof org.apache.calcite.sql.SqlFunction
        && call.getOperator() != ChalkOperatorTable.GUARDED
        && call.getType().getSqlTypeName() == SqlTypeName.BOOLEAN
        && pushable(call);
  }

  /**
   * A lookup join's key set (M5). Judged as the {@code IN} list it is: the shape must be declared,
   * the ceiling must be non-zero — that ceiling is what sizes a call — and the key column must not
   * be a string the source compares differently from Chalk. The {@code VALUES} spelling additionally
   * needs {@code supports_values_join}, because shipping rows is a different claim from accepting a
   * list of literals, and a <em>composite</em> key set needs
   * {@code supports_row_value_in_list} for the same reason (F50): {@code (a, b) IN ((?, ?), …)} is
   * not a spelling every engine parses, and one that does not would answer a syntax error rather
   * than a wrong number of rows.
   */
  private boolean keySet(RexNode node) {
    if (off(DisabledCapability.DISABLED_CAPABILITY_IN_LIST)
        || !shapes.contains(PredicateShape.PREDICATE_SHAPE_IN)
        || capabilities.getMaxInList() <= 0) {
      return false;
    }
    RexCall call = (RexCall) node;
    if (ChalkKeySet.isRows(call) && !capabilities.getSupportsValuesJoin()) {
      return false;
    }
    if (ChalkKeySet.columns(call) > 1 && !capabilities.getSupportsRowValueInList()) {
      return false;
    }
    return allPushable(call) && !comparesStrings(call, true);
  }

  /**
   * Whether this source accepts a row-constructor {@code IN} list, and therefore a key set over
   * more than one column (F50).
   */
  public boolean supportsRowValueInList() {
    return !off(DisabledCapability.DISABLED_CAPABILITY_IN_LIST)
        && capabilities.getSupportsRowValueInList();
  }

  // ---------------------------------------------------------------- naming a shape (F46)

  /**
   * The {@link PredicateShape} this predicate needs and this source does not declare — the host's
   * own vocabulary for what a refusal is about (F46).
   *
   * <p>{@code UNSPECIFIED} when every shape the predicate is made of <em>is</em> declared, and what
   * stopped it was something else: a list longer than {@code max_in_list}, a string column under a
   * collation the source does not share, an expression the source cannot spell. A caller that
   * cannot name a missing shape should say so rather than guess.
   *
   * <p>Depth first, and the first one found: a predicate that needs two undeclared shapes needs both,
   * and naming one of them is what a message can usefully say.
   */
  public PredicateShape missingShape(RexNode node) {
    PredicateShape shape = shapeOf(node);
    if (shape != PredicateShape.PREDICATE_SHAPE_UNSPECIFIED && !declares(shape)) {
      return shape;
    }
    if (node instanceof RexCall call) {
      for (RexNode operand : call.getOperands()) {
        PredicateShape inner = missingShape(operand);
        if (inner != PredicateShape.PREDICATE_SHAPE_UNSPECIFIED) {
          return inner;
        }
      }
    }
    return PredicateShape.PREDICATE_SHAPE_UNSPECIFIED;
  }

  /**
   * The shape the gate judges this node as, whether or not the source declares it: the same reading
   * {@link #predicate} makes, written once so a message and a decision cannot drift apart.
   *
   * <p>A {@code SEARCH} is judged as what it stands for, as {@link #search} judges it: one point is
   * an {@code EQ}, several are an {@code IN}, and a range is a {@code RANGE}.
   */
  public PredicateShape shapeOf(RexNode node) {
    if (RowComparisons.is(node)) {
      return PredicateShape.PREDICATE_SHAPE_RANGE;
    }
    return switch (node.getKind()) {
      case AND -> PredicateShape.PREDICATE_SHAPE_AND;
      case OR -> PredicateShape.PREDICATE_SHAPE_OR;
      case NOT -> PredicateShape.PREDICATE_SHAPE_NOT;
      case EQUALS, NOT_EQUALS -> PredicateShape.PREDICATE_SHAPE_EQ;
      case LESS_THAN, LESS_THAN_OR_EQUAL, GREATER_THAN, GREATER_THAN_OR_EQUAL ->
          PredicateShape.PREDICATE_SHAPE_RANGE;
      case IS_NULL, IS_NOT_NULL -> PredicateShape.PREDICATE_SHAPE_IS_NULL;
      case IN -> PredicateShape.PREDICATE_SHAPE_IN;
      case SEARCH -> sargShape((RexCall) node);
      case LIKE -> likeShape((RexCall) node);
      default ->
          ChalkKeySet.is(node)
              ? PredicateShape.PREDICATE_SHAPE_IN
              : PredicateShape.PREDICATE_SHAPE_UNSPECIFIED;
    };
  }

  private PredicateShape sargShape(RexCall call) {
    if (!(call.getOperands().get(1) instanceof RexLiteral literal)) {
      return PredicateShape.PREDICATE_SHAPE_UNSPECIFIED;
    }
    Sarg<?> sarg = literal.getValueAs(Sarg.class);
    if (sarg == null || sarg.isNone() || sarg.isAll()) {
      return PredicateShape.PREDICATE_SHAPE_UNSPECIFIED;
    }
    if (!sarg.isPoints()) {
      return PredicateShape.PREDICATE_SHAPE_RANGE;
    }
    return sarg.pointCount == 1
        ? PredicateShape.PREDICATE_SHAPE_EQ
        : PredicateShape.PREDICATE_SHAPE_IN;
  }

  private PredicateShape likeShape(RexCall call) {
    if (!isLike(call)) {
      return PredicateShape.PREDICATE_SHAPE_UNSPECIFIED;
    }
    return isPrefixLike(call)
        ? PredicateShape.PREDICATE_SHAPE_LIKE_PREFIX
        : PredicateShape.PREDICATE_SHAPE_LIKE;
  }

  /**
   * Whether the source takes this shape at all. {@code IN} is the one with a second half: a source
   * that declares the shape and a ceiling of zero takes no list, and a request may turn it off.
   */
  private boolean declares(PredicateShape shape) {
    if (shape == PredicateShape.PREDICATE_SHAPE_IN) {
      return maxInList() > 0;
    }
    if (shape == PredicateShape.PREDICATE_SHAPE_LIKE_PREFIX) {
      return shapes.contains(PredicateShape.PREDICATE_SHAPE_LIKE_PREFIX)
          || shapes.contains(PredicateShape.PREDICATE_SHAPE_LIKE);
    }
    return shapes.contains(shape);
  }

  /** The longest {@code IN} list this source accepts. Zero means none is ever pushed. */
  public int maxInList() {
    return off(DisabledCapability.DISABLED_CAPABILITY_IN_LIST)
            || !shapes.contains(PredicateShape.PREDICATE_SHAPE_IN)
        ? 0
        : capabilities.getMaxInList();
  }

  /** Whether the source can join a pushed query against inline rows (M5, JOIN_STRATEGY_BROADCAST). */
  public boolean supportsValuesJoin() {
    return !off(DisabledCapability.DISABLED_CAPABILITY_IN_LIST)
        && capabilities.getSupportsValuesJoin();
  }

  private boolean allPredicates(RexNode node) {
    for (RexNode operand : ((RexCall) node).getOperands()) {
      if (!predicate(operand)) {
        return false;
      }
    }
    return true;
  }

  /**
   * An {@code IN} list is pushed when the shape is declared, the list fits {@code max_in_list}, and
   * every member is pushable. A zero ceiling means no list is ever pushed.
   */
  private boolean inList(RexNode node) {
    if (off(DisabledCapability.DISABLED_CAPABILITY_IN_LIST)
        || !shapes.contains(PredicateShape.PREDICATE_SHAPE_IN)) {
      return false;
    }
    RexCall call = (RexCall) node;
    int members = call.getOperands().size() - 1;
    int ceiling = capabilities.getMaxInList();
    if (ceiling <= 0 || members > ceiling) {
      return false;
    }
    return allPushable(node) && !comparesStrings(call, true);
  }

  /**
   * A {@code SEARCH} — Calcite's compacted form for {@code BETWEEN}, {@code IN} and any run of
   * comparisons on one column. It is judged as the shapes it stands for, because that is what the
   * source will actually be asked to evaluate: {@code RelToSqlConverter} unparses a points-Sarg as
   * an {@code IN} list and a range-Sarg as comparisons, and {@code RexToIr} expands it the same way
   * for {@code pushed_plan}.
   */
  private boolean search(RexCall call) {
    RexNode operand = call.getOperands().get(0);
    if (!pushable(operand) || truncates(operand.getType())) {
      return false;
    }
    if (!(call.getOperands().get(1) instanceof RexLiteral literal)) {
      return false;
    }
    Sarg<?> sarg = literal.getValueAs(Sarg.class);
    if (sarg == null || sarg.isNone() || sarg.isAll()) {
      return false;
    }
    if (emptyStringIsNull() && holdsNoBytes(literal)) {
      return false;
    }
    // Points are equalities and a range is an order: design 88 sends the first under a collation
    // whose equality is Chalk's, and D89 the second only under a binary one.
    if (isCharacter(operand.getType())
        && !(sarg.isPoints() ? equalityIsChalks() : binaryCollation())) {
      return false;
    }
    // A Sarg that also matches NULL unparses with an `IS NULL` disjunct.
    if (sarg.nullAs != org.apache.calcite.rex.RexUnknownAs.UNKNOWN
        && !(shapes.contains(PredicateShape.PREDICATE_SHAPE_IS_NULL)
            && shapes.contains(PredicateShape.PREDICATE_SHAPE_OR))) {
      return false;
    }

    java.util.Set<? extends com.google.common.collect.Range<?>> ranges = sarg.rangeSet.asRanges();
    if (sarg.isPoints()) {
      if (sarg.pointCount == 1) {
        return shapes.contains(PredicateShape.PREDICATE_SHAPE_EQ);
      }
      if (off(DisabledCapability.DISABLED_CAPABILITY_IN_LIST)
          || !shapes.contains(PredicateShape.PREDICATE_SHAPE_IN)) {
        return false;
      }
      int ceiling = capabilities.getMaxInList();
      return ceiling > 0 && sarg.pointCount <= ceiling;
    }

    if (!shapes.contains(PredicateShape.PREDICATE_SHAPE_RANGE)) {
      return false;
    }
    if (ranges.size() > 1 && !shapes.contains(PredicateShape.PREDICATE_SHAPE_OR)) {
      return false;
    }
    // A range bounded on both sides is two comparisons joined by AND.
    for (com.google.common.collect.Range<?> range : ranges) {
      if (range.hasLowerBound()
          && range.hasUpperBound()
          && !shapes.contains(PredicateShape.PREDICATE_SHAPE_AND)) {
        return false;
      }
    }
    return true;
  }

  /**
   * A {@code LIKE} is pushed only where the source's LIKE is Chalk's — under a binary collation
   * (D89), or where the profile says its LIKE matches code points whatever the collation (D315) —
   * and only for the shape the source declared: a pattern that is a plain prefix needs
   * {@code LIKE_PREFIX}, anything else needs {@code LIKE}. A non-literal pattern is never a prefix,
   * so it needs the general shape.
   */
  private boolean like(RexCall call) {
    if (!isLike(call) || !likeIsChalks() || !allPushable(call)) {
      return false;
    }
    return isPrefixLike(call)
        ? shapes.contains(PredicateShape.PREDICATE_SHAPE_LIKE_PREFIX)
            || shapes.contains(PredicateShape.PREDICATE_SHAPE_LIKE)
        : shapes.contains(PredicateShape.PREDICATE_SHAPE_LIKE);
  }

  /**
   * Whether the call is {@code LIKE} itself rather than another member of its kind. {@code ILIKE} is
   * never pushed (D316): no source folds case exactly as Chalk's {@code LOWER} does — PostgreSQL's
   * follows its database's locale, DuckDB's differs on a Turkish capital — so it runs locally.
   */
  private static boolean isLike(RexCall call) {
    return "LIKE".equals(call.getOperator().getName());
  }

  /**
   * Whether the source's LIKE matches exactly the rows Chalk's does: under a binary collation, or
   * under a locale one when the profile says its LIKE never consults it (D315). A case-insensitive
   * collation folds case in LIKE by definition, and the validator refuses the flag beside it; the
   * check here is the same refusal, made where it matters.
   */
  private boolean likeIsChalks() {
    return binaryCollation()
        || (profile.getLikeMatchesCodePoints()
            && profile.getStringCollation() != StringCollation.STRING_COLLATION_CASE_INSENSITIVE);
  }

  /**
   * {@code 'abc%'} and its escaped kin: a literal pattern whose only unquoted wildcard is one
   * {@code %} at the very end (D313). {@code 'a!%' ESCAPE '!'} is an equality with the text
   * {@code a%}, not a prefix, and is read as one.
   */
  private static boolean isPrefixLike(RexCall call) {
    if (call.getOperands().size() < 2) {
      return false;
    }
    String pattern = LikePatterns.characterLiteral(call.getOperands().get(1));
    String escape =
        call.getOperands().size() > 2
            ? LikePatterns.characterLiteral(call.getOperands().get(2))
            : null;
    if (pattern == null
        || pattern.isEmpty()
        || (call.getOperands().size() > 2 && escape == null)
        || LikePatterns.escapeDefect(escape) != null
        || LikePatterns.patternDefect(pattern, escape) != null) {
      return false;
    }
    return LikePatterns.prefix(pattern, escape).bare();
  }

  /**
   * A comparison is pushed when both sides are pushable, neither side compares strings in a way the
   * source answers otherwise, and the source's precision cannot truncate either side. Equality of
   * strings needs the source's equality to be Chalk's (design 88); an order needs its order to be,
   * which only a binary collation gives (D89).
   */
  private boolean comparison(RexCall call) {
    boolean equality = call.getKind() == SqlKind.EQUALS || call.getKind() == SqlKind.NOT_EQUALS;
    return allPushable(call)
        && !comparesStrings(call, equality)
        && !truncates(call)
        && !readsTheSessionsZone(call);
  }

  /**
   * Whether any operand of this call is a string the source compares otherwise than Chalk — the
   * collation question (D89). An {@code equality} asks only whether strings are equal, which a
   * collation whose equality is byte-wise answers as Chalk does (design 88); anything else orders
   * them.
   */
  private boolean comparesStrings(RexCall call, boolean equality) {
    if (equality ? equalityIsChalks() : binaryCollation()) {
      return false;
    }
    for (RexNode operand : call.getOperands()) {
      if (isCharacter(operand.getType())) {
        return true;
      }
    }
    return false;
  }

  private boolean binaryCollation() {
    return profile.getStringCollation() == StringCollation.STRING_COLLATION_BINARY;
  }

  /**
   * Whether the source's string equality is Chalk's: under a binary collation, or where the profile
   * says two strings it compares as equal are equal byte for byte whatever its order, as PostgreSQL
   * does under any deterministic collation (design 88). A case-insensitive collation says otherwise
   * by definition, and the validators refuse the claim beside one; this is the same refusal, made
   * where it matters.
   */
  private boolean equalityIsChalks() {
    return binaryCollation()
        || (profile.getEqualityMatchesCodePoints()
            && profile.getStringCollation() != StringCollation.STRING_COLLATION_CASE_INSENSITIVE);
  }

  private static boolean isCharacter(RelDataType type) {
    SqlTypeName name = type.getSqlTypeName();
    return name == SqlTypeName.CHAR || name == SqlTypeName.VARCHAR;
  }

  /**
   * Whether the source's own type system would lose digits on either side of this call (D89). A
   * DECIMAL(28,10) compared inside a source whose decimals are doubles is a different comparison,
   * so it stays local; a TIMESTAMP(9) inside a source that stores milliseconds is the same story.
   */
  private boolean truncates(RexCall call) {
    for (RexNode operand : call.getOperands()) {
      if (truncates(operand.getType())) {
        return true;
      }
    }
    return false;
  }

  /**
   * F336, D388: a cast to an integer that drops a fraction stays with Chalk where this source's
   * dialect would not answer it as Chalk does, which rounds a decimal half away from zero and a
   * double half to even. PostgreSQL and DuckDB are sent it ({@link
   * SourceDialects#castsToIntegerAsChalkDoes}); anything else keeps it here — SQLite truncates, and a
   * dialect Chalk has not measured may round either way. A source that interprets the pushed plan
   * itself is not written SQL, and evaluates the cast as the IR says, so it is not asked.
   */
  private boolean roundsAFraction(RexCall cast) {
    return capabilities.getQueryLanguage() == QueryLanguage.QUERY_LANGUAGE_SQL
        && SourceDialects.castDropsAFraction(cast)
        && !SourceDialects.castsToIntegerAsChalkDoes(dialect(), cast.getOperands().get(0).getType());
  }

  /**
   * F354: a cast of a double or a float to a DECIMAL stays with Chalk, which casts the exact value,
   * where a SQL source casts its decimal digits ({@link SourceDialects#castsADoubleToDecimal}). A
   * source that interprets the pushed plan evaluates the cast as the IR says, so it is not asked.
   */
  private boolean castsADoubleToDecimal(RexCall cast) {
    return capabilities.getQueryLanguage() == QueryLanguage.QUERY_LANGUAGE_SQL
        && SourceDialects.castsADoubleToDecimal(cast);
  }

  /**
   * F355: a cast to a DECIMAL that may drop digits — from a DECIMAL of a larger scale, or from text —
   * stays with Chalk where the dialect does not round into the scale as Chalk does
   * ({@link SourceDialects#roundsIntoADecimalAsChalkDoes}): SQLite does not round at all, so a value
   * came back with more digits than its type, and the statement failed. A source that interprets the
   * pushed plan evaluates the cast as the IR says, so it is not asked.
   */
  private boolean roundsIntoADecimalOtherwise(RexCall cast) {
    return capabilities.getQueryLanguage() == QueryLanguage.QUERY_LANGUAGE_SQL
        && SourceDialects.castRoundsIntoADecimal(cast)
        && !SourceDialects.roundsIntoADecimalAsChalkDoes(dialect());
  }

  /**
   * F193: a date, a time or a timestamp written as text is Chalk's text, the same whichever source
   * holds the value. A source writes its own: SQLite gives back the text it stored, SQL Server pads
   * the fraction to its precision, PostgreSQL and DuckDB trim it. So the cast stays with Chalk.
   */
  private static boolean writesDatetimeAsText(RexCall cast) {
    return org.apache.calcite.sql.type.SqlTypeUtil.isCharacter(cast.getType())
        && org.apache.calcite.sql.type.SqlTypeUtil.isDatetime(cast.getOperands().get(0).getType());
  }

  /**
   * A UUID written as text is Chalk's text too, in lower case. SQL Server's is in upper case, SQLite and MySQL
   * give back the text or the bytes they stored, and Oracle writes no hyphens. So the cast stays with Chalk
   * but where the dialect writes one as Chalk does.
   */
  private boolean writesUuidAsText(RexCall cast) {
    return capabilities.getQueryLanguage() == QueryLanguage.QUERY_LANGUAGE_SQL
        && org.apache.calcite.sql.type.SqlTypeUtil.isCharacter(cast.getType())
        && cast.getOperands().get(0).getType().getSqlTypeName() == SqlTypeName.UUID
        && !SourceDialects.writesUuidAsChalkDoes(dialect());
  }

  /**
   * F240: text read as a date, a time or a timestamp is read as Chalk reads it, the same whichever
   * source holds the text: a zone the text writes is applied for an instant and dropped for a wall
   * clock, as DuckDB and PostgreSQL read it, and text without one is UTC. A source reads its own
   * way: SQLite has no such types and reads the text as a number, and an engine with a session time
   * zone reads text without a zone in it. So the cast stays with Chalk. A date or a time written as
   * a literal is not this cast: the planner has already made it a value of its type.
   */
  private static boolean readsDatetimeFromText(RexCall cast) {
    return org.apache.calcite.sql.type.SqlTypeUtil.isDatetime(cast.getType())
        && org.apache.calcite.sql.type.SqlTypeUtil.isCharacter(cast.getOperands().get(0).getType());
  }

  private boolean truncates(RelDataType type) {
    SqlTypeName name = type.getSqlTypeName();
    if (name == SqlTypeName.DECIMAL) {
      int max = profile.getMaxNumericPrecision();
      return max > 0 && type.getPrecision() > max;
    }
    if (name == SqlTypeName.TIMESTAMP || name == SqlTypeName.TIMESTAMP_WITH_LOCAL_TIME_ZONE) {
      int max = profile.getMaxTimestampPrecision();
      return max > 0 && type.getPrecision() > max || SourceDialects.keepsTimesAsWritten(dialect());
    }
    if (name == SqlTypeName.TIME) {
      return SourceDialects.keepsTimesAsWritten(dialect());
    }
    if (name == SqlTypeName.BOOLEAN) {
      return !profile.getHasBoolean();
    }
    if (name == SqlTypeName.REAL) {
      // F356: Chalk's REAL is a 4-byte float, and a source whose floats are all doubles (SQLite) would
      // cast to it, and compare it, in a double, keeping digits Chalk drops.
      return profile.getFloatsAreDoubles();
    }
    return false;
  }

  // ---------------------------------------------------------------- expressions

  /**
   * Whether every projected expression may be evaluated by the source: each pushable, and none a
   * condition where the source's SQL has no boolean value to hold it in (Oracle before 23, design
   * 93). A boolean column is a value there, a {@code NUMBER(1)}, and is projected as one. An interval is
   * worked out here, since no provider's is read back as one.
   */
  public boolean canPushProjection(List<RexNode> projects) {
    if (!allPushable(projects)
        || projects.stream().anyMatch(p -> org.apache.calcite.sql.type.SqlTypeUtil.isInterval(p.getType()))) {
      return false;
    }
    return capabilities.getQueryLanguage() != QueryLanguage.QUERY_LANGUAGE_SQL
        || SourceDialects.takesAConditionAsAValue(dialect())
        || projects.stream()
            .noneMatch(p -> p.getType().getSqlTypeName() == SqlTypeName.BOOLEAN && !(p instanceof RexInputRef));
  }

  /** Whether every scalar expression in {@code nodes} may be evaluated by the source. */
  public boolean allPushable(Iterable<? extends RexNode> nodes) {
    for (RexNode node : nodes) {
      if (!pushable(node)) {
        return false;
      }
    }
    return true;
  }

  private boolean allPushable(RexNode call) {
    RexCall c = (RexCall) call;
    if (!(emptyStringIsNull() && comparedForEmptyStrings(c))) {
      return allPushable(c.getOperands());
    }
    // Design 93: SourceSql writes this comparison for a database that stores '' as NULL.
    for (RexNode operand : c.getOperands()) {
      if (isEmptyText(operand) || isTextParameter(operand)) {
        if (operand instanceof RexDynamicParam parameter && !pushableParameter(parameter)) {
          return false;
        }
        continue;
      }
      if (!pushable(operand)) {
        return false;
      }
    }
    return true;
  }

  /**
   * One scalar expression. A column reference and a literal are always pushable; a dynamic parameter
   * needs {@code supports_parameters}; a call needs its function declared and its operands pushable.
   */
  public boolean pushable(RexNode node) {
    if (outside != null
        && node.getType().getSqlTypeName() != SqlTypeName.DECIMAL
        && !org.apache.calcite.sql.type.SqlTypeUtil.isApproximateNumeric(node.getType())) {
      return outside.pushable(node);
    }
    if (org.apache.calcite.sql.type.SqlTypeUtil.isInterval(node.getType())
        && !dialect().supportsDataType(node.getType())) {
      // F238: an interval the source's dialect has no type for stays in Chalk, and with it the
      // arithmetic it stands in, whose operands are each asked this. SQLite has neither the type
      // nor its literal, so `ts + INTERVAL '6' HOUR` sent there is a syntax error.
      return false;
    }
    if (emptyStringIsNull() && (isEmptyText(node) || isTextParameter(node))) {
      // Design 93: in a database that stores '' as NULL, an empty string or a string parameter is
      // sent only as a comparison's operand (see the operand loop below); as a value, Oracle
      // would answer NULL where Chalk answers ''.
      return false;
    }
    if (emptyStringIsNull() && holdsNoBytes(node)) {
      // The same database reads HEXTORAW('') as NULL, so `code <> X''` would keep no row.
      return false;
    }
    if (node instanceof RexLiteral literal) {
      return !miscountsItsUnit(literal);
    }
    if (node instanceof RexInputRef) {
      return true;
    }
    if (node instanceof RexDynamicParam) {
      // A context scalar bound at execution never travels (D209). `RemoteQuery.parameters` list the
      // generated SQL's placeholders in the order they appear, and a parameter that is not among
      // the statement's own cannot be lined up against them; the conjunct that reads one stays
      // local, which is a residual like any other (§3.7 item 3).
      //
      // A parameterised `LIMIT`/`OFFSET` bound is not asked this question at all and is exempt from
      // `supports_parameters` (D288): it never reaches the provider as a parameter, because the
      // executor writes its value into the query text before the query is sent. The gate it does
      // answer to is {@link #supportsLimit} / {@link #supportsOffset}, the same one a literal bound
      // answers to, and `PushdownRules.SortRule` is where that is asked.
      return pushableParameter((RexDynamicParam) node);
    }
    if (node instanceof org.apache.calcite.rex.RexFieldAccess) {
      // D291, D302: a field of a COMPOSITE. A composite value comes from a client-bodied function,
      // which runs in the host and never in a source, or from a column of an in-process table, whose
      // source takes nothing pushed. Declined by name rather than by falling through, so the reason
      // is written down where the next reader looks for it.
      return false;
    }
    if (ChalkContextMembership.is(node)) {
      // F161: a membership over a context list is answered from the list the executor holds, which
      // no source has. A list that should reach a source goes as a key set, which is a semi-join's
      // business (F45) and not this call's. Declined by name for the same reason as above.
      return false;
    }
    if (!(node instanceof RexCall call)) {
      return false;
    }
    // A rule condition's guard (F302) is marked dynamic only so that nothing evaluates it while
    // planning; what it answers depends on its row alone. A source is handed the condition itself, and
    // only one that cannot raise; the quarantine's fallback holds should it raise all the same.
    if (call.getOperator() == ChalkOperatorTable.GUARDED) {
      RexNode condition = call.getOperands().get(0);
      return pushable(condition) && chalk.planner.entitlement.Leakproof.is(condition);
    }
    if (!isDeterministic(call)) {
      return false;
    }
    if (OracleMonths.is(call)) {
      return pushableAddMonths(call);
    }
    if (writesMonthsForOracle() && OracleMonths.moves(call)) {
      return pushableMonths(call);
    }
    boolean writtenForEmptyStrings = emptyStringIsNull() && comparedForEmptyStrings(call);
    for (RexNode operand : call.getOperands()) {
      if (writtenForEmptyStrings && (isEmptyText(operand) || isTextParameter(operand))) {
        // SourceSql writes this comparison so that it answers as Chalk does when the value is ''.
        if (operand instanceof RexDynamicParam parameter && !pushableParameter(parameter)) {
          return false;
        }
        continue;
      }
      if (!pushable(operand)) {
        return false;
      }
    }
    if (emptyStringIsNull() && !answersAsChalkWithEmptyStringsNull(call)) {
      return false;
    }
    return switch (call.getKind()) {
      // The logical and comparison shapes are the predicate gate's business; as sub-expressions of
      // a projection they ride on the same declarations.
      case AND, OR, NOT, EQUALS, NOT_EQUALS, LESS_THAN, LESS_THAN_OR_EQUAL, GREATER_THAN,
              GREATER_THAN_OR_EQUAL, IS_NULL, IS_NOT_NULL ->
          predicate(call);
      case CAST ->
          !truncates(call.getType())
              && !writesDatetimeAsText(call)
              && !writesUuidAsText(call)
              && !readsDatetimeFromText(call)
              && !readsTheSessionsZone(call)
              && !roundsDigitsOfASecond(call)
              && !castsToATypeItHasNot(call)
              && !roundsAFraction(call)
              && !castsADoubleToDecimal(call)
              && !roundsIntoADecimalOtherwise(call)
              && !betweenBytesAndAnotherType(call);
      case CASE -> supportsCase() && !truncates(call.getType());
      default -> function(call);
    };
  }

  /** A statement parameter, which needs {@code supports_parameters}; a context scalar never travels. */
  private boolean pushableParameter(RexDynamicParam parameter) {
    return !(parameter instanceof chalk.planner.entitlement.BoundParam)
        && supportsParameters()
        && (!org.apache.calcite.sql.type.SqlTypeUtil.isInterval(parameter.getType())
            || SourceDialects.takesIntervalParameters(dialect()));
  }

  /** Whether this source's database stores the empty string as NULL (design 93). */
  /**
   * Whether the source's dialect converts a UTF-16 column to a character set that orders by code
   * point (design 93: Oracle's {@code TO_CHAR}), so that an order, a search or a function over one is
   * sent through the conversion rather than kept in Chalk.
   */
  public boolean convertsUtf16() {
    return dialect() != null && SourceDialects.utf16Conversion(dialect()) != null;
  }

  private boolean emptyStringIsNull() {
    return capabilities.getQueryLanguage() == QueryLanguage.QUERY_LANGUAGE_SQL
        && SourceDialects.storesEmptyStringAsNull(dialect());
  }

  private static boolean isText(RexNode node) {
    return org.apache.calcite.sql.type.SqlTypeUtil.inCharFamily(node.getType());
  }

  /** A string literal with no characters: {@code ''}. */
  public static boolean isEmptyText(RexNode node) {
    return node instanceof RexLiteral literal
        && isText(literal)
        && !literal.isNull()
        && literal.getValueAs(String.class) != null
        && literal.getValueAs(String.class).isEmpty();
  }

  /**
   * A condition over the statement's parameters alone, a string among them (F443): {@code ? IS NULL} or
   * {@code ? = ''}, the half of an optional filter that switches it off. A database that stores {@code
   * ''} as NULL can't tell the two apart in it, and it holds or doesn't for the whole statement, so
   * ChalkQL computes it as it binds and {@code SourceSql} sends the answer. Only what can't raise is
   * computed ahead: beside an {@code OR}, a database might never have evaluated it.
   */
  public static boolean answeredByParameters(RexNode node) {
    return node instanceof RexCall
        && node.getType().getSqlTypeName() == SqlTypeName.BOOLEAN
        && computable(node)
        && readsAStringParameter(node);
  }

  private static boolean computable(RexNode node) {
    if (node instanceof RexDynamicParam) {
      return !(node instanceof chalk.planner.entitlement.BoundParam);
    }
    if (!(node instanceof RexCall call)) {
      return node instanceof RexLiteral;
    }
    FunctionId function = FunctionMapping.tryFunctionOf(call);
    return (COMPUTED_KINDS.contains(call.getKind())
            || (function != null && COMPUTED_FUNCTIONS.contains(function))
            || (call.getKind() == SqlKind.CAST && org.apache.calcite.rex.RexUtil.isLosslessCast(call)))
        && call.getOperands().stream().allMatch(PushdownGate::computable);
  }

  private static boolean readsAStringParameter(RexNode node) {
    return isTextParameter(node)
        || (node instanceof RexCall call
            && call.getOperands().stream().anyMatch(PushdownGate::readsAStringParameter));
  }

  private static final java.util.Set<SqlKind> COMPUTED_KINDS =
      java.util.EnumSet.of(
          SqlKind.AND, SqlKind.OR, SqlKind.NOT, SqlKind.EQUALS, SqlKind.NOT_EQUALS, SqlKind.LESS_THAN,
          SqlKind.LESS_THAN_OR_EQUAL, SqlKind.GREATER_THAN, SqlKind.GREATER_THAN_OR_EQUAL,
          SqlKind.IS_NULL, SqlKind.IS_NOT_NULL, SqlKind.IS_TRUE, SqlKind.IS_NOT_TRUE, SqlKind.IS_FALSE,
          SqlKind.IS_NOT_FALSE, SqlKind.IS_DISTINCT_FROM, SqlKind.IS_NOT_DISTINCT_FROM, SqlKind.SEARCH,
          SqlKind.CASE, SqlKind.COALESCE);

  private static final java.util.Set<FunctionId> COMPUTED_FUNCTIONS =
      java.util.EnumSet.of(
          FunctionId.FUNCTION_ID_TRIM, FunctionId.FUNCTION_ID_LTRIM, FunctionId.FUNCTION_ID_RTRIM,
          FunctionId.FUNCTION_ID_UPPER, FunctionId.FUNCTION_ID_LOWER, FunctionId.FUNCTION_ID_CHAR_LENGTH);

  /** The literal {@code X''}, alone or in the list or range of a search. */
  private static boolean holdsNoBytes(RexNode node) {
    if (!(node instanceof RexLiteral literal)
        || !org.apache.calcite.sql.type.SqlTypeUtil.isBinary(literal.getType())) {
      return false;
    }
    if (literal.getValue() instanceof org.apache.calcite.util.Sarg<?> search) {
      return search.rangeSet.asRanges().stream()
          .anyMatch(
              range ->
                  range.hasLowerBound() && isNoBytes(range.lowerEndpoint())
                      || range.hasUpperBound() && isNoBytes(range.upperEndpoint()));
    }
    return isNoBytes(literal.getValue());
  }

  private static boolean isNoBytes(Object value) {
    return value instanceof org.apache.calcite.avatica.util.ByteString bytes && bytes.length() == 0;
  }

  /** A string parameter, whose value may be {@code ''}. */
  public static boolean isTextParameter(RexNode node) {
    return node instanceof RexDynamicParam && isText(node);
  }

  /**
   * A comparison {@code SourceSql} writes for a database that stores {@code ''} as NULL: two
   * operands, one of them a column or an expression and the other {@code ''} or a string parameter;
   * for {@code LIKE}, that one is the pattern.
   */
  public static boolean comparedForEmptyStrings(RexCall call) {
    if (!EMPTY_STRING_COMPARISONS.contains(call.getKind()) || call.getOperands().size() < 2) {
      return false;
    }
    RexNode left = call.getOperands().get(0);
    RexNode right = call.getOperands().get(1);
    boolean leftSpecial = isEmptyText(left) || isTextParameter(left);
    boolean rightSpecial = isEmptyText(right) || isTextParameter(right);
    if (call.getKind() == SqlKind.LIKE) {
      return rightSpecial && !leftSpecial && call.getOperands().size() == 2;
    }
    return leftSpecial != rightSpecial;
  }

  static final java.util.Set<SqlKind> EMPTY_STRING_COMPARISONS =
      java.util.EnumSet.of(
          SqlKind.EQUALS, SqlKind.NOT_EQUALS, SqlKind.LESS_THAN, SqlKind.LESS_THAN_OR_EQUAL,
          SqlKind.GREATER_THAN, SqlKind.GREATER_THAN_OR_EQUAL, SqlKind.LIKE,
          SqlKind.IS_DISTINCT_FROM, SqlKind.IS_NOT_DISTINCT_FROM);

  /**
   * What a database that stores {@code ''} as NULL answers otherwise even over values it holds:
   * {@code ||} over an operand that may be NULL, which Oracle skips, and the functions that can
   * produce {@code ''}, which give NULL there (design 93).
   */
  private static boolean answersAsChalkWithEmptyStringsNull(RexCall call) {
    // A cut that keeps a character gives '' only for '', which the database does not hold (F465).
    if (TextCut.is(call)) {
      return TextCut.length(call) > 0;
    }
    FunctionId id = FunctionMapping.tryFunctionOf(call);
    if (id == null) {
      return true;
    }
    return switch (id) {
      case FUNCTION_ID_TRIM, FUNCTION_ID_LTRIM, FUNCTION_ID_RTRIM, FUNCTION_ID_SUBSTRING,
              FUNCTION_ID_REPLACE ->
          false;
      case FUNCTION_ID_CONCAT -> call.getOperands().stream().noneMatch(o -> o.getType().isNullable());
      default -> true;
    };
  }

  /**
   * Whether this source evaluates a conditional: a SQL {@code CASE}, or the IR's {@code IfThen} in
   * a pushed plan (D273, F104).
   *
   * <p><b>Absent means true</b>, which is why {@code supports_case} carries explicit presence on
   * the wire: a {@code CASE} whose operands all push is SQL-92 and every dialect Calcite's
   * {@code RelToSqlConverter} writes spells it the same way, so this is an opt-out for a source
   * that cannot take one rather than an opt-in (the owner's decision of 2026-09-17). A catalog
   * registered before the field existed therefore pushes a conditional from now on.
   *
   * <p>The flag admits the <em>shape</em> and nothing else. Every operand has already been through
   * {@link #pushable} by the time this is asked, so a conditional over a function the source did
   * not declare, over a string under a collation that is not Chalk's, or over a bound context
   * parameter, is refused for the reason it always was. The result type is asked the {@code CAST}
   * question too: a conditional yielding a decimal wider than the source stores, or a boolean in a
   * source that has none, is one the source would answer differently.
   *
   * <p>What it does <em>not</em> decide is whether a <b>sanitiser</b> may travel. That is
   * {@link MaskLocality}'s question and it is unchanged (design 16 §3.8): an expression over a
   * column this leaf does not disclose plainly needs the table's {@code push_masks} and the
   * source's {@code supports_mask_pushdown}, both, whatever this flag says.
   */
  public boolean supportsCase() {
    return !capabilities.hasSupportsCase() || capabilities.getSupportsCase();
  }

  /**
   * A cast from a binary value to any other type, or to one from it. No two databases measured write
   * the same bytes as the same text ({@code \xabcdef}, {@code \xAB\xCD\xEF}, or the bytes taken
   * for characters), so the source is not asked: ChalkQL reads and writes UTF-8 itself (D416).
   */
  private static boolean betweenBytesAndAnotherType(RexCall cast) {
    return org.apache.calcite.sql.type.SqlTypeUtil.isBinary(cast.getType())
        != org.apache.calcite.sql.type.SqlTypeUtil.isBinary(cast.getOperands().get(0).getType());
  }

  /**
   * Whether this call counts or joins bytes and the source's database would do so otherwise ({@link
   * SourceDialects#answersOverBytesAsChalkDoes}). Of a database that was not measured, the host may say
   * that it does not ({@code binary_functions_count_bytes}, D416). A source that interprets the pushed
   * plan evaluates it as the IR says, so it is not asked.
   */
  private boolean answersOverBytesOtherwise(RexCall call, FunctionId id) {
    return capabilities.getQueryLanguage() == QueryLanguage.QUERY_LANGUAGE_SQL
        && call.getOperands().stream()
            .anyMatch(o -> org.apache.calcite.sql.type.SqlTypeUtil.isBinary(o.getType()))
        && !((SourceDialects.answersOverBytesAsChalkDoes(dialect(), id) || claimedOverBytes())
            // PostgreSQL's and DuckDB's CONCAT gives a text; their || gives bytes.
            && (id != FunctionId.FUNCTION_ID_CONCAT
                || call.getOperator() == org.apache.calcite.sql.fun.SqlStdOperatorTable.CONCAT));
  }

  /** Whether the host answers for this database's functions over bytes, which nobody measured. */
  private boolean claimedOverBytes() {
    return profile.getBinaryFunctionsCountBytes() && !SourceDialects.measuredOverBytes(dialect());
  }

  /** Whether the IR function this call maps to is one the source declared. */
  private boolean function(RexCall call) {
    // A rule condition's guard (F302): no source has it, so a source is handed the condition itself,
    // and only where nothing in it can raise; its operands have been asked already. Should the source
    // raise all the same, the quarantine's fallback is what holds.
    if (call.getOperator() == ChalkOperatorTable.GUARDED) {
      return chalk.planner.entitlement.Leakproof.is(call.getOperands().get(0));
    }
    chalk.planner.catalog.UserFunction declared =
        UserOperators.declarationOf(call.getOperator());
    if (declared != null) {
      return canPushNative(declared);
    }
    // The last bytes of a value are kept here: PostgreSQL has no RIGHT of a BYTEA.
    if (TextCut.is(call)
        && (answersOverBytesOtherwise(call, FunctionId.FUNCTION_ID_SUBSTRING)
            || TextCut.isLast(call) && org.apache.calcite.sql.type.SqlTypeUtil.isBinary(call.getType()))) {
      return false;
    }
    // F465: a cast's cut to its length, which is SUBSTRING from the first character. A dialect it was
    // measured on is sent it undeclared; any other, and a source that reads the plan, by declaration.
    if (TextCut.is(call)
        && capabilities.getQueryLanguage() == QueryLanguage.QUERY_LANGUAGE_SQL
        && SourceDialects.cutsTextAsChalkDoes(dialect())) {
      return !unsupportedFunctions.contains(FunctionId.FUNCTION_ID_SUBSTRING)
          && (!TextCut.isLast(call) || SourceDialects.keepsLastCharactersAsChalkDoes(dialect(), TextCut.length(call)));
    }
    FunctionId id = FunctionMapping.tryFunctionOf(call);
    if (id == null || id == FunctionId.FUNCTION_ID_UNSPECIFIED) {
      return false;
    }
    return pushableFunctions.contains(id)
        && !unsupportedFunctions.contains(id)
        && !answersOverBytesOtherwise(call, id)
        && (id != FunctionId.FUNCTION_ID_TRUNCATE || truncatesAsChalkDoes(call))
        && !answersBitsOtherwise(call, id)
        && !divisorMayBeZeroThere(call)
        && !answersADecimalOtherwise(call)
        && !dividesAnInterval(call)
        && !readsTheSessionsZone(call);
  }

  /**
   * F340, F377, F379: DECIMAL arithmetic a database would answer with other digits, which ChalkQL does
   * instead: one that ChalkQL rounds, or a division, where the dialect is not measured to do it as ChalkQL
   * does ({@link SourceDialects#answersDecimalArithmeticAsChalkDoes}); and any with more digits than the
   * source computes exactly, which for SQLite's doubles is fifteen. A source that interprets the pushed
   * plan evaluates it as the IR says, so it is not asked.
   *
   * <p>A {@code MOD} SQLite would answer over whole numbers is never sent, whatever the host accepts: it is
   * another answer, not other digits.
   *
   * <p>Where the host accepts the source's own digits, one it can be sent in a form that differs in them
   * alone goes. More digits than the source holds go only where the host accepts its arithmetic anywhere.
   */
  private boolean answersADecimalOtherwise(RexCall call) {
    if (capabilities.getQueryLanguage() != QueryLanguage.QUERY_LANGUAGE_SQL
        || call.getType().getSqlTypeName() != SqlTypeName.DECIMAL) {
      return false;
    }
    if (call.getKind() == SqlKind.MOD && !SourceDialects.takesARemainderOfDecimals(dialect())) {
      return true;
    }
    if (truncates(call.getType()) && !takesAnyDecimalOfTheSources()) {
      return true;
    }
    return !SourceDialects.answersDecimalArithmeticAsChalkDoes(dialect(), call)
        && !(sourcesOwnDecimals && SourceDialects.answersDecimalArithmeticItsOwnWay(dialect(), call));
  }

  /** Whether the host accepts the source's own DECIMAL arithmetic anywhere, past the digits it holds too. */
  private boolean takesAnyDecimalOfTheSources() {
    return profile.getDecimalPushdown() == DecimalPushdown.DECIMAL_PUSHDOWN_ALL;
  }

  /**
   * F429: an interval in quarters, weeks or parts of a second, whose text Calcite counts in months, days
   * or seconds beside the unit it was written in: {@code '9' QUARTER} for three of them. It goes to a SQL
   * source only where its dialect writes the unit the text counts ({@link
   * SourceDialects#writesTheUnitAnIntervalCounts}); a dialect that has the unit would add another length.
   */
  private boolean miscountsItsUnit(RexLiteral literal) {
    org.apache.calcite.sql.SqlIntervalQualifier qualifier = literal.getType().getIntervalQualifier();
    return qualifier != null
        && capabilities.getQueryLanguage() == QueryLanguage.QUERY_LANGUAGE_SQL
        && qualifier.timeUnitRange.startUnit != qualifier.typeName().getStartUnit()
        && !SourceDialects.writesTheUnitAnIntervalCounts(dialect());
  }

  private boolean writesMonthsForOracle() {
    return capabilities.getQueryLanguage() == QueryLanguage.QUERY_LANGUAGE_SQL
        && dialect() instanceof ChalkSqlDialects.Oracle;
  }

  /**
   * F509: a date moved by months, which Oracle is sent as {@link OracleMonths} writes it. It is written of
   * a count of months, so the unit the interval was written in doesn't matter, and an interval whose count
   * can't be told from the statement stays here.
   */
  private boolean pushableMonths(RexCall sum) {
    RexNode months = OracleMonths.months(MONTHS, sum);
    return months != null
        && OracleMonths.depth(sum) <= 2
        && pushable(OracleMonths.moved(sum))
        && pushable(months)
        && function(sum);
  }

  /** F509: Oracle's {@code ADD_MONTHS}, sent to Oracle where it adds to a date, and elsewhere as sums. */
  private boolean pushableAddMonths(RexCall call) {
    if (OracleMonths.depth(call) > 2) {
      return false;
    }
    return writesMonthsForOracle()
        ? pushableFunctions.contains(FunctionId.FUNCTION_ID_ADD)
            && !unsupportedFunctions.contains(FunctionId.FUNCTION_ID_ADD)
            && call.getOperands().stream().allMatch(this::pushable)
        : pushable(OracleMonths.expand(MONTHS, call));
  }

  /** Builds the sums the two above ask about, which are never sent. */
  private static final org.apache.calcite.rex.RexBuilder MONTHS =
      new org.apache.calcite.rex.RexBuilder(
          new org.apache.calcite.jdbc.JavaTypeFactoryImpl(chalk.planner.types.ChalkTypeSystem.INSTANCE));

  /**
   * F429: Calcite's own division of an interval, which {@code TIMESTAMPADD(MICROSECOND, n, ts)} is
   * planned with and which it writes {@code /INT}: no database reads that, so ChalkQL divides. A source
   * that interprets the pushed plan evaluates it as the IR says, so it is not asked.
   */
  private boolean dividesAnInterval(RexCall call) {
    return capabilities.getQueryLanguage() == QueryLanguage.QUERY_LANGUAGE_SQL
        && (call.getOperator() == org.apache.calcite.sql.fun.SqlStdOperatorTable.DIVIDE_INTEGER
            || call.getOperator()
                == org.apache.calcite.sql.fun.SqlStdOperatorTable.CHECKED_DIVIDE_INTEGER);
  }

  /**
   * F426: what a database would answer in its session's time zone and ChalkQL answers in UTC, a
   * {@code TIMESTAMP WITH TIME ZONE} read as a date for one ({@link UtcTimestamps#readsAZone}), goes
   * to a SQL source only where its dialect is written the zone ({@link
   * SourceDialects#readsInstantsInUtc}). A source that interprets the pushed plan evaluates it as the
   * IR says, so it is not asked.
   */
  private boolean readsTheSessionsZone(RexCall call) {
    return capabilities.getQueryLanguage() == QueryLanguage.QUERY_LANGUAGE_SQL
        && UtcTimestamps.readsAZone(call)
        && !SourceDialects.readsInstantsInUtc(dialect());
  }

  /**
   * F430: a time or a timestamp cast to fewer digits of a second, which ChalkQL cuts and a database
   * rounds, goes to a SQL source only where its dialect is written the cut ({@link
   * SourceDialects#cutsDigitsAsChalkDoes}). A cast to as many digits as the source ever stores drops none
   * there, whatever the column's type says. A source that interprets the pushed plan evaluates it as the
   * IR says, so it is not asked.
   */
  private boolean roundsDigitsOfASecond(RexCall cast) {
    int stored = profile.getMaxTimestampPrecision();
    return capabilities.getQueryLanguage() == QueryLanguage.QUERY_LANGUAGE_SQL
        && TimestampDigits.drops(cast)
        && (stored <= 0 || cast.getType().getPrecision() < stored)
        && !SourceDialects.cutsDigitsAsChalkDoes(dialect(), cast);
  }

  /**
   * F431: a cast to a date, a time or a timestamp, sent to a database that has no such type. SQLite reads
   * the type's name as a number's: {@code CAST(ts AS DATE)} of 7 March 2026 is 2026 there, equal to no
   * date, so a filter on it kept no row and said nothing. ChalkQL makes the cast.
   */
  private boolean castsToATypeItHasNot(RexCall cast) {
    return capabilities.getQueryLanguage() == QueryLanguage.QUERY_LANGUAGE_SQL
        && org.apache.calcite.sql.type.SqlTypeUtil.isDatetime(cast.getType())
        && !SourceDialects.hasDatetimeTypes(dialect());
  }

  /**
   * F348: a division or a {@code MOD} whose divisor may be zero goes to a SQL source only where its
   * dialect answers a zero divisor as Chalk does ({@link SourceDialects#answersAZeroDivisorAsChalkDoes});
   * elsewhere Chalk computes it, so a zero divisor raises an error, or gives an infinity, as it would
   * in process, where the source would answer NULL and an aggregate over it would drop the row. A
   * divisor that cannot be zero, a constant or {@code NULLIF(x, 0)}, is sent anywhere. A source that
   * interprets the pushed plan evaluates it as the IR says, so it is not asked.
   */
  private boolean divisorMayBeZeroThere(RexCall call) {
    return capabilities.getQueryLanguage() == QueryLanguage.QUERY_LANGUAGE_SQL
        && SourceDialects.divisorMayBeZero(call)
        && !SourceDialects.answersAZeroDivisorAsChalkDoes(dialect(), call);
  }

  /**
   * D388: a {@code TRUNCATE} goes to a SQL source only where its dialect was measured to answer it
   * as Chalk does ({@link SourceDialects#truncatesAsChalkDoes}). A source that interprets the pushed
   * plan itself evaluates it as the IR says, so declaring it is enough.
   */
  private boolean truncatesAsChalkDoes(RexCall call) {
    return capabilities.getQueryLanguage() != QueryLanguage.QUERY_LANGUAGE_SQL
        || SourceDialects.truncatesAsChalkDoes(dialect(), call);
  }

  /**
   * D434: a bitwise function goes to a SQL source only where its dialect was measured to have it
   * ({@link SourceDialects#answersBitsAsChalkDoes}). A source that interprets the pushed plan evaluates
   * it as the IR says, so it is not asked.
   */
  private boolean answersBitsOtherwise(RexCall call, FunctionId id) {
    return capabilities.getQueryLanguage() == QueryLanguage.QUERY_LANGUAGE_SQL
        && switch (id) {
          case FUNCTION_ID_BIT_AND, FUNCTION_ID_BIT_OR, FUNCTION_ID_BIT_XOR, FUNCTION_ID_BIT_NOT ->
              !SourceDialects.answersBitsAsChalkDoes(dialect(), call.getOperator());
          default -> false;
        };
  }

  /**
   * D89: nothing whose value depends on where or when it runs. {@code CURRENT_TIMESTAMP} in the
   * source is the source's clock and its time zone, which is a different answer from Chalk's;
   * {@code RAND} is a different answer every time.
   */
  private static boolean isDeterministic(RexCall call) {
    if (!call.getOperator().isDeterministic() || call.getOperator().isDynamicFunction()) {
      return false;
    }
    return switch (call.getKind()) {
      case CURRENT_VALUE, NEXT_VALUE, OTHER_FUNCTION ->
          !isSessionFunction(call.getOperator().getName());
      default -> true;
    };
  }

  private static boolean isSessionFunction(String name) {
    String upper = name.toUpperCase(java.util.Locale.ROOT);
    return upper.startsWith("CURRENT_")
        || upper.startsWith("LOCALTIME")
        || upper.equals("NOW")
        || upper.equals("RAND")
        || upper.equals("RAND_INTEGER")
        || upper.equals("USER")
        || upper.equals("SESSION_USER")
        || upper.equals("SYSTEM_USER");
  }

  // ---------------------------------------------------------------- operators

  /**
   * Whether this source may be handed a mask (D153, §3.8). Half of the answer: the table has to
   * declare {@code push_masks} too, and {@link MaskLocality} is where the two meet.
   */
  public boolean supportsMaskPushdown() {
    return capabilities.getSupportsMaskPushdown();
  }

  public boolean supportsProject() {
    return capabilities.getSupportsProject()
        && !off(DisabledCapability.DISABLED_CAPABILITY_PROJECT);
  }

  public boolean supportsParameters() {
    return capabilities.getSupportsParameters()
        && !off(DisabledCapability.DISABLED_CAPABILITY_PARAMETERS);
  }

  public boolean supportsLimit() {
    return capabilities.getSupportsLimit() && !off(DisabledCapability.DISABLED_CAPABILITY_LIMIT);
  }

  /**
   * Whether an {@code OFFSET} may be pushed: the source has to declare one, and this source's
   * dialect has to be able to <em>write</em> one (F121, {@link SourceDialects#rendersOffset}).
   *
   * <p>The second half is a semantic refusal of the D89 kind and not a descriptor question: a
   * dialect whose unparser drops the offset would be handed "the fetch rows after offset" and
   * would answer "the first fetch rows", which is a wrong answer and a quiet one. A source whose
   * dialect cannot spell it keeps the offset local, exactly as one that never declared it does.
   */
  public boolean supportsOffset() {
    return capabilities.getSupportsOffset() && supportsLimit() && dialectWritesAnOffset();
  }

  /** Measured once per gate: building a dialect resolves a product reflectively. */
  private boolean dialectWritesAnOffset() {
    Boolean answer = rendersOffset;
    if (answer == null) {
      answer = SourceDialects.rendersOffset(dialect());
      rendersOffset = answer;
    }
    return answer;
  }

  private org.apache.calcite.sql.SqlDialect dialect() {
    org.apache.calcite.sql.SqlDialect built = dialect;
    if (built == null) {
      built = SourceDialects.of(profile);
      dialect = built;
    }
    return built;
  }

  public boolean supportsGroupBy() {
    return capabilities.getSupportsGroupBy()
        && !off(DisabledCapability.DISABLED_CAPABILITY_AGGREGATE);
  }

  public boolean supportsHaving() {
    return capabilities.getSupportsHaving() && supportsGroupBy();
  }

  public boolean supportsDistinct() {
    return capabilities.getSupportsDistinct()
        && !off(DisabledCapability.DISABLED_CAPABILITY_DISTINCT);
  }

  /**
   * A sort is pushed when the source sorts at all, when the plan's null placement is one the source
   * will actually produce, and when no key is a string the source orders differently (D89).
   */
  public boolean canPushSort(RelCollation collation, List<RelDataType> fieldTypes) {
    if (!capabilities.getSupportsSort() || off(DisabledCapability.DISABLED_CAPABILITY_SORT)) {
      return false;
    }
    for (RelFieldCollation field : collation.getFieldCollations()) {
      int index = field.getFieldIndex();
      RelDataType type = null;
      if (index >= 0 && index < fieldTypes.size()) {
        type = fieldTypes.get(index);
        if (isCharacter(type) && !binaryCollation()) {
          return false;
        }
        if (truncates(type)) {
          return false;
        }
      }
      if (!nullPlacementHonoured(field, type)) {
        return false;
      }
    }
    return true;
  }

  /**
   * Either the key is never NULL, or the source takes an explicit {@code NULLS FIRST}/{@code NULLS
   * LAST}, or its own default already puts NULLs where the plan wants them, or its dialect has
   * another way to say so: MySQL's {@code x IS NULL, x}. Anything else would reorder the NULL rows,
   * which is a different answer for any query that can see them.
   */
  private boolean nullPlacementHonoured(
      RelFieldCollation field,
      @org.checkerframework.checker.nullness.qual.Nullable RelDataType type) {
    if (profile.getSupportsNullOrderingClause() || (type != null && !type.isNullable())) {
      return true;
    }
    boolean ascending = !field.getDirection().isDescending();
    RelFieldCollation.NullDirection wanted = field.nullDirection;
    if (wanted == RelFieldCollation.NullDirection.UNSPECIFIED) {
      return true;
    }
    RelFieldCollation.NullDirection actual =
        switch (profile.getDefaultNullCollation()) {
          case NULL_COLLATION_FIRST -> RelFieldCollation.NullDirection.FIRST;
          case NULL_COLLATION_LAST -> RelFieldCollation.NullDirection.LAST;
          case NULL_COLLATION_LOW ->
              ascending ? RelFieldCollation.NullDirection.FIRST : RelFieldCollation.NullDirection.LAST;
          case NULL_COLLATION_HIGH ->
              ascending ? RelFieldCollation.NullDirection.LAST : RelFieldCollation.NullDirection.FIRST;
          default -> RelFieldCollation.NullDirection.UNSPECIFIED;
        };
    // Another way is written only where the default is not what is wanted, so it has to be known.
    return actual == wanted
        || (actual != RelFieldCollation.NullDirection.UNSPECIFIED
            && SourceDialects.placesNulls(
                dialect(), wanted == RelFieldCollation.NullDirection.FIRST, !ascending));
  }

  /**
   * A user function goes into its own source and nowhere else (D78). A client body is never pushed —
   * the implementation is in the host process — and a SQL body has already disappeared, so what is
   * left is a native one, which this source runs only if it is <em>this</em> source and it said so.
   */
  public boolean canPushNative(chalk.planner.catalog.UserFunction declared) {
    return declared.isNative()
        && declared.schemaName().equalsIgnoreCase(schemaName)
        && nativeFunctions.contains(declared.name().toLowerCase(java.util.Locale.ROOT));
  }

  /**
   * An aggregate call: the function is declared, its arguments are not strings the source groups
   * or orders differently (D89, F325), and an approximation is only accepted where the profile
   * permits it.
   */
  public boolean canPushAggregate(AggregateCall call, List<RelDataType> inputTypes) {
    chalk.planner.catalog.UserFunction declaredAggregate =
        UserOperators.declarationOf(call.getAggregation());
    if (declaredAggregate != null && !canPushNative(declaredAggregate)) {
      return false;
    }
    AggregateFunctionId id = FunctionMapping.tryAggregateOf(call);
    if (id == null || id == AggregateFunctionId.AGGREGATE_FUNCTION_ID_UNSPECIFIED) {
      return false;
    }
    // BOOL_AND and BOOL_OR are MIN and MAX over booleans, so a source that declares those answers
    // these, where its dialect is known to have a spelling for them (F265).
    if (id == AggregateFunctionId.AGGREGATE_FUNCTION_ID_BOOL_AND) {
      id = AggregateFunctionId.AGGREGATE_FUNCTION_ID_MIN;
    } else if (id == AggregateFunctionId.AGGREGATE_FUNCTION_ID_BOOL_OR) {
      id = AggregateFunctionId.AGGREGATE_FUNCTION_ID_MAX;
    }
    if (SourceDialects.isBooleanExtremum(call) && SourceDialects.booleanExtremum(dialect(), call) == null) {
      return false;
    }
    if (!pushableAggregates.contains(id)) {
      return false;
    }
    if (call.isApproximate() && !profile.getApproximateDistinctCount()) {
      return false;
    }
    if (call.isDistinct() && !supportsDistinct()) {
      return false;
    }
    if (call.ignoreNulls() && id == AggregateFunctionId.AGGREGATE_FUNCTION_ID_ARRAY_AGG) {
      return false;
    }
    if (ordersStrings(call, id, inputTypes)) {
      return false;
    }
    for (RelFieldCollation key : call.getCollation().getFieldCollations()) {
      // A list's key is written with its NULLs' place whether or not it can be NULL.
      if (!nullPlacementHonoured(key, null)) {
        return false;
      }
    }
    for (int argument : call.getArgList()) {
      if (argument < 0 || argument >= inputTypes.size()) {
        return false;
      }
      RelDataType type = inputTypes.get(argument);
      if (call.isDistinct() && isCharacter(type) && !equalityIsChalks()) {
        return false;
      }
      if (truncates(type)
          && !(type.getSqlTypeName() == SqlTypeName.DECIMAL
              && isSummingAggregate(id)
              && takesAnyDecimalOfTheSources())) {
        return false;
      }
      if (org.apache.calcite.sql.type.SqlTypeUtil.isBinary(type)
          && (id == AggregateFunctionId.AGGREGATE_FUNCTION_ID_MIN
              || id == AggregateFunctionId.AGGREGATE_FUNCTION_ID_MAX)
          && capabilities.getQueryLanguage() == QueryLanguage.QUERY_LANGUAGE_SQL
          && !SourceDialects.hasAnExtremumOfBytes(dialect())
          && !claimedOverBytes()) {
        return false;
      }
      if (type.getSqlTypeName() == SqlTypeName.UUID
          && (id == AggregateFunctionId.AGGREGATE_FUNCTION_ID_MIN
              || id == AggregateFunctionId.AGGREGATE_FUNCTION_ID_MAX)
          && capabilities.getQueryLanguage() == QueryLanguage.QUERY_LANGUAGE_SQL
          && !SourceDialects.hasAnExtremumOfUuids(dialect())) {
        return false;
      }
    }
    return true;
  }

  /**
   * Whether this aggregate's answer depends on how strings are ordered, under a collation that is not
   * Chalk's (F325): {@code MIN} or {@code MAX} of a string, or any aggregate ordered {@code WITHIN
   * GROUP} by a string. A source that orders by a locale answers {@code MIN('a', 'B')} as {@code 'a'},
   * where Chalk, ordering by code point, answers {@code 'B'}; measured on PostgreSQL 16 under
   * en_US.UTF-8, which the PostgreSQL preset's {@code LOCALE} describes. D89 already kept a string sort
   * and a string range in Chalk for this reason; an aggregate that orders was the gap.
   */
  private boolean ordersStrings(
      AggregateCall call, AggregateFunctionId id, List<RelDataType> inputTypes) {
    if (binaryCollation()) {
      return false;
    }
    if (id == AggregateFunctionId.AGGREGATE_FUNCTION_ID_MIN
        || id == AggregateFunctionId.AGGREGATE_FUNCTION_ID_MAX) {
      for (int argument : call.getArgList()) {
        if (argument >= 0 && argument < inputTypes.size() && isCharacter(inputTypes.get(argument))) {
          return true;
        }
      }
    }
    for (RelFieldCollation field : call.getCollation().getFieldCollations()) {
      int index = field.getFieldIndex();
      if (index >= 0 && index < inputTypes.size() && isCharacter(inputTypes.get(index))) {
        return true;
      }
    }
    return false;
  }

  private static boolean isSummingAggregate(AggregateFunctionId id) {
    return id == AggregateFunctionId.AGGREGATE_FUNCTION_ID_SUM
        || id == AggregateFunctionId.AGGREGATE_FUNCTION_ID_AVG;
  }

  /**
   * Grouping keys: plain columns only (§2), and never a string the source groups otherwise, because
   * two values Chalk sees as different could land in one group (D89). Grouping is equality, so a
   * collation whose equality is byte-wise groups as Chalk does whatever its order (design 88).
   */
  public boolean canGroupBy(List<Integer> keys, List<RelDataType> inputTypes) {
    for (int key : keys) {
      if (key < 0 || key >= inputTypes.size()) {
        return false;
      }
      RelDataType type = inputTypes.get(key);
      if (isCharacter(type) && !equalityIsChalks()) {
        return false;
      }
      if (truncates(type)) {
        return false;
      }
    }
    return true;
  }

  /** Whether a join of this type may be pushed at all. */
  public boolean canPushJoin(org.apache.calcite.rel.core.JoinRelType type) {
    if (off(DisabledCapability.DISABLED_CAPABILITY_JOIN)) {
      return false;
    }
    return switch (type) {
      case INNER -> capabilities.getSupportsInnerJoin();
      case LEFT, RIGHT -> capabilities.getSupportsOuterJoin();
      case FULL -> capabilities.getSupportsOuterJoin()
          && measuredOrNotSql(SourceDialects.writesFullJoin(dialect()));
      case SEMI, ANTI -> capabilities.getSupportsSemiAntiJoin();
      default -> false;
    };
  }

  /**
   * {@code max_pushdown_rows}: a ceiling on the rows a pushed subtree is estimated to hand back.
   * Zero means unlimited. The rules check it against the subtree they would create, which is what
   * makes corpus query 10 push a filter and stop rather than push the aggregate above it.
   */
  public boolean withinRowCeiling(double estimatedRows) {
    long ceiling = capabilities.getMaxPushdownRows();
    return ceiling <= 0 || estimatedRows <= ceiling;
  }

  /** A stable description for plan text and diagnostics. */
  @Override
  public String toString() {
    return "PushdownGate(" + capabilities.getQueryLanguage() + ", " + profile.getDialect() + ")";
  }
}
