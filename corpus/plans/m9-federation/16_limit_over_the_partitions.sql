source=duck dialect=duckdb parameters=0
SELECT "symbol", "ts", "close" FROM "bars_btcusdt" ORDER BY "symbol", "ts" LIMIT 4
source=duck dialect=duckdb parameters=0
SELECT "symbol", "ts", "close" FROM "bars_ethusdt" ORDER BY "symbol", "ts" LIMIT 4
source=duck2 dialect=duckdb parameters=0
SELECT "symbol", "ts", "close" FROM "bars_solusdt" ORDER BY "symbol", "ts" LIMIT 4
source=duck2 dialect=duckdb parameters=0
SELECT "symbol", "ts", "close" FROM "bars_adausdt" ORDER BY "symbol", "ts" LIMIT 4
source=sqlite dialect=sqlite parameters=0
SELECT "symbol", "ts", "close" FROM "bars_xrpusdt"
