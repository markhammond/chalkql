-- test: Auto_initialized_view_set
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region" FROM "Customers" AS "c"
-- test: Collection_correlated_with_keyless_entity_in_predicate_works
-- statement
@p='2'

SELECT "m"."City", "m"."ContactName"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region" FROM "Customers" AS "c"
) AS "m"
WHERE EXISTS (
    SELECT 1
    FROM "Customers" AS "c"
    WHERE "c"."City" = "m"."City" OR ("c"."City" IS NULL AND "m"."City" IS NULL))
ORDER BY "m"."ContactName"
FETCH FIRST @p ROWS ONLY
-- test: Collection_of_entities_projecting_correlated_collection_of_keyless_entities
-- test: Count_over_keyless_entity
-- statement
SELECT COUNT(*)
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region" FROM "Customers" AS "c"
) AS "m"
-- test: Count_over_keyless_entity_with_pushdown
-- statement
@p='10'

SELECT COUNT(*)
FROM (
    SELECT 1
    FROM (
        SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region" FROM "Customers" AS "c"
    ) AS "m"
    ORDER BY "m"."ContactTitle"
    FETCH FIRST @p ROWS ONLY
) AS "m0"
-- test: Count_over_keyless_entity_with_pushdown_empty_projection
-- statement
@p='10'

SELECT COUNT(*)
FROM (
    SELECT 1
    FROM (
        SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region" FROM "Customers" AS "c"
    ) AS "m"
    FETCH FIRST @p ROWS ONLY
) AS "m0"
-- test: Entity_mapped_to_view_on_right_side_of_join
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", "a"."CategoryName", "a"."ProductID", "a"."ProductName"
FROM "Orders" AS "o"
LEFT JOIN "Alphabetical list of products" AS "a" ON "o"."CustomerID" = "a"."CategoryName"
-- test: KeylessEntity_by_database_view
-- statement
SELECT "a"."CategoryName", "a"."ProductID", "a"."ProductName"
FROM "Alphabetical list of products" AS "a"
-- test: KeylessEntity_groupby
-- statement
SELECT "m"."City" AS "Key", COUNT(*) AS "Count", COALESCE(SUM(CHAR_LENGTH("m"."Address")), 0) AS "Sum"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region" FROM "Customers" AS "c"
) AS "m"
GROUP BY "m"."City"
-- test: KeylessEntity_select_where_navigation
-- statement
SELECT "m"."CustomerID"
FROM (
    select * from "Orders"
) AS "m"
LEFT JOIN "Customers" AS "c" ON "m"."CustomerID" = "c"."CustomerID"
WHERE "c"."City" = 'Seattle'
-- test: KeylessEntity_select_where_navigation_multi_level
-- statement
SELECT "m"."CustomerID"
FROM (
    select * from "Orders"
) AS "m"
LEFT JOIN "Customers" AS "c" ON "m"."CustomerID" = "c"."CustomerID"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" IS NOT NULL AND "c"."CustomerID" = "o"."CustomerID")
-- test: KeylessEntity_simple
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region" FROM "Customers" AS "c"
-- test: KeylessEntity_where_simple
-- statement
SELECT "m"."Address", "m"."City", "m"."CompanyName", "m"."ContactName", "m"."ContactTitle"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region" FROM "Customers" AS "c"
) AS "m"
WHERE "m"."City" = 'London'
-- test: KeylessEntity_with_defining_query
-- statement
SELECT "m"."CustomerID"
FROM (
    select * from "Orders"
) AS "m"
WHERE "m"."CustomerID" = 'ALFKI'
-- test: KeylessEntity_with_defining_query_and_correlated_collection
-- test: KeylessEntity_with_included_nav
-- statement
SELECT "m"."CustomerID", "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM (
    select * from "Orders"
) AS "m"
LEFT JOIN "Customers" AS "c" ON "m"."CustomerID" = "c"."CustomerID"
WHERE "m"."CustomerID" = 'ALFKI'
-- test: KeylessEntity_with_included_navs_multi_level
-- test: KeylessEntity_with_mixed_tracking
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "m"."CustomerID"
FROM "Customers" AS "c"
INNER JOIN (
    select * from "Orders"
) AS "m" ON "c"."CustomerID" = "m"."CustomerID"
-- test: KeylessEntity_with_nav_defining_query
-- statement
SELECT "c"."CompanyName", "c"."OrderCount", "c"."SearchTerm"
FROM "CustomerQueryWithQueryFilter" AS "c"
WHERE "c"."OrderCount" > 0
-- test: Projecting_collection_correlated_with_keyless_entity_throws
