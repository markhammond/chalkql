// A test-only connector for PQTest (design 92 §7.3): Excel loads no custom connector, so this is never
// installed anywhere but the Windows job. It calls Odbc.DataSource, the function behind Excel's own ODBC
// connector, on the job's DSN, with the credentials PQTest keeps as Excel keeps them: user name and key.
[Version = "1.0.0"]
section ChalkQLTest;

// limitClause chooses the row reduction clause Power Query writes for Table.FirstN, as the ODBC connector's
// "Supported row reduction clauses" option does in Excel: None, Top, Limit, LimitOffset or AnsiSql2008.
[DataSource.Kind = "ChalkQLTest"]
shared ChalkQLTest.Contents = Value.ReplaceType(Contents, type function (optional limitClause as text) as table);

Contents = (optional limitClause as text) as table =>
    let
        Credential = Extension.CurrentCredential(),
        Limit =
            if limitClause = "Top" then LimitClauseKind.Top
            else if limitClause = "Limit" then LimitClauseKind.Limit
            else if limitClause = "LimitOffset" then LimitClauseKind.LimitOffset
            else if limitClause = "AnsiSql2008" then LimitClauseKind.AnsiSql2008
            else LimitClauseKind.None,
        Source = Odbc.DataSource(
            [DSN = "ChalkQL"],
            [
                HierarchicalNavigation = true,
                CredentialConnectionString = [UID = Credential[Username], PWD = Credential[Password]],
                SqlCapabilities = [LimitClauseKind = Limit]
            ])
    in
        Source;

ChalkQLTest = [
    TestConnection = (dataSourcePath) => { "ChalkQLTest.Contents" },
    Authentication = [ UsernamePassword = [] ],
    Label = "ChalkQL (Windows job only)"
];
