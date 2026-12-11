-- test: Applied_to_body_clause
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: Applied_to_body_clause_with_projection
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o"."CustomerID" AS "ocid", "o"."OrderID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: Applied_to_multiple_body_clauses
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
CROSS JOIN "Orders" AS "o"
WHERE "c"."CustomerID" = "o"."CustomerID"
-- test: Applied_to_projection
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: Entity_added_to_state_manager
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
