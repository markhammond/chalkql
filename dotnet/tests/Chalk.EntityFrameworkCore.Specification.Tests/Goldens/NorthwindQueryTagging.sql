-- test: Duplicate_tags
-- statement
-- Yanni

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
FETCH FIRST 1 ROWS ONLY
-- test: Single_query_multiline_tag
-- statement
-- Yanni
-- AND
-- Laurel

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
FETCH FIRST 1 ROWS ONLY
-- test: Single_query_multiline_tag_with_empty_lines
-- statement
-- Yanni
-- 
-- AND
-- 
-- Laurel

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
FETCH FIRST 1 ROWS ONLY
-- test: Single_query_multiple_multiline_tag
-- statement
-- Yanni
-- AND
-- Laurel
-- Yet
-- Another
-- Multiline
-- Tag

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
FETCH FIRST 1 ROWS ONLY
-- test: Single_query_multiple_tags
-- statement
-- Yanni
-- Enya

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
FETCH FIRST 1 ROWS ONLY
-- test: Single_query_tag
-- statement
-- Yanni

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
FETCH FIRST 1 ROWS ONLY
-- test: Tag_on_include_query
-- statement
-- Yanni

SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    ORDER BY "c"."CustomerID"
    FETCH FIRST 1 ROWS ONLY
) AS "c0"
LEFT JOIN "Orders" AS "o" ON "c0"."CustomerID" = "o"."CustomerID"
ORDER BY "c0"."CustomerID"
-- test: Tag_on_scalar_query
-- statement
-- Yanni

SELECT "o"."OrderDate"
FROM "Orders" AS "o"
ORDER BY "o"."OrderID"
FETCH FIRST 1 ROWS ONLY
-- test: Tags_on_subquery
-- statement
-- Yanni
-- Laurel

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
CROSS JOIN (
    SELECT 1
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    FETCH FIRST 5 ROWS ONLY
) AS "o0"
WHERE "c"."CustomerID" = 'ALFKI'
