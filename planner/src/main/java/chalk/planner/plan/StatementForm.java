package chalk.planner.plan;

import chalk.planner.ErrorCode;
import chalk.planner.UnsupportedFeatureException;
import chalk.planner.catalog.ChalkTable;
import chalk.planner.plan.rel.CatalogPart;
import com.google.common.collect.ImmutableList;
import com.google.common.collect.ImmutableSet;
import java.util.ArrayList;
import java.util.HashSet;
import java.util.IdentityHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import org.apache.calcite.plan.RelOptPredicateList;
import org.apache.calcite.plan.RelOptUtil;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.core.AsofJoin;
import org.apache.calcite.rel.core.CorrelationId;
import org.apache.calcite.rel.core.JoinRelType;
import org.apache.calcite.rel.core.TableScan;
import org.apache.calcite.rel.logical.LogicalFilter;
import org.apache.calcite.rel.logical.LogicalJoin;
import org.apache.calcite.rel.logical.LogicalProject;
import org.apache.calcite.rel.logical.LogicalSort;
import org.apache.calcite.rel.logical.LogicalUnion;
import org.apache.calcite.rel.type.RelDataTypeField;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCorrelVariable;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.rex.RexSubQuery;
import org.apache.calcite.rex.RexUtil;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlIdentifier;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.type.SqlTypeUtil;
import org.apache.calcite.sql.util.SqlBasicVisitor;
import org.apache.calcite.sql.validate.SqlValidator;
import org.apache.calcite.sql.validate.SqlValidatorNamespace;
import org.apache.calcite.sql.validate.SqlValidatorTable;
import org.apache.calcite.util.ImmutableBitSet;

/**
 * Where a statement over several catalogs is cut, decided from the statement alone.
 *
 * <p>The tree read here is converted over bare tables: their names, their columns and the columns'
 * types, with no key, no number, no order and no policy. So everything done here follows from the
 * words of the statement, and a condition moved onto a table, or worked out for it from an equality,
 * can only be one the statement states. That is what makes a value a policy holds a column to
 * impossible to confuse with one the statement wrote: no policy is in the tree yet.
 *
 * <p>Three steps. Each condition moves down to the tables it is about, and across an equality to the
 * other side of it. Tables of one catalog that an inner join chain separates come together where the
 * statement joins them directly. Then each largest subtree of one catalog is marked as a part.
 */
final class StatementForm {
  /** Each round only adds a condition an equality implies, so a few settle every chain. */
  private static final int MAX_ROUNDS = 8;

  private final RexBuilder rex;
  private final Map<RelNode, Set<String>> catalogs = new IdentityHashMap<>();
  private int parts;

  private StatementForm(RelNode root) {
    this.rex = root.getCluster().getRexBuilder();
  }

  /** {@code bare} with each catalog's parts marked. */
  static RelNode cut(RelNode bare) {
    StatementForm form = new StatementForm(bare);
    // An outer join that a condition above it makes an inner one no longer adds NULLs, so what reads
    // its columns is typed again.
    RelNode pushed = Dressing.typed(form.push(bare, List.of()));
    return form.mark(form.gather(pushed));
  }

  /** The catalogs {@code rel} reads, sub-queries included, in the order it reads them. */
  static Set<String> catalogsOf(RelNode rel) {
    Set<String> found = new LinkedHashSet<>();
    collectCatalogs(rel, found);
    return found;
  }

  /**
   * The catalogs a validated statement names, with any its tree reads besides. The tree alone won't
   * do: converted over real tables, {@code WHERE t.k IS NULL} reads nothing at all where {@code k} is
   * never null.
   */
  static Set<String> catalogsNamed(SqlNode statement, SqlValidator validator, RelNode tree) {
    Set<String> found = catalogsOf(tree);
    statement.accept(
        new SqlBasicVisitor<Void>() {
          @Override
          public Void visit(SqlIdentifier name) {
            SqlValidatorNamespace read = validator.getNamespace(name);
            SqlValidatorTable table = read == null ? null : read.getTable();
            ChalkTable chalk = table == null ? null : table.unwrap(ChalkTable.class);
            if (chalk != null) {
              found.add(chalk.catalogName());
            }
            return null;
          }

          @Override
          public Void visit(SqlCall call) {
            if (call.getOperator() instanceof UserOperators.NativeQueryCall query) {
              found.add(query.declaration().catalogName());
            }
            return super.visit(call);
          }
        });
    return found;
  }

  private static void collectCatalogs(RelNode rel, Set<String> found) {
    if (rel instanceof TableScan scan) {
      ChalkTable table = scan.getTable().unwrap(ChalkTable.class);
      if (table != null) {
        found.add(table.catalogName());
      }
    }
    for (RelNode input : rel.getInputs()) {
      collectCatalogs(input, found);
    }
    rel.accept(
        new RexShuttle() {
          @Override
          public RexNode visitSubQuery(RexSubQuery subQuery) {
            collectCatalogs(subQuery.rel, found);
            return super.visitSubQuery(subQuery);
          }
        });
  }

  // ------------------------------------------------------------------ conditions, down

  /**
   * A condition on its way down.
   *
   * @param moved whether it has left the filters directly above the table it is about. Those a table
   *     has directly above it are what its policy is folded under, so the ones that arrive are kept
   *     apart from them: what a statement discloses must not depend on where it is cut.
   */
  private record Condition(RexNode node, boolean moved) {
    Condition as(RexNode elsewhere) {
      return new Condition(elsewhere, true);
    }
  }

  /** {@code rel} with {@code pending} applied to its rows, each as far down as it can go. */
  private RelNode push(RelNode rel, List<Condition> pending) {
    if (rel instanceof LogicalFilter filter) {
      List<Condition> down = new ArrayList<>();
      List<RexNode> held = new ArrayList<>();
      for (RexNode conjunct : RelOptUtil.conjunctions(filter.getCondition())) {
        if (movable(conjunct)) {
          down.add(new Condition(conjunct, false));
        } else {
          held.add(inner(conjunct));
        }
      }
      down.addAll(pending);
      RelNode input = push(filter.getInput(), down);
      return held.isEmpty()
          ? input
          : LogicalFilter.create(
              input,
              RexUtil.composeConjunction(rex, held),
              ImmutableSet.copyOf(filter.getVariablesSet()));
    }
    if (rel instanceof LogicalProject project) {
      return project(project, pending);
    }
    if (rel instanceof LogicalJoin join) {
      return join(join, pending);
    }
    if (rel instanceof AsofJoin join) {
      // Its left rows are each kept or dropped whole, so a condition on them moves; one on the
      // right would change which row is the nearest.
      int left = join.getLeft().getRowType().getFieldCount();
      List<Condition> toLeft = new ArrayList<>();
      List<Condition> above = new ArrayList<>();
      for (Condition condition : pending) {
        (within(condition.node(), 0, left) ? toLeft : above).add(condition.as(condition.node()));
      }
      return place(
          join.copy(
              join.getTraitSet(),
              List.of(push(join.getLeft(), toLeft), push(join.getRight(), List.of()))),
          above);
    }
    if (rel instanceof LogicalUnion union && sameTypes(union)) {
      List<RelNode> inputs = new ArrayList<>();
      List<Condition> moved = pending.stream().map(c -> c.as(c.node())).toList();
      for (RelNode input : union.getInputs()) {
        inputs.add(push(input, moved));
      }
      return union.copy(union.getTraitSet(), inputs);
    }
    if (rel instanceof LogicalSort sort && sort.offset == null && sort.fetch == null) {
      List<Condition> moved = pending.stream().map(c -> c.as(c.node())).toList();
      return sort.copy(sort.getTraitSet(), List.of(push(sort.getInput(), moved)));
    }

    List<RelNode> inputs = new ArrayList<>();
    for (RelNode input : rel.getInputs()) {
      inputs.add(push(input, List.of()));
    }
    RelNode same = inputs.isEmpty() ? rel : rel.copy(rel.getTraitSet(), inputs);
    return place(inner(same), pending);
  }

  /** The conditions that came to rest on {@code rel}. */
  private RelNode place(RelNode rel, List<Condition> conditions) {
    List<RexNode> own = new ArrayList<>();
    List<RexNode> moved = new ArrayList<>();
    for (Condition condition : conditions) {
      (condition.moved() ? moved : own).add(condition.node());
    }
    RelNode result = rel;
    if (!own.isEmpty()) {
      result = LogicalFilter.create(result, RexUtil.composeConjunction(rex, own));
    }
    if (moved.isEmpty()) {
      return result;
    }
    if (rel instanceof TableScan) {
      result =
          LogicalProject.create(
              result,
              ImmutableList.of(),
              rex.identityProjects(result.getRowType()),
              result.getRowType(),
              ImmutableSet.of());
    }
    return LogicalFilter.create(result, RexUtil.composeConjunction(rex, moved));
  }

  private RelNode project(LogicalProject project, List<Condition> pending) {
    boolean windowed = project.containsOver();
    List<Condition> down = new ArrayList<>();
    List<Condition> above = new ArrayList<>();
    for (Condition condition : pending) {
      boolean passes = !windowed;
      for (int field : RelOptUtil.InputFinder.bits(condition.node())) {
        passes &= movable(project.getProjects().get(field));
      }
      if (passes) {
        down.add(condition.as(RelOptUtil.pushPastProject(condition.node(), project)));
      } else {
        above.add(condition);
      }
    }
    RelNode input = push(project.getInput(), down);
    return place(inner(project.copy(project.getTraitSet(), List.of(input))), above);
  }

  private RelNode join(LogicalJoin join, List<Condition> pending) {
    int left = join.getLeft().getRowType().getFieldCount();
    int width = join.getRowType().getFieldCount();
    switch (join.getJoinType()) {
      case INNER, LEFT, RIGHT, FULL -> {}
      // Which side a condition may move to is written below for these four alone. An anti join keeps
      // the rows its condition fails, so moving one there would answer another statement.
      default ->
          throw new UnsupportedFeatureException(
              ErrorCode.UNSUPPORTED_SQL,
              "a join of the kind " + join.getJoinType() + " in a statement over more than one catalog",
              "Write it as IN, EXISTS or NOT EXISTS.");
    }
    JoinRelType type =
        RelOptUtil.simplifyJoin(
            join,
            ImmutableList.copyOf(pending.stream().map(Condition::node).toList()),
            join.getJoinType());

    List<Condition> toLeft = new ArrayList<>();
    List<Condition> toRight = new ArrayList<>();
    List<Condition> above = new ArrayList<>();
    List<RexNode> on = new ArrayList<>();
    for (RexNode conjunct : RelOptUtil.conjunctions(join.getCondition())) {
      boolean moves = movable(conjunct);
      if (moves && type == JoinRelType.INNER && readsNothing(conjunct)) {
        toLeft.add(new Condition(conjunct, true));
        toRight.add(new Condition(conjunct, true));
        continue;
      }
      // A row the outer side keeps is kept whatever its condition says, so only the other side's
      // conditions move below an outer join.
      if (moves && !type.generatesNullsOnRight() && within(conjunct, 0, left)) {
        toLeft.add(new Condition(conjunct, true));
      } else if (moves && !type.generatesNullsOnLeft() && within(conjunct, left, width)) {
        toRight.add(new Condition(RexUtil.shift(conjunct, -left), true));
      } else {
        on.add(inner(conjunct));
      }
    }
    for (Condition condition : pending) {
      if (readsNothing(condition.node())) {
        // `WHERE 1 = 0`, or a parameter's test: it keeps every row or none, of either side.
        toLeft.add(condition.as(condition.node()));
        toRight.add(condition.as(condition.node()));
      } else if (!type.generatesNullsOnLeft() && within(condition.node(), 0, left)) {
        toLeft.add(condition.as(condition.node()));
      } else if (!type.generatesNullsOnRight() && within(condition.node(), left, width)) {
        toRight.add(condition.as(RexUtil.shift(condition.node(), -left)));
      } else if (type == JoinRelType.INNER) {
        on.add(condition.node());
      } else {
        above.add(condition);
      }
    }

    RexNode condition = RexUtil.composeConjunction(rex, on);
    RelNode result = null;
    Set<String> known = new HashSet<>();
    for (int round = 0; round < MAX_ROUNDS; round++) {
      result =
          LogicalJoin.create(
              push(join.getLeft(), toLeft),
              push(join.getRight(), toRight),
              join.getHints(),
              condition,
              join.getVariablesSet(),
              type);
      // What the join's equalities say about each side, from the statement's conditions: with
      // `a.k = b.k AND b.k = 5`, `a.k = 5`.
      RelOptPredicateList implied =
          result.getCluster().getMetadataQuery().getPulledUpPredicates(result);
      boolean more = false;
      if (implied != null && !RexUtil.containsCorrelation(condition)) {
        more |= add(implied.leftInferredPredicates, "l", known, toLeft);
        more |= add(implied.rightInferredPredicates, "r", known, toRight);
      }
      if (!more) {
        break;
      }
    }
    return place(result, above);
  }

  private static boolean add(
      List<RexNode> implied, String side, Set<String> known, List<Condition> to) {
    boolean more = false;
    for (RexNode predicate : implied) {
      if (movable(predicate) && known.add(side + predicate)) {
        to.add(new Condition(predicate, true));
        more = true;
      }
    }
    return more;
  }

  private static boolean readsNothing(RexNode node) {
    return RelOptUtil.InputFinder.bits(node).isEmpty();
  }

  /** Whether {@code node} reads a column, and every column it reads is in {@code [from, to)}. */
  private static boolean within(RexNode node, int from, int to) {
    ImmutableBitSet read = RelOptUtil.InputFinder.bits(node);
    return !read.isEmpty() && read.nth(0) >= from && read.length() <= to;
  }

  /** Whether a condition says the same wherever it stands over the columns it reads. */
  private static boolean movable(RexNode node) {
    boolean[] free = {RexUtil.isDeterministic(node) && !RexUtil.containsCorrelation(node)};
    node.accept(
        new RexShuttle() {
          @Override
          public RexNode visitSubQuery(RexSubQuery subQuery) {
            free[0] = false;
            return subQuery;
          }

          @Override
          public RexNode visitOver(org.apache.calcite.rex.RexOver over) {
            free[0] = false;
            return over;
          }
        });
    return free[0];
  }

  private static boolean sameTypes(LogicalUnion union) {
    List<RelDataTypeField> row = union.getRowType().getFieldList();
    for (RelNode input : union.getInputs()) {
      for (int i = 0; i < row.size(); i++) {
        if (!SqlTypeUtil.equalSansNullability(
            row.get(i).getType(), input.getRowType().getFieldList().get(i).getType())) {
          return false;
        }
      }
    }
    return true;
  }

  /** The same for each sub-query a node or an expression holds. */
  private RelNode inner(RelNode rel) {
    return rel.accept(subQueries());
  }

  private RexNode inner(RexNode node) {
    return node.accept(subQueries());
  }

  private RexShuttle subQueries() {
    return new RexShuttle() {
      @Override
      public RexNode visitSubQuery(RexSubQuery subQuery) {
        RexSubQuery visited = (RexSubQuery) super.visitSubQuery(subQuery);
        return visited.clone(push(visited.rel, List.of()));
      }
    };
  }

  // ------------------------------------------------------------------ one catalog's tables, together

  /**
   * Inner joins put in an order where the tables of one catalog that the statement joins directly
   * stand together. {@code a1 JOIN b JOIN a2 ON a1.x = a2.x} reads one part of a's catalog, not two;
   * tables of one catalog that only another catalog's table links stay apart, or the catalog would be
   * asked for every pair of their rows.
   */
  private RelNode gather(RelNode rel) {
    if (rel instanceof LogicalJoin join && plain(join)) {
      List<RelNode> factors = new ArrayList<>();
      List<RexNode> conditions = new ArrayList<>();
      flatten(join, 0, factors, conditions);
      for (int i = 0; i < factors.size(); i++) {
        factors.set(i, gather(factors.get(i)));
      }
      return factors.size() == 2 ? rebuilt(join, factors) : ordered(join, factors, conditions);
    }

    List<RelNode> inputs = new ArrayList<>();
    for (RelNode input : rel.getInputs()) {
      inputs.add(gather(input));
    }
    RelNode same = inputs.isEmpty() ? rel : rel.copy(rel.getTraitSet(), inputs);
    return same.accept(
        new RexShuttle() {
          @Override
          public RexNode visitSubQuery(RexSubQuery subQuery) {
            RexSubQuery visited = (RexSubQuery) super.visitSubQuery(subQuery);
            return visited.clone(gather(visited.rel));
          }
        });
  }

  private static RelNode rebuilt(LogicalJoin join, List<RelNode> inputs) {
    return join.copy(join.getTraitSet(), inputs);
  }

  private static boolean plain(LogicalJoin join) {
    return join.getJoinType() == JoinRelType.INNER
        && join.getVariablesSet().isEmpty()
        && RexUtil.SubQueryFinder.find(join.getCondition()) == null;
  }

  private static void flatten(
      RelNode rel, int offset, List<RelNode> factors, List<RexNode> conditions) {
    if (rel instanceof LogicalJoin join && plain(join)) {
      flatten(join.getLeft(), offset, factors, conditions);
      flatten(
          join.getRight(),
          offset + join.getLeft().getRowType().getFieldCount(),
          factors,
          conditions);
      for (RexNode conjunct : RelOptUtil.conjunctions(join.getCondition())) {
        conditions.add(RexUtil.shift(conjunct, offset));
      }
      return;
    }
    factors.add(rel);
  }

  private RelNode ordered(LogicalJoin join, List<RelNode> factors, List<RexNode> conditions) {
    int count = factors.size();
    int[] starts = new int[count + 1];
    for (int i = 0; i < count; i++) {
      starts[i + 1] = starts[i] + factors.get(i).getRowType().getFieldCount();
    }
    List<ImmutableBitSet> reads = new ArrayList<>();
    for (RexNode condition : conditions) {
      ImmutableBitSet.Builder of = ImmutableBitSet.builder();
      for (int field : RelOptUtil.InputFinder.bits(condition)) {
        int factor = 0;
        while (starts[factor + 1] <= field) {
          factor++;
        }
        of.set(factor);
      }
      reads.add(of.build());
    }

    // Groups: the factors of one catalog a condition over that catalog alone links.
    int[] group = new int[count];
    for (int i = 0; i < count; i++) {
      group[i] = i;
    }
    for (ImmutableBitSet read : reads) {
      String catalog = null;
      boolean one = read.cardinality() > 1;
      for (int factor : read) {
        String of = soleCatalog(factors.get(factor));
        one &= of != null && (catalog == null || catalog.equals(of));
        catalog = of;
      }
      if (one) {
        int to = read.stream().map(f -> group[f]).min().orElseThrow();
        Set<Integer> from = new HashSet<>(read.stream().mapToObj(f -> group[f]).toList());
        for (int i = 0; i < count; i++) {
          if (from.contains(group[i])) {
            group[i] = to;
          }
        }
      }
    }

    // Each group whole, then the first left that a condition links to what is already joined.
    List<Integer> order = new ArrayList<>();
    Set<Integer> placed = new LinkedHashSet<>();
    List<Integer> ends = new ArrayList<>();
    while (placed.size() < count) {
      int next = -1;
      for (int i = 0; i < count && next < 0; i++) {
        if (!placed.contains(i) && linked(group[i], group, placed, reads)) {
          next = group[i];
        }
      }
      for (int i = 0; i < count && next < 0; i++) {
        if (!placed.contains(i)) {
          next = group[i];
        }
      }
      for (int i = 0; i < count; i++) {
        if (group[i] == next) {
          order.add(i);
          placed.add(i);
        }
      }
      ends.add(order.size());
    }

    int[] to = new int[starts[count]];
    int at = 0;
    for (int factor : order) {
      for (int field = starts[factor]; field < starts[factor + 1]; field++) {
        to[field] = at++;
      }
    }

    List<RexNode> left = new ArrayList<>(conditions);
    List<ImmutableBitSet> leftReads = new ArrayList<>(reads);
    RelNode result = null;
    int from = 0;
    for (int end : ends) {
      RelNode one = null;
      Set<Integer> inside = new HashSet<>();
      int base = to[starts[order.get(from)]];
      for (int i = from; i < end; i++) {
        inside.add(order.get(i));
        one = join(one, factors.get(order.get(i)), take(left, leftReads, inside, to, base));
      }
      from = end;
      Set<Integer> sofar = new HashSet<>(order.subList(0, end));
      result = join(result, one, take(left, leftReads, sofar, to, 0));
    }
    if (!left.isEmpty()) {
      result = LogicalFilter.create(result, RexUtil.composeConjunction(rex, take(left, leftReads, placed, to, 0)));
    }

    List<RexNode> back = new ArrayList<>();
    for (int field = 0; field < to.length; field++) {
      back.add(rex.makeInputRef(result, to[field]));
    }
    return RexUtil.isIdentity(back, result.getRowType())
        ? result
        : LogicalProject.create(
            result, ImmutableList.of(), back, join.getRowType(), ImmutableSet.of());
  }

  private static boolean linked(
      int candidate, int[] group, Set<Integer> placed, List<ImmutableBitSet> reads) {
    for (ImmutableBitSet read : reads) {
      boolean mine = false;
      boolean theirs = false;
      for (int factor : read) {
        mine |= group[factor] == candidate;
        theirs |= placed.contains(factor);
      }
      if (mine && theirs) {
        return true;
      }
    }
    return false;
  }

  private RelNode join(RelNode left, RelNode right, List<RexNode> on) {
    if (left == null) {
      return on.isEmpty()
          ? right
          : LogicalFilter.create(right, RexUtil.composeConjunction(rex, on));
    }
    return LogicalJoin.create(
        left,
        right,
        ImmutableList.of(),
        RexUtil.composeConjunction(rex, on),
        ImmutableSet.of(),
        JoinRelType.INNER);
  }

  /** The conditions over {@code factors} alone, over their new places, taken out of the list. */
  private List<RexNode> take(
      List<RexNode> conditions,
      List<ImmutableBitSet> reads,
      Set<Integer> factors,
      int[] to,
      int base) {
    List<RexNode> taken = new ArrayList<>();
    for (int i = conditions.size() - 1; i >= 0; i--) {
      if (factors.containsAll(reads.get(i).asList())) {
        taken.add(
            0,
            conditions
                .get(i)
                .accept(
                    new RexShuttle() {
                      @Override
                      public RexNode visitInputRef(org.apache.calcite.rex.RexInputRef ref) {
                        return rex.makeInputRef(ref.getType(), to[ref.getIndex()] - base);
                      }
                    }));
        conditions.remove(i);
        reads.remove(i);
      }
    }
    return taken;
  }

  // ------------------------------------------------------------------ the cut

  private RelNode mark(RelNode rel) {
    String catalog = soleCatalog(rel);
    if (catalog != null && !unlinked(rel)) {
      return CatalogPart.over(rel, parts++, catalog);
    }
    if (catalogs(rel).isEmpty()) {
      return rel;
    }
    List<RelNode> inputs = new ArrayList<>();
    for (RelNode input : rel.getInputs()) {
      inputs.add(mark(input));
    }
    RelNode same = inputs.isEmpty() ? rel : rel.copy(rel.getTraitSet(), inputs);
    return same.accept(
        new RexShuttle() {
          @Override
          public RexNode visitSubQuery(RexSubQuery subQuery) {
            RexSubQuery visited = (RexSubQuery) super.visitSubQuery(subQuery);
            return visited.clone(mark(visited.rel));
          }
        });
  }

  /**
   * The one catalog {@code rel} reads, or null when it reads several, none, or a value of a row
   * outside itself: a catalog cannot be asked once for each row another returned.
   */
  private String soleCatalog(RelNode rel) {
    Set<String> read = catalogs(rel);
    return read.size() == 1 && outer(rel).isEmpty() ? read.iterator().next() : null;
  }

  private Set<String> catalogs(RelNode rel) {
    return catalogs.computeIfAbsent(rel, StatementForm::catalogsOf);
  }

  /** Whether {@code rel} joins two inputs by nothing at all, which is no work for a source. */
  private static boolean unlinked(RelNode rel) {
    return rel instanceof LogicalJoin join
        && join.getJoinType() == JoinRelType.INNER
        && join.getCondition().isAlwaysTrue();
  }

  /** The correlation variables {@code rel} reads and does not set. */
  static Set<CorrelationId> outer(RelNode rel) {
    Set<CorrelationId> read = new HashSet<>();
    for (RelNode input : rel.getInputs()) {
      read.addAll(outer(input));
    }
    rel.accept(
        new RexShuttle() {
          @Override
          public RexNode visitCorrelVariable(RexCorrelVariable variable) {
            read.add(variable.id);
            return variable;
          }

          @Override
          public RexNode visitSubQuery(RexSubQuery subQuery) {
            read.addAll(outer(subQuery.rel));
            return super.visitSubQuery(subQuery);
          }
        });
    read.removeAll(rel.getVariablesSet());
    return read;
  }
}
