using System.Collections.Concurrent;
using System.Text;
using Chalk.Catalog;
using Chalk.Client;
using Chalk.Entitlements;
using Chalk.Ir;
using Chalk.Sources;
using Chalk.Sources.Poco;
using Chalk.TestKit;

namespace Chalk.Integration.Tests;

/// <summary>
/// F529: a host's function is called for the rows a statement evaluates it for, and no other. A filter,
/// a policy or a guard may leave rows out and still hand on the batch that holds them; a function
/// called for those could fail a statement that never asks about them, and is handed what a policy
/// hides. Each statement is run with a filter's rows always copied, never copied and by default, over
/// large and small batches, and on the reference executor, which goes a row at a time.
/// </summary>
[Collection(SidecarCollection.Name)]
public sealed class FunctionRowsTests(SharedSidecar sidecar)
{
    private sealed record Order(int Id, string Company, int Amount, decimal Price, string? Note);

    private sealed record Label(string? Text, int Size);

    /// <summary>
    /// Two orders in three are acme's, and the first is not: 28 of 42. A rival's amount is 0. One order
    /// of each has no note.
    /// </summary>
    private static readonly Order[] Orders =
    [
        .. Enumerable.Range(1, 42).Select(i => i % 3 == 1
            ? new Order(i, "rival", 0, 0m, i == 4 ? null : $"rival {i}")
            : new Order(i, "acme", i % 4 == 0 ? 1 : 100, i, i == 9 ? null : $"acme {i}")),
    ];

    private static readonly string[] Acmes =
        [.. Orders.Where(o => o.Company == "acme").Select(o => o.Note ?? "null").Order(StringComparer.Ordinal)];

    private const int Kept = 28;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<ExecutionEngine, double?, int> Ways
    {
        get
        {
            var ways = new TheoryData<ExecutionEngine, double?, int> { { ExecutionEngine.Reference, null, 4096 } };
            foreach (var threshold in new double?[] { null, 0, 1 })
            {
                ways.Add(ExecutionEngine.Vectorised, threshold, 4096);
                ways.Add(ExecutionEngine.Vectorised, threshold, 7);
            }

            return ways;
        }
    }

    /// <summary>
    /// One statement for each kind of function and each clause. <c>{0}</c> is where a statement's own
    /// filter goes, and <c>{1}</c> where one goes that joins the clause already there. The functions of
    /// one row's note see every note acme has.
    /// </summary>
    private static readonly string[] Statements =
    [
        "SELECT o.id, echo(o.note) FROM orders o{0}",
        "SELECT o.id, strictly(o.note) FROM orders o{0}",
        "SELECT o.id, must(o.note) FROM orders o{0}",
        "SELECT o.id, size_of(o.note) FROM orders o{0}",
        "SELECT o.id, label(o.note).text, label(o.note).size FROM orders o{0}",
        "SELECT o.id, label(o.note) FROM orders o{0}",
        "SELECT o.id, fixed_kernel(o.note) FROM orders o{0}",
        "SELECT o.id, text_kernel(o.note) FROM orders o{0}",
        "SELECT o.id, joined(o.id, o.note, o.price, 'x') FROM orders o{0}",
        "SELECT o.id, echo(o.note), echo(o.note), CHAR_LENGTH(echo(o.note)) FROM orders o{0}",
        "SELECT o.id, echo(echo(o.note) || '!') FROM orders o{0}",
        "SELECT o.id FROM (SELECT * FROM orders o{0}) o WHERE must(o.note)",
        "SELECT o.id FROM (SELECT * FROM orders o{0}) o WHERE text_kernel(o.note) LIKE '%1'",
        "SELECT echo(o.note), COUNT(*) FROM orders o{0} GROUP BY echo(o.note)",
        "SELECT MAX(echo(o.note)), COUNT(DISTINCT size_of(o.note)) FROM orders o{0}",
        "SELECT o.id, MIN(echo(o.note)) OVER (PARTITION BY o.amount ORDER BY o.id) FROM orders o{0}",
        "SELECT o.id FROM orders o{0} ORDER BY echo(o.note), o.id",
        "SELECT o.id, p.id FROM (SELECT * FROM orders o{0}) o JOIN orders p ON p.id = o.id + 1 AND echo(o.note) <> p.company",
        "SELECT o.id FROM orders o{0} UNION SELECT size_of(o.note) FROM orders o{0}",
    ];

    /// <summary>The rows are left out by the statement's own filter.</summary>
    [Theory]
    [MemberData(nameof(Ways))]
    public async Task A_function_is_called_for_the_rows_a_filter_keeps(ExecutionEngine executor, double? threshold, int batchSize)
    {
        await using var engine = await EngineAsync(executor, threshold, batchSize);
        await using var reference = await EngineAsync(ExecutionEngine.Reference, null, 4096);
        foreach (var statement in Statements)
        {
            var sql = statement.Replace("{0}", " WHERE o.company = 'acme'", StringComparison.Ordinal);
            await AssertSeenAsync(engine, reference, sql, context: null);
        }
    }

    /// <summary>They are left out by a policy: the host's own code sees no row the caller may not.</summary>
    [Theory]
    [MemberData(nameof(Ways))]
    public async Task A_function_is_handed_no_row_a_policy_hides(ExecutionEngine executor, double? threshold, int batchSize)
    {
        var policy = new TableEntitlementDescriptor { RowPredicate = "company = @ctx.company" };
        await using var engine = await EngineAsync(executor, threshold, batchSize, policy);
        await using var reference = await EngineAsync(ExecutionEngine.Reference, null, 4096, policy);
        foreach (var statement in Statements)
        {
            await AssertSeenAsync(engine, reference, statement.Replace("{0}", "", StringComparison.Ordinal), Acme);
        }
    }

    /// <summary>
    /// They are left out by a guard, with no filter: a <c>CASE</c> branch is evaluated for the rows that
    /// take it, and a later operand for the rows the earlier ones left undecided.
    /// </summary>
    [Theory]
    [MemberData(nameof(Ways))]
    public async Task A_function_behind_a_guard_is_called_for_the_rows_it_lets_through(ExecutionEngine executor, double? threshold, int batchSize)
    {
        string[] guarded =
        [
            "SELECT o.id, CASE WHEN o.company = 'acme' THEN must(o.note) END FROM orders o",
            "SELECT o.id, CASE WHEN o.company = 'acme' THEN echo(o.note) ELSE 'other' END FROM orders o",
            "SELECT o.id, CASE WHEN o.company = 'rival' THEN 'other' ELSE text_kernel(o.note) END FROM orders o",
            "SELECT o.id, CASE WHEN o.company = 'rival' THEN 1 WHEN must(o.note) THEN 2 ELSE 3 END FROM orders o",
            "SELECT o.id, CASE WHEN o.company = 'acme' THEN CASE WHEN o.amount > 10 THEN joined(o.id, o.note, o.price, 'a') ELSE label(o.note).text END END FROM orders o",
            "SELECT o.id, CASE WHEN o.company = 'acme' THEN CHAR_LENGTH(echo(o.note)) ELSE 0 END FROM orders o",
            "SELECT o.id FROM orders o WHERE o.company = 'acme' AND must(o.note)",
            "SELECT o.id FROM orders o WHERE o.company = 'rival' OR must(o.note)",
            "SELECT o.id, COALESCE(NULLIF(o.company, 'acme'), echo(o.note)) FROM orders o",
            "SELECT SUM(CASE WHEN o.company = 'acme' THEN size_of(o.note) ELSE 0 END) FROM orders o",

            // An aggregate over a CASE that leaves the rest NULL, and the FILTER it is the same as.
            "SELECT SUM(CASE WHEN o.company = 'acme' THEN size_of(o.note) END) FROM orders o",
            "SELECT o.amount, MAX(CASE WHEN o.company = 'rival' THEN NULL ELSE text_kernel(o.note) END) FROM orders o GROUP BY o.amount",
            "SELECT SUM(size_of(o.note)) FILTER (WHERE o.company = 'acme') FROM orders o",
            "SELECT o.amount, COUNT(DISTINCT echo(o.note)) FILTER (WHERE o.company = 'acme'), COUNT(*) FROM orders o GROUP BY o.amount",
            "SELECT MAX_BY(o.id, echo(o.note)) FILTER (WHERE o.company = 'acme') FROM orders o",
            "SELECT ARRAY_AGG(o.id ORDER BY strictly(o.note)) FILTER (WHERE o.company = 'acme') FROM orders o",

            // Beside a value that is worked out once for the statement.
            "SELECT o.id, CASE WHEN o.company = 'acme' THEN settled_size('abc') + size_of(o.note) END FROM orders o",
        ];
        await using var engine = await EngineAsync(executor, threshold, batchSize);
        await using var reference = await EngineAsync(ExecutionEngine.Reference, null, 4096);
        foreach (var sql in guarded)
        {
            await AssertSeenAsync(engine, reference, sql, context: null);
        }

        // A branch no row takes.
        var (rows, seen) = await RunAsync(engine, "SELECT o.id, CASE WHEN o.amount > 1000 THEN must(o.note) END FROM orders o", null);
        Assert.Equal(Orders.Length, rows.Count);
        Assert.Empty(seen);
    }

    /// <summary>A volatile function of no column is called once for each row, and no more.</summary>
    [Theory]
    [MemberData(nameof(Ways))]
    public async Task A_volatile_function_is_called_once_for_each_row_kept(ExecutionEngine executor, double? threshold, int batchSize)
    {
        await using var engine = await EngineAsync(executor, threshold, batchSize);

        var (rows, seen) = await RunAsync(engine, "SELECT o.id, tick() FROM orders o WHERE o.company = 'acme'", null);

        Assert.Equal(Kept, seen.Count);
        Assert.Equal(
            Enumerable.Range(1, Kept).Select(n => $"{n}"),
            rows.Select(r => r.Split('|')[1]).OrderBy(n => int.Parse(n, System.Globalization.CultureInfo.InvariantCulture)));
    }

    /// <summary>A function of constants has one answer for a statement, whichever rows a filter leaves.</summary>
    [Theory]
    [MemberData(nameof(Ways))]
    public async Task A_function_of_constants_answers_for_every_row_kept(ExecutionEngine executor, double? threshold, int batchSize)
    {
        await using var engine = await EngineAsync(executor, threshold, batchSize);

        // Of each kind of answer: a number, text, a composite, and none at all.
        const string Settled = "settled_size('abc'), settled('abc'), settled(CAST(NULL AS VARCHAR)), settled_label('abc').text";
        foreach (var (where, kept) in new[] { ("", Orders.Length), (" WHERE o.company = 'acme'", Kept) })
        {
            var (rows, _) = await RunAsync(engine, $"SELECT o.id, {Settled} FROM orders o{where}", null);

            Assert.Equal(kept, rows.Count);
            Assert.All(rows, row => Assert.EndsWith("|3|abc|<null>|abc", row, StringComparison.Ordinal));
        }

        var (guarded, _) = await RunAsync(
            engine, "SELECT o.id, CASE WHEN o.company = 'acme' THEN settled('abc') ELSE 'other' END FROM orders o", null);
        Assert.Equal(Kept, guarded.Count(row => row.EndsWith("|abc", StringComparison.Ordinal)));
        Assert.Equal(Orders.Length - Kept, guarded.Count(row => row.EndsWith("|other", StringComparison.Ordinal)));
    }

    /// <summary>
    /// A policy's own function that fails for some rows: each of those is not admitted, and the others
    /// are, since the function is asked about one row at a time once it has failed.
    /// </summary>
    [Theory]
    [MemberData(nameof(Ways))]
    public async Task A_policys_function_that_fails_for_a_row_keeps_back_that_row_alone(ExecutionEngine executor, double? threshold, int batchSize)
    {
        await using var engine = await EngineAsync(
            executor, threshold, batchSize, new TableEntitlementDescriptor { RowPredicate = "must(note)" });

        var (rows, _) = await RunAsync(engine, "SELECT o.note FROM orders o", Acme);

        Assert.Equal([.. Acmes.Where(n => n != "null")], rows.Order(StringComparer.Ordinal));
    }

    private static readonly RequestContext Acme =
        new() { Scalars = new Dictionary<string, object?> { ["company"] = "acme" } };

    /// <summary>
    /// The statement answers as the reference executor does, and its functions saw every note acme has
    /// and no other.
    /// </summary>
    private async Task AssertSeenAsync(ChalkEngine engine, ChalkEngine reference, string sql, RequestContext? context)
    {
        var expected = await RunAsync(reference, sql, context);
        var actual = await RunAsync(engine, sql, context);

        Assert.True(expected.Rows.SequenceEqual(actual.Rows), $"{sql}\ngave {string.Join(", ", actual.Rows.Except(expected.Rows))}\nnot {string.Join(", ", expected.Rows.Except(actual.Rows))}");
        var seen = actual.Seen.Select(n => n.TrimEnd('!')).Distinct().Order(StringComparer.Ordinal).ToArray();
        Assert.True(Acmes.SequenceEqual(seen), $"{sql}\nwas handed {string.Join(", ", seen.Except(Acmes))} and not {string.Join(", ", Acmes.Except(seen))}");
    }

    private readonly ConcurrentQueue<string> _seen = new();

    private async Task<(IReadOnlyList<string> Rows, IReadOnlyList<string> Seen)> RunAsync(
        ChalkEngine engine, string sql, RequestContext? context)
    {
        _seen.Clear();
        try
        {
            var prepared = context is null
                ? await engine.PrepareAsync(sql, ct: Ct)
                : await engine.WithEntitlements().PrepareAsync(sql, context, ct: Ct);
            await using var execution = await engine.ExecuteAsync(prepared, (IReadOnlyList<object?>?)null, ct: Ct);
            var rows = new List<string>();
            await foreach (var batch in execution.Batches.WithCancellation(Ct))
            {
                using (batch)
                {
                    rows.AddRange(BatchReader.ToRows(batch).Select(row => LeakScan.Row(row)));
                }
            }

            rows.Sort(StringComparer.Ordinal);
            return (rows, [.. _seen]);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new InvalidOperationException($"{sql}: {error.Message}", error);
        }
    }

    private async Task<ChalkEngine> EngineAsync(
        ExecutionEngine executor, double? threshold, int batchSize, TableEntitlementDescriptor? policy = null)
    {
        Assert.SkipWhen(!sidecar.Sidecar.IsAvailable, sidecar.SkipReason ?? string.Empty);
        var text = ChalkType.String(nullable: true);
        var source = new PocoSourceBuilder("own")
            .NamingPolicy(PocoNamingPolicy.SnakeCase)
            .AddTable("orders", (IReadOnlyList<Order>)Orders, t =>
            {
                t.Keyed(o => o.Id);
                if (policy is not null)
                {
                    t.Entitlement(policy);
                }
            })
            .AddFunction("echo", f => f.Scalar<string?, string?>("s").Client())
            .AddFunction("strictly", f => f.Scalar<string, string>("s").Strict().Client())
            .AddFunction("must", f => f.Scalar<string?, bool?>("s").Client())
            .AddFunction("size_of", f => f.Scalar<string?, int?>("s").Client())
            .AddFunction("label", f => f.Scalar<string?, Label>("s").Client())
            .AddFunction("joined", f => f.Scalar()
                .Parameter<int>("id").Parameter<string?>("s").Parameter<decimal>("price").Parameter<string>("tail").Returns<string>().Client())
            .AddFunction("tick", f => f.Scalar<long>().Volatile().Client())
            .AddFunction("settled", f => f.Scalar<string, string>("s").Strict().Stable().Client())
            .AddFunction("settled_label", f => f.Scalar<string?, Label>("s").Stable().Client())
            .AddFunction("settled_size", f => f.Scalar<string, int>("s").Strict().Stable().Client())
            .AddFunction("fixed_kernel", f => f.Scalar().Parameter("s", text).Returns(ChalkType.Int64(nullable: true)).Client())
            .AddFunction("text_kernel", f => f.Scalar().Parameter("s", text).Returns(text).Client())
            .Build();
        return await ChalkEngine.CreateAsync(
            new ChalkEngineOptions
            {
                Sources = [source],
                Planner = sidecar.CreatePlanner(),
                Functions = Register,
                Execution = threshold is { } value
                    ? new ExecutionOptions { Engine = executor, BatchSize = batchSize, SelectionCompactionThreshold = value }
                    : new ExecutionOptions { Engine = executor, BatchSize = batchSize },
            },
            Ct);
    }

    private void Register(IFunctionRegistry registry)
    {
        var ticks = 0L;
        registry.AddScalar<string?, string?>("echo", Saw);
        registry.AddScalar<string, string>("strictly", s =>
        {
            // Never called for a NULL, so the row that has none is noted here for it.
            _seen.Enqueue("null");
            return Saw(s)!;
        });
        registry.AddScalar<string?, bool?>("must", s => Saw(s) is not { } note ? null
            : note.StartsWith("acme", StringComparison.Ordinal) ? true
            : throw new FormatException($"'{note}' is no note of acme's"));
        registry.AddScalar<string?, int?>("size_of", s => Saw(s)?.Length);
        registry.AddScalar<string?, Label>("label", s => new Label(Saw(s), s?.Length ?? 0));
        registry.AddScalar<int?, string?, decimal?, string?, string>(
            "joined", (id, s, price, tail) => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{id} {Saw(s)} {price:0} {tail}"));
        registry.AddScalar("tick", () =>
        {
            _seen.Enqueue("tick");
            return Interlocked.Increment(ref ticks);
        });
        registry.AddScalar<string, string>("settled", s => s);
        registry.AddScalar<string?, Label>("settled_label", s => new Label(s, s?.Length ?? 0));
        registry.AddScalar<string, int>("settled_size", s => s.Length);
        registry.AddKernel("fixed_kernel", new Kernel("fixed_kernel", ChalkType.Int64(nullable: true), Saw));
        registry.AddKernel("text_kernel", new Kernel("text_kernel", ChalkType.String(nullable: true), Saw));
    }

    private string? Saw(string? note)
    {
        _seen.Enqueue(note ?? "null");
        return note;
    }

    /// <summary>A function handed whole columns: it has no row to skip, so it is handed none it should.</summary>
    private sealed class Kernel(string name, ChalkType result, Func<string?, string?> saw) : IVectorFunction
    {
        public FunctionSignature Signature { get; } = new()
        {
            Name = name,
            Parameters = [ChalkType.String(nullable: true)],
            ReturnType = result,
        };

        public void Invoke(ReadOnlySpan<ColumnView> args, ColumnWriter result, in FunctionContext context)
        {
            var text = result.Type.Kind == TypeKind.String;
            var lengths = text ? default : result.Values<long>(context.RowCount);
            var valid = text ? default : result.BeginValidity(context.RowCount);
            if (text)
            {
                result.BeginVarLength(context.RowCount, nullable: true);
            }

            for (var row = 0; row < context.RowCount; row++)
            {
                var note = saw(args[0].IsValid(row) ? Encoding.UTF8.GetString(args[0].VarValue(row)) : null);
                if (text && note is null)
                {
                    result.AppendNull();
                }
                else if (text)
                {
                    result.AppendValue(Encoding.UTF8.GetBytes(note!));
                }
                else if (note is not null)
                {
                    lengths[row] = note.Length;
                    Apache.Arrow.BitUtility.SetBit(valid, row);
                }
            }
        }
    }
}
