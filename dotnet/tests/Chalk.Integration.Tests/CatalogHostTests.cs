using System.Data;
using System.Data.Common;
using System.Globalization;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Data;
using Chalk.Entitlements;
using Chalk.Sources;
using Microsoft.EntityFrameworkCore;

namespace Chalk.Integration.Tests;

/// <summary>
/// An engine with a list of catalogs reached the ways a host reaches any engine: through ADO.NET, with its
/// collections and its parameters, and through EF Core. What each database is asked is what ChalkQL's own
/// API has it asked.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class CatalogHostTests(SharedSidecar sidecar)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<RunningWorld> StartAsync(CatalogWorld world)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        return world.StartAsync(sidecar.CreatePlanner());
    }

    private static CatalogWorld Open()
    {
        var world = new CatalogWorld();
        return world with
        {
            Db = world.Db with { Policies = new Dictionary<string, TableEntitlementDescriptor>() },
            Other = world.Other with { Policies = new Dictionary<string, TableEntitlementDescriptor>() },
        };
    }

    [Fact]
    public async Task A_command_reads_several_catalogs_for_its_connections_caller()
    {
        const string Sql =
            "SELECT m.id, f.city FROM east.db.members m JOIN west.other.firms f ON f.name = m.company WHERE m.id > @least ORDER BY m.id";
        var world = new CatalogWorld();
        await using var running = await StartAsync(world);
        var direct = await running.AskAsync(Sql.Replace("@least", "2", StringComparison.Ordinal));
        running.Asked();
        await using var source = running.Engine.WithEntitlements().AsDataSource();
        await using var connection = source.OpenConnection();
        connection.Context = world.Caller;
        await using var command = new ChalkCommand(Sql, connection);
        command.Parameters.Add(new ChalkParameter("least", 2));

        Assert.Equal(["3|Bern", "4|Rome"], await RowsAsync(command));
        Assert.All(running.Asked(), asked => Assert.True(asked.Key == "own" ? asked.Value.Length == 0 : asked.Value.Length > 0));
        Assert.Equal(["3|Bern", "4|Rome"], direct.Rows);

        // Another caller on the same connection gets their own rows, from both catalogs' policies.
        connection.Context = CatalogWorld.CallerOf(["rival"], ["Oslo"]);
        ((ChalkParameter)command.Parameters[0]).Value = 0;
        Assert.Equal(["1|Oslo"], await RowsAsync(command));
    }

    /// <summary>
    /// What a host is told of a statement, by the report, by the audit and by the explanation, says which
    /// catalog each table is in, and nothing where the engine has one catalog without a name.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_report_the_audit_and_the_explanation_name_each_tables_catalog(bool apart)
    {
        const string Sql = "SELECT m.id, f.city FROM db.members m JOIN other.firms f ON f.name = m.company";
        var world = new CatalogWorld { Apart = apart };
        await using var running = await StartAsync(world);
        var audit = new RecordingAudit();
        var engine = running.Engine.WithEntitlements(audit: audit);
        string[] expected = apart ? ["east|db.members", "west|other.firms"] : ["none|db.members", "none|other.firms"];

        var prepared = await engine.PrepareAsync(Sql, world.Caller, ct: Ct);
        await using (var run = await running.Engine.ExecuteAsync(prepared.Query, ct: Ct))
        {
            await foreach (var batch in run.Batches)
            {
                batch.Dispose();
            }
        }

        var explained = await engine.ExplainAsync(Sql, world.Caller, ct: Ct);
        Assert.Equal(expected, Named(prepared.Entitlements.Tables));
        Assert.Equal(expected, Named(Assert.Single(audit.Observed).Tables));
        Assert.Equal(expected, explained.Tables.Select(t => $"{t.Catalog ?? "none"}|{t.Schema}.{t.Table}").Order());

        static IEnumerable<string> Named(IEnumerable<EntitledTableReport> tables) =>
            tables.Select(t => $"{t.Catalog ?? "none"}|{t.Schema}.{t.Table}").Order();
    }

    private sealed class RecordingAudit : IEntitlementsAudit
    {
        public List<EntitlementsAuditEvent> Observed { get; } = [];

        public void Executed(EntitlementsAuditEvent audited) => Observed.Add(audited);
    }

    /// <summary>
    /// Each table's catalog is the name a statement may write before its schema. An engine made with
    /// <see cref="ChalkEngineOptions.Sources"/> has one catalog without a name, and says none.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_collections_say_which_catalog_each_table_is_in(bool apart)
    {
        await using var running = await StartAsync(Open() with { Apart = apart });
        await using var source = running.Engine.AsDataSource();
        await using var connection = source.OpenConnection();
        var expected = new Dictionary<string, object> { ["db"] = "east", ["other"] = "west", ["own"] = "south" };

        foreach (var collection in new[] { "Tables", "Columns", "Indexes" })
        {
            var rows = connection.GetSchema(collection).Rows.Cast<DataRow>().ToList();
            Assert.NotEmpty(rows);
            Assert.All(rows, row => Assert.Equal(apart ? expected[(string)row["TABLE_SCHEMA"]] : DBNull.Value, row["TABLE_CATALOG"]));
        }

        if (!apart)
        {
            return;
        }

        var links = connection.GetSchema("Tables", ["own", "links"]).Rows[0];
        await using var command = new ChalkCommand(
            $"SELECT company FROM \"{links["TABLE_CATALOG"]}\".\"{links["TABLE_SCHEMA"]}\".\"{links["TABLE_NAME"]}\" ORDER BY company", connection);
        Assert.Equal(["acme", "apex", "rival"], await RowsAsync(command));
    }

    /// <summary>LINQ joins, counts and takes rows across catalogs, and sees each caller's rows of each.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Linq_reads_several_catalogs(bool apart)
    {
        var world = new CatalogWorld { Apart = apart };
        await using var running = await StartAsync(world);
        await using var source = running.Engine.WithEntitlements().AsDataSource();
        await using var db = new Firms(new DbContextOptionsBuilder<Firms>().UseChalk(source).Options);
        db.Database.SetChalkContext(world.Caller);

        var joined = await db.Members.Join(db.AllFirms, m => m.Company, f => f.Name, (m, f) => new { m.Id, f.City })
            .OrderBy(x => x.Id).ToListAsync(Ct);
        var counted = await db.Members.OrderBy(m => m.Id)
            .Select(m => new { m.Id, Visits = db.Visits.Count(v => v.Firm == m.Company) }).ToListAsync(Ct);
        var first = await db.Members.OrderBy(m => m.Id)
            .Select(m => new { m.Id, Fee = db.Visits.Where(v => v.Firm == m.Company).OrderByDescending(v => v.Id).Select(v => (int?)v.Fee).FirstOrDefault() })
            .ToListAsync(Ct);
        var some = await db.AllFirms.Where(f => db.Staff.Any(s => s.Company == f.Name)).Select(f => f.City).OrderBy(c => c).ToListAsync(Ct);

        Assert.Equal([(2, "Rome"), (3, "Bern"), (4, "Rome")], joined.Select(x => (x.Id, x.City)));
        Assert.Equal([(2, 2), (3, 6), (4, 2)], counted.Select(x => (x.Id, x.Visits)));
        Assert.Equal([(2, 20), (3, 80), (4, 20)], first.Select(x => (x.Id, x.Fee ?? 0)));
        Assert.Equal(["Bern", "Rome"], some);

        db.Database.SetChalkContext(CatalogWorld.CallerOf(["rival"], ["Oslo"]));
        Assert.Equal(["Oslo"], await db.AllFirms.Where(f => db.Staff.Any(s => s.Company == f.Name)).Select(f => f.City).ToListAsync(Ct));
    }

    private static async Task<List<string>> RowsAsync(DbCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(i => Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture))));
        }

        return rows;
    }

    private sealed class Member
    {
        public int Id { get; set; }

        public string Company { get; set; } = string.Empty;
    }

    private sealed class Person
    {
        public int Id { get; set; }

        public string Company { get; set; } = string.Empty;
    }

    private sealed class Firm
    {
        public string Name { get; set; } = string.Empty;

        public string? City { get; set; }
    }

    private sealed class Visit
    {
        public int Id { get; set; }

        public string? Firm { get; set; }

        public int? Fee { get; set; }
    }

    private sealed class Firms(DbContextOptions<Firms> options) : DbContext(options)
    {
        public DbSet<Member> Members => Set<Member>();

        public DbSet<Person> Staff => Set<Person>();

        public DbSet<Firm> AllFirms => Set<Firm>();

        public DbSet<Visit> Visits => Set<Visit>();

        protected override void OnModelCreating(ModelBuilder model)
        {
            model.Entity<Member>(m =>
            {
                m.ToTable("members", "db");
                m.Property(x => x.Id).HasColumnName("id");
                m.Property(x => x.Company).HasColumnName("company");
            });
            model.Entity<Person>(p =>
            {
                p.ToTable("staff", "db");
                p.Property(x => x.Id).HasColumnName("id");
                p.Property(x => x.Company).HasColumnName("company");
            });
            model.Entity<Firm>(f =>
            {
                f.ToTable("firms", "other");
                f.HasKey(x => x.Name);
                f.Property(x => x.Name).HasColumnName("name");
                f.Property(x => x.City).HasColumnName("city");
            });
            model.Entity<Visit>(v =>
            {
                v.ToTable("visits", "other");
                v.Property(x => x.Id).HasColumnName("id");
                v.Property(x => x.Firm).HasColumnName("firm");
                v.Property(x => x.Fee).HasColumnName("fee");
            });
        }
    }
}
