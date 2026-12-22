// A test-only connector for PQTest (design 92 §7.3): Excel loads no custom connector, so this is never
// installed anywhere but the Windows job. It calls Odbc.DataSource, the function behind Excel's own ODBC
// connector, on the job's DSN, with the credentials PQTest keeps as Excel keeps them: user name and key.
[Version = "1.0.0"]
section ChalkQLTest;

// limitClause chooses the row reduction clause Power Query writes for Table.FirstN, as the ODBC connector's
// "Supported row reduction clauses" option does in Excel: None, Top, Limit, LimitOffset or AnsiSql2008.
//
// literals, when true, has Power Query write a value into its SQL as a literal. Excel's own ODBC connector
// cannot ask for that: without it Power Query sends each value as a bound parameter, which Apache's driver
// has no way to take, so a filter is not sent to the server at all. Only a custom connector can set it,
// which Power BI loads and Excel does not. The tests named "-literals" measure what such a connector gets.
[DataSource.Kind = "ChalkQLTest"]
shared ChalkQLTest.Contents = Value.ReplaceType(Contents, type function (optional limitClause as text, optional literals as logical) as table);

Contents = (optional limitClause as text, optional literals as logical) as table =>
    let
        Credential = Extension.CurrentCredential(),
        Inline = literals = true,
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
                SqlCapabilities = [
                    LimitClauseKind = Limit,
                    SupportsNumericLiterals = Inline,
                    SupportsStringLiterals = Inline,
                    SupportsOdbcDateLiterals = Inline,
                    SupportsOdbcTimeLiterals = Inline,
                    SupportsOdbcTimestampLiterals = Inline
                ]
            ])
    in
        Source;

ChalkQLTest = [
    TestConnection = (dataSourcePath) => { "ChalkQLTest.Contents" },
    Authentication = [ UsernamePassword = [] ],
    Label = "ChalkQL (Windows job only)"
];
