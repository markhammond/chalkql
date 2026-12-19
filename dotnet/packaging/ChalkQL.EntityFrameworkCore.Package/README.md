# ChalkQL.EntityFrameworkCore

A read-only EF Core provider for [ChalkQL](https://www.nuget.org/packages/ChalkQL), the federated SQL
query engine for .NET powered by [Apache Calcite](https://calcite.apache.org/).

[![ci](https://github.com/markhammond/chalkql/actions/workflows/ci.yml/badge.svg)](https://github.com/markhammond/chalkql/actions/workflows/ci.yml)

Targets .NET 10 and EF Core 10.

```bash
dotnet add package ChalkQL.EntityFrameworkCore
```

`ChalkQL.EntityFrameworkCore` depends on `ChalkQL`, so a separate reference to the core package is not
required.

```csharp
await using var dataSource = engine.AsDataSource();
services.AddDbContext<TradesContext>(o => o.UseChalk(dataSource));
```

LINQ reads across every source the engine federates, as one model, and an access policy holds over
whatever a query composes. Nothing is written: `SaveChanges` with changes, `ExecuteUpdate`,
`ExecuteDelete`, migrations and `EnsureCreated` are refused by name. Queries do not track by default.

Under a policy, set each request's principal on its context, pooled or not:

```csharp
dbContext.Database.SetChalkContext(principalContext);
```

HotChocolate's filtering, sorting and Relay keyset paging work over it. `ToPageAsync` writes each page
as comparisons of its sort keys, which ChalkQL plans as the row comparison they are, so PostgreSQL and
in-process indexes seek straight to the page's cursor rather than reading from the start. ChalkQL's
guide shows how, and what to keep in mind under a policy.

A query through EF Core costs about what it does through Dapper over the same data source; ChalkQL's README
[weighs the cost of each API](https://github.com/markhammond/chalkql#indicative-benchmarks-api-abstraction-cost).

See the [guide](https://github.com/markhammond/chalkql/blob/main/docs/guide.md) for the types, the
functions LINQ translates to, and raw ChalkQL through `FromSql`.

ChalkQL is source available under the Elastic License 2.0 (ELv2).
