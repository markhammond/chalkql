using System.Text;

namespace Chalk.Tds;

/// <summary>
/// One client's own way of asking what there is: the statements its driver or connector sends by itself, before
/// any a person writes. An adapter recognises a question and gives the answer the shape that client reads. What
/// may be told is not its concern: the caller's catalog decides that, for every client alike.
/// </summary>
internal interface ICatalogAdapter
{
    /// <summary>The answer, or null when the statement is not one this client sends by itself.</summary>
    ValueTask<CatalogAnswer?> AnswerAsync(CatalogQuestion question, CatalogSession session, CancellationToken ct);
}

/// <summary>A statement as a client sent it, and the same with its white space evened out, which is how a recorded one is recognised.</summary>
internal sealed record CatalogQuestion(string Sql, IReadOnlyList<TdsParameter> Values)
{
    public string Form { get; } = Recordings.Form(Sql);
}

/// <summary>
/// Answers the statements that ask what there is: a call of one of SQL Server's catalog procedures, which any
/// client may write, and what each client's adapter knows it to send. Everything else is a statement to run.
/// </summary>
internal static class CatalogAdapters
{
    private static readonly ICatalogAdapter[] Clients = [new ExcelConnector(), new JdbcDriver()];

    public static async ValueTask<CatalogAnswer?> AnswerAsync(
        string sql, IReadOnlyList<TdsParameter> values, CatalogSession session, CancellationToken ct)
    {
        if (ProcedureCall.Read(sql, values) is { } call)
        {
            return await SystemProcedures.CallAsync(call, session, ct).ConfigureAwait(false);
        }

        var question = new CatalogQuestion(sql, values);
        foreach (var client in Clients)
        {
            if (await client.AnswerAsync(question, session, ct).ConfigureAwait(false) is { } answer)
            {
                return answer;
            }
        }

        return null;
    }
}

/// <summary>
/// The statements a client was recorded sending by itself, each kept as it arrived, byte for byte, in a folder of
/// <c>Recorded</c> named for the client: none is guessed at. One that is not here is refused, as any statement
/// ChalkQL cannot read is, and its text can then be recorded and added.
/// </summary>
internal sealed class Recordings
{
    private const string Prefix = "Chalk.Tds.Recorded.";

    private readonly Dictionary<string, string> _byName = new(StringComparer.Ordinal);
    private readonly string _client;

    public Recordings(string client)
    {
        _client = client;
        var assembly = typeof(Recordings).Assembly;
        var folder = $"{Prefix}{client}.";
        foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith(folder, StringComparison.Ordinal)))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!, Encoding.UTF8);
            _byName[resource[folder.Length..^".sql".Length]] = reader.ReadToEnd();
        }
    }

    /// <summary>Every statement kept, by the name of its file.</summary>
    public IReadOnlyDictionary<string, string> All => _byName;

    /// <summary>The statement kept under a name.</summary>
    public string this[string name] => _byName.TryGetValue(name, out var sql)
        ? sql
        : throw new InvalidOperationException($"The recorded statement '{_client}/{name}' is not in the assembly.");

    /// <summary>A statement's text as it is compared: trimmed, with each run of white space as one space.</summary>
    public static string Form(string sql)
    {
        var form = new StringBuilder(sql.Length);
        var gap = false;
        foreach (var c in sql)
        {
            if (char.IsWhiteSpace(c))
            {
                gap = form.Length > 0;
                continue;
            }

            if (gap)
            {
                form.Append(' ');
                gap = false;
            }

            form.Append(c);
        }

        return form.ToString();
    }
}
