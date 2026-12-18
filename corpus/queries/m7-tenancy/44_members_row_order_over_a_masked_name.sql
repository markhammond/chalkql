-- F363, D390: a row comparison over a column some principals see masked, `(last_name, id) > ('M', 0)`.
-- Each principal's rows are those its own view of the name puts after ('M', 0): a row compares the
-- value the principal is shown, as each of the comparisons it stands for would.
-- expect: principals(all)
SELECT id FROM members WHERE (last_name, id) > ('M', 0) ORDER BY id
