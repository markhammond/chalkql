let
    Source = ChalkQLTest.Contents(null),
    Schema = Source{[Name = "main", Kind = "Schema"]}[Data],
    Trades = Schema{[Name = "trades", Kind = "Table"]}[Data],
    Result = Table.AddColumn(Table.AddColumn(Table.SelectColumns(Trades, {"Id", "Price"}), "Rounded", each Number.Round([Price], 2)), "Absolute", each Number.Abs(-[Price]))
in
    Result
