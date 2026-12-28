let
    Source = ChalkQLTest.Contents("LimitOffset"),
    Schema = Source{[Name = "main", Kind = "Schema"]}[Data],
    Trades = Schema{[Name = "trades", Kind = "Table"]}[Data],
    Result = Table.FirstN(Table.Skip(Table.Sort(Trades, {{"Id", Order.Ascending}}), 3), 5)
in
    Result
