-- test: Client_evaluation_of_uncorrelated_method_call
-- statement
SELECT "o"."OrderID", "o"."ProductID", "o"."Discount", "o"."Quantity", "o"."UnitPrice"
FROM "Order Details" AS "o"
WHERE "o"."UnitPrice" < 7.0 AND 10 < "o"."ProductID"
-- test: Order_by_length_twice
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY CHAR_LENGTH("c"."CustomerID"), "c"."CustomerID"
-- test: Order_by_length_twice_followed_by_projection_of_naked_collection_navigation
-- statement
SELECT "c"."CustomerID", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
ORDER BY CHAR_LENGTH("c"."CustomerID"), "c"."CustomerID"
-- test: Static_equals_int_compared_to_long
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE FALSE
-- test: Static_equals_nullable_datetime_compared_to_non_nullable
-- statement
@arg='1996-07-04T00:00:00.0000000'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderDate" = @arg
-- test: Sum_over_round_works_correctly_in_projection
-- statement
SELECT "o"."OrderID", (
    SELECT COALESCE(SUM(ROUND("o0"."UnitPrice", 2)), 0.0)
    FROM "Order Details" AS "o0"
    WHERE "o"."OrderID" = "o0"."OrderID") AS "Sum"
FROM "Orders" AS "o"
WHERE "o"."OrderID" < 10300
-- test: Sum_over_round_works_correctly_in_projection_2
-- statement
SELECT "o"."OrderID", (
    SELECT COALESCE(SUM(ROUND("o0"."UnitPrice" * "o0"."UnitPrice", 2)), 0.0)
    FROM "Order Details" AS "o0"
    WHERE "o"."OrderID" = "o0"."OrderID") AS "Sum"
FROM "Orders" AS "o"
WHERE "o"."OrderID" < 10300
-- test: Sum_over_truncate_works_correctly_in_projection
-- test: Sum_over_truncate_works_correctly_in_projection_2
-- test: Where_functions_nested
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE POWER(CAST(CHAR_LENGTH("c"."CustomerID") AS DOUBLE), 2E0) = 25E0
