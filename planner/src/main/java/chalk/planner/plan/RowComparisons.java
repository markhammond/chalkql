package chalk.planner.plan;

import chalk.planner.types.ChalkTypeSystem;
import chalk.planner.types.DecimalsApart;
import java.util.ArrayList;
import java.util.HashSet;
import java.util.List;
import java.util.Set;
import org.apache.calcite.jdbc.JavaTypeFactoryImpl;
import org.apache.calcite.plan.RelOptPredicateList;
import org.apache.calcite.plan.RelOptUtil;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.rex.RexSimplify;
import org.apache.calcite.rex.RexUnknownAs;
import org.apache.calcite.rex.RexUtil;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlOperator;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * A comparison of two rows, {@code (ts, id) > (?, ?)}, at each stage of planning (F363, D390).
 *
 * <p>SQL compares rows left to right: the first pair that differs, or holds a NULL, decides, and a
 * NULL leaves the answer unknown. A statement's row comparison is planned as one: {@code >} over two
 * {@code ROW} calls of equal length, each pair already in one type ({@link #make}). ChalkQL's
 * executors evaluate it as one ({@code FUNCTION_ID_ROW_GT} and its kin), comparing each pair only
 * where the pairs before it tied, and PostgreSQL is sent it as written, which it answers from an index on the same columns by
 * seeking straight to the row (measured 2026-12-18: 4 buffers against 732 for a page deep inside one
 * of ten tenants over two million rows).
 *
 * <p>Where a row comparison is not sent as written, it is sent as the comparisons of its values
 * ({@link #expand}), {@code a >= x AND (a > x OR (a = x AND b > y))}: the same condition, NULLs
 * included, with the first pair's bound in front so a database can still seek to it. An in-process
 * index seeks on that bound ({@link #withLeadingBounds}), the row comparison checking the rest.
 */
public final class RowComparisons {

  /** Builds the comparisons a gate is asked about; their types are their operands' own. */
  private static final RexBuilder CHECKS =
      new RexBuilder(new JavaTypeFactoryImpl(ChalkTypeSystem.INSTANCE));

  private RowComparisons() {}

  /** Whether this is an ordering comparison of two rows, as {@link #make} writes one. */
  public static boolean is(RexNode node) {
    return node instanceof RexCall call
        && ordering(call.getKind())
        && call.getOperands().size() == 2
        && call.getOperands().get(0).getKind() == SqlKind.ROW
        && call.getOperands().get(1).getKind() == SqlKind.ROW
        && ((RexCall) call.getOperands().get(0)).getOperands().size()
            == ((RexCall) call.getOperands().get(1)).getOperands().size();
  }

  /** Whether {@code node} holds a row comparison anywhere. */
  public static boolean within(RexNode node) {
    return RexUtil.find(SqlKind.ROW).anyContain(List.of(node));
  }

  static boolean ordering(SqlKind kind) {
    return kind == SqlKind.LESS_THAN
        || kind == SqlKind.LESS_THAN_OR_EQUAL
        || kind == SqlKind.GREATER_THAN
        || kind == SqlKind.GREATER_THAN_OR_EQUAL;
  }

  /** A row comparison's left row's values. */
  public static List<RexNode> left(RexCall call) {
    return ((RexCall) call.getOperands().get(0)).getOperands();
  }

  /** A row comparison's right row's values. */
  public static List<RexNode> right(RexCall call) {
    return ((RexCall) call.getOperands().get(1)).getOperands();
  }

  /** The type a pair is compared in, or null to compare the two as they are (F511). */
  public static @Nullable RelDataType sharedType(RexBuilder rex, RexNode a, RexNode b) {
    return DecimalsApart.apart(a.getType(), b.getType())
        ? null
        : rex.getTypeFactory().leastRestrictive(List.of(a.getType(), b.getType()));
  }

  /**
   * The rows {@code left} and {@code right} compared by {@code kind}, each pair in a type both fit.
   * A row of one value is that value's comparison.
   */
  public static RexNode make(RexBuilder rex, SqlKind kind, List<RexNode> left, List<RexNode> right) {
    List<RexNode> l = new ArrayList<>();
    List<RexNode> r = new ArrayList<>();
    for (int i = 0; i < left.size(); i++) {
      RexNode a = left.get(i);
      RexNode b = right.get(i);
      RelDataType both = sharedType(rex, a, b);
      if (both != null) {
        a = rex.ensureType(both, a, true);
        b = rex.ensureType(both, b, true);
      }
      l.add(a);
      r.add(b);
    }
    if (l.size() == 1) {
      return rex.makeCall(operator(kind), l.get(0), r.get(0));
    }
    return rex.makeCall(
        operator(kind),
        rex.makeCall(SqlStdOperatorTable.ROW, l),
        rex.makeCall(SqlStdOperatorTable.ROW, r));
  }

  /**
   * The row comparison as the comparisons of its values: the last pair under the comparison as
   * written, and each pair before it as its bound AND either strictly past it, or equal to it and
   * the rest in order. Three-valued logic answers a NULL exactly as the row comparison does.
   */
  public static RexNode expand(RexBuilder rex, RexCall call) {
    RexNode expanded = ordered(rex, call.getKind(), left(call), right(call), 0);
    // A NULL among the values, as a withheld column's placeholder is, makes a comparison with a NULL
    // literal, which Calcite expects simplified away (its predicates assert there is none): unknown,
    // as SQL answers it.
    boolean nulls =
        left(call).stream().anyMatch(value -> RexUtil.isNullLiteral(value, true))
            || right(call).stream().anyMatch(value -> RexUtil.isNullLiteral(value, true));
    return nulls
        ? new RexSimplify(rex, RelOptPredicateList.EMPTY, RexUtil.EXECUTOR)
            .simplifyUnknownAs(expanded, RexUnknownAs.UNKNOWN)
        : expanded;
  }

  private static RexNode ordered(
      RexBuilder rex, SqlKind kind, List<RexNode> left, List<RexNode> right, int i) {
    RexNode a = left.get(i);
    RexNode b = right.get(i);
    if (i == left.size() - 1) {
      return rex.makeCall(operator(kind), a, b);
    }
    boolean greater = kind == SqlKind.GREATER_THAN || kind == SqlKind.GREATER_THAN_OR_EQUAL;
    SqlOperator bound =
        greater ? SqlStdOperatorTable.GREATER_THAN_OR_EQUAL : SqlStdOperatorTable.LESS_THAN_OR_EQUAL;
    SqlOperator past = greater ? SqlStdOperatorTable.GREATER_THAN : SqlStdOperatorTable.LESS_THAN;
    // Composed rather than made: a longer row nests an AND in an AND, and Calcite wants each flat.
    RexNode rest =
        RexUtil.composeConjunction(
            rex,
            List.of(
                rex.makeCall(SqlStdOperatorTable.EQUALS, a, b),
                ordered(rex, kind, left, right, i + 1)));
    return RexUtil.composeConjunction(
        rex,
        List.of(
            rex.makeCall(bound, a, b),
            RexUtil.composeDisjunction(rex, List.of(rex.makeCall(past, a, b), rest))));
  }

  /** {@code node} with every row comparison in it written as the comparisons of its values. */
  public static RexNode expandAll(RexBuilder rex, RexNode node) {
    if (!within(node)) {
      return node;
    }
    return node.accept(
        new RexShuttle() {
          @Override
          public RexNode visitCall(RexCall call) {
            RexNode visited = super.visitCall(call);
            return is(visited) ? expand(rex, (RexCall) visited) : visited;
          }
        });
  }

  /**
   * The same expansion, for a gate to judge: whether a source would take each comparison of values
   * the row comparison is made of.
   */
  public static RexNode expandForCheck(RexCall call) {
    return expand(CHECKS, call);
  }

  /**
   * The bound a row comparison puts on its first value, {@code a >= x} for {@code >} and {@code
   * >=}, {@code a <= x} for {@code <} and {@code <=}: implied by it, not the same condition.
   */
  public static RexNode leadingBound(RexBuilder rex, RexCall call) {
    boolean greater =
        call.getKind() == SqlKind.GREATER_THAN || call.getKind() == SqlKind.GREATER_THAN_OR_EQUAL;
    return rex.makeCall(
        greater ? SqlStdOperatorTable.GREATER_THAN_OR_EQUAL : SqlStdOperatorTable.LESS_THAN_OR_EQUAL,
        left(call).get(0),
        right(call).get(0));
  }

  /**
   * The condition with each top-level row comparison's leading bound beside it, for an index to
   * seek on: the row comparison stays, and checks the rest of each row the seek reads.
   */
  public static List<RexNode> leadingBounds(RexBuilder rex, RexNode condition) {
    List<RexNode> bounds = new ArrayList<>();
    for (RexNode conjunct : RelOptUtil.conjunctions(condition)) {
      if (is(conjunct)) {
        bounds.add(leadingBound(rex, (RexCall) conjunct));
      }
    }
    return bounds;
  }

  /** {@code condition} without the given conjuncts, or null if nothing is left. */
  public static @Nullable RexNode without(
      RexBuilder rex, RexNode condition, List<RexNode> conjuncts) {
    Set<RexNode> drop = new HashSet<>(conjuncts);
    List<RexNode> kept = new ArrayList<>();
    for (RexNode conjunct : RelOptUtil.conjunctions(condition)) {
      if (!drop.contains(conjunct)) {
        kept.add(conjunct);
      }
    }
    return kept.isEmpty() ? null : RexUtil.composeConjunction(rex, kept);
  }

  private static SqlOperator operator(SqlKind kind) {
    return switch (kind) {
      case EQUALS -> SqlStdOperatorTable.EQUALS;
      case LESS_THAN -> SqlStdOperatorTable.LESS_THAN;
      case LESS_THAN_OR_EQUAL -> SqlStdOperatorTable.LESS_THAN_OR_EQUAL;
      case GREATER_THAN -> SqlStdOperatorTable.GREATER_THAN;
      default -> SqlStdOperatorTable.GREATER_THAN_OR_EQUAL;
    };
  }
}
