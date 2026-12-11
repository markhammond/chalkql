-- test: Compiled_query_when_does_not_end_in_query_operator
-- statement
@customerID='ALFKI'

SELECT COUNT(*)
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @customerID
-- test: Compiled_query_when_using_member_on_context
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CustomerID", 'A')
-- test: Compiled_query_with_max_parameters
-- statement
@s1='ALFKI'
@s2='ANATR'
@s3='ANTON'
@s4='AROUT'
@s5='BERGS'
@s6='BLAUS'
@s7='BLONP'
@s8='BOLID'
@s9='BONAP'
@s10='BSBEV'
@s11='CACTU'
@s12='CENTC'
@s13='CHOPS'
@s14='CONSH'
@s15='RANDM'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @s1 OR "c"."CustomerID" = @s2 OR "c"."CustomerID" = @s3 OR "c"."CustomerID" = @s4 OR "c"."CustomerID" = @s5 OR "c"."CustomerID" = @s6 OR "c"."CustomerID" = @s7 OR "c"."CustomerID" = @s8 OR "c"."CustomerID" = @s9 OR "c"."CustomerID" = @s10 OR "c"."CustomerID" = @s11 OR "c"."CustomerID" = @s12 OR "c"."CustomerID" = @s13 OR "c"."CustomerID" = @s14 OR "c"."CustomerID" = @s15
-- statement
@s1='ALFKI'
@s2='ANATR'
@s3='ANTON'
@s4='AROUT'
@s5='BERGS'
@s6='BLAUS'
@s7='BLONP'
@s8='BOLID'
@s9='BONAP'
@s10='BSBEV'
@s11='CACTU'
@s12='CENTC'
@s13='CHOPS'
@s14='CONSH'
@s15='RANDM'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE "c"."CustomerID" = @s1 OR "c"."CustomerID" = @s2 OR "c"."CustomerID" = @s3 OR "c"."CustomerID" = @s4 OR "c"."CustomerID" = @s5 OR "c"."CustomerID" = @s6 OR "c"."CustomerID" = @s7 OR "c"."CustomerID" = @s8 OR "c"."CustomerID" = @s9 OR "c"."CustomerID" = @s10 OR "c"."CustomerID" = @s11 OR "c"."CustomerID" = @s12 OR "c"."CustomerID" = @s13 OR "c"."CustomerID" = @s14 OR "c"."CustomerID" = @s15
ORDER BY "c"."CustomerID"
-- statement
@s1='ALFKI'
@s2='ANATR'
@s3='ANTON'
@s4='AROUT'
@s5='BERGS'
@s6='BLAUS'
@s7='BLONP'
@s8='BOLID'
@s9='BONAP'
@s10='BSBEV'
@s11='CACTU'
@s12='CENTC'
@s13='CHOPS'
@s14='CONSH'
@s15='RANDM'

SELECT COUNT(*)
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @s1 OR "c"."CustomerID" = @s2 OR "c"."CustomerID" = @s3 OR "c"."CustomerID" = @s4 OR "c"."CustomerID" = @s5 OR "c"."CustomerID" = @s6 OR "c"."CustomerID" = @s7 OR "c"."CustomerID" = @s8 OR "c"."CustomerID" = @s9 OR "c"."CustomerID" = @s10 OR "c"."CustomerID" = @s11 OR "c"."CustomerID" = @s12 OR "c"."CustomerID" = @s13 OR "c"."CustomerID" = @s14 OR "c"."CustomerID" = @s15
-- statement
@s1='ALFKI'
@s2='ANATR'
@s3='ANTON'
@s4='AROUT'
@s5='BERGS'
@s6='BLAUS'
@s7='BLONP'
@s8='BOLID'
@s9='BONAP'
@s10='BSBEV'
@s11='CACTU'
@s12='CENTC'
@s13='CHOPS'
@s14='CONSH'
@s15='RANDM'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @s1 OR "c"."CustomerID" = @s2 OR "c"."CustomerID" = @s3 OR "c"."CustomerID" = @s4 OR "c"."CustomerID" = @s5 OR "c"."CustomerID" = @s6 OR "c"."CustomerID" = @s7 OR "c"."CustomerID" = @s8 OR "c"."CustomerID" = @s9 OR "c"."CustomerID" = @s10 OR "c"."CustomerID" = @s11 OR "c"."CustomerID" = @s12 OR "c"."CustomerID" = @s13 OR "c"."CustomerID" = @s14 OR "c"."CustomerID" = @s15
-- statement
@s1='ALFKI'
@s2='ANATR'
@s3='ANTON'
@s4='AROUT'
@s5='BERGS'
@s6='BLAUS'
@s7='BLONP'
@s8='BOLID'
@s9='BONAP'
@s10='BSBEV'
@s11='CACTU'
@s12='CENTC'
@s13='CHOPS'
@s14='CONSH'
@s15='RANDM'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE "c"."CustomerID" = @s1 OR "c"."CustomerID" = @s2 OR "c"."CustomerID" = @s3 OR "c"."CustomerID" = @s4 OR "c"."CustomerID" = @s5 OR "c"."CustomerID" = @s6 OR "c"."CustomerID" = @s7 OR "c"."CustomerID" = @s8 OR "c"."CustomerID" = @s9 OR "c"."CustomerID" = @s10 OR "c"."CustomerID" = @s11 OR "c"."CustomerID" = @s12 OR "c"."CustomerID" = @s13 OR "c"."CustomerID" = @s14 OR "c"."CustomerID" = @s15
ORDER BY "c"."CustomerID"
-- statement
@s1='ALFKI'
@s2='ANATR'
@s3='ANTON'
@s4='AROUT'
@s5='BERGS'
@s6='BLAUS'
@s7='BLONP'
@s8='BOLID'
@s9='BONAP'
@s10='BSBEV'
@s11='CACTU'
@s12='CENTC'
@s13='CHOPS'
@s14='CONSH'
@s15='RANDM'

SELECT COUNT(*)
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @s1 OR "c"."CustomerID" = @s2 OR "c"."CustomerID" = @s3 OR "c"."CustomerID" = @s4 OR "c"."CustomerID" = @s5 OR "c"."CustomerID" = @s6 OR "c"."CustomerID" = @s7 OR "c"."CustomerID" = @s8 OR "c"."CustomerID" = @s9 OR "c"."CustomerID" = @s10 OR "c"."CustomerID" = @s11 OR "c"."CustomerID" = @s12 OR "c"."CustomerID" = @s13 OR "c"."CustomerID" = @s14 OR "c"."CustomerID" = @s15
-- statement
@s1='ALFKI'
@s2='ANATR'
@s3='ANTON'
@s4='AROUT'
@s5='BERGS'
@s6='BLAUS'
@s7='BLONP'
@s8='BOLID'
@s9='BONAP'
@s10='BSBEV'
@s11='CACTU'
@s12='CENTC'
@s13='CHOPS'
@s14='CONSH'

SELECT COUNT(*)
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @s1 OR "c"."CustomerID" = @s2 OR "c"."CustomerID" = @s3 OR "c"."CustomerID" = @s4 OR "c"."CustomerID" = @s5 OR "c"."CustomerID" = @s6 OR "c"."CustomerID" = @s7 OR "c"."CustomerID" = @s8 OR "c"."CustomerID" = @s9 OR "c"."CustomerID" = @s10 OR "c"."CustomerID" = @s11 OR "c"."CustomerID" = @s12 OR "c"."CustomerID" = @s13 OR "c"."CustomerID" = @s14
-- test: DbSet_query
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: DbSet_query_async
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: DbSet_query_first
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
FETCH FIRST 1 ROWS ONLY
-- test: DbSet_query_first_async
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
FETCH FIRST 1 ROWS ONLY
-- test: First_query_with_cancellation_async
-- statement
@customerID='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @customerID
FETCH FIRST 1 ROWS ONLY
-- statement
@customerID='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @customerID
FETCH FIRST 1 ROWS ONLY
-- test: First_query_with_single_parameter
-- statement
@customerID='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @customerID
FETCH FIRST 1 ROWS ONLY
-- statement
@customerID='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @customerID
FETCH FIRST 1 ROWS ONLY
-- test: First_query_with_single_parameter_async
-- statement
@customerID='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @customerID
FETCH FIRST 1 ROWS ONLY
-- statement
@customerID='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @customerID
FETCH FIRST 1 ROWS ONLY
-- test: Keyless_query
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region" FROM "Customers" AS "c"
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region" FROM "Customers" AS "c"
-- test: Keyless_query_async
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region" FROM "Customers" AS "c"
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region" FROM "Customers" AS "c"
-- test: Keyless_query_first
-- statement
SELECT "m"."Address", "m"."City", "m"."CompanyName", "m"."ContactName", "m"."ContactTitle"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region" FROM "Customers" AS "c"
) AS "m"
ORDER BY "m"."CompanyName"
FETCH FIRST 1 ROWS ONLY
-- test: Keyless_query_first_async
-- statement
SELECT "m"."Address", "m"."City", "m"."CompanyName", "m"."ContactName", "m"."ContactTitle"
FROM (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region" FROM "Customers" AS "c"
) AS "m"
ORDER BY "m"."CompanyName"
FETCH FIRST 1 ROWS ONLY
-- test: Multiple_queries
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
FETCH FIRST 1 ROWS ONLY
-- statement
SELECT "o"."CustomerID"
FROM "Orders" AS "o"
ORDER BY "o"."CustomerID"
FETCH FIRST 1 ROWS ONLY
-- statement
SELECT "c"."CustomerID"
FROM "Customers" AS "c"
ORDER BY "c"."CustomerID"
FETCH FIRST 1 ROWS ONLY
-- statement
SELECT "o"."CustomerID"
FROM "Orders" AS "o"
ORDER BY "o"."CustomerID"
FETCH FIRST 1 ROWS ONLY
-- test: Query_ending_with_include
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
ORDER BY "c"."CustomerID"
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
ORDER BY "c"."CustomerID"
-- test: Query_with_array_parameter
-- statement
@args1='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = (
    SELECT "a"."Value"
    FROM (SELECT 0 AS "_ord", @args1 AS "Value") AS "a"
    ORDER BY "a"."_ord"
    OFFSET 0 ROWS FETCH NEXT 1 ROWS ONLY)
-- statement
@args1='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = (
    SELECT "a"."Value"
    FROM (SELECT 0 AS "_ord", @args1 AS "Value") AS "a"
    ORDER BY "a"."_ord"
    OFFSET 0 ROWS FETCH NEXT 1 ROWS ONLY)
-- test: Query_with_array_parameter_async
-- statement
@args1='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = (
    SELECT "a"."Value"
    FROM (SELECT 0 AS "_ord", @args1 AS "Value") AS "a"
    ORDER BY "a"."_ord"
    OFFSET 0 ROWS FETCH NEXT 1 ROWS ONLY)
-- statement
@args1='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = (
    SELECT "a"."Value"
    FROM (SELECT 0 AS "_ord", @args1 AS "Value") AS "a"
    ORDER BY "a"."_ord"
    OFFSET 0 ROWS FETCH NEXT 1 ROWS ONLY)
-- test: Query_with_closure
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: Query_with_closure_async
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = 'ALFKI'
-- test: Query_with_closure_async_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE FALSE
-- test: Query_with_closure_null
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE FALSE
-- test: Query_with_contains
-- statement
@args1='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @args1
-- statement
@args1='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @args1
-- test: Query_with_single_parameter
-- statement
@customerID='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @customerID
-- statement
@customerID='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @customerID
-- test: Query_with_single_parameter_async
-- statement
@customerID='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @customerID
-- statement
@customerID='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @customerID
-- test: Query_with_single_parameter_with_include
-- statement
@customerID='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE "c"."CustomerID" = @customerID
ORDER BY "c"."CustomerID"
-- statement
@customerID='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
WHERE "c"."CustomerID" = @customerID
ORDER BY "c"."CustomerID"
-- test: Query_with_three_parameters
-- statement
@customerID='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @customerID
-- statement
@customerID='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @customerID
-- test: Query_with_three_parameters_async
-- statement
@customerID='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @customerID
-- statement
@customerID='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @customerID
-- test: Query_with_two_parameters
-- statement
@customerID='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @customerID
-- statement
@customerID='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @customerID
-- test: Query_with_two_parameters_async
-- statement
@customerID='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @customerID
-- statement
@customerID='ANATR'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE "c"."CustomerID" = @customerID
-- test: Untyped_context
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- test: Untyped_context_async
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
