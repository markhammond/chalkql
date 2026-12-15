-- Full
source=duck dialect=duckdb parameters=0
SELECT "l_orderkey", "l_linenumber", "l_shipmode", STARTS_WITH("l_shipinstruct", 'DELIVER') AS "in_person" FROM (SELECT "l_orderkey", "l_linenumber", "l_shipinstruct", "l_shipmode" FROM "lineitem") AS "t" WHERE (STARTS_WITH("l_shipmode", 'REG') OR ENDS_WITH("l_shipmode", 'AIL')) AND "l_orderkey" < 200 AND NOT STARTS_WITH("l_shipmode", 'reg') ORDER BY "l_orderkey", "l_linenumber"

-- FiltersOnly
source=duck dialect=duckdb parameters=0
SELECT "l_orderkey", "l_linenumber", "l_shipmode", STARTS_WITH("l_shipinstruct", 'DELIVER') AS "in_person" FROM (SELECT "l_orderkey", "l_linenumber", "l_shipinstruct", "l_shipmode" FROM "lineitem") AS "t" WHERE (STARTS_WITH("l_shipmode", 'REG') OR ENDS_WITH("l_shipmode", 'AIL')) AND "l_orderkey" < 200 AND NOT STARTS_WITH("l_shipmode", 'reg')

-- ProjectionOnly
source=duck dialect=duckdb parameters=0
SELECT "l_orderkey", "l_linenumber", "l_shipinstruct", "l_shipmode" FROM "lineitem"

