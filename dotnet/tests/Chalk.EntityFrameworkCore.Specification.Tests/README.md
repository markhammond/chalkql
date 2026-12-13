# EF Core's Northwind query suites over ChalkQL

EF Core's relational specification tests (`Microsoft.EntityFrameworkCore.Relational.Specification.Tests`
10.0.16, MIT, used as a package) measure the read-only provider (design 83 §5). This project runs the 24
Northwind query suites EF Core's own SQLite provider runs, over the suites' own Northwind classes and data
in an in-process source (`NorthwindTables`). Expected answers come from the suites' LINQ to objects over the
same data, so nothing expected is written here.

The tables are declared as SQL Server's Northwind holds them: each clustered on its primary key (a declared
collation, so a scan reads rows in key order), with the indexes EF Core's model declares and the foreign keys,
checked against the data when the source is built. The fixture configures the provider as EF Core's own
providers configure their suites: tracking, which is EF Core's default and which the ChalkQL provider turns off
by default, and one query per statement. The suites
are built on xUnit v2, which is why they are a project of their own.

## The SQL each test sends

Each test's SQL is pinned as EF Core's own provider suites pin it with `AssertSql`: the statements the provider
sent, recorded per suite in `Goldens/` and compared after every test (`SqlGoldens`). A change to the SQL the
provider writes then fails as a diff, even when the answer stays the same. A test sends what EF Core's SQL logger
captures between the suite's constructor and the end of the test, statements ChalkQL refuses included; a
theory's synchronous and asynchronous runs send the same SQL, so they share one golden. A test that cancels a
query part way sends what the cancellation leaves it time to, so it has none.

To record the goldens after a deliberate change, run the suites with `CHALK_RECORD_SQL=1` and review the diff.

## The second run, over SQLite

Every suite runs twice: in process, as above, and over the same rows in a SQLite database behind ChalkQL's
ADO.NET source (`NorthwindSqlite`), which measures what ChalkQL sends a database as well as the provider. The
database is created from the in-process source's own descriptions, with the same columns and types, SQL Server's
primary keys and EF Core's indexes, and registered by discovery, as a host registers a real database. A suite's
overrides live in one base class both runs share; only the in-process run keeps the SQL goldens, since the SQL
EF Core writes does not depend on where the rows are.

Five tests take a first row with no `ORDER BY` (`Sum_over_scalar_returning_subquery`, `Sum_over_Any_subquery`,
`First_on_collection_in_projection`, `FirstOrDefault_with_predicate_nested` and
`Client_projection_with_string_initialization_with_scalar_subquery`). Any row answers that, and SQLite promises
no scan order, so over SQLite each is EF Core's own test with the first row named, `OrderBy(o => o.OrderID)`
before its `First` or `FirstOrDefault`, the order EF Core's expected results come in. In process the unordered
form stays, and the clustered tables answer it in key order.

## Results

| Suite | Passed | Skipped |
|---|---:|---:|
| AggregateOperators | 418 | 2 |
| AsNoTracking | 24 | 0 |
| AsTracking | 6 | 0 |
| ChangeTracking | 17 | 0 |
| Compiled | 32 | 0 |
| DbFunctions | 28 | 1 |
| EFPropertyInclude | 238 | 0 |
| Functions | 20 | 0 |
| GroupBy | 508 | 4 |
| Include | 236 | 0 |
| IncludeNoTracking | 236 | 0 |
| Join | 128 | 4 |
| KeylessEntities | 40 | 0 |
| Miscellaneous | 931 | 4 |
| Navigations | 146 | 0 |
| QueryFilters | 33 | 0 |
| QueryTagging | 9 | 0 |
| Select | 372 | 0 |
| SetOperations | 180 | 1 |
| SplitInclude | 234 | 1 |
| SplitIncludeNoTracking | 234 | 1 |
| Sql | 8 | 0 |
| StringInclude | 238 | 0 |
| Where | 408 | 0 |
| **All 24** | **4,724** | **18** |

Nothing fails. Nine of the skips are EF Core's own; the other nine name their cause below. A test whose
statement ChalkQL or EF Core refuses is overridden to assert the refusal, so it fails the day the statement
plans and can become an ordinary test again.

The SQLite run passes and skips the same tests, suite by suite.

## Refused, and asserted as refused

Counts below are test methods, each run synchronously and asynchronously.

By ChalkQL, each naming the shape (22):

- a correlated sub-query that constrains two tables by the same outer column, which Calcite's decorrelator
  rewrites into a shape ChalkQL does not run (7);
- a correlated sub-query the decorrelator cannot rewrite: an aggregate on a left correlate, `GROUP BY` with
  `OFFSET`, first rows nested two deep over both outer queries (6);
- `COLLATE`, which ChalkQL does not have (3);
- month and year arithmetic, which the executor does not implement (2);
- `LIKE` with a computed pattern, `^` (bitwise XOR), an aggregate in a sub-query's `WHERE` over the outer
  query's group, and an aggregate of an outer query's column inside a sub-query (1 each).

By EF Core, much as its SQLite suite asserts (28): LINQ it does not translate, such as tuple comparisons
(dotnet/efcore#14672), `Math.Truncate` and `ToString()` of a `DateTime` (17); `Last` with no order (3), constants
a client projection captures (3), and five other refusals of its own (5).

## Skipped, with the cause

The clustered keys put every first row taken with no order, and every tie the suites order by, in the order the
suites expect. A collection ordered by its parent's key and again by the child's copy of it keeps its clustered
order too: the planner drops the copy, a key the parent's decides, so nothing sorts the merge join's rows.

- NULLs sort last ascending, as in PostgreSQL (2), and `LIKE` compares case-sensitively (1).
- The test creates a store of its own, and ChalkQL has no schema to create (2).
- F312 (c): Calcite's field trimmer fails on a derived table trimmed to no columns (2).
- `CAST(REAL AS DECIMAL)` keeps the REAL's binary value, and averages of DOUBLE values cast to `DECIMAL(28, 10)`
  differ in the tenth decimal place (1 each).
