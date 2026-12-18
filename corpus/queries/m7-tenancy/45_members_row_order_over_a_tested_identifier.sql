-- F363, D390: a row comparison over the identifier the support desk may only test (§36.4). An order
-- is not one of the shapes it may test, so for u8 the row reads the placeholder, as any other use of
-- the column does, and the same answer comes back as for a principal who may not test it at all.
-- expect: principals(all)
-- expect: tested
-- expect: policy(u9)
SELECT id FROM members WHERE (national_id, id) > ('A', 0) ORDER BY id
