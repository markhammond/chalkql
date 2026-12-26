let
    Source = ChalkQLTest.Contents(null, true),
    Schema = Source{[Name = "main", Kind = "Schema"]}[Data],
    Trades = Schema{[Name = "trades", Kind = "Table"]}[Data],
    Result = Table.SelectRows(Trades, each [Day] >= #date(2026, 12, 10))
in
    Result
