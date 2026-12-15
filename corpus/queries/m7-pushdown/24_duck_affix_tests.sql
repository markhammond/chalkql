-- F323. The same statement as 23 on DuckDB, which runs STARTS_WITH and ENDS_WITH itself, so the
-- golden shows the two functions where 23 shows GLOB. A filter whose whole condition is one of them
-- stayed in Chalk until F323, whatever the source declared; it is sent now, as the same call always
-- was in a select list. The golden SQL is the review signal; the differential at every level proves
-- the pushed answer is the local one.
-- expect: has(RemoteQuery)
-- expect: not(Filter)
-- expect: not(Project)
SELECT l_orderkey,
       l_linenumber,
       l_shipmode,
       STARTS_WITH(l_shipinstruct, 'DELIVER') AS in_person
FROM duck.lineitem
WHERE (STARTS_WITH(l_shipmode, 'REG') OR ENDS_WITH(l_shipmode, 'AIL'))
  AND NOT STARTS_WITH(l_shipmode, 'reg')
  AND l_orderkey < 200
ORDER BY l_orderkey, l_linenumber
