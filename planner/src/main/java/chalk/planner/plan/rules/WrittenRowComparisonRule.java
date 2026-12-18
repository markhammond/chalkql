package chalk.planner.plan.rules;

import chalk.planner.plan.RowComparisons;
import java.util.ArrayList;
import java.util.List;
import org.apache.calcite.plan.RelOptRuleCall;
import org.apache.calcite.plan.RelOptUtil;
import org.apache.calcite.plan.RelRule;
import org.apache.calcite.rel.core.Filter;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexUtil;
import org.apache.calcite.sql.SqlKind;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * A comparison of rows written out as the comparisons of its values, planned as the row comparison
 * it is (F365): {@code a > x OR (a = x AND b > y)} is {@code (a, b) > (x, y)}, which is how SQL
 * defines a row comparison, NULLs included.
 *
 * <p>A host that cannot write a row pages by keyset this way. EF Core's LINQ has no row comparison,
 * so HotChocolate's {@code ToPageAsync} writes each page as {@code a < @v OR (a = @v AND b > @w) OR
 * (a = @v AND b = @w AND c > @u)}; a grid library may write the nested form with the first pair's
 * bound in front, {@code a >= @v AND (a > @v OR (a = @v AND b > @w))}. PostgreSQL seeks its index
 * only to that bound for either and filters every row tied on {@code a}: a page halfway through a
 * million orders read 11,143 buffers, where the row comparison read 10 (measured 2026-12-18). As a
 * row comparison, PostgreSQL is sent the row and seeks straight to it, every other source is sent
 * the comparisons of values with the first pair's bound in front, and an in-process index seeks
 * that bound (D390).
 *
 * <p>Each disjunct after the first repeats the equalities of the pairs before it and compares the
 * next pair; the flat form and the nested one are the same disjunction. Every pair but the last
 * compares strictly, and the last may include equality, {@code b >= y}, making the row's {@code >=}.
 * A pair compared the other way, {@code a > x OR (a = x AND b < y)}, is written with its values
 * swapped, {@code (a, y) > (x, b)}, as a mixed order is paged. A value is anything the row does not
 * read, a literal or a parameter; the same value must be repeated in each equality, so a named
 * parameter written twice is recognised once the planner knows it is one parameter. A bound on the
 * first pair written beside it, {@code a >= x}, says nothing the row does not, and is dropped.
 */
public final class WrittenRowComparisonRule extends RelRule<ChalkRuleConfig> {

  public static final WrittenRowComparisonRule INSTANCE =
      new WrittenRowComparisonRule(
          ChalkRuleConfig.of(
              "WrittenRowComparisonRule",
              b -> b.operand(Filter.class).anyInputs(),
              WrittenRowComparisonRule::new));

  private WrittenRowComparisonRule(ChalkRuleConfig config) {
    super(config);
  }

  /** One pair: what the row reads, what it is compared with, and which way. */
  private record Pair(RexNode key, RexNode value, SqlKind kind) {
    boolean strict() {
      return kind == SqlKind.GREATER_THAN || kind == SqlKind.LESS_THAN;
    }

    boolean greater() {
      return kind == SqlKind.GREATER_THAN || kind == SqlKind.GREATER_THAN_OR_EQUAL;
    }
  }

  @Override
  public void onMatch(RelOptRuleCall call) {
    Filter filter = call.rel(0);
    RexBuilder rex = filter.getCluster().getRexBuilder();
    List<RexNode> conjuncts = RelOptUtil.conjunctions(filter.getCondition());
    if (conjuncts.stream().noneMatch(c -> c.getKind() == SqlKind.OR)) {
      return;
    }

    List<RexNode> written = new ArrayList<>(conjuncts.size());
    List<Pair> leading = new ArrayList<>();
    for (RexNode conjunct : conjuncts) {
      List<Pair> pairs =
          conjunct.getKind() == SqlKind.OR ? pairs(rex, RexUtil.expandSearch(rex, null, conjunct)) : null;
      if (pairs == null || pairs.size() < 2) {
        written.add(conjunct);
        continue;
      }
      written.add(row(rex, pairs));
      leading.add(pairs.get(0));
    }
    if (leading.isEmpty()) {
      return;
    }
    written.removeIf(conjunct -> leading.stream().anyMatch(first -> bounds(conjunct, first)));

    call.transformTo(
        filter.copy(
            filter.getTraitSet(), filter.getInput(), RexUtil.composeConjunction(rex, written)));
  }

  /**
   * The pairs a disjunction compares, in order, or null where it is not a row comparison written
   * out.
   */
  private static @Nullable List<Pair> pairs(RexBuilder rex, RexNode node) {
    if (node.getKind() != SqlKind.OR) {
      Pair last = pair(node);
      return last == null ? null : List.of(last);
    }

    List<RexNode> disjuncts = RelOptUtil.disjunctions(node);
    Pair first = null;
    for (RexNode disjunct : disjuncts) {
      Pair candidate = disjunct.getKind() == SqlKind.AND ? null : pair(disjunct);
      if (candidate != null && candidate.strict()) {
        if (first != null) {
          return null;
        }
        first = candidate;
      }
    }
    if (first == null) {
      return null;
    }

    List<RexNode> rest = new ArrayList<>(disjuncts.size() - 1);
    for (RexNode disjunct : disjuncts) {
      if (disjunct.getKind() != SqlKind.AND) {
        if (!first.equals(pair(disjunct))) {
          return null;
        }
        continue;
      }
      List<RexNode> terms = new ArrayList<>(RelOptUtil.conjunctions(disjunct));
      int tie = -1;
      for (int i = 0; i < terms.size() && tie < 0; i++) {
        if (ties(terms.get(i), first)) {
          tie = i;
        }
      }
      if (tie < 0) {
        return null;
      }
      terms.remove(tie);
      rest.add(RexUtil.composeConjunction(rex, terms));
    }
    if (rest.isEmpty()) {
      return null;
    }

    List<Pair> after = pairs(rex, RexUtil.composeDisjunction(rex, rest));
    if (after == null) {
      return null;
    }
    List<Pair> all = new ArrayList<>(after.size() + 1);
    all.add(first);
    all.addAll(after);
    return all;
  }

  /** A comparison of something the row reads with a value, oriented that way round, or null. */
  private static @Nullable Pair pair(RexNode node) {
    SqlKind kind = node.getKind();
    switch (kind) {
      case GREATER_THAN, GREATER_THAN_OR_EQUAL, LESS_THAN, LESS_THAN_OR_EQUAL -> {}
      default -> {
        return null;
      }
    }
    List<RexNode> operands = ((RexCall) node).getOperands();
    if (operands.size() != 2 || RowComparisons.is(node)) {
      return null;
    }
    RexNode left = operands.get(0);
    RexNode right = operands.get(1);
    if (reads(left) && value(right)) {
      return new Pair(left, right, kind);
    }
    if (value(left) && reads(right)) {
      return new Pair(right, left, kind.reverse());
    }
    return null;
  }

  /** Whether {@code node} is {@code key = value}, either way round. */
  private static boolean ties(RexNode node, Pair pair) {
    if (node.getKind() != SqlKind.EQUALS) {
      return false;
    }
    List<RexNode> operands = ((RexCall) node).getOperands();
    return (operands.get(0).equals(pair.key()) && operands.get(1).equals(pair.value()))
        || (operands.get(1).equals(pair.key()) && operands.get(0).equals(pair.value()));
  }

  /** Whether {@code node} is the bound the row's first pair already sets: {@code a >= x}. */
  private static boolean bounds(RexNode node, Pair first) {
    Pair bound = pair(node);
    return bound != null
        && bound.key().equals(first.key())
        && bound.value().equals(first.value())
        && bound.kind() == (first.greater() ? SqlKind.GREATER_THAN_OR_EQUAL : SqlKind.LESS_THAN_OR_EQUAL);
  }

  /**
   * The row comparison the pairs are: the first pair's direction, a pair compared the other way
   * with its values swapped, and equality included where the last pair includes it.
   */
  private static RexNode row(RexBuilder rex, List<Pair> pairs) {
    Pair first = pairs.get(0);
    boolean inclusive = !pairs.get(pairs.size() - 1).strict();
    SqlKind kind =
        first.greater()
            ? (inclusive ? SqlKind.GREATER_THAN_OR_EQUAL : SqlKind.GREATER_THAN)
            : (inclusive ? SqlKind.LESS_THAN_OR_EQUAL : SqlKind.LESS_THAN);
    List<RexNode> left = new ArrayList<>(pairs.size());
    List<RexNode> right = new ArrayList<>(pairs.size());
    for (Pair pair : pairs) {
      boolean same = pair.greater() == first.greater();
      left.add(same ? pair.key() : pair.value());
      right.add(same ? pair.value() : pair.key());
    }
    return RowComparisons.make(rex, kind, left, right);
  }

  /** Whether {@code node} reads the row: a column, or an expression over one. */
  private static boolean reads(RexNode node) {
    return RexUtil.containsInputRef(node) && RexUtil.isDeterministic(node);
  }

  /**
   * Whether {@code node} is a value the row is compared with: it reads no column, no outer row and
   * nothing that may change between reads.
   */
  private static boolean value(RexNode node) {
    return !RexUtil.containsInputRef(node)
        && !RexUtil.containsFieldAccess(node)
        && RexUtil.isDeterministic(node)
        && !(node instanceof org.apache.calcite.rex.RexLiteral literal && literal.isNull());
  }
}
