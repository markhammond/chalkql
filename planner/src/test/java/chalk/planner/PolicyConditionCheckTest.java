package chalk.planner;

import static org.assertj.core.api.Assertions.assertThat;

import chalk.ir.v1.CatalogContext;
import chalk.ir.v1.Column;
import chalk.ir.v1.Schema;
import chalk.ir.v1.SourceKind;
import chalk.ir.v1.Table;
import chalk.ir.v1.Type;
import chalk.ir.v1.TypeKind;
import chalk.planner.catalog.CatalogRegistry;
import chalk.planner.entitlement.Disclosed;
import chalk.planner.entitlement.DisclosureMap;
import chalk.planner.entitlement.EntitledRelOptTable;
import chalk.planner.entitlement.PolicyException;
import chalk.planner.entitlement.TaintCheck;
import chalk.planner.plan.ChalkRelMetadata;
import chalk.planner.plan.ChalkRexExecutor;
import chalk.planner.plan.PlannerPipeline;
import chalk.planner.plan.PushdownPolicy;
import chalk.planner.plan.rel.ChalkTableScan;
import com.google.common.collect.ImmutableList;
import java.math.BigDecimal;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import java.util.Random;
import java.util.Set;
import org.apache.calcite.plan.RelOptCluster;
import org.apache.calcite.plan.hep.HepPlanner;
import org.apache.calcite.plan.hep.HepProgramBuilder;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.core.TableScan;
import org.apache.calcite.rel.logical.LogicalFilter;
import org.apache.calcite.rel.logical.LogicalProject;
import org.apache.calcite.rel.metadata.RelMetadataQuery;
import org.apache.calcite.rel.rules.CoreRules;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexUtil;
import org.apache.calcite.sql.SqlOperator;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.type.SqlTypeName;
import org.junit.jupiter.api.BeforeAll;
import org.junit.jupiter.api.Test;

/**
 * The check that a table's row condition is still in the finished plan, over conditions the optimiser
 * rewrites: arithmetic on constants, {@code COALESCE}, {@code CASE}.
 *
 * <p>Two questions, over conditions made at random from a fixed seed. What the optimiser makes of a
 * condition is accepted, but for a few it can't prove. And whatever filter is accepted in a condition's
 * place keeps no row the condition would not, though many are one constant or one operator away from
 * it: both are worked out for every row of a small domain, NULL included.
 */
class PolicyConditionCheckTest {
  private static final int COLUMNS = 3;
  private static final Integer[] DOMAIN = {null, -1, 0, 1, 2, 3, 4, 7};

  private static final DisclosureMap FACTS =
      new DisclosureMap(
          "main",
          "facts",
          "fedcba9876543210fedcba9876543210",
          List.of(Disclosed.FULL, Disclosed.FULL, Disclosed.FULL),
          DisclosureMap.Visibility.SOME);

  private static RelNode scan;
  private static RexBuilder rex;

  @BeforeAll
  static void scanTheTable() throws Exception {
    Table.Builder facts = Table.newBuilder().setName("facts").setRowCount(-1);
    for (String name : List.of("a", "b", "c")) {
      facts.addColumns(
          Column.newBuilder()
              .setName(name)
              .setType(Type.newBuilder().setKind(TypeKind.TYPE_KIND_I32).setNullable(true)));
    }
    CatalogContext catalog =
        CatalogContext.newBuilder()
            .setContextId("conditions")
            .setEpoch(1L)
            .addSchemas(
                Schema.newBuilder()
                    .setSourceId("mem")
                    .setName("main")
                    .setKind(SourceKind.SOURCE_KIND_LOCAL)
                    .addTables(facts))
            .build();
    try (PlannerPipeline pipeline =
        PlannerPipeline.create(new CatalogRegistry().register(catalog), PushdownPolicy.full())) {
      RelNode found = pipeline.logical("SELECT * FROM facts");
      while (!(found instanceof TableScan)) {
        found = found.getInput(0);
      }
      RelOptCluster cluster = found.getCluster();
      cluster.setMetadataProvider(ChalkRelMetadata.SOURCE);
      cluster.invalidateMetadataQuery();
      scan = ChalkTableScan.create(cluster, EntitledRelOptTable.of(found.getTable(), FACTS));
      rex = cluster.getRexBuilder();
      cluster.getPlanner().setExecutor(new ChalkRexExecutor(RexUtil.EXECUTOR));
    }
  }

  /** {@code a = 0} is never false where {@code a IS NULL}, and never true: it hides those rows. */
  @Test
  void a_filter_for_which_the_condition_is_unknown_is_refused() {
    Term a = Term.leaf(Kind.COLUMN, 0);
    Term policy = Term.call(Kind.EQ, a, Term.leaf(Kind.LITERAL, 0));

    assertThat(accepted(planned(policy), policy.rex())).isTrue();
    assertThat(accepted(planned(Term.call(Kind.IS_NULL, a)), policy.rex())).isFalse();
  }

  @Test
  void a_condition_the_optimiser_rewrote_is_accepted() {
    Random random = new Random(20261228);
    int rewritten = 0;
    List<String> refused = new ArrayList<>();
    for (int i = 0; i < 3_000; i++) {
      Term condition = condition(random, 3);
      RelNode plan = planned(condition);
      if (!(plan instanceof LogicalFilter filter)) {
        continue; // Worked out to TRUE or FALSE: there is no filter left to compare.
      }
      if (!filter.getCondition().equals(condition.rex())) {
        rewritten++;
      }
      if (!accepted(plan, condition.rex())) {
        refused.add("policy " + condition.rex() + ", plan " + filter.getCondition());
      }
    }
    // Refusing what it can't prove is the safe answer, and what is left compares a CASE with a CASE.
    assertThat(refused).as("rewritten conditions refused").hasSizeLessThan(rewritten / 200);
    assertThat(rewritten).as("conditions the optimiser rewrote").isGreaterThan(1_000);
  }

  @Test
  void a_filter_accepted_for_a_condition_keeps_no_row_the_condition_would_not() {
    Random random = new Random(1228);
    int accepted = 0;
    int refused = 0;
    for (int i = 0; i < 10_000; i++) {
      Term policy = condition(random, 3);
      Term filter = near(policy, random);
      RelNode plan = planned(filter);
      if (!accepted(plan, policy.rex())) {
        refused++;
        continue;
      }
      accepted++;
      for (Integer[] row : rows()) {
        if (Boolean.TRUE.equals(filter.of(row))) {
          assertThat(policy.of(row))
              .as("policy %s, filter %s, row %s", policy.rex(), filter.rex(), List.of(text(row)))
              .isEqualTo(true);
        }
      }
    }
    assertThat(accepted).as("filters accepted").isGreaterThan(3_000);
    assertThat(refused).as("filters refused").isGreaterThan(3_000);
  }

  // ------------------------------------------------------------------ the plan and the check

  /** The table under {@code condition}, after the optimiser's rule for a filter has settled. */
  private static RelNode planned(Term condition) {
    HepPlanner planner =
        new HepPlanner(
            new HepProgramBuilder().addRuleInstance(CoreRules.FILTER_REDUCE_EXPRESSIONS).build());
    planner.setExecutor(new ChalkRexExecutor(RexUtil.EXECUTOR));
    planner.setRoot(LogicalFilter.create(scan, condition.rex()));
    return planner.findBestExp();
  }

  private static boolean accepted(RelNode plan, RexNode policy) {
    RelNode read =
        LogicalProject.create(
            plan, ImmutableList.of(), List.of(rex.makeInputRef(plan, 0)), List.of("a"), Set.of());
    RelOptCluster cluster = read.getCluster();
    cluster.invalidateMetadataQuery();
    try {
      TaintCheck.physical(
          read,
          ImmutableList.of(FACTS),
          Map.of("main.facts", policy),
          RelMetadataQuery.instance(),
          rex,
          new ChalkRexExecutor(RexUtil.EXECUTOR));
      return true;
    } catch (PolicyException refusal) {
      return false;
    }
  }

  private static List<Integer[]> rows() {
    List<Integer[]> rows = new ArrayList<>();
    for (Integer a : DOMAIN) {
      for (Integer b : DOMAIN) {
        for (Integer c : DOMAIN) {
          rows.add(new Integer[] {a, b, c});
        }
      }
    }
    return rows;
  }

  private static Object[] text(Integer[] row) {
    return java.util.Arrays.stream(row).map(String::valueOf).toArray();
  }

  // ------------------------------------------------------------------ conditions, and their values

  private enum Kind {
    COLUMN, LITERAL, PLUS, TIMES, IF_NULL, CASE,
    LT, LE, EQ, NE, AND, OR, NOT, IS_NULL
  }

  /** A condition or a number, as a tree that says both its expression and its value for a row. */
  private record Term(Kind kind, int value, List<Term> of) {
    static Term leaf(Kind kind, int value) {
      return new Term(kind, value, List.of());
    }

    static Term call(Kind kind, Term... of) {
      return new Term(kind, 0, List.of(of));
    }

    boolean isNumber() {
      return switch (kind) {
        case COLUMN, LITERAL, PLUS, TIMES, IF_NULL -> true;
        case CASE -> of.get(1).isNumber();
        default -> false;
      };
    }

    RexNode rex() {
      List<RexNode> operands = of.stream().map(Term::rex).toList();
      return switch (kind) {
        case COLUMN -> rex.makeInputRef(scan, value);
        case LITERAL ->
            rex.makeExactLiteral(
                BigDecimal.valueOf(value), rex.getTypeFactory().createSqlType(SqlTypeName.INTEGER));
        // As the validator writes COALESCE.
        case IF_NULL ->
            rex.makeCall(
                SqlStdOperatorTable.CASE,
                rex.makeCall(SqlStdOperatorTable.IS_NOT_NULL, operands.get(0)),
                rex.makeCast(
                    rex.getTypeFactory().createSqlType(SqlTypeName.INTEGER), operands.get(0)),
                operands.get(1));
        // Calcite wants no AND directly under an AND.
        case AND -> RexUtil.composeConjunction(rex, operands);
        case OR -> RexUtil.composeDisjunction(rex, operands);
        default -> rex.makeCall(operator(kind), operands);
      };
    }

    private static SqlOperator operator(Kind kind) {
      return switch (kind) {
        case PLUS -> SqlStdOperatorTable.PLUS;
        case TIMES -> SqlStdOperatorTable.MULTIPLY;
        case CASE -> SqlStdOperatorTable.CASE;
        case LT -> SqlStdOperatorTable.LESS_THAN;
        case LE -> SqlStdOperatorTable.LESS_THAN_OR_EQUAL;
        case EQ -> SqlStdOperatorTable.EQUALS;
        case NE -> SqlStdOperatorTable.NOT_EQUALS;
        case NOT -> SqlStdOperatorTable.NOT;
        case IS_NULL -> SqlStdOperatorTable.IS_NULL;
        default -> throw new IllegalStateException(kind.name());
      };
    }

    /** The value for {@code row}: an Integer or a Boolean, or null where it is unknown. */
    Object of(Integer[] row) {
      if (kind == Kind.COLUMN) {
        return row[value];
      }
      if (kind == Kind.LITERAL) {
        return value;
      }
      if (kind == Kind.CASE) {
        return Boolean.TRUE.equals(of.get(0).of(row)) ? of.get(1).of(row) : of.get(2).of(row);
      }
      Object left = of.get(0).of(row);
      Object right = of.size() > 1 ? of.get(1).of(row) : null;
      switch (kind) {
        case IS_NULL:
          return left == null;
        case IF_NULL:
          return left != null ? left : right;
        case NOT:
          return left == null ? null : !(Boolean) left;
        case AND:
          return Boolean.FALSE.equals(left) || Boolean.FALSE.equals(right)
              ? Boolean.FALSE
              : left == null || right == null ? null : Boolean.TRUE;
        case OR:
          return Boolean.TRUE.equals(left) || Boolean.TRUE.equals(right)
              ? Boolean.TRUE
              : left == null || right == null ? null : Boolean.FALSE;
        default:
          break;
      }
      if (left == null || right == null) {
        return null;
      }
      int x = (Integer) left;
      int y = (Integer) right;
      return switch (kind) {
        case PLUS -> (Object) (x + y);
        case TIMES -> x * y;
        case LT -> x < y;
        case LE -> x <= y;
        case EQ -> x == y;
        case NE -> x != y;
        default -> throw new IllegalStateException(kind.name());
      };
    }
  }

  private static Term condition(Random random, int depth) {
    int pick = depth == 0 ? random.nextInt(5) : random.nextInt(10);
    return switch (pick) {
      case 0, 1, 2, 3 ->
          Term.call(
              List.of(Kind.LT, Kind.LE, Kind.EQ, Kind.NE).get(pick),
              number(random, depth),
              number(random, depth));
      case 4 -> Term.call(Kind.IS_NULL, Term.leaf(Kind.COLUMN, random.nextInt(COLUMNS)));
      case 5, 6 -> Term.call(Kind.AND, condition(random, depth - 1), condition(random, depth - 1));
      case 7 -> Term.call(Kind.OR, condition(random, depth - 1), condition(random, depth - 1));
      case 8 -> Term.call(Kind.NOT, condition(random, depth - 1));
      default ->
          Term.call(
              Kind.CASE,
              condition(random, 0),
              condition(random, depth - 1),
              condition(random, depth - 1));
    };
  }

  private static Term number(Random random, int depth) {
    int pick = random.nextInt(depth == 0 ? 5 : 9);
    return switch (pick) {
      case 0, 1, 2 -> Term.leaf(Kind.COLUMN, random.nextInt(COLUMNS));
      case 3, 4 -> Term.leaf(Kind.LITERAL, random.nextInt(5));
      case 5 -> Term.call(Kind.PLUS, number(random, 0), number(random, 0));
      case 6 ->
          Term.call(
              random.nextBoolean() ? Kind.PLUS : Kind.TIMES,
              Term.leaf(Kind.LITERAL, random.nextInt(4)),
              Term.leaf(Kind.LITERAL, random.nextInt(4)));
      case 7 ->
          Term.call(
              Kind.IF_NULL,
              Term.leaf(Kind.COLUMN, random.nextInt(COLUMNS)),
              Term.leaf(Kind.LITERAL, random.nextInt(5)));
      default ->
          Term.call(Kind.CASE, condition(random, 0), number(random, 0), number(random, 0));
    };
  }

  /** A filter that a plan might hold in place of {@code policy}, stronger, weaker or beside it. */
  private static Term near(Term policy, Random random) {
    return switch (random.nextInt(6)) {
      case 0 -> policy;
      case 1 -> Term.call(Kind.AND, policy, condition(random, 1));
      case 2 -> Term.call(Kind.OR, policy, condition(random, 1));
      case 3 -> Term.call(Kind.AND, altered(policy, random), condition(random, 0));
      default -> altered(policy, random);
    };
  }

  /** {@code term} with one constant, column or operator changed, or a side of it dropped. */
  private static Term altered(Term term, Random random) {
    if (term.of().isEmpty()) {
      return term.kind() == Kind.LITERAL
          ? Term.leaf(Kind.LITERAL, term.value() + (random.nextBoolean() ? 1 : -1))
          : Term.leaf(Kind.COLUMN, (term.value() + 1) % COLUMNS);
    }
    if (random.nextInt(4) == 0) {
      switch (term.kind()) {
        case AND, OR:
          return random.nextBoolean()
              ? term.of().get(random.nextInt(2))
              : new Term(term.kind() == Kind.AND ? Kind.OR : Kind.AND, 0, term.of());
        case LT:
          return new Term(Kind.LE, 0, term.of());
        case LE:
          return new Term(Kind.LT, 0, term.of());
        case EQ:
          return new Term(Kind.LE, 0, term.of());
        case NOT:
          return term.of().get(0);
        case CASE:
          return term.of().get(1);
        default:
          break;
      }
    }
    int which = random.nextInt(term.of().size());
    List<Term> of = new ArrayList<>(term.of());
    of.set(which, altered(of.get(which), random));
    return new Term(term.kind(), term.value(), of);
  }
}
