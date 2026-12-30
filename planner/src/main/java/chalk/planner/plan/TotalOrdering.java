package chalk.planner.plan;

import chalk.planner.rpc.v1.TotalOrderingPolicy;
import chalk.planner.rpc.v1.TotalOrderingReason;
import java.util.ArrayList;
import java.util.EnumSet;
import java.util.List;
import java.util.Set;
import org.apache.calcite.rel.RelCollation;
import org.apache.calcite.rel.RelFieldCollation;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.core.Aggregate;
import org.apache.calcite.rel.core.AggregateCall;
import org.apache.calcite.rel.core.Filter;
import org.apache.calcite.rel.core.Project;
import org.apache.calcite.rel.core.Sort;
import org.apache.calcite.rel.core.TableScan;
import org.apache.calcite.rel.core.Window;
import org.apache.calcite.rel.logical.LogicalSort;
import org.apache.calcite.rel.logical.LogicalWindow;
import org.apache.calcite.rel.metadata.RelMetadataQuery;
import org.apache.calcite.rex.RexInputRef;
import org.apache.calcite.rex.RexLiteral;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexOver;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.rex.RexSubQuery;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.util.ImmutableBitSet;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * Whether a statement is totally ordered, and what leaves its order open (design 86, D385): whether
 * its answer can depend on an order SQL leaves unspecified, and so differ from one run to the next:
 * under the same plan, as a database's scans, parallel work and hashing vary, and more so when the
 * plan changes.
 *
 * <p>A statement's <b>rows</b> are total when the statement and the catalog's declarations fix every
 * row it returns, and its <b>order</b> is total when they also fix the order the rows come in.
 * Floating-point summation is tolerated: a {@code SUM} over {@code DOUBLE} may differ in its last
 * digits with the order its values were added in, and that is not a reason here.
 *
 * <p>Read on the logical plan, after the rewrite stage and decorrelation and before the search, so
 * that it is about the statement and the catalog rather than about whichever plan is chosen: a plan
 * swap cannot change it.
 *
 * <p>First the plan is {@linkplain #stabilise stabilised}: an open row limit, or an open first row
 * written as a {@code ROW_NUMBER()} window as Calcite decorrelates one, whose input is one table
 * through filters and projections, is given that table's declared order where the order covers a
 * unique key, as if the statement had said {@code ORDER BY} those keys. Every run, under every plan,
 * then chooses the same rows. Then it is {@linkplain #assess assessed}, and what is left is reported.
 */
public final class TotalOrdering {
  private TotalOrdering() {}

  /** What a request asked for: nothing, a report, or a refusal of what is left open. */
  public enum Policy {
    OFF,
    REPORT,
    REQUIRE;

    public static Policy of(TotalOrderingPolicy policy) {
      return switch (policy) {
        case TOTAL_ORDERING_POLICY_REPORT -> REPORT;
        case TOTAL_ORDERING_POLICY_REQUIRE -> REQUIRE;
        default -> OFF;
      };
    }
  }

  /** A row limit with no {@code ORDER BY}. */
  public static final String UNORDERED_ROW_LIMIT = "UnorderedRowLimit";
  /** A row limit whose {@code ORDER BY} ties. */
  public static final String TIED_ROW_LIMIT = "TiedRowLimit";
  /** A window function whose value depends on the order among rows its window ties. */
  public static final String TIED_WINDOW = "TiedWindow";
  /** An aggregate whose value depends on an order it is not given. */
  public static final String UNORDERED_AGGREGATE = "UnorderedAggregate";
  /** A result of more than one row with no {@code ORDER BY}. */
  public static final String UNORDERED_RESULT = "UnorderedResult";
  /** A result whose {@code ORDER BY} ties. */
  public static final String TIED_RESULT = "TiedResult";

  /** One thing that leaves an answer open. */
  public record Reason(String kind, String operator, List<String> columns) {
    boolean aboutRows() {
      return !kind.equals(UNORDERED_RESULT) && !kind.equals(TIED_RESULT);
    }

    TotalOrderingReason toProto() {
      return TotalOrderingReason.newBuilder()
          .setKind(kind)
          .setOperator(operator)
          .addAllColumns(columns)
          .build();
    }

    String describe() {
      return columns.isEmpty()
          ? kind + " at " + operator
          : kind + " at " + operator + " over " + String.join(", ", columns);
    }
  }

  /** Whether the rows and the order are total, and what leaves them open. */
  public record Assessment(boolean rowsTotal, boolean orderTotal, List<Reason> reasons) {
    public boolean total() {
      return rowsTotal && orderTotal;
    }

    public chalk.planner.rpc.v1.TotalOrdering toProto() {
      chalk.planner.rpc.v1.TotalOrdering.Builder message =
          chalk.planner.rpc.v1.TotalOrdering.newBuilder()
              .setRowsTotal(rowsTotal)
              .setOrderTotal(orderTotal);
      for (Reason reason : reasons) {
        message.addReasons(reason.toProto());
      }
      return message.build();
    }

    /** Each reason on a line of its own, for a refusal's message. */
    public String describe() {
      List<String> lines = new ArrayList<>(reasons.size());
      for (Reason reason : reasons) {
        lines.add(reason.describe());
      }
      return String.join("; ", lines);
    }
  }

  /**
   * The window functions an order among tied rows decides: which row is numbered first, which value
   * is first, last, nth, or the one before or after. Adding an order to a window of these chooses
   * among answers the statement allows; adding one to {@code RANK} or a {@code RANGE} aggregate
   * would change an answer the statement fixed, so a group holding anything else is not stabilised.
   */
  private static final Set<SqlKind> ROW_CHOOSING =
      EnumSet.of(
          SqlKind.ROW_NUMBER,
          SqlKind.NTILE,
          SqlKind.FIRST_VALUE,
          SqlKind.LAST_VALUE,
          SqlKind.NTH_VALUE,
          SqlKind.LAG,
          SqlKind.LEAD);

  /** Functions a tie never changes: peers rank alike. */
  private static final Set<SqlKind> RANKING =
      EnumSet.of(SqlKind.RANK, SqlKind.DENSE_RANK, SqlKind.PERCENT_RANK, SqlKind.CUME_DIST);

  /** Aggregates whose value depends on the order their rows are taken in. */
  private static final Set<SqlKind> ORDER_SENSITIVE_AGGREGATES =
      EnumSet.of(
          SqlKind.LISTAGG,
          SqlKind.STRING_AGG,
          SqlKind.ARRAY_AGG,
          SqlKind.ARRAY_CONCAT_AGG,
          SqlKind.ANY_VALUE,
          SqlKind.FIRST_VALUE,
          SqlKind.LAST_VALUE);

  /** A statement refused under {@link Policy#REQUIRE} because it is not totally ordered. */
  public static final class NotTotallyOrderedException extends RuntimeException
      implements chalk.planner.Coded {
    private static final long serialVersionUID = 1L;

    private final transient Assessment assessment;

    public NotTotallyOrderedException(Assessment assessment) {
      super(
          "The statement is not totally ordered, and this request requires total ordering: "
              + assessment.describe()
              + ". Give each an ORDER BY that decides every row, or declare the key or the order"
              + " its table has.");
      this.assessment = assessment;
    }

    public Assessment assessment() {
      return assessment;
    }

    @Override
    public chalk.planner.ErrorCode code() {
      return chalk.planner.ErrorCode.NOT_TOTALLY_ORDERED;
    }
  }

  // ------------------------------------------------------------------------------- stabilising

  /**
   * {@code rel} with every open row limit and every open row-choosing window that a declared order
   * can fix given that order, bottom-up.
   */
  public static RelNode stabilise(RelNode rel, RelMetadataQuery mq) {
    List<RelNode> inputs = rel.getInputs();
    List<RelNode> stabilised = new ArrayList<>(inputs.size());
    boolean changed = false;
    for (RelNode input : inputs) {
      RelNode next = stabilise(input, mq);
      changed |= next != input;
      stabilised.add(next);
    }
    RelNode node = changed ? rel.copy(rel.getTraitSet(), stabilised) : rel;

    if (node instanceof LogicalSort sort
        && (sort.fetch != null || sort.offset != null)
        && sort.getCollation().getFieldCollations().isEmpty()) {
      RelNode rebuilt = stabiliseLimit(sort, mq);
      return rebuilt == null ? node : rebuilt;
    }

    if (node instanceof LogicalWindow window) {
      List<Window.Group> groups = new ArrayList<>(window.groups.size());
      boolean regrouped = false;
      for (Window.Group group : window.groups) {
        RelCollation declared =
            group.orderKeys.getFieldCollations().isEmpty() && choosesRows(group)
                ? declaredOrder(window.getInput(), mq)
                : null;
        if (declared == null) {
          groups.add(group);
          continue;
        }
        groups.add(
            new Window.Group(
                group.keys,
                group.isRows,
                group.lowerBound,
                group.upperBound,
                group.exclude,
                declared,
                group.aggCalls));
        regrouped = true;
      }
      if (regrouped) {
        return LogicalWindow.create(
            window.getTraitSet(),
            window.getHints(),
            window.getInput(),
            window.constants,
            window.getRowType(),
            groups);
      }
    }
    return node;
  }

  /**
   * An open row limit over one table, through filters and projections, ordered by the table's
   * declared order where it covers a unique key; else null. The limit stays where it is, above the
   * filters, since a limit does not commute with a filter. A projection between it and the table that
   * drops the key is given the key back, carried up to the limit, and dropped again above it.
   */
  private static @Nullable RelNode stabiliseLimit(LogicalSort sort, RelMetadataQuery mq) {
    List<RelNode> chain = new ArrayList<>();
    RelNode node = sort.getInput();
    while (node instanceof Filter || node instanceof Project) {
      if (node instanceof Project project && RexOver.containsOver(project.getProjects(), null)) {
        return null;
      }
      chain.add(node);
      node = node.getInput(0);
    }
    if (!(node instanceof TableScan)) {
      return null;
    }
    RelCollation declared = declaredOrder(node, mq);
    if (declared == null) {
      return null;
    }

    // Carry the key up from the table: at each level, where each key field is now.
    List<Integer> keys = new ArrayList<>(declared.getKeys());
    RelNode rebuilt = node;
    for (int i = chain.size() - 1; i >= 0; i--) {
      RelNode level = chain.get(i);
      if (level instanceof Filter filter) {
        rebuilt = filter.copy(filter.getTraitSet(), List.of(rebuilt));
        continue;
      }
      Project project = (Project) level;
      List<RexNode> projects = new ArrayList<>(project.getProjects());
      List<String> names = new ArrayList<>(project.getRowType().getFieldNames());
      List<Integer> above = new ArrayList<>(keys.size());
      for (int key : keys) {
        int at = -1;
        for (int j = 0; j < projects.size(); j++) {
          if (projects.get(j) instanceof RexInputRef ref && ref.getIndex() == key) {
            at = j;
            break;
          }
        }
        if (at < 0) {
          at = projects.size();
          projects.add(RexInputRef.of(key, rebuilt.getRowType()));
          names.add("$key" + at);
        }
        above.add(at);
      }
      rebuilt =
          org.apache.calcite.rel.logical.LogicalProject.create(
              rebuilt,
              project.getHints(),
              projects,
              org.apache.calcite.sql.validate.SqlValidatorUtil.uniquify(
                  names, org.apache.calcite.sql.validate.SqlValidatorUtil.EXPR_SUGGESTER, true),
              project.getVariablesSet());
      keys = above;
    }

    List<RelFieldCollation> fields = new ArrayList<>(keys.size());
    List<RelFieldCollation> declaredFields = declared.getFieldCollations();
    for (int i = 0; i < keys.size(); i++) {
      fields.add(declaredFields.get(i).withFieldIndex(keys.get(i)));
    }
    RelNode limited =
        LogicalSort.create(
            rebuilt, org.apache.calcite.rel.RelCollations.of(fields), sort.offset, sort.fetch);

    // The columns the limit's own input had, and no key carried up for it.
    int width = sort.getInput().getRowType().getFieldCount();
    if (limited.getRowType().getFieldCount() == width) {
      return limited;
    }
    List<RexNode> kept = new ArrayList<>(width);
    for (int i = 0; i < width; i++) {
      kept.add(RexInputRef.of(i, limited.getRowType()));
    }
    return org.apache.calcite.rel.logical.LogicalProject.create(
        limited,
        List.of(),
        kept,
        sort.getInput().getRowType().getFieldNames(),
        java.util.Set.of());
  }

  /** Whether every function in the group is one a tie order decides (and so one an order refines). */
  private static boolean choosesRows(Window.Group group) {
    if (group.aggCalls.isEmpty()) {
      return false;
    }
    for (Window.RexWinAggCall call : group.aggCalls) {
      if (!ROW_CHOOSING.contains(call.getOperator().getKind())) {
        return false;
      }
    }
    return true;
  }

  /**
   * The order {@code input}'s table declares, carried through its filters and projections, when
   * {@code input} is one table read that way and the order covers a unique key; else null.
   */
  private static @Nullable RelCollation declaredOrder(RelNode input, RelMetadataQuery mq) {
    if (!oneTable(input)) {
      return null;
    }
    List<RelCollation> collations = mq.collations(input);
    if (collations == null) {
      return null;
    }
    for (RelCollation collation : collations) {
      if (!collation.getFieldCollations().isEmpty()
          && Boolean.TRUE.equals(mq.areColumnsUnique(input, ImmutableBitSet.of(collation.getKeys())))) {
        return collation;
      }
    }
    return null;
  }

  private static boolean oneTable(RelNode rel) {
    if (rel instanceof TableScan) {
      return true;
    }
    if (rel instanceof Filter || rel instanceof Project) {
      return oneTable(rel.getInput(0));
    }
    return false;
  }

  // -------------------------------------------------------------------------------- assessing

  /**
   * What leaves {@code logical}'s answer open, given the order the statement asks its result in
   * ({@code resultOrder}, in {@code logical}'s fields; empty when it asks for none).
   */
  public static Assessment assess(RelNode logical, RelCollation resultOrder, RelMetadataQuery mq) {
    return assess(logical, resultOrder, false, mq);
  }

  /**
   * As {@link #assess(RelNode, RelCollation, RelMetadataQuery)}, for a result that may be read by key.
   * A keyed result, as a standing view keeps it, is one row per key with no order of its own: the key
   * decides the order, so only what leaves rows open is a reason (design 86 §8 k).
   */
  public static Assessment assess(
      RelNode logical, RelCollation resultOrder, boolean keyedResult, RelMetadataQuery mq) {
    return assess(logical, resultOrder, keyedResult, List.of(), mq);
  }

  /** What leaves the rows of {@code logical} open, as part of a statement judged for the rest elsewhere. */
  static List<Reason> openRows(RelNode logical, RelMetadataQuery mq) {
    List<Reason> reasons = new ArrayList<>();
    walk(logical, mq, reasons);
    return reasons;
  }

  /**
   * The same for a statement planned a part at a time, where {@code logical} reads each part as rows it
   * knows nothing of the making of: {@code below} is what those parts leave open.
   */
  static Assessment assess(
      RelNode logical,
      RelCollation resultOrder,
      boolean keyedResult,
      List<Reason> below,
      RelMetadataQuery mq) {
    List<Reason> reasons = new ArrayList<>();
    walk(logical, mq, reasons);
    reasons.addAll(below);

    if (!keyedResult && !unique(logical, List.of(), mq)) {
      if (resultOrder.getFieldCollations().isEmpty()) {
        reasons.add(new Reason(UNORDERED_RESULT, "SELECT", List.of()));
      } else if (!unique(logical, resultOrder.getKeys(), mq)) {
        reasons.add(new Reason(TIED_RESULT, "ORDER BY", names(logical, resultOrder.getKeys())));
      }
    }

    boolean rowsTotal = true;
    boolean orderTotal = true;
    for (Reason reason : reasons) {
      if (reason.aboutRows()) {
        rowsTotal = false;
      } else {
        orderTotal = false;
      }
    }
    return new Assessment(rowsTotal, orderTotal, List.copyOf(reasons));
  }

  private static void walk(RelNode rel, RelMetadataQuery mq, List<Reason> reasons) {
    if (rel instanceof Sort sort && (sort.fetch != null || sort.offset != null)) {
      rowLimit(sort, mq, reasons);
    } else if (rel instanceof Window window) {
      for (Window.Group group : window.groups) {
        window(window.getInput(), group, mq, reasons);
      }
    } else if (rel instanceof Aggregate aggregate) {
      aggregate(aggregate, mq, reasons);
    } else if (rel instanceof Project project) {
      for (RexNode expression : project.getProjects()) {
        overs(project.getInput(), expression, mq, reasons);
      }
    }

    // A sub-query decorrelation left in an expression is still part of the statement.
    rel.accept(
        new RexShuttle() {
          @Override
          public RexNode visitSubQuery(RexSubQuery subQuery) {
            walk(subQuery.rel, mq, reasons);
            return subQuery;
          }
        });
    for (RelNode input : rel.getInputs()) {
      walk(input, mq, reasons);
    }
  }

  private static void rowLimit(Sort sort, RelMetadataQuery mq, List<Reason> reasons) {
    String operator = sort.fetch == null ? "OFFSET" : "LIMIT";
    RelNode input = sort.getInput();
    boolean keepsAll = sort.offset == null && keepsEveryRow(input, sort.fetch, mq);
    List<Integer> keys = sort.getCollation().getKeys();
    if (keys.isEmpty()) {
      if (!keepsAll && !unique(input, keys, mq)) {
        reasons.add(new Reason(UNORDERED_ROW_LIMIT, operator, List.of()));
      }
      return;
    }
    if (!keepsAll && !unique(input, keys, mq)) {
      reasons.add(new Reason(TIED_ROW_LIMIT, operator, names(input, keys)));
    }
  }

  /** Whether a {@code LIMIT} of {@code fetch} rows keeps every row its input can have. */
  private static boolean keepsEveryRow(RelNode input, @Nullable RexNode fetch, RelMetadataQuery mq) {
    if (!(fetch instanceof RexLiteral literal)) {
      return false;
    }
    Number count = literal.getValueAs(Number.class);
    Double max = mq.getMaxRowCount(input);
    return count != null && max != null && max <= count.doubleValue();
  }

  private static void window(
      RelNode input, Window.Group group, RelMetadataQuery mq, List<Reason> reasons) {
    String sensitive = null;
    for (Window.RexWinAggCall call : group.aggCalls) {
      SqlKind kind = call.getOperator().getKind();
      if (RANKING.contains(kind)) {
        continue;
      }
      boolean wholePartition = group.lowerBound.isUnbounded() && group.upperBound.isUnbounded();
      if (ROW_CHOOSING.contains(kind) || (group.isRows && !wholePartition)) {
        sensitive = call.getOperator().getName();
        break;
      }
    }
    if (sensitive == null) {
      return;
    }
    List<Integer> keys = new ArrayList<>(group.keys.asList());
    for (RelFieldCollation field : group.orderKeys.getFieldCollations()) {
      keys.add(field.getFieldIndex());
    }
    if (!unique(input, keys, mq)) {
      reasons.add(new Reason(TIED_WINDOW, sensitive, names(input, keys)));
    }
  }

  /** A window left in a projection, where its keys are plain columns; any other is reported. */
  private static void overs(
      RelNode input, RexNode expression, RelMetadataQuery mq, List<Reason> reasons) {
    expression.accept(
        new RexShuttle() {
          @Override
          public RexNode visitOver(RexOver over) {
            SqlKind kind = over.getOperator().getKind();
            if (!ROW_CHOOSING.contains(kind)) {
              return over;
            }
            List<Integer> keys = new ArrayList<>();
            boolean plain = true;
            for (RexNode key : over.getWindow().partitionKeys) {
              plain &= key instanceof RexInputRef;
              if (key instanceof RexInputRef ref) {
                keys.add(ref.getIndex());
              }
            }
            for (var key : over.getWindow().orderKeys) {
              plain &= key.left instanceof RexInputRef;
              if (key.left instanceof RexInputRef ref) {
                keys.add(ref.getIndex());
              }
            }
            if (!plain || !unique(input, keys, mq)) {
              reasons.add(new Reason(TIED_WINDOW, over.getOperator().getName(), names(input, keys)));
            }
            return over;
          }
        });
  }

  private static void aggregate(Aggregate aggregate, RelMetadataQuery mq, List<Reason> reasons) {
    RelNode input = aggregate.getInput();
    // A group of at most one row has nothing to order.
    if (unique(input, aggregate.getGroupSet().asList(), mq)) {
      return;
    }
    for (AggregateCall call : aggregate.getAggCallList()) {
      if (!ORDER_SENSITIVE_AGGREGATES.contains(call.getAggregation().getKind())) {
        continue;
      }
      List<Integer> keys = new ArrayList<>(aggregate.getGroupSet().asList());
      keys.addAll(call.getCollation().getKeys());
      if (call.getCollation().getFieldCollations().isEmpty() || !unique(input, keys, mq)) {
        reasons.add(
            new Reason(
                UNORDERED_AGGREGATE,
                call.getAggregation().getName(),
                names(input, call.getCollation().getKeys())));
      }
    }
  }

  private static boolean atMostOneRow(RelNode rel, RelMetadataQuery mq) {
    Double max = mq.getMaxRowCount(rel);
    return max != null && max <= 1;
  }

  /**
   * Whether no two rows of {@code rel} agree on {@code keys}. With no keys, whether it has at most one
   * row, which Calcite also knows of a filter that fixes a unique key to a constant.
   */
  private static boolean unique(RelNode rel, List<Integer> keys, RelMetadataQuery mq) {
    if (atMostOneRow(rel, mq)) {
      return true;
    }
    ImmutableBitSet columns = ImmutableBitSet.of(keys);
    return Boolean.TRUE.equals(mq.areColumnsUnique(rel, columns)) || derived(rel, columns, mq);
  }

  /**
   * Uniqueness Calcite's metadata does not see, read here and nowhere else so that no plan moves:
   * through a window, which passes its input's columns through; the first row of each partition, as
   * Calcite decorrelates a first-row sub-query (a filter keeping {@code ROW_NUMBER() <= 1}), which
   * leaves one row per partition; and through a projection, a sort and a join, so that the two meet
   * a parent's key.
   */
  private static boolean derived(RelNode rel, ImmutableBitSet keys, RelMetadataQuery mq) {
    // An entitlement barrier passes its input's rows and columns through as they are, and says so by
    // delegating its metadata; what the input decides, the barrier keeps.
    if (rel instanceof org.apache.calcite.rel.metadata.DelegatingMetadataRel delegating) {
      return unique(delegating.getMetadataDelegateRel(), keys.asList(), mq);
    }
    // A computed key is set aside: if the plain columns among the keys decide every row, more keys
    // cannot make two rows tie. With none left, the input must have at most one row.
    if (rel instanceof Project project) {
      ImmutableBitSet.Builder below = ImmutableBitSet.builder();
      for (int key : keys) {
        if (project.getProjects().get(key) instanceof RexInputRef ref) {
          below.set(ref.getIndex());
        }
      }
      return unique(project.getInput(), below.build().asList(), mq);
    }
    // So is a window's own output: the columns it passes through must decide every row.
    if (rel instanceof Window window) {
      int passed = window.getInput().getRowType().getFieldCount();
      return unique(
          window.getInput(), keys.asList().stream().filter(key -> key < passed).toList(), mq);
    }
    if (rel instanceof Filter filter) {
      ImmutableBitSet partition = firstRowPartition(filter);
      if (partition != null && keys.contains(partition)) {
        return true;
      }
      return unique(filter.getInput(), keys.asList(), mq);
    }
    if (rel instanceof Sort sort) {
      return unique(sort.getInput(), keys.asList(), mq);
    }
    if (rel instanceof org.apache.calcite.rel.core.Join join) {
      return joined(join, keys, mq);
    }
    return false;
  }

  /**
   * Whether a join's output is unique on {@code keys}: one side unique on its part of them, and each
   * of its rows meeting at most one row of the other, which is unique on its join keys.
   */
  private static boolean joined(
      org.apache.calcite.rel.core.Join join, ImmutableBitSet keys, RelMetadataQuery mq) {
    org.apache.calcite.rel.core.JoinRelType type = join.getJoinType();
    if (!type.projectsRight()) {
      return unique(join.getLeft(), keys.asList(), mq);
    }
    int leftCount = join.getLeft().getRowType().getFieldCount();
    List<Integer> leftKeys = new ArrayList<>();
    List<Integer> rightKeys = new ArrayList<>();
    for (int key : keys) {
      if (key < leftCount) {
        leftKeys.add(key);
      } else {
        rightKeys.add(key - leftCount);
      }
    }
    org.apache.calcite.rel.core.JoinInfo info = join.analyzeCondition();
    boolean leftUnique = !leftKeys.isEmpty() && unique(join.getLeft(), leftKeys, mq);
    boolean rightUnique = !rightKeys.isEmpty() && unique(join.getRight(), rightKeys, mq);
    if (leftUnique && rightUnique) {
      return true;
    }
    // A key on one side decides that side's whole row, its join keys among it, and the join's
    // equality carries them to the other side's join keys: so the other side's columns need only be
    // unique beside its join keys (design 86 §8 l). Not where the other side's rows can stand
    // unmatched, since those would share the keyed side's nulls.
    if (leftUnique
        && (type == org.apache.calcite.rel.core.JoinRelType.INNER
            || type == org.apache.calcite.rel.core.JoinRelType.LEFT)
        && !info.rightKeys.isEmpty()
        && unique(join.getRight(), union(rightKeys, info.rightKeys), mq)) {
      return true;
    }
    if (rightUnique
        && (type == org.apache.calcite.rel.core.JoinRelType.INNER
            || type == org.apache.calcite.rel.core.JoinRelType.RIGHT)
        && !info.leftKeys.isEmpty()
        && unique(join.getLeft(), union(leftKeys, info.leftKeys), mq)) {
      return true;
    }
    boolean eachLeftMeetsOneRight =
        !info.rightKeys.isEmpty() && unique(join.getRight(), info.rightKeys, mq);
    boolean eachRightMeetsOneLeft =
        !info.leftKeys.isEmpty() && unique(join.getLeft(), info.leftKeys, mq);
    boolean leftKept = type == org.apache.calcite.rel.core.JoinRelType.INNER
        || type == org.apache.calcite.rel.core.JoinRelType.LEFT;
    boolean rightKept = type == org.apache.calcite.rel.core.JoinRelType.INNER
        || type == org.apache.calcite.rel.core.JoinRelType.RIGHT;
    return (leftUnique && eachLeftMeetsOneRight && leftKept)
        || (rightUnique && eachRightMeetsOneLeft && rightKept);
  }

  private static List<Integer> union(List<Integer> columns, List<Integer> more) {
    return ImmutableBitSet.of(columns).union(ImmutableBitSet.of(more)).asList();
  }

  /**
   * The partition, in the filter's own columns, of a {@code ROW_NUMBER()} the filter keeps to its
   * first row (at most 1, below 2, or equal to 1), through at most a projection over the window; else
   * null.
   */
  private static @Nullable ImmutableBitSet firstRowPartition(Filter filter) {
    RelNode input = filter.getInput();
    Project project = input instanceof Project p ? p : null;
    RelNode below = project == null ? input : project.getInput();
    if (!(below instanceof Window window)) {
      return null;
    }
    for (RexNode conjunct : org.apache.calcite.plan.RelOptUtil.conjunctions(filter.getCondition())) {
      Integer field = firstRowField(conjunct);
      if (field == null) {
        continue;
      }
      int windowField = field;
      if (project != null) {
        if (!(project.getProjects().get(field) instanceof RexInputRef ref)) {
          continue;
        }
        windowField = ref.getIndex();
      }
      ImmutableBitSet partition = rowNumberPartition(window, windowField);
      if (partition == null) {
        continue;
      }
      if (project == null) {
        return partition;
      }
      ImmutableBitSet.Builder above = ImmutableBitSet.builder();
      for (int key : partition) {
        int found = -1;
        for (int i = 0; i < project.getProjects().size(); i++) {
          if (project.getProjects().get(i) instanceof RexInputRef ref && ref.getIndex() == key) {
            found = i;
            break;
          }
        }
        if (found < 0) {
          return null;
        }
        above.set(found);
      }
      return above.build();
    }
    return null;
  }

  /** The field a condition keeps to its first row: {@code $i <= 1}, {@code $i < 2}, {@code $i = 1}. */
  private static @Nullable Integer firstRowField(RexNode conjunct) {
    if (!(conjunct instanceof org.apache.calcite.rex.RexCall call)
        || call.getOperands().size() != 2
        || !(call.getOperands().get(0) instanceof RexInputRef ref)
        || !(call.getOperands().get(1) instanceof RexLiteral literal)) {
      return null;
    }
    Number bound = literal.getValueAs(Number.class);
    if (bound == null) {
      return null;
    }
    boolean first =
        switch (call.getKind()) {
          case LESS_THAN_OR_EQUAL, EQUALS -> bound.doubleValue() == 1;
          case LESS_THAN -> bound.doubleValue() == 2;
          default -> false;
        };
    return first ? ref.getIndex() : null;
  }

  /** The partition of the {@code ROW_NUMBER()} a window writes at {@code field}, or null. */
  private static @Nullable ImmutableBitSet rowNumberPartition(Window window, int field) {
    int at = window.getInput().getRowType().getFieldCount();
    for (Window.Group group : window.groups) {
      for (Window.RexWinAggCall call : group.aggCalls) {
        if (at == field) {
          return call.getOperator().getKind() == SqlKind.ROW_NUMBER ? group.keys : null;
        }
        at++;
      }
    }
    return null;
  }

  private static List<String> names(RelNode rel, List<Integer> keys) {
    List<String> fields = rel.getRowType().getFieldNames();
    List<String> names = new ArrayList<>(keys.size());
    for (int key : keys) {
      names.add(key < fields.size() ? fields.get(key) : "$" + key);
    }
    return List.copyOf(names);
  }
}
