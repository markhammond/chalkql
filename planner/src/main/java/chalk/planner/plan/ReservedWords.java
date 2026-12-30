package chalk.planner.plan;

import chalk.planner.ErrorCode;
import chalk.planner.UnsupportedFeatureException;
import java.util.ArrayList;
import java.util.List;
import java.util.Locale;
import java.util.Set;
import java.util.TreeSet;
import java.util.function.Function;
import java.util.regex.Matcher;
import java.util.regex.Pattern;
import org.apache.calcite.avatica.util.Quoting;
import org.apache.calcite.sql.SqlBasicCall;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlCharStringLiteral;
import org.apache.calcite.sql.SqlIdentifier;
import org.apache.calcite.sql.SqlIntervalQualifier;
import org.apache.calcite.sql.SqlJoin;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlOrderBy;
import org.apache.calcite.sql.SqlSelect;
import org.apache.calcite.sql.SqlSyntax;
import org.apache.calcite.sql.SqlWith;
import org.apache.calcite.sql.fun.SqlLibraryOperators;
import org.apache.calcite.sql.parser.SqlAbstractParserImpl;
import org.apache.calcite.sql.parser.SqlParseException;
import org.apache.calcite.sql.parser.SqlParser;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.util.SqlBasicVisitor;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * Names that SQL reserves, used by a host as names. A host's schema comes from types and databases
 * it does not control, so a reserved word such as {@code Open}, {@code At} or {@code national} is
 * taken as the name it is wherever that is unambiguous, and the host never renames anything:
 *
 * <ul>
 *   <li>A parse that stops at a reserved word naming a schema, table or column is given the word
 *       quoted, in the catalog's spelling, and parsed again. Text that parses today is never
 *       touched, so nothing that runs changes meaning.
 *   <li>One written straight after {@code AS} is the name being given, as in {@code SELECT total AS
 *       value}, and is quoted as written. It is then that name wherever the statement uses it, as in
 *       {@code ORDER BY value}. {@code BLOB} is a type there too, as in {@code CAST(x AS BLOB)}: SQL
 *       reserves the word, and it is a type of ChalkQL's own rather than one the parser knows.
 *   <li>A reserved word that names nothing is refused saying so and how to quote it, ahead of the
 *       parser's own message, whose list of expected tokens is cut short.
 *   <li>A word SQL reads as a function without parentheses, such as {@code USER} or {@code
 *       CURRENT_DATE}, parses wherever it is written, so it never reaches a column of that name.
 *       Where such a column is in scope, or a name given after {@code AS} could be meant, the text
 *       is refused as ambiguous rather than read either way.
 *   <li>A unit of time, such as {@code DAY} or {@code MONTH}, is a name in {@code DATE_TRUNC('month',
 *       day)}, whose unit is the text before it (F506). The parser takes the word for the unit of
 *       BigQuery's {@code DATE_TRUNC(x, DAY)}, and Calcite does the same to one in quotes.
 * </ul>
 */
public final class ReservedWords {

  /** The words SQL reads as a call without parentheses, which parse whatever the scope holds. */
  private static final Set<String> NILADIC =
      Set.of(
          "USER",
          "CURRENT_USER",
          "SESSION_USER",
          "SYSTEM_USER",
          "CURRENT_ROLE",
          "CURRENT_PATH",
          "CURRENT_CATALOG",
          "CURRENT_SCHEMA",
          "CURRENT_DEFAULT_TRANSFORM_GROUP",
          "CURRENT_DATE",
          "CURRENT_TIME",
          "CURRENT_TIMESTAMP",
          "LOCALTIME",
          "LOCALTIMESTAMP");

  /** At most this many names are quoted in one text: each is one parse more. */
  private static final int MAX_QUOTED = 64;

  /** How many of the parser's expected tokens a message keeps. */
  private static final int EXPECTED_SHOWN = 8;

  private static final String EXPECTING = "Was expecting one of:";

  private static final Pattern ENCOUNTERED =
      Pattern.compile("Encountered \"((?:[^\"\\\\]++|\\\\.)*+)\"");

  /** What a query begins with: after {@code AS}, one that lacks its parentheses, and not a name. */
  private static final Set<String> QUERY = Set.of("SELECT", "VALUES", "WITH");

  /** A text in quotes, a comment, or a name in quotes, whose apostrophe starts no text. */
  private static final Pattern NOT_CODE =
      Pattern.compile("'[^']*'|\"[^\"]*\"|--[^\\n]*|/\\*.*?\\*/", Pattern.DOTALL);

  /** The same where a name in quotes stands between brackets, as in SQL Server's SQL. */
  private static final Pattern NOT_CODE_IN_BRACKETS =
      Pattern.compile("\\[(?:[^\\]]|\\]\\])*\\]|" + NOT_CODE.pattern(), Pattern.DOTALL);

  private static final Pattern WORD = Pattern.compile("[A-Za-z_][A-Za-z0-9_]*");

  /** Text that ends in the word {@code AS}, but for spaces. */
  private static final Pattern AFTER_AS =
      Pattern.compile("(?<![A-Za-z0-9_$])AS\\s+$", Pattern.CASE_INSENSITIVE);

  /** Text that ends in the word after {@code DATE_TRUNC('month', }, which the parser takes for a unit. */
  private static final Pattern AFTER_UNIT =
      Pattern.compile(
          "(?<![A-Za-z0-9_$])DATE_TRUNC\\s*\\(\\s*'[^']*'\\s*,\\s*([A-Za-z_]+)\\s*$", Pattern.CASE_INSENSITIVE);

  /** The rest of {@code 1_000}, from the digit before its underscore. */
  private static final Pattern DIGITS_AFTER_ONE = Pattern.compile("[0-9]_[0-9]");

  private static final Pattern NEAR_KEYWORD = Pattern.compile("near the keyword '[A-Za-z_]+'");

  private ReservedWords() {}

  /** One parse of a text. */
  @FunctionalInterface
  public interface Parse<T extends SqlNode> {
    T parse(String text) throws SqlParseException;
  }

  /**
   * What a parse gave, and the text it gave it for: the host's, with any reserved name quoted.
   *
   * @param labels the reserved words the text gives as names after {@code AS}, as it writes them
   */
  public record Parsed<T extends SqlNode>(T node, String text, Set<String> labels) {}

  /** A word of the text, at {@code [start, end)}. */
  private record Word(String text, int start, int end) {}

  /**
   * Parses {@code text}, quoting each reserved word the parse stops at that {@code names} knows.
   *
   * @param names a name's spelling in the catalog, matched without regard to case, or null where
   *     the catalog has no such name
   * @throws SqlParseException where the text does not parse for any other reason: with the reserved
   *     word it stopped at named, if any, and the expected tokens cut short
   */
  public static <T extends SqlNode> Parsed<T> parse(
      String text, SqlParser.Config config, Function<String, @Nullable String> names, Parse<T> parse)
      throws SqlParseException {
    String current = text;
    Set<String> labels = new TreeSet<>(String.CASE_INSENSITIVE_ORDER);
    List<Integer> added = new ArrayList<>();
    for (int quoted = 0; ; quoted++) {
      try {
        T node = parse.parse(current);
        markAdded(node, current, added);
        readUnitsFirst(node, current);
        WithNames.asDeclared(node, config.quoting() != Quoting.BRACKET);
        if (config.quoting() != Quoting.BRACKET) {
          refuseSplitNumbers(node, current);
        }
        return new Parsed<>(node, current, labels);
      } catch (SqlParseException e) {
        List<Word> reserved = reservedNear(current, e, config);
        if (reserved.isEmpty()) {
          reserved = afterUnit(current, e);
        }
        Requoted next = quoted < MAX_QUOTED ? quoteNamed(current, reserved, names, labels, config.quoting()) : null;
        if (next == null) {
          throw explained(e, reserved.isEmpty() ? null : reserved.get(0).text(), config.quoting());
        }
        int longer = next.text().length() - current.length();
        added.replaceAll(at -> at > next.at() ? at + longer : at);
        added.add(next.at());
        current = next.text();
      }
    }
  }

  /** A text with one more name quoted, which starts at {@code at}. */
  private record Requoted(String text, int at) {}

  /** Where a name is that is quoted here and not by the host, so its case is not the host's choice. */
  static final class Added extends SqlParserPos {
    private static final long serialVersionUID = 1L;

    private Added(SqlParserPos pos) {
      super(pos.getLineNum(), pos.getColumnNum(), pos.getEndLineNum(), pos.getEndColumnNum());
    }

    @Override
    public boolean isQuoted() {
      return true;
    }
  }

  private static void markAdded(SqlNode node, String text, List<Integer> added) {
    if (added.isEmpty()) {
      return;
    }
    node.accept(
        new SqlBasicVisitor<Void>() {
          @Override
          public Void visit(SqlIdentifier id) {
            List<SqlParserPos> positions = new ArrayList<>();
            boolean any = false;
            for (int i = 0; i < id.names.size(); i++) {
              SqlParserPos pos = id.getComponentParserPosition(i);
              boolean ours =
                  pos.isQuoted() && added.contains(offset(text, pos.getLineNum(), pos.getColumnNum()));
              positions.add(ours ? new Added(pos) : pos);
              any |= ours;
            }
            if (any) {
              id.setNames(id.names, positions);
            }
            return null;
          }
        });
  }

  /**
   * Refuses {@code SELECT 1_000}, which the parser reads as 1 in a column named {@code _000}. Newer
   * databases read a thousand. SQL Server does read it so, and its SQL is left alone.
   */
  private static void refuseSplitNumbers(SqlNode node, String text) {
    node.accept(
        new SqlBasicVisitor<Void>() {
          @Override
          public Void visit(SqlCall call) {
            if (call.getKind() == SqlKind.AS && call.operand(1) instanceof SqlIdentifier label) {
              SqlParserPos pos = label.getParserPosition();
              int at = offset(text, pos.getLineNum(), pos.getColumnNum());
              if (at > 0 && DIGITS_AFTER_ONE.matcher(text).region(at - 1, text.length()).lookingAt()) {
                throw new UnsupportedFeatureException(
                    ErrorCode.UNSUPPORTED_SQL,
                    "A number with an underscore in it (at line "
                        + pos.getLineNum() + ", column " + pos.getColumnNum() + ")",
                    "Write its digits together, 1000 for 1_000. A label is written after a space or AS.");
              }
            }
            return super.visit(call);
          }
        });
  }

  /**
   * Makes each {@code DATE_TRUNC} whose unit comes first, as a text, ChalkQL's own rather than
   * BigQuery's, and what follows the unit a name where the parser took it for a unit.
   */
  private static void readUnitsFirst(SqlNode node, String text) {
    node.accept(
        new SqlBasicVisitor<Void>() {
          @Override
          public Void visit(SqlCall call) {
            if (call.getOperator() == SqlLibraryOperators.DATE_TRUNC
                && call.operandCount() == 2
                && call.operand(0) instanceof SqlCharStringLiteral) {
              if (call.operand(1) instanceof SqlIntervalQualifier unit && unit.timeFrameName == null) {
                SqlParserPos pos = unit.getParserPosition();
                String name = unit.timeUnitRange.name();
                int at = offset(text, pos.getLineNum(), pos.getColumnNum());
                if (text.regionMatches(true, at, name, 0, name.length())) {
                  name = text.substring(at, at + name.length()); // as the host spells it
                }
                call.setOperand(1, new SqlIdentifier(name, pos));
              }
              ((SqlBasicCall) call).setOperator(ChalkOperatorTable.DATE_TRUNC);
            }
            return super.visit(call);
          }
        });
  }

  /**
   * The word the parser took for a unit, where the parse stopped straight after it: {@code day} in
   * {@code DATE_TRUNC('month', day + INTERVAL '1' DAY)}, which stops at the {@code +}.
   */
  private static List<Word> afterUnit(String text, SqlParseException e) {
    SqlParserPos pos = e.getPos();
    int at = pos == null ? -1 : offset(text, pos.getLineNum(), pos.getColumnNum());
    if (at < 0 || at > text.length()) {
      return List.of();
    }
    Matcher unit = AFTER_UNIT.matcher(text).region(0, at);
    return unit.find() ? List.of(new Word(unit.group(1), unit.start(1), unit.end(1))) : List.of();
  }

  /**
   * The text with the first of these words that is a name quoted, or null where none is: one given
   * after {@code AS}, which joins {@code labels}, one the catalog names, or one of the labels.
   */
  private static @Nullable Requoted quoteNamed(
      String text,
      List<Word> reserved,
      Function<String, @Nullable String> names,
      Set<String> labels,
      Quoting quoting) {
    for (Word word : reserved) {
      String spelling;
      if (AFTER_AS.matcher(text).region(0, word.start()).find()) {
        spelling = given(text, word.text(), quoting);
      } else {
        spelling = names.apply(word.text());
        if (spelling == null) {
          spelling = given(text, word.text(), quoting);
        }
      }
      if (word.text().equals(spelling)) {
        labels.add(spelling);
      }
      if (spelling != null) {
        return new Requoted(
            text.substring(0, word.start()) + quote(spelling, quoting) + text.substring(word.end()),
            word.start());
      }
    }
    return null;
  }

  /** The word itself where the text gives it as a name after an {@code AS}, or null. */
  private static @Nullable String given(String text, String word, Quoting quoting) {
    boolean brackets = quoting == Quoting.BRACKET;
    String code =
        (brackets ? NOT_CODE_IN_BRACKETS : NOT_CODE)
            .matcher(text)
            .replaceAll(
                skipped ->
                    skipped.group().startsWith(brackets ? "[" : "\"")
                        ? Matcher.quoteReplacement(skipped.group())
                        : " ".repeat(skipped.group().length()));
    return !QUERY.contains(word.toUpperCase(Locale.ROOT))
            && Pattern.compile("(?<![A-Za-z0-9_$])AS\\s+" + (brackets ? "\\[" : "\"") + "?" + word + "(?![A-Za-z0-9_$])", Pattern.CASE_INSENSITIVE)
                .matcher(code)
                .find()
        ? word
        : null;
  }

  /**
   * Refuses a text in which a word SQL reads as a call without parentheses also names a column in
   * scope: the parse took the call, so the column would never be read.
   *
   * @param columns a column's spelling in scope, matched without regard to case, or null
   * @return the refusal, or null where there is none
   */
  public static @Nullable String ambiguity(SqlNode node, Function<String, @Nullable String> columns) {
    return ambiguity(node, columns, Quoting.DOUBLE_QUOTE);
  }

  /** The same, for a text whose names are quoted as {@code quoting} has it, which the refusal says. */
  public static @Nullable String ambiguity(
      SqlNode node, Function<String, @Nullable String> columns, Quoting quoting) {
    String[] found = new String[1];
    node.accept(
        new SqlBasicVisitor<Void>() {
          @Override
          public Void visit(SqlIdentifier id) {
            // Calcite reads an unquoted one-part name such as `user` as the function before it
            // tries the scope's columns, so the column of that name is never what it reads.
            if (found[0] == null && id.names.size() == 1 && !id.isComponentQuoted(0)) {
              found[0] = refusal(id.names.get(0), id.getParserPosition(), columns, quoting);
            }
            return null;
          }

          @Override
          public Void visit(SqlCall call) {
            if (call.getKind() == SqlKind.AS) {
              // What follows AS gives a name, and does not read one.
              return found[0] == null ? call.operand(0).accept(this) : null;
            }
            if (found[0] == null
                && call.getOperator().getSyntax() == SqlSyntax.FUNCTION_ID
                && call.operandCount() == 0) {
              found[0] = refusal(call.getOperator().getName(), call.getParserPosition(), columns, quoting);
            }
            return found[0] == null ? super.visit(call) : null;
          }
        });
    return found[0];
  }

  /**
   * Refuses a text that gives a word SQL reads as a call without parentheses as a name after {@code
   * AS}, and then writes it unquoted where the name could be meant: {@code SELECT day AS current_date
   * … ORDER BY current_date} would be ordered by today's date, and so not at all.
   *
   * <p>A name is in scope where SQL has it so. {@code SELECT CURRENT_DATE - 1 AS current_date} calls
   * the function, as a list does not see the names it gives, and a name given to the function itself
   * is the same thing read either way.
   *
   * @return the refusal, or null where there is none
   */
  public static @Nullable String ambiguousLabel(SqlNode node, Set<String> labels) {
    return ambiguousLabel(node, labels, Quoting.DOUBLE_QUOTE);
  }

  /** The same, for a text whose names are quoted as {@code quoting} has it, which the refusal says. */
  public static @Nullable String ambiguousLabel(
      SqlNode node, Set<String> labels, Quoting quoting) {
    for (String label : labels) {
      if (NILADIC.contains(label.toUpperCase(Locale.ROOT))) {
        LabelUses uses = new LabelUses(label, quoting);
        node.accept(uses);
        if (uses.refusal != null) {
          return uses.refusal;
        }
      }
    }
    return null;
  }

  /** Finds a word that SQL reads as a function where a name given after {@code AS} is in scope. */
  private static final class LabelUses extends SqlBasicVisitor<Void> {
    private final String label;
    private final Quoting quoting;
    private boolean inScope;
    private @Nullable String refusal;

    LabelUses(String label, Quoting quoting) {
      this.label = label;
      this.quoting = quoting;
    }

    @Override
    public Void visit(SqlIdentifier id) {
      if (inScope && refusal == null && isFunction(id)) {
        refusal = refusal(label, id.getParserPosition(), "a name given after AS", "name", quoting);
      }
      return null;
    }

    @Override
    public Void visit(SqlCall call) {
      if (isFunction(call)) {
        if (inScope && refusal == null) {
          refusal = refusal(label, call.getParserPosition(), "a name given after AS", "name", quoting);
        }
        return null;
      }
      if (call.getKind() == SqlKind.AS) {
        return call.operand(0).accept(this);
      }
      if (call instanceof SqlSelect select) {
        visit(inScope, select.getFrom());
        boolean from = inScope || gives(select.getFrom());
        visit(from, select.getSelectList(), select.getWhere());
        visit(
            from || gives(select.getSelectList()),
            select.getGroup(),
            select.getHaving(),
            select.getWindowList(),
            select.getQualify(),
            select.getOrderList());
        return null;
      }
      if (call instanceof SqlOrderBy order) {
        visit(inScope, order.query);
        visit(inScope || gives(order.query), order.orderList);
        return null;
      }
      if (call instanceof SqlJoin join) {
        visit(inScope, join.getLeft(), join.getRight());
        visit(inScope || gives(join.getLeft()) || gives(join.getRight()), join.getCondition());
        return null;
      }
      if (call instanceof SqlWith with) {
        visit(inScope || gives(with.withList), with.withList, with.body);
        return null;
      }
      return super.visit(call);
    }

    private void visit(boolean scope, @Nullable SqlNode... nodes) {
      boolean outer = inScope;
      inScope = scope;
      for (SqlNode node : nodes) {
        if (node != null) {
          node.accept(this);
        }
      }
      inScope = outer;
    }

    /** Whether anything in {@code node} is given the name, but the function of that name. */
    private boolean gives(@Nullable SqlNode node) {
      if (node == null) {
        return false;
      }
      boolean[] given = new boolean[1];
      node.accept(
          new SqlBasicVisitor<Void>() {
            @Override
            public Void visit(SqlCall call) {
              given[0] |=
                  call.getKind() == SqlKind.AS
                      && call.operand(1) instanceof SqlIdentifier name
                      && name.isSimple()
                      && name.getSimple().equalsIgnoreCase(label)
                      && !isFunction(call.operand(0));
              return super.visit(call);
            }
          });
      return given[0];
    }

    /** Whether this is the function, which the parse may have left as an unquoted name. */
    private boolean isFunction(SqlNode node) {
      return node instanceof SqlIdentifier id
          ? id.names.size() == 1
              && !id.isComponentQuoted(0)
              && id.names.get(0).equalsIgnoreCase(label)
          : node instanceof SqlCall call
              && call.getOperator().getSyntax() == SqlSyntax.FUNCTION_ID
              && call.operandCount() == 0
              && call.getOperator().getName().equalsIgnoreCase(label);
    }
  }

  private static @Nullable String refusal(
      String word, SqlParserPos pos, Function<String, @Nullable String> columns, Quoting quoting) {
    String column = NILADIC.contains(word.toUpperCase(Locale.ROOT)) ? columns.apply(word) : null;
    return column == null ? null : refusal(column, pos, "a column here", "column", quoting);
  }

  private static String refusal(
      String column, SqlParserPos pos, String what, String read, Quoting quoting) {
    String function = column.toUpperCase(Locale.ROOT);
    return "'"
        + column
        + "' at line "
        + pos.getLineNum()
        + ", column "
        + pos.getColumnNum()
        + " is "
        + what
        + " and also SQL's "
        + function
        + ", which is read as the function wherever it is written unquoted: quote it as "
        + quote(column, quoting)
        + " to read the "
        + read;
  }

  /** The parser's message for {@code e}, naming the reserved word it stopped at, expected tokens cut short. */
  public static SqlParseException explained(SqlParseException e, @Nullable String reserved) {
    return explained(e, reserved, Quoting.DOUBLE_QUOTE);
  }

  private static SqlParseException explained(
      SqlParseException e, @Nullable String reserved, Quoting quoting) {
    String message = shortened(e.getMessage() == null ? "" : e.getMessage());
    if (reserved != null) {
      message =
          "'" + reserved + "' is a reserved word: to use it as a name, quote it as "
              + quote(reserved, quoting) + ". " + message;
    }
    return new SqlParseException(
        message, e.getPos(), e.getExpectedTokenSequences(), e.getTokenImages(), e.getCause());
  }

  /** {@code name} as a quoted identifier. */
  public static String quote(String name) {
    return quote(name, Quoting.DOUBLE_QUOTE);
  }

  /** The same, between the quotes a text's own dialect reads: brackets, in SQL Server's. */
  private static String quote(String name, Quoting quoting) {
    return quoting == Quoting.BRACKET
        ? "[" + name.replace("]", "]]") + "]"
        : "\"" + name.replace("\"", "\"\"") + "\"";
  }

  /**
   * The reserved word the parse stopped at, if it stopped at one: the word it says it encountered,
   * or, where it says only that the syntax is wrong near a keyword, the word after that keyword,
   * past any opening parenthesis, as with {@code Open} in {@code x AND (Open)}. A {@code BLOB} after
   * {@code AS} is itself that keyword.
   */
  private static List<Word> reservedNear(String text, SqlParseException e, SqlParser.Config config) {
    SqlParserPos pos = e.getPos();
    String message = e.getMessage() == null ? "" : e.getMessage();
    if (pos == null || pos.getLineNum() < 1 || pos.getColumnNum() < 1) {
      return List.of();
    }
    int at = offset(text, pos.getLineNum(), pos.getColumnNum());
    if (at < 0 || at >= text.length()) {
      return List.of();
    }

    List<Word> near = new ArrayList<>();
    Matcher encountered = ENCOUNTERED.matcher(message);
    if (encountered.find()) {
      // The parser may show more than the word it stopped at, as in "year DESC" and ". year".
      Matcher words = WORD.matcher(encountered.group(1));
      while (words.find()) {
        Word word = find(text, words.group(), near.isEmpty() ? at : near.get(near.size() - 1).end());
        if (word == null) {
          break;
        }
        near.add(word);
      }
    } else if (NEAR_KEYWORD.matcher(message).find()) {
      Word keyword = wordAt(text, at);
      if (keyword != null
          && keyword.text().equalsIgnoreCase("BLOB")
          && AFTER_AS.matcher(text).region(0, keyword.start()).find()) {
        return List.of(keyword);
      }
      int next = keyword == null ? at : keyword.end();
      while (next < text.length()
          && (Character.isWhitespace(text.charAt(next)) || text.charAt(next) == '(')) {
        next++;
      }
      Word word = next < text.length() ? wordAt(text, next) : null;
      if (word != null) {
        near.add(word);
      }
    }

    SqlAbstractParserImpl.Metadata metadata =
        config.parserFactory().getParser(new java.io.StringReader("")).getMetadata();
    near.removeIf(word -> !metadata.isReservedWord(word.text().toUpperCase(Locale.ROOT)));
    return near;
  }

  /** {@code word} as a whole word at or after {@code from}, matched without regard to case. */
  private static @Nullable Word find(String text, String word, int from) {
    Matcher matcher =
        Pattern.compile("(?<![A-Za-z0-9_])" + Pattern.quote(word) + "(?![A-Za-z0-9_])", Pattern.CASE_INSENSITIVE)
            .matcher(text);
    return matcher.find(from) ? new Word(matcher.group(), matcher.start(), matcher.end()) : null;
  }

  /** The word that starts at {@code at}, or null where none does. */
  private static @Nullable Word wordAt(String text, int at) {
    char c = text.charAt(at);
    if (!(Character.isLetter(c) || c == '_')) {
      return null;
    }
    int end = at + 1;
    while (end < text.length() && (Character.isLetterOrDigit(text.charAt(end)) || text.charAt(end) == '_')) {
      end++;
    }
    return new Word(text.substring(at, end), at, end);
  }

  /** The offset of a 1-based line and column, or -1. */
  private static int offset(String text, int line, int column) {
    int at = 0;
    for (int l = 1; l < line; l++) {
      at = text.indexOf('\n', at);
      if (at < 0) {
        return -1;
      }
      at++;
    }
    return at + column - 1;
  }

  /** The message with the parser's list of expected tokens cut to its first few. */
  static String shortened(String message) {
    int expecting = message.indexOf(EXPECTING);
    if (expecting < 0) {
      return message;
    }
    String[] lines = message.substring(expecting + EXPECTING.length()).split("\n");
    List<String> tokens = new ArrayList<>();
    for (String line : lines) {
      if (!line.isBlank()) {
        tokens.add(line.strip());
      }
    }
    if (tokens.size() <= EXPECTED_SHOWN) {
      return message;
    }
    StringBuilder text = new StringBuilder(message.substring(0, expecting)).append(EXPECTING);
    for (String token : tokens.subList(0, EXPECTED_SHOWN)) {
      text.append("\n    ").append(token);
    }
    return text.append("\n    and ").append(tokens.size() - EXPECTED_SHOWN).append(" more").toString();
  }
}
