# Chalk.Sample.FlightSql

ChalkQL over Arrow Flight SQL, for Excel's Power Query through Apache's Flight SQL ODBC driver. One process
and one port serve the Flight SQL endpoint, the sign-in page and the key page, over an engine with an access
policy: each person reads their own desk's trades.

```bash
dotnet dev-certs https --trust
dotnet run --project dotnet/samples/Chalk.Sample.FlightSql --environment Development
```

Then open <https://localhost:5443>, sign in, and create a connection key.

**The development identity provider.** With `Oidc:Authority` unset, the sample signs people in through a
small OpenID Connect provider of its own, at `/dev-idp`. It offers three people, Alice (desk 1), Bob
(desk 2) and Carol (no desk, so her connections are refused for want of a request context), and a
second-factor step. A sign-in makes a ChalkQL session only when the step was taken. It
starts only in the Development environment, and only when every address the host listens on is loopback.
It refuses requests from anywhere else, and says so on every page. Never use it for real people.

**Your identity provider.** Set `Oidc:Authority`, `Oidc:ClientId` and, for a confidential client,
`Oidc:ClientSecret`; register `{PublicUrl}/signin-oidc` as the redirect address. The provider must assert
`mfa` in `amr` for a sign-in with a second factor, or set `Oidc:AcrValues` and the session options' required
`acr`. The person's desk comes from the token's `desk` claim (`Sessions:Attributes` names the claims carried
into a session).

**What it keeps.** Connection keys are in a SQLite file (`Keys:Database`), and the Data Protection key ring
in a folder (`DataProtection:Keys`). Both default to the user's local application data, and both outlive a
restart. Live sign-ins are kept in memory, so after a restart people sign in again. Their keys still work.

**Excel.** Install `Apache-Arrow-Flight-SQL-ODBC-27.0.0-win64.msi`, create a 64-bit DSN with `host=localhost`
and `port=5443`, and connect from *Data → Get Data → From Other Sources → From ODBC* with *Database*
credentials: your user name from the key page, and the key as the password. The guide's *Flight SQL*
section covers the rest, and deployment on Linux.
