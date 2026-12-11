-- test: All_true
-- statement
SELECT TRUE
-- test: Array_cast_to_IEnumerable_Contains_with_constant
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN ('ALFKI', 'WRONG')
-- test: Average_after_DefaultIfEmpty_does_not_throw
-- statement
SELECT AVG(CAST(COALESCE("o0"."OrderID", 0) AS DOUBLE))
FROM (
    SELECT 1
) AS "e"
LEFT JOIN (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" = 10243
) AS "o0" ON TRUE
-- test: Average_no_data
-- statement
SELECT AVG(CAST("o"."OrderID" AS DOUBLE))
FROM "Orders" AS "o"
WHERE "o"."OrderID" = -1
-- test: Average_no_data_cast_to_nullable
-- statement
SELECT AVG(CAST("o"."OrderID" AS DOUBLE))
FROM "Orders" AS "o"
WHERE "o"."OrderID" = -1
-- test: Average_no_data_nullable
-- statement
SELECT AVG(CAST("p"."SupplierID" AS DOUBLE))
FROM "Products" AS "p"
WHERE "p"."SupplierID" = -1
-- test: Average_no_data_subquery
-- statement
SELECT (
    SELECT AVG(CAST("o"."OrderID" AS DOUBLE))
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND "o"."OrderID" = -1)
FROM "Customers" AS "c"
-- test: Average_on_float_column
-- statement
SELECT CAST(AVG("o"."Discount") AS REAL)
FROM "Order Details" AS "o"
WHERE "o"."ProductID" = 1
-- test: Average_on_float_column_in_subquery
-- statement
SELECT "o"."OrderID", (
    SELECT CAST(AVG("o0"."Discount") AS REAL)
    FROM "Order Details" AS "o0"
    WHERE "o"."OrderID" = "o0"."OrderID") AS "Sum"
FROM "Orders" AS "o"
WHERE "o"."OrderID" < 10300
-- test: Average_on_float_column_in_subquery_with_cast
-- statement
SELECT "o"."OrderID", (
    SELECT CAST(AVG("o0"."Discount") AS REAL)
    FROM "Order Details" AS "o0"
    WHERE "o"."OrderID" = "o0"."OrderID") AS "Sum"
FROM "Orders" AS "o"
WHERE "o"."OrderID" < 10300
-- test: Average_on_nav_subquery_in_projection
-- statement
SELECT (
    SELECT AVG(CAST("o"."OrderID" AS DOUBLE))
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID") AS "Ave"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
-- test: Average_over_default_returns_default
-- statement
SELECT AVG(CAST("o"."OrderID" - 10248 AS DOUBLE))
FROM "Orders" AS "o"
WHERE "o"."OrderID" = 10248
-- test: Average_over_max_subquery
-- statement
@p='3'

SELECT AVG(CAST((
    SELECT AVG(CAST(5 + (
        SELECT MAX("o0"."ProductID")
        FROM "Order Details" AS "o0"
        WHERE "o"."OrderID" = "o0"."OrderID") AS DOUBLE))
    FROM "Orders" AS "o"
    WHERE "c0"."CustomerID" = "o"."CustomerID") AS DECIMAL(28, 10)))
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    ORDER BY "c"."CustomerID"
    FETCH FIRST @p ROWS ONLY
) AS "c0"
-- test: Average_over_subquery
-- statement
SELECT AVG(CAST((
    SELECT COALESCE(SUM("o"."OrderID"), 0)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID") AS DOUBLE))
FROM "Customers" AS "c"
-- test: Average_with_arg
-- statement
SELECT AVG(CAST("o"."OrderID" AS DOUBLE))
FROM "Orders" AS "o"
-- test: Average_with_arg_expression
-- statement
SELECT AVG(CAST("o"."OrderID" + "o"."OrderID" AS DOUBLE))
FROM "Orders" AS "o"
-- test: Average_with_binary_expression
-- statement
SELECT AVG(CAST("o"."OrderID" * 2 AS DOUBLE))
FROM "Orders" AS "o"
-- test: Average_with_coalesce
-- statement
SELECT AVG(COALESCE("p"."UnitPrice", 0.0))
FROM "Products" AS "p"
WHERE "p"."ProductID" < 40
-- test: Average_with_division_on_decimal
-- statement
SELECT AVG(CAST("o"."Quantity" AS DECIMAL(28, 10)) / 2.09)
FROM "Order Details" AS "o"
-- test: Average_with_division_on_decimal_no_significant_digits
-- statement
SELECT AVG(CAST("o"."Quantity" AS DECIMAL(28, 10)) / 2.0)
FROM "Order Details" AS "o"
-- test: Average_with_no_arg
-- statement
SELECT AVG(CAST("o"."OrderID" AS DOUBLE))
FROM "Orders" AS "o"
-- test: Average_with_non_matching_types_in_projection_doesnt_produce_second_explicit_cast
-- statement
SELECT AVG(CAST(CAST("o"."OrderID" AS BIGINT) AS DOUBLE))
FROM "Orders" AS "o"
WHERE STARTS_WITH("o"."CustomerID", 'A')
-- test: Average_with_unmapped_property_access_throws_meaningful_exception
-- test: Cast_before_aggregate_is_preserved
-- statement
SELECT (
    SELECT AVG(CAST("o"."OrderID" AS DOUBLE))
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
FROM "Customers" AS "c"
-- test: Cast_to_same_Type_Count_works
-- statement
SELECT COUNT(*)
FROM "Customers" AS "c"
-- test: Collection_LastOrDefault_member_access_in_projection_translated
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'F') AND (
    SELECT "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY) = "c"."CustomerID"
-- test: Collection_Last_member_access_in_projection_translated
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'F') AND (
    SELECT "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY) = "c"."CustomerID"
-- test: Contains_inside_Average_without_GroupBy
-- statement
@cities1='London'
@cities2='Berlin'

SELECT AVG(CASE
    WHEN "c"."City" IN (@cities1, @cities2) THEN 1E0
    ELSE 0E0
END)
FROM "Customers" AS "c"
-- test: Contains_inside_Count_without_GroupBy
-- statement
@cities1='London'
@cities2='Berlin'

SELECT COUNT(*)
FROM "Customers" AS "c"
WHERE "c"."City" IN (@cities1, @cities2)
-- test: Contains_inside_LongCount_without_GroupBy
-- statement
@cities1='London'
@cities2='Berlin'

SELECT COUNT(*)
FROM "Customers" AS "c"
WHERE "c"."City" IN (@cities1, @cities2)
-- test: Contains_inside_Max_without_GroupBy
-- statement
@cities1='London'
@cities2='Berlin'

SELECT MAX(CASE
    WHEN "c"."City" IN (@cities1, @cities2) THEN 1
    ELSE 0
END)
FROM "Customers" AS "c"
-- test: Contains_inside_Min_without_GroupBy
-- statement
@cities1='London'
@cities2='Berlin'

SELECT MIN(CASE
    WHEN "c"."City" IN (@cities1, @cities2) THEN 1
    ELSE 0
END)
FROM "Customers" AS "c"
-- test: Contains_inside_Sum_without_GroupBy
-- statement
@cities1='London'
@cities2='Berlin'

SELECT COALESCE(SUM(CASE
    WHEN "c"."City" IN (@cities1, @cities2) THEN 1
    ELSE 0
END), 0)
FROM "Customers" AS "c"
-- test: Contains_inside_aggregate_function_with_GroupBy
-- statement
@cities1='London'
@cities2='Berlin'

SELECT COUNT(CASE
    WHEN "c"."City" IN (@cities1, @cities2) THEN 1
END)
FROM "Customers" AS "c"
GROUP BY "c"."Country"
-- test: Contains_over_entityType_should_materialize_when_composite
-- statement
SELECT "o"."OrderID", "o"."ProductID", "o"."Discount", "o"."Quantity", "o"."UnitPrice"
FROM "Order Details" AS "o"
WHERE "o"."ProductID" = 42 AND EXISTS (
    SELECT 1
    FROM "Order Details" AS "o0"
    WHERE "o0"."OrderID" = "o"."OrderID" AND "o0"."ProductID" = "o"."ProductID")
-- test: Contains_over_entityType_should_materialize_when_composite2
-- statement
SELECT "o"."OrderID", "o"."ProductID", "o"."Discount", "o"."Quantity", "o"."UnitPrice"
FROM "Order Details" AS "o"
WHERE "o"."ProductID" = 42 AND EXISTS (
    SELECT 1
    FROM "Order Details" AS "o0"
    WHERE "o0"."OrderID" > 42 AND "o0"."OrderID" = "o"."OrderID" AND "o0"."ProductID" = "o"."ProductID")
-- test: Contains_over_entityType_should_rewrite_to_identity_equality
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderID" = 10248
FETCH FIRST 2 ROWS ONLY
-- statement
@entity_equality_p_OrderID='10248' (Nullable = true)

SELECT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "o"."CustomerID" = 'VINET' AND "o"."OrderID" = @entity_equality_p_OrderID)
-- test: Contains_over_entityType_with_null_in_projection
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE FALSE
-- test: Contains_over_entityType_with_null_should_rewrite_to_false
-- statement
SELECT FALSE
-- test: Contains_over_entityType_with_null_should_rewrite_to_identity_equality_subquery
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE FALSE
-- test: Contains_over_entityType_with_null_should_rewrite_to_identity_equality_subquery_complex
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o0"
    WHERE "o0"."CustomerID" = 'VINET' AND "o0"."EmployeeID" IS NULL) = EXISTS (
    SELECT 1
    FROM "Orders" AS "o1"
    WHERE ("o1"."CustomerID" <> 'VINET' OR "o1"."CustomerID" IS NULL) AND "o1"."EmployeeID" IS NULL)
-- test: Contains_over_entityType_with_null_should_rewrite_to_identity_equality_subquery_negated
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE NOT EXISTS (
    SELECT 1
    FROM "Orders" AS "o0"
    WHERE "o0"."CustomerID" = 'VINET' AND "o0"."EmployeeID" IS NULL)
-- test: Contains_over_keyless_entity_throws
-- statement
SELECT "m"."Address", "m"."City", "m"."CompanyName", "m"."ContactName", "m"."ContactTitle"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region" FROM "Customers" AS "c"
) AS "m"
FETCH FIRST 1 ROWS ONLY
-- test: Contains_over_non_nullable_scalar_with_null_in_subquery_simplifies_to_false
-- statement
SELECT FALSE
FROM "Orders" AS "o"
-- test: Contains_over_nullable_scalar_with_null_in_subquery_translated_correctly
-- statement
SELECT EXISTS (
    SELECT 1
    FROM "Orders" AS "o0"
    WHERE "o0"."CustomerID" = 'VINET' AND "o0"."EmployeeID" IS NULL)
FROM "Orders" AS "o"
-- test: Contains_over_scalar_with_null_should_rewrite_to_identity_equality_subquery
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o0"
    WHERE "o0"."CustomerID" = 'VINET' AND "o0"."EmployeeID" IS NULL)
-- test: Contains_top_level
-- statement
@p='ALFKI'

SELECT @p IN (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
)
-- test: Contains_with_constant_list_value_type_id
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderID" IN (10248, 10249)
-- test: Contains_with_local_anonymous_type_array_closure
-- test: Contains_with_local_array_closure
-- statement
@ids1='ABCDE'
@ids2='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@ids1, @ids2)
-- statement
@ids1='ABCDE'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @ids1
-- test: Contains_with_local_array_inline
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN ('ABCDE', 'ALFKI')
-- test: Contains_with_local_collection_complex_predicate_and
-- statement
@ids1='ABCDE'
@ids2='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN ('ALFKI', 'ABCDE') AND "c"."CustomerID" IN (@ids1, @ids2)
-- test: Contains_with_local_collection_complex_predicate_not_matching_ins1
-- statement
@ids1='ABCDE'
@ids2='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN ('ALFKI', 'ABCDE') OR "c"."CustomerID" NOT IN (@ids1, @ids2)
-- test: Contains_with_local_collection_complex_predicate_not_matching_ins2
-- statement
@ids1='ABCDE'
@ids2='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@ids1, @ids2) AND "c"."CustomerID" NOT IN ('ALFKI', 'ABCDE')
-- test: Contains_with_local_collection_complex_predicate_or
-- statement
@ids1='ABCDE'
@ids2='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@ids1, @ids2) OR "c"."CustomerID" IN ('ALFKI', 'ABCDE')
-- test: Contains_with_local_collection_empty_closure
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE FALSE
-- test: Contains_with_local_collection_empty_inline
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: Contains_with_local_collection_false
-- statement
@ids1='ABCDE'
@ids2='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" NOT IN (@ids1, @ids2)
-- test: Contains_with_local_collection_sql_injection
-- statement
@ids1='ALFKI'
@ids2='ABC')); GO; DROP TABLE Orders; GO; --'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@ids1, @ids2) OR "c"."CustomerID" IN ('ALFKI', 'ABCDE')
-- test: Contains_with_local_enumerable_closure
-- statement
@ids1='ABCDE'
@ids2='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@ids1, @ids2)
-- statement
@ids1='ABCDE'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @ids1
-- test: Contains_with_local_enumerable_closure_all_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE FALSE
-- test: Contains_with_local_enumerable_inline
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (
    SELECT CAST('ABCDE' AS VARCHAR) AS "Value" UNION ALL VALUES ('ALFKI')
)
-- test: Contains_with_local_enumerable_inline_closure_mix
-- statement
@p1='ABCDE'
@p2='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (
    SELECT "p"."Value"
    FROM (SELECT @p1 AS "Value" UNION ALL VALUES (@p2)) AS "p"
    WHERE "p"."Value" IS NOT NULL
)
-- statement
@p1='ABCDE'
@p2='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (
    SELECT "p"."Value"
    FROM (SELECT @p1 AS "Value" UNION ALL VALUES (@p2)) AS "p"
    WHERE "p"."Value" IS NOT NULL
)
-- test: Contains_with_local_list_closure
-- statement
@ids1='ABCDE'
@ids2='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@ids1, @ids2)
-- test: Contains_with_local_list_closure_all_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE FALSE
-- test: Contains_with_local_list_inline
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN ('ABCDE', 'ALFKI')
-- test: Contains_with_local_list_inline_closure_mix
-- statement
@p1='ABCDE'
@p2='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@p1, @p2)
-- statement
@p1='ABCDE'
@p2='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@p1, @p2)
-- test: Contains_with_local_non_primitive_list_closure_mix
-- statement
@Select1='ABCDE'
@Select2='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@Select1, @Select2)
-- test: Contains_with_local_non_primitive_list_inline_closure_mix
-- statement
@Select1='ABCDE'
@Select2='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@Select1, @Select2)
-- statement
@Select1='ABCDE'
@Select2='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@Select1, @Select2)
-- test: Contains_with_local_nullable_uint_array_closure
-- statement
@ids1='0'
@ids2='1'

SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE "e"."EmployeeID" IN (@ids1, @ids2)
-- statement
@ids1='0'

SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE "e"."EmployeeID" = @ids1
-- test: Contains_with_local_object_enumerable_closure
-- statement
@ids1='ABCDE'
@ids2='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@ids1, @ids2)
-- test: Contains_with_local_object_list_closure
-- statement
@ids1='ABCDE'
@ids2='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@ids1, @ids2)
-- test: Contains_with_local_object_ordered_enumerable_closure
-- statement
@ids1='ABCDE'
@ids2='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@ids1, @ids2)
-- test: Contains_with_local_object_read_only_collection_closure
-- statement
@ids1='ABCDE'
@ids2='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@ids1, @ids2)
-- test: Contains_with_local_ordered_enumerable_closure
-- statement
@ids1='ABCDE'
@ids2='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@ids1, @ids2)
-- statement
@ids1='ABCDE'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @ids1
-- test: Contains_with_local_ordered_enumerable_closure_all_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE FALSE
-- test: Contains_with_local_ordered_enumerable_inline
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN ('ABCDE', 'ALFKI')
-- test: Contains_with_local_ordered_enumerable_inline_closure_mix
-- statement
@Order1='ABCDE'
@Order2='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@Order1, @Order2)
-- statement
@Order1='ABCDE'
@Order2='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@Order1, @Order2)
-- test: Contains_with_local_ordered_read_only_collection_all_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE FALSE
-- test: Contains_with_local_read_only_collection_closure
-- statement
@ids1='ABCDE'
@ids2='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@ids1, @ids2)
-- statement
@ids1='ABCDE'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @ids1
-- test: Contains_with_local_read_only_collection_inline
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN ('ABCDE', 'ALFKI')
-- test: Contains_with_local_read_only_collection_inline_closure_mix
-- statement
@AsReadOnly1='ABCDE'
@AsReadOnly2='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@AsReadOnly1, @AsReadOnly2)
-- statement
@AsReadOnly1='ABCDE'
@AsReadOnly2='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@AsReadOnly1, @AsReadOnly2)
-- test: Contains_with_local_tuple_array_closure
-- test: Contains_with_local_uint_array_closure
-- statement
@ids1='0'
@ids2='1'

SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE "e"."EmployeeID" IN (@ids1, @ids2)
-- statement
@ids1='0'

SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE "e"."EmployeeID" = @ids1
-- test: Contains_with_parameter_list_value_type_id
-- statement
@entity_equality_orders_OrderID1='10248'
@entity_equality_orders_OrderID2='10249'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderID" IN (@entity_equality_orders_OrderID1, @entity_equality_orders_OrderID2)
-- test: Contains_with_subquery
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (
    SELECT "o"."CustomerID"
    FROM "Orders" AS "o"
)
-- test: Contains_with_subquery_and_local_array_closure
-- statement
@ids1='London'
@ids2='Buenos Aires'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE EXISTS (
    SELECT 1
    FROM "Customers" AS "c0"
    WHERE "c0"."City" IN (@ids1, @ids2) AND "c0"."CustomerID" = "c"."CustomerID")
-- statement
@ids1='London'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE EXISTS (
    SELECT 1
    FROM "Customers" AS "c0"
    WHERE "c0"."City" = @ids1 AND "c0"."CustomerID" = "c"."CustomerID")
-- test: Count_after_client_projection
-- statement
@p='1'

SELECT COUNT(*)
FROM (
    SELECT 1
    FROM "Orders" AS "o"
    FETCH FIRST @p ROWS ONLY
) AS "o0"
-- test: Count_on_projection_with_client_eval
-- statement
SELECT COUNT(*)
FROM "Orders" AS "o"
-- statement
SELECT COUNT(*)
FROM "Orders" AS "o"
-- statement
SELECT COUNT(*)
FROM "Orders" AS "o"
-- test: Count_with_no_predicate
-- statement
SELECT COUNT(*)
FROM "Orders" AS "o"
-- test: Count_with_order_by
-- statement
SELECT COUNT(*)
FROM "Orders" AS "o"
-- test: Count_with_predicate
-- statement
SELECT COUNT(*)
FROM "Orders" AS "o"
WHERE "o"."CustomerID" = 'ALFKI'
-- test: DefaultIfEmpty_selects_only_required_columns
-- statement
SELECT "p"."ProductName"
FROM (
    SELECT 1
) AS "e"
LEFT JOIN "Products" AS "p" ON TRUE
-- test: Distinct
-- statement
SELECT DISTINCT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: Distinct_Count
-- statement
SELECT COUNT(*)
FROM (
    SELECT DISTINCT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
) AS "c0"
-- test: Distinct_OrderBy
-- statement
SELECT "c0"."Country"
FROM (
    SELECT DISTINCT "c"."Country"
    FROM "Customers" AS "c"
) AS "c0"
ORDER BY "c0"."Country"
-- test: Distinct_OrderBy2
-- statement
SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM (
    SELECT DISTINCT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
) AS "c0"
ORDER BY "c0"."CustomerID"
-- test: Distinct_OrderBy3
-- statement
SELECT "c0"."CustomerID"
FROM (
    SELECT DISTINCT "c"."CustomerID"
    FROM "Customers" AS "c"
) AS "c0"
ORDER BY "c0"."CustomerID"
-- test: Distinct_Scalar
-- statement
SELECT DISTINCT "c"."City"
FROM "Customers" AS "c"
-- test: Enumerable_min_is_mapped_to_Queryable_1
-- statement
SELECT (
    SELECT MIN(CAST("o"."OrderID" AS DOUBLE))
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
FROM "Customers" AS "c"
-- test: Enumerable_min_is_mapped_to_Queryable_2
-- statement
SELECT (
    SELECT MIN(CAST("o"."OrderID" AS DOUBLE))
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
FROM "Customers" AS "c"
-- test: First
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."ContactName"
FETCH FIRST 1 ROWS ONLY
-- test: FirstOrDefault
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."ContactName"
FETCH FIRST 1 ROWS ONLY
-- test: FirstOrDefault_Predicate
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = 'London'
ORDER BY "c"."ContactName"
FETCH FIRST 1 ROWS ONLY
-- test: FirstOrDefault_inside_subquery_gets_server_evaluated
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI' AND (
    SELECT "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND "o"."CustomerID" = 'ALFKI'
    FETCH FIRST 1 ROWS ONLY) = 'ALFKI'
-- test: First_Predicate
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = 'London'
ORDER BY "c"."ContactName"
FETCH FIRST 1 ROWS ONLY
-- test: First_inside_subquery_gets_client_evaluated
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI' AND (
    SELECT "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND "o"."CustomerID" = 'ALFKI'
    FETCH FIRST 1 ROWS ONLY) = 'ALFKI'
-- test: HashSet_Contains_with_parameter
-- statement
@ids1='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @ids1
-- test: IImmutableSet_Contains_with_parameter
-- statement
@ids1='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @ids1
-- test: IReadOnlySet_Contains_with_parameter
-- statement
@ids1='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @ids1
-- test: ImmutableHashSet_Contains_with_parameter
-- statement
@ids1='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @ids1
-- test: Last
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."ContactName" DESC
FETCH FIRST 1 ROWS ONLY
-- test: LastOrDefault
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."ContactName" DESC
FETCH FIRST 1 ROWS ONLY
-- test: LastOrDefault_Predicate
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = 'London'
ORDER BY "c"."ContactName" DESC
FETCH FIRST 1 ROWS ONLY
-- test: LastOrDefault_when_no_order_by
-- test: Last_Predicate
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = 'London'
ORDER BY "c"."ContactName" DESC
FETCH FIRST 1 ROWS ONLY
-- test: Last_when_no_order_by
-- test: List_Contains_over_entityType_should_rewrite_to_identity_equality
-- statement
@entity_equality_someOrder_OrderID='10248' (Nullable = true)

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND "o"."OrderID" = @entity_equality_someOrder_OrderID)
-- test: List_Contains_with_constant_list
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN ('ALFKI', 'ANATR')
-- test: List_Contains_with_parameter_list
-- statement
@entity_equality_customers_CustomerID1='ALFKI'
@entity_equality_customers_CustomerID2='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@entity_equality_customers_CustomerID1, @entity_equality_customers_CustomerID2)
-- test: Max_after_DefaultIfEmpty_does_not_throw
-- statement
SELECT MAX(COALESCE("o0"."OrderID", 0))
FROM (
    SELECT 1
) AS "e"
LEFT JOIN (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" = 10243
) AS "o0" ON TRUE
-- test: Max_no_data
-- statement
SELECT MAX("o"."OrderID")
FROM "Orders" AS "o"
WHERE "o"."OrderID" = -1
-- test: Max_no_data_cast_to_nullable
-- statement
SELECT MAX("o"."OrderID")
FROM "Orders" AS "o"
WHERE "o"."OrderID" = -1
-- test: Max_no_data_nullable
-- statement
SELECT MAX("p"."SupplierID")
FROM "Products" AS "p"
WHERE "p"."SupplierID" = -1
-- test: Max_no_data_subquery
-- statement
SELECT (
    SELECT MAX("o"."OrderID")
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND "o"."OrderID" = -1)
FROM "Customers" AS "c"
-- test: Max_over_default_returns_default
-- statement
SELECT MAX("o"."OrderID" - 10248)
FROM "Orders" AS "o"
WHERE "o"."OrderID" = 10248
-- test: Max_over_nested_subquery
-- statement
@p='3'

SELECT MAX((
    SELECT MAX(5 + (
        SELECT MAX("o0"."ProductID")
        FROM "Order Details" AS "o0"
        WHERE "o"."OrderID" = "o0"."OrderID"))
    FROM "Orders" AS "o"
    WHERE "c0"."CustomerID" = "o"."CustomerID"))
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    ORDER BY "c"."CustomerID"
    FETCH FIRST @p ROWS ONLY
) AS "c0"
-- test: Max_over_subquery
-- statement
SELECT MAX((
    SELECT COALESCE(SUM("o"."OrderID"), 0)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"))
FROM "Customers" AS "c"
-- test: Max_over_sum_subquery
-- statement
@p='3'

SELECT MAX((
    SELECT MAX(5 + (
        SELECT COALESCE(SUM("o0"."ProductID"), 0)
        FROM "Order Details" AS "o0"
        WHERE "o"."OrderID" = "o0"."OrderID"))
    FROM "Orders" AS "o"
    WHERE "c0"."CustomerID" = "o"."CustomerID"))
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    ORDER BY "c"."CustomerID"
    FETCH FIRST @p ROWS ONLY
) AS "c0"
-- test: Max_with_arg
-- statement
SELECT MAX("o"."OrderID")
FROM "Orders" AS "o"
-- test: Max_with_coalesce
-- statement
SELECT MAX(COALESCE("p"."UnitPrice", 0.0))
FROM "Products" AS "p"
WHERE "p"."ProductID" < 40
-- test: Max_with_no_arg
-- statement
SELECT MAX("o"."OrderID")
FROM "Orders" AS "o"
-- test: Max_with_non_matching_types_in_projection_introduces_explicit_cast
-- statement
SELECT MAX(CAST("o"."OrderID" AS BIGINT))
FROM "Orders" AS "o"
WHERE STARTS_WITH("o"."CustomerID", 'A')
-- test: Min_after_DefaultIfEmpty_does_not_throw
-- statement
SELECT MIN(COALESCE("o0"."OrderID", 0))
FROM (
    SELECT 1
) AS "e"
LEFT JOIN (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" = 10243
) AS "o0" ON TRUE
-- test: Min_no_data
-- statement
SELECT MIN("o"."OrderID")
FROM "Orders" AS "o"
WHERE "o"."OrderID" = -1
-- test: Min_no_data_cast_to_nullable
-- statement
SELECT MIN("o"."OrderID")
FROM "Orders" AS "o"
WHERE "o"."OrderID" = -1
-- test: Min_no_data_nullable
-- statement
SELECT MIN("p"."SupplierID")
FROM "Products" AS "p"
WHERE "p"."SupplierID" = -1
-- test: Min_no_data_subquery
-- statement
SELECT (
    SELECT MIN("o"."OrderID")
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND "o"."OrderID" = -1)
FROM "Customers" AS "c"
-- test: Min_over_default_returns_default
-- statement
SELECT MIN("o"."OrderID" - 10248)
FROM "Orders" AS "o"
WHERE "o"."OrderID" = 10248
-- test: Min_over_max_subquery
-- statement
@p='3'

SELECT MIN((
    SELECT MIN(5 + (
        SELECT MAX("o0"."ProductID")
        FROM "Order Details" AS "o0"
        WHERE "o"."OrderID" = "o0"."OrderID"))
    FROM "Orders" AS "o"
    WHERE "c0"."CustomerID" = "o"."CustomerID"))
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    ORDER BY "c"."CustomerID"
    FETCH FIRST @p ROWS ONLY
) AS "c0"
-- test: Min_over_nested_subquery
-- statement
@p='3'

SELECT MIN((
    SELECT MIN(5 + (
        SELECT MIN("o0"."ProductID")
        FROM "Order Details" AS "o0"
        WHERE "o"."OrderID" = "o0"."OrderID"))
    FROM "Orders" AS "o"
    WHERE "c0"."CustomerID" = "o"."CustomerID"))
FROM (
    SELECT "c"."CustomerID"
    FROM "Customers" AS "c"
    ORDER BY "c"."CustomerID"
    FETCH FIRST @p ROWS ONLY
) AS "c0"
-- test: Min_over_subquery
-- statement
SELECT MIN((
    SELECT COALESCE(SUM("o"."OrderID"), 0)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"))
FROM "Customers" AS "c"
-- test: Min_with_arg
-- statement
SELECT MIN("o"."OrderID")
FROM "Orders" AS "o"
-- test: Min_with_coalesce
-- statement
SELECT MIN(COALESCE("p"."UnitPrice", 0.0))
FROM "Products" AS "p"
WHERE "p"."ProductID" < 40
-- test: Min_with_no_arg
-- statement
SELECT MIN("o"."OrderID")
FROM "Orders" AS "o"
-- test: Min_with_non_matching_types_in_projection_introduces_explicit_cast
-- statement
SELECT MIN(CAST("o"."OrderID" AS BIGINT))
FROM "Orders" AS "o"
WHERE STARTS_WITH("o"."CustomerID", 'A')
-- test: Multiple_collection_navigation_with_FirstOrDefault_chained
-- statement
SELECT "o2"."OrderID", "o2"."ProductID", "o2"."Discount", "o2"."Quantity", "o2"."UnitPrice"
FROM "Customers" AS "c"
LEFT JOIN LATERAL (
    SELECT "o"."OrderID", "o"."ProductID", "o"."Discount", "o"."Quantity", "o"."UnitPrice"
    FROM "Order Details" AS "o"
    WHERE (
        SELECT "o0"."OrderID"
        FROM "Orders" AS "o0"
        WHERE "c"."CustomerID" = "o0"."CustomerID"
        ORDER BY "o0"."OrderID"
        FETCH FIRST 1 ROWS ONLY) IS NOT NULL AND (
        SELECT "o1"."OrderID"
        FROM "Orders" AS "o1"
        WHERE "c"."CustomerID" = "o1"."CustomerID"
        ORDER BY "o1"."OrderID"
        FETCH FIRST 1 ROWS ONLY) = "o"."OrderID"
    ORDER BY "o"."ProductID"
    FETCH FIRST 1 ROWS ONLY
) AS "o2" ON TRUE
WHERE STARTS_WITH("c"."CustomerID", 'F')
ORDER BY "c"."CustomerID"
-- test: Multiple_collection_navigation_with_FirstOrDefault_chained_projecting_scalar
-- statement
SELECT (
    SELECT "o"."ProductID"
    FROM "Order Details" AS "o"
    WHERE (
        SELECT "o0"."OrderID"
        FROM "Orders" AS "o0"
        WHERE "c"."CustomerID" = "o0"."CustomerID"
        ORDER BY "o0"."OrderID"
        FETCH FIRST 1 ROWS ONLY) IS NOT NULL AND (
        SELECT "o1"."OrderID"
        FROM "Orders" AS "o1"
        WHERE "c"."CustomerID" = "o1"."CustomerID"
        ORDER BY "o1"."OrderID"
        FETCH FIRST 1 ROWS ONLY) = "o"."OrderID"
    ORDER BY "o"."ProductID"
    FETCH FIRST 1 ROWS ONLY)
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."CustomerID"
-- test: Not_Any_false
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
-- test: OfType_Select
-- statement
SELECT "c"."City"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
ORDER BY "o"."OrderID"
FETCH FIRST 1 ROWS ONLY
-- test: OfType_Select_OfType_Select
-- statement
SELECT "c"."City"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
ORDER BY "o"."OrderID"
FETCH FIRST 1 ROWS ONLY
-- test: OrderBy_Count_with_predicate
-- statement
SELECT COUNT(*)
FROM "Orders" AS "o"
WHERE "o"."CustomerID" = 'ALFKI'
-- test: OrderBy_Count_with_predicate_client_eval
-- test: OrderBy_Count_with_predicate_client_eval_mixed
-- test: OrderBy_Distinct
-- statement
SELECT DISTINCT "c"."City"
FROM "Customers" AS "c"
-- test: OrderBy_Skip_Last_gives_correct_result
-- statement
@p='20'

SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    ORDER BY "c"."CustomerID"
    OFFSET @p ROWS
) AS "c0"
ORDER BY "c0"."CustomerID" DESC
FETCH FIRST 1 ROWS ONLY
-- test: OrderBy_Take_Last_gives_correct_result
-- statement
@p='20'

SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    ORDER BY "c"."CustomerID"
    FETCH FIRST @p ROWS ONLY
) AS "c0"
ORDER BY "c0"."CustomerID" DESC
FETCH FIRST 1 ROWS ONLY
-- test: OrderBy_Where_Count
-- statement
SELECT COUNT(*)
FROM "Orders" AS "o"
WHERE "o"."CustomerID" = 'ALFKI'
-- test: OrderBy_Where_Count_client_eval
-- test: OrderBy_Where_Count_client_eval_mixed
-- test: OrderBy_Where_Count_with_predicate
-- statement
SELECT COUNT(*)
FROM "Orders" AS "o"
WHERE "o"."OrderID" > 10 AND ("o"."CustomerID" <> 'ALFKI' OR "o"."CustomerID" IS NULL)
-- test: OrderBy_Where_Count_with_predicate_client_eval
-- test: OrderBy_Where_Count_with_predicate_client_eval_mixed
-- test: OrderBy_client_Take
-- statement
@p='10'

SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
ORDER BY (SELECT 1)
FETCH FIRST @p ROWS ONLY
-- test: Project_constant_Sum
-- statement
SELECT COALESCE(SUM(1), 0)
FROM "Employees" AS "e"
-- test: Return_type_of_singular_operator_is_preserved
-- statement
SELECT "c"."CustomerID", "c"."City"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
FETCH FIRST 1 ROWS ONLY
-- statement
SELECT "c"."CustomerID", "c"."City"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
FETCH FIRST 1 ROWS ONLY
-- statement
SELECT "c"."CustomerID", "c"."City"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
FETCH FIRST 2 ROWS ONLY
-- statement
SELECT "c"."CustomerID", "c"."City"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
FETCH FIRST 2 ROWS ONLY
-- statement
SELECT "c"."CustomerID", "c"."City"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."CustomerID" DESC
FETCH FIRST 1 ROWS ONLY
-- statement
SELECT "c"."CustomerID", "c"."City"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
ORDER BY "c"."CustomerID" DESC
FETCH FIRST 1 ROWS ONLY
-- test: Select_All
-- statement
SELECT NOT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "o"."CustomerID" <> 'ALFKI' OR "o"."CustomerID" IS NULL)
-- test: Select_Select_Distinct_Count
-- statement
SELECT COUNT(*)
FROM (
    SELECT DISTINCT "c"."City"
    FROM "Customers" AS "c"
) AS "c0"
-- test: SingleOrDefault_Predicate
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
FETCH FIRST 2 ROWS ONLY
-- test: SingleOrDefault_Throws
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
FETCH FIRST 2 ROWS ONLY
-- test: Single_Predicate
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
FETCH FIRST 2 ROWS ONLY
-- test: Single_Throws
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
FETCH FIRST 2 ROWS ONLY
-- test: String_FirstOrDefault_in_projection_does_not_do_client_eval
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
-- test: Sum_on_float_column
-- statement
SELECT CAST(COALESCE(SUM("o"."Discount"), 0E0) AS REAL)
FROM "Order Details" AS "o"
WHERE "o"."ProductID" = 1
-- test: Sum_on_float_column_in_subquery
-- statement
SELECT "o"."OrderID", (
    SELECT CAST(COALESCE(SUM("o0"."Discount"), 0E0) AS REAL)
    FROM "Order Details" AS "o0"
    WHERE "o"."OrderID" = "o0"."OrderID") AS "Sum"
FROM "Orders" AS "o"
WHERE "o"."OrderID" < 10300
-- test: Sum_over_Any_subquery
-- statement
SELECT COALESCE(SUM(CASE
    WHEN EXISTS (
        SELECT 1
        FROM "Orders" AS "o"
        WHERE "c"."CustomerID" = "o"."CustomerID") THEN (
        SELECT "o0"."OrderID"
        FROM "Orders" AS "o0"
        WHERE "c"."CustomerID" = "o0"."CustomerID"
        FETCH FIRST 1 ROWS ONLY)
    ELSE 0
END), 0)
FROM "Customers" AS "c"
-- test: Sum_over_empty_returns_zero
-- statement
SELECT COALESCE(SUM("o"."OrderID"), 0)
FROM "Orders" AS "o"
WHERE "o"."OrderID" = 42
-- test: Sum_over_explicit_cast_over_column
-- statement
SELECT COALESCE(SUM(CAST("o"."OrderID" AS BIGINT)), 0)
FROM "Orders" AS "o"
-- test: Sum_over_min_subquery
-- statement
SELECT COALESCE(SUM((
    SELECT COALESCE(SUM(5 + (
        SELECT MIN("o0"."ProductID")
        FROM "Order Details" AS "o0"
        WHERE "o"."OrderID" = "o0"."OrderID")), 0)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")), 0)
FROM "Customers" AS "c"
-- test: Sum_over_nested_subquery
-- statement
SELECT COALESCE(SUM((
    SELECT COALESCE(SUM(5 + (
        SELECT COALESCE(SUM("o0"."ProductID"), 0)
        FROM "Order Details" AS "o0"
        WHERE "o"."OrderID" = "o0"."OrderID")), 0)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")), 0)
FROM "Customers" AS "c"
-- test: Sum_over_scalar_returning_subquery
-- statement
SELECT COALESCE(SUM((
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    FETCH FIRST 1 ROWS ONLY)), 0)
FROM "Customers" AS "c"
-- test: Sum_over_subquery
-- statement
SELECT COALESCE(SUM((
    SELECT COALESCE(SUM("o"."OrderID"), 0)
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")), 0)
FROM "Customers" AS "c"
-- test: Sum_over_uncorrelated_subquery
-- statement
SELECT COALESCE(SUM((
    SELECT COUNT(*)
    FROM "Orders" AS "o"
    WHERE "o"."OrderID" > 10300)), 0)
FROM "Customers" AS "c"
-- test: Sum_with_arg
-- statement
SELECT COALESCE(SUM("o"."OrderID"), 0)
FROM "Orders" AS "o"
-- test: Sum_with_arg_expression
-- statement
SELECT COALESCE(SUM("o"."OrderID" + "o"."OrderID"), 0)
FROM "Orders" AS "o"
-- test: Sum_with_binary_expression
-- statement
SELECT COALESCE(SUM("o"."OrderID" * 2), 0)
FROM "Orders" AS "o"
-- test: Sum_with_coalesce
-- statement
SELECT COALESCE(SUM(COALESCE("p"."UnitPrice", 0.0)), 0.0)
FROM "Products" AS "p"
WHERE "p"."ProductID" < 40
-- test: Sum_with_division_on_decimal
-- statement
SELECT COALESCE(SUM(CAST("o"."Quantity" AS DECIMAL(28, 10)) / 2.09), 0.0)
FROM "Order Details" AS "o"
-- test: Sum_with_division_on_decimal_no_significant_digits
-- statement
SELECT COALESCE(SUM(CAST("o"."Quantity" AS DECIMAL(28, 10)) / 2.0), 0.0)
FROM "Order Details" AS "o"
-- test: Sum_with_no_arg
-- statement
SELECT COALESCE(SUM("o"."OrderID"), 0)
FROM "Orders" AS "o"
-- test: Sum_with_no_arg_empty
-- statement
SELECT COALESCE(SUM("o"."OrderID"), 0)
FROM "Orders" AS "o"
WHERE "o"."OrderID" = 42
-- test: Sum_with_no_data_cast_to_nullable
-- statement
SELECT COALESCE(SUM("o"."OrderID"), 0)
FROM "Orders" AS "o"
WHERE "o"."OrderID" < 0
-- test: Sum_with_no_data_nullable
-- statement
SELECT COALESCE(SUM("p"."SupplierID"), 0)
FROM "Products" AS "p"
-- test: Where_First
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = 'London'
ORDER BY "c"."ContactName"
FETCH FIRST 1 ROWS ONLY
-- test: Where_FirstOrDefault
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = 'London'
ORDER BY "c"."ContactName"
FETCH FIRST 1 ROWS ONLY
-- test: Where_Last
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = 'London'
ORDER BY "c"."ContactName" DESC
FETCH FIRST 1 ROWS ONLY
-- test: Where_LastOrDefault
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = 'London'
ORDER BY "c"."ContactName" DESC
FETCH FIRST 1 ROWS ONLY
-- test: Where_OrderBy_Count
-- statement
SELECT COUNT(*)
FROM "Orders" AS "o"
WHERE "o"."CustomerID" = 'ALFKI'
-- test: Where_OrderBy_Count_client_eval
-- test: Where_Single
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
FETCH FIRST 2 ROWS ONLY
-- test: Where_SingleOrDefault
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
FETCH FIRST 2 ROWS ONLY
-- test: Where_subquery_all_not_equals
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" NOT IN ('ABCDE', 'ALFKI', 'ANATR')
-- test: Where_subquery_all_not_equals_operator
-- statement
@ids1='ABCDE'
@ids2='ALFKI'
@ids3='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" NOT IN (@ids1, @ids2, @ids3)
-- test: Where_subquery_all_not_equals_static
-- statement
@ids1='ABCDE'
@ids2='ALFKI'
@ids3='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" NOT IN (@ids1, @ids2, @ids3)
-- test: Where_subquery_any_equals
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN ('ABCDE', 'ALFKI', 'ANATR')
-- test: Where_subquery_any_equals_operator
-- statement
@ids1='ABCDE'
@ids2='ALFKI'
@ids3='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@ids1, @ids2, @ids3)
-- test: Where_subquery_any_equals_static
-- statement
@ids1='ABCDE'
@ids2='ALFKI'
@ids3='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@ids1, @ids2, @ids3)
-- test: Where_subquery_where_all
-- statement
@ids1='ABCDE'
@ids2='ALFKI'
@ids3='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = 'México D.F.' AND "c"."CustomerID" NOT IN (@ids1, @ids2, @ids3)
-- statement
@ids1='ABCDE'
@ids2='ALFKI'
@ids3='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = 'México D.F.' AND "c"."CustomerID" NOT IN (@ids1, @ids2, @ids3)
-- test: Where_subquery_where_any
-- statement
@ids1='ABCDE'
@ids2='ALFKI'
@ids3='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = 'México D.F.' AND "c"."CustomerID" IN (@ids1, @ids2, @ids3)
-- statement
@ids1='ABCDE'
@ids2='ALFKI'
@ids3='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = 'México D.F.' AND "c"."CustomerID" IN (@ids1, @ids2, @ids3)
