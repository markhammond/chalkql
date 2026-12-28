# Excel checklist

What only Excel shows. Run this on a Windows desktop with 64-bit Excel before a release that changes the
Flight SQL endpoint, its sessions or its claims, and record the outcome, the Excel build and the driver
version in the release notes. The Windows CI job (`.github/workflows/flight-sql-windows.yml`) covers what
ODBC and Power Query's engine do without Excel. This list covers how Excel itself behaves.

## Set up

- [ ] Apache's `Apache-Arrow-Flight-SQL-ODBC-27.0.0-win64.msi` is installed, and a 64-bit DSN names the
      endpoint's `host` and `port` with `useEncryption` on. The certificate's CA is in the Windows store.
- [ ] Signed in at the sign-in page with a second factor. A key was created, and Excel was given the user
      name and the key as *Database* credentials.

## Each refusal at the handshake

The Windows job records the SQLSTATE and the text the ODBC driver reports for each of these
(`corpus/excel/refusals`). This list is for what Excel does with them: what it shows, and whether it asks
for the credentials again.

- [ ] **A wrong key**, and a right key typed with another user name: Excel says the credentials were not
      accepted and asks for them again. Neither the key nor the user name is shown back.
- [ ] **A revoked key, and an expired one**: the same as a wrong key.
- [ ] **No live sign-in** (sign out on the page, then refresh): Excel shows "Sign in at …, then refresh."
      and does **not** ask for credentials. Sign in on the page, refresh: the query loads.
- [ ] **A sign-in without the second step**: the page says why no session was made, and Excel still shows
      "Sign in at …".
- [ ] **A person the host gives no request context** (the sample's Carol, who has no desk): refused when
      connecting, not at the first query, with the endpoint's message that the caller has no request context.
- [ ] **Another address** (connect from another network while signed in from this one): "Sign in at …",
      and no credential prompt.
- [ ] **The `token` property**: put the key in a DSN's `token` instead of the password. The connection is
      refused, and the dialog shows the driver's text. **Record whether it repeats the key.** The server
      revokes that key itself: check that the dialog says so, and that the key page shows it revoked.
- [ ] **Not over TLS** (`useEncryption=false` against a server that refuses it): Excel shows the
      endpoint's message about TLS.

## A session ending mid-day

- [ ] Refresh a workbook, then let the session pass its eight hours (or sign out on the page). The next
      refresh shows "Sign in at …"; Excel keeps the credentials. Sign in and refresh: it loads.
- [ ] A timed refresh (every 5 minutes) over the session's end: the first refresh after it fails with the
      sign-in message, and the session is not extended by the refreshes before it.
- [ ] A refresh running when the session ends finishes.

## Navigator

- [ ] The Navigator lists schemas and tables, and no catalogs. Names are two-part.
- [ ] Under a policy, two people see different tables and columns. A column one may only aggregate is
      listed; loading it shows ChalkQL's refusal naming the aggregates. Grouping and summing it in Power
      Query loads.
- [ ] Opening a large catalog for the first time: record how long the Navigator takes, and how long the
      second time takes.

## Loads

- [ ] A million rows load, and the row count matches `SELECT COUNT(*)`.
- [ ] Cancelling a long load in Excel stops it; the server's log shows the statement cancelled.
- [ ] A query timeout set in the connector's advanced options stops a long query.

## Values

- [ ] **Decimals**: `DECIMAL(38, 2)` values of 16 and of 30 significant digits. Record what Power Query's
      preview shows, what type it gives the column, and what the cell holds.
- [ ] **Dates and times**: a `DATE`, a `TIME`, a `TIMESTAMP`, and a `TIMESTAMP WITH TIME ZONE` near a
      daylight-saving change. Record each as Excel shows it. The last should be its UTC wall-clock time.
- [ ] **Unicode**: text in Greek, Japanese, Arabic (right to left) and with emoji loads unchanged.
- [ ] **Text forms**: a UUID, an interval, a list and a composite load as the text the guide gives.
- [ ] **NULLs** in every type load as empty cells.

## Folding

- [ ] Build each shape of the M tests (`dotnet/tests/Chalk.FlightSql.Windows.Tests/M`) in Excel's Power Query
      editor. *View Native Query* (or the server's `Debug` log) should show the SQL in `corpus/excel`.
- [ ] *Supported row reduction clauses*: `LIMIT`, `LIMIT and OFFSET`, `ANSI` load the first rows; `TOP` is
      refused by ChalkQL.
