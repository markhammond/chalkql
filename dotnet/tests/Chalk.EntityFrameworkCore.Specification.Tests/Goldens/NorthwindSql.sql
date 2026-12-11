-- test: SqlQueryRaw_over_int
-- statement
SELECT "ProductID" FROM "Products"
-- test: SqlQuery_composed_Contains
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderID" IN (
    SELECT "s"."Value"
    FROM (
        SELECT "ProductID" AS "Value" FROM "Products"
    ) AS "s"
)
-- test: SqlQuery_composed_Join
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", CAST("s"."Value" AS INTEGER) AS "p"
FROM "Orders" AS "o"
INNER JOIN (
    SELECT "ProductID" AS "Value" FROM "Products"
) AS "s" ON "o"."OrderID" = CAST("s"."Value" AS INTEGER)
-- test: SqlQuery_over_int_with_parameter
-- statement
p0='10'

SELECT "ProductID" FROM "Products" WHERE "ProductID" = @p0
