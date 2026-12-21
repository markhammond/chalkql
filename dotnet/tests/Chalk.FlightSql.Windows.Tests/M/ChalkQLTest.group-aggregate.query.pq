let
    Source = ChalkQLTest.Contents(null),
    Schema = Source{[Name = "main", Kind = "Schema"]}[Data],
    Trades = Schema{[Name = "trades", Kind = "Table"]}[Data],
    Result = Table.Group(Trades, {"Symbol"}, {{"Count", each Table.RowCount(_), Int64.Type}, {"Qty", each List.Sum([Qty]), type number}, {"Low", each List.Min([Price]), type number}, {"High", each List.Max([Price]), type number}, {"Mean", each List.Average([Price]), type number}})
in
    Result
