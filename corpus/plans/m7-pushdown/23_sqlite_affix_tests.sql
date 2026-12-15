-- Full
source=sqlite dialect=sqlite parameters=0
SELECT "l_orderkey", "l_linenumber", "l_shipmode", ("l_shipinstruct" GLOB 'DELIVER*') AS "in_person" FROM (SELECT "l_orderkey", "l_linenumber", "l_shipinstruct", "l_shipmode" FROM "lineitem") AS "t" WHERE (("l_shipmode" GLOB 'REG*') OR ("l_shipmode" GLOB '*AIL')) AND "l_orderkey" < 200 AND NOT ("l_shipmode" GLOB 'reg*') ORDER BY "l_orderkey" NULLS LAST, "l_linenumber" NULLS LAST

-- FiltersOnly
source=sqlite dialect=sqlite parameters=0
SELECT "l_orderkey", "l_linenumber", "l_shipmode", ("l_shipinstruct" GLOB 'DELIVER*') AS "in_person" FROM (SELECT "l_orderkey", "l_linenumber", "l_shipinstruct", "l_shipmode" FROM "lineitem") AS "t" WHERE (("l_shipmode" GLOB 'REG*') OR ("l_shipmode" GLOB '*AIL')) AND "l_orderkey" < 200 AND NOT ("l_shipmode" GLOB 'reg*')

-- ProjectionOnly
source=sqlite dialect=sqlite parameters=0
SELECT "l_orderkey", "l_linenumber", "l_shipinstruct", "l_shipmode" FROM "lineitem"

