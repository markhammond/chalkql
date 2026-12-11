-- test: Collection_orderby_nav_prop_count
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY (
    SELECT COUNT(*)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"), "c"."CustomerID"
-- test: Collection_select_nav_prop_all
-- statement
SELECT NOT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND ("o"."CustomerID" <> 'ALFKI' OR "o"."CustomerID" IS NULL)) AS "All"
FROM "Customers" AS "c"
-- test: Collection_select_nav_prop_all_client
-- test: Collection_select_nav_prop_any
-- statement
SELECT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID") AS "Any"
FROM "Customers" AS "c"
-- test: Collection_select_nav_prop_count
-- statement
SELECT (
    SELECT COUNT(*)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID") AS "Count"
FROM "Customers" AS "c"
-- test: Collection_select_nav_prop_first_or_default
-- statement
SELECT "o1"."OrderID", "o1"."CustomerID", "o1"."EmployeeID", "o1"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN (
    SELECT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
    FROM (
        SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", ROW_NUMBER() OVER(PARTITION BY "o"."CustomerID" ORDER BY "o"."OrderID") AS "row"
        FROM "Orders" AS "o"
    ) AS "o0"
    WHERE "o0"."row" <= 1
) AS "o1" ON "c"."CustomerID" = "o1"."CustomerID"
ORDER BY "c"."CustomerID"
-- test: Collection_select_nav_prop_first_or_default_then_nav_prop
-- statement
@orderIds1='10643'
@orderIds2='10692'
@orderIds3='10702'
@orderIds4='10835'
@orderIds5='10952'
@orderIds6='11011'
@orderIds7='11011'
@orderIds8='11011'
@orderIds9='11011'
@orderIds10='11011'

SELECT "s0"."CustomerID", "s0"."Address", "s0"."City", "s0"."CompanyName", "s0"."ContactName", "s0"."ContactTitle", "s0"."Country", "s0"."Fax", "s0"."Phone", "s0"."PostalCode", "s0"."Region"
FROM "Customers" AS "c"
LEFT JOIN (
    SELECT "s"."CustomerID", "s"."Address", "s"."City", "s"."CompanyName", "s"."ContactName", "s"."ContactTitle", "s"."Country", "s"."Fax", "s"."Phone", "s"."PostalCode", "s"."Region", "s"."CustomerID0"
    FROM (
        SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region", "o"."CustomerID" AS "CustomerID0", ROW_NUMBER() OVER(PARTITION BY "o"."CustomerID" ORDER BY "o"."OrderID", "c0"."CustomerID") AS "row"
        FROM "Orders" AS "o"
        LEFT JOIN "Customers" AS "c0" ON "o"."CustomerID" = "c0"."CustomerID"
        WHERE "o"."OrderID" IN (@orderIds1, @orderIds2, @orderIds3, @orderIds4, @orderIds5, @orderIds6, @orderIds7, @orderIds8, @orderIds9, @orderIds10)
    ) AS "s"
    WHERE "s"."row" <= 1
) AS "s0" ON "c"."CustomerID" = "s0"."CustomerID0"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."CustomerID"
-- test: Collection_select_nav_prop_first_or_default_then_nav_prop_nested
-- statement
SELECT (
    SELECT "c0"."City"
    FROM "Orders" AS "o"
    LEFT JOIN "Customers" AS "c0" ON "o"."CustomerID" = "c0"."CustomerID"
    WHERE "o"."CustomerID" = 'ALFKI'
    FETCH FIRST 1 ROWS ONLY)
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
-- test: Collection_select_nav_prop_first_or_default_then_nav_prop_nested_using_property_method
-- statement
SELECT (
    SELECT "c0"."City"
    FROM "Orders" AS "o"
    LEFT JOIN "Customers" AS "c0" ON "o"."CustomerID" = "c0"."CustomerID"
    WHERE "o"."CustomerID" = 'ALFKI'
    FETCH FIRST 1 ROWS ONLY)
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
-- test: Collection_select_nav_prop_first_or_default_then_nav_prop_nested_with_orderby
-- statement
SELECT (
    SELECT "c0"."City"
    FROM "Orders" AS "o"
    LEFT JOIN "Customers" AS "c0" ON "o"."CustomerID" = "c0"."CustomerID"
    WHERE "o"."CustomerID" = 'ALFKI'
    ORDER BY "o"."CustomerID"
    FETCH FIRST 1 ROWS ONLY)
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
-- test: Collection_select_nav_prop_long_count
-- statement
SELECT (
    SELECT COUNT(*)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID") AS "C"
FROM "Customers" AS "c"
-- test: Collection_select_nav_prop_predicate
-- statement
SELECT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
FROM "Customers" AS "c"
-- test: Collection_select_nav_prop_single_or_default_then_nav_prop_nested
-- statement
SELECT (
    SELECT "c0"."City"
    FROM "Orders" AS "o"
    LEFT JOIN "Customers" AS "c0" ON "o"."CustomerID" = "c0"."CustomerID"
    WHERE "o"."OrderID" = 10643
    FETCH FIRST 1 ROWS ONLY)
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
-- test: Collection_select_nav_prop_sum
-- statement
SELECT (
    SELECT COALESCE(SUM("o"."OrderID"), 0)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID") AS "Sum"
FROM "Customers" AS "c"
-- test: Collection_select_nav_prop_sum_plus_one
-- statement
SELECT (
    SELECT COALESCE(SUM("o"."OrderID"), 0)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID") + 1 AS "Sum"
FROM "Customers" AS "c"
-- test: Collection_where_nav_prop_all
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE NOT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND ("o"."CustomerID" <> 'ALFKI' OR "o"."CustomerID" IS NULL))
-- test: Collection_where_nav_prop_all_client
-- test: Collection_where_nav_prop_any
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
-- test: Collection_where_nav_prop_any_predicate
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND "o"."OrderID" > 0)
-- test: Collection_where_nav_prop_count
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE (
    SELECT COUNT(*)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID") > 5
-- test: Collection_where_nav_prop_count_reverse
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE 5 < (
    SELECT COUNT(*)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
-- test: Collection_where_nav_prop_sum
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE (
    SELECT COALESCE(SUM("o"."OrderID"), 0)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID") > 1000
-- test: GroupJoin_with_complex_subquery_and_LOJ_gets_flattened
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
LEFT JOIN (
    SELECT "c0"."CustomerID" AS "CustomerID0"
    FROM "Order Details" AS "o"
    INNER JOIN "Orders" AS "o0" ON "o"."OrderID" = 10260
    INNER JOIN "Customers" AS "c0" ON "o0"."CustomerID" = "c0"."CustomerID"
) AS "s" ON "c"."CustomerID" = "s"."CustomerID0"
-- test: GroupJoin_with_complex_subquery_and_LOJ_gets_flattened2
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
LEFT JOIN (
    SELECT "c0"."CustomerID" AS "CustomerID0"
    FROM "Order Details" AS "o"
    INNER JOIN "Orders" AS "o0" ON "o"."OrderID" = 10260
    INNER JOIN "Customers" AS "c0" ON "o0"."CustomerID" = "c0"."CustomerID"
) AS "s" ON "c"."CustomerID" = "s"."CustomerID0"
-- test: Include_with_multiple_optional_navigations
-- statement
SELECT "o"."OrderID", "o"."ProductID", "o"."Discount", "o"."Quantity", "o"."UnitPrice", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate", "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Order Details" AS "o"
INNER JOIN "Orders" AS "o0" ON "o"."OrderID" = "o0"."OrderID"
LEFT JOIN "Customers" AS "c" ON "o0"."CustomerID" = "c"."CustomerID"
WHERE "c"."City" = 'London'
-- test: Join_with_nav_in_orderby_in_subquery_when_client_eval
-- test: Join_with_nav_in_predicate_in_subquery_when_client_eval
-- test: Join_with_nav_projected_in_subquery_when_client_eval
-- test: Multiple_include_with_multiple_optional_navigations
-- statement
SELECT "o"."OrderID", "o"."ProductID", "o"."Discount", "o"."Quantity", "o"."UnitPrice", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate", "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Order Details" AS "o"
INNER JOIN "Orders" AS "o0" ON "o"."OrderID" = "o0"."OrderID"
LEFT JOIN "Customers" AS "c" ON "o0"."CustomerID" = "c"."CustomerID"
INNER JOIN "Products" AS "p" ON "o"."ProductID" = "p"."ProductID"
WHERE "c"."City" = 'London'
-- test: Navigation_fk_based_inside_contains
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: Navigation_from_join_clause_inside_contains
-- statement
SELECT "o"."OrderID", "o"."ProductID", "o"."Discount", "o"."Quantity", "o"."UnitPrice"
FROM "Order Details" AS "o"
INNER JOIN "Orders" AS "o0" ON "o"."OrderID" = "o0"."OrderID"
LEFT JOIN "Customers" AS "c" ON "o0"."CustomerID" = "c"."CustomerID"
WHERE "c"."Country" IN ('USA', 'Redania')
-- test: Navigation_in_subquery_referencing_outer_query
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
WHERE (
    SELECT COUNT(*)
    FROM "Order Details" AS "o0"
    INNER JOIN "Orders" AS "o1" ON "o0"."OrderID" = "o1"."OrderID"
    LEFT JOIN "Customers" AS "c0" ON "o1"."CustomerID" = "c0"."CustomerID"
    WHERE "c"."Country" = "c0"."Country" OR ("c"."Country" IS NULL AND "c0"."Country" IS NULL)) > 0 AND "o"."OrderID" IN (10643, 10692)
-- test: Navigation_in_subquery_referencing_outer_query_with_client_side_result_operator_and_count
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
WHERE "o"."OrderID" IN (10643, 10692) AND (
    SELECT COUNT(*)
    FROM (
        SELECT DISTINCT "o0"."OrderID", "o0"."ProductID", "o0"."Discount", "o0"."Quantity", "o0"."UnitPrice"
        FROM "Order Details" AS "o0"
        INNER JOIN "Orders" AS "o1" ON "o0"."OrderID" = "o1"."OrderID"
        LEFT JOIN "Customers" AS "c0" ON "o1"."CustomerID" = "c0"."CustomerID"
        WHERE "c"."Country" = "c0"."Country" OR ("c"."Country" IS NULL AND "c0"."Country" IS NULL)
    ) AS "s") > 0
-- test: Navigation_inside_contains
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
WHERE "c"."City" IN ('Novigrad', 'Seattle')
-- test: Navigation_inside_contains_nested
-- statement
SELECT "o"."OrderID", "o"."ProductID", "o"."Discount", "o"."Quantity", "o"."UnitPrice"
FROM "Order Details" AS "o"
INNER JOIN "Orders" AS "o0" ON "o"."OrderID" = "o0"."OrderID"
LEFT JOIN "Customers" AS "c" ON "o0"."CustomerID" = "c"."CustomerID"
WHERE "c"."City" IN ('Novigrad', 'Seattle')
-- test: Navigation_with_collection_with_nullable_type_key
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
WHERE (
    SELECT COUNT(*)
    FROM "Orders" AS "o0"
    WHERE "c"."CustomerID" IS NOT NULL AND "c"."CustomerID" = "o0"."CustomerID" AND "o0"."OrderID" > 10260) > 30
-- test: Project_single_entity_value_subquery_works
-- statement
SELECT "c"."CustomerID", "o1"."OrderID", "o1"."CustomerID", "o1"."EmployeeID", "o1"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN (
    SELECT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
    FROM (
        SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", ROW_NUMBER() OVER(PARTITION BY "o"."CustomerID" ORDER BY "o"."OrderID") AS "row"
        FROM "Orders" AS "o"
    ) AS "o0"
    WHERE "o0"."row" <= 1
) AS "o1" ON "c"."CustomerID" = "o1"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."CustomerID"
-- test: Project_single_scalar_value_subquery_in_query_with_optional_navigation_works
-- statement
@p='3'

SELECT "o0"."OrderID", COALESCE((
    SELECT "o1"."OrderID"
    FROM "Order Details" AS "o1"
    WHERE "o0"."OrderID" = "o1"."OrderID"
    ORDER BY "o1"."OrderID", "o1"."ProductID"
    FETCH FIRST 1 ROWS ONLY), 0) AS "OrderDetail", "c"."City"
FROM (
    SELECT "o"."OrderID", "o"."CustomerID"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    FETCH FIRST @p ROWS ONLY
) AS "o0"
LEFT JOIN "Customers" AS "c" ON "o0"."CustomerID" = "c"."CustomerID"
ORDER BY "o0"."OrderID"
-- test: Project_single_scalar_value_subquery_is_properly_inlined
-- statement
SELECT "c"."CustomerID", (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY) AS "OrderId"
FROM "Customers" AS "c"
-- test: Select_Navigation
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
-- test: Select_Navigations
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
-- test: Select_Navigations_Where_Navigations
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
WHERE "c"."City" = 'Seattle' AND ("c"."Phone" <> '555 555 5555' OR "c"."Phone" IS NULL)
-- test: Select_Singleton_Navigation_With_Member_Access
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
WHERE "c"."City" = 'Seattle' AND ("c"."Phone" <> '555 555 5555' OR "c"."Phone" IS NULL)
-- test: Select_Where_Navigation
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
WHERE "c"."City" = 'Seattle'
-- test: Select_Where_Navigation_Client
-- test: Select_Where_Navigation_Contains
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
WHERE POSITION('Sea' IN "c"."City") > 0
-- test: Select_Where_Navigation_Deep
-- statement
@p='1'

SELECT "o"."OrderID", "o"."ProductID", "o"."Discount", "o"."Quantity", "o"."UnitPrice"
FROM "Order Details" AS "o"
INNER JOIN "Orders" AS "o0" ON "o"."OrderID" = "o0"."OrderID"
LEFT JOIN "Customers" AS "c" ON "o0"."CustomerID" = "c"."CustomerID"
WHERE "c"."City" = 'Seattle'
ORDER BY "o"."OrderID", "o"."ProductID"
FETCH FIRST @p ROWS ONLY
-- test: Select_Where_Navigation_Equals_Navigation
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Orders" AS "o"
CROSS JOIN "Orders" AS "o0"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
LEFT JOIN "Customers" AS "c0" ON "o0"."CustomerID" = "c0"."CustomerID"
WHERE STARTS_WITH("o"."CustomerID", 'A') AND STARTS_WITH("o0"."CustomerID", 'A') AND ("c"."CustomerID" = "c0"."CustomerID" OR ("c"."CustomerID" IS NULL AND "c0"."CustomerID" IS NULL))
-- test: Select_Where_Navigation_Included
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
WHERE "c"."City" = 'Seattle'
-- test: Select_Where_Navigation_Multiple_Access
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
WHERE "c"."City" = 'Seattle' AND ("c"."Phone" <> '555 555 5555' OR "c"."Phone" IS NULL)
-- test: Select_Where_Navigation_Null
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
LEFT JOIN "Employees" AS "e0" ON "e"."ReportsTo" = "e0"."EmployeeID"
WHERE "e0"."EmployeeID" IS NULL
-- test: Select_Where_Navigation_Null_Deep
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
LEFT JOIN "Employees" AS "e0" ON "e"."ReportsTo" = "e0"."EmployeeID"
LEFT JOIN "Employees" AS "e1" ON "e0"."ReportsTo" = "e1"."EmployeeID"
WHERE "e1"."EmployeeID" IS NULL
-- test: Select_Where_Navigation_Null_Reverse
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
LEFT JOIN "Employees" AS "e0" ON "e"."ReportsTo" = "e0"."EmployeeID"
WHERE "e0"."EmployeeID" IS NULL
-- test: Select_Where_Navigation_Scalar_Equals_Navigation_Scalar
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", "o1"."OrderID", "o1"."CustomerID", "o1"."EmployeeID", "o1"."OrderDate"
FROM "Orders" AS "o"
CROSS JOIN (
    SELECT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
    FROM "Orders" AS "o0"
    WHERE "o0"."OrderID" < 10400
) AS "o1"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
LEFT JOIN "Customers" AS "c0" ON "o1"."CustomerID" = "c0"."CustomerID"
WHERE "o"."OrderID" < 10300 AND ("c"."City" = "c0"."City" OR ("c"."City" IS NULL AND "c0"."City" IS NULL))
-- test: Select_Where_Navigation_Scalar_Equals_Navigation_Scalar_Projected
-- statement
SELECT "o"."CustomerID", "o1"."CustomerID" AS "C2"
FROM "Orders" AS "o"
CROSS JOIN (
    SELECT "o0"."CustomerID"
    FROM "Orders" AS "o0"
    WHERE "o0"."OrderID" < 10400
) AS "o1"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
LEFT JOIN "Customers" AS "c0" ON "o1"."CustomerID" = "c0"."CustomerID"
WHERE "o"."OrderID" < 10300 AND ("c"."City" = "c0"."City" OR ("c"."City" IS NULL AND "c0"."City" IS NULL))
-- test: Select_collection_FirstOrDefault_project_anonymous_type
-- statement
@p='2'

SELECT "o1"."CustomerID", "o1"."OrderID", "o1"."c"
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    WHERE STARTS_WITH("c"."CustomerID", 'F')
    ORDER BY "c"."CustomerID"
    FETCH FIRST @p ROWS ONLY
) AS "c0"
LEFT JOIN (
    SELECT "o0"."CustomerID", "o0"."OrderID", "o0"."c"
    FROM (
        SELECT "o"."CustomerID", "o"."OrderID", 1 AS "c", ROW_NUMBER() OVER(PARTITION BY "o"."CustomerID" ORDER BY "o"."OrderID") AS "row"
        FROM "Orders" AS "o"
    ) AS "o0"
    WHERE "o0"."row" <= 1
) AS "o1" ON "c0"."CustomerID" = "o1"."CustomerID"
ORDER BY "c0"."CustomerID"
-- test: Select_collection_FirstOrDefault_project_anonymous_type_client_eval
-- statement
@p='2'

SELECT "o1"."CustomerID", "o1"."OrderID", "o1"."c"
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    WHERE STARTS_WITH("c"."CustomerID", 'F')
    ORDER BY "c"."CustomerID"
    FETCH FIRST @p ROWS ONLY
) AS "c0"
LEFT JOIN (
    SELECT "o0"."CustomerID", "o0"."OrderID", "o0"."c"
    FROM (
        SELECT "o"."CustomerID", "o"."OrderID", 1 AS "c", ROW_NUMBER() OVER(PARTITION BY "o"."CustomerID" ORDER BY "o"."OrderID") AS "row"
        FROM "Orders" AS "o"
    ) AS "o0"
    WHERE "o0"."row" <= 1
) AS "o1" ON "c0"."CustomerID" = "o1"."CustomerID"
ORDER BY "c0"."CustomerID"
-- test: Select_collection_FirstOrDefault_project_entity
-- statement
@p='2'

SELECT "o1"."OrderID", "o1"."CustomerID", "o1"."EmployeeID", "o1"."OrderDate"
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    ORDER BY "c"."CustomerID"
    FETCH FIRST @p ROWS ONLY
) AS "c0"
LEFT JOIN (
    SELECT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
    FROM (
        SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", ROW_NUMBER() OVER(PARTITION BY "o"."CustomerID" ORDER BY "o"."OrderID") AS "row"
        FROM "Orders" AS "o"
    ) AS "o0"
    WHERE "o0"."row" <= 1
) AS "o1" ON "c0"."CustomerID" = "o1"."CustomerID"
ORDER BY "c0"."CustomerID"
-- test: Select_collection_FirstOrDefault_project_single_column1
-- statement
@p='2'

SELECT (
    SELECT "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY)
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
FETCH FIRST @p ROWS ONLY
-- test: Select_collection_FirstOrDefault_project_single_column2
-- statement
@p='2'

SELECT (
    SELECT "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY)
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
FETCH FIRST @p ROWS ONLY
-- test: Select_collection_navigation_multi_part
-- statement
SELECT "o"."OrderID", "c"."CustomerID", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
LEFT JOIN "Orders" AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE "o"."CustomerID" = 'ALFKI'
ORDER BY "o"."OrderID", "c"."CustomerID"
-- test: Select_collection_navigation_multi_part2
-- statement
SELECT "o"."OrderID", "o"."ProductID", "o0"."OrderID", "c"."CustomerID", "o1"."OrderID", "o1"."CustomerID", "o1"."EmployeeID", "o1"."OrderDate"
FROM "Order Details" AS "o"
INNER JOIN "Orders" AS "o0" ON "o"."OrderID" = "o0"."OrderID"
LEFT JOIN "Customers" AS "c" ON "o0"."CustomerID" = "c"."CustomerID"
LEFT JOIN "Orders" AS "o1" ON "c"."CustomerID" = "o1"."CustomerID"
WHERE "o0"."CustomerID" IN ('ALFKI', 'ANTON')
ORDER BY "o"."OrderID", "o"."ProductID", "o0"."OrderID", "c"."CustomerID"
-- test: Select_collection_navigation_simple
-- statement
SELECT "c"."CustomerID", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."CustomerID"
-- test: Select_collection_navigation_simple2
-- statement
SELECT "c"."CustomerID", (
    SELECT COUNT(*)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID") AS "Count"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."CustomerID"
-- test: Select_collection_navigation_simple_followed_by_ordering_by_scalar
-- statement
SELECT "c"."CustomerID", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."CustomerID"
-- test: Select_count_plus_sum
-- statement
SELECT (
    SELECT COALESCE(SUM(CAST("o0"."Quantity" AS INTEGER)), 0)
    FROM "Order Details" AS "o0"
    WHERE "o"."OrderID" = "o0"."OrderID") + (
    SELECT COUNT(*)
    FROM "Order Details" AS "o1"
    WHERE "o"."OrderID" = "o1"."OrderID") AS "Total"
FROM "Orders" AS "o"
-- test: Select_multiple_complex_projections
-- statement
SELECT (
    SELECT COUNT(*)
    FROM "Order Details" AS "o0"
    WHERE "o"."OrderID" = "o0"."OrderID") AS "collection1", "o"."OrderDate" AS "scalar1", EXISTS (
    SELECT 1
    FROM "Order Details" AS "o1"
    WHERE "o"."OrderID" = "o1"."OrderID" AND "o1"."UnitPrice" > 10.0) AS "any", CASE
    WHEN "o"."CustomerID" = 'ALFKI' THEN '50'
    ELSE '10'
END AS "conditional", "o"."OrderID" AS "scalar2", NOT EXISTS (
    SELECT 1
    FROM "Order Details" AS "o2"
    WHERE "o"."OrderID" = "o2"."OrderID" AND "o2"."OrderID" <> 42) AS "all", (
    SELECT COUNT(*)
    FROM "Order Details" AS "o3"
    WHERE "o"."OrderID" = "o3"."OrderID") AS "collection2"
FROM "Orders" AS "o"
WHERE STARTS_WITH("o"."CustomerID", 'A')
-- test: Singleton_Navigation_With_Member_Access
-- statement
SELECT "c"."City" AS "B"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
WHERE "c"."City" = 'Seattle' AND ("c"."Phone" <> '555 555 5555' OR "c"."Phone" IS NULL)
-- test: Skip_Select_Navigation
-- statement
@p='20'

SELECT "o1"."OrderID", "o1"."CustomerID", "o1"."EmployeeID", "o1"."OrderDate"
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    ORDER BY "c"."CustomerID"
    OFFSET @p ROWS
) AS "c0"
LEFT JOIN (
    SELECT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
    FROM (
        SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", ROW_NUMBER() OVER(PARTITION BY "o"."CustomerID" ORDER BY "o"."OrderID") AS "row"
        FROM "Orders" AS "o"
    ) AS "o0"
    WHERE "o0"."row" <= 1
) AS "o1" ON "c0"."CustomerID" = "o1"."CustomerID"
ORDER BY "c0"."CustomerID"
-- test: Take_Select_Navigation
-- statement
@p='2'

SELECT "o1"."OrderID", "o1"."CustomerID", "o1"."EmployeeID", "o1"."OrderDate"
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    ORDER BY "c"."CustomerID"
    FETCH FIRST @p ROWS ONLY
) AS "c0"
LEFT JOIN (
    SELECT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
    FROM (
        SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", ROW_NUMBER() OVER(PARTITION BY "o"."CustomerID" ORDER BY "o"."OrderID") AS "row"
        FROM "Orders" AS "o"
    ) AS "o0"
    WHERE "o0"."row" <= 1
) AS "o1" ON "c0"."CustomerID" = "o1"."CustomerID"
ORDER BY "c0"."CustomerID"
-- test: Where_subquery_on_navigation
-- test: Where_subquery_on_navigation2
-- test: Where_subquery_on_navigation_client_eval
