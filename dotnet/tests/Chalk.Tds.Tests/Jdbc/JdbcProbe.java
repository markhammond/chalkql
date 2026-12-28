import com.microsoft.sqlserver.jdbc.SQLServerConnectionPoolDataSource;
import java.io.BufferedReader;
import java.io.InputStreamReader;
import java.math.BigDecimal;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.security.KeyStore;
import java.security.cert.CertificateFactory;
import java.sql.Connection;
import java.sql.DatabaseMetaData;
import java.sql.Date;
import java.sql.DriverManager;
import java.sql.ParameterMetaData;
import java.sql.PreparedStatement;
import java.sql.ResultSet;
import java.sql.ResultSetMetaData;
import java.sql.SQLException;
import java.sql.Statement;
import java.sql.Time;
import java.sql.Timestamp;
import java.sql.Types;
import java.time.LocalDate;
import java.time.LocalDateTime;
import java.time.LocalTime;
import java.time.OffsetDateTime;
import java.time.ZoneOffset;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Objects;
import java.util.Properties;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.TimeoutException;

/**
 * Makes, through Microsoft's JDBC driver, the calls that applications and tools rely on, and says of each
 * whether it did what the JDBC documentation says it does. JdbcProbe.cs hosts the endpoint, starts this
 * program and names one case at a time on its standard input, so that what the driver sent for a case can be
 * told from what it sent for the next.
 *
 * <p>Standard input: the user name, the connection key, the certificate's file, then one line per case, the
 * case's name and where to connect to: a port of 127.0.0.1, or a Unix socket's path. The key is never an
 * argument, which other processes could read.
 * With "list" as the first line it prints the cases' names and stops.
 *
 * <p>Standard output: for each check a line of status, name and detail, separated by tabs, and after each
 * case a line holding "end". The statuses are "ok", "wrong" (it ran and the answer is not the expected one)
 * and "failed" (it threw).
 */
public final class JdbcProbe {
  interface Body {
    void run(Case c) throws Exception;
  }

  static final Map<String, Body> CASES = new LinkedHashMap<>();
  static final StringBuilder OUT = new StringBuilder();
  static String user;
  static String key;
  static Path certificate;

  /** One case: where to connect, and what it found. */
  static final class Case {
    /** A port, or a Unix socket's path. */
    final String where;
    final boolean unix;
    final List<String> lines = new ArrayList<>();

    Case(String where) {
      this.where = where;
      unix = where.startsWith("/");
    }

    Connection open(String... more) throws SQLException {
      return connect(key, more);
    }

    Connection connect(String password, String... more) throws SQLException {
      Properties properties = new Properties();
      properties.setProperty("user", user);
      properties.setProperty("password", password);
      properties.setProperty("databaseName", "chalk");
      properties.setProperty("encrypt", "true");
      properties.setProperty("trustServerCertificate", "true");
      properties.setProperty("loginTimeout", "8");
      properties.setProperty("connectRetryCount", "0");
      for (String pair : more) {
        int at = pair.indexOf('=');
        if (at == pair.length() - 1) {
          properties.remove(pair.substring(0, at));
        } else {
          properties.setProperty(pair.substring(0, at), pair.substring(at + 1));
        }
      }
      if (unix) {
        properties.setProperty("socketFactoryClass", "UnixSocketFactory");
        properties.setProperty("socketFactoryConstructorArg", where);
      }
      return DriverManager.getConnection("jdbc:sqlserver://" + (unix ? "localhost" : "127.0.0.1:" + where), properties);
    }

    synchronized void add(String status, String name, String detail) {
      lines.add(status + "\t" + name + "\t" + clean(detail));
    }

    void same(String name, Object expected, Object actual) {
      boolean equal =
          expected instanceof BigDecimal e && actual instanceof BigDecimal a
              ? e.compareTo(a) == 0
              : expected instanceof byte[] e && actual instanceof byte[] a
                  ? Arrays.equals(e, a)
                  : Objects.equals(expected, actual);
      add(equal ? "ok" : "wrong", name, equal ? show(actual) : "expected " + show(expected) + ", got " + show(actual));
    }

    void check(String name, Step step) {
      try {
        step.run();
      } catch (Throwable e) {
        add("failed", name, describe(e));
      }
    }

    /** What must be refused: ok when it is, with the refusal's words and codes for a person to read. */
    void refused(String name, String holding, Step step) {
      try {
        step.run();
        add("wrong", name, "expected a refusal, and it ran");
      } catch (Throwable e) {
        String text = describe(e);
        add(text.contains(holding) ? "ok" : "wrong", name, text);
      }
    }
  }

  interface Step {
    void run() throws Exception;
  }

  static String clean(String text) {
    String safe = key == null ? text : text.replace(key, "<THE KEY>");
    return safe.replace("\\", "\\\\").replace("\t", "\\t").replace("\r", "").replace("\n", "\\n");
  }

  static String show(Object value) {
    if (value == null) {
      return "null";
    }
    if (value instanceof byte[] b) {
      return Arrays.toString(b) + " (byte[])";
    }
    return value + " (" + value.getClass().getSimpleName() + ")";
  }

  static String describe(Throwable e) {
    StringBuilder text = new StringBuilder();
    for (Throwable at = e; at != null; at = at.getCause()) {
      if (!text.isEmpty()) {
        text.append(" <- ");
      }
      text.append(at.getClass().getSimpleName());
      if (at instanceof SQLException s) {
        text.append(" [state ").append(s.getSQLState()).append(", code ").append(s.getErrorCode()).append(']');
      }
      text.append(": ").append(at.getMessage());
      if (at.getCause() == at) {
        break;
      }
    }
    return text.toString();
  }

  static List<Object> column(ResultSet rows) throws SQLException {
    List<Object> values = new ArrayList<>();
    while (rows.next()) {
      values.add(rows.getObject(1));
    }
    return values;
  }

  static List<Object> query(Connection connection, String sql) throws SQLException {
    try (Statement statement = connection.createStatement();
        ResultSet rows = statement.executeQuery(sql)) {
      return column(rows);
    }
  }

  /** The columns' names, then each row, as text. */
  static List<String> listing(ResultSet rows, String... columns) throws SQLException {
    try (rows) {
      List<String> lines = new ArrayList<>();
      while (rows.next()) {
        List<String> cells = new ArrayList<>();
        for (String column : columns) {
          cells.add(String.valueOf(rows.getObject(column)));
        }
        lines.add(String.join("|", cells));
      }
      return lines;
    }
  }

  static String columns(ResultSet rows) throws SQLException {
    ResultSetMetaData shape = rows.getMetaData();
    List<String> names = new ArrayList<>();
    for (int i = 1; i <= shape.getColumnCount(); i++) {
      names.add(shape.getColumnLabel(i));
    }
    return String.join(",", names);
  }

  interface Binder {
    void bind(PreparedStatement statement) throws Exception;
  }

  static List<Object> bound(Connection connection, String sql, Binder binder) throws Exception {
    try (PreparedStatement statement = connection.prepareStatement(sql)) {
      binder.bind(statement);
      try (ResultSet rows = statement.executeQuery()) {
        return column(rows);
      }
    }
  }

  static final String DAY = "2026-12-01";
  static final LocalDateTime AT = LocalDateTime.of(2026, 12, 8, 9, 5, 0, 615_000);
  static final OffsetDateTime STAMPED = OffsetDateTime.of(2026, 12, 8, 9, 5, 0, 0, ZoneOffset.UTC);
  static final LocalTime CLOCK = LocalTime.of(9, 30, 5, 250_000_000);
  static final String REF = "00000005-0002-0003-0405-060708090A05";
  static final String NOTE = "n5 \u00e9\u4e2d";

  static void sessions() {
    CASES.put("connect.encrypted", c -> {
      try (Connection connection = c.open()) {
        c.same("reads a row", List.of(5), query(connection, "SELECT Id FROM trades WHERE Id = 5"));
        c.same("isValid", true, connection.isValid(3));
        c.same("isClosed", false, connection.isClosed());
      }
    });
    CASES.put("connect.trusted-certificate", c -> {
      Path store = Files.createTempFile("chalk-jdbc-", ".p12");
      try {
        KeyStore trusted = KeyStore.getInstance("PKCS12");
        trusted.load(null, null);
        try (var in = Files.newInputStream(certificate)) {
          trusted.setCertificateEntry("chalk", CertificateFactory.getInstance("X.509").generateCertificate(in));
        }
        try (var out = Files.newOutputStream(store)) {
          trusted.store(out, "changeit".toCharArray());
        }
        try (Connection connection = c.open(
            "trustServerCertificate=false", "trustStore=" + store, "trustStorePassword=changeit", "trustStoreType=PKCS12",
            "hostNameInCertificate=localhost")) {
          c.same("checks the certificate and the name", List.of(5), query(connection, "SELECT Id FROM trades WHERE Id = 5"));
        }
      } finally {
        Files.deleteIfExists(store);
      }
    });
    CASES.put("connect.untrusted-certificate", c ->
        c.refused("a certificate nobody vouches for", "", () -> c.open("trustServerCertificate=false").close()));
    CASES.put("connect.strict", c -> {
      try (Connection connection = c.open(
          "encrypt=strict", "trustServerCertificate=", "serverCertificate=" + certificate)) {
        c.same("TLS before anything else", List.of(5), query(connection, "SELECT Id FROM trades WHERE Id = 5"));
      }
    });
    CASES.put("connect.encrypt-false", c -> {
      try (Connection connection = c.open("encrypt=false")) {
        c.same("is encrypted all the same", List.of(5), query(connection, "SELECT Id FROM trades WHERE Id = 5"));
      }
    });
    CASES.put("connect.wrong-key", c -> {
      String wrong = "cqk_not-the-key";
      try {
        c.connect(wrong).close();
        c.add("wrong", "a wrong key", "expected a refusal, and it connected");
      } catch (SQLException e) {
        String text = describe(e);
        c.same("a refused login's words", true, text.contains("The user name or connection key was not accepted."));
        c.same("the key is not in the error", false, text.contains(wrong));
        c.add("ok", "the error as a person sees it", text);
      }
    });
    CASES.put("connect.options", c -> {
      for (String option : List.of(
          "databaseName=", "applicationIntent=ReadOnly", "lockTimeout=-1", "lockTimeout=1000", "applicationName=probe", "packetSize=8000",
          "multiSubnetFailover=true", "sendTimeAsDatetime=false", "responseBuffering=full", "selectMethod=cursor",
          "sendStringParametersAsUnicode=false", "queryTimeout=5", "socketTimeout=8000", "vectorTypeSupport=off",
          "quotedIdentifier=ON", "concatNullYieldsNull=ON", "encrypt=true", "useBulkCopyForBatchInsert=true",
          "datetimeParameterType=datetime2", "prepareMethod=prepare")) {
        c.check(option, () -> {
          try (Connection connection = c.open(option)) {
            c.same(option, List.of(5), query(connection, "SELECT Id FROM trades WHERE Id = 5"));
          }
        });
      }
      c.refused("quotedIdentifier=OFF", "cannot be turned off", () -> c.open("quotedIdentifier=OFF").close());
      c.refused("concatNullYieldsNull=OFF", "cannot be turned off", () -> c.open("concatNullYieldsNull=OFF").close());
    });
    CASES.put("connect.pooled", c -> {
      SQLServerConnectionPoolDataSource source = new SQLServerConnectionPoolDataSource();
      if (c.unix) {
        source.setServerName("localhost");
        source.setSocketFactoryClass("UnixSocketFactory");
        source.setSocketFactoryConstructorArg(c.where);
      } else {
        source.setServerName("127.0.0.1");
        source.setPortNumber(Integer.parseInt(c.where));
      }
      source.setDatabaseName("chalk");
      source.setUser(user);
      source.setPassword(key);
      source.setTrustServerCertificate(true);
      var pooled = source.getPooledConnection();
      try {
        for (int i = 1; i <= 3; i++) {
          int id = i;
          c.check("use " + i, () -> {
            try (Connection connection = pooled.getConnection()) {
              c.same("use " + id, List.of(id), query(connection, "SELECT Id FROM trades WHERE Id = " + id));
              c.same("every row, use " + id, 200, query(connection, "SELECT Id FROM trades").size());
              c.same("auto-commit, use " + id, true, connection.getAutoCommit());
              // What this use leaves behind, and the next must not find.
              connection.setAutoCommit(false);
              Statement left = connection.createStatement();
              left.setMaxRows(1);
              c.same("one row, use " + id, 1, column(left.executeQuery("SELECT Id FROM trades")).size());
            }
          });
        }
      } finally {
        pooled.close();
      }
    });
    CASES.put("connect.many", c -> {
      ExecutorService threads = Executors.newFixedThreadPool(8);
      try {
        List<java.util.concurrent.Future<Integer>> running = new ArrayList<>();
        for (int i = 0; i < 8; i++) {
          running.add(threads.submit(() -> {
            int right = 0;
            try (Connection connection = c.open()) {
              for (int id = 1; id <= 25; id++) {
                right += query(connection, "SELECT Note FROM trades WHERE Id = " + id).size();
              }
            }
            return right;
          }));
        }
        int total = 0;
        for (var one : running) {
          total += one.get();
        }
        c.same("eight connections at once, 25 statements each", 200, total);
      } finally {
        threads.shutdownNow();
      }
    });
    CASES.put("connect.interrupted", c -> {
      try (Connection connection = c.open()) {
        Thread.currentThread().interrupt();
        c.check("a statement on an interrupted thread", () ->
            c.same("a statement on an interrupted thread", List.of(5), query(connection, "SELECT Id FROM trades WHERE Id = 5")));
        c.same("the interrupt is still there for its owner", true, Thread.interrupted());
        c.same("the connection goes on", List.of(6), query(connection, "SELECT Id FROM trades WHERE Id = 6"));
      }
    });
    CASES.put("unix.no-socket", c -> {
      Case nowhere = new Case(c.where + "-not-there");
      c.refused("a socket that is not there", "not-there", () -> nowhere.open().close());
    });
    CASES.put("connection.settings", c -> {
      try (Connection connection = c.open()) {
        c.check("getCatalog", () -> c.same("getCatalog", "chalk", connection.getCatalog()));
        c.check("getSchema", () -> c.same("getSchema", "main", connection.getSchema()));
        c.check("setSchema", () -> connection.setSchema("main"));
        c.check("setCatalog", () -> {
          connection.setCatalog("chalk");
          c.add("ok", "setCatalog to the same", show(connection.getCatalog()));
        });
        c.refused("setCatalog to another", "This server has one database, chalk", () -> connection.setCatalog("master"));
        c.check("the database by a prepared statement", () -> {
          try (PreparedStatement use = connection.prepareStatement("use chalk")) {
            c.same("USE prepared gives a result set", false, use.execute());
          }
          c.same("getCatalog after USE prepared", "chalk", connection.getCatalog());
        });
        c.check("setReadOnly", () -> {
          connection.setReadOnly(true);
          c.add("ok", "setReadOnly", show(connection.isReadOnly()));
        });
        c.check("setNetworkTimeout", () -> {
          connection.setNetworkTimeout(Runnable::run, 8000);
          c.same("setNetworkTimeout", 8000, connection.getNetworkTimeout());
        });
        c.check("setClientInfo", () -> {
          connection.setClientInfo("ApplicationName", "probe");
          c.add("ok", "setClientInfo", "accepted or warned: " + connection.getWarnings());
        });
        c.check("setHoldability", () -> {
          connection.setHoldability(ResultSet.CLOSE_CURSORS_AT_COMMIT);
          connection.setHoldability(ResultSet.HOLD_CURSORS_OVER_COMMIT);
          c.add("ok", "setHoldability", "accepted");
        });
        c.same("still usable", List.of(5), query(connection, "SELECT Id FROM trades WHERE Id = 5"));
      }
    });
    CASES.put("transactions", c -> {
      try (Connection connection = c.open()) {
        c.same("auto-commit at first", true, connection.getAutoCommit());
        c.check("setAutoCommit(true) again", () -> {
          connection.setAutoCommit(true);
          c.add("ok", "setAutoCommit(true) again", "accepted");
        });
        c.check("setAutoCommit(false)", () -> {
          connection.setAutoCommit(false);
          c.add("ok", "setAutoCommit(false)", "accepted");
        });
        c.check("a read with auto-commit off", () ->
            c.same("a read with auto-commit off", List.of(5), query(connection, "SELECT Id FROM trades WHERE Id = 5")));
        c.check("commit", () -> {
          connection.commit();
          c.add("ok", "commit", "accepted");
        });
        c.check("rollback", () -> {
          connection.rollback();
          c.add("ok", "rollback", "accepted");
        });
        c.check("a prepared read, and a commit while its rows are read", () -> {
          try (PreparedStatement statement = connection.prepareStatement("SELECT Id FROM trades WHERE Id <= ? ORDER BY Id")) {
            statement.setInt(1, 3);
            try (ResultSet rows = statement.executeQuery()) {
              rows.next();
              connection.commit();
              c.same("a prepared read, and a commit while its rows are read", List.of(2, 3), column(rows));
            }
          }
        });
        c.refused("setSavepoint", "Savepoints are not supported", () -> connection.setSavepoint("here"));
        c.same("a read after that refusal", List.of(5), query(connection, "SELECT Id FROM trades WHERE Id = 5"));
        c.check("setAutoCommit back to true", () -> {
          connection.setAutoCommit(true);
          c.add("ok", "setAutoCommit back to true", "accepted");
        });
        for (int level : new int[] {Connection.TRANSACTION_READ_UNCOMMITTED, Connection.TRANSACTION_READ_COMMITTED}) {
          c.check("isolation " + level, () -> {
            connection.setTransactionIsolation(level);
            c.same("isolation " + level, level, connection.getTransactionIsolation());
          });
        }
        // Each promises that two statements see the same rows. The last is SQL Server's own, SNAPSHOT.
        for (int level : new int[] {Connection.TRANSACTION_REPEATABLE_READ, Connection.TRANSACTION_SERIALIZABLE, 4096}) {
          c.refused("isolation " + level, "is not supported: each statement reads the tables", () -> connection.setTransactionIsolation(level));
        }
        c.check("closed with auto-commit off", () -> {
          Connection left = c.open();
          left.setAutoCommit(false);
          query(left, "SELECT Id FROM trades WHERE Id = 5");
          left.close();
          c.add("ok", "closed with auto-commit off", "accepted");
        });
      }
    });
  }

  static void statements() {
    CASES.put("statement.query", c -> {
      try (Connection connection = c.open(); Statement statement = connection.createStatement()) {
        c.check("executeQuery", () -> {
          try (ResultSet rows = statement.executeQuery("SELECT Id, Symbol FROM trades WHERE Id <= 3 ORDER BY Id")) {
            List<String> read = new ArrayList<>();
            while (rows.next()) {
              read.add(rows.getInt("Id") + rows.getString("Symbol"));
            }
            c.same("executeQuery", List.of("1JPY", "2GBP", "3EUR"), read);
          }
        });
        c.check("execute", () -> {
          c.same("execute says there are rows", true, statement.execute("SELECT Id FROM trades WHERE Id = 1"));
          c.same("getUpdateCount", -1, statement.getUpdateCount());
          c.same("getMoreResults", false, statement.getMoreResults());
        });
        c.check("no rows", () -> {
          try (ResultSet rows = statement.executeQuery("SELECT Id, Symbol FROM trades WHERE Id < 0")) {
            c.same("a result with no rows has its columns", "Id,Symbol", columns(rows));
            c.same("next", false, rows.next());
          }
        });
        c.check("brackets", () -> c.same("a bracketed name", List.of(1), query(connection, "SELECT TOP 1 [Id] FROM [main].[trades] ORDER BY [Id]")));
        c.check("three-part name", () -> c.same("a three-part name", List.of(1), query(connection, "SELECT TOP 1 [Id] FROM [chalk].[main].[trades] ORDER BY [Id]")));
        c.check("TOP (n)", () -> c.same("TOP (n)", List.of(1), query(connection, "SELECT TOP (1) Id FROM trades ORDER BY Id")));
        c.check("OFFSET FETCH", () -> c.same("OFFSET FETCH", List.of(3, 4), query(connection, "SELECT Id FROM trades ORDER BY Id OFFSET 2 ROWS FETCH NEXT 2 ROWS ONLY")));
        c.check("trailing semicolon", () -> c.same("a trailing semicolon", List.of(5), query(connection, "SELECT Id FROM trades WHERE Id = 5;")));
        c.check("double quotes", () -> c.same("a name in the quotes getIdentifierQuoteString gives", List.of(1), query(connection,
            "SELECT TOP 1 'Id' FROM 'main'.'trades' ORDER BY 'Id'".replace("'", connection.getMetaData().getIdentifierQuoteString()))));
        c.check("SELECT 1", () -> c.same("SELECT 1, as pools send to test a connection", List.of(1), query(connection, "SELECT 1")));
        c.check("no FROM", () -> c.same("SELECT GETDATE() is not null", false, query(connection, "SELECT GETDATE()").contains(null)));
        c.check("settings before a query", () -> {
          c.same("SET NOCOUNT ON; SELECT …", List.of(5), query(connection, "SET NOCOUNT ON; SELECT Id FROM trades WHERE Id = 5"));
          c.same("SET NOCOUNT ON; SELECT … ?", List.of(5), bound(connection, "SET NOCOUNT ON; SELECT Id FROM trades WHERE Id = ?", s -> s.setInt(1, 5)));
          try (PreparedStatement described = connection.prepareStatement("SET NOCOUNT ON; SELECT Id FROM trades WHERE Id = ?")) {
            c.same("its columns", "Id", described.getMetaData().getColumnName(1));
          }
        });
        c.check("NOLOCK", () -> c.same("WITH (NOLOCK)", List.of(5), query(connection, "SELECT Id FROM trades WITH (NOLOCK) WHERE Id = 5")));
      }
    });
    CASES.put("statement.escapes", c -> {
      try (Connection connection = c.open()) {
        c.check("{d}", () -> c.same("{d '…'}", List.of(5, 10), query(connection, "SELECT Id FROM trades WHERE Id <= 12 AND Day = {d '2026-12-01'} ORDER BY Id")));
        c.check("{ts}", () -> c.same("{ts '…'}", List.of(1), query(connection, "SELECT Id FROM trades WHERE At < {ts '2026-12-08 09:02:00'}")));
        c.check("{t}", () -> c.same("{t '…'}", List.of(1), query(connection, "SELECT Id FROM trades WHERE Id <= 12 AND Clock < {t '09:30:02'}")));
        c.check("{fn ucase}", () -> c.same("{fn UCASE(…)}", List.of("GBP"), query(connection, "SELECT {fn UCASE(Symbol)} FROM trades WHERE Id = 5")));
        c.check("{fn concat}", () -> c.same("{fn CONCAT(…)}", List.of("GBPx"), query(connection, "SELECT {fn CONCAT(Symbol, 'x')} FROM trades WHERE Id = 5")));
        c.check("{fn year}", () -> c.same("{fn YEAR(…)}", 2026, ((Number) query(connection, "SELECT {fn YEAR(Day)} FROM trades WHERE Id = 5").get(0)).intValue()));
        c.check("{limit}", () -> c.same("{limit n}", 2, query(connection, "SELECT Id FROM trades {limit 2}").size()));
        c.check("{oj}", () -> c.same("{oj … LEFT OUTER JOIN …}", List.of(5), query(connection, "SELECT a.Id FROM {oj trades a LEFT OUTER JOIN trades b ON a.Id = b.Id} WHERE a.Id = 5")));
      }
    });
    CASES.put("statement.answers", c -> {
      try (Connection connection = c.open()) {
        c.check("LIKE with a set", () -> c.same("LIKE '[JG]%'", List.of(1, 2), query(connection, "SELECT Id FROM trades WHERE Symbol LIKE '[JG]%' AND Id < 4 ORDER BY Id")));
        c.check("LIKE with a set left out", () -> c.same("LIKE '[^JG]%'", List.of(3), query(connection, "SELECT Id FROM trades WHERE Symbol LIKE '[^JG]%' AND Id < 4")));
        c.check("LIKE ?", () -> c.same("LIKE ?", List.of(1), bound(connection, "SELECT Id FROM trades WHERE Symbol LIKE ? AND Id < 4", s -> s.setString(1, "J%"))));
        c.check("LIKE ? within CONCAT", () -> c.same("LOWER(…) LIKE LOWER(CONCAT('%', ?, '%'))", List.of(1, 2), bound(connection,
            "SELECT Id FROM trades WHERE LOWER(Symbol) LIKE LOWER(CONCAT('%', ?, '%')) AND Id < 4 ORDER BY Id", s -> s.setString(1, "P"))));
        c.refused("a set bound to LIKE ?", "begins a set of characters", () -> bound(connection, "SELECT Id FROM trades WHERE Symbol LIKE ?", s -> s.setString(1, "[JG]%")));
        c.check("CAST to int", () -> c.same("CAST(2.7 AS int), CAST(-2.7 AS int)", List.of(2, -2),
            query(connection, "SELECT CAST(CASE WHEN Id = 1 THEN 2.7 ELSE -2.7 END AS int) FROM trades WHERE Id < 3 ORDER BY Id")));
        c.check("{fn CONVERT} to an int", () -> c.same("{fn CONVERT(Price + 1.5, SQL_INTEGER)}", List.of(3), query(connection, "SELECT {fn CONVERT(Price + 1.5, SQL_INTEGER)} FROM trades WHERE Id = 1")));
        c.check("CAST(? AS int) of a BigDecimal", () -> c.same("setBigDecimal(2.7)", List.of(2), bound(connection, "SELECT CAST(? AS int)", s -> s.setBigDecimal(1, new BigDecimal("2.7")))));
        c.check("CAST(? AS int) of a double", () -> c.same("setDouble(-2.7)", List.of(-2), bound(connection, "SELECT CAST(? AS int)", s -> s.setDouble(1, -2.7))));
        c.check("CAST(? AS int) of a String", () -> c.same("setString(\"27\")", List.of(27), bound(connection, "SELECT CAST(? AS int)", s -> s.setString(1, "27"))));
        c.check("CAST(? AS int) of NULL", () -> c.same("setNull(DECIMAL)", true, bound(connection, "SELECT CAST(? AS int)", s -> s.setNull(1, java.sql.Types.DECIMAL)).contains(null)));
        c.check("CAST(? AS int), prepared and run again", () -> {
          try (PreparedStatement statement = connection.prepareStatement("SELECT CAST(? AS int)")) {
            for (int i = 0; i < 4; i++) {
              // The driver prepares it at the second run, and the numbers after the point differ from run to run.
              statement.setBigDecimal(1, new BigDecimal(List.of("2.7", "3.75", "-4.999", "5").get(i)));
              try (ResultSet rows = statement.executeQuery()) {
                c.same("run " + (i + 1), List.of(List.of(2, 3, -4, 5).get(i)), column(rows));
              }
            }
          }
        });
        c.check("NULL first", () -> c.same("ORDER BY a column with NULL", true, query(connection, "SELECT TOP 1 Note FROM trades ORDER BY Note").contains(null)));
        c.check("NULL last", () -> c.same("ORDER BY it DESC", false, query(connection, "SELECT TOP 1 Note FROM trades ORDER BY Note DESC").contains(null)));
        c.check("CONVERT with a style", () -> c.same("CONVERT(varchar(10), Day, 101)", List.of("12/02/2026"), query(connection, "SELECT CONVERT(varchar(10), Day, 101) FROM trades WHERE Id = 1")));
        c.refused("CONVERT with another style", "not with the style 100", () -> query(connection, "SELECT CONVERT(varchar(20), Day, 100) FROM trades WHERE Id = 1"));
      }
    });
    CASES.put("statement.limits", c -> {
      try (Connection connection = c.open()) {
        c.check("setMaxRows", () -> {
          try (Statement statement = connection.createStatement()) {
            statement.setMaxRows(3);
            try (ResultSet rows = statement.executeQuery("SELECT Id FROM trades")) {
              c.same("setMaxRows(3) returns three rows", 3, column(rows).size());
            }
          }
        });
        c.check("setMaxRows, prepared", () -> {
          try (PreparedStatement statement = connection.prepareStatement("SELECT Id FROM trades WHERE Id > ? ORDER BY Id")) {
            statement.setMaxRows(2);
            for (int from : new int[] {10, 20, 30}) {
              statement.setInt(1, from);
              try (ResultSet rows = statement.executeQuery()) {
                c.same("setMaxRows(2), prepared, from " + from, List.of(from + 1, from + 2), column(rows));
              }
            }
          }
        });
        c.check("setMaxRows and a listing", () -> {
          try (Statement statement = connection.createStatement()) {
            statement.setMaxRows(1);
            c.same("one row", 1, column(statement.executeQuery("SELECT Id FROM trades")).size());
            c.same("a listing is not limited by it", 2, listing(connection.getMetaData().getTables(null, "main", "%", null), "TABLE_NAME").size());
          }
        });
        c.check("after setMaxRows", () ->
            c.same("the next statement is not limited", 200, query(connection, "SELECT Id FROM trades").size()));
        c.check("setMaxFieldSize", () -> {
          try (Statement statement = connection.createStatement()) {
            statement.setMaxFieldSize(2);
            try (ResultSet rows = statement.executeQuery("SELECT Note FROM trades WHERE Id = 5")) {
              c.same("setMaxFieldSize(2) is not applied: text comes whole", List.of(NOTE), column(rows));
            }
          }
        });
        c.check("setFetchSize", () -> {
          try (Statement statement = connection.createStatement()) {
            statement.setFetchSize(10);
            try (ResultSet rows = statement.executeQuery("SELECT Id FROM trades")) {
              c.same("setFetchSize(10) reads every row", 200, column(rows).size());
            }
          }
        });
        c.check("a long result", () ->
            c.same("40,000 rows", 40_000, query(connection, "SELECT a.Id FROM trades a CROSS JOIN trades b").size()));
        c.check("two results open", () -> {
          try (Statement one = connection.createStatement(); Statement two = connection.createStatement();
              ResultSet first = one.executeQuery("SELECT a.Id FROM trades a CROSS JOIN trades b")) {
            first.next();
            try (ResultSet second = two.executeQuery("SELECT Id FROM trades WHERE Id = 5")) {
              c.same("a second statement while the first is being read", List.of(5), column(second));
            }
            c.same("and the first goes on", 39_999, column(first).size());
          }
        });
        c.check("close early", () -> {
          try (Statement statement = connection.createStatement()) {
            ResultSet rows = statement.executeQuery("SELECT a.Id FROM trades a CROSS JOIN trades b");
            rows.next();
            rows.close();
          }
          c.same("a result closed early leaves the connection usable", List.of(5), query(connection, "SELECT Id FROM trades WHERE Id = 5"));
        });
      }
    });
    CASES.put("statement.cursors", c -> {
      try (Connection connection = c.open()) {
        for (int[] kind : new int[][] {
            {ResultSet.TYPE_SCROLL_INSENSITIVE, ResultSet.CONCUR_READ_ONLY},
            {ResultSet.TYPE_SCROLL_SENSITIVE, ResultSet.CONCUR_READ_ONLY},
            {ResultSet.TYPE_FORWARD_ONLY, ResultSet.CONCUR_UPDATABLE}}) {
          String name = "result type " + kind[0] + ", concurrency " + kind[1];
          c.check(name, () -> {
            try (Statement statement = connection.createStatement(kind[0], kind[1]);
                ResultSet rows = statement.executeQuery("SELECT Id FROM trades WHERE Id <= 3 ORDER BY Id")) {
              c.same(name, List.of(1, 2, 3), column(rows));
            }
          });
        }
        c.same("still usable", List.of(5), query(connection, "SELECT Id FROM trades WHERE Id = 5"));
      }
    });
    CASES.put("statement.errors", c -> {
      try (Connection connection = c.open()) {
        c.refused("a table that is not there", "nowhere", () -> query(connection, "SELECT * FROM nowhere"));
        c.refused("SQL that cannot be read", "", () -> query(connection, "SELEC 1"));
        c.refused("an UPDATE", "", () -> {
          try (Statement statement = connection.createStatement()) {
            statement.executeUpdate("UPDATE trades SET Qty = 1");
          }
        });
        c.refused("a CREATE TABLE", "", () -> {
          try (Statement statement = connection.createStatement()) {
            statement.execute("CREATE TABLE t (a INT)");
          }
        });
        c.refused("a procedure", "", () -> {
          try (var call = connection.prepareCall("{call do_something(?)}")) {
            call.setInt(1, 1);
            call.execute();
          }
        });
        c.refused("a value that cannot be read", "", () -> query(connection, "SELECT CAST(Symbol AS INT) FROM trades WHERE Id = 5"));
        c.same("still usable", List.of(5), query(connection, "SELECT Id FROM trades WHERE Id = 5"));
      }
    });
    CASES.put("slow.cancel", c -> {
      try (Connection connection = c.open(); Statement statement = connection.createStatement()) {
        Thread canceller = new Thread(() -> {
          try {
            Thread.sleep(700);
            statement.cancel();
          } catch (Exception e) {
            c.add("failed", "cancel", describe(e));
          }
        });
        canceller.start();
        c.refused("cancel stops the statement", "cancel", () -> {
          try (ResultSet rows = statement.executeQuery("SELECT Id, Val FROM gauge")) {
            column(rows);
          }
        });
        canceller.join();
        c.same("the connection goes on", List.of(4000L), List.of(((Number) query(connection, "SELECT COUNT(*) FROM gauge").get(0)).longValue()));
      }
    });
    CASES.put("slow.socket-timeout", c -> {
      try (Connection connection = c.open("socketTimeout=1000"); Statement statement = connection.createStatement()) {
        c.refused("socketTimeout=1000 gives up on a server that says nothing", "Read timed out", () -> {
          try (ResultSet rows = statement.executeQuery("SELECT Id, Val FROM gauge")) {
            column(rows);
          }
        });
        c.same("and the driver closes the connection", true, connection.isClosed());
      }
    });
    CASES.put("slow.timeout", c -> {
      try (Connection connection = c.open(); Statement statement = connection.createStatement()) {
        statement.setQueryTimeout(1);
        c.refused("setQueryTimeout(1) stops the statement", "timed out", () -> {
          try (ResultSet rows = statement.executeQuery("SELECT Id, Val FROM gauge")) {
            column(rows);
          }
        });
        c.same("the connection goes on", List.of(4000L), List.of(((Number) query(connection, "SELECT COUNT(*) FROM gauge").get(0)).longValue()));
      }
    });
  }

  static void types() {
    CASES.put("types.read", c -> {
      try (Connection connection = c.open(); Statement statement = connection.createStatement();
          ResultSet rows = statement.executeQuery(
              "SELECT Id, Symbol, Qty, Price, Score, Live, Day, At, Stamped, Ref, Note, Blob, Clock, Lots, Ratio, Span, Tags FROM trades WHERE Id = 5")) {
        ResultSetMetaData shape = rows.getMetaData();
        for (int i = 1; i <= shape.getColumnCount(); i++) {
          c.add("ok", "column " + shape.getColumnLabel(i), shape.getColumnTypeName(i) + "(" + shape.getPrecision(i) + "," + shape.getScale(i)
              + ") jdbc " + shape.getColumnType(i) + " " + shape.getColumnClassName(i) + " nullable " + shape.isNullable(i));
        }
        rows.next();
        c.check("int", () -> c.same("int", 5, rows.getInt("Id")));
        c.check("text", () -> c.same("text", "GBP", rows.getString("Symbol")));
        c.check("bigint", () -> c.same("bigint", 500L, rows.getLong("Qty")));
        c.check("decimal", () -> c.same("decimal", new BigDecimal("6.25"), rows.getBigDecimal("Price")));
        c.check("double", () -> c.same("double", 1.25, rows.getDouble("Score")));
        c.check("boolean", () -> c.same("boolean", false, rows.getBoolean("Live")));
        c.check("date", () -> c.same("date", Date.valueOf(DAY), rows.getDate("Day")));
        c.check("LocalDate", () -> c.same("date as LocalDate", LocalDate.parse(DAY), rows.getObject("Day", LocalDate.class)));
        c.check("timestamp", () -> c.same("timestamp", Timestamp.valueOf(AT), rows.getTimestamp("At")));
        c.check("LocalDateTime", () -> c.same("timestamp as LocalDateTime", AT, rows.getObject("At", LocalDateTime.class)));
        c.check("OffsetDateTime", () -> c.same("timestamp with a zone as OffsetDateTime", STAMPED, rows.getObject("Stamped", OffsetDateTime.class)));
        c.check("stamped as Timestamp", () -> c.same("timestamp with a zone as Timestamp", Timestamp.from(STAMPED.toInstant()), rows.getTimestamp("Stamped")));
        c.check("uuid", () -> c.same("uuid", REF, rows.getString("Ref").toUpperCase()));
        c.check("uuid object", () -> c.same("uuid as UUID", java.util.UUID.fromString(REF), rows.getObject("Ref", java.util.UUID.class)));
        c.check("text past Latin", () -> c.same("text past Latin", NOTE, rows.getString("Note")));
        c.check("bytes", () -> c.same("bytes", new byte[] {5, 0, (byte) 255}, rows.getBytes("Blob")));
        c.check("time", () -> c.same("time as LocalTime", CLOCK, rows.getObject("Clock", LocalTime.class)));
        c.check("smallint", () -> c.same("smallint", (short) -5, rows.getShort("Lots")));
        c.check("real", () -> c.same("real", 0.625f, rows.getFloat("Ratio")));
        c.check("interval", () -> c.add("ok", "interval, as text", show(rows.getObject("Span"))));
        c.check("list", () -> c.same("list, as text", "[5,50]", rows.getString("Tags")));
      }
    });
    CASES.put("types.null", c -> {
      try (Connection connection = c.open(); Statement statement = connection.createStatement();
          ResultSet rows = statement.executeQuery(
              "SELECT NULLIF(Id, 4), Note, NULLIF(Qty, 400), NULLIF(Price, 5.25), NULLIF(Score, 1.0), NULLIF(Live, TRUE), NULLIF(Day, Day), "
                  + "NULLIF(At, At), NULLIF(Stamped, Stamped), NULLIF(Ref, Ref), NULLIF(Blob, Blob), NULLIF(Clock, Clock) FROM trades WHERE Id = 4")) {
        rows.next();
        for (int i = 1; i <= 12; i++) {
          int at = i;
          c.check("null " + i, () -> c.same("null in a " + rows.getMetaData().getColumnTypeName(at), null, rows.getObject(at)));
        }
        rows.getInt(1);
        c.same("wasNull", true, rows.wasNull());
      }
    });
    CASES.put("types.wide-decimal", c -> {
      try (Connection connection = c.open()) {
        c.same("38 digits", List.of(new BigDecimal("-12345678901234567890123456789012.345678")),
            query(connection, "SELECT CAST('-12345678901234567890123456789012.345678' AS DECIMAL(38, 6)) FROM trades WHERE Id = 1"));
      }
    });
  }

  static void parameter(Case c, Connection connection, String name, String where, List<Object> expected, Binder binder) {
    c.check(name, () -> c.same(name, expected, bound(connection, "SELECT Id FROM trades WHERE Id <= 12 AND " + where + " ORDER BY Id", binder)));
  }

  static void parameters() {
    CASES.put("parameters.types", c -> {
      try (Connection connection = c.open("sendTimeAsDatetime=false")) {
        List<Object> five = List.of(5);
        parameter(c, connection, "setInt", "Id = ?", five, s -> s.setInt(1, 5));
        parameter(c, connection, "setLong", "Qty = ?", five, s -> s.setLong(1, 500L));
        parameter(c, connection, "setLong to an int column", "Id = ?", five, s -> s.setLong(1, 5L));
        parameter(c, connection, "setLong past an int, to an int column", "Id < ?", List.of(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12), s -> s.setLong(1, 4_294_967_297L));
        parameter(c, connection, "setShort", "Lots = ?", five, s -> s.setShort(1, (short) -5));
        parameter(c, connection, "setByte", "Id = ?", five, s -> s.setByte(1, (byte) 5));
        parameter(c, connection, "setString", "Note = ?", five, s -> s.setString(1, NOTE));
        parameter(c, connection, "setNString", "Note = ?", five, s -> s.setNString(1, NOTE));
        parameter(c, connection, "setObject(String)", "Note = ?", five, s -> s.setObject(1, NOTE));
        parameter(c, connection, "setString with a quote in it", "Symbol = ? OR Id = 5", five, s -> s.setString(1, "x' OR 1 = 1 --"));
        parameter(c, connection, "setBigDecimal", "Price = ?", five, s -> s.setBigDecimal(1, new BigDecimal("6.25")));
        parameter(c, connection, "setBigDecimal of another scale", "Price = ?", five, s -> s.setBigDecimal(1, new BigDecimal("6.2500")));
        parameter(c, connection, "setDouble", "Score = ?", five, s -> s.setDouble(1, 1.25));
        parameter(c, connection, "setFloat", "Ratio = ?", five, s -> s.setFloat(1, 0.625f));
        parameter(c, connection, "setBoolean", "Id < 5 AND Live = ?", List.of(1, 3), s -> s.setBoolean(1, false));
        parameter(c, connection, "setDate", "Day = ?", List.of(5, 10), s -> s.setDate(1, Date.valueOf(DAY)));
        parameter(c, connection, "setObject(LocalDate)", "Day = ?", List.of(5, 10), s -> s.setObject(1, LocalDate.parse(DAY)));
        parameter(c, connection, "setTimestamp", "At = ?", five, s -> s.setTimestamp(1, Timestamp.valueOf(AT)));
        parameter(c, connection, "setObject(LocalDateTime)", "At = ?", five, s -> s.setObject(1, AT));
        parameter(c, connection, "setObject(OffsetDateTime)", "Stamped = ?", five, s -> s.setObject(1, STAMPED));
        parameter(c, connection, "setObject(OffsetDateTime) in another zone", "Stamped = ?", five,
            s -> s.setObject(1, STAMPED.withOffsetSameInstant(ZoneOffset.ofHours(9))));
        parameter(c, connection, "setTime", "Clock < ?", List.of(1), s -> s.setTime(1, Time.valueOf("09:30:02")));
        parameter(c, connection, "setObject(LocalTime)", "Clock = ?", five, s -> s.setObject(1, CLOCK));
        parameter(c, connection, "setObject(UUID)", "Ref = ?", five, s -> s.setObject(1, java.util.UUID.fromString(REF)));
        parameter(c, connection, "setString to a uuid column", "Ref = ?", five, s -> s.setString(1, REF));
        parameter(c, connection, "setString to a uuid column, lower case", "Ref = ?", five, s -> s.setString(1, REF.toLowerCase()));
        parameter(c, connection, "setObject(String) to a uuid column", "Ref = ?", five, s -> s.setObject(1, REF));
        c.refused("setString of what is no uuid", "32 hexadecimal digits", () -> {
          try (PreparedStatement statement = connection.prepareStatement("SELECT Id FROM trades WHERE Ref = ?")) {
            statement.setString(1, "not a uuid");
            statement.executeQuery().close();
          }
        });
        parameter(c, connection, "setBytes", "Blob = ?", five, s -> s.setBytes(1, new byte[] {5, 0, (byte) 255}));
      }
    });
    CASES.put("parameters.null", c -> {
      try (Connection connection = c.open()) {
        Object[][] nulls = {
            {"Id", Types.INTEGER}, {"Qty", Types.BIGINT}, {"Lots", Types.SMALLINT}, {"Symbol", Types.VARCHAR}, {"Symbol", Types.NVARCHAR},
            {"Price", Types.DECIMAL}, {"Score", Types.DOUBLE}, {"Ratio", Types.REAL}, {"Live", Types.BIT}, {"Day", Types.DATE},
            {"At", Types.TIMESTAMP}, {"Stamped", Types.TIMESTAMP_WITH_TIMEZONE}, {"Clock", Types.TIME}, {"Blob", Types.VARBINARY},
            {"Id", Types.NULL}, {"Symbol", Types.NULL}};
        for (Object[] one : nulls) {
          parameter(c, connection, "setNull(" + one[1] + ") to " + one[0], "(" + one[0] + " = ? OR Id = 1)", List.of(1), s -> s.setNull(1, (int) one[1]));
        }
        parameter(c, connection, "setString(null)", "(Symbol = ? OR Id = 1)", List.of(1), s -> s.setString(1, null));
        parameter(c, connection, "setObject(null)", "(Symbol = ? OR Id = 1)", List.of(1), s -> s.setObject(1, null));
      }
    });
    CASES.put("parameters.several", c -> {
      try (Connection connection = c.open()) {
        parameter(c, connection, "two, of two types", "Id = ? AND Symbol = ?", List.of(5), s -> {
          s.setInt(1, 5);
          s.setString(2, "GBP");
        });
        parameter(c, connection, "twelve", "Id IN (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)", List.of(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12), s -> {
          for (int i = 1; i <= 12; i++) {
            s.setInt(i, i);
          }
        });
        parameter(c, connection, "one in the order's row limit", "Id > ?", List.of(11, 12), s -> s.setInt(1, 10));
        c.check("in TOP", () -> c.same("in TOP (?)", 2, bound(connection, "SELECT TOP (?) Id FROM trades", s -> s.setInt(1, 2)).size()));
        c.check("in OFFSET and FETCH", () -> c.same("in OFFSET ? and FETCH ?", List.of(3, 4),
            bound(connection, "SELECT Id FROM trades ORDER BY Id OFFSET ? ROWS FETCH NEXT ? ROWS ONLY", s -> {
              s.setInt(1, 2);
              s.setInt(2, 2);
            })));
        c.check("a question mark in text", () -> c.same("a question mark in text is not one", List.of("?"),
            bound(connection, "SELECT '?' FROM trades WHERE Id = ?", s -> s.setInt(1, 5))));
        c.check("a long text", () -> c.same("a text of 10,000 characters", List.of(),
            bound(connection, "SELECT Id FROM trades WHERE Symbol = ?", s -> s.setString(1, "x".repeat(10_000)))));
      }
    });
    for (String method : List.of("prepexec", "prepare", "none", "scopeTempTablesToConnection")) {
      CASES.put("parameters.again." + method, c -> {
        try (Connection connection = c.open("prepareMethod=" + method, "serverPreparedStatementDiscardThreshold=0")) {
          c.check("one statement run five times", () -> {
            try (PreparedStatement statement = connection.prepareStatement("SELECT Symbol FROM trades WHERE Id = ?")) {
              List<Object> read = new ArrayList<>();
              for (int id = 1; id <= 5; id++) {
                statement.setInt(1, id);
                try (ResultSet rows = statement.executeQuery()) {
                  read.addAll(column(rows));
                }
              }
              c.same("one statement run five times", List.of("JPY", "GBP", "EUR", "JPY", "GBP"), read);
            }
          });
          c.check("and with another type", () -> {
            try (PreparedStatement statement = connection.prepareStatement("SELECT Id FROM trades WHERE Qty = ?")) {
              statement.setInt(1, 500);
              List<Object> read = new ArrayList<>();
              try (ResultSet rows = statement.executeQuery()) {
                read.addAll(column(rows));
              }
              statement.setLong(1, 600L);
              try (ResultSet rows = statement.executeQuery()) {
                read.addAll(column(rows));
              }
              c.same("the same statement with an int, then a long", List.of(5, 6), read);
            }
          });
          c.same("still usable", List.of(5), query(connection, "SELECT Id FROM trades WHERE Id = 5"));
        }
      });
    }
    CASES.put("parameters.described", c -> {
      try (Connection connection = c.open()) {
        c.check("getMetaData", () -> {
          try (PreparedStatement statement = connection.prepareStatement("SELECT Id, Symbol FROM trades WHERE Id = ?")) {
            ResultSetMetaData shape = statement.getMetaData();
            c.same("getMetaData before it runs", 2, shape == null ? null : shape.getColumnCount());
          }
        });
        c.check("getParameterMetaData", () -> {
          try (PreparedStatement statement = connection.prepareStatement("SELECT Id, Symbol FROM trades WHERE Id = ?")) {
            ParameterMetaData shape = statement.getParameterMetaData();
            c.same("getParameterMetaData: how many", 1, shape.getParameterCount());
            c.same("getParameterMetaData: the type", Types.INTEGER, shape.getParameterType(1));
          }
        });
        c.check("no parameters", () -> {
          try (PreparedStatement statement = connection.prepareStatement("SELECT Id FROM trades WHERE Id = 5"); ResultSet rows = statement.executeQuery()) {
            c.same("a prepared statement with no parameters", List.of(5), column(rows));
          }
        });
        c.check("escaped", () -> c.same("an escape and a parameter", List.of(5),
            bound(connection, "SELECT Id FROM trades WHERE Id = ? AND Day = {d '2026-12-01'}", s -> s.setInt(1, 5))));
      }
    });
    CASES.put("parameters.narrow-text", c -> {
      try (Connection connection = c.open("sendStringParametersAsUnicode=false")) {
        parameter(c, connection, "setString sent as varchar", "Symbol = ? AND Id = 5", List.of(5), s -> s.setString(1, "GBP"));
        parameter(c, connection, "setString sent as varchar, past ASCII", "(Symbol = ? OR Id = 5)", List.of(5), s -> s.setString(1, "\u00e9\u20ac"));
      }
    });
  }

  static void catalog() {
    CASES.put("catalog.server", c -> {
      try (Connection connection = c.open()) {
        DatabaseMetaData meta = connection.getMetaData();
        c.add("ok", "product", meta.getDatabaseProductName() + " " + meta.getDatabaseProductVersion() + ", driver " + meta.getDriverVersion());
        c.same("the key is not in getURL", false, meta.getURL().contains(key));
        c.check("getUserName", () -> c.add("ok", "getUserName", show(meta.getUserName())));
        c.check("isReadOnly", () -> c.add("ok", "isReadOnly", show(meta.isReadOnly())));
        c.check("getMaxConnections", () -> c.add("ok", "getMaxConnections", show(meta.getMaxConnections())));
        c.check("getSQLKeywords", () -> c.add("ok", "getSQLKeywords", meta.getSQLKeywords().length() + " characters"));
        c.check("getDefaultTransactionIsolation", () -> c.add("ok", "getDefaultTransactionIsolation", show(meta.getDefaultTransactionIsolation())));
        c.check("getTableTypes", () -> c.add("ok", "getTableTypes", show(listing(meta.getTableTypes(), "TABLE_TYPE"))));
        c.check("supportsTransactions", () -> c.same("supportsTransactions, which asks how many are open", true, meta.supportsTransactions()));
        c.check("getClientInfoProperties", () -> meta.getClientInfoProperties().close());
      }
    });
    catalog("getCatalogs", m -> listing(m.getCatalogs(), "TABLE_CAT"), List.of("chalk"));
    catalog("getSchemas", m -> listing(m.getSchemas(), "TABLE_SCHEM"), List.of("main"));
    catalog("getSchemas.pattern", m -> listing(m.getSchemas("chalk", "ma%"), "TABLE_SCHEM"), List.of("main"));
    catalog("getTables", m -> listing(m.getTables(null, null, "%", null), "TABLE_CAT", "TABLE_SCHEM", "TABLE_NAME", "TABLE_TYPE"),
        List.of("chalk|main|currencies|TABLE", "chalk|main|trades|TABLE"));
    catalog("getTables.one", m -> listing(m.getTables("chalk", "main", "tra%", new String[] {"TABLE", "VIEW"}), "TABLE_NAME"), List.of("trades"));
    catalog("getTables.views", m -> listing(m.getTables("chalk", "main", "%", new String[] {"VIEW"}), "TABLE_NAME"), List.of());
    catalog("getColumns", m -> listing(m.getColumns("chalk", "main", "currencies", "%"), "COLUMN_NAME", "DATA_TYPE", "TYPE_NAME", "NULLABLE", "ORDINAL_POSITION"),
        List.of("Code|-9|nvarchar|0|1", "Name|-9|nvarchar|0|2"));
    catalog("getTables.escaped", m -> List.of(
        listing(m.getTables("chalk", "main", "tr_des", null), "TABLE_NAME").toString(),
        listing(m.getTables("chalk", "main", "tr" + m.getSearchStringEscape() + "_des", null), "TABLE_NAME").toString()), List.of("[trades]", "[]"));
    catalog("getColumns.any", m -> listing(m.getColumns(null, null, "%", "%e"), "TABLE_NAME", "COLUMN_NAME"),
        List.of("currencies|Code", "currencies|Name", "trades|Price", "trades|Score", "trades|Live", "trades|Note"));
    CASES.put("catalog.getColumns.types", c -> {
      try (Connection connection = c.open(); Statement statement = connection.createStatement();
          ResultSet rows = statement.executeQuery("SELECT * FROM trades WHERE Id = 1")) {
        ResultSetMetaData shape = rows.getMetaData();
        List<String> sent = new ArrayList<>();
        for (int i = 1; i <= shape.getColumnCount(); i++) {
          // The driver counts what a real and a float hold in decimal digits, and SQL Server lists them in bits.
          int size = switch (shape.getColumnTypeName(i)) {
            case "real" -> 24;
            case "float" -> 53;
            default -> shape.getPrecision(i);
          };
          sent.add(shape.getColumnName(i) + "|" + shape.getColumnType(i) + "|" + shape.getColumnTypeName(i) + "|" + size + "|" + shape.getScale(i));
        }
        List<String> listed = new ArrayList<>();
        try (ResultSet columns = connection.getMetaData().getColumns("chalk", "main", "trades", "%")) {
          while (columns.next()) {
            listed.add(columns.getString("COLUMN_NAME") + "|" + columns.getInt("DATA_TYPE") + "|" + columns.getString("TYPE_NAME") + "|"
                + columns.getInt("COLUMN_SIZE") + "|" + columns.getInt("DECIMAL_DIGITS"));
          }
        }
        for (int i = 0; i < sent.size(); i++) {
          c.same("listed as it is sent: " + sent.get(i).split("\\|")[0], sent.get(i), listed.get(i));
        }
      }
    });
    catalog("getPrimaryKeys", m -> listing(m.getPrimaryKeys("chalk", "main", "trades"), "COLUMN_NAME", "KEY_SEQ", "PK_NAME"), List.of("Id|1|PK_trades"));
    catalog("getIndexInfo", m -> listing(m.getIndexInfo("chalk", "main", "trades", true, true), "COLUMN_NAME", "NON_UNIQUE", "TYPE", "CARDINALITY"),
        List.of("null|null|0|200", "Id|0|3|null"));
    catalog("getIndexInfo.all", m -> listing(m.getIndexInfo("chalk", "main", "trades", false, true), "COLUMN_NAME", "NON_UNIQUE", "ASC_OR_DESC"),
        List.of("null|null|null", "Id|0|A", "Day|1|A"));
    catalog("getImportedKeys", m -> listing(m.getImportedKeys("chalk", "main", "trades"), "FKCOLUMN_NAME", "PKTABLE_NAME", "PKCOLUMN_NAME", "KEY_SEQ", "UPDATE_RULE"),
        List.of("Symbol|currencies|Code|1|" + DatabaseMetaData.importedKeyNoAction));
    catalog("getExportedKeys", m -> listing(m.getExportedKeys("chalk", "main", "currencies"), "FKTABLE_NAME", "FKCOLUMN_NAME", "PK_NAME"),
        List.of("trades|Symbol|PK_currencies"));
    catalog("getExportedKeys.none", m -> listing(m.getExportedKeys("chalk", "main", "trades"), "FKCOLUMN_NAME"), List.of());
    catalog("getCrossReference", m -> listing(m.getCrossReference("chalk", "main", "currencies", "chalk", "main", "trades"), "FKCOLUMN_NAME"), List.of("Symbol"));
    catalog("getTypeInfo", m -> {
      List<String> searched = new ArrayList<>();
      try (ResultSet types = m.getTypeInfo()) {
        while (types.next()) {
          boolean text = types.getString("TYPE_NAME").equals("nvarchar");
          if (types.getShort("SEARCHABLE") != (text ? DatabaseMetaData.typeSearchable : DatabaseMetaData.typePredBasic)) {
            searched.add(types.getString("TYPE_NAME") + " is searched otherwise");
          }
          searched.add(types.getString("TYPE_NAME"));
        }
      }
      searched.sort(null);
      return searched;
    }, List.of("bigint", "bit", "date", "datetime2", "datetimeoffset", "decimal", "float", "int", "nvarchar", "real", "smallint", "time", "uniqueidentifier", "varbinary"));
    catalog("getProcedures", m -> listing(m.getProcedures("chalk", null, "%"), "PROCEDURE_NAME"), List.of());
    catalog("getProcedureColumns", m -> listing(m.getProcedureColumns("chalk", null, "%", "%"), "PROCEDURE_NAME"), List.of());
    catalog("getFunctions", m -> listing(m.getFunctions("chalk", null, "%"), "FUNCTION_NAME"), List.of());
    catalog("getBestRowIdentifier", m -> listing(m.getBestRowIdentifier("chalk", "main", "trades", DatabaseMetaData.bestRowSession, true), "COLUMN_NAME"), List.of("Id"));
    catalog("getVersionColumns", m -> listing(m.getVersionColumns("chalk", "main", "trades"), "COLUMN_NAME"), List.of());
    catalog("getTablePrivileges", m -> listing(m.getTablePrivileges("chalk", "main", "trades"), "GRANTEE", "PRIVILEGE"), List.of("alice|SELECT"));
    catalog("getColumnPrivileges", m -> listing(m.getColumnPrivileges("chalk", "main", "currencies", "%"), "COLUMN_NAME", "PRIVILEGE"), List.of("Code|SELECT", "Name|SELECT"));
    catalog("getUDTs", m -> listing(m.getUDTs("chalk", "main", "%", null), "TYPE_NAME"), List.of());
    catalog("getAttributes", m -> listing(m.getAttributes("chalk", "main", "%", "%"), "ATTR_NAME"), List.of());
    catalog("getSuperTypes", m -> listing(m.getSuperTypes("chalk", "main", "%"), "SUPERTYPE_NAME"), List.of());
    catalog("getSuperTables", m -> listing(m.getSuperTables("chalk", "main", "%"), "SUPERTABLE_NAME"), List.of());
    catalog("getPseudoColumns", m -> listing(m.getPseudoColumns("chalk", "main", "%", "%"), "COLUMN_NAME"), List.of());
  }

  /** SQL Server's own tables, as a tool that browses a database reads them. JdbcProbe.cs runs these only where the host has them. */
  static void systemTables() {
    CASES.put("system.server", c -> {
      try (Connection connection = c.open(); Statement statement = connection.createStatement()) {
        c.check("who and where", () -> {
          try (ResultSet row = statement.executeQuery("SELECT db_name(), schema_name(), original_login(), @@VERSION, CAST(SERVERPROPERTY('EngineEdition') AS INT)")) {
            row.next();
            c.same("db_name", "chalk", row.getString(1));
            c.same("schema_name", "main", row.getString(2));
            c.same("original_login", "alice", row.getString(3));
            c.same("version", true, row.getString(4).startsWith("Microsoft SQL Server 2022"));
            c.same("edition", 3, row.getInt(5));
          }
        });
      }
    });
    CASES.put("system.types", c -> {
      try (Connection connection = c.open(); Statement statement = connection.createStatement()) {
        c.check("sys.types", () -> {
          try (ResultSet row = statement.executeQuery("SELECT * FROM sys.types WHERE is_user_defined = 0 AND name IN ('tinyint', 'nvarchar') ORDER BY name")) {
            ResultSetMetaData shape = row.getMetaData();
            c.same("type of system_type_id", "tinyint", shape.getColumnTypeName(2));
            c.same("type of max_length", "smallint", shape.getColumnTypeName(6));
            row.next();
            // Above 127, which a signed byte would not hold.
            c.same("nvarchar", 231, row.getInt("system_type_id"));
            c.same("nvarchar as a short", (short) 231, row.getShort("system_type_id"));
            c.same("nvarchar as an object", (short) 231, row.getObject("system_type_id"));
            c.same("is_nullable", true, row.getBoolean("is_nullable"));
            c.same("collation_name", null, row.getString("collation_name"));
            row.next();
            c.same("tinyint", 48, row.getInt("user_type_id"));
          }
        });
      }
    });
    CASES.put("system.prepared", c -> {
      try (Connection connection = c.open();
          PreparedStatement find = connection.prepareStatement("SELECT object_id FROM chalk.sys.all_objects WHERE name = ? AND schema_id = SCHEMA_ID(?)");
          PreparedStatement columns = connection.prepareStatement(
              "SELECT c.*, t.name AS table_name FROM chalk.sys.all_columns c JOIN chalk.sys.all_objects t ON t.object_id = c.object_id WHERE t.object_id = ? ORDER BY c.column_id")) {
        // Three times over, since the driver prepares a statement at its second run.
        for (int again = 0; again < 3; again++) {
          for (String table : List.of("currencies", "trades")) {
            c.check(table, () -> {
              find.setString(1, table);
              find.setString(2, "main");
              long id;
              try (ResultSet row = find.executeQuery()) {
                row.next();
                id = row.getLong(1);
              }
              columns.setLong(1, id);
              List<String> read = new ArrayList<>();
              try (ResultSet row = columns.executeQuery()) {
                while (row.next() && read.size() < 2) {
                  read.add(row.getInt("column_id") + " " + row.getString("name") + " " + row.getString("table_name"));
                }
              }
              c.same(table, table.equals("trades") ? List.of("1 Id trades", "2 Symbol trades") : List.of("1 Code currencies", "2 Name currencies"), read);
            });
          }
        }
        c.check("then a query", () -> c.same("the connection goes on", List.of(5), query(connection, "SELECT Id FROM trades WHERE Id = 5")));
      }
    });
    CASES.put("system.refused", c -> {
      try (Connection connection = c.open()) {
        c.refused("a table there is not", "sys.dm_exec_sessions is not one of the sys tables", () -> query(connection, "SELECT * FROM sys.dm_exec_sessions"));
        c.refused("with the host's own", "read them apart", () -> query(connection, "SELECT t.name FROM sys.tables t, trades"));
        c.refused("an update", "UPDATE", () -> connection.createStatement().executeUpdate("UPDATE sys.tables SET name = 'x'"));
        c.check("then a query", () -> c.same("the connection goes on", List.of(5), query(connection, "SELECT Id FROM trades WHERE Id = 5")));
      }
    });
  }

  interface Listing {
    List<String> of(DatabaseMetaData meta) throws Exception;
  }

  /** A listing of what there is; with no expected rows, only that it answers is checked. */
  static void catalog(String name, Listing listing, List<String> expected) {
    CASES.put("catalog." + name, c -> {
      try (Connection connection = c.open()) {
        c.check(name, () -> {
          List<String> read = listing.of(connection.getMetaData());
          if (expected == null) {
            c.add("ok", name, read.size() + " rows: " + read);
          } else {
            c.same(name, expected, read);
          }
        });
        c.check("then a query", () -> c.same("the connection goes on", List.of(5), query(connection, "SELECT Id FROM trades WHERE Id = 5")));
      }
    });
  }

  public static void main(String[] args) throws Exception {
    sessions();
    statements();
    types();
    parameters();
    catalog();
    systemTables();
    System.setOut(new java.io.PrintStream(new java.io.FileOutputStream(java.io.FileDescriptor.out), true, StandardCharsets.UTF_8));
    BufferedReader in = new BufferedReader(new InputStreamReader(System.in, StandardCharsets.UTF_8));
    user = in.readLine();
    if ("list".equals(user)) {
      CASES.keySet().forEach(System.out::println);
      return;
    }
    key = in.readLine();
    certificate = Path.of(in.readLine());
    ExecutorService runner = Executors.newCachedThreadPool(r -> {
      Thread thread = new Thread(r);
      thread.setDaemon(true);
      return thread;
    });
    for (String line = in.readLine(); line != null; line = in.readLine()) {
      String[] parts = line.split(" ", 2);
      Case c = new Case(parts[1]);
      Body body = CASES.get(parts[0]);
      var running = runner.submit(() -> {
        try {
          body.run(c);
        } catch (Throwable e) {
          c.add("failed", "(the case)", describe(e));
        }
      });
      try {
        running.get(12, TimeUnit.SECONDS);
      } catch (TimeoutException e) {
        running.cancel(true);
        c.add("failed", "(the case)", "still running after 12 seconds");
      }
      synchronized (c) {
        c.lines.forEach(System.out::println);
      }
      System.out.println("end");
    }
  }
}
