package chalk.planner.plan;

import java.util.ArrayList;
import java.util.List;
import java.util.Locale;
import java.util.Set;
import java.util.TreeSet;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlCharStringLiteral;
import org.apache.calcite.sql.SqlDataTypeSpec;
import org.apache.calcite.sql.SqlDynamicParam;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlLiteral;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlOperator;
import org.apache.calcite.sql.SqlUtil;
import org.apache.calcite.sql.fun.SqlLibraryOperators;
import org.apache.calcite.sql.fun.SqlStdOperatorTable;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.util.SqlBasicVisitor;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * SQL Server's {@code LIKE} patterns, where {@code [JG]} is one of two characters, {@code [A-F]} one of
 * six, {@code [^A]} any but one, and {@code [%]} a percent sign. ChalkQL's patterns, and those of the
 * databases it sends one to, have no such sets: a bracket is a character there, and a pattern with one
 * finds other rows or none. So a pattern is written out as the patterns without sets that it stands for,
 * which every source answers alike, or it is refused. A bracket is never read as itself.
 *
 * <p>What a pattern holds has to be known for that. One that is written out is translated here. One made
 * of texts and parameters is left as it is: its texts are read here, and its parameters are named in the
 * plan ({@link #parameters}), so that a value holding a bracket is refused when it is bound. A pattern
 * that takes anything from a row is refused.
 */
final class SqlServerPatterns {
  /** The escape a translated pattern is written with, where it needs one and was given none. */
  private static final int ESCAPE = '!';

  /** How many patterns one may stand for: the letters and the digits, and as many again. */
  private static final int MOST = 64;

  /** The functions that make a text of the characters they are given and no others. */
  private static final Set<String> KEEP_CHARACTERS =
      Set.of(
          "||", "+", "CONCAT", "UPPER", "LOWER", "LTRIM", "RTRIM", "TRIM", "LEFT", "RIGHT", "SUBSTRING",
          "REPLACE", "COALESCE", "CAST", "CONVERT");

  private SqlServerPatterns() {}

  /**
   * Whether {@code call} is a {@code LIKE}, or an {@code ILIKE}. SQL Server has no such word, but one who
   * reads {@code [} as a set in the first would in the second.
   */
  static boolean isLike(SqlCall call) {
    return call.getOperator() == SqlStdOperatorTable.LIKE
        || call.getOperator() == SqlLibraryOperators.ILIKE
        || isNegated(call);
  }

  private static boolean isNegated(SqlCall like) {
    return like.getOperator() == SqlStdOperatorTable.NOT_LIKE || like.getOperator() == SqlLibraryOperators.NOT_ILIKE;
  }

  /**
   * {@code like} in ChalkQL's patterns, or itself where it is one already.
   *
   * @param written the pattern as the statement has it, before its functions were read
   */
  static SqlNode read(SqlCall like, SqlNode written) {
    SqlNode pattern = joined(written);
    if (pattern instanceof SqlCharStringLiteral text) {
      return translated(like, text);
    }

    checkPieces(pattern);
    return like;
  }

  /** The parameters {@code statement} makes its patterns of, in order, for the plan to name. */
  static List<Integer> parameters(SqlNode statement) {
    Set<Integer> found = new TreeSet<>();
    statement.accept(
        new SqlBasicVisitor<Void>() {
          @Override
          public @Nullable Void visit(SqlCall call) {
            if (isLike(call)) {
              call.operand(1)
                  .accept(
                      new SqlBasicVisitor<Void>() {
                        @Override
                        public @Nullable Void visit(SqlDynamicParam parameter) {
                          found.add(parameter.getIndex());
                          return null;
                        }
                      });
            }

            return super.visit(call);
          }
        });
    return List.copyOf(found);
  }

  /** Texts put together with {@code +}, as the one text they are. */
  private static SqlNode joined(SqlNode pattern) {
    if (!(pattern instanceof SqlCall call && isJoin(call))) {
      return pattern;
    }

    StringBuilder text = new StringBuilder();
    for (SqlNode piece : call.getOperandList()) {
      if (!(joined(piece) instanceof SqlCharStringLiteral literal)) {
        return pattern;
      }
      text.append(literal.getValueAs(String.class));
    }
    return SqlLiteral.createCharString(text.toString(), pattern.getParserPosition());
  }

  private static boolean isJoin(SqlCall call) {
    SqlOperator operator = call.getOperator();
    return operator == SqlStdOperatorTable.PLUS
        || operator == SqlStdOperatorTable.CONCAT
        || operator.getName().equalsIgnoreCase("CONCAT");
  }

  /** Refuses a pattern put together from pieces where one of them could hold a set nobody would see. */
  private static void checkPieces(SqlNode piece) {
    if (piece instanceof SqlCharStringLiteral text) {
      if (text.getValueAs(String.class).indexOf('[') >= 0) {
        throw SqlServerParser.refused(
            text.getParserPosition(),
            "a LIKE pattern with a set of characters, which [ begins, is read only where the whole pattern"
                + " is written out");
      }
      return;
    }

    if (piece instanceof SqlDynamicParam || piece instanceof SqlLiteral || piece instanceof SqlDataTypeSpec) {
      return;
    }

    if (piece instanceof SqlCall call
        && (KEEP_CHARACTERS.contains(call.getOperator().getName().toUpperCase(Locale.ROOT))
            || call.getOperator() == SqlLibraryOperators.MSSQL_CONVERT
            || call.getKind() == SqlKind.CAST
            || call.getKind() == SqlKind.SAFE_CAST)) {
      for (SqlNode operand : call.getOperandList()) {
        if (operand != null) {
          checkPieces(operand);
        }
      }
      return;
    }

    throw SqlServerParser.refused(
        piece.getParserPosition(),
        "a LIKE pattern is read where it is written out, or put together from texts and parameters: [ begins"
            + " a set of characters in one, and what a row or another function gives is not known in time");
  }

  /** One character of a pattern: a wildcard, or one of those listed, or any but those. */
  private record Piece(@Nullable String wildcard, List<Integer> characters, boolean not) {
    static Piece any(String wildcard) {
      return new Piece(wildcard, List.of(), false);
    }

    static Piece of(int character) {
      return new Piece(null, List.of(character), false);
    }
  }

  private static SqlNode translated(SqlCall like, SqlCharStringLiteral pattern) {
    String text = pattern.getValueAs(String.class);
    String escape = null;
    if (like.operandCount() > 2) {
      if (!(like.operand(2) instanceof SqlCharStringLiteral given)) {
        return like;
      }
      escape = given.getValueAs(String.class);
      if (LikePatterns.escapeDefect(escape) != null) {
        return like;
      }
    }

    if (text.indexOf('[') < 0) {
      // Nothing SQL Server reads otherwise: the pattern it is, and any mistake in it reported as ever.
      return like.operand(1) instanceof SqlCharStringLiteral ? like : withPattern(like, pattern, null);
    }

    SqlParserPos at = pattern.getParserPosition();
    List<Piece> pieces = pieces(text, escape == null ? -1 : escape.codePointAt(0), at);
    boolean escaped = pieces.stream().anyMatch(SqlServerPatterns::needsEscape);
    SqlLiteral mark = escaped ? SqlLiteral.createCharString(Character.toString(ESCAPE), at) : null;

    // A character a set leaves out is taken away again, which needs its place to be a certain one: so
    // many characters from the start, or so many from the end.
    int first = -1;
    int last = -1;
    for (int i = 0; i < pieces.size(); i++) {
      if ("%".equals(pieces.get(i).wildcard())) {
        first = first < 0 ? i : first;
        last = i;
      }
    }

    List<List<Piece>> wanted = List.of(List.of());
    List<List<Piece>> unwanted = new ArrayList<>();
    for (int i = 0; i < pieces.size(); i++) {
      Piece piece = pieces.get(i);
      if (piece.not() && first >= 0 && i > first && i < last) {
        throw SqlServerParser.refused(
            at, "a LIKE pattern is not read with [^ between two % signs: what it leaves out has no place there");
      }

      List<List<Piece>> next = new ArrayList<>();
      List<List<Piece>> left = new ArrayList<>();
      for (List<Piece> begun : wanted) {
        if (piece.not()) {
          next.add(with(begun, Piece.any("_")));
          for (int character : piece.characters()) {
            left.add(with(begun, Piece.of(character)));
          }
        } else if (piece.wildcard() != null) {
          next.add(with(begun, piece));
        } else {
          for (int character : piece.characters()) {
            next.add(with(begun, Piece.of(character)));
          }
        }
      }
      List<List<Piece>> stillLeft = new ArrayList<>();
      for (List<Piece> begun : unwanted) {
        if (piece.not() || piece.wildcard() != null) {
          stillLeft.add(with(begun, piece.not() ? Piece.any("_") : piece));
        } else {
          for (int character : piece.characters()) {
            stillLeft.add(with(begun, Piece.of(character)));
          }
        }
      }
      stillLeft.addAll(left);
      wanted = next;
      unwanted = stillLeft;
      if (wanted.size() + unwanted.size() > MOST) {
        throw SqlServerParser.refused(
            at,
            "a LIKE pattern is read with sets that stand for up to " + MOST + " patterns, and this one's stand"
                + " for more");
      }
    }

    SqlParserPos position = like.getParserPosition();
    SqlNode found = anyOf(like, wanted, mark, at);
    if (!unwanted.isEmpty()) {
      found =
          SqlStdOperatorTable.AND.createCall(
              position, found, SqlStdOperatorTable.NOT.createCall(position, anyOf(like, unwanted, mark, at)));
    }
    return isNegated(like)
        ? SqlStdOperatorTable.NOT.createCall(position, found)
        : found;
  }

  private static List<Piece> with(List<Piece> begun, Piece next) {
    List<Piece> longer = new ArrayList<>(begun);
    longer.add(next);
    return longer;
  }

  private static SqlNode anyOf(SqlCall like, List<List<Piece>> patterns, @Nullable SqlLiteral mark, SqlParserPos at) {
    boolean ignoresCase =
        like.getOperator() == SqlLibraryOperators.ILIKE || like.getOperator() == SqlLibraryOperators.NOT_ILIKE;
    SqlOperator plain = ignoresCase ? SqlLibraryOperators.ILIKE : SqlStdOperatorTable.LIKE;
    List<SqlNode> each = new ArrayList<>();
    for (List<Piece> pattern : patterns) {
      StringBuilder text = new StringBuilder();
      for (Piece piece : pattern) {
        if (piece.wildcard() != null) {
          text.append(piece.wildcard());
        } else {
          int character = piece.characters().get(0);
          if (mark != null && (character == '%' || character == '_' || character == ESCAPE)) {
            text.appendCodePoint(ESCAPE);
          }
          text.appendCodePoint(character);
        }
      }
      // Each has the value in it once more, as a node of its own: the validator keeps what it learns by node.
      SqlNode value = each.isEmpty() ? like.operand(0) : SqlServerForms.copy(like.operand(0));
      SqlLiteral literal = SqlLiteral.createCharString(text.toString(), at);
      each.add(
          mark == null
              ? plain.createCall(like.getParserPosition(), value, literal)
              : plain.createCall(like.getParserPosition(), value, literal, mark));
    }

    SqlNode any = each.get(0);
    for (SqlNode next : each.subList(1, each.size())) {
      any = SqlStdOperatorTable.OR.createCall(like.getParserPosition(), any, next);
    }
    return any;
  }

  private static boolean needsEscape(Piece piece) {
    return piece.characters().stream().anyMatch(character -> character == '%' || character == '_');
  }

  private static SqlNode withPattern(SqlCall like, SqlNode pattern, @Nullable SqlNode escape) {
    List<SqlNode> operands = new ArrayList<>(like.getOperandList());
    operands.set(1, pattern);
    if (escape != null) {
      operands.set(2, escape);
    }
    return like.getOperator().createCall(like.getParserPosition(), operands);
  }

  /** The pattern character by character, as SQL Server reads it. */
  private static List<Piece> pieces(String text, int escape, SqlParserPos at) {
    int[] characters = text.codePoints().toArray();
    List<Piece> pieces = new ArrayList<>();
    for (int i = 0; i < characters.length; i++) {
      int character = characters[i];
      if (character == escape) {
        if (++i == characters.length) {
          throw SqlServerParser.refused(at, "a LIKE pattern ends with its escape character");
        }
        // Whatever follows an escape is that character, a bracket among them.
        pieces.add(Piece.of(characters[i]));
      } else if (character == '%' || character == '_') {
        pieces.add(Piece.any(Character.toString(character)));
      } else if (character == '[') {
        int end = i + 1;
        while (end < characters.length && characters[end] != ']') {
          end++;
        }
        if (end == characters.length) {
          throw SqlServerParser.refused(
              at,
              "a LIKE pattern has a [ with no ] after it: [ begins a set of characters, and [[] is the"
                  + " character itself");
        }
        pieces.add(set(characters, i + 1, end, escape, at));
        i = end;
      } else {
        pieces.add(Piece.of(character));
      }
    }
    return pieces;
  }

  /** The set between two brackets. */
  private static Piece set(int[] characters, int from, int to, int escape, SqlParserPos at) {
    boolean not = from < to && characters[from] == '^';
    int start = not ? from + 1 : from;
    if (start == to) {
      throw SqlServerParser.refused(at, "a LIKE pattern has a set of no characters");
    }

    Set<Integer> found = new TreeSet<>();
    for (int i = start; i < to; i++) {
      if (characters[i] == escape) {
        throw SqlServerParser.refused(at, "a LIKE pattern has its escape character within a set of characters");
      }

      if (i + 1 < to && characters[i + 1] == '-') {
        if (i + 2 == to || characters[i + 2] == escape || characters[i + 2] < characters[i]) {
          throw SqlServerParser.refused(
              at, "a LIKE pattern has a range of characters that does not run from one to a later one");
        }
        if (characters[i + 2] - characters[i] >= MOST) {
          throw SqlServerParser.refused(
              at, "a LIKE pattern is read with ranges of up to " + MOST + " characters, and this one's is longer");
        }
        for (int character = characters[i]; character <= characters[i + 2]; character++) {
          found.add(character);
        }
        i += 2;
      } else {
        found.add(characters[i]);
      }
    }
    return new Piece(null, List.copyOf(found), not);
  }
}
