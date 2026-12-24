# Chalk.Sample.Excel

ChalkQL for Excel's Power Query, through Excel's own SQL Server connector, with nothing installed. One process
serves the endpoint on one port, and the sign-in page and the key page on another, over an engine with an
access policy: each person reads their own desk's trades.

```bash
dotnet dev-certs https --trust
dotnet run --project dotnet/samples/Chalk.Sample.Excel --environment Development
```

Then open <https://localhost:5443>, sign in, and create a connection key.

**Excel on Windows.** *Data → Get Data → From Database → From SQL Server Database*, server `localhost`, and
*Database* credentials: your user name from the key page, and the key as the password.

**Excel for Mac.** *Get Data → Blank Query*, then `= Sql.Database("localhost", "chalk")`, and *Basic*
credentials, the same two.

**The development identity provider.** With `Oidc:Authority` unset, the sample signs people in through a
small OpenID Connect provider of its own, at `/dev-idp`. It offers three people, Alice (desk 1), Bob
(desk 2) and Carol (no desk, so her connections are refused for want of a request context), and a
second-factor step. A sign-in makes a session only when the step was taken. It starts only in the Development
environment, and only when every address the host listens on is loopback. It refuses requests from anywhere
else, and says so on every page. Never use it for real people.

**Your identity provider.** Set `Oidc:Authority`, `Oidc:ClientId` and, for a confidential client,
`Oidc:ClientSecret`; register `{PublicUrl}/signin-oidc` as the redirect address. The provider must assert
`mfa` in `amr` for a sign-in with a second factor, or name what it puts in `acr` instead, in
`Oidc:AcrValues` and `Sessions:RequiredAcr`. The person's desk comes from the token's `desk` claim
(`Sessions:Attributes` names the claims carried into a session).

**PingOne.** Set `Oidc:Authority` to `https://auth.pingone.com/{environment id}/as`, or your region's host.
PingOne puts the name of the completed sign-on policy in `acr`. Name one that asks for PingID in both
`Oidc:AcrValues` and `Sessions:RequiredAcr`, and assign it to the application. Give its second step no
condition that can skip it: `acr` names the policy, not the steps a person took.

**What it keeps.** Connection keys are in a SQLite file (`Keys:Database`), and the key ring that seals the
page's cookies in a folder (`DataProtection:Keys`). Both default to the user's local application data, and both
outlive a restart. Live sign-ins are kept in memory, so after a restart people sign in again. Their keys still
work.

**Deploying it.** `SqlServer:Listen` is the endpoint's address and port (`0.0.0.0:1433` for all), and
`SqlServer:Certificate:Path` and `KeyPath` its certificate. The page's are Kestrel's own settings, and
`SignInPage:PublicUrl` is where people reach it. Behind a load balancer, name it in `SqlServer:Balancers`
(`10.0.0.5/32`) and turn its PROXY protocol header on; name a proxy in front of the page in
`ForwardedHeaders:KnownProxies`. The guide's
[Excel section](../../../docs/guide.md#excel-chalkql-as-a-sql-server) covers the rest.
