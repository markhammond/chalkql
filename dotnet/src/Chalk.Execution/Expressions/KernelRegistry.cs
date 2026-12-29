using System.Numerics;
using Chalk.Catalog;
using Chalk.Execution.Vectors;
using Chalk.Ir;
using Chalk.Sources;

namespace Chalk.Execution.Expressions;

/// <summary>
/// Resolves <c>(FunctionId, operand kinds)</c> to a kernel — at plan compilation, so that a missing
/// one is an <see cref="UnsupportedFeatureException"/> from <c>PlanCompiler</c> and never a surprise
/// mid-stream (§6.4). The set implemented here is exactly the ✔ column of <c>02-ir.md</c> §6.
/// </summary>
internal static class KernelRegistry
{
    /// <summary>
    /// Binds one call. <paramref name="compile"/> compiles a non-enum argument, and
    /// <paramref name="constant"/> says the call is inside an expression that is the same for every row
    /// of an execution.
    /// </summary>
    public static IVectorExpr Bind(Expr expr, Func<Expr, IVectorExpr> compile, bool constant)
    {
        var call = expr.Call;
        var result = ChalkType.FromProto(expr.Type);
        return call.Function switch
        {
            FunctionId.Eq or FunctionId.Ne or FunctionId.Lt or FunctionId.Le
                or FunctionId.Gt or FunctionId.Ge =>
                Comparison(call.Function, result, compile(call.Args[0]), compile(call.Args[1])),

            // F363, D390: two rows compared, as each pair's own comparison folded left to right.
            FunctionId.RowLt or FunctionId.RowLe or FunctionId.RowGt or FunctionId.RowGe =>
                RowComparison(call, result, compile),

            FunctionId.IsDistinctFrom or FunctionId.IsNotDistinctFrom =>
                DistinctFrom(
                    result,
                    compile(call.Args[0]),
                    compile(call.Args[1]),
                    call.Function == FunctionId.IsNotDistinctFrom),

            FunctionId.And or FunctionId.Or =>
                new KleeneExpr(result, call.Function == FunctionId.And, Map(call.Args, compile)),

            FunctionId.Not => new NotExpr(result, compile(call.Args[0])),

            FunctionId.IsNull or FunctionId.IsNotNull or FunctionId.IsTrue or FunctionId.IsNotTrue
                or FunctionId.IsFalse or FunctionId.IsNotFalse =>
                new IsPredicateExpr(result, call.Function, compile(call.Args[0])),

            FunctionId.Add or FunctionId.Subtract or FunctionId.Multiply
                or FunctionId.Divide or FunctionId.Modulus =>
                Arithmetic(call, result, compile),

            FunctionId.Negate or FunctionId.Abs or FunctionId.Floor
                or FunctionId.Ceil or FunctionId.Round or FunctionId.Truncate or FunctionId.Sign =>
                Unary(call, result, compile),

            FunctionId.BitAnd or FunctionId.BitOr or FunctionId.BitXor or FunctionId.BitNot =>
                Bitwise(call, result, compile),

            // F308: over FP64, whatever numeric kind the operand is, following IEEE 754 as division does.
            FunctionId.Ln => Transcendental<LnOp>(call, result, compile),
            FunctionId.Log10 => Transcendental<Log10Op>(call, result, compile),
            FunctionId.Exp => Transcendental<ExpOp>(call, result, compile),
            FunctionId.Power => Power(call, result, compile),

            FunctionId.Concat => new ConcatExpr(result, Map(call.Args, compile)),
            FunctionId.Upper => new CaseMapExpr(result, compile(call.Args[0]), upper: true),
            FunctionId.Lower => new CaseMapExpr(result, compile(call.Args[0]), upper: false),
            FunctionId.CharLength => new CharLengthExpr(result, compile(call.Args[0])),
            FunctionId.OctetLength => new CharLengthExpr(result, compile(call.Args[0]), bytes: true),
            FunctionId.Substring => new SubstringExpr(
                result,
                compile(call.Args[0]),
                compile(call.Args[1]),
                call.Args.Count > 2 ? compile(call.Args[2]) : null),
            FunctionId.Trim => Trim(call, result, compile),
            FunctionId.Ltrim => new TrimExpr(result, compile(call.Args[0]), null, leading: true, trailing: false),
            FunctionId.Rtrim => new TrimExpr(result, compile(call.Args[0]), null, leading: false, trailing: true),
            FunctionId.Position when call.Args.Count == 2 =>
                new PositionExpr(result, compile(call.Args[0]), compile(call.Args[1])),
            FunctionId.Replace =>
                new ReplaceExpr(result, compile(call.Args[0]), compile(call.Args[1]), compile(call.Args[2])),
            FunctionId.StartsWith or FunctionId.EndsWith =>
                new AffixExpr(result, compile(call.Args[0]), compile(call.Args[1]), ends: call.Function == FunctionId.EndsWith),
            FunctionId.Like => Like(call, result, compile, constant, fold: false),
            FunctionId.Ilike => Like(call, result, compile, constant, fold: true),

            FunctionId.Coalesce => new CoalesceExpr(result, Map(call.Args, compile)),

            // NULLIF is the ordinary '=' kernel plus a selection, so NaN and DECIMAL scale behave
            // exactly as they do in a comparison. The first argument is compiled twice on purpose:
            // two independent nodes own separate scratch, which is cheaper to reason about than one
            // node evaluated from two places.
            FunctionId.Nullif => new NullIfExpr(
                result,
                compile(call.Args[0]),
                Comparison(
                    FunctionId.Eq,
                    ChalkType.Bool(nullable: true),
                    compile(call.Args[0]),
                    compile(call.Args[1]))),

            FunctionId.Extract => Extract(call, result, compile),
            FunctionId.FloorTemporal => FloorTemporal(call, result, compile, ceiling: false),
            FunctionId.CeilTemporal => FloorTemporal(call, result, compile, ceiling: true),
            FunctionId.TimeBucket => TimeBucket(call, result, compile),
            FunctionId.TimestampDiff => TimestampDiff(call, result, compile),
            FunctionId.CurrentTimestamp or FunctionId.CurrentDate => new CurrentTimeExpr(result),

            // Lists (D58). Producing, projecting and indexing into one is all v1 does with them.
            FunctionId.Cardinality => new CardinalityExpr(result, compile(call.Args[0])),
            FunctionId.Item => new ListItemExpr(result, compile(call.Args[0]), compile(call.Args[1])),
            FunctionId.ArrayToString =>
                new ArrayToStringExpr(result, compile(call.Args[0]), compile(call.Args[1])),

            // The entitlement layer's two (step 26, 16-entitlements.md §4). Ordinary scalar
            // functions: nothing here knows what an entitlement is.
            FunctionId.Fingerprint =>
                new FingerprintExpr(result, compile(call.Args[0]), compile(call.Args[1])),
            FunctionId.Present => new PresentExpr(result, compile(call.Args[0])),

            FunctionId.OneRow => new OneRowExpr(result, compile(call.Args[0]), compile(call.Args[1])),

            _ => throw Unsupported(call.Function, call.Args),
        };
    }

    private static IVectorExpr[] Map(IReadOnlyList<Expr> args, Func<Expr, IVectorExpr> compile)
    {
        var compiled = new IVectorExpr[args.Count];
        for (var i = 0; i < args.Count; i++)
        {
            compiled[i] = compile(args[i]);
        }

        return compiled;
    }

    /// <summary>
    /// A row comparison's kernel (F363, D390): for each pair but the last, the strict comparison the
    /// row is ordered by and the equality that passes to the next pair, and for the last the
    /// comparison as written. Each is the pair's ordinary kernel, NaN and DECIMAL scale included; a
    /// value is compiled once for each kernel it is read by, as NULLIF compiles its first.
    /// </summary>
    private static IVectorExpr RowComparison(ScalarCall call, ChalkType result, Func<Expr, IVectorExpr> compile)
    {
        var width = call.Args.Count / 2;
        var greater = call.Function is FunctionId.RowGt or FunctionId.RowGe;
        var flag = ChalkType.Bool(nullable: true);
        var before = new IVectorExpr[width - 1];
        var equal = new IVectorExpr[width - 1];
        for (var i = 0; i < width - 1; i++)
        {
            before[i] = Comparison(
                greater ? FunctionId.Gt : FunctionId.Lt, flag, compile(call.Args[i]), compile(call.Args[width + i]));
            equal[i] = Comparison(FunctionId.Eq, flag, compile(call.Args[i]), compile(call.Args[width + i]));
        }

        var last = Comparison(
            call.Function switch
            {
                FunctionId.RowLt => FunctionId.Lt,
                FunctionId.RowLe => FunctionId.Le,
                FunctionId.RowGt => FunctionId.Gt,
                _ => FunctionId.Ge,
            },
            flag,
            compile(call.Args[width - 1]),
            compile(call.Args[^1]));
        return new RowComparisonExpr(result, before, equal, last);
    }

    private static IVectorExpr Comparison(
        FunctionId function, ChalkType result, IVectorExpr left, IVectorExpr right)
    {
        // An INTERVAL_DAY counts microseconds and an INTERVAL_YEAR months, so two of one kind
        // compare as the numbers they hold (D337).
        var operand = left.Type;
        return ColumnKinds.Of(operand) switch
        {
            ColumnKind.Boolean => Numeric<byte>(function, result, left, right),
            ColumnKind.Int8 => Numeric<sbyte>(function, result, left, right),
            ColumnKind.Int16 => Numeric<short>(function, result, left, right),
            ColumnKind.Int32 => Numeric<int>(function, result, left, right),
            ColumnKind.Int64 => Numeric<long>(function, result, left, right),
            ColumnKind.Float => Numeric<float>(function, result, left, right),
            ColumnKind.Double => Numeric<double>(function, result, left, right),
            ColumnKind.Utf8 or ColumnKind.Binary => function switch
            {
                FunctionId.Eq => new VarBytesComparisonExpr<EqResult>(result, left, right),
                FunctionId.Ne => new VarBytesComparisonExpr<NeResult>(result, left, right),
                FunctionId.Lt => new VarBytesComparisonExpr<LtResult>(result, left, right),
                FunctionId.Le => new VarBytesComparisonExpr<LeResult>(result, left, right),
                FunctionId.Gt => new VarBytesComparisonExpr<GtResult>(result, left, right),
                _ => new VarBytesComparisonExpr<GeResult>(result, left, right),
            },
            var kind => Bytes16(function, result, left, right, kind == ColumnKind.Decimal128),
        };

        static IVectorExpr Numeric<T>(FunctionId function, ChalkType result, IVectorExpr left, IVectorExpr right)
            where T : unmanaged, IComparisonOperators<T, T, bool> => function switch
            {
                FunctionId.Eq => new ComparisonExpr<T, EqOp<T>>(result, left, right),
                FunctionId.Ne => new ComparisonExpr<T, NeOp<T>>(result, left, right),
                FunctionId.Lt => new ComparisonExpr<T, LtOp<T>>(result, left, right),
                FunctionId.Le => new ComparisonExpr<T, LeOp<T>>(result, left, right),
                FunctionId.Gt => new ComparisonExpr<T, GtOp<T>>(result, left, right),
                _ => new ComparisonExpr<T, GeOp<T>>(result, left, right),
            };

        static IVectorExpr Bytes16(
            FunctionId function, ChalkType result, IVectorExpr left, IVectorExpr right, bool isDecimal) =>
            function switch
            {
                FunctionId.Eq => new FixedBytesComparisonExpr<EqResult>(result, left, right, isDecimal),
                FunctionId.Ne => new FixedBytesComparisonExpr<NeResult>(result, left, right, isDecimal),
                FunctionId.Lt => new FixedBytesComparisonExpr<LtResult>(result, left, right, isDecimal),
                FunctionId.Le => new FixedBytesComparisonExpr<LeResult>(result, left, right, isDecimal),
                FunctionId.Gt => new FixedBytesComparisonExpr<GtResult>(result, left, right, isDecimal),
                _ => new FixedBytesComparisonExpr<GeResult>(result, left, right, isDecimal),
            };
    }

    private static IVectorExpr DistinctFrom(
        ChalkType result, IVectorExpr left, IVectorExpr right, bool negate) =>
        ColumnKinds.Of(left.Type) switch
        {
            ColumnKind.Boolean => new DistinctFromExpr<byte>(result, left, right, negate),
            ColumnKind.Int8 => new DistinctFromExpr<sbyte>(result, left, right, negate),
            ColumnKind.Int16 => new DistinctFromExpr<short>(result, left, right, negate),
            ColumnKind.Int32 => new DistinctFromExpr<int>(result, left, right, negate),
            ColumnKind.Int64 => new DistinctFromExpr<long>(result, left, right, negate),
            ColumnKind.Float => new DistinctFromExpr<float>(result, left, right, negate),
            ColumnKind.Double => new DistinctFromExpr<double>(result, left, right, negate),
            ColumnKind.Utf8 or ColumnKind.Binary => new VarBytesDistinctFromExpr(result, left, right, negate),
            _ => new FixedBytesDistinctFromExpr(result, left, right, negate),
        };

    private static IVectorExpr Arithmetic(ScalarCall call, ChalkType result, Func<Expr, IVectorExpr> compile)
    {
        var left = compile(call.Args[0]);
        var right = compile(call.Args[1]);

        // A temporal less a temporal is an interval (D337): (a - b) SECOND, (a - b) MONTH.
        if (call.Function == FunctionId.Subtract
            && IrTypes.IsInterval(result.Kind)
            && IsInstant(left.Type.Kind)
            && IsInstant(right.Type.Kind))
        {
            return new TemporalDifferenceExpr(result, left, right);
        }

        // The one heterogeneous arithmetic 02-ir.md §6 defines: a temporal moved by an interval.
        // TUMBLE's window_end is exactly this (D52), so the window step implements it.
        if (IrTypes.IsTemporal(result.Kind)
            && call.Function is FunctionId.Add or FunctionId.Subtract)
        {
            return TemporalInterval(call, result, left, right);
        }

        // D337: interval arithmetic. An interval plus or minus one of its kind is its count plus or
        // minus the other's; a number scales one, or divides it.
        if (IrTypes.IsInterval(result.Kind))
        {
            return IntervalArithmetic(call, result, left, right);
        }

        if (!IrTypes.IsNumeric(result.Kind))
        {
            throw new UnsupportedFeatureException(
                ChalkErrorCodes.UnsupportedFunction,
                $"{call.Function}({left.Type}, {right.Type})",
                "This executor implements arithmetic on the numeric kinds only.");
        }

        if (result.Kind == TypeKind.Decimal)
        {
            return new DecimalArithmeticExpr(result, call.Function, left, right);
        }

        var isModulus = call.Function == FunctionId.Modulus;
        return ColumnKinds.Of(result) switch
        {
            ColumnKind.Int8 => Make<sbyte>(call.Function, result, left, right),
            ColumnKind.Int16 => Make<short>(call.Function, result, left, right),
            ColumnKind.Int32 => Make<int>(call.Function, result, left, right),
            ColumnKind.Int64 => Make<long>(call.Function, result, left, right),
            ColumnKind.Float when !isModulus => Make<float>(call.Function, result, left, right),
            ColumnKind.Double when !isModulus => Make<double>(call.Function, result, left, right),
            _ => throw new UnsupportedFeatureException(
                ChalkErrorCodes.UnsupportedFunction,
                $"{call.Function}({left.Type}, {right.Type})",
                "MODULUS is defined for the exact kinds only."),
        };

        static IVectorExpr Make<T>(FunctionId function, ChalkType result, IVectorExpr left, IVectorExpr right)
            where T : unmanaged, INumber<T> => function switch
            {
                FunctionId.Add => new BinaryNumericExpr<T, AddOp<T>>(result, left, right),
                FunctionId.Subtract => new BinaryNumericExpr<T, SubtractOp<T>>(result, left, right),
                FunctionId.Multiply => new BinaryNumericExpr<T, MultiplyOp<T>>(result, left, right),
                FunctionId.Divide => new BinaryNumericExpr<T, DivideOp<T>>(result, left, right),
                _ => new BinaryNumericExpr<T, ModulusOp<T>>(result, left, right),
            };
    }

    /// <summary>
    /// Interval arithmetic (D337, design 63 §6): an interval plus or minus one of its kind, an
    /// interval times a number either way round, and an interval divided by a number. An
    /// INTERVAL_YEAR, counted in months, is only multiplied, and only by an integer, since a fraction
    /// of a month has no exact count.
    /// </summary>
    private static IVectorExpr IntervalArithmetic(
        ScalarCall call, ChalkType result, IVectorExpr left, IVectorExpr right)
    {
        var months = result.Kind == TypeKind.IntervalYear;
        switch (call.Function)
        {
            case FunctionId.Add or FunctionId.Subtract
                when left.Type.Kind == result.Kind && right.Type.Kind == result.Kind:
                return (months, call.Function) switch
                {
                    (false, FunctionId.Add) => new BinaryNumericExpr<long, AddOp<long>>(result, left, right),
                    (false, _) => new BinaryNumericExpr<long, SubtractOp<long>>(result, left, right),
                    (true, FunctionId.Add) => new BinaryNumericExpr<int, AddOp<int>>(result, left, right),
                    _ => new BinaryNumericExpr<int, SubtractOp<int>>(result, left, right),
                };
            case FunctionId.Multiply or FunctionId.Divide:
            {
                var leftIsInterval = left.Type.Kind == result.Kind;
                var (interval, factor) = leftIsInterval ? (left, right) : (right, left);
                var divide = call.Function == FunctionId.Divide;
                if (interval.Type.Kind == result.Kind
                    && IrTypes.IsNumeric(factor.Type.Kind)
                    && (!divide || leftIsInterval)
                    && (!months || (!divide && IrTypes.IsInteger(factor.Type.Kind))))
                {
                    return new IntervalScaleExpr(result, interval, factor, divide);
                }

                break;
            }
        }

        throw new UnsupportedFeatureException(
            ChalkErrorCodes.UnsupportedFunction,
            $"{call.Function}({left.Type}, {right.Type})",
            "An interval adds to or subtracts from one of its kind, and is multiplied or divided by a "
            + "number; an INTERVAL_YEAR, counted in months, only by a whole number.");
    }

    /// <summary>A DATE, TIMESTAMP or TIMESTAMP_TZ: a kind two of which subtract to an interval.</summary>
    private static bool IsInstant(TypeKind kind) =>
        kind is TypeKind.Date or TypeKind.Timestamp or TypeKind.TimestampTz;

    /// <summary>
    /// <c>TIMESTAMPDIFF(unit, from, to)</c> (D337): the whole units from one DATE, TIMESTAMP or
    /// TIMESTAMP_TZ to another.
    /// </summary>
    private static IVectorExpr TimestampDiff(
        ScalarCall call, ChalkType result, Func<Expr, IVectorExpr> compile)
    {
        var unit = TemporalUnits.Parse(call.Args[0].EnumArg.Value, "TIMESTAMPDIFF");
        var from = compile(call.Args[1]);
        var to = compile(call.Args[2]);
        if (!IsInstant(from.Type.Kind) || !IsInstant(to.Type.Kind) || !IrTypes.IsInteger(result.Kind))
        {
            throw new UnsupportedFeatureException(
                ChalkErrorCodes.UnsupportedFunction,
                $"TIMESTAMPDIFF({unit}, {from.Type}, {to.Type})",
                "TIMESTAMPDIFF counts between two DATE, TIMESTAMP or TIMESTAMP_TZ values, as an integer.");
        }

        return new TimestampDiffExpr(result, unit, from, to);
    }

    /// <summary>
    /// <c>temporal ± INTERVAL_DAY</c>, and <c>± INTERVAL_YEAR</c>, which counts months. The interval may
    /// be written either side of a <c>+</c>; a <c>-</c> only makes sense with the temporal on the left,
    /// which is the only form SQL builds.
    /// </summary>
    private static IVectorExpr TemporalInterval(
        ScalarCall call, ChalkType result, IVectorExpr left, IVectorExpr right)
    {
        var subtract = call.Function == FunctionId.Subtract;
        var (temporal, interval) = IrTypes.IsInterval(left.Type.Kind) && !subtract
            ? (right, left)
            : (left, right);

        if (IsInstant(temporal.Type.Kind) && interval.Type.Kind == TypeKind.IntervalYear)
        {
            return new TemporalMonthsExpr(result, temporal, interval, subtract);
        }

        if (!IrTypes.IsTemporal(temporal.Type.Kind) || interval.Type.Kind != TypeKind.IntervalDay)
        {
            throw new UnsupportedFeatureException(
                ChalkErrorCodes.UnsupportedFunction,
                $"{call.Function}({left.Type}, {right.Type})",
                "An INTERVAL_DAY moves a DATE, TIME, TIMESTAMP or TIMESTAMP_TZ, and an INTERVAL_YEAR a "
                + "DATE, TIMESTAMP or TIMESTAMP_TZ.");
        }

        return new TemporalIntervalExpr(result, temporal, interval, subtract);
    }

    /// <summary>BITAND, BITOR, BITXOR and BITNOT over the integer kinds, both operands of the result's (D434).</summary>
    private static IVectorExpr Bitwise(ScalarCall call, ChalkType result, Func<Expr, IVectorExpr> compile)
    {
        var operands = Map(call.Args, compile);
        return ColumnKinds.Of(result) switch
        {
            ColumnKind.Int8 => Make<sbyte>(call.Function, result, operands),
            ColumnKind.Int16 => Make<short>(call.Function, result, operands),
            ColumnKind.Int32 => Make<int>(call.Function, result, operands),
            ColumnKind.Int64 => Make<long>(call.Function, result, operands),
            _ => throw new UnsupportedFeatureException(
                ChalkErrorCodes.UnsupportedFunction,
                $"{call.Function}({string.Join(", ", operands.Select(o => o.Type))})",
                "The bitwise functions are defined for the integer kinds only."),
        };

        static IVectorExpr Make<T>(FunctionId function, ChalkType result, IVectorExpr[] operands)
            where T : unmanaged, System.Numerics.IBinaryInteger<T> => function switch
            {
                FunctionId.BitAnd => new BinaryNumericExpr<T, BitAndOp<T>>(result, operands[0], operands[1]),
                FunctionId.BitOr => new BinaryNumericExpr<T, BitOrOp<T>>(result, operands[0], operands[1]),
                FunctionId.BitXor => new BinaryNumericExpr<T, BitXorOp<T>>(result, operands[0], operands[1]),
                _ => new UnaryNumericExpr<T, BitNotOp<T>>(result, operands[0]),
            };
    }

    /// <summary>
    /// <c>TIME_BUCKET(INTERVAL size, value [, origin])</c> (D52). The size is an interval and the
    /// value a DATE, TIMESTAMP or TIMESTAMP_TZ; the result is the value's own type.
    /// </summary>
    private static IVectorExpr TimeBucket(
        ScalarCall call, ChalkType result, Func<Expr, IVectorExpr> compile)
    {
        if (call.Args.Count is < 2 or > 3)
        {
            throw new UnsupportedFeatureException(
                ChalkErrorCodes.UnsupportedFunction,
                $"TIME_BUCKET with {call.Args.Count} arguments",
                "It takes an interval, a value and an optional origin.");
        }

        var size = compile(call.Args[0]);
        var value = compile(call.Args[1]);
        var origin = call.Args.Count > 2 ? compile(call.Args[2]) : null;

        if (size.Type.Kind != TypeKind.IntervalDay)
        {
            throw new UnsupportedFeatureException(
                ChalkErrorCodes.UnsupportedFunction,
                $"TIME_BUCKET with a {size.Type} width",
                "The bucket width is an INTERVAL_DAY.");
        }

        RequireTemporal(value.Type, "TIME_BUCKET");
        if (origin is not null && origin.Type.Kind != value.Type.Kind)
        {
            throw new UnsupportedFeatureException(
                ChalkErrorCodes.UnsupportedFunction,
                $"TIME_BUCKET with a {origin.Type} origin over a {value.Type} value",
                "The origin has the value's own type.");
        }

        return new TimeBucketExpr(result, size, value, origin);
    }

    private static IVectorExpr Unary(ScalarCall call, ChalkType result, Func<Expr, IVectorExpr> compile)
    {
        var operand = compile(call.Args[0]);
        var digits = call.Args.Count > 1 ? compile(call.Args[1]) : null;
        var rounding = call.Function is FunctionId.Floor or FunctionId.Ceil or FunctionId.Round
            or FunctionId.Truncate;

        if (digits is not null && call.Function is not (FunctionId.Round or FunctionId.Truncate))
        {
            throw new UnsupportedFeatureException(
                ChalkErrorCodes.UnsupportedFunction,
                $"{call.Function}({operand.Type}, {digits.Type})",
                "Only ROUND and TRUNCATE take a digit count.");
        }

        if (result.Kind == TypeKind.Decimal)
        {
            return new DecimalUnaryExpr(result, call.Function, operand, digits);
        }

        if (rounding && !ColumnKinds.IsFloatingPoint(result.Kind))
        {
            throw new UnsupportedFeatureException(
                ChalkErrorCodes.UnsupportedFunction,
                $"{call.Function}({operand.Type})",
                "FLOOR, CEIL, ROUND and TRUNCATE are defined for FP and DECIMAL.");
        }

        // D337: an interval negated, its count negated.
        if (IrTypes.IsInterval(result.Kind) && call.Function == FunctionId.Negate)
        {
            return result.Kind == TypeKind.IntervalYear
                ? new UnaryNumericExpr<int, NegateOp<int>>(result, operand)
                : new UnaryNumericExpr<long, NegateOp<long>>(result, operand);
        }

        if (!IrTypes.IsNumeric(result.Kind))
        {
            throw new UnsupportedFeatureException(
                ChalkErrorCodes.UnsupportedFunction,
                $"{call.Function}({operand.Type})",
                "This executor implements this function on the numeric kinds only.");
        }

        return ColumnKinds.Of(result) switch
        {
            ColumnKind.Int8 => Exact<sbyte>(call.Function, result, operand),
            ColumnKind.Int16 => Exact<short>(call.Function, result, operand),
            ColumnKind.Int32 => Exact<int>(call.Function, result, operand),
            ColumnKind.Int64 => Exact<long>(call.Function, result, operand),
            ColumnKind.Float => Approximate<float>(call.Function, result, operand, digits),
            _ => Approximate<double>(call.Function, result, operand, digits),
        };

        static IVectorExpr Exact<T>(FunctionId function, ChalkType result, IVectorExpr operand)
            where T : unmanaged, INumber<T> => function switch
            {
                FunctionId.Negate => new UnaryNumericExpr<T, NegateOp<T>>(result, operand),
                FunctionId.Sign => new UnaryNumericExpr<T, SignOp<T>>(result, operand),
                _ => new UnaryNumericExpr<T, AbsOp<T>>(result, operand),
            };

        static IVectorExpr Approximate<T>(
            FunctionId function, ChalkType result, IVectorExpr operand, IVectorExpr? digits)
            where T : unmanaged, IFloatingPoint<T> => function switch
            {
                FunctionId.Negate => new UnaryNumericExpr<T, NegateOp<T>>(result, operand),
                FunctionId.Abs => new UnaryNumericExpr<T, AbsOp<T>>(result, operand),
                FunctionId.Sign => new UnaryNumericExpr<T, SignOp<T>>(result, operand),
                FunctionId.Floor => new UnaryNumericExpr<T, FloorOp<T>>(result, operand),
                FunctionId.Ceil => new UnaryNumericExpr<T, CeilOp<T>>(result, operand),
                FunctionId.Truncate => digits is null
                    ? new UnaryNumericExpr<T, TruncateOp<T>>(result, operand)
                    : new RoundDigitsExpr<T>(result, operand, digits, MidpointRounding.ToZero),
                // D388: a double or a float rounds half to even; a decimal, above, away from zero.
                _ => digits is null
                    ? new UnaryNumericExpr<T, RoundOp<T>>(result, operand)
                    : new RoundDigitsExpr<T>(result, operand, digits, MidpointRounding.ToEven),
            };
    }

    /// <summary>
    /// A literal pattern is compiled once, here (§6.4); a parameter, or an expression that reads no
    /// column such as <c>? || '%'</c>, once per execution, when its value is known (D314, F451). The
    /// escape is always a literal — the planner refuses anything else
    /// (D312) — and both are held to the escape rules of <see cref="LikePattern"/>. ILIKE is the same
    /// with <paramref name="fold"/>: the value and the pattern's literals lowered as LOWER lowers (D316).
    /// </summary>
    private static IVectorExpr Like(
        ScalarCall call, ChalkType result, Func<Expr, IVectorExpr> compile, bool constant, bool fold)
    {
        var escape = call.Args.Count > 2 ? ConstantText(call.Args[2], "LIKE escape") : null;
        var defect = LikePattern.EscapeDefect(escape);
        if (defect is not null)
        {
            throw new ArgumentException(defect, nameof(call));
        }

        var value = compile(call.Args[0]);
        var pattern = call.Args[1];
        if (pattern.KindCase == Expr.KindOneofCase.Literal
            && pattern.Literal.ValueCase == Literal.ValueOneofCase.StringValue)
        {
            LikePattern.Validate(pattern.Literal.StringValue, escape);
            return new LikeExpr(
                result,
                value,
                LikeMatcher.Compile(
                    System.Text.Encoding.UTF8.GetBytes(pattern.Literal.StringValue),
                    escape is null ? [] : System.Text.Encoding.UTF8.GetBytes(escape),
                    fold),
                fold);
        }

        var computed = compile(pattern);
        if (constant || computed is ParameterExpr or ConstantExpr)
        {
            return new ExecutionLikeExpr(result, value, computed, escape, fold);
        }

        throw new UnsupportedFeatureException(
            ChalkErrorCodes.NonConstantArgument,
            "LIKE with a pattern that may differ from row to row",
            "A pattern is compiled once per plan when it is a literal, and once per execution when it is "
            + "a parameter or computed from parameters and literals alone; one that reads a column is not "
            + "implemented.");
    }

    /// <summary>The text of a string literal, which is what a LIKE escape has to be.</summary>
    private static string ConstantText(Expr expr, string what)
    {
        if (expr.KindCase != Expr.KindOneofCase.Literal
            || expr.Literal.ValueCase != Literal.ValueOneofCase.StringValue)
        {
            throw new UnsupportedFeatureException(
                ChalkErrorCodes.NonConstantArgument,
                $"LIKE with a non-constant {what}",
                "The escape decides what the pattern means, so it has to be a literal.");
        }

        return expr.Literal.StringValue;
    }

    private static IVectorExpr Extract(ScalarCall call, ChalkType result, Func<Expr, IVectorExpr> compile)
    {
        var unit = TemporalUnits.Parse(EnumArgument(call, 0, "EXTRACT"), "EXTRACT");
        if (unit is TemporalUnit.Week or TemporalUnit.Millisecond or TemporalUnit.Microsecond)
        {
            throw new UnsupportedFeatureException(
                ChalkErrorCodes.UnsupportedFunction,
                $"EXTRACT({unit})",
                "This executor implements YEAR, QUARTER, MONTH, DAY, HOUR, MINUTE, SECOND, DOW, DOY and EPOCH.");
        }

        var operand = compile(call.Args[1]);
        if (operand.Type.Kind != TypeKind.Time)
        {
            RequireTemporal(operand.Type, "EXTRACT");
        }
        else if (unit is not (TemporalUnit.Hour or TemporalUnit.Minute or TemporalUnit.Second))
        {
            throw new UnsupportedFeatureException(
                ChalkErrorCodes.UnsupportedFunction, $"EXTRACT({unit}) over {operand.Type}", "A TIME has an HOUR, a MINUTE and a SECOND.");
        }

        return new ExtractExpr(result, unit, operand);
    }

    /// <summary>LN, LOG10 and EXP over FP64 (F308), the operand cast to it where it is another numeric kind.</summary>
    private static IVectorExpr Transcendental<TOp>(ScalarCall call, ChalkType result, Func<Expr, IVectorExpr> compile)
        where TOp : struct, IUnaryNumericOp<double>
    {
        RequireDouble(call, result);
        return new UnaryNumericExpr<double, TOp>(result, AsDouble(call, compile(call.Args[0])));
    }

    /// <summary>POWER over FP64 (F308): SQRT reaches here as POWER(x, 0.5).</summary>
    private static IVectorExpr Power(ScalarCall call, ChalkType result, Func<Expr, IVectorExpr> compile)
    {
        RequireDouble(call, result);
        return new BinaryNumericExpr<double, PowerOp>(
            result, AsDouble(call, compile(call.Args[0])), AsDouble(call, compile(call.Args[1])));
    }

    private static void RequireDouble(ScalarCall call, ChalkType result)
    {
        if (result.Kind != TypeKind.Fp64)
        {
            throw new UnsupportedFeatureException(
                ChalkErrorCodes.UnsupportedFunction,
                $"{call.Function} returning {result}",
                "LN, LOG10, EXP and POWER return FP64.");
        }
    }

    private static IVectorExpr AsDouble(ScalarCall call, IVectorExpr operand)
    {
        if (operand.Type.Kind == TypeKind.Fp64)
        {
            return operand;
        }

        if (!IrTypes.IsNumeric(operand.Type.Kind))
        {
            throw new UnsupportedFeatureException(
                ChalkErrorCodes.UnsupportedFunction,
                $"{call.Function}({operand.Type})",
                "LN, LOG10, EXP and POWER take numbers.");
        }

        return new FixedCastExpr(ChalkType.Float64(nullable: operand.Type.Nullable), operand, CastFailure.Error);
    }

    /// <summary>
    /// TRIM in its SQL form, <c>(BOTH | LEADING | TRAILING, chars, value)</c>, or its short one,
    /// <c>(value)</c>, which cuts spaces from both ends (F308).
    /// </summary>
    private static IVectorExpr Trim(ScalarCall call, ChalkType result, Func<Expr, IVectorExpr> compile)
    {
        if (call.Args.Count == 1)
        {
            return new TrimExpr(result, compile(call.Args[0]), null, leading: true, trailing: true);
        }

        var flag = EnumArgument(call, 0, "TRIM").ToUpperInvariant();
        var (leading, trailing) = flag switch
        {
            "BOTH" => (true, true),
            "LEADING" => (true, false),
            "TRAILING" => (false, true),
            _ => throw new UnsupportedFeatureException(
                ChalkErrorCodes.UnsupportedFunction, $"TRIM({flag} …)", "TRIM takes BOTH, LEADING or TRAILING."),
        };
        return new TrimExpr(result, compile(call.Args[2]), compile(call.Args[1]), leading, trailing);
    }

    private static IVectorExpr FloorTemporal(ScalarCall call, ChalkType result, Func<Expr, IVectorExpr> compile, bool ceiling)
    {
        var name = ceiling ? "CEIL" : "FLOOR";
        var operand = compile(call.Args[0]);
        var unit = TemporalUnits.Parse(EnumArgument(call, 1, name), name);
        if (unit is not (TemporalUnit.Year or TemporalUnit.Quarter or TemporalUnit.Month
            or TemporalUnit.Day or TemporalUnit.Hour or TemporalUnit.Minute or TemporalUnit.Second))
        {
            throw new UnsupportedFeatureException(
                ChalkErrorCodes.UnsupportedFunction,
                $"{name}(… TO {unit})",
                "This executor implements YEAR, QUARTER, MONTH, DAY, HOUR, MINUTE and SECOND.");
        }

        RequireTemporal(operand.Type, name);
        return new FloorTemporalExpr(result, unit, operand, ceiling);
    }

    private static void RequireTemporal(ChalkType type, string function)
    {
        if (type.Kind is not (TypeKind.Date or TypeKind.Timestamp or TypeKind.TimestampTz))
        {
            throw new UnsupportedFeatureException(
                ChalkErrorCodes.UnsupportedFunction,
                $"{function} over {type}",
                "The temporal functions take DATE, TIMESTAMP or TIMESTAMP_TZ.");
        }
    }

    private static string EnumArgument(ScalarCall call, int index, string function)
    {
        var arg = call.Args[index];
        return arg.KindCase == Expr.KindOneofCase.EnumArg
            ? arg.EnumArg.Value
            : throw new InvalidPlanException(
                "I-IR-10", $"{function}.args[{index}]", "the unit argument is not an EnumArg");
    }

    private static UnsupportedFeatureException Unsupported(FunctionId function, IReadOnlyList<Expr> args)
    {
        var operands = string.Join(", ", args.Select(a => IrTypes.Describe(a.Type)));
        return new UnsupportedFeatureException(
            ChalkErrorCodes.UnsupportedFunction,
            $"{function}({operands})",
            "This executor does not implement it for these argument types.");
    }
}
