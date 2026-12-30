package chalk.planner.plan;

import chalk.planner.ErrorCode;
import chalk.planner.InvalidArgumentException;
import chalk.planner.catalog.UserFunction;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.TreeMap;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.runtime.CalciteContextException;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlIdentifier;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlNodeList;
import org.apache.calcite.sql.SqlOperator;
import org.apache.calcite.sql.SqlOperatorTable;
import org.apache.calcite.sql.SqlOrderBy;
import org.apache.calcite.sql.SqlSelect;
import org.apache.calcite.sql.SqlSyntax;
import org.apache.calcite.sql.SqlUnresolvedFunction;
import org.apache.calcite.sql.SqlWindow;
import org.apache.calcite.sql.SqlWithItem;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.util.SqlBasicVisitor;
import org.apache.calcite.sql.validate.SqlNameMatchers;
import org.apache.calcite.sql.validate.SqlValidator;
import org.apache.calcite.sql.validate.SqlValidatorNamespace;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * A name in double quotes is matched exactly (D439): {@code "ID"} does not read a column {@code id}.
 *
 * <p>Calcite matches every name of a statement one way, with case or without, and unquoted names are
 * matched without. So the quoted ones are taken down before a statement is validated, and compared
 * afterwards with the names they were read as. One that is spelled otherwise is refused, with the
 * spelling that reads it. SQL Server ignores the case of a name in brackets, and its clients count on
 * that, so its dialect does not ask for this check.
 */
public final class QuotedNames {
  /** Where a name starts in its text. */
  private record Place(int line, int column) {
    static Place of(SqlParserPos pos) {
      return new Place(pos.getLineNum(), pos.getColumnNum());
    }
  }

  private record Quoted(String name, SqlParserPos pos) {}

  /** The quoted names of nothing, or of a text whose dialect ignores their case. */
  public static final QuotedNames NONE = new QuotedNames();

  private final Map<Place, Quoted> quoted = new LinkedHashMap<>();

  /** The functions called by a name in quotes. */
  private final List<SqlIdentifier> functions = new ArrayList<>();

  /** The name a list gives that {@code ORDER BY} or {@code HAVING} would read a quoted name as. */
  private final Map<Place, String> labels = new HashMap<>();

  /** The names the statement gives, after {@code AS} or in {@code WITH}. */
  private final Set<String> given = new HashSet<>();

  private QuotedNames() {}

  /** The quoted names of {@code statement}, which is as the parser made it. */
  public static QuotedNames of(SqlNode statement) {
    QuotedNames names = new QuotedNames();
    statement.accept(names.new Collector());
    return names;
  }

  /** Whether the host quoted this part of a name, rather than {@link ReservedWords}. */
  static boolean isQuoted(SqlIdentifier id, int part) {
    SqlParserPos pos = id.getComponentParserPosition(part);
    return pos.isQuoted() && !(pos instanceof ReservedWords.Added);
  }

  private final class Collector extends SqlBasicVisitor<Void> {
    @Override
    public @Nullable Void visit(SqlIdentifier id) {
      for (int i = 0; i < id.names.size(); i++) {
        if (isQuoted(id, i)) {
          SqlParserPos pos = id.getComponentParserPosition(i);
          quoted.put(Place.of(pos), new Quoted(id.names.get(i), pos));
        }
      }
      return null;
    }

    @Override
    public @Nullable Void visit(SqlCall call) {
      if (call.getKind() == SqlKind.AS) {
        call.operand(0).accept(this);
        call.getOperandList().subList(1, call.operandCount()).forEach(this::give);
        return null;
      }
      if (call instanceof SqlWithItem item) {
        give(item.name);
        give(item.columnList);
        return item.query.accept(this);
      }
      if (call instanceof SqlOrderBy order && order.query instanceof SqlSelect select) {
        readLabels(select, order.orderList);
      } else if (call instanceof SqlSelect select) {
        readLabels(select, select.getOrderList());
        readLabels(select, select.getHaving());
        readLabels(select, select.getQualify());
      }
      if (call instanceof SqlWindow window) {
        give(window.getDeclName());
      }
      if (call.getKind() == SqlKind.ARGUMENT_ASSIGNMENT) {
        return call.operand(0).accept(this); // the name is a function's parameter
      }
      if (call.getOperator() instanceof SqlUnresolvedFunction function
          && function.getSqlIdentifier() != null) {
        functions.add(function.getSqlIdentifier());
      }
      return super.visit(call);
    }

    /**
     * Calcite reads a name in these clauses as one the list gives before it looks for a column: with
     * {@code UPPER(name) AS "NAME"} in the list, {@code ORDER BY "name"} is by the upper case.
     */
    private void readLabels(SqlSelect select, @Nullable SqlNode clause) {
      if (clause == null) {
        return;
      }
      clause.accept(
          new SqlBasicVisitor<Void>() {
            @Override
            public @Nullable Void visit(SqlIdentifier id) {
              if (id.isSimple() && isQuoted(id, 0)) {
                String label = label(select, id.getSimple());
                if (label != null) {
                  labels.put(Place.of(id.getComponentParserPosition(0)), label);
                }
              }
              return null;
            }

            @Override
            public @Nullable Void visit(SqlCall call) {
              return call.getKind().belongsTo(SqlKind.QUERY) ? null : super.visit(call);
            }
          });
    }

    /** A name the list gives to something else than a column of that name, and only in other case. */
    private static @Nullable String label(SqlSelect select, String name) {
      String found = null;
      for (SqlNode item : select.getSelectList()) {
        if (item.getKind() == SqlKind.AS && ((SqlCall) item).operand(1) instanceof SqlIdentifier label) {
          if (label.getSimple().equals(name)) {
            return null;
          }
          if (label.getSimple().equalsIgnoreCase(name)
              && !(((SqlCall) item).operand(0) instanceof SqlIdentifier column
                  && column.names.get(column.names.size() - 1).equalsIgnoreCase(name))) {
            found = label.getSimple();
          }
        }
      }
      return found;
    }

    private void give(@Nullable SqlNode name) {
      if (name instanceof SqlIdentifier id) {
        given.addAll(id.names);
      } else if (name instanceof SqlNodeList list) {
        list.forEach(this::give);
      }
    }
  }

  /** Refuses a quoted name that {@code validated} reads as one spelled otherwise. */
  public void check(SqlNode validated, SqlValidator validator) {
    functions.forEach(name -> checkFunction(name, validator.getOperatorTable()));
    if (quoted.isEmpty()) {
      return;
    }
    Set<String> known = new HashSet<>(given);
    validated.accept(
        new SqlBasicVisitor<Void>() {
          @Override
          public @Nullable Void visit(SqlIdentifier id) {
            resolved(id);
            if (fields(id)) {
              known.addAll(id.names); // a table, with its schema
            }
            return null;
          }

          @Override
          public @Nullable Void visit(SqlCall call) {
            fields(call);
            return super.visit(call);
          }

          /** Takes the columns of {@code node}, where it is a table or a query. */
          private boolean fields(SqlNode node) {
            SqlValidatorNamespace namespace = validator.getNamespace(node);
            RelDataType row = namespace == null ? null : namespace.getRowType();
            if (row == null || !row.isStruct()) {
              return false;
            }
            known.addAll(row.getFieldNames());
            return true;
          }
        });

    labels.forEach(
        (place, label) -> {
          throw refusal(quoted.get(place), label);
        });

    // A name the validated statement no longer has, such as an ORDER BY's of a name given after AS,
    // or has as it was written, such as a USING's: spelled as nothing here is, but for its case.
    Map<String, String> spellings = new TreeMap<>(String.CASE_INSENSITIVE_ORDER);
    known.forEach(name -> spellings.putIfAbsent(name, name));
    for (Quoted name : quoted.values()) {
      if (!known.contains(name.name()) && spellings.get(name.name()) instanceof String spelling) {
        throw refusal(name, spelling);
      }
    }
  }

  /**
   * What to say of a statement that does not validate: where it stopped at a quoted name that it gives
   * itself in another spelling, that spelling. Calcite says so of no name a {@code WITH} gives.
   */
  public RuntimeException explained(RuntimeException failure) {
    if (failure instanceof CalciteContextException at) {
      Quoted name = quoted.get(new Place(at.getPosLine(), at.getPosColumn()));
      if (name != null && !given.contains(name.name())) {
        for (String spelling : given) {
          if (spelling.equalsIgnoreCase(name.name())) {
            return refusal(name, spelling);
          }
        }
      }
    }
    return failure;
  }

  /** Refuses a call of a host's function by another spelling. ChalkQL's own are found in any case. */
  private static void checkFunction(SqlIdentifier name, SqlOperatorTable operators) {
    List<SqlOperator> found = new ArrayList<>();
    // The table knows a function by its schema and its name; a statement may write the catalog first.
    int parts = name.names.size();
    SqlIdentifier known = parts > 2 ? name.getComponent(parts - 2, parts) : name;
    operators.lookupOperatorOverloads(
        known, null, SqlSyntax.FUNCTION, found, SqlNameMatchers.withCaseSensitive(false));
    for (SqlOperator operator : found) {
      UserFunction declared = UserOperators.declarationOf(operator);
      if (declared == null) {
        continue;
      }
      List<String> spelled = List.of(declared.catalogName(), declared.schemaName(), declared.name());
      for (int i = 0; i < parts && i < spelled.size(); i++) {
        int part = parts - 1 - i;
        String spelling = spelled.get(spelled.size() - 1 - i);
        if (isQuoted(name, part)
            && !name.names.get(part).equals(spelling)
            && name.names.get(part).equalsIgnoreCase(spelling)) {
          throw refusal(new Quoted(name.names.get(part), name.getComponentParserPosition(part)), spelling);
        }
      }
      return;
    }
  }

  /** Refuses where a component of {@code id} was written, quoted, in another spelling. */
  private void resolved(SqlIdentifier id) {
    List<String> readAs = new ArrayList<>();
    for (int i = 0; i < id.names.size(); i++) {
      Place place = Place.of(id.getComponentParserPosition(i));
      Quoted name = quoted.get(place);
      if (name == null) {
        continue;
      }
      // A name written alone stands for its schema and its table, each with its place.
      readAs.clear();
      for (int j = 0; j < id.names.size(); j++) {
        if (Place.of(id.getComponentParserPosition(j)).equals(place)) {
          readAs.add(id.names.get(j));
        }
      }
      if (readAs.contains(name.name())) {
        if (id.names.size() > 1) {
          labels.remove(place); // read as a column after all
        }
      } else {
        for (String spelling : readAs) {
          if (spelling.equalsIgnoreCase(name.name())) {
            throw refusal(name, spelling);
          }
        }
      }
    }
  }

  private static CalciteContextException refusal(Quoted name, String spelling) {
    String message =
        ReservedWords.quote(name.name())
            + " is spelled "
            + ReservedWords.quote(spelling)
            + ": a name in double quotes is matched exactly, and one without them in any case";
    SqlParserPos pos = name.pos();
    return new CalciteContextException(
        message,
        new InvalidArgumentException(ErrorCode.SQL_VALIDATION, message),
        pos.getLineNum(),
        pos.getColumnNum(),
        pos.getEndLineNum(),
        pos.getEndColumnNum());
  }
}
