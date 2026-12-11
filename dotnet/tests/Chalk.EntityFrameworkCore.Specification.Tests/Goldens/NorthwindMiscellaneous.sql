-- test: Add_minutes_on_constant_value
-- statement
SELECT TIMESTAMPADD(MICROSECOND, CAST(ROUND(CAST(MOD("o"."OrderID", 25) AS DOUBLE) * 60000000E0) AS BIGINT), TIMESTAMP '1900-01-01 00:00:00') AS "Test"
FROM "Orders" AS "o"
WHERE "o"."OrderID" < 10500
ORDER BY "o"."OrderID"
-- test: All_client
-- test: All_client_and_server_top_level
-- test: All_client_or_server_top_level
-- test: All_on_distinct
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE NOT (COALESCE(1 IN (
    SELECT "o"."EmployeeID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
), FALSE))
-- test: All_top_level
-- statement
SELECT NOT EXISTS (
    SELECT 1
    FROM "Customers" AS "c"
    WHERE NOT (STARTS_WITH("c"."ContactName", 'A')))
-- test: All_top_level_column
-- statement
SELECT NOT EXISTS (
    SELECT 1
    FROM "Customers" AS "c"
    WHERE NOT (STARTS_WITH("c"."ContactName", "c"."ContactName")))
-- test: All_top_level_subquery
-- statement
SELECT NOT EXISTS (
    SELECT 1
    FROM "Customers" AS "c"
    WHERE NOT EXISTS (
        SELECT 1
        FROM "Customers" AS "c0"
        WHERE EXISTS (
            SELECT 1
            FROM "Customers" AS "c1"
            WHERE "c"."CustomerID" = "c1"."CustomerID")))
-- test: All_top_level_subquery_ef_property
-- statement
SELECT NOT EXISTS (
    SELECT 1
    FROM "Customers" AS "c"
    WHERE NOT EXISTS (
        SELECT 1
        FROM "Customers" AS "c0"
        WHERE EXISTS (
            SELECT 1
            FROM "Customers" AS "c1"
            WHERE "c"."CustomerID" = "c1"."CustomerID")))
-- test: Anonymous_complex_distinct_orderby
-- statement
SELECT "c0"."A"
FROM (
    SELECT DISTINCT "c"."CustomerID" || COALESCE("c"."City", '') AS "A"
    FROM "Customers" AS "c"
) AS "c0"
ORDER BY "c0"."A"
-- test: Anonymous_complex_distinct_result
-- statement
SELECT COUNT(*)
FROM (
    SELECT DISTINCT "c"."CustomerID" || COALESCE("c"."City", '') AS "A"
    FROM "Customers" AS "c"
    WHERE STARTS_WITH("c"."CustomerID" || COALESCE("c"."City", ''), 'A')
) AS "c0"
-- test: Anonymous_complex_distinct_where
-- statement
SELECT DISTINCT "c"."CustomerID" || COALESCE("c"."City", '') AS "A"
FROM "Customers" AS "c"
WHERE ("c"."CustomerID" || COALESCE("c"."City", '')) = 'ALFKIBerlin'
-- test: Anonymous_complex_orderby
-- statement
SELECT "c"."CustomerID" || COALESCE("c"."City", '') AS "A"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID" || COALESCE("c"."City", '')
-- test: Anonymous_member_distinct_orderby
-- statement
SELECT "c0"."CustomerID"
FROM (
    SELECT DISTINCT "c"."CustomerID"
    FROM "Customers" AS "c"
) AS "c0"
ORDER BY "c0"."CustomerID"
-- test: Anonymous_member_distinct_result
-- statement
SELECT COUNT(*)
FROM (
    SELECT DISTINCT "c"."CustomerID"
    FROM "Customers" AS "c"
    WHERE STARTS_WITH("c"."CustomerID", 'A')
) AS "c0"
-- test: Anonymous_member_distinct_where
-- statement
SELECT DISTINCT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: Anonymous_projection_skip_empty_collection_FirstOrDefault
-- statement
@p='0'

SELECT "o1"."OrderID", "o1"."CustomerID", "o1"."EmployeeID", "o1"."OrderDate"
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    WHERE "c"."CustomerID" = 'FISSA'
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
-- test: Anonymous_projection_skip_take_empty_collection_FirstOrDefault
-- statement
@p='0'
@p1='1'

SELECT "o1"."OrderID", "o1"."CustomerID", "o1"."EmployeeID", "o1"."OrderDate"
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    WHERE "c"."CustomerID" = 'FISSA'
    OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY
) AS "c0"
LEFT JOIN (
    SELECT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
    FROM (
        SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", ROW_NUMBER() OVER(PARTITION BY "o"."CustomerID" ORDER BY "o"."OrderID") AS "row"
        FROM "Orders" AS "o"
    ) AS "o0"
    WHERE "o0"."row" <= 1
) AS "o1" ON "c0"."CustomerID" = "o1"."CustomerID"
-- test: Anonymous_projection_take_empty_collection_FirstOrDefault
-- statement
@p='1'

SELECT "o1"."OrderID", "o1"."CustomerID", "o1"."EmployeeID", "o1"."OrderDate"
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    WHERE "c"."CustomerID" = 'FISSA'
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
-- test: Anonymous_subquery_orderby
-- statement
SELECT (
    SELECT "o1"."OrderDate"
    FROM "Orders" AS "o1"
    WHERE "c"."CustomerID" = "o1"."CustomerID"
    ORDER BY "o1"."OrderID" DESC
    FETCH FIRST 1 ROWS ONLY) AS "A"
FROM "Customers" AS "c"
WHERE (
    SELECT COUNT(*)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID") > 1
ORDER BY (
    SELECT "o0"."OrderDate"
    FROM "Orders" AS "o0"
    WHERE "c"."CustomerID" = "o0"."CustomerID"
    ORDER BY "o0"."OrderID" DESC
    FETCH FIRST 1 ROWS ONLY)
-- test: Any_nested
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE STARTS_WITH("o"."CustomerID", 'A'))
-- test: Any_nested2
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE ("c"."City" <> 'London' OR "c"."City" IS NULL) AND EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE STARTS_WITH("o"."CustomerID", 'A'))
-- test: Any_nested3
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE STARTS_WITH("o"."CustomerID", 'A')) AND ("c"."City" <> 'London' OR "c"."City" IS NULL)
-- test: Any_nested_negated
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE NOT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE STARTS_WITH("o"."CustomerID", 'A'))
-- test: Any_nested_negated2
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE ("c"."City" <> 'London' OR "c"."City" IS NULL) AND NOT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE STARTS_WITH("o"."CustomerID", 'ABC'))
-- test: Any_nested_negated3
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE NOT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE STARTS_WITH("o"."CustomerID", 'ABC')) AND ("c"."City" <> 'London' OR "c"."City" IS NULL)
-- test: Any_on_distinct
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND ("o"."EmployeeID" <> 1 OR "o"."EmployeeID" IS NULL))
-- test: Any_predicate
-- statement
SELECT EXISTS (
    SELECT 1
    FROM "Customers" AS "c"
    WHERE STARTS_WITH("c"."ContactName", 'A'))
-- test: Any_simple
-- statement
SELECT EXISTS (
    SELECT 1
    FROM "Customers" AS "c")
-- test: Any_with_multiple_conditions_still_uses_exists
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = 'London' AND EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND "o"."EmployeeID" = 1)
-- test: AsEnumerable_over_string
-- statement
SELECT "c"."City"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
-- test: AsQueryable_in_query_server_evals
-- statement
SELECT "c"."CustomerID", "o1"."OrderDate", "o1"."OrderID"
FROM "Customers" AS "c"
LEFT JOIN (
    SELECT "o0"."OrderDate", "o0"."OrderID", "o0"."CustomerID"
    FROM (
        SELECT "o"."OrderDate", "o"."OrderID", "o"."CustomerID", ROW_NUMBER() OVER(PARTITION BY "o"."CustomerID" ORDER BY "o"."OrderID") AS "row"
        FROM "Orders" AS "o"
        WHERE CAST(EXTRACT(YEAR FROM "o"."OrderDate") AS INTEGER) = 1998
    ) AS "o0"
    WHERE "o0"."row" <= 1
) AS "o1" ON "c"."CustomerID" = "o1"."CustomerID"
ORDER BY "c"."CustomerID", "o1"."CustomerID", "o1"."OrderID"
-- test: Can_cast_CreateQuery_result_to_IQueryable_T_bug_1730
-- test: Can_convert_manually_build_expression_with_default
-- statement
SELECT COUNT(*)
FROM "Customers" AS "c"
WHERE "c"."City" IS NOT NULL
-- statement
SELECT COUNT(*)
FROM "Customers" AS "c"
WHERE "c"."City" IS NOT NULL
-- test: Captured_variable_from_switch_case_pattern_matching
-- statement
@customerId='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @customerId
-- test: Cast_results_to_object
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: Cast_to_object_over_parameter_directly_in_lambda
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
-- test: Checked_context_with_arithmetic_does_not_fail
-- statement
SELECT "o"."OrderID", "o"."ProductID", "o"."Discount", "o"."Quantity", "o"."UnitPrice"
FROM "Order Details" AS "o"
WHERE ("o"."Quantity" + 1) = 5 AND ("o"."Quantity" - 1) = 3 AND ("o"."Quantity" * 1) = "o"."Quantity"
ORDER BY "o"."OrderID"
-- test: Checked_context_with_case_to_same_nullable_type_does_not_fail
-- statement
SELECT MAX("o"."Quantity")
FROM "Order Details" AS "o"
-- test: Client_OrderBy_GroupBy_Group_ordering_works
-- test: Client_code_unknown_method
-- test: Client_code_using_instance_in_anonymous_type
-- test: Client_code_using_instance_in_static_method
-- test: Client_code_using_instance_method_throws
-- test: Coalesce_Correct_Multiple_Same_TypeMapping
-- statement
SELECT COALESCE(CAST("e"."ReportsTo" AS BIGINT) + 1, CAST("e"."ReportsTo" AS BIGINT) + 2, CAST("e"."ReportsTo" AS BIGINT) + 3)
FROM "Employees" AS "e"
ORDER BY "e"."EmployeeID"
-- test: Coalesce_Correct_TypeMapping_String
-- statement
SELECT COALESCE("c"."Region", 'no region specified')
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
-- test: Collection_navigation_equal_to_null_for_subquery
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE NOT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
-- test: Collection_navigation_equal_to_null_for_subquery_using_ElementAtOrDefault_constant_one
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE NOT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID"
    OFFSET 1 ROWS)
-- test: Collection_navigation_equal_to_null_for_subquery_using_ElementAtOrDefault_constant_zero
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE NOT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
-- test: Collection_navigation_equal_to_null_for_subquery_using_ElementAtOrDefault_parameter
-- statement
@prm='2'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE NOT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID"
    OFFSET @prm ROWS)
-- test: Collection_navigation_equality_rewrite_for_subquery
-- test: Collection_projection_after_DefaultIfEmpty
-- statement
SELECT "c0"."CustomerID", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM (
    SELECT 1
) AS "e"
LEFT JOIN (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    WHERE "c"."City" = 'Seattle'
) AS "c0" ON TRUE
LEFT JOIN "Orders" AS "o" ON "c0"."CustomerID" = "o"."CustomerID"
ORDER BY "c0"."CustomerID"
-- test: Collection_projection_skip
-- statement
@p='5'

SELECT "o1"."OrderID", "o1"."CustomerID", "o1"."EmployeeID", "o1"."OrderDate", "o0"."OrderID", "o0"."ProductID", "o0"."Discount", "o0"."Quantity", "o0"."UnitPrice"
FROM (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" < 10300
    ORDER BY "o"."OrderID"
    OFFSET @p ROWS
) AS "o1"
LEFT JOIN "Order Details" AS "o0" ON "o1"."OrderID" = "o0"."OrderID"
ORDER BY "o1"."OrderID", "o0"."OrderID"
-- test: Collection_projection_skip_take
-- statement
@p='5'
@p1='10'

SELECT "o1"."OrderID", "o1"."CustomerID", "o1"."EmployeeID", "o1"."OrderDate", "o0"."OrderID", "o0"."ProductID", "o0"."Discount", "o0"."Quantity", "o0"."UnitPrice"
FROM (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" < 10300
    ORDER BY "o"."OrderID"
    OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY
) AS "o1"
LEFT JOIN "Order Details" AS "o0" ON "o1"."OrderID" = "o0"."OrderID"
ORDER BY "o1"."OrderID", "o0"."OrderID"
-- test: Collection_projection_take
-- statement
@p='10'

SELECT "o1"."OrderID", "o1"."CustomerID", "o1"."EmployeeID", "o1"."OrderDate", "o0"."OrderID", "o0"."ProductID", "o0"."Discount", "o0"."Quantity", "o0"."UnitPrice"
FROM (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" < 10300
    ORDER BY "o"."OrderID"
    FETCH FIRST @p ROWS ONLY
) AS "o1"
LEFT JOIN "Order Details" AS "o0" ON "o1"."OrderID" = "o0"."OrderID"
ORDER BY "o1"."OrderID", "o0"."OrderID"
-- test: Column_access_inside_subquery_predicate
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = 'ALFKI')
-- test: Compare_collection_navigation_with_itself
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
-- test: Compare_two_collection_navigations_using_equals
-- statement
SELECT "c"."CustomerID" AS "Id1", "c0"."CustomerID" AS "Id2"
FROM "Customers" AS "c"
CROSS JOIN "Customers" AS "c0"
WHERE "c"."CustomerID" = 'ALFKI' AND "c0"."CustomerID" = 'ALFKI' AND "c"."CustomerID" = "c0"."CustomerID"
-- test: Compare_two_collection_navigations_with_different_property_chains
-- statement
SELECT "c"."CustomerID" AS "Id1", "o"."OrderID" AS "Id2"
FROM "Customers" AS "c"
CROSS JOIN "Orders" AS "o"
LEFT JOIN "Customers" AS "c0" ON "o"."CustomerID" = "c0"."CustomerID"
WHERE "c"."CustomerID" = 'ALFKI' AND "c"."CustomerID" = "c0"."CustomerID"
ORDER BY "c"."CustomerID", "o"."OrderID"
-- test: Compare_two_collection_navigations_with_different_query_sources
-- statement
SELECT "c"."CustomerID" AS "Id1", "c0"."CustomerID" AS "Id2"
FROM "Customers" AS "c"
CROSS JOIN "Customers" AS "c0"
WHERE "c"."CustomerID" = 'ALFKI' AND "c0"."CustomerID" = 'ALFKI' AND "c"."CustomerID" = "c0"."CustomerID"
-- test: Comparing_collection_navigation_to_null
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE FALSE
-- test: Comparing_collection_navigation_to_null_complex
-- statement
SELECT "o"."ProductID", "o"."OrderID"
FROM "Order Details" AS "o"
INNER JOIN "Orders" AS "o0" ON "o"."OrderID" = "o0"."OrderID"
LEFT JOIN "Customers" AS "c" ON "o0"."CustomerID" = "c"."CustomerID"
WHERE "o"."OrderID" < 10250 AND "c"."CustomerID" IS NOT NULL
ORDER BY "o"."OrderID", "o"."ProductID"
-- test: Comparing_different_entity_types_using_Equals
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
CROSS JOIN "Orders" AS "o"
WHERE FALSE
-- test: Comparing_entities_using_Equals
-- statement
SELECT "c"."CustomerID" AS "Id1", "c0"."CustomerID" AS "Id2"
FROM "Customers" AS "c"
CROSS JOIN "Customers" AS "c0"
WHERE STARTS_WITH("c"."CustomerID", 'ALFKI') AND "c"."CustomerID" = "c0"."CustomerID"
ORDER BY "c"."CustomerID"
-- test: Comparing_entity_to_null_using_Equals
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."CustomerID"
-- test: Comparing_navigations_using_Equals
-- statement
SELECT "o"."OrderID" AS "Id1", "o0"."OrderID" AS "Id2"
FROM "Orders" AS "o"
CROSS JOIN "Orders" AS "o0"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
LEFT JOIN "Customers" AS "c0" ON "o0"."CustomerID" = "c0"."CustomerID"
WHERE STARTS_WITH("o"."CustomerID", 'A') AND ("c"."CustomerID" = "c0"."CustomerID" OR ("c"."CustomerID" IS NULL AND "c0"."CustomerID" IS NULL))
ORDER BY "o"."OrderID", "o0"."OrderID"
-- test: Comparing_navigations_using_static_Equals
-- statement
SELECT "o"."OrderID" AS "Id1", "o0"."OrderID" AS "Id2"
FROM "Orders" AS "o"
CROSS JOIN "Orders" AS "o0"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
LEFT JOIN "Customers" AS "c0" ON "o0"."CustomerID" = "c0"."CustomerID"
WHERE STARTS_WITH("o"."CustomerID", 'A') AND ("c"."CustomerID" = "c0"."CustomerID" OR ("c"."CustomerID" IS NULL AND "c0"."CustomerID" IS NULL))
ORDER BY "o"."OrderID", "o0"."OrderID"
-- test: Comparing_non_matching_collection_navigations_using_Equals
-- statement
SELECT "c"."CustomerID" AS "Id1", "o"."OrderID" AS "Id2"
FROM "Customers" AS "c"
CROSS JOIN "Orders" AS "o"
WHERE FALSE
-- test: Comparing_non_matching_entities_using_Equals
-- statement
SELECT "c"."CustomerID" AS "Id1", "o"."OrderID" AS "Id2"
FROM "Customers" AS "c"
CROSS JOIN "Orders" AS "o"
WHERE FALSE
-- test: Comparing_to_fixed_string_parameter
-- statement
@prefix='A'

SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", @prefix)
-- test: Compiler_generated_local_closure_produces_valid_parameter_name
-- statement
@customerId='ALFKI'
@details_City='Berlin'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @customerId AND "c"."City" = @details_City
-- test: Complex_nested_query_doesnt_try_binding_to_grandparent_when_parent_returns_complex_result
-- statement
SELECT "c"."CustomerID", "o1"."InnerOrder", "o1"."Id", "o1"."OrderID"
FROM "Customers" AS "c"
LEFT JOIN LATERAL (
    SELECT (
        SELECT COUNT(*)
        FROM "Orders" AS "o0"
        WHERE "c"."CustomerID" = "o0"."CustomerID") AS "InnerOrder", "c"."CustomerID" AS "Id", "o"."OrderID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
) AS "o1" ON TRUE
WHERE "c"."CustomerID" = 'ALFKI'
ORDER BY "c"."CustomerID"
-- test: Complex_nested_query_properly_binds_to_grandparent_when_parent_returns_scalar_result
-- statement
SELECT "c"."CustomerID", (
    SELECT COUNT(*)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND (
        SELECT COUNT(*)
        FROM "Orders" AS "o0"
        WHERE "c"."CustomerID" = "o0"."CustomerID") > 0) AS "OuterOrders"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: Complex_query_with_repeated_nested_query_model_compiles_correctly
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI' AND EXISTS (
    SELECT 1
    FROM "Customers" AS "c0"
    WHERE EXISTS (
        SELECT 1
        FROM "Customers" AS "c1"
        WHERE EXISTS (
            SELECT 1
            FROM (
                SELECT 1
                FROM "Customers" AS "c2"
                ORDER BY "c2"."CustomerID"
                FETCH FIRST 10 ROWS ONLY
            ) AS "c3")))
-- test: Complex_query_with_repeated_query_model_compiles_correctly
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI' AND EXISTS (
    SELECT 1
    FROM "Customers" AS "c0"
    WHERE EXISTS (
        SELECT 1
        FROM "Customers" AS "c1"))
-- test: Concat_constant_string_int
-- statement
SELECT '-' || CAST("o"."OrderID" AS VARCHAR)
FROM "Orders" AS "o"
-- test: Concat_int_string
-- statement
SELECT COALESCE("o"."CustomerID", '') || CAST("o"."OrderID" AS VARCHAR)
FROM "Orders" AS "o"
-- test: Concat_parameter_string_int
-- statement
@parameter='-'

SELECT @parameter || CAST("o"."OrderID" AS VARCHAR)
FROM "Orders" AS "o"
-- test: Concat_string_int
-- statement
SELECT CAST("o"."OrderID" AS VARCHAR) || COALESCE("o"."CustomerID", '')
FROM "Orders" AS "o"
-- test: Contains_on_distinct
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE 1 IN (
    SELECT "o"."EmployeeID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
)
-- test: Contains_over_concatenated_column_and_constant
-- statement
@data1='ALFKISomeConstant'
@data2='ANATRSomeConstant'
@data3='ALFKIX'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" || 'SomeConstant' IN (@data1, @data2, @data3)
-- test: Contains_over_concatenated_column_and_parameter
-- statement
@someVariable='SomeVariable'
@data1='ALFKISomeVariable'
@data2='ANATRSomeVariable'
@data3='ALFKIX'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" || @someVariable IN (@data1, @data2, @data3)
-- test: Contains_over_concatenated_columns_both_fixed_length
-- statement
@data1='ALFKIALFKI'
@data2='ALFKI'
@data3='ANATRAna Trujillo Emparedados y helados'
@data4='ANATRANATR'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
WHERE COALESCE("o"."CustomerID", '') || COALESCE("c"."CustomerID", '') IN (@data1, @data2, @data3, @data4)
-- test: Contains_over_concatenated_columns_with_different_sizes
-- statement
@data1='ALFKIAlfreds Futterkiste'
@data2='ANATRAna Trujillo Emparedados y helados'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" || "c"."CompanyName" IN (@data1, @data2)
-- test: Contains_over_concatenated_parameter_and_constant
-- statement
@Contains='True'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE @Contains
-- test: Contains_with_DateTime_Date
-- statement
@dates1='1996-07-04T00:00:00.0000000'
@dates2='1996-07-16T00:00:00.0000000'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE FLOOR("o"."OrderDate" TO DAY) IN (@dates1, @dates2)
-- statement
@dates1='1996-07-04T00:00:00.0000000'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE FLOOR("o"."OrderDate" TO DAY) = @dates1
-- test: Contains_with_subquery_involving_join_binds_to_correct_table
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderID" > 11000 AND "o"."OrderID" IN (
    SELECT "o0"."OrderID"
    FROM "Order Details" AS "o0"
    INNER JOIN "Products" AS "p" ON "o0"."ProductID" = "p"."ProductID"
    WHERE "p"."ProductName" = 'Chai'
)
-- test: Context_based_client_method
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: Convert_to_nullable_on_nullable_value_is_ignored
-- statement
SELECT "o"."OrderDate"
FROM "Orders" AS "o"
-- test: Correlated_collection_with_distinct_without_default_identifiers_projecting_columns
-- statement
SELECT "c"."CustomerID", "o0"."First", "o0"."Second"
FROM "Customers" AS "c"
LEFT JOIN LATERAL (
    SELECT DISTINCT "o"."OrderID" AS "First", "o"."OrderDate" AS "Second"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
) AS "o0" ON TRUE
ORDER BY "c"."CustomerID"
-- test: Correlated_collection_with_distinct_without_default_identifiers_projecting_columns_with_navigation
-- statement
SELECT "c"."CustomerID", "s"."First", "s"."Second", "s"."Third"
FROM "Customers" AS "c"
LEFT JOIN LATERAL (
    SELECT DISTINCT "o"."OrderID" AS "First", "o"."OrderDate" AS "Second", "c0"."City" AS "Third"
    FROM "Orders" AS "o"
    LEFT JOIN "Customers" AS "c0" ON "o"."CustomerID" = "c0"."CustomerID"
    WHERE "c"."CustomerID" = "o"."CustomerID"
) AS "s" ON TRUE
ORDER BY "c"."CustomerID", "s"."First", "s"."Second"
-- test: DTO_complex_distinct_orderby
-- statement
SELECT "c0"."Property"
FROM (
    SELECT DISTINCT "c"."CustomerID" || COALESCE("c"."City", '') AS "Property"
    FROM "Customers" AS "c"
) AS "c0"
ORDER BY "c0"."Property"
-- test: DTO_complex_distinct_result
-- statement
SELECT COUNT(*)
FROM (
    SELECT DISTINCT "c"."CustomerID" || COALESCE("c"."City", '') AS "Property"
    FROM "Customers" AS "c"
    WHERE STARTS_WITH("c"."CustomerID" || COALESCE("c"."City", ''), 'A')
) AS "c0"
-- test: DTO_complex_distinct_where
-- statement
SELECT DISTINCT "c"."CustomerID" || COALESCE("c"."City", '') AS "Property"
FROM "Customers" AS "c"
WHERE ("c"."CustomerID" || COALESCE("c"."City", '')) = 'ALFKIBerlin'
-- test: DTO_complex_orderby
-- statement
SELECT "c"."CustomerID" || COALESCE("c"."City", '') AS "Property"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID" || COALESCE("c"."City", '')
-- test: DTO_member_distinct_orderby
-- statement
SELECT "c0"."Property"
FROM (
    SELECT DISTINCT "c"."CustomerID" AS "Property"
    FROM "Customers" AS "c"
) AS "c0"
ORDER BY "c0"."Property"
-- test: DTO_member_distinct_result
-- statement
SELECT COUNT(*)
FROM (
    SELECT DISTINCT "c"."CustomerID" AS "Property"
    FROM "Customers" AS "c"
    WHERE STARTS_WITH("c"."CustomerID", 'A')
) AS "c0"
-- test: DTO_member_distinct_where
-- statement
SELECT DISTINCT "c"."CustomerID" AS "Property"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: DTO_subquery_orderby
-- statement
SELECT (
    SELECT "o1"."OrderDate"
    FROM "Orders" AS "o1"
    WHERE "c"."CustomerID" = "o1"."CustomerID"
    ORDER BY "o1"."OrderID" DESC
    FETCH FIRST 1 ROWS ONLY) AS "Property"
FROM "Customers" AS "c"
WHERE (
    SELECT COUNT(*)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID") > 1
ORDER BY (
    SELECT "o0"."OrderDate"
    FROM "Orders" AS "o0"
    WHERE "c"."CustomerID" = "o0"."CustomerID"
    ORDER BY "o0"."OrderID" DESC
    FETCH FIRST 1 ROWS ONLY)
-- test: DefaultIfEmpty_Sum_over_collection_navigation
-- statement
SELECT "c"."CustomerID", (
    SELECT COALESCE(SUM(COALESCE("o0"."OrderID", 0)), 0)
    FROM (
        SELECT 1
    ) AS "e"
    LEFT JOIN (
        SELECT "o"."OrderID"
        FROM "Orders" AS "o"
        WHERE "c"."CustomerID" = "o"."CustomerID"
    ) AS "o0" ON TRUE) AS "Sum"
FROM "Customers" AS "c"
-- test: DefaultIfEmpty_in_subquery
-- statement
SELECT "c"."CustomerID", "o"."OrderID"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE "o"."OrderID" IS NOT NULL
-- test: DefaultIfEmpty_in_subquery_nested
-- statement
SELECT "c"."CustomerID", "s"."OrderID", "o1"."OrderDate"
FROM "Customers" AS "c"
CROSS JOIN (
    SELECT "o0"."OrderID"
    FROM (
        SELECT 1
    ) AS "e"
    LEFT JOIN (
        SELECT "o"."OrderID"
        FROM "Orders" AS "o"
        WHERE "o"."OrderID" > 11050
    ) AS "o0" ON TRUE
) AS "s"
LEFT JOIN "Orders" AS "o1" ON "c"."CustomerID" = "o1"."CustomerID"
WHERE "c"."City" = 'Seattle' AND "s"."OrderID" IS NOT NULL AND "o1"."OrderID" IS NOT NULL
ORDER BY "s"."OrderID", "o1"."OrderDate"
-- test: DefaultIfEmpty_in_subquery_nested_filter_order_comparison
-- statement
SELECT "c"."CustomerID", "s"."OrderID", "o2"."OrderDate"
FROM "Customers" AS "c"
CROSS JOIN (
    SELECT "o0"."OrderID"
    FROM (
        SELECT 1
    ) AS "e"
    LEFT JOIN (
        SELECT "o"."OrderID"
        FROM "Orders" AS "o"
        WHERE "o"."OrderID" > 11050
    ) AS "o0" ON TRUE
) AS "s"
LEFT JOIN LATERAL (
    SELECT "o1"."OrderID", "o1"."OrderDate"
    FROM "Orders" AS "o1"
    WHERE "o1"."OrderID" <= (CHAR_LENGTH("c"."CustomerID") + 10250)
) AS "o2" ON TRUE
WHERE "c"."City" = 'Seattle' AND "s"."OrderID" IS NOT NULL AND "o2"."OrderID" IS NOT NULL
ORDER BY "s"."OrderID", "o2"."OrderDate"
-- test: DefaultIfEmpty_in_subquery_not_correlated
-- statement
SELECT "c"."CustomerID", "s"."OrderID"
FROM "Customers" AS "c"
CROSS JOIN (
    SELECT "o0"."OrderID"
    FROM (
        SELECT 1
    ) AS "e"
    LEFT JOIN (
        SELECT "o"."OrderID"
        FROM "Orders" AS "o"
        WHERE "o"."OrderID" > 15000
    ) AS "o0" ON TRUE
) AS "s"
-- test: DefaultIfEmpty_over_empty_collection_followed_by_projecting_constant
-- statement
SELECT '520'
FROM (
    SELECT 1
) AS "e"
LEFT JOIN (
    SELECT 1
    FROM "Customers" AS "c"
    WHERE FALSE
) AS "c0" ON TRUE
FETCH FIRST 1 ROWS ONLY
-- test: DefaultIfEmpty_top_level
-- statement
SELECT "e1"."EmployeeID", "e1"."City", "e1"."Country", "e1"."FirstName", "e1"."ReportsTo", "e1"."Title"
FROM (
    SELECT 1
) AS "e0"
LEFT JOIN (
    SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
    FROM "Employees" AS "e"
    WHERE "e"."EmployeeID" = 4294967295
) AS "e1" ON TRUE
-- test: DefaultIfEmpty_top_level_arg
-- test: DefaultIfEmpty_top_level_arg_followed_by_projecting_constant
-- test: DefaultIfEmpty_top_level_followed_by_constant_Select
-- statement
SELECT 'Foo'
FROM (
    SELECT 1
) AS "e0"
LEFT JOIN (
    SELECT 1
    FROM "Employees" AS "e"
    WHERE "e"."EmployeeID" = 4294967295
) AS "e1" ON TRUE
-- test: DefaultIfEmpty_top_level_positive
-- statement
SELECT "e1"."EmployeeID", "e1"."City", "e1"."Country", "e1"."FirstName", "e1"."ReportsTo", "e1"."Title"
FROM (
    SELECT 1
) AS "e0"
LEFT JOIN (
    SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
    FROM "Employees" AS "e"
    WHERE "e"."EmployeeID" > 0
) AS "e1" ON TRUE
-- test: DefaultIfEmpty_top_level_preceded_by_constant_Select
-- statement
SELECT "e1"."c"
FROM (
    SELECT 1
) AS "e0"
LEFT JOIN (
    SELECT 'Foo' AS "c"
    FROM "Employees" AS "e"
    WHERE "e"."EmployeeID" = 4294967295
) AS "e1" ON TRUE
-- test: DefaultIfEmpty_top_level_projection
-- statement
SELECT COALESCE("e1"."EmployeeID", 0)
FROM (
    SELECT 1
) AS "e0"
LEFT JOIN (
    SELECT "e"."EmployeeID"
    FROM "Employees" AS "e"
    WHERE "e"."EmployeeID" = 4294967295
) AS "e1" ON TRUE
-- test: DefaultIfEmpty_without_group_join
-- statement
SELECT "c0"."CustomerID"
FROM (
    SELECT 1
) AS "e"
LEFT JOIN (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    WHERE "c"."City" = 'London'
) AS "c0" ON TRUE
WHERE "c0"."CustomerID" IS NOT NULL
-- test: Dependent_to_principal_navigation_equal_to_null_for_subquery
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE (
    SELECT "c0"."CustomerID"
    FROM "Orders" AS "o"
    LEFT JOIN "Customers" AS "c0" ON "o"."CustomerID" = "c0"."CustomerID"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY) IS NULL
-- test: Distinct_Skip
-- statement
@p='5'

SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM (
    SELECT DISTINCT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
) AS "c0"
ORDER BY "c0"."CustomerID"
OFFSET @p ROWS
-- test: Distinct_Skip_Take
-- statement
@p='5'
@p1='10'

SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM (
    SELECT DISTINCT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
) AS "c0"
ORDER BY "c0"."ContactName"
OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY
-- test: Distinct_Take
-- statement
@p='5'

SELECT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM (
    SELECT DISTINCT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
) AS "o0"
ORDER BY "o0"."OrderID"
FETCH FIRST @p ROWS ONLY
-- test: Distinct_Take_Count
-- statement
@p='5'

SELECT COUNT(*)
FROM (
    SELECT DISTINCT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    FETCH FIRST @p ROWS ONLY
) AS "o0"
-- test: Distinct_followed_by_ordering_on_condition
-- statement
@searchTerm='c'
@p='5'

SELECT "c0"."City"
FROM (
    SELECT DISTINCT "c"."City"
    FROM "Customers" AS "c"
    WHERE "c"."CustomerID" NOT IN ('VAFFE', 'DRACD')
) AS "c0"
ORDER BY POSITION(@searchTerm IN "c0"."City") - 1, "c0"."City"
FETCH FIRST @p ROWS ONLY
-- test: EF_Property_include_on_incorrect_property_throws
-- test: Entity_equality_contains_with_list_of_null
-- statement
@entity_equality_customers_CustomerID1='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @entity_equality_customers_CustomerID1
-- test: Entity_equality_local
-- statement
@entity_equality_local_CustomerID='ANATR'

SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @entity_equality_local_CustomerID
-- test: Entity_equality_local_composite_key
-- statement
@entity_equality_local_OrderID='10248' (Nullable = true)
@entity_equality_local_ProductID='11' (Nullable = true)

SELECT "o"."OrderID", "o"."ProductID", "o"."Discount", "o"."Quantity", "o"."UnitPrice"
FROM "Order Details" AS "o"
WHERE "o"."OrderID" = @entity_equality_local_OrderID AND "o"."ProductID" = @entity_equality_local_ProductID
-- test: Entity_equality_local_double_check
-- statement
@entity_equality_local_CustomerID='ANATR'

SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @entity_equality_local_CustomerID AND @entity_equality_local_CustomerID = "c"."CustomerID"
-- test: Entity_equality_local_inline
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ANATR'
-- test: Entity_equality_local_inline_composite_key
-- statement
SELECT "o"."OrderID", "o"."ProductID", "o"."Discount", "o"."Quantity", "o"."UnitPrice"
FROM "Order Details" AS "o"
WHERE "o"."OrderID" = 10248 AND "o"."ProductID" = 11
-- test: Entity_equality_not_null
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
-- test: Entity_equality_not_null_composite_key
-- statement
SELECT "o"."OrderID", "o"."ProductID", "o"."Discount", "o"."Quantity", "o"."UnitPrice"
FROM "Order Details" AS "o"
-- test: Entity_equality_null
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE FALSE
-- test: Entity_equality_null_composite_key
-- statement
SELECT "o"."OrderID", "o"."ProductID", "o"."Discount", "o"."Quantity", "o"."UnitPrice"
FROM "Order Details" AS "o"
WHERE FALSE
-- test: Entity_equality_on_subquery_with_null_check
-- statement
SELECT "c"."CustomerID", NOT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID") OR NOT EXISTS (
    SELECT 1
    FROM "Orders" AS "o0"
    WHERE "c"."CustomerID" = "o0"."CustomerID"), (
    SELECT "o1"."OrderDate"
    FROM "Orders" AS "o1"
    WHERE "c"."CustomerID" = "o1"."CustomerID"
    ORDER BY "o1"."OrderID"
    FETCH FIRST 1 ROWS ONLY)
FROM "Customers" AS "c"
-- test: Entity_equality_orderby
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
-- test: Entity_equality_orderby_descending_composite_key
-- statement
SELECT "o"."OrderID", "o"."ProductID", "o"."Discount", "o"."Quantity", "o"."UnitPrice"
FROM "Order Details" AS "o"
ORDER BY "o"."OrderID" DESC, "o"."ProductID" DESC
-- test: Entity_equality_orderby_descending_subquery_composite_key
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
ORDER BY (
    SELECT "o0"."OrderID"
    FROM "Order Details" AS "o0"
    WHERE "o"."OrderID" = "o0"."OrderID"
    FETCH FIRST 1 ROWS ONLY) DESC, (
    SELECT "o1"."ProductID"
    FROM "Order Details" AS "o1"
    WHERE "o"."OrderID" = "o1"."OrderID"
    FETCH FIRST 1 ROWS ONLY) DESC
-- test: Entity_equality_self
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
-- test: Entity_equality_through_DTO_projection
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
WHERE "c"."CustomerID" IS NOT NULL
-- test: Entity_equality_through_include
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE FALSE
-- test: Entity_equality_through_nested_anonymous_type_projection
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
WHERE "c"."CustomerID" IS NOT NULL
-- test: Entity_equality_through_subquery
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
-- test: Entity_equality_through_subquery_composite_key
-- test: Entity_equality_with_null_coalesce_client_side
-- statement
@entity_equality_a_CustomerID='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @entity_equality_a_CustomerID
-- test: Environment_newline_is_funcletized
-- statement
@NewLine='
'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE POSITION(@NewLine IN "c"."CustomerID") > 0
-- test: Filter_coalesce_operator
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE COALESCE("c"."ContactName", "c"."CompanyName") = 'Liz Nixon'
-- test: FirstOrDefault_with_predicate_nested
-- statement
SELECT "c"."CustomerID", (
    SELECT "o"."OrderDate"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    FETCH FIRST 1 ROWS ONLY) AS "OrderDate"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'F')
ORDER BY "c"."CustomerID"
-- test: First_client_predicate
-- test: First_on_collection_in_projection
-- statement
SELECT "c"."CustomerID", CASE
    WHEN EXISTS (
        SELECT 1
        FROM "Orders" AS "o"
        WHERE "c"."CustomerID" = "o"."CustomerID") THEN (
        SELECT "o0"."OrderDate"
        FROM "Orders" AS "o0"
        WHERE "c"."CustomerID" = "o0"."CustomerID"
        FETCH FIRST 1 ROWS ONLY)
END AS "OrderDate"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'F')
ORDER BY "c"."CustomerID"
-- test: Funcletize_conditional_with_evaluatable_test
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: Handle_materialization_properly_when_more_than_two_query_sources_are_involved
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
CROSS JOIN "Orders" AS "o"
CROSS JOIN "Employees" AS "e"
ORDER BY "c"."CustomerID"
FETCH FIRST 1 ROWS ONLY
-- test: IQueryable_captured_variable
-- statement
SELECT COUNT(*)
FROM "Customers" AS "c"
WHERE (
    SELECT COUNT(*)
    FROM "Orders" AS "o") = 2
-- test: Include_with_orderby_skip_preserves_ordering
-- statement
@p='40'
@p1='5'

SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    WHERE "c"."CustomerID" NOT IN ('VAFFE', 'DRACD')
    ORDER BY "c"."City", "c"."CustomerID"
    OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY
) AS "c0"
LEFT JOIN "Orders" AS "o" ON "c0"."CustomerID" = "o"."CustomerID"
ORDER BY "c0"."City", "c0"."CustomerID"
-- test: Inner_parameter_in_nested_lambdas_gets_preserved
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE (
    SELECT COUNT(*)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID") > 0
-- test: Int16_parameter_can_be_used_for_int_column
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderID" = 10300
-- test: Join_Customers_Orders_Orders_Skip_Take_Same_Properties
-- statement
@p='10'
@p1='5'

SELECT "o"."OrderID", "c"."CustomerID" AS "CustomerIDA", "c0"."CustomerID" AS "CustomerIDB", "c"."ContactName" AS "ContactNameA", "c0"."ContactName" AS "ContactNameB"
FROM "Orders" AS "o"
INNER JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
INNER JOIN "Customers" AS "c0" ON "o"."CustomerID" = "c0"."CustomerID"
ORDER BY "o"."OrderID"
OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY
-- test: Join_Customers_Orders_Projection_With_String_Concat_Skip_Take
-- statement
@p='10'
@p1='5'

SELECT (COALESCE("c"."ContactName", '') || ' ') || COALESCE("c"."ContactTitle", '') AS "Contact", "o"."OrderID"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
ORDER BY "o"."OrderID"
OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY
-- test: Join_Customers_Orders_Skip_Take
-- statement
@p='10'
@p1='5'

SELECT "c"."ContactName", "o"."OrderID"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
ORDER BY "o"."OrderID"
OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY
-- test: Join_Customers_Orders_Skip_Take_followed_by_constant_projection
-- statement
@p='10'
@p1='5'

SELECT 'Foo'
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
ORDER BY "o"."OrderID"
OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY
-- test: Join_OrderBy_Count
-- statement
SELECT COUNT(*)
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
-- test: Join_Where_Count
-- statement
SELECT COUNT(*)
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: Join_take_count_works
-- statement
@p='5'

SELECT COUNT(*)
FROM (
    SELECT 1
    FROM "Orders" AS "o"
    INNER JOIN (
        SELECT "c"."CustomerID"
        FROM "Customers" AS "c"
        WHERE "c"."CustomerID" = 'ALFKI'
    ) AS "c0" ON "o"."CustomerID" = "c0"."CustomerID"
    WHERE "o"."OrderID" > 690 AND "o"."OrderID" < 710
    FETCH FIRST @p ROWS ONLY
) AS "s"
-- test: Join_with_DefaultIfEmpty_on_both_sources
-- statement
SELECT "e1"."EmployeeID", "e1"."City", "e1"."Country", "e1"."FirstName", "e1"."ReportsTo", "e1"."Title"
FROM (
    SELECT 1
) AS "e0"
LEFT JOIN (
    SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
    FROM "Employees" AS "e"
    WHERE "e"."EmployeeID" = 4294967295
) AS "e1" ON TRUE
INNER JOIN (
    SELECT "e4"."EmployeeID"
    FROM (
        SELECT 1
    ) AS "e3"
    LEFT JOIN (
        SELECT "e2"."EmployeeID"
        FROM "Employees" AS "e2"
        WHERE "e2"."EmployeeID" = 4294967295
    ) AS "e4" ON TRUE
) AS "s" ON "e1"."EmployeeID" = "s"."EmployeeID"
-- test: Join_with_entity_equality_local_on_both_sources
-- statement
@entity_equality_local_CustomerID='ANATR'

SELECT "c"."CustomerID"
FROM "Customers" AS "c"
INNER JOIN (
    SELECT "c0"."CustomerID"
    FROM "Customers" AS "c0"
    WHERE "c0"."CustomerID" = @entity_equality_local_CustomerID
) AS "c1" ON "c"."CustomerID" = "c1"."CustomerID"
WHERE "c"."CustomerID" = @entity_equality_local_CustomerID
-- test: Late_subquery_pushdown
-- statement
SELECT "o"."CustomerID"
FROM "Orders" AS "o"
WHERE EXISTS (
    SELECT 1
    FROM (
        SELECT "o0"."CustomerID"
        FROM "Orders" AS "o0"
        ORDER BY "o0"."CustomerID"
        FETCH FIRST 100 ROWS ONLY
    ) AS "o1"
    WHERE "o1"."CustomerID" = "o"."CustomerID" OR ("o1"."CustomerID" IS NULL AND "o"."CustomerID" IS NULL))
-- test: Let_any_subquery_anonymous
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "o"."CustomerID" = "c"."CustomerID") AS "hasOrders"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."CustomerID"
-- test: Let_entity_equality_to_null
-- statement
SELECT "c"."CustomerID", (
    SELECT "o0"."OrderDate"
    FROM "Orders" AS "o0"
    WHERE "c"."CustomerID" = "o0"."CustomerID"
    ORDER BY "o0"."OrderDate"
    FETCH FIRST 1 ROWS ONLY) AS "OrderDate"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A') AND EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
-- test: Let_entity_equality_to_other_entity
-- statement
SELECT "c"."CustomerID", (
    SELECT "o0"."OrderDate"
    FROM "Orders" AS "o0"
    WHERE "c"."CustomerID" = "o0"."CustomerID"
    ORDER BY "o0"."OrderDate"
    FETCH FIRST 1 ROWS ONLY) AS "A"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A') AND ((
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderDate"
    FETCH FIRST 1 ROWS ONLY) <> 0 OR (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderDate"
    FETCH FIRST 1 ROWS ONLY) IS NULL)
-- test: Let_subquery_with_multiple_occurrences
-- statement
SELECT (
    SELECT COUNT(*)
    FROM "Order Details" AS "o1"
    WHERE "o"."OrderID" = "o1"."OrderID" AND "o1"."Quantity" < 10) AS "Count"
FROM "Orders" AS "o"
WHERE EXISTS (
    SELECT 1
    FROM "Order Details" AS "o0"
    WHERE "o"."OrderID" = "o0"."OrderID" AND "o0"."Quantity" < 10)
-- test: Lifting_when_subquery_nested_order_by_anonymous
-- statement
@p='2'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
INNER JOIN (
    SELECT DISTINCT "c1"."CustomerID"
    FROM (
        SELECT "c"."CustomerID"
        FROM "Customers" AS "c"
        ORDER BY "c"."CustomerID"
        FETCH FIRST @p ROWS ONLY
    ) AS "c1"
    CROSS JOIN "Customers" AS "c0"
) AS "s" ON "o"."CustomerID" = "s"."CustomerID"
ORDER BY "s"."CustomerID"
-- test: Lifting_when_subquery_nested_order_by_simple
-- statement
@p='2'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
INNER JOIN (
    SELECT DISTINCT "c1"."CustomerID"
    FROM (
        SELECT "c"."CustomerID"
        FROM "Customers" AS "c"
        ORDER BY "c"."CustomerID"
        FETCH FIRST @p ROWS ONLY
    ) AS "c1"
    CROSS JOIN "Customers" AS "c0"
) AS "s" ON "o"."CustomerID" = "s"."CustomerID"
ORDER BY "s"."CustomerID"
-- test: Load_should_track_results
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: Local_dictionary
-- statement
@p='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @p
FETCH FIRST 2 ROWS ONLY
-- test: Manual_expression_tree_typed_null_equality
-- statement
SELECT "c"."City"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
WHERE "o"."OrderID" < 10300
-- test: Max_on_empty_sequence_throws
-- statement
SELECT (
    SELECT MAX("o"."OrderID")
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID") AS "Max"
FROM "Customers" AS "c"
-- test: MemberInitExpression_NewExpression_is_funcletized_even_when_bindings_are_not_evaluatable
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
-- test: Mixed_sync_async_in_query_cache
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: Mixed_sync_async_query
-- test: Multiple_context_instances
-- test: Multiple_context_instances_2
-- test: Multiple_context_instances_parameter
-- test: Multiple_context_instances_set
-- test: Multiple_joins_Where_Order_Any
-- statement
SELECT EXISTS (
    SELECT 1
    FROM "Customers" AS "c"
    INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
    INNER JOIN "Order Details" AS "o0" ON "o"."OrderID" = "o0"."OrderID"
    WHERE "c"."City" = 'London')
-- test: Navigation_inside_interpolated_string_is_expanded
-- statement
SELECT "c"."City"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
-- test: No_orderby_added_for_client_side_GroupJoin_dependent_to_principal_LOJ
-- test: No_orderby_added_for_client_side_GroupJoin_dependent_to_principal_LOJ_with_additional_join_condition1
-- test: No_orderby_added_for_client_side_GroupJoin_dependent_to_principal_LOJ_with_additional_join_condition2
-- test: No_orderby_added_for_fully_translated_manually_constructed_LOJ
-- statement
SELECT "e"."City" AS "City1", "e0"."City" AS "City2"
FROM "Employees" AS "e"
LEFT JOIN "Employees" AS "e0" ON "e"."EmployeeID" = "e0"."ReportsTo"
-- test: Non_nullable_property_through_optional_navigation
-- statement
SELECT CHAR_LENGTH("c"."Region") AS "Length"
FROM "Customers" AS "c"
-- test: Null_Coalesce_Short_Circuit
-- statement
SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region", FALSE AS "Test"
FROM (
    SELECT DISTINCT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
) AS "c0"
-- test: Null_Coalesce_Short_Circuit_with_server_correlated_leftover
-- statement
SELECT FALSE AS "Result"
FROM "Customers" AS "c"
-- test: Null_parameter_name_works
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE FALSE
-- test: OrderBy
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
-- test: OrderByDescending
-- statement
SELECT "c"."City"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID" DESC
-- test: OrderByDescending_ThenBy
-- statement
SELECT "c"."City"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID" DESC, "c"."Country"
-- test: OrderByDescending_ThenByDescending
-- statement
SELECT "c"."City"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID" DESC, "c"."Country" DESC
-- test: OrderBy_Dto_projection_skip_take
-- statement
@p='5'
@p1='10'

SELECT "c"."CustomerID" AS "Id"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY
-- test: OrderBy_Join
-- statement
SELECT "c"."CustomerID", "o"."OrderID"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
ORDER BY "c"."CustomerID"
-- test: OrderBy_OrderBy_same_column_different_direction
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."CustomerID" DESC
-- test: OrderBy_Select
-- statement
SELECT "c"."ContactName"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
-- test: OrderBy_SelectMany
-- statement
SELECT "c"."ContactName", "o0"."OrderID"
FROM "Customers" AS "c"
CROSS JOIN (
    SELECT "o"."OrderID", "o"."CustomerID"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    FETCH FIRST 3 ROWS ONLY
) AS "o0"
WHERE "c"."CustomerID" = "o0"."CustomerID"
ORDER BY "c"."CustomerID"
-- test: OrderBy_Take_Count
-- statement
@p='5'

SELECT COUNT(*)
FROM (
    SELECT 1
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    FETCH FIRST @p ROWS ONLY
) AS "o0"
-- test: OrderBy_ThenBy
-- statement
SELECT "c"."City"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID", "c"."Country"
-- test: OrderBy_ThenBy_Any
-- statement
SELECT EXISTS (
    SELECT 1
    FROM "Customers" AS "c")
-- test: OrderBy_ThenBy_predicate
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = 'London'
ORDER BY "c"."City", "c"."CustomerID"
-- test: OrderBy_ThenBy_same_column_different_direction
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."CustomerID"
-- test: OrderBy_anon
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
-- test: OrderBy_anon2
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
-- test: OrderBy_any
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND "o"."OrderID" > 11000), "c"."CustomerID"
-- test: OrderBy_arithmetic
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
ORDER BY "e"."EmployeeID" - "e"."EmployeeID"
-- test: OrderBy_client_mixed
-- test: OrderBy_coalesce_skip_take_distinct
-- statement
@p='5'
@p1='15'

SELECT DISTINCT "p0"."ProductID", "p0"."Discontinued", "p0"."ProductName", "p0"."SupplierID", "p0"."UnitPrice", "p0"."UnitsInStock"
FROM (
    SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
    FROM "Products" AS "p"
    ORDER BY COALESCE("p"."UnitPrice", 0.0)
    OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY
) AS "p0"
-- test: OrderBy_coalesce_skip_take_distinct_take
-- statement
@p='5'
@p1='15'

SELECT DISTINCT "p0"."ProductID", "p0"."Discontinued", "p0"."ProductName", "p0"."SupplierID", "p0"."UnitPrice", "p0"."UnitsInStock"
FROM (
    SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
    FROM "Products" AS "p"
    ORDER BY COALESCE("p"."UnitPrice", 0.0)
    OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY
) AS "p0"
FETCH FIRST @p ROWS ONLY
-- test: OrderBy_coalesce_take_distinct
-- statement
@p='15'

SELECT DISTINCT "p0"."ProductID", "p0"."Discontinued", "p0"."ProductName", "p0"."SupplierID", "p0"."UnitPrice", "p0"."UnitsInStock"
FROM (
    SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
    FROM "Products" AS "p"
    ORDER BY COALESCE("p"."UnitPrice", 0.0)
    FETCH FIRST @p ROWS ONLY
) AS "p0"
-- test: OrderBy_comparison_operator
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."Region" = 'ASK' AND "c"."Region" IS NOT NULL
-- test: OrderBy_condition_comparison
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
ORDER BY "p"."UnitsInStock" > 0, "p"."ProductID"
-- test: OrderBy_conditional_operator
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY CASE
    WHEN "c"."Region" IS NULL THEN 'ZZ'
    ELSE "c"."Region"
END, "c"."CustomerID"
-- test: OrderBy_conditional_operator_where_condition_false
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."City"
-- test: OrderBy_correlated_subquery1
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY EXISTS (
    SELECT 1
    FROM "Customers" AS "c0"
    WHERE "c0"."CustomerID" = "c"."CustomerID"), "c"."CustomerID"
-- test: OrderBy_correlated_subquery2
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderID" <= 10250 AND ((
    SELECT "c"."City"
    FROM "Customers" AS "c"
    ORDER BY EXISTS (
        SELECT 1
        FROM "Customers" AS "c0"
        WHERE "c0"."CustomerID" = 'ALFKI')
    FETCH FIRST 1 ROWS ONLY) <> 'Nowhere' OR (
    SELECT "c"."City"
    FROM "Customers" AS "c"
    ORDER BY EXISTS (
        SELECT 1
        FROM "Customers" AS "c0"
        WHERE "c0"."CustomerID" = 'ALFKI')
    FETCH FIRST 1 ROWS ONLY) IS NULL)
-- test: OrderBy_empty_list_contains
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: OrderBy_empty_list_does_not_contains
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: OrderBy_integer
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: OrderBy_multiple
-- statement
SELECT "c"."City"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."Country", "c"."City"
-- test: OrderBy_multiple_queries
-- test: OrderBy_null_coalesce_operator
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY COALESCE("c"."Region", 'ZZ'), "c"."CustomerID"
-- test: OrderBy_object_type_server_evals
-- statement
@p='0'
@p1='20'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
ORDER BY "o"."OrderID", "o"."OrderDate", "c"."CustomerID", "c"."City"
OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY
-- test: OrderBy_parameter
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: OrderBy_scalar_primitive
-- statement
SELECT "e"."EmployeeID"
FROM "Employees" AS "e"
ORDER BY "e"."EmployeeID"
-- test: OrderBy_shadow
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
ORDER BY "e"."Title", "e"."EmployeeID"
-- test: OrderBy_skip_skip_take
-- statement
@p='5'
@p1='8'
@p2='3'

SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    ORDER BY "c"."ContactTitle", "c"."ContactName"
    OFFSET @p ROWS
) AS "c0"
ORDER BY "c0"."ContactTitle", "c0"."ContactName"
OFFSET @p1 ROWS FETCH NEXT @p2 ROWS ONLY
-- test: OrderBy_skip_take
-- statement
@p='5'
@p1='8'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."ContactTitle", "c"."ContactName"
OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY
-- test: OrderBy_skip_take_distinct
-- statement
@p='5'
@p1='15'

SELECT DISTINCT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    ORDER BY "c"."ContactTitle", "c"."ContactName"
    OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY
) AS "c0"
-- test: OrderBy_skip_take_distinct_orderby_take
-- statement
@p='5'
@p1='15'
@p2='8'

SELECT "c1"."CustomerID", "c1"."Address", "c1"."City", "c1"."CompanyName", "c1"."ContactName", "c1"."ContactTitle", "c1"."Country", "c1"."Fax", "c1"."Phone", "c1"."PostalCode", "c1"."Region"
FROM (
    SELECT DISTINCT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM (
        SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
        FROM "Customers" AS "c"
        ORDER BY "c"."ContactTitle", "c"."ContactName"
        OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY
    ) AS "c0"
) AS "c1"
ORDER BY "c1"."ContactTitle"
FETCH FIRST @p2 ROWS ONLY
-- test: OrderBy_skip_take_skip_take_skip
-- statement
@p='5'
@p1='15'
@p2='2'
@p3='8'

SELECT "c1"."CustomerID", "c1"."Address", "c1"."City", "c1"."CompanyName", "c1"."ContactName", "c1"."ContactTitle", "c1"."Country", "c1"."Fax", "c1"."Phone", "c1"."PostalCode", "c1"."Region"
FROM (
    SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM (
        SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
        FROM "Customers" AS "c"
        ORDER BY "c"."ContactTitle", "c"."ContactName"
        OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY
    ) AS "c0"
    ORDER BY "c0"."ContactTitle", "c0"."ContactName"
    OFFSET @p2 ROWS FETCH NEXT @p3 ROWS ONLY
) AS "c1"
ORDER BY "c1"."ContactTitle", "c1"."ContactName"
OFFSET @p ROWS
-- test: OrderBy_skip_take_take
-- statement
@p='5'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."ContactTitle", "c"."ContactName"
OFFSET @p ROWS FETCH NEXT 3 ROWS ONLY
-- test: OrderBy_skip_take_take_take_take
-- statement
@p='5'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."ContactTitle", "c"."ContactName"
OFFSET @p ROWS FETCH NEXT 5 ROWS ONLY
-- test: OrderBy_ternary_conditions
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
ORDER BY CASE
    WHEN "p"."UnitsInStock" > 10 THEN "p"."ProductID" > 40
    ELSE "p"."ProductID" <= 40
END, "p"."ProductID"
-- test: OrderBy_true
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: Orderby_added_for_client_side_GroupJoin_principal_to_dependent_LOJ
-- test: Parameter_collection_Contains_with_projection_and_ordering
-- statement
@ids1='10248'
@ids2='10249'

SELECT "o"."Quantity" AS "Key", (
    SELECT MAX("o1"."OrderDate")
    FROM "Order Details" AS "o0"
    INNER JOIN "Orders" AS "o1" ON "o0"."OrderID" = "o1"."OrderID"
    WHERE "o0"."OrderID" IN (@ids1, @ids2) AND "o"."Quantity" = "o0"."Quantity") AS "MaxTimestamp"
FROM "Order Details" AS "o"
WHERE "o"."OrderID" IN (@ids1, @ids2)
GROUP BY "o"."Quantity"
ORDER BY (
    SELECT MAX("o1"."OrderDate")
    FROM "Order Details" AS "o0"
    INNER JOIN "Orders" AS "o1" ON "o0"."OrderID" = "o1"."OrderID"
    WHERE "o0"."OrderID" IN (@ids1, @ids2) AND "o"."Quantity" = "o0"."Quantity")
-- test: Parameter_extraction_can_throw_exception_from_user_code
-- test: Parameter_extraction_can_throw_exception_from_user_code_2
-- test: Parameter_extraction_short_circuits_1
-- statement
@dateFilter_Value_Month='7'
@dateFilter_Value_Year='1996'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderID" < 10400 AND "o"."OrderDate" IS NOT NULL AND CAST(EXTRACT(MONTH FROM "o"."OrderDate") AS INTEGER) = @dateFilter_Value_Month AND CAST(EXTRACT(YEAR FROM "o"."OrderDate") AS INTEGER) = @dateFilter_Value_Year
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderID" < 10400
-- test: Parameter_extraction_short_circuits_2
-- statement
@dateFilter_Value_Month='7'
@dateFilter_Value_Year='1996'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderID" < 10400 AND "o"."OrderDate" IS NOT NULL AND CAST(EXTRACT(MONTH FROM "o"."OrderDate") AS INTEGER) = @dateFilter_Value_Month AND CAST(EXTRACT(YEAR FROM "o"."OrderDate") AS INTEGER) = @dateFilter_Value_Year
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE FALSE
-- test: Parameter_extraction_short_circuits_3
-- statement
@dateFilter_Value_Month='7'
@dateFilter_Value_Year='1996'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderID" < 10400 OR ("o"."OrderDate" IS NOT NULL AND CAST(EXTRACT(MONTH FROM "o"."OrderDate") AS INTEGER) = @dateFilter_Value_Month AND CAST(EXTRACT(YEAR FROM "o"."OrderDate") AS INTEGER) = @dateFilter_Value_Year)
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
-- test: Pending_selector_in_cardinality_reducing_method_is_applied_before_expanding_collection_navigation_member
-- statement
SELECT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE (
        SELECT "c0"."CustomerID"
        FROM "Orders" AS "o0"
        LEFT JOIN "Customers" AS "c0" ON "o0"."CustomerID" = "c0"."CustomerID"
        WHERE "c"."CustomerID" = "o0"."CustomerID"
        ORDER BY "o0"."OrderDate"
        FETCH FIRST 1 ROWS ONLY) IS NOT NULL AND ((
        SELECT "c1"."CustomerID"
        FROM "Orders" AS "o1"
        LEFT JOIN "Customers" AS "c1" ON "o1"."CustomerID" = "c1"."CustomerID"
        WHERE "c"."CustomerID" = "o1"."CustomerID"
        ORDER BY "o1"."OrderDate"
        FETCH FIRST 1 ROWS ONLY) = "o"."CustomerID" OR ((
        SELECT "c1"."CustomerID"
        FROM "Orders" AS "o1"
        LEFT JOIN "Customers" AS "c1" ON "o1"."CustomerID" = "c1"."CustomerID"
        WHERE "c"."CustomerID" = "o1"."CustomerID"
        ORDER BY "o1"."OrderDate"
        FETCH FIRST 1 ROWS ONLY) IS NULL AND "o"."CustomerID" IS NULL)) AND "o"."OrderID" < 11000) AS "Complex"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'F')
ORDER BY "c"."CustomerID"
-- test: Perform_identity_resolution_reuses_same_instances
-- statement
SELECT "o"."OrderID"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE "c"."CustomerID" = 'ALFKI'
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

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
WHERE "o"."OrderID" IN (@orderIds1, @orderIds2, @orderIds3, @orderIds4, @orderIds5, @orderIds6, @orderIds7, @orderIds8, @orderIds9, @orderIds10)
-- test: Perform_identity_resolution_reuses_same_instances_across_joins
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate", "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM "Customers" AS "c"
INNER JOIN (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" < 10500
) AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
LEFT JOIN "Customers" AS "c0" ON "o0"."CustomerID" = "c0"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'A')
-- test: Projecting_collection_split
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'F')
ORDER BY "c"."CustomerID"
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", "c"."CustomerID"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'F')
ORDER BY "c"."CustomerID"
-- test: Projecting_collection_then_include_split
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'F')
ORDER BY "c"."CustomerID"
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", "c"."CustomerID"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'F')
ORDER BY "c"."CustomerID", "o"."OrderID"
-- statement
SELECT "o0"."OrderID", "o0"."ProductID", "o0"."Discount", "o0"."Quantity", "o0"."UnitPrice", "c"."CustomerID", "o"."OrderID"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
INNER JOIN "Order Details" AS "o0" ON "o"."OrderID" = "o0"."OrderID"
WHERE STARTS_WITH("c"."CustomerID", 'F')
ORDER BY "c"."CustomerID", "o"."OrderID"
-- test: Projection_null_coalesce_operator
-- statement
SELECT "c"."CustomerID", "c"."CompanyName", COALESCE("c"."Region", 'ZZ') AS "Region"
FROM "Customers" AS "c"
-- test: Projection_skip_collection_projection
-- statement
@p='5'

SELECT "o1"."OrderID", "o0"."ProductID", "o0"."OrderID"
FROM (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" < 10300
    ORDER BY "o"."OrderID"
    OFFSET @p ROWS
) AS "o1"
LEFT JOIN "Order Details" AS "o0" ON "o1"."OrderID" = "o0"."OrderID"
ORDER BY "o1"."OrderID", "o0"."OrderID"
-- test: Projection_skip_projection
-- statement
@p='5'

SELECT "c"."City"
FROM (
    SELECT "o"."OrderID", "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" < 10300
    ORDER BY "o"."OrderID"
    OFFSET @p ROWS
) AS "o0"
LEFT JOIN "Customers" AS "c" ON "o0"."CustomerID" = "c"."CustomerID"
ORDER BY "o0"."OrderID"
-- test: Projection_skip_take_collection_projection
-- statement
@p='5'
@p1='10'

SELECT "o1"."OrderID", "o0"."ProductID", "o0"."OrderID"
FROM (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" < 10300
    ORDER BY "o"."OrderID"
    OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY
) AS "o1"
LEFT JOIN "Order Details" AS "o0" ON "o1"."OrderID" = "o0"."OrderID"
ORDER BY "o1"."OrderID", "o0"."OrderID"
-- test: Projection_skip_take_projection
-- statement
@p='5'
@p1='10'

SELECT "c"."City"
FROM (
    SELECT "o"."OrderID", "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" < 10300
    ORDER BY "o"."OrderID"
    OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY
) AS "o0"
LEFT JOIN "Customers" AS "c" ON "o0"."CustomerID" = "c"."CustomerID"
ORDER BY "o0"."OrderID"
-- test: Projection_take_collection_projection
-- statement
@p='10'

SELECT "o1"."OrderID", "o0"."ProductID", "o0"."OrderID"
FROM (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" < 10300
    ORDER BY "o"."OrderID"
    FETCH FIRST @p ROWS ONLY
) AS "o1"
LEFT JOIN "Order Details" AS "o0" ON "o1"."OrderID" = "o0"."OrderID"
ORDER BY "o1"."OrderID", "o0"."OrderID"
-- test: Projection_take_projection
-- statement
@p='10'

SELECT "c"."City"
FROM (
    SELECT "o"."OrderID", "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" < 10300
    ORDER BY "o"."OrderID"
    FETCH FIRST @p ROWS ONLY
) AS "o0"
LEFT JOIN "Customers" AS "c" ON "o0"."CustomerID" = "c"."CustomerID"
ORDER BY "o0"."OrderID"
-- test: Query_composition_against_ienumerable_set
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
-- test: Query_expression_with_to_string_and_contains
-- test: Query_when_evaluatable_queryable_method_call_with_repository
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "o"."CustomerID" = "c"."CustomerID")
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "o"."CustomerID" = "c"."CustomerID")
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "o"."CustomerID" = "c"."CustomerID")
-- test: Queryable_nested_simple
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: Queryable_reprojection
-- test: Queryable_simple
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: Queryable_simple_anonymous
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: Queryable_simple_anonymous_projection_subquery
-- statement
@p='91'

SELECT "c"."City"
FROM "Customers" AS "c"
FETCH FIRST @p ROWS ONLY
-- test: Queryable_simple_anonymous_subquery
-- statement
@p='91'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
FETCH FIRST @p ROWS ONLY
-- test: SelectMany_Count
-- statement
SELECT COUNT(*)
FROM "Customers" AS "c"
CROSS JOIN "Orders" AS "o"
-- test: SelectMany_Joined
-- statement
SELECT "c"."ContactName", "o"."OrderDate"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
-- test: SelectMany_Joined_DefaultIfEmpty
-- statement
SELECT "c"."ContactName", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
-- test: SelectMany_Joined_DefaultIfEmpty2
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
-- test: SelectMany_Joined_DefaultIfEmpty3
-- statement
SELECT "o1"."OrderID", "o1"."CustomerID", "o1"."EmployeeID", "o1"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    WHERE EXISTS (
        SELECT 1
        FROM "Order Details" AS "o0"
        WHERE "o"."OrderID" = "o0"."OrderID")
) AS "o1" ON "c"."CustomerID" = "o1"."CustomerID"
-- test: SelectMany_Joined_Take
-- statement
SELECT "c"."ContactName", "o1"."OrderID", "o1"."CustomerID", "o1"."EmployeeID", "o1"."OrderDate"
FROM "Customers" AS "c"
INNER JOIN (
    SELECT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
    FROM (
        SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", ROW_NUMBER() OVER(PARTITION BY "o"."CustomerID" ORDER BY "o"."OrderID") AS "row"
        FROM "Orders" AS "o"
    ) AS "o0"
    WHERE "o0"."row" <= 4
) AS "o1" ON "c"."CustomerID" = "o1"."CustomerID"
-- test: SelectMany_LongCount
-- statement
SELECT COUNT(*)
FROM "Customers" AS "c"
CROSS JOIN "Orders" AS "o"
-- test: SelectMany_OrderBy_ThenBy_Any
-- statement
SELECT EXISTS (
    SELECT 1
    FROM "Customers" AS "c"
    CROSS JOIN "Orders" AS "o")
-- test: SelectMany_after_client_method
-- test: SelectMany_cartesian_product_with_ordering
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "e"."City"
FROM "Customers" AS "c"
CROSS JOIN "Employees" AS "e"
WHERE "c"."City" = "e"."City" OR ("c"."City" IS NULL AND "e"."City" IS NULL)
ORDER BY "e"."City", "c"."CustomerID" DESC
-- test: SelectMany_correlated_simple
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Customers" AS "c"
CROSS JOIN "Employees" AS "e"
WHERE "c"."City" = "e"."City" OR ("c"."City" IS NULL AND "e"."City" IS NULL)
ORDER BY "c"."CustomerID", "e"."EmployeeID"
-- test: SelectMany_correlated_subquery_hard
-- statement
@p='91'

SELECT "c1"."City" AS "c1", "e0"."City", "e0"."c1"
FROM (
    SELECT DISTINCT "c0"."City"
    FROM (
        SELECT "c"."City"
        FROM "Customers" AS "c"
        FETCH FIRST @p ROWS ONLY
    ) AS "c0"
) AS "c1"
CROSS JOIN LATERAL (
    SELECT "e"."City", "c1"."City" AS "c1"
    FROM "Employees" AS "e"
    WHERE "c1"."City" = "e"."City" OR ("c1"."City" IS NULL AND "e"."City" IS NULL)
    FETCH FIRST 9 ROWS ONLY
) AS "e0"
CROSS JOIN LATERAL (
    SELECT 1
    FROM "Employees" AS "e1"
    WHERE "e0"."City" = "e1"."City" OR ("e0"."City" IS NULL AND "e1"."City" IS NULL)
    FETCH FIRST 9 ROWS ONLY
) AS "e2"
-- test: SelectMany_correlated_subquery_simple
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Customers" AS "c"
INNER JOIN "Employees" AS "e" ON "c"."City" = "e"."City"
ORDER BY "c"."CustomerID", "e"."EmployeeID"
-- test: SelectMany_correlated_with_DefaultIfEmpty_and_Select_value_type_in_selector_throws
-- statement
SELECT "o0"."OrderID"
FROM "Customers" AS "c"
LEFT JOIN (
    SELECT "o"."OrderID", "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "o"."CustomerID" = 'NONEXISTENT'
) AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
-- test: SelectMany_correlated_with_Select_value_type_and_DefaultIfEmpty_in_selector
-- statement
SELECT COALESCE("o0"."OrderID", 0)
FROM "Customers" AS "c"
LEFT JOIN LATERAL (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND "o"."CustomerID" = 'NONEXISTENT'
    FETCH FIRST 2 ROWS ONLY
) AS "o0" ON TRUE
-- test: SelectMany_customer_orders
-- statement
SELECT "c"."ContactName", "o"."OrderID"
FROM "Customers" AS "c"
CROSS JOIN "Orders" AS "o"
WHERE "c"."CustomerID" = "o"."CustomerID"
-- test: SelectMany_entity_deep
-- statement
SELECT "e0"."EmployeeID", "e0"."City", "e0"."Country", "e0"."FirstName", "e0"."ReportsTo", "e0"."Title", "e1"."EmployeeID", "e1"."City", "e1"."Country", "e1"."FirstName", "e1"."ReportsTo", "e1"."Title", "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title", "e2"."EmployeeID", "e2"."City", "e2"."Country", "e2"."FirstName", "e2"."ReportsTo", "e2"."Title"
FROM "Employees" AS "e"
CROSS JOIN "Employees" AS "e0"
CROSS JOIN "Employees" AS "e1"
CROSS JOIN "Employees" AS "e2"
-- test: SelectMany_mixed
-- test: SelectMany_nested_simple
-- statement
SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM "Customers" AS "c"
CROSS JOIN "Customers" AS "c0"
ORDER BY "c0"."CustomerID"
-- test: SelectMany_primitive
-- statement
SELECT "e0"."EmployeeID"
FROM "Employees" AS "e"
CROSS JOIN "Employees" AS "e0"
-- test: SelectMany_primitive_select_subquery
-- statement
SELECT EXISTS (
    SELECT 1
    FROM "Employees" AS "e")
-- statement
@Any='True'

SELECT @Any
FROM "Employees" AS "e"
CROSS JOIN "Employees" AS "e0"
-- test: SelectMany_projection1
-- statement
SELECT "e"."City", "e0"."Country"
FROM "Employees" AS "e"
CROSS JOIN "Employees" AS "e0"
-- test: SelectMany_projection2
-- statement
SELECT "e"."City", "e0"."Country", "e1"."FirstName"
FROM "Employees" AS "e"
CROSS JOIN "Employees" AS "e0"
CROSS JOIN "Employees" AS "e1"
-- test: SelectMany_simple1
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
CROSS JOIN "Customers" AS "c"
-- test: SelectMany_simple2
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title", "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "e0"."FirstName"
FROM "Employees" AS "e"
CROSS JOIN "Customers" AS "c"
CROSS JOIN "Employees" AS "e0"
-- test: SelectMany_simple_subquery
-- statement
@p='9'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "e0"."EmployeeID", "e0"."City", "e0"."Country", "e0"."FirstName", "e0"."ReportsTo", "e0"."Title"
FROM (
    SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
    FROM "Employees" AS "e"
    FETCH FIRST @p ROWS ONLY
) AS "e0"
CROSS JOIN "Customers" AS "c"
-- test: Select_DTO_constructor_distinct_translated_to_server
-- statement
SELECT DISTINCT "o"."CustomerID"
FROM "Orders" AS "o"
WHERE "o"."OrderID" < 10300
-- test: Select_DTO_constructor_distinct_with_collection_projection_translated_to_server
-- statement
SELECT "o0"."CustomerID", "o1"."OrderID", "o1"."CustomerID", "o1"."EmployeeID", "o1"."OrderDate"
FROM (
    SELECT DISTINCT "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" < 10300
) AS "o0"
LEFT JOIN "Orders" AS "o1" ON "o0"."CustomerID" = "o1"."CustomerID"
ORDER BY "o0"."CustomerID"
-- test: Select_DTO_constructor_distinct_with_collection_projection_translated_to_server_with_binding_after_client_eval
-- statement
SELECT "o0"."CustomerID", "o1"."OrderID", "o1"."CustomerID", "o1"."EmployeeID", "o1"."OrderDate"
FROM (
    SELECT DISTINCT "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" < 10300
) AS "o0"
LEFT JOIN "Orders" AS "o1" ON "o0"."CustomerID" = "o1"."CustomerID"
ORDER BY "o0"."CustomerID"
-- test: Select_DTO_constructor_distinct_with_navigation_translated_to_server
-- statement
SELECT DISTINCT "c"."City"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
WHERE "o"."OrderID" < 10300
-- test: Select_DTO_distinct_translated_to_server
-- statement
SELECT DISTINCT 1
FROM "Orders" AS "o"
WHERE "o"."OrderID" < 10300
-- test: Select_DTO_with_member_init_distinct_in_subquery_translated_to_server
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM (
    SELECT DISTINCT "o"."CustomerID" AS "Id", "o"."OrderID" AS "Count"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" < 10300
) AS "o0"
INNER JOIN "Customers" AS "c" ON "o0"."Id" = "c"."CustomerID"
-- test: Select_DTO_with_member_init_distinct_in_subquery_translated_to_server_2
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM (
    SELECT DISTINCT "o"."CustomerID" AS "Id", "o"."OrderID" AS "Count"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" < 10300
) AS "o0"
INNER JOIN "Customers" AS "c" ON "o0"."Id" = "c"."CustomerID"
-- test: Select_DTO_with_member_init_distinct_in_subquery_used_in_projection_translated_to_server
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o0"."Id", "o0"."Count"
FROM "Customers" AS "c"
CROSS JOIN (
    SELECT DISTINCT "o"."CustomerID" AS "Id", "o"."OrderID" AS "Count"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" < 10300
) AS "o0"
WHERE STARTS_WITH("c"."CustomerID", 'A')
-- test: Select_DTO_with_member_init_distinct_translated_to_server
-- statement
SELECT DISTINCT "o"."CustomerID" AS "Id", "o"."OrderID" AS "Count"
FROM "Orders" AS "o"
WHERE "o"."OrderID" < 10300
-- test: Select_Order
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
-- test: Select_OrderDescending
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID" DESC
-- test: Select_Property_when_non_shadow
-- statement
SELECT "o"."OrderID"
FROM "Orders" AS "o"
-- test: Select_Property_when_shadow
-- statement
SELECT "e"."Title"
FROM "Employees" AS "e"
-- test: Select_Property_when_shadow_unconstrained_generic_method
-- statement
SELECT "e"."Title"
FROM "Employees" AS "e"
-- test: Select_Subquery_Single
-- statement
@p='2'

SELECT "o3"."OrderID", "o3"."CustomerID", "o3"."EmployeeID", "o3"."OrderDate"
FROM (
    SELECT "o"."OrderID", "o"."ProductID"
    FROM "Order Details" AS "o"
    ORDER BY "o"."ProductID", "o"."OrderID"
    FETCH FIRST @p ROWS ONLY
) AS "o1"
LEFT JOIN (
    SELECT "o2"."OrderID", "o2"."CustomerID", "o2"."EmployeeID", "o2"."OrderDate"
    FROM (
        SELECT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate", ROW_NUMBER() OVER(PARTITION BY "o0"."OrderID" ORDER BY "o0"."OrderID") AS "row"
        FROM "Orders" AS "o0"
    ) AS "o2"
    WHERE "o2"."row" <= 1
) AS "o3" ON "o1"."OrderID" = "o3"."OrderID"
ORDER BY "o1"."ProductID", "o1"."OrderID"
-- test: Select_Where_Subquery_Deep_First
-- statement
@p='2'

SELECT "o"."OrderID", "o"."ProductID", "o"."Discount", "o"."Quantity", "o"."UnitPrice"
FROM "Order Details" AS "o"
WHERE (
    SELECT (
        SELECT "c"."City"
        FROM "Customers" AS "c"
        WHERE "o0"."CustomerID" = "c"."CustomerID"
        FETCH FIRST 1 ROWS ONLY)
    FROM "Orders" AS "o0"
    WHERE "o"."OrderID" = "o0"."OrderID"
    FETCH FIRST 1 ROWS ONLY) = 'Seattle'
FETCH FIRST @p ROWS ONLY
-- test: Select_Where_Subquery_Deep_Single
-- statement
@p='2'

SELECT "o"."OrderID", "o"."ProductID", "o"."Discount", "o"."Quantity", "o"."UnitPrice"
FROM "Order Details" AS "o"
WHERE "o"."OrderID" = 10344 AND (
    SELECT (
        SELECT "c"."City"
        FROM "Customers" AS "c"
        WHERE "o0"."CustomerID" = "c"."CustomerID"
        FETCH FIRST 1 ROWS ONLY)
    FROM "Orders" AS "o0"
    WHERE "o"."OrderID" = "o0"."OrderID"
    FETCH FIRST 1 ROWS ONLY) = 'Seattle'
FETCH FIRST @p ROWS ONLY
-- test: Select_Where_Subquery_Equality
-- statement
@p='1'

SELECT "o3"."OrderID", "o3"."CustomerID", "o3"."EmployeeID", "o3"."OrderDate"
FROM (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    FETCH FIRST @p ROWS ONLY
) AS "o3"
WHERE (
    SELECT COUNT(*)
    FROM (
        SELECT "o0"."OrderID"
        FROM "Order Details" AS "o0"
        ORDER BY "o0"."OrderID"
        FETCH FIRST 2 ROWS ONLY
    ) AS "o2"
    WHERE (
        SELECT "c"."Country"
        FROM "Customers" AS "c"
        WHERE "c"."CustomerID" = "o3"."CustomerID"
        ORDER BY "c"."CustomerID"
        FETCH FIRST 1 ROWS ONLY) = (
        SELECT "c0"."Country"
        FROM "Orders" AS "o1"
        INNER JOIN "Customers" AS "c0" ON "o1"."CustomerID" = "c0"."CustomerID"
        WHERE "o1"."OrderID" = "o2"."OrderID"
        ORDER BY "o1"."OrderID", "c0"."CustomerID"
        FETCH FIRST 1 ROWS ONLY) OR ((
        SELECT "c"."Country"
        FROM "Customers" AS "c"
        WHERE "c"."CustomerID" = "o3"."CustomerID"
        ORDER BY "c"."CustomerID"
        FETCH FIRST 1 ROWS ONLY) IS NULL AND (
        SELECT "c0"."Country"
        FROM "Orders" AS "o1"
        INNER JOIN "Customers" AS "c0" ON "o1"."CustomerID" = "c0"."CustomerID"
        WHERE "o1"."OrderID" = "o2"."OrderID"
        ORDER BY "o1"."OrderID", "c0"."CustomerID"
        FETCH FIRST 1 ROWS ONLY) IS NULL)) > 0
ORDER BY "o3"."OrderID"
-- test: Select_correlated_subquery_filtered
-- statement
SELECT "c"."CustomerID", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."CustomerID"
-- test: Select_correlated_subquery_filtered_returning_queryable_throws
-- test: Select_correlated_subquery_ordered
-- statement
@p='3'

SELECT "c0"."CustomerID", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    ORDER BY "c"."CustomerID"
    FETCH FIRST @p ROWS ONLY
) AS "c0"
LEFT JOIN LATERAL (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", "c0"."CustomerID" AS "CustomerID0"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID", "c0"."CustomerID"
    OFFSET 100 ROWS FETCH NEXT 2 ROWS ONLY
) AS "o0" ON TRUE
ORDER BY "c0"."CustomerID", "o0"."OrderID", "o0"."CustomerID0"
-- test: Select_correlated_subquery_ordered_returning_queryable_in_DTO_throws
-- test: Select_correlated_subquery_ordered_returning_queryable_throws
-- test: Select_distinct_Select_with_client_bindings
-- statement
SELECT "o0"."c"
FROM (
    SELECT DISTINCT CAST(EXTRACT(YEAR FROM "o"."OrderDate") AS INTEGER) AS "c"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" < 20000
) AS "o0"
-- test: Select_distinct_average
-- statement
SELECT AVG(CAST("o0"."OrderID" AS DOUBLE))
FROM (
    SELECT DISTINCT "o"."OrderID"
    FROM "Orders" AS "o"
) AS "o0"
-- test: Select_distinct_count
-- statement
SELECT COUNT(*)
FROM (
    SELECT DISTINCT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
) AS "c0"
-- test: Select_distinct_long_count
-- statement
SELECT COUNT(*)
FROM (
    SELECT DISTINCT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
) AS "c0"
-- test: Select_distinct_max
-- statement
SELECT MAX("o"."OrderID")
FROM "Orders" AS "o"
-- test: Select_distinct_min
-- statement
SELECT MIN("o"."OrderID")
FROM "Orders" AS "o"
-- test: Select_distinct_sum
-- statement
SELECT COALESCE(SUM("o0"."OrderID"), 0)
FROM (
    SELECT DISTINCT "o"."OrderID"
    FROM "Orders" AS "o"
) AS "o0"
-- test: Select_expression_date_add_milliseconds_above_the_range
-- statement
SELECT TIMESTAMPADD(MICROSECOND, CAST(ROUND(1000000000000E0 * 1000E0) AS BIGINT), "o"."OrderDate") AS "OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderDate" IS NOT NULL
-- test: Select_expression_date_add_milliseconds_below_the_range
-- statement
SELECT TIMESTAMPADD(MICROSECOND, CAST(ROUND(-1000000000000E0 * 1000E0) AS BIGINT), "o"."OrderDate") AS "OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderDate" IS NOT NULL
-- test: Select_expression_date_add_milliseconds_large_number_divided
-- statement
SELECT "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderDate" IS NOT NULL
-- test: Select_expression_date_add_year
-- statement
SELECT TIMESTAMPADD(YEAR, 1, "o"."OrderDate") AS "OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderDate" IS NOT NULL
-- test: Select_expression_datetime_add_hour
-- statement
SELECT TIMESTAMPADD(MICROSECOND, CAST(ROUND(1E0 * 3600000000E0) AS BIGINT), "o"."OrderDate") AS "OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderDate" IS NOT NULL
-- test: Select_expression_datetime_add_minute
-- statement
SELECT TIMESTAMPADD(MICROSECOND, CAST(ROUND(1E0 * 60000000E0) AS BIGINT), "o"."OrderDate") AS "OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderDate" IS NOT NULL
-- test: Select_expression_datetime_add_month
-- statement
SELECT TIMESTAMPADD(MONTH, 1, "o"."OrderDate") AS "OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderDate" IS NOT NULL
-- test: Select_expression_datetime_add_second
-- statement
SELECT TIMESTAMPADD(MICROSECOND, CAST(ROUND(1E0 * 1000000E0) AS BIGINT), "o"."OrderDate") AS "OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderDate" IS NOT NULL
-- test: Select_expression_datetime_add_ticks
-- statement
SELECT "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderDate" IS NOT NULL
-- test: Select_expression_int_to_string
-- statement
SELECT "o"."OrderID"
FROM "Orders" AS "o"
WHERE "o"."OrderDate" IS NOT NULL
-- test: Select_expression_long_to_string
-- statement
SELECT CAST("o"."OrderID" AS BIGINT)
FROM "Orders" AS "o"
WHERE "o"."OrderDate" IS NOT NULL
-- test: Select_expression_other_to_string
-- statement
SELECT "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderDate" IS NOT NULL
-- test: Select_expression_references_are_updated_correctly_with_subquery
-- statement
@nextYear='2017'

SELECT DISTINCT CAST(EXTRACT(YEAR FROM "o"."OrderDate") AS INTEGER)
FROM "Orders" AS "o"
WHERE "o"."OrderDate" IS NOT NULL AND CAST(EXTRACT(YEAR FROM "o"."OrderDate") AS INTEGER) < @nextYear
-- test: Select_many_cross_join_same_collection
-- statement
SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM "Customers" AS "c"
CROSS JOIN "Customers" AS "c0"
-- test: Select_nested_collection_count_using_DTO
-- statement
SELECT "c"."CustomerID" AS "Id", (
    SELECT COUNT(*)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID") AS "Count"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
-- test: Select_nested_collection_in_anonymous_type
-- statement
SELECT "c"."CustomerID", "o0"."OrderID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
LEFT JOIN (
    SELECT "o"."OrderID", "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE CAST(EXTRACT(YEAR FROM "o"."OrderDate") AS INTEGER) = 1997
) AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE "c"."CustomerID" = 'ALFKI'
ORDER BY "c"."CustomerID", "o0"."OrderID"
-- test: Select_nested_collection_in_anonymous_type_returning_ordered_queryable
-- test: Select_nested_collection_with_distinct
-- statement
SELECT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"), "c"."CustomerID", "o1"."CustomerID"
FROM "Customers" AS "c"
LEFT JOIN (
    SELECT DISTINCT "o0"."CustomerID"
    FROM "Orders" AS "o0"
) AS "o1" ON "c"."CustomerID" = "o1"."CustomerID"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."CustomerID"
-- test: Select_null_coalesce_operator
-- statement
SELECT "c"."CustomerID", "c"."CompanyName", COALESCE("c"."Region", 'ZZ') AS "Region"
FROM "Customers" AS "c"
ORDER BY COALESCE("c"."Region", 'ZZ'), "c"."CustomerID"
-- test: Select_orderBy_skip_count
-- statement
@p='7'

SELECT COUNT(*)
FROM (
    SELECT 1
    FROM "Customers" AS "c"
    ORDER BY "c"."Country"
    OFFSET @p ROWS
) AS "c0"
-- test: Select_orderBy_skip_long_count
-- statement
@p='7'

SELECT COUNT(*)
FROM (
    SELECT 1
    FROM "Customers" AS "c"
    ORDER BY "c"."Country"
    OFFSET @p ROWS
) AS "c0"
-- test: Select_orderBy_take_count
-- statement
@p='7'

SELECT COUNT(*)
FROM (
    SELECT 1
    FROM "Customers" AS "c"
    ORDER BY "c"."Country"
    FETCH FIRST @p ROWS ONLY
) AS "c0"
-- test: Select_orderBy_take_long_count
-- statement
@p='7'

SELECT COUNT(*)
FROM (
    SELECT 1
    FROM "Customers" AS "c"
    ORDER BY "c"."Country"
    FETCH FIRST @p ROWS ONLY
) AS "c0"
-- test: Select_skip_average
-- statement
@p='10'

SELECT AVG(CAST("o0"."OrderID" AS DOUBLE))
FROM (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    OFFSET @p ROWS
) AS "o0"
-- test: Select_skip_count
-- statement
@p='7'

SELECT COUNT(*)
FROM (
    SELECT 1
    FROM "Customers" AS "c"
    OFFSET @p ROWS
) AS "c0"
-- test: Select_skip_long_count
-- statement
@p='7'

SELECT COUNT(*)
FROM (
    SELECT 1
    FROM "Customers" AS "c"
    OFFSET @p ROWS
) AS "c0"
-- test: Select_skip_max
-- statement
@p='10'

SELECT MAX("o0"."OrderID")
FROM (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    OFFSET @p ROWS
) AS "o0"
-- test: Select_skip_min
-- statement
@p='10'

SELECT MIN("o0"."OrderID")
FROM (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    OFFSET @p ROWS
) AS "o0"
-- test: Select_skip_sum
-- statement
@p='10'

SELECT COALESCE(SUM("o0"."OrderID"), 0)
FROM (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    OFFSET @p ROWS
) AS "o0"
-- test: Select_subquery_recursive_trivial
-- statement
SELECT "e"."EmployeeID", "s"."EmployeeID", "s"."EmployeeID0", "s"."City", "s"."Country", "s"."FirstName", "s"."ReportsTo", "s"."Title"
FROM "Employees" AS "e"
LEFT JOIN LATERAL (
    SELECT "e0"."EmployeeID", "e1"."EmployeeID" AS "EmployeeID0", "e1"."City", "e1"."Country", "e1"."FirstName", "e1"."ReportsTo", "e1"."Title"
    FROM "Employees" AS "e0"
    LEFT JOIN "Employees" AS "e1" ON TRUE
) AS "s" ON TRUE
ORDER BY "e"."EmployeeID", "s"."EmployeeID", "s"."EmployeeID0"
-- test: Select_subquery_recursive_trivial_returning_queryable
-- test: Select_take_average
-- statement
@p='10'

SELECT AVG(CAST("o0"."OrderID" AS DOUBLE))
FROM (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    FETCH FIRST @p ROWS ONLY
) AS "o0"
-- test: Select_take_count
-- statement
@p='7'

SELECT COUNT(*)
FROM (
    SELECT 1
    FROM "Customers" AS "c"
    FETCH FIRST @p ROWS ONLY
) AS "c0"
-- test: Select_take_long_count
-- statement
@p='7'

SELECT COUNT(*)
FROM (
    SELECT 1
    FROM "Customers" AS "c"
    FETCH FIRST @p ROWS ONLY
) AS "c0"
-- test: Select_take_max
-- statement
@p='10'

SELECT MAX("o0"."OrderID")
FROM (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    FETCH FIRST @p ROWS ONLY
) AS "o0"
-- test: Select_take_min
-- statement
@p='10'

SELECT MIN("o0"."OrderID")
FROM (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    FETCH FIRST @p ROWS ONLY
) AS "o0"
-- test: Select_take_null_coalesce_operator
-- statement
@p='5'

SELECT "c"."CustomerID", "c"."CompanyName", COALESCE("c"."Region", 'ZZ') AS "Region"
FROM "Customers" AS "c"
ORDER BY COALESCE("c"."Region", 'ZZ')
FETCH FIRST @p ROWS ONLY
-- test: Select_take_skip_null_coalesce_operator
-- statement
@p='10'
@p1='5'

SELECT "c0"."CustomerID", "c0"."CompanyName", COALESCE("c0"."Region", 'ZZ') AS "Region"
FROM (
    SELECT "c"."CustomerID", "c"."CompanyName", "c"."Region", COALESCE("c"."Region", 'ZZ') AS "c"
    FROM "Customers" AS "c"
    ORDER BY COALESCE("c"."Region", 'ZZ')
    FETCH FIRST @p ROWS ONLY
) AS "c0"
ORDER BY "c0"."c"
OFFSET @p1 ROWS
-- test: Select_take_skip_null_coalesce_operator2
-- statement
@p='10'
@p1='5'

SELECT "c0"."CustomerID", "c0"."CompanyName", "c0"."Region"
FROM (
    SELECT "c"."CustomerID", "c"."CompanyName", "c"."Region", COALESCE("c"."Region", 'ZZ') AS "c"
    FROM "Customers" AS "c"
    ORDER BY COALESCE("c"."Region", 'ZZ')
    FETCH FIRST @p ROWS ONLY
) AS "c0"
ORDER BY "c0"."c"
OFFSET @p1 ROWS
-- test: Select_take_skip_null_coalesce_operator3
-- statement
@p='10'
@p1='5'

SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", COALESCE("c"."Region", 'ZZ') AS "c"
    FROM "Customers" AS "c"
    ORDER BY COALESCE("c"."Region", 'ZZ')
    FETCH FIRST @p ROWS ONLY
) AS "c0"
ORDER BY "c0"."c"
OFFSET @p1 ROWS
-- test: Select_take_sum
-- statement
@p='10'

SELECT COALESCE(SUM("o0"."OrderID"), 0)
FROM (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    FETCH FIRST @p ROWS ONLY
) AS "o0"
-- test: Selected_column_can_coalesce
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY COALESCE("c"."Region", 'ZZ')
-- test: Shaper_command_caching_when_parameter_names_different
-- statement
SELECT COUNT(*)
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
-- statement
SELECT COUNT(*)
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: Single_non_scalar_projection_after_skip_uses_join
-- statement
SELECT "o1"."OrderID", "o1"."CustomerID", "o1"."EmployeeID", "o1"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN (
    SELECT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
    FROM (
        SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", ROW_NUMBER() OVER(PARTITION BY "o"."CustomerID" ORDER BY "o"."OrderDate", "o"."OrderID") AS "row"
        FROM "Orders" AS "o"
    ) AS "o0"
    WHERE 2 < "o0"."row" AND "o0"."row" <= 3
) AS "o1" ON "c"."CustomerID" = "o1"."CustomerID"
-- test: Skip
-- statement
@p='5'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
OFFSET @p ROWS
-- test: SkipWhile_throws_meaningful_exception
-- test: Skip_0_Take_0_works_when_constant
-- statement
SELECT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID"
    OFFSET 0 ROWS FETCH NEXT 0 ROWS ONLY)
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'F')
ORDER BY "c"."CustomerID"
-- test: Skip_0_Take_0_works_when_parameter
-- statement
@p='0'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
OFFSET @p ROWS FETCH NEXT @p ROWS ONLY
-- statement
@p='1'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
OFFSET @p ROWS FETCH NEXT @p ROWS ONLY
-- test: Skip_1_Take_0_works_when_constant
-- statement
SELECT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID"
    OFFSET 1 ROWS FETCH NEXT 0 ROWS ONLY)
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'F')
ORDER BY "c"."CustomerID"
-- test: Skip_Distinct
-- statement
@p='5'

SELECT DISTINCT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    ORDER BY "c"."ContactName"
    OFFSET @p ROWS
) AS "c0"
-- test: Skip_Take
-- statement
@p='5'
@p1='10'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."ContactName"
OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY
-- test: Skip_Take_All
-- statement
@p='4'
@p1='7'

SELECT NOT EXISTS (
    SELECT 1
    FROM (
        SELECT "c"."CustomerID"
        FROM "Customers" AS "c"
        ORDER BY "c"."CustomerID"
        OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY
    ) AS "c0"
    WHERE NOT (STARTS_WITH("c0"."CustomerID", 'B')))
-- test: Skip_Take_Any
-- statement
@p='5'
@p1='10'

SELECT EXISTS (
    SELECT 1
    FROM "Customers" AS "c"
    ORDER BY "c"."ContactName"
    OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY)
-- test: Skip_Take_Any_with_predicate
-- statement
@p='5'
@p1='7'

SELECT EXISTS (
    SELECT 1
    FROM (
        SELECT "c"."CustomerID"
        FROM "Customers" AS "c"
        ORDER BY "c"."CustomerID"
        OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY
    ) AS "c0"
    WHERE STARTS_WITH("c0"."CustomerID", 'C'))
-- test: Skip_Take_Distinct
-- statement
@p='5'
@p1='10'

SELECT DISTINCT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    ORDER BY "c"."ContactName"
    OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY
) AS "c0"
-- test: Skip_no_orderby
-- statement
@p='5'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
OFFSET @p ROWS
-- test: Skip_orderby_const
-- statement
@p='5'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY (SELECT 1)
OFFSET @p ROWS
-- test: Static_member_access_gets_parameterized_within_larger_evaluatable
-- statement
@p='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @p
-- test: String_concat_with_navigation1
-- statement
SELECT (COALESCE("o"."CustomerID", '') || ' ') || COALESCE("c"."City", '')
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
-- test: String_concat_with_navigation2
-- statement
SELECT (COALESCE("c"."City", '') || ' ') || COALESCE("c"."City", '')
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
-- test: String_include_on_incorrect_property_throws
-- test: Subquery_DefaultIfEmpty_Any
-- statement
SELECT EXISTS (
    SELECT 1
    FROM (
        SELECT 1
    ) AS "e0"
    LEFT JOIN (
        SELECT 1
        FROM "Employees" AS "e"
        WHERE "e"."EmployeeID" = 4294967295
    ) AS "e1" ON TRUE)
-- test: Subquery_is_not_null_translated_correctly
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE (
    SELECT "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID" DESC
    FETCH FIRST 1 ROWS ONLY) IS NOT NULL
-- test: Subquery_is_null_translated_correctly
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE (
    SELECT "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID" DESC
    FETCH FIRST 1 ROWS ONLY) IS NULL
-- test: Subquery_member_pushdown_does_not_change_original_subquery_model
-- statement
@p='3'

SELECT "o0"."OrderID" AS "OrderId", (
    SELECT "c0"."City"
    FROM "Customers" AS "c0"
    WHERE "c0"."CustomerID" = "o0"."CustomerID"
    FETCH FIRST 1 ROWS ONLY) AS "City"
FROM (
    SELECT "o"."OrderID", "o"."CustomerID"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    FETCH FIRST @p ROWS ONLY
) AS "o0"
ORDER BY (
    SELECT "c"."City"
    FROM "Customers" AS "c"
    WHERE "c"."CustomerID" = "o0"."CustomerID"
    FETCH FIRST 1 ROWS ONLY)
-- test: Subquery_member_pushdown_does_not_change_original_subquery_model2
-- statement
@p='3'

SELECT "o0"."OrderID" AS "OrderId", (
    SELECT "c0"."City"
    FROM "Customers" AS "c0"
    WHERE "c0"."CustomerID" = "o0"."CustomerID"
    FETCH FIRST 1 ROWS ONLY) AS "City"
FROM (
    SELECT "o"."OrderID", "o"."CustomerID"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    FETCH FIRST @p ROWS ONLY
) AS "o0"
ORDER BY (
    SELECT "c"."City"
    FROM "Customers" AS "c"
    WHERE "c"."CustomerID" = "o0"."CustomerID"
    FETCH FIRST 1 ROWS ONLY)
-- test: Subquery_with_navigation_inside_inline_collection
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE (
    SELECT COALESCE(SUM("v"."Value"), 0)
    FROM (SELECT CAST(100 AS INTEGER) AS "Value" UNION ALL VALUES ((
        SELECT COUNT(*)
        FROM "Orders" AS "o"
        WHERE "c"."CustomerID" = "o"."CustomerID"))) AS "v") > 101
-- test: Take_0_works_when_constant
-- statement
SELECT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID"
    FETCH FIRST 0 ROWS ONLY)
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'F')
ORDER BY "c"."CustomerID"
-- test: Take_All
-- statement
@p='4'

SELECT NOT EXISTS (
    SELECT 1
    FROM (
        SELECT "c"."CustomerID"
        FROM "Customers" AS "c"
        ORDER BY "c"."CustomerID"
        FETCH FIRST @p ROWS ONLY
    ) AS "c0"
    WHERE NOT (STARTS_WITH("c0"."CustomerID", 'A')))
-- test: Take_Any_with_predicate
-- statement
@p='5'

SELECT EXISTS (
    SELECT 1
    FROM (
        SELECT "c"."CustomerID"
        FROM "Customers" AS "c"
        ORDER BY "c"."CustomerID"
        FETCH FIRST @p ROWS ONLY
    ) AS "c0"
    WHERE STARTS_WITH("c0"."CustomerID", 'B'))
-- test: Take_Distinct
-- statement
@p='5'

SELECT DISTINCT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    FETCH FIRST @p ROWS ONLY
) AS "o0"
-- test: Take_Distinct_Count
-- statement
@p='5'

SELECT COUNT(*)
FROM (
    SELECT DISTINCT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
    FROM (
        SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
        FROM "Orders" AS "o"
        FETCH FIRST @p ROWS ONLY
    ) AS "o0"
) AS "o1"
-- test: Take_OrderBy_Count
-- statement
@p='5'

SELECT COUNT(*)
FROM (
    SELECT 1
    FROM "Orders" AS "o"
    FETCH FIRST @p ROWS ONLY
) AS "o0"
-- test: Take_Skip
-- statement
@p='10'
@p1='5'

SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    ORDER BY "c"."ContactName"
    FETCH FIRST @p ROWS ONLY
) AS "c0"
ORDER BY "c0"."ContactName"
OFFSET @p1 ROWS
-- test: Take_Skip_Distinct
-- statement
@p='10'
@p1='5'

SELECT DISTINCT "c1"."CustomerID", "c1"."Address", "c1"."City", "c1"."CompanyName", "c1"."ContactName", "c1"."ContactTitle", "c1"."Country", "c1"."Fax", "c1"."Phone", "c1"."PostalCode", "c1"."Region"
FROM (
    SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM (
        SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
        FROM "Customers" AS "c"
        ORDER BY "c"."ContactName"
        FETCH FIRST @p ROWS ONLY
    ) AS "c0"
    ORDER BY "c0"."ContactName"
    OFFSET @p1 ROWS
) AS "c1"
-- test: Take_Skip_Distinct_Caching
-- statement
@p='10'
@p1='5'

SELECT DISTINCT "c1"."CustomerID", "c1"."Address", "c1"."City", "c1"."CompanyName", "c1"."ContactName", "c1"."ContactTitle", "c1"."Country", "c1"."Fax", "c1"."Phone", "c1"."PostalCode", "c1"."Region"
FROM (
    SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM (
        SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
        FROM "Customers" AS "c"
        ORDER BY "c"."ContactName"
        FETCH FIRST @p ROWS ONLY
    ) AS "c0"
    ORDER BY "c0"."ContactName"
    OFFSET @p1 ROWS
) AS "c1"
-- statement
@p='15'
@p1='10'

SELECT DISTINCT "c1"."CustomerID", "c1"."Address", "c1"."City", "c1"."CompanyName", "c1"."ContactName", "c1"."ContactTitle", "c1"."Country", "c1"."Fax", "c1"."Phone", "c1"."PostalCode", "c1"."Region"
FROM (
    SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM (
        SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
        FROM "Customers" AS "c"
        ORDER BY "c"."ContactName"
        FETCH FIRST @p ROWS ONLY
    ) AS "c0"
    ORDER BY "c0"."ContactName"
    OFFSET @p1 ROWS
) AS "c1"
-- test: Take_Where_Distinct_Count
-- statement
@p='5'

SELECT COUNT(*)
FROM (
    SELECT DISTINCT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
    FROM (
        SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
        FROM "Orders" AS "o"
        WHERE "o"."CustomerID" = 'FRANK'
        FETCH FIRST @p ROWS ONLY
    ) AS "o0"
) AS "o1"
-- test: Take_simple
-- statement
@p='10'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
FETCH FIRST @p ROWS ONLY
-- test: Take_simple_parameterized
-- statement
@p='10'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
FETCH FIRST @p ROWS ONLY
-- test: Take_simple_projection
-- statement
@p='10'

SELECT "c"."City"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
FETCH FIRST @p ROWS ONLY
-- test: Take_skip_null_coalesce_operator
-- statement
@p='10'
@p1='5'

SELECT DISTINCT "c1"."CustomerID", "c1"."Address", "c1"."City", "c1"."CompanyName", "c1"."ContactName", "c1"."ContactTitle", "c1"."Country", "c1"."Fax", "c1"."Phone", "c1"."PostalCode", "c1"."Region"
FROM (
    SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
    FROM (
        SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", COALESCE("c"."Region", 'ZZ') AS "c"
        FROM "Customers" AS "c"
        ORDER BY COALESCE("c"."Region", 'ZZ')
        FETCH FIRST @p ROWS ONLY
    ) AS "c0"
    ORDER BY "c0"."c"
    OFFSET @p1 ROWS
) AS "c1"
-- test: Take_subquery_projection
-- statement
@p='2'

SELECT "c"."City"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
FETCH FIRST @p ROWS ONLY
-- test: Take_with_single
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
FETCH FIRST 1 ROWS ONLY
-- test: Take_with_single_select_many
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
CROSS JOIN "Orders" AS "o"
ORDER BY "c"."CustomerID", "o"."OrderID"
FETCH FIRST 1 ROWS ONLY
-- test: Ternary_Not_Null_Contains
-- statement
SELECT CAST("o"."OrderID" AS VARCHAR) || ''
FROM "Orders" AS "o"
WHERE POSITION('1' IN CAST("o"."OrderID" AS VARCHAR) || '') > 0
ORDER BY "o"."OrderID"
FETCH FIRST 1 ROWS ONLY
-- test: Ternary_Not_Null_endsWith_Non_Numeric_First_Part
-- statement
SELECT ('' || CAST("o"."OrderID" AS VARCHAR)) || ''
FROM "Orders" AS "o"
WHERE ENDS_WITH(('' || CAST("o"."OrderID" AS VARCHAR)) || '', '1')
ORDER BY "o"."OrderID"
FETCH FIRST 1 ROWS ONLY
-- test: Ternary_Null_Equals_Non_Numeric_First_Part
-- statement
SELECT ('' || CAST("o"."OrderID" AS VARCHAR)) || ''
FROM "Orders" AS "o"
WHERE (('' || CAST("o"."OrderID" AS VARCHAR)) || '') = '1'
ORDER BY "o"."OrderID"
FETCH FIRST 1 ROWS ONLY
-- test: Ternary_Null_StartsWith
-- statement
SELECT CAST("o"."OrderID" AS VARCHAR) || ''
FROM "Orders" AS "o"
WHERE STARTS_WITH(CAST("o"."OrderID" AS VARCHAR) || '', '1')
ORDER BY "o"."OrderID"
FETCH FIRST 1 ROWS ONLY
-- test: Ternary_should_not_evaluate_both_sides
-- statement
SELECT "c"."CustomerID", 'none' AS "Data1"
FROM "Customers" AS "c"
-- test: Ternary_should_not_evaluate_both_sides_with_parameter
-- statement
SELECT TRUE AS "Data1"
FROM "Orders" AS "o"
-- test: ToArray_over_string
-- statement
SELECT "c"."City"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
-- test: ToListAsync_with_canceled_token
-- test: ToList_over_string
-- statement
SELECT "c"."City"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
-- test: ToString_with_formatter_is_evaluated_on_the_client
-- statement
SELECT "o"."OrderID"
FROM "Orders" AS "o"
WHERE "o"."OrderDate" IS NOT NULL
-- statement
SELECT "o"."OrderID"
FROM "Orders" AS "o"
WHERE "o"."OrderDate" IS NOT NULL
-- test: Using_static_string_Equals_with_StringComparison_throws_informative_error
-- test: Using_string_Equals_with_StringComparison_throws_informative_error
-- test: Where_Join_Any
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A') AND EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND "o"."OrderDate" = TIMESTAMP '1998-01-15 00:00:00')
-- test: Where_Join_Exists
-- test: Where_Join_Exists_Constant
-- test: Where_Join_Exists_Inequality
-- test: Where_Join_Not_Exists
-- test: Where_Order_First
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY) = 10248
-- test: Where_Property_shadow_closure
-- statement
@value='Sales Representative'

SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE "e"."Title" = @value
-- statement
@value='Steven'

SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE "e"."FirstName" = @value
-- test: Where_Property_when_non_shadow
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderID" = 10248
-- test: Where_Property_when_shadow
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE "e"."Title" = 'Sales Representative'
-- test: Where_Property_when_shadow_unconstrained_generic_method
-- statement
@value='Sales Representative'

SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE "e"."Title" = @value
-- test: Where_join_orderby_join_select
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
INNER JOIN "Order Details" AS "o0" ON "o"."OrderID" = "o0"."OrderID"
WHERE "c"."CustomerID" <> 'ALFKI'
ORDER BY "c"."CustomerID"
-- test: Where_join_select
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: Where_nanosecond_and_microsecond_component
-- test: Where_orderby_join_select
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
INNER JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE "c"."CustomerID" <> 'ALFKI'
ORDER BY "c"."CustomerID"
-- test: Where_orderby_select_many
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
CROSS JOIN "Orders" AS "o"
WHERE "c"."CustomerID" = 'ALFKI'
ORDER BY "c"."CustomerID"
-- test: Where_query_composition
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE "e"."FirstName" = (
    SELECT "e0"."FirstName"
    FROM "Employees" AS "e0"
    ORDER BY "e0"."EmployeeID"
    FETCH FIRST 1 ROWS ONLY)
-- test: Where_query_composition2
-- statement
@p='3'

SELECT "e1"."EmployeeID", "e1"."City", "e1"."Country", "e1"."FirstName", "e1"."ReportsTo", "e1"."Title"
FROM (
    SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
    FROM "Employees" AS "e"
    FETCH FIRST @p ROWS ONLY
) AS "e1"
WHERE "e1"."FirstName" = (
    SELECT "e0"."FirstName"
    FROM "Employees" AS "e0"
    ORDER BY "e0"."EmployeeID"
    FETCH FIRST 1 ROWS ONLY)
-- test: Where_query_composition2_FirstOrDefault
-- statement
@p='3'

SELECT "e1"."EmployeeID", "e1"."City", "e1"."Country", "e1"."FirstName", "e1"."ReportsTo", "e1"."Title"
FROM (
    SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
    FROM "Employees" AS "e"
    FETCH FIRST @p ROWS ONLY
) AS "e1"
WHERE "e1"."FirstName" = (
    SELECT "e0"."FirstName"
    FROM "Employees" AS "e0"
    ORDER BY "e0"."EmployeeID"
    FETCH FIRST 1 ROWS ONLY)
-- test: Where_query_composition2_FirstOrDefault_with_anonymous
-- statement
@p='3'

SELECT "e1"."EmployeeID", "e1"."City", "e1"."Country", "e1"."FirstName", "e1"."ReportsTo", "e1"."Title"
FROM (
    SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
    FROM "Employees" AS "e"
    FETCH FIRST @p ROWS ONLY
) AS "e1"
WHERE "e1"."FirstName" = (
    SELECT "e0"."FirstName"
    FROM "Employees" AS "e0"
    ORDER BY "e0"."EmployeeID"
    FETCH FIRST 1 ROWS ONLY)
-- test: Where_query_composition3
-- test: Where_query_composition4
-- test: Where_query_composition5
-- test: Where_query_composition6
-- test: Where_query_composition_entity_equality_multiple_elements_First
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE (
    SELECT "e0"."EmployeeID"
    FROM "Employees" AS "e0"
    WHERE "e0"."EmployeeID" <> "e"."ReportsTo" OR "e"."ReportsTo" IS NULL
    FETCH FIRST 1 ROWS ONLY) = 0
-- test: Where_query_composition_entity_equality_multiple_elements_FirstOrDefault
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE (
    SELECT "e0"."EmployeeID"
    FROM "Employees" AS "e0"
    WHERE "e0"."EmployeeID" <> "e"."ReportsTo" OR "e"."ReportsTo" IS NULL
    FETCH FIRST 1 ROWS ONLY) = 0
-- test: Where_query_composition_entity_equality_multiple_elements_Single
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE (
    SELECT "e0"."EmployeeID"
    FROM "Employees" AS "e0"
    WHERE "e0"."EmployeeID" <> "e"."ReportsTo" OR "e"."ReportsTo" IS NULL
    FETCH FIRST 1 ROWS ONLY) = 0
-- test: Where_query_composition_entity_equality_multiple_elements_SingleOrDefault
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE (
    SELECT "e0"."EmployeeID"
    FROM "Employees" AS "e0"
    WHERE "e0"."EmployeeID" <> "e"."ReportsTo" OR "e"."ReportsTo" IS NULL
    ORDER BY "e0"."EmployeeID"
    FETCH FIRST 1 ROWS ONLY) = 1
-- test: Where_query_composition_entity_equality_no_elements_First
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE (
    SELECT "e0"."EmployeeID"
    FROM "Employees" AS "e0"
    WHERE "e0"."EmployeeID" = 42
    FETCH FIRST 1 ROWS ONLY) = 0
-- test: Where_query_composition_entity_equality_no_elements_FirstOrDefault
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE (
    SELECT "e0"."EmployeeID"
    FROM "Employees" AS "e0"
    WHERE "e0"."EmployeeID" = 42
    FETCH FIRST 1 ROWS ONLY) = 0
-- test: Where_query_composition_entity_equality_no_elements_Single
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE (
    SELECT "e0"."EmployeeID"
    FROM "Employees" AS "e0"
    WHERE "e0"."EmployeeID" = 42
    FETCH FIRST 1 ROWS ONLY) = 0
-- test: Where_query_composition_entity_equality_no_elements_SingleOrDefault
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE (
    SELECT "e0"."EmployeeID"
    FROM "Employees" AS "e0"
    WHERE "e0"."EmployeeID" = 42
    FETCH FIRST 1 ROWS ONLY) = 0
-- test: Where_query_composition_entity_equality_one_element_First
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE (
    SELECT "e0"."EmployeeID"
    FROM "Employees" AS "e0"
    WHERE "e0"."EmployeeID" = "e"."ReportsTo"
    FETCH FIRST 1 ROWS ONLY) = 0
-- test: Where_query_composition_entity_equality_one_element_FirstOrDefault
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE (
    SELECT "e0"."EmployeeID"
    FROM "Employees" AS "e0"
    WHERE "e0"."EmployeeID" = "e"."ReportsTo"
    FETCH FIRST 1 ROWS ONLY) = 0
-- test: Where_query_composition_entity_equality_one_element_Single
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE (
    SELECT "e0"."EmployeeID"
    FROM "Employees" AS "e0"
    WHERE "e0"."EmployeeID" = "e"."ReportsTo"
    FETCH FIRST 1 ROWS ONLY) = 0
-- test: Where_query_composition_entity_equality_one_element_SingleOrDefault
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE (
    SELECT "e0"."EmployeeID"
    FROM "Employees" AS "e0"
    WHERE "e0"."EmployeeID" = "e"."ReportsTo"
    FETCH FIRST 1 ROWS ONLY) = 0
-- test: Where_query_composition_is_not_null
-- statement
@p='4'
@p1='3'

SELECT "e1"."EmployeeID", "e1"."City", "e1"."Country", "e1"."FirstName", "e1"."ReportsTo", "e1"."Title"
FROM (
    SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
    FROM "Employees" AS "e"
    ORDER BY "e"."EmployeeID"
    OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY
) AS "e1"
WHERE EXISTS (
    SELECT 1
    FROM "Employees" AS "e0"
    WHERE "e0"."EmployeeID" = "e1"."ReportsTo")
ORDER BY "e1"."EmployeeID"
-- test: Where_query_composition_is_null
-- statement
@p='3'

SELECT "e1"."EmployeeID", "e1"."City", "e1"."Country", "e1"."FirstName", "e1"."ReportsTo", "e1"."Title"
FROM (
    SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
    FROM "Employees" AS "e"
    ORDER BY "e"."EmployeeID"
    FETCH FIRST @p ROWS ONLY
) AS "e1"
WHERE NOT EXISTS (
    SELECT 1
    FROM "Employees" AS "e0"
    WHERE "e0"."EmployeeID" = "e1"."ReportsTo")
ORDER BY "e1"."EmployeeID"
-- test: Where_select_many
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
CROSS JOIN "Orders" AS "o"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: Where_select_many_or
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Customers" AS "c"
CROSS JOIN "Employees" AS "e"
WHERE "c"."City" = 'London' OR "e"."City" = 'London'
-- test: Where_select_many_or2
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Customers" AS "c"
CROSS JOIN "Employees" AS "e"
WHERE "c"."City" IN ('London', 'Berlin')
-- test: Where_select_many_or3
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Customers" AS "c"
CROSS JOIN "Employees" AS "e"
WHERE "c"."City" IN ('London', 'Berlin', 'Seattle')
-- test: Where_select_many_or4
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Customers" AS "c"
CROSS JOIN "Employees" AS "e"
WHERE "c"."City" IN ('London', 'Berlin', 'Seattle', 'Lisboa')
-- test: Where_select_many_or_with_parameter
-- statement
@london='London'
@lisboa='Lisboa'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Customers" AS "c"
CROSS JOIN "Employees" AS "e"
WHERE "c"."City" = @london OR "c"."City" = 'Berlin' OR "c"."City" = 'Seattle' OR "c"."City" = @lisboa
-- test: Where_subquery_anon
-- statement
@p='3'

SELECT "e0"."EmployeeID", "e0"."City", "e0"."Country", "e0"."FirstName", "e0"."ReportsTo", "e0"."Title", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM (
    SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
    FROM "Employees" AS "e"
    ORDER BY "e"."EmployeeID"
    FETCH FIRST @p ROWS ONLY
) AS "e0"
CROSS JOIN (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    FETCH FIRST 5 ROWS ONLY
) AS "o0"
WHERE "e0"."EmployeeID" = "o0"."EmployeeID"
ORDER BY "e0"."EmployeeID"
-- test: Where_subquery_anon_nested
-- statement
@p='3'

SELECT "e0"."EmployeeID", "e0"."City", "e0"."Country", "e0"."FirstName", "e0"."ReportsTo", "e0"."Title", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate", "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM (
    SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
    FROM "Employees" AS "e"
    ORDER BY "e"."EmployeeID"
    FETCH FIRST @p ROWS ONLY
) AS "e0"
CROSS JOIN (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
    FROM "Orders" AS "o"
    ORDER BY "o"."OrderID"
    FETCH FIRST 5 ROWS ONLY
) AS "o0"
CROSS JOIN (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    ORDER BY "c"."CustomerID"
    FETCH FIRST 2 ROWS ONLY
) AS "c0"
WHERE "e0"."City" = 'Seattle'
ORDER BY "e0"."EmployeeID"
-- test: Where_subquery_expression
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
FETCH FIRST 1 ROWS ONLY
-- statement
@firstOrder_OrderID='10248'

SELECT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" = @firstOrder_OrderID)
-- statement
@Any='True'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE @Any
-- test: Where_subquery_expression_same_parametername
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
ORDER BY "o"."OrderID"
FETCH FIRST 1 ROWS ONLY
-- statement
@firstOrder_OrderID='10248'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o0"
    WHERE "o0"."OrderID" = @firstOrder_OrderID AND ("o0"."CustomerID" = "o"."CustomerID" OR ("o0"."CustomerID" IS NULL AND "o"."CustomerID" IS NULL)))
-- test: Where_subquery_on_bool
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE 'Chai' IN (
    SELECT "p0"."ProductName"
    FROM "Products" AS "p0"
)
-- test: Where_subquery_on_collection
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE 5 IN (
    SELECT "o"."Quantity"
    FROM "Order Details" AS "o"
    WHERE "o"."ProductID" = "p"."ProductID"
)
-- test: Where_subquery_recursive_trivial
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE EXISTS (
    SELECT 1
    FROM "Employees" AS "e0"
    WHERE EXISTS (
        SELECT 1
        FROM "Employees" AS "e1"))
ORDER BY "e"."EmployeeID"
