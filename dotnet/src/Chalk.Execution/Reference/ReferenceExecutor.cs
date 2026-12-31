using Apache.Arrow;
using Chalk.Catalog;
using Chalk.Execution.Memory;
using Chalk.Execution.Vectors;
using Chalk.Ir;
using Chalk.Sources;
using CatalogContext = Chalk.Catalog.CatalogContext;

namespace Chalk.Execution.Reference;

/// <summary>
/// The independent, deliberately naive implementation of the same IR (D13, invariant I4). Rows are
/// <c>object?[]</c>, every operator materialises its whole input, and nothing here shares a kernel or
/// an operator with the vectorised engine — only <c>ArrowTypeMapping</c> and the parameter binder,
/// which is exactly what §8 permits.
/// </summary>
/// <remarks>
/// Its only job is to be obviously correct and to disagree loudly. A host reaches it through
/// <c>ExecutionOptions.Engine = Reference</c>, which is useful when a wrong result is suspected in
/// production.
/// </remarks>
internal sealed class ReferenceExecutor
{
    private readonly CompiledPlan _plan;
    private readonly CatalogContext _catalog;
    private readonly IReadOnlyDictionary<string, ISourceRuntime> _sources;
    private readonly ExecutionSettings _settings;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<IReadOnlyList<object?>>> _relations;

    /// <summary>Each shared subtree's rows for the execution under way, by id (D338).</summary>
    private readonly Dictionary<uint, List<object?[]>> _sharedRows = [];

    public ReferenceExecutor(
        CompiledPlan plan,
        CatalogContext catalog,
        IReadOnlyDictionary<string, ISourceRuntime> sources,
        ExecutionSettings settings,
        IReadOnlyDictionary<string, IReadOnlyList<IReadOnlyList<object?>>>? relations = null)
    {
        _plan = plan;
        _catalog = catalog;
        _sources = sources;
        _settings = settings;
        _relations = relations ?? Operators.OperatorContext.NoRelations;
    }

    public async IAsyncEnumerable<RecordBatch> ExecuteAsync(
        ScalarValue[] parameters,
        ExecutionStats stats,
        ExecutionArena arena,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var started = _settings.TimeProvider.GetTimestamp();

        // Every row is read here, so the tables are pinned for this and let go after it (F188), and
        // the time is read with them (D341).
        var readSet = _plan.NewReadSet();
        List<object?[]> rows;
        _sharedRows.Clear();
        var now = _plan.PinNow(readSet, arena);
        try
        {
            _plan.ClockInto(parameters, now);
            var interpreter = new ReferenceInterpreter(
                [.. parameters.Select(ToReferenceValue)],
                _catalog,
                _settings.Functions,
                BoundSlots.Of(_plan.BoundScalars, _plan.ParameterTypes.Count))
            {
                Now = now,
                ContextRelations = name => _relations.TryGetValue(name, out var relation) ? relation : null,
            };

            // Each catalog's part first, whether or not the statement comes to read it.
            for (var i = 0; i < _plan.Plan.Shared.Count; i++)
            {
                if (_plan.Plan.Shared[i].Catalog.Length > 0)
                {
                    await SharedAsync(_plan.Plan.Shared[i].Id, "root", interpreter, stats, arena, ct).ConfigureAwait(false);
                }
            }

            rows = await EvaluateAsync(_plan.Plan.Root, "root", interpreter, stats, arena, ct)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or ChalkException))
        {
            throw new ExecutionException(_plan.Plan.PlanDigest, "root", exception.Message, exception);
        }
        finally
        {
            CompiledPlan.Unpin(readSet, arena);
        }

        try
        {
            foreach (var batch in ReferenceValues.ToBatches(
                rows,
                _plan.OutputSchema,
                _plan.OutputTypes,
                _settings.BatchSize,
                ManagedMemoryAllocator.Instance))
            {
                ct.ThrowIfCancellationRequested();
                stats.AddRowsProduced(batch.Length);
                stats.AddBatchesProduced(1);
                yield return batch;
            }
        }
        finally
        {
            stats.Elapsed = _settings.TimeProvider.GetElapsedTime(started);
        }
    }

    /// <summary>The parameter binder is shared with the engine (§8); its scalars are unpacked here.</summary>
    internal static object? ToReferenceValue(ScalarValue scalar)
    {
        if (scalar.IsNull)
        {
            return null;
        }

        return scalar.Type.Kind switch
        {
            TypeKind.Bool => scalar.Integer != 0,
            TypeKind.Fp32 => scalar.Single,
            TypeKind.Fp64 => scalar.Double,
            TypeKind.String => scalar.Text ?? string.Empty,
            TypeKind.Binary or TypeKind.Uuid => scalar.Bytes ?? [],
            TypeKind.Decimal => ReferenceValues.ReadDecimal(scalar.ReadBytes(), scalar.Type.Scale),
            _ => scalar.Integer,
        };
    }

    /// <summary>
    /// A <c>LIMIT</c> or <c>OFFSET</c> bound, on the same terms the compiled executor reads one
    /// (D285): the parameter's value when the plan carries a parameter, else the literal. A NULL or
    /// a negative value is refused by name, so the oracle and the executor refuse the same
    /// executions.
    /// </summary>
    private static long Bound(
        DynamicParam param, bool hasParam, long literal, ReferenceInterpreter interpreter, string clause)
    {
        if (!hasParam)
        {
            return literal;
        }

        var value = interpreter.Parameter(param);
        if (value is null)
        {
            throw new InvalidOperationException(
                $"NULL was bound to the {clause} bound {Named(param)}; a {clause} bound is a count, "
                + "and NULL is not one.");
        }

        // The integer kinds and a scale-zero decimal are what a count can arrive as; a fraction is
        // refused rather than rounded, because a bound is a number of rows and never a share of them.
        if (value is decimal number && decimal.Truncate(number) != number)
        {
            throw new InvalidOperationException(
                $"{number} was bound to the {clause} bound {Named(param)}; a {clause} bound is a "
                + "whole number of rows, never a fraction or a share of them.");
        }

        if (value is not (decimal or long or int or short or sbyte))
        {
            throw new InvalidOperationException(
                $"a {value.GetType().Name} was bound to the {clause} bound {Named(param)}; a "
                + $"{clause} bound is a whole number of rows, and that type cannot be one.");
        }

        var bound = Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
        if (bound < 0)
        {
            throw new InvalidOperationException(
                $"{bound} was bound to the {clause} bound {Named(param)}; a {clause} bound must be "
                + "zero or more.");
        }

        return bound;
    }

    /// <summary>A parameter as the plan names it, for a refusal: <c>?1</c>, or its bound key.</summary>
    private static string Named(DynamicParam param) =>
        param.BoundKey.Length == 0
            ? "?" + param.Index.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : param.BoundKey;

    /// <summary>
    /// The quarantine the node being evaluated stands in (F302, design 82): the entitled tables of the
    /// nearest quarantined node above, or null outside one. The reference evaluates one node at a time.
    /// </summary>
    private string? _quarantine;

    private async ValueTask<List<object?[]>> SharedAsync(
        uint id,
        string path,
        ReferenceInterpreter interpreter,
        ExecutionStats stats,
        ExecutionArena arena,
        CancellationToken ct)
    {
        if (!_sharedRows.TryGetValue(id, out var shared))
        {
            var body = _plan.Plan.Shared.FirstOrDefault(s => s.Id == id)?.Rel
                ?? throw new InvalidPlanException("I-IR-4", path, $"the plan lists no shared plan {id}");
            shared = await EvaluateAsync(body, $"shared#{id}", interpreter, stats, arena, ct).ConfigureAwait(false);
            _sharedRows[id] = shared;
        }

        return shared;
    }

    private async ValueTask<List<object?[]>> EvaluateAsync(
        Rel rel,
        string parentPath,
        ReferenceInterpreter interpreter,
        ExecutionStats stats,
        ExecutionArena arena,
        CancellationToken ct)
    {
        if (rel.Quarantine.Length == 0)
        {
            return await EvaluateNodeAsync(rel, parentPath, interpreter, stats, arena, ct).ConfigureAwait(false);
        }

        // The root of a quarantine: what beneath it did not settle closed withholds the result.
        var outer = _quarantine;
        _quarantine = rel.Quarantine;
        try
        {
            return await EvaluateNodeAsync(rel, parentPath, interpreter, stats, arena, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (IndeterminateLedger.IsDataError(error))
        {
            arena.Indeterminate?.Record(rel.Quarantine, IndeterminateResolution.StatementWithheld, 1, error);
            throw new PolicyIndeterminateException(
                rel.Quarantine, arena.Indeterminate?.CorrelationId ?? Guid.NewGuid(), IndeterminateLedger.SqlStateOf(error));
        }
        finally
        {
            _quarantine = outer;
        }
    }

    private async ValueTask<List<object?[]>> EvaluateNodeAsync(
        Rel rel,
        string parentPath,
        ReferenceInterpreter interpreter,
        ExecutionStats stats,
        ExecutionArena arena,
        CancellationToken ct)
    {
        var path = $"{parentPath}/{rel.KindCase}";
        switch (rel.KindCase)
        {
            case Rel.KindOneofCase.Read:
                return await ReadAsync(rel, path, stats, arena, ct).ConfigureAwait(false);

            case Rel.KindOneofCase.IndexLookup:
                return await IndexLookupAsync(rel, path, interpreter, stats, arena, ct)
                    .ConfigureAwait(false);

            case Rel.KindOneofCase.RemoteQuery:
                // The oracle must not depend on any source's query engine (D13, D39): it runs a
                // PUSHDOWN_LEVEL_NONE plan, where a remote table is a plain Read through the
                // source's own scan path and every predicate is evaluated here. A RemoteQuery in an
                // oracle plan means the level was wrong, not that a node is missing.
                throw new UnsupportedFeatureException(
                    ChalkErrorCodes.UnsupportedOperator,
                    "RemoteQuery in the reference executor",
                    "The reference executor is the I4 oracle and runs plans made at "
                    + "PushdownLevel.None, where nothing is pushed into a source. Plan with "
                    + "ExecutionOptions.Engine = Reference and PushdownLevel.None.");

            case Rel.KindOneofCase.VirtualTable:
            {
                var rows = new List<object?[]>(rel.VirtualTable.Rows.Count);
                foreach (var row in rel.VirtualTable.Rows)
                {
                    rows.Add([.. row.Values.Select(v => interpreter.Evaluate(v, []))]);
                }

                return rows;
            }

            case Rel.KindOneofCase.BoundTable:
            {
                // The relation the host bound under this name (§4). The oracle binds it the way it
                // binds a parameter — the one thing §8 lets the two engines share — and then reads
                // it row by row like any other literal table.
                var name = rel.BoundTable.Name;
                if (!_relations.TryGetValue(name, out var supplied))
                {
                    throw new ExecutionException(
                        ChalkErrorCodes.InvalidContext,
                        _plan.Plan.PlanDigest,
                        path,
                        $"the plan reads the context relation '{name}' and the execution bound "
                        + "none.",
                        innerException: null);
                }

                var types = rel.RowType.Fields.Select(f => ChalkType.FromProto(f.Type)).ToList();
                var rows = new List<object?[]>(supplied.Count);
                foreach (var row in supplied)
                {
                    rows.Add(
                        [.. ParameterBinder.Bind(row, types).Select(ToReferenceValue)]);
                }

                return rows;
            }

            case Rel.KindOneofCase.Filter:
            {
                var input = await EvaluateAsync(rel.Filter.Input, path, interpreter, stats, arena, ct)
                    .ConfigureAwait(false);
                var kept = new List<object?[]>();
                long settled = 0;
                Exception? first = null;
                foreach (var row in input)
                {
                    bool pass;
                    try
                    {
                        pass = interpreter.IsTrue(rel.Filter.Condition, row);
                    }
                    catch (Exception error) when (_quarantine is not null && IndeterminateLedger.IsDataError(error))
                    {
                        // Inside a quarantine a row whose condition raises is not admitted (F302).
                        settled++;
                        first ??= error;
                        pass = false;
                    }

                    if (pass)
                    {
                        kept.Add(row);
                    }
                }

                if (first is not null)
                {
                    arena.Indeterminate?.Record(_quarantine!, IndeterminateResolution.RowsNotAdmitted, settled, first);
                }

                return kept;
            }

            case Rel.KindOneofCase.Project:
            {
                var input = await EvaluateAsync(rel.Project.Input, path, interpreter, stats, arena, ct)
                    .ConfigureAwait(false);
                var projected = new List<object?[]>(input.Count);
                foreach (var row in input)
                {
                    var values = new object?[rel.Project.Exprs.Count];
                    for (var i = 0; i < values.Length; i++)
                    {
                        values[i] = interpreter.Evaluate(rel.Project.Exprs[i], row);
                    }

                    projected.Add(values);
                }

                return projected;
            }

            case Rel.KindOneofCase.Sort:
            {
                var input = await EvaluateAsync(rel.Sort.Input, path, interpreter, stats, arena, ct)
                    .ConfigureAwait(false);
                input.Sort(new ReferenceRowComparer(rel.Sort.Fields));
                return input;
            }

            case Rel.KindOneofCase.Fetch:
            {
                var input = await EvaluateAsync(rel.Fetch.Input, path, interpreter, stats, arena, ct)
                    .ConfigureAwait(false);
                var offset = Bound(
                    rel.Fetch.OffsetParam, rel.Fetch.OffsetParam is not null, rel.Fetch.Offset, interpreter, "OFFSET");
                var skipped = input.Skip((int)Math.Min(offset, int.MaxValue));
                if (!rel.Fetch.HasCount && rel.Fetch.CountParam is null)
                {
                    return [.. skipped];
                }

                var count = Bound(
                    rel.Fetch.CountParam, rel.Fetch.CountParam is not null, rel.Fetch.Count, interpreter, "LIMIT");
                return [.. skipped.Take((int)Math.Min(count, int.MaxValue))];
            }

            case Rel.KindOneofCase.TopN:
            {
                var input = await EvaluateAsync(rel.TopN.Input, path, interpreter, stats, arena, ct)
                    .ConfigureAwait(false);
                input.Sort(new ReferenceRowComparer(rel.TopN.Fields));
                var offset = Bound(
                    rel.TopN.OffsetParam, rel.TopN.OffsetParam is not null, rel.TopN.Offset, interpreter, "OFFSET");
                var count = Bound(
                    rel.TopN.CountParam, rel.TopN.CountParam is not null, rel.TopN.Count, interpreter, "LIMIT");
                return [.. input
                    .Skip((int)Math.Min(offset, int.MaxValue))
                    .Take((int)Math.Min(count, int.MaxValue))];
            }

            case Rel.KindOneofCase.Aggregate:
            case Rel.KindOneofCase.HashAggregate:
            {
                var aggregate = rel.KindCase == Rel.KindOneofCase.Aggregate
                    ? rel.Aggregate
                    : rel.HashAggregate.Aggregate;
                var input = await EvaluateAsync(aggregate.Input, path, interpreter, stats, arena, ct)
                    .ConfigureAwait(false);
                return ReferenceAggregation.Run(aggregate, input, interpreter);
            }

            case Rel.KindOneofCase.Join:
                return await JoinAsync(
                        rel.Join.Left,
                        rel.Join.Right,
                        rel.Join.Type,
                        (row, _) => rel.Join.Condition is null || interpreter.IsTrue(rel.Join.Condition, row),
                        path,
                        interpreter,
                        stats,
                        arena,
                        ct)
                    .ConfigureAwait(false);

            case Rel.KindOneofCase.HashJoin:
                return await EquiJoinAsync(
                        rel.HashJoin.Left,
                        rel.HashJoin.Right,
                        rel.HashJoin.Type,
                        rel.HashJoin.LeftKeys,
                        rel.HashJoin.RightKeys,
                        rel.HashJoin.PostJoinFilter,
                        path,
                        interpreter,
                        stats,
                        arena,
                        ct)
                    .ConfigureAwait(false);

            case Rel.KindOneofCase.MergeJoin:
                return await EquiJoinAsync(
                        rel.MergeJoin.Left,
                        rel.MergeJoin.Right,
                        rel.MergeJoin.Type,
                        rel.MergeJoin.LeftKeys,
                        rel.MergeJoin.RightKeys,
                        rel.MergeJoin.PostJoinFilter,
                        path,
                        interpreter,
                        stats,
                        arena,
                        ct)
                    .ConfigureAwait(false);

            case Rel.KindOneofCase.NestedLoopJoin:
                return await JoinAsync(
                        rel.NestedLoopJoin.Left,
                        rel.NestedLoopJoin.Right,
                        rel.NestedLoopJoin.Type,
                        (row, _) => rel.NestedLoopJoin.Condition is null
                            || interpreter.IsTrue(rel.NestedLoopJoin.Condition, row),
                        path,
                        interpreter,
                        stats,
                        arena,
                        ct)
                    .ConfigureAwait(false);

            case Rel.KindOneofCase.AsOfJoin:
                return await AsOfJoinAsync(rel.AsOfJoin, path, interpreter, stats, arena, ct)
                    .ConfigureAwait(false);

            case Rel.KindOneofCase.AsOfLookupJoin:
                return await AsOfJoinAsync(AsOfJoinOverTheTable(rel), path, interpreter, stats, arena, ct)
                    .ConfigureAwait(false);

            case Rel.KindOneofCase.SharedRef:
                // A shared subtree, evaluated once for the execution, its rows given to every use
                // (D338). Each use gets its own list, because a sort orders the list it is given.
                return [.. await SharedAsync(rel.SharedRef.Id, path, interpreter, stats, arena, ct).ConfigureAwait(false)];

            case Rel.KindOneofCase.Window:
            {
                var input = await EvaluateAsync(rel.Window.Input, path, interpreter, stats, arena, ct)
                    .ConfigureAwait(false);
                return ReferenceWindow.Run(rel.Window, input, interpreter);
            }

            case Rel.KindOneofCase.Hop:
            {
                var input = await EvaluateAsync(rel.Hop.Input, path, interpreter, stats, arena, ct)
                    .ConfigureAwait(false);
                return ReferenceExpansions.Hop(rel.Hop, input, interpreter);
            }

            case Rel.KindOneofCase.Session:
            {
                var input = await EvaluateAsync(rel.Session.Input, path, interpreter, stats, arena, ct)
                    .ConfigureAwait(false);
                return ReferenceExpansions.Session(rel.Session, input, interpreter);
            }

            case Rel.KindOneofCase.Unnest:
            {
                var input = await EvaluateAsync(rel.Unnest.Input, path, interpreter, stats, arena, ct)
                    .ConfigureAwait(false);
                return ReferenceExpansions.Unnest(rel.Unnest, input);
            }

            case Rel.KindOneofCase.TableFunctionScan:
            {
                // D78: the host's producer, called with the same arguments and read through the same
                // accessors the vectorised operator uses.
                var scan = rel.TableFunctionScan;
                var arguments = new object?[scan.Args.Count];
                for (var i = 0; i < arguments.Length; i++)
                {
                    arguments[i] = interpreter.Evaluate(scan.Args[i], []);
                }

                var reader = interpreter.UserTable(scan.Function, arguments);
                var produced = new List<object?[]>();
                foreach (var row in reader.Rows(null))
                {
                    produced.Add(reader.Read(row));
                }

                return produced;
            }

            case Rel.KindOneofCase.SetOp:
            {
                var inputs = new List<List<object?[]>>(rel.SetOp.Inputs.Count);
                foreach (var input in rel.SetOp.Inputs)
                {
                    inputs.Add(await EvaluateAsync(input, path, interpreter, stats, arena, ct)
                        .ConfigureAwait(false));
                }

                return ReferenceExpansions.SetOp(rel.SetOp.Kind, inputs);
            }

            case Rel.KindOneofCase.PartitionedScan:
            {
                // Not a pushdown artefact: a partitioned table has this shape at every level (D106),
                // so the oracle reads one too — sequentially, in partition order, which is the whole
                // difference from the vectorised operator. The union claims no ordering, so any
                // order is correct and a deterministic one is what a differential wants.
                var partitions = new List<object?[]>();
                foreach (var partition in rel.PartitionedScan.Partitions)
                {
                    partitions.AddRange(
                        await EvaluateAsync(partition, path, interpreter, stats, arena, ct)
                            .ConfigureAwait(false));
                }

                return partitions;
            }

            case Rel.KindOneofCase.LookupJoin:
            case Rel.KindOneofCase.AdaptiveJoin:
            case Rel.KindOneofCase.MaterialisedInput:
                // The federation strategies, refused by name (D109). The reference executor is rev
                // 3's federation oracle: it pulls every remote table through its own scan path and
                // joins locally, which is what makes it an independent answer. A plan made at
                // PushdownLevel.None has no strategy in it at all — the joins are ordinary ones over
                // ordinary Reads — so one of these here means the level was wrong.
                throw new UnsupportedFeatureException(
                    ChalkErrorCodes.UnsupportedOperator,
                    rel.KindCase + " in the reference executor",
                    "The reference executor is the federation oracle and runs plans made at "
                    + "PushdownLevel.None, where no cross-source strategy is chosen at all. Plan "
                    + "with ExecutionOptions.Engine = Reference and PushdownLevel.None.");

            default:
                throw new UnsupportedFeatureException(
                    ChalkErrorCodes.UnsupportedOperator,
                    rel.KindCase.ToString(),
                    "The reference executor does not run this node.");
        }
    }

    /// <summary>
    /// Every join but ASOF, as nested loops over both inputs with the whole condition evaluated on
    /// each candidate row (D45). Obviously correct, quadratic, and sharing nothing with the
    /// vectorised operators — which is the entire point of an oracle.
    /// </summary>
    private async ValueTask<List<object?[]>> JoinAsync(
        Rel leftRel,
        Rel rightRel,
        JoinType type,
        Func<object?[], int, bool> matches,
        string path,
        ReferenceInterpreter interpreter,
        ExecutionStats stats,
        ExecutionArena arena,
        CancellationToken ct)
    {
        var left = await EvaluateAsync(leftRel, path, interpreter, stats, arena, ct).ConfigureAwait(false);
        var right = await EvaluateAsync(rightRel, path, interpreter, stats, arena, ct).ConfigureAwait(false);
        var leftWidth = leftRel.RowType.Fields.Count;
        var rightWidth = rightRel.RowType.Fields.Count;
        var projectsRight = type is not (JoinType.Semi or JoinType.Anti);

        var rows = new List<object?[]>();
        var matchedRight = new bool[right.Count];
        foreach (var leftRow in left)
        {
            ct.ThrowIfCancellationRequested();
            var matchedLeft = false;
            for (var r = 0; r < right.Count; r++)
            {
                var joined = Concat(leftRow, right[r], leftWidth, rightWidth);
                if (!matches(joined, r))
                {
                    continue;
                }

                matchedLeft = true;
                matchedRight[r] = true;
                if (type is JoinType.Semi or JoinType.Anti)
                {
                    break;
                }

                rows.Add(joined);
            }

            switch (type)
            {
                case JoinType.Semi when matchedLeft:
                case JoinType.Anti when !matchedLeft:
                    rows.Add([.. leftRow]);
                    break;
                case JoinType.Left or JoinType.Full when !matchedLeft:
                    rows.Add(Concat(leftRow, null, leftWidth, rightWidth));
                    break;
                default:
                    break;
            }
        }

        if (projectsRight && type is JoinType.Right or JoinType.Full)
        {
            for (var r = 0; r < right.Count; r++)
            {
                if (!matchedRight[r])
                {
                    rows.Add(Concat(null, right[r], leftWidth, rightWidth));
                }
            }
        }

        return rows;
    }

    /// <summary>An equi-join, as the same nested loops with the keys as the condition.</summary>
    private ValueTask<List<object?[]>> EquiJoinAsync(
        Rel leftRel,
        Rel rightRel,
        JoinType type,
        IReadOnlyList<uint> leftKeys,
        IReadOnlyList<uint> rightKeys,
        Expr? residual,
        string path,
        ReferenceInterpreter interpreter,
        ExecutionStats stats,
        ExecutionArena arena,
        CancellationToken ct)
    {
        var leftWidth = leftRel.RowType.Fields.Count;
        return JoinAsync(
            leftRel,
            rightRel,
            type,
            (joined, _) =>
            {
                for (var k = 0; k < leftKeys.Count; k++)
                {
                    var a = joined[(int)leftKeys[k]];
                    var b = joined[leftWidth + (int)rightKeys[k]];

                    // A NULL key never matches, which is why this is not GroupEquals.
                    if (a is null || b is null || ReferenceValues.Compare(a, b) != 0)
                    {
                        return false;
                    }
                }

                return residual is null || interpreter.IsTrue(residual, joined);
            },
            path,
            interpreter,
            stats,
            arena,
            ct);
    }

    /// <summary>
    /// An ASOF join that seeks an index (D338), as the plain join it answers: over the whole table,
    /// read and filtered to the fixed values, with no index at all. A fixed column the projection does
    /// not carry is read for the filter and projected away again.
    /// </summary>
    private AsOfJoin AsOfJoinOverTheTable(Rel rel)
    {
        var seek = rel.AsOfLookupJoin;
        var descriptor = _catalog.FindTable(seek.Table.Schema, seek.Table.Table)
            ?? throw new InvalidPlanException(
                "I-IR-6", "AsOfLookupJoin", $"the catalog has no table {seek.Table.Schema}.{seek.Table.Table}");

        var read = new Read { Table = seek.Table };
        read.Projection.AddRange(seek.Projection);
        foreach (var column in seek.FixedColumns.Where(c => !seek.Projection.Contains(c)))
        {
            read.Projection.Add(column);
        }

        var row = new RowType();
        foreach (var column in read.Projection)
        {
            var declared = descriptor.Table.Columns[(int)column];
            row.Fields.Add(new Chalk.Ir.Field { Name = declared.Name, Type = declared.Type.ToProto() });
        }

        var right = new Rel { RowType = row, Read = read };
        if (seek.FixedColumns.Count > 0)
        {
            var conjuncts = seek.FixedColumns.Select((column, i) =>
            {
                var at = read.Projection.IndexOf(column);
                var call = new ScalarCall { Function = FunctionId.Eq };
                call.Args.Add(new Expr { Type = row.Fields[at].Type, FieldRef = new FieldRef { Index = (uint)at } });
                call.Args.Add(seek.FixedValues[i]);
                return new Expr { Type = new Chalk.Ir.Type { Kind = TypeKind.Bool, Nullable = true }, Call = call };
            }).ToList();
            var condition = conjuncts[0];
            if (conjuncts.Count > 1)
            {
                var and = new ScalarCall { Function = FunctionId.And };
                and.Args.AddRange(conjuncts);
                condition = new Expr { Type = new Chalk.Ir.Type { Kind = TypeKind.Bool, Nullable = true }, Call = and };
            }

            right = new Rel { RowType = row, Filter = new Filter { Input = right, Condition = condition } };
        }

        if (read.Projection.Count > seek.Projection.Count)
        {
            var kept = new RowType();
            var project = new Project { Input = right };
            for (var i = 0; i < seek.Projection.Count; i++)
            {
                kept.Fields.Add(row.Fields[i]);
                project.Exprs.Add(new Expr { Type = row.Fields[i].Type, FieldRef = new FieldRef { Index = (uint)i } });
            }

            right = new Rel { RowType = kept, Project = project };
        }

        var join = new AsOfJoin
        {
            Left = seek.Left,
            Right = right,
            LeftTime = seek.LeftTime,
            RightTime = seek.RightTime,
            Match = seek.Match,
            Type = seek.Type,
        };
        join.LeftKeys.AddRange(seek.LeftKeys);
        join.RightKeys.AddRange(seek.RightKeys);
        return join;
    }

    /// <summary>
    /// <c>ASOF</c>, as a direct scan: for every left row, look at every right row and keep the
    /// closest match. No index, no sort, no binary search — the only thing it shares with the
    /// operator is the semantics of D41, which is what makes disagreement meaningful.
    /// </summary>
    private async ValueTask<List<object?[]>> AsOfJoinAsync(
        AsOfJoin join,
        string path,
        ReferenceInterpreter interpreter,
        ExecutionStats stats,
        ExecutionArena arena,
        CancellationToken ct)
    {
        var left = await EvaluateAsync(join.Left, path, interpreter, stats, arena, ct).ConfigureAwait(false);
        var right = await EvaluateAsync(join.Right, path, interpreter, stats, arena, ct).ConfigureAwait(false);
        var leftWidth = join.Left.RowType.Fields.Count;
        var rightWidth = join.Right.RowType.Fields.Count;
        var backwards = join.Match is AsOfMatch.Ge or AsOfMatch.Gt;
        var strict = join.Match is AsOfMatch.Gt or AsOfMatch.Lt;

        var rows = new List<object?[]>(left.Count);
        foreach (var leftRow in left)
        {
            ct.ThrowIfCancellationRequested();
            var leftTime = leftRow[(int)join.LeftTime];
            object?[]? best = null;
            object? bestTime = null;

            if (leftTime is not null)
            {
                for (var r = 0; r < right.Count; r++)
                {
                    var rightRow = right[r];
                    var rightTime = rightRow[(int)join.RightTime];
                    if (rightTime is null || !KeysEqual(join, leftRow, rightRow))
                    {
                        continue;
                    }

                    var order = ReferenceValues.Compare(leftTime, rightTime);
                    var qualifies = backwards
                        ? (strict ? order > 0 : order >= 0)
                        : (strict ? order < 0 : order <= 0);
                    if (!qualifies)
                    {
                        continue;
                    }

                    // Closest wins; on a tie the first right row wins (D41), so a later row with the
                    // same time is never taken.
                    if (bestTime is null
                        || (backwards
                            ? ReferenceValues.Compare(rightTime, bestTime) > 0
                            : ReferenceValues.Compare(rightTime, bestTime) < 0))
                    {
                        best = rightRow;
                        bestTime = rightTime;
                    }
                }
            }

            if (best is not null)
            {
                rows.Add(Concat(leftRow, best, leftWidth, rightWidth));
            }
            else if (join.Type == JoinType.Left)
            {
                rows.Add(Concat(leftRow, null, leftWidth, rightWidth));
            }
        }

        return rows;
    }

    private static bool KeysEqual(AsOfJoin join, object?[] leftRow, object?[] rightRow)
    {
        for (var k = 0; k < join.LeftKeys.Count; k++)
        {
            var a = leftRow[(int)join.LeftKeys[k]];
            var b = rightRow[(int)join.RightKeys[k]];
            if (a is null || b is null || ReferenceValues.Compare(a, b) != 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The joined row: left fields then right fields, with NULLs for the absent side.</summary>
    private static object?[] Concat(object?[]? left, object?[]? right, int leftWidth, int rightWidth)
    {
        var row = new object?[leftWidth + rightWidth];
        if (left is not null)
        {
            System.Array.Copy(left, row, leftWidth);
        }

        if (right is not null)
        {
            System.Array.Copy(right, 0, row, leftWidth, rightWidth);
        }

        return row;
    }

    /// <summary>
    /// An index lookup, run as a full scan with the ranges turned back into predicates (D39).
    ///
    /// <para>
    /// Deliberately so. The oracle's job is <em>results</em>, so it must not depend on any index
    /// implementation, least of all a host-supplied one: a lookup that returns a row the predicate
    /// would not select, or misses one it would, fails the differential test whatever the index did.
    /// What this does not check is covered elsewhere — the ordering guarantee by the ORDER BY-based
    /// comparison rules, <c>RowsScanned</c> by the instrumentation tests, and performance by nothing,
    /// on purpose. It is slower on index plans, which is irrelevant to tests.
    /// </para>
    /// </summary>
    private async ValueTask<List<object?[]>> IndexLookupAsync(
        Rel rel,
        string path,
        ReferenceInterpreter interpreter,
        ExecutionStats stats,
        ExecutionArena arena,
        CancellationToken ct)
    {
        var lookup = rel.IndexLookup;
        var table = lookup.Table;
        if (!_sources.TryGetValue(table.SourceId, out var source))
        {
            throw new UnsupportedFeatureException(
                ChalkErrorCodes.UnknownSource,
                $"source '{table.SourceId}'", "The engine holds no source with that id.");
        }

        var descriptor = _catalog.FindTable(table.Schema, table.Table)
            ?? throw new InvalidPlanException(
                "I-IR-6", path, $"the catalog has no table {table.Schema}.{table.Table}");
        var index = descriptor.Table.Indexes.FirstOrDefault(
            i => string.Equals(i.Name, lookup.Index, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidPlanException(
                "I-IR-6", path, $"table {table.Schema}.{table.Table} declares no index '{lookup.Index}'");

        // The key columns as positions in this node's own row, which is what the ranges bound.
        var projection = lookup.Projection.Select(i => (int)i).ToList();
        var keyFields = index.Columns.Select(c => projection.IndexOf(c)).ToList();

        var schema = ArrowTypeMapping.ToArrowSchema(rel.RowType);
        var types = rel.RowType.Fields.Select(f => ChalkType.FromProto(f.Type)).ToArray();
        var request = new ScanRequest
        {
            Table = descriptor.Table.Name,
            Projection = projection,
            OutputSchema = schema,
            BatchSize = Math.Max(1, _settings.BatchSize),
        };

        var scanned = new List<object?[]>();
        await foreach (var batch in source
            .ScanAsync(request, new ScanContext { Stats = stats, Arena = arena }, ct)
            .WithCancellation(ct))
        {
            try
            {
                ReferenceValues.ReadBatch(batch, types, scanned);
            }
            finally
            {
                batch.Dispose();
            }
        }

        var kept = new List<object?[]>();
        foreach (var row in scanned)
        {
            ct.ThrowIfCancellationRequested();
            if (Matches(row, keyFields, index, lookup.Ranges, interpreter))
            {
                kept.Add(row);
            }
        }

        if (lookup.Residual is not null)
        {
            kept = [.. kept.Where(row => interpreter.IsTrue(lookup.Residual, row))];
        }

        // "Rows come out in the index's key order" is part of what the IR node promises (02-ir.md
        // §4), and a scan-and-filter delivers the table's order instead. Sorting here keeps the
        // oracle's *results* — the rows and their order — the ones the plan claims, while still
        // depending on no index implementation at all: the key is read from the row.
        // D257: a clustered index is an ordered one with a copy of its columns beside it, so it makes
        // the same promise about the order its rows come out in.
        if (index.Kind is IndexKind.Ordered or IndexKind.Clustered && keyFields.All(f => f >= 0))
        {
            var order = index.Key()
                .Select((key, position) => new SortField
                {
                    Expr = new Expr
                    {
                        Type = rel.RowType.Fields[keyFields[position]].Type,
                        FieldRef = new FieldRef { Index = (uint)keyFields[position] },
                    },
                    Direction = key.Direction,
                })
                .ToList();
            kept.Sort(new ReferenceRowComparer(order));

            // D283: the same rows, from the last to the first. The oracle reverses the order it
            // already put them in rather than knowing how to walk an index backwards.
            if (lookup.Reverse)
            {
                kept.Reverse();
            }
        }

        return kept;
    }

    /// <summary>True when the row falls inside any range: the union the ranges stand for.</summary>
    private static bool Matches(
        object?[] row,
        IReadOnlyList<int> keyFields,
        IndexDescriptor index,
        IReadOnlyList<IndexRange> ranges,
        ReferenceInterpreter interpreter)
    {
        foreach (var range in ranges)
        {
            if (InRange(row, keyFields, index, range, interpreter))
            {
                return true;
            }
        }

        return false;
    }

    private static bool InRange(
        object?[] row, IReadOnlyList<int> keyFields, IndexDescriptor index, IndexRange range, ReferenceInterpreter interpreter)
    {
        var bounded = Math.Max(range.Lower.Count, range.Upper.Count);
        for (var i = 0; i < bounded; i++)
        {
            if (i >= keyFields.Count || keyFields[i] < 0 || row[keyFields[i]] is null)
            {
                // A NULL in a bounded column never matches: the range stands for a comparison, and a
                // comparison with NULL is unknown.
                return false;
            }
        }

        // D282: the last lower bound is a LIKE pattern rather than a value. The oracle reads it as
        // the predicate it stands for — the columns before it are equalities and the last starts
        // with the prefix — rather than as the half-open range the client resolves it into, so it
        // depends on nothing the engine under test does.
        if (range.Prefix)
        {
            return InPrefix(row, keyFields, range, interpreter);
        }

        return Side(row, keyFields, index, range.Lower, range.LowerInclusive, below: true, interpreter)
            && Side(row, keyFields, index, range.Upper, range.UpperInclusive, below: false, interpreter);
    }

    /// <summary>
    /// A prefix range: an equality prefix, and then "starts with the pattern's literal start" (D282),
    /// read through the pattern's escape (D313). For a pattern that is not a bare prefix that holds
    /// more rows than the pattern matches, and the lookup's residual decides the rest (D314) — which
    /// this oracle applies to every row it keeps.
    /// </summary>
    private static bool InPrefix(
        object?[] row, IReadOnlyList<int> keyFields, IndexRange range, ReferenceInterpreter interpreter)
    {
        for (var i = 0; i + 1 < range.Lower.Count; i++)
        {
            var value = interpreter.Evaluate(range.Lower[i], row);
            if (value is null || ReferenceValues.Compare(row[keyFields[i]]!, value) != 0)
            {
                return false;
            }
        }

        var last = range.Lower.Count - 1;
        var pattern = IndexPrefix.AsText(interpreter.Evaluate(range.Lower[last], row));
        if (pattern is null)
        {
            return false;
        }

        var escape = range.Escape.Length > 0 ? range.Escape : null;
        LikePattern.Validate(pattern, escape);
        var start = LikePattern.LiteralStart(pattern, escape, out _);
        return IndexPrefix.AsText(row[keyFields[last]]) is { } text
            && text.StartsWith(start, StringComparison.Ordinal);
    }

    /// <summary>
    /// One side of a range, compared column by column until the first difference, in the index's own order:
    /// down a descending column a larger value comes first, so it is below a smaller one (D281, F570).
    /// </summary>
    private static bool Side(
        object?[] row,
        IReadOnlyList<int> keyFields,
        IndexDescriptor index,
        IReadOnlyList<Expr> bound,
        bool inclusive,
        bool below,
        ReferenceInterpreter interpreter)
    {
        if (bound.Count == 0)
        {
            return true; // unbounded on this side
        }

        for (var i = 0; i < bound.Count; i++)
        {
            var value = interpreter.Evaluate(bound[i], row);
            if (value is null)
            {
                return false; // a NULL bound matches nothing
            }

            var comparison = ReferenceValues.Compare(row[keyFields[i]]!, value);
            if (comparison != 0)
            {
                var descending = index.DirectionAt(i) is SortDirection.DescNullsFirst or SortDirection.DescNullsLast;
                return (comparison > 0) != descending == below;
            }
        }

        return inclusive;
    }

    private async ValueTask<List<object?[]>> ReadAsync(
        Rel rel,
        string path,
        ExecutionStats stats,
        ExecutionArena arena,
        CancellationToken ct)
    {
        var table = rel.Read.Table;
        if (!_sources.TryGetValue(table.SourceId, out var source))
        {
            throw new UnsupportedFeatureException(
                ChalkErrorCodes.UnknownSource,
                $"source '{table.SourceId}'", "The engine holds no source with that id.");
        }

        var descriptor = _catalog.FindTable(table.Schema, table.Table)
            ?? throw new InvalidPlanException(
                "I-IR-6", path, $"the catalog has no table {table.Schema}.{table.Table}");

        var schema = ArrowTypeMapping.ToArrowSchema(rel.RowType);
        var types = rel.RowType.Fields.Select(f => ChalkType.FromProto(f.Type)).ToArray();
        var request = new ScanRequest
        {
            Table = descriptor.Table.Name,
            Projection = [.. rel.Read.Projection.Select(i => (int)i)],
            OutputSchema = schema,
            BatchSize = Math.Max(1, _settings.BatchSize),
        };

        var rows = new List<object?[]>();

        // A standing view over a database keeps this read and replays it until a refresh names the
        // table (D340), as the vectorised scan does.
        var keeper = source is IRefreshableSource ? null : _settings.Reads;
        var site = keeper is null ? null : new ReadSite(rel.Read, table.SourceId, [(table.SourceId, descriptor.Table.Name)]);
        if (keeper?.Replay(site!, NoValues) is { } kept)
        {
            foreach (var batch in kept.Batches)
            {
                ReferenceValues.ReadBatch(batch, types, rows);
            }

            return rows;
        }

        await foreach (var batch in source
            .ScanAsync(request, new ScanContext { Stats = stats, Arena = arena }, ct)
            .WithCancellation(ct))
        {
            try
            {
                keeper?.Keep(site!, NoValues, batch);
                ReferenceValues.ReadBatch(batch, types, rows);
            }
            finally
            {
                batch.Dispose();
            }
        }

        keeper?.Kept(site!, NoValues);
        return rows;
    }

    private static readonly object?[] NoValues = [];
}

/// <summary>Row ordering for the reference <c>Sort</c> and <c>TopN</c>: a plain <c>List.Sort</c> comparer.</summary>
internal sealed class ReferenceRowComparer : IComparer<object?[]>
{
    private readonly IReadOnlyList<SortField> _fields;

    public ReferenceRowComparer(IReadOnlyList<SortField> fields) => _fields = fields;

    public int Compare(object?[]? left, object?[]? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null ? 0 : left is null ? -1 : 1;
        }

        foreach (var field in _fields)
        {
            var column = (int)field.Expr.FieldRef.Index;
            var a = left[column];
            var b = right[column];
            var nullsFirst = field.Direction
                is SortDirection.AscNullsFirst or SortDirection.DescNullsFirst;
            var descending = field.Direction
                is SortDirection.DescNullsFirst or SortDirection.DescNullsLast;

            if (a is null || b is null)
            {
                if (a is null && b is null)
                {
                    continue;
                }

                return (a is null) == nullsFirst ? -1 : 1;
            }

            var comparison = ReferenceValues.Compare(a, b);
            if (comparison != 0)
            {
                return descending ? -comparison : comparison;
            }
        }

        return 0;
    }
}
