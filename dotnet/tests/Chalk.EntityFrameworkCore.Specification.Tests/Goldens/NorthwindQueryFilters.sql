-- test: Client_eval
-- test: Compiled_query
-- statement
@ef_filter__TenantPrefix='B'
@customerID='BERGS'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CompanyName", @ef_filter__TenantPrefix) AND "c"."CustomerID" = @customerID
-- statement
@ef_filter__TenantPrefix='B'
@customerID='BLAUS'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CompanyName", @ef_filter__TenantPrefix) AND "c"."CustomerID" = @customerID
-- test: Count_query
-- statement
@ef_filter__TenantPrefix='B'

SELECT COUNT(*)
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CompanyName", @ef_filter__TenantPrefix)
-- test: Entity_Equality
-- statement
@ef_filter__TenantPrefix='B'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Orders" AS "o"
LEFT JOIN (
    SELECT "c"."CustomerID", "c"."CompanyName"
    FROM "Customers" AS "c"
    WHERE STARTS_WITH("c"."CompanyName", @ef_filter__TenantPrefix)
) AS "c0" ON "o"."CustomerID" = "c0"."CustomerID"
WHERE "c0"."CustomerID" IS NOT NULL AND "c0"."CompanyName" IS NOT NULL
-- test: Find
-- statement
@ef_filter__TenantPrefix='B'
@p='ALFKI'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CompanyName", @ef_filter__TenantPrefix) AND "c"."CustomerID" = @p
FETCH FIRST 1 ROWS ONLY
-- test: Include_query
-- statement
@ef_filter__TenantPrefix='B'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "s"."OrderID", "s"."CustomerID", "s"."EmployeeID", "s"."OrderDate", "s"."CustomerID0"
FROM "Customers" AS "c"
LEFT JOIN (
    SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", "c1"."CustomerID" AS "CustomerID0"
    FROM "Orders" AS "o"
    LEFT JOIN (
        SELECT "c0"."CustomerID", "c0"."CompanyName"
        FROM "Customers" AS "c0"
        WHERE STARTS_WITH("c0"."CompanyName", @ef_filter__TenantPrefix)
    ) AS "c1" ON "o"."CustomerID" = "c1"."CustomerID"
    WHERE "c1"."CustomerID" IS NOT NULL AND "c1"."CompanyName" IS NOT NULL
) AS "s" ON "c"."CustomerID" = "s"."CustomerID"
WHERE STARTS_WITH("c"."CompanyName", @ef_filter__TenantPrefix)
ORDER BY "c"."CustomerID", "s"."OrderID"
-- test: Include_query_opt_out
-- statement
SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region", "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate"
FROM "Customers" AS "c"
LEFT JOIN "Orders" AS "o" ON "c"."CustomerID" = "o"."CustomerID"
ORDER BY "c"."CustomerID"
-- test: Included_many_to_one_query
-- statement
@ef_filter__TenantPrefix='B'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM "Orders" AS "o"
LEFT JOIN (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    WHERE STARTS_WITH("c"."CompanyName", @ef_filter__TenantPrefix)
) AS "c0" ON "o"."CustomerID" = "c0"."CustomerID"
WHERE "c0"."CustomerID" IS NOT NULL AND "c0"."CompanyName" IS NOT NULL
-- test: Included_many_to_one_query2
-- statement
@ef_filter__TenantPrefix='B'

SELECT "o"."OrderID", "o"."CustomerID", "o"."EmployeeID", "o"."OrderDate", "c0"."CustomerID", "c0"."Address", "c0"."City", "c0"."CompanyName", "c0"."ContactName", "c0"."ContactTitle", "c0"."Country", "c0"."Fax", "c0"."Phone", "c0"."PostalCode", "c0"."Region"
FROM "Orders" AS "o"
LEFT JOIN (
    SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
    FROM "Customers" AS "c"
    WHERE STARTS_WITH("c"."CompanyName", @ef_filter__TenantPrefix)
) AS "c0" ON "o"."CustomerID" = "c0"."CustomerID"
WHERE "c0"."CustomerID" IS NOT NULL AND "c0"."CompanyName" IS NOT NULL
-- test: Included_one_to_many_query_with_client_eval
-- test: Materialized_query
-- statement
@ef_filter__TenantPrefix='B'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CompanyName", @ef_filter__TenantPrefix)
-- test: Materialized_query_parameter
-- statement
@ef_filter__TenantPrefix='F'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CompanyName", @ef_filter__TenantPrefix)
-- test: Materialized_query_parameter_new_context
-- statement
@ef_filter__TenantPrefix='B'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CompanyName", @ef_filter__TenantPrefix)
-- statement
@ef_filter__TenantPrefix='T'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CompanyName", @ef_filter__TenantPrefix)
-- test: Navs_query
-- statement
@ef_filter__TenantPrefix='B'
@ef_filter___quantity='50'

SELECT "c"."CustomerID", "c"."Address", "c"."City", "c"."CompanyName", "c"."ContactName", "c"."ContactTitle", "c"."Country", "c"."Fax", "c"."Phone", "c"."PostalCode", "c"."Region"
FROM "Customers" AS "c"
INNER JOIN (
    SELECT "o"."OrderID", "o"."CustomerID"
    FROM "Orders" AS "o"
    LEFT JOIN (
        SELECT "c0"."CustomerID", "c0"."CompanyName"
        FROM "Customers" AS "c0"
        WHERE STARTS_WITH("c0"."CompanyName", @ef_filter__TenantPrefix)
    ) AS "c1" ON "o"."CustomerID" = "c1"."CustomerID"
    WHERE "c1"."CustomerID" IS NOT NULL AND "c1"."CompanyName" IS NOT NULL
) AS "s" ON "c"."CustomerID" = "s"."CustomerID"
INNER JOIN (
    SELECT "o0"."OrderID", "o0"."Discount"
    FROM "Order Details" AS "o0"
    INNER JOIN (
        SELECT "o1"."OrderID"
        FROM "Orders" AS "o1"
        LEFT JOIN (
            SELECT "c2"."CustomerID", "c2"."CompanyName"
            FROM "Customers" AS "c2"
            WHERE STARTS_WITH("c2"."CompanyName", @ef_filter__TenantPrefix)
        ) AS "c3" ON "o1"."CustomerID" = "c3"."CustomerID"
        WHERE "c3"."CustomerID" IS NOT NULL AND "c3"."CompanyName" IS NOT NULL
    ) AS "s0" ON "o0"."OrderID" = "s0"."OrderID"
    WHERE "o0"."Quantity" > @ef_filter___quantity
) AS "s1" ON "s"."OrderID" = "s1"."OrderID"
WHERE STARTS_WITH("c"."CompanyName", @ef_filter__TenantPrefix) AND "s1"."Discount" < CAST(10E0 AS REAL)
-- test: Project_reference_that_itself_has_query_filter_with_another_reference
-- statement
@ef_filter__TenantPrefix='B'
@ef_filter___quantity='50'

SELECT "s"."OrderID", "s"."CustomerID", "s"."EmployeeID", "s"."OrderDate"
FROM "Order Details" AS "o"
INNER JOIN (
    SELECT "o0"."OrderID", "o0"."CustomerID", "o0"."EmployeeID", "o0"."OrderDate"
    FROM "Orders" AS "o0"
    LEFT JOIN (
        SELECT "c"."CustomerID", "c"."CompanyName"
        FROM "Customers" AS "c"
        WHERE STARTS_WITH("c"."CompanyName", @ef_filter__TenantPrefix)
    ) AS "c0" ON "o0"."CustomerID" = "c0"."CustomerID"
    WHERE "c0"."CustomerID" IS NOT NULL AND "c0"."CompanyName" IS NOT NULL
) AS "s" ON "o"."OrderID" = "s"."OrderID"
WHERE "o"."Quantity" > @ef_filter___quantity
-- test: Projection_query
-- statement
@ef_filter__TenantPrefix='B'

SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CompanyName", @ef_filter__TenantPrefix)
-- test: Projection_query_parameter
-- statement
@ef_filter__TenantPrefix='F'

SELECT "c"."CustomerID"
FROM "Customers" AS "c"
WHERE STARTS_WITH("c"."CompanyName", @ef_filter__TenantPrefix)
