package chalk.planner.plan;

import chalk.ir.v1.Type;
import chalk.planner.ErrorCode;
import chalk.planner.InvalidArgumentException;
import java.util.ArrayList;
import java.util.Collections;
import java.util.List;
import java.util.Map;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.runtime.CalciteContextException;
import org.apache.calcite.sql.SqlBasicCall;
import org.apache.calcite.sql.SqlBasicTypeNameSpec;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlDataTypeSpec;
import org.apache.calcite.sql.SqlDynamicParam;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlLiteral;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlNodeList;
import org.apache.calcite.sql.SqlNumericLiteral;
import org.apache.calcite.sql.SqlOperator;
import org.apache.calcite.sql.SqlWriter;
import org.apache.calcite.sql.fun.SqlCase;
import org.apache.calcite.sql.fun.SqlCastFunction;
import org.apache.calcite.sql.fun.SqlLibraryOperators;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.sql.type.SqlTypeUtil;
import org.apache.calcite.sql.util.SqlBasicVisitor;
import org.apache.calcite.sql.validate.SqlValidator;
import org.apache.calcite.sql.validate.SqlValidatorScope;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * SQL Server's {@code CAST} and {@code CONVERT} where ChalkQL's {@code CAST} would answer otherwise: a
 * number made a whole one loses its fraction and is not rounded, and {@code CONVERT}'s third argument, its
 * style, says how a date is written.
 *
 * <p>Both turn on the type of what is converted, which a parser does not have. So such a call is given an
 * operator that the validator settles, the first time it asks for the call's type: what is converted is
 * put in the words that give SQL Server's answer, and the call is ChalkQL's own {@code CAST} from then on.
 */
final class SqlServerConversions {
  /** SQL Server's styles that write a date in digits alone, by their number. */
  private static final Map<Integer, String> DATES =
      Map.of(
          23, "yyyy-mm-dd",
          101, "mm/dd/yyyy",
          102, "yyyy.mm.dd",
          103, "dd/mm/yyyy",
          104, "dd.mm.yyyy",
          105, "dd-mm-yyyy",
          110, "mm-dd-yyyy",
          111, "yyyy/mm/dd",
          112, "yyyymmdd");

  /** Those that write a time as well: to the second, or with its fraction, or as ISO 8601 has it. */
  private static final Map<Integer, String> TIMES =
      Map.of(20, "second", 120, "second", 21, "fraction", 25, "fraction", 121, "fraction", 126, "iso");

  /** Those that write a time alone. */
  private static final Map<Integer, String> CLOCKS = Map.of(8, "second", 24, "second", 108, "second");

  /** The digits SQL Server's finest type keeps of a second. */
  private static final int SEVEN = 7;

  private static final String READ =
      "CONVERT is read with the styles 23, 101 to 105 and 110 to 112 for a date, 20, 21, 25, 120, 121 and 126"
          + " for a date and a time, and 8, 24 and 108 for a time";

  private SqlServerConversions() {}

  /**
   * {@code call}, a {@code CAST}, a {@code TRY_CAST} or a {@code CONVERT}, with SQL Server's meaning.
   *
   * @param tries whether a {@code CONVERT} was written {@code TRY_CONVERT}
   */
  static SqlNode read(SqlCall call, boolean tries) {
    boolean convert = call.getOperator() == SqlLibraryOperators.MSSQL_CONVERT;
    SqlNode value = call.operand(convert ? 1 : 0);
    if (!(call.operand(convert ? 0 : 1) instanceof SqlDataTypeSpec type)) {
      return call;
    }

    int style = convert && call.operandCount() > 2 ? style(call.operand(2)) : 0;
    SqlOperator cast = tries ? SqlLibraryOperators.TRY_CAST : convert ? SqlStdOperatorTable.CAST : call.getOperator();
    Made made = Made.of(type);
    if (style == 0 && made == Made.OTHER) {
      return convert ? cast.createCall(call.getParserPosition(), value, type) : call;
    }
    return new Unsettled(cast, style, made).createCall(call.getParserPosition(), value, type);
  }

  /** {@code number} as the int SQL Server gives, for a function that ChalkQL answers in BIGINT. */
  static SqlNode asInt(SqlNode number) {
    SqlParserPos at = number.getParserPosition();
    return SqlStdOperatorTable.CAST.createCall(
        at, number, new SqlDataTypeSpec(new SqlBasicTypeNameSpec(SqlTypeName.INTEGER, at), at));
  }

  /** A {@code uniqueidentifier} as text, which SQL Server writes in upper case and does not cut. */
  private static SqlNode uuid(SqlNode value, SqlDataTypeSpec to, SqlParserPos at) {
    int length = ((SqlBasicTypeNameSpec) to.getTypeNameSpec()).getPrecision();
    if (length >= 0 && length < 36) {
      throw SqlServerParser.refused(at, "A uniqueidentifier as text takes 36 characters");
    }
    SqlDataTypeSpec text = new SqlDataTypeSpec(new SqlBasicTypeNameSpec(SqlTypeName.VARCHAR, at), at);
    return SqlStdOperatorTable.UPPER.createCall(at, SqlStdOperatorTable.CAST.createCall(at, value, text));
  }

  /** {@code value} as text, as SQL Server's {@code CAST(value AS varchar)} writes it. */
  static SqlNode asText(SqlNode value) {
    SqlParserPos at = value.getParserPosition();
    return new Unsettled(SqlStdOperatorTable.CAST, 0, Made.TEXT)
        .createCall(at, value, new SqlDataTypeSpec(new SqlBasicTypeNameSpec(SqlTypeName.VARCHAR, at), at));
  }

  /** What a conversion makes, so far as SQL Server's differs from ChalkQL's by it. */
  private enum Made {
    WHOLE,
    NUMBER,
    BIT,
    TEXT,
    OTHER;

    static Made of(SqlDataTypeSpec type) {
      if (!(type.getTypeNameSpec() instanceof SqlBasicTypeNameSpec) || type.getCollectionsTypeName() != null) {
        return OTHER;
      }
      return switch (type.getTypeName().getSimple()) {
        case "TINYINT", "SMALLINT", "INTEGER", "BIGINT" -> WHOLE;
        case "DECIMAL", "REAL", "FLOAT", "DOUBLE" -> NUMBER;
        case "BOOLEAN" -> BIT;
        case "VARCHAR", "CHAR" -> TEXT;
        default -> OTHER;
      };
    }
  }

  private static int style(SqlNode style) {
    if (style instanceof SqlNumericLiteral number && number.isInteger()) {
      try {
        int value = number.bigDecimalValue().intValueExact();
        if (value == 0 || DATES.containsKey(value) || TIMES.containsKey(value) || CLOCKS.containsKey(value)) {
          return value;
        }
      } catch (ArithmeticException tooLarge) {
        // No style, and refused as any other number that is none.
      }
      throw SqlServerParser.refused(style.getParserPosition(), READ + ", and not with the style " + number.toValue());
    }
    throw SqlServerParser.refused(style.getParserPosition(), READ + ", each written out as a number");
  }

  /**
   * The types a client sent {@code statement}'s parameters as, where a parameter is itself made a whole
   * number: SQL Server converts from the type it was sent as, so a fraction in it is lost like any other.
   * Each other parameter keeps the type the statement gives it, and with it the check that its value is one
   * that type holds.
   */
  static List<Type> declared(SqlNode statement, List<Type> sent) {
    if (sent.isEmpty()) {
      return sent;
    }

    List<Type> declared = new ArrayList<>(Collections.nCopies(sent.size(), Type.getDefaultInstance()));
    statement.accept(
        new SqlBasicVisitor<Void>() {
          @Override
          public @Nullable Void visit(SqlCall call) {
            if (call.getOperator() instanceof Unsettled conversion
                && (conversion.made == Made.WHOLE || conversion.made == Made.BIT)
                && call.operand(0) instanceof SqlDynamicParam parameter
                && parameter.getIndex() < sent.size()) {
              declared.set(parameter.getIndex(), sent.get(parameter.getIndex()));
            }
            return super.visit(call);
          }
        });
    return declared;
  }

  /** Fails where the validator left a conversion or an operator on bits unsettled, which would be read as another. */
  static void checkSettled(SqlNode validated) {
    validated.accept(
        new SqlBasicVisitor<Void>() {
          @Override
          public @Nullable Void visit(SqlCall call) {
            if (call.getOperator() instanceof Unsettled
                || call.getOperator() == LIKEWISE
                || SqlServerBits.isUnsettled(call.getOperator())) {
              throw new IllegalStateException(
                  "the validator did not ask for the type of the "
                      + call.getOperator().getName()
                      + " at "
                      + call.getParserPosition());
            }
            return super.visit(call);
          }
        });
  }

  /** {@code value} made the type of {@code other}, as SQL Server's {@code CAST} makes it. */
  static SqlNode likewise(SqlNode value, SqlNode other) {
    return LIKEWISE.createCall(value.getParserPosition(), value, other);
  }

  /** {@code CAST(value AS …)} the type of its second operand, until the validator says which that is. */
  private static final SqlCastFunction LIKEWISE =
      new SqlCastFunction("LIKEWISE", SqlKind.CAST) {
        @Override
        public RelDataType deriveType(SqlValidator validator, SqlValidatorScope scope, SqlCall call) {
          RelDataType to = validator.deriveType(scope, call.operand(1));
          SqlParserPos at = call.getParserPosition();
          if (SqlTypeUtil.isExactNumeric(to) && !SqlTypeUtil.isDecimal(to)) {
            SqlNode value = call.operand(0);
            RelDataType from = validator.deriveType(scope, value);
            if (SqlTypeUtil.isDecimal(from) || SqlTypeUtil.isApproximateNumeric(from)) {
              call.setOperand(0, SqlStdOperatorTable.TRUNCATE.createCall(at, value));
            }
          }
          call.setOperand(1, SqlTypeUtil.convertTypeToSpec(to).clone(at));
          ((SqlBasicCall) call).setOperator(SqlStdOperatorTable.CAST);
          return SqlStdOperatorTable.CAST.deriveType(validator, scope, call);
        }
      };

  /** A conversion before its operand's type is known. */
  private static final class Unsettled extends SqlCastFunction {
    private final SqlOperator cast;
    private final int style;
    private final Made made;

    Unsettled(SqlOperator cast, int style, Made made) {
      // Two calls are the same expression where their operators have one name, so the style is in it.
      super(style == 0 ? cast.getName() : cast.getName() + " STYLE " + style, cast.getKind());
      this.cast = cast;
      this.style = style;
      this.made = made;
    }

    @Override
    public RelDataType deriveType(SqlValidator validator, SqlValidatorScope scope, SqlCall call) {
      SqlParserPos at = call.getParserPosition();
      SqlNode value = call.operand(0);
      RelDataType from = validator.deriveType(scope, value);
      SqlNode read =
          switch (made) {
            case WHOLE, NUMBER -> SqlTypeUtil.isBoolean(from)
                ? SqlServerBits.number(value, at)
                : made == Made.WHOLE && (SqlTypeUtil.isDecimal(from) || SqlTypeUtil.isApproximateNumeric(from))
                    ? SqlStdOperatorTable.TRUNCATE.createCall(at, value)
                    : value;
            case BIT -> SqlTypeUtil.isNumeric(from)
                ? SqlServerBits.set(value, at)
                : SqlTypeUtil.inCharFamily(from) ? SqlServerBits.read(value, cast, call.operand(1), at) : value;
            case TEXT -> SqlTypeUtil.isBoolean(from)
                ? SqlServerBits.text(value, at)
                : from.getSqlTypeName() == SqlTypeName.UUID ? uuid(value, call.operand(1), at) : value;
            case OTHER -> value;
          };
      if (style != 0) {
        read = styled(read, from, ((SqlDataTypeSpec) call.operand(1)).deriveType(validator), at);
      }
      if (read != value) {
        call.setOperand(0, read);
      }
      ((SqlBasicCall) call).setOperator(cast);
      return cast.deriveType(validator, scope, call);
    }

    /** What the call converts, written as its style has it where it becomes or was a text. */
    private SqlNode styled(SqlNode value, RelDataType from, RelDataType to, SqlParserPos at) {
      if (!SqlTypeUtil.inCharFamily(to)) {
        if (!SqlTypeUtil.inCharFamily(from)) {
          // A style is about text, and there is none on either side.
          return value;
        }
        if (DATES.containsKey(style)
            && (to.getSqlTypeName() == SqlTypeName.DATE || to.getSqlTypeName() == SqlTypeName.TIMESTAMP)) {
          return fromText(value, DATES.get(style), at);
        }
        throw refused(at, "a text as " + to.getSqlTypeName());
      }

      switch (from.getSqlTypeName()) {
        case DATE -> {
          if (DATES.containsKey(style)) {
            return toText(value, DATES.get(style), at);
          }
          if (TIMES.containsKey(style)) {
            // SQL Server writes what a date has, and it has no time.
            return text(value, at);
          }
        }
        case TIMESTAMP -> {
          if (DATES.containsKey(style)) {
            return toText(value, DATES.get(style), at);
          }
          if (TIMES.containsKey(style)) {
            return timestamp(value, from.getPrecision(), TIMES.get(style), at);
          }
          return part(value, 12, 8, at);
        }
        case TIME -> {
          if (CLOCKS.containsKey(style)) {
            return part(value, 1, 8, at);
          }
        }
        default -> {}
      }
      throw refused(at, from.getSqlTypeName() + " as a text");
    }

    /** A refusal the validator makes, so with its own message and not the parser's. */
    private RuntimeException refused(SqlParserPos at, String what) {
      String message = READ + ", and this one converts " + what + " with the style " + style;
      return new CalciteContextException(
          message,
          new InvalidArgumentException(ErrorCode.SQL_VALIDATION, message),
          at.getLineNum(),
          at.getColumnNum(),
          at.getEndLineNum(),
          at.getEndColumnNum());
    }

    @Override
    public void unparse(SqlWriter writer, SqlCall call, int leftPrec, int rightPrec) {
      if (style == 0) {
        super.unparse(writer, call, leftPrec, rightPrec);
        return;
      }
      SqlWriter.Frame frame = writer.startFunCall("CONVERT");
      call.operand(1).unparse(writer, 0, 0);
      writer.sep(",");
      call.operand(0).unparse(writer, 0, 0);
      writer.sep(",");
      writer.print(style);
      writer.endFunCall(frame);
    }
  }

  /** A date in the digits and marks of {@code format}. */
  private static SqlNode toText(SqlNode value, String format, SqlParserPos at) {
    List<SqlNode> pieces = new ArrayList<>();
    for (int i = 0; i < format.length(); ) {
      int end = i;
      while (end < format.length() && format.charAt(end) == format.charAt(i)) {
        end++;
      }
      SqlNode piece =
          switch (format.charAt(i)) {
            case 'y' -> part(value, 1, 4, at);
            case 'm' -> part(value, 6, 2, at);
            case 'd' -> part(value, 9, 2, at);
            default -> SqlLiteral.createCharString(format.substring(i, end), at);
          };
      pieces.add(piece);
      i = end;
    }
    return joined(pieces, at);
  }

  /**
   * A text in the digits and marks of {@code format}, as a timestamp's own text: what follows the date is
   * kept, so that a time is read and anything else is no date.
   */
  private static SqlNode fromText(SqlNode value, String format, SqlParserPos at) {
    List<SqlNode> pieces = new ArrayList<>();
    pieces.add(piece(value, format.indexOf("yyyy") + 1, 4, at));
    pieces.add(SqlLiteral.createCharString("-", at));
    pieces.add(piece(value, format.indexOf("mm") + 1, 2, at));
    pieces.add(SqlLiteral.createCharString("-", at));
    pieces.add(piece(value, format.indexOf("dd") + 1, 2, at));
    pieces.add(
        SqlStdOperatorTable.SUBSTRING.createCall(at, SqlServerForms.copy(value), number(format.length() + 1, at)));
    return joined(pieces, at);
  }

  /**
   * A timestamp's text. ChalkQL's own leaves the noughts at a fraction's end out; SQL Server writes every
   * digit the type has, up to its seven, but in ISO 8601's form no fraction of nothing.
   */
  private static SqlNode timestamp(SqlNode value, int digits, String as, SqlParserPos at) {
    if (as.equals("second") || digits == 0) {
      SqlNode seconds = part(value, 1, 19, at);
      return as.equals("iso") ? withT(value, part(value, 12, 8, at), at) : seconds;
    }

    SqlNode wholeSecond =
        SqlStdOperatorTable.EQUALS.createCall(
            at, SqlStdOperatorTable.CHAR_LENGTH.createCall(at, text(value, at)), number(19, at));
    SqlNode point = either(wholeSecond, SqlLiteral.createCharString(".", at), SqlLiteral.createCharString("", at), at);
    SqlNode padded =
        joined(List.of(text(value, at), point, SqlLiteral.createCharString("0".repeat(SEVEN), at)), at);
    int written = 1 + Math.min(digits, SEVEN);
    return as.equals("fraction")
        ? piece(padded, 1, 19 + written, at)
        : either(
            SqlServerForms.copy(wholeSecond),
            withT(value, part(value, 12, 8, at), at),
            withT(value, piece(padded, 12, 8 + written, at), at),
            at);
  }

  private static SqlNode withT(SqlNode value, SqlNode time, SqlParserPos at) {
    return joined(List.of(part(value, 1, 10, at), SqlLiteral.createCharString("T", at), time), at);
  }

  private static SqlNode either(SqlNode when, SqlNode then, SqlNode otherwise, SqlParserPos at) {
    return new SqlCase(at, null, SqlNodeList.of(when), SqlNodeList.of(then), otherwise);
  }

  private static SqlNode joined(List<SqlNode> pieces, SqlParserPos at) {
    SqlNode joined = pieces.get(0);
    for (SqlNode piece : pieces.subList(1, pieces.size())) {
      joined = SqlStdOperatorTable.CONCAT.createCall(at, joined, piece);
    }
    return joined;
  }

  /** {@code length} characters of ChalkQL's text for {@code value}, which is ISO 8601's with a space before the time. */
  private static SqlNode part(SqlNode value, int from, int length, SqlParserPos at) {
    return piece(text(value, at), from, length, at);
  }

  private static SqlNode piece(SqlNode text, int from, int length, SqlParserPos at) {
    return SqlStdOperatorTable.SUBSTRING.createCall(at, SqlServerForms.copy(text), number(from, at), number(length, at));
  }

  private static SqlNode text(SqlNode value, SqlParserPos at) {
    return SqlStdOperatorTable.CAST.createCall(
        at,
        SqlServerForms.copy(value),
        new SqlDataTypeSpec(new SqlBasicTypeNameSpec(SqlTypeName.VARCHAR, at), at));
  }

  private static SqlLiteral number(int value, SqlParserPos at) {
    return SqlLiteral.createExactNumeric(Integer.toString(value), at);
  }
}
