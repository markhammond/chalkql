# ChalkQL.Sources

Standard data-source implementations for [ChalkQL](https://www.nuget.org/packages/ChalkQL), the
federated SQL query engine for .NET powered by [Apache Calcite](https://calcite.apache.org/).

[![ci](https://github.com/markhammond/chalkql/actions/workflows/ci.yml/badge.svg)](https://github.com/markhammond/chalkql/actions/workflows/ci.yml)

Targets .NET 10.

```bash
dotnet add package ChalkQL.Sources
```

`ChalkQL.Sources` depends on `ChalkQL`, so a separate reference to the core package is not required.

Included source implementations:

| Source                      |                                                                     |
|-----------------------------|---------------------------------------------------------------------|
| `Chalk.Sources.Poco`        | application-owned POCO collections exposed as relational tables     |
| `Chalk.Sources.Akade`       | [Akade.IndexedSet](https://github.com/akade/Akade.IndexedSet) collections exposed as relational tables, their indexes discovered |
| `Chalk.Sources.Ado`         | ADO.NET sources with capability-aware SQL pushdown, and presets for SQLite, PostgreSQL, DuckDB and ANSI SQL |
| `Chalk.Sources.DuckDb`      | DuckDB with a native reader that copies data chunks straight into ChalkQL's memory |
| `Chalk.Sources.Conformance` | verifies a source's declared capabilities against the source itself |

## POCO sources

Application-owned collections can be exposed directly without copying their rows into another
store. Tables may declare keys, collations, statistics and indexes so the planner can make use of
structure the application already knows about.

```csharp
var source = new PocoSourceBuilder("mem")
    .AddTable("rates", rows, t => t
        .OrderedBy(r => r.Ts)
        .ThenBy(r => r.Currency)
        .UniqueKey(r => r.Ts, r => r.Currency))
    .Build();
```

A `Utf8String` member is a STRING column whose bytes are copied in as they are, never
transcoded, and its keys, indexes and foreign keys compare bytes; `byte[]` and
`ReadOnlyMemory<byte>` members are BINARY.

A member whose type is a record is a composite column: one column whose fields are the record's
public properties, in order and under the record's own names, each of a type a member may have.
SQL reads a field by name to filter, order or group, and the column itself travels whole through
`SELECT *`, a sort or a join and reaches the host as an Arrow struct column, which
`ReadComposites<T>` reads back as the record. Each field is staged as a column of its own type
would be. A record struct member is never NULL and its `Nullable<T>` may be; a record class
member is nullable unless the compiler annotates it as not null.

```csharp
public readonly record struct Side(double Price, long Size);
public sealed record Quote(long Id, Utf8String Symbol, Side Bid, Side? Ask);

var source = new PocoSourceBuilder("mem")
    .NamingPolicy(PocoNamingPolicy.SnakeCase)
    .AddTable("quotes", quotes, t => t
        .UniqueKey(q => q.Id)
        .Index(q => q.Symbol))
    .Build();
```

```sql
SELECT q.id, q.ask.price AS ask
FROM quotes q
WHERE q.bid.price > 400 AND q.ask IS NOT NULL
ORDER BY q.ask.price DESC
```

No key, index or declared ordering may name a composite column or a field of one: a `UniqueKey`,
`OrderedBy`, `ForeignKey`, `Index` or clustered covering set that names one is refused at
`Build()`, naming the member, and the column carries no statistics. Under entitlements a
composite column is disclosed whole or withheld whole.

Ordered and clustered indexes also start a keyset page at its cursor. Over
`Index(o => o.Client, o => o.Id)`, `(client, id) > (@c, @i) ORDER BY client, id LIMIT 50` reads from
`(@c, @i)` rather than from the first of `@c`'s rows, so a page costs the same however deep it is.
The same holds read backwards for Relay's `last`/`before`, under a pinned leading column, and in a
mixed order over an index declared in the order's own directions.

POCO indexing is extensible: implement `IPocoIndex<T>` to adapt an index structure the
application already maintains, and run the test kit's `PocoIndexConformance.Verify` against it to
assert ChalkQL's range and ordering contract. An ordered host index that can start a read at any
key implements `ILexicographicPocoIndex<T>` as well, and is sent the cursor's whole key too.

## Akade.IndexedSet sources

An `IndexedSet<T>` is exposed as one table, and the indexes it was built with become the planner's
access paths without an adapter written by the host: unique and non-unique indexes as hash
lookups, range indexes as ordered lookups that also serve `ORDER BY` and stop early under a
`LIMIT`, compound keys of two to four members, prefix tries for `LIKE 'p%'` or a pattern bound as
a parameter, and an ordered index read backwards for `ORDER BY … DESC LIMIT 1`.

```csharp
var purchases = rows.ToIndexedSet(x => x.Id)
    .WithIndex(x => x.ProductId)
    .WithRangeIndex(x => x.Amount)
    .WithRangeIndex(x => x.UnitPrice)
    .Build();

var source = AkadeSource
    .From("purchases", purchases)
    .NamingPolicy(PocoNamingPolicy.SnakeCase)
    .Build();

await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
{
    ContextId = "shop",
    Sources = [source],
    Planner = planner,
});

var cheapest = await engine.PrepareAsync(
    "SELECT id, amount, unit_price FROM purchases WHERE amount BETWEEN ? AND ? ORDER BY unit_price LIMIT ?");
```

The table takes the source's name unless `TableName` says otherwise. A `float`, `double` or string
key becomes an ordered access path once the comparer the index was built with is declared, and a
descending comparer registers a descending index. The
[Akade source README](https://github.com/markhammond/chalkql/blob/main/dotnet/src/Chalk.Sources.Akade/README.md)
lists what each Akade index becomes, shows how to modify a published set safely, and carries a
benchmark of ChalkQL's execution overhead against Akade's own calls.

A compound range index serves keyset pages from their cursor too: over a range index on
`(Client, Id)`, `(client, id) > (@c, @i)` is one range over the whole tuple, and over one on
`(Tenant, Client, Id)`, `tenant = @t AND (client, id) > (@c, @i)` reads only that tenant's rows
from the cursor on. A page read backwards from its cursor does not seek, since Akade reads
backwards only down to a lower bound. A compound key holding a string, `float` or `double` is
ordered once it is built and declared with ChalkQL's comparer for the whole tuple:

```csharp
var orders = rows.ToIndexedSet(x => x.Id)
    .WithRangeIndex(x => (x.Client, x.Id), ChalkComparers.For<(string, long)>())
    .Build();

var source = AkadeSource
    .From("orders", orders)
    .Comparer(x => (x.Client, x.Id), ChalkComparers.For<(string, long)>())
    .Build();
```

A record member is a composite column here, as on a POCO table. An Akade index keyed by the
record itself is not an access path, since nothing is keyed on a composite value, so that column
is read through the scan while the set's other indexes still serve their lookups.

## Remote SQL sources

ADO.NET and DuckDB sources declare which relational operations they can evaluate. ChalkQL pushes
supported work to the source — filters, projections, sorts, limits, aggregates, functions and joins
within one source — and executes the remainder inside the .NET host. Nothing is pushed that a
source has not declared.

```csharp
var sales = new AdoSourceBuilder("sales", SqliteFactory.Instance, connectionString, "main")
    .Dialect(DialectProfiles.Sqlite)
    .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
    .DiscoverTables()
    .Build();
```

Presets ship for SQLite, DuckDB, PostgreSQL and ANSI SQL, each with a conformance-kit run behind
it. Any other Calcite dialect can be named, such as `oracle` or `mssql`, which picks Calcite's
stock dialect untuned; running the conformance kit against that database is the host's job.
`AdoCapabilities.For(profile)` derives a source's capabilities from its dialect profile; a host may
narrow the derived set for a source it would rather not have sort or truncate on its behalf.

A `LIMIT` travels with a pushed query whether it is a literal or a parameter: a parameterised bound
is written into the query text with the value bound at execution, in the spelling the dialect uses.

**Functions.** Every preset sends the functions SQL engines spell and answer the same way. The
SQLite, DuckDB and PostgreSQL presets also send string searches and edits (`POSITION`, `REPLACE`,
`STARTS_WITH`, `ENDS_WITH`, `LTRIM`, `RTRIM`) and, where the database answers as ChalkQL does at
the edges, `EXP`, `POWER` and `SQRT`. So EF Core's `Contains`, `StartsWith` and `EndsWith` run in
the database. The guide lists what each preset sends.

**Strings.** `LIKE` gives the same answer on every source. A pattern pushed to PostgreSQL is
written with its escape stated, since PostgreSQL's default escape is a backslash and ChalkQL has
none. SQLite is never sent a `LIKE`, because its `LIKE` ignores ASCII case. `ILIKE` is evaluated by
ChalkQL itself, because databases fold case differently.

Under a locale collation, PostgreSQL still compares strings for equality, and matches `LIKE`, code
point by code point, as ChalkQL does. So `=`, `IN`, joins on string keys, grouping, `DISTINCT` and
`LIKE` are pushed to it, while ordering, ranges and a string's `MIN` and `MAX` stay in ChalkQL
unless the host declares the database `C`-collated. Discovery marks the columns that compare
otherwise — a `citext`, a column with a nondeterministic collation, a padded `char(n)` — and keeps
the string operations that would differ in ChalkQL.

**Timestamps.** Discovery reads each timestamp column's precision: PostgreSQL's
`datetime_precision`, and microseconds in DuckDB. A parameter compared with such a column takes its
precision, truncated as Npgsql truncates it, so `DateTime.UtcNow`, which carries a seventh digit
on Linux and Windows, is still compared in the database.

**Time limits and cancellation.** Statement and connection limits belong to the connection: set them
where you configure the pool, such as Npgsql's `Options=-c statement_timeout=30s` or MySqlConnector's
`Default Command Timeout`. ChalkQL sets no `CommandTimeout` of its own unless
`SourceOptions.QueryTimeout` is set. That limits how long one query may wait on the database; time
the rows spend with ChalkQL and with you doesn't count. A limit that stops a query raises a
`SourceTimeoutException` whose `Limit` says which one fired. ChalkQL recognises a `TimeoutException`
and PostgreSQL's SQLSTATE 57014; for a driver whose timeouts carry neither, such as MySqlConnector,
set `AdoProviderTraits.IsTimeout`. To limit a whole statement, cancel it: cancelling calls
`DbCommand.Cancel` on the driver and surfaces as `OperationCanceledException`, and DuckDB's native
reader interrupts the query itself, even before its first rows arrive.
[Connection pools and time limits](https://github.com/markhammond/chalkql/blob/main/docs/guide.md#connection-pools-and-time-limits)
has the details.

**Numbers.** A computation is sent only to a database measured to give ChalkQL's answer; otherwise
the database is sent the column, and ChalkQL computes the rest. PostgreSQL and DuckDB are sent a
cast to an integer and `TRUNCATE`, as `trunc`; SQLite is sent neither, since its cast truncates and
it has no `trunc`. A division or `MOD` whose divisor may be zero is sent where a zero divisor is answered as in ChalkQL, to
PostgreSQL for an integer or a DECIMAL and to DuckDB for a double, and is computed by ChalkQL
elsewhere, unless the divisor is a constant or `NULLIF(x, 0)`. PostgreSQL is sent a DECIMAL
division in a form that computes it exactly and rounds it once, as ChalkQL does. SQLite stores every
float in 8 bytes, so its preset reads a `REAL` column as a double. MySQL has no preset yet: it is
sent none of these, but it is sent what it would otherwise read differently. An integer division is
sent as its `DIV`, since its `/` gives a fraction; an integer sum is cast back to its type; `||` is
sent as `CONCAT`; and a `LIKE` names no escape character. A `FULL JOIN` over MySQL runs in ChalkQL.
[Numbers](https://github.com/markhammond/chalkql/blob/main/docs/numbers.md) has the table for
each database.

Queries may span several sources at once, including joins between remote databases and
application-owned tables.

## DuckDB

`Chalk.Sources.DuckDb` is the ADO.NET source with a native reader underneath. Discovery,
capabilities, pushdown and the dialect profile are the same; the reader copies DuckDB's data chunks
straight into the execution's memory arena, so a fetched row costs nothing on the managed heap,
text included. Measured on a scan of two text columns, a row cost 0.012 bytes, against 3,288
through the provider's own reader.

```csharp
var warehouse = DuckDbSources.AddDuckDbSource("warehouse", "DataSource=warehouse.duckdb")
    .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
    .DiscoverTables()
    .Build();
```

A result column the native reader does not copy, such as a `LIST`, `STRUCT` or `ENUM`, goes back
to the `DbDataReader` path before the first chunk arrives, and `Stats.SourcePaths` says which
reader ran. `.UseArrowReader()` picks DuckDB's own Arrow export instead, which reads every type
DuckDB exports, in DuckDB's own 2,048-row chunks.

## Conformance

`Chalk.Sources.Conformance` probes a source's declared capabilities against the source itself —
which functions, operators and collations it evaluates the way ChalkQL does, `LIKE`'s case and
escapes and whether equality compares code points included — so that pushdown
rests on what was verified rather than on what was hoped. Run it once against each database and
dialect profile a deployment uses.

## Custom sources

`Chalk.Sources.Abstractions` is distributed with the core `ChalkQL` package. Implement
`ISourceRuntime` when the built-in sources are not appropriate. A composite column belongs to an
in-process source alone: a remote source that declares one is refused at registration, naming the
table and the column, so a remote table declares a record's fields as columns of their own.

## Things that will bite you

**DuckDB's native library is yours to add.** `Chalk.Sources.DuckDb` references `DuckDB.NET.Data`,
not `DuckDB.NET.Data.Full`, so it doesn't choose your platform's native code for you. Add
`DuckDB.NET.Bindings.Full`, or your own build of the same DuckDB release, and keep the versions
matched, because both packages carry the same `DuckDB.NET.Data.dll`.

**PostgreSQL's locale orders strings its own way.** A sort, a range or a `MIN`/`MAX` over a string
column is evaluated by ChalkQL, on the rows PostgreSQL returns, unless the host declares the
database `C`-collated.

**Not all ADO.NET providers support zero-allocation reads.** Whether ChalkQL can avoid intermediate
allocations depends on the provider and the data-access path it exposes.

**A published collection must not change under a running query.** For POCO and Akade sources the
host keeps one rule: no mutation overlaps an execution or a refresh. Mutate between requests and
refresh the table's metadata, swap the whole set behind a delegate, or use the transactional
`Append` and `Replace` when requests are in flight, which give each execution its own snapshot.

**Source capabilities are promises.** Pushdown is based on what a source declares. The conformance
package exists to test those declarations against the database rather than discovering
disagreement in production.

## Documentation

See the [ChalkQL guide](https://github.com/markhammond/chalkql/blob/main/docs/guide.md) for source
configuration,
[composite columns](https://github.com/markhammond/chalkql/blob/main/docs/guide.md#composite-columns)
and extension points,
[Numbers](https://github.com/markhammond/chalkql/blob/main/docs/numbers.md) for how numbers are
rounded and what each database is sent, the
[tutorial](https://github.com/markhammond/chalkql/blob/main/docs/tutorial.md) for worked federation
examples, and the
[Akade source README](https://github.com/markhammond/chalkql/blob/main/dotnet/src/Chalk.Sources.Akade/README.md).

The full project source and documentation are in the
[ChalkQL repository](https://github.com/markhammond/chalkql).

## Licence

ChalkQL.Sources is source available under the Elastic License 2.0 (ELv2). Commercial use is permitted, including embedding ChalkQL in proprietary applications and SaaS products. The licence does not permit providing ChalkQL to third parties as a hosted or managed service that gives them access to a substantial set of ChalkQL's features or functionality.

