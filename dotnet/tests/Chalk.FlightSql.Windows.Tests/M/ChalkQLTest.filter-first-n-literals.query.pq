let
    Source = ChalkQLTest.Contents("Limit", true),
    Schema = Source{[Name = "main", Kind = "Schema"]}[Data],
    Trades = Schema{[Name = "trades", Kind = "Table"]}[Data],
    Result = Table.FirstN(Table.Sort(Table.SelectRows(Trades, each [Qty] > 5000 and [Symbol] = "EUR"), {{"Id", Order.Ascending}}), 5)
in
    Result
