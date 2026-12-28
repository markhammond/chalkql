# Excel checklist

What only Excel shows. Run this against the SQL Server protocol endpoint before a release that changes it, its
sessions or its catalog, and record the outcome and the Excel build in the release notes. Run it on Windows,
with 64-bit Excel, and on a Mac. The tests replay what Excel was recorded sending
([corpus/excel-sqlserver](../corpus/excel-sqlserver/README.md)). This list covers how Excel itself behaves.

`dotnet/samples/Chalk.Sample.Excel` will do as the server. Its people are Alice (desk 1), Bob (desk 2) and
Carol, who has no desk.

## Connecting

- [ ] *From SQL Server Database* (on a Mac, `Sql.Database("host,port", "chalk")` in a blank query) connects with
      a user name and a connection key as *Database* credentials, encrypted, with nothing installed.
- [ ] With a certificate the desktop does not trust, record what Excel says and offers.
- [ ] **Windows only:** *Windows* credentials connect with nothing typed, and are refused when no
      `WindowsSignInModule` is listed, saying to choose another kind.

## Each refusal at login

- [ ] **A wrong key**, a revoked or expired one, and a right key typed with another user name: Excel says the
      credentials were not accepted and asks for them again. The key is not shown back.
- [ ] **No live sign-in** (sign out on the page, then refresh): Excel shows "Sign in at …, then refresh." and does
      **not** ask for credentials. Sign in on the page, refresh: the query loads.
- [ ] **A sign-in without the second step**: the page says why no session was made, and Excel still shows
      "Sign in at …".
- [ ] **A person the host gives no request context** (Carol): refused on connecting, saying so.
- [ ] **Another address** (connect from another network while signed in from this one): "Sign in at …".
- [ ] **Behind the load balancer you deploy with**: a connection is let in, and the server's log names the
      desktop's address, not the balancer's.

## A session ending mid-day

- [ ] Refresh a workbook, then sign out on the page. The next refresh shows "Sign in at …" and Excel keeps the
      credentials. Sign in and refresh: it loads.
- [ ] A timed refresh (every 5 minutes) does not extend the session: it fails eight hours after the sign-in.
- [ ] A refresh running when the session ends finishes.

## Navigator

- [ ] The Navigator lists the tables, and each opens.
- [ ] Two people see different tables and columns under the policy. A column one may only aggregate is listed;
      opening its table shows ChalkQL's refusal naming the column. Grouping and summing it loads.
- [ ] Opening a large catalog for the first time: record how long the Navigator takes, and the second time.

## Loads

- [ ] A million rows load, and the row count matches `SELECT COUNT(*)`.
- [ ] Cancelling a long load in Excel stops it: the server's log shows the statement stopped.
- [ ] A command timeout set in the connector's advanced options stops a long query.

## Values

- [ ] **Decimals**: `DECIMAL(38, 2)` values of 16 and of 30 significant digits. Record what Power Query's
      preview shows, what type it gives the column, and what the cell holds.
- [ ] **Dates and times**: a `DATE`, a `TIME`, a `TIMESTAMP`, and a `TIMESTAMP WITH TIME ZONE` near a
      daylight-saving change. Record each as Excel shows it.
- [ ] **Unicode**: text in Greek, Japanese, Arabic (right to left) and with emoji loads unchanged.
- [ ] **Text forms**: an interval, a list and a composite load as the text the guide gives.
- [ ] **NULLs** in every type load as empty cells.

## Folding

- [ ] Build each step in the corpus's table in Excel's Power Query editor. The server's log, under
      `Chalk.Tds.Statements`, shows one statement for each step that folds.
- [ ] A step the endpoint refuses by name: record the message and the statement, and add it to the corpus.
- [ ] **Steps not recorded yet, where an answer turns on SQL Server's own rules.** Add each statement to the
      corpus, and compare its rows with the same step run by Excel over a table it has loaded:
  - `Price` changed to a whole number (`Int64.Type`). The endpoint cuts a fraction where it is sent a cast.
  - `Note`, which has blanks, sorted each way. The endpoint puts blanks first ascending and last descending.
  - A text filter for `[`, `%` and `_`, with *contains* and with *begins with*. Excel has to mark each as the
    character it is.
  - A text filter that ignores case (`Comparer.OrdinalIgnoreCase`), and one written in the wrong case. The
    endpoint compares text by case.
  - A date and a date and time changed to text. The endpoint reads the styles of `CONVERT` the guide lists.
