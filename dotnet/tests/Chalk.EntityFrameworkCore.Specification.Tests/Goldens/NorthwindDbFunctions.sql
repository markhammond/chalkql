-- test: Collate_case_insensitive
-- statement
SELECT COUNT(*)
FROM "Customers" AS "c"
WHERE ("c"."ContactName" COLLATE NOCASE) = 'maria anders'
-- test: Collate_case_sensitive
-- statement
SELECT COUNT(*)
FROM "Customers" AS "c"
WHERE ("c"."ContactName" COLLATE BINARY) = 'maria anders'
-- test: Collate_case_sensitive_constant
-- statement
SELECT COUNT(*)
FROM "Customers" AS "c"
WHERE "c"."ContactName" = ('maria anders' COLLATE BINARY)
-- test: Collate_is_null
-- statement
SELECT COUNT(*)
FROM "Customers" AS "c"
WHERE "c"."Region" IS NULL
-- test: Greatest
-- statement
SELECT "o"."OrderID", "o"."ProductID", "o"."Discount", "o"."Quantity", "o"."UnitPrice"
FROM "Order Details" AS "o"
WHERE GREATEST("o"."OrderID", 10251) = 10251
-- test: Greatest_with_nullable_value_type
-- statement
SELECT "o"."OrderID", "o"."ProductID", "o"."Discount", "o"."Quantity", "o"."UnitPrice"
FROM "Order Details" AS "o"
WHERE GREATEST("o"."OrderID", 10251) = 10251
-- test: Greatest_with_parameter_array_is_not_supported
-- test: Least
-- statement
SELECT "o"."OrderID", "o"."ProductID", "o"."Discount", "o"."Quantity", "o"."UnitPrice"
FROM "Order Details" AS "o"
WHERE LEAST("o"."OrderID", 10251) = 10251
-- test: Least_with_nullable_value_type
-- statement
SELECT "o"."OrderID", "o"."ProductID", "o"."Discount", "o"."Quantity", "o"."UnitPrice"
FROM "Order Details" AS "o"
WHERE LEAST("o"."OrderID", 10251) = 10251
-- test: Least_with_parameter_array_is_not_supported
-- test: Like_all_literals
-- statement
SELECT COUNT(*)
FROM "Customers" AS "c"
WHERE 'FOO' LIKE '%O%'
-- test: Like_all_literals_with_escape
-- statement
SELECT COUNT(*)
FROM "Customers" AS "c"
WHERE '%' LIKE '!%' ESCAPE '!'
-- test: Like_identity
-- statement
SELECT COUNT(*)
FROM "Customers" AS "c"
WHERE "c"."ContactName" LIKE "c"."ContactName"
-- test: Like_literal_with_escape
-- statement
SELECT COUNT(*)
FROM "Customers" AS "c"
WHERE "c"."ContactName" LIKE '!%' ESCAPE '!'
