let
    Source = ChalkQLTest.Contents(null),
    Schema = Source{[Name = "main", Kind = "Schema"]}[Data],
    Trades = Schema{[Name = "trades", Kind = "Table"]}[Data],
    Result = Table.RowCount(Trades)
in
    Result
