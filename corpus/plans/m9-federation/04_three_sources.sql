source=duck dialect=duckdb parameters=1
SELECT "symbol" FROM "bars" WHERE "ts" < TIMESTAMP '2026-01-01 00:05:00.000000' AND "symbol" IN (?)
source=sqlite dialect=sqlite parameters=0
SELECT "symbol", "rate" FROM "funding"
