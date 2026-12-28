using System.Globalization;
using System.Text;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Sources;

// The kernel interface may change, and the one kernel here changes with it.
#pragma warning disable CHALK001

namespace Chalk.Tds;

/// <summary>
/// The functions of SQL Server that are answered from its catalog, as the statements that read <c>sys</c> use them. Each
/// answers for the caller whose statement is running, from the rows its tables have for them: of something that is not
/// there, or is not theirs, each says NULL, and the two are not told apart.
/// </summary>
internal static class SystemFunctions
{
    /// <summary>The function a client asks a table's descriptions with, which stands where a table does.</summary>
    public const string ListExtendedProperty = "fn_listextendedproperty";

    /// <summary>How many arguments <see cref="ListExtendedProperty"/> takes: a property's name, and a kind and a name at each of three levels.</summary>
    public const int ListExtendedPropertyArguments = 7;

    /// <summary>What stands for <see cref="ListExtendedProperty"/> before its arguments: a query on the table that has the same rows.</summary>
    public const string PropertiesWhere =
        $"(SELECT 'COLUMN' AS [objtype], [sys].[COL_NAME]([major_id], [minor_id]) AS [objname], [name], [value] FROM [sys].[extended_properties] WHERE [sys].[{ListExtendedProperty}]";

    /// <summary>What comes after its arguments: which row is asked about.</summary>
    public const string PropertiesOf = ", [major_id], [minor_id]";

    /// <summary>What an optional number is when it was left out, which is not the same as NULL.</summary>
    private const int NotGiven = int.MinValue;

    /// <summary>What an optional name is when it was left out. No name has this character.</summary>
    private const string NoneGiven = "\0";

    private static readonly ChalkType Text = ChalkType.String(nullable: true);

    private static readonly ChalkType Number = ChalkType.Int32(nullable: true);

    /// <summary>The value of a <c>@@</c> name, as a function of the same name; null for one this server does not have.</summary>
    public static string? GlobalNamed(string name) => Globals.FirstOrDefault(g => g.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] Globals = ["@@VERSION", "@@SERVERNAME", "@@TRANCOUNT"];

    /// <summary>Whether a call of this name is one of SQL Server's catalog functions that this server has.</summary>
    public static bool Has(string name) => Names.Contains(name);

    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What the engine is told of them.</summary>
    public static IReadOnlyList<FunctionDescriptor> Descriptors { get; } =
    [
        Scalar("DB_NAME", f => f.Optional("database_id", Number, NotGiven).Returns(Text)),
        Scalar("DB_ID", f => f.Optional("database_name", Text, NoneGiven).Returns(Number)),
        Scalar("SCHEMA_NAME", f => f.Optional("schema_id", Number, NotGiven).Returns(Text)),
        Scalar("SCHEMA_ID", f => f.Optional("schema_name", Text, NoneGiven).Returns(Number)),
        Scalar("OBJECT_ID", f => f.Parameter("object_name", Text).Optional("object_type", Text, NoneGiven).Returns(Number)),
        Scalar("OBJECT_NAME", f => f.Parameter("object_id", Number).Optional("database_id", Number, NotGiven).Returns(Text)),
        Scalar("OBJECT_SCHEMA_NAME", f => f.Parameter("object_id", Number).Optional("database_id", Number, NotGiven).Returns(Text)),
        Scalar("COL_NAME", f => f.Parameter("table_id", Number).Parameter("column_id", Number).Returns(Text)),
        Scalar("COLUMNPROPERTY", f => f.Parameter("id", Number).Parameter("column", Text).Parameter("property", Text).Returns(Number)),
        Scalar("TYPE_ID", f => f.Parameter("type_name", Text).Returns(Number)),
        Scalar("TYPE_NAME", f => f.Parameter("type_id", Number).Returns(Text)),
        Scalar("ORIGINAL_LOGIN", f => f.Returns(Text)),
        Scalar("SERVERPROPERTY", f => f.Parameter("property", Text).Returns(Text)),
        Scalar("SQL_VARIANT_PROPERTY", f => f.Parameter("expression", Text).Parameter("property", Text).Returns(Text)),
        Scalar("HAS_PERMS_BY_NAME", f => f.Parameter("securable", Text).Parameter("securable_class", Text).Parameter("permission", Text).Returns(Number)),
        Scalar("QUOTENAME", f => f.Parameter("text", Text).Optional("quote", Text, "[").Returns(Text)),
        Global("@@VERSION", Text),
        Global("@@SERVERNAME", Text),
        Global("@@TRANCOUNT", Number),
        new FunctionBuilder(ListExtendedProperty)
            .Scalar()
            .Parameter("name", Text)
            .Parameter("level0type", Text).Parameter("level0name", Text)
            .Parameter("level1type", Text).Parameter("level1name", Text)
            .Parameter("level2type", Text).Parameter("level2name", Text)
            .Parameter("table_id", Number).Parameter("column_id", Number)
            .Returns(ChalkType.Bool())
            .Stable()
            .Client()
            .Build(),
    ];

    private static FunctionDescriptor Scalar(string name, Func<FunctionBuilder, FunctionBuilder> signature)
    {
        Names.Add(name);
        // Each turns on who asks, which a plan must not hold: a stable function is called when the statement runs.
        return signature(new FunctionBuilder(name).Scalar()).Stable().Client().Build();
    }

    private static FunctionDescriptor Global(string name, ChalkType type) => new FunctionBuilder(name).Scalar().Returns(type).Stable().Client().Build();

    /// <summary>What each does.</summary>
    public static void Register(IFunctionRegistry registry)
    {
        registry.AddScalar<int?, string?>("DB_NAME", id => id is NotGiven or SystemCaller.DatabaseId ? SystemCaller.Current.Database : null);
        registry.AddScalar<string?, int?>("DB_ID", name => name == NoneGiven || Same(name, SystemCaller.Current.Database) ? SystemCaller.DatabaseId : null);
        registry.AddScalar<int?, string?>(
            "SCHEMA_NAME", id => id == NotGiven ? Rows.DefaultSchema : Rows.Schemas.FirstOrDefault(s => s.Id == id)?.Name);
        registry.AddScalar<string?, int?>(
            "SCHEMA_ID", name => Rows.Schemas.FirstOrDefault(s => Same(name == NoneGiven ? Rows.DefaultSchema : name, s.Name))?.Id);
        registry.AddScalar<string?, string?, int?>("OBJECT_ID", ObjectId);
        registry.AddScalar<int?, int?, string?>("OBJECT_NAME", (id, database) => ObjectOf(id, database)?.Name);
        registry.AddScalar<int?, int?, string?>("OBJECT_SCHEMA_NAME", (id, database) => ObjectOf(id, database)?.Schema.Name);
        registry.AddScalar<int?, int?, string?>(
            "COL_NAME", (table, column) => table is { } id ? Rows.ColumnsOf(id).FirstOrDefault(c => c.Number == column)?.Name : null);
        registry.AddScalar<int?, string?, string?, int?>("COLUMNPROPERTY", ColumnProperty);
        registry.AddScalar<string?, int?>("TYPE_ID", name => name is null ? null : SystemType.Named(Last(name))?.UserId);
        registry.AddScalar<int?, string?>("TYPE_NAME", id => id is { } number ? SystemType.Numbered(number)?.Name : null);
        registry.AddScalar<string?>("ORIGINAL_LOGIN", () => SystemCaller.Current.Login);
        registry.AddScalar<string?, string?>("SERVERPROPERTY", ServerProperty);
        registry.AddScalar<string?, string?, string?>("SQL_VARIANT_PROPERTY", VariantProperty);
        registry.AddScalar<string?, string?, string?, int?>("HAS_PERMS_BY_NAME", HasPermission);
        registry.AddScalar<string?, string?, string?>("QUOTENAME", Quoted);
        registry.AddScalar<string?>("@@VERSION", () => ExcelConnector.VersionText(SystemCaller.Current.Options));
        registry.AddScalar<string?>("@@SERVERNAME", () => SystemCaller.Current.Options.ServerName);
        // Nothing changes data, so there is never a transaction.
        registry.AddScalar<int?>("@@TRANCOUNT", () => 0);
        registry.AddKernel(ListExtendedProperty, new PropertyKernel());
    }

    private static SystemRows Rows => SystemCaller.Current.Rows;

    private static bool Same(string? a, string? b) => a is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ objects

    private static int? ObjectId(string? name, string? type)
    {
        if (name is null || type is null || NameParts(name) is not { } parts)
        {
            return null;
        }

        var schema = parts.Schema ?? Rows.DefaultSchema;
        return (parts.Database is null || Same(parts.Database, SystemCaller.Current.Database))
            && schema is not null
            && Rows.Object(schema, parts.Name) is { } found
            && (type == NoneGiven || Same(type.Trim(), found.Type))
                ? found.Id
                : null;
    }

    private static SystemObject? ObjectOf(int? id, int? database) =>
        id is { } number && database is NotGiven or SystemCaller.DatabaseId ? Rows.Object(number) : null;

    private static string Last(string name) => NameParts(name)?.Name ?? name;

    /// <summary>A name of up to three parts, each plain, in brackets or in double quotes; null when it is no such name.</summary>
    private static (string? Database, string? Schema, string Name)? NameParts(string text)
    {
        var parts = new List<string>();
        var at = 0;
        while (true)
        {
            while (at < text.Length && text[at] == ' ')
            {
                at++;
            }

            var part = new System.Text.StringBuilder();
            if (at < text.Length && text[at] is '[' or '"')
            {
                var close = text[at] == '[' ? ']' : '"';
                for (at++; ; at++)
                {
                    if (at == text.Length)
                    {
                        return null;
                    }

                    if (text[at] == close && (at + 1 == text.Length || text[at + 1] != close))
                    {
                        at++;
                        break;
                    }

                    at += text[at] == close ? 1 : 0;
                    part.Append(text[at]);
                }

                while (at < text.Length && text[at] == ' ')
                {
                    at++;
                }

                if (at < text.Length && text[at] != '.')
                {
                    return null;
                }
            }
            else
            {
                while (at < text.Length && text[at] != '.')
                {
                    part.Append(text[at++]);
                }
            }

            parts.Add(part.ToString().TrimEnd());
            if (at == text.Length)
            {
                break;
            }

            at++;
        }

        // The name is the last part, and a part left empty, as the schema in db..table, is one not given.
        return parts.Count > 3 || parts[^1].Length == 0 ? null : (Part(2), Part(1), parts[^1]);

        string? Part(int fromLast) => parts.Count > fromLast && parts[^(fromLast + 1)] is { Length: > 0 } given ? given : null;
    }

    private static int? ColumnProperty(int? id, string? column, string? property)
    {
        if (id is not { } number || Rows.ColumnsOf(number).FirstOrDefault(c => Same(column, c.Name)) is not { } found)
        {
            return null;
        }

        return property?.ToUpperInvariant() switch
        {
            "ALLOWSNULL" => found.Nullable ? 1 : 0,
            "COLUMNID" => found.Number,
            "PRECISION" => found.Type.IsText || found.Type.IsBinary ? Characters(found.Type) : found.Type.Precision,
            "SCALE" => found.Type.Precision == 0 ? null : found.Type.Scale,
            "CHARMAXLEN" => found.Type.IsText || found.Type.IsBinary ? Characters(found.Type) : null,
            "ISIDENTITY" or "ISCOMPUTED" or "ISROWGUIDCOL" or "ISSPARSE" or "ISCOLUMNSET" or "ISHIDDEN" or "ISFULLTEXTINDEXED" or "ISIDNOTFORREPL" => 0,
            _ => null,
        };
    }

    private static int Characters(SystemType type) => type.Name is "nvarchar" or "nchar" or "sysname" && type.Length > 0 ? type.Length / 2 : type.Length;

    /// <summary>
    /// A caller may read what is listed for them and nothing else, and no one may change anything. Whether a table is
    /// not there or not theirs, the answer is NULL, which is SQL Server's for a name it does not know.
    /// </summary>
    private static int? HasPermission(string? securable, string? kind, string? permission)
    {
        if (permission is null)
        {
            return null;
        }

        if (Same(kind, "OBJECT"))
        {
            return ObjectId(securable, NoneGiven) is null ? null : Same(permission, "SELECT") ? 1 : 0;
        }

        return Same(kind, "DATABASE")
            ? securable is null || NameParts(securable) is { } name && Same(name.Name, SystemCaller.Current.Database) ? Same(permission, "CONNECT") ? 1 : 0 : null
            : null;
    }

    // ------------------------------------------------------------------ the server

    private static string? ServerProperty(string? property)
    {
        var options = SystemCaller.Current.Options;
        var version = options.ReportedVersion;
        return property?.ToUpperInvariant() switch
        {
            "PRODUCTVERSION" => string.Create(CultureInfo.InvariantCulture, $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}.0"),
            "PRODUCTMAJORVERSION" => version.Major.ToString(CultureInfo.InvariantCulture),
            "PRODUCTMINORVERSION" => version.Minor.ToString(CultureInfo.InvariantCulture),
            "PRODUCTBUILD" => Math.Max(0, version.Build).ToString(CultureInfo.InvariantCulture),
            // As the endpoint's other answers have it: an edition that is not a cloud service.
            "ENGINEEDITION" => "3",
            "SERVERNAME" => options.ServerName,
            _ => null,
        };
    }

    /// <summary>Of a value whose type can vary. Every one here is text.</summary>
    private static string? VariantProperty(string? value, string? property) =>
        value is null ? null : property?.ToUpperInvariant() switch
        {
            "BASETYPE" => "nvarchar",
            "PRECISION" or "SCALE" => "0",
            "MAXLENGTH" => (2 * value.Length).ToString(CultureInfo.InvariantCulture),
            _ => null,
        };

    private static string? Quoted(string? text, string? quote)
    {
        // SQL Server has no name of more than 128 characters, and gives NULL for one.
        if (text is null || text.Length > 128)
        {
            return null;
        }

        (char Open, char Close)? marks = quote switch
        {
            "[" or "]" => ('[', ']'),
            "\"" => ('"', '"'),
            "'" => ('\'', '\''),
            "(" or ")" => ('(', ')'),
            "<" or ">" => ('<', '>'),
            "{" or "}" => ('{', '}'),
            "`" => ('`', '`'),
            _ => null,
        };
        return marks is not { } m ? null : m.Open + text.Replace(m.Close.ToString(), new string(m.Close, 2), StringComparison.Ordinal) + m.Close;
    }

    // ------------------------------------------------------------------ descriptions

    /// <summary>
    /// Whether a description is one that <see cref="ListExtendedProperty"/> was asked for. A level's kind says what is wanted
    /// there, and its name which, or all when it is NULL. Only a column has a description here, so any other level has none.
    /// It takes more arguments than a delegate may, which is all that makes it a kernel.
    /// </summary>
    private sealed class PropertyKernel : IVectorFunction
    {
        public FunctionSignature Signature { get; } = new()
        {
            Name = ListExtendedProperty,
            Parameters = [.. Enumerable.Repeat(Text, ListExtendedPropertyArguments), Number, Number],
            ReturnType = ChalkType.Bool(),
        };

        public void Invoke(ReadOnlySpan<ColumnView> args, ColumnWriter result, in FunctionContext context)
        {
            var asked = new string?[ListExtendedPropertyArguments];
            var tables = args[ListExtendedPropertyArguments];
            var columns = args[ListExtendedPropertyArguments + 1];
            var values = result.Values<bool>(context.RowCount);
            result.NoValidity();
            for (var row = 0; row < context.RowCount; row++)
            {
                for (var i = 0; i < asked.Length; i++)
                {
                    asked[i] = args[i].IsValid(row) ? Encoding.UTF8.GetString(args[i].VarValue(row)) : null;
                }

                values[row] = tables.IsValid(row) && columns.IsValid(row) && Has(asked, tables.Lanes<int>()[row], columns.Lanes<int>()[row]);
            }
        }

        private static bool Has(string?[] asked, int table, int column) =>
            (asked[0] is null || Same(asked[0], SystemTables.Description))
            && Same(asked[1], "SCHEMA") && asked[2] is { } schema
            && Same(asked[3], "TABLE") && asked[4] is { } named && Rows.Object(schema, named)?.Id == table
            && Same(asked[5], "COLUMN") && (asked[6] is null || Rows.ColumnsOf(table).Any(c => c.Number == column && Same(c.Name, asked[6])));
    }
}
