-- F363, D390: keyset paging over a row comparison, `(org_id, id) > (1, 2)`, on columns every
-- principal reads as they are: the rows are the members each principal sees that come after (1, 2)
-- in (org_id, id) order, as the comparisons of values the row stands for would give them.
-- expect: principals(all)
SELECT id, org_id FROM members WHERE (org_id, id) > (1, 2) ORDER BY org_id, id
