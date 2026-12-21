# The Excel corpus

The SQL Power Query sends to ChalkQL's Flight SQL endpoint, recorded by the `flight-sql-windows` job
(`.github/workflows/flight-sql-windows.yml`), one folder per M test in
`dotnet/tests/Chalk.FlightSql.Windows.Tests/M`:

- `NN.sql`: a statement, exactly as the ODBC driver passed it on, read from PQTest's ODBC diagnostics channel.
- `NN.rows.json`: its rows as the ODBC driver read them, each cell in a canonical text
  (`dotnet/tests/Shared/CanonicalCells.cs`).

Every test run on any machine replays each statement through the endpoint, over the sample host's catalog
as its first person sees it, and compares the rows (`ExcelCorpusReplayTests`).

**Nothing here is written by hand.** The job records the corpus when none exists, or when it is run with
`record: true`, and uploads it as an artifact. A maintainer reads it and commits it. Until the job has run
once, this folder holds only this file, and the replay test says so and is skipped.

`SqlInfo` claims (`dotnet/src/Chalk.FlightSql/SqlInfoClaims.cs`) grow with this corpus. A claim is turned
on only together with the recording that shows the SQL it licenses, and that recording's replay.
