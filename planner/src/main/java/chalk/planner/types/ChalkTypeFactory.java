package chalk.planner.types;

import java.util.List;
import org.apache.calcite.jdbc.JavaTypeFactoryImpl;
import org.apache.calcite.rel.type.RelDataType;
import org.apache.calcite.rel.type.RelDataTypeSystem;
import org.apache.calcite.sql.type.SqlTypeMappingRule;
import org.apache.calcite.sql.type.SqlTypeName;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * Calcite's type factory, except for the one type given to DECIMALs that no DECIMAL of 38 digits holds
 * every value of, where one of them is chosen: in a {@code CASE}, a {@code COALESCE}, a {@code GREATEST},
 * a {@code UNION} (D424). Calcite keeps the whole digits and drops places, so {@code
 * COALESCE(SUM(rate), SUM(price))} rounded a rate of 0.1234 to 0.12, and said nothing. The places are
 * kept here instead, and a value whose whole digits do not fit beside them is refused when it is met.
 */
public final class ChalkTypeFactory extends JavaTypeFactoryImpl {
  public ChalkTypeFactory(RelDataTypeSystem typeSystem) {
    super(typeSystem);
  }

  @Override
  public @Nullable RelDataType leastRestrictive(List<RelDataType> types, SqlTypeMappingRule rule) {
    RelDataType shared = super.leastRestrictive(types, rule);
    return shared == null || shared.getSqlTypeName() != SqlTypeName.DECIMAL
        ? shared
        : DecimalsApart.choice(this, shared, types);
  }
}
