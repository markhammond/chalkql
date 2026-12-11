-- test: Client_Join_select_many
-- test: Condition_on_entity_with_include
-- statement
SELECT CASE
    WHEN "o"."OrderID" IS NOT NULL THEN "o"."OrderID"
    ELSE -1
END AS "a"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'F')
-- test: Distinct_SelectMany_correlated_subquery_take
-- statement
SELECT "c3"."CustomerID", "c3"."Address", "c3"."City", "c3"."CompanyName", "c3"."ContactName", "c3"."ContactTitle", "c3"."Country", "c3"."Fax", "c3"."Phone", "c3"."PostalCode", "c3"."Region"
FROM (
    SELECT DISTINCT "c"."CustomerID"
    FROM "Customers" AS "c"
) AS "c2"
INNER JOIN (
    SELECT "c1"."CustomerID", "c1"."Address", "c1"."City", "c1"."CompanyName", "c1"."ContactName", "c1"."ContactTitle", "c1"."Country", "c1"."Fax", "c1"."Phone", "c1"."PostalCode", "c1"."Region"
    FROM (
        SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region", ROW_NUMBER() OVER(PARTITION BY "c0"."CustomerID" ORDER BY "c0"."CustomerID" || COALESCE("c0"."City", '')) AS "row"
        FROM "Customers" AS "c0"
    ) AS "c1"
    WHERE "c1"."row" <= 2
) AS "c3" ON "c2"."CustomerID" = "c3"."CustomerID"
-- test: Distinct_SelectMany_correlated_subquery_take_2
-- statement
SELECT "c3"."CustomerID", "c3"."Address", "c3"."City", "c3"."CompanyName", "c3"."ContactName", "c3"."ContactTitle", "c3"."Country", "c3"."Fax", "c3"."Phone", "c3"."PostalCode", "c3"."Region"
FROM (
    SELECT DISTINCT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
) AS "c2"
INNER JOIN (
    SELECT "c1"."CustomerID", "c1"."Address", "c1"."City", "c1"."CompanyName", "c1"."ContactName", "c1"."ContactTitle", "c1"."Country", "c1"."Fax", "c1"."Phone", "c1"."PostalCode", "c1"."Region"
    FROM (
        SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region", ROW_NUMBER() OVER(PARTITION BY "c0"."CustomerID" ORDER BY "c0"."CustomerID" || COALESCE("c0"."City", '')) AS "row"
        FROM "Customers" AS "c0"
    ) AS "c1"
    WHERE "c1"."row" <= 2
) AS "c3" ON "c2"."CustomerID" = "c3"."CustomerID"
-- test: GroupJoin_DefaultIfEmpty
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'F')
-- test: GroupJoin_DefaultIfEmpty2
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Employees" AS "e"
LEFT JOIN (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    WHERE STARTS_WITH("o"."CustomerID", 'F')
) AS "o0" ON "e"."EmployeeID" = "o0"."EmployeeID"
-- test: GroupJoin_DefaultIfEmpty3
-- statement
@p='1'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    ORDER BY "c"."CustomerID"
    FETCH FIRST @p ROWS ONLY
) AS "c0"
LEFT JOIN "Orders" AS "o" ON "c0"."CustomerID" = "o"."CustomerID"
ORDER BY "c0"."CustomerID"
-- test: GroupJoin_DefaultIfEmpty_Project
-- statement
SELECT "o"."OrderID"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
-- test: GroupJoin_DefaultIfEmpty_Where
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE "o"."OrderID" IS NOT NULL AND "o"."CustomerID" = 'ALFKI'
-- test: GroupJoin_DefaultIfEmpty_multiple
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
LEFT JOIN "Orders" AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'F')
-- test: GroupJoin_SelectMany_subquery_with_filter
-- statement
SELECT "c"."ContactName", "o0"."OrderID"
FROM "Customers" AS "c"
INNER JOIN (
    SELECT "o"."OrderID", "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" > 5
) AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
-- test: GroupJoin_SelectMany_subquery_with_filter_and_DefaultIfEmpty
-- statement
SELECT "c"."ContactName", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" > 5
) AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'F')
-- test: GroupJoin_SelectMany_subquery_with_filter_orderby
-- statement
SELECT "c"."ContactName", "o0"."OrderID"
FROM "Customers" AS "c"
INNER JOIN (
    SELECT "o"."OrderID", "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" > 5
) AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
-- test: GroupJoin_SelectMany_subquery_with_filter_orderby_and_DefaultIfEmpty
-- statement
SELECT "c"."ContactName", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" > 5
) AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'F')
-- test: GroupJoin_Subquery_with_Take_Then_SelectMany_Where
-- statement
@p='100'

SELECT "c"."CustomerID", "o1"."OrderID"
FROM "Customers" AS "c"
INNER JOIN (
    SELECT "o0"."OrderID", "o0"."CustomerID"
    FROM (
        SELECT "o"."OrderID", "o"."CustomerID"
        FROM "Orders" AS "o"
        ORDER BY "o"."OrderID"
        FETCH FIRST @p ROWS ONLY
    ) AS "o0"
    WHERE STARTS_WITH("o0"."CustomerID", 'A')
) AS "o1" ON "c"."CustomerID" = "o1"."CustomerID"
-- test: GroupJoin_Where
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE "o"."CustomerID" = 'ALFKI'
-- test: GroupJoin_Where_OrderBy
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE "o"."CustomerID" = 'ALFKI' OR "c"."CustomerID" = 'ANATR'
ORDER BY "c"."City"
-- test: GroupJoin_aggregate_anonymous_key_selectors
-- statement
SELECT "c"."CustomerID", (
    SELECT COALESCE(SUM(CHAR_LENGTH("o"."CustomerID")), 0)
    FROM "Orders" AS "o"
    WHERE "c"."City" IS NOT NULL AND "c"."CustomerID" = "o"."CustomerID" AND "c"."City" = 'London') AS "Sum"
FROM "Customers" AS "c"
-- test: GroupJoin_aggregate_anonymous_key_selectors2
-- statement
SELECT "c"."CustomerID", (
    SELECT COALESCE(SUM(CHAR_LENGTH("o"."CustomerID")), 0)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND 1996 = CAST(EXTRACT(YEAR FROM "o"."OrderDate") AS INTEGER)) AS "Sum"
FROM "Customers" AS "c"
-- test: GroupJoin_aggregate_anonymous_key_selectors_one_argument
-- statement
SELECT "c"."CustomerID", (
    SELECT COALESCE(SUM(CHAR_LENGTH("o"."CustomerID")), 0)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID") AS "Sum"
FROM "Customers" AS "c"
-- test: GroupJoin_as_final_operator
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'F')
ORDER BY "c"."CustomerID"
-- test: GroupJoin_customers_employees_shadow
-- statement
SELECT "e"."Title", "e"."EmployeeID" AS "Id"
FROM "Customers" AS "c"
INNER JOIN "Employees" AS "e" ON "c"."City" = "e"."City"
-- test: GroupJoin_customers_employees_subquery_shadow
-- statement
SELECT "e"."Title", "e"."EmployeeID" AS "Id"
FROM "Customers" AS "c"
INNER JOIN "Employees" AS "e" ON "c"."City" = "e"."City"
-- test: GroupJoin_customers_employees_subquery_shadow_take
-- statement
@p='5'

SELECT "e0"."Title", "e0"."EmployeeID" AS "Id"
FROM "Customers" AS "c"
INNER JOIN (
    SELECT "e"."EmployeeID", "e"."City", "e"."Title"
    FROM "Employees" AS "e"
    ORDER BY "e"."City"
    FETCH FIRST @p ROWS ONLY
) AS "e0" ON "c"."City" = "e0"."City"
-- test: GroupJoin_projection
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'F')
-- test: GroupJoin_simple
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'F')
-- test: GroupJoin_simple2
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
-- test: GroupJoin_simple3
-- statement
SELECT "o"."OrderID"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
-- test: GroupJoin_simple_ordering
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'F')
ORDER BY "c"."City"
-- test: GroupJoin_simple_subquery
-- statement
@p='4'

SELECT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Customers" AS "c"
INNER JOIN (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    FETCH FIRST @p ROWS ONLY
) AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
-- test: GroupJoin_subquery_projection_outer_mixed
-- statement
SELECT "c"."CustomerID" AS "A", "o0"."CustomerID" AS "B", "o1"."CustomerID" AS "C"
FROM "Customers" AS "c"
CROSS JOIN (
    SELECT "o"."CustomerID"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY
) AS "o0"
INNER JOIN "Orders" AS "o1" ON "c"."CustomerID" = "o1"."CustomerID"
-- test: Inner_join_with_tautology_predicate_converts_to_cross_join
-- statement
@p='10'

SELECT "c0"."CustomerID", "o0"."OrderID"
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    ORDER BY "c"."CustomerID"
    FETCH FIRST @p ROWS ONLY
) AS "c0"
CROSS JOIN (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    FETCH FIRST @p ROWS ONLY
) AS "o0"
ORDER BY "c0"."CustomerID"
-- test: Join_GroupJoin_DefaultIfEmpty_Where
-- statement
SELECT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
LEFT JOIN "Orders" AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE "o0"."OrderID" IS NOT NULL AND "o0"."CustomerID" = 'ALFKI'
-- test: Join_complex_condition
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
CROSS JOIN (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" < 10250
) AS "o0"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: Join_composite_key
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'F')
-- test: Join_customers_orders_entities
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'F')
-- test: Join_customers_orders_entities_same_entity_twice
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
-- test: Join_customers_orders_projection
-- statement
SELECT "c"."ContactName", "o"."OrderID"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
-- test: Join_customers_orders_select
-- statement
SELECT "c"."ContactName", "o"."OrderID"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
-- test: Join_customers_orders_with_subquery
-- statement
SELECT "c"."ContactName", "o"."OrderID"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE "o"."CustomerID" = 'ALFKI'
-- test: Join_customers_orders_with_subquery_anonymous_property_method
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE "o"."CustomerID" = 'ALFKI'
-- test: Join_customers_orders_with_subquery_anonymous_property_method_with_take
-- statement
@p='5'

SELECT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Customers" AS "c"
INNER JOIN (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    FETCH FIRST @p ROWS ONLY
) AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE "o0"."CustomerID" = 'HANAR'
-- test: Join_customers_orders_with_subquery_predicate
-- statement
SELECT "c"."ContactName", "o0"."OrderID"
FROM "Customers" AS "c"
INNER JOIN (
    SELECT "o"."OrderID", "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" > 0
) AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE "o0"."CustomerID" = 'ALFKI'
-- test: Join_customers_orders_with_subquery_predicate_with_take
-- statement
@p='5'

SELECT "c"."ContactName", "o0"."OrderID"
FROM "Customers" AS "c"
INNER JOIN (
    SELECT "o"."OrderID", "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" > 0
    ORDER BY "o"."OrderID"
    FETCH FIRST @p ROWS ONLY
) AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE "o0"."CustomerID" = 'HANAR'
-- test: Join_customers_orders_with_subquery_with_take
-- statement
@p='5'

SELECT "c"."ContactName", "o0"."OrderID"
FROM "Customers" AS "c"
INNER JOIN (
    SELECT "o"."OrderID", "o"."CustomerID"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    FETCH FIRST @p ROWS ONLY
) AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE "o0"."CustomerID" = 'HANAR'
-- test: Join_local_collection_int_closure_is_cached_correctly
-- statement
@p1='1'
@p2='2'

SELECT "e"."EmployeeID"
FROM "Employees" AS "e"
INNER JOIN (SELECT @p1 AS "Value" UNION ALL VALUES (@p2)) AS "p" ON "e"."EmployeeID" = "p"."Value"
-- statement
@p1='3'

SELECT "e"."EmployeeID"
FROM "Employees" AS "e"
INNER JOIN (SELECT @p1 AS "Value") AS "p" ON "e"."EmployeeID" = "p"."Value"
-- test: Join_same_collection_force_alias_uniquefication
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Orders" AS "o"
INNER JOIN "Orders" AS "o0" ON "o"."CustomerID" = "o0"."CustomerID"
WHERE STARTS_WITH("o"."CustomerID", 'F')
-- test: Join_same_collection_multiple
-- statement
SELECT "c1"."CustomerID", "c1"."Address", "c1"."City", "c1"."CompanyName", "c1"."ContactName", "c1"."ContactTitle", "c1"."Country", "c1"."Fax", "c1"."Phone", "c1"."PostalCode", "c1"."Region"
FROM "Customers" AS "c"
INNER JOIN "Customers" AS "c0" ON "c"."CustomerID" = "c0"."CustomerID"
INNER JOIN "Customers" AS "c1" ON "c"."CustomerID" = "c1"."CustomerID"
-- test: Join_select_many
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
CROSS JOIN "Employees" AS "e"
WHERE STARTS_WITH("c"."CustomerID", 'F')
-- test: LeftJoin
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
-- test: Left_join_with_tautology_predicate_doesnt_convert_to_cross_join
-- statement
@p='10'

SELECT "c0"."CustomerID", "o0"."OrderID"
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    ORDER BY "c"."CustomerID"
    FETCH FIRST @p ROWS ONLY
) AS "c0"
LEFT JOIN (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    FETCH FIRST @p ROWS ONLY
) AS "o0" ON TRUE
ORDER BY "c0"."CustomerID"
-- test: RightJoin
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
RIGHT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
-- test: SelectMany_correlated_subquery_take
-- statement
SELECT "c2"."CustomerID", "c2"."Address", "c2"."City", "c2"."CompanyName", "c2"."ContactName", "c2"."ContactTitle", "c2"."Country", "c2"."Fax", "c2"."Phone", "c2"."PostalCode", "c2"."Region"
FROM "Customers" AS "c"
INNER JOIN (
    SELECT "c1"."CustomerID", "c1"."Address", "c1"."City", "c1"."CompanyName", "c1"."ContactName", "c1"."ContactTitle", "c1"."Country", "c1"."Fax", "c1"."Phone", "c1"."PostalCode", "c1"."Region"
    FROM (
        SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region", ROW_NUMBER() OVER(PARTITION BY "c0"."CustomerID" ORDER BY "c0"."CustomerID" || COALESCE("c0"."City", '')) AS "row"
        FROM "Customers" AS "c0"
    ) AS "c1"
    WHERE "c1"."row" <= 2
) AS "c2" ON "c"."CustomerID" = "c2"."CustomerID"
-- test: SelectMany_with_client_eval
-- statement
SELECT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate", "o0"."ContactName"
FROM "Customers" AS "c"
CROSS JOIN LATERAL (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", "c"."ContactName"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
) AS "o0"
WHERE STARTS_WITH("c"."CustomerID", 'F')
-- test: SelectMany_with_client_eval_with_collection_shaper
-- statement
SELECT "o1"."OrderID", "o1"."CustomerID", "o1"."EmployeeID", "o1"."OrderDate", "c"."CustomerID", "o0"."OrderID", "o0"."ProductID", "o0"."Discount", "o0"."Quantity", "o0"."UnitPrice", "o1"."ContactName"
FROM "Customers" AS "c"
CROSS JOIN LATERAL (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", "c"."ContactName"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
) AS "o1"
LEFT JOIN "Order Details" AS "o0" ON "o1"."OrderID" = "o0"."OrderID"
WHERE STARTS_WITH("c"."CustomerID", 'F')
ORDER BY "c"."CustomerID", "o1"."OrderID", "o0"."OrderID"
-- test: SelectMany_with_client_eval_with_collection_shaper_ignored
-- statement
SELECT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate", "o0"."ContactName"
FROM "Customers" AS "c"
CROSS JOIN LATERAL (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", "c"."ContactName"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
) AS "o0"
WHERE STARTS_WITH("c"."CustomerID", 'F')
-- test: SelectMany_with_client_eval_with_constructor
-- statement
SELECT "c"."CustomerID", "c"."City", "s"."OrderID", "s"."ProductID", "s"."OrderID0"
FROM "Customers" AS "c"
LEFT JOIN (
    SELECT "o1"."OrderID", "o1"."ProductID", "o"."OrderID" AS "OrderID0", "o"."CustomerID"
    FROM "Orders" AS "o"
    INNER JOIN (
        SELECT "o0"."OrderID", "o0"."ProductID"
        FROM "Order Details" AS "o0"
        WHERE "o0"."OrderID" < 11000
    ) AS "o1" ON "o"."OrderID" = "o1"."OrderID"
) AS "s" ON "c"."CustomerID" = "s"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."CustomerID", "s"."OrderID0", "s"."OrderID"
-- test: SelectMany_with_selecting_outer_element
-- statement
SELECT "o0"."c"
FROM "Customers" AS "c"
CROSS JOIN LATERAL (
    SELECT "c"."CustomerID" || COALESCE("c"."City", '') AS "c"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
) AS "o0"
-- test: SelectMany_with_selecting_outer_entity
-- statement
SELECT "o0"."CustomerID", "o0"."Address", "o0"."City", "o0"."CompanyName", "o0"."ContactName", "o0"."ContactTitle", "o0"."Country", "o0"."Fax", "o0"."Phone", "o0"."PostalCode", "o0"."Region"
FROM "Customers" AS "c"
CROSS JOIN LATERAL (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
) AS "o0"
-- test: SelectMany_with_selecting_outer_entity_column_and_inner_column
-- statement
SELECT "o0"."City", "o0"."OrderDate"
FROM "Customers" AS "c"
CROSS JOIN LATERAL (
    SELECT "c"."City", "o"."OrderDate"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID"
    OFFSET 0 ROWS
) AS "o0"
ORDER BY "c"."CustomerID"
-- test: Take_SelectMany_correlated_subquery_take
-- statement
@p='2'

SELECT "c3"."CustomerID", "c3"."Address", "c3"."City", "c3"."CompanyName", "c3"."ContactName", "c3"."ContactTitle", "c3"."Country", "c3"."Fax", "c3"."Phone", "c3"."PostalCode", "c3"."Region"
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    ORDER BY "c"."CustomerID"
    FETCH FIRST @p ROWS ONLY
) AS "c2"
INNER JOIN (
    SELECT "c1"."CustomerID", "c1"."Address", "c1"."City", "c1"."CompanyName", "c1"."ContactName", "c1"."ContactTitle", "c1"."Country", "c1"."Fax", "c1"."Phone", "c1"."PostalCode", "c1"."Region"
    FROM (
        SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region", ROW_NUMBER() OVER(PARTITION BY "c0"."CustomerID" ORDER BY "c0"."CustomerID" || COALESCE("c0"."City", '')) AS "row"
        FROM "Customers" AS "c0"
    ) AS "c1"
    WHERE "c1"."row" <= 2
) AS "c3" ON "c2"."CustomerID" = "c3"."CustomerID"
ORDER BY "c2"."CustomerID"
-- test: Take_in_collection_projection_with_FirstOrDefault_on_top_level
-- statement
SELECT "c1"."CustomerID", "s"."Title", "s"."OrderID", "s"."CustomerID"
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    FETCH FIRST 1 ROWS ONLY
) AS "c1"
LEFT JOIN LATERAL (
    SELECT CASE
        WHEN "o0"."CustomerID" = "c0"."City" OR ("o0"."CustomerID" IS NULL AND "c0"."City" IS NULL) THEN 'A'
        ELSE 'B'
    END AS "Title", "o0"."OrderID", "c0"."CustomerID", "o0"."OrderDate"
    FROM (
        SELECT "o"."OrderID", "o"."CustomerID", "o"."OrderDate"
        FROM "Orders" AS "o"
        WHERE "c1"."CustomerID" = "o"."CustomerID"
        ORDER BY "o"."OrderDate"
        FETCH FIRST 1 ROWS ONLY
    ) AS "o0"
    LEFT JOIN "Customers" AS "c0" ON "o0"."CustomerID" = "c0"."CustomerID"
) AS "s" ON TRUE
ORDER BY "c1"."CustomerID", "s"."OrderDate", "s"."OrderID"
-- test: Unflattened_GroupJoin_composed
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'F') AND "c"."City" = 'Lisboa'
ORDER BY "c"."CustomerID"
-- test: Unflattened_GroupJoin_composed_2
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "c1"."CustomerID", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", "c1"."Address", "c1"."City", "c1"."CompanyName", "c1"."ContactName", "c1"."ContactTitle", "c1"."Country", "c1"."Fax", "c1"."Phone", "c1"."PostalCode", "c1"."Region"
FROM "Customers" AS "c"
INNER JOIN (
    SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM "Customers" AS "c0"
    WHERE "c0"."City" = 'Lisboa'
) AS "c1" ON "c"."CustomerID" = "c1"."CustomerID"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'F')
ORDER BY "c"."CustomerID", "c1"."CustomerID"
