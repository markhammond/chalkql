# ChalkQL.FlightSql

[ChalkQL](https://www.nuget.org/packages/ChalkQL), the federated SQL query engine for .NET powered by
[Apache Calcite](https://calcite.apache.org/), served over [Arrow Flight SQL](https://arrow.apache.org/docs/format/FlightSql.html)
from your own ASP.NET Core host.

[![ci](https://github.com/markhammond/chalkql/actions/workflows/ci.yml/badge.svg)](https://github.com/markhammond/chalkql/actions/workflows/ci.yml)

Targets .NET 10 and ASP.NET Core 10.

```bash
dotnet add package ChalkQL.FlightSql
```

`ChalkQL.FlightSql` depends on `ChalkQL`, so a separate reference to the core package is not required.

```csharp
builder.Services.AddAuthentication(/* the schemes your callers sign in with */);
builder.Services.AddChalkFlightSql(engine);

var app = builder.Build();
app.MapChalkFlightSql();
```

Excel's Power Query reaches it through Apache's own Flight SQL ODBC driver, with no driver or connector
of ChalkQL's on the desktop; JDBC, ADBC and Python clients reach it too. Statements run through ChalkQL's
ADO.NET data source, results stream as Arrow batches, and everything that would change data is refused by
name. Every call must be authenticated and arrive over TLS.

See the [guide](https://github.com/markhammond/chalkql/blob/main/docs/guide.md) for signing in, the
catalog a caller sees under an access policy, deployment on Linux, and setting Excel up.

Licensed under the Elastic License 2.0.
