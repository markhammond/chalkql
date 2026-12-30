package chalk.planner.plan;

import chalk.planner.ErrorCode;
import chalk.planner.UnsupportedFeatureException;
import chalk.planner.entitlement.Disclosed;
import chalk.planner.entitlement.EntitlementPass;
import chalk.planner.entitlement.TaintCheck;
import chalk.planner.plan.rel.CatalogPart;
import chalk.planner.plan.rel.CatalogPartScan;
import chalk.planner.plan.rel.ChalkCatalogPart;
import chalk.planner.plan.rel.ChalkProject;
import com.google.common.collect.ImmutableList;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.TreeMap;
import java.util.function.Consumer;
import java.util.function.Function;
import java.util.regex.Matcher;
import java.util.regex.Pattern;
import org.apache.calcite.plan.RelOptCluster;
import org.apache.calcite.plan.RelOptUtil;
import org.apache.calcite.rel.RelCollation;
import org.apache.calcite.rel.RelCollationTraitDef;
import org.apache.calcite.rel.RelCollations;
import org.apache.calcite.rel.RelFieldCollation;
import org.apache.calcite.rel.RelNode;
import org.apache.calcite.rel.RelRoot;
import org.apache.calcite.rel.logical.LogicalProject;
import org.apache.calcite.rel.metadata.RelMetadataQuery;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.rex.RexSubQuery;
import org.apache.calcite.sql.SqlExplainLevel;
import org.apache.calcite.sql.parser.SqlParseException;
import org.apache.calcite.tools.RelConversionException;
import org.apache.calcite.tools.ValidationException;
import org.apache.calcite.util.ImmutableBitSet;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * A statement over several catalogs, planned so that what each catalog is asked depends on the
 * statement and on that catalog alone.
 *
 * <ol>
 *   <li>The statement is converted over bare tables and cut there ({@link StatementForm}), and which
 *       columns of each part the statement reads is settled there too.
 *   <li>For each catalog, the cut statement is taken with that catalog's tables and policies and
 *       every other table still bare. The policy step runs over the whole of it, so a column that
 *       may only be aggregated is judged by what the whole statement does with it, and the catalog's
 *       own parts are taken out and planned. No other catalog's keys, numbers, policy or caller's
 *       values are there to be read.
 *   <li>The policy step runs once more with every catalog's tables. That gives the rest of the
 *       statement its guards and its disclosures, and it must give each part as it was planned.
 *   <li>The rest is planned over the parts' rows, as leaves nothing can be pushed into.
 * </ol>
 */
final class CatalogParts {
  /** One catalog's part of the statement. */
  private record Part(ChalkCatalogPart plan, List<Integer> columns) {}

  private final RelRoot root;
  private final RelNode rest;
  private final EntitlementPass.@Nullable Result policy;
  private final PlannerPipeline bare;

  /** Every part by its ordinal, in the order the statement reads them. */
  private final Map<Integer, Part> parts;

  private final List<TotalOrdering.Reason> open;

  private CatalogParts(
      PlannerPipeline bare,
      RelRoot root,
      RelNode rest,
      EntitlementPass.@Nullable Result policy,
      Map<Integer, Part> parts,
      List<TotalOrdering.Reason> open) {
    this.bare = bare;
    this.root = root;
    this.rest = rest;
    this.policy = policy;
    this.parts = parts;
    this.open = open;
  }

  /** What the parts leave open of the rows they answer with, where the request asked. */
  List<TotalOrdering.Reason> open() {
    return open;
  }

  /** The statement converted over bare tables: its output columns and its order. */
  RelRoot root() {
    return root;
  }

  /** What is left to plan: the statement over each part's rows. */
  RelNode rest() {
    return rest;
  }

  /** What the policy step made of the whole statement, or null where no table has a policy. */
  EntitlementPass.@Nullable Result policy() {
    return policy;
  }

  /** The pipeline the rest is planned in, which is the one the parts were. */
  PlannerPipeline pipeline() {
    return bare;
  }

  /** Every part, whether or not the finished plan still reads it: each is asked. */
  List<ChalkCatalogPart> plans() {
    return parts.values().stream().map(Part::plan).toList();
  }

  static CatalogParts of(
      PlannerPipeline request,
      PlannerPipeline.Front judged,
      chalk.planner.entitlement.BoundContext context,
      List<Disclosed> disclosures)
      throws RelConversionException {
    PlannerPipeline bare = request.overBareTables();
    PlannerPipeline.Front statement;
    try {
      statement =
          bare.front(judged.sql(), judged.declaredParameterTypes(), judged.parameterSameAs());
    } catch (SqlParseException | ValidationException e) {
      throw new RelConversionException("a statement that validated no longer does", e);
    }
    // What the tree over real tables is checked for before a plan, of the tree the plan is made from:
    // that one may have read nothing of a table this one reads.
    refuseCalls(statement.root().rel);
    GroupingSetsSupport.check(statement.root().rel);
    RelOptCluster cluster = statement.root().rel.getCluster();
    RelNode cut = StatementForm.cut(statement.root().rel);
    Map<Integer, ImmutableBitSet> read = columnsRead(cut, bare);

    // Each catalog with every other one bare: whatever its parts come to, no other had a say.
    Map<Integer, RelNode> alone = new TreeMap<>();
    Map<Integer, String> catalogs = new HashMap<>();
    Set<String> names = StatementForm.catalogsOf(cut);
    for (String catalog : names) {
      statement.start();
      RelNode own = bare.dressed(cut, Set.of(catalog));
      EntitlementPass.Result governed = bare.policyStep(own, context);
      forEach(
          governed == null ? own : governed.rel(),
          part -> {
            if (part.catalog().equals(catalog)) {
              alone.put(part.ordinal(), part.getInput());
              catalogs.put(part.ordinal(), catalog);
            }
          });
    }

    for (int ordinal : read.keySet()) {
      held(alone, ordinal);
    }

    statement.start();
    RelNode whole = bare.dressed(cut, names);
    EntitlementPass.Result policy = bare.policyStep(whole, context);
    if (policy != null) {
      whole = policy.rel();
      TaintCheck.logical(whole);
      if (!policy.disclosures().equals(disclosures)) {
        statement.start();
        judgeLabels(
            cut.getRowType().getFieldCount(),
            policy.disclosures(),
            disclosures,
            bare.policyStep(bare.dressed(statement.root().rel, names), context));
      }
    }
    bare.checkNativeQueries(whole, context);
    forEach(
        whole,
        part -> {
          if (!same(part.getInput(), of(alone, part))) {
            throw different(
                "catalog '" + part.catalog() + "' would be asked otherwise because of another");
          }
        });

    Map<Integer, Part> parts = new TreeMap<>();
    List<TotalOrdering.Reason> open = new ArrayList<>();
    for (Map.Entry<Integer, RelNode> one : alone.entrySet()) {
      RelNode logical = one.getValue();
      int width = logical.getRowType().getFieldCount();
      ImmutableBitSet.Builder asked = read.get(one.getKey()).rebuild();
      // What the policy step added to the part's rows, such as what each row discloses, is its own.
      int declared = widthOf(cut, one.getKey());
      asked.addAll(ImmutableBitSet.range(declared, width));
      List<Integer> columns = asked.build().asList();
      statement.start();
      RelNode physical = bare.planPart(columnsOf(logical, columns), request.governor(), open);
      parts.put(
          one.getKey(),
          new Part(
              ChalkCatalogPart.create(physical, one.getKey(), catalogs.get(one.getKey())),
              columns));
    }

    // Trimmed first, the way the columns to ask for were found, or a window planned over a leaf
    // would carry the ones that weren't.
    RelNode rest =
        PlannerPipeline.trimmed(
            replace(
                whole,
                part -> CatalogPartScan.create(cluster, rows(part, of(parts, part)))));
    statement.start();
    return new CatalogParts(bare, statement.root(), rest, policy, parts, open);
  }

  /** The finished rest with each part's own plan where the leaf for its rows stood. */
  RelNode graft(RelNode planned) {
    if (planned instanceof CatalogPartScan scan) {
      Part part = held(parts, scan.ordinal());
      List<Integer> at = new ArrayList<>();
      for (int column : scan.projection()) {
        int index = part.columns().indexOf(column);
        if (index < 0) {
          throw different("the rest of the statement reads a column its catalog wasn't asked for");
        }
        at.add(index);
      }
      ChalkCatalogPart plan = part.plan();
      if (at.equals(ImmutableBitSet.range(plan.getRowType().getFieldCount()).asList())) {
        return plan;
      }
      RexBuilder rex = plan.getCluster().getRexBuilder();
      List<RexNode> fields = new ArrayList<>();
      for (int index : at) {
        fields.add(rex.makeInputRef(plan, index));
      }
      return ChalkProject.create(plan, fields, scan.getRowType());
    }
    List<RelNode> inputs = new ArrayList<>();
    boolean changed = false;
    for (RelNode input : planned.getInputs()) {
      RelNode grafted = graft(input);
      changed |= grafted != input;
      inputs.add(grafted);
    }
    return changed ? planned.copy(planned.getTraitSet(), inputs) : planned;
  }

  // ------------------------------------------------------------------ the checks

  /**
   * What a statement's columns disclose once it is cut, where that isn't what one catalog says.
   *
   * <p>The two differ where a fact about a table settled a condition while the statement was converted
   * over it, as {@code IS NULL} is of a column that is never null: one catalog then reads nothing and
   * hides nothing. So the cut must say exactly what the same statement says uncut, converted over bare
   * tables as it was, and may call none of the statement's {@code width} columns more open than one
   * catalog does. After those come the columns that say what each row discloses, where they were
   * asked for: one catalog that hides nothing has none.
   */
  private static void judgeLabels(
      int width,
      List<Disclosed> cut,
      List<Disclosed> oneCatalog,
      EntitlementPass.@Nullable Result uncut) {
    boolean covers =
        uncut != null
            && cut.equals(uncut.disclosures())
            && cut.size() >= width
            && oneCatalog.size() >= width;
    for (int i = 0; covers && i < width; i++) {
      covers = cut.get(i).meet(oneCatalog.get(i)) == cut.get(i);
    }
    if (!covers) {
      throw different("the statement's columns disclose otherwise once it is cut");
    }
  }

  private static <T> T of(Map<Integer, T> parts, CatalogPart part) {
    return held(parts, part.ordinal());
  }

  /** What is held for a part, which is asked for by its ordinal and never by its place. */
  private static <T> T held(Map<Integer, T> parts, int ordinal) {
    T one = parts.get(ordinal);
    if (one == null) {
      throw different("part " + ordinal + " of the statement has no plan of its own");
    }
    return one;
  }

  // ------------------------------------------------------------------ the parts

  /** Which columns of each part the statement reads, from the statement alone. */
  private static Map<Integer, ImmutableBitSet> columnsRead(RelNode cut, PlannerPipeline bare) {
    Map<Integer, ImmutableBitSet> read = new HashMap<>();
    forEach(cut, part -> read.put(part.ordinal(), ImmutableBitSet.of()));
    RelNode trimmed =
        PlannerPipeline.trimmed(
            replace(
                cut,
                part ->
                    CatalogPartScan.create(
                        part.getCluster(),
                        new CatalogPartScan.Rows(
                            part.ordinal(),
                            part.catalog(),
                            part.getRowType(),
                            100,
                            List.of(),
                            RelCollations.EMPTY))));
    collect(trimmed, read);
    // Asked whether or not the statement comes to need it, for how many rows it has if nothing else.
    read.replaceAll((ordinal, columns) -> columns.isEmpty() ? ImmutableBitSet.of(0) : columns);
    return read;
  }

  private static void collect(RelNode rel, Map<Integer, ImmutableBitSet> read) {
    if (rel instanceof CatalogPartScan scan) {
      read.merge(
          scan.ordinal(), ImmutableBitSet.of(scan.projection()), ImmutableBitSet::union);
    }
    rel.getInputs().forEach(input -> collect(input, read));
  }

  private static int widthOf(RelNode cut, int ordinal) {
    int[] width = new int[1];
    forEach(
        cut,
        part -> {
          if (part.ordinal() == ordinal) {
            width[0] = part.getRowType().getFieldCount();
          }
        });
    return width[0];
  }

  private static RelNode columnsOf(RelNode part, List<Integer> columns) {
    int width = part.getRowType().getFieldCount();
    if (columns.size() == width) {
      return part;
    }
    List<RexNode> fields = new ArrayList<>();
    List<String> names = new ArrayList<>();
    for (int column : columns) {
      fields.add(part.getCluster().getRexBuilder().makeInputRef(part, column));
      names.add(part.getRowType().getFieldNames().get(column));
    }
    return LogicalProject.create(part, ImmutableList.of(), fields, names, Set.of());
  }

  /** What the rest is told of a part: how many rows, which columns are unique, in what order. */
  private static CatalogPartScan.Rows rows(CatalogPart cut, Part part) {
    RelNode physical = part.plan().getInput();
    RelMetadataQuery mq = physical.getCluster().getMetadataQuery();
    // Read from what the part says, as a query a source answers whole no longer shows its keys.
    Set<ImmutableBitSet> unique = mq.getUniqueKeys(cut.getInput());
    List<ImmutableBitSet> keys = unique == null ? List.of() : List.copyOf(unique);
    List<RelFieldCollation> order = new ArrayList<>();
    // Rows of one value, or none, are in many orders at once. One is enough to go on.
    List<RelCollation> delivered = physical.getTraitSet().getTraits(RelCollationTraitDef.INSTANCE);
    if (delivered != null && !delivered.isEmpty()) {
      for (RelFieldCollation field : delivered.get(0).getFieldCollations()) {
        order.add(field.withFieldIndex(part.columns().get(field.getFieldIndex())));
      }
    }
    return new CatalogPartScan.Rows(
        cut.ordinal(),
        cut.catalog(),
        cut.getRowType(),
        mq.getRowCount(physical),
        keys,
        RelCollations.of(order));
  }

  // ------------------------------------------------------------------ the tree

  private static void forEach(RelNode rel, Consumer<CatalogPart> with) {
    replace(
        rel,
        part -> {
          with.accept(part);
          return part;
        });
  }

  /** {@code rel} with each marked part replaced, those inside sub-queries too. */
  private static RelNode replace(RelNode rel, Function<CatalogPart, RelNode> by) {
    if (rel instanceof CatalogPart part) {
      return by.apply(part);
    }
    List<RelNode> inputs = new ArrayList<>();
    boolean changed = false;
    for (RelNode input : rel.getInputs()) {
      RelNode replaced = replace(input, by);
      changed |= replaced != input;
      inputs.add(replaced);
    }
    RelNode result = changed ? rel.copy(rel.getTraitSet(), inputs) : rel;
    return result.accept(
        new RexShuttle() {
          @Override
          public RexNode visitSubQuery(RexSubQuery subQuery) {
            RexSubQuery visited = (RexSubQuery) super.visitSubQuery(subQuery);
            RelNode inner = replace(visited.rel, by);
            return inner == visited.rel ? visited : visited.clone(inner);
          }
        });
  }

  private static final Pattern CORRELATION = Pattern.compile("\\$cor\\d+");

  /** Whether two trees are one, whatever number each gave a correlation variable. */
  private static boolean same(RelNode a, @Nullable RelNode b) {
    return b != null
        && a.getRowType().getFullTypeString().equals(b.getRowType().getFullTypeString())
        && text(a).equals(text(b));
  }

  private static String text(RelNode rel) {
    Map<String, String> seen = new HashMap<>();
    Matcher correlations =
        CORRELATION.matcher(RelOptUtil.toString(rel, SqlExplainLevel.EXPPLAN_ATTRIBUTES));
    return correlations.replaceAll(
        found ->
            Matcher.quoteReplacement(
                seen.computeIfAbsent(found.group(), name -> "$cor#" + seen.size())));
  }

  // ------------------------------------------------------------------ refusals

  private static void refuseCalls(RelNode rel) {
    if (rel instanceof org.apache.calcite.rel.core.TableScan scan
        && scan.getTable().unwrap(chalk.planner.plan.rel.CalledRelOptTable.class) != null) {
      throw new UnsupportedFeatureException(
          ErrorCode.UNSUPPORTED_SQL,
          "a native query's arguments in a statement over more than one catalog",
          "Call it in a statement over its own catalog.");
    }
    rel.getInputs().forEach(CatalogParts::refuseCalls);
    rel.accept(
        new RexShuttle() {
          @Override
          public RexNode visitSubQuery(RexSubQuery subQuery) {
            refuseCalls(subQuery.rel);
            return super.visitSubQuery(subQuery);
          }
        });
  }

  /**
   * A statement whose parts can't be shown to be asked alone isn't run. Nothing a host wrote is known
   * to come here, so it is a bug in the cut as well as a refusal.
   */
  private static UnsupportedFeatureException different(String what) {
    return new UnsupportedFeatureException(
        ErrorCode.UNSUPPORTED_SQL,
        "this statement over more than one catalog",
        "What each catalog is asked may depend on no other catalog, and "
            + what
            + ". This is a bug in how ChalkQL cut the statement: please report the statement.");
  }
}
