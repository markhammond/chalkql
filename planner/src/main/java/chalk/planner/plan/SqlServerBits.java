package chalk.planner.plan;

import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.sql.SqlBasicCall;
import org.apache.calcite.sql.SqlBasicTypeNameSpec;
import org.apache.calcite.sql.SqlBinaryOperator;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlDataTypeSpec;
import org.apache.calcite.sql.SqlDynamicParam;
import org.apache.calcite.sql.SqlFunction;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlLiteral;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlNodeList;
import org.apache.calcite.sql.SqlNumericLiteral;
import org.apache.calcite.sql.SqlOperator;
import org.apache.calcite.sql.SqlPrefixOperator;
import org.apache.calcite.sql.fun.SqlCase;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.fun.SqlTrimFunction;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.sql.type.SqlTypeUtil;
import org.apache.calcite.sql.validate.SqlValidator;
import org.apache.calcite.sql.validate.SqlValidatorScope;

/**
 * SQL Server's {@code bit}, and its operators on bits. A {@code bit} is ChalkQL's {@code BOOLEAN}, and SQL Server's is a
 * number too: it is made from one and made into one, and {@code &}, {@code |}, {@code ^} and {@code ~} take it as
 * they take a whole number.
 *
 * <p>Which an operator is given depends on types a parser does not have. So each is settled by the validator, the
 * first time it asks for the call's type, and no one after it sees one of these.
 */
final class SqlServerBits {
  static final SqlOperator NOT =
      new SqlPrefixOperator("~", SqlKind.OTHER, 80, null, null, null) {
        @Override
        public RelDataType deriveType(SqlValidator validator, SqlValidatorScope scope, SqlCall call) {
          boolean bit = SqlTypeUtil.isBoolean(validator.deriveType(scope, call.operand(0)));
          return settled(bit ? SqlStdOperatorTable.NOT : ChalkOperatorTable.BITNOT, validator, scope, call);
        }
      };

  private static final SqlOperator AND = new Between("&", ChalkOperatorTable.BITAND);
  private static final SqlOperator OR = new Between("|", ChalkOperatorTable.BITOR);
  private static final SqlOperator XOR = new Between("^", ChalkOperatorTable.BITXOR);

  private SqlServerBits() {}

  /** The operator written {@code &}, {@code |} or {@code ^}. */
  static SqlOperator of(String written) {
    return switch (written) {
      case "&" -> AND;
      case "|" -> OR;
      case "^" -> XOR;
      default -> throw new IllegalArgumentException(written);
    };
  }

  /** Whether {@code operator} is one of these, which the validator is still to settle. */
  static boolean isUnsettled(SqlOperator operator) {
    return operator == NOT || operator instanceof Between;
  }

  /** Whether {@code number} is anything but 0, which is what a number is as a {@code bit}. */
  static SqlNode set(SqlNode number, SqlParserPos at) {
    return number instanceof SqlNumericLiteral written
        ? SqlLiteral.createBoolean(written.bigDecimalValue().signum() != 0, at)
        : SqlStdOperatorTable.NOT_EQUALS.createCall(at, number, SqlLiteral.createExactNumeric("0", at));
  }

  /** {@code text} as a {@code bit}: 1 and 0 are read besides the words that {@code cast} reads. */
  static SqlNode read(SqlNode text, SqlOperator cast, SqlNode type, SqlParserPos at) {
    return new SqlCase(
        at,
        null,
        SqlNodeList.of(is(text, "1", at), is(text, "0", at)),
        SqlNodeList.of(SqlLiteral.createBoolean(true, at), SqlLiteral.createBoolean(false, at)),
        cast.createCall(at, SqlServerForms.copy(text), type));
  }

  private static SqlNode is(SqlNode text, String digit, SqlParserPos at) {
    SqlNode trimmed =
        SqlStdOperatorTable.TRIM.createCall(
            at,
            SqlLiteral.createSymbol(SqlTrimFunction.Flag.BOTH, at),
            SqlLiteral.createCharString(" ", at),
            SqlServerForms.copy(text));
    return SqlStdOperatorTable.EQUALS.createCall(at, trimmed, SqlLiteral.createCharString(digit, at));
  }

  /** {@code bit} as the number SQL Server has it as. */
  static SqlNode number(SqlNode bit, SqlParserPos at) {
    return either(bit, SqlLiteral.createExactNumeric("1", at), SqlLiteral.createExactNumeric("0", at), at);
  }

  /** {@code bit} as the text SQL Server writes it as. */
  static SqlNode text(SqlNode bit, SqlParserPos at) {
    return either(bit, SqlLiteral.createCharString("1", at), SqlLiteral.createCharString("0", at), at);
  }

  private static SqlNode either(SqlNode bit, SqlNode on, SqlNode off, SqlParserPos at) {
    return new SqlCase(
        at,
        null,
        SqlNodeList.of(bit, SqlStdOperatorTable.NOT.createCall(at, SqlServerForms.copy(bit))),
        SqlNodeList.of(on, off),
        SqlLiteral.createNull(at));
  }

  private static RelDataType settled(SqlOperator operator, SqlValidator validator, SqlValidatorScope scope, SqlCall call) {
    ((SqlBasicCall) call).setOperator(operator);
    return operator.deriveType(validator, scope, call);
  }

  /** An operator between two values. */
  private static final class Between extends SqlBinaryOperator {
    private final SqlFunction numbers;

    Between(String written, SqlFunction numbers) {
      super(written, SqlKind.OTHER, 40, true, null, null, null);
      this.numbers = numbers;
    }

    @Override
    public RelDataType deriveType(SqlValidator validator, SqlValidatorScope scope, SqlCall call) {
      SqlParserPos at = call.getParserPosition();
      SqlNode left = call.operand(0);
      SqlNode right = call.operand(1);
      boolean first = SqlTypeUtil.isBoolean(validator.deriveType(scope, left));
      boolean second = SqlTypeUtil.isBoolean(validator.deriveType(scope, right));
      if (!(first ? second || right instanceof SqlDynamicParam : second && left instanceof SqlDynamicParam)) {
        // Beside a number a bit is one too.
        if (first) {
          call.setOperand(0, number(left, at));
        }
        if (second) {
          call.setOperand(1, number(right, at));
        }
        return settled(numbers, validator, scope, call);
      }
      if (this == XOR) {
        return settled(SqlStdOperatorTable.NOT_EQUALS, validator, scope, call);
      }

      // SQL Server's is NULL where either is, and ChalkQL's AND and OR are not where the other decides.
      SqlNode missing =
          SqlStdOperatorTable.OR.createCall(
              at,
              SqlStdOperatorTable.IS_NULL.createCall(at, SqlServerForms.copy(left)),
              SqlStdOperatorTable.IS_NULL.createCall(at, SqlServerForms.copy(right)));
      SqlNode both = (this == AND ? SqlStdOperatorTable.AND : SqlStdOperatorTable.OR).createCall(at, left, right);
      call.setOperand(
          0, new SqlCase(at, null, SqlNodeList.of(missing), SqlNodeList.of(SqlLiteral.createNull(at)), both));
      call.setOperand(1, new SqlDataTypeSpec(new SqlBasicTypeNameSpec(SqlTypeName.BOOLEAN, at), at));
      return settled(SqlStdOperatorTable.CAST, validator, scope, call);
    }
  }
}
