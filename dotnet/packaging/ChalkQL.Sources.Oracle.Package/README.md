# ChalkQL.Sources.Oracle

The [ChalkQL](https://www.nuget.org/packages/ChalkQL) source for Oracle Database 18c and later, through
ODP.NET Core.

[![ci](https://github.com/markhammond/chalkql/actions/workflows/ci.yml/badge.svg)](https://github.com/markhammond/chalkql/actions/workflows/ci.yml)

Targets .NET 10. Tested on 18c and 21c Express Edition and on Oracle AI Database 26ai Free.

```bash
dotnet add package ChalkQL.Sources.Oracle
```

It depends on `ChalkQL.Sources` and on Oracle's own driver, `Oracle.ManagedDataAccess.Core`, under
Oracle's Free Use Terms, which NuGet restores alongside it.

```csharp
var source = OracleSources.Builder("sales", connectionString)
    .DiscoverTables("SALES")
    .Build();
```

The builder is the ADO.NET source's: add tables, set options and costs on it as on any other.

At build it opens one connection:

- **The release.** The SQL sent follows the server's release: before 23ai, a boolean column is a
  `NUMBER(1)`, tested as `flag <> 0` and bound as 0 or 1. A release before 18c is refused.
- **The session.** The profile claims that strings sort and compare by code point. The build refuses
  a session whose `NLS_SORT` isn't `BINARY` or whose database character set isn't `AL32UTF8`, naming
  the setting.

What Oracle answers differently, ChalkQL writes around:

- **The empty string.** Oracle stores `''` as NULL. A comparison with `''`, or with a string
  parameter that may be empty, is sent in a form that answers as ChalkQL does. In a filter or a
  join, `=`, `IN`, `LIKE`, `<` and `<=` answer alike and are sent as written. A condition over
  parameters alone, such as `@code = ''`, is computed by ChalkQL and sent as its answer. `TRIM`,
  `SUBSTRING` and `REPLACE`, which can make an empty string, stay in ChalkQL.
- **Optional filters.** `@code IS NULL OR code = @code` is sent as `code = :p`, or as no filter for
  NULL, so an index on `code` answers it. A test other than for NULL, as in `@code = '' OR code =
  @code`, is sent with the filter, and Oracle sends only the rows it keeps. The current release finds
  them through the index; 18c and 21c read the whole table, as they do for the same filter written by
  hand.
- **Division.** An integer division is sent as `TRUNC(a / b)`, and a decimal one as a cast to its
  scale.
- **Rounding.** A double cast to an integer is sent as `ROUND(TO_BINARY_DOUBLE(x))`, half to even.
- **Keyset pages.** A page after a string cursor, `code > @last` or `(code, id) > (@code, @id)`, is
  sent so that an index on its keys answers it, an empty-string cursor included. Oracle 18c may
  still read and sort every row past the cursor, since its optimizer doesn't allow for the page's
  row limit; the rows are the same. Oracle states that
  [19c and later include the fix](https://blogs.oracle.com/optimizer/post/fetch-first-rows-just-got-faster).
- **`NVARCHAR2`.** Equality, `IN` and joins are sent over the column as stored. A sort, a range or a
  function goes through `TO_CHAR`, since Oracle orders UTF-16 otherwise than by code point. To page
  over an `NVARCHAR2` key, index `TO_CHAR` of it with the rest of the key, such as
  `CREATE INDEX … ON t (TO_CHAR(name), id)`.

Parameters are bound so Oracle gets them exactly. A `double` is bound as `BINARY_DOUBLE` and a
`float` as `BINARY_FLOAT`, where ODP.NET would round either to 15 digits.

Discovery reads `ALL_TAB_COLUMNS`:

- **Exact types.** A NUMBER keeps its precision and scale, and a `DATE` is a `TIMESTAMP(0)`.
- **Refusals.** A column ChalkQL has no exact type for is refused by name, such as an unconstrained
  `NUMBER`, a `CLOB` or an object type. Register that table by hand with `AddTable`, and discovery
  skips it.
