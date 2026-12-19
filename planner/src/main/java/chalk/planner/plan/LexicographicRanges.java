package chalk.planner.plan;

import com.google.common.collect.ImmutableList;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import org.apache.calcite.plan.RelOptUtil;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexInputRef;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexUtil;
import org.apache.calcite.sql.SqlKind;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * The lexicographic range a keyset page's row comparison gives an index (D393, design 90): the
 * rows after the cursor in the index's own key order, so the lookup starts at the cursor rather
 * than at its first value.
 *
 * <p>A row comparison maps onto an index when its pairs, in order, name the index's key columns
 * after any the filter pins with an equality, each pair compares a column with a value, and every
 * pair points the same way in the index's order. Over {@code Index(client, id)}, {@code (client,
 * id) > (@k0, @k1)} is "after {@code (@k0, @k1)}". Over {@code Index(client ASC, id DESC)}, the
 * mixed order's swapped row {@code (client, @k1) > (@k0, id)} is too: its second pair, {@code id
 * < @k1}, points down a column the index reads downwards. A pin composes: {@code tenant_id = @t AND
 * (placed_at, id) > (@p, @i)} over {@code Index(tenant_id, placed_at, id)} is lower {@code (@t, @p,
 * @i)} and upper {@code (@t)}. A pair pointing against the index, a value that reads a column, or
 * a cast on the column leaves no lexicographic range, and the lookup seeks the leading bound as
 * before (D390 (d)).
 *
 * <p>The range is a superset of the rows the comparison wants: a NULL is never left out by it, and
 * the row comparison stays in the filter above the lookup, unconsumed, deciding each row by SQL's
 * rule (design 90 §2.3).
 */
public final class LexicographicRanges {

  private LexicographicRanges() {}

  /** The range, and the conjuncts of the condition it was made from. */
  public record Match(IndexMatcher.Range range, ImmutableList<RexNode> used) {}

  /**
   * The lexicographic range {@code condition}'s row comparison and pins give an index whose key
   * columns are {@code keyFields} of {@code rowType} (-1 where the row does not carry one), read in
   * the directions {@code descending} gives (empty for ascending throughout), or null where there
   * is none.
   */
  public static @Nullable Match match(
      RexNode condition, List<Integer> keyFields, List<Boolean> descending, RelDataType rowType) {
    List<RexNode> conjuncts = RelOptUtil.conjunctions(condition);
    Map<Integer, RexNode> pins = new HashMap<>();
    Map<Integer, RexNode> pinConjuncts = new HashMap<>();
    for (RexNode conjunct : conjuncts) {
      if (conjunct.getKind() != SqlKind.EQUALS) {
        continue;
      }
      List<RexNode> operands = ((RexCall) conjunct).getOperands();
      for (int side = 0; side < 2; side++) {
        if (operands.get(side) instanceof RexInputRef column
            && IndexMatcher.isBound(operands.get(1 - side), column, rowType)) {
          pins.putIfAbsent(column.getIndex(), operands.get(1 - side));
          pinConjuncts.putIfAbsent(column.getIndex(), conjunct);
        }
      }
    }

    for (RexNode conjunct : conjuncts) {
      if (!RowComparisons.is(conjunct)) {
        continue;
      }
      Match found =
          match((RexCall) conjunct, conjuncts, pins, pinConjuncts, keyFields, descending, rowType);
      if (found != null) {
        return found;
      }
    }
    return null;
  }

  private static @Nullable Match match(
      RexCall rows,
      List<RexNode> conjuncts,
      Map<Integer, RexNode> pins,
      Map<Integer, RexNode> pinConjuncts,
      List<Integer> keyFields,
      List<Boolean> descending,
      RelDataType rowType) {
    List<RexNode> left = RowComparisons.left(rows);
    List<RexNode> right = RowComparisons.right(rows);

    ImmutableList.Builder<RexNode> values = ImmutableList.builder();
    ImmutableList.Builder<RexNode> used = ImmutableList.builder();
    int key = 0;
    while (key < keyFields.size() && keyFields.get(key) >= 0 && pins.containsKey(keyFields.get(key))) {
      values.add(pins.get(keyFields.get(key)));
      used.add(pinConjuncts.get(keyFields.get(key)));
      key++;
    }
    ImmutableList<RexNode> prefix = values.build();
    values = ImmutableList.<RexNode>builder().addAll(prefix);

    Boolean after = null;
    for (int pair = 0; pair < left.size(); pair++, key++) {
      if (key >= keyFields.size() || keyFields.get(key) < 0) {
        return null;
      }
      int field = keyFields.get(key);
      SqlKind kind = rows.getKind();
      RexNode value;
      if (isColumn(left.get(pair), field) && bounds(right.get(pair), field, rowType)) {
        value = right.get(pair);
      } else if (isColumn(right.get(pair), field) && bounds(left.get(pair), field, rowType)) {
        value = left.get(pair);
        kind = kind.reverse();
      } else {
        return null;
      }
      boolean up = kind == SqlKind.GREATER_THAN || kind == SqlKind.GREATER_THAN_OR_EQUAL;
      boolean down = key < descending.size() && descending.get(key);
      boolean pairAfter = up != down;
      if (after != null && after != pairAfter) {
        return null;
      }
      after = pairAfter;
      values.add(value);
    }
    if (after == null) {
      return null;
    }
    used.add(rows);

    // A bound on the first pair's column at the cursor's own first value, pointing the range's way —
    // client >= @k0 beside (client, id) > (@k0, @k1) — holds for every key the range admits, so the
    // range applies it too. Left in the remainder, it would price the lookup as reading every row
    // before the bound, and the leading-bound lookup would win.
    int first = prefix.size();
    boolean firstDown = first < descending.size() && descending.get(first);
    SqlKind implied =
        after != firstDown ? SqlKind.GREATER_THAN_OR_EQUAL : SqlKind.LESS_THAN_OR_EQUAL;
    RexNode cursorFirst = values.build().get(first);
    for (RexNode conjunct : conjuncts) {
      if (conjunct != rows
          && conjunct instanceof RexCall call
          && call.getOperands().size() == 2
          && impliedBound(call, keyFields.get(first), cursorFirst, implied)) {
        used.add(conjunct);
      }
    }

    boolean inclusive =
        rows.getKind() == SqlKind.GREATER_THAN_OR_EQUAL
            || rows.getKind() == SqlKind.LESS_THAN_OR_EQUAL;
    ImmutableList<RexNode> cursor = values.build();
    IndexMatcher.Range range =
        after
            ? IndexMatcher.Range.lexicographic(cursor, inclusive, prefix, true)
            : IndexMatcher.Range.lexicographic(prefix, true, cursor, inclusive);
    return new Match(range, used.build());
  }

  /** Whether {@code call} is {@code column implied value}, written either way round. */
  private static boolean impliedBound(RexCall call, int field, RexNode value, SqlKind implied) {
    RexNode left = call.getOperands().get(0);
    RexNode right = call.getOperands().get(1);
    return (call.getKind() == implied && isColumn(left, field) && sameValue(right, value))
        || (call.getKind().reverse() == implied && isColumn(right, field) && sameValue(left, value));
  }

  /**
   * Whether two bounds are the same value: the same parameter, or literals that print the same
   * once their casts are off — a literal in a row and one in a comparison may differ in charset or
   * width, never in what they say.
   */
  private static boolean sameValue(RexNode a, RexNode b) {
    RexNode x = uncast(a);
    RexNode y = uncast(b);
    if (x instanceof org.apache.calcite.rex.RexDynamicParam p
        && y instanceof org.apache.calcite.rex.RexDynamicParam q) {
      return p.getIndex() == q.getIndex();
    }
    if (x instanceof org.apache.calcite.rex.RexLiteral p
        && y instanceof org.apache.calcite.rex.RexLiteral q) {
      return p.getType().getFamily() == q.getType().getFamily()
          && java.util.Objects.equals(
              String.valueOf(p.getValue2()), String.valueOf(q.getValue2()));
    }
    return x.equals(y);
  }

  private static RexNode uncast(RexNode node) {
    RexNode current = node;
    while (current.getKind() == SqlKind.CAST) {
      current = ((RexCall) current).getOperands().get(0);
    }
    return current;
  }

  /** Whether {@code node} is the bare column at {@code field}: a cast on it is not the key. */
  private static boolean isColumn(RexNode node, int field) {
    return node instanceof RexInputRef ref && ref.getIndex() == field;
  }

  /** Whether {@code value} can bound the key column at {@code field} (the index matcher's rule). */
  private static boolean bounds(RexNode value, int field, RelDataType rowType) {
    if (RexUtil.containsInputRef(value)) {
      return false;
    }
    RexInputRef column =
        new RexInputRef(field, rowType.getFieldList().get(field).getType());
    return IndexMatcher.isBound(value, column, rowType);
  }

  /** The conjuncts of {@code condition} other than those a lexicographic lookup's range applies. */
  public static List<RexNode> remainder(RexNode condition, Match match) {
    List<RexNode> left = new ArrayList<>();
    for (RexNode conjunct : RelOptUtil.conjunctions(condition)) {
      if (!match.used().contains(conjunct)) {
        left.add(conjunct);
      }
    }
    return left;
  }
}
