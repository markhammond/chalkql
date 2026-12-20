using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using Chalk.Catalog;
using Chalk.Ir;
using Chalk.Sample.Blotter.Live;
using Chalk.Sources;
using Chalk.Sources.Ado;
using Npgsql;

namespace Chalk.Sample.Blotter.Postgres;

/// <summary>The blotter's database in PostgreSQL, at a connection string, read through plain ADO.NET.</summary>
/// <remarks>
///     Every read goes through a <see cref="DbDataSource" />, ADO.NET's connection factory, whose
///     connections carry a time limit as PostgreSQL's own <c>statement_timeout</c>, one limit per role
///     (D397). ChalkQL's source opens its connections from one whose limit is a backstop,
///     <see cref="Backstop" />, and leaves the limit to the connection; the page's deadline is the host's
///     own token, so the backstop stops only a statement that escapes it, and ChalkQL reports it as the
///     connection's. The estimates are the provider's own reads, and their data sources carry the page's
///     limit itself. A read past a limit is stopped by the server, freeing its workers too. Npgsql is
///     named only where a data source is built; the seed, the market's writers and the oracle connect
///     without a limit, because building an index takes longer.
/// </remarks>
public sealed class PostgresBlotterProvider : IBlotterProvider
{
    /// <summary>
    ///     How long the server lets one of ChalkQL's statements run: a backstop behind the page's own
    ///     deadline, which the host keeps.
    /// </summary>
    public static readonly TimeSpan Backstop = TimeSpan.FromSeconds(30);

    /// <summary>An order version's columns as the database holds them: times to the microsecond.</summary>
    private static readonly ColumnDescriptor[] OrderColumns =
    [
        Column("order_id", ChalkType.Uuid()),
        Column("version", ChalkType.Int32()),
        Column("event_time", ChalkType.Timestamp(6)),
        Column("order_time", ChalkType.Timestamp(6)),
        Column("cl_ord_id", ChalkType.String()),
        Column("client", ChalkType.String()),
        Column("region", ChalkType.String()),
        Column("channel", ChalkType.String()),
        Column("instrument", ChalkType.String()),
        Column("side", ChalkType.String()),
        Column("qty", ChalkType.Float64()),
        Column("filled_qty", ChalkType.Float64()),
        Column("avg_price", ChalkType.Float64()),
        Column("filled_amt", ChalkType.Float64()),
        Column("markup_bps", ChalkType.Float64()),
        Column("status", ChalkType.String())
    ];

    private static readonly ColumnDescriptor[] FillColumns =
    [
        Column("fill_id", ChalkType.Uuid()),
        Column("order_id", ChalkType.Uuid()),
        Column("event_time", ChalkType.Timestamp(6)),
        Column("cl_ord_id", ChalkType.String()),
        Column("client", ChalkType.String()),
        Column("region", ChalkType.String()),
        Column("channel", ChalkType.String()),
        Column("instrument", ChalkType.String()),
        Column("side", ChalkType.String()),
        Column("qty", ChalkType.Float64()),
        Column("price", ChalkType.Float64()),
        Column("amt", ChalkType.Float64()),
        Column("mid", ChalkType.Float64()),
        Column("markup_bps", ChalkType.Float64())
    ];

    private readonly string _connectionString;
    private readonly NpgsqlDataSource _backstopped;
    private readonly ConcurrentDictionary<TimeSpan, NpgsqlDataSource> _limited = new();

    /// <param name="connectionString">The database, its tables found in the <c>blotter</c> schema.</param>
    public PostgresBlotterProvider(string connectionString)
    {
        _connectionString = connectionString;

        // Only the server's limit is set: Npgsql's own command and connect timeouts stay as the
        // connection string has them, and ChalkQL sets none.
        _backstopped = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(connectionString)
        {
            Options = string.Create(CultureInfo.InvariantCulture,
                $"-c statement_timeout={(long)Backstop.TotalMilliseconds}")
        }.ConnectionString);
    }

    public string Name => "PostgreSQL";

    public DatabaseReads Open(TableRows rows, TimeSpan timeLimit)
    {
        var reading = Limited(timeLimit);

        // The tables' text is collated "C", so the database sorts and compares strings byte by byte,
        // as the host does; told so, ChalkQL pushes sorts and ranges on text down.
        var profile = DialectProfiles.PostgreSql.With(StringCollation.Binary);
        var source = new AdoSourceBuilder("db", _backstopped.CreateConnection, "blotter")
            .Dialect(profile)
            .Capabilities(AdoCapabilities.For(profile))

            // Declared rather than discovered, with the indexes and the sizes the planner prices by.
            // ChalkQL's schema is the database's, because a pushed query names a table by its
            // catalog name (F273).
            .AddTable("orders_current", OrderColumns, configure: t => t
                .UniqueKey("order_id")
                .Index("orders_current_newest", false, "order_time", "order_id")
                .RowCount(rows.Orders))
            .AddTable("order_versions", OrderColumns, configure: t => t
                .UniqueKey("order_id", "version")
                .Index("order_versions_recent", false, "event_time")
                .RowCount(rows.Versions))
            .AddTable("fills", FillColumns, configure: t => t
                .UniqueKey("fill_id")
                .Index("fills_by_order", false, "order_id")
                .Index("fills_newest", false, "event_time", "fill_id")
                .RowCount(rows.Fills))
            .Build();
        return new DatabaseReads(source, new PostgresExplain(reading, Limited));
    }

    public async ValueTask DisposeAsync()
    {
        await _backstopped.DisposeAsync().ConfigureAwait(false);
        foreach (var source in _limited.Values) await source.DisposeAsync().ConfigureAwait(false);

        _limited.Clear();
    }

    /// <summary>A connection factory whose every statement the server stops at <paramref name="limit" />.</summary>
    private NpgsqlDataSource Limited(TimeSpan limit) => _limited.GetOrAdd(limit, l =>
                                                             {
                                                                 var seconds = (int)Math.Ceiling(l.TotalSeconds);
                                                                 return NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(_connectionString)
                                                                 {
                                                                     Timeout = seconds,
                                                                     CommandTimeout = seconds + 5,
                                                                     Options = string.Create(CultureInfo.InvariantCulture,
                                                                         $"-c statement_timeout={(long)l.TotalMilliseconds}")
                                                                 }.ConnectionString);
                                                             });

    private static ColumnDescriptor Column(string name, ChalkType type) => new ColumnDescriptor { Name = name, Type = type };
}