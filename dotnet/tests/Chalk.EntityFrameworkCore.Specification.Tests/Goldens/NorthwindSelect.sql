-- test: Anonymous_projection_AsNoTracking_Selector
-- statement
SELECT "o"."OrderDate"
FROM "Orders" AS "o"
-- test: Anonymous_projection_with_repeated_property_being_ordered
-- statement
SELECT "c"."CustomerID" AS "A"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
-- test: Anonymous_projection_with_repeated_property_being_ordered_2
-- statement
SELECT "c"."CustomerID" AS "A", "o"."CustomerID" AS "B"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
ORDER BY "o"."CustomerID"
-- test: Cast_on_top_level_projection_brings_explicit_Cast
-- statement
SELECT CAST("o"."OrderID" AS DOUBLE)
FROM "Orders" AS "o"
-- test: Client_method_in_projection_requiring_materialization_1
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
-- test: Client_method_in_projection_requiring_materialization_2
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
-- test: Client_projection_via_ctor_arguments
-- statement
SELECT "c0"."CustomerID", "c0"."City", "o"."OrderID", "o"."OrderDate", "c0"."c"
FROM (
    SELECT "c"."CustomerID", "c"."City", (
        SELECT COUNT(*)
        FROM "Orders" AS "o0"
        WHERE "c"."CustomerID" = "o0"."CustomerID") AS "c"
    FROM "Customers" AS "c"
    WHERE "c"."CustomerID" = 'ALFKI'
    FETCH FIRST 2 ROWS ONLY
) AS "c0"
LEFT JOIN "Orders" AS "o" ON "c0"."CustomerID" = "o"."CustomerID"
ORDER BY "c0"."CustomerID"
-- test: Client_projection_with_string_initialization_with_scalar_subquery
-- statement
SELECT "c"."CustomerID", (
    SELECT "o"."OrderDate"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND "o"."OrderID" < 11000
    FETCH FIRST 1 ROWS ONLY), "c"."City", 'test' || COALESCE("c"."City", '')
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'F')
-- test: Coalesce_over_nullable_uint
-- statement
SELECT COALESCE("o"."EmployeeID", 0)
FROM "Orders" AS "o"
-- test: Collection_FirstOrDefault_with_entity_equality_check_in_projection
-- statement
SELECT NOT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID") OR NOT EXISTS (
    SELECT 1
    FROM "Orders" AS "o0"
    WHERE "c"."CustomerID" = "o0"."CustomerID")
FROM "Customers" AS "c"
-- test: Collection_FirstOrDefault_with_nullable_unsigned_int_column
-- statement
SELECT (
    SELECT "o"."EmployeeID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY)
FROM "Customers" AS "c"
-- test: Collection_include_over_result_of_single_non_scalar
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "s"."OrderID", "s"."CustomerID", "s"."EmployeeID", "s"."OrderDate", "s"."OrderID0", "s"."ProductID", "s"."Discount", "s"."Quantity", "s"."UnitPrice", "o4"."OrderID", "o4"."CustomerID", "o4"."EmployeeID", "o4"."OrderDate", "o2"."OrderID", "o2"."ProductID", "o2"."Discount", "o2"."Quantity", "o2"."UnitPrice"
FROM "Customers" AS "c"
LEFT JOIN (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", "o0"."OrderID" AS "OrderID0", "o0"."ProductID", "o0"."Discount", "o0"."Quantity", "o0"."UnitPrice"
    FROM "Orders" AS "o"
    LEFT JOIN "Order Details" AS "o0" ON "o"."OrderID" = "o0"."OrderID"
) AS "s" ON "c"."CustomerID" = "s"."CustomerID"
LEFT JOIN (
    SELECT "o3"."OrderID", "o3"."CustomerID", "o3"."EmployeeID", "o3"."OrderDate"
    FROM (
        SELECT "o1"."OrderID", "o1"."CustomerID", "o1"."EmployeeID", "o1"."OrderDate", ROW_NUMBER() OVER(PARTITION BY "o1"."CustomerID" ORDER BY "o1"."OrderDate") AS "row"
        FROM "Orders" AS "o1"
    ) AS "o3"
    WHERE "o3"."row" <= 1
) AS "o4" ON "c"."CustomerID" = "o4"."CustomerID"
LEFT JOIN "Order Details" AS "o2" ON "o4"."OrderID" = "o2"."OrderID"
WHERE STARTS_WITH("c"."CustomerID", 'F')
ORDER BY "c"."CustomerID", "s"."OrderID", "s"."OrderID0", "s"."ProductID", "o4"."OrderID", "o2"."OrderID"
-- test: Collection_projection_AsNoTracking_OrderBy
-- statement
SELECT "c"."CustomerID", "o"."OrderDate", "o"."OrderID"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
ORDER BY "c"."CustomerID"
-- test: Collection_projection_selecting_outer_element_followed_by_take
-- statement
@p='10'

SELECT "c0"."CustomerID", "s"."CustomerID", "s"."Address", "s"."City", "s"."CompanyName", "s"."ContactName", "s"."ContactTitle", "s"."Country", "s"."Fax", "s"."Phone", "s"."PostalCode", "s"."Region", "s"."OrderID", "s"."OrderID0", "s"."CustomerID0", "s"."EmployeeID", "s"."OrderDate"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    WHERE STARTS_WITH("c"."CustomerID", 'F')
    ORDER BY "c"."CustomerID"
    FETCH FIRST @p ROWS ONLY
) AS "c0"
LEFT JOIN LATERAL (
    SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region", "o"."OrderID", "o1"."OrderID" AS "OrderID0", "o1"."CustomerID" AS "CustomerID0", "o1"."EmployeeID", "o1"."OrderDate"
    FROM "Orders" AS "o"
    LEFT JOIN LATERAL (
        SELECT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
        FROM "Orders" AS "o0"
        WHERE "c0"."CustomerID" = "o0"."CustomerID"
    ) AS "o1" ON TRUE
    WHERE "c0"."CustomerID" = "o"."CustomerID"
) AS "s" ON TRUE
ORDER BY "c0"."CustomerID", "s"."OrderID"
-- test: Correlated_collection_after_distinct_not_containing_original_identifier
-- statement
@filteredOrderIds1='10248'
@filteredOrderIds2='10249'
@filteredOrderIds3='10250'

SELECT "o0"."OrderDate", "o0"."CustomerID", "o2"."Outer1", "o2"."Outer2", "o2"."Inner", "o2"."OrderDate"
FROM (
    SELECT DISTINCT "o"."OrderDate", "o"."CustomerID"
    FROM "Orders" AS "o"
) AS "o0"
LEFT JOIN LATERAL (
    SELECT "o0"."OrderDate" AS "Outer1", "o0"."CustomerID" AS "Outer2", "o1"."OrderID" AS "Inner", "o1"."OrderDate"
    FROM "Orders" AS "o1"
    WHERE ("o1"."CustomerID" = "o0"."CustomerID" OR ("o1"."CustomerID" IS NULL AND "o0"."CustomerID" IS NULL)) AND "o1"."OrderID" IN (@filteredOrderIds1, @filteredOrderIds2, @filteredOrderIds3)
) AS "o2" ON TRUE
ORDER BY "o0"."OrderDate", "o0"."CustomerID"
-- test: Correlated_collection_after_distinct_with_complex_projection_containing_original_identifier
-- statement
@filteredOrderIds1='10248'
@filteredOrderIds2='10249'
@filteredOrderIds3='10250'

SELECT "o0"."OrderID", "o0"."Complex", "o2"."Outer", "o2"."Inner", "o2"."OrderDate"
FROM (
    SELECT DISTINCT "o"."OrderID", CAST(EXTRACT(MONTH FROM "o"."OrderDate") AS INTEGER) AS "Complex"
    FROM "Orders" AS "o"
) AS "o0"
LEFT JOIN LATERAL (
    SELECT "o0"."OrderID" AS "Outer", "o1"."OrderID" AS "Inner", "o1"."OrderDate"
    FROM "Orders" AS "o1"
    WHERE "o1"."OrderID" = "o0"."OrderID" AND "o1"."OrderID" IN (@filteredOrderIds1, @filteredOrderIds2, @filteredOrderIds3)
) AS "o2" ON TRUE
ORDER BY "o0"."OrderID"
-- test: Correlated_collection_after_distinct_with_complex_projection_not_containing_original_identifier
-- test: Correlated_collection_after_groupby_with_complex_projection_containing_original_identifier
-- statement
@filteredOrderIds1='10248'
@filteredOrderIds2='10249'
@filteredOrderIds3='10250'

SELECT "o2"."OrderID", "o2"."Complex", "o3"."Outer", "o3"."Inner", "o3"."OrderDate"
FROM (
    SELECT "o0"."OrderID", "o0"."Complex"
    FROM (
        SELECT "o"."OrderID", CAST(EXTRACT(MONTH FROM "o"."OrderDate") AS INTEGER) AS "Complex"
        FROM "Orders" AS "o"
    ) AS "o0"
    GROUP BY "o0"."OrderID", "o0"."Complex"
) AS "o2"
LEFT JOIN LATERAL (
    SELECT "o2"."OrderID" AS "Outer", "o1"."OrderID" AS "Inner", "o1"."OrderDate"
    FROM "Orders" AS "o1"
    WHERE "o1"."OrderID" = "o2"."OrderID" AND "o1"."OrderID" IN (@filteredOrderIds1, @filteredOrderIds2, @filteredOrderIds3)
) AS "o3" ON TRUE
ORDER BY "o2"."OrderID"
-- test: Correlated_collection_after_groupby_with_complex_projection_not_containing_original_identifier
-- statement
@filteredOrderIds1='10248'
@filteredOrderIds2='10249'
@filteredOrderIds3='10250'

SELECT "o2"."CustomerID", "o2"."Complex", "o3"."Outer", "o3"."Inner", "o3"."OrderDate"
FROM (
    SELECT "o0"."CustomerID", "o0"."Complex"
    FROM (
        SELECT "o"."CustomerID", CAST(EXTRACT(MONTH FROM "o"."OrderDate") AS INTEGER) AS "Complex"
        FROM "Orders" AS "o"
    ) AS "o0"
    GROUP BY "o0"."CustomerID", "o0"."Complex"
) AS "o2"
LEFT JOIN LATERAL (
    SELECT "o2"."CustomerID" AS "Outer", "o1"."OrderID" AS "Inner", "o1"."OrderDate"
    FROM "Orders" AS "o1"
    WHERE ("o1"."CustomerID" = "o2"."CustomerID" OR ("o1"."CustomerID" IS NULL AND "o2"."CustomerID" IS NULL)) AND "o1"."OrderID" IN (@filteredOrderIds1, @filteredOrderIds2, @filteredOrderIds3)
) AS "o3" ON TRUE
ORDER BY "o2"."CustomerID", "o2"."Complex"
-- test: Custom_projection_reference_navigation_PK_to_FK_optimization
-- statement
SELECT "o"."OrderID", "c"."CustomerID", "c"."City", "o"."OrderDate"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
-- test: Do_not_erase_projection_mapping_when_adding_single_projection
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", "s"."OrderID", "s"."ProductID", "s"."Discount", "s"."Quantity", "s"."UnitPrice", "s"."ProductID0", "s"."Discontinued", "s"."ProductName", "s"."SupplierID", "s"."UnitPrice0", "s"."UnitsInStock", "s1"."OrderID", "s1"."ProductID", "s1"."ProductID0", "s2"."OrderID", "s2"."ProductID", "s2"."Discount", "s2"."Quantity", "s2"."UnitPrice", "s2"."ProductID0", "s2"."Discontinued", "s2"."ProductName", "s2"."SupplierID", "s2"."UnitPrice0", "s2"."UnitsInStock", "s1"."Discount", "s1"."Quantity", "s1"."UnitPrice", "s1"."Discontinued", "s1"."ProductName", "s1"."SupplierID", "s1"."UnitPrice0", "s1"."UnitsInStock"
FROM "Orders" AS "o"
LEFT JOIN (
    SELECT "o0"."OrderID", "o0"."ProductID", "o0"."Discount", "o0"."Quantity", "o0"."UnitPrice", "p"."ProductID" AS "ProductID0", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice" AS "UnitPrice0", "p"."UnitsInStock"
    FROM "Order Details" AS "o0"
    INNER JOIN "Products" AS "p" ON "o0"."ProductID" = "p"."ProductID"
) AS "s" ON "o"."OrderID" = "s"."OrderID"
LEFT JOIN (
    SELECT "s0"."OrderID", "s0"."ProductID", "s0"."Discount", "s0"."Quantity", "s0"."UnitPrice", "s0"."ProductID0", "s0"."Discontinued", "s0"."ProductName", "s0"."SupplierID", "s0"."UnitPrice0", "s0"."UnitsInStock"
    FROM (
        SELECT "o1"."OrderID", "o1"."ProductID", "o1"."Discount", "o1"."Quantity", "o1"."UnitPrice", "p0"."ProductID" AS "ProductID0", "p0"."Discontinued", "p0"."ProductName", "p0"."SupplierID", "p0"."UnitPrice" AS "UnitPrice0", "p0"."UnitsInStock", ROW_NUMBER() OVER(PARTITION BY "o1"."OrderID" ORDER BY "o1"."OrderID", "o1"."ProductID", "p0"."ProductID") AS "row"
        FROM "Order Details" AS "o1"
        INNER JOIN "Products" AS "p0" ON "o1"."ProductID" = "p0"."ProductID"
        WHERE "o1"."UnitPrice" > 10.0
    ) AS "s0"
    WHERE "s0"."row" <= 1
) AS "s1" ON "o"."OrderID" = "s1"."OrderID"
LEFT JOIN (
    SELECT "o2"."OrderID", "o2"."ProductID", "o2"."Discount", "o2"."Quantity", "o2"."UnitPrice", "p1"."ProductID" AS "ProductID0", "p1"."Discontinued", "p1"."ProductName", "p1"."SupplierID", "p1"."UnitPrice" AS "UnitPrice0", "p1"."UnitsInStock"
    FROM "Order Details" AS "o2"
    INNER JOIN "Products" AS "p1" ON "o2"."ProductID" = "p1"."ProductID"
    WHERE "o2"."UnitPrice" < 10.0
) AS "s2" ON "o"."OrderID" = "s2"."OrderID"
WHERE "o"."OrderID" < 10350
ORDER BY "o"."OrderID", "s"."OrderID", "s"."ProductID", "s"."ProductID0", "s1"."OrderID", "s1"."ProductID", "s1"."ProductID0", "s2"."OrderID", "s2"."ProductID"
-- test: Entity_passed_to_DTO_constructor_works
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: Explicit_cast_in_arithmetic_operation_is_preserved
-- statement
SELECT CAST("o"."OrderID" AS DECIMAL(28, 10)) / CAST("o"."OrderID" + 1000 AS DECIMAL(28, 10))
FROM "Orders" AS "o"
WHERE "o"."OrderID" = 10250
-- test: Filtered_collection_projection_is_tracked
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" > 11000
) AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."CustomerID"
-- test: Filtered_collection_projection_with_to_list_is_tracked
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" > 11000
) AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."CustomerID"
-- test: FirstOrDefault_over_empty_collection_of_value_type_returns_correct_results
-- statement
SELECT "c"."CustomerID", COALESCE((
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY), 0) AS "OrderId"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'FISSA'
-- test: LastOrDefault_member_access_in_projection_translates_to_server
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", (
    SELECT "o"."OrderDate"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY) AS "OrderDate"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
-- test: List_from_result_of_single_result
-- statement
SELECT "c0"."CustomerID", "o"."OrderID"
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    ORDER BY "c"."CustomerID"
    FETCH FIRST 1 ROWS ONLY
) AS "c0"
LEFT JOIN "Orders" AS "o" ON "c0"."CustomerID" = "o"."CustomerID"
ORDER BY "c0"."CustomerID"
-- test: List_from_result_of_single_result_2
-- statement
SELECT "c0"."CustomerID", "o"."OrderID", "o"."OrderDate"
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    ORDER BY "c"."CustomerID"
    FETCH FIRST 1 ROWS ONLY
) AS "c0"
LEFT JOIN "Orders" AS "o" ON "c0"."CustomerID" = "o"."CustomerID"
ORDER BY "c0"."CustomerID"
-- test: List_from_result_of_single_result_3
-- statement
SELECT "c0"."CustomerID", "o2"."OrderID", "o0"."ProductID", "o0"."OrderID", "o2"."c"
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    ORDER BY "c"."CustomerID"
    FETCH FIRST 1 ROWS ONLY
) AS "c0"
LEFT JOIN (
    SELECT "o1"."c", "o1"."OrderID", "o1"."CustomerID"
    FROM (
        SELECT 1 AS "c", "o"."OrderID", "o"."CustomerID", ROW_NUMBER() OVER(PARTITION BY "o"."CustomerID" ORDER BY "o"."OrderDate") AS "row"
        FROM "Orders" AS "o"
    ) AS "o1"
    WHERE "o1"."row" <= 1
) AS "o2" ON "c0"."CustomerID" = "o2"."CustomerID"
LEFT JOIN "Order Details" AS "o0" ON "o2"."OrderID" = "o0"."OrderID"
ORDER BY "c0"."CustomerID", "o2"."OrderID", "o0"."OrderID"
-- test: List_of_list_of_anonymous_type
-- statement
SELECT "c"."CustomerID", "s"."OrderID", "s"."OrderID0", "s"."ProductID"
FROM "Customers" AS "c"
LEFT JOIN (
    SELECT "o"."OrderID", "o0"."OrderID" AS "OrderID0", "o0"."ProductID", "o"."CustomerID"
    FROM "Orders" AS "o"
    LEFT JOIN "Order Details" AS "o0" ON "o"."OrderID" = "o0"."OrderID"
) AS "s" ON "c"."CustomerID" = "s"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'F')
ORDER BY "c"."CustomerID", "s"."OrderID", "s"."OrderID0"
-- test: MemberInit_in_projection_without_arguments
-- statement
SELECT "c"."CustomerID", "o"."OrderID"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'F')
ORDER BY "c"."CustomerID"
-- test: Member_binding_after_ctor_arguments_fails_with_client_eval
-- test: Multiple_select_many_with_predicate
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
INNER JOIN "Order Details" AS "o0" ON "o"."OrderID" = "o0"."OrderID"
WHERE CAST("o0"."Discount" AS DOUBLE) >= 0.25E0
-- test: New_date_time_in_anonymous_type_works
-- statement
SELECT 1
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
-- test: Project_keyless_entity_FirstOrDefault_without_orderby
-- statement
SELECT "m1"."Address", "m1"."City", "m1"."CompanyName", "m1"."ContactName", "m1"."ContactTitle"
FROM "Customers" AS "c"
LEFT JOIN (
    SELECT "m0"."Address", "m0"."City", "m0"."CompanyName", "m0"."ContactName", "m0"."ContactTitle"
    FROM (
        SELECT "m"."Address", "m"."City", "m"."CompanyName", "m"."ContactName", "m"."ContactTitle", ROW_NUMBER() OVER(PARTITION BY "m"."CompanyName") AS "row"
        FROM (
            SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region" FROM "Customers" AS "c"
        ) AS "m"
    ) AS "m0"
    WHERE "m0"."row" <= 1
) AS "m1" ON "c"."CompanyName" = "m1"."CompanyName"
-- test: Project_non_nullable_value_after_FirstOrDefault_on_empty_collection
-- statement
SELECT (
    SELECT CHAR_LENGTH("o"."CustomerID")
    FROM "Orders" AS "o"
    WHERE "o"."CustomerID" = 'John Doe'
    FETCH FIRST 1 ROWS ONLY)
FROM "Customers" AS "c"
-- test: Project_single_element_from_collection_with_OrderBy_Distinct_and_FirstOrDefault
-- statement
SELECT (
    SELECT "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    FETCH FIRST 1 ROWS ONLY)
FROM "Customers" AS "c"
-- test: Project_single_element_from_collection_with_OrderBy_Distinct_and_FirstOrDefault_followed_by_projecting_length
-- statement
SELECT (
    SELECT CHAR_LENGTH("o0"."CustomerID")
    FROM (
        SELECT DISTINCT "o"."CustomerID"
        FROM "Orders" AS "o"
        WHERE "c"."CustomerID" = "o"."CustomerID"
    ) AS "o0"
    FETCH FIRST 1 ROWS ONLY)
FROM "Customers" AS "c"
-- test: Project_single_element_from_collection_with_OrderBy_Skip_and_FirstOrDefault
-- statement
SELECT (
    SELECT "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID"
    OFFSET 1 ROWS FETCH NEXT 1 ROWS ONLY)
FROM "Customers" AS "c"
-- test: Project_single_element_from_collection_with_OrderBy_Take_OrderBy_and_FirstOrDefault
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
-- test: Project_single_element_from_collection_with_OrderBy_Take_and_FirstOrDefault
-- statement
SELECT (
    SELECT "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY)
FROM "Customers" AS "c"
-- test: Project_single_element_from_collection_with_OrderBy_Take_and_FirstOrDefault_with_parameter
-- statement
SELECT (
    SELECT "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY)
FROM "Customers" AS "c"
-- test: Project_single_element_from_collection_with_OrderBy_Take_and_SingleOrDefault
-- statement
SELECT (
    SELECT "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY)
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: Project_single_element_from_collection_with_OrderBy_over_navigation_Take_and_FirstOrDefault
-- statement
SELECT COALESCE((
    SELECT "o0"."OrderID"
    FROM "Order Details" AS "o0"
    INNER JOIN "Products" AS "p" ON "o0"."ProductID" = "p"."ProductID"
    WHERE "o"."OrderID" = "o0"."OrderID"
    ORDER BY "p"."ProductName"
    FETCH FIRST 1 ROWS ONLY), 0)
FROM "Orders" AS "o"
WHERE "o"."OrderID" < 10300
-- test: Project_single_element_from_collection_with_OrderBy_over_navigation_Take_and_FirstOrDefault_2
-- statement
SELECT "s0"."OrderID", "s0"."ProductID", "s0"."Discount", "s0"."Quantity", "s0"."UnitPrice"
FROM "Orders" AS "o"
LEFT JOIN (
    SELECT "s"."OrderID", "s"."ProductID", "s"."Discount", "s"."Quantity", "s"."UnitPrice"
    FROM (
        SELECT "o0"."OrderID", "o0"."ProductID", "o0"."Discount", "o0"."Quantity", "o0"."UnitPrice", ROW_NUMBER() OVER(PARTITION BY "o0"."OrderID" ORDER BY "p"."ProductName") AS "row"
        FROM "Order Details" AS "o0"
        INNER JOIN "Products" AS "p" ON "o0"."ProductID" = "p"."ProductID"
    ) AS "s"
    WHERE "s"."row" <= 1
) AS "s0" ON "o"."OrderID" = "s0"."OrderID"
WHERE "o"."OrderID" < 10250
-- test: Project_single_element_from_collection_with_multiple_OrderBys_Take_and_FirstOrDefault
-- statement
SELECT (
    SELECT "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID", "o"."OrderDate" DESC
    FETCH FIRST 1 ROWS ONLY)
FROM "Customers" AS "c"
-- test: Project_single_element_from_collection_with_multiple_OrderBys_Take_and_FirstOrDefault_2
-- statement
SELECT (
    SELECT "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."CustomerID", "o"."OrderDate" DESC
    FETCH FIRST 1 ROWS ONLY)
FROM "Customers" AS "c"
-- test: Project_single_element_from_collection_with_multiple_OrderBys_Take_and_FirstOrDefault_followed_by_projection_of_length_property
-- statement
SELECT (
    SELECT CHAR_LENGTH("o"."CustomerID")
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID", "o"."OrderDate" DESC
    FETCH FIRST 1 ROWS ONLY)
FROM "Customers" AS "c"
-- test: Project_to_int_array
-- statement
SELECT "e"."EmployeeID", "e"."ReportsTo"
FROM "Employees" AS "e"
WHERE "e"."EmployeeID" = 1
-- test: Project_to_object_array
-- statement
SELECT "e"."EmployeeID", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE "e"."EmployeeID" = 1
-- test: Project_uint_through_collection_FirstOrDefault
-- statement
SELECT (
    SELECT "o"."EmployeeID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY)
FROM "Customers" AS "c"
-- test: Projecting_Length_of_a_string_property_after_FirstOrDefault_on_correlated_collection
-- statement
SELECT (
    SELECT CHAR_LENGTH("o"."CustomerID")
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY)
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
-- test: Projecting_after_navigation_and_distinct
-- statement
@filteredOrderIds1='10248'
@filteredOrderIds2='10249'
@filteredOrderIds3='10250'

SELECT "s"."CustomerID", "o1"."CustomerID", "o1"."OrderID", "o1"."OrderDate"
FROM (
    SELECT DISTINCT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Orders" AS "o"
    LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
) AS "s"
LEFT JOIN LATERAL (
    SELECT "s"."CustomerID", "o0"."OrderID", "o0"."OrderDate"
    FROM "Orders" AS "o0"
    WHERE "s"."CustomerID" IS NOT NULL AND "s"."CustomerID" = "o0"."CustomerID" AND "o0"."OrderID" IN (@filteredOrderIds1, @filteredOrderIds2, @filteredOrderIds3)
) AS "o1" ON TRUE
ORDER BY "s"."CustomerID", "o1"."OrderID"
-- test: Projecting_count_of_navigation_which_is_generic_collection
-- statement
SELECT (
    SELECT COUNT(*)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
-- test: Projecting_count_of_navigation_which_is_generic_collection_using_convert
-- statement
SELECT "c"."CustomerID", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
ORDER BY "c"."CustomerID"
-- test: Projecting_count_of_navigation_which_is_generic_list
-- statement
SELECT (
    SELECT COUNT(*)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
-- test: Projecting_multiple_collection_with_same_constant_works
-- statement
SELECT "c"."CustomerID", 1, "o"."OrderID", "o0"."OrderID"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
LEFT JOIN "Orders" AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE "c"."CustomerID" = 'ALFKI'
ORDER BY "c"."CustomerID", "o"."OrderID"
-- test: Projecting_nullable_struct
-- statement
SELECT "o"."CustomerID", "o"."CustomerID" = 'ALFKI' AND "o"."CustomerID" IS NOT NULL, "o"."OrderID", CHAR_LENGTH("o"."CustomerID")
FROM "Orders" AS "o"
-- test: Projection_AsEnumerable_projection
-- statement
SELECT "c"."CustomerID", "o1"."OrderID", "o1"."CustomerID", "o1"."EmployeeID", "o1"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN (
    SELECT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
    FROM "Orders" AS "o0"
    WHERE "o0"."OrderID" < 10750
) AS "o1" ON "c"."CustomerID" = "o1"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'A') AND (
    SELECT COUNT(*)
    FROM "Orders" AS "o"
    WHERE "o"."CustomerID" = "c"."CustomerID" AND "o"."OrderID" < 11000) > 0
ORDER BY "c"."CustomerID"
-- test: Projection_Distinct_projection_preserves_columns_used_for_distinct_in_subquery
-- statement
SELECT (COALESCE("c0"."FirstLetter", '') || ' ') || "c0"."Foo" AS "Aggregate"
FROM (
    SELECT DISTINCT "c"."CustomerID", SUBSTRING("c"."CustomerID", 0 + 1, 1) AS "FirstLetter", 'Foo' AS "Foo"
    FROM "Customers" AS "c"
) AS "c0"
-- test: Projection_containing_DateTime_subtraction
-- statement
SELECT ("o"."OrderDate" - TIMESTAMP '1997-01-01 00:00:00') DAY TO SECOND
FROM "Orders" AS "o"
WHERE "o"."OrderID" < 10300
-- test: Projection_custom_type_in_both_sides_of_ternary
-- statement
SELECT "c"."City" = 'Seattle' AND "c"."City" IS NOT NULL
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
-- test: Projection_in_a_subquery_should_be_liftable
-- statement
@p='1'

SELECT "e"."EmployeeID"
FROM "Employees" AS "e"
ORDER BY "e"."EmployeeID"
OFFSET @p ROWS
-- test: Projection_of_entity_type_into_object_array
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."CustomerID"
-- test: Projection_of_entity_type_into_object_list
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
-- test: Projection_of_multiple_entity_types_into_object_array
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
WHERE "o"."OrderID" < 10300
ORDER BY "o"."OrderID"
-- test: Projection_skip_projection_doesnt_project_intermittent_column
-- statement
@p='7'

SELECT ("c"."CustomerID" || ' ') || COALESCE("c"."City", '') AS "Aggregate"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
OFFSET @p ROWS
-- test: Projection_take_predicate_projection
-- statement
@p='10'

SELECT ("c0"."CustomerID" || ' ') || COALESCE("c0"."City", '') AS "Aggregate"
FROM (
    SELECT "c"."CustomerID", "c"."City"
    FROM "Customers" AS "c"
    ORDER BY "c"."CustomerID"
    FETCH FIRST @p ROWS ONLY
) AS "c0"
WHERE STARTS_WITH("c0"."CustomerID", 'A')
ORDER BY "c0"."CustomerID"
-- test: Projection_take_projection_doesnt_project_intermittent_column
-- statement
@p='10'

SELECT ("c"."CustomerID" || ' ') || COALESCE("c"."City", '') AS "Aggregate"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
FETCH FIRST @p ROWS ONLY
-- test: Projection_when_arithmetic_expression_precedence
-- statement
SELECT "o"."OrderID" / ("o"."OrderID" / 2) AS "A", ("o"."OrderID" / "o"."OrderID") / 2 AS "B"
FROM "Orders" AS "o"
-- test: Projection_when_arithmetic_expressions
-- statement
SELECT "o"."OrderID", "o"."OrderID" * 2 AS "Double", "o"."OrderID" + 23 AS "Add", 100000 - "o"."OrderID" AS "Sub", "o"."OrderID" / ("o"."OrderID" / 2) AS "Divide", 42 AS "Literal", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
-- test: Projection_when_arithmetic_mixed
-- statement
@p='10'

SELECT CAST("e0"."EmployeeID" AS BIGINT) + CAST("o0"."OrderID" AS BIGINT) AS "Add", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate", 42 AS "Literal", "e0"."EmployeeID", "e0"."City", "e0"."Country", "e0"."FirstName", "e0"."ReportsTo", "e0"."Title"
FROM (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    FETCH FIRST @p ROWS ONLY
) AS "o0"
CROSS JOIN (
    SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
    FROM "Employees" AS "e"
    ORDER BY "e"."EmployeeID"
    FETCH FIRST 5 ROWS ONLY
) AS "e0"
ORDER BY "o0"."OrderID"
-- test: Projection_when_arithmetic_mixed_subqueries
-- statement
@p='3'

SELECT CAST("e0"."EmployeeID" AS BIGINT) + CAST("o0"."OrderID" AS BIGINT) AS "Add", "e0"."Square", "e0"."EmployeeID", "e0"."City", "e0"."Country", "e0"."FirstName", "e0"."ReportsTo", "e0"."Title", 42 AS "Literal", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate", MOD("o0"."OrderID", 2) AS "Mod"
FROM (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    FETCH FIRST @p ROWS ONLY
) AS "o0"
CROSS JOIN (
    SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title", BITXOR("e"."EmployeeID", 2) AS "Square"
    FROM "Employees" AS "e"
    ORDER BY "e"."EmployeeID"
    FETCH FIRST 2 ROWS ONLY
) AS "e0"
ORDER BY "o0"."OrderID"
-- test: Projection_when_client_evald_subquery
-- statement
SELECT "c"."CustomerID", "o"."CustomerID", "o"."OrderID"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
ORDER BY "c"."CustomerID"
-- test: Projection_when_null_value
-- statement
SELECT "c"."Region"
FROM "Customers" AS "c"
-- test: Projection_with_parameterized_constructor
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: Projection_with_parameterized_constructor_with_member_assignment
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: Reverse_after_multiple_orderbys
-- statement
SELECT "e"."EmployeeID"
FROM "Employees" AS "e"
ORDER BY "e"."EmployeeID"
-- test: Reverse_after_orderBy_and_take
-- statement
@p='5'

SELECT "e0"."EmployeeID", "e0"."City"
FROM (
    SELECT "e"."EmployeeID", "e"."City"
    FROM "Employees" AS "e"
    ORDER BY "e"."EmployeeID"
    FETCH FIRST @p ROWS ONLY
) AS "e0"
ORDER BY "e0"."EmployeeID" DESC
-- test: Reverse_after_orderby_thenby
-- statement
SELECT "e"."EmployeeID"
FROM "Employees" AS "e"
ORDER BY "e"."EmployeeID" DESC, "e"."City"
-- test: Reverse_changes_asc_order_to_desc
-- statement
SELECT "e"."EmployeeID"
FROM "Employees" AS "e"
ORDER BY "e"."EmployeeID" DESC
-- test: Reverse_changes_desc_order_to_asc
-- statement
SELECT "e"."EmployeeID"
FROM "Employees" AS "e"
ORDER BY "e"."EmployeeID"
-- test: Reverse_in_SelectMany
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
ORDER BY "c"."CustomerID" DESC
-- test: Reverse_in_SelectMany_with_Take
-- statement
@p='20'

SELECT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    ORDER BY "c"."CustomerID" DESC
    FETCH FIRST @p ROWS ONLY
) AS "c0"
CROSS JOIN LATERAL (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    WHERE "c0"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID" DESC
    FETCH FIRST 30 ROWS ONLY
) AS "o0"
ORDER BY "c0"."CustomerID" DESC
-- test: Reverse_in_join_inner
-- statement
SELECT "c"."CustomerID", "o"."OrderID"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
ORDER BY "c"."CustomerID"
-- test: Reverse_in_join_inner_with_skip
-- statement
@p='2'

SELECT "c"."CustomerID", "o0"."OrderID"
FROM "Customers" AS "c"
LEFT JOIN (
    SELECT "o"."OrderID", "o"."CustomerID"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID" DESC
    OFFSET @p ROWS
) AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
ORDER BY "c"."CustomerID"
-- test: Reverse_in_join_outer
-- statement
SELECT "c"."CustomerID", "o"."OrderID"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
ORDER BY "c"."City", "c"."CustomerID" DESC
-- test: Reverse_in_join_outer_with_take
-- statement
@p='20'

SELECT "c0"."CustomerID", "o"."OrderID"
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    ORDER BY "c"."CustomerID"
    FETCH FIRST @p ROWS ONLY
) AS "c0"
INNER JOIN "Orders" AS "o" ON "c0"."CustomerID" = "o"."CustomerID"
ORDER BY "c0"."CustomerID"
-- test: Reverse_in_projection_scalar_subquery
-- statement
SELECT COALESCE((
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderDate" DESC, "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY), 0)
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
-- test: Reverse_in_projection_subquery
-- statement
SELECT "c"."CustomerID", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON TRUE
ORDER BY "c"."CustomerID", "o"."OrderDate" DESC, "o"."OrderID"
-- test: Reverse_in_projection_subquery_single_result
-- statement
SELECT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN LATERAL (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderDate" DESC, "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY
) AS "o0" ON TRUE
ORDER BY "c"."CustomerID"
-- test: Reverse_in_subquery_via_pushdown
-- statement
@p='5'

SELECT "e1"."EmployeeID", "e1"."City"
FROM (
    SELECT DISTINCT "e0"."EmployeeID", "e0"."City", "e0"."Country", "e0"."FirstName", "e0"."ReportsTo", "e0"."Title"
    FROM (
        SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
        FROM "Employees" AS "e"
        ORDER BY "e"."EmployeeID" DESC
        FETCH FIRST @p ROWS ONLY
    ) AS "e0"
) AS "e1"
-- test: Reverse_without_explicit_ordering
-- test: SelectMany_correlated_with_outer_1
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o0"."City" AS "o"
FROM "Customers" AS "c"
CROSS JOIN LATERAL (
    SELECT "c"."City"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
) AS "o0"
-- test: SelectMany_correlated_with_outer_2
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Customers" AS "c"
CROSS JOIN LATERAL (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "c"."City", "o"."OrderID"
    FETCH FIRST 2 ROWS ONLY
) AS "o0"
-- test: SelectMany_correlated_with_outer_3
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o0"."City" AS "o"
FROM "Customers" AS "c"
LEFT JOIN LATERAL (
    SELECT "c"."City"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
) AS "o0" ON TRUE
-- test: SelectMany_correlated_with_outer_4
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN LATERAL (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "c"."City", "o"."OrderID"
    FETCH FIRST 2 ROWS ONLY
) AS "o0" ON TRUE
-- test: SelectMany_correlated_with_outer_5
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o0"."City" AS "o"
FROM "Customers" AS "c"
LEFT JOIN LATERAL (
    SELECT "c"."City"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" <> "o"."CustomerID" OR "o"."CustomerID" IS NULL
) AS "o0" ON TRUE
-- test: SelectMany_correlated_with_outer_6
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN LATERAL (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" <> "o"."CustomerID" OR "o"."CustomerID" IS NULL
    ORDER BY "c"."City", "o"."OrderID"
    FETCH FIRST 2 ROWS ONLY
) AS "o0" ON TRUE
-- test: SelectMany_correlated_with_outer_7
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN LATERAL (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    WHERE CHAR_LENGTH("c"."CustomerID") >= CHAR_LENGTH("o"."CustomerID")
    ORDER BY "c"."City", "o"."OrderID"
    FETCH FIRST 2 ROWS ONLY
) AS "o0" ON TRUE
-- test: SelectMany_whose_selector_references_outer_source
-- statement
SELECT "o0"."OrderDate", "o0"."CustomerCity"
FROM "Customers" AS "c"
CROSS JOIN LATERAL (
    SELECT "o"."OrderDate", "c"."City" AS "CustomerCity"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
) AS "o0"
-- test: SelectMany_with_collection_being_correlated_subquery_which_references_inner_and_outer_entity
-- statement
SELECT "o0"."OrderProperty", "o0"."CustomerProperty"
FROM "Customers" AS "c"
CROSS JOIN LATERAL (
    SELECT "o"."CustomerID" AS "OrderProperty", "c"."CustomerID" AS "CustomerProperty"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
) AS "o0"
-- test: SelectMany_with_collection_being_correlated_subquery_which_references_non_mapped_properties_from_inner_and_outer_entity
-- test: SelectMany_with_multiple_Take
-- statement
SELECT "o1"."OrderID", "o1"."CustomerID", "o1"."EmployeeID", "o1"."OrderDate"
FROM "Customers" AS "c"
INNER JOIN (
    SELECT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
    FROM (
        SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", ROW_NUMBER() OVER(PARTITION BY "o"."CustomerID" ORDER BY "o"."OrderID") AS "row"
        FROM "Orders" AS "o"
    ) AS "o0"
    WHERE "o0"."row" <= 3
) AS "o1" ON "c"."CustomerID" = "o1"."CustomerID"
-- test: SelectMany_with_nested_DefaultIfEmpty
-- statement
SELECT "s"."OrderID", "s"."ProductID", "s"."Discount", "s"."Quantity", "s"."UnitPrice"
FROM "Customers" AS "c"
INNER JOIN (
    SELECT "o0"."OrderID", "o0"."ProductID", "o0"."Discount", "o0"."Quantity", "o0"."UnitPrice", "o"."CustomerID"
    FROM "Orders" AS "o"
    LEFT JOIN "Order Details" AS "o0" ON "o"."OrderID" = "o0"."OrderID"
    WHERE FALSE
) AS "s" ON "c"."CustomerID" = "s"."CustomerID"
-- test: SelectMany_without_result_selector_collection_navigation_composed
-- statement
SELECT "o"."CustomerID"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
-- test: SelectMany_without_result_selector_naked_collection_navigation
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
-- test: Select_GetValueOrDefault_on_DateTime
-- statement
SELECT "o"."OrderDate"
FROM "Orders" AS "o"
-- test: Select_GetValueOrDefault_on_DateTime_with_null_values
-- statement
SELECT "o"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
-- test: Select_anonymous_bool_constant_true
-- statement
SELECT "c"."CustomerID", TRUE AS "ConstantTrue"
FROM "Customers" AS "c"
-- test: Select_anonymous_conditional_expression
-- statement
SELECT "p"."ProductID", "p"."UnitsInStock" > 0 AS "IsAvailable"
FROM "Products" AS "p"
-- test: Select_anonymous_constant_in_expression
-- statement
SELECT "c"."CustomerID", CHAR_LENGTH("c"."CustomerID") + 5 AS "Expression"
FROM "Customers" AS "c"
-- test: Select_anonymous_empty
-- statement
SELECT 1
FROM "Customers" AS "c"
-- test: Select_anonymous_literal
-- statement
SELECT 10 AS "X"
FROM "Customers" AS "c"
-- test: Select_anonymous_nested
-- statement
SELECT "c"."City", "c"."Country"
FROM "Customers" AS "c"
-- test: Select_anonymous_one
-- statement
SELECT "c"."City"
FROM "Customers" AS "c"
-- test: Select_anonymous_three
-- statement
SELECT "c"."City", "c"."Phone", "c"."Country"
FROM "Customers" AS "c"
-- test: Select_anonymous_two
-- statement
SELECT "c"."City", "c"."Phone"
FROM "Customers" AS "c"
-- test: Select_anonymous_with_object
-- statement
SELECT "c"."City", "c"."CustomerID", "c"."Address", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: Select_bool_closure
-- statement
SELECT 1
FROM "Customers" AS "c"
-- statement
SELECT 1
FROM "Customers" AS "c"
-- test: Select_bool_closure_with_order_by_property_with_cast_to_nullable
-- test: Select_bool_closure_with_order_parameter_with_cast_to_nullable
-- statement
@boolean='False'

SELECT @boolean
FROM "Customers" AS "c"
-- test: Select_bool_constant
-- statement
SELECT CASE
    WHEN "c"."CustomerID" = 'ALFKI' THEN TRUE
    ELSE FALSE
END
FROM "Customers" AS "c"
-- test: Select_byte_constant
-- statement
SELECT CASE
    WHEN "c"."CustomerID" = 'ALFKI' THEN 1
    ELSE 2
END
FROM "Customers" AS "c"
-- test: Select_chained_entity_navigation_doesnt_materialize_intermittent_entities
-- statement
SELECT "o"."OrderID", "c"."CustomerID", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
LEFT JOIN "Orders" AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
ORDER BY "o"."OrderID", "c"."CustomerID"
-- test: Select_conditional_drops_false
-- statement
SELECT CASE
    WHEN (MOD("o"."OrderID", 2)) = 0 THEN "o"."OrderID"
    ELSE -"o"."OrderID"
END
FROM "Orders" AS "o"
-- test: Select_conditional_flatten_nested_results
-- statement
SELECT CASE
    WHEN (MOD("o"."OrderID", 2)) = 0 AND (MOD("o"."OrderID", 5)) = 0 THEN -"o"."OrderID"
    ELSE "o"."OrderID"
END
FROM "Orders" AS "o"
-- test: Select_conditional_flatten_nested_tests
-- statement
SELECT CASE
    WHEN (MOD("o"."OrderID", 2)) <> 0 THEN "o"."OrderID"
    ELSE -"o"."OrderID"
END
FROM "Orders" AS "o"
-- test: Select_conditional_terminates_at_true
-- statement
SELECT CASE
    WHEN (MOD("o"."OrderID", 2)) = 0 THEN "o"."OrderID"
    ELSE 0
END
FROM "Orders" AS "o"
-- test: Select_conditional_with_null_comparison_in_test
-- statement
SELECT CASE
    WHEN "o"."CustomerID" IS NULL THEN TRUE
    ELSE "o"."OrderID" < 100
END
FROM "Orders" AS "o"
WHERE "o"."CustomerID" = 'ALFKI'
-- test: Select_constant_int
-- statement
SELECT 0
FROM "Customers" AS "c"
-- test: Select_constant_null_string
-- statement
SELECT CAST(NULL AS VARCHAR)
FROM "Customers" AS "c"
-- test: Select_customer_identity
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: Select_customer_table
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: Select_datetime_DayOfWeek_component
-- statement
SELECT "o"."OrderDate"
FROM "Orders" AS "o"
-- test: Select_datetime_Ticks_component
-- statement
SELECT "o"."OrderDate"
FROM "Orders" AS "o"
-- test: Select_datetime_TimeOfDay_component
-- statement
SELECT "o"."OrderDate"
FROM "Orders" AS "o"
-- test: Select_datetime_day_component
-- statement
SELECT CAST(EXTRACT(DAY FROM "o"."OrderDate") AS INTEGER)
FROM "Orders" AS "o"
-- test: Select_datetime_day_of_year_component
-- statement
SELECT CAST(EXTRACT(DOY FROM "o"."OrderDate") AS INTEGER)
FROM "Orders" AS "o"
-- test: Select_datetime_hour_component
-- statement
SELECT CAST(EXTRACT(HOUR FROM "o"."OrderDate") AS INTEGER)
FROM "Orders" AS "o"
-- test: Select_datetime_millisecond_component
-- statement
SELECT "o"."OrderDate"
FROM "Orders" AS "o"
-- test: Select_datetime_minute_component
-- statement
SELECT CAST(EXTRACT(MINUTE FROM "o"."OrderDate") AS INTEGER)
FROM "Orders" AS "o"
-- test: Select_datetime_month_component
-- statement
SELECT CAST(EXTRACT(MONTH FROM "o"."OrderDate") AS INTEGER)
FROM "Orders" AS "o"
-- test: Select_datetime_second_component
-- statement
SELECT CAST(EXTRACT(SECOND FROM "o"."OrderDate") AS INTEGER)
FROM "Orders" AS "o"
-- test: Select_datetime_year_component
-- statement
SELECT CAST(EXTRACT(YEAR FROM "o"."OrderDate") AS INTEGER)
FROM "Orders" AS "o"
-- test: Select_entity_compared_to_null
-- statement
SELECT "c"."CustomerID" IS NULL
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
WHERE "o"."CustomerID" = 'ALFKI'
-- test: Select_into
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: Select_local
-- statement
@x='10'

SELECT @x
FROM "Customers" AS "c"
-- test: Select_nested_collection
-- statement
SELECT "c"."CustomerID", "o0"."OrderID"
FROM "Customers" AS "c"
LEFT JOIN (
    SELECT "o"."OrderID", "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE CAST(EXTRACT(YEAR FROM "o"."OrderDate") AS INTEGER) = 1997
) AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE "c"."City" = 'London'
ORDER BY "c"."CustomerID", "o0"."OrderID"
-- test: Select_nested_collection_count_using_anonymous_type
-- statement
SELECT (
    SELECT COUNT(*)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID") AS "Count"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
-- test: Select_nested_collection_deep
-- statement
SELECT "c"."CustomerID", "s"."OrderID", "s"."OrderID0", "s"."OrderID00"
FROM "Customers" AS "c"
LEFT JOIN LATERAL (
    SELECT "o"."OrderID", "o1"."OrderID" AS "OrderID0", "o1"."OrderID0" AS "OrderID00"
    FROM "Orders" AS "o"
    LEFT JOIN LATERAL (
        SELECT "o"."OrderID", "o0"."OrderID" AS "OrderID0"
        FROM "Orders" AS "o0"
        WHERE "o"."CustomerID" = "c"."CustomerID"
    ) AS "o1" ON TRUE
    WHERE "o"."CustomerID" = "c"."CustomerID" AND CAST(EXTRACT(YEAR FROM "o"."OrderDate") AS INTEGER) = 1997
) AS "s" ON TRUE
WHERE "c"."City" = 'London'
ORDER BY "c"."CustomerID", "s"."OrderID", "s"."OrderID00"
-- test: Select_nested_collection_deep_distinct_no_identifiers
-- statement
SELECT "c0"."City", "s"."OrderID", "s"."OrderID0", "s"."OrderID00"
FROM (
    SELECT DISTINCT "c"."City"
    FROM "Customers" AS "c"
    WHERE "c"."City" = 'London'
) AS "c0"
LEFT JOIN LATERAL (
    SELECT "o0"."OrderID", "o2"."OrderID" AS "OrderID0", "o2"."OrderID0" AS "OrderID00"
    FROM (
        SELECT DISTINCT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
        FROM "Orders" AS "o"
        WHERE ("o"."CustomerID" = "c0"."City" OR ("o"."CustomerID" IS NULL AND "c0"."City" IS NULL)) AND CAST(EXTRACT(YEAR FROM "o"."OrderDate") AS INTEGER) = 1997
    ) AS "o0"
    LEFT JOIN LATERAL (
        SELECT "o0"."OrderID", "o1"."OrderID" AS "OrderID0"
        FROM "Orders" AS "o1"
        WHERE "o0"."CustomerID" = "c0"."City" OR ("o0"."CustomerID" IS NULL AND "c0"."City" IS NULL)
    ) AS "o2" ON TRUE
) AS "s" ON TRUE
ORDER BY "c0"."City", "s"."OrderID", "s"."OrderID00"
-- test: Select_nested_collection_multi_level
-- statement
SELECT "c"."CustomerID", "o1"."Date", "o1"."OrderID"
FROM "Customers" AS "c"
LEFT JOIN (
    SELECT "o0"."Date", "o0"."OrderID", "o0"."CustomerID"
    FROM (
        SELECT "o"."OrderDate" AS "Date", "o"."OrderID", "o"."CustomerID", ROW_NUMBER() OVER(PARTITION BY "o"."CustomerID" ORDER BY "o"."OrderID") AS "row"
        FROM "Orders" AS "o"
        WHERE "o"."OrderID" < 10500
    ) AS "o0"
    WHERE "o0"."row" <= 3
) AS "o1" ON "c"."CustomerID" = "o1"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."CustomerID", "o1"."CustomerID", "o1"."OrderID"
-- test: Select_nested_collection_multi_level2
-- statement
SELECT (
    SELECT "o"."OrderDate"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND "o"."OrderID" < 10500
    ORDER BY "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY) AS "OrderDates"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."CustomerID"
-- test: Select_nested_collection_multi_level3
-- statement
SELECT (
    SELECT "o"."OrderDate"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" < 10500 AND "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY) AS "OrderDates"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."CustomerID"
-- test: Select_nested_collection_multi_level4
-- statement
SELECT COALESCE((
    SELECT (
        SELECT COUNT(*)
        FROM "Order Details" AS "o0"
        WHERE "o"."OrderID" = "o0"."OrderID" AND "o0"."OrderID" > 10)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND "o"."OrderID" < 10500
    ORDER BY "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY), 0) AS "Order"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."CustomerID"
-- test: Select_nested_collection_multi_level5
-- statement
SELECT COALESCE((
    SELECT COALESCE((
        SELECT "o0"."ProductID"
        FROM "Order Details" AS "o0"
        WHERE "o"."OrderID" = "o0"."OrderID" AND ("o0"."OrderID" <> (
            SELECT COUNT(*)
            FROM "Orders" AS "o1"
            WHERE "c"."CustomerID" = "o1"."CustomerID") OR (
            SELECT COUNT(*)
            FROM "Orders" AS "o1"
            WHERE "c"."CustomerID" = "o1"."CustomerID") IS NULL)
        ORDER BY "o0"."OrderID", "o0"."ProductID"
        FETCH FIRST 1 ROWS ONLY), 0)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND "o"."OrderID" < 10500
    ORDER BY "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY), 0) AS "Order"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."CustomerID"
-- test: Select_nested_collection_multi_level6
-- statement
SELECT COALESCE((
    SELECT COALESCE((
        SELECT "o0"."ProductID"
        FROM "Order Details" AS "o0"
        WHERE "o"."OrderID" = "o0"."OrderID" AND "o0"."OrderID" <> CHAR_LENGTH("c"."CustomerID")
        ORDER BY "o0"."OrderID", "o0"."ProductID"
        FETCH FIRST 1 ROWS ONLY), 0)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND "o"."OrderID" < 10500
    ORDER BY "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY), 0) AS "Order"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."CustomerID"
-- test: Select_non_matching_value_types_from_anonymous_type_introduces_explicit_cast
-- statement
SELECT CAST("o"."OrderID" AS BIGINT) AS "LongOrder", CAST("o"."OrderID" AS SMALLINT) AS "ShortOrder", "o"."OrderID" AS "Order"
FROM "Orders" AS "o"
WHERE "o"."CustomerID" = 'ALFKI'
ORDER BY "o"."OrderID"
-- test: Select_non_matching_value_types_from_binary_expression_introduces_explicit_cast
-- statement
SELECT CAST("o"."OrderID" + "o"."OrderID" AS BIGINT)
FROM "Orders" AS "o"
WHERE "o"."CustomerID" = 'ALFKI'
ORDER BY "o"."OrderID"
-- test: Select_non_matching_value_types_from_binary_expression_nested_introduces_top_level_explicit_cast
-- statement
SELECT CAST(CAST("o"."OrderID" AS BIGINT) + CAST("o"."OrderID" AS BIGINT) AS SMALLINT)
FROM "Orders" AS "o"
WHERE "o"."CustomerID" = 'ALFKI'
ORDER BY "o"."OrderID"
-- test: Select_non_matching_value_types_from_length_introduces_explicit_cast
-- statement
SELECT CAST(CHAR_LENGTH("o"."CustomerID") AS BIGINT)
FROM "Orders" AS "o"
WHERE "o"."CustomerID" = 'ALFKI'
ORDER BY "o"."OrderID"
-- test: Select_non_matching_value_types_from_method_call_introduces_explicit_cast
-- statement
SELECT CAST(ABS("o"."OrderID") AS BIGINT)
FROM "Orders" AS "o"
WHERE "o"."CustomerID" = 'ALFKI'
ORDER BY "o"."OrderID"
-- test: Select_non_matching_value_types_from_unary_expression_introduces_explicit_cast1
-- statement
SELECT CAST(-"o"."OrderID" AS BIGINT)
FROM "Orders" AS "o"
WHERE "o"."CustomerID" = 'ALFKI'
ORDER BY "o"."OrderID"
-- test: Select_non_matching_value_types_from_unary_expression_introduces_explicit_cast2
-- statement
SELECT -CAST("o"."OrderID" AS BIGINT)
FROM "Orders" AS "o"
WHERE "o"."CustomerID" = 'ALFKI'
ORDER BY "o"."OrderID"
-- test: Select_non_matching_value_types_int_to_long_introduces_explicit_cast
-- statement
SELECT CAST("o"."OrderID" AS BIGINT)
FROM "Orders" AS "o"
WHERE "o"."CustomerID" = 'ALFKI'
ORDER BY "o"."OrderID"
-- test: Select_non_matching_value_types_int_to_nullable_int_doesnt_introduce_explicit_cast
-- statement
SELECT "o"."OrderID"
FROM "Orders" AS "o"
WHERE "o"."CustomerID" = 'ALFKI'
ORDER BY "o"."OrderID"
-- test: Select_non_matching_value_types_nullable_int_to_int_doesnt_introduce_explicit_cast
-- statement
SELECT "o"."EmployeeID"
FROM "Orders" AS "o"
WHERE "o"."CustomerID" = 'ALFKI'
ORDER BY "o"."OrderID"
-- test: Select_non_matching_value_types_nullable_int_to_long_introduces_explicit_cast
-- statement
SELECT CAST("o"."EmployeeID" AS BIGINT)
FROM "Orders" AS "o"
WHERE "o"."CustomerID" = 'ALFKI'
ORDER BY "o"."OrderID"
-- test: Select_over_10_nested_ternary_condition
-- statement
SELECT CASE
    WHEN "c"."CustomerID" = '1' THEN '01'
    WHEN "c"."CustomerID" = '2' THEN '02'
    WHEN "c"."CustomerID" = '3' THEN '03'
    WHEN "c"."CustomerID" = '4' THEN '04'
    WHEN "c"."CustomerID" = '5' THEN '05'
    WHEN "c"."CustomerID" = '6' THEN '06'
    WHEN "c"."CustomerID" = '7' THEN '07'
    WHEN "c"."CustomerID" = '8' THEN '08'
    WHEN "c"."CustomerID" = '9' THEN '09'
    WHEN "c"."CustomerID" = '10' THEN '10'
    WHEN "c"."CustomerID" = '11' THEN '11'
END
FROM "Customers" AS "c"
-- test: Select_project_filter
-- statement
SELECT "c"."CompanyName"
FROM "Customers" AS "c"
WHERE "c"."City" = 'London'
-- test: Select_project_filter2
-- statement
SELECT "c"."City"
FROM "Customers" AS "c"
WHERE "c"."City" = 'London'
-- test: Select_scalar
-- statement
SELECT "c"."City"
FROM "Customers" AS "c"
-- test: Select_scalar_primitive
-- statement
SELECT "e"."EmployeeID"
FROM "Employees" AS "e"
-- test: Select_scalar_primitive_after_take
-- statement
@p='9'

SELECT "e"."EmployeeID"
FROM "Employees" AS "e"
FETCH FIRST @p ROWS ONLY
-- test: Select_short_constant
-- statement
SELECT CASE
    WHEN "c"."CustomerID" = 'ALFKI' THEN 1
    ELSE 2
END
FROM "Customers" AS "c"
-- test: Select_with_complex_expression_that_can_be_funcletized
-- statement
SELECT POSITION('' IN "c"."Region") - 1
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: Select_with_multiple_Take
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
FETCH FIRST 3 ROWS ONLY
-- test: Set_operation_in_pending_collection
-- statement
@p='5'

SELECT "c0"."CustomerID", "u"."OrderID"
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    ORDER BY "c"."CustomerID"
    FETCH FIRST @p ROWS ONLY
) AS "c0"
LEFT JOIN LATERAL (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    WHERE "o"."CustomerID" = "c0"."CustomerID"
    UNION
    SELECT "o0"."OrderID"
    FROM "Orders" AS "o0"
    WHERE "o0"."CustomerID" = "c0"."CustomerID"
) AS "u" ON TRUE
ORDER BY "c0"."CustomerID"
-- test: Take_on_correlated_collection_in_first
-- statement
SELECT "c1"."CustomerID", "s"."Title", "s"."OrderID", "s"."CustomerID"
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    WHERE STARTS_WITH("c"."CustomerID", 'F')
    ORDER BY "c"."CustomerID"
    FETCH FIRST 1 ROWS ONLY
) AS "c1"
LEFT JOIN LATERAL (
    SELECT CASE
        WHEN "o0"."CustomerID" = "c0"."CustomerID" OR ("o0"."CustomerID" IS NULL AND "c0"."CustomerID" IS NULL) THEN 'A'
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
-- test: Take_on_top_level_and_on_collection_projection_with_outer_apply
-- statement
SELECT "o2"."OrderID", "o2"."OrderDate", "s"."OrderID", "s"."ProductID", "s"."Discontinued", "s"."ProductName", "s"."SupplierID", "s"."UnitPrice", "s"."UnitsInStock", "s"."UnitPrice0", "s"."ProductID0"
FROM (
    SELECT "o"."OrderID", "o"."OrderDate"
    FROM "Orders" AS "o"
    WHERE STARTS_WITH("o"."CustomerID", 'F')
    ORDER BY "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY
) AS "o2"
LEFT JOIN LATERAL (
    SELECT "o1"."OrderID", "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock", "o1"."UnitPrice" AS "UnitPrice0", "o1"."ProductID" AS "ProductID0"
    FROM (
        SELECT "o0"."OrderID", "o0"."ProductID", "o0"."UnitPrice"
        FROM "Order Details" AS "o0"
        WHERE "o2"."OrderID" = "o0"."OrderID"
        ORDER BY "o0"."OrderID" DESC
        OFFSET 0 ROWS FETCH NEXT 10 ROWS ONLY
    ) AS "o1"
    INNER JOIN "Products" AS "p" ON "o1"."ProductID" = "p"."ProductID"
) AS "s" ON TRUE
ORDER BY "o2"."OrderID", "s"."OrderID" DESC, "s"."ProductID0"
-- test: Ternary_in_client_eval_assigns_correct_types
-- statement
SELECT "o"."CustomerID", "o"."OrderDate" IS NOT NULL, "o"."OrderDate", "o"."OrderID" - 10000, "o"."OrderDate" IS NULL
FROM "Orders" AS "o"
WHERE "o"."OrderID" < 10300
ORDER BY "o"."OrderID"
-- test: ToList_Count_in_projection_works
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", (
    SELECT COUNT(*)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID") AS "Count"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
-- test: Using_enumerable_parameter_in_projection
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'F')
-- test: VisitLambda_should_not_be_visited_trivially
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE STARTS_WITH("o"."CustomerID", 'A')
