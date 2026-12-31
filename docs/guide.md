# ChalkQL guide

ChalkQL is a SQL query engine that runs inside your .NET application. One query can join
data from several places: your own in-memory objects, databases and other remote
sources. This is called *federated* querying.

ChalkQL has two halves:

- **The planner** decides how to run a query. It is built on Apache Calcite and runs as
  a separate Java process, called the *sidecar*.
- **The engine** runs the plan inside your .NET process. It works on a batch of values
  at a time rather than one row at a time (it is *vectorised*), and it holds data in the
  Apache Arrow format.

You can also add *entitlements*: your application's rules about what each user may see.
They cover which rows a user may read, which columns, which values only as totals, and
which tenancies (groups such as organisations) a user belongs to. ChalkQL applies them
to the query plan itself.

ChalkQL runs read-only `SELECT` statements. It has no DML (such as `INSERT`), no DDL
(such as `CREATE TABLE`) and no transactions.

The [README](../README.md) explains what ChalkQL is for and how it is deployed. This
guide covers configuration, behaviour and extension points. For a worked example that
builds up step by step, see the [tutorial](tutorial.md).

## Components

ChalkQL is split between your .NET application and the Calcite planner:

```text
host application · .NET
  Chalk.Client                SQL in, Arrow RecordBatch out; IQueryPlanner, gRPC transport
  Chalk.Data                  ChalkQL through ADO.NET: a DbDataSource over an engine
  Chalk.Tds                   ChalkQL over SQL Server's protocol, for Excel
  Chalk.Sessions              connection keys and live sign-ins, which that endpoint asks for
  Chalk.Ir                    Plan IR (protobuf) + validator, walker, printer, digest
  Chalk.Catalog               CatalogContext, TableDescriptor, capabilities
  Chalk.Execution             internal: vectorised operators, kernels, reference executor
  Chalk.Sources.Abstractions  ISourceRuntime — the public extension point
  Chalk.Sources.Poco          in-process POCO tables
  Chalk.Sources.Ado           any DbProviderFactory, with pushdown per declared capability
  Chalk.Sources.DuckDb        the same source, reading DuckDB's data chunks natively
  Chalk.Sources.Akade         an Akade.IndexedSet as a table, its indexes discovered and served
  Chalk.Sources.Conformance   checks a source's descriptor against the source itself
        │ gRPC — UDS or TCP
planner sidecar · JVM 21
  chalk-planner               Calcite catalog assembly, rule sets, cost model, RelNode → PlanIR
```

The two sides share exactly one contract: the plan IR in `proto/chalk/v1/*.proto`. (IR
stands for *intermediate representation*. It is the plan, written as protobuf messages.)
Both builds compile the same `proto/` directory. Generated code is not checked in.

## Requirements

|          |                                                                                            |
| -------- | ------------------------------------------------------------------------------------------ |
| .NET SDK | 10.0.1xx                                                                                   |
| JDK      | 21 — only to build and run the planner sidecar. CI uses Temurin; any JDK 21 works locally. |

On macOS, `scripts/install-tools.sh` uses Homebrew to install the JDK, Gradle, `buf`,
`protoc` and the gRPC C# plugin. An Apple Silicon Mac needs Homebrew's `protoc` and
`grpc_csharp_plugin`, because `Grpc.Tools` has no arm64 macOS `protoc`.
`Directory.Build.props` finds them automatically.

## Installing

The .NET packages are published as `ChalkQL.*`. The assemblies and namespaces inside
them keep the name `Chalk`.

```bash
dotnet add package ChalkQL
```

`ChalkQL` contains the engine, the client, the entitlements layer and the source
abstractions. It also contains the Calcite planner: `Chalk.Client.dll` embeds it as a
runnable JAR. So when the planner runs on the same machine, there is nothing else from
ChalkQL to deploy. You still need JDK 21 or newer.

The stock source adapters and their conformance tooling are in a separate package:

```bash
dotnet add package ChalkQL.Sources
```

`ChalkQL.Sources` adds the POCO, ADO.NET, DuckDB and Akade sources. It depends on the
matching version of `ChalkQL`.

In the common case, the planner runs on the same machine, and starting it needs no path
or port:

```csharp
await using var sidecar = await PlannerProcess.StartAsync();
```

The first time it is needed, `PlannerProcess` writes the embedded planner to a per-user
cache and starts it from there. The cache is *content-addressed*: each file is named
after its contents, so each version gets its own file. Later starts reuse the cached
JAR.

To run a different JAR, name it with `PlannerProcessOptions.JarPath` or the
`CHALK_PLANNER_JAR` environment variable. If the named file does not exist,
`PlannerProcess` refuses it, rather than quietly using the embedded planner instead. A
relative path is searched for in two places, and the nearest match wins:

1. from the working directory upward;
2. then from the application's directory upward.

So a path written from a checkout's root, such as
`planner/build/libs/chalk-planner-0.1.0-SNAPSHOT-all.jar`, still works for a test host
or a sample started in a directory below the root. If nothing is found, the error lists
every directory that was tried.

To move the cache, set `PlannerProcessOptions.ArtifactCacheDirectory` or
`CHALK_PLANNER_CACHE`. Otherwise ChalkQL uses the platform's normal per-user cache
folder. Loading ChalkQL writes nothing by itself. An application that only connects to a
planner managed somewhere else never writes the embedded JAR to disk.

`scripts/pack.sh` builds the packages from a checkout.
`dotnet/packaging/ChalkQL.Package/THIRD-PARTY-NOTICES.txt` lists the third-party
components bundled into the embedded planner JAR, and their licences.

## Quickstart

```bash
git clone <this repo> && cd chalk
./scripts/install-tools.sh      # macOS; on Linux install a JDK 21 and buf yourself
./scripts/build.sh              # gradle shadowJar + dotnet build
./scripts/test.sh               # java tests, .NET unit tests, then integration tests
./scripts/battery.sh            # the lot, phase by phase, with a summary at the end
```

Then, in your own application:

```csharp
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Sources.Poco;

public sealed record UsdRate(string Currency, DateOnly Ts, double Rate);

var rows = new List<UsdRate> { /* … sorted by (Ts, Currency) … */ };

var rates = new PocoSourceBuilder("mem")                   // source id; schema name defaults to "main"
    .AddTable("usd_rates", rows, t => t
        .OrderedBy(r => r.Ts).ThenBy(r => r.Currency)      // declared collation — this is what deletes sorts
        .UniqueKey(r => r.Ts, r => r.Currency))
    .Build();

// Starts the bundled sidecar with no planner path or port to configure.
// On Unix-like systems the default transport is a Unix domain socket.
await using var sidecar = await PlannerProcess.StartAsync();

await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
{
    ContextId = "demo",
    Sources = [rates],
    Planner = sidecar.CreatePlanner(),
});

var q = await engine.PrepareAsync(
    "SELECT currency, ts, rate FROM usd_rates WHERE currency = ? AND ts >= ?");

await using var exec = await engine.ExecuteAsync(q, ["EUR", new DateOnly(2026, 1, 3)]);
await foreach (var batch in exec.Batches)
{
    // Apache.Arrow.RecordBatch — yours to keep; dispose it when done
    batch.Dispose();
}
Console.WriteLine(exec.Stats.RowsScanned);

// Dapper-style named parameters, including a list expanded into an IN clause
var byName = await engine.PrepareAsync(
    "SELECT currency, ts, rate FROM usd_rates WHERE currency IN @currencies AND ts >= @since");
await using var exec2 = await engine.ExecuteAsync(byName,
    new { currencies = new[] { "EUR", "JPY" }, since = new DateOnly(2026, 1, 3) });
```

The sidecar goes with its host. Disposing `PlannerProcess` stops it, and a host that ends
without disposing it — its shutdown cut short, a crash, a kill — leaves no planner behind:
the sidecar watches a pipe on its standard input that the host never writes to, and exits,
removing its socket file, when the OS closes the pipe with the host. A planner you deploy
on its own is not started so, and runs until it is stopped.

`dotnet/samples/Chalk.Sample.Quickstart` is a runnable version of exactly this program:

```bash
./scripts/quickstart.sh
```

For a guided tour of ChalkQL, see the [tutorial](tutorial.md). It follows one
marketplace through in-process tables, federation, functions, entitlements, replanning
and live temporal queries.

Every result shown in the tutorial comes from a real run of
`dotnet/samples/Chalk.Sample.Tutorial`, and `./scripts/tutorial.sh` checks them.

### Transports

The .NET side talks to the planner with gRPC, over one of two *transports*:

- A **Unix domain socket** is a local connection through a path in the file system. It
  is the default on macOS and Linux when `PlannerProcess` starts the sidecar. ChalkQL
  picks a short, unique path under `/tmp`, so there is no port to choose and no address
  to configure.
- **TCP** is the default on other platforms. ChalkQL picks a free port on the loopback
  address.

A host can choose either transport with `PlannerProcessOptions.Transport`, and can give
its own socket path with `PlannerProcessOptions.SocketPath`.

A planner you manage yourself accepts the same transports:

```bash
java -jar chalk-planner.jar --socket /tmp/chalk.sock
# chalk-planner listening on unix:/tmp/chalk.sock

java -jar chalk-planner.jar --port 7433
# chalk-planner listening on 127.0.0.1:7433
```

To connect to a planner that is already running, use `GrpcQueryPlanner`:

```csharp
var planner = new GrpcQueryPlanner(new GrpcPlannerOptions
{
    Address = new Uri("unix:///tmp/chalk.sock"),
});
```

or:

```csharp
var planner = new GrpcQueryPlanner(new GrpcPlannerOptions
{
    Address = new Uri("http://127.0.0.1:7433"),
});
```

Some settings cannot be combined:

- On one command line, `--socket` cannot be used with `--host` or `--port`.
- In one environment, `CHALK_PLANNER_SOCKET` cannot be used with `CHALK_PLANNER_HOST` or
  `CHALK_PLANNER_PORT`.

If the command line and the environment disagree, the command line wins, as it does for
every option.

The sidecar deletes its socket file when it shuts down. If it finds a leftover socket
file when it starts, it removes it. It never touches a path that a running planner is
listening on.

### Deploying the planner independently

`PlannerProcess` is for a planner that runs next to the .NET host. In production you may
prefer to run the Java sidecar on its own, even on another machine, and connect to it
with `GrpcQueryPlanner`.

You can export the exact planner JAR that matches your installed ChalkQL client. You
don't need to know how the NuGet package is laid out or what its resources are called:

```csharp
await using var output = File.Create("chalk-planner.jar");
await PlannerArtifact.CopyToAsync(output);
```

The embedded JAR's SHA-256 hash is also available, for deployment tools that want to
verify the exported JAR or name it by its contents:

```csharp
var sha256 = await PlannerArtifact.Sha256Async();
```

For example, a deployment pipeline might store it as `chalk-planner-<sha256>.jar`.
ChalkQL does not need any particular file name when the planner runs on its own. A fixed
name such as `chalk-planner.jar` is fine too, if your deployment system already versions
or hashes its files.

Copy the exported JAR to the planner's machine and start it in the usual way:

```bash
java -jar chalk-planner.jar --host <bind-address> --port 7433
```

The .NET host then connects to it directly, instead of starting a child process:

```csharp
var planner = new GrpcQueryPlanner(new GrpcPlannerOptions
{
    Address = new Uri("http://planner.internal:7433"),
});

await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
{
    ContextId = "app",
    Sources = [source],
    Planner = planner,
});
```

In this setup nothing calls `PlannerProcess`, so the .NET process never writes the
embedded planner to disk and never starts it. The embedded copy is still useful. It is
the official planner for that version of the ChalkQL client, and an easy source for
deployment tools.

### How deep a plan may nest

A plan is a tree. Each step takes its rows from the steps below it, and an expression
can hold other expressions. The client reads the plan it receives from the top down: the
parser, the validator and the compiler each go one level deeper on their thread's stack
for every level of the tree. A plan deep enough to use up the stack would crash the
whole process, and nothing can catch that.

So when you prepare a statement, the client refuses a plan that nests more deeply than a
limit, before it reads any further. The refusal is a `PlanningException` with the code
`PlanTooDeep`, and its inner exception is a `PlanTooDeepException` that names the limit.

The limit is 256 levels by default. (A level here is one protobuf message; each step or
expression in a plan takes about two.) That is less than half the depth measured to run
safely. Ordinary statements come nowhere near it, and neither do entitlement policies,
however many lists they test. A statement reaches it only if it is nested by the
hundred: an expression such as `a + 1 + 1 + …` with hundreds of terms, for example.

To change the limit, set `PlanNestingLimit` where you create the planner:

```csharp
var planner = new GrpcQueryPlanner(new GrpcPlannerOptions
{
    Address = new Uri("http://planner.internal:7433"),
    PlanNestingLimit = 128,   // stricter than the default
});
```

`PlannerProcess.CreatePlanner(options)` keeps the limit you pass it, and
`RecordedPlanner` has the same setting. `GrpcQueryPlanner` refuses a limit below 1, and
there is no "unlimited" setting, because the limit is what protects the stack. Raise it
only for statements that need it, and only on a host whose threads have the stack space
to match.

### The shape of a result, before it runs

`PrepareAsync` plans and compiles a statement, and reads no rows. The `PreparedQuery` it
returns already knows the shape of the result. `OutputSchema` is an Arrow schema holding
each column's name, type and nullability. You can read it before you run the statement, or
without running it at all. Every batch carries the same schema, so a result with no rows
has the same shape as a full one.

This is what other APIs call *describing* a statement. JDBC puts it on the prepared
statement (`PreparedStatement.getMetaData()`), and so does Chalk. ADO.NET needs
`CommandBehavior.SchemaOnly` for it, because `DbCommand.Prepare()` returns nothing.

For code that works with `System.Data`, `ToDataTable()` turns a schema into an empty
`DataTable`, as `DbDataAdapter.FillSchema` does:

```csharp
var q = await engine.PrepareAsync("SELECT currency, ts, rate FROM usd_rates");
DataTable table = q.OutputSchema.ToDataTable("usd_rates");   // three columns, no rows
```

- Each column has the .NET type Chalk reads the value as: `DateOnly` for a date,
  `TimeOnly` for a time, `DateTime` for a timestamp and `DateTimeOffset` for one with a
  time zone, `TimeSpan` for a day-to-second interval, an `int` of months for a year-month
  one, and `Guid` for a UUID. `AllowDBNull` is the column's nullability.
- A `DataTable` has no nested columns. So a composite column is one column of type
  `object`, and its fields are described in `ExtendedProperties["chalk.fields"]`.
- Where two columns of the result share a name, the second is numbered, as `FillSchema`
  numbers it: `id`, then `id1`.
- Where the schema carries a column's disclosure (see
  [Entitlements](#entitlements--row-and-column-disclosure)), it is in
  `ExtendedProperties["chalk.disclosure"]` too.

A statement the entitlements refuse still has a shape, and the refusal carries it: see
[When a statement is refused](#when-a-statement-is-refused).

### Preparing again

A `PreparedQuery` keeps the plan it was given. `IsStale` says when to prepare the
statement again:

- **A table it reads changed shape.** A column came or went, or an index, a key or a
  collation changed. Running the statement is refused with `StalePlanException`.
- **A table it reads has drifted tenfold** in its row count, either way, since the
  statement was planned. The statement still runs, and runs correctly, but its plan was
  chosen for other numbers: a plan made on empty tables scans and loops where one made on
  loaded tables seeks and hashes. A table whose row count is unknown is not judged.

Asking costs one comparison per table the statement reads, and no call to the planner. A
host that keeps prepared statements drops a stale one and prepares it again:

```csharp
if (cached.IsStale)
{
    cached = await engine.PrepareAsync(sql, options, ct);
}
```

Prepare after the first load where you can. A statement prepared before it is stale as
soon as the load lands, and runs its empty-table plan until it is prepared again.

A host whose refreshes [defer their planning](#leaving-statistics-and-plans-to-the-background)
need not do this itself: Chalk plans the statements it holds again in the background, once a
table they read has moved twofold, and swaps the new plans in at a refresh. Such a host prepares
again only when `ChangedShape` is true, the half of `IsStale` after which the statement no
longer runs:

```csharp
if (cached.ChangedShape)
{
    cached = await engine.PrepareAsync(sql, options, ct);
}
```

Two digests name a statement:

- **`PlanDigest`** names the plan that runs. New statistics that change the plan's
  operators change it. Recorded plans and telemetry are keyed by it.
- **`LogicalDigest`** names the statement. It is a digest of the logical plan before the
  planner chooses anything by cost, so statistics never move it. Name shared work by it,
  such as a cache of results or a topic several readers share.

Both are the same however a statement is spaced or its keywords cased. Both move for
other values, names, windows, tables or policy. A plan served by `RecordedPlanner` has no
logical digest, and reads zero.

`LogicalDigest` is a statement's identity in its catalog. Every engine and every planner that
holds the same catalog gives a statement the same digest, whatever the sizes of its tables
and whichever plan each chose. It covers what the statement reads: every column of every
table it reads, by name, type and nullability, whether the statement uses the column or not,
and the policy over them. A change to any of those moves it, and a change to a table the
statement does not read leaves it as it was. It has two limits:

- **It does not name the catalog.** Two catalogs whose tables share names and columns give a
  statement the same digest, whatever rows they hold. A key that spans catalogs should add
  the catalog, such as its `ContextId`, and a cache of results the data's `Version`.
- **It holds within a ChalkQL version.** It is the planner's own digest of its logical plan,
  so an upgrade that writes the plan's parts differently moves it. Keep it across upgrades
  only for something you can rebuild.


## Sources

A *source* is anything that can describe some tables and produce Arrow batches of their
rows. ChalkQL ships with four: POCO, ADO.NET, DuckDB and Akade. The extension point is
public, so you can write your own.

### POCO — Plain Old C# Objects

`Chalk.Sources.Poco` turns an `IEnumerable<T>` into a table. It works out the columns
from the row type. You declare keys, indexes and foreign keys with a fluent builder.

Nothing is pushed into a POCO table, because there is nothing to push *to*. The engine
reads the objects directly, so Chalk's own vectorised kernels evaluate every filter.

```csharp
var source = new PocoSourceBuilder("mem")
    .AddTable("orders", orders, t => t
        .UniqueKey(o => o.Id)
        .ForeignKey(o => o.CustomerId).References<Customer>(c => c.Id, verify: true))
    .AddTable("customers", customers, t => t.UniqueKey(c => c.Id))
    .Build();
```

`verify: true` checks, at `Build()`, that every non-NULL child key has a matching
parent. You must say `true` or `false`, because there is no default. The planner trusts
a declared key whether or not anyone checked it. Say a query joins a child to its parent
on the declared key but reads nothing from the parent, and the key is unique in the
parent. Then the key promises that the join changes nothing, so the planner *deletes*
it. If the key is wrong, the answer is wrong.

A declared unique key, and a declared order (`OrderedBy`), are checked against the rows at
`Build()` and at every refresh after it; `Verify(false)` opts a table out. An append is
checked where it joins. Its rows are checked against the order from the first of them on,
and against a unique key where the table already vouches for the rest:

- a key the table is ordered by, its first `OrderedBy` columns, puts equal keys side by
  side, so each appended row is compared with the row before it;
- a key a `UniqueIndex` covers is checked by the index, as it takes the appended rows;
- a key with neither is checked over every row, at every append. On a table of millions
  that is about a second each time, so declare a `UniqueIndex` on it.

An index serves a comparison on its leading columns. The value compared with may be a
literal, a parameter, or an expression of them that is the same for the whole execution,
such as `CURRENT_TIMESTAMP - INTERVAL '5' MINUTE`. Such an expression is computed once,
as the lookup starts. Whether the planner reads the index or scans is a cost decision,
made from the column's statistics. To estimate a bound that is only known when the query
runs, the planner computes it as it plans: the current time is its own clock, and a
parameter is its hint in `PrepareOptions.ParameterValueHints`. So a recent window such
as `ts >= CURRENT_TIMESTAMP - INTERVAL '5' MINUTE` reads the index. A bound the planner
cannot compute, such as a parameter with no hint, is guessed to keep half the rows, so a
range open on one side usually scans.

You can extend POCO indexing too. Implement `IPocoIndex<T>` to adapt an existing index
structure. Then run the test kit's `PocoIndexConformance.Verify` against it. It compares
the index with a full scan over a battery of ranges, to check that the index keeps
Chalk's rules for ranges and ordering. That way, an adapter's claims are checked rather
than trusted.

[`Chalk.Sources.Akade`](../dotnet/src/Chalk.Sources.Akade/) uses this extension point in
earnest. `AkadeSource.From` publishes an
[Akade.IndexedSet](https://github.com/akade/Akade.IndexedSet) as a table and discovers
its indexes — hash, ordered, compound and prefix — with no adapter code from the host.
Its [`README`](../dotnet/src/Chalk.Sources.Akade/) explains what each Akade index
becomes, and how to change a published set safely.

Some indexes answer prefixes rather than ranges; a trie is one example. Such an index
declares `IndexKind.Prefix`, and `WHERE name LIKE 'p%'` then becomes a lookup on it
rather than a filter. So does `WHERE STARTS_WITH(name, 'p')`, which EF Core writes for
`StartsWith`: its `%`, `_` and `\` match themselves, and with a parameter the lookup
re-checks the `STARTS_WITH`. An ordered string index serves the same queries as the plain
range `[p, next(p))`, with no change to the adapter at all. The planner estimates the rows
such a lookup reads from the column's statistics: the share of its texts that start with
the prefix, read from the histogram where there is one, and never less than one value's
share or the frequent values that start with it.

An index that can also be walked backwards, from its last matching row to its first,
implements `IReversiblePocoIndex<T>`. That lets `ORDER BY ts DESC LIMIT 1` be one walk
and one row, instead of a sort.

An ordered index that can start a read at any key, comparing it column by column, implements
`ILexicographicPocoIndex<T>`, which has no members of its own. It is then sent the range a
keyset page asks for, from the cursor's whole key (see
[Keyset paging: comparing rows](#keyset-paging-comparing-rows)), as POCO's own ordered and
clustered indexes are. An index that does not implement it is sent ranges of equalities and
one open column, as before. Registered through a factory, an index declares this with
`LexicographicRanges = true` on its descriptor, and a snapshot whose index cannot answer such
ranges is refused. `PocoIndexConformance.Verify` checks these ranges too.

Custom indexes follow the same snapshot rules as the rows they index. If the underlying
structure can change, do not change it while a published snapshot might still be running
a query. Instead, publish the new data and indexes through `RefreshAsync`, and reclaim
the old ones only after `SnapshotReleased`. See [Replacing the rows while queries
run](#replacing-the-rows-while-queries-run).

#### Replacing the rows while queries run

A table's rows, the indexes over them and their statistics together make one
**snapshot**. A snapshot never changes. Each scan takes the current snapshot once, when
it starts.

So replacing the rows never changes anything in place. Chalk builds the new snapshot
away from any running query, then switches to it. A query that is already running reads
all the rows it started with. The next query sees the new ones.

```csharp
var bars = currentBars;
var mem = new PocoSourceBuilder("mem")
    .AddTable("bars", () => bars, t => t.OrderedBy(b => b.Ts))   // the Func a refresh re-reads
    .AddTable("ticks", ticks)
    .Build();

// Several tables, several sources, one catalog epoch. Every entry is validated before
// anything is built, so a bad one changes nothing anywhere.
await engine.RefreshAsync(refresh =>
{
    refresh.Replace(mem, "bars", newBars);        // a new collection; the old one is never mutated
    refresh.Replace(other, "orders", newOrders);
    refresh.Append(mem, "ticks", moreTicks);      // the one incremental operation
}, ct);

// Or the simple form: every source re-reads its Funcs, then one epoch.
await engine.RefreshAsync(ct);

// When the last execution over the old rows finishes, you may have them back.
mem.SnapshotReleased += r => Recycle(r.Table, r.Collection);
```

**Your one duty is never to change a collection you have given to Chalk.** Give it a new
one instead. The zero-copy paths read your own arrays, and this rule is what keeps a
running query's view of the data whole. `SnapshotReleased` tells you when a replaced
collection is no longer being read, and so is an array you handed over for a prepared
replacement, when the table has no pool (below).

**An append copies its rows** into an array Chalk owns while the refresh runs, so its list is
yours again once `RefreshAsync` returns. Until then, leave it alone. If other threads go on
adding to it, append a copy instead.

A refresh made many times a second, as a feed's appends are, can hand its plan what it reads as
a state. With a `static` lambda the plan captures nothing, so the call allocates no closure:

```csharp
await engine.RefreshAsync(
    (mem, batch), static (refresh, s) => refresh.Append(s.mem, "ticks", s.batch), ct);
```

A table's *shape* is its columns, keys, collations, indexes and foreign keys.
(Statistics and row counts are not part of it.) A refresh that changes no table's shape
leaves every `PreparedQuery` runnable, and it runs against the new rows. A schema change
makes them stale, as before (`PreparedQuery.IsStale`, `ChalkEngine.ShapeEpoch`). So does a
load that moves a table's row count tenfold, though such a statement still runs: see
[Preparing again](#preparing-again). There is no operation that updates or deletes rows.

#### Compacting a table while appends land

A table that is only ever appended to grows without end, so a host compacts it now and then:
it rewrites the rows it has, keeping each key's last row, or dropping the old ones. A
`Replace` can do that, but it builds the new snapshot under the refresh lock, and every
append waits for the whole build.

Prepare the replacement first instead. Chalk builds it on your task, holding no lock, while
appends keep landing. A later refresh commits it, together with the rows the table took
since.

```csharp
// The host's rewrite of the rows the table had at the cut: here, each symbol's last row.
var cut = ticks.Count;
var compacted = ticks.Take(cut)
    .GroupBy(t => t.Symbol).Select(g => g.Last())
    .OrderBy(t => t.Ts).ToList();

// Built here, off the lock. Appends meanwhile commit as usual.
using var prepared = await engine.PrepareReplaceAsync(mem, "ticks", compacted, through: cut, ct);

// Then, in an ordinary refresh: the rewrite, followed by every row appended since the cut.
await engine.RefreshAsync(refresh => refresh.Commit(prepared), ct);
```

- **The cut** is a row count: the rewrite stands for the table's first `cut` rows. The rows
  from the cut on are the ones appended since. The commit appends them to the replacement, and
  checks that they follow it in the table's declared order.
- **Under the lock**, a commit costs what appending those rows costs, plus whatever the
  refresh does about statistics: see
  [Leaving statistics and plans to the background](#leaving-statistics-and-plans-to-the-background).
- **The rows are copied**, as an append's are, so your list is yours again as soon as
  `PrepareReplaceAsync` returns. It is never reported released.
- **Or hand the array over.** `PrepareReplaceAsync(mem, "ticks", rows, count, through: cut, ct)`
  takes an array whose first `count` rows are the rewrite, and does not copy them. The rest of
  the array is room for the rows appended since the cut, which the commit writes there; when they
  do not fit, the rows move into a larger array from the table's pool. The array is Chalk's until
  no snapshot reads it. It then goes back to the pool the table was declared with, or, without
  one, is reported through `SnapshotReleased`. A replacement you dispose gives its array back the
  same way, and a prepare that is refused takes nothing.
- **A commit is refused**, and the refresh changes nothing, when the table was replaced
  after the prepare, and when the rows since the cut do not follow the rewrite in the table's
  declared order. Prepare again from the rows the table holds now.
- **A keyed table** (`Keyed(…)`) is refused when you prepare. Its rows change by key, not only
  at its end, so there are no rows since a cut to carry over. Replace it in a refresh.
- **A timed table's frontier** never moves back at a commit: the rows since the cut were
  admitted against it.
- A replacement is committed once. Dispose one you will not commit.

A table can be given an `ArrayPool<T>` when it is declared:

```csharp
// Sized for the table: a pool keeps no array longer than its maxArrayLength.
var pool = ArrayPool<Tick>.Create(maxArrayLength: 1 << 24, maxArraysPerBucket: 4);
var mem = new PocoSourceBuilder("mem")
    .AddTable("ticks", ticks, t => t.AppendOnly(x => x.Ts).ArrayPool(pool))
    .Build();
```

- **Its row arrays come from the pool and go back to it**: the arrays the table grows into as
  rows are appended, the ones a keyed change or a prepared replacement builds, and the arrays you
  hand over. One goes back once no snapshot reads it, cleared when the rows hold references.
- **Rent your compactions' arrays from the same pool**, and hand them over. A compaction and the
  appends after it then allocate no row arrays, once the pool holds what they need. What is held is
  bounded by the snapshots still read.
- **Without a pool**, the table keeps one of its own, from which its appends, its keyed changes
  and its prepared replacements take their arrays all the same.
- **A collection you give the table stays yours**, pool or none: the one it was declared with, and
  one a `Replace` takes over, even an array. It never goes to a pool, and is reported through
  `SnapshotReleased` once no snapshot reads it, as before.

#### Leaving statistics and plans to the background

A refresh computes the statistics of the tables it changed, and sends the planner the
numbers that moved, before it returns. A POCO table keeps its statistics until a tenth of its
rows have moved since they were computed: each row appended, upserted or deleted counts, and
a replacement counts every row it replaced and every row it brought.
`Statistics(level, refreshWhenGrownBy: …)` sets another fraction, and zero recomputes at
every refresh. The planner is sent a row count once it is a tenth away from the one it holds,
and any other number as soon as it moves. The catalog you read always has exact row counts.

`DeferPlanning()` leaves both to the background:

```csharp
await engine.RefreshAsync(refresh => refresh.Append(mem, "ticks", batch).DeferPlanning(), ct);
```

- **Under the refresh lock**, nothing is computed and nothing is sent. The tables keep the
  statistics they had, and their row counts are exact, so `IsStale` still sees a drift.
- **After it, one run in the background** computes the statistics that are due over the rows
  just published, and sends the planner the numbers that moved. Then it plans again every
  statement whose tables' rows have moved twofold since it was planned: a standing view's,
  and every prepared statement you still hold. A refresh that defers while a run is busy asks
  for one more run, over whatever is published when it starts.
- **A statement prepared before the run has sent the numbers** is planned on the ones the planner
  held before the refresh, and its drift is measured from them, so a later run plans it again once
  its tables have moved twofold from them. Before you serve anything, as after seeding at startup,
  await `PlanAsync`, and prepare after it.
- **A refresh that leaves nothing new asks for no run.** It asks for one when some table's
  numbers have moved past what the planner holds, when a POCO table's statistics are due,
  when a refresh that did not defer has sent numbers since the last run, or when the last run
  could not plan a statement again.
- **At the next refresh**, deferred or not, the run's statistics enter the catalog and its
  plans swap in. So a plan changes only at a refresh you make, never underneath one. A
  statement then runs its new plan, and an execution already running keeps the one it began
  with. `PlanDigest` moves, `LogicalDigest` does not, and the rows are the same.
- **The newest numbers win.** Each plan records the numbers it was made on. A plan made on
  older numbers never replaces one made on newer, and when a later run comes back to the plan
  a statement runs, what an earlier run left for it is dropped.
- **An entitled statement** takes a new plan only when it passes the checks its first plan
  passed, and comes with the same entitlements report. Its labels and audit events then stay
  true, and an audit event names the plan that ran. A plan whose report differs, as when a
  database source pushes a row predicate down differently, is not taken; the statement keeps
  its plan, and a later run may bring one that passes.
- **A statement prepared with any other planner extension** keeps its plan. Its `IsStale` still
  says when to prepare it again.
- **A run that fails** is logged, and the plans stay as they were. The next refresh that
  defers runs again.
- **POCO tables** get their statistics in the background. Other sources' tables keep the ones
  they had until a refresh that does not defer.
- **A refresh that defers cannot also re-read** a source or table (`refresh.Refresh(…)`): a
  re-read describes its tables with their statistics at once.

Compacting with a prepared replacement, in a refresh that defers its planning, holds the lock
for about as long as an append does.

`PlanAsync` plans now. Its task completes once the new plans are in effect, true when a plan
changed. Await it only where nothing is being served yet, such as after seeding at startup, or
in tests:

```csharp
await engine.RefreshAsync(refresh => refresh.Replace(mem, "ticks", rows).DeferPlanning(), ct);
await engine.PlanAsync(ct); // before serving
```

- **It is true** when some statement you held when you called it runs another plan once it
  returns. **It is false** when none does: nothing was due, or the planner came back to the
  plan each statement runs. The planner says so without sending the plan again, since each
  request names the plan the statement runs, and nothing swaps in.
- **It waits for a run that begins after the call**, so the run sees every refresh you made
  before it. A run already going is followed by one more. Then that run's plans swap in, under
  the refresh lock, as a refresh would swap them in.
- **It publishes nothing.** The rows, the epoch and `Version` stay as they are. The run's
  statistics reach the planner at once, so a statement you prepare next is planned on them,
  and they enter the catalog at the next refresh.
- **A standing view** moves to its statement's new plan at its first update to an epoch it
  does not hold yet, usually the one after the next refresh. Under `ViewPlanSwap.LowJitter` it
  starts building the new plan beside the old one as soon as the plan swaps in, so that update
  can take it.
- **It works without `DeferPlanning()` too.** A refresh that does not defer sends the planner
  its numbers, but plans nothing again. `PlanAsync` plans again each statement you hold whose
  tables have moved twofold since it was planned.
- **It fails when the run fails**, with what failed, such as `PlannerUnavailableException`, and
  the plans stay as they were. When the planner cannot plan one statement again, that statement
  keeps its plan, the others' new plans swap in, and the task fails with the planner's error. A
  statement whose view's host said not now (`RefreshQueryPlan`) is not a failure.
- **Cancelling** stops the wait, not the run. What the run plans swaps in at the next refresh.

While you serve, ask for the same run in the refresh instead, with `PlanNow()`. Nothing waits
for the plans, and they swap in as soon as they are made:

```csharp
await engine.RefreshAsync(refresh => refresh.Replace(mem, "ticks", rows).PlanNow(), ct);
```

- **It defers the refresh's planning**, and asks for a run whatever the refresh moved, even
  less than a tenth. `DeferPlanning()` beside it changes nothing.
- **The engine starts the run once the refresh has published**, so the run reads what the
  refresh brought whether you await the refresh or not.
- **The run's plans swap in as soon as it ends**, as `PlanAsync`'s do. Nothing more is
  published: the epoch and `Version` stay the refresh's own, and the statistics enter the
  catalog at the next refresh.
- **Nothing waits for the run**, so nothing throws when it fails. A run that fails is logged
  under `Chalk.Client.Planning`, and so is a statement it could not plan again, which the
  planning observer is told of too. The plans stay as they were.
- **A statement prepared while the run is still going** may be planned on the numbers from before
  the refresh, and is planned again later. So seed at startup with `DeferPlanning()` and await
  `PlanAsync` before preparing or serving; keep `PlanNow()` for refreshes made while serving.
- **It cannot re-read** a source or table (`refresh.Refresh(…)`), as a refresh that defers
  cannot.

#### Watching planning

The engine logs its planning under its own category, `Chalk.Client.Planning`: each background
run, what came of each statement whose numbers drifted, and the plans a refresh takes in. Keep that
category at `Debug` and the rest higher. The line for each execution, and each prepare's SQL, are
at `Trace`.

A host that would rather decide what to log, count or show binds an observer:

```csharp
await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
{
    // …
    PlanningObserver = new Planning(),
});

sealed class Planning : IPlanningObserver
{
    public void Judged(in StatementJudged judged)
    {
        if (judged.Verdict is not PlanVerdict.Unchanged)
        {
            // …
        }
    }
}
```

- **`Judged`** tells of each statement a background run found drifted:
  - the plan it runs, and the plan the run came to;
  - the verdict: planned anew, unchanged, held back by a margin, vetoed by a host, not the same
    statement, or failed;
  - both plans' costs, under a margin;
  - whether a tenfold drift had made it stale.
- **`Ran`** tells of each run's totals: the tables whose numbers it sent, the drifted statements
  and their verdicts, and how long it took.
- **`TookIn`** tells of each refresh that took a run's work in, once it has published: its epoch
  and version, the plans it swapped in, and the tables whose statistics entered. A view numbers
  its updates by version (`ViewUpdate.Version`), so match a view's update to its take-in by
  version: the epoch counts apart. `PlanAsync`, and a refresh that plans now, are told of once
  the run's plans are in, at the epoch and version current then, with no statistics.
- **`Prepared`** tells of each prepare, and why: the host's own, or a view's in place of its
  statement, after a change of shape or a drift the background cannot plan.
- **Each method does nothing** unless you override it, so implement only the ones you want.
- **They are called on the engine's threads:** a background run's, a prepare's, and a refresh's
  once it has let go of its lock. Keep them quick and leave the engine alone. One that throws is
  logged once, and changes nothing the engine does.

### ADO.NET — a real database

`Chalk.Sources.Ado` works with any `DbProviderFactory`. Give it a connection, pick a
dialect preset, say what the source may be asked to do, and let it discover its tables:

```csharp
var source = new AdoSourceBuilder("sales", SqliteFactory.Instance, connectionString, "main")
    .Dialect(DialectProfiles.Sqlite)
    .Capabilities(AdoCapabilities.For(DialectProfiles.Sqlite))
    .DiscoverTables()
    .Build();
```

Name a table's schema where it is not the database's default. Discover the schema with
`.DiscoverTables("risk")`, or register one table by hand with
`.AddTable("limits", columns, remoteName: "risk.limits")`. ChalkQL names the table in full
in every query it sends.

Presets ship for **SQLite**, **DuckDB**, **PostgreSQL** and **ANSI**. Each has its own
dialect subclass, and a conformance-kit run behind it. SQLite has no interval type, so
arithmetic with an interval, such as `ts + INTERVAL '6' HOUR`, is never sent to it: Chalk
evaluates it on the rows SQLite returns. The other presets are sent it as written.

You can also name any other Calcite `SqlDialect.DatabaseProduct`, such as `oracle`,
`mssql` or `big_query`. Case does not matter, and `-` and `_` are both accepted. This
picks that product's own stock dialect over the same profile, untuned. Nobody has run
the conformance kit against it yet; that is the host's job.

A source is described by two things:

- The **profile** says how the source writes and *evaluates* SQL: identifier quoting and
  case, string collation, [where NULLs sort](#where-null-comes-in-an-order), decimal and
  timestamp precision, whether it may count distinct values approximately, and the placeholder
  style its driver takes. It also says how much
  [DECIMAL arithmetic](numbers.md#pushing-decimal-arithmetic-down) is pushed down.
- The **capabilities** say what the source may be asked to do: which filter shapes,
  functions and aggregates it takes; whether projection, sorts, limits, grouping and
  joins can be sent to it; and limits on the number of rows pushed to it and the length
  of an `IN` list.

`PlannerInfo.Dialects` lists every dialect name a running sidecar accepts.

The PostgreSQL preset declares `StringCollation.Locale`. A PostgreSQL database takes its
default collation from its cluster's locale, which orders `a` before `B`, where Chalk orders
by code point. So Chalk evaluates string ranges, sorts, and the `MIN` and `MAX` of a string
itself, unless the host says its database is `C`-collated.

Equality is another matter. Under any deterministic collation, PostgreSQL treats two strings
as equal only when their bytes are, as Chalk does. So `=`, `<>`, `IN`, joins on string keys,
grouping and `DISTINCT` are pushed to PostgreSQL. That covers HotChocolate's `eq`, `neq`, `in`
and `nin` filters, and filters through a navigation keyed by a string. Its `LIKE` ignores a
deterministic collation too: it matches code point by code point, and it is case-sensitive.
The preset says both, with `EqualityMatchesCodePoints` and `LikeMatchesCodePoints`, and the
conformance kit checks both. A database whose default collation is nondeterministic clears
the first with `DialectProfiles.PostgreSql.WithEqualityMatchesCodePoints(false)`.

Some PostgreSQL columns compare their strings otherwise, whatever the database's
collation. A `char(n)` is stored and read back padded, but PostgreSQL's string functions
drop the padding, so `POSITION(' ' IN code)` on a `char(4)` holding `ab` is 0 there and 3
in Chalk. A `citext` ignores case, and a column can have a nondeterministic collation of its
own. Discovery marks each of these with `ColumnDescriptor.StringsDifferInSource`, and every
string operation on such a column stays in Chalk; the column itself is still read from the
database. Mark a table you declare by hand yourself.

A `char(n)` is the exception within its own length. Every value is padded to n, so
PostgreSQL's equality, which ignores trailing spaces, and Chalk's, over the padded values,
agree. Discovery records n as `ColumnDescriptor.PaddedLength`, and these are still pushed: `=`,
`<>`, `IN` and joins against another `char(n)` of the same n or a literal of exactly n
characters, `LIKE`, grouping, and `COUNT(DISTINCT)`. A `char(4)` compared with a `char(6)`,
with a `text`, or with `'ab'`, which PostgreSQL pads and Chalk does not, stays in Chalk, and
so does ordering: PostgreSQL ignores the trailing spaces when it orders, so `'a'` sorts before
`'a'` followed by a tab, the other way round from code points. SQLite and DuckDB need none of
this: their `CHAR(n)` is unpadded text.

For a substring search that a `pg_trgm` index can answer, write `LIKE '%needle%'`, or in
LINQ `EF.Functions.Like(c.Name, "%" + needle + "%")`. EF Core's `Contains` reaches
PostgreSQL as `POSITION(needle IN s) > 0`, which gives the same answer but that no index
serves. Escape any `%`, `_` or escape character in the needle yourself, and name the escape
with `ESCAPE`. SQLite is never sent a `LIKE`, because its `LIKE` ignores ASCII case, so
`Contains` is the better choice there.

**Functions each preset sends.** Every preset sends the functions that SQL engines spell
and answer the same way, listed in `AdoCapabilities.ScalarFunctions`. The SQLite, DuckDB
and PostgreSQL presets also send the functions below. Each was run in all three
databases and compared with Chalk's own answers at its edges, and the conformance kit
asks each one again of your database.

| Function | SQLite | DuckDB | PostgreSQL |
|---|---|---|---|
| `LTRIM`, `RTRIM` | sent | sent | sent |
| `POSITION`, `REPLACE` | sent; `POSITION` as `INSTR` | sent | sent |
| `STARTS_WITH`, `ENDS_WITH` | sent as `GLOB`, or a range | sent | sent as `LIKE … ESCAPE '!'` |
| `POWER`, and `SQRT` | kept: NULL where Chalk gives NaN | sent | kept: an error for `POWER(0, -1)` |
| `EXP` | sent | sent | kept: an error on overflow |
| `LN`, `LOG10`, `SIGN` | kept | kept | kept |
| `BITAND`, `BITOR`, `BITNOT` | sent as `&`, `\|`, `~` | sent as `&`, `\|`, `~` | sent as `&`, `\|`, `~` |
| `BITXOR` | kept: SQLite has none | sent as `XOR` | sent as `#` |

"Kept" means Chalk evaluates the function on the rows the database returns. `LN` and
`LOG10` of 0 are an error or NULL in all three, where Chalk answers minus infinity.

The four string searches are sent only where the profile says the database compares code
points as Chalk does, which is the condition for `LIKE` too. So EF Core's `Contains`,
`StartsWith`, `EndsWith`, `IndexOf`, `Replace`, `TrimStart` and `TrimEnd`, and
HotChocolate's `contains`, `startsWith` and `endsWith` filters, run in the database.

`StartsWith("Al")` reaches SQLite as `GLOB 'Al*'`, which matches case exactly, where
SQLite's `LIKE` does not. SQLite answers it from an index on the column. A prefix that is a
parameter, as EF Core makes a captured variable, reaches SQLite as a range instead:
`s >= ? AND s < ? || CAST(X'FF' AS VARCHAR)`. UTF-8 never uses the byte `FF`: every
character's encoding begins with a byte from `00` to `F4`. So every string that starts
with the prefix sorts below the bound, and the range is exact for UTF-8 text. SQLite
answers it from the index too, where it would read the whole table for a `GLOB` over a
computed pattern. Text that is not UTF-8, with the byte `FF` right after the prefix, is
the one thing the range misses and `GLOB` would match.

PostgreSQL answers `LIKE 'Al%'` from an index only if the index uses the `C` collation or
`text_pattern_ops`. Without one, PostgreSQL still does the filtering, by reading the
table. A parameter's `%`, `_`, `*`, `?` and `[` are escaped in the SQL, so they match
themselves.

**Nothing is pushed unless it is declared.** If you have only pointed Chalk at a source,
nobody has checked what it can do. So the safe reading of a descriptor that says nothing
is "just scan it". Two settings are worth knowing about:

- `.RowCounts(RowCountMode.Exact)` runs `COUNT(*)` on each table at build time. It is
  off by default, because it costs time, and the planner's estimates work without it.
- `.Options(new SourceOptions { QueryTimeout = … })` limits how long one query may wait on the
  database, by ChalkQL's own clock. Time the rows spend with ChalkQL and with you doesn't count, so
  reading slowly isn't reported as a slow database; to limit a whole statement, cancel it.
  A host can override it per source with `ExecutionOptions.SourceOptions`, without
  rebuilding a source it did not write. Left unset, the default, ChalkQL sets no time limit of its
  own and leaves it to the connection: see [Connection pools and time limits](#connection-pools-and-time-limits).

Every failure names where it came from:

- A provider exception becomes a `SourceExecutionException` that names the source and
  the query.
- A source that runs too long causes a `SourceTimeoutException` that names the time
  limit, and says which one stopped it: ChalkQL's `QueryTimeout`, or the connection's own.
- A column whose provider type does not match the catalog causes a
  `SourceContractException` that names both types.

Cancelling a query calls `DbCommand.Cancel` on the driver.

### A query in the database's own SQL

Register a query as a table when ChalkQL's SQL can't say what the database's can, or when the
database answers it faster:

```csharp
var source = new AdoSourceBuilder("sales", NpgsqlFactory.Instance, connectionString, "public")
    .Dialect(DialectProfiles.PostgreSql)
    .Capabilities(AdoCapabilities.For(DialectProfiles.PostgreSql))
    .DiscoverTables()
    .AddNativeQuery("latest_price", """
        SELECT DISTINCT ON (symbol) symbol, price, traded_at
        FROM trades
        ORDER BY symbol, traded_at DESC
        """,
        table => table.UniqueKey("symbol").RowCount(5_000))
    .Build();
```

```sql
SELECT p.symbol, p.price, h.qty
FROM latest_price p JOIN holdings h ON h.symbol = p.symbol
WHERE p.price > 100
```

ChalkQL sends your text as it is, in brackets, and puts filters, joins and limits on top. It works in
statements, views and policies wherever a table does.

- **Write the text in your code.** Never build it from a caller's input. Keep secrets out of it: it
  shows in the plan, and in the error when the database refuses a statement.
- **Write one query.** `SHOW`, `CALL`, `EXEC` and a change to data are refused where the database
  won't take them in brackets. Declare each value it takes, as below: any other marker is refused.
- **Give every column a name and a certain type.** `Build()` asks the database for them without
  reading a row, and refuses what it can't be sure of. Cast a computed `numeric`:
  `CAST(price * qty AS DECIMAL(18, 2))`. A refresh asks again.
- **Or give the columns yourself**, with `AddNativeQuery(name, sql, columns)`. Then nothing is asked,
  so a mistake shows when a statement first reads the query. SQLite needs this for a computed
  column and for a decimal, and so does ODBC for a decimal. On MySQL, use it for a slow query that
  holds a `LIMIT` or an aggregate: MySQL runs those to describe them.
- **Say how many rows it returns, and its keys.** ChalkQL never counts it. Without a number, joins
  to it are planned on a guess.
- **Expect the database's rules inside it.** Its comparisons, rounding and time zone apply there, and
  ChalkQL's outside. An `ORDER BY` inside it chooses rows for its own `LIMIT`; order the result in
  the statement.
- **Check that a filter reaches an index.** The database decides whether to move a filter inside your
  query. PostgreSQL does for a plain query, and for `GROUP BY`, `DISTINCT ON` or a window's
  `PARTITION BY` when the filter is on their columns, but not past a `LIMIT`.

**Pass it values** where a filter on top comes too late, as before a `LIMIT` or inside a total. Name each one
in the text and declare it:

```csharp
.AddNativeQuery("latest_price", """
    SELECT DISTINCT ON (symbol) symbol, price, traded_at
    FROM trades
    WHERE traded_at < @until
    ORDER BY symbol, traded_at DESC
    """,
    table => table.Parameter("until", ChalkType.Timestamp()).UniqueKey("symbol"))
```

```sql
SELECT p.symbol, p.price
FROM latest_price(@close) p JOIN holdings h ON h.symbol = p.symbol
```

A query with a parameter is read as a call, with its arguments in the order you declare them. An argument is a
constant, a parameter of the statement or an expression over them, and not a column: the query is sent
once. ADO.NET's `GetSchema` doesn't list it, since it can't be read by its name alone.

- **Take the caller's own values from the context**, with `Context` for one value and `ContextList` for a
  list. A statement can't choose or change these:

  ```csharp
  .AddNativeQuery("desk_total", """
      SELECT CAST(SUM(qty) AS BIGINT) AS total
      FROM trades
      WHERE desk IN (@ctx.desks)
      """,
      table => table.ContextList("desks", ChalkType.String()).Public())
  ```

- **Bind the context in each request that reads it.** Without the value, the statement is refused, and never
  run unfiltered. A tenancy policy binds names of its own; add yours with
  `TenancyPrincipal.CustomLists` and `CustomScalars`.
- **Write a list in brackets**, as in `IN (@ctx.desks)`. An empty one matches nothing, in `NOT IN` too. One
  longer than the source's `MaxInList` is refused.
- **Values are bound, never written into the text.** Still, don't let an argument name a file or a table, as
  in DuckDB's `read_csv(@path)`: the caller chooses it.
- **An `@name` you don't declare is the database's own**, such as a MySQL variable. An undeclared `@ctx.name`
  is refused.

**Give it a policy of its own.** The policies on the tables it reads don't reach it. In an engine that has
any policy, a native query without one is refused with `MissingEntitlement`. Attach one by name, as to a
table: a tenancy policy needs the query to return the tenant's column, or a foreign key that leads to
it. Or call `Public()` to let every caller read all it returns, also where the policy says `Unrestricted()`.
A query that filters on `@ctx` itself needs one of the two as well: ChalkQL doesn't read your text to see
whether it filters.

```csharp
.AddNativeQuery("trading_days", "SELECT DISTINCT day FROM trades", table => table.Public())
```

Prefer a view in the database when you can create one. `DiscoverTables()` finds it, and its owner can
change it without a release of your application.

### Connection pools and time limits

Give each time limit one job:

- **The deadline of a request is your own token.** Pass a `CancellationToken` that cancels after,
  say, 5 s to `ExecuteAsync`, or set `ChalkCommand.CommandTimeout` through ADO.NET or EF Core.
  ChalkQL cancels the database's work with it, through the driver. You know it fired because your
  token is cancelled: an `OperationCanceledException`.
- **The connection's limits are a longer backstop**, set out of band where you configure the
  connection pool: they stop a statement that escapes the deadline, as when a client dies or a cancel
  never arrives.
- **ChalkQL's `QueryTimeout` stays unset** and leaves the limit to the connection. Left unset, ChalkQL
  sets no `CommandTimeout` on its commands, so the driver's own applies as your connection string sets
  it, and runs no clock of its own. Set it only to give ChalkQL a limit of its own.

ChalkQL opens a connection for each query it sends and disposes it when the read ends, so your pool
hands the connection out again, reset. A setting made on an open connection doesn't survive that.
Measured on Npgsql 10.0.1 and PostgreSQL 16, with a pool of one connection so that a reuse meets the
same server process:

| How PostgreSQL's `statement_timeout` is set | After the connection is reused |
|---|---|
| `SET statement_timeout = '30s'` on an open connection | Gone |
| `NpgsqlDataSourceBuilder.UsePhysicalConnectionInitializer` | Gone: set on the first open only |
| `Options=-c statement_timeout=30s` in the connection string | Kept |
| `ALTER ROLE … SET statement_timeout = '30s'` on the server | Kept: a server default (not measured) |

So, per database:

- **PostgreSQL**: `Options=-c statement_timeout=30s` in the connection string, or a default on the role
  or the database. Npgsql's `Command Timeout` is the driver's own.
- **MySQL**: MySqlConnector's `Default Command Timeout` in the connection string, which cancels the
  statement on the server when it expires, or a server default for `max_execution_time`. MySqlConnector
  resets a pooled connection by default (`Connection Reset=true`), so a `SET SESSION` shouldn't be
  expected to last.
- **DuckDB**: your token, or DuckDB.NET's `CommandTimeout`.

When the connection's limit stops a query, the `SourceTimeoutException`'s `Limit` is
`SourceTimeLimit.Connection`. ChalkQL recognises it by its code, not its message, which a server's
language would change: a `TimeoutException` inside it, as Npgsql's command timeout has, or PostgreSQL's
SQLSTATE 57014. A driver whose timeouts carry neither is told so by the code that references it, as an
EF Core provider package does; MySqlConnector's carry only its own error codes:

```csharp
var source = new AdoSourceBuilder("sales", MySqlConnectorFactory.Instance, connectionString, "sales")
    .Provider(new AdoProviderTraits
    {
        IsTimeout = e => e is MySqlException
        {
            ErrorCode: MySqlErrorCode.CommandTimeoutExpired or MySqlErrorCode.QueryTimeout,
        },
    })
    // …
```

`CommandTimeoutExpired` is the driver's own command timeout, and `QueryTimeout` (3024) is the server's
`max_execution_time`. Measured on MySQL 8.4 with MySqlConnector 3.0.0. Without this, such a timeout is a
`SourceExecutionException` with the driver's exception inside.

A query also waits for the pool when it has no connection free. With a `QueryTimeout` set, that wait is
time spent on the database, and a `SourceTimeoutException` says it ran out while opening a connection
(`WhileOpening`). Keep a source's `MaxConcurrentQueries` within its pool's size: one statement can have
several of its queries in flight at once.

### A provider's own parameter types

ChalkQL binds each parameter with the `DbType` its type names. Where a provider needs its own type
to keep a value exact, set it in `ConfigureParameter`, which runs after ChalkQL binds each parameter.
ODP.NET binds a `double` as an Oracle NUMBER of 15 significant digits, so `0.1 + 0.2` reaches Oracle
as 0.3; its `BinaryDouble` keeps the value exact:

```csharp
var source = new AdoSourceBuilder("sales", OracleClientFactory.Instance, connectionString, "sales")
    .Provider(new AdoProviderTraits
    {
        ConfigureParameter = (parameter, type) =>
        {
            if (type.Kind == TypeKind.Fp64)
            {
                ((OracleParameter)parameter).OracleDbType = OracleDbType.BinaryDouble;
            }
        },
    })
    // …
```

A provider that refuses a value or a `DbType` outright gets the classic one that means the same,
with nothing declared: ODP.NET refuses a `DateOnly`, a `TimeOnly`, an `sbyte` and
`DbType.DateTime2`, and is bound a `DateTime`, a `TimeSpan`, a `short` and `DbType.DateTime`.

### ODBC

`Chalk.Sources.Odbc` reads a database through its ODBC driver. Prefer the database's own ADO.NET
provider where it has one; it is faster. Name the driver, the dialect and the schema:

```csharp
var source = OdbcSources.Builder("sales", "Driver={PostgreSQL};Servername=…;Database=sales", DialectProfiles.PostgreSql)
    .DiscoverTables("public")
    .Build();
```

- **Keep the session in UTC.** ODBC gives a zoned timestamp without its zone. `Build()` checks, and
  refuses a session in another zone. For PostgreSQL, add `ConnSettings={SET TIME ZONE 'UTC'}`. For
  DuckDB, start the process with `TZ=UTC`: its driver uses the machine's zone, not the session's.
- **Set time limits on the connection or the pool, as elsewhere.** ChalkQL turns off the provider's own
  30 seconds, which PostgreSQL's driver would otherwise set over the server's `statement_timeout`.
- **Read a large PostgreSQL result in parts.** Add `UseDeclareFetch=1;Fetch=10000`. Without it,
  PostgreSQL's driver holds the whole result in memory before the first row. Keep it to the source that
  needs it: `statement_timeout` then limits each part and not the query, so set `QueryTimeout` too;
  PostgreSQL plans nothing in parallel; and a transaction stays open while you read.
- **Build it yourself for now.** `Chalk.Sources.Odbc` isn't on NuGet yet: reference the project in
  `dotnet/src/Chalk.Sources.Odbc`.
- **Install the driver, and unixODBC on Linux and macOS.** The project has neither.

ODBC's own types drop part of some values: a timestamp parameter keeps only milliseconds. The package
writes each parameter's type into the SQL instead, `CAST(? AS TIMESTAMP)`, and sends its value as text.
Tested with PostgreSQL's and DuckDB's drivers. In another dialect, a type that database doesn't have
fails the statement.

### DuckDB — the same source, without the per-row cost

`Chalk.Sources.DuckDb` is `Chalk.Sources.Ado` with a different reader underneath.
Discovery, capabilities, pushdown and the dialect profile are all the same. What changes
is how rows arrive. A `DbDataReader` hands them over one cell at a time. This reader
copies DuckDB's *data chunks* straight into the execution's memory arena:

```csharp
var warehouse = DuckDbSources.AddDuckDbSource("warehouse", "DataSource=warehouse.duckdb")
    .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
    .RowCounts(AdoSourceBuilder.RowCountMode.Exact)
    .DiscoverTables()
    .Build();
```

A fetched row then costs **nothing** on the managed heap, text included. Measured on a
scan of two text columns, a fetched row cost 0.012 bytes, against 3 288 for the same
query through the provider's own reader.

The native reader does not copy some result column types, such as `LIST`, `STRUCT` and
`ENUM`. A query with such a column goes back to the `DbDataReader` path before the first
chunk arrives. `Stats.SourcePaths` tells you which reader ran.

A host that already registers DuckDB through `AdoSourceBuilder` can add the reader with
`.UseNativeReader()`. A host that uses neither `DuckDbSources` nor `.UseNativeReader()`
keeps the `DbDataReader` path it has today, and must set the type of two kinds of parameter.
DuckDB.NET sends a `decimal` and a `DateTime` as text for the `DbType` that names them. DuckDB
then refuses `price * @x`, and finds no row where `price + @x = 0.30` though there is one.
DuckDB.NET also throws for a `TimeSpan` below zero, so that one goes as text, which the SQL casts.
`Chalk.Sources.DuckDb` does all three for you:

```csharp
.Provider(new AdoProviderTraits
{
    ConfigureParameter = (parameter, type) =>
    {
        if (parameter.Value is decimal)
        {
            parameter.DbType = DbType.Currency;
        }
        else if (parameter.Value is DateTime)
        {
            parameter.DbType = DbType.DateTime;
        }
        else if (parameter.Value is TimeSpan span && span < TimeSpan.Zero)
        {
            // A span can be negative: end - start, or two hours back. DuckDB.NET cannot send one.
            parameter.DbType = DbType.String;
            parameter.Value = string.Create(
                CultureInfo.InvariantCulture, $"{span.Ticks / TimeSpan.TicksPerMicrosecond} microseconds");
        }
    },
})
```

The extension point is public. `IRemoteFetch` is what a driver implements if it can hand
over whole columns. A fetch that builds its own `DbCommand` binds its parameters through
`AdoParameters`. That gives the same names, and the same `DbType` for each Chalk type,
as the default reader binds, so two readers never disagree about what a parameter means.

`.UseArrowReader()` picks a second native reader instead: DuckDB's own export from
chunks to Arrow. It reads every type DuckDB can export, and it is faster on a plain
scan. It is not the default, because its batch is always DuckDB's own 2 048-row chunk,
whatever batch size you asked for.

**You choose the native library.** `Chalk.Sources.DuckDb` references `DuckDB.NET.Data`,
not `DuckDB.NET.Data.Full`. The `.Full` suffix only adds the bundled `libduckdb`
binaries, and a library package should not choose your platform's native code for you.
Add `DuckDB.NET.Bindings.Full` yourself, or your own build of the same DuckDB release.
**Keep the versions matched**, because both packages carry the same
`DuckDB.NET.Data.dll`.

### Writing your own

Implement `ISourceRuntime`. The minimum is two methods: `DescribeSchema()` for the
catalog, and `ScanAsync` for the rows. That is enough to be queried, because the engine
can do every filter, join and aggregate itself.

From there you can add more:

- `IndexLookupAsync` lets a declared index answer a point or range lookup.
- `ExecuteQueryAsync` lets Chalk push a whole subtree of the plan to the source. A
  source that speaks SQL reads `RemoteQueryRequest.QueryText`. A source that speaks
  Chalk's IR reads `RemoteQueryRequest.PushedPlan` and ignores the text, which will be
  empty.

`ScanAsync` is required even for a source that can do everything else. Every other path
is checked against it.

### Running the conformance kit

A descriptor is a set of claims, and the planner acts on them. A claim that is not true
gives a **wrong answer**, not an error. `Chalk.Sources.Conformance` is how you find out
before your users do:

```csharp
var report = await SourceConformance.RunAsync(source, new ConformanceOptions
{
    Seed = async (seed, ct) => { /* create seed.CreateTable, run seed.Inserts */ },
});

Console.WriteLine(report);          // every finding as "declared X, observed Y"
Assert.True(report.Passed);         // or SourceConformance.VerifyAsync, which throws
```

The kit asks your source each question twice: once through the pushed path, and once by
working out the answer itself from your `ScanAsync`. Then it compares the two. It also:

- runs every capability you declared, both on and off;
- probes the dialect: string collation, accent ordering, `LIKE` case and escapes, where
  NULLs sort, whether `BETWEEN` includes its ends, empty string versus NULL, integer
  division and modulus of negative numbers, and decimal and timestamp precision;
- asks each function your source declares beyond the shared list where databases were
  found to differ: `POSITION`, `REPLACE`, `STARTS_WITH` and `ENDS_WITH`, the one-sided
  trims, `POWER` and `EXP`. It writes each the way the planner writes it for your dialect;
- when the profile says its collation is binary, or says `EqualityMatchesCodePoints`, checks
  that strings differing only in case, in how an accent is encoded, or in a trailing space
  compare and group as different. Many collations called binary ignore trailing spaces, such
  as MySQL's `utf8mb4_bin`; its `utf8mb4_0900_bin` does not;
- when the profile says `BinaryFunctionsCountBytes`, checks that the functions you declared
  work in bytes, so that `OCTET_LENGTH(X'ABCDEF')` is 3. It also checks that the database
  compares two binary values as ChalkQL does: byte by byte from the left, each byte a number
  from 0 to 255. So `X'7F'` comes before `X'80'`, and `X'AB'` before `X'AB00'`;
- checks that each unique key you declared really is unique.

It needs no planner and no sidecar.

If the kit's schema already exists, point it at your own tables with
`ConformanceOptions.Table`, instead of seeding.

The reports for the in-box source are checked in at `corpus/conformance/`, one for each
dialect. So if a probe starts to observe something different, it shows up as a changed
line, not as a test that quietly passes. Running the kit against SQLite found that
SQLite's `LIKE` ignores ASCII case, even though its `=` is binary and so case-sensitive.
So the in-box preset no longer claims the `LIKE` shapes for SQLite.

## Federation

The sources you give an engine are the schemas of one catalog, and a query may name as many
of them as it likes. `main.customers JOIN warehouse.orders JOIN metrics.bars` is one statement, one
plan and one result. Nothing in the query says where each table's rows live.

```csharp
await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
{
    ContextId = "app",
    Sources = [poco, warehouse, metrics],   // the first is the default schema
    Planner = planner,
});
```

### Four strategies, and cost chooses

A join between tables in two different sources can run in four ways. The planner lists
the ways the policy allows, and compares their costs:

| Strategy | What it does | When it wins |
|---|---|---|
| **Local** | Fetch both sides and join them here. | Both sides are small, or nothing better is possible. This fallback always exists. |
| **Lookup** | Stream the driving side. For each batch, ask the other source once, for that batch's distinct keys. | A small side against a large remote table. |
| **Broadcast** | Send the small side's rows inside the other source's query, and let that source do the join. | The same case, in one call, when the source accepts a `VALUES` relation and the keys would otherwise need several calls. |
| **Adaptive** | Plan both, and choose when the query runs, from how many distinct keys the small side *actually* has. | Whenever the small side's size is a guess — which is most of the time. That is why this is the default. |

The counters tell you what happened: `RemoteCalls`, `RowsFetched`, and
`Stats.AdaptiveDecisions`, which records the branch each adaptive join took and the key
count it decided on. The plan itself never tells you. Both branches are in it, and its
*digest* (the hash that identifies a plan) covers both. So the same statement has the
same digest, whatever the data turned out to be.

### The policy is yours

The shipped default prefers a lookup or a broadcast when one side is small compared with
the other. You can replace it without forking anything. Implement
`ICrossSourceJoinPolicy` and return a descriptor:

```csharp
public sealed class NeverLookIntoTheWarehouse : ICrossSourceJoinPolicy
{
    public CrossSourceJoinPolicy Build(CatalogContext catalog) => new()
    {
        LocalJoinMaxRows = 5_000_000,     // fail rather than fetch more than this
        Pairs =
        [
            new SourcePairRule
            {
                RightSource = "warehouse",
                Allowed = [JoinStrategy.Local],
            },
        ],
    };
}
```

Chalk calls it when the engine is created, and again on every catalog refresh, and
passes it the catalog it is about to describe. One statement can override it with
`PrepareOptions.JoinPolicy`, which is merged over the catalog's policy field by field.
That is how you forbid a strategy for one report without changing anything else.
A rule that names a source the engine doesn't have is refused, in either place: it would
do nothing, and the keys it was meant to hold back would be sent.

`LocalJoinMaxRows` is a guardrail, checked at planning. It is the most rows one join made in
ChalkQL may fetch from any one database. A plan that would fetch more fails **at planning**,
naming the join, the database and the estimate. That is better than running for a minute and
then answering.

- **Each database is counted by itself.** Under a limit of a million, a join of two databases
  may fetch a million rows from each. A database the join reads twice is counted for both reads.
- **What counts is the rows fetched**, before ChalkQL filters, groups or unites them.
- **A source in memory is never counted**, since nothing is fetched from it.

A statement can be allowed more, or less, than the engine. So one engine serves people who
wait and reports that run at night:

```csharp
var report = await engine.PrepareAsync(sql, new PrepareOptions
{
    JoinPolicy = new CrossSourceJoinPolicy { LocalJoinMaxRows = 50_000_000 },
});
```

The limit is compared with an **estimate**. A database source that isn't told to count its
tables doesn't know their sizes, and each is then taken to have `UnknownRowCountAssumption`
rows, a million unless you say. Have it count them (`.RowCounts(RowCountMode.Exact)`) to let
small ones through and hold large ones back. A lookup join isn't limited: it asks for the rows
its keys match, however many they turn out to be.

An adaptive join can turn to fetching the other table whole while it runs. Where that would
be more than the limit allows, it isn't used, and a lookup join takes its place. If the keys
turn out to be many, that is many calls to the database, never the whole table in one.

### Several catalogs: sources that must not hear of each other

A source keeps the queries it receives: in its statement log, its slow-query log, its
audit trail. In one catalog ChalkQL uses that. It sends one source's keys to another, to look
up only the rows that match, and it applies a policy's condition on one table to the table it
is joined to. So whoever runs a source can read values that came from another, or learn which
groups the *principal* (the user a query runs for) belongs to.

Where that isn't allowed, give the engine a list of catalogs in place of `Sources`:

```csharp
await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
{
    ContextId = "regions",
    Catalogs =
    [
        new ChalkCatalog("eu", [euOrders, euCustomers]),
        new ChalkCatalog("us", [usOrders]),
    ],
    Planner = planner,
});

var prepared = await engine.PrepareAsync(
    "SELECT o.region, SUM(o.amount) FROM eu.eu_orders.orders o JOIN us_orders.budgets b ON b.region = o.region GROUP BY o.region");
```

**What a catalog is asked depends on the statement and on that catalog, and on nothing in any
other.** There is no setting that makes an exception.

| | Within a catalog | Between catalogs |
|---|---|---|
| Keys found in one table, to look up in another | Sent | Never sent |
| A policy's condition on one table, applied to the table it is joined to | Sent | Never sent |
| A condition the statement writes on a table | Sent | Sent to that table's catalog |
| A condition that follows from the statement alone: `a.k = b.k AND b.k = 5` gives `a.k = 5` | Sent | Sent |
| Row counts, unique keys and sort order | Choose any query | Choose only how ChalkQL joins the results |

Each catalog's part of a statement is planned with every other catalog out of sight, and ChalkQL
joins what comes back. A statement that reads one catalog is planned as it always was, and an
engine made with `Sources` has one catalog and is not changed by any of this.

**Names.** Every source has a name of its own across the whole engine, so `us_orders.budgets` is
always enough. A statement may write the catalog first: `us.us_orders.budgets`. ADO.NET's
`GetSchema` gives each table's as `TABLE_CATALOG`, and the entitlements report, the audit and
`ExplainAsync` give it as `Catalog`. An engine is refused when two catalogs share a name, when a
source is in two of them, or when a catalog has the name of a source.

**What it costs.** A join between two catalogs can't look up only the rows it needs, so it reads
each side whole, after the conditions the statement writes on it. A hundred orders joined to a
million customers reads a million customers. So:

- write a condition on the large table where there is one;
- keep tables that belong together in one catalog;
- set `LocalJoinMaxRows`, to have such a join refused when it is prepared, not found out while it runs.
  It holds each database to the limit by itself, between catalogs as within one;
- or carry the keys yourself: run the first query, and pass its keys to the second as a parameter.
  They then cross in your own code, where a reviewer can see it.

**Policies.** Each table's policy reads its own catalog. A policy, a path or an association that names
another catalog's table is refused when the engine is created. Compile a tenancy policy for each
catalog over that catalog's own sources, bind the caller to each, and put the results together:

```csharp
var caller = RequestContext.ForCatalogs(new Dictionary<string, RequestContext>
{
    ["eu"] = euEntitlements.Bind(principalInEurope),
    ["us"] = usEntitlements.Bind(principalInAmerica),
});
```

A value given for one catalog is never read by another's policy, even where both use the same name
for it. A value bound without a catalog, as in any other context, is read by every policy that names it.

**What is refused.** Between catalogs, a `SourcePairRule` that asks for a lookup or a broadcast is
refused, since it could only be ignored. So is a call of a native query with arguments in a statement
over several. The SQL Server protocol endpoint serves an engine with one catalog.

**A view over several catalogs** keeps what it read of each, and asks again only the one whose tables a
refresh names. With `ViewMaintenance.Incremental` an update computes only what changed. Within one
catalog such a view may find a change's matches by looking them up in a table's index; between two it
never does, and holds in memory the rows it joins of both sides instead. Every catalog's part is still
followed at each update, whatever the other's rows, so what one is asked says nothing of another. If a
catalog fails, the update fails, and the view keeps the rows it had. The next update asks again for what
was read in the one that failed.

**What isn't hidden:**

- **The principal, from the table's own database.** A policy's row filter, and the tenants it names, are
  part of the query that source is sent (see [Entitlements](#entitlements--row-and-column-disclosure)).
- **A failure.** Catalogs are asked one after another, in the order the statement names them, and a
  statement ends at the first that fails. A catalog can tell from not being asked that another failed, and
  nothing more.
- **The moment.** When one catalog's sizes change enough, the whole statement is planned again, and
  another may see its own query change then. What the query says still depends on that catalog alone.
- **A search you end early.** A [planning budget](#planning-on-a-budget) or a stop governs only the search
  for how the catalogs' rows are joined. What each is asked is always planned in full first, so it never
  turns on how long another took. A cancelled call ends planning at any point.

Two engines are still the stronger proof. They can have separate processes, credentials and logs. Use
them where an auditor must be shown that no path exists, rather than that a rule holds.

### Partitioned tables

A table's rows may live in several places. Declare where, and a scan becomes the union
of just the partitions that could hold a matching row:

```csharp
new TableDescriptor
{
    Name = "usd_rates", Columns = columns, RowCount = -1,
    Partitioning = new PartitioningDescriptor
    {
        PartitionColumn = 0,                       // `currency`
        Partitions =
        [
            new() { Schema = "eu", Table = "rates_eur", Value = "EUR", HasValue = true },
            new() { Schema = "jp", Table = "rates_jpy", Value = "JPY", HasValue = true },
        ],
    },
}
```

`WHERE currency = 'EUR'` reads one partition. A query that names neither currency reads
both, at the same time. `ExecutionOptions.MaxRemoteConcurrency` limits how many fetches
run at once overall, and each source's `SourceOptions.MaxConcurrentQueries` limits them
for that source. The union promises no order, so ask for one if you need one.

### Letting a source do the truncating

A source that applies a `LIMIT` itself sends back only the rows you asked for. Every SQL
text in this section is what the source was actually sent, copied from the test that
reads it off the connection.

**Enabling it.** `AdoCapabilities.For(profile)` works out, from a source's dialect
profile, what the source may be asked to do. `SupportsSort`, `SupportsLimit` and
`SupportsOffset` are among what it turns on. The two are separate on purpose: the
*profile* says how to write SQL for this source, and the *capabilities* say what it may
be asked to do. A source built with `SourceCapabilities.None` is only ever scanned.

```csharp
var duck = DuckDbSources.AddDuckDbSource("duck", "DataSource=orders.duckdb")
    .Capabilities(AdoCapabilities.For(DialectProfiles.DuckDb))
    .DiscoverTables()
    .Build();
```

**A literal limit travels.** The source cuts the result short, and twenty-five rows
cross the boundary instead of every open order:

```sql
SELECT id, total FROM duck.orders WHERE status = 'open' ORDER BY id DESC LIMIT 25
-- SELECT "id", "total" FROM "orders" WHERE "status" = 'open'
--   ORDER BY "id" DESC NULLS FIRST LIMIT 25
```

**A parameter limit travels too, written in at each execution.** Prepare once, then
execute with one page size, and again with another. The text the source is sent carries
each execution's own number. The statement's other parameters are still bound by the
provider (`$p0` here, because that is how this dialect writes a placeholder).

```sql
SELECT id, total FROM duck.orders WHERE status = ? ORDER BY id DESC LIMIT ?
-- executed with ("open", 25):
-- SELECT "id", "total" FROM "orders" WHERE "status" = $p0
--   ORDER BY "id" DESC NULLS FIRST LIMIT 25
-- executed with ("open", 100):
-- SELECT "id", "total" FROM "orders" WHERE "status" = $p0
--   ORDER BY "id" DESC NULLS FIRST LIMIT 100
```

The number written into the text is always the value bound at execution. It is never
something the planner was told beforehand: a value hint changes a cost estimate, and is
not a value.

**Every branch gets it.** Over a `UNION ALL` or a partitioned table, the limit is copied
into each branch and written into each branch's own query. The local top-N step above
them (the one that keeps the first N rows in order) still decides the answer, so each
source only has to offer its first few candidates:

```sql
SELECT region, id FROM books.all_orders ORDER BY id LIMIT ?
-- executed with (4):
-- SELECT "region", "id" FROM "orders_north" ORDER BY "id" LIMIT 4
-- SELECT "region", "id" FROM "orders_south" ORDER BY "id" LIMIT 4
```

A limit with an `OFFSET` beside it is not copied. A branch's share would be
`offset + fetch`, which is an expression rather than a number, so the limit stays where
the statement put it.

**When it stays local.** A host can register a narrower descriptor than the derived one,
for a source it would rather not have sort or truncate for it. Over a source whose
capabilities say `SupportsLimit = false`, the same statement sends the query without a
limit. The local fetch stops pulling rows once it has enough:

```sql
SELECT id, total FROM duck.orders WHERE status = ? ORDER BY id DESC LIMIT ?
-- SELECT "id", "total" FROM "orders" WHERE "status" = $p0
```

The answer is the same, but the cost is not. Every matching row crosses the boundary,
and the ordering is done here. Know that price before you turn a capability off.

### Cancellation, failure, and what a result means

- **Cancellation reaches the fetches.** Each execution has one linked cancellation
  token. When the caller cancels, every fetch in flight is cancelled, and the enumerator
  finishes within `ExecutionOptions.CancellationGracePeriod` (five seconds by default).
  A fetch that has not stopped by then is abandoned, and the log names the source that
  would not stop.
- **A failure names its source, and is never partial.** The first source to fail cancels
  the others. The enumerator throws once, with a `SourceExecutionException` naming the
  source, and **nothing is yielded after the fault**. A query that fails produced no
  rows, not some of them.
- **Tell a cancel from a timeout.** Expect `OperationCanceledException` when you
  cancel, whatever the provider reports. Catch `SourceTimeoutException` for a timeout,
  and read its `Limit`: `QueryTimeout` is ChalkQL's, `Connection` the driver's or the
  database's. See [Connection pools and time limits](#connection-pools-and-time-limits).
- **There is no snapshot across sources, and Chalk does not pretend there is.** A
  federated result shows each source as it was at the moment it was read.
  `Stats.SourceFetches` records that moment for each source: the first fetch, the last,
  and the rows. A host that needs consistency across sources can see exactly what it did
  not get. Providing that consistency is a stated non-goal.

## Parameters

There are three styles of parameter, and one statement uses only one of them:

| Style | Example | Bound with |
|---|---|---|
| Positional | `WHERE symbol = ?` | `IReadOnlyList<object?>` |
| Ordinal | `WHERE ts >= $1 AND ts < $1 + …` | `IReadOnlyList<object?>`, `$1` may recur |
| Named | `WHERE symbol = @symbol` | dictionary, anonymous object or POCO |

Say a parameter always comes after `IN` or `NOT IN`, and you bind a non-string
enumerable to it. It then expands into an `IN (?, ?, …)` list, as in Dapper. An empty
list gives no rows for `IN`, and all rows for `NOT IN`. One value is a list of it.

A list may also be tested by `IS NULL` or `IS NOT NULL`, to leave a filter out when there is
no list:

```sql
WHERE @ids IS NULL OR id IN @ids
```

Bind NULL for no list. An empty list is still a list, and finds nothing. NULL has a plan of its
own, so the test costs a list nothing: `id IN @ids` still seeks an index. The same parameter
cannot be a list in one place and one value in another, as in `id IN @ids OR ref = @ids`.

Hint a list at prepare to plan it once for every length:

```csharp
var query = await engine.PrepareAsync(
    "SELECT symbol, ts, close FROM bars WHERE symbol IN @symbols",
    new { symbols = new[] { "BTCUSDT", "ETHUSDT", "SOLUSDT" } });
```

Hint a list of a typical length: the plan is chosen for the rows it would find. Lists of
other lengths then run that plan. A length is still planned for itself where the list is
empty, is longer than a database takes (`SourceCapabilities.MaxInList`), or is compared
inside a join's own condition.

Without a hint, each length under 20 is planned when it is first bound, and a longer list
shares a plan with those within ten times its length: 20 to 199 elements, 200 to 1,999, and
so on. An entitled statement's plan is checked against its policy at each length, hinted or
not.

A list written out as a `VALUES` table is the same list: `x = ANY (VALUES (@a), (@b))` and
`x IN (VALUES (@a), (@b))` are planned as `x IN (@a, @b)`, and `x <> ALL (VALUES …)` as
`x NOT IN (…)`. Any other comparison over such a list is the comparison with each value,
`OR`ed under `ANY` and `AND`ed under `ALL`, where the value compared is a column, a literal
or a parameter. Each parameter then takes the type of the value it is compared with, and
the comparison is sent to a database as an `IN` list is.

### What a value binds to

A parameter's type comes from the statement: the column it is compared with, or the
function it is passed to. Beside an interval, it is the date or timestamp its arithmetic
is compared with: in `ts >= ? - INTERVAL '60' SECOND` the parameter is `ts`'s type. With
nothing to compare with, as in `SELECT ? - INTERVAL '1' HOUR`, it could as well be an
interval, and is typed as one. Or you declare it, in `PrepareOptions.ParameterTypes`, one
type for each parameter, in order: `@name` parameters in the order they first appear, `$n`
ones by number, as `PreparedQuery.Parameters` lists them. A parameter written twice is
declared once, and a list after `IN` is declared by its element type, which holds for
every element, however many you bind. Any other count is refused when the statement is
prepared. A declared type holds when the statement is checked, over whatever
the statement would give it. A declared type's nullability holds too, except for the NULL
that stands for an empty list, so an empty list still gives no rows for `IN`. A row count
in `LIMIT` or `OFFSET` keeps the type it has always had, and must be declared an integer
type.

`IS NULL` says nothing about what it tests, so there a parameter takes the type of its first
use that does say. That is what an optional filter needs:

```sql
WHERE (@from IS NULL OR day >= @from) AND (@id IS NULL OR id = @id)
```

A run with a value has a plan with the filter alone, `id = @id`, which an index can answer. A run
with NULL has a plan without the filter. Each is planned the first time a run needs it, and runs
that need the same one at once wait for it together. So two optional filters can come to four
plans, and ten to 1,024.

A statement keeps up to 32 of them. When it has that many, a new one can replace one that is no
longer used, at most once every two seconds. A run that has no plan of its own, or needs one while
the planner cannot be reached, uses the plan the statement was prepared with. That one tests the
values as it runs, and gives the same rows, though it usually takes longer.

`PrepareOptions.PlanCacheSize` sets how many a statement keeps. Raise it for a statement whose runs
often use more than 32:

```csharp
var search = await engine.PrepareAsync(sql, new PrepareOptions { PlanCacheSize = 200 });
```

Each plan takes memory for as long as the statement is kept. In a test with ten filters over one
table it was about 65 KB, so 2 MB for 32 plans and 13 MB for 200. Set it to 0 to keep none, so that
no run waits for a plan and every run uses the statement's own. Over ADO.NET, set it in
`ChalkDataSourceOptions.Prepare`. It then holds for each statement the data source keeps, up to
`StatementCacheSize` of them, so a large size there can take a lot of memory.

The plan a statement was prepared with also serves:

- a `?` parameter, since each `?` is a parameter of its own: write `@id` or `$1`
- another test, such as `@code = ''`
- a value a `BindingConverter` takes, since the converter may make it NULL
- a standing view, so that `RebindAsync` can move between NULL and a value

In `COALESCE`, a parameter takes the type the other values share, so `id = COALESCE(@id, id)`
works too, though it leaves out rows whose `id` is NULL. To the left of `IN`, a parameter takes
the type of the list, or of the subquery's column. Where the list is parameters alone, as in
`@me IN @names`, nothing says what any of them is: write `CAST(@me AS VARCHAR) IN @names`.

A parameter passed to a text function is text, as in `code = UPPER(@code)` and
`code LIKE @prefix || '%'`, or a whole number where the function counts characters, as in
`SUBSTRING(code FROM @start)`. In `NULLIF(@x, 0)` a parameter takes the type it is compared
with. A function over numbers takes any of them, so say which: `ABS(CAST(@x AS DOUBLE))`.

In arithmetic, a parameter takes the type of the number beside it: in `qty * @factor > 100`,
`@factor` is `qty`'s type. Where `qty` is an `INTEGER`, a factor of `1.5` is refused rather than
rounded, so write `qty * CAST(@factor AS DECIMAL(6, 2)) > 100`. In `@a * @b` neither says what
the other is: write a `CAST` around one of them.

A parameter moved by an interval is a date or a time, as what it is compared with is. The interval
may be a number of them: in `day >= @to - CAST(@n AS INTEGER) * INTERVAL '1' DAY`, `@to` is a `DATE`.
So is one in `DATE_TRUNC`, `FLOOR(@x TO DAY)` or `TIMESTAMPADD`, as in
`at_time >= DATE_TRUNC('month', @now)`. In `TIMESTAMPDIFF(HOUR, @from, at_time)`, `@from` takes
`at_time`'s type. Where nothing beside it is a date, as in `EXTRACT(HOUR FROM @x) = 9`, say which it
is: `EXTRACT(HOUR FROM CAST(@x AS TIMESTAMP)) = 9`.

A parameter can be the interval itself. Declare its type, `ChalkType.IntervalDay()` for a `TimeSpan`
or `ChalkType.IntervalYear()` for an `int` of months, or write it: `day + CAST(@n AS INTERVAL MONTH)`.
Both work over every source.

A parameter written twice and not declared takes a type at each use, and its value must
suit them all. In `CASE WHEN @trigger < 0 THEN drawdown / @trigger END`, beside a `DOUBLE`
column, `@trigger` is an `INTEGER` at the first use and a `DOUBLE` at the second, so `-2`
binds and `-2.5` is refused. ChalkQL does not widen an integer to a floating-point type for
you, since a double does not hold every integer. Give the parameter its type where it is
used, or when you prepare:

```sql
CASE WHEN CAST(@trigger AS DOUBLE) < 0 THEN drawdown / CAST(@trigger AS DOUBLE) END
```

```csharp
new PrepareOptions { ParameterTypes = [ChalkType.Float64()] }
```

A value binds only if the parameter's type holds it
**exactly**. Anything else is refused by `ExecuteAsync` with a `ParameterBindingException`,
code `ParameterBinding`, before anything reaches a source. The error names the parameter
(`@amount`, `$2`, or its position) and the CLR type you bound, but never the value:

| Parameter (as a refusal names it) | Binds from |
|---|---|
| `TINYINT` … `BIGINT` (`I8` … `I64`) | any integer type, and an enum as its number, when the value is in range |
| `DECIMAL(p, s)` | an integer, a `decimal`, or a `float`/`double` read as its shortest round-trip decimal (`0.1` is 0.1), when it fits `p` and `s` without rounding |
| `DOUBLE` (`FP64`) | a `double`, a `float`, an integer a double holds exactly, or a `decimal` (at the nearest double) |
| `REAL` (`FP32`) | a `float`, or any number a float holds exactly |
| `VARCHAR` (`STRING`) | a `string`, a `Utf8String` or a `char` |
| `BOOLEAN` (`BOOL`) | a `bool` |
| `DATE` | a `DateOnly`, or a `DateTime` at midnight |
| `TIME` | a `TimeOnly`, or a `TimeSpan` within one day |
| `TIMESTAMP` | a `DateTime` of kind `Local` or `Unspecified` (a wall clock), or a `DateOnly` |
| `TIMESTAMP WITH TIME ZONE` (`TIMESTAMP_TZ`) | a `DateTimeOffset`, or a `DateTime` of kind `Utc` (an instant) |
| `UUID` | a `Guid` |
| `VARBINARY` (`BINARY`) | a `byte[]` or a `ReadOnlyMemory<byte>` |

So all of these are refused:

- `3.5` for an `INTEGER` (and so is `3.0`: a type with fractions never binds to an
  integer);
- `25.555m` for a `DECIMAL(10, 2)`;
- `9007199254740993` for a `DOUBLE`, which holds every integer only up to 2^53;
- `42` for a `VARCHAR`;
- `"2026-01-03"` for a `DATE`.

Nothing is parsed from text, and nothing is turned into text. The two kinds of timestamp
follow Npgsql 6, so a `DateTime.UtcNow` bound to a `TIMESTAMP` is refused, rather than
read as a wall-clock time. Only one thing is tolerated: time finer than the parameter's
precision is truncated, as Npgsql truncates it, because a microsecond column cannot hold
the rest.

A parameter compared with a column takes the column's precision. Discovery reads it from
PostgreSQL's `datetime_precision`, and DuckDB keeps microseconds. So `DateTime.UtcNow`,
which on Linux and Windows carries a seventh digit, compared with a PostgreSQL or DuckDB
timestamp is truncated to the microsecond, as it would be over Npgsql, and the comparison
is sent to the database. A literal with more digits than the column keeps them: it is
compared in Chalk, exactly.

### Your own types

A host type, such as a strongly typed identifier or a money type, binds through a
`BindingConverter` registered on the engine. Chalk:

1. picks the converter by the value's exact runtime type;
2. asks it for the type the value is bound to;
3. holds what it returns to the rule above.

So a converter widens what may be bound, but it cannot make a lossy conversion silent:

```csharp
readonly record struct OrderId(long Value);

sealed class GuidText : BindingConverter<string>
{
    // A 36-character string where a UUID is wanted; left alone everywhere else.
    public override bool TryConvert(string value, ChalkType target, out object? converted)
    {
        converted = target.Kind == TypeKind.Uuid && value.Length == 36 && Guid.TryParse(value, out var id) ? id : null;
        return converted is not null;
    }
}

await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
{
    Sources = sources,
    Planner = planner,
    BindingConverters = [BindingConverter.From<OrderId>(id => id.Value), new GuidText()],
});

await using var execution = await engine.ExecuteAsync(query, [new OrderId(42)]);
```

Converters apply wherever the target type is known: a statement's parameters, and every
context value whose type is stated or declared by a shape. A value whose type is read
off the value itself is not converted, because there is no target type to convert it to.
A parameter value hint is one example, and a context value with no stated type is
another. State the type instead.

You may register one converter per type, and the type must be concrete. An interface, an
abstract class or `int?` would never be chosen. The engine refuses anything else when it
is created.

A `LIKE` pattern may be a parameter, or computed from parameters and literals, as
`@prefix || '%'` is. A parameter's value is the pattern exactly as ADO.NET and Dapper pass it: `%` and `_` in it are wildcards, and there is no escape character unless
the statement names one with `ESCAPE`. Any value is answered, on every source:

- Where an index serves the lookup, the index is asked for a parameter's literal start,
  and the rest of the pattern is checked on the rows it reads.
- Elsewhere, the pattern is compiled once per execution.

A value that is malformed under the statement's escape (see [`LIKE`](#like)) is refused
by `ExecuteAsync` with a `ParameterBindingException` naming the parameter, before anything
reaches a source. A computed pattern is checked only as rows are matched, and a database it is
sent to may answer a malformed one. To match user input literally, name an escape and escape
the input:

```csharp
var query = await engine.PrepareAsync("SELECT id FROM items WHERE sku LIKE ? ESCAPE '\\'");
var pattern = input.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
await using var execution = await engine.ExecuteAsync(query, [pattern]);
```

## ADO.NET: ChalkQL as a data source

A host that speaks `System.Data` reaches ChalkQL through `Chalk.Data`: a `DbDataSource` over an
engine, with the connections, commands, parameters and readers ADO.NET defines. Dapper, linq2db,
`DataAdapter` and reporting tools then read ChalkQL as they read any database.

```csharp
using Chalk.Data;
using Dapper;

await using var dataSource = engine.AsDataSource();
await using var connection = await dataSource.OpenConnectionAsync();

var rates = await connection.QueryAsync<UsdRate>(
    "SELECT currency, ts, rate FROM usd_rates WHERE currency IN @currencies AND ts >= @since",
    new { currencies = new[] { "EUR", "JPY" }, since = new DateOnly(2026, 1, 3) });
```

`dotnet/samples/Chalk.Sample.AdoNet` runs this, a plain reader and a `DataTable`.

**The engine is the data source.** A connection string cannot build an engine: it cannot name
POCO tables, a planner or a policy. So a connection comes from the data source, and opening or
closing one does no I/O. The engine stays yours: disposing the data source does not dispose it. A
tool that takes only a connection string can open a data source registered under a name:

```csharp
ChalkDataSource.Register("rates", dataSource);
using var connection = new ChalkConnection("Data Source=rates");
```

`ChalkProviderFactory.Instance` registers with `DbProviderFactories` for such tools, and
`CreateDataSource("Data Source=rates")` finds the registered one.

**Statements are kept.** ADO.NET sends a statement's text with every execution, so the data
source keeps what it prepares, keyed by the text, the parameter types the command declares and
the context it was prepared for. The same text runs again without planning, until the statement
goes stale (see [Preparing again](#preparing-again)), when it is prepared again.
`ChalkDataSourceOptions.StatementCacheSize` bounds how many are kept over every context, 256 by
default, and `ChalkDataSourceOptions.Prepare` is the `PrepareOptions` every statement is prepared
with, its conformance among them. When the cache is full, a context that has more than a quarter of
it makes room out of its own statements, so a caller who never asks the same thing twice does not
empty the others'. Otherwise the context used longest ago gives up its oldest.

**Parameters.** The text chooses the style: `@name` binds by name, regardless of case or a leading
`@`, and `?` and `$1` bind by position in `Parameters`. A value binds exactly, as every ChalkQL
parameter does, and a `DBNull` binds as NULL. A parameter's type comes from the statement unless
the command declares it, which it does where the caller states one:

- `ChalkParameter.ChalkType`, a ChalkQL type, declares exactly that type.
- A `DbType` set explicitly declares the one ChalkQL type it names: `Int32` an `INTEGER`,
  `DateTimeOffset` a `TIMESTAMP WITH TIME ZONE`, `Decimal` a `DECIMAL` when its precision and scale
  are set. `DbType.DateTime` declares nothing, since every tool writes it for any `DateTime`, with
  or without a time zone; nor does a `Decimal` without a precision.
- The rest are typed from the statement. So `SELECT @bump + 1` needs a declared type, and
  `WHERE ts >= @since` does not.
- A parameter written twice is declared once, and one bound to a list after `IN` is declared by
  its element type, as [What a value binds to](#what-a-value-binds-to) says.

**Readers.** A reader holds one of the result's Arrow batches at a time and disposes it once it
has moved past it. A getter reads what a parameter of the column's type would bind from: an
integer column as any integer type its value fits, a `DECIMAL` as a `decimal` or at the nearest
`double`, a `TIMESTAMP` as a `DateTime` of kind `Unspecified` and a `TIMESTAMP WITH TIME ZONE` as a
UTC `DateTime` or `DateTimeOffset`, a `DATE` as a `DateOnly` through `GetFieldValue<DateOnly>`. A
type with fractions never reads as an integer. Anything else is refused with an
`InvalidCastException` naming the column, its type and the getter that reads it.
`GetSchemaTable()` and `GetColumnSchema()` describe each column by its CLR type, its SQL name and
its ChalkQL type, with its disclosure where a policy reports one; `CommandBehavior.SchemaOnly`
gives them without running the statement. `GetUtf8(ordinal)` reads a string column's bytes without
making a string, and `Stats` is the execution's statistics.

A `TIMESTAMP WITH TIME ZONE` is an instant, so its offset is not kept: a `DateTimeOffset` bound at
`+02:00` reads back at `+00:00`, the same instant. A host that needs the offset stores it beside
the instant, in a column of its own.

**Lists, composites and JSON.** `GetFieldValue<T>` reads a `LIST` as `T[]` or `List<T>`, each
element by the same rules as a column and none boxed: `GetFieldValue<int[]>`,
`GetFieldValue<List<long>>`. A NULL element reads only into a nullable element type (`int?[]`),
and is refused otherwise, naming it. A composite column reads as a record whose members name its
fields, `GetFieldValue<Priced>`, as `RecordBatchExtensions.GetComposite<T>` reads it. `GetValue`
still gives both as an `object?[]`. A text column that holds JSON deserialises from its UTF-8
bytes with no string in between:

```csharp
var line = reader.GetFromJson<OrderLine>(2);                              // by reflection
var line = reader.GetFromJson(2, AppJsonContext.Default.OrderLine);       // source generated, AOT-safe
```

A NULL is the default of `T`, text that is not JSON throws `JsonException`, and a column that is
not text is refused.

**Batches.** A reader can hand over the result's Arrow batches whole, neither copied nor boxed,
each the caller's to dispose:

```csharp
await using var reader = await command.ExecuteReaderAsync();
while (await reader.ReadBatchAsync() is { } batch)
{
    using (batch)
    {
        // Apache.Arrow.RecordBatch, as the engine produced it
    }
}
```

The command keeps its statement cache, its connection's context and policy, its timeout and
`Cancel`. A reader reads rows or batches: once one has begun, the other is refused. A reader
opened with `CommandBehavior.SingleRow` reads rows.

**Pooled output suits the provider.** An engine with `ExecutionOptions.OutputMemory = OutputMemory.Pooled`
hands out batches whose buffers go back to a pool when they are disposed, and the reader disposes each
batch as it moves past it. So a host reading rows, through ADO.NET, Dapper or EF Core, allocates only
the objects it makes, not the result's buffers. A batch from `ReadBatchAsync` is the caller's to
dispose, promptly.

**Synchronous calls** wait on the asynchronous ones. Under a synchronization context, as in a UI
application, the work is started on the thread pool so the waiting thread cannot deadlock it. The
asynchronous methods are still the better choice.

**Timeouts and cancellation.** `CommandTimeout` counts from the start of the call that prepares
or runs a command until its reader is closed, 30 seconds by default and 0 for none; past it the
command is cancelled with a `CommandTimeoutException`, code `CommandTimeout`. `Cancel()` and a
cancellation token cancel a command as well.

**Under an access policy,** make the data source from the entitled engine,
`entitled.AsDataSource()`, and set the principal's context on the connection:

```csharp
await using var dataSource = engine.WithEntitlements(options).AsDataSource();
await using var connection = await dataSource.OpenConnectionAsync();
connection.Context = principalContext;
```

Each command is planned for the principal's context as it is, so each is given all that the policy gives
them, and two principals share a plan only when their contexts hold the same values.
[Who shares a plan](#who-shares-a-plan) says how to have fewer plans. The policy's
rules hold unchanged; the provider adds none of its own. The `Tables`, `Columns` and `Indexes`
schema collections are refused under a policy, since nothing yet says which tables and columns a
context may read across the whole catalog: a statement's shape says what it may read.

#### Who shares a plan

`ChalkDataSourceOptions.CanonicalContext` is your function from a caller's context to its canonical
form. A statement is planned for the canonical form, so callers whose forms are equal share its plan:

```csharp
new ChalkDataSourceOptions
{
    // Who the caller is stays open. What is left is what they may see.
    CanonicalContext = context => context.Shape(["user", "mask_key"]),
}
```

| The function | Plans for each statement | What a caller is given |
|---|---|---|
| `context => context` | One for each context. Two people share only when every value is the same. | All that the policy gives them |
| `context => context.Shape(["user", "mask_key"])` | One for each distinct set of entitlements | All that the policy gives them |
| `context => context.Shape()` | One | Less, for some: see below |

The first is the default: over ADO.NET, for EF Core, and for the
[SQL Server endpoint](#what-a-caller-sees). Until 0.10 the default was the last. A host that wants it back
sets `CanonicalContext = context => context.Shape()`.

- **Leave open what says who a caller is**, and keep what says what they may see: their roles, their
  organisations, their flags. A role or a flag left open is planned for the most restricted of its
  values. The names above are those the tenancy package binds. Where a name is
  NULL, such as the `user` of a caller who owns nothing, keep it: it is then the same for all of them.
- **Leave open what changes from one request to the next**, such as a time or a request's number. Kept, it
  makes every request plan its statements again, and no plan is ever found.
- **Put a list in one order** if yours does not come in one. `[1, 2]` and `[2, 1]` are the same
  entitlements, and two plans.
- **It cannot change what a caller sees.** Each run is given the caller's own values. A form that has
  another value, or a name more or fewer, is refused before anything runs, naming the name. What a
  caller may see is for `connection.Context` to say.
- **It is called at each run**, so keep it quick.
- **Every run is audited as itself**, with its own purpose and actor, whoever the plan was made for.

**One plan for everyone cannot know who will run it**, so it is made for the most restricted:

- A column that the policy lets *any* caller only aggregate is refused as a value to all of them, those
  who may read it included, and so is `SELECT *` over its table. Name the other columns.
- An aggregate over such a column, withheld from one caller when a group is small, is withheld from all.

**More plans take more memory and more planning.** In a test of 109 statements under a policy, a plan took
about 0.1 MB. Each statement is planned at its first use by each context. In another test, on a busy machine,
that took some 70 ms for a small statement, against 1 or 2 ms where the plan was there. So a host with many callers does one of two things, or both:

- It leaves open who the caller is, as above, so that people with the same entitlements share.
- It sets `StatementCacheSize` for the statements in use times the contexts that then differ. It is 256 by
  default. Watch `chalkql.statement_cache.evictions`: a count that keeps rising says that it is too small.

**Keep a caller's context between requests** where you can. ChalkQL reads its values once for each object, to
find the plan. For lists of a thousand values that does not show; for one of 10,000 it is some milliseconds.

**A change in what a caller may see takes effect at their next command.** You have nothing to invalidate:

- **Their grants.** A plan is found by the values of the context, so changed grants never find the plan of the
  old ones. Set `connection.Context` to what the caller has now. If you keep contexts in a cache of your own,
  drop the changed one there.
- **The policy.** Once it is changed (see
  [Changing the policy while the engine runs](#changing-the-policy-while-the-engine-runs)), no plan made
  before runs again.
- **A result already being read** finishes under the old grants, and a standing view keeps the grants it was
  made with (see [A view under an access policy](#a-view-under-an-access-policy)).

Plans for grants nobody has any more are never used again, and are the first dropped when the cache is full.

One connection can choose for itself: set `connection.PreparedFor` to a form of its context (see
[Binding the context](#binding-the-context)). It is held to the same check, so a form left from another
caller is refused, and so is one left after `connection.Context` is cleared. Set it again with each change
of `Context`, or to null.

**What ChalkQL does not have is refused by name:** `ExecuteNonQuery`, since no statement changes
data; transactions, since ChalkQL cannot yet hold one version of the tables across commands, and
each command reads the tables as they stand when it starts; a command that is not text; output
parameters; `DbBatch`, several commands in one; and `ChangeDatabase`.

**Logging, traces and metrics.** The provider logs through the engine's `LoggerFactory`, under
`Chalk.Data`: a statement prepared, and prepared again when it went stale, at `Debug`; a refusal,
by its code and SQLSTATE, at `Information`; a timeout at `Warning`; and, when the data source asks
(see [Total ordering](#total-ordering)), a statement that is not totally ordered, at `Warning`. A line names a statement by its
plan's digest and an error by its code, never by a message, which can name tables, columns and
principals. Each execution's span (see [Traces and metrics](#traces-and-metrics)) carries
`chalkql.statement_cache.hit`, and the meter counts the cache's hits, misses and evictions
(`chalkql.statement_cache.*`) and timeouts (`chalkql.command.timeouts`).

### Traces and metrics

ChalkQL emits a span for each prepare and each execution, and the metrics OpenTelemetry's database
conventions name, on an activity source and a meter both called `ChalkTelemetry.Name`, `ChalkQL`.
With OpenTelemetry:

```csharp
services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource(ChalkTelemetry.Name))
    .WithMetrics(metrics => metrics.AddMeter(ChalkTelemetry.Name));
```

- **A span** is `PREPARE` or `EXECUTE`, of kind client, carrying `db.system.name` (`chalkql`),
  `db.operation.name`, `chalkql.plan.digest`, and for an execution `db.response.returned_rows` and
  `chalkql.rows_scanned`. An execution's span runs from the call that executes the statement to
  the end of its batches, since nothing runs until they are read.
- **A failure** sets the span's status to error, `error.type` to the code and
  `db.response.status_code` to the SQLSTATE.
- **The query text** is ChalkQL's redacted SQL, in `db.query.text`, and only where the engine's
  `Redaction.IncludeRedactedSql` is on (see [Logging a statement safely](#logging-a-statement-safely)):
  without redaction a span carries no text, so a trace never holds a value.
- **The metrics** are `db.client.operation.duration`, a histogram in seconds by operation and, on
  failure, `error.type`, and `db.client.response.returned_rows`.
- **Nobody listening costs nothing:** without a listener no span is made, and a metric records
  nothing.

## EF Core: LINQ over ChalkQL

`ChalkQL.EntityFrameworkCore` is a read-only EF Core provider over the ADO.NET data source. LINQ reads
across every source the engine federates, as one model, and an access policy holds over whatever a query
composes. It is a package of its own, since it is the only part of ChalkQL that depends on EF Core
(EF Core 10, which matches ChalkQL's `net10.0`).

```csharp
using Microsoft.EntityFrameworkCore;

await using var dataSource = engine.AsDataSource();
services.AddDbContext<TradesContext>(o => o.UseChalk(dataSource));

var page = await db.Trades
    .Where(t => t.Symbol != "GBP" && t.Qty > 300)
    .OrderByDescending(t => t.Price).ThenBy(t => t.Id)
    .Skip(20).Take(10)
    .ToListAsync();
```

`UseChalk` takes a data source, or a `ChalkConnection` the host made and owns. A table in a database
source is named with its source's schema, `ToTable("fills", "db")`, and one query may join it to an
in-process table.

**Queries do not track.** A ChalkQL context reads, so `UseChalk` sets `QueryTrackingBehavior.NoTracking`.
A context that wants identities resolved asks for tracking after `UseChalk`, or per query with
`AsTracking()`.

**Types.** One mapping per ChalkQL type, each declaring its parameters' type, so a parameter binds exactly
(see [What a value binds to](#what-a-value-binds-to)):

| CLR | ChalkQL |
|---|---|
| `bool` | `BOOLEAN` |
| `sbyte`, `short`, `int`, `long` | `TINYINT`, `SMALLINT`, `INTEGER`, `BIGINT` |
| `float`, `double` | `REAL`, `DOUBLE` |
| `decimal` | `DECIMAL(28, 10)`, or the precision `HasPrecision` gives |
| `string` | `VARCHAR` |
| `byte[]` | `VARBINARY` |
| `DateOnly`, `TimeOnly` | `DATE`, `TIME` |
| `DateTime` | `TIMESTAMP`, or `TIMESTAMP WITH TIME ZONE` where `HasColumnType` says so |
| `DateTimeOffset` | `TIMESTAMP WITH TIME ZONE` |
| `Guid` | `UUID` |
| `TimeSpan` | `INTERVAL DAY TO SECOND` |

A property of any other CLR type is refused when the model is built, naming it, and so is a list or a
JSON property in this build.

**The SQL.** EF Core's relational writer already writes what ChalkQL reads: quoted identifiers, `@name`
parameters, `OFFSET … ROWS FETCH NEXT … ROWS ONLY`. The provider writes `CROSS APPLY` and `OUTER APPLY` as
`CROSS JOIN LATERAL` and `LEFT JOIN LATERAL … ON TRUE`, which ChalkQL decorrelates or refuses by name,
string concatenation as `||`, `%` as `MOD`, `&`, `|`, `^` and `~` as
[`BITAND`, `BITOR`, `BITXOR` and `BITNOT`](#bits-of-a-whole-number), and literals as ChalkQL reads them:
`TRUE`, `DATE '…'`, `TIMESTAMP '…'`. `u.Rights.HasFlag(Rights.Write)`, over a column of a `[Flags]` enum,
is `BITAND` too.

**Names.** EF Core quotes every name it writes, and [a quoted name is exact](#identifiers). So a model spells
its schemas, tables, columns and functions as the catalog does: a property `Symbol` over a column `symbol`
needs `HasColumnName("symbol")`, or a naming convention for the whole model. One that is spelled otherwise
is refused with the catalog's spelling.

**Lists.** `ids.Contains(t.Id)` sends one parameter per element, EF Core's default, or constants with
`UseParameterizedCollectionMode(ParameterTranslationMode.Constant)`. A list as one array parameter is
refused as it is configured: ChalkQL binds no array parameter.

**Functions.** LINQ translates to ChalkQL's built-ins:

- `string`: `ToUpper`, `ToLower`, `Trim`, `TrimStart`, `TrimEnd`, `Substring`, `Replace`, `Contains`,
  `StartsWith`, `EndsWith`, `IndexOf`, `Length`, `string.IsNullOrEmpty` and `+`;
- `Math`: `Abs`, `Ceiling`, `Floor`, `Round`, `Truncate`, `Pow`, `Sqrt`, `Log`, `Log10`, `Exp`, `Sign`, `Max`,
  `Min`, and `decimal.Truncate`;
- dates and times: `Year`, `Month`, `Day`, `Hour`, `Minute`, `Second`, `DayOfYear`, `DateTime.Date`, the
  `Add…` methods, and `DateTime.Now` and `Today`, which read the engine's clock, as every query's
  `CURRENT_TIMESTAMP` does;
- `Count`, `Sum`, `Min`, `Max`, `Average`, `GroupBy`, and `ROW_NUMBER` where EF Core uses it.

A method with no built-in is reported by EF Core as untranslatable when the query is compiled, before
anything runs. A host's own function, registered with the engine, is mapped with EF Core's
`HasDbFunction`.

**Rounding answers as C# does.** C#'s conversions and `Math.Round` are translated only where ChalkQL
gives C#'s answer, and are refused in a filter otherwise: `(int)x` is written `CAST(TRUNCATE(x) AS …)`, since
C# truncates, and a decimal's `Math.Round` to even, .NET's default, isn't translated. A double rounded to
digits answers as .NET 11 does, on .NET 10 too, unless you turn it off:

```csharp
options.UseChalk(dataSource);                              // exact rounding is on
options.UseChalk(dataSource).UseChalkExactRounding(false); // the runtime's own Math.Round
```

Each conversion and rounding, and `ChalkMath.Round` for your own code, are in
[Numbers: EF Core and .NET](numbers.md#ef-core-and-net).

**Raw ChalkQL.** `FromSql` and `Database.SqlQuery<T>` take ChalkQL, such as an `ASOF JOIN` or `GROUPING SETS`,
and LINQ composes over it:

```csharp
var live = await db.Trades
    .FromSql($"SELECT * FROM trades WHERE \"Symbol\" = {symbol}")
    .Where(t => t.Live)
    .ToListAsync();
```

**Nothing is written.** `SaveChanges` with changes is refused, naming why, and with none returns 0;
`ExecuteUpdate` and `ExecuteDelete` are refused when the query is translated; so are migrations,
`EnsureCreated`, `EnsureDeleted` and transactions. A host that writes keeps a second context on the
database's own provider.

**Under an access policy,** make the data source from the entitled engine, and give each context its
principal. Its queries are planned for that principal; [Who shares a plan](#who-shares-a-plan) says how
principals share. A context made per request takes it in `UseChalk`; a pooled one, whose options are fixed, takes
it per request:

```csharp
services.AddDbContext<TradesContext>(o => o.UseChalk(entitled, chalk => chalk.Context(principal)));

// or, on a context from a pool:
dbContext.Database.SetChalkContext(principal);
```

A pooled context forgets its principal when it goes back to its pool, so a request that sets none on an
entitled data source is refused, `ContextRequired`, and never served as the last request's principal. A
mask can make a column nullable where the entity's property is not; map such a property as nullable.

**Logging.** EF Core logs through its logger factory and ChalkQL through the engine's. Give both the same
`ILoggerFactory` and everything arrives in one place. In a host with dependency injection, EF Core already
logs to the application's factory, so give the engine that one too:

```csharp
var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
{
    Sources = sources,
    LoggerFactory = loggerFactory,   // the application's, which EF Core logs to as well
});
```

What a context's `LogTo` sees is narrower, since it is that context's own:

- **EF Core's events**, ChalkQL's errors among them. A refused or failed query is logged as EF Core's
  `RelationalEventId.CommandError` and `CoreEventId.QueryIterationFailed`, the latter with ChalkQL's
  message and code, such as `[NotTotallyOrdered]`.
- **The provider's own events,** `ChalkEventId`, such as `NotTotallyOrderedWarning` (see
  [Total ordering](#total-ordering)). `ConfigureWarnings` can ignore them, log them or make them throw.
- **Not the engine's.** Catalog refreshes, planning in the background, standing views and the statement
  cache belong to no one context, so they go only to the engine's logger factory, under
  `Chalk.Client.ChalkEngine`, `Chalk.Client.Planning` and `Chalk.Data`.

### HotChocolate: GraphQL filtering, sorting and Relay paging

HotChocolate's filtering, sorting and projection build an `IQueryable`, and its keyset paging, `ToPageAsync`
(`GreenDonut.Data.EntityFramework`), works over any EF Core provider. So a client composes its own query
through GraphQL, and ChalkQL holds the principal's policy over whatever it composed. Page by keyset: a
cursor holds the last row's sort keys, so a page carries on from the same row across a refresh that adds or
removes rows before it, which an offset cursor would skip or repeat. `ToPageAsync` writes each page as the
comparisons of its sort keys, and ChalkQL plans them as the row comparison they are, so PostgreSQL, and an
in-process table's ordered index, seek straight to the cursor where every key sorts the same way (see
[Keyset paging: comparing rows](#keyset-paging-comparing-rows)).

```csharp
[UsePaging(IncludeTotalCount = true)]
[UseFiltering]
[UseSorting]
public async Task<Connection<Trade>> GetTrades(
    PagingArguments paging, QueryContext<Trade> query, IDbContextFactory<TradesContext> contexts,
    [GlobalState] RequestContext principal, CancellationToken ct)
{
    await using var db = await contexts.CreateDbContextAsync(ct);
    db.Database.SetChalkContext(principal);

    var sorting = (query.Sorting ?? SortDefinition<Trade>.Empty).AddAscending(t => t.Id);   // the key last
    var keyed = query with { Sorting = sorting };
    foreach (var sortBy in sorting.Operations)
    {
        keyed = IncludeSortKey(keyed, sortBy.KeySelector);   // each sort key projected
    }

    return (await db.Trades.With(keyed, sort => sort).ToPageAsync(paging, ct)).ToConnection();
}

// The sort key added to the projection, where there is one.
static QueryContext<T> IncludeSortKey<T>(QueryContext<T> query, LambdaExpression key) =>
    query.Selector is null
        ? query
        : (QueryContext<T>)typeof(GreenDonutQueryContextExtensions).GetMethod("Include")!
            .MakeGenericMethod(typeof(T), key.ReturnType).Invoke(null, [query, key])!;
```

- **The key goes last,** so every page's order is total: the entity's key, which every principal reads in
  full.
- **Project the sort keys.** A keyset cursor is made of the values a page is sorted by. HotChocolate projects
  only the fields the client asked for, so a sort key left out of the projection would be its default in
  the cursor, and the next page would start from the wrong place. `QueryContext.Include` adds one; the
  helper above calls it for each sort key's selector. An entity HotChocolate projects needs a parameterless
  constructor.
- **Under a policy,** a sort and a filter on a masked column work on the masked value, so a cursor holds
  only what the client was shown, and a sort or a filter on a column the principal may only aggregate is
  refused. Page by a key the policy does not mask: a key masked to values that repeat makes ties the next
  page cannot break, and rows go missing between pages. The provider cannot tell which column a page is
  keyed on, so it cannot refuse this itself.
- **Each page reads the tables as they stand,** so `totalCount` may differ from one page to the next.
- **Nested lists** come from a correlated subquery, and paged nested lists batched through a DataLoader from
  one statement with a window per parent.

A ChalkQL refusal is a `ChalkException`, with a code and a SQLSTATE. HotChocolate hides an exception's
message outside development, which suits it: the message can name tables, columns and principals, and the
code says why without them. An error filter puts the code in the GraphQL error:

```csharp
services.AddGraphQL()
    .AddErrorFilter(error => error.Exception is ChalkException chalk
        ? ErrorBuilder.FromError(error)
            .SetMessage("The query was refused.")
            .SetCode(chalk.Code)
            .SetExtension("sqlState", chalk.SqlState)
            .Build()
        : error);
```

## Excel: ChalkQL as a SQL Server

`ChalkQL.Tds` serves an engine over SQL Server's protocol (TDS) from your own ASP.NET Core host. Excel's
Power Query reaches it through its own SQL Server connector, so nothing is installed on a desktop.

```csharp
using Chalk.Sessions;
using Chalk.Tds;

builder.Services.AddSingleton<IConnectionKeyStore>(new MyDatabaseKeyStore(...));
builder.Services.AddSingleton<ISignInStore, InMemorySignInStore>();
builder.Services.AddChalkSessions(new ChalkSessionOptions { SignInUrl = new Uri("https://chalk.example/sign-in") });
builder.Services.AddChalkTds(engine.WithEntitlements(), new ChalkTdsOptions
{
    Certificate = certificate,
    Authentication = new ConnectionAuthentication
    {
        Identify = [new ConnectionKeyModule()],
        Require = [new LiveSignInRequirement()],
    },
    ContextFor = (caller, ct) => directory.ContextOfAsync(caller.Subject, ct),
});
builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenAnyIP(1433, listen => listen.UseChalkTds()));
```

`dotnet/samples/Chalk.Sample.Excel` is a whole host: the endpoint, a sign-in page, sessions and a key store.

**It is not SQL Server.** It answers what its clients have been recorded asking, and refuses the rest by
name. Statements are SQL Server's as Power Query writes them, and run in ChalkQL, through the
[ADO.NET data source](#adonet-chalkql-as-a-data-source): one statement cache, and the same rules for
parameters, stale plans and refusals. What was recorded came from Excel for Mac, from version 13.6.3 of
Microsoft's JDBC driver, and from DBeaver 26.0.1 over that driver. Try your own steps in Excel on Windows
before you rely on them.

**Every connection is encrypted.** The endpoint speaks TDS 7.4 and 8.0, and refuses a client that will not
encrypt before it sends a login. TLS begins inside the protocol, so give the endpoint its certificate in
`ChalkTdsOptions`, and do not call `UseHttps` on its port.

**Nothing changes data.** Statements that would change rows or tables, transactions begun by name, bulk loads and
batches of several statements are refused by name. When a person cancels a refresh, the statement stops, in its sources too.

**One catalog.** A client of this protocol takes a catalog for a database, and the endpoint has one database. So
`AddChalkTds` refuses an engine with [several catalogs](#several-catalogs-sources-that-must-not-hear-of-each-other),
naming them.

### Signing in

Excel keeps credentials in its own store. So what Excel holds is kept apart from what proves the person:

| | Held by | Lives | Proves |
|---|---|---|---|
| **Connection key** | Excel, as the password | 90 days | This Excel was given a key by that person |
| **Live sign-in** | The server | 8 hours, from the sign-in | That person passed multi-factor sign-in, from this address |

A connection is let in only with both. When a sign-in lapses, Excel shows "Sign in at …, then refresh." The
person signs in on your page and refreshes. That refusal is not a failed login, so Excel has no reason to ask for
the password again.

**Your sign-in page** signs a person in with OpenID Connect and hands ChalkQL the result:
`ChalkSessions.SignInAsync(grant, address)`. The grant holds the subject, the user name, the attributes you
want back at connection time (such as a tenant or roles, each becoming a claim of its name), and the
provider's proof: `amr`, `acr` and `auth_time`. A sign-in makes a session only when `amr` names one of
`RequiredAmr` (`mfa` by default) or `acr` is one of `RequiredAcr`. Otherwise it makes none, and the result
says why. PingOne names the completed sign-on policy in `acr`: put one that always asks for a second factor in
`RequiredAcr`, and send its name as `acr_values`. To ask for a fresh sign-in for every session, set
`MaxSignInAge` and send the provider `max_age`. Using a session never extends it, since a workbook that
refreshes on a timer would otherwise keep it alive for ever.

**Connection keys** are 256 random bits, written `cqk_` and 43 characters, so that a secret scanner recognises
a leaked one. A signed-in person creates one with `CreateKeyAsync` on your page, where it is shown once. The
store keeps its SHA-256. A person holds at most `MaxKeysPerSubject` live keys (5), one per machine, and may
revoke any with `RevokeKeyAsync`.

**The stores are yours.** Keep keys in your database, as the sample's `SqliteConnectionKeyStore` does.
`InMemoryConnectionKeyStore` and `InMemorySignInStore` lose everything when the process stops; register them by
name, because nothing is chosen for you. With several instances, share both stores between them. A store that
fails refuses the connection: it never lets one through.

**Each request is checked again**: the key, the sign-in, and `ContextFor`. Signing out, revoking a key or
changing a person's context takes effect on their next request. A result already streaming finishes.

**Who may connect is a list of modules.** `Identify` says who a connection is: the first module that reads the
credential decides, and its refusal is final. `Require` says what must then be so of that person: every one
must be met. Write your own with `IIdentityModule` or `IConnectionRequirement`, one method each. An empty
`Require` is refused at start unless `IdentityAlone` says that one factor is meant. An address that presents
`MaxFailures` wrong credentials (10) within `FailureWindow` (15 minutes) is refused unread.

**The address.** A connection must come from the address its owner signed in from, so a stolen key is of no use
elsewhere. `IPv4PrefixLength` and `IPv6PrefixLength` widen that to a prefix: a network whose hosts use
temporary IPv6 addresses wants 64. `CheckAddress = false` switches the check off. It does much less behind a
shared NAT address, because everyone behind that address shares it.

### Windows sign-in (experimental)

`WindowsSignInModule` identifies a person by the account they are signed in to Windows with, by Kerberos, so
they type nothing. List it beside, or in place of, the key module, and keep `LiveSignInRequirement`: a Windows
sign-in is one factor.

```csharp
#pragma warning disable CHALK004 // experimental
Identify = [new WindowsSignInModule { SubjectFor = account => directory.SubjectOf(account.Domain, account.User) }],
#pragma warning restore CHALK004
```

> **Experimental.** It carries the diagnostic `CHALK004`, which a project acknowledges where it lists the
> module. It has been tried against a test Kerberos realm, and not yet from a client on Windows or in a real
> domain. Until it is declared stable, its behaviour and its API may change.

- **On Windows**, run the service as an account the domain knows. **On Linux and macOS**, give it a keytab,
  named by `KRB5_KTNAME` before the process starts, and the system's Kerberos library.
- **Register its name in the domain**: `MSSQLSvc/host:port`.
- **Check the account's domain in `SubjectFor`**. Windows names an account `CORP\alice`, and other platforms
  `alice@CORP.EXAMPLE`.
- **NTLM is refused**, since it can be relayed.
- **Excel for Mac has no Windows sign-in.** Use a key there.

### What a caller sees

Under an access policy, `ContextFor` gives each caller the request context their statements run with. A caller
it gives no context is refused at login. The Navigator then lists what the caller's statements could read:

- **A table**, when a statement naming it can be prepared for the caller.
- **A column**, when the caller may use it as a value or in an aggregate. One they may only aggregate says so
  in its description: `Aggregates only: COUNT, SUM.` Opening its table is refused, naming the column, until it
  is removed or grouped.
- **No row counts**: a count would be of every caller's rows.

A table is left out when the caller may use none of its columns. If its policy hides the columns alone, a query that
names the table still runs: it gives a row of `NULL`s for each row there is, and so tells how many. Give the table a row
condition too, to hide that.

**Every client is told the same**, however it asks: Excel's connector, SQL Server's catalog procedures
(`sp_tables`, `sp_columns_100`, `sp_pkeys`, `sp_fkeys`, `sp_statistics` and the rest that Microsoft's drivers
call), `DatabaseMetaData` in Microsoft's JDBC driver, and [SQL Server's own tables](#sql-servers-own-tables) where they are on. A key, an index or a relation is listed when the
caller may use each of its columns as a value. A table that is not theirs is answered as one there is not.
Excel alone is not told of relations: it would add a column of related rows to every table it opens.

`ContextFor` is asked again before every request, so a change in what a caller may see takes effect at their next
statement, on a connection already open and for a statement already prepared.

**Each statement is planned for the caller's context as it is**, as over ADO.NET, so each caller is given all
that the policy gives them. If your contexts also say who a caller is, two people with the same entitlements then have a plan
each. Give the endpoint a `CanonicalContext` that leaves those names open, and they share one:

```csharp
new ChalkTdsOptions
{
    // …
    ContextFor = (caller, ct) => directory.ContextOf(caller.Subject, ct),
    DataSource = new ChalkDataSourceOptions
    {
        CanonicalContext = context => context.Shape(["user", "mask_key"]),
        StatementCacheSize = 1024,
    },
}
```

What a caller is listed is shared in the same way. See [Who shares a plan](#who-shares-a-plan).

ChalkQL's types arrive as SQL Server's nearest:

| ChalkQL | SQL Server |
|---|---|
| `BOOLEAN` | `bit` |
| `TINYINT`, `SMALLINT` | `smallint` |
| `INTEGER`, `BIGINT` | `int`, `bigint` |
| `REAL`, `DOUBLE` | `real`, `float` |
| `DECIMAL(p, s)` | `decimal(p, s)` |
| `VARCHAR`, `VARBINARY` | `nvarchar(max)`, `varbinary(max)` |
| `DATE`, `TIME` | `date`, `time(7)` |
| `TIMESTAMP`, `TIMESTAMP WITH TIME ZONE` | `datetime2(7)`, `datetimeoffset(7)` |
| `UUID` | `uniqueidentifier` |
| An interval, a list, a composite | `nvarchar(max)`: SQL's interval literal, or JSON |

For what becomes of a decimal or a nanosecond, see [Numbers](numbers.md#excel-and-power-query).

**Errors keep ChalkQL's message and code.** A message that could quote what a source said, or the SQL sent to
it with a policy's values in it, is replaced by the code and a correlation id, and the detail is logged.

**Statements are logged**, under `Chalk.Tds.Statements`, with the person, the time taken and the rows, and with
their values replaced by pseudonyms (see [Logging a statement safely](#logging-a-statement-safely)). Set
`IncludeRedactedSql = false` in the data source's prepare options to leave the text out.

### Where answers follow SQL Server

Clients of this endpoint write SQL Server's SQL. Where ChalkQL's own SQL would answer otherwise, they are given
SQL Server's answer, in process and from every database:

| SQL | What it means here |
|---|---|
| `LIKE '[JG]%'` | `[` begins a set of characters: `[JG]`, `[A-F]`, `[^A]` for any but `A`, and `[%]` for a percent sign |
| `LIKE @p` | A value that holds a `[` is refused, escaped or not. Write a pattern with a set out in the statement |
| `CAST(2.7 AS int)`, `CONVERT(int, 2.7)` | 2: the fraction is cut, not rounded |
| `CAST(@p AS int)` | The value is converted from the type it was sent as, so a decimal 2.7 is 2 as well. Anywhere else a fraction bound to a whole number is refused |
| `COUNT(*)`, `YEAR(Day)`, `DATEPART(hour, At)` | An `int`. A count past 2,147,483,647 is an error, so write `COUNT_BIG` for one. In a `PIVOT`, `COUNT` is a `bigint` |
| `SUM(Id)` | An `int` for `int`, `smallint` and `tinyint`, and past 2,147,483,647 an error. Write `SUM(CAST(Id AS bigint))` for more |
| `CAST(Live AS nvarchar(5))`, `CONCAT(Live, '')` | A `bit` as text or as a number is 1 or 0, not `true` or `false` |
| `CAST(Ref AS varchar(36))` | A `uniqueidentifier` as text is in upper case. Fewer than 36 characters is refused |
| `ORDER BY` | `NULL` comes first when ascending, and last when descending |
| `CONVERT(varchar(10), Day, 101)` | The style says how a date is written: 23, 101 to 105 and 110 to 112 for a date, 20, 21, 25, 120, 121 and 126 for a date and a time, 8, 24 and 108 for a time. The styles for a date also read one from text |

These forms of its own are read too:

| SQL | What it means here |
|---|---|
| `TOP (10)`, `TOP (@n)` | The same as `TOP 10`. `PERCENT` and `WITH TIES` are refused |
| `[chalk].[main].[trades]` | A name may begin with the database the connection named, and no other |
| `WITH (NOLOCK)` | Accepted, and `READUNCOMMITTED` too: ChalkQL takes no locks. Any other hint is refused |
| `SET NOCOUNT ON; SELECT …` | Settings may come before a statement. They last for the connection, or for the one call when the statement has parameters |
| `GETDATE()`, `SYSDATETIME()` | The time now in UTC, as on a SQL Server set to UTC. `GETUTCDATE()` and `SYSUTCDATETIME()` give the same |
| `DATEDIFF(day, a, b)` | How many midnights are between them. Also by year, quarter, month, hour, minute and second. `week` is refused |
| `ISNULL(a, b)` | `b` where `a` is `NULL`, converted to the type of `a` |
| `STRING_AGG(a, ',') WITHIN GROUP (ORDER BY b)` | A row where `b` is `NULL` comes first when ascending, and last when descending |
| `CAST(1 AS bit)` | True, as any number but 0 is. Text may be `'1'`, `'0'`, `'true'` or `'false'` |
| `CAST(a AS nvarchar(max))`, `CONVERT(datetime2(3), a)` | The types `bit`, `uniqueidentifier`, `nchar`, `nvarchar`, `varchar(max)`, `varbinary(max)`, `time`, `datetime2` and `datetimeoffset` are read. `money`, `datetime`, `smalldatetime` and `float(24)` are not |
| `a & b`, <code>a &#124; b</code>, `a ^ b`, `~a` | The [bits of whole numbers](#bits-of-a-whole-number), or of two `bit`s, with SQL Server's precedence: `&`, <code>&#124;</code> and `^` go with `+` and `-`, from left to right |
| `ROUND(a, 2, 1)` | Cut to two places, not rounded. The third argument must be written as a number |
| `DATEPART(millisecond, At)`, `DATEPART(microsecond, At)` | The fraction of a second, for a date and a time. For a `time` alone it is refused |
| `YEAR`, `MONTH`, `DAY`, `IIF`, `CHARINDEX`, `TRY_CONVERT`, `!=` | As in SQL Server |

What is not read is refused, by name: any other style, a set that stands for more than 64 patterns, `[^` between
two `%` signs, and a pattern taken from a column.

**Two answers stay ChalkQL's:**

- **Text is compared as it is written.** `'jpy' = 'JPY'` is false, and so is `'JPY ' = 'JPY'`, in a filter, a
  `LIKE`, a join and a group. Most SQL Servers ignore case, and none counts spaces at the end in an `=`. To
  ignore case, write `LOWER(Symbol) = 'jpy'`.
- **An average keeps its fraction.** `AVG` of 1 and 2 is 1.5, where SQL Server gives 1 for whole numbers. For
  its answer, write `CAST(AVG(Lots) AS int)`.

This is for a client's statement alone. A policy's rules, the functions you register and SQL that reaches
ChalkQL any other way mean what they do in the rest of this guide.

### From Java

Microsoft's JDBC driver connects as it does to SQL Server, with a connection key as the password:

```java
String url = "jdbc:sqlserver://chalk.example:1433;databaseName=chalk;encrypt=true";
try (Connection connection = DriverManager.getConnection(url, "alice", key)) { … }
```

| A program calls | What it gets |
|---|---|
| `setAutoCommit(false)`, `commit`, `rollback` | Accepted. Nothing changes data, so there is nothing to commit or undo |
| `setTransactionIsolation` | `READ_COMMITTED` and `READ_UNCOMMITTED` are accepted. The others are refused: two statements may see different rows |
| `setSavepoint` | Refused |
| `setMaxRows` | That many rows at most. The rest are not read |
| `setMaxFieldSize` | Accepted and not applied: text and bytes are sent whole |
| `getSchema`, `setCatalog` | The schema a bare table name belongs to; the database the connection named, and no other |
| A scrollable or updatable result, `selectMethod=cursor` | Refused: there are no cursors |
| `lockTimeout` in the URL | Accepted and not applied: ChalkQL takes no locks. A database under it waits as your own connection pool says. Use `queryTimeout` to limit the whole statement |
| `setString` for a UUID | Accepted as 32 hexadecimal digits in groups of 8, 4, 4, 4 and 12, with hyphens, in either case |

**Quote a name** as `"name"` or `[name]`. A text holds one statement, with any settings before it, and may end in
a semicolon.

Any client may send the same settings as SQL, such as `SET ROWCOUNT 10`. Any other setting is refused by name. A
pooled connection starts again without any.

### From DBeaver

DBeaver connects through Microsoft's JDBC driver, added to it as a driver of your own:

1. In **Database → Driver Manager**, click **New**. Leave the driver type as *Generic*, and fill in:
   - **Driver Name**: `ChalkQL`
   - **Class Name**: `com.microsoft.sqlserver.jdbc.SQLServerDriver`
   - **URL Template**: `jdbc:sqlserver://{host}[:{port}][;databaseName={database}]`
2. On the **Libraries** tab, click **Add File** and choose the driver's jar.
3. Make a connection with that driver, with your user name and a connection key as the password.
4. Turn on **Read-only connection** in the toolbar. DBeaver then greys out its buttons that add and delete rows.

**What works**: schemas, tables, columns with their types, keys, relations, indexes and the diagram; a table's data,
with paging, row counts, filters and sorting; and queries in the SQL editor. **An edit is refused**, with or
without step 4, and DBeaver shows why. The cell stays marked as unsaved until you cancel it.

**What shows an error** is what ChalkQL has none of: the *Sequences*, *Synonyms* and *Table Triggers* folders, and
a table's description when you open its properties. Close the box and carry on. A server that has
[SQL Server's own tables](#sql-servers-own-tables) shows none of these errors.

**DBeaver's own *SQL Server* connection needs those tables.** It reads `sys` as it connects, and stops where there is
none. Where there are, use either: that one needs no driver of your own, and does all of the above. Its folders for
what ChalkQL has none of are empty, and every table's size is 0 bytes. Two of its pages show an error: *Sessions*, under
*Administer*, and *Source*, for an index.

### SQL Server's own tables

Many tools that read SQL Server do it through its catalog: `sys.tables`, `sys.columns`, `OBJECT_ID`. A host can
turn these on:

```csharp
new ChalkTdsOptions
{
    // …
    SystemTables = true,
}
```

**It is off unless you ask.** A statement that reads `sys` is then refused, but for those Excel and Microsoft's JDBC
driver are known to send, which are answered either way.

| There are | With what in them |
|---|---|
| `schemas`, `tables`, `objects`, `columns`, `types`, `key_constraints`, `indexes`, `index_columns`, `foreign_keys`, `foreign_key_columns` | The catalog, as the caller may see it |
| `all_objects`, `all_columns`, `system_objects`, `system_columns`, `system_views` | The same, and these tables themselves. `sys.system_views` lists every one there is |
| `extended_properties` | A column's description, as `MS_Description`: which aggregates it is for |
| `partitions`, `allocation_units`, `dm_db_partition_stats` | A table's row count. Pages are 0 |
| `databases`, `server_principals`, `database_principals` | One row: the database the connection named, and the caller |
| `sysobjects`, `syscolumns`, `systypes`, `sysindexes`, `sysindexkeys`, `sysforeignkeys`, `sysdatabases`, `sysusers` | The same, by their older names |
| `views`, `procedures`, `parameters`, `triggers`, `sequences`, `synonyms`, `check_constraints`, `default_constraints`, `computed_columns`, `identity_columns`, `sql_modules`, `table_types`, `filegroups`, `database_files` and others like them | Nothing: ChalkQL has none |

Each has the columns SQL Server 2022 gives it. A value ChalkQL does not have is `NULL`.

**These functions answer from the same tables:** `DB_NAME`, `DB_ID`, `SCHEMA_NAME`, `SCHEMA_ID`, `OBJECT_ID`, `OBJECT_NAME`,
`OBJECT_SCHEMA_NAME`, `COL_NAME`, `COLUMNPROPERTY`, `TYPE_ID`, `TYPE_NAME`, `ORIGINAL_LOGIN`, `SERVERPROPERTY`,
`SQL_VARIANT_PROPERTY`, `HAS_PERMS_BY_NAME`, `QUOTENAME`, `fn_listextendedproperty`, `@@VERSION`, `@@SERVERNAME` and `@@TRANCOUNT`.

**What a caller can learn** is what every client is told (see [What a caller sees](#what-a-caller-sees)):

- **A table or column that is not theirs is in none of these**, and nor is a key, index or relation that names one.
  `OBJECT_ID` gives `NULL` for it, as for a table there is not.
- **Under an access policy every table has 0 rows**: a count would be of every caller's.
- **Nothing of the policy is there**: no condition, mask or value. A masked column is listed like any other.
- **No dates, and no other person**: not who else is connected, or who else there is.
- **An `object_id` is made from the table's name**, so it is the same each time and leaves no gap where one is hidden.
  Two people may see different numbers for a table in the rare case that two names make one number.

A change in what a caller may see takes effect at their next statement.

**What is refused, by name:**

- **A table, column or function that is not listed above**, such as `sys.dm_exec_sessions`.
- **A statement that reads these and your own tables together.** Read them apart.
- **`FOR XML`, `FOR JSON`, a collation of its own, and `SELECT name = value`.**
- **Any change to them.**

If your catalog has a schema named `sys`, callers read that one, and none of this is there. The log says so.

**Each set of rights in use has a small engine of its own** on your planner, from the first statement that reads `sys`
until the last connection that used it closes. Callers with the same rights share one. It takes about 8 MB of memory,
so this suits people who browse, and not thousands connected at once with rights of their own. Each new statement
takes a few tens of milliseconds the first time, and about one after that.

### Classes from the tables, with EF Core

EF Core writes C# classes from a database's tables, and reads them through SQL Server's own, so a host has to
[turn those on](#sql-servers-own-tables):

```bash
dotnet ef dbcontext scaffold Name=ConnectionStrings:Desk Microsoft.EntityFrameworkCore.SqlServer --no-onconfiguring
```

`Name=` and `--no-onconfiguring` keep your connection key out of the code it writes. It finds the tables and columns
you may see, with their types, keys, relations and indexes. `--table` and `--schema` work. It warns that you lack
`VIEW DEFINITION` rights, which is so: it cannot tell what else there is.

**To query from a program, prefer ChalkQL's own provider** (see [EF Core: LINQ over ChalkQL](#ef-core-linq-over-chalkql)).
The written classes compile, and ordinary queries answer through Microsoft's provider: filters, joins, `Include`,
groups, counts, pages, dates, flags and text. These fail with an error:

| LINQ | Why |
|---|---|
| `Math.Sign(t.Qty)` of a `long` | `SIGN` of a `bigint` is a `bigint`, as in SQL Server, and the provider reads an `int` |
| `EF.Functions.Collate(…)` | ChalkQL compares text as it is written. Write `t.Symbol.ToLower() == "jpy"` |
| `t.Clock.Millisecond` of a `TimeOnly` | Not read. A `DateTime`'s is |
| `SaveChanges` and `BeginTransaction` | ChalkQL only reads |

### Behind a load balancer

The balancer must pass TCP through untouched, since TLS begins inside the protocol. It then opens a connection
of its own, so the address the server sees is the balancer's, and no connection matches its owner's sign-in.
Have the balancer send the client's address in a **PROXY protocol** header, and name the balancer:

```csharp
kestrel.ListenAnyIP(1433, listen =>
{
    listen.UseProxyProtocol(IPNetwork.Parse("10.0.0.5/32"));
    listen.UseChalkTds();
});
```

- **Turn the header on in the balancer**, in version 1 or 2: `send-proxy-v2` in HAProxy, `proxy_protocol on` in
  nginx's stream module, *Proxy protocol v2* on an AWS Network Load Balancer's target group.
- **Name the balancers and nothing else.** The header is believed from those addresses alone, and anyone at one
  of them can claim any address.
- **From a balancer it is required.** A connection without it is closed, and the log says so.
- **From anyone else it claims nothing.** A direct connection is judged by its own address.
- **The page must see the same address.** Behind the same kind of balancer, call `UseProxyProtocol` on its port
  too, before `UseHttps`. Behind a proxy that speaks HTTP, use ASP.NET Core's forwarded-headers middleware with
  your known proxies.

### Deploying on Linux

Run the host as a systemd service, with the planner beside it or on its own machine (see
[Deploying the planner independently](#deploying-the-planner-independently)):

```ini
# /etc/systemd/system/chalkql.service
[Unit]
Description=ChalkQL for Excel
After=network-online.target

[Service]
User=chalkql
WorkingDirectory=/opt/chalkql
ExecStart=/opt/chalkql/MyHost
Environment=ASPNETCORE_ENVIRONMENT=Production
Environment=Kestrel__Endpoints__Https__Url=https://0.0.0.0:443
Environment=Kestrel__Endpoints__Https__Certificate__Path=/etc/chalkql/tls.crt
Environment=Kestrel__Endpoints__Https__Certificate__KeyPath=/etc/chalkql/tls.key
AmbientCapabilities=CAP_NET_BIND_SERVICE
Restart=on-failure
NoNewPrivileges=true
ProtectSystem=strict
ReadWritePaths=/var/lib/chalkql

[Install]
WantedBy=multi-user.target
```

Open 443 for the page and 1433 for the endpoint. Keep the Data Protection key ring, which seals the page's
cookies, and the key store under `/var/lib/chalkql`, or somewhere else that survives a restart.

### Setting Excel up

1. Sign in at your sign-in page, create a connection key, and copy it.
2. **On Windows:** *Data → Get Data → From Database → From SQL Server Database*. Type the host, or `host,port`
   when the port is not 1433. **On a Mac**, whose Power Query does not list SQL Server: *Get Data → Blank Query*,
   then `= Sql.Database("host,port", "chalk")`.
3. Choose *Database* credentials (*Basic* on a Mac): your user name, and the key as the password. Leave the
   connection encrypted.
4. Pick a table in the Navigator, and shape it as usual.

The desktop must trust the certificate, as it must a web page's. To stop using a machine, revoke its key.

**What Power Query folds.** Filters, sorting, first rows, chosen columns, grouping, merges, appending, pivots,
and the common text, number and date steps reach ChalkQL as SQL. *View Native Query* on a step shows it. A
step Power Query cannot fold reads the rows it needs and works them out in Excel. A form nobody has recorded
is refused, naming it.

## UTF-8 strings

Inside Chalk, all text is already UTF-8. A STRING column is Arrow UTF-8 data in the
engine's memory arena, and a kernel reads each value as bytes. `Utf8String` lets a host
work with those bytes directly, with no .NET `string` in between. It is a readonly
struct over `ReadOnlyMemory<byte>`. Its equality, hashing and ordering compare **raw
bytes** (*ordinal byte* order). That is the same order as Chalk's binary collation and
as Arrow's:

```csharp
public sealed record Symbol(Utf8String Ticker, Utf8String? Label, long Rank);

// Reading a result without decoding anything you did not ask to decode. The convention is the
// span: GetUtf8 gives one cell as a ReadOnlySpan<byte> over the batch's own buffer, whichever
// layout the column arrived in, and the compiler keeps it inside the batch's lifetime.
var watched = new Dictionary<string, double>(Utf8StringComparer.ForString) { ["BTCUSDT"] = 0.4 };
var byBytes = watched.GetAlternateLookup<ReadOnlySpan<byte>>();

await foreach (var batch in engine.QueryAsync("SELECT ticker FROM symbols"))
{
    var column = batch.Column(0);
    for (var i = 0; i < batch.Length; i++)
    {
        ReadOnlySpan<byte> ticker = column.GetUtf8(i);            // no copy, no string
        if (byBytes.TryGetValue(ticker, out var weight)) { … }   // a string-keyed dictionary, asked in bytes
        if (ticker.TextEquals("ETHUSDT")) { … }                  // compared with a string, without making one
    }
}
```

It applies in four places. Everywhere it does, `string` still works, and still costs
what it always did:

- **A POCO property** of type `Utf8String` or `Utf8String?` maps to STRING. Its bytes
  are copied, not converted. `byte[]` and `ReadOnlyMemory<byte>` still map to BINARY:
  the `Utf8String` type is what says "this is text". Such a column is binary-collated,
  so keys, indexes, foreign keys and the build-time checks all compare bytes.
- **A Tier 1 user function** (see [Functions](#functions)) takes a STRING as a
  `ReadOnlySpan<byte>`. These are the value's own bytes, lent for the call, and the
  compiler keeps them inside it. The function may return a `ReadOnlySpan<byte>` too — a
  slice of its input, or of a buffer it owns — which is copied into the result column
  before the next call. Or it may return a `Utf8String` over its own memory. A delegate
  is never handed a `Utf8String` over the engine's memory. Registering one for a
  parameter is refused when the engine is created, because the function could keep that
  value past the call, and the engine reuses the memory. A span has no NULL, so a
  non-strict function, which sees every NULL, takes a STRING parameter as `string?`.
- **Reading a result.** `GetUtf8(int)` gives a cell as a `ReadOnlySpan<byte>`, on any
  Arrow string array. That covers the view layout a STRING column arrives in by default,
  the classic layout a host can ask for with `ChalkEngineOptions.Output.Strings`, and
  the large layout a host's own batch may carry. `TryGetUtf8` also says whether the cell
  was NULL. A batch never hands out a borrowed `Utf8String`: the span cannot outlive the
  batch, and `ToUtf8String()` on it makes a copy you can keep. Inside a Tier 2 kernel,
  the same thing is `ColumnView.VarValue(row)`, which is a span too.
- **Looking a result up.** `Utf8StringComparer.ForString` (for a dictionary keyed by
  `string`) and `Utf8StringComparer.Ordinal` (for one keyed by `Utf8String`) support
  .NET's alternate-key lookups. So the collection's
  `GetAlternateLookup<ReadOnlySpan<byte>>()` can look up a batch's bytes without making
  a string, and without allocating anything. A `string` key costs a conversion on every
  insert and on every lookup by `string`; that is the price of meeting bytes. A lookup
  by bytes costs nothing. `TextEquals` compares a span with a `string` in the same way,
  and `Utf8Hash` is the hash that every form shares.

**The lifetime rule.** A span from `GetUtf8` cannot outlive its batch, and a span handed
to a delegate cannot outlive the call. The compiler refuses to store or capture either
one. That is why a batch hands out bytes and never a borrowed `Utf8String`, and why a
delegate is never handed one. A borrowed `Utf8String` could be kept after its buffer was
reused, and then read again. No `Utf8String` you meet is borrowed. One you construct
yourself, copy out of a span with `ToUtf8String()`, or read back from a composite owns
its memory, and outlives everything.

`ToString()` is the one place a .NET string is made, and you are the one who calls it.
`Utf8String` deliberately does not do two things:

- It is not culture-aware. Casing, culture collations and `LIKE` with non-ASCII case
  folding stay on the string kernels, which decode text when they must.
- It does not validate when it is constructed. Bytes are checked with `Utf8.IsValid`
  exactly where they enter a column. So an Arrow buffer never holds invalid UTF-8, and
  nothing later pays to check again.

One sharp edge: `Utf8String` converts implicitly from `byte[]`. So a `null` in the other
branch of a conditional binds to *that* conversion, and
`Utf8String? x = flag ? value : null` is never null. Wherever a value may be absent,
write the NULL out: `Utf8String? x = default; if (flag) { x = value; }`.

## Identifiers

Unquoted identifiers keep their case, but match regardless of case. So `SELECT Symbol FROM
Bars` finds a `symbol` column and names the output field `Symbol`.

Double quotes make an identifier exact, as in PostgreSQL and Oracle. `"symbol"` reads that
column, and `"Symbol"` is refused with the spelling to use:

```text
"Symbol" is spelled "symbol": a name in double quotes is matched exactly, and one without them in any case
```

- **Every name follows this rule**: a catalog, schema, table, column or function, and a name the
  statement itself gives, after `AS` or in `WITH`. A name that `WITH` gives is found before a table of
  that name.
- **ChalkQL's own functions**, such as `UPPER`, are found in any case, quoted or not.
- **A policy's conditions and masks** are matched exactly, quoted or not. One that names a column in another
  case is refused when the catalog is registered.
- **A client of the [SQL Server endpoint](#excel-chalkql-as-a-sql-server)** may write a name in any case, in brackets
  or quotes, as SQL Server's clients expect.
- **Two names in one place may not differ only in case**: two tables of a schema, or two columns of a table.
  A database may have both `"Emp"` and `emp`. `DiscoverTables` refuses the pair and names both, and
  `AddTable("staff", "Emp")` gives one of them another name.

SQL reserves a few hundred words, among them ordinary .NET property and database names
such as `Open`, `Close`, `At`, `Value`, `Year` and `national`
([the list](../dotnet/src/Chalk.Entitlements.Tenancy/ReservedWords.txt)). You do not
rename anything to suit it:

- **A reserved word that names a schema, table or column is read as that name**, quoted
  or not, in a statement and in a policy's conditions, masks and placeholders. Where the
  parse stops at such a word, ChalkQL quotes it in the catalog's spelling and parses
  again, so text that parsed before means what it meant.

  ```sql
  SELECT symbol, ts, close - open AS change FROM bars WHERE at > @since
  ```
- **The names ChalkQL writes into a policy itself**, such as a tenancy column in the row
  predicate or a column filled into a mask template, are quoted where they need it.
- **A reserved word straight after `AS` is the name you are giving**, and is that name wherever
  the statement uses it. `SELECT YEAR(ts) AS year, SUM(qty) AS value FROM trades GROUP BY
  YEAR(ts) ORDER BY year` needs no quotes, and its columns are called `year` and `value`.
- **A reserved word that names nothing** is refused, saying so and how to quote it.
- **A column named for a unit of time**, such as `day` or `month`, is that column in
  `DATE_TRUNC('month', day)`: the unit is the text before it.
- **A word SQL reads as a function without parentheses** (`USER`, `CURRENT_USER`,
  `CURRENT_DATE`, `CURRENT_TIMESTAMP`, `LOCALTIME` and their kin) is the function wherever
  it is written unquoted, so it never reaches a column of the same name. Where such a
  column is in scope, or a name you gave after `AS`, the statement or condition is refused
  as ambiguous. Quote the name to read the column: `WHERE "User" = 'ann'`.

## SQL dialect

By default, statements are standard SQL, with `!=` for `<>` and `%` for `MOD` as most
databases have them. Some familiar non-standard forms need a dialect that allows them:
`GROUP BY` on a `SELECT` alias, and `OFFSET` before `LIMIT`. A statement asks for one like
this:

```csharp
await engine.PrepareAsync(
    "SELECT UPPER(currency) AS code, COUNT(*) AS n FROM usd_rates GROUP BY code",
    new PrepareOptions { Conformance = SqlConformance.Lenient });
```

`PrepareOptions` is a record. So you make a variant from a base with `with`, instead of
copying it field by field, and an option added later is carried along:

```csharp
var reporting = new PrepareOptions { IncludePlanText = true, IncludeRedactedSql = true };
var lenient = reporting with { Conformance = SqlConformance.Lenient };
```

`SqlConformance` names a Calcite *conformance level*: a set of rules for which SQL is
accepted. It has a member for each level the sidecar's Calcite has: `Default`,
`Lenient`, `Babel`, `Strict92`, `Strict99`, `Pragmatic99`, `Strict2003`,
`Pragmatic2003`, `MySql5`, `Oracle10`, `Oracle12`, `SqlServer2008`, `Presto`,
`BigQuery`. You choose it per statement, so one engine can serve queries written to
different rules. Stricter levels reject more, not less. For example, SQL:2003 requires a
`FROM` clause, so `SELECT 1` fails under `Strict2003` and plans under `Default`. The three
`Strict` levels also refuse `!=` and `%`, and the two for Oracle refuse `%`, which Oracle does
not have. At every level, a column of a grouped query must be grouped by or aggregated.

`SqlConformance` and `SqlLibrary` (both in `Chalk.Catalog`) are names, not numbers.
`SqlConformance.Lenient.Name` is `"LENIENT"`, Calcite's own constant, and that name is
what travels to the sidecar. If a newer Calcite adds a level or a library before ChalkQL
has a member for it, you can still use it, as `SqlConformance.Named("…")` spelled the
way Calcite spells it. `engine.PlannerInfo.Conformances` and `.Libraries` list what the
sidecar has. A name it does not have is refused: at prepare for a statement, and when
the engine is created for a source's `DialectProfile`.

Identifier quoting and case sensitivity are *not* part of the dialect. They are the same
under every level, `Babel` included (see [Identifiers](#identifiers)).

### Functions that need no library

A function has a place in every statement, with no function library to ask for, when the
databases that have it agree on what it means. Where they disagree, as on `CONCAT` and
`SUBSTR`, you name the one you mean: `Libraries = [SqlLibrary.Postgresql]`. Beside standard
SQL's own functions, these need none:

| Function | What it gives |
|---|---|
| `LENGTH(x)` | The number of characters, as `CHAR_LENGTH(x)`, where MySQL alone counts bytes. Of [bytes](#bytes), how many there are. |
| `LEFT(x, n)`, `RIGHT(x, n)` | The first and last characters ([below](#text-cut-to-a-length)), or [bytes](#bytes). |
| `ILIKE`, `STARTS_WITH`, `ENDS_WITH`, `LTRIM`, `RTRIM` | As PostgreSQL and DuckDB have them. |
| `IFNULL(x, y)`, `NVL(x, y)` | `y` where `x` is NULL, as `COALESCE(x, y)`. |
| `IF(c, x, y)` | `x` where `c` is true, and `y` where it is false or NULL. |
| `GREATEST(…)`, `LEAST(…)` | The greatest or least of its arguments. |
| `POW(x, y)` | `POWER(x, y)`. |
| `BITAND(x, y)`, `BITOR(x, y)`, `BITXOR(x, y)`, `BITNOT(x)` | Whole numbers bit by bit, for flags ([below](#bits-of-a-whole-number)). |
| `TRUNC(x)`, `TRUNC(x, n)` | `TRUNCATE`, for numbers. For a date, write `DATE_TRUNC`. |
| `DATE_TRUNC('month', x)` | The start of the year, quarter, month, week, day, hour, minute or second that holds `x`, in `x`'s own type. A week starts on a Monday. Write the unit out: it may not be a column or a parameter. |
| `STRING_AGG(x, ', ' ORDER BY y)`, `ARRAY_AGG(x ORDER BY y)` | A group's values as one text or one array ([below](#listagg-string_agg-and-array_agg)). |
| `BOOL_OR(x)`, `BOOL_AND(x)` | Whether any row's `x` is true, or every row's ([below](#bool_or-and-bool_and)). |
| `MAX_BY(value, key)`, `MIN_BY(value, key)` | The value in the row with the greatest or the least key ([below](#max_by-and-min_by)). |

`CAST(x AS TEXT)` is `CAST(x AS VARCHAR)`. `ANY_VALUE(x)` gives the least of a group's values,
so it is the same on every run, and is NULL only where the group has no value. `FLOOR`,
`CEIL`, `ROUND` and `TRUNCATE` of a whole number give it back, and `ROUND(1250, -2)` is
`1300`.

You cannot declare a function of your own by any of these names ([Functions](#functions)).

### `LIKE`

`string LIKE pattern [ESCAPE escape]` follows the SQL standard, which is also what
Calcite does:

- `%` matches any run of characters, and `_` matches exactly one. (A character is a code
  point.)
- Matching is case-sensitive.
- A `NULL` on either side gives `NULL`.
- There is no escape character unless `ESCAPE` names one. So a backslash is an ordinary
  character in `LIKE 'KB\_%'`.

An escape is exactly one character, and in the pattern it must be followed by `%`, `_`
or itself. Anything else is refused rather than guessed at: a pattern that ends with its
escape, an escape before an ordinary character, `ESCAPE '!!'`, or `ESCAPE ''`. A literal
is refused when the statement is prepared, as a validation error with its position. A
parameter's value is refused when the statement is executed. The escape itself must be a
literal. PostgreSQL and DuckDB each accept some of these, and they disagree about what
they mean. Refusing them is what keeps the answer the same wherever the `LIKE` runs.

The result does not depend on where the table lives. When a statement names no escape, a
`LIKE` pushed to PostgreSQL is written with `ESCAPE ''`, because PostgreSQL's default
escape is a backslash. DuckDB has no default escape, like Chalk. A bare prefix — a
pattern's literal start and one trailing `%` — is a lookup on an ordered or prefix
index, with or without an `ESCAPE` clause.

`string ILIKE pattern [ESCAPE escape]` (and `NOT ILIKE`) is `LIKE` that ignores case. It
folds case the way `LOWER` does: culture-invariant, one character to one character. So
`x ILIKE p` is `LOWER(x) LIKE p`, with `p`'s literal characters lowered too. For
example:

- `É` matches `é`, `Σ` matches `σ`, and the Kelvin sign matches `k`;
- `ß` does not match `SS`, and the Turkish capital `İ` does not match `i`.

`%`, `_` and the escape are read as written, and the escape rules are the same as
`LIKE`'s. `ILIKE` needs no function library.

Databases disagree about case. PostgreSQL folds case by its database's locale (ASCII
only under `C`). DuckDB folds a Turkish capital that `LOWER` leaves alone. Calcite's own
runtime folds ASCII only. So Chalk always evaluates an `ILIKE` itself, over the rows a
source returns, and no index answers it, because an index is case-sensitive.

### A subquery for one value

A subquery may stand where a value does, in a select list, a condition or an order:

```sql
SELECT o.id, (SELECT c.name FROM customers c WHERE c.id = o.customer_id) AS customer
FROM orders o
```

It gives its value where it has one row, NULL where it has none, and an error where it has
more: "A subquery that stands for one value gave more than one row." SQLite gives the first
row's value instead. ChalkQL does not, even for a table in SQLite.

- **A second row is an error only where the statement asks about it.** If one customer is
  listed twice, an order of theirs fails the statement above. The same statement with
  `WHERE o.id = 7` fails only if order 7 is theirs. A branch of a `CASE` that is not taken
  does not fail either.
- **A subquery inside another** is worked out for every row of the one around it. So a second
  row there may be an error, even if no row of the outer query uses it.
- **Declare the table's key.** If the subquery compares a declared key with `=`, as `c.id`
  above, it has one row at most, and it is planned as an ordinary join with nothing to count.
- **An array, a composite value or an interval** needs a subquery that a key holds to one row,
  or that ends with `LIMIT 1`. Any other is refused when the statement is prepared.

In a standing view, an update that finds a second row fails, and the view keeps what it had.

### `ASOF JOIN`

An `ASOF JOIN` pairs each left row with the last right row its `MATCH_CONDITION` allows,
such as the rate in force when a trade was made. Its `ON` takes equalities between the
two inputs. It also takes a condition on one input, which filters that input:

```sql
SELECT t.id, r.rate
FROM trades t
ASOF JOIN fx_rates r MATCH_CONDITION t.ts >= r.ts ON r.currency = 'EUR'
```

Here only euro rates can be the match. A condition on the left input filters the left
input of an `ASOF JOIN`. In a `LEFT ASOF JOIN` it is refused, because a left row that
fails it must still appear, with NULLs; put it in `WHERE` instead. Qualify each column
in `ON` with its input's alias, so ChalkQL can tell which input a condition is on.

A key may be a row of columns, `ON (c.book, c.asset) = (k.book, k.asset)`. The match may
be on a column the left side computes, such as each day's close in a `WITH` block:

```sql
WITH days (trading_day, closes) AS (
  VALUES ('2026-10-11', TIMESTAMP '2026-10-12 00:00:00'),
         ('2026-10-12', LEAST(TIMESTAMP '2026-10-13 00:00:00', CAST(@now AS TIMESTAMP(9))))
)
SELECT d.trading_day, k.asset, c.qty
FROM days d
CROSS JOIN positions k
ASOF JOIN position_changes c MATCH_CONDITION c.ts <= d.closes ON c.asset = k.asset
```

`MATCH_CONDITION` itself compares a column of each input, so compute the value in the
input, as here, rather than writing the expression in it.

Over a long log, an `ASOF JOIN` need not read the whole log. If the right input is an
in-process table with an ordered index on its `ON` columns and then its time, such as
`(asset, ts)`, ChalkQL may seek the index once for each distinct key and time on the left,
and read one row each time. It chooses by cost, so a short table is still read. While it
searches for a plan, the planner's row estimates can be far from the final plan's, so once the
search is over it prices each plain `ASOF JOIN` again on the final numbers and seeks wherever
that is cheaper. The plan's stage list then says `as-of seeks after search`, and how many. A
condition that fixes a key column, like `ON r.currency = 'EUR'`, is part of each seek. A match with `>=`
or `>` reads the index backwards, which needs an index that can read backwards from any
point: POCO's own indexes can, and Akade's cannot, so with Akade only `<=` and `<` seek.
Where several rows share the keys and the closest time, the seek takes the first it reaches
in the index, and a plain join the first in the table. An index whose key ends with a unique
column has no such ties.

### `GROUPING SETS`, `ROLLUP` and `CUBE`

A statement can total by several groupings at once. `GROUP BY ROLLUP(asset, book)` gives a
row for each asset and book, a subtotal for each asset, and a grand total. `CUBE(asset, book)`
gives every combination, and `GROUPING SETS ((asset), (book), ())` gives exactly the ones you
list. Several in one `GROUP BY` multiply: `ROLLUP(asset, book), ROLLUP(venue)` is six
groupings. The input is read once, however many groupings there are.

In a subtotal, a key the row is not grouped by is NULL. `GROUPING(key, …)` tells that NULL
from a NULL in the data. It has a bit for each key, the first the most significant, set where
the row's grouping leaves that key out. So it labels subtotals, and in `HAVING` it picks
groupings:

```sql
SELECT CASE WHEN GROUPING(asset) = 1 THEN 'all' ELSE asset END AS asset,
       venue, SUM(qty) AS qty
FROM positions
GROUP BY GROUPING SETS ((asset, venue), (venue))
```

`GROUPING_ID` is the same function, and `GROUP_ID()` numbers a grouping you list twice. A
`DISTINCT` aggregate, such as `COUNT(DISTINCT venue)`, is refused with grouping sets: write
each grouping as its own `GROUP BY`, and join them with `UNION ALL`. Grouping sets are
computed in the host, never by a source. Under an access policy, every group of every grouping
has the policy's minimum size.

### A `WITH` block used more than once

A statement that reads one `WITH` block several times, such as one `UNION ALL` branch for each
level of total, computes the block once for each execution. ChalkQL keeps its rows and gives every
use the same rows. The same goes for any part of a plan that repeats: a derived table joined to
itself, or a subquery written twice. A table read on its own, even filtered, is cheaper to read
again than to keep, so it is still read at each use. The kept rows count against the execution's
memory budget, `ArenaOptions.MaxBytes`.

### The current time

`CURRENT_TIMESTAMP`, `LOCALTIMESTAMP`, `CURRENT_DATE`, `CURRENT_TIME` and `LOCALTIME` read
one instant for each execution. It is taken from `ExecutionOptions.TimeProvider` when the
execution starts, so every row and every operator see the same value, and the next
execution reads its own:

```sql
SELECT symbol, price FROM trades
WHERE ts >= CURRENT_TIMESTAMP - INTERVAL '5' MINUTE
```

ChalkQL has no session time zone, so the instant is read as a UTC wall clock.
`CURRENT_TIMESTAMP` and `LOCALTIMESTAMP` are the same `TIMESTAMP`, `CURRENT_DATE` is the
date in UTC, and `CURRENT_TIME` and `LOCALTIME` are the same `TIME`, the timestamp's time
of day. A timestamp or a time has precision 6, microseconds, unless you write one: up to 9
for a timestamp, `CURRENT_TIMESTAMP(9)`, and up to 6 for a time, `CURRENT_TIME(0)`. A remote
source is never sent the current time, so it cannot use a "now" of its own. A comparison
with it is made in the host.

### The date of a timestamp with a time zone

A `TIMESTAMP WITH TIME ZONE` is read in UTC, wherever its table is: its date, its time of
day, and the day or the month after it. `CAST(placed_at AS DATE)` for 1 February 02:30 UTC
is 1 February, also over a database whose session is in New York. Compared with a
`TIMESTAMP` or a `DATE`, that side is read as UTC too.

PostgreSQL and DuckDB are told the zone in the statement, `AT TIME ZONE 'UTC'`, so they
still do the work, and their `TimeZone` setting changes nothing. Any other database would
read its session's zone, so ChalkQL reads the timestamp itself.

To find one day's rows, compare the column with two bounds, which can use an index on it:

```sql
WHERE placed_at >= DATE '2026-02-01' AND placed_at < DATE '2026-02-02'
```

Or index the date. PostgreSQL takes this index and uses it for `CAST(placed_at AS DATE)`:

```sql
CREATE INDEX ON orders (CAST(placed_at AT TIME ZONE 'UTC' AS DATE));
```

### Bits of a whole number

Where a column holds several flags in one number, test and set them by name:

| To ask | Write |
|---|---|
| Is any of these flags set? | `BITAND(rights, 6) <> 0` |
| Are all of them? | `BITAND(rights, @wanted) = @wanted` |
| What with these set as well? | `BITOR(rights, 4)` |
| What with these cleared? | `BITAND(rights, BITNOT(4))` |
| Which flags differ? | `BITXOR(rights, default_rights)` |

They take whole numbers, and refuse a DECIMAL, a double and [bytes](#bytes). Two types give the
wider one. The sign is a bit like the others, so `BITNOT(6)` is `-7`, and `BITAND` with a
negative mask keeps the high bits. A NULL gives NULL.

Use them in a [policy](#entitlements) as in a statement:
`RowPredicate = "BITAND(rights, @ctx.mask) <> 0"`. They never fail, so a statement's own
bitwise filter reaches the database beside the policy's.

The operators `&`, `|` and `^` are refused, naming these functions. Databases read them
differently: `1 | 3 & 4` is 1 in MySQL and 0 in PostgreSQL, and `^` is a power in PostgreSQL
and DuckDB. Only a client of the [SQL Server endpoint](#where-answers-follow-sql-server) may
write them, and they mean what they do there.

SQLite, DuckDB, PostgreSQL, MySQL and Oracle are sent those they have
([the table](#adonet--a-real-database) says which); ChalkQL works out the rest. An index on the
column doesn't serve a filter like these. Keep a flag you often search by in a column of its own.

### Where `NULL` comes in an order

`ORDER BY price` puts `NULL` last, and `ORDER BY price DESC` puts it first. Write `NULLS FIRST` or
`NULLS LAST` after a key to say otherwise. Either way, the order is the same over every source,
whatever the database does by itself. So a statement is portable with the clause or without it.

Two places have a rule of their own:

- The keys inside [`LISTAGG`, `STRING_AGG` and `ARRAY_AGG`](#listagg-string_agg-and-array_agg) put
  `NULL` last with `DESC` too.
- A client of the [SQL Server endpoint](#where-answers-follow-sql-server) gets SQL Server's order.

What a database is sent depends on its profile:

- **`SupportsNullOrderingClause = true`** says that the database takes `NULLS FIRST` and `NULLS LAST`. It
  is sent the clause where its own order is another. All the presets say so.
- **`false`, for MySQL and SQL Server**, which have no such clause. Say where they put `NULL` themselves,
  with `DefaultNullCollation = NullCollation.Low`. MySQL is then sent `ORDER BY price IS NULL, price`, and
  SQL Server a `CASE` that does the same.
- **`false`, for any other database**, or with no `DefaultNullCollation`: ChalkQL sorts the rows itself
  where the database would put `NULL` elsewhere. The answer is right, but every row the filter keeps is
  read, even with a `LIMIT`.

A column that is never `NULL` needs none of this. Declare it so, and its order is always the database's work.

### A `NULL` with no type

A `NULL` takes the type of what it meets: the other side of a comparison, another branch of a
`CASE`, or the same column of a `UNION`. Where it meets nothing, as in `SELECT id, NULL AS note`,
the column is an `INTEGER`, as in SQL Server and DuckDB. To give it another type, write
`CAST(NULL AS VARCHAR)`.

A `NULL` gives no type to a parameter. `COALESCE(@x, NULL)` is refused until something else says
what `@x` is.

### Text cut to a length

`CAST(x AS VARCHAR(n))` keeps the first `n` characters, whether `x` is a column, a parameter or
a constant, and whichever source holds it. An emoji is one character. `CHAR(n)` cuts the same
way. A filter such as `CAST(name AS VARCHAR(4)) = 'Acme'` is still sent to SQLite, DuckDB,
PostgreSQL, MySQL and Oracle.

`LEFT(x, n)` is the first `n` characters and `RIGHT(x, n)` the last. They need no function
library, and `n` may be a number, a parameter or a column. A shorter text comes back whole. A
negative `n` is refused, because databases disagree on what it means. With `n` written as a
number, a filter on either is sent to SQLite, DuckDB, PostgreSQL and MySQL, and on `LEFT` to
Oracle too.

A `UUID` cast to `VARCHAR` is its 36 characters in lower case, whichever source holds it. A filter
on that text is sent to DuckDB and PostgreSQL, which write it the same way, and to no other source.

### Bytes

`X'ABCDEF'` is three bytes, written as pairs of hexadecimal digits, and `X''` is none. It is the
same three bytes to every source. Databases do not agree on that spelling, so ChalkQL sends each
its own: `'\xABCDEF'` as a `BYTEA` to PostgreSQL, `'\xAB\xCD\xEF'` to DuckDB, `HEXTORAW('ABCDEF')`
to Oracle, `0xABCDEF` to SQL Server.

These count and join bytes, over a column or a constant:

| Expression | What it gives |
|---|---|
| `LENGTH(b)`, `OCTET_LENGTH(b)` | How many bytes there are: 3 for `X'ABCDEF'`. |
| `LEFT(b, n)`, `RIGHT(b, n)` | The first and last `n` bytes. |
| `SUBSTRING(b FROM i FOR n)` | `n` bytes from the `i`th. |
| `POSITION(X'CD' IN b)` | The byte where the first match starts, or 0. |
| `b \|\| X'01'` | The bytes of both. |
| `OVERLAY(b PLACING X'01' FROM i)` | `b` with new bytes in place of its own. |
| `STARTS_WITH(b, X'AB')`, `ENDS_WITH(b, X'EF')` | Whether `b` starts or ends with those bytes. |
| `CAST(b AS VARBINARY(n))` | The first `n` bytes. |

A database is sent the ones it has and answers as ChalkQL does, and the rest are worked out in the
host. Bytes compare byte by byte, and a shorter value comes before a longer one it starts.

A parameter takes a `byte[]`. Beside a binary column, as in `b = @key`, that is all it needs. In a
function, write `LEFT(CAST(@key AS VARBINARY), 2)`, so that ChalkQL knows it is bytes.

Bytes and text are kept apart. `CHAR_LENGTH(b)`, `UPPER(b)`, `b = 'abc'` and `b || 'abc'` are
refused, and the message says which cast to write:

| Expression | What it gives |
|---|---|
| `CAST(b AS VARCHAR)` | The text whose UTF-8 the bytes are: `abc` for `X'616263'`. |
| `CAST(b AS VARCHAR(n))` | The same, cut to `n` characters. |
| `CAST(t AS VARBINARY)` | The text's UTF-8 bytes. |
| `CAST(t AS VARBINARY(n))` | The first `n` of them, which may end inside a character. |
| `OCTET_LENGTH(t)` | How many bytes the text takes. `CHAR_LENGTH(t)` counts its characters. |

Bytes that are not UTF-8 have no text, so the cast fails with `InvalidUtf8`, and the message does not
quote them. To get NULL instead of an error, write `SAFE_CAST(b AS VARCHAR)` and prepare the statement
with `Libraries = [SqlLibrary.BigQuery]`, or `TRY_CAST(b AS VARCHAR)` with
`Libraries = [SqlLibrary.Mssql]`.

ChalkQL makes these casts itself, because databases do not agree on them: the same three bytes are
`\xabcdef` to PostgreSQL and `\xAB\xCD\xEF` to DuckDB.

`BLOB` is another name for `VARBINARY` with no length, as `TEXT` is for `VARCHAR`. Neither keeps fewer
bytes than it is given, and neither name is sent to a database: PostgreSQL is sent `BYTEA`, SQLite and
DuckDB `BLOB`, MySQL `BINARY`, SQL Server `VARBINARY(MAX)`, and Oracle the bytes with no cast. An error
message names the type `VARBINARY`.

ChalkQL was measured against PostgreSQL, MySQL, SQLite, DuckDB and Oracle, and sends each the functions
over bytes that it answers alike. For any other database it works them out itself, unless the host says
that the database counts bytes too:

```csharp
.Dialect(DialectProfiles.Ansi.WithBinaryFunctionsCountBytes(true))
```

The conformance kit checks that claim. It is refused for a database that was measured, where it would
change nothing.

### Dates and times as text

`CAST` of a `DATE`, a `TIME` or a `TIMESTAMP` to `VARCHAR` writes it as PostgreSQL and
DuckDB do: `2026-01-08`, `12:34:56`, `2026-01-08 12:34:56`. A fraction of a second follows a
point, with its trailing zeros trimmed, and a whole second has none: `12:34:56.5`, and a
timestamp to the nanosecond where its precision holds one. Cast back, the text is the same
value. ChalkQL writes this text whichever source holds the value, so the cast is never sent
to a source, which would write its own: SQLite gives back the text it stored. A year
outside 1 to 9999 has no such text, and fails the cast. A `TIMESTAMP WITH LOCAL TIME ZONE` is
written as its wall clock in UTC and the zone, `2026-01-08 10:00:00+00`, as PostgreSQL and
DuckDB write one in a session at UTC, and reads back as the same instant.

`EXTRACT` reads the `HOUR`, `MINUTE` or `SECOND` of a `TIME` as it does of a timestamp. Any other
part of one is refused.

A `CAST` with a `FORMAT`, such as `CAST(x AS DATE FORMAT 'YYYY-DD-MM')`, is taken over a constant only.
Over a column it is refused.

`CAST` of a timestamp to `TIME` gives its time of day, cut to the time's precision. A `TIME`
with no precision written has none, so `CAST(ts AS TIME)` is a time to the second, and
`CAST(ts AS TIME(6))` keeps the microseconds.

`CAST` of a timestamp to fewer digits of a second cuts them and never rounds: 12:00:00.99 is
12:00:00. `TIMESTAMP` with no precision written has none, so `CAST(ts AS TIMESTAMP)` keeps
whole seconds, and `CAST(ts AS TIMESTAMP(6))` the microseconds. PostgreSQL and DuckDB would
round, so they are sent `DATE_TRUNC` for seconds and milliseconds. ChalkQL makes a cast to 1,
2, 4 or 5 digits itself.

> **Known exception:** over DuckDB, a `TIMESTAMP_NS` from before 1970 can come back a unit late
> when cast to fewer digits, because DuckDB drops its nanoseconds towards 1970 first.

`CAST` of text to a timestamp reads it as PostgreSQL and DuckDB do, whatever the machine's
time zone. A zone the text writes, an offset such as `+02:00` or a `Z`, names an instant:

- A `TIMESTAMP` is the wall clock as written, with the zone dropped, so
  `'2026-01-08 12:00:00+02:00'` is `2026-01-08 12:00:00`.
- A `TIMESTAMP WITH LOCAL TIME ZONE` is the instant, so the same text is 10:00 UTC.
- Text that writes no zone is read as written, which for an instant is UTC.

ChalkQL reads the text whichever source holds it, so a cast from text to a date, a time or a
timestamp is never sent to a source either: SQLite has no such types, and would read
`'2026-01-08'` as the number 2026. A date or a timestamp written in the statement, such as
`CAST('2026-01-08' AS DATE)`, is a value before any source sees it, so a comparison with one
is still sent. Where a SQLite column declared `DATE` holds text that writes a time and a
zone, it is the date of that instant in UTC, as SQLite's own `date()` reads it.

### Numbers and rounding

A number gets the same answer wherever it is computed: by ChalkQL, by a database it is sent to, or,
for a computation over literal numbers alone, while the statement is planned. In short: a number
written with an exponent, such as `1e5`, is a double, and one without is a DECIMAL; a DECIMAL
rounds a midpoint away from zero and a double rounds to even, on its exact value; a cast to an
integer rounds, and `TRUNCATE` drops the fraction; an average of an integer or a DECIMAL is a
DECIMAL with at least six decimal places; and `REAL` is 4 bytes and `DOUBLE` 8, whatever a database
calls them. How each number is typed, rounded and cast, DECIMAL arithmetic's result types, and what
each database is sent are in [Numbers](numbers.md).

There is one exception. By default, an aggregate over a DECIMAL division or a rounded product, such
as `SUM(price / 3)`, is computed by the database in its own way, so that it can group the rows, and
the last digits of the answer can differ. `DecimalPushdown.Strict` on a source's profile turns
this off: see [Pushing DECIMAL arithmetic down](numbers.md#pushing-decimal-arithmetic-down).

### `LEAST` and `GREATEST`

`LEAST(a, b, …)` and `GREATEST(a, b, …)` take values of any one comparable type: numbers,
text, dates or timestamps. A NULL argument is skipped, as PostgreSQL and DuckDB skip it, so
`LEAST(5, NULL)` is 5, and the result is NULL only when every argument is. Text compares by
code point, as `ORDER BY` does.

### `BOOL_OR` and `BOOL_AND`

`BOOL_OR(x)` is true when any row's `x` is, and `BOOL_AND(x)` when every row's is. `SOME` and
`EVERY` are the SQL standard's names for the same two. A NULL is skipped, so the answer is NULL
only where the group holds nothing else.

Where the source takes `MIN` and `MAX`, the aggregate runs in the database: as `BOOL_OR` and
`BOOL_AND` in PostgreSQL, and as `MAX` and `MIN` of the boolean in DuckDB, MySQL and SQLite. For any
other dialect ChalkQL computes it from the rows. An access policy may allow all four names over a
column that may only be aggregated. It may not allow `MIN` or `MAX`, which report one row's value.

### `LISTAGG`, `STRING_AGG` and `ARRAY_AGG`

```sql
SELECT book, ARRAY_AGG(id ORDER BY rank DESC) AS ids
FROM trades
GROUP BY book
```

- **Order:** ascending unless you write `DESC`. A row whose key is NULL comes last either way, unless you
  write `NULLS FIRST`. A statement's own `ORDER BY rank DESC` is different: it puts NULL first.
- **NULL values:** `ARRAY_AGG` keeps them, even where a group has nothing else. To leave them out, write
  `ARRAY_AGG(x IGNORE NULLS)` or `FILTER (WHERE x IS NOT NULL)`. `LISTAGG` and `STRING_AGG` skip them, since a text can't show one.
- **`DISTINCT`** keeps one of each value, and one NULL. Over a window, it looks at the rows of the frame.
- **`STRING_AGG(x)`**, with no separator, puts a comma between the values, as DuckDB does.
- **`GROUP_CONCAT`**, with MySQL's library named, is read as MySQL reads it:
  - A comma stands between the rows unless you name another `SEPARATOR`.
  - Several values are joined for each row: `GROUP_CONCAT(name, ';')` is `a;,b;`. A row with a NULL among
    them is left out.
  - A NULL key is the lowest: first in an ascending order and last with `DESC`. Write `NULLS FIRST` or
    `NULLS LAST` to say otherwise.
- A group with no rows gives NULL.

A list of `DISTINCT` values can be in the order of those values only. In the order of another column it is
refused, as PostgreSQL and DuckDB refuse it: the rows of one value may differ there, and nothing says
which of them gives its place. Group by the value first, and choose the first row with `MIN` or the last
with `MAX`:

```sql
SELECT book, STRING_AGG(symbol, ',' ORDER BY first_id) AS symbols
FROM (SELECT book, symbol, MIN(id) AS first_id FROM trades GROUP BY book, symbol) AS t
GROUP BY book
```

### `MAX_BY` and `MIN_BY`

`MAX_BY(value, key)` is the value in the row with the greatest key, and `MIN_BY` in the row with
the least. The last price of each instrument is `MAX_BY(price, ts)`:

```sql
SELECT instrument, MAX_BY(price, ts) AS last_price
FROM trades
GROUP BY instrument
```

- A row whose key is NULL is skipped. The value is what its row holds, NULL included.
- When rows tie on the key, `MAX_BY` takes the greatest of their values and `MIN_BY` the least, and a
  NULL only when every one of them is NULL. The answer never depends on the order the rows are read
  in.
- `ARG_MAX` and `ARG_MIN` are the same two.
- They work over a window and in a view kept by maintenance.

ChalkQL computes them from the rows a database sends, since the databases that have a function of the
same name break a tie, or treat a NULL value, in ways of their own. An access policy counts them as
reporting one row's value, so they are refused over a column that may only be aggregated.

### Keyset paging: comparing rows

Frontends page by key: infinite scrolls, data grids and, above all, GraphQL Relay cursor
pagination, where a cursor holds the sort keys of the row a page ended on. A *row
comparison* is how SQL asks for the rows after that one, and ChalkQL answers it natively,
so the next page seeks straight to the cursor rather than reading from the start.

`(a, b) > (x, y)` compares two rows left to right, as standard SQL does: the first pair
that differs, or holds a NULL, decides, and a NULL leaves the answer unknown, so the row is
not returned. `<`, `<=` and `>=` work the same way; `=` holds where every pair is equal,
and `<>` where any pair differs. A page asks for the rows after the one the page before
ended on:

```sql
SELECT id, placed_at, total FROM orders
WHERE (placed_at, id) > (@last_placed_at, @last_id)
ORDER BY placed_at, id
LIMIT 51
```

Relay's two directions are the two forms of it:

- **`first` and `after`:**
  `(placed_at, id) > (@placed_at, @id) ORDER BY placed_at, id LIMIT n + 1`, as above for 50
  rows. The extra row, if it comes, says `hasNextPage`, and is not returned.
- **`last` and `before`:**
  `(placed_at, id) < (@placed_at, @id) ORDER BY placed_at DESC, id DESC LIMIT n + 1`, the
  page reversed before it is returned. PostgreSQL, and POCO's own indexes, read backwards
  from the cursor, not from the end. Akade's indexes cannot be read backwards from a bound,
  so a `before` page over one does not seek, though a `first`/`after` page does.

Two rules hold for every keyset page, whatever the source:

- **End the order with a unique key,** the table's own, as the last value in both the row
  and `ORDER BY`, so no two rows tie and no page splits a tie (see
  [Total ordering](#total-ordering)).
- **Page by keys that are never NULL.** A pair holding a NULL makes the comparison unknown,
  so a cursor taken from a row whose sort key is NULL gives an empty next page, and the
  rows whose key is NULL are reached by no page after the first. This is SQL's rule, and
  every database answers the same. Page by columns declared `NOT NULL`, or by an expression
  that is never NULL, written the same way in the row and in `ORDER BY`, with the cursor
  holding its value:
  `(COALESCE(discount, 0), id) > (@last_discount, @last_id) ORDER BY COALESCE(discount, 0), id`.
  PostgreSQL is sent the `COALESCE` as written and seeks an index on it,
  `CREATE INDEX … ON orders ((COALESCE(discount, 0)), id)`: a page over two million rows
  read 24 buffers.

ChalkQL evaluates a row comparison as one, comparing each pair only where the pairs before
it tied. PostgreSQL is sent it as written, and answers it from an index on the same columns
by seeking straight to the row: a page deep inside one of ten tenants over two million rows
read 4 buffers, where the comparisons of values it stands for read 732, and a `before` page
read 4 where its comparisons read 387. Every other database is sent those comparisons, with
the first pair's bound in front: the example's condition is
`placed_at >= @last_placed_at AND (placed_at > @last_placed_at OR (placed_at = @last_placed_at AND id > @last_id))`,
which a database can still seek an index on `placed_at` to, filtering only the rows tied on
it. An in-process table's own ordered index seeks straight to the row as PostgreSQL does,
forwards and backwards: a page 4,000 rows into one client of 5,000 reads 200 rows, where
seeking only the first value read 5,220. An Akade compound range index, such as
`WithRangeIndex(x => (x.Client, x.Id))`, seeks the row forwards too: a range over its whole
tuple is a range in key order. A host's own index does the same once it implements
`ILexicographicPocoIndex<T>`. Any other in-process index seeks the first value's bound and
filters the rows tied on it.

A row comparison written out as the comparisons of its values is planned as the row
comparison it is, so a host that cannot write a row still gets the seek.
`a > @a OR (a = @a AND id > @id)` is `(a, id) > (@a, @id)`, with or without `a >= @a` in
front, and so is the flat form HotChocolate's `ToPageAsync` writes through EF Core, where
each disjunct repeats the equalities before it:
`a > @a OR (a = @a AND id > @id) OR (a = @a AND id = @id AND …)`. A pair compared the other
way, as a mixed order is paged, is written with its values swapped. Each place must compare
the same value: a name written again, or a constant. Written out with the bound, PostgreSQL
16 seeks only to `a` and filters the rows tied on it: a page halfway through a million
orders read 11,143 buffers, and 10 as a row. Written out without it, as HotChocolate writes
it, PostgreSQL reads from the start of the index: a page past 960,000 of two million rows
read 3,683 buffers in 122 ms, and 5 in 0.07 ms as a row.

To page within one tenant, pin the tenant outside the row and compare the rest:
`WHERE tenant_id = @t AND (placed_at, id) > (@last_placed_at, @last_id)`, which PostgreSQL,
and an in-process index on `(tenant_id, placed_at, id)`, answer by seeking straight to the
row and stopping at the tenant's last.
Written with the tenant in the row as well,
`tenant_id = @t AND (tenant_id, placed_at, id) > (@t, @last_placed_at, @last_id)` asks the
same, and ChalkQL drops the pinned pair, since a name written twice is one parameter: it is
sent as `tenant_id = ? AND (placed_at, id) > (?, ?)`. A constant pins the same way. A
positional `?` written twice is two parameters, which may hold different values, so with
`?` write the pin outside the row. A row is not otherwise a value in ChalkQL: it cannot be
selected or passed to a function.

To page in a mixed order, `ORDER BY a, b DESC`, put each later value on the side its column
is not: `WHERE (a, @last_b) > (@last_a, b)`. Each parameter takes the type of the value it
is paired with. Every source answers it as SQL defines it, but PostgreSQL 16 seeks an index
on `(a, b DESC)` only to `a` for it, then filters the rows tied on `a`, as it does the
comparisons of values. To have PostgreSQL seek straight to the row, index the reversed
column, `CREATE INDEX … ON t (a, (-b))`, and write
`WHERE (a, -b) > (@last_a, @neg_last_b) ORDER BY a, -b` with the last `b` negated: every
column is then on the left, and PostgreSQL is sent the row comparison as written.
In process, declare the index in the order's own directions, as
`Index("ix_t_a_b", IndexKind.Ordered, unique: true, [SortDirection.AscNullsLast, SortDirection.DescNullsFirst], x => x.A, x => x.B)`,
and the page seeks straight to the row as it is written above. Over an index on `(a, b)`
ascending, the rows after the cursor are the rest of its `a` read backwards and then every
later `a` read forwards. That is not one run of the index, so the page seeks only to `a`.

### Differences between timestamps

`TIMESTAMPDIFF(unit, from, to)` counts the whole units from one `DATE`, `TIMESTAMP` or
`TIMESTAMP WITH TIME ZONE` to another, as a `BIGINT`. The count is truncated toward zero,
so 90 seconds back is minus one minute. Months count only once the later day and time of
month reaches the earlier one: 31 January to 28 February is no month, and to 1 March is
one. The units are `MICROSECOND`, `MILLISECOND`, `SECOND`, `MINUTE`, `HOUR`, `DAY`,
`WEEK`, `MONTH`, `QUARTER` and `YEAR`.

```sql
SELECT id, TIMESTAMPDIFF(MINUTE, placed_at, shipped_at) AS minutes_to_ship FROM orders
```

The standard form, `(to - from) DAY TO SECOND`, is an interval, which reaches you as a
`TimeSpan`. An interval adds to or subtracts from one of its kind, is negated, and is
multiplied or divided by a number, rounded to the microsecond: `utc_offset_minutes * INTERVAL
'1' MINUTE` moves a timestamp by a zone's offset. A month interval is only multiplied, by a
whole number. An interval compares with an interval, and cast to an integer it is the same
count `TIMESTAMPDIFF` gives in its last unit: `CAST((to - from) MINUTE AS BIGINT)`. A bare
`to - from`, with no unit, is refused, as the SQL standard has it. To keep the recent rows,
compare the column with a bound, `ts >= CURRENT_TIMESTAMP - INTERVAL '5' MINUTE`, rather
than a difference with an interval: the bound can use an index on `ts`.

A `DATE` moved by hours, minutes or seconds is a `TIMESTAMP`: `DATE '2026-01-08' + INTERVAL '1' HOUR`
is 01:00 on that day. Moved by days, weeks, months or years, it is still a `DATE`.

A part of a second added to a `TIMESTAMP` of whole seconds is kept: half a second after 12:00:00 is
12:00:00.5.

A `TIME` comes round at midnight, either way: two hours after 23:30 is 01:30.

### The day of the week

| | Sunday | Monday | Saturday |
|---|---|---|---|
| `DAYOFWEEK(x)` | 1 | 2 | 7 |
| `EXTRACT(DOW FROM x)` | 0 | 1 | 6 |

`DAYOFWEEK` counts as MySQL's does, and `EXTRACT(DOW FROM x)` as PostgreSQL's and DuckDB's do.

### Months, quarters and years added to a date

`placed_on + INTERVAL '1' MONTH` moves a `DATE`, `TIMESTAMP` or `TIMESTAMP WITH TIME ZONE`
to the same day of the next month, or to that month's last day where it has no such day: a
month after 31 January is 28 February, or the 29th in a leap year. The time of day is kept.
To move by a number each row holds, write `TIMESTAMPADD(MONTH, term_months, placed_on)`.
`QUARTER` and `YEAR` work the same way.

Going there and back need not end where it started: 31 January, a month on and a month back,
is 28 January. A timestamp with a time zone moves in UTC.

The answer is the same over every source. Oracle's own `+ INTERVAL '1' MONTH` is an error
where the month has no such day (ORA-01839), so ChalkQL sends Oracle an expression that gives
the last day instead.

Oracle and Spark have a function for this too, and theirs differ. Name the library whose you
mean:

| | `ADD_MONTHS(DATE '2026-02-28', 1)` |
|---|---|
| `SqlLibrary.Oracle` | 31 March: the last day of a month stays the last day. Of a timestamp, the result is a `TIMESTAMP(0)`, as an Oracle `DATE` has no parts of a second. |
| `SqlLibrary.Spark` | 28 March, as `+ INTERVAL '1' MONTH`. Spark has worked this way since 3.0. |

With both named, it is Oracle's. With neither, there is no `ADD_MONTHS`, and you can declare
your own.

Spark's `ADD_MONTHS`, and Spark's and Hive's `DATE_ADD` and `DATE_SUB`, take a whole number, of months or
of days. An interval is refused there: write `d + INTERVAL '2' MONTH`.

### `Babel` also changes the parser

`Babel` is the one level that swaps the parser itself. The sidecar ships Calcite's
`calcite-babel`, and uses its grammar for `Babel` and nothing else, so every other level
parses exactly as it always has. `Babel` gives you two things:

```csharp
// PostgreSQL's :: cast. It needs the library as well as the dialect — the ::
// operator lives in Calcite's PostgreSQL library, not the standard table — so
// without Libraries the statement parses and then fails validation.
await engine.PrepareAsync(
    "SELECT id::VARCHAR AS id_text FROM events",
    new PrepareOptions
    {
        Conformance = SqlConformance.Babel,
        Libraries = [SqlLibrary.Postgresql],
    });

// And a much smaller set of reserved words: value, year, user, start, language,
// system and position are ordinary identifiers here. Everywhere else they are
// names only after AS. (table and select stay reserved.)
await engine.PrepareAsync(
    "SELECT value.id FROM events value",
    new PrepareOptions { Conformance = SqlConformance.Babel });
```

A library's function means what it means there. `CONCAT` skips a NULL in PostgreSQL's and SQL
Server's libraries, so `CONCAT(symbol, NULL, '!')` is `BTCUSDT!`, and is NULL if any argument
is in MySQL's and BigQuery's. Oracle's takes two arguments and is NULL only where both are.

`SELECT * EXCLUDE (col)`, `SELECT * EXCEPT (col)` and `SELECT * REPLACE (expr AS col)`
need none of this. They are in the core parser, and work at every level, `Default`
included.

Babel's grammar also has `CREATE TABLE`, `BEGIN`, `COMMIT`, `SHOW` and similar
statements. Chalk only plans queries, so under `Babel` it refuses these by name, as an
`Unsupported` planning error with the code `UnsupportedStatement`, instead of parsing them
and then failing somewhere surprising.

## Total ordering

ChalkQL gives a statement one meaning wherever its work runs, but SQL leaves some orders
unspecified, and an answer that depends on one depends on the order its rows happen to
arrive. That order can differ from one run to the next, even under the same plan: a
database's scans follow how its pages happen to lie, parallel work interleaves differently,
and hashing need not repeat. It can differ more when the plan changes: when statistics
drift, when a plan is swapped, or when a database takes over work ChalkQL did. A statement
is _totally ordered_ when, over the same rows, no run under any plan could give another
answer: every row it returns is fixed (its rows are total), and so is the order they come
in (its order is total). Floating-point sums are tolerated:
their last digits can differ with the order they add in, and that does not leave an order
open.

EF Core warns of the commonest case from a LINQ query's shape alone, as
`RowLimitingOperationWithoutOrderByWarning`: a `Skip` or `Take` with no `OrderBy`. The
planner decides from the statement instead, because it knows what each source guarantees:
which columns are a key, and which order a table declares. So it says nothing where those
already decide the rows, names an `ORDER BY` whose keys tie, and covers SQL written by hand.
Ask with `PrepareOptions.TotalOrdering`:

```csharp
var prepared = await engine.PrepareAsync(
    "SELECT o.Id FROM orders o WHERE o.Amount > 15 FETCH FIRST 2 ROWS ONLY",
    new PrepareOptions { TotalOrdering = TotalOrderingPolicy.Report });

var ordering = prepared.TotalOrdering!;   // null unless asked
// ordering.Rows, ordering.Order, ordering.IsTotal
foreach (var reason in ordering.Reasons)
    Console.WriteLine($"{reason.Kind} at {reason.Operator} over {string.Join(", ", reason.Columns)}");
```

| Policy | What it does |
|---|---|
| `Off` (the default) | Nothing: no assessment, and the plan is untouched. |
| `Report` | Stabilises an open first row where it can, then says what is still open. |
| `Require` | As `Report`, and refuses a statement whose order is still open, as `NotTotallyOrdered` (SQLSTATE `0A000`). |

Each reason has a kind, the operator as SQL names it, and the columns involved:

| Kind | Operator | What leaves it open |
|---|---|---|
| `UnorderedRowLimit` | `LIMIT`, `OFFSET` | A row limit with no `ORDER BY`, over more rows than it keeps. |
| `TiedRowLimit` | `LIMIT`, `OFFSET` | A row limit whose `ORDER BY` leaves ties. |
| `TiedWindow` | `ROW_NUMBER`, `FIRST_VALUE`, `SUM`, … | A window that picks rows, or a `ROWS` frame short of the whole partition, with no order or a tied one. |
| `UnorderedAggregate` | `LISTAGG`, `ARRAY_AGG`, … | An aggregate that depends on order, with no ordering that decides it: `WITHIN GROUP (ORDER BY …)`, or for PostgreSQL's `STRING_AGG`, an `ORDER BY` inside the call. |
| `UnorderedResult` | `SELECT` | A result of more than one row with no `ORDER BY`: its rows can be total, its order is not. |
| `TiedResult` | `ORDER BY` | A result whose `ORDER BY` leaves ties. |

A result of at most one row is total, and so is a limit over no more rows than it keeps.
`RANK`, `DENSE_RANK` and a window aggregate over a `RANGE` frame give tied rows the same
answer, so a tie does not leave them open.

**Stabilising.** Where a table declares an order (`OrderedBy`) that covers a unique key,
`Report` and `Require` write it into an open first row: a row limit with no `ORDER BY`, or a
`ROW_NUMBER`, `FIRST_VALUE` or similar window with no order. The statement then answers as
if it had said `ORDER BY` that key, and only what is left is reported. This is what an EF
Core `FirstOrDefault()` with no `OrderBy` needs over an in-process table. Over a database,
which declares keys but no order, nothing is stabilised and the first row is reported.
Stabilising changes the plan, not the statement: the statement's logical digest is the same
under every policy.

**Standing views.** A view keeps one row per key and has no order of its own, which is why it
refuses an `ORDER BY` without a `LIMIT`. Its key orders it, so under `Report` and `Require` a view
is judged on its rows alone. A grouped view with no `ORDER BY` is total; a `ROW_NUMBER` or a
`LISTAGG` with no order still leaves its rows open, so a recomputed view and its twin could
disagree, and `Require` refuses it. Set the policy in `ViewOptions.Prepare`, and read the
assessment from the view's `Statement.TotalOrdering`. For a view made from a statement you
prepared, prepare it with `PrepareOptions.ResultKey` set to the view's key, so it is judged as
the view reads it; a view refuses a statement judged for total ordering without its key.

**Where only part of a table is unique.** A key covers the whole table. Uniqueness that holds for
only some rows, such as one acknowledgement per activity in a table that also records each time it
was seen, can't be declared, so the planner can't use it. Add a tiebreaker after the `ORDER BY`'s
keys instead, such as that table's own key. Where the ties never occur, it changes no answer.

**Lists.** A list parameter, as in `WHERE id IN @ids`, is prepared as a list of one value,
which can read as at most one row. Asked about total ordering, ChalkQL also judges the
statement as planned for a list of several values, so the verdict holds for every list a run
binds, and nothing is refused part-way through a read.

The assessment is about the statement and the catalog, so a plan swap does not change it.
Through ADO.NET the policy is the data source's, `ChalkDataSourceOptions.Prepare.TotalOrdering`;
`ChalkCommand.TotalOrdering` reports once the command is prepared or run, and the provider
logs each statement that is not totally ordered once, at `Warning`, by digest, kind and
operator, never by column. EF Core inherits all of this from the data source it is given,
and raises it in its own logging too, as `ChalkEventId.NotTotallyOrderedWarning`: it reaches
`LogTo` once per statement, and `ConfigureWarnings` can ignore it or make it throw, as with
EF Core's own warnings:

```csharp
options.UseChalk(dataSource)
       .ConfigureWarnings(w => w.Throw(ChalkEventId.NotTotallyOrderedWarning));
```

Configured to throw, it throws on every run, after the statement has run; `Require` refuses
such a statement before it runs.

## Planning on a budget

By default, the optimiser searches until it has nothing left to try. A host that would
rather have a good plan now can say so, per statement or once per engine:

```csharp
using var stop = new CancellationTokenSource();       // the user's "that will do"
var query = await engine.PrepareAsync(sql, new PrepareOptions
{
    Planning = new PlanningOptions
    {
        TimeBudget = TimeSpan.FromMilliseconds(250),
        ConvergencePatience = 3,                      // three samples with no gain is enough
        ConvergenceEvaluationInterval = 20,           // sampled every 20 rule evaluations
        StopToken = stop.Token,
    },
});
Console.WriteLine(query.PlanningState);               // Converged after 184 evaluations, ratio 0.9999
```

Every field defaults to today's behaviour, so a prepare that sets none of them installs
no listener and samples no costs.

With `PrepareOptions.IncludePlanText`, the plan text begins with a line saying how the
search ended: `-- planning: converged after 184 evaluations`. The costs it sampled
(`first …, best …, ratio …`) are added to that line only with
`PrepareOptions.VerbosePlanText`. Whether a sample lands before the search converges
depends on the clock, so a plan text without them is the same on every run.
`PlanningState` always carries the costs.

- The interval is a **count of rule evaluations, never a duration**. That is what makes
  a plan that stopped on convergence the same plan on every machine.
- The time budget is the one control that can give different plans on different runs. A
  budget spent before there is any complete plan gives an error rather than a plan.
- `StopToken` always returns a plan: the best complete one so far, or, if there is none
  yet, the first. It is not the call's own cancellation token. Cancelling that abandons
  the prepare and returns nothing.

A plan that was cut short passes every physical check that a full search's plan does.

The sidecar shares planning time between statements in slices, across a limited pool of
workers, so a complex query never holds up a simple one. Every statement gets its first
slice straight away. After that, `PlanningOptions.Priority` (`High`, `Normal` or `Low`;
the default is `Normal`) says which queue it moves to. So priority only matters when the
sidecar is busy. `PlanningOptions.Session` groups statements that should share a
concurrency limit, by name. You declare it inline, with no setup call:

```csharp
Planning = new PlanningOptions
{
    Priority = PlanningPriority.Low,                          // a batch report, not an interactive query
    Session = new PlanningSession { Name = "reports", MaxConcurrency = 2 },
}
```

The sidecar sets its number of workers when it starts, with `--planning-workers <n>` and
`--planning-load-factor <f>` (a fraction of the machine's processors). When you launch
it from .NET, use `PlannerProcessOptions.Workers` and `LoadFactor`. If neither is set,
it uses every available processor.

See chapter 14 of [the tutorial](tutorial.md).

## Memory: sizing arenas

Every execution rents its scratch and intermediate memory — hash tables, sort buffers,
staged columns — from an **arena**, and gives it back when it ends. The arena keeps what
it rented warm for the next execution, so a statement run again and again settles into
renting nothing from the .NET heap. How much an arena keeps between executions is the
one thing worth sizing.

### The engine's pool

By default an engine owns a pool of arenas, one per processor
(`ExecutionOptions.ArenaPoolSize`). Each one keeps at most 64 MB idle
(`ExecutionOptions.Arena.RetainBytes`). An execution takes an arena from the pool and
gives it back when it ends. The engine's worst case is `ArenaPoolSize × RetainBytes`,
which it logs when it starts. Most statements fit comfortably.

### An arena keeps its working set, under a ceiling

An execution's **working set** is what the arena must keep for the next run of it to
rent nothing from the heap: for each size of buffer, the most of that size it had rented
at once. It can be larger than the execution's peak, because buffers of one size sit idle
while buffers of another are rented.

After each execution, the arena keeps its working set and 1% more
(`ArenaOptions.WorkingSetMargin`), up to `RetainBytes`. So `RetainBytes` is a ceiling,
not an amount: a generous one costs nothing a statement does not use.

- **`RetainBytes`** is the most an idle arena keeps.
- **`MaxBytes`** is the most one execution may rent at once. A run that needs more fails
  with `ArenaBudgetExceededException`, rather than growing without bound. It is unset by
  default.

A statement whose working set is larger than `RetainBytes` rents the difference from the
heap on every run. A sort of thirty million rows needs about 1.9 GB: under the default
64 MB it allocates all of it afresh each time, and on an arena with a 4 GB ceiling it
allocates 6.3 MB.

### Sizing a statement you know nothing about

Give the statement an arena of its own, with a ceiling rather than a guess:

```csharp
using var arena = new ExecutionArena(new ArenaOptions
{
    RetainBytes = budget,       // the most you will keep idle for this statement
    MaxBytes = hardLimit,       // optional: the most one execution may rent at once
});
```

The first run always rents from the heap, since nothing is pooled yet, and as it ends
the arena records its working set and keeps that much. After each run, once the
execution has been disposed, read two numbers:

```csharp
var before = arena.HeapFallbackBytes;
await using (var execution = await engine.ExecuteAsync(query, parameters, arena))
{
    await foreach (var batch in execution.Batches)
        batch.Dispose();
}

var reallocated = arena.HeapFallbackBytes - before;  // rented from the heap by this run
var needs = arena.WorkingSetBytes;                     // the most any run has needed
```

| What you see | What it means | What to do |
|---|---|---|
| `reallocated` is zero from the second run on | the ceiling covers the working set | nothing: the arena keeps `needs` and 1% |
| `needs` is above the ceiling, and `reallocated` is the same every run | each run rents the difference afresh | if memory allows, a new arena whose `RetainBytes` is at least `needs` and 1%; if not, accept it, or bound the statement |
| `reallocated` is above zero now and then, and `needs` creeps up | the data is growing past the margin | nothing: each rise costs one run, then the arena keeps the new size |

An arena serves one execution at a time. A statement that runs concurrently needs an
`ArenaPool` of its own — `new ArenaPool(options, capacity, name)`, passed to
`ExecuteAsync` — sized to how many run at once. A pool does not report its arenas'
working sets, so measure the statement on a single arena first, and give the pool's
`RetainBytes` at least that. `ExecutionStats.ArenaPoolName` says which pool an execution
was charged to.

### Budgeting the process

Between them, a process's arenas keep about:

- each dedicated arena's `WorkingSetBytes`, and its margin, plus
- the engine's own pool, at worst `ArenaPoolSize × RetainBytes`.

So keep dedicated arenas for the few statements whose working set dwarfs the default
64 MB, and leave everything else on the engine's pool.

### Shrinking an arena

`WorkingSetBytes` never falls, and what an arena keeps follows it: after one large run,
an arena keeps that much, up to its ceiling, for as long as it lives. Most hosts never
need to do anything about this. If an arena's memory matters, watch
`LastWorkingSetBytes`, the working set of the run that ended last, and decide when to
replace the arena:

- **When the statement needs less.** Keep the largest `LastWorkingSetBytes` over the
  last N runs. Once that stays under half of `WorkingSetBytes`, replace the arena. One
  run is too few to go by, since a run's working set moves with its data.
- **When the statement has stopped running.** Replace the arena, or drop it, once it has
  been idle longer than you are willing to keep its memory.

Replacing means disposing the arena and creating a new one with the same options. The
new one's first run rents from the heap, then it keeps only what the statement now
needs.

Never dispose an arena an execution is using. If something other than the code that runs
the statement replaces it, such as a timer, take the arena out of the code's hands
first. Keep it in a slot that each run checks it out of and back into, so whoever holds
the arena holds it alone:

```csharp
ExecutionArena? slot;   // the arena, while no run holds it
long lastUsed;          // when a run last gave it back

// Each run:
var arena = Interlocked.Exchange(ref slot, null) ?? new ExecutionArena(options);
try
{
    // execute on arena, and read its counters
}
finally
{
    Volatile.Write(ref lastUsed, Stopwatch.GetTimestamp());
    Interlocked.Exchange(ref slot, arena)?.Dispose();   // another got in first: keep one
}

// The timer:
if (Stopwatch.GetElapsedTime(Volatile.Read(ref lastUsed)) > idleTimeout)
    Interlocked.Exchange(ref slot, null)?.Dispose();    // never one a run holds
```

A pool does this for you. `ArenaPool.TrimIdle(olderThan)` releases the pool's arenas that
have been idle at least that long, and returns the bytes they were keeping. It only ever
looks at idle arenas, so it is safe to call at any time, from any thread, while
executions run. The pool runs nothing by itself: it records when each arena comes back,
and that is all it costs until you call `TrimIdle`. When to call it is yours to decide:

```csharp
// The engine's own pool and a host's are trimmed alike.
using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
while (await timer.WaitForNextTickAsync(stopping))
{
    engine.Arenas.TrimIdle(TimeSpan.FromMinutes(5));
    reports.TrimIdle(TimeSpan.FromMinutes(5));
}
```

Memory pressure is another trigger: when `GC.GetGCMemoryInfo()` shows the process near its
limit, `TrimIdle(TimeSpan.Zero)` releases every idle arena at once. An arena trimmed from
a pool leaves its place free, so the next execution gets a new arena from the pool's
options, cold for one run. The engine's pool ages its arenas by
`ExecutionOptions.TimeProvider`, and a host's pool by its own `TimeProvider`.

## Standing views

A standing view keeps a statement's answer current as one row per key. A reader drains it from a
cursor and gets the latest row of each key that changed since it last read — never a queue of every
change — and a key the answer no longer has as a delete. Views live in `Chalk.Incremental`, and the
tutorial's chapter 19 walks through one.

Incremental maintenance is **experimental**. `ViewMaintenance.Incremental` carries the diagnostic
`CHALK003`, which a project acknowledges before it can ask for it: `<NoWarn>$(NoWarn);CHALK003</NoWarn>`
in the project, or `#pragma warning disable CHALK003` where it asks. Until it is declared stable, its
behaviour and its API may change in any release; check what a maintained view gives against its
statement before relying on it. A view that recomputes carries no such mark.

A view computes an update one of two ways, which `ViewOptions.Maintenance` chooses. By default
each update runs the statement in full and compares the result with the rows the view holds. With
`ViewMaintenance.Incremental`, each update computes only what changed since the last: see
[Incremental maintenance](#incremental-maintenance). Either way, a reader is sent only the keys that
changed.

### Inputs that say how they change

A POCO table may declare one change kind. A refresh that does not fit it is refused before anything
is applied.

| Declaration | Changes by | What it is |
|---|---|---|
| `AppendOnly(t => t.Ts, lateness)` | `Append` | a log, read by time |
| `AsOf(t => t.Ts, lateness, t => t.Key…)` | `Append` | a log read by key and time; indexed on the keys, then the time |
| `Keyed(t => t.Key…)` | `Upsert`, `Delete`, `Replace` | rows that change by key; the key is a unique key |

A keyed table's refresh finds the rows it upserts and deletes by key, and costs about what it changes
rather than what the table holds: it copies the table's rows once, in bulk, and checks only the rows
it changed against the table's declarations, its key unique by construction. An index whose key
values the change kept is extended rather than built again; a delete, or a change to a row's value in
an index's key, builds that index again. An upsert of keys the table does not hold is an append.

A log's **frontier** is the greatest time it has been given. A row older than the frontier, less the
table's lateness, refuses the whole refresh it came in, naming the row; the lateness is zero unless
the table declares a window. `Advance` moves a frontier without a row, and a `Replace` rewrites a
log, which is how a host trims one.

### Epochs and the clock

A refresh is an epoch: everything in it is seen whole or not at all. Beside `Replace` and `Append`
it takes `Upsert` and `Delete` for a keyed table, `Advance` for a log, and two things of its own:

```csharp
await engine.RefreshAsync(epoch => epoch
    .Version(v)                      // the host's own version; it must exceed the engine's
    .Append(desk, "fills", fills)
    .Upsert(desk, "positions", opened)
    .AdvanceClock(now));             // the engine's clock, which only moves forward
```

`ChalkEngineOptions.Clock` names the clock, and on that engine every query reads it, a view or not:

- `CURRENT_TIMESTAMP`, `LOCALTIMESTAMP`, `CURRENT_DATE`, `CURRENT_TIME` and `LOCALTIME` read the
  clock as of the refresh the query's tables are read at, taken in one step with them, so a query's
  rows and its time are of one refresh. A view reads it as of the view's epoch.
- The parameter named after the clock, `@now`, is the clock when the host binds none, and the host's
  value when it binds one. That holds however the statement is run: by name, with a list, with no
  values, or with a principal's context. A list binds a named statement's parameters in the order
  they first appear; one value short, it leaves `@now` to the clock and fills the others in order.
- Before any refresh sets the clock, a query that reads the time is refused with
  `ClockRequiredException`; one that does not runs.

An engine without a clock reads the wall clock, as before. A refresh without a version is numbered
one past the last.

### A view

```csharp
await using var view = await engine.MaterializeAsync(sql, new ViewOptions<CellKey, Cell>
{
    Key = ["row_key", "column_key"],   // the result's key columns
    Map = Cells.Map,                   // (in ViewRow row, out CellKey key, out Cell cell)
    RowHash = Cells.Hash,              // optional: summed over the live rows as the checksum
    Parameters = new { venue = "LMAX" },
});

await view.UpdateAsync();                         // computes, at the engine's latest epoch
var outcome = view.Drain(ref cursor, sink, 4096); // copies what changed since the cursor
```

- **The host's structs.** `Map` reads a result row through `ViewRow`'s typed getters — text as
  UTF-8 spans — and returns the host's own unmanaged key and row, which the view keeps. A drain
  hands them to the sink by reference and allocates nothing.
- **Updates** compute only when asked, so an epoch nobody reads costs nothing. An update at the
  epoch the view holds does nothing. Every update reads one epoch whole, and is published at the
  version of the epoch it read (see [Views and refreshes](#views-and-refreshes)).
- **Drains** send each changed key once, with its latest row, then commit the view's version and
  checksum. Out of budget a drain returns `Partial` and carries on at the next call. A reader whose
  changes are no fewer than the view's rows, or who needs a delete the view has dropped, is reset:
  the whole result, then a commit.
- **`ReachedAsync(version)`** waits for the engine to publish a version and brings the view to it.
- **Resets.** `ResetWhen` sets how many changes reset a reader, as a fraction of the view's rows: 1,
  the default, is the rule above; a half resets sooner; infinity never resets for size. A host
  resets a reader at any moment by starting its cursor over, at `ViewCursor.Start`.
- **A view of a prepared statement.** `engine.MaterializeAsync(prepared, options)` makes a view of
  a statement the host has already prepared on the engine, and runs its plan: a run of that
  statement at the view's epoch gives the view's rows bit for bit, `DOUBLE` sums included, so a
  host can check a view by its checksum. `ViewOptions.Prepare` is refused beside it, and where a view
  of a prepared statement that reads a database sets `LocalJoinMaxRows`, the statement has to be
  planned with the same. Two plans of one statement can sum `DOUBLE`s in different orders, and so
  differ in the last bits; one plan, run twice over the same rows, does not.
- **A statement prepared again.** Once a table its statement reads has changed shape (see
  [Preparing again](#preparing-again)), a view prepares the statement again at its next update. If
  the result keeps its columns and key, the readers keep their place, and the next drain sends only
  what changed; if not, they are reset. After a view of a prepared statement does this, the host's
  statement is stale too: the host takes the view's from `view.Statement`, which runs the view's plan
  exactly, rather than prepare its own.
- **A statement planned again.** A statement a tenfold drift has made stale still runs correctly, so
  a view does not prepare it anew on its update's thread. It asks for a background run that plans
  the statement again in place, and keeps running it meanwhile. A plan that comes back the same is
  kept, and nothing is rebuilt; another is swapped in at the next refresh, and the view moves to it
  as to any new plan (see [Plans a view takes](#plans-a-view-takes)). Only a statement the background
  cannot plan again, one an extension decorated without a check on later plans, is prepared anew for
  a drift.
- **What a view may read from a database** is bounded by `StateBudget`, 64 MB unless you say. It
  is counted as the rows arrive, so a read that grows past it stops there, and the view keeps what
  it held. To be told before anything is read, set `LocalJoinMaxRows`: the most rows a join may
  fetch from any one database, by the planner's estimate. A statement whose plan would fetch more
  is refused when the view is made. A view that sets none is held to the engine's, if it has one.

### Views and refreshes

Refreshes and view updates run side by side, and neither waits for the other.

- **An update is published at the epoch it read.** An update pins its tables when it begins, and the
  pin names the refresh it read. A refresh that commits while the update runs does not discard it:
  the view publishes what it computed at that refresh's version, then updates again at once, a few
  times at most, to reach the latest. So every commit a reader sees is a state the engine really
  held, named by its version, and versions only increase. A refresh never waits for a view.
- **A refresh that writes nothing a view reads** moves the view to its version without computing
  anything: none of the view's tables, and not the clock where the view reads it. Readers are sent a
  commit at the new version with the same checksum.
- **Stamps.** A sink's `Commit(in ViewStamp stamp, uint checksum)` is called with the view's stamp:
  its version and its generation, which counts its rebinds. A rebind changes the rows without moving
  the engine's version, so the generation tells two commits at one version apart. A sink that
  implements only `Commit(long version, uint checksum)` is called with the version. `view.Stamp` is
  where the view stands.
- **Waiting for a change.** `await view.UpdateToAsync(stamp)` returns once the view stands at the
  stamp or after it, waiting for the engine to publish a version it has not yet. A host that numbers
  its refreshes with `Version` waits for its own change with `new ViewStamp(version, 0)`; a rebind
  returns its stamp. With the rule above, a view the change did not touch is there already.
  `engine.VersionOf(epoch)` gives the version of a recent epoch, such as the one `RefreshAsync`
  returns.
- **Versions are this engine's.** Two engines number their epochs apart, so a stamp means something
  only on the engine that made it, unless the host numbers every engine's refreshes from one
  sequence of its own.

```csharp
await engine.RefreshAsync(r => r.Version(900).Barrier().Replace(closes, closing));
```

- **A barrier** is a refresh every view publishes itself, rather than going past it to a later one,
  as a view that falls behind otherwise may. An update that reaches a barrier stops there, and the
  next carries on from it. The engine holds the states the barrier committed of each view's tables
  until the view has published it: little for a table only appended to since, the table's rows for
  one replaced.
- **Every version.** `ViewOptions.Versions = ViewVersions.Every` makes a view publish every refresh
  that changes what it reads, in order: each update takes the next of them and stops, and refreshes
  that change nothing it reads are passed over. The engine holds each refresh's states of the view's
  tables until the view has published it, at most `MaxBacklog` of them (1,024 by default); one more
  faults the view, by name, and the host makes it again.
- **A reader still drains at its own pace.** A view keeps the latest row of each key, and a drain
  sends what changed since the reader's cursor. A barrier, or a view of every version, makes the
  view stop at a version; a reader is sent it only if it drains before the next update. So a host
  that must show a row added in one refresh and taken out in the next updates and drains in turn:

```csharp
while (view.Version < engine.Version)
{
    await view.UpdateAsync();
    view.Drain(ref cursor, sink);   // every reader, before the next update
}
```

  Its readers are then sent the same changes, at the same versions, on every run of the same
  refreshes.

#### Following a view

A view moves only when something updates it. Two waits say when, and an extension puts them
together as a stream:

```csharp
var cursor = ViewCursor.Start;
await foreach (var stamp in view.UpdatesAsync(ct))
{
    view.Drain(ref cursor, sink);   // what changed, then a commit at the stamp
}
```

- **`UpdatesAsync`** gives where the view stands, then each later stamp once. It updates the view
  when the engine has published a version the view does not hold, and only as the reader asks for
  the next stamp: a reader that falls behind is given the latest, and a view of every version gives
  each in turn, so the loop above is sent every one. A rebind, or an update another caller made, is
  given as soon as it is done. A refresh that writes nothing the view reads moves the stamp too, and
  the drain then sends only a commit.
- **`WhenMovedAsync(after)`** completes with the view's stamp once it stands past `after`, whoever
  moved it, and updates nothing. A reader of a view the host already updates waits on it, as a cache
  waits to hear that its query's answer has changed.
- **`WhenBehindAsync()`** completes once the engine has published a version the view does not hold:
  the signal to update it. A host keeps a view at the engine's latest with a loop of its own:

```csharp
while (true)
{
    await view.WhenBehindAsync(ct);
    await view.UpdateAsync(ct);
}
```

- **What they cost.** An update nobody waits on reads one field and pays nothing more. Each wait
  allocates a little, and a drain still allocates nothing. Any number of callers may wait, at any
  time.
- **How they end.** The waits and the stream throw what the view's own calls throw:
  `ObjectDisposedException` once it is disposed, and its fault once it has one. A token cancels
  them.

#### A pipe for a slow reader

A drain only copies the host's structs into the sink, so it is quick; what is slow is what a reader
does next, such as sending each change over a network. To keep the update loop from waiting on that
work, drain each version into a batch of its own and hand the batch to the reader through a pipe.
A fixed number of batches go round between the two, so the loop waits only when every batch is
still with the reader:

```csharp
readonly record struct Change(CellKey Key, Cell Row, bool Deleted);

/// <summary>One version's changes, in order, and the stamp they reach.</summary>
sealed class Batch : IViewSink<CellKey, Cell>
{
    private Change[] _changes = new Change[256];

    public int Count { get; private set; }
    public bool IsReset { get; private set; }     // the whole result follows: start over
    public bool Committed { get; private set; }
    public ViewStamp Stamp { get; private set; }
    public uint Checksum { get; private set; }
    public ReadOnlySpan<Change> Changes => _changes.AsSpan(0, Count);

    public void Clear() => (Count, IsReset, Committed) = (0, false, false);

    void IViewSink<CellKey, Cell>.Reset() => (Count, IsReset) = (0, true);
    public void Upsert(in CellKey key, in Cell row) => Add(new Change(key, row, Deleted: false));
    public void Delete(in CellKey key) => Add(new Change(key, default, Deleted: true));
    public void Commit(long version, uint checksum) => Commit(new ViewStamp(version, 0), checksum);
    public void Commit(in ViewStamp stamp, uint checksum) => (Stamp, Checksum, Committed) = (stamp, checksum, true);

    private void Add(in Change change)
    {
        if (Count == _changes.Length)
        {
            Array.Resize(ref _changes, Count * 2);
        }

        _changes[Count++] = change;
    }
}

const int Batches = 8;
var free = Channel.CreateBounded<Batch>(Batches);
var full = Channel.CreateBounded<Batch>(Batches);
for (var i = 0; i < Batches; i++)
{
    free.Writer.TryWrite(new Batch());
}

// The update loop: one version a batch, waiting only for a free one.
while (view.Version < engine.Version)
{
    var batch = await free.Reader.ReadAsync();
    await view.UpdateAsync();
    view.Drain(ref cursor, batch);
    if (batch.Committed)
    {
        await full.Writer.WriteAsync(batch);
    }
    else
    {
        free.Writer.TryWrite(batch);
    }
}

// The reader, at its own pace, on another task.
await foreach (var batch in full.Reader.ReadAllAsync())
{
    Send(batch);   // every change of one version, then its stamp
    batch.Clear();
    free.Writer.TryWrite(batch);
}
```

- **Nothing is conflated.** The batch is taken before the update and the drain completes into it,
  so each version's changes reach the reader whole and in order, ending with that version's stamp
  and checksum.
- **The pipe bounds how far the view runs ahead of the reader:** as many versions as there are
  batches. Past that the loop waits for the reader, and the engine holds the refreshes the view has
  yet to publish, up to the view's `MaxBacklog`. Size the two together.
- **It reuses what it holds.** A batch grows to the largest version it has carried and keeps that
  room, and the changes are the host's unmanaged structs, copied by value. A reset batch, which a
  new or reset reader is sent, carries the whole result: the reader starts over from it.
- **Several readers.** Give each its own cursor and pipe; the loop takes a free batch from every
  pipe before it updates, then drains each cursor into its own batch. A reader's jitter is absorbed
  by its batches, and the slowest reader sets the pace once its pipe is full.
- **Not only for every version.** Over a view that publishes the latest, the same pipe carries one
  batch per update, the versions between them conflated as they are for any reader.

### A view over a database

A database changes outside the engine's refreshes, so a view over one — DuckDB, PostgreSQL, any
ADO source — is refused unless it opts in with `DatabaseReads = ViewDatabaseReads.WhenRefreshed`.
Then the view reads each database table when it is made, keeps what it read, and reads it again
only at its first update after a refresh names the table:

```csharp
await engine.RefreshAsync(r => r.Version(v).Refresh(instruments)); // an AdoTable handle
await view.UpdateAsync(); // reads instruments again, and replays what else it read
```

- **What names a table:** `Refresh(table)`; `Refresh(source)`, for each of the source's tables;
  and a plain or scheduled refresh, for every source. For a table registered by hand a refresh
  costs the database nothing; a source built with discovery or exact row counts is introspected
  again each time.
- **Between refreshes, nothing moves.** An update that in-process changes call for replays what
  the view kept, with no round trip, and a database change the host does not refresh is not seen.
- **Your own writes, through the version.** Commit a write, then refresh the table with
  `Version(v)`: a view at version v or later has read the table after the write.
- **No snapshot across reads.** Each read is its own statement on its own connection, and two
  views read separately. `StandingView.DatabaseReads` says, for each source, when the view last read
  it, for which version, how many times it has, and the rows it keeps.
- **Joins are local.** Every cross-source join runs in ChalkQL, so no database read takes values
  from the rest of the statement; a join the view's own `Prepare.JoinPolicy` asks to look up is
  refused. The database side is read whole after its own filters and kept: `StateBudget` bounds it
  in bytes, and `LocalJoinMaxRows`, where it is set, by estimate.
- **Computed from what changed, if asked.** A database doesn't say which of its rows changed. With
  [`ViewMaintenance.Incremental`](#incremental-maintenance) a table that a refresh names is still read
  whole. The view compares that read with the one before, and computes the rest of the statement from
  the difference alone.
- **The clock.** `CURRENT_TIMESTAMP` is never pushed into a database, so a comparison with it
  filters what the view kept. The clock's parameter can be pushed, and a read compared with it is
  read again when the clock moves.
- **Versions.** The view is published at the version of the in-process tables it read; its
  database rows are as of when it read them, which may be later. No refresh holds a database's rows,
  so such a view goes past a barrier as past any refresh, and `Versions = ViewVersions.Every` is
  refused for it.

### Incremental maintenance

A view's update costs what its statement costs, however little changed — unless the view asks for
incremental maintenance:

```csharp
await using var view = await engine.MaterializeAsync(sql, new ViewOptions<CellKey, Cell>
{
    Key = ["row_key", "column_key"],
    Exactness = ViewExactness.EqualUpToRounding,   // the statement sums DOUBLE
    Maintenance = ViewMaintenance.Incremental,
    Map = Cells.Map,
});
```

The view keeps the statement's own plan and runs it on **changes**: the rows each refresh added or
took out. Filters, projections and `UNION ALL` run on the changes as they would on the rows. Joins,
as-of joins and aggregates keep state between updates — a join both its sides, an as-of join its
left rows and its right rows by key, an aggregate its groups — so an update reads no table whole.

- **What a table gives.** The rows an append added since the view's last update. After a `Replace`
  whose rows are the old ones — the same objects, in their order — with some taken out and rows
  appended after them, as a compaction of a log makes them, the rows it took out and the rows it
  appended. A replacement prepared off the refresh lock and committed later (`PrepareReplaceAsync`,
  `Commit`) reaches the view the same way, the rows appended since its cut included. A keyed table's
  upserts and deletes give the rows they changed: a row replaced is one row out and one row in, where
  it stands, and a new key's row is appended. The table records them, so a view a refresh behind reads
  them from the record; one further behind finds them by comparing the table's two states. After any
  other change, such as another `Replace`, every old row is out and every new row is in, which costs
  about what a recompute does, in that update only. An aggregate over a table, through filters and
  projections, then takes the new rows only and builds its groups again from them.
- **What a database gives.** With `DatabaseReads = WhenRefreshed`, the rows by which a read differs
  from the one before it: a row that changed is one out and one in, and a refresh after which nothing
  is different gives nothing. In an update for which no refresh named its tables, the database isn't
  asked. The read is made and compared whole, and while the two are compared the view holds both. A
  view that starts again, for a new plan or after a failed update, starts from the rows it kept.
- **Plans made in the background.** Under `DeferPlanning()`, a plan the background made swaps into the
  view's statement at a refresh, at `PlanAsync`, or as a refresh's `PlanNow()` run ends. The view is
  maintained from it from its first update after a refresh, which gives the whole result once;
  readers keep their place, sent only the keys that differ. A new plan the view cannot maintain is
  declined: the plan it keeps answers the same rows.
- **The clock.** A filter or a projection that reads the clock runs on its changes while the clock
  stands, and on every row it holds when the clock moves. A filter whose every read of the clock is a
  cut-off a column is compared with, such as `ts > CURRENT_TIMESTAMP - INTERVAL '2' HOUR`, reads again
  only the rows between its old cut-off and its new one. That holds under `AND`, `OR` and `NOT`, for a
  column of a whole-number type: a number, a date, a time or a timestamp. The clock moves only
  forward, so where such a cut-off is a lower bound of the whole condition, as `ts > …` alone or
  under `AND` is, and rises with the clock alone, the filter lets go of the rows behind it, and a
  change behind it gives nothing: a two-hour window over a day of marks holds about a sixth of what
  the whole log would. Beside an `OR`, or read from a parameter a view binds again, it holds every
  row. A part of the statement that reads no table at all, such as the days a report is computed
  for, is computed whole when the clock moves.
- **Aggregate filters.** An aggregate's `FILTER (WHERE …)` is maintained, and so is a `CASE` inside
  an aggregate, such as `SUM(CASE WHEN keep THEN x END)`, which the planner writes as one. A row the
  filter does not keep counts towards its group and towards no measure, so a group whose rows all
  fail the filter stays, with its sum NULL and its count 0, as a recompute gives it.
- **Exact sums.** A `DOUBLE` or `REAL` sum is kept exactly and rounded once when read: it is the
  correctly rounded sum of the group's rows, whatever order they arrived and left in, so it never
  drifts. A recompute adds in input order, so the two may differ in the last bits, which is what
  `EqualUpToRounding` admits. Integer and `DECIMAL` sums are exact either way.
- **As-of seeks.** An as-of join the planner chose to seek an index keeps none of its table: only its
  left rows, each with the values of the row it matches. The left rows that arrive, those under a key
  a row was appended to, those whose match a compaction took out, and, after any other change to the
  table, every one are matched again; a compaction that takes out only rows nothing matches moves no
  match. Its
  state does not grow with the table's history. Most need no seek: a row that leaves hands its match
  to a row arriving with the same key and time, and a seek back from a time keeps each key's last
  row, which a row at or after it matches — at the clock, in the usual case. The statement's own seek
  finds the rest, and each key's last row once a row is appended under the key.
- **Ties** break as the executor breaks them: an as-of join's right rows keep their places in their
  in-process table, and an as-of seek's ties are the seek's own.
- **As-of joins to a database, another catalog, a join or groups,** and to an in-process table of
  which the clock, or a parameter the view binds again, decides which rows are in. Such a right
  input has no order that lasts from one update to the next, so nothing could decide between two of
  its rows with one key and time. The join is maintained where there can be no two: where a unique
  key of the right input is within the join's keys and its time. For `ASOF JOIN rates r
  MATCH_CONDITION r.ts <= f.ts ON r.symbol = f.symbol`, that is a unique key on `(symbol, ts)`, or
  on either alone. A database's own keys are found with its tables, and `UniqueKey` in the table's
  registration declares one. `GROUP BY symbol, ts` makes one of any rows. A column held equal to a
  constant, as by `ON r.symbol = 'EUR'`, counts as one of the join's keys, and so does one cast to a
  wider type. A column computed in another way, or shown under a mask, does not. Without such a key
  the view is refused when it is made, naming the columns to declare or group by. Where the data
  breaks a key that was declared, the view matches one of the tied rows, the same one whatever order
  they came in. A row with a NULL key or time matches nothing.
- **As-of joins up to the clock.** An in-process table needs no unique key where the clock only lets
  its rows in by the time the join reads, as `ts <= @now` does here:

  ```sql
  SELECT f.id, q.px
  FROM fills f
  ASOF JOIN (SELECT symbol, ts, px FROM quotes WHERE ts <= @now) q
    MATCH_CONDITION q.ts <= f.ts ON q.symbol = f.symbol
  ```

  Rows of one time come in together, in their order in the table, so ties break as the statement
  breaks them. Rows appended are followed as changes. Any other change to the table, such as a
  `Replace` that trims a log, makes the view compute its rows from nothing in that update. If you
  trim often, bound the left rows by the clock instead:

  ```sql
  SELECT f.id, q.px
  FROM (SELECT id, symbol, ts FROM fills WHERE ts <= @now) f
  ASOF JOIN quotes q
    MATCH_CONDITION q.ts <= f.ts ON q.symbol = f.symbol
  ```

  No quote after the clock can match a fill at or before it, so this finds the same quotes for those
  fills. A `Replace` then reads the quotes and matches the fills again, and the rest of the view
  follows only what changed. It leaves out the fills after the clock, which the first form gives with
  the last quote so far. It suits a match on `<=` or `<`: one on `>=` or `>` looks ahead, so it needs
  the first form.

  A bound on another column, as `seen <= @now`, or one that takes rows out, as
  `ts > @now - INTERVAL '5' MINUTE`, needs the unique key.
- **Lookups.** An index lookup pinned to keys, as a constant key or an `IN` list makes, is read as
  its table is: the table's changes, kept to those keys. Under an as-of join, such as one keyed
  `ON r.symbol = 'EUR'`, it is maintained when it looks up one key, forwards, through an ordered index
  the table builds whose later columns are the join's keys or its time: that index keeps rows with
  one key and time in their order in the table, so the ties are the table's. Otherwise key the join
  on both sides. Which the planner chooses, a seek or a lookup, depends on the tables' sizes.
- **`ORDER BY … LIMIT`** at the statement's end is maintained, in whichever form the planner wrote
  it, and so is an `OFFSET`. The step holds rows in the `LIMIT`'s order, compared as the executor's
  sort compares them, and sends readers only the rows that crossed into or out of the window.
  - Over an aggregate, a join or an as-of join it holds every row its input gives: over an aggregate,
    one per group.
  - Over a table read through filters and projections it holds the first `offset + count` rows and
    a margin of as many again. When removals leave the window short of rows it no longer holds, it
    reads the table again in the same update. So a feed of a table's newest rows holds a few hundred
    rows, never the table, and an append-only table never makes it read again.
  - A `LIMIT ?` binds once, when the view is made, and cannot be declared rebindable (see "Moving a
    view's parameters").
  - Two rows that tie under the whole order have one key, so the key does not hold before the
    `LIMIT`: the view is faulted with `DeclarationNotHeld`, saying so.
- **Right joins.** The planner may write a statement's `LEFT JOIN` as a `RIGHT JOIN` with its sides
  swapped, where building on the other side is cheaper, and a policy's joins make that more likely as
  the tables grow. Such a join is maintained as the left join it mirrors, so the same view is
  maintained whichever side the planner chose.
- **Semi and anti joins.** An `EXISTS` or an `IN` over a subquery, which the planner writes as a
  semi join, is maintained. A left row is given while at least one right row matches it, so a right
  row's change moves it in or out only when the count of its matches crosses zero. An anti join gives
  a left row while none does.
- **Joins that seek a table under a policy.** A join whose left side is a table under an access
  policy, read through filters and projections, holds its right side alone when the join has no
  condition but its keys and an index of the table begins with them: a right row that arrives or
  leaves finds the left rows of its key through the index. So a view under a policy holds its
  reader's share, not the table ([A view under an access policy](#a-view-under-an-access-policy)).
- **Index lookups over a range** are kept as a filter over the table: the index's leading keys held
  equal and the next one between its bounds. A bound that reads the clock or a rebindable parameter
  makes it a filter that moves, as such a filter does: a cut-off on an indexed time reads again only
  the rows between the old cut and the new.
- **Window functions.** A window is maintained when one change can move only so many of its rows:
  every frame ends at the current row, a number of rows or a range before it, or a number of rows
  or a range after it, as `LAG`, `LEAD`, `ROW_NUMBER`, `RANK`, `DENSE_RANK`, `FIRST_VALUE` and every
  aggregate over such a frame do.
  - It holds its input rows, each partition in its order, and each row's values. An update computes
    again, by the same window a recompute runs, only the rows whose values a change can reach, and
    reads only the rows those values read: a `LAG(x, 2)` the two rows after a change, a running
    call every row after it. A running `SUM`, `COUNT`, `MIN`, `MAX`, `ROW_NUMBER`, `RANK`,
    `DENSE_RANK` or `FIRST_VALUE` resumes from the value it held at the row before, so it reads none
    of the rows before. Readers are sent the rows whose values moved.
  - So an append at a partition's end costs its own rows: a running sum over 128,000 rows in eight
    partitions took 0.2 ms an update for a row appended to each, against 204 ms for a run. A change
    in the past costs the rows from it to the partition's end for a running call. A `RANGE` frame
    with an offset, such as an hour, reads from the partition's start.
  - Resumed over DOUBLE, a running sum adds the value before to the rest, which can differ from a
    recompute in the last bits: such a view is made with `ViewExactness.EqualUpToRounding`, as any
    view with a sum over DOUBLE is.
  - A frame that reaches the end of its partition, an aggregate `OVER (PARTITION BY …)` with no
    `ORDER BY`, `NTILE`, `PERCENT_RANK` and `CUME_DIST` are refused: one change moves every row of
    the partition.
  - A call whose value depends on which of two tied rows comes first — a `ROWS` frame, `LAG`,
    `LEAD`, `ROW_NUMBER`, `FIRST_VALUE` — is refused unless its partition and order keys cover a
    unique key its input declares: a table's `UniqueKey`, `Keyed` or unique index, or an
    aggregate's groups. The key holds through filters and projections, and through a join that
    meets each row once at most: an equi-join whose other side is unique on its join keys, a join
    with one row, a semi or an anti join, an as-of join. A `RANGE` frame, `RANK` and `DENSE_RANK`
    treat tied rows alike.
  - A call that reads the clock or a rebindable parameter computes every partition again when it
    moves.
- **What it costs.** `StateBytes` counts what the maintained statement keeps, against the view's
  `StateBudget`: a budget tuned for a recompute may need raising. The count is an estimate, made from
  counts the statement keeps as rows come and go, and comes within a few percent of what the heap
  holds; reading it costs the same however large the view. It leaves out the statement's plan and
  the buffers its operators work in, which the batch size bounds rather than the data: about a
  megabyte a view in the shapes measured. The first update computes everything, and
  takes longer than a recompute. The buffers its rows passed through are let go when it ends, so the
  view then holds its state and not the first update's rows.
- **State that empties is built afresh.** What a maintained statement keeps has room for the most rows
  it ever held, and removals free that room for reuse without giving it back. So once its states hold
  a quarter of the rows they have room for or fewer, as after a log is compacted, the view builds the
  statement afresh, as it moves to a new plan: at its next update, which gives the whole result once
  and sends readers only the keys that differ, or beside it under `LowJitter`. A view that lived
  through a compaction then holds about what a fresh view over the same rows holds.
- **A failed update** — a fault, a cancellation, the budget — leaves the view at the epoch it held.
  The next computes the statement from nothing, and a reader is sent only the keys that differ from
  what it holds.
- **What is not maintained.** A statement with any of these is refused when the view is made, with
  `UnsupportedInView`, naming the operator and where it is in the plan:
  - the window functions above that one change could move every row of, or that a tie decides;
  - a `LIMIT` before the statement's last step;
  - set operations but `UNION ALL`;
  - full joins;
  - `DISTINCT`, ordered, holistic and host aggregates;
  - an as-of join whose right input may hold two rows with one key and time, unless it is an in-process
    table read, or a lookup of one key in the table's order, through filters and projections that read
    neither the clock, but for an upper bound on the join's time, nor a parameter the view binds again;
  - an as-of seek whose key has one type in its table and another on its left;
  - the clock in a join's condition;
  - a source outside the engine's epochs, unless `DatabaseReads = WhenRefreshed`; with it, `PlanSwap =
    LowJitter`, which would ask the database for a second instance of the view;
  - a `LIST`, composite or `BINARY` value in what an operator keeps;
  - the reference executor.

  A view that recomputes takes all of them.

### Plans a view takes

Under `DeferPlanning()`, a view's statement is planned again in the background once a table it reads
has moved twofold, and the new plan is taken at a refresh, at `PlanAsync`, or as a refresh's
`PlanNow()` run ends. An incremental view then builds its state again on the new plan, which makes
that update its slowest. A host can say when that may happen and how much better a new plan must be,
and be told what each update cost:

```csharp
var options = new ViewOptions<Key, Row>
{
    // …
    RefreshQueryPlan = () => !market.Busy,
    PlanImprovementMargin = 0.25,
    Tracker = tracker,
};
```

- **`RefreshQueryPlan`** is asked before a new plan is requested because the numbers have drifted.
  - True requests one.
  - False leaves the statement on its plan, and asks the planner for nothing. The next refresh that
    defers its planning asks again, so a host can say no while it is busy, and refresh when it is not.
  - A tenfold drift that makes the statement stale asks it too: the view has the statement planned
    again by a background run, which asks as any run does.
  - A change in a table's shape requests a plan without asking: the old plan no longer fits.
  - It runs on a background thread, so keep it quick and leave the view alone. One that throws says
    no, and is logged.
- **`PlanImprovementMargin`** takes a new plan only when it costs at least that fraction less than the
  plan the view runs. The planner prices both plans on the new numbers. 0.25 takes a plan that costs
  at most three quarters of the one the view runs; zero takes any plan that costs less.
  - The planner applies the margin. A plan that saves less is never sent, so there is nothing to
    compile. The statement then measures drift from the new numbers, so it is planned again only
    once they move twofold more.
  - To price the plan the view runs, the planner keeps it. After an eviction or a restart, the
    planner no longer has it, so the margin cannot apply, and the new plan is taken.
  - A fraction below 0, or of 1 or more, is refused when the view is made.
- **The tracker** (`IViewCostTracker`) is told of each update that moves the view, on the update's
  thread. It hears:
  - the update's time;
  - the bytes allocated in the process meanwhile;
  - whether the update was whole;
  - the keys it changed;
  - the plan it ran.

  Something that reads it on another thread, such as `RefreshQueryPlan`, needs its figures kept where
  both can read them.
- **A view over a statement you prepared** is asked about that statement's plans. A statement carries
  one view's `RefreshQueryPlan` and margin, so a second view with either over it is refused while the
  first exists.

### Swapping plans without a stall

An incremental view can build a new plan beside the one it runs, so that no update pays for building
it:

```csharp
var options = new ViewOptions<Key, Row>
{
    // …
    Maintenance = ViewMaintenance.Incremental,
    PlanSwap = ViewPlanSwap.LowJitter,
};
```

`LowJitter` trades memory for steady update times:

- **The running instance** keeps serving readers, and its updates go on as usual.
- **The new instance**, on the new plan, computes its state from nothing in its first update, which
  is the slow part. It runs in the background, over the tables as they were when it began. It
  begins as soon as the statement takes the new plan: at a refresh, at `PlanAsync`, or as a
  `PlanNow()` run ends.
- **The first update after the new instance is built swaps it in.** It catches up to that update's
  tables, and the view compares its whole result with its rows. Readers keep their place, and are
  sent only the keys whose rows differ. The running instance is let go.
- **Until the swap, the view holds both instances' state.** `StateBytes` counts the new instance once
  it is built. `StateBudget` is checked against the instance that serves, since the swap lets one go.
- **A newer plan while the new instance builds** stops the build, and starts one on the newest plan.
- **A build that fails** is logged, and the view keeps the running instance on its plan, as it does
  with a plan it cannot maintain.
- **A tenfold drift** does not prepare the statement anew: it is planned again in the background, in
  place, and the view builds the new plan beside its own, or keeps its plan, nothing rebuilt, when
  the plan comes back the same.
- **A statement prepared again**, after a change of shape, lets the new instance go. The view
  computes the new statement whole, as before.
- **The tracker** hears the swap as an update that is not whole, and that ran the new plan. Until the
  swap, the updates it hears of ran blue's plan.
- **A view that recomputes refuses the option**: it takes a new plan at its next update at no extra
  cost.

The build uses the host's spare time. Where updates run back to back, it competes with them.

### Changing what a view reads, without a pause

A host can compact the tables under its views, or replace them whole, while the views go on
serving:

```csharp
// Steady changes: appends that leave their planning to the background, with no closure.
await engine.RefreshAsync(
    (mem, batch), static (refresh, s) => refresh.Append(s.mem, "fills", s.batch).DeferPlanning(), ct);

// The cutover: one refresh replaces the tables, and plans now.
await engine.RefreshAsync(
    refresh => refresh.Replace(mem, "fills", fills).Replace(mem, "books", books).PlanNow(), ct);
```

- **The views** are incremental, with `PlanSwap = ViewPlanSwap.LowJitter`.
- **Steady changes** are appends, in refreshes that defer their planning, so each costs what it
  adds.
- **A compaction** is a replacement prepared off the refresh lock (`PrepareReplaceAsync`) while
  the appends go on, and committed in the next refresh. When it keeps the old rows in their
  order, a view takes it as the rows it took out and the rows appended since its cut. One
  prepared before a whole replacement can no longer commit: dispose it.
- **A whole replacement** goes in one refresh that plans now (`PlanNow()`). The engine starts its
  run once the refresh has published, so the cutover is the same whether you await the refresh
  or not, and whatever the views' `PlanSwap`.
- **Every version is answered** by the plan each view runs, which gives the same rows as the new
  one. The new plan is built beside it from the moment it swaps in, and takes over at the first
  update after the build, with the view's state kept and its readers in place, since the result's
  columns and key are the same.
- **Name what readers subscribe to** by the statement's `LogicalDigest`, which a new plan does
  not move.
- **To see each swap**, read the view's tracker: the update that first runs the new plan
  reports it in `ViewUpdate.PlanDigest`. The observer's `PlansTakenIn.Version` says when it was
  taken in.

### Moving a view's parameters

A view's parameters bind when it is made. Those it names in `ViewOptions.Rebindable` can be bound
again, and the view keeps its plan:

```csharp
var view = await engine.MaterializeAsync(
    "SELECT seq / 100 AS bucket, SUM(price) AS equity, " +
    "CASE WHEN SUM(price) < @level THEN 1 ELSE 0 END AS breached " +
    "FROM marks GROUP BY seq / 100",
    new ViewOptions<PointKey, PointRow>
    {
        Key = ["bucket"],
        Parameters = new { level = 5_500.0 },
        Rebindable = [new("level")],
        Maintenance = ViewMaintenance.Incremental,
        // …
    });

await view.RebindAsync(new { level = 5_520.0 });
```

- **A rebind is an update.** It binds the new values, brings the view to the latest epoch, and
  returns the view's stamp: the epoch's version, which is the one the view held when no refresh came
  between, and a generation one higher. The planner is not asked for anything.
- **Kept incrementally**, an operator that reads a rebindable parameter holds what it reads and
  runs again over it when the parameter moves, as one that reads the clock does when the clock
  moves. Readers get only the keys whose rows changed.
- **Where the parameter is read decides what a move costs.**
  - Read over the groups, as above, a move runs over the groups.
  - Read on a table, as in `WHERE price < @level`, the filter holds every row of the table it reads:
    over 200,000 rows, about 60 MB where the same view bound once holds about 1 MB, and a move runs
    over all of them.
  - Compared with a column of a time, date or integer type, as in `WHERE ts >= @from`, a move reads
    again only the rows between the old value and the new.
- **A `WITH` of a parameter**, such as `WITH t AS (SELECT CAST(@level AS DOUBLE) AS level)` joined
  to the statement, is the parameter itself once planned, so it is rebound the same way. Write the
  `CAST`: a parameter with nothing beside it to say its type is refused, naming it.
- **A list** after `IN` or `NOT IN` keeps the length it was bound with. Given a capacity,
  `new("picks", Capacity: 32)`, it binds any list of one element up to the capacity into the same
  plan, padded by repeating its first element, which changes neither `IN` nor `NOT IN`. Each row is
  then compared with as many values as the capacity. An empty list is refused: it cannot be padded
  with one of its own elements. For a list that may be empty, is long, or moves often, hold it as
  rows of a table and read it with `IN (SELECT …)`.
- **Refused when the view is made**, by name: a name the statement does not have, the clock's, a
  statement whose parameters have no names, a capacity on a parameter that takes no list or below
  the list it is made with. Kept incrementally, a parameter a `LIMIT` reads is refused too: it is
  fixed when the maintained plan starts. A view that recomputes rebinds it.
- **Refused at a rebind**, before anything moves: a name the view did not declare, a list where it
  was bound to one value, a list of another length, or beyond its capacity. A list tested by
  `IS NULL` stays a list, or stays NULL, since each has its own plan. A rebind whose update fails
  leaves the view with the values and the rows it held.

### A view under an access policy

A statement prepared through `EntitledEngine` makes a view as any other does, recomputed or
incremental. The view's rows are what the statement returns, at each epoch, to the principal it
was prepared for:

```csharp
var entitled = engine.WithEntitlements(new EntitlementsOptions(), audit);
var feed = await entitled.PrepareAsync(sql, entitlements.Bind(principal));
await using var view = await engine.MaterializeAsync(feed.Query, new ViewOptions<Key, Row>
{
    // …
    Maintenance = ViewMaintenance.Incremental,
});
```

- **The policy's steps are kept as the statement's.** A row filter is a filter; a mask, a
  placeholder or a group-size floor is a projection; a path is a join to the keys its grants name.
  Incremental maintenance runs them on the changes as it runs them on rows. When the view is made,
  its maintained plan is checked to keep every filter and projection over a table under the policy
  exactly as the statement's plan has it, and refused if it would not.
- **Grants that change belong in a table**, reached along a path. Sharing is then a row added in a
  refresh, and withdrawing a row deleted: the view gives or drops the rows they govern at its next
  update. Grants folded into the statement when it was prepared stand for the view's life: to revoke
  one, dispose of the view and make another. `view.ContextDigest` says which binding a view stands
  on, as `RequestContext.CanonicalHash` (no purpose or actor), so the views a changed grant touches
  are those whose digest is no longer `entitlements.Bind(principal).CanonicalHash`.
- **A changed policy** is taken in at the view's next update, which prepares its statement again for the
  same principal. Update your views right after such a change: their readers keep the rows they have until
  then. A view whose principal does not bind a name the new policy reads is refused at that update and
  serves nothing more, so dispose of it and make another.
- **An index on the table keeps a view to its reader's share.** A path joins the table to the keys
  its grants name, and a maintained join holds both its sides, so without an index every view holds
  a copy of the table. Where an index of the table begins with the column the path joins on — for
  grants that name rows, the table's key — the join holds the reader's keys alone. A grant that
  arrives or is withdrawn finds the rows of its key through the index, at the update's epoch, and a
  row that changes is matched against the keys held. `Keyed(…)` on an in-process table says how its
  rows change and does not index them: declare the index too, as `t.UniqueIndex(x => x.Seq)`.
- **Lists too long to fold** stay relations, as they do for an execution, and every update binds
  them from the view's context, or else from the one the statement was prepared with. The statement reads them through a
  membership test, or splits its rows over them with a semi and an anti join; both are maintained.
- **Every update is audited.** An `IEntitlementsAudit` hears one event per update that runs, before
  it runs, whether the view recomputes or is maintained. The event carries the purpose and actor of
  the context the view binds, or else of the one the statement was prepared with, the digest of the
  plan the update runs, and the
  `Version` the update brings the view to, which says which grants a table of grants held. An update
  at the epoch the view already holds runs nothing and raises nothing. Any refresh moves the epoch,
  though, even one that touches no table the view reads: the next update then runs, and is audited.
  An execution's event has no version.
- **A change of shape keeps the policy.** When a table the statement reads changes shape, the view
  prepares the statement again through the policy, with the same context, and its updates go on
  being audited.
- **One statement serves every principal's view.** Prepare the statement once for the shape of a
  context, and give each view its principal's values in `ViewOptions.Context`:

  ```csharp
  var feed = await entitled.PrepareAsync(sql, entitlements.Bind(anyone).Shape());
  await using var view = await engine.MaterializeAsync(feed.Query, new ViewOptions<Key, Row>
  {
      // …
      Maintenance = ViewMaintenance.Incremental,
      Context = entitlements.Bind(principal),
  });
  ```

  - The view binds those values for its life, at every update, recomputed or maintained, as an
    execution binds them. Its rows are what the statement returns for that principal, and each
    update's audit event carries that context's purpose and actor.
  - The values must fit the statement's shape as an execution's must: the same names, kinds and
    types, and for a tenant's plan, prepared with `Bind(principal, fold: …)`, the same values for
    what it folded. A view whose values do not fit is refused when it is made, and so is a view of a
    statement prepared for a shape that is given none.
  - A view made from a statement's text prepares it with no context, so it refuses one.

### What a view refuses

A view's rows are exactly what its statement returns at each epoch, so it refuses, when it is made,
what would make that untrue or unstable:

| Refused | Code | Instead |
|---|---|---|
| `SUM` or `AVG` over `REAL` or `DOUBLE` | `InexactAccumulation` | cast to `DECIMAL`, or `Exactness = EqualUpToRounding` |
| a host function declared `Stable()` or `Volatile()` | `NondeterministicFunction` | declare `Immutable()`, or join what it reads |
| one that does not say `Immutable()`, under `RequireExplicitImmutable` | `NondeterministicFunction` | declare `Immutable()` |
| the current time on an engine without a clock | `ClockRequired` | name `ChalkEngineOptions.Clock` |
| `ORDER BY` without `LIMIT`; a `LIMIT` not ordered by the key, or before the statement's last step | `UnsupportedInView` | drop it, order by every key column, or move it to the end |
| a source over a database, without the opt-in | `SourceOutsideEpochs` | `DatabaseReads = WhenRefreshed`, or load it into an in-process table |
| with it, a database read the rest of the statement binds: a lookup, broadcast or adaptive join | `UnsupportedInView` | let the join be local |
| under `Maintenance = Incremental`, what incremental maintenance does not keep | `UnsupportedInView` | `ViewMaintenance.Recompute` |

An `ORDER BY … LIMIT` is kept as the statement's last step, in whichever form the planner writes it:
a `TOPN`, or a `FETCH` over a read already in that order or over a sort. Each records the order whose
first rows it keeps. The `ORDER BY` must include every key column, so that no two rows tie and the
input's order never chooses between them. The statement may still filter or order by a column it
does not select.

A key the result gives twice faults the view with `DeclarationNotHeld`, naming the key, until the
view is disposed. A view's rows, with what it keeps of its databases or by incremental
maintenance, past its `StateBudget` fail the update with `MemoryBudgetExceeded`, and the view keeps
the epoch it held.

Not in this release: reading a view as of an earlier epoch, and a source that another engine also
refreshes, whose changes a view sees only at its next update.

## Logging a statement safely

Parameters keep values out of the SQL text. But hosts also write literal values into
SQL, and a slow-query log, a trace or an audit trail then keeps whatever was written.
Ask for a **redacted** text, and every literal becomes a keyed pseudonym: a short code
worked out from the value and a secret (the *salt*):

```csharp
await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
{
    ContextId = "demo",
    Sources = [rates],
    Planner = planner,
    Redaction = new RedactionOptions
    {
        IncludeRedactedSql = true,          // off by default; nothing is computed unless you ask
        Salt = hostSecret,                  // absent means a random per-engine salt
    },
});

var q = await engine.PrepareAsync("SELECT currency, ts FROM usd_rates WHERE currency = 'EUR' LIMIT 10");
log.LogInformation("{Sql}", q.RedactedSql);
// SELECT "currency", "ts" FROM "usd_rates" WHERE "currency" = /*REDACTED-1a2b3c4d:CHAR*/ FETCH NEXT 10 ROWS ONLY
//                                                                  ^ eight hex characters, keyed by your salt
```

Counts that are positions rather than values are kept: `LIMIT`, `OFFSET`, a window
frame's row count, and an ordinal in `GROUP BY` or `ORDER BY`. So the statement still
shows its shape.

The same option covers `PreparedQuery.PlanText`, and the query text a
`SourceExecutionException` quotes, so no log line about the statement is only half safe.
`ChalkEngine.RedactSqlAsync(sql)` redacts text that was never prepared. Its main use is
text that failed to parse: for that, it works from the parser's stream of tokens, and
keeps no values at all.

Two things are shown by name rather than by position:

- A parameter you wrote as `@name` reads as `@name` in the redacted text and in the plan
  text, not as the positional `?` the planner saw.
- A literal that is one of the request context's bound values — say, a tenant list
  folded into a policy's filter — carries the name it was bound under, next to its
  pseudonym. It does so in the plan text, and in the query text a source failure quotes:

```
/*REDACTED-3f9a1c2e:DECIMAL @ctx.tenant_id*/
```

The label says only that the value is the one bound under that name. Three details:

- A membership list folded into one set is named as the set.
- A value the optimiser converted to another type is another value, and carries no name.
- The label is only how the value is shown. It changes neither the pseudonym nor the
  structural hash.

Know two properties before you rely on redaction:

- **Equal values match within a statement's shape, and not across shapes.** The seed is
  keyed by the statement's structure, so `WHERE currency = 'EUR'` and
  `WHERE 'EUR' = currency` give different pseudonyms for the same value. With no salt
  supplied, a random one is made per engine, so nothing matches between two processes or
  two runs. That is the cautious default.
- **A pseudonym is not anonymisation.** A value with few possible values — a boolean, a
  status code, a small integer — can be found by trying them all, by anyone who knows
  the statement's shape and holds the salt. Keep the salt secret.

## Functions

A schema declares functions the way it declares tables, and they travel with the
catalog. Declaring one moves the catalog's *epoch* (its version), and every plan made in
that epoch knows about the function. A function may not take a name a built-in already
has. That is a registration error, not a shadowing, so a query that means `UPPER` never
quietly gets somebody else's. The built-in names include those
[that need no library](#functions-that-need-no-library), such as `LENGTH` and `DATE_TRUNC`.

```csharp
var source = new PocoSourceBuilder("mem")
    .AddTable("bars", bars)

    // Inlined by the planner: the call disappears and what is left is algebra.
    .AddFunction("pct_change", f => f
        .Scalar<double, double, double>("a", "b")
        .Strict()
        .Sql("(b - a) / a"))

    // Implemented in this process. Never pushed, never folded.
    .AddFunction("bucket_price", f => f
        .Scalar<double, double, double>("price", "width")
        .Optional("off", ChalkType.Float64(nullable: true), 0.0)
        .Strict()
        .Client())
    .Build();

await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
{
    ContextId = "app",
    Sources = [source],
    Planner = planner,
    Functions = registry => registry.AddScalar<double, double, double, double>(
        "bucket_price", (price, width, off) => (Math.Floor(price / width) * width) + off),
});
```

**A function belongs to its schema, as a table does.** `main.pct_change(a, b)` calls the one in `main`,
and two schemas may each have a function of one name. A call without a schema is of the first schema's,
so name the schema for any other. The same goes for a call in a SQL body. With
[several catalogs](#several-catalogs-sources-that-must-not-hear-of-each-other) the catalog may come first,
as in `us.us_orders.rate(x)`. A call that names a schema without that function is refused, and the message
says which schemas have one.

There are three kinds of implementation, and the planner treats each as what it is:

| Kind | Written as | What the planner does | Where it may run |
|---|---|---|---|
| **SQL** | `.Sql("(b - a) / a")` | Replaces the call with its body before validation, so the call is gone. A scalar body becomes its expression. An aggregate body becomes the built-in aggregates it is written with. A table body is a macro that expands into a sub-query. | Wherever the parts of its body may run |
| **Client** | `.Client()` | Nothing. The call travels by name, and is never pushed to a source or computed ahead of time. | In this process |
| **Native** | `.Native("md5")` | Writes it the way the source spells it, inside the pushed query. | In that source only. Anywhere else is a planning error that names it. |

The properties you declare change what Chalk does; they are not decoration:

- `Strict()` means NULL in, NULL out, without the body running.
- `Immutable()` (the default) means the planner may compute a call ahead of time, which
  is called *folding* it.
- `Stable()` means one value per execution when the arguments are constant.
- `Volatile()` means evaluated once per row, and never de-duplicated.
- `Increasing("t")` says an ordering survives the call. So `ORDER BY minute_of(ts)` over
  a table sorted by `ts` plans with no sort at all.
- `Cost(n)` and `Rows(n)` reach the cost model.

### Two ways to write the implementation

**Tier 1** is ordinary delegates, and it is the one to reach for. Chalk generates the
loop: it reads each value, calls the delegate, writes the result and whether it is NULL,
and skips a strict function's NULL values before the call. Nothing is allocated per row
unless the delegate allocates.

A client aggregate called with `DISTINCT` is given each value once, over a window too. One with a SQL
body is refused, since its body has no way to say it.

Aggregates are state machines of the same shape as PostgreSQL's: a starting state, a
step for each row, and a final result. The state and the result are fixed-width. A
STRING or BINARY input reaches one as a `ReadOnlySpan<byte>` over the value's own bytes.
So a byte total, a prefix count or a hash over text can be a Tier 1 aggregate.

An aggregate that keeps data of varying length per group — the longest label, a
concatenation, a sketch, a bitmap — is an `ArenaAggregateSpec`. Its state is still a
struct. What the struct cannot hold, it rents from the `ArenaScope` that every step
receives, and it keeps `ArenaHandle`s, which are two integers each. A STRING or BINARY
result is a span over the scope, copied into the result before the next group.

Neither form puts anything on the heap, and a state with a reference field is refused
when it is registered. The plain form first:

```csharp
registry.AddAggregate("wsum", new AggregateSpec<Sum, double, double?>
{
    Init = () => default,
    Add = (ref Sum s, double x) => s.Total += x,
    Remove = (ref Sum s, double x) => s.Total -= x,   // ⇒ a sliding frame slides
    Merge = (a, b) => new Sum { Total = a.Total + b.Total },
    Finish = s => s.Total,
});
```

`Remove` and `Merge` are promises about arithmetic, not hints. `Remove` says the state
can be moved backwards exactly. That lets a sliding window frame be updated, instead of
worked out again from scratch. With neither, each frame is recomputed from its rows: the
same answer, with more work.

You write a Tier 1 delegate in the CLR types a POCO property maps from:

| SQL type | CLR type |
|---|---|
| BOOL, I8, I16, I32, I64, FP32, FP64 | `bool`, `sbyte`, `short`, `int`, `long`, `float`, `double` |
| STRING | `ReadOnlySpan<byte>` in; `ReadOnlySpan<byte>` or `Utf8String` out; `string` either way |
| DECIMAL of up to 28 digits | `decimal` |
| DATE, TIME | `DateOnly`, `TimeOnly` |
| TIMESTAMP, TIMESTAMP_TZ | `DateTime`, `DateTimeOffset` (in UTC) |
| INTERVAL_DAY | `TimeSpan` |
| UUID | `Guid` |
| BINARY | `ReadOnlySpan<byte>` or `byte[]` in, declared BINARY explicitly for a span; `ReadOnlySpan<byte>`, `ReadOnlyMemory<byte>` or `byte[]` out |

A function that is not strict takes the nullable form of a value type, so it can see a
NULL. `string` and `byte[]` cost an allocation per row; the other types do not.

`Parameter<T>()` and `Returns<T>()` work out the SQL type from the CLR type, as a POCO
property would: `decimal` is DECIMAL(28, 10) and `DateTime` is TIMESTAMP(9). To declare
a narrower type, use `Parameter(name, type)`, and still implement it with `decimal` or
`DateTime`. A date or time may also be written as its raw count: `int` days, or `long`
units.

A number is rounded in a Tier 1 function as it is anywhere else, and a value converts
between DECIMAL and floating point the same way: see [Numbers](numbers.md).

Some values do not fit a Tier 1 type exactly:

- A DECIMAL wider than 28 digits has no CLR type. A Tier 1 function that uses one is
  refused when the engine is created. A Tier 2 kernel can read it.
- A time the SQL type cannot hold exactly is refused, not rounded. That includes a
  `TimeOnly` or `TimeSpan` with a fraction of a microsecond, and a `DateTime` with
  sub-millisecond ticks returned for a TIMESTAMP(3).
- A nanosecond TIMESTAMP read as a `DateTime` is truncated to its 100-nanosecond tick.

A Tier 1 aggregate works on fixed-width values. Its result may be any of these types
except BINARY. Its input may be any of them, or a STRING or BINARY read as a
`ReadOnlySpan<byte>`. A text or binary result needs an `ArenaAggregateSpec`.

**Tier 2** is the expression evaluator's own contract. Use it if you need SIMD, or want
to avoid a call per value:

```csharp
[Experimental("CHALK001")]
public interface IVectorFunction
{
    FunctionSignature Signature { get; }
    void Invoke(ReadOnlySpan<ColumnView> args, ColumnWriter result, in FunctionContext context);
}
```

It is public under the `CHALK001` diagnostic ID, because it is the engine's own
interface made visible. If you opt in, it may change before the first tagged release.
Tier 1 is built on top of Tier 2, so the two cannot drift apart.

Every signature is checked against the catalog when the engine is created. A missing
implementation, or a delegate with the wrong CLR types, fails before any query runs,
naming the function and both types. The row-at-a-time reference executor calls the same
implementations. That is what makes the differential test (see [Testing](#testing)) a
test of Chalk's plumbing rather than of your arithmetic.

### Composite results

A client-bodied function can return a small record instead of a single value, and SQL
can take the record apart by field. The record is the declaration:

```csharp
public readonly record struct Classification(Utf8String Category, double Confidence);

var source = new PocoSourceBuilder("mem")
    .AddTable("transactions", transactions)
    .AddFunction("classify_transaction", f => f
        .Scalar<ReadOnlySpan<byte>, double, Classification>("description", "amount")
        .Strict()
        .Client())
    .Build();

await using var engine = await ChalkEngine.CreateAsync(new ChalkEngineOptions
{
    ContextId = "app",
    Sources = [source],
    Planner = planner,
    Functions = registry => registry.AddScalar<ReadOnlySpan<byte>, double, Classification>(
        "classify_transaction", (description, amount) => classifier.Classify(description, amount)),
});
```

The result type is read off the record. Its fields are the record's public properties,
in the order a positional record's constructor declares them, and under the names it
gives them. So `Classification` is `COMPOSITE(Category STRING, Confidence FP64)`, with
both fields non-nullable.

- A `Nullable<T>` or `Utf8String?` property is a nullable field, and so is a `string`
  property.
- A `Classification?` result makes the composite itself nullable.
- An aggregate's `Finish` may return a record in the same way, grouped or over a window.

When the engine is created, the registered delegate's record is checked against the
declaration, field by field, and a mismatch names both. As with a parameter, a field may
be declared narrower than the record's type: a `decimal` property can serve a
DECIMAL(18, 2) field, and a `DateTime` a TIMESTAMP(6). A value the field cannot hold is
refused when it is written.

You read a field with `.name`, matched regardless of case like any identifier:

```sql
SELECT id,
       classify_transaction(description, amount).category   AS category,
       classify_transaction(description, amount).confidence AS confidence
FROM transactions
WHERE classify_transaction(description, amount).confidence > 0.8
ORDER BY confidence DESC
```

You can name a composite value in a sub-query and read it through the alias. Two
spellings look right but do not work:

| Instead of | Write | Because |
|---|---|---|
| `SELECT (classify_transaction(description, amount)).* FROM transactions` | `SELECT s.c.* FROM (SELECT classify_transaction(description, amount) AS c FROM transactions) AS s` | `(…).*` does not parse. Expand the composite through an alias |
| `SELECT c.category FROM (…) AS s` | `SELECT (c).category FROM (…) AS s`, or `s.c.category` | a bare `c.category` reads `c` as a table name, and fails with *Table 'c' not found* |

Selected whole, as in `SELECT id, classify_transaction(description, amount) AS c`, the
value reaches the host as one Arrow struct column. That is a `StructArray` whose
children are named `Category` and `Confidence`, and carry the fields' nullability. The
composite's own nullability is on the column, and a NULL composite is a null slot of the
column. Its STRING fields arrive in the layout `ChalkEngineOptions.Output.Strings` asks
for, like every STRING column:

```csharp
var c = (StructArray)batch.Column(1);
var category = (StringViewArray)c.Fields[0];   // utf8view by default
var confidence = (DoubleArray)c.Fields[1];
for (var i = 0; i < batch.Length; i++)
{
    if (c.IsNull(i)) continue;                 // STRICT, and the amount was NULL
    ReadOnlySpan<byte> text = category.GetBytes(i);
    double sure = confidence.GetValue(i)!.Value;
}
```

Or read the column back as the record itself, a batch at a time:

```csharp
var classifications = new Classification?[batch.Length];
batch.Column(1).ReadComposites<Classification?>(classifications);   // null where the composite is
```

or one cell at a time:

```csharp
var c = batch.Column(1);
for (var i = 0; i < batch.Length; i++)
{
    if (c.TryGetComposite<Classification>(i, out var classification))
    {
        // classification.Category borrows the batch's memory; ToString() copies it.
    }
}
```

`ReadComposites<T>`, `GetComposite<T>` and `TryGetComposite<T>` (in `Chalk.Arrow`) match
`T`'s properties, or a positional record's constructor parameters, to the composite's
fields by name, ignoring case. Each field is read as a function's parameter would be, so
any Tier 1 form of the field's type works: `decimal` for a DECIMAL(18, 2), and
`DateOnly` or `int` days for a DATE.

- `T` may be a record struct, a record class, or a class with a parameterless
  constructor and settable properties.
- A field that `T` does not name is not read. A nullable field needs a member that can
  hold its NULL.
- For a NULL composite, `TryGetComposite` returns `false`. `GetComposite` and
  `ReadComposites` return null into a class or a `Classification?`. Into any other
  struct, a NULL composite is refused, naming the row.
- The binding is built on the first read of a given `T` and struct type, and then
  cached. A mismatch is refused on that first read, naming both sides.

Value fields are read from the batch's own buffers, so reading a record struct of value
fields allocates nothing. A `Utf8String`, `ReadOnlyMemory<byte>`, `string` or `byte[]`
field is a copy, allocated per row. That is because the record may be kept after the
batch, and a slice of the batch could be read again after the engine had reused its
memory. A host that wants the text without a copy reads the field's own Arrow array as a
span. A record class is one object per row.

A DECIMAL field wider than 28 digits binds to a `decimal` too, and a value that does not
fit is refused by name, at its row. `ReadComposites` sets the read up once for the whole
batch, so it is the way to read many rows.

Say the same call appears more than once in one select list, or more than once in one
condition. If its function is `Immutable()` or `Stable()`, it runs once per row. So the
two fields in the select list above cost one classification per row, not two. The
`WHERE` clause is a step of its own, and classifies the rows it filters once more. A
`Volatile()` function still runs once for each time it appears. The same holds for any
expression written more than once within one step — a built-in call, a `CAST`, a `CASE`,
an `IN` or a field access — unless something inside it is `Volatile()`.

Within one expression, a part a condition guards is evaluated only for the rows the condition
leaves to it: a `CASE` branch for the rows that take it, a later `WHEN` for the rows no earlier
one took, and an `AND`'s or an `OR`'s later operand for the rows the earlier ones left
undecided. So `CASE WHEN Divisor <> 0 THEN 10 / Divisor END` and
`Divisor <> 0 AND 10 / Divisor > 2` divide no row by zero. An aggregate's `FILTER` guards its
argument in the same way.

Your function is called only for the rows its expression is evaluated for. It is never handed
a row that an earlier filter, a policy or one of these guards has left out, and nor is a kernel
that takes whole columns. A function you declared `.Leakproof()` is the exception: the planner
may move its call below a policy's filter.

Under entitlements (see [Entitlements](#entitlements--row-and-column-disclosure)), a
composite-valued function is a client body like any other. It is handed each column as
the principal may see it, including a mask or a placeholder. The composite, and each of
its fields, are reported as disclosing what that column discloses.

A *population-only* column is one a principal may aggregate but not read row by row. Its
allow-list may name a user-defined aggregate, including a composite-valued one, only
when the aggregate's declaration says `.Population()`:

```csharp
public readonly record struct AmountSummary(long Total, long Tally);

builder.AddFunction("amount_summary", f => f
    .Aggregate<long, AmountSummary>("amount")
    .Population()
    .Client());
```

`.Population()` is your promise that the aggregate's result describes the group as a
whole, and never one row's value — in every field of a composite result, too. A total, a
count or a mean keeps the promise. A minimum, a maximum, a first value or a list of the
values does not. Nothing can check the promise, so, like `.Leakproof()`, Chalk records
it and relies on it. An allow-list that names a user-defined aggregate without it is
refused when the engine is created, and the message says how to declare it. The
group-size floor then guards the aggregate as it guards `COUNT`: a group smaller than
the floor gives a NULL composite, the whole value, and the report says `Aggregate`.

The limits:

- A field is one of the Tier 1 types above, or a nullable form of one. A `byte[]` or
  `string` property is a nullable field. A property of any other type is refused at
  registration, naming it.
- A composite value is one level deep. A record inside a record, or a list inside one,
  is refused.
- A composite value has no ordering and no equality. Chalk refuses comparing one,
  sorting, grouping or partitioning by one, `DISTINCT` over one, `CAST`ing one, joining
  on one, and passing one to a built-in aggregate. The message names the construct, in
  the statement's own words, and the way around it, which is nearly always one of the
  composite's fields. `IS NULL` works, and `UNION ALL` carries a composite value.
- `CASE` and `COALESCE` can choose between composite values of one type (the same
  fields, named and typed alike) and a `NULL`. A choice between composites of different
  types, or between a composite and a scalar, is refused.
- A composite value comes out of a client-bodied function, or out of an in-process
  table's column (below). It is never a parameter. A SQL-bodied or native function
  cannot return one, and SQL cannot build one: `ROW(…)` is refused.

### Composite columns

A member of a POCO table whose type is a record is a composite column. Its type is
worked out exactly like a function's record result: its fields are the record's public
properties, in order and under the record's own names, and each is one of the Tier 1
types.

- A record struct member is never NULL, and its `Nullable<T>` form may be.
- A record class member follows the rule for a `string` member: it is nullable, unless
  the compiler annotates it as not null. So `Venue?` is a nullable composite.

```csharp
public readonly record struct Side(double Price, long Size);
public sealed record Venue(Utf8String Name, string? Country);
public sealed record Quote(long Id, Utf8String Symbol, Side Bid, Side? Ask, Venue? Venue);

var source = new PocoSourceBuilder("mem")
    .NamingPolicy(PocoNamingPolicy.SnakeCase)
    .AddTable("quotes", quotes, t => t
        .OrderedBy(q => q.Id)
        .UniqueKey(q => q.Id)
        .Index(q => q.Symbol))
    .Build();
```

`bid` is `COMPOSITE(Price FP64, Size I64)`, `ask` is the same made nullable, and `venue`
is a nullable `COMPOSITE(Name STRING, Country STRING?)`. The naming policy names the
columns. The fields keep the record's names, and match regardless of case like any
identifier. You read a composite column the same ways as a function's composite: whole,
by field, with `t.c.*`, and with `SELECT *`, which carries it whole.

```sql
SELECT q.id, q.ask.price AS ask, q.venue.country AS country
FROM quotes q
WHERE q.bid.price > 400 AND q.ask IS NOT NULL
ORDER BY q.ask.price DESC
```

A field can filter, order and group. The column itself is carried whole through a sort,
a join, or a lookup on another column. It reaches the host as a struct column, which
`ReadComposites<T>` reads back as the record. Each field is staged as a column of its
own type would be, so scanning a composite column allocates nothing per row beyond what
its fields would as separate columns.

The limits, on top of those for every composite value above:

- A composite column is read only from an in-process source. A `REMOTE` source that
  declares one is refused at registration, naming the table and the column. Declare its
  fields as columns of their own.
- Nothing is keyed, indexed or ordered on a composite column, or on a field of one.
  `UniqueKey`, `OrderedBy`, `ForeignKey`, `Index` or a clustered index's `Covering` that
  names a composite member, or a field of one, is refused at `Build()`, naming the
  member. A clustered index on a table with a composite column names its covering set,
  and leaves the column out.
- A composite column carries no statistics, and an override for one is refused.
- `AkadeSource` describes no index over a composite member. An Akade index keyed by the
  record is not an access path, and the column is read through the scan like any
  unindexed member.

Under entitlements, a composite column is a column, and a rule may name it — the column
as a whole, never a field. It is disclosed whole or withheld whole: `Full`, or `None`.
The placeholder for `None` is the NULL composite, so every field of a withheld value
reads as NULL. `Masked`, `AggregateOnly` and `Test` are refused at registration (for a
POCO table, at `Build()`), naming the column and the verdict, because:

- no expression builds a composite value to mask it with;
- no built-in aggregate takes one;
- a composite value has no equality to test.

A mask, a placeholder, an allow-list and the statistical opt-in are refused on one too.
A rule's condition may read a field of it:

```csharp
new ColumnEntitlementDescriptor
{
    Column = 2,   // contact, a ContactCard
    Rules =
    [
        new DisclosureRule { When = "org_id IN (@ctx.manager_orgs)", Then = Disclosure.Full },
        new DisclosureRule
        {
            When = "org_id IN (@ctx.agent_orgs) AND (contact).tier >= 2",
            Then = Disclosure.Full,
        },
    ],
    Otherwise = Disclosure.None,
}
```

The report gives the column its own disclosure, and gives a field read from it the same
one.

## Entitlements — row and column disclosure

*Entitlements* decide what each principal may see. (The *principal* is the user a query
runs for.) For every table, they answer two questions: which rows may this principal
see, and how much of each column may they read?

Entitlements come in two layers, and both are complete:

- **Layer A** is the core. It knows one small vocabulary. Each table may have an
  *entitlement*: a *row predicate* (a filter that picks the rows the principal may see)
  and, for each column, *disclosure rules*. Layer A knows nothing about tenancies, roles
  or realms.
- **Layer B** is a policy model — the model a host thinks in — with a compiler that
  turns it into layer A's vocabulary. The shipped tenancy package is one. It compiles a
  role model down to those descriptors.

Row and column disclosure is a layer of its own, separate from everything else. It is
enforced by one rewrite of the logical plan, above every source and below every planner
rule. So POCO, ADO.NET, DuckDB and federated queries are all covered in the same way.

For a catalog that carries an entitlement, Chalk:

- rewrites each statement;
- refuses a statement where a disclosure forbids it, and says what it refused and what the
  result would have been;
- reports what each column disclosed;
- enforces all of this whether the table is a POCO collection, or a table in a database
  on the other side of a network.

The separation is part of the structure. The policy is an extension that the request
carries, and a decorator that the client applies. The core contract names no entitlement
type.

**The way in is a decorator.** `engine.WithEntitlements(options)` wraps an engine. Every
statement prepared through the wrapper carries the policy, and you get back what the
policy did:

```csharp
await using var engine = await ChalkEngine.CreateAsync(options);
var entitled = engine.WithEntitlements(new EntitlementsOptions(), audit: null);

var prepared = await entitled.PrepareAsync(
    "SELECT id, first_name FROM members ORDER BY id", entitlements.Bind(principal));

Console.WriteLine(prepared.Columns[1].Disclosure);        // Full, Masked, Redacted, …
Console.WriteLine(prepared.Entitlements.Tables[0].Visibility);
await using var run = await engine.ExecuteAsync(prepared);
```

Everything to do with entitlements lives in the `Chalk.Entitlements` package. None of it
is on `ChalkEngine`, `PrepareOptions` or `PreparedQuery`. The options travel as one
`google.protobuf.Any`, in the request's single extension slot, and the report and the
explanation come back in the response's slot. A host that does not reference the package
**cannot construct** an entitlement message. The sidecar refuses an extension it has no
handler for, rather than ignoring it, because a policy that was silently dropped would
be a policy not enforced.

So entitlements cost nothing when unused, by design as well as by measurement:

- A table without an entitlement adds no bytes to the catalog.
- The entitlement pass is installed only when the registered catalog carries an
  entitlement. Its absence shows in the planner's stage list.
- The same statements over the same tables, without the descriptors, plan to the same
  bytes and the same digest.

`RequestContext` and `PrepareAsync(sql, context)` stay on the core engine, because named
bound values are a core feature. SQL the host registers with the catalog, such as a table's
row predicate, and a policy's rules refer to them as `@ctx.<name>`. A statement never reads
the context itself: in a statement's text `@ctx` is an ordinary named parameter, so
`org_id IN (@ctx.my_orgs)` is refused as an untyped parameter, and `@ctx.user` as a syntax
error, before any bound value is reached. A statement that needs one of a principal's values
binds it as a parameter of its own, or leaves the question to the policy.

**A table with no tenancy column of its own.** A chat message belongs to a thread, a
line item to an order, a comment to a post — and the row itself says nothing about who
may read it. `messages.Tenancy(t => t.Through(messages.Column("thread_id")))` declares
the relationship once, and reads the parent table and its key from the declared foreign
key. The planner compiles it into one join with the parent's own entitled scan, so the
child is exactly as visible as its parent, by every way into the parent: its tenancy
grants, its resource owner, its host predicates. The parent must restrict its rows, by a
row predicate, a `Through` of its own or a path: through an unrestricted parent restricts
nothing, and is refused with `InvalidTenancyPath`. A visibility rule of the child's own
that would admit fewer roles, or hold in fewer scopes, than the parent's is refused,
because the join cannot hold it. To make a child narrower than its parent, take the
parent's kinds along `Inherited` paths, where the parent's rule and the child's own both
hold. A reader holds on a child row the roles it holds on the parent row, so what the
child's columns disclose is decided once per parent row, on the parent's side of the
join, not once per child row. A rule for a role held along a declared path decides only
the rows the path reaches: a row reached by a direct dimension beside it takes the rule
that holds there. Where the parent's whole chain is visible, over a NOT NULL
declared key, the join is left out altogether, and the visibility is ALL. Tutorial
chapter 11 shows three principals running one statement over such a table.

**`Through` or paths.** Take orders visible to managers, agents and suppliers, each
placed by a customer (its `ResourceOwner`) and related to the vendors of the items its
lines carry. Order 1 has line 1, an item of vendor 1's, and line 2, one of vendor 2's.

- **Entitled `Through` its order,** a line is read by every way into the order. The
  customer who placed order 1 reads both its lines. Vendor 2's supplier reads order 1
  because line 2 carries its item, and so reads line 1 too.
- **Along paths,** `Inherited(org).Through(orders)` and `Inherited(vendor).Through(items)`,
  each kind is its own route. The supplier reads line 2 alone, and the customer, whom no
  kind names, reads neither line.

So use `Through` for a child that is part of its parent, like a message in its thread,
and paths for a child whose readers differ from its parent's.

**A column that says what each row disclosed.** The per-column report is one label for
the whole result. That is all a caller needs — until a principal is a manager in one
tenancy and an analyst in another, and the label is `PerRow`. Set
`IncludeDisclosureColumns`, and every column that comes from an entitled table is joined
by a companion column, `<name>__disclosure`. It is a STRING holding `FULL`, `MASKED`,
`AGGREGATE` or `REDACTED` for that row. You can configure the suffix. A companion whose
name collides with a name the statement already produces is refused at prepare, not
renamed.

**One policy, two members, for a column that discloses nothing:**

- `Redaction.StarExpansion` says what happens to such a column when a `SELECT *` brought
  it in: a placeholder, left out, or refused.
- `Redaction.NamedColumns` says what happens when the statement named the column itself.
  It is a placeholder, unless the host would rather be told and says `Refuse`.

Dropping a named column is not offered, because that would be a silent failure.

### Binding the context

A *request context* holds named scalars, lists and relations that a policy's SQL refers
to as `@ctx.<name>`. A context does not have to be all or nothing. Each name may be
bound in one of two ways:

- as a **value**, which the planner writes straight into the plan (it *folds* it);
- as a **shape** — a kind and a type, but no value — which becomes a parameter or a
  bound table, and is filled in at each execution.

For example, fold a tenant's grants and leave the principal open. The plan is then the
*tenant's*: one plan and one digest, shared by every principal of that tenant, with the
tenancy filter in the plan's leaf, where a source can be asked to apply it.

With the tenancy package that is `Bind(principal, fold: ["org"])`. The named dimensions'
grants fold, and so do the flags that say which roles the principal holds everywhere,
because they are part of the role set the plan is for. The subject lists and the
principal's own scalars, such as `user`, stay open.

**One plan for many principals.** Usually you prepare a query with one principal's full
context, and the planner writes that principal's values straight into the plan. The plan
then fits those values only, so a principal with other values needs another plan. A host
with many principals can prepare once with `context.Shape()` instead. A shape lists the
context's names, and says whether each is a single value or a list and what type it has,
but it holds no values, and no `Purpose` or `Actor` either: those describe one request,
and each execution brings its own. The planner folds nothing, and the plan leaves a gap
wherever a value belongs:

- A test of whether a row's value is in a context list, such as
  `org_id IN (@ctx.manager_orgs)`, is answered at execution, from the list you bind
  then.
- Each `@ctx` scalar becomes a parameter that carries its own name.

Two principals whose contexts have the same shape share one plan and one digest.
`engine.ExecuteAsync(query, context)` then binds the values. A context of another shape
is refused before anything runs.

**Narrowing.** A plan that left something open can be told more later.
`PreparedQuery.NarrowAsync(more)` returns the plan that `PrepareAsync(sql, union)` would
have given, where `union` is the base context plus `more`. It is the same plan with the
same digest, because it *is* the union. A value the base plan already folded is refused,
naming it, because that value is already in the leaf and in the digest. What narrowing
buys is speed: the sidecar may still hold the base plan's converted tree, and start from
there. The stage list then says `narrowed from <digest>`. A sidecar that no longer holds
it plans from SQL, and produces exactly the same plan.

`docs/tutorial.md` chapter 13 shows three tiers side by side — a base plan, a tenant's
plan and one person's plan — over a DuckDB database. It shows the digests, the stage
lists, the rows and, because the tables are in a real source, the SQL each tier asks the
source for.

### The guarantees

- **The descriptor.** `TableDescriptor.Entitlement` carries:
  - a row predicate;
  - for each column, an ordered list of `DisclosureRule`s (the first match wins, and
    each may have a mask), an `Otherwise` default, a mask, a placeholder, a group-size
    floor, and the population aggregates allowed over the column.

  Conditions and masks are SQL text in Chalk's own dialect. Any host language can
  produce it, and it can be read in plan text and in an audit log. The descriptor has a
  content hash, so a changed policy is a different plan by construction. The descriptor
  is validated at registration, which refuses, for example:
  - a mask that no rule could reach;
  - an aggregate that reports one row's value rather than a population;
  - a column whose default is anything but `None`, on a table whose rows are filtered.
- **Context binding.** `PrepareAsync(sql, context)` takes a `RequestContext` of named
  scalars, lists and relations, which a policy's SQL refers to as `@ctx.<name>`. The
  planner folds it at prepare:
  - a scalar becomes a literal;
  - a small list becomes an `IN` list;
  - an empty list makes its membership test `FALSE`;
  - a list too large to fold stays a relation, which the executor loads when the query
    runs (it *materialises* it). So its rows are never in the plan, the digest or a
    cache key.

  A value whose type is stated, in `ScalarTypes` or in a binding's `ColumnTypes`, is
  held to the same rule as a statement's parameter (see [What a value binds
  to](#what-a-value-binds-to)). It is converted by the engine's `BindingConverters`. For
  example, `1.5` bound to an `I32` list is refused by `PrepareAsync` (or by
  `ExecuteAsync`, for a value bound at execution), naming the binding and the column. It
  never grants organisation 2. A value with no stated type takes its type from its CLR
  type, as before, and a `DateTime` of kind `Utc` is a `TIMESTAMP WITH TIME ZONE`.
- **The rewrite.** Every scan of an entitled table becomes three steps, one on top of
  the other: the scan; a filter holding the folded row predicate; and a projection of
  per-column *sanitisers*, the expressions that decide what each column shows. Nothing
  else in the plan changes. So a filter, a join key, a grouping, an ordering or a window
  on a masked column works on the *masked* value. For example, an agent's
  `ORDER BY last_name` sorts by initials, rather than returning nothing. The folded
  rules are also simplified using what the leaf's own filter already guarantees. So a
  principal who is an agent in the only organisation they can see gets the plain mask,
  not a `CASE` that tests an identifier the filter has already fixed.
- **Population-only columns.** Say an auditor may aggregate a column but not read it.
  Chalk follows that column upward to everything that uses it. Unless every use is an
  allow-listed population aggregate that takes the column directly, as a bare reference,
  the statement is refused, naming the table, the column and the use, and the aggregates
  the column allows (see [When a statement is refused](#when-a-statement-is-refused)). A
  user-defined
  aggregate counts only when its declaration says `.Population()` (see *Composite
  results*). Where the host asks for a floor, each aggregate that uses the column is
  guarded: `CASE WHEN COUNT(c) >= k THEN agg ELSE NULL END`. The count takes the
  aggregate's own `FILTER`, so a filtered aggregate is guarded over the rows its filter
  keeps, and a `FILTER` cannot single out rows the floor withholds. No floor ships, so a
  catalog with population-only columns and no small-group rule pays nothing. A host that
  wants a floor gives it at planning, through `EntitlementsOptions.DefaultMinGroupSize`, or
  per column on the descriptor.
- **Statistical columns.** A host may decide that a column is protected by
  *query-set-size control* rather than by a mask: `ColumnEntitlement.Statistical`. The
  raw value may then decide which rows an aggregate reports on, in filters, join
  conditions, an aggregate's `FILTER`, and grouping keys, but only in a statement where:
  - every output column is an aggregate or a group key;
  - there is no window anywhere;
  - no individual is pinned or excluded. (A comparison on, or a grouping by, a declared
    unique key is refused, wherever the statement writes it, an aggregate's `FILTER`
    included.)

  A group smaller than the floor is then **dropped**, rather than set to NULL, because
  with a raw grouping key, the key itself is the disclosure. An aggregate whose `FILTER`
  reads the column is held to the floor over the rows its filter keeps: below it, a
  count of none included, the aggregate is NULL while its group stands. An aggregate's
  argument computed from the column, such as `SUM(CASE WHEN … THEN 1 ELSE 0 END)`, is
  refused; write the condition as the aggregate's `FILTER`. Outside such a statement,
  the opt-in does not apply, and the column keeps its mask.
- **Two kernels.**
  - `FINGERPRINT(value, key)` is a keyed, stable pseudonym: HMAC-SHA-256, with the first
    sixteen bytes as hex. So an equality join on fingerprints matches masked rows across
    tenancies without disclosing either value. A host can also fingerprint what a user
    supplied, and compare it with what a masked read returned.
  - `PRESENT(value)` says whether there was a value at all, which a constant mask would
    otherwise hide.

  Both are ordinary scalar functions that allocate nothing per batch. Neither has a
  mapping in any dialect, so neither is ever pushed to a source.
- **What the caller is told.**
  - `EntitledQuery.Columns[i].Disclosure` is the column's disclosure: the most
    restrictive of the disclosures of everything the column is computed from (their
    *meet*). The same name is on every batch, as the Arrow field metadata
    `chalk.disclosure`.
  - For each entitled table, the caller gets the descriptor hash, whether the row
    predicate reached the source, and how much of the table this principal holds any
    grant on.
  - An `IEntitlementsAudit` passed to `WithEntitlements` observes each execution. It
    sees the digest, the hashes, and, from the context that execution runs with, the row
    counts of its lists and its `Purpose` and `Actor` — and no value. For a plan prepared
    with `context.Shape()`, that is the context bound at execution, so one plan run for
    many principals is audited as each of them in turn. Each update of a standing view of
    the statement is audited too, with the `Version` it reads: see
    [A view under an access policy](#a-view-under-an-access-policy).
  - A statement that is refused is told what was refused and what its result would have
    been: see [When a statement is refused](#when-a-statement-is-refused).
- **Fail closed, twice.** Chalk proves the model for every plan, rather than assuming
  it.
  1. In the planner, a four-clause *taint check* proves that:
    - every entitled scan is one the pass wrapped;
    - a raw population-only value reaches only a permitted aggregate;
    - the row predicate survives to each leaf's consumer;
    - no output column is a redacted column itself.

     A failure is a refusal *and* a bug report, and the message says so.
  2. Then the client checks the same things over the plan it received, from its **own**
     catalog rather than from the planner's claims (`I-IR-E`):
    - every read of a table it entitled went through the rewrite, and carries one
      verdict per column;
    - a population-only value reaches only an aggregate;
    - no root column is a masked or redacted column itself;
    - every output column's label, worked out again from the reads, matches the
      report's.

     The client checks every plan a statement runs, not only the one it was prepared with:
     each further length of a list parameter has its plan checked at its first execution, and a
     refresh that [defers its planning](#leaving-statistics-and-plans-to-the-background) can
     swap a new plan in. Such a plan must also come with the same report as the prepared
     one, since the statement's labels and audit events describe that report. A list length
     whose plan fails is refused with `PlanBreaksEntitlements`; a background plan that fails
     is not taken.

  These checks catch *escapes*. Catching misclassification is the job of the corpus and
  of the package's `Reconcile`.
- **The oracle.** `entitled.ExplainAsync(sql, context)` says what this principal's
  policy comes to, without running anything:
  - for each table: the folded row predicate, and what was pushed and what stayed local;
  - for each column: the folded disclosure (a name where folding settled it, or the
    conditions where it varies by row), the mask, the stand-in and the floor.

  Every expression in it is ChalkQL SQL over the names you know, ready to show as it
  comes: `MissionId IN ('KESTREL', 'SENTINEL')`, `WHEN created_by = 7 THEN FULL; ELSE
  REDACTED`, `SUBSTRING(Assessment, 1, 1)`. A reserved name is quoted (`"Open"`). Another
  table's column is `table.column`, a row reaching a parent or a path's tables is the
  `EXISTS` that says so, and a context value left to execution is `@ctx.name`. The
  expressions are the ones the plan enforces; only the way they are written is for people.

  Beside it, the report says when the statement asked for a tenancy *outside* the
  principal's scope, naming the column. An empty result and an empty table look the
  same, and this is how to tell them apart.

### When a statement is refused

A refusal is an `EntitlementException`. Its message names the table, the column and the
use. Its `Refusal` property says the same things in a form your code can act on, and adds
the result the statement would have had. `Refusals` holds one for each rule the statement
breaks, in the order the planner found them, and `Refusal` is the first; the planner stops
at the first today, so there is one:

```csharp
try
{
    await entitled.PrepareAsync("SELECT * FROM members", context);
}
catch (EntitlementException refused) when (refused.Refusal is { } refusal)
{
    // PopulationOnly  main.members.national_id  a projection to the result  COUNT
    Console.WriteLine(
        $"{refusal.Reason}  {refusal.Table}.{refusal.Column}  {refusal.Use}  "
        + string.Join(", ", refusal.Permitted));

    // The columns the statement would have returned, in the form OutputSchema takes.
    DataTable shape = refusal.OutputSchema?.ToDataTable() ?? new DataTable();
}
```

- **`Reason`** says what kind of refusal it is. `PopulationOnly` means a column the
  principal may only aggregate was used some other way, and `Permitted` then names the
  aggregates it allows, such as `COUNT`. The others include `Statistical`, `Redacted` (a
  column that discloses nothing, under a redaction policy that refuses it), `Star`,
  `NoVisibleRows`, `PushdownRequired`, `NoContext` and `InvalidEntitlement`. `Internal`
  means the planner caught itself in a bug, which is worth reporting.
- **`OutputSchema`** has the same form as a prepared statement's `OutputSchema`. It holds
  the statement's own columns, typed as they would come back. Whenever any column
  discloses less than its full value, every field carries `chalk.disclosure`, as a
  prepared statement's schema does. Nullability is what the policy makes it: a column the
  principal is not shown is nullable, and so is an aggregate that the group-size floor can
  hide. Companion disclosure columns and `Omit` apply only to a result that runs, so
  neither is in it.
- It is **null** where the refusal came before the columns were known: a star under a
  refusing star policy, a prepare with no context, or an entitlement that does not parse.
- **The engine remembers each refusal.** The same request is refused again without asking
  the planner, and carries the same `Refusal` object. A different statement, context or
  catalog is a different request.
- **`Code`** is the rule refused, as an error code: `Star` or `PopulationOnly`, say.
  `Reason` is the same rule as an enum. The exception's `Code` is its first refusal's, and
  its message ends with it in brackets, as every ChalkQL exception's does (see
  [Errors and their codes](#errors-and-their-codes)).

Whether a statement is refused can depend on when the principal's values are bound. Bound
as the statement is prepared, the planner knows this principal's lists, so a `WHERE` clause
can lift the refusal by ruling out the rows the column is counted on. Prepared from a
shape, the planner plans once for every principal of that shape, and refuses a use that
would be unsafe for any of them.

### The tenancy package

`Chalk.Entitlements.Tenancy` is layer B: the model a host actually thinks in, and a
compiler down to the descriptor above. The core knows none of its words, which are:

- a **tenancy** kind: a container that rows belong to, such as an organisation (`org`);
- a **subject** kind: an individual, such as a member, who belongs within tenancies;
- a **realm**: a named group of protected columns, such as `pii` for personal details;
- a **role**: what a principal is within a tenancy, such as a `manager` or an `agent`;
- a **grant**: what gives a principal a role, such as manager of organisation 1.

Every name is entered once and comes back as a *handle* — a kind, a role, a realm, a
table, a column — and every later mention uses that handle. Nothing is generic over a
row type. A host that builds its policy from its own configuration at run time has no
row type to name, and that is the main way the package is used.

```csharp
var policy = TenancyPolicy.Declare(catalog);
var app = policy.Source("main");
var org = policy.Tenancy("org");
var member = policy.Subject("member", within: [org]);
var pii = policy.Realm("pii");
var manager = policy.Role("manager");
var agent = policy.Role("agent");
var auditor = policy.Role("auditor");

var members = app.Table("members");
members
    .Tenancy(r => r
        .Direct(org, members.Column("org_id"))
        .Direct(member, members.Column("id")))
    .Realm(pii, members.Column("first_name"), members.Column("last_name"))
    .Access(new AccessRule { Roles = [manager], Realm = pii, Grants = Verdict.Full })
    .Access(new AccessRule
    {
        Roles = [agent], Realm = pii, Grants = Verdict.Mask,
        Mask = Sql.Of("lambda v: SUBSTRING(v, 1, 1)"),
    });

var orders = app.Table("orders");
orders.Tenancy(r => r
    // Tenanted through the declared foreign key, not by naming a column twice.
    .Direct(org, orders.Column("member.org"))
    // The row's owner sees it wherever it is — the fail-safe, not a grant.
    .ResourceOwner(orders.Column("created_by")));

var entitlements = policy.Compile(catalog);
var context = entitlements.Bind(new TenancyPrincipal
{
    User = 42,
    MaskKey = key,
    Grants = [Grant.ForTenancy(org, 1, manager), Grant.ForTenancy(org, 2, agent)],
});
```

A table is obtained from a `Source` and from nowhere else, because two sources may hold
tables with the same name. A column is obtained from its table, so a column of the wrong
table is refused where it is used, rather than looked up by its spelling. Those two, and
`Sql.Of` for the places where a policy holds an expression rather than a name, are the
only places a string enters at all.

A table is either `Unrestricted()` or restricted through `Tenancy(t => …)`. `Tenancy`
takes one or more *restrictions*, OR-ed together:

- `Direct`, on a column of the row;
- `Inherited` and `Related`, down and up a path of declared foreign keys;
- `Predicate`, the host's own SQL over the bound context, kept exactly as written;
- `ResourceOwner`.

Unrestricted means every row is visible. The column rules still apply, so a reference
table with one sensitive column belongs here too.

A visibility rule, `Visible(new VisibilityRule { Roles = […] })`, names the roles that
may see a table's rows; a table without one admits every role. A path holds its
parents' rules too. A row that takes a kind from another along `Inherited` or `Related`
reaches a role only where every table along the path admits it, in a scope their rules
allow; a `Related` path's bridge is the exception, since the path only passes through
it. A role a parent's rule leaves out reads nothing along the path, and its grants
along the path do not count in the child's column rules either. The child's own rule,
scopes included, also holds on every row a path admits.

Sometimes a child should be read by its parent's *value* of a kind, as a marking, by
roles that may not read the parent: a tasking carries its asset's classification, and
tasking readers may not read the assets. The path names those roles:

```csharp
tasking.Tenancy(t => t
    .Direct(mission, tasking.Column("MissionId"))
    .Inherited(classification).Through(assets)
        .ExemptFromParentVisibility(taskingReader));
```

An exemption covers the whole path, and `TenancyEntitlements.Exemptions` lists every
one a policy makes, for a review to read. One that would change nothing is refused.

A policy is refused when it compiles if a parent's rule would leave a role the child
admits with no way into the child at all; the message names the role, the parent and
the clause to add. The compiler cannot always see that. If the role keeps another way
in, and the policy declares no combinations, the compiler cannot know which kinds the
role's grants will hold together; then a grant that would reach nothing is refused when
it is bound. To ask the question at every path instead, call
`RequireExplicitParentVisibility()` on the policy. Each role a parent leaves out must
then be named on the path, either `ExemptFromParentVisibility` or
`BoundByParentVisibility`, which states the default out loud: the parent's rule holds
for that role.

Sometimes a path has to leave its source. `Column.References(Column)` declares a link
that a foreign key cannot state, because a foreign key is one source's claim about a
table in *its own* schema. The link travels on the catalog, and a path step follows it
exactly as it follows a foreign key: declared, never verified, which is the standing a
declared foreign key already has.

There are four kinds of grant, and no fifth:

- `Grant.ForTenancy`, on a container;
- `Grant.ForSubject`, on an individual. It is confined to one tenancy or to
  `Tenancy.Anywhere`, and it is never built from a request payload;
- `Grant.Global`, which is refused at binding unless the policy opts in;
- the resource-owner fail-safe, which is not a grant at all, but a row the principal
  owns.

A principal that owns nothing, such as a class principal that stands for many people,
says so with `User = null`. Its `user` is bound as NULL and folded, so every owner test
comes out of its plans, its column labels and its explanation, and what is left is its
roles alone. An id of its own that no row holds would give the same rows, but it leaves
each owner test in the plan, and a column the roles show in full is then decided row by
row. `User` is required either way, so a principal says which it is.

**The list is the priority.** Rules are read in the order you wrote them. A rule matches
a row when the principal holds one of the rule's roles in that row's tenancy, and the
rule's `When` holds. `StopOnMatch`, true by default, ends the reading there. So the
answer is the first matching stop-rule; failing that, the last matching continue-rule;
failing that, nothing. Position is the only priority: no hidden rule combines the
matches behind your back:

```csharp
// Read top to bottom. The first rule that matches is the answer.
.Access(new AccessRule { Roles = [auditor], Realm = pii, Grants = Verdict.None, Placeholder = Sql.Of("'withheld'") })
.Access(new AccessRule { Roles = [analyst], Realm = pii, Grants = Verdict.Full, When = Sql.Of("role = 'analyst'") })
.Access(new AccessRule { Roles = [analyst], Realm = pii, Grants = Verdict.Mask, Mask = Sql.Of("lambda v: SUBSTRING(v, 1, 1)") })
.Access(new AccessRule { Roles = [ops], Grants = Verdict.Full, StopOnMatch = false })
```

Reading the example:

- An auditor sees nothing of `pii`, whatever else they are, because that rule is first.
  `Placeholder` is what stands in for the value under *that* rule. It wins over the
  column's own stand-in, and over the request's placeholder policy. A placeholder is the
  redaction's counterpart to a mask, and in a plan the two are opposites. A mask is a
  value a statement may compare. A placeholder stands where there is no value to compare
  at all, so the column is still reported as `Redacted`.
- An analyst sees another analyst's name in full, and everyone else's as an initial,
  because `When` is an ordinary true-or-false condition over the row. The mask is a
  *template*: `lambda v: …` is filled in once for each column of the realm, with `v`
  replaced by that column's name, so one rule covers a realm of ten columns.
- The last rule names neither a realm nor a column, so it is about every protected
  column. It is the explicit, permissive form for a role that is meant to see everything
  a policy protects. It is a continue-rule, so it is what `ops` falls through to, not
  something that overrides the rules above.

**Silence grants nothing.** A column is *protected* when it is in a realm, or when any
rule names it. On a protected column, a role that no rule speaks for gets nothing. A
column in no realm, which no rule names, is not protected at all, and keeps the table's
default. Non-interactive work runs against a catalog built *without* the policy. There
is no privileged profile to acquire.

**A mask reads its own column, and nothing else protected.** The sanitiser is evaluated
over the raw row. So a mask that read another realm's column would put that column's raw
value inside this one, and hand it to a principal entitled to neither. This is refused,
naming both columns, by the compiler and again at registration. A rule's *condition* may
read anything: what it discloses is one bit, true or false, and you chose it.

The compiler writes only membership tests over bound lists and comparisons with scalars.
So everything folds natively, and nothing needs a round trip. A foreign-key path is
*proved* against the declared keys, and must end at a column the entitled table carries.
If a tenancy could only be answered by joining the parent, it is refused, naming what
would be needed, rather than compiled into an N+1 query.

`entitlements.Reconcile(prepared, principal)` then works out again, from the grants
alone and with no plan involved, what every column of every entitled read must disclose,
and returns any differences. The taint check proves that nothing escaped; this is the
half that proves nothing was misclassified. Beside them, it gives a three-valued verdict
for each table on how much of it the principal can see: `Agrees`, `Disagrees`, or
`Indeterminate`. `Indeterminate` is for a host predicate outside the small grammar it
reads, because a guess that happened to agree would be worse than no answer.

### Grants that hold several kinds at once

**`Within` means AND; everything else means OR.**
`Grant.ForTenancy(classification, "SECRET", analyst).Within(mission, "KESTREL")` reaches
a row whose classification is SECRET *and* whose mission is KESTREL. Two grants are two
alternatives, and so are a table's restrictions. Say a table declares both a
classification and a releasability. A row can be reached along either one, so a grant
that names one kind alone reaches every row with that value, whatever the other kinds
hold. The AND lives in the grant, not in the table.

**A grant reaches a table where all its kinds can be read together:** on the row itself,
on one path's endpoint read beside the row, or on a parent's row. It reaches nothing of
a table where they cannot. On a table that carries more kinds, a grant that names fewer
is the broader one.

**A grant is its set of kinds.** The kind it names first is only a way of writing it.
`ForTenancy(releasability, …).Within(classification, …)` and the reverse reach the same
rows, on every table. That includes a table that holds a classification of its own, and
inherits its releasability along a path.

**A kind the table declares is read from the table's own row.** Say a table holds a kind
directly, and also reaches another kind along a path whose endpoint holds the first kind
too. A grant confined along that path is decided by the table's own value, not the
endpoint's. So a grant confined to SECRET does not reach a TOP SECRET row whose parent
is SECRET, and one confined to TOP SECRET does. A kind the table reaches along a
*different* path confines nothing on this one, because its value is on another row.

A subject's path reads the same way.
`Grant.ForSubject(person, "P-7", self, within: "SECRET")` reaches the SECRET
availability entries about P-7, and not a TOP SECRET one, whatever P-7's personnel
record holds. Only where the table declares no such kind does the endpoint's value
confine the grant. For example, P-7's training records are reached where P-7's record is
SECRET.

**Declaring the combinations.** Left to itself, the compiler writes one membership test
for each set of the kinds a row carries, for each role, and a grant fills the one test
its set has. Five kinds on one row are thirty-one tests per role, and the compiler
refuses to write more than four confining kinds for a dimension. A policy that declares
the combinations its grants hold compiles those and nothing else:

```csharp
policy
    .Combination([analyst, commander], classification, mission, compartment, releasability, environment)
    .Combination([planner], classification, releasability);
```

Each combination is one test per admitted role, on each route that answers it. So the
five-kind table, read by two roles, compiles two tests where it compiled sixty-two, and
there is no limit on the number of kinds. Declaring is opt-in. But once a policy declares one
combination, it must declare all of them:

- A tenancy grant must be one of the combinations its role declares — a grant on one
  kind alone as well — or it is refused at binding, naming the combinations the role
  has.
- A combination whose kinds a table declares, but that no single route answers (say its
  kinds are reached along two different paths), is refused when the policy compiles,
  naming the table and the role. A combination with a kind a table does not declare is
  not that table's, and is passed over.
- Subject grants keep `Subject(name, within: …)`.

Fewer tests mean fewer lists to bind, and fewer lookups for each row. When the context
is bound at execution, the engine answers each test from the list it holds. So a policy
that declares nothing still prepares as a shape, however many tests it compiles. It is
only slower to plan and to run than one that declares what it grants.

### Changing the policy while the engine runs

An engine takes a changed policy in a refresh, whatever kind of source the table is in. Nothing is
restarted, and data sources and open connections go on as they are:

```csharp
// Layer A: a table, or several at once.
await engine.RefreshAsync(refresh => refresh
    .Entitle(orders, new TableEntitlementDescriptor { RowPredicate = "region_id IN (@ctx.regions)" })
    .Entitle(RefreshTarget.Table("crm", "contacts"), contactsPolicy));

// The tenancy package: a whole policy, compiled against the engine's catalog.
var entitlements = policy.Compile(engine.Catalog);
await engine.ChangePolicyAsync(entitlements);
```

- **It takes effect at once, for every table named together.** No statement planned before runs again. A
  data source prepares its statements again by itself. A `PreparedQuery` you keep is refused with
  `StalePlanException`: prepare it again. A result already being read is finished under the old policy.
- **Give the whole policy of a table**, not what changed in it. An empty `TableEntitlementDescriptor` opens
  the table to every caller. A table that another is seen through must keep a row predicate, which may be
  `TRUE`.
- **A policy that is refused changes nothing.** It is checked as when an engine is created, and all the tables
  named keep the policy they had. For this to hold, such a refresh carries no rows and re-reads nothing; it may
  be numbered with `Version`.
- **It is this engine's, until you change it again.** A later refresh that reads the source again does not undo
  it. Another engine over the same source has its own. An engine created anew starts from the policy its
  sources are built with, so keep the current policy where the host builds them.
- **Bind principals with the new policy from then on.** `ChangePolicyAsync` puts the engine under it; the host
  still calls `Bind` on the `TenancyEntitlements` it holds. In between, the engine applies the new policy
  to the values the old binding gives, and refuses a statement whose policy reads a name it does not give.
- **A table the new tenancy policy forgets is not opened.** `ChangePolicyAsync` refuses the change and names
  the table. Declare it `Unrestricted()` if that is what you mean.

Grants are not part of the policy. They change with each caller's context, and need no refresh. A role,
rule or column disclosure is part of it.

### Pushdown and locality

The filter on the tenancy column has to reach the source, or a table of any size is
impossible to query. `Filter_R`, the row-predicate filter, sits directly on the scan,
below every mask, so it is the first thing the pushdown rules meet. A folded tenant set
travels to the source as an `IN` list, in the source's own dialect.

`prepared.Entitlements.Tables[i].RowPredicatePushed` says, honestly, whether it did. It
is false for an in-process table, for a source that does not declare the filter's shape,
and under the settings below. If a source can take only part of a filter, the filter is
split: the tenancy part goes to the source, and a client-bodied condition beside it
stays here. Without the split, that condition would hold the tenancy filter back, and
the whole table would be fetched.

**An entitled table is a barrier.** What a statement does with an entitled table's rows
is evaluated on the rows the policy admits, as a PostgreSQL `security_barrier` view is. A
condition that could raise or fail depending on a row is kept above the policy's filter,
whether it is in the statement's own `WHERE` or put round it, as in
`SELECT * FROM (<statement>) AS t WHERE <condition>`. That covers a cast that can fail, a
division, arithmetic and most functions. So an error never quotes a value from a row the
principal is not shown, and whether a statement fails says nothing about such a row.

The conditions that cannot leak still reach the source and its indexes. They are written
with comparisons, `AND`, `OR` and `NOT`, the `IS` tests, `IN` lists, `LIKE`, a lossless
cast, literals and context values, and over those `COALESCE`, `CASE`, `UPPER`, `LOWER`,
`TRIM`, concatenation, `CHAR_LENGTH`, `OCTET_LENGTH`, `FINGERPRINT`, `PRESENT`, `SUBSTRING`,
`LEFT` and `RIGHT` with a literal length, a cast of text to `VARCHAR(n)` or `VARBINARY`,
`ROUND`, `FLOOR` and `CEIL` of a floating-point value, arithmetic whose result is a
floating-point value (`+`, `-`, `*`, `/`: an infinity or NaN at the edges, never an error),
`FLOOR` and `CEIL` of a date or a timestamp, `BITAND`, `BITOR`, `BITXOR` and `BITNOT`, and
any function you declared `.Leakproof()`.
Anything that reads no
column, such as `@now - INTERVAL '10' MINUTE`, also cannot leak. A join on such a
condition, an aggregate, a sort and a bound reach the source too. The rest is evaluated
here, over the rows the source returned.

**What a policy evaluates is quarantined.** A rule's condition, a row predicate and a path's
predicates are evaluated on rows the principal may not be shown; a mask and a placeholder in
place of the value their rule hides. An error there could quote that value, and whether a
statement failed could say a row exists. So everything a policy evaluates runs in quarantine,
and when it meets data it cannot decide, such as a cast of a value that does not convert, the
policy's decision for that row is *indeterminate* and ChalkQL settles it closed:

- **A row predicate or a path's predicate** that raises for a row does not admit the row. So
  `CAST(level AS INTEGER) <= 2` works as a row predicate as written: a row whose level does not
  convert is simply not admitted, and the statement answers.
- **A rule's condition** that raises for a row does not apply its rule: the row gets the next
  rule, or the `otherwise`, as when the condition is false. A condition that can raise is
  refused, when the engine is created, in a rule that withholds more than a rule after it, since
  on an error the row would fall through to something more open; the refusal names both rules.
- **A mask or a placeholder** must be written with what cannot raise, the list above, and one
  that can is refused when the engine is created, naming the rule's place and what can fail,
  for example `…(Lat).rules[0].mask: … the mask can raise an error depending on the row: a
  division can divide by zero`.
- **What cannot be settled closed**, a mask that raises after all, withholds the statement's
  result with a `PolicyIndeterminateException` (`PolicyIndeterminate`): it names the table and
  a correlation id, and not the reason, which could quote a value the policy hides.

**At a source,** a database evaluates by its own rules, and ChalkQL cannot quarantine inside it.
So a part of the policy that can raise, such as that cast, is not sent: the source returns the
rows and ChalkQL evaluates it. What cannot raise in ChalkQL is sent, floating-point arithmetic
included, and a database may raise on it all the same: PostgreSQL does on a floating-point
overflow, such as `1e308 * 10`, where ChalkQL answers infinity. Then, if the source has not yet
returned a row, ChalkQL reads the table again with no filter and evaluates the policy itself, and
the statement answers as it would in process. Your observer is told, with the source's error class
(a SQLSTATE such as `22003`) and its message. A table marked `PushdownRequired` is never read
without its row predicate, so there the result is withheld instead; and a row predicate with a
part that can raise is refused on such a table when the statement is prepared. A source that fails
after returning rows withholds the result too.

**A maintained view** settles what its policy cannot decide at each update as a statement does.

`.Leakproof()` is your promise that a function raises for no row and says nothing of one beyond
its value. Nothing can check it, so Chalk relies on it, as PostgreSQL relies on `LEAKPROOF`; the
quarantine is what holds should it be broken.

To see the reasons, for your own logs and triage, register an observer beside the audit:

```csharp
var entitled = engine.WithEntitlements(options, audit: auditLog, indeterminate: new TriageLog(logger));

sealed class TriageLog(ILogger logger) : IIndeterminateDecisions
{
    public void Resolved(IndeterminateDecision d) =>
        logger.LogWarning("Policy on {Tables}: {Resolution} x{Occurrences} (correlation {CorrelationId}): {Reason}",
            d.Tables, d.Resolution, d.Occurrences, d.CorrelationId, d.Reason);
}
```

It is handed each kind of indeterminate decision once per execution, with how many rows it
covered, the first one's reason and cause, and the execution's correlation id, the same one a
withheld result's exception carries. A reason may quote a value the policy hides, so it never
appears in an exception, and is yours to keep as you keep a database's server log. An exception
your observer throws is counted on `EntitledEngine.IndeterminateObserverFaults` and never let
through: a broken logger does not fail a statement that would have answered.

**Masks do not travel.** Take an expression that is not a bare column reference, and
that reads a column this principal may not see in full. It never enters a source's
query. A manager's `UPPER(first_name) = 'T'` is pushed, because they see the column in
full. An agent's becomes `SUBSTRING(first_name, 1, 1) LIKE …`, and is evaluated here,
over the tenancy's rows that the pushed filter already returned.

A mask travels only where the table declares `PushMasks` *and* the source declares
`SupportsMaskPushdown`. Even then, it is an optimisation the cost model may turn down;
the answer is the same either way. Where a mask does travel, the **whole** sanitiser
goes. `CASE WHEN … THEN note WHEN … THEN '********' ELSE NULL END` is computed in the
database, so the raw value of a row this principal may not read never leaves it. That
needs a third thing, which every source has unless it says otherwise: `SupportsCase`. It
is false only for a source that cannot evaluate a conditional at all.

These settings apply per table or per source. The last one is set on a source builder:

| Setting | What it does |
|---|---|
| `Enforcement.Pushdown` (default) | The row predicate travels wherever the source can take it, and the report says whether it did. |
| `Enforcement.PushdownRequired` | The planner prefers a plan that pushes this table's row predicate, wherever one exists. A plan that would evaluate it locally is refused, naming the table, the source and the shape the source does not take. For a source holding every tenancy's rows, a silent full fetch is the worse failure. |
| `TrustSourceRowLevelSecurity(RowLevelSecurityPreconditions)` on a source builder | The host trusts this source's own row-level security. The pass adds no row predicate for its tables, and **nothing else changes**: the column disclosures are still Chalk's. Chalk cannot check the claim, so the call states its three preconditions by name: the connection identifies the principal to the source; row-level security is enabled and forced on every entitled table; and the source's policies admit exactly the rows the entitlement would. A call that asserts fewer is refused, naming the ones it left out. |

### The trust model, and the stated limit

The application developer writes the shape of every statement. The end user supplies
bound values, which cannot change what the statement selects, or add a function or a
join. So the rewrite judges *shapes*, and at prepare it refuses the shapes a principal's
disclosure forbids. That is why the corpus runs every statement as every principal: that
is when a refusal shows. Non-interactive work, such as a batch job or a migration, runs
against a catalog built *without* the policy. Nothing in the core is bypassed, and the
process boundary is the audit boundary.

**What a caller is told follows the same rule.** It may depend on the caller's own
context and on the statement they wrote, but never on a row they cannot see. So there is
no count of filtered rows, wherever the filter runs, because "three rows matched but
were redacted" is another tenancy's data. `visibility`, `contradiction`, the per-column
labels and the explanation are all worked out from the context and the statement alone.
That is what makes them safe to hand over.

**The stated limit.** The group-size guard over a population-only column, and the
`Statistical` opt-in that rests on it, are **query-set-size control, not differential
privacy**. A group of *k* rows reveals its aggregate, whatever those *k* rows are. A
*tracker* — an attack that combines several statements to single out one person from
details that together identify them (*quasi-identifiers*) — is not prevented, and a
floor cannot prevent it. Differential privacy answers that problem, and Chalk does not
implement it. A host that turns `Statistical` on for a column accepts exactly that
trade-off, which is why it is off by default and set per column.

One remaining channel is documented rather than closed. Error text from a function that
fails on some inputs, in a statement shape the developer wrote, may quote a non-entitled
column of an excluded row.

### Letting users write conditions

Some applications let their users write a condition themselves. An alerts screen is the usual
case: a user types "tell me when an order over 10,000 is filled" as
`status = 'Filled' AND qty > 10000`, and the application runs it over the orders that user is
allowed to see. The same goes for a saved filter, a watch list or a rule in a rule book. It saves
you from building a form for every question a user might ask, and the policy still decides what
each user sees.

**Put the user's condition round your statement, not inside it.** Run the statement you wrote for
that user, and filter its rows with their condition:

```sql
SELECT * FROM (
  SELECT order_id, status, qty FROM orders
) AS t
WHERE (
  status = 'Filled' AND qty > 10000
)
```

The condition then reads only the rows the user's statement returns, after the policy has decided
them, and only the columns that statement shows. It is the user's own query, so its errors are
theirs: a condition that divides by zero fails the query with its own message, as anywhere else.
That holds inside a sub-query too.

**Put the user's text on its own lines.** `--` starts a comment that runs to the end of the line,
and so, today, does `//`. Calcite reads both, and ChalkQL will refuse `//` in a later release.
With the user's text on its own lines, as above, a comment can only hide the rest of their own
text, never your closing parenthesis or anything after it.

**Check the result, not the text.** A user can still write text that changes the query's shape,
such as `qty > 0) UNION (SELECT …`. Everything still runs under that user's policy, so they can't
see more than they are allowed to. But check that the prepared query returns your statement's
columns before you keep the condition. `PrepareAsync` reads no rows, and the `OutputSchema` of the
`PreparedQuery` it returns lists the columns (see
[The shape of a result, before it runs](#the-shape-of-a-result-before-it-runs)).

**Let ChalkQL check the condition, as the user types.** An editor, a syntax highlighter or a
language server that reads conditions itself should treat `--` and `//` as comments to the end of
the line. It should also read `'…'` as a string, with `''` for a quote inside it, and `"…"` as a
name. The simplest check that agrees with ChalkQL is to prepare the composed query. A refusal
carries a code (see [Errors and their codes](#errors-and-their-codes)) that an editor can show
beside the text. Preparing reads no rows. Once a condition is saved, keep its `PreparedQuery` and
run that each time, rather than preparing the text again.

**Check a policy by building an engine.** If users write the policy's own rules, in an
administration screen say, know that a rule's condition and mask are checked when an engine is
created, not when the policy is declared or compiled. A condition that names no column, a mask of
the wrong type, or one that can fail is refused by `ChalkEngine.CreateAsync`. So an authoring tool
should build an engine over the catalog to check a change before it saves it. A refusal names a
rule by its place among the rules for that column (`…columns[0] (Lat).rules[1].when`), which is
not always its place in the list you declared.

**A placeholder is what a statement sees.** Say a policy hides an order's `region` from some users
and shows the word `'hidden'` in its place. If one of those users writes `region = 'EMEA'`, the
condition matches nothing. Their query never sees `'EMEA'`, only `'hidden'`. The same goes for a
join: joining orders to another table on `region` finds no matches for that user. This is on
purpose, since a query can only work with what its user is allowed to see. So base conditions and
joins on columns the user can see in full.

## Errors and their codes

Every exception ChalkQL raises on purpose names the rules it breaks. `Violations` lists them,
each with its `Code`, the `Kind` of problem when the planner reported it, and its `Message`.
`Code` is the first violation's code, and the exception's message ends with it in brackets:

```csharp
catch (ChalkException failure) when (failure.Code == ChalkErrorCodes.DuplicateName)
{
    // Invalid catalog at schemas[0] (sales).tables[1] (orders): table name 'orders' is used
    // twice in schema 'sales' [DuplicateName]
    log.LogWarning("catalog refused: {Code}", failure.Code);
}
```

Every `ChalkException` is a `System.Data.Common.DbException`, as any ADO.NET provider's error
is, so code that catches `DbException` catches ChalkQL's too. `IsTransient` is true where the
same call can succeed when made again: an unavailable planner. `SqlState` is the code's SQLSTATE,
the SQL standard's where it has one and PostgreSQL's where it does not, as
[the glossary](errors.md) lists them: `42` for the statement or access (every access refusal is
`42501`), `22` for a value, `57` for a cancellation, `08` for the planner's connection. Where a
source raised an error of its own that carries a SQLSTATE, as a database provider's does, that one
passes through. `ContextRequiredException` and `PlanningCancelledException` derive from framework
types, and carry theirs as a `SqlState` property.

A code names the rule an error meets and the remedy that goes with it; the message names the
case. Logging the code alone records why something was refused without the table, column and
principal names the message carries. A code is text, compared ordinally: `ChalkErrorCodes`
has a constant for each, and they work as `case` labels in a `switch`.

ChalkQL stops at the first rule it finds broken, so an error carries one violation today. A
host that reads them as a list is ready for an error that reports more:

```csharp
foreach (var violation in failure.Violations)
{
    log.LogWarning("{Code} ({Kind}): {Message}", violation.Code, violation.Kind, violation.Message);
}
```

An error raised while a query runs reaches you as itself, so you can catch the type you
expect. Its message begins with the operator it broke in:

```csharp
catch (ArenaBudgetExceededException exceeded)
{
    // Execution failed at root/Sort/Read (plan 41b8eca5ff4a30c5): execution exceeded its arena
    // budget of 4096 bytes: 1280 bytes were already outstanding and 4096 more were asked for
    // [MemoryBudgetExceeded]
    log.LogWarning("needed more than {Bytes} bytes", exceeded.MaxBytes);
}
```

Only an exception that is not ChalkQL's arrives wrapped: one from your own source or function, or
from the runtime. It comes as an `ExecutionException` with the code `ExecutionFailed`, which
names the operator and the plan, and its `InnerException` is the one that was thrown.

A planner's errors travel with their codes and kinds, so a `PlanningException` or an
`EntitlementException` has the code the planner raised it with, and its `Kind` is one of
`PlanErrorKinds`: `Parse`, `Validation`, `Unsupported`, `Policy` and the rest. A code or kind
from a planner newer than the client is kept as it was sent.

[`docs/errors.md`](errors.md) explains every code: what it means, what usually causes it, and
what to do.

## Testing

The backbone of correctness is a second executor that is naive on purpose
(`ExecutionOptions.Engine = Reference`). It is a row-at-a-time interpreter of the same
plan IR, and it shares no kernels and no operators with the vectorised engine. Every
corpus query runs through both, and the results are compared; this is the *differential
test*. To run a suspect query the slow, obvious way, set it on an engine:

```csharp
Execution = new ExecutionOptions { Engine = ExecutionEngine.Reference }
```

Plan shape is checked separately. `corpus/plans/` holds a recorded plan, its JSON twin
and its digest for every corpus query, at two pushdown levels. A changed digest in a
pull request is the signal that a rule or cost change altered planning. Re-record them
with `./scripts/record-plans.sh`.

A third opinion comes from DuckDB, a test-only dependency of `Chalk.Integration.Tests`.
The same fixtures are loaded into an in-memory DuckDB, and every corpus query is asked
of it too. Two executors written from one design can agree on a misreading of SQL. An
engine with no stake in that design cannot. The tests skip themselves if DuckDB's native
library will not load.

### The `edge` family

`corpus/queries/edge/` is the one query family that is not a feature area. It holds
ninety queries over two small tables that are hostile on purpose:

- `sales` has six rows, including a duplicate value and a NULL, and has no declared
  collation and no unique key;
- `sorted` has four rows, and is declared ordered by a key that repeats and skips.

The queries aim at the places a vectorised executor breaks: ties that span a fetch
boundary, an offset that lands inside a tie, null-safe join keys, window frames that are
empty for every row, set operations over a nullable key, and `UNNEST` of a NULL and of
an empty list. This family is where the grafted coverage lives.
`corpus/queries/edge/README.md` has the groups and where they came from.

### Comparison modes

Most queries are compared row for row (`Ordered`). A query with no total order is
compared as a multiset (`Multiset`): the same rows, in any order. Now take a query whose
`LIMIT` cut falls inside a tie. Its answer is fixed everywhere except at the cut, where
only the number of rows is fixed. Such a query opts into a third mode with a header:

```sql
-- compare: top-k-under-ties
```

`TopKUnderTies` takes the ordering, fetch and offset from the recorded plan. It checks:

- the number of rows;
- the key order;
- that no row lies outside the boundary keys;
- that every determined row is present;
- that the rows at a boundary come from the group tied there.

The header does not repeat anything the plan already says.

### The reader type matrix

`AdoTypeMatrixTests` is the ADO.NET reader's contract, written out: twenty-one Chalk
types against five read paths. The paths are SQLite; DuckDB through the provider's
reader, through the native data-chunk copier and through the Arrow export; and
PostgreSQL. Each cell checks the Arrow array type, the value as the IR stores it, and a
NULL. On every path:

- a `DATE` is days since the epoch, with the epoch as day zero;
- midnight is midnight wherever the machine is;
- a `DECIMAL` keeps its scale;
- an empty string is not a NULL;
- a column whose provider type the declared one cannot hold causes a
  `SourceContractException` that names both.

## Repository layout

| Path | |
|---|---|
| `proto/` | the shared contract, compiled by both builds |
| `dotnet/` | the client: `src/`, `tests/`, `tools/`, `bench/`, `samples/` |
| `planner/` | the Calcite sidecar (Gradle, Kotlin DSL) |
| `corpus/` | queries, recorded plans and digests shared by both test suites |
| `docs/` | this guide and the tutorial |
| `scripts/` | build, test, the battery, plan recording, tool install |

## Documentation

- `docs/tutorial.md` — the tutorial: eighteen chapters over one marketplace.
- `docs/errors.md` — every error code, what it means and what to do.
- `docs/numbers.md` — how a number is typed, rounded and cast, and what each database is sent.
- `docs/excel-checklist.md` — what to try in Excel itself before a release.
- `CONTRIBUTING.md` — how to build, test and record plans.
