using System.Globalization;
using System.Text;
using Chalk.Data;
using Chalk.TestKit;

namespace Chalk.Integration.Tests.Data;

/// <summary>
/// Every getter of <see cref="ChalkDataReader"/> against every ChalkQL type, recorded (design 83 §2.5,
/// D379).
/// </summary>
/// <remarks>
/// <para>
/// The recording is the assertion. What a column may be read as is decided one pair of types at a time,
/// and most of the facts worth checking are refusals, so the whole grid is written and compared with
/// <c>ReaderMatrix.txt</c> beside this file: a change to what any getter accepts shows as a diff.
/// Regenerate with <c>CHALK_WRITE_FIXTURES=1</c> and review the diff.
/// </para>
/// <para>
/// A type whose statement does not run is recorded as that, with its code, rather than left out, so
/// the grid says why a type is not covered.
/// </para>
/// <para>
/// <b>Provenance.</b> The method, a recorded grid of accessors against types, is grafted from
/// <c>ikvmnet/calcite-dotnet</c> (Apache-2.0), <c>src/Apache.Calcite.Data.Tests/CalciteReaderMatrixTests.cs</c>.
/// The types are ChalkQL's and every recorded answer is ChalkQL's own.
/// </para>
/// </remarks>
[Collection(SidecarCollection.Name)]
public sealed class AdoNetReaderMatrixTests(SharedSidecar sidecar)
{
    private static readonly (string Label, string Sql)[] Types =
    [
        ("BOOLEAN", "TRUE"),
        ("TINYINT", "CAST(1 AS TINYINT)"),
        ("SMALLINT", "CAST(1 AS SMALLINT)"),
        ("INTEGER", "1"),
        ("BIGINT", "CAST(1 AS BIGINT)"),
        ("BIGINT past Int32", "CAST(5000000000 AS BIGINT)"),
        ("DECIMAL", "CAST(1.5 AS DECIMAL(5, 2))"),
        ("REAL", "CAST(1.5 AS REAL)"),
        ("DOUBLE", "CAST(1.5 AS DOUBLE)"),
        ("DOUBLE a third", "CAST(1 AS DOUBLE) / 3"),
        ("VARCHAR of one", "'a'"),
        ("VARCHAR", "'abc'"),
        ("VARBINARY", "X'0102'"),
        ("DATE", "DATE '2026-12-08'"),
        ("TIME", "TIME '09:30:15'"),
        ("TIMESTAMP", "TIMESTAMP '2026-12-08 09:30:15'"),
        ("TIMESTAMP WITH TIME ZONE", "CAST(TIMESTAMP '2026-12-08 09:30:15' AS TIMESTAMP WITH LOCAL TIME ZONE)"),
        ("UUID", "CAST('00000005-0000-0000-0000-000000000005' AS UUID)"),
        ("INTERVAL DAY TO SECOND", "INTERVAL '1 02:03:04' DAY TO SECOND"),
        ("INTERVAL YEAR TO MONTH", "INTERVAL '1-2' YEAR TO MONTH"),
        ("NULL INTEGER", "CAST(NULL AS INTEGER)"),
        ("LIST", "ARRAY[1, 2]"),
        ("LIST with a NULL", "ARRAY[1, NULL]"),
    ];

    private static readonly (string Name, Func<ChalkDataReader, object?> Read)[] Getters =
    [
        ("IsDBNull", r => r.IsDBNull(0)),
        ("GetFieldType", r => new Plain(r.GetFieldType(0).Name)),
        ("GetDataTypeName", r => new Plain(r.GetDataTypeName(0))),
        ("GetValue", r => r.GetValue(0)),
        ("GetBoolean", r => r.GetBoolean(0)),
        ("GetByte", r => r.GetByte(0)),
        ("GetInt16", r => r.GetInt16(0)),
        ("GetInt32", r => r.GetInt32(0)),
        ("GetInt64", r => r.GetInt64(0)),
        ("GetFloat", r => r.GetFloat(0)),
        ("GetDouble", r => r.GetDouble(0)),
        ("GetDecimal", r => r.GetDecimal(0)),
        ("GetString", r => r.GetString(0)),
        ("GetChar", r => r.GetChar(0)),
        ("GetGuid", r => r.GetGuid(0)),
        ("GetDateTime", r => r.GetDateTime(0)),
        ("GetBytes", r => r.GetBytes(0, 0, null, 0, 0)),
        ("GetFieldValue<sbyte>", r => r.GetFieldValue<sbyte>(0)),
        ("GetFieldValue<DateOnly>", r => r.GetFieldValue<DateOnly>(0)),
        ("GetFieldValue<TimeOnly>", r => r.GetFieldValue<TimeOnly>(0)),
        ("GetFieldValue<TimeSpan>", r => r.GetFieldValue<TimeSpan>(0)),
        ("GetFieldValue<DateTimeOffset>", r => r.GetFieldValue<DateTimeOffset>(0)),
        ("GetFieldValue<byte[]>", r => r.GetFieldValue<byte[]>(0)),
        ("GetFieldValue<int?>", r => r.GetFieldValue<int?>(0)),
        ("GetFieldValue<int[]>", r => r.GetFieldValue<int[]>(0)),
        ("GetFieldValue<long[]>", r => r.GetFieldValue<long[]>(0)),
        ("GetFieldValue<int?[]>", r => r.GetFieldValue<int?[]>(0)),
        ("GetFieldValue<List<int>>", r => r.GetFieldValue<List<int>>(0)),
    ];

    [Fact]
    public async Task The_reader_answers_as_recorded()
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        await using var desk = await AdoNetDesk.CreateAsync(sidecar);
        await using var connection = desk.DataSource.OpenConnection();

        var text = new StringBuilder();
        text.Append("# Every ChalkDataReader getter against every ChalkQL type. Recorded, not hand-written:\n");
        text.Append("# see AdoNetReaderMatrixTests. A diff here is a change to what a column may be read as.\n");
        foreach (var (label, sql) in Types)
        {
            text.Append('\n').Append("== ").Append(label).Append("  SELECT ").Append(sql).Append('\n');
            await using var command = new ChalkCommand($"SELECT {sql} AS v", connection);
            ChalkDataReader reader;
            try
            {
                reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
            }
            catch (ChalkException e)
            {
                text.Append("   statement refused  ").Append(e.Code).Append('\n');
                continue;
            }

            await using (reader)
            {
                Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
                foreach (var (name, read) in Getters)
                {
                    text.Append("   ").Append(name.PadRight(30)).Append(Answer(reader, read)).Append('\n');
                }
            }
        }

        var file = new FileInfo(Path.Combine(
            RepoLayout.Root.FullName, "dotnet", "tests", "Chalk.Integration.Tests", "Data", "ReaderMatrix.txt"));
        if (Environment.GetEnvironmentVariable("CHALK_WRITE_FIXTURES") == "1")
        {
            await File.WriteAllTextAsync(file.FullName, text.ToString(), TestContext.Current.CancellationToken);
            return;
        }

        Assert.True(file.Exists, $"{file.FullName} does not exist. Regenerate with CHALK_WRITE_FIXTURES=1 and review it.");
        Assert.Equal(
            (await File.ReadAllTextAsync(file.FullName, TestContext.Current.CancellationToken)).ReplaceLineEndings("\n"),
            text.ToString());
    }

    private static string Answer(ChalkDataReader reader, Func<ChalkDataReader, object?> read)
    {
        try
        {
            return Format(read(reader));
        }
        catch (InvalidCastException)
        {
            return "refused";
        }
        catch (Exception e)
        {
            return "threw " + e.GetType().Name;
        }
    }

    private static string Format(object? value) => value switch
    {
        null => "null",
        DBNull => "DBNull",
        bool b => b ? "true" : "false",
        Plain p => p.Text,
        string s => "String \"" + s + "\"",
        byte[] bytes => "Byte[] " + Convert.ToHexString(bytes),
        System.Collections.IEnumerable items and not string =>
            Name(value.GetType()) + " [" + string.Join(", ", items.Cast<object?>().Select(Format)) + "]",
        DateTime d => "DateTime " + d.ToString("O", CultureInfo.InvariantCulture) + " " + d.Kind,
        DateTimeOffset d => "DateTimeOffset " + d.ToString("O", CultureInfo.InvariantCulture),
        DateOnly d => "DateOnly " + d.ToString("O", CultureInfo.InvariantCulture),
        TimeOnly t => "TimeOnly " + t.ToString("O", CultureInfo.InvariantCulture),
        IFormattable f => value.GetType().Name + " " + f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.GetType().Name + " " + value,
    };

    private static string Name(Type type) => type switch
    {
        { IsArray: true } => Name(type.GetElementType()!) + "[]",
        { IsGenericType: true } when Nullable.GetUnderlyingType(type) is { } underlying => Name(underlying) + "?",
        { IsGenericType: true } => type.Name[..type.Name.IndexOf('`')] + "<" + string.Join(", ", type.GetGenericArguments().Select(Name)) + ">",
        _ => type.Name,
    };

    /// <summary>A name the grid shows as it is, not as a string value.</summary>
    private sealed record Plain(string Text);
}
