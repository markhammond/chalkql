let
    Source = ChalkQLTest.Contents(null),
    Schema = Source{[Name = "main", Kind = "Schema"]}[Data],
    Trades = Schema{[Name = "trades", Kind = "Table"]}[Data],
    Result = Table.AddColumn(Table.AddColumn(Table.AddColumn(Table.SelectColumns(Trades, {"Id", "Day"}), "Year", each Date.Year([Day])), "Month", each Date.Month([Day])), "Next week", each Date.AddDays([Day], 7))
in
    Result
