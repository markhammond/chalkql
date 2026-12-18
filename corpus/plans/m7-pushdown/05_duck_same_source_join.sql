-- Full
source=duck dialect=duckdb parameters=0
SELECT "t0"."o_orderkey", "t0"."o_totalprice", "t3"."c_name" FROM (SELECT "o_orderkey", "o_custkey", "o_totalprice" FROM (SELECT "o_orderkey", "o_custkey", "o_totalprice" FROM "orders") AS "t" WHERE "o_orderkey" < 500) AS "t0" INNER JOIN (SELECT "c_custkey", "c_name" FROM (SELECT "c_custkey", "c_name", "c_mktsegment" FROM "customer") AS "t1" WHERE "c_mktsegment" = 'BUILDING') AS "t3" ON "t0"."o_custkey" = "t3"."c_custkey" ORDER BY "t0"."o_orderkey"

-- FiltersOnly
source=duck dialect=duckdb parameters=0
SELECT "o_orderkey", "o_custkey", "o_totalprice" FROM (SELECT "o_orderkey", "o_custkey", "o_totalprice" FROM "orders") AS "t" WHERE "o_orderkey" < 500
source=duck dialect=duckdb parameters=0
SELECT "c_custkey", "c_name" FROM (SELECT "c_custkey", "c_name", "c_mktsegment" FROM "customer") AS "t" WHERE "c_mktsegment" = 'BUILDING'

-- ProjectionOnly
source=duck dialect=duckdb parameters=0
SELECT "o_orderkey", "o_custkey", "o_totalprice" FROM "orders"
source=duck dialect=duckdb parameters=0
SELECT "c_custkey", "c_name", "c_mktsegment" FROM "customer"

