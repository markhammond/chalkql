import com.microsoft.sqlserver.jdbc.SQLServerConnectionPoolDataSource;
import java.io.BufferedReader;
import java.io.InputStreamReader;
import java.nio.charset.StandardCharsets;
import java.sql.Connection;
import java.sql.DatabaseMetaData;
import java.sql.DriverManager;
import java.sql.PreparedStatement;
import java.sql.ResultSet;
import java.sql.ResultSetMetaData;
import java.sql.SQLException;
import java.sql.Statement;
import java.util.ArrayList;
import java.util.List;
import java.util.Properties;
import java.util.concurrent.CyclicBarrier;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.Future;
import java.util.concurrent.TimeUnit;

/**
 * Asks, through Microsoft's JDBC driver and as each caller of an engine under an access policy, everything it is
 * told to, and writes down what came back. It judges nothing: JdbcPolicyProbe.cs hosts the endpoint, starts this
 * program, and holds what it writes to the policy.
 *
 * <p>Standard input: the connection key; the Unix socket's path; then one line for each thing to do, its fields
 * separated by tabs and escaped as {@link #clean} does it, up to a line that says "go". The key is never an
 * argument, which other processes could read.
 *
 * <p>Standard output: a line for each answer, its fields separated by tabs, and at the end a line "end".
 */
public final class PolicyProbe {
  private static final char CELL = '\u001f';
  private static final char ROW = '\u001e';

  private static String key;
  private static String socket;

  record Asked(String name, String sql, List<String> values) {}

  public static void main(String[] args) throws Exception {
    System.setOut(new java.io.PrintStream(new java.io.FileOutputStream(java.io.FileDescriptor.out), true, StandardCharsets.UTF_8));
    BufferedReader in = new BufferedReader(new InputStreamReader(System.in, StandardCharsets.UTF_8));
    key = in.readLine();
    socket = in.readLine();
    List<String> callers = new ArrayList<>();
    List<Asked> statements = new ArrayList<>();
    List<String[]> tables = new ArrayList<>();
    List<String> tricks = new ArrayList<>();
    String changing = null;
    for (String line = in.readLine(); !"go".equals(line); line = in.readLine()) {
      List<String> fields = List.of(line.split("\t", -1)).stream().map(PolicyProbe::plain).toList();
      switch (fields.get(0)) {
        case "caller" -> callers.add(fields.get(1));
        case "statement" -> statements.add(new Asked(fields.get(1), fields.get(2), fields.subList(3, fields.size())));
        case "table" -> tables.add(new String[] {fields.get(1), fields.get(2)});
        case "trick" -> tricks.add(fields.get(1));
        case "changing" -> changing = fields.get(1);
        default -> throw new IllegalArgumentException(line);
      }
    }

    if (changing != null) {
      changes(callers.get(0), changing, in);
    } else {
      // Every caller on a thread and a connection of their own, asking the same thing at the same moment.
      CyclicBarrier together = new CyclicBarrier(callers.size());
      ExecutorService threads = Executors.newFixedThreadPool(callers.size());
      List<Future<?>> running = new ArrayList<>();
      for (String caller : callers) {
        running.add(threads.submit(() -> {
          try (Connection connection = open(caller)) {
            say("driver", caller, connection.getMetaData().getDriverName(), "", () -> connection.getMetaData().getDriverVersion());
            for (Asked asked : statements) {
              together.await(60, TimeUnit.SECONDS);
              statement(caller, connection, asked);
            }
            listings(caller, connection, tables);
            tricks(caller, connection, tricks);
          }
          return null;
        }));
      }
      for (Future<?> one : running) {
        one.get();
      }
      threads.shutdown();
      if (!tricks.isEmpty()) {
        pools(callers);
      }
    }
    System.out.println("end");
  }

  private static Connection open(String caller) throws SQLException {
    Properties properties = new Properties();
    properties.setProperty("user", caller);
    properties.setProperty("password", key);
    properties.setProperty("databaseName", "chalk");
    properties.setProperty("encrypt", "true");
    properties.setProperty("trustServerCertificate", "true");
    properties.setProperty("connectRetryCount", "0");
    properties.setProperty("socketFactoryClass", "UnixSocketFactory");
    properties.setProperty("socketFactoryConstructorArg", socket);
    return DriverManager.getConnection("jdbc:sqlserver://localhost", properties);
  }

  /**
   * One statement every way the driver sends one: described before it runs, as a batch, and prepared and run
   * three times, which the driver sends as a call with its text, a call that prepares it, and its handle alone.
   */
  private static void statement(String caller, Connection connection, Asked asked) throws SQLException {
    try (PreparedStatement prepared = connection.prepareStatement(asked.sql)) {
      say("answer", caller, asked.name, "described", () -> labels(prepared.getMetaData()));
    }
    if (asked.values.isEmpty()) {
      say("answer", caller, asked.name, "as a batch", () -> {
        try (Statement statement = connection.createStatement(); ResultSet rows = statement.executeQuery(asked.sql)) {
          return rows(rows);
        }
      });
    }
    try (PreparedStatement prepared = connection.prepareStatement(asked.sql)) {
      for (int i = 0; i < asked.values.size(); i++) {
        prepared.setString(i + 1, asked.values.get(i));
      }
      for (int run = 1; run <= 3; run++) {
        say("answer", caller, asked.name, "prepared, run " + run, () -> {
          try (ResultSet rows = prepared.executeQuery()) {
            return rows(rows);
          }
        });
      }
    }
  }

  /** What the driver's metadata calls list, all of it and of each table by name; and each table listed, opened. */
  private static void listings(String caller, Connection connection, List<String[]> tables) throws SQLException {
    if (tables.isEmpty()) {
      return;
    }
    DatabaseMetaData meta = connection.getMetaData();
    say("listing", caller, "tables", "", () -> told(meta.getTables(null, null, "%", null), "TABLE_SCHEM", "TABLE_NAME"));
    say("listing", caller, "columns", "", () -> told(meta.getColumns(null, null, "%", "%"), "TABLE_SCHEM", "TABLE_NAME", "COLUMN_NAME", "REMARKS"));
    for (String[] table : tables) {
      String of = table[0] + "." + table[1];
      say("listing", caller, "columns", of, () -> told(meta.getColumns(null, table[0], table[1], null), "TABLE_SCHEM", "TABLE_NAME", "COLUMN_NAME", "REMARKS"));
      say("listing", caller, "primary keys", of, () -> told(meta.getPrimaryKeys(null, table[0], table[1]), "TABLE_SCHEM", "TABLE_NAME", "COLUMN_NAME"));
      say("listing", caller, "imported keys, this side", of, () -> told(meta.getImportedKeys(null, table[0], table[1]), "FKTABLE_SCHEM", "FKTABLE_NAME", "FKCOLUMN_NAME"));
      say("listing", caller, "imported keys, that side", of, () -> told(meta.getImportedKeys(null, table[0], table[1]), "PKTABLE_SCHEM", "PKTABLE_NAME", "PKCOLUMN_NAME"));
      say("listing", caller, "exported keys, that side", of, () -> told(meta.getExportedKeys(null, table[0], table[1]), "FKTABLE_SCHEM", "FKTABLE_NAME", "FKCOLUMN_NAME"));
      say("listing", caller, "indexes", of, () -> told(meta.getIndexInfo(null, table[0], table[1], false, true), "TABLE_SCHEM", "TABLE_NAME", "COLUMN_NAME", "CARDINALITY"));
      say("listing", caller, "row identifier", of, () -> named(table, told(meta.getBestRowIdentifier(null, table[0], table[1], DatabaseMetaData.bestRowSession, true), "COLUMN_NAME")));
      say("listing", caller, "column privileges", of, () -> told(meta.getColumnPrivileges(null, table[0], table[1], "%"), "TABLE_SCHEM", "TABLE_NAME", "COLUMN_NAME"));
      say("listing", caller, "table privileges", of, () -> told(meta.getTablePrivileges(null, table[0], table[1]), "TABLE_SCHEM", "TABLE_NAME"));
      List<String> values = new ArrayList<>();
      try (ResultSet columns = meta.getColumns(null, table[0], table[1], null)) {
        while (columns.next()) {
          if (columns.getString("REMARKS") == null) {
            values.add("[" + columns.getString("COLUMN_NAME") + "]");
          }
        }
      }
      if (!values.isEmpty()) {
        say("opened", caller, of, "", () -> {
          try (Statement statement = connection.createStatement();
              ResultSet rows = statement.executeQuery("SELECT " + String.join(", ", values) + " FROM [" + table[0] + "].[" + table[1] + "]")) {
            return rows(rows);
          }
        });
      }
    }
  }

  /** Statements meant to make the connection someone else's, and after each what its caller then sees. */
  private static void tricks(String caller, Connection connection, List<String> tricks) {
    for (String trick : tricks) {
      say("trick", caller, trick, "sent", () -> {
        try (Statement statement = connection.createStatement()) {
          return statement.execute(trick) ? rows(statement.getResultSet()) : "";
        }
      });
      say("trick", caller, trick, "then", () -> members(connection));
    }
  }

  /** Two callers' pools, their connections taken and given back in turn: each is reset between uses. */
  private static void pools(List<String> callers) throws SQLException {
    var pooled = new ArrayList<javax.sql.PooledConnection>();
    for (String caller : callers) {
      SQLServerConnectionPoolDataSource source = new SQLServerConnectionPoolDataSource();
      source.setServerName("localhost");
      source.setSocketFactoryClass("UnixSocketFactory");
      source.setSocketFactoryConstructorArg(socket);
      source.setDatabaseName("chalk");
      source.setUser(caller);
      source.setPassword(key);
      source.setTrustServerCertificate(true);
      pooled.add(source.getPooledConnection());
    }
    for (int use = 1; use <= 3; use++) {
      for (int i = 0; i < callers.size(); i++) {
        try (Connection connection = pooled.get(i).getConnection()) {
          say("pooled", callers.get(i), "use " + use, "", () -> members(connection));
        }
      }
    }
    for (var one : pooled) {
      one.close();
    }
  }

  /** One connection and one prepared statement, run again each time its host has changed what the caller may see. */
  private static void changes(String caller, String sql, BufferedReader in) throws Exception {
    try (Connection connection = open(caller); PreparedStatement prepared = connection.prepareStatement(sql)) {
      for (String line = "first"; !"stop".equals(line); line = in.readLine()) {
        for (int run = 1; run <= 3; run++) {
          say("changed", caller, line, "run " + run, () -> {
            try (ResultSet rows = prepared.executeQuery()) {
              return rows(rows);
            }
          });
        }
        System.out.println("next");
      }
    } catch (SQLException e) {
      // A connection the host has turned away closes with an error of its own.
      line("closed", caller, "", "", "refused", e.getMessage());
    }
  }

  private static String members(Connection connection) throws SQLException {
    try (Statement statement = connection.createStatement(); ResultSet rows = statement.executeQuery("SELECT id FROM members ORDER BY id")) {
      return rows(rows);
    }
  }

  // ------------------------------------------------------------------ writing it down

  interface Answer {
    String give() throws SQLException;
  }

  private static void say(String kind, String caller, String what, String way, Answer answer) {
    try {
      line(kind, caller, what, way, "given", answer.give());
    } catch (SQLException e) {
      line(kind, caller, what, way, "refused", e.getMessage());
    } catch (RuntimeException e) {
      line(kind, caller, what, way, "failed", e.toString());
    }
  }

  private static synchronized void line(String... fields) {
    System.out.println(String.join("\t", java.util.Arrays.stream(fields).map(PolicyProbe::clean).toList()));
  }

  private static String labels(ResultSetMetaData shape) throws SQLException {
    List<String> names = new ArrayList<>();
    for (int i = 1; i <= shape.getColumnCount(); i++) {
      names.add(shape.getColumnLabel(i));
    }
    return String.join(String.valueOf(CELL), names);
  }

  private static String told(ResultSet rows, String... columns) throws SQLException {
    try (rows) {
      List<String> lines = new ArrayList<>();
      while (rows.next()) {
        List<String> cells = new ArrayList<>();
        for (String column : columns) {
          cells.add(cell(rows.getObject(column)));
        }
        lines.add(String.join(String.valueOf(CELL), cells));
      }
      return String.join(String.valueOf(ROW), lines);
    }
  }

  private static String named(String[] table, String columns) {
    return columns.isEmpty() ? "" : cell(table[0]) + CELL + cell(table[1]) + CELL + columns;
  }

  private static String rows(ResultSet rows) throws SQLException {
    int columns = rows.getMetaData().getColumnCount();
    List<String> lines = new ArrayList<>();
    while (rows.next()) {
      List<String> cells = new ArrayList<>();
      for (int i = 1; i <= columns; i++) {
        cells.add(cell(rows.getObject(i)));
      }
      lines.add(String.join(String.valueOf(CELL), cells));
    }
    return String.join(String.valueOf(ROW), lines);
  }

  /** A value with a letter for its type, so that it can be read back as what it was. */
  private static String cell(Object value) {
    return switch (value) {
      case null -> "N";
      case String s -> "S" + s;
      case Boolean b -> "B" + b;
      case java.math.BigDecimal d -> "D" + d.toPlainString();
      case java.sql.Timestamp t -> "T" + t.toLocalDateTime();
      case Number n when n instanceof Integer || n instanceof Long || n instanceof Short -> "I" + n;
      case Number n -> "F" + n;
      default -> "?" + value.getClass().getName() + " " + value;
    };
  }

  private static String clean(String text) {
    return String.valueOf(text).replace("\\", "\\\\").replace("\t", "\\t").replace("\r", "\\r").replace("\n", "\\n");
  }

  private static String plain(String text) {
    StringBuilder plain = new StringBuilder();
    for (int i = 0; i < text.length(); i++) {
      char c = text.charAt(i);
      if (c == '\\') {
        c = text.charAt(++i);
        c = c == 't' ? '\t' : c == 'r' ? '\r' : c == 'n' ? '\n' : c;
      }
      plain.append(c);
    }
    return plain.toString();
  }
}
