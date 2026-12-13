-- Full
source=sqlite dialect=sqlite parameters=0
SELECT "l_orderkey", "l_comment" FROM "lineitem" ORDER BY "l_comment" NULLS LAST LIMIT 5

-- FiltersOnly
source=sqlite dialect=sqlite parameters=0
SELECT "l_orderkey", "l_comment" FROM "lineitem"

-- ProjectionOnly
source=sqlite dialect=sqlite parameters=0
SELECT "l_orderkey", "l_comment" FROM "lineitem"

