package chalk.planner.plan;

/**
 * Whose SQL a statement's text is written in: how its names are quoted, and the forms its grammar has
 * beyond Calcite's. It says how the <b>statement</b> is read and nothing else. A policy's
 * expressions, a function's body and everything the catalog holds are ChalkQL's SQL whatever a
 * statement is written in, so one policy is read one way for every caller.
 */
public enum StatementDialect {
  /** ChalkQL's own: double quotes quote a name (D15). What a request that says nothing gets. */
  CHALKQL,

  /**
   * SQL Server's, as a client that speaks its protocol writes it: square brackets quote a name, and
   * {@code SELECT TOP n} limits rows ({@link SqlServerParser}).
   */
  SQL_SERVER;

  /** The dialect a request named; empty is ChalkQL's, and a name this planner has not is refused. */
  public static StatementDialect named(String name) {
    return name.isEmpty() ? CHALKQL : SqlConfigs.named(StatementDialect.class, name, "statement dialect");
  }
}
