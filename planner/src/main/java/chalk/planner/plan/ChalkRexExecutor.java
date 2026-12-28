package chalk.planner.plan;

import java.util.List;
import java.util.Map;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexExecutor;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexShuttle;
import org.apache.calcite.rex.RexVisitorImpl;
import org.apache.calcite.sql.SqlOperator;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.type.SqlTypeName;

/**
 * Constant folding, minus the expressions the planner has no business evaluating (D78, V32).
 *
 * <p>{@code ReduceExpressionsRule} asks the executor to evaluate anything it believes is constant,
 * and Calcite's {@code RexExecutorImpl} does that by compiling the expression to Java. A user
 * function has no Java behind it — Chalk's whole point is that the implementation lives in the host
 * process or in a source — so a call to one is <em>skipped</em> here rather than compiled: an
 * unreduced expression is always a correct answer, and the alternative is a compilation failure in
 * the middle of a rule.
 *
 * <p>Only the calls are skipped, not whole batches: an expression standing beside a user-function
 * call still folds. A SQL-bodied function is not affected at all, because by the time any rule runs
 * its call is gone and what is left is built-ins.
 *
 * <p>The delegate is called <em>once</em>, with the whole reducible batch. Calcite's
 * {@code RexExecutorImpl.reduce} asserts that the list it is handed ends up holding exactly one
 * value per expression it was given, so it cannot be called repeatedly against one accumulating
 * list; and one call with everything is also what the planner did before step 22, so no plan that
 * has no user function in it folds differently.
 *
 * <p>Rounding is folded by Chalk's own rule, not Calcite's ({@link ChalkRounding}; F336, F351,
 * D388): a cast to an integer that drops a fraction, {@code ROUND} and {@code TRUNCATE}, of a
 * constant. Calcite truncates such a cast, and rounds a double by its shortest decimal digits half
 * up, so {@code CAST(1.5 AS INTEGER)} folded to 1 and {@code ROUND(655.925E0, 2)} to 655.93, where
 * the same over a column gave 2 and 655.92. What Chalk's rule cannot fold here is left unreduced, and
 * the executor evaluates it.
 *
 * <p>Integer arithmetic is folded only when its result fits. Calcite evaluates {@code +} as Java
 * does, so {@code 2147483647 + 1} folded to -2147483648 where the same over a column is an error. It
 * is evaluated here with Calcite's checked operators, and what they raise on is left unreduced.
 *
 * <p>A timestamp and an interval are folded by {@link ChalkDatetimes}, to the digit: Calcite evaluates
 * both as whole milliseconds.
 */
public final class ChalkRexExecutor implements RexExecutor {
  private final RexExecutor delegate;

  public ChalkRexExecutor(RexExecutor delegate) {
    this.delegate = delegate;
  }

  @Override
  public void reduce(RexBuilder rexBuilder, List<RexNode> constExps, List<RexNode> reducedValues) {
    // Chalk's own rounding first (F336, F351, D388), then Calcite's evaluation for the rest. An
    // expression whose rounding Chalk cannot fold here is left as it was, for the executor.
    // A comparison of rows is folded as the comparisons of values it stands for (F363, D390):
    // Calcite's evaluation compares a row with a NULL in it as no SQL row comparison does, and
    // (NULL, 3) > ('M', 0), which is unknown, came out TRUE.
    List<RexNode> rounded = new java.util.ArrayList<>(constExps.size());
    for (RexNode expression : constExps) {
      // A timestamp moved by an interval is folded to the digit (F425), a cast between bytes and text as
      // UTF-8 (D416), and then a cut to a length by Chalk's own count of characters (F465).
      RexNode moved = ChalkDatetimes.fold(rexBuilder, ChalkRounding.fold(rexBuilder, expression));
      RexNode cast = Utf8Cast.fold(rexBuilder, moved, this);
      rounded.add(RowComparisons.expandAll(rexBuilder, TextCut.fold(rexBuilder, cast, this)));
    }

    List<RexNode> reducible = new java.util.ArrayList<>(constExps.size());
    for (RexNode expression : rounded) {
      if (!keptAsWritten(expression)) {
        reducible.add(expression);
      }
    }

    if (reducible.isEmpty()) {
      // Leaving an expression as it was is a legal answer: it means nothing was folded.
      reducedValues.addAll(constExps);
      return;
    }

    List<RexNode> reduced = new java.util.ArrayList<>(reducible.size());
    evaluate(rexBuilder, reducible, reduced);
    int next = 0;
    for (int i = 0; i < constExps.size(); i++) {
      reducedValues.add(keptAsWritten(rounded.get(i)) ? constExps.get(i) : reduced.get(next++));
    }
  }

  /**
   * Adds each expression's value, or the expression itself where it has none. Calcite evaluates a
   * batch as one program, so one expression that raises stops the others: then each is tried alone.
   */
  private void evaluate(RexBuilder rexBuilder, List<RexNode> expressions, List<RexNode> values) {
    Checked checking = new Checked(rexBuilder);
    List<RexNode> checked = new java.util.ArrayList<>(checking.visitList(expressions));
    List<RexNode> evaluated = new java.util.ArrayList<>(checked.size());
    delegate.reduce(rexBuilder, checked, evaluated);

    boolean none = true;
    for (int i = 0; i < checked.size(); i++) {
      none &= evaluated.get(i) == checked.get(i);
    }
    if (none && checking.found && expressions.size() > 1) {
      for (RexNode expression : expressions) {
        evaluate(rexBuilder, List.of(expression), values);
      }
      return;
    }

    for (int i = 0; i < checked.size(); i++) {
      values.add(evaluated.get(i) == checked.get(i) ? expressions.get(i) : evaluated.get(i));
    }
  }

  /**
   * Puts the operators that raise in place of those that wrap, for integers, and Calcite's bitwise
   * functions in place of ChalkQL's, which Calcite can't evaluate.
   */
  private static final class Checked extends RexShuttle {
    private static final Map<SqlOperator, SqlOperator> RAISING =
        Map.of(
            SqlStdOperatorTable.PLUS, SqlStdOperatorTable.CHECKED_PLUS,
            SqlStdOperatorTable.MINUS, SqlStdOperatorTable.CHECKED_MINUS,
            SqlStdOperatorTable.MULTIPLY, SqlStdOperatorTable.CHECKED_MULTIPLY,
            SqlStdOperatorTable.DIVIDE, SqlStdOperatorTable.CHECKED_DIVIDE,
            SqlStdOperatorTable.DIVIDE_INTEGER, SqlStdOperatorTable.CHECKED_DIVIDE_INTEGER,
            SqlStdOperatorTable.UNARY_MINUS, SqlStdOperatorTable.CHECKED_UNARY_MINUS);

    private static final Map<SqlOperator, SqlOperator> CALCITES =
        Map.of(
            ChalkOperatorTable.BITAND, SqlStdOperatorTable.BITAND,
            ChalkOperatorTable.BITOR, SqlStdOperatorTable.BITOR,
            ChalkOperatorTable.BITXOR, SqlStdOperatorTable.BITXOR,
            ChalkOperatorTable.BITNOT, SqlStdOperatorTable.BITNOT);

    private final RexBuilder rexBuilder;
    private boolean found;

    Checked(RexBuilder rexBuilder) {
      this.rexBuilder = rexBuilder;
    }

    @Override
    public RexNode visitCall(RexCall call) {
      RexNode visited = super.visitCall(call);
      if (visited instanceof RexCall inner && CALCITES.containsKey(inner.getOperator())) {
        return rexBuilder.makeCall(inner.getType(), CALCITES.get(inner.getOperator()), inner.getOperands());
      }
      if (visited instanceof RexCall inner
          && RAISING.containsKey(inner.getOperator())
          && SqlTypeName.INT_TYPES.contains(inner.getType().getSqlTypeName())) {
        found = true;
        return rexBuilder.makeCall(inner.getType(), RAISING.get(inner.getOperator()), inner.getOperands());
      }
      return visited;
    }
  }

  /**
   * Whether {@code expression} must not be folded: it calls a declared function, or it still does
   * something {@link ChalkRounding} or {@link ChalkDatetimes} could not fold, which Calcite's
   * evaluation would round its own way, or it still cuts a text {@link TextCut} could not, which
   * Calcite cannot evaluate, or it still casts between bytes and text, which Calcite would write as
   * hexadecimal digits.
   */
  private static boolean keptAsWritten(RexNode expression) {
    return callsUserFunction(expression)
        || ChalkRounding.roundsSomething(expression)
        || ChalkDatetimes.losesDigits(expression)
        || TextCut.cutsSomething(expression)
        || Utf8Cast.castsSomething(expression);
  }

  /** Whether anything under {@code expression} is a call to a function the catalog declared. */
  public static boolean callsUserFunction(RexNode expression) {
    Finder finder = new Finder();
    expression.accept(finder);
    return finder.found;
  }

  private static final class Finder extends RexVisitorImpl<Void> {
    private boolean found;

    Finder() {
      super(true);
    }

    @Override
    public Void visitCall(RexCall call) {
      if (UserOperators.declarationOf(call.getOperator()) != null) {
        found = true;
      }
      return super.visitCall(call);
    }
  }
}
