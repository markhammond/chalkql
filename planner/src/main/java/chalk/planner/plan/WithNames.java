package chalk.planner.plan;

import java.util.List;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlIdentifier;
import org.apache.calcite.sql.SqlJoin;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlMatchRecognize;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlPivot;
import org.apache.calcite.sql.SqlSelect;
import org.apache.calcite.sql.SqlUnpivot;
import org.apache.calcite.sql.SqlWith;
import org.apache.calcite.sql.SqlWithItem;
import org.apache.calcite.sql.util.SqlBasicVisitor;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * A table named as {@code WITH} names it, in whatever case the statement writes it.
 *
 * <p>Every other name is matched without regard to case. Calcite matches a {@code WITH} name exactly, so
 * {@code WITH Dept AS (…) SELECT * FROM dept} read the catalog's table {@code dept}, or was refused where
 * there is none. Each use is given the spelling of the nearest {@code WITH} that names it. A list that has
 * two names differing only in case keeps the one spelled as the use is. A use in double quotes is matched
 * exactly, as every quoted name is ({@link QuotedNames}), and is left as it is.
 */
final class WithNames {
  private WithNames() {}

  /** Respells the names in {@code statement}, which is as the parser made it. */
  static void asDeclared(SqlNode statement, boolean exactQuotes) {
    statement.accept(new Respeller(null, exactQuotes));
  }

  /** A name a {@code WITH} gives, and those already in scope where it does. */
  private record Named(SqlWith with, String name, @Nullable Named before) {}

  private static final class Respeller extends SqlBasicVisitor<Void> {
    private final @Nullable Named scope;
    private final boolean exactQuotes;

    Respeller(@Nullable Named scope, boolean exactQuotes) {
      this.scope = scope;
      this.exactQuotes = exactQuotes;
    }

    @Override
    public @Nullable Void visit(SqlCall call) {
      if (call instanceof SqlWith with) {
        Named inside = scope;
        for (SqlNode node : with.withList) {
          SqlWithItem item = (SqlWithItem) node;
          Named itself = new Named(with, item.name.getSimple(), inside);
          item.query.accept(new Respeller(item.recursive.booleanValue() ? itself : inside, exactQuotes));
          inside = itself;
        }
        return with.body.accept(new Respeller(inside, exactQuotes));
      }
      if (scope != null) {
        if (call instanceof SqlSelect select) {
          table(select.getFrom());
        } else if (call.getKind() == SqlKind.EXPLICIT_TABLE) {
          table(call.operand(0));
        }
      }
      return super.visit(call);
    }

    /** Where a table is named, and nowhere else. */
    private void table(@Nullable SqlNode from) {
      if (from instanceof SqlIdentifier name) {
        if (name.isSimple()) {
          respell(name);
        }
      } else if (from instanceof SqlJoin join) {
        table(join.getLeft());
        table(join.getRight());
      } else if (from instanceof SqlPivot pivot) {
        table(pivot.query);
      } else if (from instanceof SqlUnpivot unpivot) {
        table(unpivot.query);
      } else if (from instanceof SqlMatchRecognize match) {
        table(match.getTableRef());
      } else if (from instanceof SqlCall call) {
        switch (call.getKind()) {
          case AS, TABLE_REF, TABLESAMPLE, SNAPSHOT, EXTEND, LATERAL -> table(call.operand(0));
          default -> {}
        }
      }
    }

    private void respell(SqlIdentifier name) {
      if (exactQuotes && QuotedNames.isQuoted(name, 0)) {
        return;
      }
      Named nearest = null;
      for (Named named = scope; named != null; named = named.before()) {
        if (nearest != null && nearest.with() != named.with()) {
          break;
        }
        if (named.name().equals(name.getSimple())) {
          return;
        }
        if (nearest == null && named.name().equalsIgnoreCase(name.getSimple())) {
          nearest = named;
        }
      }
      if (nearest != null) {
        name.setNames(List.of(nearest.name()), List.of(name.getParserPosition()));
      }
    }
  }
}
