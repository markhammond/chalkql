let
    Source = ChalkQLTest.Contents("AnsiSql2008"),
    Schema = Source{[Name = "main", Kind = "Schema"]}[Data],
    Trades = Schema{[Name = "trades", Kind = "Table"]}[Data],
    Result = Table.FirstN(Table.Sort(Trades, {{"Id", Order.Ascending}}), 5)
in
    Result
