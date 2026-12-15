-- F323. STARTS_WITH and ENDS_WITH as the whole of a condition are sent with the filter, and SQLite
-- is handed GLOB: its LIKE ignores ASCII case unless the connection says otherwise, and GLOB does
-- not, so `reg` matches nothing where `REG` matches `REG AIR`. The test in the select list is sent
-- in the same spelling, bracketed. The golden SQL is the review signal; the differential at every
-- level proves the pushed answer is the local one.
-- expect: has(RemoteQuery)
-- expect: not(Filter)
-- expect: not(Project)
SELECT l_orderkey,
       l_linenumber,
       l_shipmode,
       STARTS_WITH(l_shipinstruct, 'DELIVER') AS in_person
FROM sqlite.lineitem
WHERE (STARTS_WITH(l_shipmode, 'REG') OR ENDS_WITH(l_shipmode, 'AIL'))
  AND NOT STARTS_WITH(l_shipmode, 'reg')
  AND l_orderkey < 200
ORDER BY l_orderkey, l_linenumber
