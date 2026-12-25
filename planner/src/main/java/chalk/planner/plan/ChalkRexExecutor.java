package chalk.planner.plan;

import java.util.List;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexCall;
import org.apache.calcite.rex.RexExecutor;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.rex.RexVisitorImpl;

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
    delegate.reduce(rexBuilder, reducible, reduced);
    int next = 0;
    for (int i = 0; i < constExps.size(); i++) {
      reducedValues.add(keptAsWritten(rounded.get(i)) ? constExps.get(i) : reduced.get(next++));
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
