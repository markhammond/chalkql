-- test: Array_of_parameters_Contains_OrElse_comparison_with_constant_gets_combined_to_one_in
-- statement
@prm1='ALFKI'
@prm2='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@prm1, @prm2, 'ANTON')
-- test: Case_block_simplification_works_correctly
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE CASE
    WHEN "c"."Region" IS NULL THEN 'OR'
    ELSE "c"."Region"
END = 'OR'
-- test: Constant_array_Contains_AndAlso_another_Contains_gets_combined_to_one_in_with_overlap
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" NOT IN ('ALFKI', 'ANATR', 'ANTON')
-- test: Constant_array_Contains_OrElse_another_Contains_gets_combined_to_one_in_with_overlap
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN ('ALFKI', 'ANATR', 'ANTON')
-- test: Constant_array_Contains_OrElse_comparison_with_constant_gets_combined_to_one_in
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN ('ALFKI', 'ANATR', 'ANTON')
-- test: Constant_array_Contains_OrElse_comparison_with_constant_gets_combined_to_one_in_with_overlap
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN ('ANTON', 'ALFKI', 'ANATR')
-- test: Decimal_cast_to_double_works
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE CAST("p"."UnitPrice" AS DOUBLE) > 100E0
-- test: EF_Constant
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: EF_Constant_does_not_parameterized_as_part_of_bigger_subtree
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = ('ALF' || 'KI')
-- test: EF_Constant_with_non_evaluatable_argument_throws
-- test: EF_Constant_with_subtree
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: EF_MultipleParameters_with_non_evaluatable_argument_throws
-- test: EF_Parameter
-- statement
@p='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @p
-- test: EF_Parameter_does_not_parameterized_as_part_of_bigger_subtree
-- statement
@id='ALF'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = (@id || 'KI')
-- test: EF_Parameter_with_non_evaluatable_argument_throws
-- test: EF_Parameter_with_subtree
-- statement
@p='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @p
-- test: ElementAtOrDefault_over_custom_projection_compared_to_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE NOT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    OFFSET 7 ROWS)
-- test: ElementAt_over_custom_projection_compared_to_not_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    OFFSET 3 ROWS)
-- test: Enclosing_class_const_member_does_not_generate_parameter
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderID" = 10274
-- test: Enclosing_class_readonly_member_generates_parameter
-- statement
@ReadOnlyProperty='10275'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderID" = @ReadOnlyProperty
-- test: Enclosing_class_settable_member_generates_parameter
-- statement
@SettableProperty='10274'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderID" = @SettableProperty
-- statement
@SettableProperty='10275'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderID" = @SettableProperty
-- test: Filter_non_nullable_value_after_FirstOrDefault_on_empty_collection
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE (
    SELECT CHAR_LENGTH("o"."CustomerID")
    FROM "Orders" AS "o"
    WHERE "o"."CustomerID" = 'John Doe'
    FETCH FIRST 1 ROWS ONLY) = 0
-- test: Filter_with_EF_Property_using_closure_for_property_name
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: Filter_with_EF_Property_using_function_for_property_name
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: Filter_with_property_compared_to_null_wrapped_in_explicit_convert_to_object
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."Region" IS NULL
-- test: FirstOrDefault_over_custom_projection_compared_to_not_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
-- test: FirstOrDefault_over_custom_projection_compared_to_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE NOT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
-- test: FirstOrDefault_over_scalar_projection_compared_to_not_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    FETCH FIRST 1 ROWS ONLY) IS NOT NULL
-- test: FirstOrDefault_over_scalar_projection_compared_to_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    FETCH FIRST 1 ROWS ONLY) IS NULL
-- test: First_over_custom_projection_compared_to_not_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
-- test: First_over_custom_projection_compared_to_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE NOT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
-- test: Generic_Ilist_contains_translates_to_server
-- statement
@cities1='Seattle'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @cities1
-- test: GetType_on_non_hierarchy1
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: GetType_on_non_hierarchy2
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE FALSE
-- test: GetType_on_non_hierarchy3
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE FALSE
-- test: GetType_on_non_hierarchy4
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: Implicit_cast_in_predicate
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."CustomerID" = '1337'
-- statement
@prm_Value='1337'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."CustomerID" = @prm_Value
-- statement
@ToString='1337'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."CustomerID" = @ToString
-- statement
@p='1337'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."CustomerID" = @p
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."CustomerID" = '1337'
-- test: Interface_casting_though_generic_method
-- statement
@id='10252'

SELECT "o"."OrderID" AS "Id"
FROM "Orders" AS "o"
WHERE "o"."OrderID" = @id
-- statement
SELECT "o"."OrderID" AS "Id"
FROM "Orders" AS "o"
WHERE "o"."OrderID" = 10252
-- statement
SELECT "o"."OrderID" AS "Id"
FROM "Orders" AS "o"
WHERE "o"."OrderID" = 10252
-- statement
SELECT "o"."OrderID" AS "Id"
FROM "Orders" AS "o"
WHERE "o"."OrderID" = 10252
-- test: LastOrDefault_over_custom_projection_compared_to_not_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
-- test: LastOrDefault_over_custom_projection_compared_to_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE NOT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
-- test: Last_over_custom_projection_compared_to_not_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
-- test: Last_over_custom_projection_compared_to_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE NOT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
-- test: Multiple_AndAlso_on_same_column_converted_to_in_using_parameters
-- statement
@prm1='ALFKI'
@prm2='ANATR'
@prm3='ANTON'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" <> @prm1 AND "c"."CustomerID" <> @prm2 AND "c"."CustomerID" <> @prm3
-- test: Multiple_OrElse_on_same_column_converted_to_in_with_overlap
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN ('ALFKI', 'ANATR', 'ANTON')
-- test: Multiple_OrElse_on_same_column_with_null_constant_comparison_converted_to_in
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."Region" IN ('WA', 'OR', 'BC') OR "c"."Region" IS NULL
-- test: Multiple_OrElse_on_same_column_with_null_parameter_comparison_converted_to_in
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."Region" IN ('WA', 'OR') OR "c"."Region" IS NULL OR "c"."Region" = 'BC'
-- test: Parameter_array_Contains_OrElse_comparison_with_constant
-- statement
@array1='ALFKI'
@array2='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@array1, @array2) OR "c"."CustomerID" = 'ANTON'
-- test: Parameter_array_Contains_OrElse_comparison_with_parameter_with_overlap
-- statement
@prm1='ANTON'
@array1='ALFKI'
@array2='ANATR'
@prm2='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @prm1 OR "c"."CustomerID" IN (@array1, @array2) OR "c"."CustomerID" = @prm2
-- test: Simplifiable_coalesce_over_nullable
-- statement
@p='10248'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderID" = @p
-- test: SingleOrDefault_over_custom_projection_compared_to_not_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
-- test: SingleOrDefault_over_custom_projection_compared_to_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE NOT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
-- test: Single_over_custom_projection_compared_to_not_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
-- test: Single_over_custom_projection_compared_to_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE NOT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
-- test: Skip_and_Where_evaluation_order
-- statement
@p='3'

SELECT "e0"."EmployeeID", "e0"."City", "e0"."Country", "e0"."FirstName", "e0"."ReportsTo", "e0"."Title"
FROM (
    SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
    FROM "Employees" AS "e"
    ORDER BY "e"."EmployeeID"
    OFFSET @p ROWS
) AS "e0"
WHERE (MOD("e0"."EmployeeID", 2)) = 0
ORDER BY "e0"."EmployeeID"
-- test: Take_and_Distinct_evaluation_order
-- statement
@p='3'

SELECT DISTINCT "c0"."ContactTitle"
FROM (
    SELECT "c"."ContactTitle"
    FROM "Customers" AS "c"
    ORDER BY "c"."ContactTitle"
    FETCH FIRST @p ROWS ONLY
) AS "c0"
-- test: Take_and_Where_evaluation_order
-- statement
@p='3'

SELECT "e0"."EmployeeID", "e0"."City", "e0"."Country", "e0"."FirstName", "e0"."ReportsTo", "e0"."Title"
FROM (
    SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
    FROM "Employees" AS "e"
    ORDER BY "e"."EmployeeID"
    FETCH FIRST @p ROWS ONLY
) AS "e0"
WHERE (MOD("e0"."EmployeeID", 2)) = 0
ORDER BY "e0"."EmployeeID"
-- test: Two_parameters_with_same_case_insensitive_name_get_uniquified
-- statement
@customerID='ANATR'
@customerId0='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @customerID OR "c"."CustomerID" = @customerId0
-- test: Two_parameters_with_same_name_get_uniquified
-- statement
@customerId='ANATR'
@customerId1='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @customerId OR "c"."CustomerID" = @customerId1
-- test: Two_sets_of_comparison_combine_correctly
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ANATR'
-- test: Two_sets_of_comparison_combine_correctly2
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."Region" IS NOT NULL AND "c"."Region" <> 'WA'
-- test: TypeBinary_short_circuit
-- statement
@p='False'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE @p
-- test: Using_same_parameter_twice_in_query_generates_one_sql_parameter
-- statement
@i='10'

SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE ((CAST(@i AS VARCHAR) || "c"."CustomerID") || CAST(@i AS VARCHAR)) = '10ALFKI10'
-- test: Where_Contains_and_comparison
-- statement
@customerIds1='ALFKI'
@customerIds2='FISSA'
@customerIds3='WHITC'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@customerIds1, @customerIds2, @customerIds3) AND "c"."City" = 'Seattle'
-- test: Where_Contains_or_comparison
-- statement
@customerIds1='ALFKI'
@customerIds2='FISSA'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" IN (@customerIds1, @customerIds2) OR "c"."City" = 'Seattle'
-- test: Where_Is_on_same_type
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: Where_Queryable_AsEnumerable_Contains
-- statement
SELECT "c"."CustomerID", "o0"."CustomerID", "o0"."OrderID"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE 'ALFKI' IN (
    SELECT "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "o"."CustomerID" = "c"."CustomerID"
)
ORDER BY "c"."CustomerID"
-- test: Where_Queryable_AsEnumerable_Contains_negated
-- statement
SELECT "c"."CustomerID", "o0"."CustomerID", "o0"."OrderID"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE NOT (COALESCE('ALFKI' IN (
    SELECT "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "o"."CustomerID" = "c"."CustomerID"
), FALSE))
ORDER BY "c"."CustomerID"
-- test: Where_Queryable_AsEnumerable_Count
-- statement
SELECT "c"."CustomerID", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE (
    SELECT COUNT(*)
    FROM "Orders" AS "o"
    WHERE "o"."CustomerID" = "c"."CustomerID") = 0
ORDER BY "c"."CustomerID"
-- test: Where_Queryable_ToArray_Contains
-- statement
SELECT "c"."CustomerID", "o0"."CustomerID", "o0"."OrderID"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE 'ALFKI' IN (
    SELECT "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "o"."CustomerID" = "c"."CustomerID"
)
ORDER BY "c"."CustomerID"
-- test: Where_Queryable_ToArray_Count
-- statement
SELECT "c"."CustomerID", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE (
    SELECT COUNT(*)
    FROM "Orders" AS "o"
    WHERE "o"."CustomerID" = "c"."CustomerID") = 0
ORDER BY "c"."CustomerID"
-- test: Where_Queryable_ToArray_Length_member
-- statement
SELECT "c"."CustomerID", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE (
    SELECT COUNT(*)
    FROM "Orders" AS "o"
    WHERE "o"."CustomerID" = "c"."CustomerID") = 0
ORDER BY "c"."CustomerID"
-- test: Where_Queryable_ToList_Contains
-- statement
SELECT "c"."CustomerID", "o0"."CustomerID", "o0"."OrderID"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE 'ALFKI' IN (
    SELECT "o"."CustomerID"
    FROM "Orders" AS "o"
    WHERE "o"."CustomerID" = "c"."CustomerID"
)
ORDER BY "c"."CustomerID"
-- test: Where_Queryable_ToList_Count
-- statement
SELECT "c"."CustomerID", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE (
    SELECT COUNT(*)
    FROM "Orders" AS "o"
    WHERE "o"."CustomerID" = "c"."CustomerID") = 0
ORDER BY "c"."CustomerID"
-- test: Where_Queryable_ToList_Count_member
-- statement
SELECT "c"."CustomerID", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE (
    SELECT COUNT(*)
    FROM "Orders" AS "o"
    WHERE "o"."CustomerID" = "c"."CustomerID") = 0
ORDER BY "c"."CustomerID"
-- test: Where_array_index
-- statement
@p='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @p
-- test: Where_array_of_object_contains_over_value_type
-- statement
@orderIds1='10248'
@orderIds2='10249'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderID" IN (@orderIds1, @orderIds2)
-- test: Where_as_queryable_expression
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND "o"."CustomerID" = 'ALFKI')
-- test: Where_bool_client_side_negated
-- test: Where_bool_closure
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE FALSE
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: Where_bool_member
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE "p"."Discontinued"
-- test: Where_bool_member_and_parameter_compared_to_binary_expression_nested
-- statement
@prm='True'

SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE "p"."Discontinued" = (("p"."ProductID" > 50) <> @prm)
-- test: Where_bool_member_compared_to_binary_expression
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE "p"."Discontinued" = ("p"."ProductID" > 50)
-- test: Where_bool_member_equals_constant
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE "p"."Discontinued"
-- test: Where_bool_member_false
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE NOT ("p"."Discontinued")
-- test: Where_bool_member_false_shadow
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE NOT ("p"."Discontinued")
-- test: Where_bool_member_in_complex_predicate
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE ("p"."ProductID" > 100 AND "p"."Discontinued") OR "p"."Discontinued"
-- test: Where_bool_member_negated_twice
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE "p"."Discontinued"
-- test: Where_bool_member_shadow
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE "p"."Discontinued"
-- test: Where_bool_parameter
-- statement
@prm='True'

SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE @prm
-- test: Where_bool_parameter_compared_to_binary_expression
-- statement
@prm='True'

SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE ("p"."ProductID" > 50) <> @prm
-- test: Where_chain
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."CustomerID" = 'QUICK' AND "o"."OrderDate" > TIMESTAMP '1998-01-01 00:00:00'
-- test: Where_client
-- test: Where_client_and_server_non_top_level
-- test: Where_client_and_server_top_level
-- test: Where_client_deep_inside_predicate_and_server_top_level
-- test: Where_client_or_server_top_level
-- test: Where_collection_navigation_AsEnumerable_Contains
-- statement
@entity_equality_order_OrderID='10248' (Nullable = true)

SELECT "c"."CustomerID", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND "o"."OrderID" = @entity_equality_order_OrderID)
ORDER BY "c"."CustomerID", "o0"."OrderID"
-- test: Where_collection_navigation_AsEnumerable_Count
-- statement
SELECT "o"."OrderID", "o1"."OrderID", "o1"."ProductID", "o1"."Discount", "o1"."Quantity", "o1"."UnitPrice"
FROM "Orders" AS "o"
LEFT JOIN "Order Details" AS "o1" ON "o"."OrderID" = "o1"."OrderID"
WHERE "o"."OrderID" < 10300 AND (
    SELECT COUNT(*)
    FROM "Order Details" AS "o0"
    WHERE "o"."OrderID" = "o0"."OrderID") = 5
ORDER BY "o"."OrderID", "o1"."OrderID"
-- test: Where_collection_navigation_ToArray_Contains
-- statement
@entity_equality_order_OrderID='10248' (Nullable = true)

SELECT "c"."CustomerID", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND "o"."OrderID" = @entity_equality_order_OrderID)
ORDER BY "c"."CustomerID", "o0"."OrderID"
-- test: Where_collection_navigation_ToArray_Count
-- statement
SELECT "o"."OrderID", "o1"."OrderID", "o1"."ProductID", "o1"."Discount", "o1"."Quantity", "o1"."UnitPrice"
FROM "Orders" AS "o"
LEFT JOIN "Order Details" AS "o1" ON "o"."OrderID" = "o1"."OrderID"
WHERE "o"."OrderID" < 10300 AND (
    SELECT COUNT(*)
    FROM "Order Details" AS "o0"
    WHERE "o"."OrderID" = "o0"."OrderID") = 4
ORDER BY "o"."OrderID", "o1"."OrderID"
-- test: Where_collection_navigation_ToArray_Length_member
-- statement
SELECT "o"."OrderID", "o1"."OrderID", "o1"."ProductID", "o1"."Discount", "o1"."Quantity", "o1"."UnitPrice"
FROM "Orders" AS "o"
LEFT JOIN "Order Details" AS "o1" ON "o"."OrderID" = "o1"."OrderID"
WHERE "o"."OrderID" < 10300 AND (
    SELECT COUNT(*)
    FROM "Order Details" AS "o0"
    WHERE "o"."OrderID" = "o0"."OrderID") = 3
ORDER BY "o"."OrderID", "o1"."OrderID"
-- test: Where_collection_navigation_ToList_Contains
-- statement
@entity_equality_order_OrderID='10248' (Nullable = true)

SELECT "c"."CustomerID", "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o0" ON "c"."CustomerID" = "o0"."CustomerID"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID" AND "o"."OrderID" = @entity_equality_order_OrderID)
ORDER BY "c"."CustomerID", "o0"."OrderID"
-- test: Where_collection_navigation_ToList_Count
-- statement
SELECT "o"."OrderID", "o1"."OrderID", "o1"."ProductID", "o1"."Discount", "o1"."Quantity", "o1"."UnitPrice"
FROM "Orders" AS "o"
LEFT JOIN "Order Details" AS "o1" ON "o"."OrderID" = "o1"."OrderID"
WHERE "o"."OrderID" < 10300 AND (
    SELECT COUNT(*)
    FROM "Order Details" AS "o0"
    WHERE "o"."OrderID" = "o0"."OrderID") = 4
ORDER BY "o"."OrderID", "o1"."OrderID"
-- test: Where_collection_navigation_ToList_Count_member
-- statement
SELECT "o"."OrderID", "o1"."OrderID", "o1"."ProductID", "o1"."Discount", "o1"."Quantity", "o1"."UnitPrice"
FROM "Orders" AS "o"
LEFT JOIN "Order Details" AS "o1" ON "o"."OrderID" = "o1"."OrderID"
WHERE "o"."OrderID" < 10300 AND (
    SELECT COUNT(*)
    FROM "Order Details" AS "o0"
    WHERE "o"."OrderID" = "o0"."OrderID") = 3
ORDER BY "o"."OrderID", "o1"."OrderID"
-- test: Where_compare_constructed_equal
-- test: Where_compare_constructed_multi_value_equal
-- test: Where_compare_constructed_multi_value_not_equal
-- test: Where_compare_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."Region" IS NULL AND "c"."Country" = 'UK'
-- test: Where_compare_null_with_cast_to_object
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."Region" IS NULL
-- test: Where_compare_tuple_constructed_equal
-- test: Where_compare_tuple_constructed_multi_value_equal
-- test: Where_compare_tuple_constructed_multi_value_not_equal
-- test: Where_compare_tuple_create_constructed_equal
-- test: Where_compare_tuple_create_constructed_multi_value_equal
-- test: Where_compare_tuple_create_constructed_multi_value_not_equal
-- test: Where_compare_with_both_cast_to_object
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = 'London'
-- test: Where_comparison_nullable_type_not_null
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE "e"."ReportsTo" = 2
-- test: Where_comparison_nullable_type_null
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE "e"."ReportsTo" IS NULL
-- test: Where_comparison_to_nullable_bool
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE ENDS_WITH("c"."CustomerID", 'KI')
-- test: Where_complex_negated_expression_optimized
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE NOT ("p"."Discontinued") AND "p"."ProductID" < 60 AND "p"."ProductID" > 30
-- test: Where_constant_is_not_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: Where_constant_is_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE FALSE
-- test: Where_contains_on_navigation
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE EXISTS (
    SELECT 1
    FROM "Customers" AS "c"
    WHERE "o"."OrderID" IN (
        SELECT "o0"."OrderID"
        FROM "Orders" AS "o0"
        WHERE "c"."CustomerID" = "o0"."CustomerID"
    ))
-- test: Where_de_morgan_and_optimized
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE NOT ("p"."Discontinued") OR "p"."ProductID" >= 20
-- test: Where_de_morgan_or_optimized
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE NOT ("p"."Discontinued") AND "p"."ProductID" >= 20
-- test: Where_default
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."Fax" IS NULL
-- test: Where_dictionary_key_access_closure
-- statement
@get_Item='London'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @get_Item
-- test: Where_equals_method_int
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE "e"."EmployeeID" = 1
-- test: Where_equals_on_matched_nullable_int_types
-- statement
@nullableIntPrm='2' (Nullable = true)

SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE @nullableIntPrm = "e"."ReportsTo"
-- statement
@nullableIntPrm='2' (Nullable = true)

SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE "e"."ReportsTo" = @nullableIntPrm
-- test: Where_equals_on_mismatched_types_int_nullable_int
-- statement
@intPrm='2'

SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE "e"."ReportsTo" = @intPrm
-- statement
@intPrm='2'

SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE @intPrm = "e"."ReportsTo"
-- test: Where_equals_on_mismatched_types_nullable_int_long
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE FALSE
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE FALSE
-- test: Where_equals_on_mismatched_types_nullable_long_nullable_int
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE FALSE
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE FALSE
-- test: Where_equals_on_null_nullable_int_types
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE "e"."ReportsTo" IS NULL
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE "e"."ReportsTo" IS NULL
-- test: Where_equals_using_int_overload_on_mismatched_types
-- statement
@p='1'

SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE "e"."EmployeeID" = @p
-- test: Where_equals_using_object_overload_on_mismatched_types
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE FALSE
-- test: Where_expression_invoke_1
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: Where_expression_invoke_2
-- statement
SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
LEFT JOIN "Customers" AS "c" ON "o"."CustomerID" = "c"."CustomerID"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: Where_expression_invoke_3
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: Where_false
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE FALSE
-- test: Where_field_access_closure_via_query_cache
-- statement
@city_InstanceFieldValue='London'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @city_InstanceFieldValue
-- statement
@city_InstanceFieldValue='Seattle'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @city_InstanceFieldValue
-- test: Where_identity_comparison
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = "c"."City" OR "c"."City" IS NULL
-- test: Where_in_optimization_multiple
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Customers" AS "c"
CROSS JOIN "Employees" AS "e"
WHERE "c"."City" IN ('London', 'Berlin') OR "c"."CustomerID" = 'ALFKI' OR "c"."CustomerID" = 'ABCDE'
-- test: Where_indexer_closure
-- statement
@p='London'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @p
-- test: Where_is_conditional
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE FALSE
-- test: Where_is_not_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" IS NOT NULL
-- test: Where_is_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."Region" IS NULL
-- test: Where_list_object_contains_over_value_type
-- statement
@orderIds1='10248'
@orderIds2='10249'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
WHERE "o"."OrderID" IN (@orderIds1, @orderIds2)
-- test: Where_method_call_closure_via_query_cache
-- statement
@GetCity='London'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @GetCity
-- statement
@GetCity='Seattle'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @GetCity
-- test: Where_method_call_nullable_type_closure_via_query_cache
-- statement
@p='2' (Nullable = true)

SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE CAST("e"."ReportsTo" AS BIGINT) = @p
-- statement
@p='5' (Nullable = true)

SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE CAST("e"."ReportsTo" AS BIGINT) = @p
-- test: Where_method_call_nullable_type_reverse_closure_via_query_cache
-- statement
@p='1' (Nullable = true)

SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE CAST("e"."EmployeeID" AS BIGINT) > @p
-- statement
@p='5' (Nullable = true)

SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE CAST("e"."EmployeeID" AS BIGINT) > @p
-- test: Where_multiple_contains_in_subquery_with_and
-- statement
SELECT "o"."OrderID", "o"."ProductID", "o"."Discount", "o"."Quantity", "o"."UnitPrice"
FROM "Order Details" AS "o"
WHERE "o"."ProductID" IN (
    SELECT "p"."ProductID"
    FROM "Products" AS "p"
    ORDER BY "p"."ProductID"
    FETCH FIRST 20 ROWS ONLY
) AND "o"."OrderID" IN (
    SELECT "o0"."OrderID"
    FROM "Orders" AS "o0"
    ORDER BY "o0"."OrderID"
    FETCH FIRST 10 ROWS ONLY
)
-- test: Where_multiple_contains_in_subquery_with_or
-- statement
SELECT "o"."OrderID", "o"."ProductID", "o"."Discount", "o"."Quantity", "o"."UnitPrice"
FROM "Order Details" AS "o"
WHERE "o"."ProductID" IN (
    SELECT "p"."ProductID"
    FROM "Products" AS "p"
    ORDER BY "p"."ProductID"
    FETCH FIRST 1 ROWS ONLY
) OR "o"."OrderID" IN (
    SELECT "o0"."OrderID"
    FROM "Orders" AS "o0"
    ORDER BY "o0"."OrderID"
    FETCH FIRST 1 ROWS ONLY
)
-- test: Where_named_tuple_item_closure
-- statement
@predicateTuple_Item2='London'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @predicateTuple_Item2
-- test: Where_navigation_contains
-- statement
SELECT "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    WHERE "c"."CustomerID" = 'ALFKI'
    FETCH FIRST 2 ROWS ONLY
) AS "c0"
LEFT JOIN "Orders" AS "o" ON "c0"."CustomerID" = "o"."CustomerID"
ORDER BY "c0"."CustomerID"
-- statement
@entity_equality_customer_Orders_OrderID1='10643'
@entity_equality_customer_Orders_OrderID2='10692'
@entity_equality_customer_Orders_OrderID3='10702'
@entity_equality_customer_Orders_OrderID4='10835'
@entity_equality_customer_Orders_OrderID5='10952'
@entity_equality_customer_Orders_OrderID6='11011'
@entity_equality_customer_Orders_OrderID7='11011'
@entity_equality_customer_Orders_OrderID8='11011'
@entity_equality_customer_Orders_OrderID9='11011'
@entity_equality_customer_Orders_OrderID10='11011'

SELECT "o"."OrderID", "o"."ProductID", "o"."Discount", "o"."Quantity", "o"."UnitPrice"
FROM "Order Details" AS "o"
INNER JOIN "Orders" AS "o0" ON "o"."OrderID" = "o0"."OrderID"
WHERE "o0"."OrderID" IN (@entity_equality_customer_Orders_OrderID1, @entity_equality_customer_Orders_OrderID2, @entity_equality_customer_Orders_OrderID3, @entity_equality_customer_Orders_OrderID4, @entity_equality_customer_Orders_OrderID5, @entity_equality_customer_Orders_OrderID6, @entity_equality_customer_Orders_OrderID7, @entity_equality_customer_Orders_OrderID8, @entity_equality_customer_Orders_OrderID9, @entity_equality_customer_Orders_OrderID10)
-- test: Where_negated_boolean_expression_compared_to_another_negated_boolean_expression
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE ("p"."ProductID" <= 50) = ("p"."ProductID" <= 20)
-- test: Where_nested_field_access_closure_via_query_cache
-- statement
@city_Nested_InstanceFieldValue='London'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @city_Nested_InstanceFieldValue
-- statement
@city_Nested_InstanceFieldValue='Seattle'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @city_Nested_InstanceFieldValue
-- test: Where_nested_field_access_closure_via_query_cache_error_method_null
-- test: Where_nested_field_access_closure_via_query_cache_error_null
-- test: Where_nested_property_access_closure_via_query_cache
-- statement
@city_Nested_InstancePropertyValue='London'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @city_Nested_InstancePropertyValue
-- statement
@city_Nested_InstancePropertyValue='Seattle'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @city_Nested_InstancePropertyValue
-- test: Where_new_instance_field_access_closure_via_query_cache
-- statement
@InstanceFieldValue='London'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @InstanceFieldValue
-- statement
@InstanceFieldValue='Seattle'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @InstanceFieldValue
-- test: Where_new_instance_field_access_query_cache
-- statement
@InstanceFieldValue='London'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @InstanceFieldValue
-- statement
@InstanceFieldValue='Seattle'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @InstanceFieldValue
-- test: Where_not_bool_member_compared_to_binary_expression
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE "p"."Discontinued" <> ("p"."ProductID" > 50)
-- test: Where_not_bool_member_compared_to_not_bool_member
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
-- test: Where_not_in_optimization1
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Customers" AS "c"
CROSS JOIN "Employees" AS "e"
WHERE ("c"."City" <> 'London' OR "c"."City" IS NULL) AND ("e"."City" <> 'London' OR "e"."City" IS NULL)
-- test: Where_not_in_optimization2
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Customers" AS "c"
CROSS JOIN "Employees" AS "e"
WHERE "c"."City" NOT IN ('London', 'Berlin') OR "c"."City" IS NULL
-- test: Where_not_in_optimization3
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Customers" AS "c"
CROSS JOIN "Employees" AS "e"
WHERE "c"."City" NOT IN ('London', 'Berlin', 'Seattle') OR "c"."City" IS NULL
-- test: Where_not_in_optimization4
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Customers" AS "c"
CROSS JOIN "Employees" AS "e"
WHERE "c"."City" NOT IN ('London', 'Berlin', 'Seattle', 'Lisboa') OR "c"."City" IS NULL
-- test: Where_null_is_not_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE FALSE
-- test: Where_null_is_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: Where_poco_closure
-- statement
@entity_equality_customer_CustomerID='ALFKI'

SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @entity_equality_customer_CustomerID
-- statement
@entity_equality_customer_CustomerID='ANATR'

SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @entity_equality_customer_CustomerID
-- test: Where_primitive
-- statement
@p='9'

SELECT "e0"."EmployeeID"
FROM (
    SELECT "e"."EmployeeID"
    FROM "Employees" AS "e"
    FETCH FIRST @p ROWS ONLY
) AS "e0"
WHERE "e0"."EmployeeID" = 5
-- test: Where_primitive_tracked
-- statement
@p='9'

SELECT "e0"."EmployeeID", "e0"."City", "e0"."Country", "e0"."FirstName", "e0"."ReportsTo", "e0"."Title"
FROM (
    SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
    FROM "Employees" AS "e"
    FETCH FIRST @p ROWS ONLY
) AS "e0"
WHERE "e0"."EmployeeID" = 5
-- test: Where_primitive_tracked2
-- statement
@p='9'

SELECT "e0"."EmployeeID", "e0"."City", "e0"."Country", "e0"."FirstName", "e0"."ReportsTo", "e0"."Title"
FROM (
    SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
    FROM "Employees" AS "e"
    FETCH FIRST @p ROWS ONLY
) AS "e0"
WHERE "e0"."EmployeeID" = 5
-- test: Where_projection
-- statement
SELECT "c"."CompanyName"
FROM "Customers" AS "c"
WHERE "c"."City" = 'London'
-- test: Where_property_access_closure_via_query_cache
-- statement
@city_InstancePropertyValue='London'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @city_InstancePropertyValue
-- statement
@city_InstancePropertyValue='Seattle'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @city_InstancePropertyValue
-- test: Where_select_many_and
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Customers" AS "c"
CROSS JOIN "Employees" AS "e"
WHERE "c"."City" = 'London' AND "c"."Country" = 'UK' AND "e"."City" = 'London' AND "e"."Country" = 'UK'
-- test: Where_shadow_subquery_FirstOrDefault
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE "e"."Title" = (
    SELECT "e0"."Title"
    FROM "Employees" AS "e0"
    ORDER BY "e0"."Title"
    FETCH FIRST 1 ROWS ONLY) OR ("e"."Title" IS NULL AND (
    SELECT "e0"."Title"
    FROM "Employees" AS "e0"
    ORDER BY "e0"."Title"
    FETCH FIRST 1 ROWS ONLY) IS NULL)
-- test: Where_short_member_comparison
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE "p"."UnitsInStock" > 10
-- test: Where_simple
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = 'London'
-- test: Where_simple_closure
-- statement
@city='London'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @city
-- test: Where_simple_closure_constant
-- statement
@predicate='True'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE @predicate
-- test: Where_simple_closure_via_query_cache
-- statement
@city='London'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @city
-- statement
@city='Seattle'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @city
-- test: Where_simple_closure_via_query_cache_nullable_type
-- statement
@p='2' (Nullable = true)

SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE CAST("e"."ReportsTo" AS BIGINT) = @p
-- statement
@p='5' (Nullable = true)

SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE CAST("e"."ReportsTo" AS BIGINT) = @p
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE "e"."ReportsTo" IS NULL
-- test: Where_simple_closure_via_query_cache_nullable_type_reverse
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE "e"."ReportsTo" IS NULL
-- statement
@p='5' (Nullable = true)

SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE CAST("e"."ReportsTo" AS BIGINT) = @p
-- statement
@p='2' (Nullable = true)

SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE CAST("e"."ReportsTo" AS BIGINT) = @p
-- test: Where_simple_reversed
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE 'London' = "c"."City"
-- test: Where_simple_shadow
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE "e"."Title" = 'Sales Representative'
-- test: Where_simple_shadow_projection
-- statement
SELECT "e"."Title"
FROM "Employees" AS "e"
WHERE "e"."Title" = 'Sales Representative'
-- test: Where_simple_shadow_projection_mixed
-- statement
SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
FROM "Employees" AS "e"
WHERE "e"."Title" = 'Sales Representative'
-- test: Where_simple_shadow_subquery
-- statement
@p='5'

SELECT "e0"."EmployeeID", "e0"."City", "e0"."Country", "e0"."FirstName", "e0"."ReportsTo", "e0"."Title"
FROM (
    SELECT "e"."EmployeeID", "e"."City", "e"."Country", "e"."FirstName", "e"."ReportsTo", "e"."Title"
    FROM "Employees" AS "e"
    ORDER BY "e"."EmployeeID"
    FETCH FIRST @p ROWS ONLY
) AS "e0"
WHERE "e0"."Title" = 'Sales Representative'
ORDER BY "e0"."EmployeeID"
-- test: Where_static_field_access_closure_via_query_cache
-- statement
@StaticFieldValue='London'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @StaticFieldValue
-- statement
@StaticFieldValue='Seattle'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @StaticFieldValue
-- test: Where_static_property_access_closure_via_query_cache
-- statement
@StaticPropertyValue='London'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @StaticPropertyValue
-- statement
@StaticPropertyValue='Seattle'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @StaticPropertyValue
-- test: Where_subquery_FirstOrDefault_compared_to_entity
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE (
    SELECT "o"."OrderID"
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID"
    ORDER BY "o"."OrderID"
    FETCH FIRST 1 ROWS ONLY) = 10276
-- test: Where_subquery_FirstOrDefault_is_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE NOT EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "c"."CustomerID" = "o"."CustomerID")
-- test: Where_subquery_closure_via_query_cache
-- statement
@customerID='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "o"."CustomerID" = @customerID AND "o"."CustomerID" = "c"."CustomerID")
-- statement
@customerID='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE EXISTS (
    SELECT 1
    FROM "Orders" AS "o"
    WHERE "o"."CustomerID" = @customerID AND "o"."CustomerID" = "c"."CustomerID")
-- test: Where_subquery_correlated
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE EXISTS (
    SELECT 1
    FROM "Customers" AS "c0"
    WHERE "c"."CustomerID" = "c0"."CustomerID")
-- test: Where_subquery_correlated_client_eval
-- test: Where_ternary_boolean_condition_false
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE "p"."UnitsInStock" < 20
-- test: Where_ternary_boolean_condition_negated
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE CASE
    WHEN "p"."UnitsInStock" >= 20 THEN TRUE
    ELSE FALSE
END
-- test: Where_ternary_boolean_condition_true
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE "p"."UnitsInStock" >= 20
-- test: Where_ternary_boolean_condition_with_another_condition
-- statement
@productId='15'

SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE "p"."ProductID" < @productId AND "p"."UnitsInStock" >= 20
-- test: Where_ternary_boolean_condition_with_false_as_result_false
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE FALSE
-- test: Where_ternary_boolean_condition_with_false_as_result_true
-- statement
SELECT "p"."ProductID", "p"."Discontinued", "p"."ProductName", "p"."SupplierID", "p"."UnitPrice", "p"."UnitsInStock"
FROM "Products" AS "p"
WHERE "p"."UnitsInStock" >= 20
-- test: Where_true
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: Where_tuple_item_closure
-- statement
@predicateTuple_Item2='London'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."City" = @predicateTuple_Item2
