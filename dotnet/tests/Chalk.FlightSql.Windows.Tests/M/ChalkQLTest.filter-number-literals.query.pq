let
    Source = ChalkQLTest.Contents(null, true),
    Schema = Source{[Name = "main", Kind = "Schema"]}[Data],
    Trades = Schema{[Name = "trades", Kind = "Table"]}[Data],
    Result = Table.SelectRows(Trades, each [Qty] > 5000 and [Qty] <= 9000)
in
    Result
