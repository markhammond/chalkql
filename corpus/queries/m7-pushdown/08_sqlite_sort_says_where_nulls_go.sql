-- §5 corpus 08. SQLite puts NULLs first ascending and ChalkQL puts them last. SQLite has taken
-- NULLS FIRST/LAST since 3.30 and its preset says so (D384), so the sort is pushed and says
-- NULLS LAST. A host on an older SQLite declares the clause unsupported, and then the sort stays
-- local (D89). The DuckDB twin of the same query is corpus 03.
-- expect: has(RemoteQuery)
-- expect: not(TopN)
-- expect: not(Sort)
SELECT l_orderkey, l_comment
FROM sqlite.lineitem
ORDER BY l_comment
LIMIT 5
