let
    Source = ChalkQLTest.Contents(null),
    Schema = Source{[Name = "main", Kind = "Schema"]}[Data],
    Trades = Schema{[Name = "trades", Kind = "Table"]}[Data],
    Result = Table.Sort(Table.SelectColumns(Trades, {"Id", "Price"}), {{"Price", Order.Descending}, {"Id", Order.Ascending}})
in
    Result
