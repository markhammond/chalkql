# ChalkQL — SQL, safely.

[![NuGet](https://img.shields.io/nuget/v/ChalkQL.svg)](https://www.nuget.org/packages/ChalkQL) [![ci](https://github.com/markhammond/chalkql/actions/workflows/ci.yml/badge.svg)](https://github.com/markhammond/chalkql/actions/workflows/ci.yml)

ChalkQL applies **zero-trust principles to SQL**, rewriting queries to enforce need-to-know access and tenant isolation across federated data sources. *SQL query planning and optimisation for .NET, powered by [Apache Calcite](https://calcite.apache.org).*

Targets .NET 10; requires JDK 21+ for the Calcite planner.

**Jump to:** [Why ChalkQL?](#why-chalkql) · [How it works](#how-it-works) · [Getting started](#getting-started-and-net-integration) · [Security](#security-and-governance) · [Federation](#federation-and-query-semantics) · [Standing views](#standing-views-and-incremental-maintenance) · [Performance](#performance-and-memory-model) · [Comparison](#comparison-with-similar-projects) · [Prior art](#prior-art-and-inspiration) · [Licence](#licence)

---

## Why ChalkQL?

**Democratise access to your data with confidence.** Write the SQL you mean and let ChalkQL enforce fine-grained authorisation.

Applications and agents increasingly query data they do not fully own, across sources with different capabilities and trust boundaries. Too often, access control ends up entangled with individual queries, views, ORMs or application code — conflating what is asked with what a principal may know.

### Who is this for, anyway?

ChalkQL is most useful where ***who may know what*** matters, or where data does not live neatly in one place.

> [!NOTE]
> Database row-level security is often the right tool when access fits cleanly within one database and schema; in that case, ChalkQL’s entitlement layer adds little.

ChalkQL targets the messy middle ground: authorisation follows relationships the original schema was never designed around, principals reach the same data through different scopes, disclosure rules extend beyond rows, or the _correct_ answer spans several sources of truth.

It is built for applications that need to:

- expose SQL or analytics across trust boundaries without granting unrestricted access to underlying data;
- compartmentalise data by tenant, role, relationship or resource scope — including transitive and multi-dimensional relationships;
- query across fragmented sources — databases, application state, embedded data and services — without consolidating everything first;
- keep authorisation independent of individual queries and where the data physically lives;
- evolve access rules alongside the domain, rather than expecting the original storage model to have anticipated every future boundary.

When the architecture has already evolved and the data is already distributed, replacing every source with the theoretically perfect model is neither necessary nor practical.

## How it works

ChalkQL is primarily an embedded **.NET library**.

A host can instantiate any number of named `ChalkEngine` contexts. Engines and planner sidecars connect many-to-many, partitioning planning workloads by instance under configurable priorities, deadlines, time-slicing and compute budgets.

```text
┌─ your .NET application ─────────────┐           N : M          ┌─ planner JVM sidecars ─┐
│ ChalkEngine × N · app-defined names │ ◀──────────────────────▶ │   Apache Calcite × M   │
└─────────────────────────────────────┘   planning · scheduling  └────────────────────────┘
```

Lightweight JVM sidecars handle Apache Calcite planning and optimisation, while ChalkQL’s vectorised execution engine runs inside the .NET host.

```text
      your app · .NET                                  planner sidecar · JVM 21
           │ SQL + parameters                          on the prepare path only
  ┌────────▼───────────────┐       prepare query       ┌──────────────────────┐
  │ ChalkEngine            │────── SQL + catalog ─────▶│ Apache Calcite:      │
  │  instance name         │                           │ parse → validate →   │
  │   <application-defined>│◀──── plan IR + digest ────│ optimise → plan IR   │
  │  catalog   declarations│     gRPC — UDS or TCP     └──────────────────────┘
  │  policy    entitlements│
  │  binding   params, @ctx│
  │────────────────────────│
  │  vectorised execution  │
  │  over Apache Arrow,    │──▶ your app reads Arrow RecordBatch + Stats
  │  in a pooled arena     │
  └───────────┬────────────┘
              │ scan · index lookup · pushdown (SQL or IR)
              │ nothing is pushed that a source has not declared
    ┌─────────┴───────────┬───────────────────────┐
    │                     │                       │
┌───▼──────────────┐ ┌────▼───────────────┐ ┌─────▼──────────────────┐
│ local source     │ │ remote source      │ │ remote source          │
│ POCO collections │ │ ADO.NET — SQLite,  │ │ DuckDB — native data   │
│ Chalk scans them │ │ PostgreSQL, …      │ │ chunks into the arena  │
└──────────────────┘ └────────────────────┘ └────────────────────────┘
  … or your own: ISourceRuntime is the extension point, one partitioned
  table may fan out over several, and a join may span all of them at once
```

### Process isolation, as a feature

Apache Calcite has catalysed a Cambrian explosion in query-engine development, while the .NET ecosystem has been comparatively underserved.

ChalkQL bridges the two with a symbiotic architecture: Calcite runs in a sidecar — preserving planner extensibility while ring-fencing JVM memory from the host — handling parsing, validation, decorrelation and optimisation without imposing an opinionated deployment model. The host retains full control of lifecycle, execution policy and in-process vectorised execution.

## Getting started and .NET integration

### Starting the planner

See the [tutorial](docs/tutorial.md) for a step-by-step walkthrough, culminating in a live inventory view combining streaming state, temporal joins and tenancy-aware access control in idiomatic SQL.

For development and co-located deployments, ChalkQL can own the local planner process:

```csharp
await using var sidecar = await PlannerProcess.StartAsync();
var planner = sidecar.CreatePlanner();
```

The matching planner JAR ships inside `Chalk.Client.dll` and extracts lazily into a content-addressed per-user cache on first use. Production deployments can instead run the planner independently — locally or on another host — over gRPC.

### ADO.NET, Dapper, EF Core and GraphQL

A veritable club sandwich: ADO.NET or a dollop of EF Core on top, ChalkQL in the middle, ADO.NET sources at the bottom.

ChalkQL reads from ADO.NET sources and presents itself as one too. `engine.AsDataSource()` exposes a `DbDataSource`, so Dapper, `DataTable`, data adapters and reporting tools can query it like any database:

```csharp
await using var dataSource = engine.AsDataSource();
await using var connection = await dataSource.OpenConnectionAsync();

var rates = await connection.QueryAsync<UsdRate>(
    "SELECT currency, ts, rate FROM usd_rates WHERE currency IN @currencies",
    new { currencies = new[] { "EUR", "JPY" } });
```

EF Core uses the same data source via `ChalkQL.EntityFrameworkCore`, a read-only provider: LINQ queries in, no `SaveChanges`, and one model spanning every federated source:

```csharp
services.AddDbContext<RatesContext>(o => o.UseChalk(dataSource));

var latest = await db.UsdRates
    .Where(r => r.Currency == "EUR" || r.Currency == "JPY")
    .OrderByDescending(r => r.Ts)
    .Take(10)
    .ToListAsync();
```

With EF Core in place, ChalkQL doubles as a capable GraphQL backend — relax and enjoy [Hot Chocolate ☕️](https://chillicream.com/docs/hotchocolate) with filtering, sorting, projection and Relay cursor paging over the same federated engine.

**Quacks like a SQL Server.** Excel and Java programs can connect to ChalkQL as if it were a read-only SQL Server, through an endpoint you host with `ChalkQL.Tds`: see [the guide](docs/guide.md#excel-chalkql-as-a-sql-server).

Keyset pages start at their cursor. ChalkQL compares rows natively, `(placed_at, id) > (@last_placed_at, @last_id)`, and plans a written-out comparison as the same row. PostgreSQL seeks an index straight to it; POCO's ordered and Akade's compound range indexes start their read there. Either way, a page costs the same at any depth. See [Keyset paging](docs/guide.md#keyset-paging-comparing-rows).

Entitlements survive every layer. Open the data source from an entitled engine (`entitled.AsDataSource()`) and set the principal’s context on the connection (or with `Database.SetChalkContext` under EF Core), and every command receives the same policy-aware rewriting as a native ChalkQL query. Prepared statements are cached, so repeated SQL text — as ADO.NET clients are fond of sending — avoids repeated planning.

## Security and governance

### Access control you can reason about

ChalkQL’s entitlement layer is optional. When enabled, policy is explicit and inspectable rather than scattered across views, predicates, ORMs or application code.

Entitlements can draw on application state, relationships, roles, resource scopes or other domain context to govern what a principal may read or derive:

- **Rows and columns** — restrict which rows and columns are visible.
- **Value disclosure** — allow direct reads, masking, or presence checks without revealing the value.
- **Tenant isolation** — confine access to a tenant or resource scope, including across transitive relationships.
- **Aggregate disclosure** — permit approved statistical aggregates over restricted values without direct access.
- **Multi-dimensional resource scopes** — express access across multiple independent ownership or tenancy dimensions.

Relationship and resource-scope constraints only narrow visibility, enforcing need-to-know access. The sole exception is an explicit “read what you own” policy, letting the designated resource owner retain access as a fail-safe.

### Plan-level enforcement

Security, meet first principles. ChalkQL treats SQL as a _mathematically closed language_: every permitted derivation of protected data must be expressible within a relational plan ChalkQL can inspect and rewrite.

Policy is woven into that plan before optimisation and execution. Enforcing rules structurally means access controls hold across joins, subqueries, CTEs and aggregation, without relying on every query author to reproduce the right predicates.

### Data sovereignty

Sovereignty at the seams. Federation introduces a subtle trust boundary: a query spanning independently governed sources can inadvertently disclose information from one source to another simply through pushed-down work.

Sovereignty implications quickly become non-obvious once encoded inside a query plan. ChalkQL favours a deliberately simple approach: give each sovereign zone a catalogue of its own. What a catalogue is asked depends on the statement and on that catalogue, and on nothing in any other, so a query can read several without telling one what another holds.

### Privacy-aware diagnostics

Useful diagnostics shouldn’t require keeping the values you were trying not to leak.

With redaction enabled, SQL literals become typed, stable pseudonyms, preserving statement shape for traces and slow-query logs:

```sql
-- host SQL
WHERE holder_email = 'jane.doe@example.com'
  AND date_of_birth = DATE '1987-04-23'

-- PreparedQuery.RedactedSql
WHERE "holder_email" = /*REDACTED-a571576b:CHAR*/
  AND "date_of_birth" = /*REDACTED-c50c7437:DATE*/
```

**Redaction does not depend on successful parsing.** Malformed SQL falls back to token-level redaction so recognised literals are still scrubbed:

```sql
SELCT account_id
FROM accounts
WHERE holder_email = /*REDACTED-c94b5d85:CHAR*/
  AND national_id = /*REDACTED-30702dd9:CHAR*/
```

Parameters stay untouched, and the same pseudonyms carry through into redacted plan text. Errors are just as careful: each carries a short code (such as `DuplicateName`) so hosts can log failures without leaking schema or entity names. See the [error glossary](docs/errors.md).

## Federation and query semantics

### Data sources and pushdown

Federation for (almost) everyone. ChalkQL queries data on demand, with no persistence layer of its own. Supported operations push down to the source and the rest execute locally, letting a single plan span heterogeneous remote sources and application-provided virtual tables:

- Cross-source joins, subject to data-source capabilities
- Virtual tables backed by application data
- Indexed in-memory virtual tables
- POCO and `Akade.IndexedSet` collections
- ADO.NET, DuckDB and Oracle sources
- Custom sources through `ISourceRuntime`

### Dialect consistency and ordering lint

The element of _least_ surprise. Operations run in the source where possible and in ChalkQL otherwise — with one meaning either way:

- **NULL ordering.** NULLs sort last ascending and first descending. Sorts push down only when the source supports or already matches that order.
- **Integer arithmetic.** Division, `MOD` and integer sums behave consistently across dialects; ChalkQL emits each source’s native operator and casts widened sums back to their declared type. A division whose divisor may be zero runs in a database only where it answers a zero divisor as ChalkQL does, and in ChalkQL elsewhere.
- **String comparisons.** Equality, `IN`, string joins and `LIKE` push down where the source compares code points as ChalkQL does — as PostgreSQL does, even under a locale. Ordering, ranges and a string’s `MIN`/`MAX` push down only where the source’s collation is ChalkQL’s own.
- **Numbers and rounding.** Within ChalkQL’s own SQL there’s no ambiguity: `REAL` is always 4 bytes, and `DOUBLE`, `DOUBLE PRECISION` and `FLOAT` are 8, whatever a database calls them. A DECIMAL rounds a midpoint away from zero and a double rounds to even, on its exact value, wherever the rounding is computed. A cast to an integer rounds the same way, and `TRUNCATE` drops the fraction. An average of an integer or a DECIMAL is a DECIMAL with at least six decimal places. A number written with an exponent, such as `1e5`, is a double, as in standard SQL — see [Numbers](docs/numbers.md).

Don’t rely on an order SQL leaves unspecified — `LIMIT` without `ORDER BY`, tied sort keys, unordered first-row-per-group, or `STRING_AGG` without `WITHIN GROUP`. Neither SQL nor ChalkQL guarantees determinism there.

Lint your SQL instead. The planner knows what each source guarantees and can report statements that aren’t totally ordered:

```csharp
var prepared = await engine.PrepareAsync(sql,
    new PrepareOptions { TotalOrdering = TotalOrderingPolicy.Report });

foreach (var reason in prepared.TotalOrdering!.Reasons)
    Console.WriteLine($"{reason.Kind} at {reason.Operator}"); // UnorderedRowLimit at LIMIT
```

`Report` identifies every clause leaving row selection or ordering open, after using any table-declared unique-key ordering to stabilise first-row selection. Set `TotalOrdering` to `Require` to reject remaining ambiguity with `NotTotallyOrdered`. Floating-point non-associativity in sums is tolerated rather than flagged.

Under ADO.NET and EF Core, the data source sets the policy: inspect `ChalkCommand.TotalOrdering`, or handle `ChalkEventId.NotTotallyOrderedWarning` via `LogTo` and `ConfigureWarnings` (each open statement is logged once).

### User-defined functions and composite types

Bring your own functions. SQL-defined, host-language and native functions participate in the same plan, with pushdown where eligible. Host-language functions are ordinary .NET delegates using standard CLR types (`decimal`, `DateOnly`, `DateTime`, `DateTimeOffset`, `TimeSpan`, `Guid`).

Functions and aggregates can also return **composite types**:

```csharp
public readonly record struct Classification(
    Utf8String Category,
    double Confidence);
```

SQL addresses their fields directly:

```sql
SELECT id,
       classify_transaction(description, amount).category   AS category,
       classify_transaction(description, amount).confidence AS confidence
FROM transactions
WHERE classify_transaction(description, amount).confidence > 0.8
```

Repeated immutable or stable expressions are computed once rather than once per reference, so `classify_transaction` runs once per row, not once per field.

The same record type works as an in-process table column and returns to the host as an Arrow struct column. Composite types are deliberately flat (scalar fields only; no nesting or recursion) and lay the groundwork for future async functions returning structured results in a single remote call.

### Planning hints

Hints for better planning. Pass representative values via `PrepareAsync(sql, parameterValueHints)` to enable partial parameter binding and incremental optimisation without constraining future executions. `LIMIT ?` and `OFFSET ?` stay ordinary execution parameters and can still push down in each source’s dialect.

Parameter hints influence the plan. Execution parameters determine the result.

## Standing views and incremental maintenance

_Live streaming queries the ~~hard~~ easy way — make every last delta count._

A **standing view** stays active as inputs change, maintaining one row per key and delivering only the deltas since each reader’s last read. Express live views over changing state in idiomatic SQL: streaming state and temporal joins and tenancy-aware access control. Oh my!

Updates recompute in full by default. Opt into **incremental view maintenance** (`CHALK003`, experimental) to propagate only input deltas through a supported plan — on the shoulders of DBSP and Differential Dataflow. See [Standing views](docs/guide.md#standing-views) in the guide, [`Chalk.Incremental`](dotnet/src/Chalk.Incremental/README.md) and the [tutorial](docs/tutorial.md).

Live views never stall upstream feeds: an update a refresh overtakes is published at the version it read, and every commit carries a stamp hosts can wait on to read their own writes. Parameters rebind without re-planning, window functions are maintained from the rows a change reaches, and an optional low-jitter profile trades twice the memory budget for tighter tail latency.

> [!TIP]
> **Drinking from the firehose?** For real-time data needs, check out the companion [Tapline](https://github.com/markhammond/tapline) library.

## Performance and memory model

### Zero-copy Arrow access

Zero-cost abstractions, rules. ChalkQL favours abstractions whose cost vanishes when unused and stays close to the metal when used.

Read `STRING` and `BINARY` values straight from Apache Arrow buffers as `ReadOnlySpan<byte>` without per-row decoding or copies:

```csharp
ReadOnlySpan<byte> symbol = batch.Column(0).GetUtf8(row);
```

Pass those bytes straight into host-language functions, aggregates, or allocation-free lookups on string-keyed collections — decode or copy only when a value must outlive the batch.

### Predictable memory and arena pools

ChalkQL prioritises predictable memory use and low managed allocation alongside throughput. Scratch and intermediate memory come from reusable arenas: each engine owns a bounded `ArenaPool` by default, excess concurrency receives transient arenas released on completion, and hosts can supply separate pools to partition retained memory between workloads. An arena keeps its working set between executions, under a ceiling the host sets, and a pool releases arenas idle longer than the host chooses — see [sizing arenas](docs/guide.md#memory-sizing-arenas).

### Indicative benchmarks: engine vs. DuckDB

ChalkQL’s vectorised executor is designed to keep managed allocation out of the hot path. These are indicative single-threaded measurements over 10M rows. DuckDB runs in-process via `DuckDB.NET` with `SET threads = 1` as a familiar native baseline (normalised to `1.00`; lower is faster). Hogging more cores may significantly reduce wall-clock time depending on workload.

| Method | Categories | Ratio | Gen0 | Allocated | Alloc Ratio |
| --- | --- | ---: | ---: | ---: | ---: |
| 'chalkql group by' | group by | 1.39 | - | 2.55 KB | 0.50 |
| 'duckdb group by' | group by | 1.00 | - | 5.07 KB | 1.00 |
| | | | | | |
| 'chalkql hop' | hop | 0.77 | - | 6414.52 KB¹ | 0.21 |
| 'duckdb hop' | hop | 1.00 | 3000.0000 | 30576.6 KB | 1.00 |
| | | | | | |
| 'chalkql scan + filter + project' | scan | 0.87 | 166.6667 | 1636.31 KB | 0.36 |
| 'duckdb scan + filter + project' | scan | 1.00 | 400.0000 | 4555.1 KB | 1.00 |
| | | | | | |
| 'chalkql sort' | sort | 0.28 | - | 1636.45 KB | 0.20 |
| 'duckdb sort' | sort | 1.00 | 1000.0000 | 8195.37 KB | 1.00 |
| | | | | | |
| 'chalkql window' | window | 0.62 | - | 1636.85 KB | 0.20 |
| 'chalkql window (clustered)' | window | 0.47 | - | 1636.88 KB | 0.20 |
| 'duckdb window' | window | 1.00 | 1000.0000 | 8195.37 KB | 1.00 |

¹ ChalkQL’s `hop` sorts its 30 million output rows on an arena of its own, whose retention (`ArenaOptions.RetainBytes`) holds the sort’s 1.9 GB working set between runs. At the engine’s default 64 MB retention, each run allocates that working set afresh: 1,850,175 KB.

GC counts are BenchmarkDotNet collections per 1,000 operations — included because allocated bytes alone don’t show whether allocation pressure stays short-lived or reaches older generations. This isn’t a database shoot-out; it compares single-threaded execution characteristics rather than peak throughput.

<a id="weighing-the-cost-of-api-abstractions"></a>

### Indicative benchmarks: API abstraction cost

Weighing the cost of API abstractions. Arrow batches avoid per-row object materialisation, whereas ADO.NET, Dapper and EF Core map each row to the same record type. Each API reads the same in-process rows from pooled output buffers; ChalkQL’s direct path recycles its batch buffers, allocating the same 4.5 KB for 10 rows as for 1,000.

| Method | Rows | Ratio | Gen0 | Allocated | Alloc Ratio |
| --- | ---: | ---: | ---: | ---: | ---: |
| ChalkQL, Arrow batches | 10 | 1.00 | 0.4883 | 4.5 KB | 1.00 |
| ADO.NET reader, typed getters | 10 | 1.01 | 0.9766 | 9.3 KB | 2.07 |
| Dapper | 10 | 1.02 | 1.4648 | 14.18 KB | 3.15 |
| EF Core, LINQ | 10 | 1.10 | 1.9531 | 21.87 KB | 4.86 |
| EF Core, compiled query | 10 | 1.07 | 1.4648 | 15.41 KB | 3.42 |
| EF Core, LINQ on a pooled context | 10 | 1.11 | 1.9531 | 21.98 KB | 4.88 |
| | | | | | |
| ChalkQL, Arrow batches | 1000 | 1.00 | 0.4883 | 4.5 KB | 1.00 |
| ADO.NET reader, typed getters | 1000 | 2.70 | 35.1563 | 288.18 KB | 64.04 |
| Dapper | 1000 | 3.11 | 52.7344 | 440.01 KB | 97.78 |
| EF Core, LINQ | 1000 | 3.41 | 54.6875 | 486.37 KB | 108.08 |
| EF Core, compiled query | 1000 | 3.14 | 56.6406 | 464.02 KB | 103.12 |
| EF Core, LINQ on a pooled context | 1000 | 3.42 | 54.6875 | 486.44 KB | 108.10 |

Measured with `dotnet run -c Release --project dotnet/bench/Chalk.Benchmarks -- --access`.

## Comparison with similar projects

Beyond access control, several open-source projects overlap with parts of ChalkQL (not exhaustive): BetweenRows focuses on policy-enforced SQL proxying, SQE pairs DataFusion execution with fine-grained access control, and AccessFlow provides broader data access governance and proxying.

| Capability | **ChalkQL** | BetweenRows | SQE | AccessFlow |
| --- | :---: | :---: | :---: | :---: |
| `SELECT` queries | ✅¹ | ✅ | ✅ | ✅ |
| **Row- and column-level access control** | ✅ | ✅ | ✅ | ✅ |
| **Tenant isolation** | ✅ | ✅ | ◐<br>policy | ✅ |
| **Multi-dimensional resource scopes** | **✅<br>first-class** | ◐<br>policy / ABAC | ◐<br>policy | ◐<br>policy / ABAC |
| **Relationship-scope confinement** | **✅** | ✅<br>explicit FK anchors | — | — |
| **Aggregate disclosure** | **✅** | — | — | — |
| Logical-plan policy rewriting | ✅ | ✅ | ✅ | ◐ |
| Policy enforcement before optimisation | ✅ | ✅ | ✅ | — |
| JOIN / CTE / subquery bypass resistance | ✅ | ✅ | ✅ | ◐ |
| **Federated query execution** | **✅** | — | ◐ | — |
| **Federated query planning** | **✅** | — | — | — |
| **Federated query optimisation** | **✅** | — | — | — |
| **Cross-source joins** | **✅²** | — | ◐⁴ | — |
| **Virtual tables** | **✅** | — | — | — |
| **Indexed in-memory virtual tables** | **✅** | — | — | — |
| **Partial parameter binding & incremental query optimisation** | **✅** | — | — | — |
| **Resource usage limits** | **✅³** | ◐ | ✅ | ◐ |
| SQL-defined UDFs | **✅** | — | — | — |
| Native / application UDFs | **✅** | — | — | — |
| **Local-only / non-pushdown UDFs** | **✅** | — | — | — |
| Embeddable as a library | **✅** | — | — | — |
| Primary deployment | **Embedded** | Service / proxy | Embedded / service | Service / proxy |
| Primary runtime | **.NET + JVM / Calcite** | Rust / DataFusion | Rust / DataFusion | Java / Spring |
| Managed / hosted service | 🚫 | — | — | — |
| Admin portal | — | ✅ | ◐<br>Dashboard | ✅ |
| Source-data persistence | 🚫 | — | ✅<br>Iceberg | — |

**Legend:** ✅ supported · ◐ achievable through a more general mechanism or only partially comparable · — not demonstrated/documented · 🚫 deliberately not provided by ChalkQL.

1. Read-only `SELECT`. No DML (planned), DDL or transactions.
2. Cross-source joins depend on data-source capabilities. Complex correlated `LATERAL` joins may currently be refused by the query planner as a precautionary measure due to an Apache Calcite planning limitation.
3. An optional working-set limit bounds memory available to query execution.
4. SQE supports cross-catalog querying; this is not necessarily equivalent to heterogeneous federated planning across arbitrary source types.

The comparison reflects publicly documented capabilities and is intended to distinguish architectural models rather than imply that an undocumented capability cannot be implemented by another project.

## Prior art and inspiration

Approaches worth overthinking. Several open-source projects approach data access, authorisation and querying in ways worth contemplating:

- [**Triceps**](https://triceps.sourceforge.net) — a toolkit for building your own CEP when you might want replayable event streams with time-travel debugging.
- [**Elixir Ecto**](https://github.com/elixir-ecto/ecto) — a sublime non-ORM for composable querying.
- [**Hasura**](https://github.com/hasura/graphql-engine) — summoning the power of declarative data access.
- [**Authz**](https://github.com/eko/authz) — treating authorisation as expressive application policy.
- [**SpiceDB**](https://github.com/authzed/spicedb) — modelling authorisation as reachability through a relationship graph.
- [**CQEngine**](https://github.com/npgall/cqengine) — making querying application-owned collections delightful.
- [**Cayuga**](https://sourceforge.net/projects/cayuga/) — formal query semantics and scalable stream processing needn't be opposing goals.
- [**BabyKusto**](https://github.com/davidnx/baby-kusto-csharp) — the little .NET engine that could, with a pleasant query language for mere humans.
- [**Apache Calcite**](https://github.com/apache/calcite) — the venerable relational parsing, planning and optimisation foundation on which ChalkQL rests.
- [**Readyset**](https://github.com/readysettech/readyset) — an incremental-dataflow engine for materialising just about anything SQL-shaped. Also witchcraft.

There’s a lot to consider.

### A kindred spirit

[**calcite-dotnet**](https://github.com/ikvmnet/calcite-dotnet) builds upon the remarkable [**IKVM**](https://github.com/ikvmnet/ikvm) to provide in-process interoperability between Apache Calcite and the .NET runtime.

The tenacity required to see such an ambitious integration through is itself a source of motivation, and its evolution may offer ChalkQL a future path towards deeper in-process integration.

## Licence

ChalkQL is source available under the Elastic License 2.0 (ELv2). Commercial use is permitted, including embedding ChalkQL in proprietary applications and SaaS products. The licence does not permit providing ChalkQL to third parties as a hosted or managed service that gives them access to a substantial set of ChalkQL's features or functionality.

## Feedback and contributing

_Technically_ sound, yes. Still, it was tempting to name the library _Derpinator_, in reference to preventing derpy agentic behaviour. **Read this far? Then ChalkQL may be for you!**
Feedback, experiments, adversarial SQL and contributions are welcome.

<img width="56" height="56" alt="derp_smiley" src="docs/assets/derp_smiley.svg">
