let
    Source = ChalkQLTest.Contents(null),
    Schema = Source{[Name = "main", Kind = "Schema"]}[Data],
    Trades = Schema{[Name = "trades", Kind = "Table"]}[Data],
    Result = Table.AddColumn(Table.AddColumn(Table.AddColumn(Table.SelectColumns(Trades, {"Id", "Symbol"}), "Upper", each Text.Upper([Symbol])), "First", each Text.Start([Symbol], 1)), "Length", each Text.Length([Symbol]))
in
    Result
