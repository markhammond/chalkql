using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Chalk.Data;

namespace Chalk.Tds;

/// <summary>A schema with something in it that the caller may see, or <c>sys</c>.</summary>
internal sealed record SystemSchema(string Name, int Id);

/// <summary>Something with an <c>object_id</c>: a table, a key of one, a relation between two, or a table of <c>sys</c>.</summary>
/// <param name="Name">Its name within its schema.</param>
/// <param name="Id">Its number, made from its name.</param>
/// <param name="Schema">The schema it is in.</param>
/// <param name="ParentId">For a key or a relation, the table's number it is of; 0 for a table.</param>
/// <param name="Type">SQL Server's letters for what it is, without the space it pads one letter with.</param>
/// <param name="TypeName">The same in words.</param>
/// <param name="Shipped">Whether it is the system's own.</param>
internal sealed record SystemObject(string Name, int Id, SystemSchema Schema, int ParentId, string Type, string TypeName, bool Shipped)
{
    /// <summary>How many columns a table has, of those the caller may see.</summary>
    public int Columns { get; init; }
}

/// <summary>A column of a table, numbered from 1 among those the caller may see, so that no gap tells of another.</summary>
internal sealed record SystemTableColumn(SystemObject Table, int Number, string Name, SystemType Type, bool Nullable, string? Description);

/// <summary>A key or an index of a table, or the table's rows in no order, which SQL Server numbers 0.</summary>
internal sealed record SystemIndex(
    SystemObject Table, int Number, string? Name, int Type, string TypeName, bool Unique, SystemObject? Key, IReadOnlyList<SystemIndexColumn> Columns)
{
    /// <summary>How many rows the table has, which every index of it then has too. See <see cref="SystemRows"/>.</summary>
    public long? Rows { get; init; }

    public bool IsPrimaryKey => Key?.Type == SystemRows.PrimaryKey;

    /// <summary>The number of the one part every table here is in.</summary>
    public long PartitionId => ((long)Table.Id << 16) | (uint)Number;
}

/// <summary>A column of an index, by its number in the table, and its place in the key, from 1.</summary>
internal sealed record SystemIndexColumn(SystemIndexPlace Index, int Place, int Column, bool Descending);

/// <summary>Which index a column is of.</summary>
internal readonly record struct SystemIndexPlace(int TableId, int Number);

/// <summary>A relation between two tables, whose columns are given by their numbers.</summary>
internal sealed record SystemRelation(SystemObject Object, SystemObject From, SystemObject To, int? KeyIndex, bool NamedHere, IReadOnlyList<SystemRelationColumn> Columns);

/// <summary>A pair of columns in a relation, by their numbers in the two tables.</summary>
internal sealed record SystemRelationColumn(int RelationId, int Place, int FromId, int From, int ToId, int To);

/// <summary>
/// Everything the <c>sys</c> tables say of the host's catalog to callers with one set of rights, made from what
/// <see cref="CallerCatalog"/> lists for them and from nothing else.
/// </summary>
/// <remarks>
/// <para>
/// What is not theirs is not here at all, and nothing here says so. A number is made from a name, so that it does not tell
/// how many others there are; two names that come to one number are told apart among what these callers see, and only
/// there. Columns and indexes are numbered among those listed.
/// </para>
/// <para>
/// Under an access policy a table has 0 rows: its count is of everybody's. Without one it has as many as the catalog
/// says, and NULL where it does not say.
/// </para>
/// </remarks>
internal sealed class SystemRows
{
    public const string PrimaryKey = "PK";
    public const string UniqueKey = "UQ";
    public const string ForeignKey = "F";
    public const string UserTable = "U";
    public const string View = "V";

    /// <summary>The number SQL Server gives the schema its own tables are in.</summary>
    public static readonly SystemSchema Sys = new("sys", 4);

    private readonly Dictionary<int, SystemObject> _byId;
    private readonly Dictionary<(string Schema, string Name), SystemObject> _byName;
    private readonly Dictionary<int, List<SystemTableColumn>> _columns;

    private SystemRows(
        string? defaultSchema,
        IReadOnlyList<SystemSchema> schemas,
        IReadOnlyList<SystemObject> objects,
        IReadOnlyList<SystemTableColumn> columns,
        IReadOnlyList<SystemIndex> indexes,
        IReadOnlyList<SystemRelation> relations)
    {
        DefaultSchema = defaultSchema;
        Schemas = schemas;
        Objects = objects;
        Columns = columns;
        Indexes = indexes;
        Relations = relations;
        _byId = objects.Concat(SystemTables.Objects).ToDictionary(o => o.Id);
        _byName = new(objects.Count + SystemTables.Objects.Count, NameComparer.Instance);
        foreach (var named in objects.Concat(SystemTables.Objects))
        {
            // A table before a key of its name, which SQL Server would not have beside it.
            _byName.TryAdd((named.Schema.Name, named.Name), named);
        }

        _columns = columns.Concat(SystemTables.Columns).GroupBy(c => c.Table.Id).ToDictionary(g => g.Key, g => g.ToList());
    }

    /// <summary>The schema a name is in when it says none; null for callers who may see no table in it.</summary>
    public string? DefaultSchema { get; }

    /// <summary>The schemas with a table these callers may see, and <c>sys</c>.</summary>
    public IReadOnlyList<SystemSchema> Schemas { get; }

    /// <summary>The tables, their keys and the relations between them, and none of the system's own.</summary>
    public IReadOnlyList<SystemObject> Objects { get; }

    /// <summary>The tables' columns, and none of the system's own.</summary>
    public IReadOnlyList<SystemTableColumn> Columns { get; }

    public IReadOnlyList<SystemIndex> Indexes { get; }

    public IReadOnlyList<SystemRelation> Relations { get; }

    public SystemObject? Object(int id) => _byId.GetValueOrDefault(id);

    public SystemObject? Object(string schema, string name) => _byName.GetValueOrDefault((schema, name));

    public IReadOnlyList<SystemTableColumn> ColumnsOf(int id) => _columns.GetValueOrDefault(id) ?? [];

    /// <summary>What the catalog lists for <paramref name="caller"/>, as rows.</summary>
    public static async Task<SystemRows> ReadAsync(CallerCatalog catalog, Client.RequestContext? caller, CancellationToken ct)
    {
        var tables = await catalog.TablesAsync(caller, TablesWanted.All, ct).ConfigureAwait(false);
        var relations = await catalog.RelationsAsync(caller, TablesWanted.All, TablesWanted.All, ct).ConfigureAwait(false);
        var numbers = new Numbers();
        var schemas = tables.Select(t => t.Schema).Distinct(StringComparer.Ordinal).ToDictionary(name => name, name => new SystemSchema(name, numbers.OfSchema(name)));
        var objects = new List<SystemObject>();
        var columns = new List<SystemTableColumn>();
        var indexes = new List<SystemIndex>();
        var byName = new Dictionary<(string Schema, string Name), (SystemObject Object, CallerTable Listed, Dictionary<string, int> Places)>();

        // Every table before any key, so that a table's number does not turn on the keys there are.
        foreach (var table in tables)
        {
            var made = new SystemObject(table.Name, numbers.OfObject(table.Schema, table.Name), schemas[table.Schema], 0, UserTable, "USER_TABLE", Shipped: false)
            {
                Columns = table.Columns.Count,
            };
            objects.Add(made);
            byName[(table.Schema, table.Name)] = (made, table, table.Columns.Select((c, i) => (c.Name, i)).ToDictionary(c => c.Name, c => c.i + 1));
            columns.AddRange(table.Columns.Select((c, i) =>
                new SystemTableColumn(made, i + 1, c.Name, SystemType.Of(c.Type), c.Type.Nullable, SystemProcedures.DescriptionOf(c))));
        }

        foreach (var (table, listed, places) in byName.Values)
        {
            AddIndexes(table, listed, places, catalog, numbers, objects, indexes);
        }

        return new SystemRows(
            schemas.ContainsKey(catalog.DefaultSchema) ? catalog.DefaultSchema : null,
            [.. schemas.Values, Sys],
            objects,
            columns,
            indexes,
            RelationsBetween(relations, byName, numbers, objects, indexes));
    }

    /// <summary>
    /// A table's keys and indexes. SQL Server has every table's rows in one index, numbered 1 and in its order, or in none
    /// and numbered 0, and programs count rows by it, so one or the other is here for each table.
    /// </summary>
    private static void AddIndexes(
        SystemObject table, CallerTable listed, Dictionary<string, int> places, CallerCatalog catalog, Numbers numbers, List<SystemObject> objects, List<SystemIndex> indexes)
    {
        var rows = catalog.IsEntitled ? 0 : catalog.RowCountOf(listed);
        var clustered = listed.Indexes.FirstOrDefault(i => i.Kind == Ir.IndexKind.Clustered);
        indexes.Add(clustered is null
            ? new SystemIndex(table, 0, null, 0, "HEAP", Unique: false, Key: null, []) { Rows = rows }
            : Index(1, clustered.Name, 1, "CLUSTERED", clustered.Unique, null, clustered.Columns, clustered.Descending));
        var next = 2;
        foreach (var key in listed.Keys)
        {
            var name = SystemProcedures.KeyName(listed, key);
            var (type, words) = key.First ? (PrimaryKey, "PRIMARY_KEY_CONSTRAINT") : (UniqueKey, "UNIQUE_CONSTRAINT");
            var constraint = new SystemObject(name, numbers.OfObject(table.Schema.Name, name, listed.Name), table.Schema, table.Id, type, words, Shipped: false);
            objects.Add(constraint);
            indexes.Add(Index(next++, name, 2, "NONCLUSTERED", unique: true, constraint, key.Columns, [.. key.Columns.Select(_ => false)]));
        }

        foreach (var index in listed.Indexes.Where(i => i != clustered))
        {
            var (type, words) = index.Kind == Ir.IndexKind.Hash ? (7, "NONCLUSTERED HASH") : (2, "NONCLUSTERED");
            indexes.Add(Index(next++, index.Name, type, words, index.Unique, null, index.Columns, index.Descending));
        }

        SystemIndex Index(
            int number, string name, int type, string words, bool unique, SystemObject? key, IReadOnlyList<string> of, IReadOnlyList<bool> descending) =>
            new(table, number, name, type, words, unique, key, [.. of.Select((c, i) => new SystemIndexColumn(new(table.Id, number), i + 1, places[c], descending[i]))])
            {
                Rows = rows,
            };
    }

    private static List<SystemRelation> RelationsBetween(
        IReadOnlyList<CallerRelation> relations,
        Dictionary<(string Schema, string Name), (SystemObject Object, CallerTable Listed, Dictionary<string, int> Places)> tables,
        Numbers numbers,
        List<SystemObject> objects,
        List<SystemIndex> indexes)
    {
        var made = new List<SystemRelation>();
        foreach (var (relation, name) in SystemProcedures.Named(relations))
        {
            // The relations were read after the tables, and the policy may have changed in between. What is not among
            // the tables is not told of, and the next statement reads both again.
            if (!tables.TryGetValue(relation.From, out var end) || !relation.Columns.All(end.Places.ContainsKey)
                || !tables.TryGetValue(relation.To, out var other) || !relation.ReferencedColumns.All(other.Places.ContainsKey))
            {
                continue;
            }

            var (from, _, fromPlaces) = end;
            var (to, _, toPlaces) = other;
            var item = new SystemObject(
                name, numbers.OfObject(from.Schema.Name, name, from.Name), from.Schema, from.Id, ForeignKey, "FOREIGN_KEY_CONSTRAINT", Shipped: false);
            objects.Add(item);
            var referenced = relation.ReferencedColumns.Select(c => toPlaces[c]).Order().ToList();
            made.Add(new SystemRelation(
                item,
                from,
                to,
                indexes.FirstOrDefault(i => i.Table == to && i.Key is not null && i.Columns.Select(c => c.Column).Order().SequenceEqual(referenced))?.Number,
                NamedHere: relation.Name.Length == 0,
                [.. relation.Columns.Select((c, i) => new SystemRelationColumn(item.Id, i + 1, from.Id, fromPlaces[c], to.Id, toPlaces[relation.ReferencedColumns[i]]))]));
        }

        return made;
    }

    /// <summary>Numbers made from names. One that is taken already, by another name these callers see, gives way to the next that name makes.</summary>
    internal sealed class Numbers
    {
        /// <summary>The first number a schema of the host's may have, after those SQL Server keeps, and how many there are: <c>sysobjects</c> has them as smallint.</summary>
        private const int FirstSchema = 5;

        private const int Schemas = 16_000;

        private readonly HashSet<int> _objects = [];
        private readonly HashSet<int> _schemas = [];

        public int OfSchema(string name) => Free(_schemas, tried => FirstSchema + (int)(Hash(name, null, null, tried) % Schemas));

        /// <summary>An object's number, from its schema's name and its own, and its table's for a key or a relation.</summary>
        public int OfObject(string schema, string name, string? table = null) => Free(_objects, tried => ObjectId(schema, name, table, tried));

        /// <summary>The number a name comes to at one attempt: above 100, below which SQL Server keeps its own.</summary>
        internal static int ObjectId(string schema, string name, string? table, int tried) => 101 + (int)(Hash(schema, name, table, tried) % (int.MaxValue - 101));

        private static int Free(HashSet<int> taken, Func<int, int> number)
        {
            for (var tried = 0; ; tried++)
            {
                if (number(tried) is var free && taken.Add(free))
                {
                    return free;
                }
            }
        }

        private static uint Hash(string schema, string? name, string? table, int tried)
        {
            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            // Each part with its length before it, so that no two lists of parts are the same text.
            var text = string.Join('\n', new[] { schema, name, table }.Select(p => string.Create(CultureInfo.InvariantCulture, $"{p?.Length ?? -1}:{p}")));
            SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{tried}\n{text}")), hash);
            return BinaryPrimitives.ReadUInt32LittleEndian(hash);
        }
    }

    /// <summary>A schema's and an object's name together, matched without regard to case, as ChalkQL matches them in a statement.</summary>
    private sealed class NameComparer : IEqualityComparer<(string Schema, string Name)>
    {
        public static readonly NameComparer Instance = new();

        public bool Equals((string Schema, string Name) x, (string Schema, string Name) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.Schema, y.Schema) && StringComparer.OrdinalIgnoreCase.Equals(x.Name, y.Name);

        public int GetHashCode((string Schema, string Name) name) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(name.Schema), StringComparer.OrdinalIgnoreCase.GetHashCode(name.Name));
    }
}
