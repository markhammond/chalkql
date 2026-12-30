using Apache.Arrow;
using Chalk.Catalog;
using Chalk.Execution.Numeric;
using Chalk.Execution.Vectors;
using Chalk.Ir;
using Chalk.Sources;

namespace Chalk.Execution.Expressions;

/// <summary>The temporal units <c>EXTRACT</c> and <c>FLOOR … TO</c> accept in M1 (<c>02-ir.md</c> §6).</summary>
internal enum TemporalUnit
{
    Year,
    Quarter,
    Month,
    Week,
    Day,
    DayOfWeek,
    DayOfYear,
    Hour,
    Minute,
    Second,
    Millisecond,
    Microsecond,
    Epoch,
}

/// <summary>Reads the <c>EnumArg</c> spelling of a unit.</summary>
internal static class TemporalUnits
{
    public static TemporalUnit Parse(string value, string function) => value.ToUpperInvariant() switch
    {
        "YEAR" => TemporalUnit.Year,
        "QUARTER" => TemporalUnit.Quarter,
        "MONTH" => TemporalUnit.Month,
        "WEEK" => TemporalUnit.Week,
        "DAY" => TemporalUnit.Day,
        "DOW" or "DAYOFWEEK" => TemporalUnit.DayOfWeek,
        "DOY" or "DAYOFYEAR" => TemporalUnit.DayOfYear,
        "HOUR" => TemporalUnit.Hour,
        "MINUTE" => TemporalUnit.Minute,
        "SECOND" => TemporalUnit.Second,
        "MILLISECOND" => TemporalUnit.Millisecond,
        "MICROSECOND" => TemporalUnit.Microsecond,
        "EPOCH" => TemporalUnit.Epoch,
        _ => throw new UnsupportedFeatureException(
            ChalkErrorCodes.UnsupportedFunction,
            $"{function} unit {value}",
            "This executor supports YEAR, MONTH, DAY, HOUR, MINUTE, SECOND, DOW, DOY and EPOCH."),
    };
}

/// <summary>
/// A temporal value split into the fields a kernel needs, without constructing a
/// <see cref="DateTime"/> per lane (§6.4).
/// </summary>
internal readonly struct CivilInstant
{
    public CivilInstant(long days, long secondOfDay, long subSecondUnits, long unitsPerSecond)
    {
        Days = days;
        SecondOfDay = secondOfDay;
        SubSecondUnits = subSecondUnits;
        UnitsPerSecond = unitsPerSecond;
    }

    public long Days { get; }

    public long SecondOfDay { get; }

    public long SubSecondUnits { get; }

    public long UnitsPerSecond { get; }

    /// <summary>Seconds since the epoch, floored — what EXTRACT(EPOCH) reports.</summary>
    public long EpochSeconds => (Days * CivilTime.SecondsPerDay) + SecondOfDay;
}

/// <summary>Splits DATE and TIMESTAMP storage into civil fields.</summary>
internal static class TemporalLanes
{
    /// <summary>
    /// How many storage units make one second for this type: 1 for DATE, which counts days, and a million
    /// for TIME, which counts microseconds however few digits it is declared with.
    /// </summary>
    public static long UnitsPerSecond(ChalkType type) => type.Kind switch
    {
        TypeKind.Date => 1,
        TypeKind.Time => 1_000_000L,
        _ => IrTypes.TimestampUnitsPerSecond((uint)type.Precision),
    };

    public static CivilInstant Split(long value, ChalkType type)
    {
        if (type.Kind == TypeKind.Date)
        {
            return new CivilInstant(value, 0, 0, 1);
        }

        var unitsPerSecond = UnitsPerSecond(type);
        var seconds = CivilTime.FloorDiv(value, unitsPerSecond);
        var subSecond = value - (seconds * unitsPerSecond);
        var days = CivilTime.FloorDiv(seconds, CivilTime.SecondsPerDay);
        return new CivilInstant(days, seconds - (days * CivilTime.SecondsPerDay), subSecond, unitsPerSecond);
    }

    /// <summary>The inverse of <see cref="Split"/>, for FLOOR … TO.</summary>
    public static long Combine(long days, long secondOfDay, long subSecondUnits, ChalkType type) =>
        type.Kind == TypeKind.Date
            ? days
            : (((days * CivilTime.SecondsPerDay) + secondOfDay) * UnitsPerSecond(type)) + subSecondUnits;
}

/// <summary>
/// <c>EXTRACT(unit FROM temporal)</c> → I64. TIMESTAMP_TZ fields are read in UTC (A5), and DOW counts
/// Sunday as 0 (<c>02-ir.md</c> §6).
/// </summary>
internal sealed class ExtractExpr : VectorExprBase
{
    private readonly IVectorExpr _operand;
    private readonly TemporalUnit _unit;
    private readonly ChalkType _sourceType;
    private readonly bool _wideSource;

    public ExtractExpr(ChalkType type, TemporalUnit unit, IVectorExpr operand)
        : base(type)
    {
        _unit = unit;
        _operand = operand;
        _sourceType = operand.Type;
        _wideSource = ColumnKinds.Of(_sourceType) == ColumnKind.Int64;
    }

    public override Vector Evaluate(EvalContext context)
    {
        var operand = _operand.Evaluate(context);
        var length = context.Length;
        var nulls = InheritValidity(length, operand, context.SelectionMask);
        var valid = Scratch.CurrentValidity(length);
        var result = Scratch.Values<long>(length);
        var wide = _wideSource ? Lanes<long>.From(operand) : default;
        var narrow = _wideSource ? default : Lanes<int>.From(operand);

        for (var i = 0; i < length; i++)
        {
            if (!valid.IsEmpty && !BitUtility.GetBit(valid, i))
            {
                result[i] = 0;
                continue;
            }

            var raw = _wideSource ? wide[i] : narrow[i];
            result[i] = Field(TemporalLanes.Split(raw, _sourceType));
        }

        return Scratch.Finish(length, nulls);
    }

    private long Field(CivilInstant instant)
    {
        switch (_unit)
        {
            case TemporalUnit.Hour:
                return instant.SecondOfDay / 3600;
            case TemporalUnit.Minute:
                return instant.SecondOfDay / 60 % 60;
            case TemporalUnit.Second:
                return instant.SecondOfDay % 60;
            case TemporalUnit.Millisecond:
                return (instant.SecondOfDay % 60 * 1000)
                    + (instant.SubSecondUnits * 1000 / instant.UnitsPerSecond);
            case TemporalUnit.Microsecond:
                return (instant.SecondOfDay % 60 * 1_000_000)
                    + (instant.SubSecondUnits * 1_000_000 / instant.UnitsPerSecond);
            case TemporalUnit.Epoch:
                return instant.EpochSeconds;
            case TemporalUnit.DayOfWeek:
                return CivilTime.DayOfWeek((int)instant.Days);
            case TemporalUnit.DayOfYear:
                return CivilTime.DayOfYear((int)instant.Days);
            default:
                break;
        }

        CivilTime.ToCivil((int)instant.Days, out var year, out var month, out var day);
        return _unit switch
        {
            TemporalUnit.Year => year,
            TemporalUnit.Quarter => ((month - 1) / 3) + 1,
            TemporalUnit.Month => month,
            TemporalUnit.Week => (CivilTime.DayOfYear((int)instant.Days) + 6) / 7,
            _ => day,
        };
    }
}

/// <summary>
/// <c>TIME_BUCKET(INTERVAL size, value [, origin])</c> — the start of the fixed-width bucket that
/// contains <c>value</c>, PostgreSQL's <c>date_bin</c> (D52, <c>13-window-functions.md</c> §2).
///
/// <para>
/// All the arithmetic is integer, in the value's own storage units: the interval arrives in
/// microseconds and is converted once per row into days for a DATE or into the timestamp's precision
/// units, and the division floors, so a value before the origin lands on the boundary below it rather
/// than being truncated towards the origin.
/// </para>
/// </summary>
internal sealed class TimeBucketExpr : VectorExprBase
{
    private readonly IVectorExpr _size;
    private readonly IVectorExpr _value;
    private readonly IVectorExpr? _origin;
    private readonly bool _wide;

    public TimeBucketExpr(ChalkType type, IVectorExpr size, IVectorExpr value, IVectorExpr? origin)
        : base(type)
    {
        _size = size;
        _value = value;
        _origin = origin;
        _wide = ColumnKinds.Of(type) == ColumnKind.Int64;
    }

    public override Vector Evaluate(EvalContext context)
    {
        var size = _size.Evaluate(context);
        var value = _value.Evaluate(context);
        var origin = _origin?.Evaluate(context) ?? default;
        var length = context.Length;

        var operands = _origin is null
            ? new[] { size, value }
            : [size, value, origin];
        var nulls = IntersectValidity(length, operands, context.SelectionMask);
        var valid = Scratch.CurrentValidity(length);

        var wideResult = _wide ? Scratch.Values<long>(length) : default;
        var narrowResult = _wide ? default : Scratch.Values<int>(length);
        var sizes = Lanes<long>.From(size);
        var values = _wide ? Lanes<long>.From(value) : default;
        var narrowValues = _wide ? default : Lanes<int>.From(value);
        var origins = _origin is null
            ? default
            : _wide ? Lanes<long>.From(origin) : default;
        var narrowOrigins = _origin is null || _wide ? default : Lanes<int>.From(origin);

        for (var i = 0; i < length; i++)
        {
            if (!valid.IsEmpty && !BitUtility.GetBit(valid, i))
            {
                if (_wide)
                {
                    wideResult[i] = 0;
                }
                else
                {
                    narrowResult[i] = 0;
                }

                continue;
            }

            var width = BucketWidth(sizes[i]);
            var current = _wide ? values[i] : narrowValues[i];
            long start = _origin is null ? 0 : _wide ? origins[i] : narrowOrigins[i];
            var bucket = start + (CivilTime.FloorDiv(current - start, width) * width);
            if (_wide)
            {
                wideResult[i] = bucket;
            }
            else
            {
                narrowResult[i] = (int)bucket;
            }
        }

        return Scratch.Finish(length, nulls);
    }

    /// <summary>The bucket width in the value's units; microseconds in, storage units out.</summary>
    private long BucketWidth(long microseconds)
    {
        if (microseconds <= 0)
        {
            throw new InvalidOperationException(
                $"TIME_BUCKET needs a positive interval; it was given {microseconds} microseconds.");
        }

        var width = Type.Kind == TypeKind.Date
            ? microseconds / 86_400_000_000L
            : Rescale(microseconds, IrTypes.TimestampUnitsPerSecond((uint)Type.Precision));
        return width > 0
            ? width
            : throw new InvalidOperationException(
                $"TIME_BUCKET's interval of {microseconds} microseconds is shorter than one unit of {Type}.");
    }

    private static long Rescale(long microseconds, long unitsPerSecond) => unitsPerSecond >= 1_000_000L
        ? microseconds * (unitsPerSecond / 1_000_000L)
        : microseconds / (1_000_000L / unitsPerSecond);
}

/// <summary>
/// <c>temporal ± INTERVAL_DAY</c>, the one heterogeneous arithmetic <c>02-ir.md</c> §6 defines: the
/// interval's microseconds are rescaled into the temporal's own units and added. This is what the
/// <c>TUMBLE</c> rewrite's <c>window_end = window_start + size</c> needs (D52).
/// </summary>
internal sealed class TemporalIntervalExpr : VectorExprBase
{
    private readonly IVectorExpr _temporal;
    private readonly IVectorExpr _interval;
    private readonly bool _subtract;
    private readonly bool _wide;

    /// <summary>The units in a day where a time of day is moved, which comes round at midnight; else 0.</summary>
    private readonly long _day;

    public TemporalIntervalExpr(
        ChalkType type, IVectorExpr temporal, IVectorExpr interval, bool subtract)
        : base(type)
    {
        _temporal = temporal;
        _interval = interval;
        _subtract = subtract;
        _wide = ColumnKinds.Of(type) == ColumnKind.Int64;
        _day = type.Kind == TypeKind.Time ? CivilTime.SecondsPerDay * TemporalLanes.UnitsPerSecond(type) : 0;
    }

    public override Vector Evaluate(EvalContext context)
    {
        var temporal = _temporal.Evaluate(context);
        var interval = _interval.Evaluate(context);
        var length = context.Length;
        var nulls = IntersectValidity(length, temporal, interval, context.SelectionMask);
        var valid = Scratch.CurrentValidity(length);

        var wideResult = _wide ? Scratch.Values<long>(length) : default;
        var narrowResult = _wide ? default : Scratch.Values<int>(length);
        var values = _wide ? Lanes<long>.From(temporal) : default;
        var narrowValues = _wide ? default : Lanes<int>.From(temporal);
        var intervals = Lanes<long>.From(interval);

        for (var i = 0; i < length; i++)
        {
            if (!valid.IsEmpty && !BitUtility.GetBit(valid, i))
            {
                if (_wide)
                {
                    wideResult[i] = 0;
                }
                else
                {
                    narrowResult[i] = 0;
                }

                continue;
            }

            var units = Units(intervals[i]);
            var current = _wide ? values[i] : narrowValues[i];
            var moved = _subtract ? checked(current - units) : checked(current + units);
            if (_wide)
            {
                wideResult[i] = _day == 0 ? moved : CivilTime.FloorMod(moved, _day);
            }
            else
            {
                narrowResult[i] = checked((int)moved);
            }
        }

        return Scratch.Finish(length, nulls);
    }

    private long Units(long microseconds)
    {
        if (Type.Kind == TypeKind.Date)
        {
            return CivilTime.FloorDiv(microseconds, 86_400_000_000L);
        }

        var perSecond = TemporalLanes.UnitsPerSecond(Type);
        return perSecond >= 1_000_000L
            ? microseconds * (perSecond / 1_000_000L)
            : microseconds / (1_000_000L / perSecond);
    }
}

/// <summary>
/// <c>temporal ± INTERVAL_YEAR</c>: a DATE, TIMESTAMP or TIMESTAMP_TZ moved by whole months, its time of
/// day kept and its day of the month held to the last of a shorter month. A TIMESTAMP_TZ moves in UTC,
/// which it is stored in.
/// </summary>
internal sealed class TemporalMonthsExpr : VectorExprBase
{
    private readonly IVectorExpr _temporal;
    private readonly IVectorExpr _months;
    private readonly bool _subtract;

    public TemporalMonthsExpr(ChalkType type, IVectorExpr temporal, IVectorExpr months, bool subtract)
        : base(type)
    {
        _temporal = temporal;
        _months = months;
        _subtract = subtract;
    }

    public override Vector Evaluate(EvalContext context)
    {
        var temporal = _temporal.Evaluate(context);
        var interval = _months.Evaluate(context);
        var length = context.Length;
        var nulls = IntersectValidity(length, temporal, interval, context.SelectionMask);
        var valid = Scratch.CurrentValidity(length);
        var date = Type.Kind == TypeKind.Date;
        var days = date ? Scratch.Values<int>(length) : default;
        var stamps = date ? default : Scratch.Values<long>(length);
        var unitsPerDay = date ? 1 : checked(CivilTime.SecondsPerDay * TemporalLanes.UnitsPerSecond(Type));
        var months = Lanes<int>.From(interval);

        for (var i = 0; i < length; i++)
        {
            var moved = 0L;
            if (valid.IsEmpty || BitUtility.GetBit(valid, i))
            {
                var value = TemporalDifference.At(temporal, Type, i);
                var day = CivilTime.FloorDiv(value, unitsPerDay);
                var to = CivilTime.AddMonths(checked((int)day), _subtract ? -(long)months[i] : months[i]);
                moved = checked((to * unitsPerDay) + (value - (day * unitsPerDay)));
            }

            if (date)
            {
                days[i] = (int)moved;
            }
            else
            {
                stamps[i] = moved;
            }
        }

        return Scratch.Finish(length, nulls);
    }
}

/// <summary>
/// <c>FLOOR(temporal TO unit)</c>: truncates towards the past, which for a pre-1970 timestamp means
/// towards more negative storage. The result keeps the operand's type.
/// </summary>
internal sealed class FloorTemporalExpr : VectorExprBase
{
    private readonly IVectorExpr _operand;
    private readonly TemporalUnit _unit;
    private readonly bool _wide;
    private readonly bool _ceiling;

    /// <param name="ceiling">
    /// <c>CEIL(t TO unit)</c> rather than <c>FLOOR</c> (F308): a value already on a boundary of the unit
    /// stays, and any other moves up to the next boundary, one unit above its floor.
    /// </param>
    public FloorTemporalExpr(ChalkType type, TemporalUnit unit, IVectorExpr operand, bool ceiling = false)
        : base(type)
    {
        _unit = unit;
        _operand = operand;
        _wide = ColumnKinds.Of(type) == ColumnKind.Int64;
        _ceiling = ceiling;
    }

    public override Vector Evaluate(EvalContext context)
    {
        var operand = _operand.Evaluate(context);
        var length = context.Length;
        var nulls = InheritValidity(length, operand, context.SelectionMask);
        var valid = Scratch.CurrentValidity(length);
        var wideResult = _wide ? Scratch.Values<long>(length) : default;
        var narrowResult = _wide ? default : Scratch.Values<int>(length);
        var wide = _wide ? Lanes<long>.From(operand) : default;
        var narrow = _wide ? default : Lanes<int>.From(operand);

        for (var i = 0; i < length; i++)
        {
            if (!valid.IsEmpty && !BitUtility.GetBit(valid, i))
            {
                if (_wide)
                {
                    wideResult[i] = 0;
                }
                else
                {
                    narrowResult[i] = 0;
                }

                continue;
            }

            var raw = _wide ? wide[i] : narrow[i];
            var truncated = Truncate(raw);
            if (_ceiling && truncated != raw)
            {
                truncated = NextBoundary(truncated);
            }

            if (_wide)
            {
                wideResult[i] = truncated;
            }
            else
            {
                narrowResult[i] = (int)truncated;
            }
        }

        return Scratch.Finish(length, nulls);
    }

    /// <summary>The boundary one unit above <paramref name="floored"/>, which is on one.</summary>
    private long NextBoundary(long floored)
    {
        var instant = TemporalLanes.Split(floored, Type);
        var days = instant.Days;
        var secondOfDay = instant.SecondOfDay;
        switch (_unit)
        {
            case TemporalUnit.Second:
                secondOfDay += 1;
                break;
            case TemporalUnit.Minute:
                secondOfDay += 60;
                break;
            case TemporalUnit.Hour:
                secondOfDay += 3600;
                break;
            case TemporalUnit.Day:
                days += 1;
                break;
            default:
            {
                CivilTime.ToCivil((int)days, out var year, out var month, out _);
                var months = (year * 12L) + (month - 1) + _unit switch
                {
                    TemporalUnit.Year => 12,
                    TemporalUnit.Quarter => 3,
                    _ => 1,
                };
                days = CivilTime.FromCivil((int)(months / 12), (int)(months % 12) + 1, 1);
                break;
            }
        }

        days += secondOfDay / 86_400;
        secondOfDay %= 86_400;
        return TemporalLanes.Combine(days, secondOfDay, 0, Type);
    }

    private long Truncate(long raw)
    {
        var instant = TemporalLanes.Split(raw, Type);
        var days = instant.Days;
        var secondOfDay = instant.SecondOfDay;
        var subSecond = instant.SubSecondUnits;

        switch (_unit)
        {
            case TemporalUnit.Second:
                subSecond = 0;
                break;
            case TemporalUnit.Minute:
                subSecond = 0;
                secondOfDay -= secondOfDay % 60;
                break;
            case TemporalUnit.Hour:
                subSecond = 0;
                secondOfDay -= secondOfDay % 3600;
                break;
            case TemporalUnit.Day:
                subSecond = 0;
                secondOfDay = 0;
                break;
            default:
            {
                subSecond = 0;
                secondOfDay = 0;
                CivilTime.ToCivil((int)days, out var year, out var month, out _);
                var startMonth = _unit switch
                {
                    TemporalUnit.Year => 1,
                    TemporalUnit.Quarter => (((month - 1) / 3) * 3) + 1,
                    _ => month,
                };
                days = CivilTime.FromCivil(year, startMonth, 1);
                break;
            }
        }

        return TemporalLanes.Combine(days, secondOfDay, subSecond, Type);
    }
}

/// <summary>
/// <c>CURRENT_TIMESTAMP</c>, <c>LOCALTIMESTAMP</c> and <c>CURRENT_DATE</c> (D337): the execution's
/// one instant, <see cref="EvalContext.Now"/>, as a UTC wall clock, so every row and every operator
/// of one execution reads the same value and the next execution reads its own. A constant for the
/// length of the execution, like a parameter.
/// </summary>
internal sealed class CurrentTimeExpr : IVectorExpr
{
    public CurrentTimeExpr(ChalkType type) => Type = type;

    public ChalkType Type { get; }

    public Vector Evaluate(EvalContext context) =>
        Vector.FromScalar(
            new ScalarValue { Type = Type, Integer = CurrentTime.Units(context.Now, Type) },
            context.Length);
}

/// <summary>The current time in a type's storage units, shared by both engines.</summary>
internal static class CurrentTime
{
    /// <summary>
    /// <paramref name="now"/> as <paramref name="type"/> holds it: days since the epoch for a DATE,
    /// and for a TIMESTAMP its precision's units since the epoch, truncated to the precision. The
    /// clock has 100 ns ticks, so a precision past 7 adds zeros.
    /// </summary>
    public static long Units(DateTimeOffset now, ChalkType type)
    {
        var ticks = now.UtcTicks - DateTime.UnixEpoch.Ticks;
        if (type.Kind == TypeKind.Date)
        {
            return ticks / TimeSpan.TicksPerDay;
        }

        var precision = Math.Clamp(type.Precision, 0, 9);
        if (precision < 7)
        {
            var step = (long)Math.Pow(10, 7 - precision);
            ticks -= ticks % step;
        }

        var perSecond = IrTypes.TimestampUnitsPerSecond((uint)precision);
        return perSecond >= TimeSpan.TicksPerSecond
            ? ticks * (perSecond / TimeSpan.TicksPerSecond)
            : ticks / (TimeSpan.TicksPerSecond / perSecond);
    }
}

/// <summary>
/// The difference between two temporals (D337, F175), shared by both engines. Each operand is read
/// in its own type's units — days for a DATE, its precision's units for a TIMESTAMP — so a DATE and
/// a TIMESTAMP, or two TIMESTAMPs of different precisions, subtract as the instants they are.
/// </summary>
internal static class TemporalDifference
{
    private const long MicrosPerDay = 86_400_000_000L;

    /// <summary>A temporal's storage as microseconds since 1970, a nanosecond part truncated away.</summary>
    public static long Micros(long value, ChalkType type)
    {
        if (type.Kind == TypeKind.Date)
        {
            return checked(value * MicrosPerDay);
        }

        var perSecond = IrTypes.TimestampUnitsPerSecond((uint)type.Precision);
        return perSecond >= 1_000_000L
            ? CivilTime.FloorDiv(value, perSecond / 1_000_000L)
            : checked(value * (1_000_000L / perSecond));
    }

    /// <summary>
    /// The whole months from <paramref name="from"/> to <paramref name="to"/>: the month numbers'
    /// difference, less one where the later day and time of month has not reached the earlier's,
    /// so 31 January to 28 February is no month and to 1 March is one.
    /// </summary>
    public static long Months(long from, ChalkType fromType, long to, ChalkType toType)
    {
        var start = Micros(from, fromType);
        var end = Micros(to, toType);
        CivilTime.ToCivil((int)CivilTime.FloorDiv(start, MicrosPerDay), out var fromYear, out var fromMonth, out var fromDay);
        CivilTime.ToCivil((int)CivilTime.FloorDiv(end, MicrosPerDay), out var toYear, out var toMonth, out var toDay);
        var fromWithin = (fromDay * MicrosPerDay) + CivilTime.FloorMod(start, MicrosPerDay);
        var toWithin = (toDay * MicrosPerDay) + CivilTime.FloorMod(end, MicrosPerDay);

        long months = ((toYear - fromYear) * 12L) + (toMonth - fromMonth);
        if (months > 0 && toWithin < fromWithin)
        {
            months--;
        }
        else if (months < 0 && toWithin > fromWithin)
        {
            months++;
        }

        return months;
    }

    /// <summary>
    /// <c>TIMESTAMPDIFF(unit, from, to)</c>: the whole units from <paramref name="from"/> to
    /// <paramref name="to"/>, truncated toward zero.
    /// </summary>
    public static long Count(TemporalUnit unit, long from, ChalkType fromType, long to, ChalkType toType)
    {
        if (unit is TemporalUnit.Month or TemporalUnit.Quarter or TemporalUnit.Year)
        {
            var months = Months(from, fromType, to, toType);
            return unit switch
            {
                TemporalUnit.Quarter => months / 3,
                TemporalUnit.Year => months / 12,
                _ => months,
            };
        }

        var micros = checked(Micros(to, toType) - Micros(from, fromType));
        return unit switch
        {
            TemporalUnit.Microsecond => micros,
            TemporalUnit.Millisecond => micros / 1_000L,
            TemporalUnit.Second => micros / 1_000_000L,
            TemporalUnit.Minute => micros / 60_000_000L,
            TemporalUnit.Hour => micros / 3_600_000_000L,
            TemporalUnit.Day => micros / MicrosPerDay,
            TemporalUnit.Week => micros / (7 * MicrosPerDay),
            _ => throw new UnsupportedFeatureException(
                ChalkErrorCodes.UnsupportedFunction,
                $"TIMESTAMPDIFF({unit}, …)",
                "TIMESTAMPDIFF counts YEAR, QUARTER, MONTH, WEEK, DAY, HOUR, MINUTE, SECOND, "
                + "MILLISECOND or MICROSECOND."),
        };
    }

    /// <summary>Refuses, as the plan compiles, a unit <c>TIMESTAMPDIFF</c> does not count in.</summary>
    public static void Require(TemporalUnit unit)
    {
        if (unit is TemporalUnit.DayOfWeek or TemporalUnit.DayOfYear or TemporalUnit.Epoch)
        {
            _ = Count(unit, 0, ChalkType.Timestamp(), 0, ChalkType.Timestamp());
        }
    }

    /// <summary>One lane of a DATE (four bytes) or a TIMESTAMP (eight) as a long.</summary>
    public static long At(Vector vector, ChalkType type, int row) =>
        ColumnKinds.Of(type) == ColumnKind.Int32 ? Lanes<int>.From(vector)[row] : Lanes<long>.From(vector)[row];
}

/// <summary>
/// <c>a - b</c> between two temporals, an interval (D337, F175): an INTERVAL_DAY in microseconds,
/// or an INTERVAL_YEAR in whole months for <c>(a - b) MONTH</c> or <c>YEAR</c>.
/// </summary>
internal sealed class TemporalDifferenceExpr : VectorExprBase
{
    private readonly IVectorExpr _left;
    private readonly IVectorExpr _right;

    public TemporalDifferenceExpr(ChalkType type, IVectorExpr left, IVectorExpr right)
        : base(type)
    {
        _left = left;
        _right = right;
    }

    public override Vector Evaluate(EvalContext context)
    {
        var left = _left.Evaluate(context);
        var right = _right.Evaluate(context);
        var length = context.Length;
        var nulls = IntersectValidity(length, left, right, context.SelectionMask);
        var valid = Scratch.CurrentValidity(length);
        var months = Type.Kind == TypeKind.IntervalYear;
        var monthResult = months ? Scratch.Values<int>(length) : default;
        var microResult = months ? default : Scratch.Values<long>(length);

        for (var i = 0; i < length; i++)
        {
            var present = valid.IsEmpty || BitUtility.GetBit(valid, i);
            var to = present ? TemporalDifference.At(left, _left.Type, i) : 0;
            var from = present ? TemporalDifference.At(right, _right.Type, i) : 0;
            if (months)
            {
                monthResult[i] = present
                    ? checked((int)TemporalDifference.Months(from, _right.Type, to, _left.Type))
                    : 0;
            }
            else
            {
                microResult[i] = present
                    ? checked(TemporalDifference.Micros(to, _left.Type) - TemporalDifference.Micros(from, _right.Type))
                    : 0;
            }
        }

        return Scratch.Finish(length, nulls);
    }
}

/// <summary>
/// <c>TIMESTAMPDIFF(unit, from, to)</c>, and <c>CAST((to - from) unit AS integer)</c>, which the
/// planner writes the same way (D337, F175): whole units, truncated toward zero.
/// </summary>
internal sealed class TimestampDiffExpr : VectorExprBase
{
    private readonly TemporalUnit _unit;
    private readonly IVectorExpr _from;
    private readonly IVectorExpr _to;

    public TimestampDiffExpr(ChalkType type, TemporalUnit unit, IVectorExpr from, IVectorExpr to)
        : base(type)
    {
        _unit = unit;
        _from = from;
        _to = to;
        TemporalDifference.Require(unit);
    }

    public override Vector Evaluate(EvalContext context)
    {
        var from = _from.Evaluate(context);
        var to = _to.Evaluate(context);
        var length = context.Length;
        var nulls = IntersectValidity(length, from, to, context.SelectionMask);
        var valid = Scratch.CurrentValidity(length);
        var wide = ColumnKinds.Of(Type) == ColumnKind.Int64;
        var wideResult = wide ? Scratch.Values<long>(length) : default;
        var narrowResult = wide ? default : Scratch.Values<int>(length);

        for (var i = 0; i < length; i++)
        {
            var count = valid.IsEmpty || BitUtility.GetBit(valid, i)
                ? TemporalDifference.Count(
                    _unit,
                    TemporalDifference.At(from, _from.Type, i),
                    _from.Type,
                    TemporalDifference.At(to, _to.Type, i),
                    _to.Type)
                : 0;
            if (wide)
            {
                wideResult[i] = count;
            }
            else
            {
                narrowResult[i] = checked((int)count);
            }
        }

        return Scratch.Finish(length, nulls);
    }
}

/// <summary>
/// An interval scaled by a number (D337, design 63 §6): its count of microseconds, or of months,
/// times or divided by the number, rounded half away from zero to a whole count, as a DECIMAL
/// result is. Shared by both engines.
/// </summary>
internal static class IntervalMath
{
    public static long Scale(long count, decimal factor, bool divide)
    {
        if (divide && factor == 0m)
        {
            throw new DivideByZeroException("An interval was divided by zero.");
        }

        var exact = divide ? count / factor : count * factor;
        return checked((long)Math.Round(exact, MidpointRounding.AwayFromZero));
    }

    /// <summary>A number's lane as a <see cref="decimal"/>, whatever numeric kind it is.</summary>
    public static decimal FactorAt(Vector vector, ChalkType type, int row) => ColumnKinds.Of(type) switch
    {
        ColumnKind.Int8 => Lanes<sbyte>.From(vector)[row],
        ColumnKind.Int16 => Lanes<short>.From(vector)[row],
        ColumnKind.Int32 => Lanes<int>.From(vector)[row],
        ColumnKind.Int64 => Lanes<long>.From(vector)[row],
        ColumnKind.Float => (decimal)Lanes<float>.From(vector)[row],
        ColumnKind.Double => (decimal)Lanes<double>.From(vector)[row],
        _ when type.Kind == TypeKind.Decimal => Decimals.Read(RawLanes.From(vector, 16)[row], type.Scale),
        _ => throw new UnsupportedFeatureException(
            ChalkErrorCodes.UnsupportedFunction,
            $"an interval scaled by {type}",
            "An interval is multiplied or divided by a number."),
    };
}

/// <summary><c>n * INTERVAL '1' MINUTE</c>, <c>interval * n</c> and <c>interval / n</c> (D337).</summary>
internal sealed class IntervalScaleExpr : VectorExprBase
{
    private readonly IVectorExpr _interval;
    private readonly IVectorExpr _factor;
    private readonly bool _divide;

    public IntervalScaleExpr(ChalkType type, IVectorExpr interval, IVectorExpr factor, bool divide)
        : base(type)
    {
        _interval = interval;
        _factor = factor;
        _divide = divide;
    }

    public override Vector Evaluate(EvalContext context)
    {
        var interval = _interval.Evaluate(context);
        var factor = _factor.Evaluate(context);
        var length = context.Length;
        var nulls = IntersectValidity(length, interval, factor, context.SelectionMask);
        var valid = Scratch.CurrentValidity(length);
        var months = Type.Kind == TypeKind.IntervalYear;
        var monthResult = months ? Scratch.Values<int>(length) : default;
        var microResult = months ? default : Scratch.Values<long>(length);

        for (var i = 0; i < length; i++)
        {
            if (!valid.IsEmpty && !BitUtility.GetBit(valid, i))
            {
                if (months)
                {
                    monthResult[i] = 0;
                }
                else
                {
                    microResult[i] = 0;
                }

                continue;
            }

            var count = TemporalDifference.At(interval, _interval.Type, i);
            var scaled = IntervalMath.Scale(count, IntervalMath.FactorAt(factor, _factor.Type, i), _divide);
            if (months)
            {
                monthResult[i] = checked((int)scaled);
            }
            else
            {
                microResult[i] = scaled;
            }
        }

        return Scratch.Finish(length, nulls);
    }
}
