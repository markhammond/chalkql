-- test: Client_eval_Union_FirstOrDefault
-- test: Collection_projection_after_set_operation
-- statement
SELECT "u"."CustomerID", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    WHERE "c"."City" = 'Seatte'
    UNION
    SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM "Customers" AS "c0"
    WHERE STARTS_WITH("c0"."CustomerID", 'F')
) AS "u"
LEFT JOIN "Orders" AS "o" ON "u"."CustomerID" = "o"."CustomerID"
ORDER BY "u"."CustomerID"
-- test: Collection_projection_after_set_operation_fails_if_distinct
-- test: Collection_projection_before_set_operation_fails
-- test: Concat
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = 'Berlin'
UNION ALL
SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM "Customers" AS "c0"
WHERE "c0"."City" = 'London'
-- test: Concat_nested
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = 'México D.F.'
UNION ALL
SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM "Customers" AS "c0"
WHERE "c0"."City" = 'Berlin'
UNION ALL
SELECT "c1"."CustomerID", "c1"."Address", "c1"."City", "c1"."CompanyName", "c1"."ContactName", "c1"."ContactTitle", "c1"."Country", "c1"."Fax", "c1"."Phone", "c1"."PostalCode", "c1"."Region"
FROM "Customers" AS "c1"
WHERE "c1"."City" = 'London'
-- test: Concat_non_entity
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE "c"."City" = 'México D.F.'
UNION ALL
SELECT "c0"."CustomerID"
FROM "Customers" AS "c0"
WHERE "c0"."ContactTitle" = 'Owner'
-- test: Concat_with_distinct_on_both_source_and_pruning
-- statement
SELECT "u"."City"
FROM (
    SELECT DISTINCT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    WHERE STARTS_WITH("c"."CustomerID", 'A')
    UNION ALL
    SELECT DISTINCT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM "Customers" AS "c0"
    WHERE STARTS_WITH("c0"."CustomerID", 'B')
) AS "u"
-- test: Concat_with_distinct_on_one_source_and_pruning
-- statement
SELECT "u"."City"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    WHERE STARTS_WITH("c"."CustomerID", 'A')
    UNION ALL
    SELECT DISTINCT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM "Customers" AS "c0"
    WHERE STARTS_WITH("c0"."CustomerID", 'B')
) AS "u"
-- test: Concat_with_one_side_being_GroupBy_aggregate
-- statement
SELECT "o"."OrderDate"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
WHERE "c"."City" = 'Seatte'
UNION
SELECT MAX("o0"."OrderDate") AS "OrderDate"
FROM "Orders" AS "o0"
GROUP BY "o0"."CustomerID"
-- test: Concat_with_pruning
-- statement
SELECT "c"."City"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
UNION ALL
SELECT "c0"."City"
FROM "Customers" AS "c0"
WHERE STARTS_WITH("c0"."CustomerID", 'B')
-- test: Except
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = 'London'
EXCEPT
SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM "Customers" AS "c0"
WHERE POSITION('Thomas' IN "c0"."ContactName") > 0
-- test: Except_nested
-- statement
(
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    WHERE "c"."ContactTitle" = 'Owner'
    EXCEPT
    SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM "Customers" AS "c0"
    WHERE "c0"."City" = 'México D.F.'
)
EXCEPT
SELECT "c1"."CustomerID", "c1"."Address", "c1"."City", "c1"."CompanyName", "c1"."ContactName", "c1"."ContactTitle", "c1"."Country", "c1"."Fax", "c1"."Phone", "c1"."PostalCode", "c1"."Region"
FROM "Customers" AS "c1"
WHERE "c1"."City" = 'Seattle'
-- test: Except_nested2
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
EXCEPT
(
    SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM "Customers" AS "c0"
    WHERE "c0"."City" = 'Seattle'
    EXCEPT
    SELECT "c1"."CustomerID", "c1"."Address", "c1"."City", "c1"."CompanyName", "c1"."ContactName", "c1"."ContactTitle", "c1"."Country", "c1"."Fax", "c1"."Phone", "c1"."PostalCode", "c1"."Region"
    FROM "Customers" AS "c1"
    WHERE "c1"."City" = 'Seattle'
)
-- test: Except_non_entity
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE "c"."ContactTitle" = 'Owner'
EXCEPT
SELECT "c0"."CustomerID"
FROM "Customers" AS "c0"
WHERE "c0"."City" = 'México D.F.'
-- test: Except_on_distinct
-- statement
SELECT "c"."CompanyName"
FROM "Customers" AS "c"
WHERE "c"."City" = 'México D.F.'
EXCEPT
SELECT "c0"."CompanyName"
FROM "Customers" AS "c0"
WHERE "c0"."ContactTitle" = 'Owner'
-- test: Except_simple_followed_by_projecting_constant
-- statement
SELECT 1
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    EXCEPT
    SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM "Customers" AS "c0"
) AS "e"
-- test: GroupBy_Select_Union
-- statement
SELECT "c"."CustomerID", COUNT(*) AS "Count"
FROM "Customers" AS "c"
WHERE "c"."City" = 'Berlin'
GROUP BY "c"."CustomerID"
UNION
SELECT "c0"."CustomerID", COUNT(*) AS "Count"
FROM "Customers" AS "c0"
WHERE "c0"."City" = 'London'
GROUP BY "c0"."CustomerID"
-- test: Include_Union
-- statement
SELECT "u"."CustomerID", "u"."Address", "u"."City", "u"."CompanyName", "u"."ContactName", "u"."ContactTitle", "u"."Country", "u"."Fax", "u"."Phone", "u"."PostalCode", "u"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    WHERE "c"."City" = 'Berlin'
    UNION
    SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM "Customers" AS "c0"
    WHERE "c0"."City" = 'London'
) AS "u"
LEFT JOIN "Orders" AS "o" ON "u"."CustomerID" = "o"."CustomerID"
ORDER BY "u"."CustomerID"
-- test: Include_Union_different_includes_throws
-- test: Include_Union_only_on_one_side_throws
-- test: Intersect
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = 'London'
INTERSECT
SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM "Customers" AS "c0"
WHERE POSITION('Thomas' IN "c0"."ContactName") > 0
-- test: Intersect_nested
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = 'México D.F.'
INTERSECT
SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM "Customers" AS "c0"
WHERE "c0"."ContactTitle" = 'Owner'
INTERSECT
SELECT "c1"."CustomerID", "c1"."Address", "c1"."City", "c1"."CompanyName", "c1"."ContactName", "c1"."ContactTitle", "c1"."Country", "c1"."Fax", "c1"."Phone", "c1"."PostalCode", "c1"."Region"
FROM "Customers" AS "c1"
WHERE "c1"."Fax" IS NOT NULL
-- test: Intersect_non_entity
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE "c"."City" = 'México D.F.'
INTERSECT
SELECT "c0"."CustomerID"
FROM "Customers" AS "c0"
WHERE "c0"."ContactTitle" = 'Owner'
-- test: Intersect_on_distinct
-- statement
SELECT "c"."CompanyName"
FROM "Customers" AS "c"
WHERE "c"."City" = 'México D.F.'
INTERSECT
SELECT "c0"."CompanyName"
FROM "Customers" AS "c0"
WHERE "c0"."ContactTitle" = 'Owner'
-- test: Nested_concat_with_distinct_in_the_middle_and_pruning
-- statement
SELECT "u"."City"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    WHERE STARTS_WITH("c"."CustomerID", 'A')
    UNION ALL
    SELECT DISTINCT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM "Customers" AS "c0"
    WHERE STARTS_WITH("c0"."CustomerID", 'B')
) AS "u"
UNION ALL
SELECT "c1"."City"
FROM "Customers" AS "c1"
WHERE STARTS_WITH("c1"."CustomerID", 'A')
-- test: Nested_concat_with_pruning
-- statement
SELECT "c"."City"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
UNION ALL
SELECT "c0"."City"
FROM "Customers" AS "c0"
WHERE STARTS_WITH("c0"."CustomerID", 'B')
UNION ALL
SELECT "c1"."City"
FROM "Customers" AS "c1"
WHERE STARTS_WITH("c1"."CustomerID", 'A')
-- test: OrderBy_Take_Union
-- statement
@p='1'

SELECT "c1"."CustomerID", "c1"."Address", "c1"."City", "c1"."CompanyName", "c1"."ContactName", "c1"."ContactTitle", "c1"."Country", "c1"."Fax", "c1"."Phone", "c1"."PostalCode", "c1"."Region"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    ORDER BY "c"."ContactName"
    FETCH FIRST @p ROWS ONLY
) AS "c1"
UNION
SELECT "c2"."CustomerID", "c2"."Address", "c2"."City", "c2"."CompanyName", "c2"."ContactName", "c2"."ContactTitle", "c2"."Country", "c2"."Fax", "c2"."Phone", "c2"."PostalCode", "c2"."Region"
FROM (
    SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM "Customers" AS "c0"
    ORDER BY "c0"."ContactName"
    FETCH FIRST @p ROWS ONLY
) AS "c2"
-- test: Select_Except_reference_projection
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
EXCEPT
SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM "Orders" AS "o0"
LEFT JOIN "Customers" AS "c0" ON "o0"."CustomerID" = "c0"."CustomerID"
WHERE "o0"."CustomerID" = 'ALFKI'
-- test: Select_Union
-- statement
SELECT "c"."Address"
FROM "Customers" AS "c"
WHERE "c"."City" = 'Berlin'
UNION
SELECT "c0"."Address"
FROM "Customers" AS "c0"
WHERE "c0"."City" = 'London'
-- test: Select_Union_unrelated
-- statement
SELECT "u"."CompanyName"
FROM (
    SELECT "c"."CompanyName"
    FROM "Customers" AS "c"
    UNION
    SELECT "p"."ProductName" AS "CompanyName"
    FROM "Products" AS "p"
) AS "u"
WHERE STARTS_WITH("u"."CompanyName", 'C')
ORDER BY "u"."CompanyName"
-- test: SubSelect_Union
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", (
    SELECT COUNT(*)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID") AS "Orders"
FROM "Customers" AS "c"
UNION
SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region", (
    SELECT COUNT(*)
    FROM "Orders" AS "o0"
    WHERE "c0"."CustomerID" = "o0"."CustomerID") AS "Orders"
FROM "Customers" AS "c0"
-- test: Union
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = 'Berlin'
UNION
SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM "Customers" AS "c0"
WHERE "c0"."City" = 'London'
-- test: Union_Include
-- statement
SELECT "u"."CustomerID", "u"."Address", "u"."City", "u"."CompanyName", "u"."ContactName", "u"."ContactTitle", "u"."Country", "u"."Fax", "u"."Phone", "u"."PostalCode", "u"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    WHERE "c"."City" = 'Berlin'
    UNION
    SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM "Customers" AS "c0"
    WHERE "c0"."City" = 'London'
) AS "u"
LEFT JOIN "Orders" AS "o" ON "u"."CustomerID" = "o"."CustomerID"
ORDER BY "u"."CustomerID"
-- test: Union_Intersect
-- statement
(
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    WHERE "c"."City" = 'Berlin'
    UNION
    SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM "Customers" AS "c0"
    WHERE "c0"."City" = 'London'
)
INTERSECT
SELECT "c1"."CustomerID", "c1"."Address", "c1"."City", "c1"."CompanyName", "c1"."ContactName", "c1"."ContactTitle", "c1"."Country", "c1"."Fax", "c1"."Phone", "c1"."PostalCode", "c1"."Region"
FROM "Customers" AS "c1"
WHERE POSITION('Thomas' IN "c1"."ContactName") > 0
-- test: Union_OrderBy_Skip_Take
-- statement
@p='1'

SELECT "u"."CustomerID", "u"."Address", "u"."City", "u"."CompanyName", "u"."ContactName", "u"."ContactTitle", "u"."Country", "u"."Fax", "u"."Phone", "u"."PostalCode", "u"."Region"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    WHERE "c"."City" = 'Berlin'
    UNION
    SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM "Customers" AS "c0"
    WHERE "c0"."City" = 'London'
) AS "u"
ORDER BY "u"."ContactName"
OFFSET @p ROWS FETCH NEXT @p ROWS ONLY
-- test: Union_Select
-- statement
SELECT "u"."Address"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    WHERE "c"."City" = 'Berlin'
    UNION
    SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM "Customers" AS "c0"
    WHERE "c0"."City" = 'London'
) AS "u"
WHERE POSITION('Hanover' IN "u"."Address") > 0
-- test: Union_Select_scalar
-- statement
SELECT 1
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    UNION
    SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM "Customers" AS "c0"
) AS "u"
-- test: Union_Skip_Take_OrderBy_ThenBy_Where
-- statement
@p='0'

SELECT "u0"."CustomerID", "u0"."Address", "u0"."City", "u0"."CompanyName", "u0"."ContactName", "u0"."ContactTitle", "u0"."Country", "u0"."Fax", "u0"."Phone", "u0"."PostalCode", "u0"."Region"
FROM (
    SELECT "u"."CustomerID", "u"."Address", "u"."City", "u"."CompanyName", "u"."ContactName", "u"."ContactTitle", "u"."Country", "u"."Fax", "u"."Phone", "u"."PostalCode", "u"."Region"
    FROM (
        SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
        FROM "Customers" AS "c"
        WHERE "c"."City" = 'Berlin'
        UNION
        SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
        FROM "Customers" AS "c0"
        WHERE "c0"."City" = 'London'
    ) AS "u"
    ORDER BY "u"."Region", "u"."City"
    OFFSET @p ROWS
) AS "u0"
WHERE POSITION('Thomas' IN "u0"."ContactName") > 0
ORDER BY "u0"."Region", "u0"."City"
-- test: Union_Take_Union_Take
-- statement
@p='1'

SELECT "u1"."CustomerID", "u1"."Address", "u1"."City", "u1"."CompanyName", "u1"."ContactName", "u1"."ContactTitle", "u1"."Country", "u1"."Fax", "u1"."Phone", "u1"."PostalCode", "u1"."Region"
FROM (
    SELECT "u0"."CustomerID", "u0"."Address", "u0"."City", "u0"."CompanyName", "u0"."ContactName", "u0"."ContactTitle", "u0"."Country", "u0"."Fax", "u0"."Phone", "u0"."PostalCode", "u0"."Region"
    FROM (
        SELECT "u"."CustomerID", "u"."Address", "u"."City", "u"."CompanyName", "u"."ContactName", "u"."ContactTitle", "u"."Country", "u"."Fax", "u"."Phone", "u"."PostalCode", "u"."Region"
        FROM (
            SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
            FROM "Customers" AS "c"
            WHERE "c"."City" = 'Berlin'
            UNION
            SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
            FROM "Customers" AS "c0"
            WHERE "c0"."City" = 'London'
        ) AS "u"
        ORDER BY "u"."CustomerID"
        FETCH FIRST @p ROWS ONLY
    ) AS "u0"
    UNION
    SELECT "c1"."CustomerID", "c1"."Address", "c1"."City", "c1"."CompanyName", "c1"."ContactName", "c1"."ContactTitle", "c1"."Country", "c1"."Fax", "c1"."Phone", "c1"."PostalCode", "c1"."Region"
    FROM "Customers" AS "c1"
    WHERE "c1"."City" = 'Mannheim'
) AS "u1"
ORDER BY "u1"."CustomerID"
FETCH FIRST @p ROWS ONLY
-- test: Union_Union
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = 'Berlin'
UNION
SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM "Customers" AS "c0"
WHERE "c0"."City" = 'London'
UNION
SELECT "c1"."CustomerID", "c1"."Address", "c1"."City", "c1"."CompanyName", "c1"."ContactName", "c1"."ContactTitle", "c1"."Country", "c1"."Fax", "c1"."Phone", "c1"."PostalCode", "c1"."Region"
FROM "Customers" AS "c1"
WHERE "c1"."City" = 'Mannheim'
-- test: Union_Where
-- statement
SELECT "u"."CustomerID", "u"."Address", "u"."City", "u"."CompanyName", "u"."ContactName", "u"."ContactTitle", "u"."Country", "u"."Fax", "u"."Phone", "u"."PostalCode", "u"."Region"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    WHERE "c"."City" = 'Berlin'
    UNION
    SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM "Customers" AS "c0"
    WHERE "c0"."City" = 'London'
) AS "u"
WHERE POSITION('Thomas' IN "u"."ContactName") > 0
-- test: Union_inside_Concat
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = 'Berlin'
UNION ALL
(
    SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM "Customers" AS "c0"
    WHERE "c0"."City" = 'London'
    UNION
    SELECT "c1"."CustomerID", "c1"."Address", "c1"."City", "c1"."CompanyName", "c1"."ContactName", "c1"."ContactTitle", "c1"."Country", "c1"."Fax", "c1"."Phone", "c1"."PostalCode", "c1"."Region"
    FROM "Customers" AS "c1"
    WHERE "c1"."City" = 'Berlin'
)
-- test: Union_nested
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."ContactTitle" = 'Owner'
UNION
SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM "Customers" AS "c0"
WHERE "c0"."City" = 'México D.F.'
UNION
SELECT "c1"."CustomerID", "c1"."Address", "c1"."City", "c1"."CompanyName", "c1"."ContactName", "c1"."ContactTitle", "c1"."Country", "c1"."Fax", "c1"."Phone", "c1"."PostalCode", "c1"."Region"
FROM "Customers" AS "c1"
WHERE "c1"."City" = 'London'
-- test: Union_non_entity
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE "c"."ContactTitle" = 'Owner'
UNION
SELECT "c0"."CustomerID"
FROM "Customers" AS "c0"
WHERE "c0"."City" = 'México D.F.'
-- test: Union_on_distinct
-- statement
SELECT "c"."CompanyName"
FROM "Customers" AS "c"
WHERE "c"."City" = 'México D.F.'
UNION
SELECT "c0"."CompanyName"
FROM "Customers" AS "c0"
WHERE "c0"."ContactTitle" = 'Owner'
-- test: Union_on_entity_plus_other_column_with_correlated_collection
-- statement
SELECT "u"."OrderDate", "u"."CustomerID", "o1"."OrderID", "o1"."CustomerID", "o1"."EmployeeID", "o1"."OrderDate"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o"."OrderDate"
    FROM "Orders" AS "o"
    LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
    WHERE "c"."City" = 'Seatte'
    UNION
    SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region", "o0"."OrderDate"
    FROM "Orders" AS "o0"
    LEFT JOIN "Customers" AS "c0" ON "o0"."CustomerID" = "c0"."CustomerID"
    WHERE "o0"."OrderID" < 10250
) AS "u"
LEFT JOIN "Orders" AS "o1" ON "u"."CustomerID" = "o1"."CustomerID"
ORDER BY "u"."CustomerID", "u"."OrderDate"
-- test: Union_on_entity_with_correlated_collection
-- statement
SELECT "u"."CustomerID", "o1"."OrderID", "o1"."CustomerID", "o1"."EmployeeID", "o1"."OrderDate"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Orders" AS "o"
    LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
    WHERE "c"."City" = 'Seatte'
    UNION
    SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM "Orders" AS "o0"
    LEFT JOIN "Customers" AS "c0" ON "o0"."CustomerID" = "c0"."CustomerID"
    WHERE "o0"."OrderID" < 10250
) AS "u"
LEFT JOIN "Orders" AS "o1" ON "u"."CustomerID" = "o1"."CustomerID"
ORDER BY "u"."CustomerID"
-- test: Union_over_OrderBy_Take1
-- statement
@p='5'

SELECT "o1"."OrderID"
FROM (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderDate"
    FETCH FIRST @p ROWS ONLY
) AS "o1"
UNION
SELECT "o0"."OrderID"
FROM "Orders" AS "o0"
-- test: Union_over_OrderBy_Take2
-- statement
@p='5'

SELECT "o"."OrderID"
FROM "Orders" AS "o"
UNION
SELECT "o1"."OrderID"
FROM (
    SELECT "o0"."OrderID"
    FROM "Orders" AS "o0"
    ORDER BY "o0"."OrderDate"
    FETCH FIRST @p ROWS ONLY
) AS "o1"
-- test: Union_over_OrderBy_without_Skip_Take1
-- statement
SELECT "o"."OrderID"
FROM "Orders" AS "o"
UNION
SELECT "o0"."OrderID"
FROM "Orders" AS "o0"
-- test: Union_over_OrderBy_without_Skip_Take2
-- statement
SELECT "o"."OrderID"
FROM "Orders" AS "o"
UNION
SELECT "o0"."OrderID"
FROM "Orders" AS "o0"
-- test: Union_over_binary_binary
-- statement
SELECT "o"."OrderID" + 1 AS "c"
FROM "Orders" AS "o"
UNION
SELECT "o0"."OrderID" + 1 AS "c"
FROM "Orders" AS "o0"
-- test: Union_over_binary_column
-- statement
SELECT "o"."OrderID" + 1 AS "c"
FROM "Orders" AS "o"
UNION
SELECT "o0"."OrderID" AS "c"
FROM "Orders" AS "o0"
-- test: Union_over_binary_constant
-- statement
SELECT "o"."OrderID" + 1 AS "c"
FROM "Orders" AS "o"
UNION
SELECT 8 AS "c"
FROM "Orders" AS "o0"
-- test: Union_over_binary_function
-- statement
SELECT "o"."OrderID" + 1 AS "c"
FROM "Orders" AS "o"
UNION
SELECT COUNT(*) AS "c"
FROM "Orders" AS "o0"
GROUP BY "o0"."OrderID"
-- test: Union_over_binary_scalarsubquery
-- statement
SELECT "o"."OrderID" + 1 AS "c"
FROM "Orders" AS "o"
UNION
SELECT (
    SELECT COUNT(*)
    FROM "Order Details" AS "o1"
    WHERE "o0"."OrderID" = "o1"."OrderID") AS "c"
FROM "Orders" AS "o0"
-- test: Union_over_binary_unary
-- statement
SELECT "o"."OrderID" + 1 AS "c"
FROM "Orders" AS "o"
UNION
SELECT -"o0"."OrderID" AS "c"
FROM "Orders" AS "o0"
-- test: Union_over_column_binary
-- statement
SELECT "o"."OrderID"
FROM "Orders" AS "o"
UNION
SELECT "o0"."OrderID" + 1 AS "OrderID"
FROM "Orders" AS "o0"
-- test: Union_over_column_column
-- statement
SELECT "o"."OrderID"
FROM "Orders" AS "o"
UNION
SELECT "o0"."OrderID"
FROM "Orders" AS "o0"
-- test: Union_over_column_constant
-- statement
SELECT "o"."OrderID"
FROM "Orders" AS "o"
UNION
SELECT 8 AS "OrderID"
FROM "Orders" AS "o0"
-- test: Union_over_column_function
-- statement
SELECT "o"."OrderID"
FROM "Orders" AS "o"
UNION
SELECT COUNT(*) AS "OrderID"
FROM "Orders" AS "o0"
GROUP BY "o0"."OrderID"
-- test: Union_over_column_scalarsubquery
-- statement
SELECT "o"."OrderID"
FROM "Orders" AS "o"
UNION
SELECT (
    SELECT COUNT(*)
    FROM "Order Details" AS "o1"
    WHERE "o0"."OrderID" = "o1"."OrderID") AS "OrderID"
FROM "Orders" AS "o0"
-- test: Union_over_column_unary
-- statement
SELECT "o"."OrderID"
FROM "Orders" AS "o"
UNION
SELECT -"o0"."OrderID" AS "OrderID"
FROM "Orders" AS "o0"
-- test: Union_over_columns_with_different_nullability
-- statement
SELECT 'NonNullableConstant' AS "c"
FROM "Customers" AS "c"
UNION ALL
SELECT CAST(NULL AS VARCHAR) AS "c"
FROM "Customers" AS "c0"
-- test: Union_over_constant_binary
-- statement
SELECT 8 AS "c"
FROM "Orders" AS "o"
UNION
SELECT "o0"."OrderID" + 1 AS "c"
FROM "Orders" AS "o0"
-- test: Union_over_constant_column
-- statement
SELECT 8 AS "c"
FROM "Orders" AS "o"
UNION
SELECT "o0"."OrderID" AS "c"
FROM "Orders" AS "o0"
-- test: Union_over_constant_constant
-- statement
SELECT 8 AS "c"
FROM "Orders" AS "o"
UNION
SELECT 8 AS "c"
FROM "Orders" AS "o0"
-- test: Union_over_constant_function
-- statement
SELECT 8 AS "c"
FROM "Orders" AS "o"
UNION
SELECT COUNT(*) AS "c"
FROM "Orders" AS "o0"
GROUP BY "o0"."OrderID"
-- test: Union_over_constant_scalarsubquery
-- statement
SELECT 8 AS "c"
FROM "Orders" AS "o"
UNION
SELECT (
    SELECT COUNT(*)
    FROM "Order Details" AS "o1"
    WHERE "o0"."OrderID" = "o1"."OrderID") AS "c"
FROM "Orders" AS "o0"
-- test: Union_over_constant_unary
-- statement
SELECT 8 AS "c"
FROM "Orders" AS "o"
UNION
SELECT -"o0"."OrderID" AS "c"
FROM "Orders" AS "o0"
-- test: Union_over_function_binary
-- statement
SELECT COUNT(*) AS "c"
FROM "Orders" AS "o"
GROUP BY "o"."OrderID"
UNION
SELECT "o0"."OrderID" + 1 AS "c"
FROM "Orders" AS "o0"
-- test: Union_over_function_column
-- statement
SELECT COUNT(*) AS "c"
FROM "Orders" AS "o"
GROUP BY "o"."OrderID"
UNION
SELECT "o0"."OrderID" AS "c"
FROM "Orders" AS "o0"
-- test: Union_over_function_constant
-- statement
SELECT COUNT(*) AS "c"
FROM "Orders" AS "o"
GROUP BY "o"."OrderID"
UNION
SELECT 8 AS "c"
FROM "Orders" AS "o0"
-- test: Union_over_function_function
-- statement
SELECT COUNT(*) AS "c"
FROM "Orders" AS "o"
GROUP BY "o"."OrderID"
UNION
SELECT COUNT(*) AS "c"
FROM "Orders" AS "o0"
GROUP BY "o0"."OrderID"
-- test: Union_over_function_scalarsubquery
-- statement
SELECT COUNT(*) AS "c"
FROM "Orders" AS "o"
GROUP BY "o"."OrderID"
UNION
SELECT (
    SELECT COUNT(*)
    FROM "Order Details" AS "o1"
    WHERE "o0"."OrderID" = "o1"."OrderID") AS "c"
FROM "Orders" AS "o0"
-- test: Union_over_function_unary
-- statement
SELECT COUNT(*) AS "c"
FROM "Orders" AS "o"
GROUP BY "o"."OrderID"
UNION
SELECT -"o0"."OrderID" AS "c"
FROM "Orders" AS "o0"
-- test: Union_over_scalarsubquery_binary
-- statement
SELECT (
    SELECT COUNT(*)
    FROM "Order Details" AS "o0"
    WHERE "o"."OrderID" = "o0"."OrderID") AS "c"
FROM "Orders" AS "o"
UNION
SELECT "o1"."OrderID" + 1 AS "c"
FROM "Orders" AS "o1"
-- test: Union_over_scalarsubquery_column
-- statement
SELECT (
    SELECT COUNT(*)
    FROM "Order Details" AS "o0"
    WHERE "o"."OrderID" = "o0"."OrderID") AS "c"
FROM "Orders" AS "o"
UNION
SELECT "o1"."OrderID" AS "c"
FROM "Orders" AS "o1"
-- test: Union_over_scalarsubquery_constant
-- statement
SELECT (
    SELECT COUNT(*)
    FROM "Order Details" AS "o0"
    WHERE "o"."OrderID" = "o0"."OrderID") AS "c"
FROM "Orders" AS "o"
UNION
SELECT 8 AS "c"
FROM "Orders" AS "o1"
-- test: Union_over_scalarsubquery_function
-- statement
SELECT (
    SELECT COUNT(*)
    FROM "Order Details" AS "o0"
    WHERE "o"."OrderID" = "o0"."OrderID") AS "c"
FROM "Orders" AS "o"
UNION
SELECT COUNT(*) AS "c"
FROM "Orders" AS "o1"
GROUP BY "o1"."OrderID"
-- test: Union_over_scalarsubquery_scalarsubquery
-- statement
SELECT (
    SELECT COUNT(*)
    FROM "Order Details" AS "o0"
    WHERE "o"."OrderID" = "o0"."OrderID") AS "c"
FROM "Orders" AS "o"
UNION
SELECT (
    SELECT COUNT(*)
    FROM "Order Details" AS "o2"
    WHERE "o1"."OrderID" = "o2"."OrderID") AS "c"
FROM "Orders" AS "o1"
-- test: Union_over_scalarsubquery_unary
-- statement
SELECT (
    SELECT COUNT(*)
    FROM "Order Details" AS "o0"
    WHERE "o"."OrderID" = "o0"."OrderID") AS "c"
FROM "Orders" AS "o"
UNION
SELECT -"o1"."OrderID" AS "c"
FROM "Orders" AS "o1"
-- test: Union_over_unary_binary
-- statement
SELECT -"o"."OrderID" AS "c"
FROM "Orders" AS "o"
UNION
SELECT "o0"."OrderID" + 1 AS "c"
FROM "Orders" AS "o0"
-- test: Union_over_unary_column
-- statement
SELECT -"o"."OrderID" AS "c"
FROM "Orders" AS "o"
UNION
SELECT "o0"."OrderID" AS "c"
FROM "Orders" AS "o0"
-- test: Union_over_unary_constant
-- statement
SELECT -"o"."OrderID" AS "c"
FROM "Orders" AS "o"
UNION
SELECT 8 AS "c"
FROM "Orders" AS "o0"
-- test: Union_over_unary_function
-- statement
SELECT -"o"."OrderID" AS "c"
FROM "Orders" AS "o"
UNION
SELECT COUNT(*) AS "c"
FROM "Orders" AS "o0"
GROUP BY "o0"."OrderID"
-- test: Union_over_unary_scalarsubquery
-- statement
SELECT -"o"."OrderID" AS "c"
FROM "Orders" AS "o"
UNION
SELECT (
    SELECT COUNT(*)
    FROM "Order Details" AS "o1"
    WHERE "o0"."OrderID" = "o1"."OrderID") AS "c"
FROM "Orders" AS "o0"
-- test: Union_over_unary_unary
-- statement
SELECT -"o"."OrderID" AS "c"
FROM "Orders" AS "o"
UNION
SELECT -"o0"."OrderID" AS "c"
FROM "Orders" AS "o0"
-- test: Union_with_anonymous_type_projection
-- statement
SELECT "u"."CustomerID" AS "Id"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    WHERE STARTS_WITH("c"."CompanyName", 'A')
    UNION
    SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM "Customers" AS "c0"
    WHERE STARTS_WITH("c0"."CompanyName", 'B')
) AS "u"
