# Error codes

Every exception ChalkQL raises on purpose names the rules it breaks, each by a code:
`ChalkException.Violations` lists them, and `ChalkException.Code` is the first one's.
`ContextRequiredException` and `PlanningCancelledException` derive from framework types, so each
carries a `Code` of its own. The message ends with the code in brackets:

```text
Invalid catalog at schemas[0] (sales).tables[1] (orders): table name 'orders' is used twice in
schema 'sales' [DuplicateName]
```

A code names the rule the error meets and the remedy that goes with it, and the message names
the case. A host can branch on the code, or log it without the table, column and principal names
a message carries. A code is text, compared ordinally, and `ChalkErrorCodes` has a constant for
each one below; a planner newer than the client can send a code it has no constant for, which
the error carries as it was sent. ChalkQL stops at the first rule it finds broken, so an error
carries one violation today. One raised through a constructor that takes no code carries none,
and its `Code` is null.

Arguments a call gets wrong in its own shape, such as a null where a value is required, are the
framework's `ArgumentException` and carry no code.

Every `ChalkException` is an ADO.NET `DbException`, and answers `SqlState` from its code: the SQL
standard's SQLSTATE where it has one, PostgreSQL's where it does not, as each entry below lists
it. A host that branches on a class reads its first two characters: `42` for the statement or
access, `22` for a value, `57` for a cancellation, `08` for the planner's connection. Every access
refusal is `42501`, and the code says which rule. Where a source or a host's code raised an error
of its own that carries a SQLSTATE, as a database provider's does, `SourceFailed`,
`ExecutionFailed` and `PolicyIndeterminate` answer that one instead. A SQLSTATE is part of the
contract: once released it does not change.

## Catalog declarations

Raised when a catalog is built or registered (`CatalogValidationException`), before any
statement is planned. The message names the place in the catalog, as a path such as `schemas[0]
(sales).tables[2] (orders).columns[1]`.

### EmptyName

SQLSTATE `42602` (invalid name).

A schema, table, column, function, parameter, index or source id that must be given was left
empty.

**What to do:** Give it a name.

### DuplicateName

SQLSTATE `42710` (duplicate object).

Two schemas, tables, columns, functions, parameters, indexes, foreign keys or fields share a
name where names must be unique. Names of schemas, tables, columns and fields match ignoring case, so
discovery refuses a database's two tables `"Emp"` and `emp`.

**What to do:** Rename one of them. Give one of two discovered tables another name with
`AddTable(name, remoteName)`.

### UnknownName

SQLSTATE `42704` (undefined object).

A declaration names a schema, table, column, function, parameter, index, source, role, scope or
kind that the catalog or the policy does not hold, often through a misspelling.

**What to do:** Correct the name, or declare what it names first.

### ColumnIndexOutOfRange

SQLSTATE `42P10` (invalid column reference).

A descriptor refers to a column by its position, and the position is past the end of the table.
This comes from a descriptor built in code rather than from a builder.

**What to do:** Correct the descriptor's column position.

### ReservedName

SQLSTATE `42939` (reserved name).

A name begins with a prefix the planner keeps for its own markers, or a user function has the
name of a built-in function it would shadow.

**What to do:** Rename it.

### ValueOutOfRange

SQLSTATE `22003` (numeric value out of range).

A number outside the range its setting allows: a negative row count, a cost that is not finite,
a DECIMAL precision above 38, a join-policy limit below zero. The message gives the range.

**What to do:** Use a value in the range the message gives.

### TypeMismatch

SQLSTATE `42804` (datatype mismatch).

Two columns that a declaration pairs have different types: a foreign key and its parent key, a
path step's two columns, a partition's columns and the partitioned table's, a type declared
beside the one inferred from a CLR member.

**What to do:** Make the two types agree.

### UnsupportedType

SQLSTATE `0A000` (feature not supported).

A type that cannot be used where it is declared or read: a LIST of LISTs, a COMPOSITE inside
another, a COMPOSITE column on a source that is not in-process, a provider or Arrow type ChalkQL
has no type for.

**What to do:** Use a type ChalkQL supports there; the message says which are.

### NotAUniqueKey

SQLSTATE `42830` (invalid foreign key).

A join that a declaration relies on — an association, a path step, a `Through` parent — is not
on a declared unique key of the table it reaches, so it could match a row more than once and
multiply rows.

**What to do:** Declare the unique key, or join on one.

### IncompleteDeclaration

SQLSTATE `42P17` (invalid object definition).

A declaration lacks a part it needs: a catalog with no schema, a table with no column, a key or
index with no column, an index kind or sort direction left unspecified.

**What to do:** Supply the missing part.

### InvalidIndex

SQLSTATE `42P17` (invalid object definition).

An index, collation or covering set that cannot work as declared: a prefix index over more than
one column or over a column that is not text, a covering set that leaves out a key column, a
built-in index over a collection with no positions.

**What to do:** Correct the index declaration.

### InvalidForeignKey

SQLSTATE `42830` (invalid foreign key).

A foreign key that does not pair its columns with its parent's key: no columns, or a different
number of columns from the parent key.

**What to do:** Correct the foreign key.

### InvalidPartitioning

SQLSTATE `42P16` (invalid table definition).

A partitioned table whose partitions do not match it: no partitions, a partition that says
neither its value nor its range, a partition with other columns than the table.

**What to do:** Correct the partitions.

### InvalidNativeQuery

SQLSTATE `42P17` (invalid object definition).

A query registered with `AddNativeQuery` can't be used as a table. `Build()` says which it is:

- **The database refused it.** ChalkQL sends the query in brackets inside a `SELECT`, so it must be
  one query and nothing else. `SHOW`, `CALL`, `EXEC` and a change to data can't be one.
- **It holds a parameter it doesn't declare**, such as `?`, `$1`, `@p0` or `@ctx.desks`. ChalkQL marks its
  own values that way.
- **It declares a value its text doesn't use**, or its source takes no parameters.
- **It leaves a quote or a comment open**, or closes a bracket it doesn't open.
- **A column has no certain type**, has no name, or shares its name with another.

**What to do:** Correct the query. Write a value as `@name` or `@ctx.name`, and declare it with `Parameter`,
`Context` or `ContextList`. For a column, name it with `AS` and cast it to the type you want, or
give `AddNativeQuery` the columns yourself. Write PostgreSQL's `?` operator as `jsonb_exists`.

### InvalidFunction

SQLSTATE `42P13` (invalid function definition).

A user function whose declaration disagrees with itself: a table function with no row type, a
property that only an aggregate has on a scalar function, a default on a required parameter, a
SQL body that does not parse or names a parameter it does not declare. Also a native query that
takes arguments, read without them or given a column as one.

**What to do:** Correct the function's declaration. Call a native query with constants, parameters or
expressions over them, and join its rows on the rest.

### InvalidCapabilities

SQLSTATE `42P17` (invalid object definition).

A source's capabilities or dialect profile contradict each other or the source's query language:
pushable work on a source that takes no queries, OFFSET without LIMIT, a case-insensitive
collation beside LIKE that matches code points, a dialect, conformance level or library the
planner does not know.

**What to do:** Correct the capabilities or the dialect profile.

### InvalidJoinPolicy

SQLSTATE `42P17` (invalid object definition).

A join policy whose limits are negative, or a pair rule that prefers a strategy it does not
allow, or that names a source the engine does not have. The engine's own policy is checked when
the engine is created and at every refresh, and a statement's when it is prepared.

**What to do:** Correct the join policy. A source's id is the one it was built with, in the same
case, and an empty id stands for any source.

### InvalidZone

SQLSTATE `42P17` (invalid object definition).

The sources of one catalog declare different security domains (zones), or only some of them
declare one, or a zone is written with white space around it. One catalog is one zone.

**What to do:** Build one engine per zone over that zone's sources, and declare the same zone on
every source of a catalog.

## Entitlement declarations

Raised when a catalog that carries entitlements is registered. The message names the table, the
column and the rule.

### InvalidEntitlement

SQLSTATE `42P17` (invalid object definition).

An entitlement whose rules cannot take effect as written: a mask no rule reaches, a rule that
discloses Masked with no mask, an aggregate allow-list naming a function that is not a
population aggregate, an entitlement that does not parse or type-check. Raised at registration,
and by the planner when it applies the entitlement.

**What to do:** Correct the entitlement; the message names the table, the column and the rule.

### MaskReadsProtectedColumn

SQLSTATE `42P17` (invalid object definition).

A mask, placeholder or default reads a column that is itself protected. A mask is evaluated over
the raw row, so it would disclose what the other column's rules withhold.

**What to do:** Read an unprotected column in the mask, or protect less.

### MissingEntitlement

SQLSTATE `42P17` (invalid object definition).

`CatalogOptions.RequireEntitlements` is on and a table carries no entitlement and is not marked
public.

**What to do:** Give the table an entitlement, or mark it public.

## Tenancy policy

Raised when a tenancy policy is compiled against a catalog.

### InvalidPolicy

SQLSTATE `42P17` (invalid object definition).

The tenancy policy's own declarations disagree with each other or with the catalog: it speaks
about a source the catalog does not hold, a combination names a role twice or no role, a handle
comes from another policy, a kind is declared both as a tenancy and a subject kind. Or a policy
that declares no combinations reaches more scopes on one table than ChalkQL will compile: five,
a grant's own and four that confine it.

**What to do:** Correct the policy. For more scopes on a table, declare the combinations its
grants hold.

### InvalidTenancyPath

SQLSTATE `42P17` (invalid object definition).

A path does not lead from a row to where its kind is held: it has no step, goes up where it may
not, returns to its own table, ends somewhere other than its endpoint, or uses a step with no
foreign key or association to follow.

**What to do:** Correct the path's steps or its endpoint.

### VisibilityCycle

SQLSTATE `42P19` (invalid recursion).

A table's visibility derives, through `Through` or a path, from a chain that returns to a table
already on it. A row's visibility cannot derive from itself.

**What to do:** Break the cycle.

### ProtectedBridgeKey

SQLSTATE `42P17` (invalid object definition).

A bridge table's key column, which the mechanism reads raw and never discloses, is protected by
a rule, a realm or the table's default.

**What to do:** Leave the bridge key unprotected, or reach the endpoint another way.

### InvalidAccessRule

SQLSTATE `42P17` (invalid object definition).

An access rule or realm that names what it may not: a column or realm the table does not hold,
`Roles.Visible` beside other grantees, a role that does not resolve on the table, a verdict and
a shape that cannot go together.

**What to do:** Correct the access rule.

### UnansweredCombination

SQLSTATE `42P17` (invalid object definition).

A combination the policy declares for a role resolves on a table, but its kinds are reached
along different routes, so no one route answers the whole combination.

**What to do:** Declare the kinds where one route holds them all, or declare the combination for
the tables that can answer it.

### ConfinementUnavailable

SQLSTATE `42P17` (invalid object definition).

A grant would be confined along a kind that the table cannot confine by: the kind is not on the
table's own row or along the same path.

**What to do:** Declare the kind on the table, or hold the grant unconfined.

### ParentVisibilityLeavesRoleOut

SQLSTATE `42P17` (invalid object definition).

A path takes a kind from a parent, and the parent's visibility rule leaves out a role the table
admits. By default the role then reads nothing along that path. The policy is refused where that
leaves the role with no way into the table at all, and, in a policy that requires explicit parent
visibility, wherever the path does not name the role.

**What to do:** If the role should read the table by the parent's value of the kind, as a marking,
declare `.ExemptFromParentVisibility(role)` on the path. If the parent's rule should keep it out,
remove the role from the table's visibility rule (giving the table a rule of its own if it has
none), or, where the policy requires it, declare `.BoundByParentVisibility(role)` on the path.

## Principals and grants

Raised when a principal's grants are bound to a policy, before the statement is planned.

### InvalidGrant

SQLSTATE `28000` (invalid authorization specification).

A grant names a role, scope or kind the policy does not declare, is global where the policy does
not permit global grants, or is confined along its own kind or twice along one.

**What to do:** Correct the grant builder.

### UndeclaredCombination

SQLSTATE `28000` (invalid authorization specification).

A grant's scopes are not one of the combinations the policy declares for its role. A policy that
declares combinations compiles those and nothing else, so a grant of any other shape is refused
rather than left to reach less, or more, than was meant.

**What to do:** Build the grant with the scopes its role's combination requires, or declare the
combination.

## Request context and parameters

Raised when a request's context or a statement's parameters are bound. A refused value is never
quoted: the message names what was bound and the CLR type bound to it.

### ContextRequired

SQLSTATE `28000` (invalid authorization specification).

A statement over a catalog that carries entitlements was prepared or run without an execution
context, or a plan prepared for a shape was run without the values it needs. Also a statement that reads
a native query whose text takes a value of the context, with no context or one that doesn't bind it.

**What to do:** Bind the principal's context when preparing, or its values when executing.

### InvalidContext

SQLSTATE `22023` (invalid parameter value).

A context the statement cannot use: a value with no type, a name bound twice, a list used as a
table, a relation in an IN list, a name the statement reads that the context does not bind, rows
with the wrong number of values. Also a list for a native query that is longer than its source's
`MaxInList`, or a single value where its text takes a list.

**What to do:** Correct the context; the message names the value.

### ParameterBinding

SQLSTATE `22023` (invalid parameter value).

A value bound to a parameter or a context value that its type does not hold exactly (a fraction
to an integer, text to a number, a value out of range), a NULL bound to a parameter declared NOT
NULL, a malformed LIKE pattern, a converter that failed, or a list bound where no list fits. The
message names what was bound and its CLR type, never the value. The same code refuses, at prepare,
declared parameter types that are not one per parameter.

**What to do:** Bind a value of the parameter's type, or declare one type for each parameter.

## Statements

Raised when a statement is prepared (`PlanningException`). The message carries the position in
the SQL where the planner knew one.

### SqlSyntax

SQLSTATE `42601` (syntax error).

The statement does not parse.

**What to do:** Correct the SQL at the position the message gives.

### SqlValidation

SQLSTATE `42000` (syntax error or access rule violation).

The statement parses, but names a table or column that does not exist, has a name in double quotes
that is spelled otherwise in the catalog, combines types SQL does not allow, or writes a LIKE pattern
that is malformed under its escape.

**What to do:** Correct the SQL at the position the message gives. A name in double quotes is matched
exactly: spell it as the message does, or leave the quotes out.

### UnsupportedStatement

SQLSTATE `0A000` (feature not supported).

A statement that is not a query: one that changes data, such as an `INSERT`, `UPDATE`, `DELETE`
or `MERGE`, or one that changes a schema, a transaction or a session. ChalkQL runs queries and
never changes data. It is refused by name before the tables it names are looked up.

**What to do:** Run it on the database that holds the table.

### UnsupportedSql

SQLSTATE `0A000` (feature not supported).

Valid SQL that ChalkQL does not plan: a join type, a `DISTINCT` aggregate with grouping sets, a
LATERAL form it cannot decorrelate, a table function used outside its form.

**What to do:** Rewrite the statement; the message says what is not planned.

### UnsupportedFunction

SQLSTATE `0A000` (feature not supported).

A function, operator or aggregate that ChalkQL does not implement for these arguments.

**What to do:** Use a function it implements; the message lists them where it can.

### UnsupportedCast

SQLSTATE `42846` (cannot coerce).

A cast between two types that ChalkQL does not convert.

**What to do:** Cast through a type ChalkQL supports.

### IncomparableType

SQLSTATE `42804` (datatype mismatch).

A LIST or a COMPOSITE used where values are ordered or compared: ORDER BY, GROUP BY, a join key,
an index key, a set operation that compares rows.

**What to do:** Order or compare by a scalar, such as one of a composite's fields.

### NonConstantArgument

SQLSTATE `0A000` (feature not supported).

An argument that has to be a literal or a parameter is computed: a LIKE escape, a percentile
fraction, a LISTAGG separator, a window's size or slide. Or a LIKE pattern reads a column.

**What to do:** Pass a literal or a parameter. A LIKE pattern may also be computed from them, as
`@name || '%'` is.

### CrossSourceJoinRefused

SQLSTATE `54000` (program limit exceeded).

A join made in the engine would fetch more rows from one database than the join policy's
`local_join_max_rows` allows. The message names the database, the estimate, and any table whose
size nobody has counted.

**What to do:** Narrow the join, or raise the join policy's limit. Where the message says a table
hasn't been counted, give it a row count: it is taken to be large until then.

### NotTotallyOrdered

SQLSTATE `0A000` (feature not supported).

The request requires an answer that is fully determined by the statement and what its tables declare
(`PrepareOptions.TotalOrdering` is `Require`), but the statement leaves some ordering unspecified.
This can arise from:

- A `LIMIT`, `OFFSET` or first-row selection without `ORDER BY`, or with tied sort keys.
- A window function such as `ROW_NUMBER` without an ordering, or whose ordering has ties.
- An aggregate such as `STRING_AGG` without an ordering, or whose ordering has ties.
- A multi-row result without `ORDER BY`, or with tied sort keys.

> [!NOTE]
> Floating-point sums are allowed to differ, and functions whose value changes between runs, such as
> `CURRENT_TIMESTAMP` or a host function declared `Stable()` or `Volatile()`, aren't assessed.

Where a table declares an order that covers a unique key, ChalkQL uses it to stabilise otherwise
open first-row selection. A standing view keeps one row per key, so its key orders it: a view is
refused only for what leaves its rows open, and so is a statement prepared with
`PrepareOptions.ResultKey`, as a statement for a view should be. The error message identifies each
remaining reason and the columns involved.

**What to do:** Add an `ORDER BY` that uniquely orders the relevant rows, typically by including the
table's key. Alternatively, declare the table's key or ordering so ChalkQL can use it. A key covers
the whole table, so uniqueness that holds for only some of its rows, such as one acknowledgement per
activity in a table that also records many views of it, can't be declared: there, add a tiebreaker
after the `ORDER BY`'s keys, such as the joined table's own key. Where the ties never occur, it
changes no answer. To inspect the ambiguities without rejecting the statement, prepare it with
`TotalOrdering` set to `Report`.

### PlanningAborted

SQLSTATE `57014` (query canceled).

The planning budget this request set ran out before the planner had a complete plan.
`PlanningException.PlanningState` says what had been measured.

**What to do:** Simplify the statement, or allow a larger budget.

### PlanTooDeep

SQLSTATE `54001` (statement too complex).

A plan nests deeper than the client's limit: a statement with sub-queries or joins nested by the
hundred.

**What to do:** Simplify the statement, or raise `PlanNestingLimit` on a host whose threads have
the stack for it.

## Entitlement refusals

Raised when a statement is prepared and the entitlements decline it (`EntitlementException`).
`Refusals` has one refusal for each rule the statement breaks, and `Refusal` is the first: each
carries its code, the matching `EntitlementRefusal.Reason`, the table, the column and the use,
and the result the statement would have had.

### PopulationOnly

SQLSTATE `42501` (insufficient privilege).

A column the principal may only aggregate was used some other way: returned as a value,
compared, grouped or sorted by. `Refusal.Permitted` names the aggregates it allows.

**What to do:** Aggregate the column with one of the permitted aggregates.

### Statistical

SQLSTATE `42501` (insufficient privilege).

A statistical column was read under a window function, or a declared unique key of its table was
compared or grouped by.

**What to do:** Read the column only through aggregates over whole groups.

### Redacted

SQLSTATE `42501` (insufficient privilege).

A column that discloses nothing to this principal was named or surfaced by a star, under a
redaction policy that refuses rather than returning a placeholder.

**What to do:** Leave the column out, or prepare under a redaction policy that returns a
placeholder.

### Star

SQLSTATE `42501` (insufficient privilege).

A star, or a ROW over a table's columns, under a star policy that refuses it while the catalog
carries entitlements.

**What to do:** Name the columns.

### NoVisibleRows

SQLSTATE `42501` (insufficient privilege).

The statement can return no row for this principal, and `RefuseWhenNoVisibleRows` asks for a
refusal rather than an empty answer.

**What to do:** Bind a principal whose grants reach the table, or accept the empty answer.

### PushdownRequired

SQLSTATE `42501` (insufficient privilege).

A table's row predicate is declared `PUSHDOWN_REQUIRED`, and the plan would evaluate it in the
engine rather than in the source.

**What to do:** Let the source evaluate the predicate, or relax the requirement.

### EntitlementBinding

SQLSTATE `42501` (insufficient privilege).

An entitlement this request's binding time cannot apply, such as a membership of a bound
relation under a negation when the context is bound at execution.

**What to do:** Bind the context when preparing, or restate the entitlement.

### DisclosureNameCollision

SQLSTATE `42701` (duplicate column).

`IncludeDisclosureColumns` would add a disclosure column whose name the statement already
produces.

**What to do:** Rename the statement's column.

## Execution

Raised while a prepared statement runs.

### UnknownSource

SQLSTATE `42704` (undefined object).

The plan names a source the engine does not hold.

**What to do:** Register the source with the engine.

### UnsupportedOperator

SQLSTATE `0A000` (feature not supported).

A plan operator this executor, or a source, does not run.

**What to do:** Report it with the statement.

### UserFunctionContract

SQLSTATE `39000` (external routine invocation exception).

A user function was given, or returned, a value of a type its implementation may not take or
return: a CLR type outside the ones its tier takes, a table function's row member of another
type than its column.

**What to do:** Change the function's signature or its declared types.

### UserFunctionUnavailable

SQLSTATE `42883` (undefined function).

A plan calls a user function that the live catalog does not declare, or that nothing is
registered to implement.

**What to do:** Prepare the statement against the catalog that declares the function, and
register its implementation.

### InvalidUtf8

SQLSTATE `22021` (character not in repertoire).

Bytes that were about to become a STRING value are not valid UTF-8. They came from a POCO member, a
source or a user function, or from a statement that casts a binary value to text.

**What to do:**

- **A member, a source or a function gave the bytes:** return valid UTF-8, or declare the member
  BINARY if it is not text.
- **The statement has a cast, such as `CAST(b AS VARCHAR)`:** some value of `b` is not text. To get
  NULL for those values instead of an error, write `SAFE_CAST(b AS VARCHAR)`. That function comes from
  BigQuery, so prepare the statement with `Libraries = [SqlLibrary.BigQuery]`. SQL Server's
  `TRY_CAST(b AS VARCHAR)` does the same, with `Libraries = [SqlLibrary.Mssql]`.

A cast in an access policy does not fail the statement this way. A row predicate leaves the row out,
and a rule's condition counts as false for that row.

### MemoryBudgetExceeded

SQLSTATE `53200` (out of memory).

A query needed more memory than its execution arena allows; or a standing view would hold more than
its `StateBudget`, or, publishing every version, fell more than its `MaxBacklog` of refreshes behind.

**What to do:** Narrow the query, or raise the arena's budget. For a view, raise `StateBudget`;
for one past its `MaxBacklog`, update it more often or raise `MaxBacklog`, and make it again.

### BatchLifetime

SQLSTATE `55000` (object not in prerequisite state).

A batch's column was read after the producer had moved on to the next batch.

**What to do:** Copy what has to outlive the batch before reading the next one.

### ExecutionFailed

SQLSTATE `38000` (external routine exception).

An exception that is not ChalkQL's was thrown while the query ran: one from a host's source or
function, or from the runtime. It is wrapped in an `ExecutionException`, which names the operator
and the plan. A ChalkQL exception is never wrapped: it reaches the host as itself, under its own
code.

**What to do:** See the inner exception.

### CommandTimeout

SQLSTATE `57014` (query canceled).

An ADO.NET command (`ChalkCommand`) ran past its `CommandTimeout`, counted from the start of the
call that prepares or runs it, and was cancelled (`CommandTimeoutException`). Reading a result
counts too, until the reader is closed.

**What to do:** Raise the command's `CommandTimeout`, or set it to 0 for no limit.

### PolicyIndeterminate

SQLSTATE `42501` (insufficient privilege).

An access policy met data it could not decide for a row, and the statement's result is withheld
(`PolicyIndeterminateException`). A condition or a mask of the policy, or a source running one,
could not be evaluated for a row, where that could not be settled closed: a mask that raised,
through a host function declared `.Leakproof()` that broke its promise, say, or a source that raised
on a table marked `PUSHDOWN_REQUIRED`. Nothing in ChalkQL failed. The exception names the table, the
source's error class where there is one, and a correlation id; it never carries the reason, which
could quote a value the policy hides.

**What to do:** Register an `IIndeterminateDecisions` observer with `WithEntitlements` to be
handed the reason under the same correlation id, and correct the mask, function or source it names.

## Sources

Raised by a source, or by the engine about a source.

### SourceContract

SQLSTATE `HV000` (fdw error).

A source answered outside its contract: a batch with other columns than were asked for, a NULL
in a NOT NULL column, a DECIMAL outside its declared precision, pushed work it did not declare,
a table or index it does not hold.

**What to do:** Correct the source, or its declaration.

### SourceRefresh

SQLSTATE `22023` (invalid parameter value).

A refresh does not fit its source: it names a table twice, carries rows of another type, changes
the row shape, or comes from an editor that returned nothing. A prepared replacement is refused
here too: for a keyed table, for a cut past the table's rows, once it has been committed or
disposed, and at its commit when the table was replaced after it was prepared.

**What to do:** Correct the refresh. A replacement refused at its commit is prepared again from the
rows the table holds now.

### DeclarationNotHeld

SQLSTATE `23000` (integrity constraint violation).

A declared ordering, unique key or foreign key does not hold over the data: rows out of the
declared order, a key that repeats, a foreign key with no parent row.

**What to do:** Correct the data or the declaration, or turn off the check where the host
guarantees it another way.

### SourceFailed

SQLSTATE `HV000` (fdw error).

The source raised an error of its own while running a query or a scan. The inner exception is
the provider's.

**What to do:** See the inner exception.

### SourceTimeout

SQLSTATE `57014` (query canceled).

A time limit stopped a source's query. The exception's `Limit` says which: `QueryTimeout`, the
source's own `SourceOptions.QueryTimeout`, spent waiting on the database; or `Connection`, a limit
the connection or the database enforced, such as the driver's command timeout or PostgreSQL's
`statement_timeout`. `WhileOpening` says the time ran out opening a connection, as when a connection
pool has none free.

**What to do:** For `QueryTimeout`, raise it, or leave it unset so the connection's limits govern. For
`Connection`, raise the limit where it is set: the connection string or the database.

### StalePlan

SQLSTATE `0A000` (feature not supported).

A plan was prepared against a catalog that has since changed: a table it reads has a different
shape now. A table whose row count has moved tenfold makes a statement stale too, but such a
statement still runs, so nothing is raised: `PreparedQuery.IsStale` says to prepare it again.

**What to do:** Prepare the statement again.

### ConformanceFailed

SQLSTATE `HV000` (fdw error).

A source failed its conformance check against its own descriptor.

**What to do:** Correct the source; the report says which probe failed and why.

## Standing views

A standing view keeps a statement's result current as one row per key. These refusals keep a view
equal to what its statement returns at each epoch.

### ClockRequired

SQLSTATE `55000` (object not in prerequisite state).

A view reads the current time — through `CURRENT_TIMESTAMP`, `LOCALTIMESTAMP`, `CURRENT_DATE`, or the
parameter named as the engine's clock — and the engine has no clock, or no refresh has set it yet. In
a view, the current time is the clock's time at the view's epoch. On an engine that names a clock,
any query that reads the time is refused the same way, with `ClockRequiredException`, until a
refresh sets the clock.

**What to do:** Name the engine's clock with `ChalkEngineOptions.Clock`, and move it with
`AdvanceClock` in a refresh before a view is updated, or a query reads the time.

### InexactAccumulation

SQLSTATE `0A000` (feature not supported).

A view computes a column by accumulating floating point: `SUM` or `AVG` over `REAL` or `DOUBLE`, as
an aggregate or over a window, or a host aggregate over them. A floating-point sum moves with the
order its rows are added in, so the view could differ from what its statement returns by rounding.

**What to do:** Cast the value to `DECIMAL` to keep the view exact, or accept rounding with
`Exactness = ViewExactness.EqualUpToRounding`.

### NondeterministicFunction

SQLSTATE `42P17` (invalid object definition).

A view calls a host function declared `Stable()` or `Volatile()`, whose result can change while its
arguments do not; or, where the view sets `RequireExplicitImmutable`, one whose registration does not
say `Immutable()`.

**What to do:** Declare `Immutable()` on the function's registration if its result depends only on
its arguments; otherwise move what it reads into a table refreshed in epochs, and join it.

### UnsupportedInView

SQLSTATE `0A000` (feature not supported).

A view's statement ends in an `ORDER BY` without a `LIMIT`, though a view's rows have no order; or
takes a `LIMIT` whose order is not total — not its last step, or not ordered by every key column —
so the input's order would choose which tied rows it keeps. Or, in a view that reads databases
when they are refreshed, a database read takes values from the rest of the statement — a lookup,
broadcast or adaptive join, or a scan pruned by keys — so it could not be kept between refreshes.
Or a view asks for incremental maintenance, and its statement has something maintenance does not
keep: the message names it, and where it is in the plan.

**What to do:** Drop the `ORDER BY`; order a `LIMIT` by every key column, as the statement's last
step, or drop it. For a database read, let the join be local: drop the rule in
`ViewOptions.Prepare.JoinPolicy` that asks otherwise for the pair of sources. For incremental
maintenance, make the view with `ViewMaintenance.Recompute`, or write the statement without what
the message names.

### SourceOutsideEpochs

SQLSTATE `0A000` (feature not supported).

A view reads a source whose rows change outside the engine's refreshes: one over a database, which
cannot take part in a refresh.

**What to do:** Set `DatabaseReads = ViewDatabaseReads.WhenRefreshed`, and the view reads the
database when it is made and again each time a refresh names the table; or load what the view
needs into an in-process table, and refresh it in epochs.

## Engine and planner

Raised about the engine, the planner process or the request itself.

### PlannerUnavailable

SQLSTATE `08006` (connection failure).

The planner process could not be reached, did not answer within the deadline, or answered as
something other than a planner.

**What to do:** Check that the planner process is running and reachable.

### IrVersionMismatch

SQLSTATE `08P01` (protocol violation).

The planner and this client share no plan format, or a plan uses a node this client does not
know.

**What to do:** Use matching versions of the ChalkQL packages and the planner.

### InvalidConfiguration

SQLSTATE `22023` (invalid parameter value).

Planner or engine options that cannot be honoured: a limit below one, two transports at once, an
option with no value.

**What to do:** Correct the options.

### InvalidRequest

SQLSTATE `22023` (invalid parameter value).

A request the planner will not act on as written: statistics with no engine instance, a
redaction with no salt where one is needed.

**What to do:** Correct the request.

### UnknownExtension

SQLSTATE `0A000` (feature not supported).

A request carries an extension that no handler is registered for, carries one twice, or carries
one that does not parse. An extension is never ignored, since a policy silently dropped is a
policy not enforced.

**What to do:** Register the extension's handler, or drop the extension.

### RecordedPlanMissing

SQLSTATE `26000` (invalid sql statement name).

A recorded planner holds no plan for the statement.

**What to do:** Record the plan; the message carries the command.

### PlanningCancelled

SQLSTATE `57014` (query canceled).

The host cancelled the prepare. `PlanningCancelledException.PlanningState` says how far planning
had got.

**What to do:** Nothing, unless the cancellation was not meant.

### PlanBreaksEntitlements

SQLSTATE `XX000` (internal error).

The client checked a plan against the catalog's own entitlements before running it and found a
read or a disclosure that contradicts them. The plan does not run. The same code refuses a plan a
statement took after its prepare, for another length of a list parameter, that came with another
entitlements report than the statement's.

**What to do:** Report it with the statement: the planner returned a plan that breaks the
policy, or a report that differs for the same statement.

### Internal

SQLSTATE `XX000` (internal error).

A guard ChalkQL holds itself to was reached: a plan that breaks an invariant of the plan format,
a rewrite that left something it should not have. Reaching one is a bug.

**What to do:** Report it with the statement and, where the message carries one, the invariant
or correlation id.
