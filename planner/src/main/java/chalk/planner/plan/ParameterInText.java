package chalk.planner.plan;

import java.util.HashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlDynamicParam;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.sql.util.SqlBasicVisitor;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * A parameter passed to a text function takes the type the function takes there (F451): text, or a
 * whole number where the function counts characters. In {@code UPPER(?)}, {@code code LIKE ? || '%'}
 * and {@code SUBSTRING(code FROM ?)} nothing beside the parameter says what it is, and Calcite, which
 * looks only beside it, refused it as an illegal use.
 *
 * <p>Read from the statement before anything is validated, since what a function takes depends on
 * nothing else, and the call around it may ask for its type first. A declared type (D337) comes before
 * this one. A function over numbers says nothing: {@code ABS(?)} may be of an integer, a decimal or a
 * double, so there the parameter still needs a {@code CAST}.
 */
final class ParameterInText {
  private final Map<Integer, RelDataType> types = new HashMap<>();
  private final RelDataType text;
  private final RelDataType count;

  ParameterInText(RelDataTypeFactory factory) {
    text = factory.createTypeWithNullability(factory.createSqlType(SqlTypeName.VARCHAR), true);
    count = factory.createTypeWithNullability(factory.createSqlType(SqlTypeName.INTEGER), true);
  }

  /** The type this rule gave {@code node}, a parameter, or null. */
  @Nullable RelDataType typeOf(SqlNode node) {
    return node instanceof SqlDynamicParam parameter ? types.get(parameter.getIndex()) : null;
  }

  /** Types every parameter of {@code statement} that is an operand of a text function. */
  void read(SqlNode statement) {
    statement.accept(
        new SqlBasicVisitor<Void>() {
          @Override
          public Void visit(SqlCall call) {
            read(call);
            return super.visit(call);
          }
        });
  }

  private void read(SqlCall call) {
    List<SqlNode> operands = call.getOperandList();
    switch (call.getOperator().getName().toUpperCase(Locale.ROOT)) {
      case "||", "CONCAT", "UPPER", "LOWER", "LTRIM", "RTRIM", "REPLACE", "CHAR_LENGTH",
          "CHARACTER_LENGTH", "STARTS_WITH", "ENDS_WITH", "TRIM", "INITCAP" ->
          take(operands, text);
      case "SUBSTRING" -> {
        take(operands.subList(0, 1), text);
        take(operands.subList(1, operands.size()), count);
      }
      case "POSITION" -> {
        take(operands.subList(0, 2), text);
        take(operands.subList(2, operands.size()), count);
      }
      // A parameter beside anything else takes that's type, as beside any comparison.
      case "LIKE", "NOT LIKE", "ILIKE", "NOT ILIKE" -> {
        if (operands.get(0) instanceof SqlDynamicParam && operands.get(1) instanceof SqlDynamicParam) {
          take(operands.subList(0, 2), text);
        }
      }
      // How far to move a date, and how many digits to keep, are counts too (F500).
      case "TIMESTAMPADD", "ROUND", "TRUNCATE" -> {
        if (operands.size() > 1) {
          take(operands.subList(1, 2), count);
        }
      }
      default -> {}
    }
  }

  private void take(List<SqlNode> operands, RelDataType type) {
    for (SqlNode operand : operands) {
      if (operand instanceof SqlDynamicParam parameter) {
        types.put(parameter.getIndex(), type);
      }
    }
  }
}
