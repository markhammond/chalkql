# ChalkQL — SQL, safely.

ChalkQL applies **zero-trust principles to SQL**, rewriting queries to enforce need-to-know access and tenant isolation across federated data sources. *Federated SQL query planning and optimisation for .NET, powered by [Apache Calcite](https://calcite.apache.org/).*

Targets .NET 10. A JDK 21+ is required only when running the Apache Calcite planner locally.

NuGet packages:

| Package | Licence | |
| --- | --- | --- |
| ChalkQL [![NuGet](https://img.shields.io/nuget/v/ChalkQL.svg)](https://www.nuget.org/packages/ChalkQL) | Elastic License 2.0 | engine, planner client, catalogue, execution, entitlements, standing views and an ADO.NET provider |
| ChalkQL.Sources [![NuGet](https://img.shields.io/nuget/v/ChalkQL.Sources.svg)](https://www.nuget.org/packages/ChalkQL.Sources) | Elastic License 2.0 | POCO, Akade.IndexedSet, ADO.NET (SQLite, PostgreSQL and ANSI SQL presets), DuckDB and source conformance implementations |
| ChalkQL.EntityFrameworkCore [![NuGet](https://img.shields.io/nuget/v/ChalkQL.EntityFrameworkCore.svg)](https://www.nuget.org/packages/ChalkQL.EntityFrameworkCore) | Elastic License 2.0 | a read-only EF Core provider over an engine |
| ChalkQL.Sources.Oracle [![NuGet](https://img.shields.io/nuget/v/ChalkQL.Sources.Oracle.svg)](https://www.nuget.org/packages/ChalkQL.Sources.Oracle) | Elastic License 2.0 | the Oracle source, 18c and later, through ODP.NET Core |
| ChalkQL.Tds [![NuGet](https://img.shields.io/nuget/v/ChalkQL.Tds.svg)](https://www.nuget.org/packages/ChalkQL.Tds) | Elastic License 2.0 | an engine served over SQL Server's protocol, for Excel's Power Query with nothing installed |

The public packages use the `ChalkQL` name; assemblies and .NET namespaces retain `Chalk.*`.

## Why this exists

The .NET ecosystem has comparatively little query-engine infrastructure.

ChalkQL provides a planner the application owns: one relational plan over data held by the application and databases it reaches, optimised by Apache Calcite and executed by vectorised operators inside the .NET host.

When requested by the application, that plan can also be rewritten before execution to enforce need-to-know access and tenant isolation consistently across its sources.

## Batteries included

```text
dotnet add package ChalkQL
dotnet add package ChalkQL.Sources
```

A local planner requires JDK 21 or newer. The matching planner JAR is embedded in `Chalk.Client.dll`.

```csharp
using Apache.Arrow;
using Chalk.Arrow;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Sources.Poco;

public sealed record UsdRate(string Currency, DateOnly Ts, double Rate);

var rows = new List<UsdRate>
{
    new("EUR", new DateOnly(2026, 1, 3), 1.17),
    new("GBP", new DateOnly(2026, 1, 3), 1.34),
};

var rates = new PocoSourceBuilder("mem")
    .AddTable("usd_rates", rows, t => t
        .OrderedBy(r => r.Ts)
        .ThenBy(r => r.Currency)
        .UniqueKey(r => r.Ts, r => r.Currency))
    .Build();

await using var sidecar = await PlannerProcess.StartAsync();

await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
{
    ContextId = "demo",
    Sources = [rates],
    Planner = sidecar.CreatePlanner(),
});

var query = await engine.PrepareAsync(
    "SELECT currency, ts, rate FROM usd_rates WHERE currency = ?");

await using var execution = await engine.ExecuteAsync(query, ["EUR"]);

await foreach (var batch in execution.Batches)
{
    using (batch)
    {
        var currency = batch.Column("currency");
        var rate = (DoubleArray)batch.Column("rate");
        for (var row = 0; row < batch.Length; row++)
            Console.WriteLine($"{currency.GetUtf8String(row)} {rate.GetValue(row)}"); // EUR 1.17
    }
}
```

On macOS and Linux the local sidecar uses a Unix domain socket by default, so there is no port to assign or configure.

Results arrive as Apache Arrow record batches, each yours to dispose when done. A prepared statement's `OutputSchema` describes their columns before anything runs, and `ToDataTable()` turns it into an empty `DataTable` for code that works with `System.Data`.

## ADO.NET, Dapper and EF Core

ChalkQL reads from ADO.NET sources and presents itself as one too. `engine.AsDataSource()`, in `Chalk.Data`, exposes a `DbDataSource`, so Dapper, `DataTable`, data adapters and reporting tools can query it like any database:

```csharp
using Chalk.Data;
using Dapper;

await using var dataSource = engine.AsDataSource();
await using var connection = await dataSource.OpenConnectionAsync();

var latest = await connection.QueryAsync<UsdRate>(
    "SELECT currency, ts, rate FROM usd_rates WHERE currency IN @currencies",
    new { currencies = new[] { "EUR", "GBP" } });
```

EF Core reads through the same data source with [ChalkQL.EntityFrameworkCore](https://www.nuget.org/packages/ChalkQL.EntityFrameworkCore), a read-only provider: LINQ queries in, no `SaveChanges`, and one model over every source the engine federates. HotChocolate's filtering, sorting and Relay paging work over it.

Entitlements survive every layer. Open the data source from an entitled engine (`entitled.AsDataSource()`) and set the principal's context on the connection (or with `Database.SetChalkContext` under EF Core), and every command receives the same policy-aware rewriting as a native ChalkQL query. Prepared statements are cached, so repeated SQL text — as ADO.NET clients are fond of sending — avoids repeated planning.

## Keyset paging

Infinite scrolls, data grids and GraphQL Relay cursors page by key: the next page is the rows after the last one shown. ChalkQL compares rows natively, as standard SQL does:

```sql
SELECT id, placed_at, total FROM orders
WHERE (placed_at, id) > (@last_placed_at, @last_id)
ORDER BY placed_at, id
LIMIT 51
```

That's one row more than a page of 50. Though hidden from view, if the 51st is returned then another page follows. Wherever the rows live, the page starts at the cursor, not at the start of the table:

* **PostgreSQL** is sent the row comparison as written, and seeks an index on `(placed_at, id)` straight to the row.
* **In process,** POCO's ordered and clustered indexes and Akade's compound range indexes start their read at the cursor, so a page costs the same however deep its cursor sits. A host's own ordered index joins in by implementing `ILexicographicPocoIndex<T>`.
* **Written out,** as HotChocolate's `ToPageAsync` writes it through EF Core (`placed_at > @p OR (placed_at = @p AND id > @i)`), the comparison is planned as the row comparison it is, and seeks the same way.

Relay's `last`/`before` is the same comparison reversed, `(placed_at, id) < (…) ORDER BY placed_at DESC, id DESC`, which PostgreSQL and POCO's indexes read backwards from the cursor. A tenant pinned in front, `tenant_id = @t AND (placed_at, id) > (…)`, keeps every page within that tenant. A mixed order, `ORDER BY placed_at, id DESC`, is written with the later value swapped, `(placed_at, @last_id) > (@last_placed_at, id)`. In process it seeks the cursor over an index declared in the same mixed order; PostgreSQL seeks only to the first column and filters the rows tied on it. End the order with a unique key, and page by keys that are never NULL. The [guide](https://github.com/markhammond/chalkql/blob/main/docs/guide.md#keyset-paging-comparing-rows) explains both rules, and the mixed order.

## Standing views

_Make every last delta count._ Standing queries, on the shoulders of giants, remain active as inputs change. Express live views over changing application and source state in SQL: streaming state and temporal joins and tenancy-aware access control. Oh my!

Incremental maintenance is **experimental**: `ViewMaintenance.Incremental` carries the diagnostic `CHALK003`, which a project acknowledges with `<NoWarn>$(NoWarn);CHALK003</NoWarn>` before it can ask for it, and its behaviour and API may change in any release. Check what a maintained view gives against its statement before relying on it. A view that recomputes carries no such mark.

`engine.MaterializeAsync(sql, options)` keeps a statement's answer current as one row per key, mapped to the host's own structs. A reader drains it from a cursor and gets the latest row of each key that changed since it last read, never a queue of every change, with a checksum at each commit. Inputs say how they change — append-only logs with a lateness, logs read by key and time, tables changed by key — and the host numbers each refresh as an epoch.

By default each update recomputes the statement in full. With `Maintenance = ViewMaintenance.Incremental`, a view computes only what changed: its statement's plan runs on the changes to its tables, and its joins, as-of joins, aggregates and window functions keep state between updates.

Views and refreshes run side by side: an update a refresh overtakes is published at the version it read, and no refresh waits for a view. Every commit carries a stamp, its version and generation, so a host waits for its own change with `UpdateToAsync`. A view names the parameters it may bind again, and `RebindAsync` moves them without planning the statement anew. A refresh marked `Barrier()` is published by every view, and `ViewVersions.Every` makes a view publish every version in order. Spend twice the memory budget and enjoy tighter tail latency with the optional low-jitter profile.

**Drinking from the firehose?** For real-time data needs, see the companion [Tapline](https://github.com/markhammond/tapline) library.

## Federation for (almost) everyone

ChalkQL queries data on demand, wherever it resides, without introducing a persistence layer.

Operations are pushed down where supported; the remainder executes locally. A single plan can therefore span heterogeneous remote sources and application-provided virtual tables:

* Cross-source joins, subject to data-source capabilities
* Virtual tables backed by application data
* Indexed in-memory virtual tables
* POCO and `Akade.IndexedSet` collections
* ADO.NET and DuckDB sources
* Custom sources through `ISourceRuntime`

In-process collections can declare keys, collations, statistics and indexes, while remote sources declare the operations they can perform.

## The element of least surprise

Operations run in the source where possible and in ChalkQL otherwise, with one meaning either way:

* **NULL ordering.** NULLs sort last ascending and first descending. Sorts push down only when the source supports or already matches that order.
* **Integer arithmetic.** Division, `MOD` and integer sums behave consistently across dialects; ChalkQL emits each source's native operator and casts widened sums back to their declared type. A division whose divisor may be zero runs in a database only where it answers a zero divisor as ChalkQL does, and in ChalkQL elsewhere.
* **String comparisons.** Equality, `IN`, string joins and `LIKE` push down where the source compares code points as ChalkQL does — as PostgreSQL does, even under a locale. Ordering, ranges and a string's `MIN`/`MAX` push down only where the source's collation is ChalkQL's own.
* **Numbers and rounding.** Within ChalkQL's own SQL there's no ambiguity: `REAL` is always 4 bytes, and `DOUBLE`, `DOUBLE PRECISION` and `FLOAT` are 8, whatever a database calls them. A DECIMAL rounds a midpoint away from zero and a double rounds to even, on its exact value, wherever the rounding is computed. A cast to an integer rounds the same way, and `TRUNCATE` drops the fraction. An average of an integer or a DECIMAL is a DECIMAL with at least six decimal places. A number written with an exponent, such as `1e5`, is a double, as in standard SQL — see [Numbers](https://github.com/markhammond/chalkql/blob/main/docs/numbers.md).

SQL leaves some orders unspecified — `LIMIT` without `ORDER BY`, tied sort keys, an unordered first row per group, `STRING_AGG` without `WITHIN GROUP` — and an answer that depends on one can change from one run to the next. The planner knows what each source guarantees, and can report a statement that isn't totally ordered:

```csharp
var prepared = await engine.PrepareAsync(sql,
    new PrepareOptions { TotalOrdering = TotalOrderingPolicy.Report });

foreach (var reason in prepared.TotalOrdering!.Reasons)
    Console.WriteLine($"{reason.Kind} at {reason.Operator}"); // UnorderedRowLimit at LIMIT
```

`Require` refuses what remains open with `NotTotallyOrdered`. Under ADO.NET and EF Core, the data source sets the policy.

## Sovereignty at the seams

Federation creates a subtle trust boundary: a query spanning independently governed data sources may inadvertently disclose information from one source to another simply through the work pushed down during execution.

Where data sources are physically segregated by sovereign zone, ChalkQL favours separate catalogues, with the host selecting the appropriate catalogue for each request. A single query therefore cannot cross a sovereign boundary by construction.

Work that genuinely spans sovereign zones remains deliberate and visible: execute separate statements against the relevant engines and combine their results explicitly in application code.

## Bring your own functions

SQL-defined, host-language and native functions can participate in the same plan, with pushdown where eligible.

Host-language functions are ordinary .NET delegates and can use familiar CLR types such as `decimal`, `DateOnly`, `TimeOnly`, `DateTime`, `DateTimeOffset`, `TimeSpan` and `Guid`.

Functions and aggregates may also return **composite types**:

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

Repeated immutable or stable expressions are computed once rather than once per reference, so the classifier above runs once per row, not once per field. `Volatile()` functions remain evaluated once per occurrence.

The same record may be exposed as a column of an in-process POCO or `AkadeSource` table. Composite results return to the host as Arrow struct columns and can be read into the corresponding record type with `GetComposite<T>`, `TryGetComposite<T>` or `ReadComposites<T>`.

Composite types are deliberately flat: fields are scalar, and recursive or nested composite types are not supported.

They also provide a foundation for future async functions, allowing a remote invocation to return a structured result in a single call.

## Zero-copy Arrow access

Zero-cost abstractions, rules. ChalkQL favours abstractions whose cost disappears when they are not used, and which stay close to the metal when they are.

STRING and BINARY values staged in Apache Arrow buffers can be accessed as `ReadOnlySpan<byte>` rather than decoded or copied per row.

```csharp
ReadOnlySpan<byte> symbol = batch.Column(0).GetUtf8(row);
```

The same bytes can pass straight into host-language functions and aggregates, or be used for allocation-free lookup against string-keyed collections.

```csharp
registry.AddScalar<ReadOnlySpan<byte>, long>(
    "byte_length",
    value => value.Length);
```

Decode or copy only when the value needs to outlive the batch.

## Predictable memory

Scratch and intermediate memory come from reusable arenas. Each engine owns a bounded `ArenaPool`, an execution beyond its capacity gets a transient arena released when it finishes, and a host can give a workload a pool of its own to keep its warm memory apart.

An arena keeps its working set between executions, under a ceiling (`ArenaOptions.RetainBytes`, 64 MB by default), and reports it with `WorkingSetBytes` and `LastWorkingSetBytes`, so a host can size an arena for a large statement from what it actually used. `ArenaPool.TrimIdle(olderThan)` releases arenas idle longer than the host chooses; when to call it is the host's decision. The guide's [sizing arenas](https://github.com/markhammond/chalkql/blob/main/docs/guide.md#memory-sizing-arenas) covers the rest.

## Hints for better planning

A prepared statement is planned once and may be executed many times, so a good plan sometimes depends on knowing the shape of the expected request.

A `LIMIT` is propagated towards a leaf that can stop early, allowing the planner to cost the rows expected to be consumed rather than necessarily the source's complete output.

`LIMIT ?` and `OFFSET ?` remain ordinary execution parameters and can be pushed to a source using that source's SQL spelling.

Representative parameter values may also be supplied when preparing a statement:

```csharp
PrepareAsync(sql, parameterValueHints)
```

Hints influence selectivity and costing only. They never constrain execution: the same prepared plan accepts whatever values are subsequently bound, and hinted values are not written to logs.

## Privacy-aware diagnostics

SQL can be logged without retaining its literal values. With redaction enabled, literals become typed, stable pseudonyms while the shape of the statement remains useful for traces, slow-query logs and diagnostics:

```sql
-- host SQL
WHERE holder_email = 'jane.doe@example.com'
  AND date_of_birth = DATE '1987-04-23'

-- PreparedQuery.RedactedSql
WHERE "holder_email" = /*REDACTED-a571576b:CHAR*/
  AND "date_of_birth" = /*REDACTED-c50c7437:DATE*/
```

**Redaction does not depend on successful parsing.** If a statement contains a syntax error, ChalkQL falls back to token-level redaction so recognised literals are still removed:

```sql
SELCT account_id
FROM accounts
WHERE holder_email = /*REDACTED-c94b5d85:CHAR*/
  AND national_id = /*REDACTED-30702dd9:CHAR*/
```

Parameterised values remain parameters and require no redaction. The same pseudonyms are used in redacted plan text, while the guide covers the full redaction contract.

Errors carry a code. Every exception ChalkQL raises names the rule it breaks, such as `DuplicateName` or `ParameterBinding`, and its message ends with that code in brackets. A host can branch on `ChalkException.Code` with the `ChalkErrorCodes` constants, or log the code without the names the message carries. The [error glossary](https://github.com/markhammond/chalkql/blob/main/docs/errors.md) explains each code and what to do about it.

## Access control you can reason about

ChalkQL's entitlement layer is entirely optional. When used, policy is explicit and inspectable rather than reconstructed from views, predicates, ORMs or application code.

Entitlements may draw on application state, relationships, roles, resource scopes or other domain-specific context to govern what a principal may access or derive:

* **Rows and columns** — restrict which rows and columns a principal may access.
* **Value disclosure** — allow direct access, masking, or testing the presence of a value without revealing it.
* **Tenant isolation** — constrain access to the appropriate tenant or resource scope, including through transitive relationships.
* **Aggregate disclosure** — permit approved statistical aggregates over protected values without granting direct access, including application aggregates declared population-safe with `.Population()`.
* **Multi-dimensional resource scopes** — express access along more than one independent ownership or tenancy dimension.

Relationship and resource-scope constraints can only restrict what is visible, confining access on a strictly need-to-know basis. The sole exception is an explicit “read what you own” policy, permitting the designated resource owner to retain access as a fail-safe.

`entitled.ExplainAsync(sql, context)` says what a principal's policy comes to for a statement, without running anything: each table's row predicate, and each column's disclosure and mask, written as ChalkQL SQL over the names you know.

## Security, meet first principles

Treating SQL as a _mathematically closed language_ is foundational to ChalkQL’s security architecture: every permitted derivation of protected data must remain expressible within the relational plan that ChalkQL can inspect and rewrite.

Entitlement policy is embedded into that plan before optimisation and execution. Structural enforcement at the relational level means access controls remain part of the query through joins, subqueries, CTEs and aggregation, rather than depending on each query author to reproduce the right predicates.

What a policy evaluates runs in quarantine. A condition that cannot be decided for a row, such as a cast of a value that does not convert, is settled closed, and an error never quotes a value the policy hides.

## Choose your own topology

For development and co-located deployment, the simplest arrangement lets ChalkQL own a local JVM planner sidecar:

```csharp
await using var sidecar = await PlannerProcess.StartAsync();
var planner = sidecar.CreatePlanner();
```

The matching planner JAR is embedded in `Chalk.Client.dll`, materialised lazily into a content-addressed per-user cache when first needed, and reused thereafter.

Planner resolution is explicit before falling back to the embedded artefact:

```text
PlannerProcessOptions.JarPath
    ↓
CHALK_PLANNER_JAR
    ↓
embedded planner → per-user content-addressed cache
```

An explicitly configured path that does not exist is an error; it is never silently replaced by the embedded planner.

Production deployments may instead run the same planner independently — including on another host — and connect over gRPC. In that topology no local planner process is started and the embedded JAR is never materialised. `PlannerArtifact` exposes the matching embedded artefact for deployment tooling without requiring callers to know its manifest-resource name.

A host may create multiple `ChalkEngine` contexts while planner sidecars are shared independently of them. Engines and planners have a many-to-many relationship: planning workloads can be partitioned by application-defined instance name and governed through priorities, deadlines, time-slicing and compute budgets, while vectorised query execution remains inside the .NET host.

The JVM process boundary is intentional. It preserves Apache Calcite's planner extensibility while isolating planner memory and resource usage from the application.

## Things that will bite you

**A local planner still needs Java.** The JAR is bundled; the JVM is not. Install JDK 21 or newer, configure `JAVA_HOME`, or point `PlannerProcessOptions.JavaHome` at one. A remotely deployed planner removes that requirement from the .NET host.

**The embedded planner writes to a cache when first used.** ChalkQL does not extract anything merely because the assembly was loaded. `PlannerProcess.StartAsync()` performs lazy materialisation. `PlannerProcessOptions.ArtifactCacheDirectory` or `CHALK_PLANNER_CACHE` can redirect the cache for containers and locked-down hosts.

**Source capabilities are promises.** Pushdown depends on what a source declares it can evaluate. The source conformance package exists to test those declarations against the database rather than discovering disagreement in production.

**Values bind exactly.** A parameter, or a context value of a known type, binds only when its type holds the value exactly. `3.5` for an `INTEGER`, or the text `"2026-01-03"` for a `DATE`, is refused with a `ParameterBindingException` before anything reaches a source. The one tolerance is time finer than a timestamp parameter's precision, which is truncated, as Npgsql truncates it. Register a `BindingConverter` on the engine to bind your own types.

**Some words are functions.** A reserved word that names a table or column, such as `Open`, `Close` or `Value`, is read as that name, so nothing needs renaming. But `USER`, `CURRENT_DATE` and their kin are functions wherever they are written unquoted, and where a column of the same name is in scope the statement is refused as ambiguous. Quote the name to read the column: `WHERE "User" = 'ann'`.

**`LIKE` follows the SQL standard.** There is no escape character unless `ESCAPE` names one, so a backslash is an ordinary character, and a malformed pattern is refused rather than guessed at. The answer is the same wherever the `LIKE` runs. `ILIKE` matches regardless of case.

**An in-process collection must not change under a running query.** POCO and Akade sources permit no mutation that overlaps an execution or refresh. Mutate between requests, swap the collection behind a delegate, or use transactional refresh so each execution retains its own snapshot.

**Text is lent, not given.** `GetUtf8` and span-valued STRING or BINARY function arguments refer to memory whose lifetime is owned by the current batch or call. Copy anything that must survive longer.

**Composite types are deliberately limited.** They are flat, have no whole-value ordering or equality, and currently originate only from client functions and in-process table columns. Use their scalar fields for grouping, ordering, comparison, joins and indexes.

**An average is a decimal.** `AVG` of an integer or a `DECIMAL(p, s)` column is a `DECIMAL(38, max(s, 6))`: the average of 1 and 2 is 1.500000, not 1. Read it as a `decimal`. To keep an integer, cast it, and the cast rounds: `CAST(AVG(x) AS BIGINT)`. An average of a double is a double.

**Rounding goes by type.** A DECIMAL rounds a midpoint away from zero, and a double rounds a midpoint to even, on the value it really holds: `ROUND(2.5)` is 3 and `ROUND(2.5E0)` is 2, and `ROUND(655.925E0, 2)` is 655.92, because that double is a little under 655.925. A cast to an integer rounds the same way, and `TRUNCATE` drops the fraction. A number written with an exponent, such as `0.3E0`, is a double, as in standard SQL; `0.3` is a DECIMAL. The answer is the same wherever the work runs. [Numbers](https://github.com/markhammond/chalkql/blob/main/docs/numbers.md) gives the rules and what each database is sent.

**ChalkQL is currently read-only.** `SELECT` is supported; DML, DDL and transactions are not.

**Not every correlated query shape is planned yet.** Some complex correlated or `LATERAL` joins may be refused where Calcite cannot produce a plan ChalkQL is prepared to execute safely.

## Documentation

The [guide](https://github.com/markhammond/chalkql/blob/main/docs/guide.md) covers configuration, behaviour and extension points.

[Numbers](https://github.com/markhammond/chalkql/blob/main/docs/numbers.md) covers how numbers are typed, rounded and cast, and which computations each database is sent.

The [tutorial](https://github.com/markhammond/chalkql/blob/main/docs/tutorial.md) follows one marketplace from application-owned tables through federation, functions, entitlements, replanning and temporal streaming queries. Its published output is captured from real executions and checked by the repository's tutorial script.

The full project README, architecture notes, samples and source are in the [ChalkQL repository](https://github.com/markhammond/chalkql).

## Licence and attribution

ChalkQL is source available under the Elastic License 2.0 (ELv2). Commercial use is permitted, including embedding ChalkQL in proprietary applications and SaaS products. The licence does not permit providing ChalkQL to third parties as a hosted or managed service that gives them access to a substantial set of ChalkQL's features or functionality.

Apache Calcite and its JVM dependencies are bundled into the planner artefact distributed with `ChalkQL`. Their licences and attribution are recorded in `THIRD-PARTY-NOTICES.txt`. The planner's statement driver is derived from Apache Calcite's own `PlannerImpl`, and the repository's `NOTICE` records it.
