package chalk.planner.plan;

import chalk.planner.ErrorCode;
import chalk.planner.UnsupportedFeatureException;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlInsert;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlNode;

/**
 * A statement that is not a query is refused by name as soon as it is parsed (D259, F407, ADR 0039 §2),
 * rather than left to fall over somewhere downstream: one that changes data, a schema, a transaction or a
 * session, or that asks about a statement rather than running it.
 *
 * <p>Two parsers let such statements through. Calcite's core parser, which every conformance but {@code
 * BABEL} uses, reads {@code INSERT}, {@code UPSERT}, {@code UPDATE}, {@code DELETE}, {@code MERGE}, {@code
 * CALL}, {@code EXPLAIN}, {@code DESCRIBE} and {@code ALTER SYSTEM SET}. Babel's also reads {@code CREATE
 * TABLE}, {@code BEGIN}, {@code COMMIT}, {@code SHOW} and {@code DISCARD}, which are parse errors under
 * the core parser.
 *
 * <p>Before this check, an {@code INSERT} into a table was validated and planned until no rule was found
 * for its {@code LogicalTableModify}, and the message was Calcite's list of what each rule did not do. A
 * {@code CREATE TABLE} was a raw {@code AssertionError} and a {@code BEGIN} an {@code
 * UnsupportedOperationException}, both reported as ChalkQL's own fault. None said what was wrong: that the
 * statement is no query. Refusing it before validation also says nothing of the tables it names.
 */
public final class QueriesOnly {

  private QueriesOnly() {}

  /** Refuses a statement that is not a query, whatever parser read it. Does nothing for one that is. */
  public static void check(SqlNode parsed) {
    SqlKind kind = parsed.getKind();
    if (kind.belongsTo(SqlKind.QUERY)) {
      return;
    }
    throw new UnsupportedFeatureException(
        ErrorCode.UNSUPPORTED_STATEMENT,
        "The " + name(parsed) + " statement",
        kind.belongsTo(SqlKind.DML)
            ? "ChalkQL runs queries and never changes data. Run the statement on the database that"
                + " holds the table."
            : "ChalkQL runs queries: a statement that changes a schema, a transaction or a session, or"
                + " that calls a procedure, has nowhere to run. Run it on the database itself.");
  }

  /**
   * What to call the statement in the message. {@code CREATE_TABLE} reads better as {@code CREATE
   * TABLE}, and {@code SqlKind.OTHER} — which is what Babel's {@code BEGIN}, {@code COMMIT},
   * {@code ROLLBACK}, {@code SHOW} and {@code DISCARD} all report — reads as nothing at all, so for
   * those the operator's own name is the only thing in the tree that names the statement a host
   * wrote.
   */
  private static String name(SqlNode parsed) {
    SqlKind kind = parsed.getKind();
    if (parsed instanceof SqlInsert insert && insert.isUpsert()) {
      return "UPSERT";
    }
    if (kind == SqlKind.OTHER && parsed instanceof SqlCall call) {
      String operator = call.getOperator().getName();
      if (!operator.isBlank()) {
        return operator;
      }
    }

    return switch (kind) {
      case PROCEDURE_CALL -> "CALL";
      case SET_OPTION -> "SET";
      case DESCRIBE_SCHEMA, DESCRIBE_TABLE -> "DESCRIBE";
      default -> kind.name().replace('_', ' ');
    };
  }
}
