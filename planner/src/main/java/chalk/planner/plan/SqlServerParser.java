package chalk.planner.plan;

import java.io.IOException;
import java.io.Reader;
import java.io.StringReader;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Deque;
import java.util.HashMap;
import java.util.HashSet;
import java.util.IdentityHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import org.apache.calcite.runtime.CalciteContextException;
import org.apache.calcite.sql.SqlBasicTypeNameSpec;
import org.apache.calcite.sql.SqlCall;
import org.apache.calcite.sql.SqlDataTypeSpec;
import org.apache.calcite.sql.SqlDynamicParam;
import org.apache.calcite.sql.SqlKind;
import org.apache.calcite.sql.SqlLiteral;
import org.apache.calcite.sql.SqlNode;
import org.apache.calcite.sql.SqlNodeList;
import org.apache.calcite.sql.SqlOrderBy;
import org.apache.calcite.sql.SqlPivot;
import org.apache.calcite.sql.SqlSelect;
import org.apache.calcite.sql.SqlSpecialOperator;
import org.apache.calcite.sql.SqlUnpivot;
import org.apache.calcite.sql.SqlWith;
import org.apache.calcite.sql.parser.SqlAbstractParserImpl;
import org.apache.calcite.sql.parser.SqlParserImplFactory;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.sql.parser.impl.SimpleCharStream;
import org.apache.calcite.sql.parser.impl.SqlParserImpl;
import org.apache.calcite.sql.parser.impl.SqlParserImplTokenManager;
import org.apache.calcite.sql.parser.impl.Token;
import org.apache.calcite.sql.type.SqlTypeName;
import org.apache.calcite.sql.util.SqlShuttle;
import org.apache.calcite.sql.validate.SqlConformance;
import org.apache.calcite.sql.validate.SqlDelegatingConformance;
import org.checkerframework.checker.nullness.qual.Nullable;

/**
 * Calcite's own parser, reading SQL Server's SQL as a client of its protocol writes it. Square
 * brackets, {@code N'…'} and {@code CONVERT(type, value)} it reads already, given {@link
 * org.apache.calcite.config.Lex#SQL_SERVER}. What is added is what Excel was recorded sending
 * ({@code corpus/excel-sqlserver}):
 *
 * <ul>
 *   <li>{@code SELECT TOP n} and {@code SELECT DISTINCT TOP n}, with the number in brackets or not, and
 *       {@code TOP (?)};
 *   <li>spellings the grammar has no production for, handed to it in one it has: {@code 0x1F}, {@code
 *       NCHAR(32)}, {@code DATEPART("yyyy", x)}, and the name before a {@code PIVOT};
 *   <li>the types {@code bit}, {@code nvarchar}, {@code nchar}, {@code datetime2}, {@code
 *       datetimeoffset}, {@code time}, {@code uniqueidentifier} and any length {@code (max)}, in a {@code CAST} or a {@code CONVERT}: see {@link #type};
 *   <li>{@code &}, {@code |}, {@code ^} and {@code ~}, which take their turn with {@code +} and {@code -} as SQL
 *       Server's do: see {@link Tokens#between};
 *   <li>{@code %} and {@code !=}, which are SQL Server's whatever level the request asked for;
 *   <li>a name in double quotes, beside one in brackets: Microsoft's JDBC driver tells a program to
 *       quote names so;
 *   <li>{@code WITH (NOLOCK)} after a table, which asks for what ChalkQL does anyway: it takes no locks;
 *   <li>{@code {oj …}} around an outer join, which is how ODBC writes one;
 *   <li>{@code TRY_CONVERT}, which is {@code CONVERT} with a NULL where that fails;
 *   <li>a semicolon at a statement's end. Another statement after it is refused, as before;
 *   <li>{@code CREATE}, {@code ALTER}, {@code DROP} and {@code TRUNCATE}, so far as to say which it is;
 *   <li>SQL Server's functions, which {@link SqlServerForms} writes as ChalkQL's.
 * </ul>
 *
 * <p><b>The statement's text is never changed.</b> The parser takes its tokens from a source that
 * can be replaced. The one here reads each token once, from Calcite's lexer, and a token it hands on
 * in place of others has their position, so every position in a message is the statement's own. A
 * {@code TOP n} straight after a {@code SELECT} is kept with that {@code SELECT}'s position, and
 * once the statement is parsed becomes the row limit of the query that began there, or at a bracket
 * straight before it.
 *
 * <p>A parameter in {@code TOP (?)} is the query's row limit, and the parser never meets it. It numbers
 * the others without it, so each is given the number of its place in the text once more.
 *
 * <p>Only the forms above are read. {@code TOP} is a reserved word in SQL Server, so one that is not
 * quoted, after a {@code SELECT}, is never a column or a function. Every other form of it, {@code TOP
 * n PERCENT} and {@code TOP n WITH TIES} among them, is refused by name: the grammar would otherwise read
 * some of them as a call or a column, and return rows nobody asked for.
 */
final class SqlServerParser extends SqlParserImpl {
  static final SqlParserImplFactory FACTORY =
      new SqlParserImplFactory() {
        @Override
        public SqlAbstractParserImpl getParser(Reader reader) {
          return new SqlServerParser(reader);
        }
      };

  private final Characters characters;
  private final Tokens tokens;

  private SqlServerParser(Reader reader) {
    this(new Characters(reader));
  }

  private SqlServerParser(Characters characters) {
    super(new Lexer(characters));
    this.characters = characters;
    tokens = new Tokens(token_source, characters.tildes);
    ReInit(tokens);
  }

  /** The class above sets it on a character stream of its own, which it has only when it made one. */
  @Override
  public void setTabSize(int tabSize) {
    characters.countTabsAs(tabSize);
  }

  /** The level the request asked for, with {@code %}. */
  @Override
  public void setConformance(SqlConformance conformance) {
    super.setConformance(
        new SqlDelegatingConformance(conformance) {
          @Override
          public boolean isPercentRemainderAllowed() {
            return true;
          }

          @Override
          public boolean isBangEqualAllowed() {
            return true;
          }
        });
  }

  @Override
  public SqlNode parseSqlStmtEof() throws Exception {
    SqlNode change = tokens.schemaChange();
    if (change != null) {
      return change;
    }

    tokens.endsWithSemicolon = true;
    return read(super.parseSqlStmtEof());
  }

  @Override
  public SqlNodeList parseSqlStmtList() throws Exception {
    return (SqlNodeList) read(super.parseSqlStmtList());
  }

  @Override
  public SqlNode parseSqlExpressionEof() throws Exception {
    return read(super.parseSqlExpressionEof());
  }

  /** The parsed statement with its row limits in place and its functions ChalkQL's. */
  private SqlNode read(SqlNode parsed) {
    Set<Token> left = Collections.newSetFromMap(new IdentityHashMap<>());
    left.addAll(tokens.between.values());
    left.addAll(tokens.before.values());
    SqlNode read =
        limited(numbered(parsed))
            .accept(
                new SqlServerForms(
                    tokens.tries::contains,
                    tokens.types::get,
                    value -> found(tokens.between.get(value), left),
                    at -> found(tokens.before.get(at), left)));
    for (Token operator : left) {
      // Each stands in the tree as a + until it is read, and none may be left one.
      throw refused(
          Tokens.position(operator, operator), operator.image + " is not read where this statement has it");
    }
    return read == null ? parsed : read;
  }

  private static @Nullable Token found(@Nullable Token operator, Set<Token> left) {
    left.remove(operator);
    return operator;
  }

  /** The parsed statement with each parameter's number its place in the text, where a {@code TOP} has one. */
  private SqlNode numbered(SqlNode parsed) {
    if (tokens.places.size() == tokens.parameters) {
      return parsed;
    }

    SqlNode numbered =
        parsed.accept(
            new SqlShuttle() {
              @Override
              public SqlNode visit(SqlDynamicParam parameter) {
                return new SqlDynamicParam(tokens.places.get(parameter.getIndex()), parameter.getParserPosition());
              }

              @Override
              public @Nullable SqlNode visit(SqlCall call) {
                return call instanceof SqlPivot || call instanceof SqlUnpivot
                    ? SqlServerForms.pivoted(call, this)
                    : super.visit(call);
              }
            });
    return numbered == null ? parsed : numbered;
  }

  /** The parsed statement with each {@code TOP}'s number as its query's row limit. */
  private SqlNode limited(SqlNode parsed) {
    if (tokens.limits.isEmpty()) {
      return parsed;
    }

    Limiting limiting = new Limiting(tokens.limits, tokens.opened);
    SqlNode limited = parsed.accept(limiting);
    if (limited == null || !limiting.left.isEmpty()) {
      // Never dropped in silence: a limit that found no query would return more rows than asked for.
      throw refused(
          limiting.left.values().iterator().next().getParserPosition(),
          "TOP is not read where this statement has it");
    }

    return limited;
  }

  static CalciteContextException refused(SqlParserPos at, String message) {
    CalciteContextException refusal =
        new CalciteContextException("", new IllegalArgumentException(message));
    refusal.setPosition(at.getLineNum(), at.getColumnNum(), at.getEndLineNum(), at.getEndColumnNum());
    return refusal;
  }

  /** Where a token or a node begins. */
  record At(int line, int column) {
    static At of(SqlParserPos position) {
      return new At(position.getLineNum(), position.getColumnNum());
    }
  }

  /**
   * The statement's characters, with their positions. Calcite's lexer has no {@code ~}, so one that begins a token
   * is handed to it as a {@code +}, which stands before a value as {@code ~} does and begins nothing longer. In a
   * text or a name it is left alone: no token begins there.
   */
  private static final class Characters extends SimpleCharStream {
    /** Where each {@code ~} is. */
    final Set<At> tildes = new HashSet<>();

    Characters(Reader reader) {
      super(reader, 1, 1);
    }

    @Override
    public char BeginToken() throws IOException {
      char first = super.BeginToken();
      if (first != '~') {
        return first;
      }
      tildes.add(new At(getBeginLine(), getBeginColumn()));
      return '+';
    }

    void countTabsAs(int columns) {
      setTabSize(columns);
    }
  }

  /**
   * Calcite's lexer, which quotes names one way at a time: here in brackets. At a double quote it is
   * put back a character and has that one token read the other way.
   */
  private static final class Lexer extends SqlParserImplTokenManager {
    private int state;

    Lexer(SimpleCharStream characters) {
      super(characters);
    }

    @Override
    public void SwitchTo(int state) {
      super.SwitchTo(state);
      this.state = state;
    }

    @Override
    public Token getNextToken() {
      Token next = super.getNextToken();
      if (next.kind != DOUBLE_QUOTE) {
        return next;
      }

      input_stream.backup(1);
      super.SwitchTo(DQID);
      try {
        // Still a double quote alone where no name follows it, which the grammar then refuses.
        return super.getNextToken();
      } finally {
        super.SwitchTo(state);
      }
    }
  }

  /** Calcite's own tokens, with SQL Server's spellings put in the grammar's. */
  private static final class Tokens extends SqlParserImplTokenManager {
    final Map<At, SqlNode> limits = new HashMap<>();

    /** For each bracket straight before a {@code SELECT} or another bracket, where that one begins. */
    final Map<At, At> opened = new HashMap<>();

    /** Where each {@code CONVERT} begins that was written {@code TRY_CONVERT}. */
    final Set<At> tries = new HashSet<>();

    /** For each parameter the parser meets, in order, how many come before it in the text. */
    final List<Integer> places = new ArrayList<>();

    /** How many parameters were read, a {@code TOP}'s among them. */
    int parameters;

    /** For each type the grammar has not, where it is written, what it is to ChalkQL. */
    final Map<At, SqlDataTypeSpec> types = new HashMap<>();

    /**
     * {@code &}, {@code |} and {@code ^}, each by where the value after it begins, and by each bracket before that,
     * since the grammar puts some values at their brackets: no two operators have the same one. The parser meets a {@code +} in place of each, and what it was is put right in the
     * tree. SQL Server gives all three the turn of {@code +} and {@code -}, from left to right, where the grammar gives
     * them turns of their own.
     */
    final Map<At, Token> between = new HashMap<>();

    /** Each {@code ~}, by where it is. */
    final Map<At, Token> before = new HashMap<>();

    private final Set<At> tildes;

    /** For each round bracket that is open, whether it is a {@code CAST}'s, where a type comes after {@code AS}. */
    private final Deque<Boolean> casts = new ArrayDeque<>();

    /** For each brace that is open, whether it was handed on: one around an outer join is not. */
    private final Deque<Boolean> braces = new ArrayDeque<>();

    private final SqlParserImplTokenManager lexer;

    /** Read from the lexer and not looked at yet. */
    private final List<Token> ahead = new ArrayList<>();

    /** Looked at already, and next to be handed on. */
    private final Deque<Token> ready = new ArrayDeque<>();

    private int last = EOF;

    /** Where the last token handed on begins. */
    private At lastAt = new At(0, 0);

    /** Whether what is read is a statement, which a semicolon may end, and not a part of one. */
    private boolean endsWithSemicolon;

    Tokens(SqlParserImplTokenManager lexer, Set<At> tildes) {
      super(new SimpleCharStream(new StringReader("")));
      this.lexer = lexer;
      this.tildes = tildes;
    }

    @Override
    public void SwitchTo(int state) {
      // The constructor of the class above calls this before there is anything to pass it on to.
      if (lexer != null) {
        lexer.SwitchTo(state);
      }
    }

    @Override
    public Token getNextToken() {
      Token next = ready.isEmpty() ? read() : ready.poll();
      if (next.kind == EOF && braces.contains(false)) {
        throw refused(position(next, next), "{oj has no } after it");
      }
      At at = new At(next.beginLine, next.beginColumn);
      if (last == LPAREN && (next.kind == SELECT || next.kind == LPAREN)) {
        opened.put(lastAt, at);
      }
      if (next.kind == LPAREN) {
        casts.push(last == CAST || last == TRY_CAST || last == SAFE_CAST);
      } else if (next.kind == RPAREN) {
        casts.poll();
      }
      last = next.kind;
      lastAt = at;
      return next;
    }

    /**
     * A statement that makes, changes or drops a table or anything else, by its first word alone, for {@link
     * QueriesOnly} to refuse by that name; null for any other. The grammar has no production for one, and
     * would say only that {@code TABLE} is a reserved word.
     */
    @Nullable SqlNode schemaChange() {
      Token first = peek(0);
      return switch (first.kind) {
        case CREATE, ALTER, DROP, TRUNCATE ->
            new SqlSpecialOperator(first.image.toUpperCase(Locale.ROOT), SqlKind.OTHER)
                .createCall(position(first, first));
        default -> null;
      };
    }

    private Token peek(int index) {
      while (ahead.size() <= index) {
        ahead.add(lexer.getNextToken());
      }
      return ahead.get(index);
    }

    private Token take() {
      Token next = peek(0);
      ahead.remove(0);
      return next;
    }

    private Token read() {
      Token next = take();
      switch (next.kind) {
        case SELECT -> readTop(next);
        case CONVERT -> readType();
        case AS -> {
          if (Boolean.TRUE.equals(casts.peek())) {
            readType(0);
          }
        }
        case AMPERSAND, VERTICAL_BAR, CARET -> {
          return between(next);
        }
        case PLUS -> {
          At at = new At(next.beginLine, next.beginColumn);
          if (tildes.contains(at)) {
            boolean afterValue =
                switch (last) {
                  case IDENTIFIER, BRACKET_QUOTED_IDENTIFIER, QUOTED_IDENTIFIER, RPAREN, UNSIGNED_INTEGER_LITERAL, QUOTED_STRING, HOOK -> true;
                  default -> false;
                };
            if (!afterValue && peek(0).kind == UNSIGNED_INTEGER_LITERAL) {
              // The parser makes one number of a sign and a number, and would leave nothing of this.
              Token number = read();
              ready.add(token(LPAREN, "(", number, number));
              ready.add(number);
              ready.add(token(RPAREN, ")", number, number));
              return token(IDENTIFIER, ChalkOperatorTable.BITNOT.getName(), next, next);
            }
            before.put(at, token(PLUS, "~", next, next));
          }
        }
        case NCHAR -> {
          return character(next);
        }
        case UNSIGNED_INTEGER_LITERAL -> {
          return hexadecimal(next);
        }
        case HOOK -> places.add(parameters++);
        case IDENTIFIER -> {
          if (is(next, "try_convert") && peek(0).kind == LPAREN) {
            tries.add(new At(next.beginLine, next.beginColumn));
            readType();
            return token(CONVERT, "CONVERT", next, next);
          }
          readPart(next);
        }
        case WITH -> {
          if (peek(0).kind == LPAREN) {
            dropHint(next);
            return read();
          }
        }
        case LBRACE -> {
          boolean joins = is(peek(0), "oj") && (last == FROM || last == COMMA);
          braces.push(!joins);
          if (joins) {
            take();
            return read();
          }
        }
        case LBRACE_D, LBRACE_T, LBRACE_TS, LBRACE_FN -> braces.push(true);
        case RBRACE -> {
          if (!braces.isEmpty() && !braces.pop()) {
            return read();
          }
        }
        case DAY -> {
          // A word SQL reserves, and the name of a function here.
          return peek(0).kind == LPAREN ? token(IDENTIFIER, next.image, next, next) : next;
        }
        case INTO -> {
          if (last != INSERT && last != MERGE && last != UPSERT) {
            throw refused(
                position(next, next),
                "SELECT … INTO makes a table, and ChalkQL runs queries and never changes data. Run the statement on"
                    + " the database that holds the table");
          }
        }
        case RPAREN -> dropNameBeforePivot();
        case SEMICOLON -> {
          return end(next);
        }
        default -> {}
      }
      return next;
    }

    /** The end of the statement in place of the semicolons before it, or the first of them where more follows. */
    private Token end(Token semicolon) {
      int after = 0;
      while (peek(after).kind == SEMICOLON) {
        after++;
      }

      if (!endsWithSemicolon || peek(after).kind != EOF) {
        return semicolon;
      }

      ahead.subList(0, after).clear();
      return take();
    }

    /**
     * {@code SELECT [DISTINCT | ALL] TOP n}, where the number may be in brackets and then may be a parameter:
     * it is kept, and its tokens are not handed on.
     */
    private void readTop(Token select) {
      int at = peek(0).kind == DISTINCT || peek(0).kind == ALL ? 1 : 0;
      Token top = peek(at);
      if (top.kind != IDENTIFIER || !top.image.equalsIgnoreCase("TOP")) {
        return;
      }

      boolean bracketed = peek(at + 1).kind == LPAREN;
      Token count = peek(at + (bracketed ? 2 : 1));
      int after = at + (bracketed ? 4 : 2);
      if (!(count.kind == UNSIGNED_INTEGER_LITERAL || bracketed && count.kind == HOOK)
          || bracketed && peek(at + 3).kind != RPAREN
          || is(peek(after), "PERCENT")
          || peek(after).kind == WITH) {
        throw refused(
            position(top, top),
            "TOP is read only as SELECT TOP and a number of rows, in brackets or not, or a parameter in brackets;"
                + " to name a column, write [top]");
      }

      SqlParserPos position = position(count, count);
      limits.put(
          new At(select.beginLine, select.beginColumn),
          count.kind == HOOK
              ? new SqlDynamicParam(parameters++, position)
              : SqlLiteral.createExactNumeric(count.image, position));
      ahead.subList(at, after).clear();
    }

    /**
     * {@code WITH (NOLOCK)}: what SQL Server is to do about locks. Nothing after a table is written {@code
     * WITH (} otherwise, and any other hint is refused: it may say which rows are read.
     */
    private void dropHint(Token with) {
      if (!(is(peek(1), "NOLOCK") || is(peek(1), "READUNCOMMITTED")) || peek(2).kind != RPAREN) {
        throw refused(
            position(with, peek(1)), "The one hint read after a table is WITH (NOLOCK): ChalkQL takes no locks");
      }
      ahead.subList(0, 3).clear();
    }

    /** {@code &}, {@code |} or {@code ^} as the {@code +} it takes the turn of. */
    private Token between(Token operator) {
      int next = 0;
      do {
        between.put(new At(peek(next).beginLine, peek(next).beginColumn), operator);
      } while (peek(next++).kind == LPAREN);
      return token(PLUS, "+", operator, operator);
    }

    /**
     * The type at {@code at}, where the grammar has no such name: it is given one it has, and {@link #type} says
     * what it is in the tree.
     */
    private void readType(int at) {
      Token name = peek(at);
      boolean sized =
          peek(at + 1).kind == LPAREN
              && (peek(at + 2).kind == UNSIGNED_INTEGER_LITERAL || is(peek(at + 2), "max"))
              && peek(at + 3).kind == RPAREN;
      SqlDataTypeSpec type = type(name, sized ? peek(at + 2) : null, sized ? peek(at + 3) : name);
      if (type != null) {
        types.put(new At(name.beginLine, name.beginColumn), type);
        replace(at, sized ? 4 : 1, token(VARCHAR, "VARCHAR", name, sized ? peek(at + 3) : name));
      }
    }

    /**
     * What {@code name} is to ChalkQL, or null where the grammar reads the type as it is. With no number a {@code
     * datetime2}, a {@code datetimeoffset} and a {@code time} keep seven digits of a second, as SQL Server's do:
     * ChalkQL's {@code TIME} keeps none.
     */
    private static @Nullable SqlDataTypeSpec type(Token name, @Nullable Token size, Token end) {
      if (name.kind == BRACKET_QUOTED_IDENTIFIER || name.kind == QUOTED_IDENTIFIER) {
        return null;
      }

      SqlParserPos at = position(name, end);
      boolean most = size != null && is(size, "max");
      int digits = size == null || most ? -1 : Integer.parseInt(size.image.length() > 9 ? "999999999" : size.image);
      String word = name.image.toLowerCase(Locale.ROOT);
      SqlTypeName type =
          switch (word) {
            case "bit" -> size == null ? SqlTypeName.BOOLEAN : null;
            case "uniqueidentifier" -> size == null ? SqlTypeName.UUID : null;
            case "nvarchar" -> SqlTypeName.VARCHAR;
            case "varchar" -> most ? SqlTypeName.VARCHAR : null;
            case "varbinary" -> most ? SqlTypeName.VARBINARY : null;
            case "nchar" -> most ? null : SqlTypeName.CHAR;
            case "datetime2" -> most ? null : SqlTypeName.TIMESTAMP;
            case "datetimeoffset" -> most ? null : SqlTypeName.TIMESTAMP_WITH_LOCAL_TIME_ZONE;
            case "time" -> most ? null : SqlTypeName.TIME;
            default -> null;
          };
      if (type == null) {
        return null;
      }

      if (SqlTypeName.DATETIME_TYPES.contains(type)) {
        if (digits > 7) {
          throw refused(at, word + " has at most 7 digits of a second");
        }
        digits = digits < 0 ? 7 : digits;
      }
      return new SqlDataTypeSpec(
          digits < 0 ? new SqlBasicTypeNameSpec(type, at) : new SqlBasicTypeNameSpec(type, digits, at), at);
    }

    /** The type a {@code CONVERT} begins with. */
    private void readType() {
      if (peek(0).kind != LPAREN) {
        return;
      }
      readType(1);

      // What is left is a type, and nothing here is looked for in one: nchar(10) there is not a character.
      ready.add(take());
      ready.add(take());
    }

    /** {@code NCHAR(32)}, the character of that number, as the text it is. As a type it is left alone. */
    private Token character(Token nchar) {
      if (last == AS
          || peek(0).kind != LPAREN
          || peek(1).kind != UNSIGNED_INTEGER_LITERAL
          || peek(2).kind != RPAREN) {
        return nchar;
      }

      Token number = peek(1);
      if (number.image.length() > 5 || Integer.parseInt(number.image) > Character.MAX_VALUE) {
        throw refused(position(number, number), "NCHAR is read with a number from 0 to 65535");
      }

      String text = String.valueOf((char) Integer.parseInt(number.image));
      Token character = token(QUOTED_STRING, "'" + text.replace("'", "''") + "'", nchar, peek(2));
      ahead.subList(0, 3).clear();
      return character;
    }

    /** {@code 0x1F}, which the lexer reads as a nought with a name against it. */
    private Token hexadecimal(Token nought) {
      Token digits = peek(0);
      if (!nought.image.equals("0")
          || digits.kind != IDENTIFIER
          || digits.beginLine != nought.endLine
          || digits.beginColumn != nought.endColumn + 1
          || !digits.image.matches("[xX][0-9a-fA-F]*")) {
        return nought;
      }

      take();
      String written = digits.image.substring(1);
      // An odd digit out is the first byte's low half.
      return token(BINARY_STRING_LITERAL, "X'" + (written.length() % 2 == 0 ? "" : "0") + written + "'", nought, digits);
    }

    /** {@code DATEPART("yyyy", …} or {@code DATEPART(year, …}: the part's name, handed on as text. */
    private void readPart(Token function) {
      if (!(is(function, "datepart") || is(function, "dateadd") || is(function, "datediff")) || peek(0).kind != LPAREN) {
        return;
      }

      Token name = peek(1);
      String part = name.kind == QUOTED_IDENTIFIER ? name.image.substring(1, name.image.length() - 1) : name.image;
      if (peek(2).kind == COMMA && part.matches("[A-Za-z]+")) {
        replace(1, 1, token(QUOTED_STRING, "'" + part + "'", name, name));
      }
    }

    /**
     * {@code (…) [name] PIVOT (…)}: SQL Server wants a name for what is pivoted and the grammar has
     * no place for one. Nothing outside the pivot can use it.
     */
    private void dropNameBeforePivot() {
      int name = peek(0).kind == AS ? 1 : 0;
      if ((peek(name).kind == IDENTIFIER
              || peek(name).kind == BRACKET_QUOTED_IDENTIFIER
              || peek(name).kind == QUOTED_IDENTIFIER)
          && (peek(name + 1).kind == PIVOT || peek(name + 1).kind == UNPIVOT)
          && peek(name + 2).kind == LPAREN) {
        ahead.subList(0, name + 1).clear();
      }
    }

    private void replace(int from, int count, Token... with) {
      ahead.subList(from, from + count).clear();
      ahead.addAll(from, List.of(with));
    }

    private static boolean is(Token token, String word) {
      return token.kind != BRACKET_QUOTED_IDENTIFIER && token.image.equalsIgnoreCase(word);
    }

    private static Token token(int kind, String image, Token first, Token last) {
      Token token = new Token();
      token.kind = kind;
      token.image = image;
      token.beginLine = first.beginLine;
      token.beginColumn = first.beginColumn;
      token.endLine = last.endLine;
      token.endColumn = last.endColumn;
      return token;
    }

    static SqlParserPos position(Token first, Token last) {
      return new SqlParserPos(first.beginLine, first.beginColumn, last.endLine, last.endColumn);
    }
  }

  /** Puts each number on the query that began at its {@code SELECT}. */
  private static final class Limiting extends SqlShuttle {
    final Map<At, SqlNode> left;
    private final Map<At, At> opened;

    Limiting(Map<At, SqlNode> limits, Map<At, At> opened) {
      this.left = new HashMap<>(limits);
      this.opened = opened;
    }

    @Override
    public @Nullable SqlNode visit(SqlCall call) {
      if (call instanceof SqlPivot || call instanceof SqlUnpivot) {
        return SqlServerForms.pivoted(call, this);
      }

      if (call instanceof SqlOrderBy ordered) {
        // TOP takes the first rows of the query's order, so with an ORDER BY the limit goes there.
        SqlNode limit = take(selectOf(ordered.query));
        if (limit != null && (ordered.offset != null || ordered.fetch != null)) {
          throw refused(
              limit.getParserPosition(), "TOP and OFFSET or FETCH are two limits on one query: give one");
        }

        SqlNode visited = super.visit(ordered);
        return limit != null && visited instanceof SqlOrderBy inner
            ? new SqlOrderBy(inner.getParserPosition(), inner.query, inner.orderList, null, limit)
            : visited;
      }

      SqlNode limit = call instanceof SqlSelect select ? take(select) : null;
      SqlNode visited = super.visit(call);
      if (limit != null && visited instanceof SqlSelect select) {
        select.setFetch(limit);
      }
      return visited;
    }

    /**
     * The limit written in {@code select}. The grammar gives a query that stands for a value the position of
     * the bracket before it, so from a bracket the query is looked for where the bracket opens onto.
     */
    private @Nullable SqlNode take(@Nullable SqlSelect select) {
      if (select == null) {
        return null;
      }

      At at = At.of(select.getParserPosition());
      while (opened.containsKey(at)) {
        at = opened.get(at);
      }
      return left.remove(at);
    }

    /** The query an ORDER BY orders, when it is one SELECT and not a set operation over several. */
    private static @Nullable SqlSelect selectOf(SqlNode query) {
      if (query instanceof SqlWith with) {
        return selectOf(with.body);
      }
      return query instanceof SqlSelect select ? select : null;
    }
  }
}
