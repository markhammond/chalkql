package chalk.planner.types;

import java.util.List;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeFactory;
import org.apache.calcite.rex.RexBuilder;
import org.apache.calcite.rex.RexNode;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.sql.type.SqlTypeUtil;

/**
 * Two exact numbers that no DECIMAL of 38 digits holds every value of both of (F511), as {@code
 * DECIMAL(38, 0)} and {@code DECIMAL(38, 18)}, or a {@code SUM}'s {@code DECIMAL(38, 2)} and the {@code
 * 100.005} it is compared with.
 *
 * <p>A comparison needs no shared type: made in one it rounds a value first, and {@code 0.6} equalled
 * {@code 1}. Each side keeps its own and the executors compare the two exactly, as PostgreSQL and Oracle
 * do. DuckDB compares in the type with the most places, and raises an error for a value too large for it.
 *
 * <p>A value that is one of the two, as a {@code COALESCE} or a {@code UNION}'s column is, must have one
 * type. It keeps the places of both ({@link #choice}), so no value is ever rounded; one with more whole
 * digits than are left beside them is refused where it is met.
 */
public final class DecimalsApart {
  private DecimalsApart() {}

  /** Whether {@code a} and {@code b} are exact numbers, one of them a DECIMAL, that share no type. */
  public static boolean apart(RelDataType a, RelDataType b) {
    return !a.isStruct()
        && !b.isStruct()
        && SqlTypeUtil.isExactNumeric(a)
        && SqlTypeUtil.isExactNumeric(b)
        && (SqlTypeUtil.isDecimal(a) || SqlTypeUtil.isDecimal(b))
        && Math.max(whole(a), whole(b)) + Math.max(places(a), places(b))
            > ChalkTypeSystem.MAX_DECIMAL_PRECISION;
  }

  /** Whether any two of {@code types} are. */
  public static boolean anyApart(List<RelDataType> types) {
    for (int i = 0; i < types.size(); i++) {
      for (int j = i + 1; j < types.size(); j++) {
        if (apart(types.get(i), types.get(j))) {
          return true;
        }
      }
    }
    return false;
  }

  /** Whether every value of {@code value}'s type is one of {@code type}'s; both are exact numbers. */
  public static boolean holds(RelDataType type, RelDataType value) {
    return whole(value) <= whole(type) && places(value) <= places(type);
  }

  /**
   * The type of a value that is one of {@code types}, where {@code shared} is Calcite's: the same, unless
   * no DECIMAL holds every value of them all, and then one of 38 digits with the most places among them.
   */
  static RelDataType choice(
      RelDataTypeFactory factory, RelDataType shared, List<RelDataType> types) {
    int whole = 0;
    int places = 0;
    for (RelDataType type : types) {
      if (SqlTypeUtil.isExactNumeric(type)) {
        whole = Math.max(whole, whole(type));
        places = Math.max(places, places(type));
      }
    }
    return whole + places <= ChalkTypeSystem.MAX_DECIMAL_PRECISION
        ? shared
        : factory.createTypeWithNullability(
            factory.createSqlType(SqlTypeName.DECIMAL, ChalkTypeSystem.MAX_DECIMAL_PRECISION, places),
            shared.isNullable());
  }

  /**
   * The type two numbers that are {@link #apart} are join keys in: every whole digit of both, and the
   * places that are left. A value with more places than those equals nothing on the other side.
   */
  public static RelDataType keyType(RelDataTypeFactory factory, RelDataType a, RelDataType b) {
    int whole = Math.max(whole(a), whole(b));
    return factory.createSqlType(
        SqlTypeName.DECIMAL,
        ChalkTypeSystem.MAX_DECIMAL_PRECISION,
        ChalkTypeSystem.MAX_DECIMAL_PRECISION - whole);
  }

  /**
   * {@code value} as a join key of the {@code shared} type, which is NULL, and so matches nothing, where
   * that type cannot hold it: {@code CASE WHEN v = CAST(v AS s) THEN CAST(v AS s) END}. Only the side
   * with more places is ever cut; the other is itself. Two such keys are equal exactly where their values
   * are, so a join on them may hash, merge and look up as any other does.
   */
  public static RexNode key(RexBuilder rex, RexNode value, RelDataType shared) {
    RelDataTypeFactory types = rex.getTypeFactory();
    if (holds(shared, value.getType())) {
      return rex.ensureType(
          types.createTypeWithNullability(shared, value.getType().isNullable()), value, true);
    }
    RelDataType nullable = types.createTypeWithNullability(shared, true);
    RexNode cut = rex.makeCast(nullable, value);
    return rex.makeCall(
        nullable,
        SqlStdOperatorTable.CASE,
        List.of(rex.makeCall(SqlStdOperatorTable.EQUALS, value, cut), cut, rex.makeNullLiteral(nullable)));
  }

  private static int places(RelDataType type) {
    return type.getSqlTypeName() == SqlTypeName.DECIMAL ? type.getScale() : 0;
  }

  private static int whole(RelDataType type) {
    return type.getPrecision() - places(type);
  }
}
