let
    Source = ChalkQLTest.Contents(null),
    Schema = Source{[Name = "main", Kind = "Schema"]}[Data],
    Trades = Schema{[Name = "trades", Kind = "Table"]}[Data],
    Currencies = Schema{[Name = "currencies", Kind = "Table"]}[Data],
    Merged = Table.NestedJoin(Trades, {"Symbol"}, Currencies, {"Code"}, "Currency", JoinKind.RightOuter),
    Result = Table.ExpandTableColumn(Merged, "Currency", {"Name"})
in
    Result
