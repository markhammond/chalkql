# What Excel's SQL Server connector sends

Statements recorded from Excel itself, connected to ChalkQL's SQL Server protocol endpoint through its own
SQL Server connector, with nothing installed. Each file is a statement exactly as it arrived, byte for
byte. **Nothing here is written by hand.**

They were recorded by `dotnet/tests/Chalk.Tds.Tests/ClientRecorder.cs`, which serves the endpoint on
`127.0.0.1` when asked to and writes down every request. A person types the recorder's user name and key
into Excel once; Excel remembers them.

## Two kinds of statement

**The connector's own**, sent before any a person writes: what the server is, and what tables, columns,
keys and routines it has. They are written against SQL Server's system tables, which ChalkQL does not
have. The endpoint answers each from ChalkQL's catalog, recognising it by its whole text. Those are kept
where the endpoint reads them, in `dotnet/src/Chalk.Tds/Recorded/excel`, and replayed by
`dotnet/tests/Chalk.Tds.Tests/ExcelConnectorTests.cs` in every run. A statement of that kind that is
not recorded is refused.

**Data statements**, written by Power Query for a person's steps, in SQL Server's SQL: `top`, names in
square brackets, `convert`. They are kept here, under `data`. The endpoint answers none of them itself:
it has the planner read each in SQL Server's dialect, and run it as any statement is run. Every run reads
them (`planner/src/test/java/chalk/planner/plan/SqlServerParserTest.java`), sends each through the endpoint
and compares its rows with rows worked out from the data by the step a person took
(`dotnet/tests/Chalk.Tds.Tests/ExcelStatementTests.cs`).

## `mac-16.118`

Excel for Mac 16.118, whose program names itself "Mashup Engine", on 2026-12-23. The query was
`Sql.Database("127.0.0.1,14330", "chalk")`, then the table `main.trades`, called `Trades` below, then the
step. `Currencies` is the table `main.currencies`. `cols(…)` is short for `Table.SelectColumns(Trades, {…})`.

| File, in `data` | The step in Excel |
|---|---|
| `open-table` | Opening `Trades`: its first 4,096 rows, ordered by its key |
| `choose-columns` | `cols("Id", "Day", "At")`, on the way to a step Excel worked out itself |
| `filter-number-text-date` | `Table.SelectRows(Trades, each [Qty] > 500 and [Symbol] = "EUR" and [Day] >= #date(2026, 12, 10))` |
| `filter-list-and-date-time` | `Table.SelectRows(Trades, each List.Contains({"EUR", "JPY"}, [Symbol]) and [At] >= #datetime(2026, 12, 8, 10, 0, 0) and [At] < #datetime(2026, 12, 8, 11, 30, 0) and Text.StartsWith([Note], "n") and not Text.EndsWith([Symbol], "X") and [Live] = true)` |
| `filter-contains-and-not-blank` | `Table.SelectRows(cols("Id", "Symbol", "Note"), each Text.Contains([Symbol], "P") and [Note] <> null)` |
| `filter-this-month` | `Table.SelectRows(cols("Id", "Day"), each Date.IsInCurrentMonth([Day]))` |
| `sort` | `Table.Sort(cols("Id", "Price"), {{"Price", Order.Descending}, {"Id", Order.Ascending}})` |
| `top-five`, `top-five-sorted` | `Table.FirstN(Table.Sort(Trades, {{"Price", Order.Descending}}), 5)` |
| `skip-and-take` | `Table.FirstN(Table.Skip(Table.Sort(Trades, {{"Id", Order.Ascending}}), 3), 5)`: Excel reads the rows and skips them itself |
| `distinct` | `Table.Distinct(cols("Symbol"))` |
| `group` | `Table.Group(Trades, {"Symbol"}, …)` with `Table.RowCount`, `List.Sum`, `List.Max`, `List.Min` and `List.Average` |
| `load-group` | The same with a count, a sum and an average, **loaded into a worksheet**: no row limit |
| `filter-after-group` | `Table.SelectRows(Table.Group(Trades, {"Symbol"}, {{"Total", each List.Sum([Qty]), type number}}), each [Total] > 665000)` |
| `read-whole-table` | `Table.Group` with `List.Median` and `List.StandardDeviation`: Excel reads every row and works them out itself |
| `row-count` | `Table.RowCount(Trades)` |
| `merge-left`, `merge-inner`, `merge-right`, `merge-full` | `Table.NestedJoin(Trades, {"Symbol"}, Currencies, {"Code"}, "Currency", …)`, expanded to `Name` |
| `merge-anti` | The same from `Currencies` to `Trades`, `JoinKind.LeftAnti` |
| `append-first`, `append-second` | `Table.Combine` of two filters over `Trades`: one statement each |
| `pivot` | `Table.Pivot(cols("Day", "Symbol", "Qty"), {"EUR", "GBP", "JPY"}, "Symbol", "Qty", List.Sum)` |
| `unpivot` | `Table.UnpivotOtherColumns(cols("Id", "Price", "Score"), {"Id"}, "Measure", "Amount")` |
| `replace-blank` | `Table.ReplaceValue(cols("Id", "Note"), null, "none", Replacer.ReplaceValue, {"Note"})` |
| `conditional-column` | `each if [Qty] >= 10000 then "Large" else if [Live] then "Small live" else "Small"` |
| `arithmetic` | Columns `[Qty] * [Price]`, `[Price] / [Qty]`, `Number.RoundDown`, `Number.RoundUp`, `Number.Mod([Qty], 7)` |
| `number-functions` | Columns `Number.Round([Price], 1)`, `Number.Abs(-[Price])` |
| `text-functions` | Columns `Text.Upper`, `Text.Start([Symbol], 1)`, `Text.Length` |
| `text-functions-more` | Columns `Text.Lower`, `Text.End`, `Text.Middle`, `Text.Trim`, `Text.Replace`, `[Symbol] & "-" & [Note]` |
| `date-functions` | Columns `Date.Year`, `Date.Month`, `Date.AddDays([Day], 7)` |
| `day-and-hour` | Columns `Date.Day([Day])`, `Time.Hour([At])` |
| `start-of-month` | Column `Date.StartOfMonth([Day])` |
| `end-of-month` | Column `Date.EndOfMonth([Day])` |
| `start-of-quarter` | Column `Date.StartOfQuarter([Day])` |
| `start-and-end-of-year` | Columns `Date.StartOfYear([Day])`, `Date.EndOfYear([Day])` |
| `add-months-quarters-years` | Columns `Date.AddMonths([Day], 1)`, `Date.AddQuarters([Day], 1)`, `Date.AddYears([Day], -1)` |
| `add-months-to-date-time` | Columns `Date.AddMonths([At], 2)`, `Date.AddMonths([Stamped], -1)` |
| `filter-added-months` | `Table.SelectRows(cols("Id", "Day"), each Date.AddMonths([Day], [Id]) < #date(2027, 3, 4))` |
| `change-type-to-text` | `Table.TransformColumnTypes`: `Id` and `Price` to text, `Qty` to a number |
| `change-type-of-dates` | `Table.TransformColumnTypes`: a date to a date and time, a date and time to a date |

What the recording shows of the connector:

- Every statement is sent as a batch of text. None is a procedure call with parameters.
- **A filter's values are written into the statement**: the number as it is, the text between single
  quotes, the date as `convert(date, '2026-12-10')`.
- A filter is sent to the server whole, inside a derived table, with the row limit and the ordering
  around it.
- A table that has a key is read in the key's order.
- A statement that fails is sent again, up to four times, and several connections are used at once.
- A preview is sent twice, first for 100 rows and then for 1,000. The files here are the second.
- What a person loads into a worksheet has no row limit.
- `%` and `+` are written as SQL Server means them: a remainder, and two texts joined.
