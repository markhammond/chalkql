package chalk.planner.plan;

import java.util.ArrayList;
import java.util.Collections;
import java.util.IdentityHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.TreeMap;
import java.util.function.Consumer;
import java.util.function.Predicate;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlDynamicParam;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.sql.util.SqlBasicVisitor;
import org.apache.calcite.sql.util.SqlShuttle;
import org.apache.calcite.sql.validate.SqlValidator;
import org.apache.calcite.util.Litmus;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * A parameter tested by {@code IS NULL} takes the type of its other uses (F447). In {@code @id IS
 * NULL OR id = @id} the client renders one {@code ?} for each place the name is written, and each is
 * typed alone; {@code IS NULL} says nothing of its operand, and Calcite gives it a {@code VARCHAR}.
 * So a number or a date bound to {@code @id} was refused as text.
 *
 * <p>Settled once the statement is validated, when every use has its type, so it does not matter
 * which is written first. The test is a {@code BOOLEAN} whatever it tests, so nothing around it
 * changes. A use that does give the parameter a type keeps it (D408), and where uses differ the test
 * takes the first's: the value must suit them all, and NULL suits any. A parameter that is only
 * tested stays a {@code VARCHAR}.
 *
 * <p>What is settled holds from then on. Calcite infers a select list's types a second time, when it
 * converts the statement, and would give the test its {@code VARCHAR} back.
 */
final class ParameterUses {
  private final List<Integer> sameAs;
  private final Set<SqlNode> tested = Collections.newSetFromMap(new IdentityHashMap<>());
  private final Map<SqlNode, RelDataType> settled = new IdentityHashMap<>();

  /**
   * @param sameAs for each {@code ?}, the index of the first {@code ?} bound to the same value; empty
   *     where nothing repeats
   */
  ParameterUses(List<Integer> sameAs) {
    this.sameAs = sameAs;
  }

  /**
   * The statement with each {@code ?} of a repeated parameter equal to the others. Calcite matches an
   * expression in {@code SELECT} or {@code ORDER BY} with one in {@code GROUP BY} by comparing them,
   * and two {@code ?} by their numbers, so {@code SELECT COALESCE(@x, id) … GROUP BY COALESCE(@x,
   * id)} was refused as not grouped (F495).
   */
  SqlNode matchable(SqlNode statement) {
    boolean repeats = false;
    for (int i = 0; i < sameAs.size(); i++) {
      repeats |= sameAs.get(i) != i;
    }
    if (!repeats) {
      return statement;
    }
    SqlNode rewritten =
        statement.accept(
            new SqlShuttle() {
              @Override
              public SqlNode visit(SqlDynamicParam use) {
                return new Use(use.getIndex(), use.getParserPosition());
              }
            });
    return rewritten == null ? statement : rewritten;
  }

  /** One {@code ?}, equal to any other bound to the same value. It keeps its own number and type. */
  private final class Use extends SqlDynamicParam {
    Use(int index, SqlParserPos pos) {
      super(index, pos);
    }

    @Override
    public SqlNode clone(SqlParserPos pos) {
      return new Use(getIndex(), pos);
    }

    @Override
    public boolean equalsDeep(@Nullable SqlNode node, Litmus litmus) {
      return node instanceof SqlDynamicParam other && parameter(other) == parameter(this)
          ? litmus.succeed()
          : litmus.fail("{} != {}", this, node);
    }
  }

  /** Notes the parameter {@code call} tests, where it is such a test and nothing types it. */
  void tested(SqlCall call, Predicate<SqlDynamicParam> untyped) {
    if ((call.getKind() == SqlKind.IS_NULL || call.getKind() == SqlKind.IS_NOT_NULL)
        && call.operand(0) instanceof SqlDynamicParam use
        && untyped.test(use)) {
      tested.add(use);
    }
  }

  /** The type {@link #settle} gave this parameter, or null for one it gave none, and before it ran. */
  @Nullable RelDataType settled(SqlNode node) {
    return settled.get(node);
  }

  /**
   * Gives each parameter noted the type of its first other use, now that the statement has them. In
   * {@code COALESCE(?, id)} that is the {@code ?} itself, which a rewrite writes twice: one {@code ?}
   * has one type.
   */
  void settle(SqlNode validated, SqlValidator validator) {
    if (tested.isEmpty()) {
      return;
    }

    Map<Integer, SqlDynamicParam> itself = new TreeMap<>();
    Map<Integer, SqlDynamicParam> typed = new TreeMap<>();
    each(
        validated,
        use -> {
          if (!tested.contains(use)) {
            itself.putIfAbsent(use.getIndex(), use);
            typed.merge(
                parameter(use), use, (one, other) -> other.getIndex() < one.getIndex() ? other : one);
          }
        });
    for (SqlNode test : tested) {
      SqlDynamicParam parameter = (SqlDynamicParam) test;
      SqlDynamicParam use = itself.getOrDefault(parameter.getIndex(), typed.get(parameter(parameter)));
      if (use != null) {
        RelDataType type = validator.getValidatedNodeType(use);
        settled.put(test, type);
        validator.setValidatedNodeType(test, type);
      }
    }
  }

  /**
   * Refuses a parameter whose only type is that of a NULL beside it, as {@code COALESCE(?, NULL)}.
   * Nothing says what it may hold, and the expression would be taken for a NULL whatever is bound.
   */
  static void check(SqlNode validated, SqlValidator validator) {
    each(
        validated,
        use -> {
          if (validator.getValidatedNodeType(use).getSqlTypeName() == SqlTypeName.NULL) {
            throw validator.newValidationError(
                use, org.apache.calcite.util.Static.RESOURCE.dynamicParamIllegal());
          }
        });
  }

  /**
   * The statement's parameters, one field for each {@code ?} in order. Calcite's own counts a {@code
   * ?} again for each copy a rewrite makes of it, and {@code COALESCE(?, id)} makes two.
   */
  static RelDataType rowType(SqlNode validated, SqlValidator validator, RelDataTypeFactory types) {
    Map<Integer, RelDataType> parameters = new TreeMap<>();
    each(
        validated,
        use -> parameters.computeIfAbsent(use.getIndex(), i -> validator.getValidatedNodeType(use)));
    List<String> names = new ArrayList<>();
    for (int i = 0; i < parameters.size(); i++) {
      names.add("?" + i);
    }
    return types.createStructType(new ArrayList<>(parameters.values()), names);
  }

  private int parameter(SqlDynamicParam use) {
    return use.getIndex() < sameAs.size() ? sameAs.get(use.getIndex()) : use.getIndex();
  }

  private static void each(SqlNode statement, Consumer<SqlDynamicParam> use) {
    statement.accept(
        new SqlBasicVisitor<Void>() {
          @Override
          public Void visit(SqlDynamicParam parameter) {
            use.accept(parameter);
            return null;
          }
        });
  }
}
