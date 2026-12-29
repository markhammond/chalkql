using Chalk.TestKit;
using Google.Protobuf;
using static Chalk.TestKit.IrBuilder;
using IrType = Chalk.Ir.Type;

namespace Chalk.Ir.Tests;

/// <summary>
/// Structural invariants I-IR-1 … I-IR-10 (<c>docs/design/02-ir.md</c> §8). Each test names the
/// invariant it exercises so a failure points at the rule, not just the line.
/// </summary>
public sealed class PlanValidatorTests
{
    private static readonly RowType Bars = Row(
        F("symbol", Str()),
        F("ts", Timestamp()),
        F("close", Fp64()),
        F("volume", I64()),
        F("vwap", Dec(28, 10, nullable: true)));

    private static Rel BarsRead(params Collation[] collations) =>
        Read("bars", Bars, rows: 100_800, collations: collations);

    /// <summary>Rebuilds the digest after a mutation so tests fail on the invariant, not on I-IR-9.</summary>
    private static Plan Restamp(Plan plan)
    {
        plan.PlanDigest = 0;
        plan.PlanDigest = PlanDigest.Compute(plan);
        return plan;
    }

    private static InvalidPlanException AssertInvalid(Plan plan) =>
        Assert.Throws<InvalidPlanException>(() => PlanValidator.Validate(plan));

    /// <summary>
    /// F363, D390: a row comparison takes the left row's values then the right row's, the same number
    /// of each, and each pair is of one kind, as a comparison's two operands are.
    /// </summary>
    [Fact]
    public void A_row_comparison_is_pairs_of_one_kind()
    {
        Plan Over(params Expr[] args) =>
            IrBuilder.Plan(Project(
                Filter(BarsRead(), Call(FunctionId.RowGt, Bool(), args)),
                [("symbol", Ref(Bars, 0))]));

        PlanValidator.Validate(Over(Ref(Bars, 0), Ref(Bars, 3), Lit("BTCUSDT"), Lit(7L)));

        var odd = AssertInvalid(Over(Ref(Bars, 0), Ref(Bars, 3), Lit("BTCUSDT")));
        Assert.Equal("I-IR-2", odd.Invariant);

        var unlike = AssertInvalid(Over(Ref(Bars, 0), Ref(Bars, 3), Lit("BTCUSDT"), Lit(7.0)));
        Assert.Equal("I-IR-2", unlike.Invariant);
        Assert.Contains("args[3]", unlike.Message);
    }

    /// <summary>The parameters a plan says are patterns are its own, each once.</summary>
    [Fact]
    public void The_pattern_parameters_of_a_plan_are_parameters_of_it()
    {
        Plan With(params uint[] patterns)
        {
            var plan = IrBuilder.Plan(Project(BarsRead(), [("symbol", Ref(Bars, 0))]));
            plan.ParameterTypes.AddRange([Str(), Str()]);
            plan.SetPatternParameters.AddRange(patterns);
            return Restamp(plan);
        }

        PlanValidator.Validate(With(0, 1));
        Assert.Equal("I-IR-3", AssertInvalid(With(2)).Invariant);
        Assert.Equal("I-IR-3", AssertInvalid(With(1, 1)).Invariant);
    }

    [Fact]
    public void A_well_formed_plan_validates()
    {
        var plan = IrBuilder.Plan(
            Project(
                Filter(BarsRead(), Call(FunctionId.Eq, Bool(), Ref(Bars, 0), Lit("BTCUSDT"))),
                [("symbol", Ref(Bars, 0)), ("close", Ref(Bars, 2))]));

        PlanValidator.Validate(plan);
    }

    // ---- I-IR-1: version, unknown fields, unset oneofs ----

    [Fact]
    public void Newer_ir_version_is_rejected_loudly()
    {
        var plan = Restamp(new Plan(IrBuilder.Plan(BarsRead())) { IrVersion = IrVersion.Current + 1 });

        var ex = Assert.Throws<IrVersionMismatchException>(() => PlanValidator.Validate(plan));

        Assert.Equal(IrVersion.Current + 1, ex.PlanIrVersion);
        Assert.Equal(IrVersion.Current, ex.ClientIrVersion);
        Assert.Contains("Upgrade the Chalk client packages", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Older_ir_version_is_rejected_as_invalid()
    {
        var plan = Restamp(new Plan(IrBuilder.Plan(BarsRead())) { IrVersion = 0 });

        var ex = AssertInvalid(plan);

        Assert.Equal("I-IR-1", ex.Invariant);
    }

    [Fact]
    public void An_unknown_field_on_a_known_node_is_newer_ir()
    {
        // Field 999 does not exist on Plan. Splice it into the wire bytes and re-parse: this is exactly
        // what a client one version behind the planner would see.
        var plan = IrBuilder.Plan(BarsRead());
        var buffer = new MemoryStream();
        plan.WriteTo(buffer);
        var output = new CodedOutputStream(buffer);
        output.WriteTag(999, WireFormat.WireType.Varint);
        output.WriteInt32(7);
        output.Flush();

        var parsed = Plan.Parser.ParseFrom(buffer.ToArray());

        var ex = Assert.Throws<IrVersionMismatchException>(() => PlanValidator.Validate(parsed));
        Assert.Contains("fields this client does not know", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unset_rel_kind_reads_as_an_unknown_node_kind()
    {
        var plan = Restamp(IrBuilder.Plan(new Rel { RowType = Bars, EstRowCount = 1 }));

        var ex = Assert.Throws<IrVersionMismatchException>(() => PlanValidator.Validate(plan));

        Assert.Contains("node kind this client does not know", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unset_expr_kind_reads_as_an_unknown_expression_kind()
    {
        var plan = Restamp(IrBuilder.Plan(Filter(BarsRead(), new Expr { Type = Bool() })));

        var ex = Assert.Throws<IrVersionMismatchException>(() => PlanValidator.Validate(plan));

        Assert.Contains("kind this client does not know", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_function_id_reads_as_newer_ir()
    {
        var plan = Restamp(IrBuilder.Plan(
            Filter(BarsRead(), Call(FunctionId.Unspecified, Bool(), Ref(Bars, 0)))));

        var ex = Assert.Throws<IrVersionMismatchException>(() => PlanValidator.Validate(plan));

        Assert.Contains("function this client does not know", ex.Message, StringComparison.Ordinal);
    }

    // ---- I-IR-2: operand homogeneity ----

    [Fact]
    public void Comparing_an_i64_to_an_fp64_without_a_cast_is_rejected()
    {
        var plan = Restamp(IrBuilder.Plan(
            Filter(BarsRead(), Call(FunctionId.Gt, Bool(), Ref(Bars, 3), Lit(1.5d)))));

        var ex = AssertInvalid(plan);

        Assert.Equal("I-IR-2", ex.Invariant);
        Assert.Contains("the planner inserts a Cast", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_same_comparison_with_a_cast_validates()
    {
        var plan = IrBuilder.Plan(
            Filter(
                BarsRead(),
                Call(FunctionId.Gt, Bool(), Cast(Ref(Bars, 3), Fp64()), Lit(1.5d))));

        PlanValidator.Validate(plan);
    }

    /// <summary>
    /// DECIMAL arithmetic reads each operand at its own scale, so its operands need not share one, and an
    /// integer is still cast to a DECIMAL.
    /// </summary>
    [Theory]
    [InlineData(FunctionId.Add)]
    [InlineData(FunctionId.Subtract)]
    [InlineData(FunctionId.Multiply)]
    [InlineData(FunctionId.Divide)]
    [InlineData(FunctionId.Modulus)]
    public void Decimal_arithmetic_takes_operands_of_different_scales(FunctionId function)
    {
        Plan Over(Expr right) =>
            Restamp(IrBuilder.Plan(Project(
                BarsRead(), [("v", Call(function, Dec(38, 6, nullable: true), Ref(Bars, 4), right))])));

        PlanValidator.Validate(Over(LitDecimal(1m, 5, 4)));
        Assert.Equal("I-IR-2", AssertInvalid(Over(Lit(7L))).Invariant);
    }

    /// <summary>A comparison of two DECIMALs reads each at its own scale too, alone or in a row (F511).</summary>
    [Theory]
    [InlineData(FunctionId.Eq)]
    [InlineData(FunctionId.Ne)]
    [InlineData(FunctionId.Lt)]
    [InlineData(FunctionId.Le)]
    [InlineData(FunctionId.Gt)]
    [InlineData(FunctionId.Ge)]
    [InlineData(FunctionId.IsDistinctFrom)]
    [InlineData(FunctionId.IsNotDistinctFrom)]
    public void A_comparison_takes_decimals_of_different_scales(FunctionId function)
    {
        Plan Over(Expr right) =>
            Restamp(IrBuilder.Plan(Filter(BarsRead(), Call(function, Bool(), Ref(Bars, 4), right))));

        PlanValidator.Validate(Over(LitDecimal(1m, 28, 2)));
        Assert.Equal("I-IR-2", AssertInvalid(Over(Lit(7L))).Invariant);
    }

    /// <summary>COALESCE answers with one of its operands as it is, so they share a scale.</summary>
    [Fact]
    public void Coalesce_does_not_take_decimals_of_different_scales()
    {
        var plan = Restamp(IrBuilder.Plan(Project(
            BarsRead(),
            [("v", Call(FunctionId.Coalesce, Dec(28, 10), Ref(Bars, 4), LitDecimal(1m, 28, 2)))])));

        Assert.Equal("I-IR-2", AssertInvalid(plan).Invariant);
    }

    [Fact]
    public void Temporal_plus_interval_is_exempt_from_homogeneity()
    {
        var plan = IrBuilder.Plan(
            Project(
                BarsRead(),
                [("later", Call(
                    FunctionId.Add,
                    Timestamp(),
                    Ref(Bars, 1),
                    new Expr { Type = IntervalDay(), Literal = new Literal { IntervalDayValue = 86_400_000_000 } }))]));

        PlanValidator.Validate(plan);
    }

    /// <summary>
    /// V52's pre-fix shape (ADR 0024): <c>MOD(volume * 4294967296, 7)</c>, where Calcite typed the
    /// call from its second argument and declared it I32 while both operands had widened to I64. The
    /// operands agree, so homogeneity alone accepted the plan; the executor then read 64-bit lanes as
    /// 32-bit ones and divided by the zero high half. The result half of I-IR-2 rejects it at receipt.
    /// </summary>
    [Fact]
    public void An_arithmetic_call_narrower_than_its_operands_is_rejected()
    {
        var plan = Restamp(IrBuilder.Plan(
            Project(
                BarsRead(),
                [("m", Call(
                    FunctionId.Modulus,
                    I32(),
                    Call(FunctionId.Multiply, I64(), Ref(Bars, 3), Lit(4_294_967_296L)),
                    Lit(7L)))])));

        var ex = AssertInvalid(plan);

        Assert.Equal("I-IR-2", ex.Invariant);
        Assert.Contains("Modulus is declared I32", ex.Message, StringComparison.Ordinal);
        Assert.Contains("operands of kind I64", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>A bitwise function takes integers of one kind, as many as it has operands, and answers in it.</summary>
    [Theory]
    [InlineData("a double", "I-IR-2", "BitAnd takes integers of one kind")]
    [InlineData("two kinds", "I-IR-2", "BitAnd takes integers of one kind")]
    [InlineData("a wider answer", "I-IR-2", "BitAnd takes integers of one kind")]
    [InlineData("one operand", "I-IR-4", "BitAnd takes 2 arguments; found 1")]
    [InlineData("two to turn over", "I-IR-4", "BitNot takes 1 argument; found 2")]
    public void A_bitwise_call_over_anything_else_is_rejected(string shape, string invariant, string message)
    {
        var call = shape switch
        {
            "a double" => Call(FunctionId.BitAnd, Fp64(), Lit(1.5), Lit(2.5)),
            "two kinds" => Call(FunctionId.BitAnd, I64(), Ref(Bars, 3), Lit(1)),
            "a wider answer" => Call(FunctionId.BitAnd, I64(), Lit(1), Lit(2)),
            "one operand" => Call(FunctionId.BitAnd, I64(), Lit(1L)),
            _ => Call(FunctionId.BitNot, I64(), Lit(1L), Lit(2L)),
        };

        var ex = AssertInvalid(Restamp(IrBuilder.Plan(Project(BarsRead(), [("b", call)]))));

        Assert.Equal(invariant, ex.Invariant);
        Assert.Contains(message, ex.Message, StringComparison.Ordinal);
    }

    /// <summary>The shape the planner emits instead: the call at its operands' width, cast back.</summary>
    [Fact]
    public void The_same_arithmetic_at_its_operands_width_validates()
    {
        var plan = IrBuilder.Plan(
            Project(
                BarsRead(),
                [("m", Cast(
                    Call(
                        FunctionId.Modulus,
                        I64(),
                        Call(FunctionId.Multiply, I64(), Ref(Bars, 3), Lit(4_294_967_296L)),
                        Lit(7L)),
                    I32()))]));

        PlanValidator.Validate(plan);
    }

    /// <summary>
    /// A product's scale is legitimately the sum of its operands', so the result half checks the kind
    /// and nothing else.
    /// </summary>
    [Fact]
    public void A_decimal_product_may_widen_its_scale()
    {
        var plan = IrBuilder.Plan(
            Project(
                BarsRead(),
                [("p", Call(
                    FunctionId.Multiply,
                    Dec(38, 20, nullable: true),
                    Ref(Bars, 4),
                    LitDecimal(2m, 28, 10)))]));

        PlanValidator.Validate(plan);
    }

    [Fact]
    public void A_filter_condition_must_be_boolean()
    {
        var plan = Restamp(IrBuilder.Plan(Filter(BarsRead(), Ref(Bars, 3))));

        Assert.Equal("I-IR-2", AssertInvalid(plan).Invariant);
    }

    // ---- I-IR-3: index ranges ----

    [Fact]
    public void A_field_reference_past_the_end_of_the_input_row_is_rejected()
    {
        var plan = Restamp(IrBuilder.Plan(
            Filter(BarsRead(), Call(FunctionId.Eq, Bool(), Ref(9, Str()), Lit("BTCUSDT")))));

        var ex = AssertInvalid(plan);

        Assert.Equal("I-IR-3", ex.Invariant);
        Assert.Contains("out of range for an input row of 5 fields", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_grouping_key_past_the_end_of_the_input_row_is_rejected()
    {
        var read = BarsRead();
        var aggregate = new Aggregate { Input = read };
        aggregate.Groupings.Add(new Grouping { Keys = { 42u } });
        var rel = new Rel
        {
            RowType = Row(F("symbol", Str())),
            HashAggregate = new HashAggregate { Aggregate = aggregate },
        };

        Assert.Equal("I-IR-3", AssertInvalid(Restamp(IrBuilder.Plan(rel))).Invariant);
    }

    [Fact]
    public void A_dynamic_parameter_past_the_declared_types_is_rejected()
    {
        var plan = Restamp(IrBuilder.Plan(
            Filter(BarsRead(), Call(FunctionId.Eq, Bool(), Ref(Bars, 0), Param(3, Str(nullable: true)))),
            parameterTypes: [Str(nullable: true)]));

        Assert.Equal("I-IR-3", AssertInvalid(plan).Invariant);
    }

    [Fact]
    public void A_dynamic_parameter_whose_type_disagrees_with_the_declaration_is_rejected()
    {
        var plan = Restamp(IrBuilder.Plan(
            Filter(BarsRead(), Call(FunctionId.Eq, Bool(), Ref(Bars, 0), Param(0, Str()))),
            parameterTypes: [Str(nullable: true)]));

        Assert.Equal("I-IR-4", AssertInvalid(plan).Invariant);
    }

    // ---- I-IR-4: row types and estimates ----

    [Fact]
    public void A_relation_without_a_row_type_is_rejected()
    {
        var plan = Restamp(IrBuilder.Plan(new Rel { RowType = new RowType(), Read = new Read() }));

        Assert.Equal("I-IR-4", AssertInvalid(plan).Invariant);
    }

    [Fact]
    public void A_negative_row_estimate_is_rejected()
    {
        var read = BarsRead();
        read.EstRowCount = -1;

        Assert.Equal("I-IR-4", AssertInvalid(Restamp(IrBuilder.Plan(read))).Invariant);
    }

    [Fact]
    public void Output_type_must_equal_the_root_row_type()
    {
        var plan = IrBuilder.Plan(BarsRead());
        plan.OutputType = Row(F("nope", Str()));

        var ex = AssertInvalid(Restamp(plan));

        Assert.Equal("I-IR-4", ex.Invariant);
        Assert.Contains("differs from the root's row type", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_filter_may_not_change_its_input_row()
    {
        var read = BarsRead();
        var rel = new Rel
        {
            RowType = Row(F("symbol", Str())),
            Filter = new Filter { Input = read, Condition = Lit(true) },
        };

        Assert.Equal("I-IR-4", AssertInvalid(Restamp(IrBuilder.Plan(rel))).Invariant);
    }

    [Theory]
    [InlineData(TypeKind.Decimal, 0u, 0u)]     // precision 0
    [InlineData(TypeKind.Decimal, 10u, 20u)]   // scale > precision
    [InlineData(TypeKind.Decimal, 39u, 0u)]    // precision > 38
    [InlineData(TypeKind.Timestamp, 10u, 0u)]  // temporal precision > 9
    [InlineData(TypeKind.Time, 7u, 0u)]        // TIME precision > 6
    [InlineData(TypeKind.I64, 3u, 0u)]         // precision on a kind that has none
    public void Malformed_types_are_rejected(TypeKind kind, uint precision, uint scale)
    {
        var type = new IrType { Kind = kind, Precision = precision, Scale = scale };
        var plan = Restamp(IrBuilder.Plan(Read("t", Row(F("c", type)))));

        Assert.Equal("I-IR-4", AssertInvalid(plan).Invariant);
    }

    // ---- I-IR-5: sort fields ----

    [Fact]
    public void A_sort_field_that_is_not_a_field_reference_is_rejected()
    {
        var read = BarsRead();
        var sort = new Sort { Input = read };
        sort.Fields.Add(new SortField
        {
            Expr = Call(FunctionId.Upper, Str(), Ref(Bars, 0)),
            Direction = SortDirection.AscNullsLast,
        });

        var ex = AssertInvalid(Restamp(IrBuilder.Plan(new Rel { RowType = Bars, Sort = sort })));

        Assert.Equal("I-IR-5", ex.Invariant);
        Assert.Contains("always a FieldRef", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unspecified_sort_direction_is_rejected()
    {
        var read = BarsRead();
        var sort = new Sort { Input = read };
        sort.Fields.Add(new SortField { Expr = Ref(Bars, 1) });

        Assert.Equal(
            "I-IR-5",
            AssertInvalid(Restamp(IrBuilder.Plan(new Rel { RowType = Bars, Sort = sort }))).Invariant);
    }

    [Fact]
    public void A_negative_top_n_count_is_rejected()
    {
        var rel = TopN(BarsRead(), offset: 0, count: 10, Desc(2, Fp64()));
        rel.TopN.Count = -1;

        Assert.Equal("I-IR-5", AssertInvalid(Restamp(IrBuilder.Plan(rel))).Invariant);
    }

    [Fact]
    public void A_negative_fetch_offset_is_rejected()
    {
        var rel = Fetch(BarsRead(), offset: -5, count: 10);

        Assert.Equal("I-IR-5", AssertInvalid(Restamp(IrBuilder.Plan(rel))).Invariant);
    }

    [Fact]
    public void A_collation_field_out_of_range_of_the_node_s_own_output_is_rejected()
    {
        var read = BarsRead(Collation(Asc(9, Str())));

        Assert.Equal("I-IR-3", AssertInvalid(Restamp(IrBuilder.Plan(read))).Invariant);
    }

    // ---- I-IR-6: Read ----

    [Fact]
    public void An_empty_read_projection_is_rejected()
    {
        var read = BarsRead();
        read.Read.Projection.Clear();

        var ex = AssertInvalid(Restamp(IrBuilder.Plan(read)));

        Assert.Equal("I-IR-6", ex.Invariant);
    }

    [Fact]
    public void A_pushed_read_filter_is_rejected_unless_the_source_declared_it()
    {
        var read = BarsRead();
        read.Read.Filter = Call(FunctionId.Eq, Bool(), Ref(Bars, 0), Lit("BTCUSDT"));
        var plan = Restamp(IrBuilder.Plan(read));

        Assert.Equal("I-IR-6", AssertInvalid(plan).Invariant);

        PlanValidator.Validate(plan, new PlanValidationOptions { AllowReadFilter = true });
    }

    // ---- I-IR-7: aggregates ----

    [Fact]
    public void An_aggregate_row_type_must_be_keys_then_measures()
    {
        var read = BarsRead();
        var aggregate = new Aggregate { Input = read };
        aggregate.Groupings.Add(new Grouping { Keys = { 0u } });
        aggregate.Measures.Add(Agg(AggregateFunctionId.Count, I64()));
        var rel = new Rel
        {
            RowType = Row(F("symbol", Str())),    // the measure is missing
            HashAggregate = new HashAggregate { Aggregate = aggregate },
        };

        Assert.Equal("I-IR-7", AssertInvalid(Restamp(IrBuilder.Plan(rel))).Invariant);
    }

    // ---- shared subtrees (D338) ----

    /// <summary>
    /// A plan that reads one aggregate twice: the aggregate is shared plan 1, and a union reads it
    /// through two uses.
    /// </summary>
    private static Plan Shared(Action<Plan>? change = null)
    {
        var aggregate = new Aggregate { Input = BarsRead() };
        aggregate.Groupings.Add(new Grouping { Keys = { 0u } });
        aggregate.Measures.Add(Agg(AggregateFunctionId.Count, I64()));
        var row = Row(F("symbol", Str()), F("n", I64()));
        var body = new Rel { RowType = row, HashAggregate = new HashAggregate { Aggregate = aggregate } };
        Rel Use() => new() { RowType = row.Clone(), SharedRef = new SharedRef { Id = 1 } };
        var union = new SetOp { Kind = SetOpKind.UnionAll };
        union.Inputs.AddRange([Use(), Use()]);
        var plan = IrBuilder.Plan(new Rel { RowType = row.Clone(), SetOp = union });
        plan.Shared.Add(new SharedPlan { Id = 1, Rel = body });
        change?.Invoke(plan);
        return Restamp(plan);
    }

    [Fact]
    public void A_shared_plan_used_twice_validates()
    {
        PlanValidator.Validate(Shared());
    }

    [Fact]
    public void A_use_names_a_shared_plan_the_plan_lists()
    {
        var ex = AssertInvalid(Shared(p => p.Root.SetOp.Inputs[1].SharedRef.Id = 2));

        Assert.Equal("I-IR-4", ex.Invariant);
        Assert.Contains("shared plan 2", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>A shared plan names only those listed before it, so no two name each other.</summary>
    [Fact]
    public void A_shared_plan_names_only_earlier_ones()
    {
        var ex = AssertInvalid(Shared(p =>
        {
            var first = p.Shared[0];
            first.Id = 2;
            var use = new Rel { RowType = first.Rel.RowType.Clone(), SharedRef = new SharedRef { Id = 1 } };
            p.Shared.Add(new SharedPlan { Id = 1, Rel = first.Rel.Clone() });
            p.Shared[0] = new SharedPlan { Id = 2, Rel = use };
            foreach (var input in p.Root.SetOp.Inputs)
            {
                input.SharedRef.Id = 2;
            }
        }));

        Assert.Equal("I-IR-4", ex.Invariant);
    }

    [Fact]
    public void A_use_has_its_shared_plans_row_type()
    {
        var ex = AssertInvalid(Shared(p => p.Root.SetOp.Inputs[0].RowType.Fields[1].Type = I64(nullable: true)));

        Assert.Equal("I-IR-4", ex.Invariant);
    }

    // ---- AsOfLookupJoin (D338) ----

    /// <summary>
    /// An ASOF join that seeks <c>bars</c>' (symbol, ts) index, with the left's fields and then the
    /// projection's (symbol, ts, close) as its row.
    /// </summary>
    private static Rel Seek(Action<AsOfLookupJoin>? change = null)
    {
        var seek = new AsOfLookupJoin
        {
            Left = BarsRead(),
            Table = new TableRef { SourceId = "mem", Schema = "main", Table = "bars" },
            Index = "ix_bars_symbol_ts",
            LeftTime = 1,
            RightTime = 1,
            Match = AsOfMatch.Ge,
            Type = JoinType.Inner,
        };
        seek.Projection.AddRange([0u, 1u, 2u]);
        seek.LeftKeys.Add(0u);
        seek.RightKeys.Add(0u);
        change?.Invoke(seek);
        var row = Row([.. Bars.Fields, F("symbol0", Str()), F("ts0", Timestamp()), F("close0", Fp64())]);
        return new Rel { RowType = row, AsOfLookupJoin = seek };
    }

    [Fact]
    public void A_seek_validates()
    {
        PlanValidator.Validate(Restamp(IrBuilder.Plan(Seek())));
    }

    [Fact]
    public void A_seek_with_a_fixed_value_validates()
    {
        PlanValidator.Validate(Restamp(IrBuilder.Plan(Seek(s =>
        {
            s.LeftKeys.Clear();
            s.RightKeys.Clear();
            s.FixedColumns.Add(0u);
            s.FixedValues.Add(Lit("EUR"));
        }))));
    }

    [Fact]
    public void A_fixed_column_needs_a_value()
    {
        var ex = AssertInvalid(Restamp(IrBuilder.Plan(Seek(s => s.FixedColumns.Add(0u)))));

        Assert.Equal("I-IR-6", ex.Invariant);
    }

    /// <summary>A fixed value is the same for every row, so it reads no column.</summary>
    [Fact]
    public void A_fixed_value_reads_no_column()
    {
        var ex = AssertInvalid(Restamp(IrBuilder.Plan(Seek(s =>
        {
            s.FixedColumns.Add(0u);
            s.FixedValues.Add(Ref(Bars, 0));
        }))));

        Assert.Equal("I-IR-3", ex.Invariant);
    }

    [Fact]
    public void A_seeks_row_is_the_left_and_the_projection()
    {
        var ex = AssertInvalid(Restamp(IrBuilder.Plan(Seek(s => s.Projection.Add(3u)))));

        Assert.Equal("I-IR-6", ex.Invariant);
    }

    /// <summary>
    /// Grouping sets (D338): the output's keys are every set's, once each, in ascending field order,
    /// whatever order a set lists them in, and a key some set leaves out is nullable. GROUPING names
    /// keys.
    /// </summary>
    [Fact]
    public void Grouping_sets_carry_the_union_of_their_keys()
    {
        var aggregate = new Aggregate { Input = BarsRead() };
        aggregate.Groupings.Add(new Grouping { Keys = { 1u, 0u } });
        aggregate.Groupings.Add(new Grouping { Keys = { 0u } });
        aggregate.Groupings.Add(new Grouping());
        aggregate.Measures.Add(Agg(AggregateFunctionId.Count, I64()));
        aggregate.Measures.Add(
            Agg(AggregateFunctionId.Grouping, I64(), Ref(Bars, 0), extraArgs: [Ref(Bars, 1)]));
        var rel = new Rel
        {
            RowType = Row(
                F("symbol", Str(nullable: true)),
                F("ts", Timestamp(nullable: true)),
                F("n", I64()),
                F("g", I64())),
            HashAggregate = new HashAggregate { Aggregate = aggregate },
        };

        PlanValidator.Validate(Restamp(IrBuilder.Plan(rel)));
    }

    /// <summary>The grand total's symbol is NULL, so a NOT NULL key type is wrong.</summary>
    [Fact]
    public void A_key_a_set_leaves_out_is_nullable()
    {
        var aggregate = new Aggregate { Input = BarsRead() };
        aggregate.Groupings.Add(new Grouping { Keys = { 0u } });
        aggregate.Groupings.Add(new Grouping());
        var rel = new Rel
        {
            RowType = Row(F("symbol", Str())),
            HashAggregate = new HashAggregate { Aggregate = aggregate },
        };

        Assert.Equal("I-IR-4", AssertInvalid(Restamp(IrBuilder.Plan(rel))).Invariant);
    }

    [Fact]
    public void A_grouping_measure_names_only_keys()
    {
        var aggregate = new Aggregate { Input = BarsRead() };
        aggregate.Groupings.Add(new Grouping { Keys = { 0u } });
        aggregate.Groupings.Add(new Grouping());
        aggregate.Measures.Add(Agg(AggregateFunctionId.Grouping, I64(), Ref(Bars, 2)));
        var rel = new Rel
        {
            RowType = Row(F("symbol", Str(nullable: true)), F("g", I64())),
            HashAggregate = new HashAggregate { Aggregate = aggregate },
        };

        var ex = AssertInvalid(Restamp(IrBuilder.Plan(rel)));

        Assert.Equal("I-IR-7", ex.Invariant);
        Assert.Contains("one of the aggregate's keys", ex.Message, StringComparison.Ordinal);
    }

    /// <summary><c>MAX_BY</c> and <c>MIN_BY</c> take a value and a key, and never a <c>DISTINCT</c>.</summary>
    [Theory]
    [InlineData(AggregateFunctionId.MaxBy, 1, false, "a value and a key")]
    [InlineData(AggregateFunctionId.MinBy, 3, false, "a value and a key")]
    [InlineData(AggregateFunctionId.MaxBy, 2, true, "no DISTINCT")]
    public void An_extremum_by_takes_a_value_and_a_key(AggregateFunctionId function, int arguments, bool distinct, string said)
    {
        var aggregate = new Aggregate { Input = BarsRead() };
        aggregate.Groupings.Add(new Grouping { Keys = { 0u } });
        aggregate.Measures.Add(Agg(
            function, Bars.Fields[2].Type, Ref(Bars, 2), distinct, extraArgs: Enumerable.Repeat(Ref(Bars, 1), arguments - 1)));
        var rel = new Rel
        {
            RowType = Row(F("symbol", Str()), F("v", Bars.Fields[2].Type)),
            HashAggregate = new HashAggregate { Aggregate = aggregate },
        };

        var ex = AssertInvalid(Restamp(IrBuilder.Plan(rel)));

        Assert.Equal("I-IR-7", ex.Invariant);
        Assert.Contains(said, ex.Message, StringComparison.Ordinal);
    }

    /// <summary>A sorted aggregate's input is in one grouping's order, so it has one grouping.</summary>
    [Fact]
    public void A_stream_aggregate_carries_one_grouping()
    {
        var aggregate = new Aggregate { Input = BarsRead() };
        aggregate.Groupings.Add(new Grouping { Keys = { 0u } });
        aggregate.Groupings.Add(new Grouping());
        var rel = new Rel
        {
            RowType = Row(F("symbol", Str(nullable: true))),
            StreamAggregate = new StreamAggregate { Aggregate = aggregate },
        };

        var ex = AssertInvalid(Restamp(IrBuilder.Plan(rel)));

        Assert.Equal("I-IR-7", ex.Invariant);
        Assert.Contains("one grouping", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_aggregate_has_at_least_one_grouping()
    {
        var aggregate = new Aggregate { Input = BarsRead() };
        aggregate.Measures.Add(Agg(AggregateFunctionId.Count, I64()));
        var rel = new Rel
        {
            RowType = Row(F("n", I64())),
            HashAggregate = new HashAggregate { Aggregate = aggregate },
        };

        Assert.Equal("I-IR-7", AssertInvalid(Restamp(IrBuilder.Plan(rel))).Invariant);
    }

    [Fact]
    public void A_valid_aggregate_with_a_filtered_distinct_measure_validates()
    {
        var read = BarsRead();
        var plan = IrBuilder.Plan(HashAggregate(
            read,
            keys: [0],
            measures:
            [
                ("n", Agg(AggregateFunctionId.Count, I64())),
                ("vol", Agg(
                    AggregateFunctionId.Sum,
                    I64(nullable: true),
                    Ref(Bars, 3),
                    distinct: true,
                    filter: Call(FunctionId.IsNotNull, Bool(), Ref(Bars, 4)))),
            ],
            rows: 5));

        PlanValidator.Validate(plan);
    }

    // ---- I-IR-8: literals ----

    [Fact]
    public void A_literal_whose_value_field_disagrees_with_its_type_is_rejected()
    {
        var wrong = new Expr { Type = I64(), Literal = new Literal { StringValue = "nope" } };
        var plan = Restamp(IrBuilder.Plan(
            Filter(BarsRead(), Call(FunctionId.Eq, Bool(), Ref(Bars, 3), wrong))));

        var ex = AssertInvalid(plan);

        Assert.Equal("I-IR-8", ex.Invariant);
        Assert.Contains("carries StringValue, expected I64Value", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_decimal_literal_must_carry_exactly_sixteen_bytes()
    {
        var wrong = new Expr
        {
            Type = Dec(28, 10),
            Literal = new Literal
            {
                DecimalValue = new DecimalValue { Unscaled = ByteString.CopyFrom([1, 2, 3]) },
            },
        };
        var plan = Restamp(IrBuilder.Plan(Project(BarsRead(), [("d", wrong)])));

        Assert.Equal("I-IR-8", AssertInvalid(plan).Invariant);
    }

    [Fact]
    public void A_uuid_literal_must_carry_exactly_sixteen_bytes()
    {
        var wrong = new Expr
        {
            Type = Uuid(),
            Literal = new Literal { UuidValue = ByteString.CopyFrom([1, 2, 3]) },
        };
        var plan = Restamp(IrBuilder.Plan(Project(BarsRead(), [("u", wrong)])));

        Assert.Equal("I-IR-8", AssertInvalid(plan).Invariant);
    }

    [Fact]
    public void A_null_literal_must_have_a_nullable_type()
    {
        var wrong = new Expr { Type = Str(), Literal = new Literal { IsNull = true } };
        var plan = Restamp(IrBuilder.Plan(Project(BarsRead(), [("s", wrong)])));

        Assert.Equal("I-IR-8", AssertInvalid(plan).Invariant);
    }

    [Fact]
    public void An_i8_literal_out_of_range_is_rejected()
    {
        var wrong = new Expr { Type = I8(), Literal = new Literal { I8Value = 300 } };
        var plan = Restamp(IrBuilder.Plan(Project(BarsRead(), [("b", wrong)])));

        Assert.Equal("I-IR-8", AssertInvalid(plan).Invariant);
    }

    // ---- I-IR-9: digest ----

    [Fact]
    public void A_digest_that_does_not_recompute_is_a_contract_bug()
    {
        var plan = IrBuilder.Plan(BarsRead());
        plan.PlanDigest ^= 1;

        var ex = AssertInvalid(plan);

        Assert.Equal("I-IR-9", ex.Invariant);
        Assert.Contains("canonical encoding", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Digest_verification_can_be_turned_off_for_the_recorder()
    {
        var plan = IrBuilder.Plan(BarsRead());
        plan.PlanDigest = 0;

        PlanValidator.Validate(plan, new PlanValidationOptions { VerifyDigest = false });
    }

    // ---- I-IR-10: EnumArg ----

    [Fact]
    public void An_enum_arg_under_extract_is_legal()
    {
        var plan = IrBuilder.Plan(Project(
            BarsRead(),
            [("h", Call(FunctionId.Extract, I64(), EnumArg("HOUR"), Ref(Bars, 1)))]));

        PlanValidator.Validate(plan);
    }

    [Fact]
    public void An_enum_arg_anywhere_else_is_rejected()
    {
        var plan = Restamp(IrBuilder.Plan(Project(
            BarsRead(),
            [("x", Call(FunctionId.Upper, Str(), EnumArg("HOUR")))])));

        var ex = AssertInvalid(plan);

        Assert.Equal("I-IR-10", ex.Invariant);
        Assert.Contains("does not take an EnumArg", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_nested_enum_arg_is_rejected()
    {
        var plan = Restamp(IrBuilder.Plan(Project(
            BarsRead(),
            [("h", Call(
                FunctionId.Extract,
                I64(),
                EnumArg("HOUR"),
                Call(FunctionId.FloorTemporal, Timestamp(), Ref(Bars, 1), EnumArg("HOUR"))))])));

        PlanValidator.Validate(plan);   // both EnumArgs are direct arguments of functions that take one

        var bad = Restamp(IrBuilder.Plan(Project(
            BarsRead(),
            [("h", Call(
                FunctionId.Extract,
                I64(),
                Call(FunctionId.Coalesce, Str(), EnumArg("HOUR")),
                Ref(Bars, 1)))])));

        Assert.Equal("I-IR-10", AssertInvalid(bad).Invariant);
    }

    // ---- IN lists and CASE ----

    [Fact]
    public void An_in_list_of_literals_validates()
    {
        var plan = IrBuilder.Plan(Filter(
            BarsRead(),
            In(Ref(Bars, 0), Bool(), Lit("BTCUSDT"), Lit("ETHUSDT"))));

        PlanValidator.Validate(plan);
    }

    [Fact]
    public void An_in_list_containing_a_computed_option_is_rejected()
    {
        var plan = Restamp(IrBuilder.Plan(Filter(
            BarsRead(),
            In(Ref(Bars, 0), Bool(), Lit("BTCUSDT"), Call(FunctionId.Upper, Str(), Ref(Bars, 0))))));

        var ex = AssertInvalid(plan);

        Assert.Contains("rewritten by the planner to OR", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_case_without_an_else_branch_is_rejected()
    {
        var ifThen = new IfThen();
        ifThen.Clauses.Add(new IfClause { Condition = Lit(true), Result = Lit("up") });
        var expr = new Expr { Type = Str(), IfThen = ifThen };
        var plan = Restamp(IrBuilder.Plan(Project(BarsRead(), [("dir", expr)])));

        var ex = AssertInvalid(plan);

        Assert.Contains("the planner emits a typed NULL literal", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_case_whose_branches_disagree_on_type_is_rejected()
    {
        var plan = Restamp(IrBuilder.Plan(Project(
            BarsRead(),
            [("dir", Case(Str(), Lit(1L), (Lit(true), Lit("up"))))])));

        Assert.Equal("I-IR-2", AssertInvalid(plan).Invariant);
    }

    // ---- VirtualTable ----

    [Fact]
    public void An_empty_virtual_table_validates()
    {
        var plan = IrBuilder.Plan(Values(Row(F("one", I32()))));

        PlanValidator.Validate(plan);
    }

    [Fact]
    public void A_virtual_table_row_of_the_wrong_width_is_rejected()
    {
        var plan = Restamp(IrBuilder.Plan(
            Values(Row(F("one", I32()), F("s", Str())), [Lit(1)])));

        Assert.Equal("I-IR-4", AssertInvalid(plan).Invariant);
    }

    [Fact]
    public void A_virtual_table_value_that_is_not_a_literal_is_rejected()
    {
        var plan = Restamp(IrBuilder.Plan(
            Values(Row(F("one", I32())), [Ref(0, I32())])));

        Assert.Equal("I-IR-4", AssertInvalid(plan).Invariant);
    }

    // ---- a rendered bound names a parameter entry (D288) ----

    /// <summary>A position among the parameters, naming a <c>DynamicParam</c>, is the whole rule.</summary>
    [Fact]
    public void A_rendered_bound_that_names_a_parameter_validates()
    {
        PlanValidator.Validate(
            IrBuilder.Plan(
                RemoteQuery(
                    "far",
                    "SELECT \"symbol\" FROM \"bars\" WHERE \"symbol\" >= ? LIMIT ?",
                    Bars,
                    parameters: [Param(0, Str()), Param(1, I64())],
                    renderedBounds: [1]),
                parameterTypes: [Str(), I64()]));
    }

    [Fact]
    public void A_rendered_bound_past_the_end_of_the_parameters_is_rejected()
    {
        var plan = Restamp(IrBuilder.Plan(
            RemoteQuery(
                "far",
                "SELECT \"symbol\" FROM \"bars\" LIMIT ?",
                Bars,
                parameters: [Param(0, I64())],
                renderedBounds: [1]),
            parameterTypes: I64()));

        var failure = AssertInvalid(plan);

        Assert.Equal("I-IR-4", failure.Invariant);
        Assert.Contains("names placeholder 1", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>A key set is bound and never rendered: a bound reads a slot, and a set is not one.</summary>
    [Fact]
    public void A_rendered_bound_that_names_a_key_set_is_rejected()
    {
        var plan = Restamp(IrBuilder.Plan(
            RemoteQuery(
                "far",
                "SELECT \"symbol\" FROM \"bars\" WHERE \"symbol\" IN (?)",
                Bars,
                parameters: [KeySet(Str())],
                renderedBounds: [0])));

        var failure = AssertInvalid(plan);

        Assert.Equal("I-IR-4", failure.Invariant);
        Assert.Contains("which is a KeySet", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>One placeholder is one bound: a repeated position names it twice.</summary>
    [Fact]
    public void A_rendered_bound_named_twice_is_rejected()
    {
        var plan = Restamp(IrBuilder.Plan(
            RemoteQuery(
                "far",
                "SELECT \"symbol\" FROM \"bars\" LIMIT ?",
                Bars,
                parameters: [Param(0, I64())],
                renderedBounds: [0, 0]),
            parameterTypes: I64()));

        var failure = AssertInvalid(plan);

        Assert.Equal("I-IR-4", failure.Invariant);
        Assert.Contains("distinct and ascending", failure.Message, StringComparison.Ordinal);
    }

    // ---- a nested loop reads its inner side once (D384) ----

    /// <summary>
    /// A database query on a nested loop's inner side is a plan: the join reads that side once and holds it,
    /// as a hash join holds its build side, so it is fetched once like any other. I-IR-20 refused it until
    /// D384, on the reading that a streaming nested loop would fetch it per outer row.
    /// </summary>
    [Fact]
    public void A_remote_query_on_a_nested_loops_inner_side_validates()
    {
        var ids = Row(F("id", I64()));

        PlanValidator.Validate(
            IrBuilder.Plan(
                NestedLoopJoin(
                    RemoteQuery("far", "SELECT \"symbol\", \"ts\", \"close\", \"volume\", \"vwap\" FROM \"bars\"", Bars),
                    RemoteQuery("far", "SELECT \"id\" FROM \"ids\"", ids))));
    }

    // ---- lexicographic index ranges (D393) ----

    private static Rel Lookup(IndexRange range) =>
        IrBuilder.IndexLookup("bars", "ix_bars_symbol_ts", Bars, [range]);

    private static IndexRange Range(int lower, int upper)
    {
        var range = new IndexRange { LowerInclusive = false, UpperInclusive = true };
        range.Lower.AddRange(Enumerable.Range(0, lower).Select(i => Lit($"l{i}")));
        range.Upper.AddRange(Enumerable.Range(0, upper).Select(i => Lit($"u{i}")));
        return range;
    }

    /// <summary>
    /// Each side is a key compared column by column, on its own: three columns after the cursor and
    /// one above it, and the two need not agree anywhere.
    /// </summary>
    [Fact]
    public void A_lexicographic_range_s_sides_need_not_match()
    {
        var range = Range(3, 1);
        range.Lexicographic = true;

        PlanValidator.Validate(Restamp(IrBuilder.Plan(Lookup(range))));
    }

    /// <summary>The same sides without the flag are a range of D37's kind, which they cannot be.</summary>
    [Fact]
    public void The_same_sides_unmarked_are_rejected()
    {
        Assert.Equal("I-IR-6", AssertInvalid(Restamp(IrBuilder.Plan(Lookup(Range(3, 1))))).Invariant);
    }

    [Fact]
    public void A_lexicographic_prefix_is_rejected()
    {
        var range = Range(1, 0);
        range.Lexicographic = true;
        range.Prefix = true;

        var ex = AssertInvalid(Restamp(IrBuilder.Plan(Lookup(range))));

        Assert.Equal("I-IR-6", ex.Invariant);
        Assert.Contains("both lexicographic and a LIKE prefix", ex.Message, StringComparison.Ordinal);
    }

    // ---- error message quality ----

    [Fact]
    public void The_message_names_the_invariant_and_the_path()
    {
        var plan = Restamp(IrBuilder.Plan(
            Filter(BarsRead(), Call(FunctionId.Eq, Bool(), Ref(9, Str()), Lit("x")))));

        var ex = AssertInvalid(plan);

        Assert.Equal("root/Filter.condition.args[0]", ex.Path);
        Assert.Contains("root/Filter.condition.args[0]", ex.Message, StringComparison.Ordinal);
        Assert.Contains("(invariant I-IR-3)", ex.Message, StringComparison.Ordinal);
        Assert.Equal(ChalkErrorCodes.Internal, ex.Code);
        Assert.EndsWith("report it with the statement. [Internal]", ex.Message, StringComparison.Ordinal);
    }
}
