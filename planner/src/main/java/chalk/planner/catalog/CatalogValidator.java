package chalk.planner.catalog;

import chalk.ir.v1.CatalogContext;
import chalk.ir.v1.Column;
import chalk.ir.v1.ColumnStatistics;
import chalk.ir.v1.CostProfile;
import chalk.ir.v1.DialectProfile;
import chalk.ir.v1.ForeignKey;
import chalk.ir.v1.FunctionDescriptor;
import chalk.ir.v1.FunctionKind;
import chalk.ir.v1.HistogramBucket;
import chalk.ir.v1.IdentifierQuoting;
import chalk.ir.v1.Index;
import chalk.ir.v1.KeyOrder;
import chalk.ir.v1.Parameter;
import chalk.ir.v1.PredicateShape;
import chalk.ir.v1.QueryLanguage;
import chalk.ir.v1.Schema;
import chalk.ir.v1.SortDirection;
import chalk.ir.v1.SourceCapabilities;
import chalk.ir.v1.SourceKind;
import chalk.ir.v1.StringCollation;
import chalk.ir.v1.Table;
import chalk.ir.v1.TableCollation;
import chalk.ir.v1.Type;
import chalk.ir.v1.TypeKind;
import chalk.ir.v1.UniqueKey;
import chalk.planner.ErrorCode;
import chalk.planner.plan.SourceDialects;
import chalk.planner.plan.SqlConfigs;
import chalk.planner.types.ChalkTypeSystem;
import java.util.HashMap;
import java.util.HashSet;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import org.apache.calcite.sql.fun.SqlLibrary;
import org.apache.calcite.sql.validate.SqlConformanceEnum;

/**
 * The planner's half of catalog validation (docs/design/03-planner.md §3.1). It applies the same
 * rules as the client's {@code Chalk.Catalog.CatalogValidator}, so a descriptor that passes
 * in-process also passes here; the duplication is deliberate — the planner does not trust its
 * caller.
 */
public final class CatalogValidator {
  /** The dialects {@code SourceDialects.measuredOverBytes} answers for, by the names a profile gives them. */
  private static final java.util.Set<String> MEASURED_OVER_BYTES =
      java.util.Set.of("postgresql", "postgres", "mysql", "sqlite", "duckdb", "oracle");

  private CatalogValidator() {}

  public static void validate(CatalogContext catalog) {
    if (catalog.getContextId().isBlank()) {
      throw new InvalidCatalogException(
          ErrorCode.EMPTY_NAME, "context_id", "the context id is empty");
    }
    if (catalog.getEpoch() < 0) {
      throw new InvalidCatalogException(
          ErrorCode.VALUE_OUT_OF_RANGE,
          "epoch", "the epoch is " + catalog.getEpoch() + "; it must be >= 0");
    }
    if (catalog.getSchemasCount() == 0) {
      throw new InvalidCatalogException(
          ErrorCode.INCOMPLETE_DECLARATION,
          "schemas", "a catalog needs at least one schema");
    }

    Set<String> schemaNames = new HashSet<>();
    for (int s = 0; s < catalog.getSchemasCount(); s++) {
      Schema schema = catalog.getSchemas(s);
      String path = "schemas[" + s + "]";
      if (schema.getName().isBlank()) {
        throw new InvalidCatalogException(
            ErrorCode.EMPTY_NAME, path, "the schema name is empty");
      }
      path = path + " (" + schema.getName() + ")";
      if (schema.getSourceId().isBlank()) {
        throw new InvalidCatalogException(
            ErrorCode.EMPTY_NAME, path, "the source id is empty");
      }
      if (!schemaNames.add(lower(schema.getName()))) {
        throw new InvalidCatalogException(
            ErrorCode.DUPLICATE_NAME,
            path, "schema name '" + schema.getName() + "' is used twice");
      }
      if (schema.getKind() == SourceKind.SOURCE_KIND_UNSPECIFIED) {
        throw new InvalidCatalogException(
            ErrorCode.INCOMPLETE_DECLARATION, path, "the source kind is unspecified");
      }
      if (schema.getKind() == SourceKind.SOURCE_KIND_REMOTE && schema.getDialect().isEmpty()) {
        throw new InvalidCatalogException(
            ErrorCode.INCOMPLETE_DECLARATION,
            path, "a remote schema must name the SQL dialect its source speaks");
      }
      validateCostProfile(schema.getCostProfile(), path);
      validateSchema(schema, path);
      for (int t = 0; t < schema.getTablesCount(); t++) {
        validatePartitioning(
            catalog,
            schema.getTables(t),
            path + ".tables[" + t + "] (" + schema.getTables(t).getName() + ")");
      }
    }

    validateCatalogs(catalog);

    // M5 (D104): the policy travels with the catalog, so a contradictory one is caught here rather
    // than at the first join that reads it.
    String wrong = whatIsWrongWith(catalog.getJoinPolicy(), catalog);
    if (wrong != null) {
      throw new InvalidCatalogException(ErrorCode.INVALID_JOIN_POLICY, "join_policy", wrong);
    }
  }

  /**
   * That nothing declared in one catalog names a table of another, where the engine has several: the
   * query the one is sent would carry what the other holds. The client says the same with the
   * catalogs' names in it; this is for a caller that isn't one.
   */
  private static void validateCatalogs(CatalogContext catalog) {
    Map<String, String> of = new HashMap<>();
    Map<String, String> bySource = new HashMap<>();
    for (Schema schema : catalog.getSchemasList()) {
      of.put(lower(schema.getName()), schema.getCatalog());
      String other = bySource.putIfAbsent(schema.getSourceId(), schema.getCatalog());
      if (other != null && !other.equals(schema.getCatalog())) {
        throw across("source '" + schema.getSourceId() + "'", other, schema.getCatalog());
      }
    }
    if (of.values().stream().allMatch(String::isEmpty)) {
      return;
    }
    for (Schema schema : catalog.getSchemasList()) {
      if (schema.getCatalog().isEmpty()) {
        throw new InvalidCatalogException(
            ErrorCode.INCOMPLETE_DECLARATION,
            "schemas", "schema '" + schema.getName() + "' belongs to no catalog, and others do");
      }
      if (of.containsKey(lower(schema.getCatalog()))) {
        throw new InvalidCatalogException(
            ErrorCode.DUPLICATE_NAME,
            "schemas", "'" + schema.getCatalog() + "' names both a catalog and a schema");
      }
    }

    for (chalk.ir.v1.Association tie : catalog.getAssociationsList()) {
      within(of, tie.getFromSchema(), tie.getToSchema(), "association '" + tie.getName() + "'");
    }
    for (Schema schema : catalog.getSchemasList()) {
      for (Table table : schema.getTablesList()) {
        String what = "'" + schema.getName() + "." + table.getName() + "'";
        for (chalk.ir.v1.ParentVisibility parent : table.getEntitlement().getThroughList()) {
          within(of, schema.getName(), parent.getParentSchema(), "the policy of " + what);
        }
        for (chalk.ir.v1.InheritedVisibility path : table.getEntitlement().getInheritedList()) {
          within(of, schema.getName(), path.getEndpointSchema(), "the policy of " + what);
          for (chalk.ir.v1.VisibilityStep step : path.getStepsList()) {
            within(of, schema.getName(), step.getSchema(), "the policy of " + what);
          }
        }
        for (chalk.ir.v1.Partition partition : table.getPartitioning().getPartitionsList()) {
          String to = bySource.get(partition.getSourceId());
          if (to != null && !to.equals(schema.getCatalog())) {
            throw across("a partition of " + what, schema.getCatalog(), to);
          }
        }
      }
    }
  }

  private static void within(
      Map<String, String> catalogs, String from, String to, String what) {
    String there = to.isEmpty() ? null : catalogs.get(lower(to));
    String here = catalogs.get(lower(from));
    if (there != null && here != null && !there.equals(here)) {
      throw across(what, here, there);
    }
  }

  private static InvalidCatalogException across(String what, String from, String to) {
    return new InvalidCatalogException(
        ErrorCode.INCOMPLETE_DECLARATION,
        "schemas",
        what
            + " reaches from the catalog '"
            + from
            + "' into '"
            + to
            + "', and what a catalog is asked depends on that catalog alone");
  }

  /**
   * The parts of a native query's rules that ChalkQL's own SQL depends on. Whether the source can run
   * it is the client's to ask, since the client has the connection.
   */
  private static void validateNativeQuery(Table table, String path, Schema schema) {
    if (!table.hasNativeQuery()) {
      return;
    }
    chalk.ir.v1.NativeQuery query = table.getNativeQuery();
    String wrong = null;
    if (table.getRemoteNameCount() > 0) {
      wrong = "the table is a native query, which has no name at its source, and gives one";
    } else if (schema.getKind() != SourceKind.SOURCE_KIND_REMOTE) {
      wrong = "the table is a native query, and its source is not one SQL is sent to";
    } else if (query.getTextCount() != query.getValuesCount() + 1) {
      wrong =
          "the native query's text is in " + query.getTextCount() + " pieces for "
              + query.getValuesCount() + " values; each value goes between two";
    } else if (query.getTextList().stream().allMatch(String::isBlank)
        || query.getTextList().stream()
            .anyMatch(text -> text.indexOf('\u0001') >= 0 || text.indexOf('\u0002') >= 0)) {
      wrong = "the native query is blank, or holds a control character";
    } else if (query.getValuesCount() > 0 && !schema.getCapabilities().getSupportsParameters()) {
      wrong = "the native query takes values, and its source takes no parameters";
    } else if (query.getParametersCount() > 0
        && schema.getFunctionsList().stream()
            .anyMatch(function -> lower(function.getName()).equals(lower(table.getName())))) {
      wrong = "the native query takes arguments, and this schema has a function of its name";
    } else {
      boolean[] used = new boolean[query.getParametersCount()];
      for (chalk.ir.v1.NativeQueryValue value : query.getValuesList()) {
        switch (value.getKindCase()) {
          case PARAMETER -> {
            if (value.getParameter() < 0 || value.getParameter() >= used.length) {
              wrong = "a value of the native query is parameter " + value.getParameter() + " of " + used.length;
            } else {
              used[value.getParameter()] = true;
            }
          }
          case CONTEXT_SCALAR, CONTEXT_LIST -> {
            if (value.getContextScalar().isBlank() && value.getContextList().isBlank()) {
              wrong = "a value of the native query names nothing in the context";
            }
          }
          default -> wrong = "a value of the native query says nothing of where it comes from";
        }
        validateType(value.getType(), path + ".native_query.values");
        if (value.getType().getKind() == TypeKind.TYPE_KIND_LIST
            || value.getType().getKind() == TypeKind.TYPE_KIND_COMPOSITE) {
          wrong = "a value of the native query is a " + value.getType().getKind() + ", and each is a single value";
        }
      }
      Set<String> names = new HashSet<>();
      for (int p = 0; p < used.length && wrong == null; p++) {
        chalk.ir.v1.Parameter parameter = query.getParameters(p);
        validateType(parameter.getType(), path + ".native_query.parameters[" + p + "]");
        if (parameter.getName().isBlank() || !names.add(lower(parameter.getName()))) {
          wrong = "a parameter of the native query has no name, or another's";
        } else if (!used[p]) {
          wrong = "the native query's text doesn't use its parameter '" + parameter.getName() + "'";
        }
      }
    }
    if (wrong != null) {
      throw new InvalidCatalogException(ErrorCode.INVALID_NATIVE_QUERY, path, wrong);
    }
  }

  private static void validateSchema(Schema schema, String path) {
    validateCapabilities(schema, path);
    validateFunctions(schema, path);
    Set<String> tableNames = new HashSet<>();
    for (int t = 0; t < schema.getTablesCount(); t++) {
      Table table = schema.getTables(t);
      String tablePath = path + ".tables[" + t + "]";
      if (table.getName().isBlank()) {
        throw new InvalidCatalogException(
            ErrorCode.EMPTY_NAME, tablePath, "the table name is empty");
      }
      tablePath = tablePath + " (" + table.getName() + ")";
      if (table.getRemoteNameList().stream().anyMatch(String::isBlank)) {
        throw new InvalidCatalogException(
            ErrorCode.EMPTY_NAME, tablePath, "a part of the table's remote name is empty");
      }
      validateNativeQuery(table, tablePath, schema);
      if (!tableNames.add(lower(table.getName()))) {
        throw new InvalidCatalogException(
            ErrorCode.DUPLICATE_NAME,
            tablePath, "table name '" + table.getName() + "' is used twice in this schema");
      }
      validateTable(table, tablePath, schema);
    }

    // Foreign keys name another table, so they can only be checked once every table is known (F14).
    for (int t = 0; t < schema.getTablesCount(); t++) {
      Table table = schema.getTables(t);
      validateForeignKeys(
          schema, table, path + ".tables[" + t + "] (" + table.getName() + ")");
    }
  }

  /**
   * The functions a schema declares (D77, docs/design/17-user-defined-functions.md §1). The bodies
   * themselves are checked where Calcite is available — {@code SqlBodyInliner.check}, called from
   * {@link RegisteredCatalog} — because parsing one needs a parser; everything the descriptor can
   * contradict on its own is checked here, and the client's validator says the same things.
   */
  private static void validateFunctions(Schema schema, String path) {
    Set<String> names = new HashSet<>();
    for (int f = 0; f < schema.getFunctionsCount(); f++) {
      FunctionDescriptor function = schema.getFunctions(f);
      String functionPath = path + ".functions[" + f + "]";
      if (function.getName().isBlank()) {
        throw new InvalidCatalogException(
            ErrorCode.EMPTY_NAME, functionPath, "the function name is empty");
      }
      functionPath = functionPath + " (" + function.getName() + ")";
      if (!names.add(lower(function.getName()))) {
        throw new InvalidCatalogException(
            ErrorCode.DUPLICATE_NAME,
            functionPath, "function name '" + function.getName() + "' is used twice in this schema");
      }
      if (function.getKind() == FunctionKind.FUNCTION_KIND_UNSPECIFIED) {
        throw new InvalidCatalogException(
            ErrorCode.INVALID_FUNCTION,
            functionPath, "the function kind is unspecified");
      }
      if (function.getImplementationCase()
          == FunctionDescriptor.ImplementationCase.IMPLEMENTATION_NOT_SET) {
        throw new InvalidCatalogException(
            ErrorCode.INVALID_FUNCTION,
            functionPath, "the function declares no implementation: set sql, client or native");
      }

      boolean table = function.getKind() == FunctionKind.FUNCTION_KIND_TABLE;
      if (table) {
        if (function.getReturnsTable().getFieldsCount() == 0) {
          throw new InvalidCatalogException(
              ErrorCode.INVALID_FUNCTION,
              functionPath, "a table function must declare the row type it returns");
        }
        if (function.hasReturnType()) {
          throw new InvalidCatalogException(
              ErrorCode.INVALID_FUNCTION,
              functionPath, "a table function returns a table, not a scalar type");
        }
        if (function.getImplementationCase() == FunctionDescriptor.ImplementationCase.NATIVE) {
          throw new InvalidCatalogException(
              ErrorCode.INVALID_FUNCTION,
              functionPath,
              "a native table function has nowhere to be evaluated: a pushed subtree is a query, not"
                  + " a table-valued call");
        }
      } else {
        if (!function.hasReturnType()) {
          throw new InvalidCatalogException(
              ErrorCode.INVALID_FUNCTION,
              functionPath, "the function declares no return type");
        }
        validateType(function.getReturnType(), functionPath + ".return_type");
        // D291: a composite comes from a function the host implements. A SQL body is inlined into
        // algebra that has no way to build one, and a native body runs in a source that has no way
        // to return one.
        if (function.getReturnType().getKind() == TypeKind.TYPE_KIND_COMPOSITE
            && function.getImplementationCase() != FunctionDescriptor.ImplementationCase.CLIENT) {
          throw new InvalidCatalogException(
              ErrorCode.INVALID_FUNCTION,
              functionPath + ".return_type",
              "'"
                  + function.getName()
                  + "' returns a COMPOSITE and is "
                  + (function.getImplementationCase() == FunctionDescriptor.ImplementationCase.SQL
                      ? "SQL-bodied"
                      : "native")
                  + "; only a client-bodied function returns a composite value");
        }
        if (function.hasReturnsTable()) {
          throw new InvalidCatalogException(
              ErrorCode.INVALID_FUNCTION,
              functionPath, "only a table function declares a returned row type");
        }
        if (function.getRows() != 0) {
          throw new InvalidCatalogException(
              ErrorCode.INVALID_FUNCTION,
              functionPath, "`rows` is a table function's output estimate; this one is not one");
        }
      }

      boolean aggregate = function.getKind() == FunctionKind.FUNCTION_KIND_AGGREGATE;
      if (!aggregate
          && (function.getWindow()
              || function.getOrdered()
              || function.getNullTreatment()
              || function.getPopulation())) {
        throw new InvalidCatalogException(
            ErrorCode.INVALID_FUNCTION,
            functionPath,
            "`window`, `ordered`, `null_treatment` and `population` describe an aggregate");
      }
      if (function.getRows() < 0) {
        throw new InvalidCatalogException(
            ErrorCode.INVALID_FUNCTION,
            functionPath, "`rows` is " + function.getRows() + "; it must be >= 0");
      }
      if (function.getCost() < 0
          || Double.isNaN(function.getCost())
          || Double.isInfinite(function.getCost())) {
        throw new InvalidCatalogException(
            ErrorCode.INVALID_FUNCTION,
            functionPath,
            "`cost` is " + function.getCost() + "; it must be finite and >= 0 (zero means default)");
      }
      if (function.getMonotonicityCount() != 0
          && function.getMonotonicityCount() != function.getParametersCount()) {
        throw new InvalidCatalogException(
            ErrorCode.INVALID_FUNCTION,
            functionPath,
            "monotonicity has "
                + function.getMonotonicityCount()
                + " entries for "
                + function.getParametersCount()
                + " parameters; declare one per parameter or none");
      }
      if (function.getImplementationCase() == FunctionDescriptor.ImplementationCase.SQL
          && function.getSql().getText().isBlank()) {
        throw new InvalidCatalogException(
            ErrorCode.INVALID_FUNCTION, functionPath, "the SQL body is empty");
      }
      if (function.getImplementationCase() == FunctionDescriptor.ImplementationCase.NATIVE
          && schema.getCapabilities().getQueryLanguage() != QueryLanguage.QUERY_LANGUAGE_SQL
          && schema.getCapabilities().getQueryLanguage() != QueryLanguage.QUERY_LANGUAGE_IR) {
        throw new InvalidCatalogException(
            ErrorCode.INVALID_FUNCTION,
            functionPath,
            "a native function is evaluated by its own source, so the schema must take queries;"
                + " this one declares " + schema.getCapabilities().getQueryLanguage());
      }

      Set<String> parameterNames = new HashSet<>();
      for (int p = 0; p < function.getParametersCount(); p++) {
        Parameter parameter = function.getParameters(p);
        String parameterPath = functionPath + ".parameters[" + p + "]";
        if (parameter.getName().isBlank()) {
          throw new InvalidCatalogException(
              ErrorCode.EMPTY_NAME, parameterPath, "the parameter name is empty");
        }
        parameterPath = parameterPath + " (" + parameter.getName() + ")";
        if (!parameterNames.add(lower(parameter.getName()))) {
          throw new InvalidCatalogException(
              ErrorCode.DUPLICATE_NAME,
              parameterPath, "parameter name '" + parameter.getName() + "' is used twice");
        }
        validateType(parameter.getType(), parameterPath);
        if (parameter.getType().getKind() == TypeKind.TYPE_KIND_LIST) {
          throw new InvalidCatalogException(
              ErrorCode.INVALID_FUNCTION,
              parameterPath, "a parameter is a scalar; LIST parameters are not supported");
        }
        if (parameter.getType().getKind() == TypeKind.TYPE_KIND_COMPOSITE) {
          throw new InvalidCatalogException(
              ErrorCode.INVALID_FUNCTION,
              parameterPath,
              "a parameter is a scalar; a COMPOSITE is a function's result or an in-process table's"
                  + " column and never a parameter, so pass its fields as parameters of their own");
        }
        if (parameter.getOptional() && !parameter.hasDefaultValue()) {
          throw new InvalidCatalogException(
              ErrorCode.INVALID_FUNCTION,
              parameterPath, "an optional parameter must carry the default it stands for");
        }
        if (!parameter.getOptional() && parameter.hasDefaultValue()) {
          throw new InvalidCatalogException(
              ErrorCode.INVALID_FUNCTION,
              parameterPath, "a default is only meaningful on an optional parameter");
        }
        if (parameter.hasDefaultValue()
            && parameter.getDefaultValue().getKindCase() != chalk.ir.v1.Expr.KindCase.LITERAL) {
          throw new InvalidCatalogException(
              ErrorCode.INVALID_FUNCTION,
              parameterPath, "a parameter default must be a literal");
        }
      }

      for (int c = 0; c < function.getReturnsTable().getFieldsCount(); c++) {
        chalk.ir.v1.Field field = function.getReturnsTable().getFields(c);
        String fieldPath = functionPath + ".returns_table[" + c + "]";
        if (field.getName().isBlank()) {
          throw new InvalidCatalogException(
              ErrorCode.EMPTY_NAME, fieldPath, "the column name is empty");
        }
        validateType(field.getType(), fieldPath);
        refuseCompositeColumn(field.getType(), fieldPath, "a table function's column");
      }
    }
  }

  /**
   * Contradictions between a descriptor and its dialect profile (D82). The client's validator says
   * the same things; this is what protects a planner from a catalog assembled by something other
   * than Chalk.Catalog. A capability model that disagrees with itself would otherwise show up as a
   * wrong answer.
   */
  private static void validateCapabilities(Schema schema, String path) {
    SourceCapabilities capabilities = schema.getCapabilities();
    DialectProfile profile = schema.getDialectProfile();

    // D256: a name that is neither a tuned preset, ansi, nor a DatabaseProduct (aliases included)
    // is refused here rather than silently planned as ANSI. Empty is untouched — D249 already
    // reads it as ANSI, and this decision does not change that.
    if (!profile.getDialect().isEmpty() && !SourceDialects.isAccepted(profile.getDialect())) {
      throw new InvalidCatalogException(
          ErrorCode.INVALID_CAPABILITIES,
          path,
          "dialect_profile.dialect '"
              + profile.getDialect()
              + "' is not one of the presets this planner accepts: "
              + String.join(", ", SourceDialects.presetNames())
              + ". Leave it empty for ANSI.");
    }

    // D318: the profile names its conformance and libraries as Calcite does; a name this build of
    // Calcite does not have is refused here rather than read as the dialect's own default.
    try {
      if (!profile.getConformance().isEmpty()) {
        SqlConfigs.named(SqlConformanceEnum.class, profile.getConformance(), "conformance level");
      }
      for (String library : profile.getLibrariesList()) {
        SqlConfigs.named(SqlLibrary.class, library, "library");
      }
    } catch (IllegalArgumentException e) {
      throw new InvalidCatalogException(
          ErrorCode.INVALID_CAPABILITIES, path, "dialect_profile: " + e.getMessage());
    }

    if (capabilities.getQueryLanguage() == QueryLanguage.QUERY_LANGUAGE_NONE && pushes(capabilities)) {
      throw new InvalidCatalogException(
          ErrorCode.INVALID_CAPABILITIES,
          path,
          "the source declares pushable work but QUERY_LANGUAGE_NONE, so it can only be scanned and "
              + "nothing would ever be pushed");
    }
    if (capabilities.getSupportsOffset() && !capabilities.getSupportsLimit()) {
      throw new InvalidCatalogException(
          ErrorCode.INVALID_CAPABILITIES,
          path,
          "supports_offset without supports_limit: an OFFSET is pushed as part of a fetch, so a "
              + "source that takes one must take a LIMIT too");
    }
    if (capabilities.getSupportsHaving() && !capabilities.getSupportsGroupBy()) {
      throw new InvalidCatalogException(
          ErrorCode.INVALID_CAPABILITIES,
          path, "supports_having without supports_group_by: a HAVING has nothing to filter");
    }
    if (capabilities.getMaxInList() > 0
        && !capabilities.getPushablePredicatesList().contains(PredicateShape.PREDICATE_SHAPE_IN)) {
      throw new InvalidCatalogException(
          ErrorCode.INVALID_CAPABILITIES,
          path,
          "max_in_list is "
              + capabilities.getMaxInList()
              + " but PREDICATE_SHAPE_IN is not pushable, so no IN list is ever pushed");
    }
    if (capabilities.getMaxPushdownRows() < 0) {
      throw new InvalidCatalogException(
          ErrorCode.INVALID_CAPABILITIES,
          path,
          "max_pushdown_rows is "
              + capabilities.getMaxPushdownRows()
              + "; it must be zero (unlimited) or positive");
    }
    // D315: a profile may say its LIKE matches code points whatever its collation; a
    // case-insensitive collation folds case in LIKE by definition, so the two contradict.
    if (profile.getLikeMatchesCodePoints()
        && profile.getStringCollation() == StringCollation.STRING_COLLATION_CASE_INSENSITIVE) {
      throw new InvalidCatalogException(
          ErrorCode.INVALID_CAPABILITIES,
          path,
          "the dialect profile says like_matches_code_points and STRING_COLLATION_CASE_INSENSITIVE;"
              + " a case-insensitive collation folds case in LIKE, so the two contradict");
    }
    // Design 88: the same contradiction for equality; a case-insensitive collation compares 'a'
    // and 'A' as equal by definition. Mirrors Chalk.Catalog's check.
    if (profile.getEqualityMatchesCodePoints()
        && profile.getStringCollation() == StringCollation.STRING_COLLATION_CASE_INSENSITIVE) {
      throw new InvalidCatalogException(
          ErrorCode.INVALID_CAPABILITIES,
          path,
          "the dialect profile says equality_matches_code_points and"
              + " STRING_COLLATION_CASE_INSENSITIVE; a case-insensitive collation compares 'a' and"
              + " 'A' as equal, so the two contradict");
    }
    // D416: the claim is for a database ChalkQL has not measured. On one it has, it would change
    // nothing, and a host that writes it would believe otherwise. Mirrors Chalk.Catalog's check.
    if (profile.getBinaryFunctionsCountBytes()
        && MEASURED_OVER_BYTES.contains(profile.getDialect().toLowerCase(java.util.Locale.ROOT))) {
      throw new InvalidCatalogException(
          ErrorCode.INVALID_CAPABILITIES,
          path,
          "the dialect profile says binary_functions_count_bytes of '"
              + profile.getDialect()
              + "', which ChalkQL has measured; it is sent the functions over bytes that answer as"
              + " ChalkQL does, and the claim is only for a database that was not measured");
    }
    if (profile.getStringCollation() == StringCollation.STRING_COLLATION_CASE_INSENSITIVE
        || (profile.getStringCollation() == StringCollation.STRING_COLLATION_LOCALE
            && !profile.getLikeMatchesCodePoints())) {
      for (PredicateShape shape : capabilities.getPushablePredicatesList()) {
        if (shape == PredicateShape.PREDICATE_SHAPE_LIKE
            || shape == PredicateShape.PREDICATE_SHAPE_LIKE_PREFIX) {
          throw new InvalidCatalogException(
              ErrorCode.INVALID_CAPABILITIES,
              path,
              shape
                  + " is declared pushable but the dialect profile says "
                  + profile.getStringCollation()
                  + "; a LIKE evaluated under another collation can match different rows"
                  + ", unless the profile says like_matches_code_points");
        }
      }
    }
    if (capabilities.getQueryLanguage() == QueryLanguage.QUERY_LANGUAGE_SQL
        && profile.getQuoting() == IdentifierQuoting.IDENTIFIER_QUOTING_UNSPECIFIED) {
      throw new InvalidCatalogException(
          ErrorCode.INVALID_CAPABILITIES,
          path, "a SQL source must say how it quotes identifiers (dialect_profile.quoting)");
    }

    // M5: a broadcast ships rows into the source's own query, so a source that cannot take an IN
    // list of literals certainly cannot take a VALUES relation of them.
    if (capabilities.getSupportsValuesJoin() && capabilities.getMaxInList() <= 0) {
      throw new InvalidCatalogException(
          ErrorCode.INVALID_CAPABILITIES,
          path,
          "supports_values_join with max_in_list 0: a broadcast join ships the small side's rows "
              + "into the source's query, so a source that accepts no list of values cannot do one");
    }

    // F50: a row-constructor IN list is an IN list, and the same ceiling sizes it — in key rows
    // rather than in values.
    if (capabilities.getSupportsRowValueInList() && capabilities.getMaxInList() <= 0) {
      throw new InvalidCatalogException(
          ErrorCode.INVALID_CAPABILITIES,
          path,
          "supports_row_value_in_list with max_in_list 0: a row-constructor IN list is still an IN "
              + "list, and max_in_list is what sizes a call of them");
    }
  }

  /**
   * A partitioned table is a claim about where rows live (D106): every partition must name a table
   * this catalog has, the partition column must exist, and a value partition must carry a literal.
   */
  private static void validatePartitioning(
      chalk.ir.v1.CatalogContext catalog, Table table, String path) {
    if (!table.hasPartitioning()) {
      return;
    }

    chalk.ir.v1.Partitioning partitioning = table.getPartitioning();
    if (partitioning.getPartitionsCount() == 0) {
      throw new InvalidCatalogException(
          ErrorCode.INVALID_PARTITIONING,
          path, "a partitioned table declares no partitions");
    }
    if (partitioning.getPartitionColumn() >= table.getColumnsCount()) {
      throw new InvalidCatalogException(
          ErrorCode.INVALID_PARTITIONING,
          path,
          "partition_column is "
              + partitioning.getPartitionColumn()
              + " but the table has "
              + table.getColumnsCount()
              + " columns");
    }

    for (chalk.ir.v1.Partition partition : partitioning.getPartitionsList()) {
      if (partition.getSourceId().isEmpty() || partition.getTable().isEmpty()) {
        throw new InvalidCatalogException(
            ErrorCode.INVALID_PARTITIONING,
            path, "every partition must name a source and a table");
      }
      if (partition.getMatchCase() == chalk.ir.v1.Partition.MatchCase.MATCH_NOT_SET) {
        throw new InvalidCatalogException(
            ErrorCode.INVALID_PARTITIONING,
            path,
            "partition '"
                + partition.getSourceId()
                + "."
                + partition.getTable()
                + "' says neither which value nor which range it holds");
      }
      if (partition.hasValue()
          && partition.getValue().getKindCase() != chalk.ir.v1.Expr.KindCase.LITERAL) {
        throw new InvalidCatalogException(
            ErrorCode.INVALID_PARTITIONING,
            path,
            "partition '"
                + partition.getSourceId()
                + "."
                + partition.getTable()
                + "' has a value that is not a literal");
      }

      chalk.ir.v1.Schema owner = null;
      for (chalk.ir.v1.Schema schema : catalog.getSchemasList()) {
        if (schema.getName().equals(partition.getSourceId())) {
          owner = schema;
          break;
        }
      }
      if (owner == null) {
        throw new InvalidCatalogException(
            ErrorCode.UNKNOWN_NAME,
            path, "partition schema '" + partition.getSourceId() + "' is not in this catalog");
      }
      boolean found = false;
      for (Table candidate : owner.getTablesList()) {
        if (candidate.getName().equals(partition.getTable())) {
          found = true;
          if (candidate.getColumnsCount() != table.getColumnsCount()) {
            throw new InvalidCatalogException(
                ErrorCode.INVALID_PARTITIONING,
                path,
                "partition '"
                    + partition.getSourceId()
                    + "."
                    + partition.getTable()
                    + "' has "
                    + candidate.getColumnsCount()
                    + " columns and the partitioned table has "
                    + table.getColumnsCount()
                    + "; every partition must have the logical table's row type");
          }
          for (int c = 0; c < table.getColumnsCount(); c++) {
            chalk.ir.v1.Type logical = table.getColumns(c).getType();
            chalk.ir.v1.Type physical = candidate.getColumns(c).getType();
            // F330: a partition's time is widened to the table's, never truncated to it.
            boolean time =
                physical.getKind() == chalk.ir.v1.TypeKind.TYPE_KIND_TIME
                    || physical.getKind() == chalk.ir.v1.TypeKind.TYPE_KIND_TIMESTAMP
                    || physical.getKind() == chalk.ir.v1.TypeKind.TYPE_KIND_TIMESTAMP_TZ;
            if (time
                && physical.getKind() == logical.getKind()
                && physical.getPrecision() > logical.getPrecision()) {
              throw new InvalidCatalogException(
                  ErrorCode.INVALID_PARTITIONING,
                  path,
                  "partition '"
                      + partition.getSourceId()
                      + "."
                      + partition.getTable()
                      + "' column '"
                      + candidate.getColumns(c).getName()
                      + "' keeps "
                      + physical.getPrecision()
                      + " fractional digits, finer than the partitioned table's "
                      + logical.getPrecision()
                      + "; declare the partitioned table's column at least as fine as every"
                      + " partition's, so that no partition's time is truncated");
            }
          }
          break;
        }
      }
      if (!found) {
        throw new InvalidCatalogException(
            ErrorCode.UNKNOWN_NAME,
            path,
            "partition '"
                + partition.getSourceId()
                + "."
                + partition.getTable()
                + "' names a table schema '"
                + partition.getSourceId()
                + "' does not have");
      }
    }
  }

  /**
   * What is wrong with a join policy over {@code catalog}, the catalog's own or one request's, or null:
   * every limit is zero (inherit) or positive, a rule prefers what it allows, and the sources a rule
   * names are the catalog's (D104). A rule for a source there is none of would do nothing at all, and a
   * host that misspelled one would go on believing nothing is looked up there.
   */
  public static @org.checkerframework.checker.nullness.qual.Nullable String whatIsWrongWith(
      chalk.ir.v1.CrossSourceJoinPolicy policy, CatalogContext catalog) {
    if (policy.getBroadcastMaxRows() < 0
        || policy.getLookupMaxCalls() < 0
        || policy.getLocalJoinMaxRows() < 0
        || policy.getUnknownRowCountAssumption() < 0) {
      return "every join-policy limit must be zero (the planner's default) or positive; "
          + "broadcast_max_rows="
          + policy.getBroadcastMaxRows()
          + ", lookup_max_calls="
          + policy.getLookupMaxCalls()
          + ", local_join_max_rows="
          + policy.getLocalJoinMaxRows()
          + ", unknown_row_count_assumption="
          + policy.getUnknownRowCountAssumption();
    }
    for (chalk.ir.v1.SourcePairRule rule : policy.getPairsList()) {
      String pair = "pair rule '" + rule.getLeftSource() + "' -> '" + rule.getRightSource() + "'";
      if (rule.getAllowedCount() > 0
          && rule.getPreferred() != chalk.ir.v1.JoinStrategy.JOIN_STRATEGY_UNSPECIFIED
          && !rule.getAllowedList().contains(rule.getPreferred())) {
        return pair + " prefers " + rule.getPreferred() + ", which is not in its allowed list";
      }
      for (String named : java.util.List.of(rule.getLeftSource(), rule.getRightSource())) {
        if (!named.isEmpty()
            && catalog.getSchemasList().stream().noneMatch(s -> s.getSourceId().equals(named))) {
          return pair
              + " names the source '"
              + named
              + "', and there is none of that id. The sources are "
              + catalog.getSchemasList().stream()
                  .map(s -> "'" + s.getSourceId() + "'")
                  .distinct()
                  .collect(java.util.stream.Collectors.joining(", "))
              + "; an empty id is any of them";
        }
      }
      if (sendsRows(rule)
          && !rule.getLeftSource().isEmpty()
          && !rule.getRightSource().isEmpty()
          && !catalogOf(catalog, rule.getLeftSource())
              .equals(catalogOf(catalog, rule.getRightSource()))) {
        return pair
            + " names a source of the catalog '"
            + catalogOf(catalog, rule.getLeftSource())
            + "' and one of '"
            + catalogOf(catalog, rule.getRightSource())
            + "', and asks for a join that sends rows of one to the other; every join between two"
            + " catalogs is a local one";
      }
    }
    return null;
  }

  /** Whether no local join satisfies the rule. */
  private static boolean sendsRows(chalk.ir.v1.SourcePairRule rule) {
    chalk.ir.v1.JoinStrategy local = chalk.ir.v1.JoinStrategy.JOIN_STRATEGY_LOCAL;
    return (rule.getAllowedCount() > 0 && !rule.getAllowedList().contains(local))
        || (rule.getPreferred() != chalk.ir.v1.JoinStrategy.JOIN_STRATEGY_UNSPECIFIED
            && rule.getPreferred() != local);
  }

  private static String catalogOf(CatalogContext catalog, String source) {
    return catalog.getSchemasList().stream()
        .filter(schema -> schema.getSourceId().equals(source))
        .map(Schema::getCatalog)
        .findFirst()
        .orElse("");
  }

  /** Whether a descriptor claims any work at all beyond a plain scan. */
  private static boolean pushes(SourceCapabilities c) {
    return c.getPushablePredicatesCount() > 0
        || c.getPushableFunctionsCount() > 0
        || c.getPushableAggregatesCount() > 0
        || c.getSupportsProject()
        || c.getSupportsSort()
        || c.getSupportsLimit()
        || c.getSupportsOffset()
        || c.getSupportsDistinct()
        || c.getSupportsGroupBy()
        || c.getSupportsHaving()
        || c.getSupportsInnerJoin()
        || c.getSupportsOuterJoin()
        || c.getSupportsSemiAntiJoin();
  }

  /**
   * A foreign key is a claim the cost model acts on (F14): the child's columns exist, the parent
   * exists in the same schema, the two key arities match, and each pair has the same type kind.
   */
  private static void validateForeignKeys(Schema schema, Table table, String path) {
    Set<String> names = new HashSet<>();
    for (int k = 0; k < table.getForeignKeysCount(); k++) {
      ForeignKey key = table.getForeignKeys(k);
      String keyPath = path + ".foreign_keys[" + k + "]";
      if (!key.getName().isBlank() && !names.add(lower(key.getName()))) {
        throw new InvalidCatalogException(
            ErrorCode.DUPLICATE_NAME,
            keyPath, "foreign key name '" + key.getName() + "' is used twice on this table");
      }
      if (key.getColumnsCount() == 0) {
        throw new InvalidCatalogException(
            ErrorCode.INVALID_FOREIGN_KEY, keyPath, "a foreign key has no columns");
      }
      if (key.getColumnsCount() != key.getParentColumnsCount()) {
        throw new InvalidCatalogException(
            ErrorCode.INVALID_FOREIGN_KEY,
            keyPath,
            "the key has "
                + key.getColumnsCount()
                + " column(s) and the parent key has "
                + key.getParentColumnsCount()
                + "; a foreign key pairs them one for one");
      }

      Table parent = null;
      for (Table candidate : schema.getTablesList()) {
        if (lower(candidate.getName()).equals(lower(key.getParentTable()))) {
          parent = candidate;
          break;
        }
      }
      if (parent == null) {
        throw new InvalidCatalogException(
            ErrorCode.UNKNOWN_NAME,
            keyPath,
            "the parent table '" + key.getParentTable() + "' is not in schema '"
                + schema.getName() + "'");
      }
      if (parent.getNativeQuery().getParametersCount() > 0) {
        throw new InvalidCatalogException(
            ErrorCode.INVALID_FOREIGN_KEY,
            keyPath,
            "the parent '" + parent.getName() + "' is a native query that takes arguments, so which"
                + " rows it has depends on the call");
      }

      Set<Integer> seen = new HashSet<>();
      for (int c = 0; c < key.getColumnsCount(); c++) {
        int child = key.getColumns(c);
        int target = key.getParentColumns(c);
        requireColumn(child, table.getColumnsCount(), keyPath);
        refuseCompositeKey(table, child, keyPath, "a foreign key");
        if (!seen.add(child)) {
          throw new InvalidCatalogException(
              ErrorCode.DUPLICATE_NAME,
              keyPath, "column " + child + " appears twice in the same foreign key");
        }
        requireColumn(target, parent.getColumnsCount(), keyPath + " (parent '" + parent.getName() + "')");
        refuseCompositeKey(parent, target, keyPath + " (parent '" + parent.getName() + "')", "a foreign key");

        TypeKind childKind = table.getColumns(child).getType().getKind();
        TypeKind parentKind = parent.getColumns(target).getType().getKind();
        if (childKind != parentKind) {
          throw new InvalidCatalogException(
              ErrorCode.TYPE_MISMATCH,
              keyPath,
              "column '"
                  + table.getColumns(child).getName()
                  + "' is "
                  + childKind
                  + " but '"
                  + parent.getName()
                  + "."
                  + parent.getColumns(target).getName()
                  + "' is "
                  + parentKind
                  + "; a foreign key's columns must have the same kind");
        }
      }
    }
  }

  private static void validateTable(Table table, String path, Schema schema) {
    if (table.getColumnsCount() == 0) {
      throw new InvalidCatalogException(
          ErrorCode.INCOMPLETE_DECLARATION, path, "a table needs at least one column");
    }
    if (table.getRowCount() < -1) {
      throw new InvalidCatalogException(
          ErrorCode.VALUE_OUT_OF_RANGE,
          path, "row_count is " + table.getRowCount() + "; it must be >= -1 (-1 means unknown)");
    }

    Set<String> columnNames = new HashSet<>();
    for (int c = 0; c < table.getColumnsCount(); c++) {
      Column column = table.getColumns(c);
      String columnPath = path + ".columns[" + c + "]";
      if (column.getName().isBlank()) {
        throw new InvalidCatalogException(
            ErrorCode.EMPTY_NAME, columnPath, "the column name is empty");
      }
      if (!columnNames.add(lower(column.getName()))) {
        throw new InvalidCatalogException(
            ErrorCode.DUPLICATE_NAME,
            columnPath, "column name '" + column.getName() + "' is used twice in this table");
      }
      validateType(column.getType(), columnPath + " (" + column.getName() + ")");
      // Design 88: the marker says how the source treats a column's strings, and a STRING's alone.
      // Mirrors Chalk.Catalog's check.
      if (column.getStringsDifferInSource()
          && column.getType().getKind() != TypeKind.TYPE_KIND_STRING) {
        throw new InvalidCatalogException(
            ErrorCode.UNSUPPORTED_TYPE,
            columnPath + " (" + column.getName() + ")",
            "column '"
                + column.getName()
                + "' is "
                + column.getType().getKind()
                + " and says strings_differ_in_source; that says how the source treats a STRING"
                + " column's values, and only a STRING's");
      }
      // Design 88 §3.3: a padded length refines the marker, so it means nothing without it.
      if (column.getPaddedLength() > 0 && !column.getStringsDifferInSource()) {
        throw new InvalidCatalogException(
            ErrorCode.VALUE_OUT_OF_RANGE,
            columnPath + " (" + column.getName() + ")",
            "column '"
                + column.getName()
                + "' says padded_length "
                + column.getPaddedLength()
                + "; a padded length is a char(n)'s n, given with strings_differ_in_source");
      }
      // Design 93: UTF-16 storage, a STRING's alone and never beside strings_differ_in_source.
      // Mirrors Chalk.Catalog's check.
      if (column.getUtf16InSource()
          && (column.getType().getKind() != TypeKind.TYPE_KIND_STRING
              || column.getStringsDifferInSource())) {
        throw new InvalidCatalogException(
            ErrorCode.UNSUPPORTED_TYPE,
            columnPath + " (" + column.getName() + ")",
            "column '"
                + column.getName()
                + "' says utf16_in_source; that says how the source holds a STRING column's values,"
                + " and a STRING's alone, never with strings_differ_in_source");
      }
      // D302: a composite column is a member of an in-process source's own records; a REMOTE source
      // would need its provider's reader for a STRUCT or a ROW. Mirrors Chalk.Catalog's check.
      if (column.getType().getKind() == TypeKind.TYPE_KIND_COMPOSITE
          && schema.getKind() != chalk.ir.v1.SourceKind.SOURCE_KIND_LOCAL) {
        throw new InvalidCatalogException(
            ErrorCode.UNSUPPORTED_TYPE,
            columnPath + " (" + column.getName() + ")",
            "column '" + column.getName() + "' of table '" + table.getName() + "' is a COMPOSITE,"
                + " and schema '" + schema.getName() + "' is not an in-process source; a composite"
                + " column is read only from an in-process (LOCAL) source. Declare its fields as"
                + " columns of their own");
      }
    }

    int columns = table.getColumnsCount();
    for (int k = 0; k < table.getUniqueKeysCount(); k++) {
      UniqueKey key = table.getUniqueKeys(k);
      String keyPath = path + ".unique_keys[" + k + "]";
      if (key.getColumnsCount() == 0) {
        throw new InvalidCatalogException(
            ErrorCode.INCOMPLETE_DECLARATION, keyPath, "a unique key has no columns");
      }
      Set<Integer> seen = new HashSet<>();
      for (int column : key.getColumnsList()) {
        requireColumn(column, columns, keyPath);
        refuseCompositeKey(table, column, keyPath, "a unique key");
        if (!seen.add(column)) {
          throw new InvalidCatalogException(
              ErrorCode.DUPLICATE_NAME,
              keyPath, "column " + column + " appears twice in the same key");
        }
      }
    }

    for (int i = 0; i < table.getCollationsCount(); i++) {
      TableCollation collation = table.getCollations(i);
      String collationPath = path + ".collations[" + i + "]";
      if (collation.getKeysCount() == 0) {
        throw new InvalidCatalogException(
            ErrorCode.INCOMPLETE_DECLARATION, collationPath, "a collation has no keys");
      }
      Set<Integer> seen = new HashSet<>();
      for (int j = 0; j < collation.getKeysCount(); j++) {
        KeyOrder key = collation.getKeys(j);
        String keyPath = collationPath + ".keys[" + j + "]";
        requireColumn(key.getColumn(), columns, keyPath);
        refuseCompositeKey(table, key.getColumn(), keyPath, "a collation");
        if (key.getDirection() == SortDirection.SORT_DIRECTION_UNSPECIFIED) {
          throw new InvalidCatalogException(
              ErrorCode.INCOMPLETE_DECLARATION,
              keyPath,
              "the sort direction is unspecified; Calcite compares collations including null "
                  + "direction, so an unspecified one never satisfies an ORDER BY");
        }
        if (!seen.add(key.getColumn())) {
          throw new InvalidCatalogException(
              ErrorCode.DUPLICATE_NAME,
              keyPath, "column " + key.getColumn() + " appears twice in the same collation");
        }
      }
    }

    Set<String> indexNames = new HashSet<>();
    for (int i = 0; i < table.getIndexesCount(); i++) {
      Index index = table.getIndexes(i);
      String indexPath = path + ".indexes[" + i + "]";
      if (index.getName().isBlank()) {
        throw new InvalidCatalogException(
            ErrorCode.EMPTY_NAME, indexPath, "the index name is empty");
      }
      if (!indexNames.add(lower(index.getName()))) {
        throw new InvalidCatalogException(
            ErrorCode.DUPLICATE_NAME,
            indexPath, "index name '" + index.getName() + "' is used twice on this table");
      }
      if (index.getKind() == chalk.ir.v1.IndexKind.INDEX_KIND_UNSPECIFIED) {
        throw new InvalidCatalogException(
            ErrorCode.INCOMPLETE_DECLARATION,
            indexPath, "the index kind is unspecified");
      }
      if (index.getColumnsCount() == 0) {
        throw new InvalidCatalogException(
            ErrorCode.INCOMPLETE_DECLARATION, indexPath, "an index has no columns");
      }
      Set<Integer> indexColumns = new HashSet<>();
      for (int column : index.getColumnsList()) {
        requireColumn(column, columns, indexPath);
        refuseCompositeKey(table, column, indexPath, "an index key");
        if (!indexColumns.add(column)) {
          throw new InvalidCatalogException(
              ErrorCode.DUPLICATE_NAME,
              indexPath, "column " + column + " appears twice in the same index key");
        }
      }
      if (index.getDirectionsCount() != 0
          && index.getDirectionsCount() != index.getColumnsCount()) {
        throw new InvalidCatalogException(
            ErrorCode.INVALID_INDEX,
            indexPath,
            "the index declares "
                + index.getDirectionsCount()
                + " key direction(s) for "
                + index.getColumnsCount()
                + " key column(s); declare one per column or none at all");
      }
      for (int d = 0; d < index.getDirectionsCount(); d++) {
        if (index.getDirections(d) == SortDirection.SORT_DIRECTION_UNSPECIFIED) {
          throw new InvalidCatalogException(
              ErrorCode.INCOMPLETE_DECLARATION,
              indexPath + ".directions[" + d + "]",
              "the sort direction is unspecified; leave the directions empty for the "
                  + "ascending-nulls-last default rather than declaring an unspecified one");
        }
      }
      validateCovering(table, index, indexPath, indexColumns, columns);
      validatePrefix(table, index, indexPath);
    }

    validateCostProfile(table.getCostProfile(), path);

    for (int c = 0; c < table.getColumnsCount(); c++) {
      validateStatistics(
          table.getColumns(c).getStatistics(),
          path + ".columns[" + c + "] (" + table.getColumns(c).getName() + ")");
    }
  }

  /**
   * A PREFIX index answers {@code LIKE 'p%'} on one STRING key column and nothing else (D282). Two
   * key columns or a key of another type is a shape no rule matches, so it is refused here rather
   * than declared and silently ignored.
   */
  private static void validatePrefix(Table table, Index index, String indexPath) {
    if (index.getKind() != chalk.ir.v1.IndexKind.INDEX_KIND_PREFIX) {
      return;
    }

    if (index.getColumnsCount() != 1) {
      throw new InvalidCatalogException(
          ErrorCode.INVALID_INDEX,
          indexPath,
          "index '"
              + index.getName()
              + "' is PREFIX and declares "
              + index.getColumnsCount()
              + " key columns; a prefix index answers prefix lookups on one STRING column and "
              + "claims no ordering, so it has exactly one key");
    }

    Column column = table.getColumns(index.getColumns(0));
    if (column.getType().getKind() != chalk.ir.v1.TypeKind.TYPE_KIND_STRING) {
      throw new InvalidCatalogException(
          ErrorCode.INVALID_INDEX,
          indexPath,
          "index '"
              + index.getName()
              + "' is PREFIX over column '"
              + column.getName()
              + "', which is "
              + column.getType().getKind()
              + "; a prefix is a question about text, so a prefix index's key is a STRING column");
    }
  }

  /**
   * Statistics are claims the cost model acts on, so the shape is checked; the values are the
   * source's word and are never second-guessed. -1 is the one legitimate "unknown" (D36).
   */
  private static void validateStatistics(ColumnStatistics statistics, String path) {
    if (statistics.getDistinctCount() < -1) {
      throw new InvalidCatalogException(
          ErrorCode.VALUE_OUT_OF_RANGE,
          path,
          "distinct_count is " + statistics.getDistinctCount() + "; it must be >= -1 (-1 means unknown)");
    }
    if (statistics.getNullCount() < -1) {
      throw new InvalidCatalogException(
          ErrorCode.VALUE_OUT_OF_RANGE,
          path, "null_count is " + statistics.getNullCount() + "; it must be >= -1 (-1 means unknown)");
    }
    for (int b = 0; b < statistics.getHistogram().getBucketsCount(); b++) {
      HistogramBucket bucket = statistics.getHistogram().getBuckets(b);
      if (bucket.getCount() < 0) {
        throw new InvalidCatalogException(
            ErrorCode.VALUE_OUT_OF_RANGE,
            path + ".histogram[" + b + "]",
            "the bucket count is " + bucket.getCount() + "; it must be >= 0");
      }
      if (bucket.getDistinctCount() < -1) {
        throw new InvalidCatalogException(
            ErrorCode.VALUE_OUT_OF_RANGE,
            path + ".histogram[" + b + "]",
            "distinct_count is " + bucket.getDistinctCount() + "; it must be >= -1");
      }
    }
    for (int v = 0; v < statistics.getFrequentValuesCount(); v++) {
      if (statistics.getFrequentValues(v).getCount() < 0) {
        throw new InvalidCatalogException(
            ErrorCode.VALUE_OUT_OF_RANGE,
            path + ".frequent_values[" + v + "]",
            "the value count is " + statistics.getFrequentValues(v).getCount() + "; it must be >= 0");
      }
    }
  }

  /**
   * A cost may not be negative, and may not be infinite or NaN: Volcano compares costs and a NaN
   * makes every comparison false, which is a plan chosen by accident (D38).
   */
  private static void validateCostProfile(CostProfile profile, String path) {
    requireCost(profile.getScanRowCost(), "scan_row_cost", path);
    requireCost(profile.getLookupSeekCost(), "lookup_seek_cost", path);
    requireCost(profile.getLookupRowCost(), "lookup_row_cost", path);
    requireCost(profile.getRemoteCallCost(), "remote_call_cost", path);
    requireCost(profile.getRemoteRowCost(), "remote_row_cost", path);
  }

  private static void requireCost(double cost, String name, String path) {
    if (cost < 0 || Double.isNaN(cost) || Double.isInfinite(cost)) {
      throw new InvalidCatalogException(
          ErrorCode.VALUE_OUT_OF_RANGE,
          path + ".cost_profile",
          name + " is " + cost + "; a cost must be finite and >= 0 (zero means 'inherit')");
    }
  }

  /**
   * The covering set of a clustered index (D257, {@code docs/design/34-clustered-indexes.md} §2):
   * real columns, no duplicates, ascending, and always a superset of the key, because a range seek
   * binary-searches the key columns in the copy. Empty means every column. Only a clustered index
   * has a copy to describe, so any other kind declaring one is a registration error rather than a
   * field the planner would silently ignore. Mirrors {@code Chalk.Catalog.CatalogValidator}.
   */
  private static void validateCovering(
      Table table, Index index, String indexPath, Set<Integer> keyColumns, int columns) {
    // D302: a clustered copy never carries a composite column, so on a table that has one the
    // covering set is named, and names none.
    if (index.getKind() == chalk.ir.v1.IndexKind.INDEX_KIND_CLUSTERED && index.getCoveringCount() == 0) {
      for (Column column : table.getColumnsList()) {
        if (column.getType().getKind() == TypeKind.TYPE_KIND_COMPOSITE) {
          throw new InvalidCatalogException(
              ErrorCode.INVALID_INDEX,
              indexPath,
              "index '" + index.getName() + "' is CLUSTERED with no covering set, which covers every"
                  + " column and so the composite column '" + column.getName() + "'; a clustered"
                  + " copy never carries a composite column. Name the covering set, leaving it out");
        }
      }
    }
    if (index.getCoveringCount() == 0) {
      return;
    }

    if (index.getKind() != chalk.ir.v1.IndexKind.INDEX_KIND_CLUSTERED) {
      throw new InvalidCatalogException(
          ErrorCode.INVALID_INDEX,
          indexPath,
          "index '"
              + index.getName()
              + "' is "
              + index.getKind()
              + " and declares a covering set, but only a CLUSTERED index holds a copy of its"
              + " columns. Declare the index clustered, or drop the covering set.");
    }

    Set<Integer> seen = new HashSet<>();
    int previous = -1;
    for (int c = 0; c < index.getCoveringCount(); c++) {
      int column = index.getCovering(c);
      requireColumn(column, columns, indexPath + ".covering[" + c + "]");
      if (table.getColumns(column).getType().getKind() == TypeKind.TYPE_KIND_COMPOSITE) {
        throw new InvalidCatalogException(
            ErrorCode.INVALID_INDEX,
            indexPath + ".covering[" + c + "]",
            "the covering set of index '" + index.getName() + "' names the composite column '"
                + table.getColumns(column).getName() + "'; a clustered copy never carries a composite"
                + " column");
      }
      if (!seen.add(column)) {
        throw new InvalidCatalogException(
            ErrorCode.DUPLICATE_NAME,
            indexPath + ".covering[" + c + "]",
            "column " + column + " appears twice in the covering set of index '"
                + index.getName() + "'");
      }
      if (column <= previous) {
        throw new InvalidCatalogException(
            ErrorCode.INVALID_INDEX,
            indexPath + ".covering[" + c + "]",
            "the covering set of index '"
                + index.getName()
                + "' is not ascending: column "
                + column
                + " follows column "
                + previous);
      }
      previous = column;
    }

    for (int key : keyColumns) {
      if (!seen.contains(key)) {
        throw new InvalidCatalogException(
            ErrorCode.INVALID_INDEX,
            indexPath,
            "the covering set of index '"
                + index.getName()
                + "' leaves out key column "
                + key
                + " ('"
                + table.getColumns(key).getName()
                + "'). A range seek binary-searches the key in the copy, so the key columns are"
                + " always covered.");
      }
    }
  }

  /**
   * D302: a composite column has no ordering or equality, so no key — a unique key, a collation,
   * an index — is over one. Mirrors {@code Chalk.Catalog.CatalogValidator.RequireComparable}.
   */
  private static void refuseCompositeKey(Table table, int column, String path, String what) {
    if (table.getColumns(column).getType().getKind() == TypeKind.TYPE_KIND_COMPOSITE) {
      throw new InvalidCatalogException(
          ErrorCode.INCOMPARABLE_TYPE,
          path,
          "column '" + table.getColumns(column).getName() + "' is a COMPOSITE and cannot be part of "
              + what + "; a composite value has no ordering or equality. Declare the field to key on"
              + " as a column of its own");
    }
  }

  private static void requireColumn(int column, int columnCount, String path) {
    if (column < 0 || column >= columnCount) {
      throw new InvalidCatalogException(
          ErrorCode.COLUMN_INDEX_OUT_OF_RANGE,
          path,
          "column index " + column + " is out of range for a table of " + columnCount + " columns");
    }
  }

  /**
   * D291, D302: a COMPOSITE is a client-bodied function's result or a column of an in-process
   * source's table, so no table function declares one as a column.
   */
  private static void refuseCompositeColumn(Type type, String path, String what) {
    if (type.getKind() == TypeKind.TYPE_KIND_COMPOSITE) {
      throw new InvalidCatalogException(
          ErrorCode.UNSUPPORTED_TYPE,
          path,
          "a COMPOSITE cannot be "
              + what
              + "; a composite value is a client-bodied function's result or a column of an"
              + " in-process source's table. Declare its fields as columns of their own");
    }
  }

  /**
   * A composite value's fields (D291): at least one, each named, no two names equal ignoring case — SQL
   * resolves a field that way — and each a scalar, so a composite value is exactly one level deep.
   */
  private static void validateCompositeFields(Type type, String path) {
    if (type.getFieldsCount() == 0) {
      throw new InvalidCatalogException(
          ErrorCode.INCOMPLETE_DECLARATION,
          path, "a COMPOSITE declares no fields; it has at least one");
    }
    Set<String> names = new HashSet<>();
    for (int f = 0; f < type.getFieldsCount(); f++) {
      chalk.ir.v1.Field field = type.getFields(f);
      String fieldPath = path + ".fields[" + f + "]";
      if (field.getName().isBlank()) {
        throw new InvalidCatalogException(
            ErrorCode.EMPTY_NAME, fieldPath, "the field name is empty");
      }
      fieldPath = fieldPath + " (" + field.getName() + ")";
      if (!names.add(lower(field.getName()))) {
        throw new InvalidCatalogException(
            ErrorCode.DUPLICATE_NAME,
            fieldPath,
            "field name '"
                + field.getName()
                + "' is used twice ignoring case; SQL resolves a field by name ignoring case, so"
                + " the two would be one field");
      }
      TypeKind kind = field.getType().getKind();
      if (kind == TypeKind.TYPE_KIND_LIST || kind == TypeKind.TYPE_KIND_COMPOSITE) {
        throw new InvalidCatalogException(
            ErrorCode.UNSUPPORTED_TYPE,
            fieldPath,
            "the field is a "
                + (kind == TypeKind.TYPE_KIND_LIST ? "LIST" : "COMPOSITE")
                + "; a COMPOSITE is one level deep and its fields are scalars");
      }
      validateType(field.getType(), fieldPath);
    }
  }

  private static void validateType(Type type, String path) {
    if (type.getKind() == TypeKind.TYPE_KIND_UNSPECIFIED) {
      throw new InvalidCatalogException(
          ErrorCode.INCOMPLETE_DECLARATION, path, "the column type is unspecified");
    }
    if (type.getKind() == TypeKind.TYPE_KIND_COMPOSITE) {
      validateCompositeFields(type, path);
    } else if (type.getFieldsCount() > 0) {
      throw new InvalidCatalogException(
          ErrorCode.UNSUPPORTED_TYPE,
          path,
          type.getKind() + " declares " + type.getFieldsCount() + " field(s); only a COMPOSITE has fields");
    }
    if (type.getKind() == TypeKind.TYPE_KIND_LIST
        && type.hasElement()
        && type.getElement().getKind() == TypeKind.TYPE_KIND_COMPOSITE) {
      throw new InvalidCatalogException(
          ErrorCode.UNSUPPORTED_TYPE,
          path, "a LIST's element is a COMPOSITE; a list holds scalars and a composite is never nested");
    }
    switch (type.getKind()) {
      case TYPE_KIND_DECIMAL -> {
        if (type.getPrecision() < 1
            || type.getPrecision() > ChalkTypeSystem.MAX_DECIMAL_PRECISION) {
          throw new InvalidCatalogException(
              ErrorCode.VALUE_OUT_OF_RANGE,
              path,
              "DECIMAL precision is "
                  + type.getPrecision()
                  + "; it must be 1.."
                  + ChalkTypeSystem.MAX_DECIMAL_PRECISION);
        }
        if (type.getScale() > type.getPrecision()) {
          throw new InvalidCatalogException(
              ErrorCode.VALUE_OUT_OF_RANGE,
              path, "DECIMAL scale " + type.getScale() + " exceeds precision " + type.getPrecision());
        }
      }
      case TYPE_KIND_TIME, TYPE_KIND_TIMESTAMP, TYPE_KIND_TIMESTAMP_TZ -> {
        int max =
            type.getKind() == TypeKind.TYPE_KIND_TIME
                ? ChalkTypeSystem.MAX_TIME_PRECISION
                : ChalkTypeSystem.MAX_TIMESTAMP_PRECISION;
        if (type.getPrecision() > max) {
          throw new InvalidCatalogException(
              ErrorCode.VALUE_OUT_OF_RANGE,
              path, type.getKind() + " precision is " + type.getPrecision() + "; the maximum is " + max);
        }
        if (type.getScale() != 0) {
          throw new InvalidCatalogException(
              ErrorCode.UNSUPPORTED_TYPE,
              path, type.getKind() + " carries a scale; scale is DECIMAL-only");
        }
      }
      default -> {
        if (type.getPrecision() != 0 || type.getScale() != 0) {
          throw new InvalidCatalogException(
              ErrorCode.VALUE_OUT_OF_RANGE,
              path,
              type.getKind()
                  + " carries precision "
                  + type.getPrecision()
                  + " / scale "
                  + type.getScale()
                  + "; both must be zero");
        }
      }
    }
  }

  private static String lower(String value) {
    return value.toLowerCase(Locale.ROOT);
  }
}
