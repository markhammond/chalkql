# The Excel corpus

The SQL Power Query sends to ChalkQL's Flight SQL endpoint, recorded by the `flight-sql-windows` job
(`.github/workflows/flight-sql-windows.yml`), one folder per M test in
`dotnet/tests/Chalk.FlightSql.Windows.Tests/M`:

- `NN.sql`: a statement, exactly as the ODBC driver passed it on, read from PQTest's ODBC diagnostics channel.
- `NN.rows.json`: its rows as the ODBC driver read them, each cell in a canonical text
  (`dotnet/tests/Shared/CanonicalCells.cs`).
- `NN.refused.json`, in place of the rows: the statement is one the endpoint refused, with the SQLSTATE the
  driver gave. Power Query sends such statements to find out what a server takes, and falls back when one
  fails.

Every test run on any machine replays each statement through the endpoint, over the sample host's catalog
as its first person sees it, and compares the rows, or checks that a refused statement is still refused
(`ExcelCorpusReplayTests`).

**Nothing here is written by hand.** The job records the corpus when none exists, or when it is run with
`record: true`, and uploads it as an artifact. A maintainer reads it and commits it. Until the job has run
once, this folder holds only this file, and the replay test and the refusal comparisons say so and are
skipped.

`refusals/*.json` holds what the ODBC driver reports for each way a connection is refused (design 92
§5.5): an unknown, expired or revoked key or another person's user name, a right key with no live sign-in,
a person the host gives no request context, and a sign-in that ends between two statements. Each has the
SQLSTATE and message of each error the driver returned, with times, the peer's port and correlation ids
written as marks. The job's ODBC tests record them when none exist, and compare with them after that
(`OdbcRefusalTests`). How Excel shows these errors to a person is not recorded here: that is on the Excel
checklist (`docs/excel-checklist.md`).

`SqlInfo` claims (`dotnet/src/Chalk.FlightSql/SqlInfoClaims.cs`) grow with this corpus. A claim is turned
on only together with the recording that shows the SQL it licenses, and that recording's replay.
