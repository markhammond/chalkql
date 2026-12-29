# ChalkQL.Tds

[ChalkQL](https://www.nuget.org/packages/ChalkQL), the federated SQL query engine for .NET powered by
[Apache Calcite](https://calcite.apache.org/), served over SQL Server's protocol (TDS) from your own ASP.NET
Core host, so that Excel reaches it with nothing installed.

[![ci](https://github.com/markhammond/chalkql/actions/workflows/ci.yml/badge.svg)](https://github.com/markhammond/chalkql/actions/workflows/ci.yml)

Targets .NET 10 and ASP.NET Core 10.

```bash
dotnet add package ChalkQL.Tds
```

`ChalkQL.Tds` depends on `ChalkQL`, so a separate reference to the core package is not required.

```csharp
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

A person connects with a key of their own, which works only while they have a multi-factor sign-in, made at
your web page from the same address. What Power Query folds runs in ChalkQL, under your access policy.
Everything that would change data is refused by name.

It is not SQL Server, and is not a way to run SQL Server's tools against ChalkQL: it answers what Excel's
connector asks, and refuses the rest by name. For other tools that read SQL Server's catalog, a host can turn on
its `sys` tables, which hold what the caller may see and no more.

See the [guide](https://github.com/markhammond/chalkql/blob/main/docs/guide.md) for signing in, load
balancers, deployment on Linux, and setting Excel up.

SQL Server and Excel are trademarks of Microsoft, with which this project has no affiliation.

ChalkQL is source available under the Elastic License 2.0 (ELv2).
