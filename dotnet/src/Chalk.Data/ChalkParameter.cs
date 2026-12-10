using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Chalk.Catalog;

namespace Chalk.Data;

/// <summary>A value a <see cref="ChalkCommand"/> binds to one of its statement's parameters.</summary>
/// <remarks>
/// <para>
/// The value binds exactly, as every ChalkQL parameter does: a value the parameter's type cannot hold
/// is refused with a <see cref="Chalk.Client.ParameterBindingException"/> naming the parameter, never
/// the value. A <see cref="DBNull"/> binds as NULL.
/// </para>
/// <para>
/// A parameter's type comes from the statement, the column it is compared with or the function it is
/// passed to, unless the command declares it. It is declared where the caller states it: by
/// <see cref="ChalkType"/>, or by a <see cref="DbType"/> set explicitly that names one ChalkQL type
/// exactly. <see cref="System.Data.DbType.Decimal"/> names one with its precision and scale set, and
/// <see cref="System.Data.DbType.DateTime"/> names none, since it is what every tool writes for any
/// <see cref="System.DateTime"/>, with or without a time zone.
/// </para>
/// </remarks>
public sealed class ChalkParameter : DbParameter
{
    private string _name = string.Empty;
    private string _sourceColumn = string.Empty;
    private DbType? _dbType;
    private object? _value;

    public ChalkParameter()
    {
    }

    public ChalkParameter(string? parameterName, object? value)
    {
        ParameterName = parameterName;
        _value = value;
    }

    public ChalkParameter(string? parameterName, DbType dbType)
    {
        ParameterName = parameterName;
        DbType = dbType;
    }

    public ChalkParameter(string? parameterName, ChalkType chalkType)
    {
        ParameterName = parameterName;
        ChalkType = chalkType;
    }

    /// <summary>
    /// The type the parameter is declared as: a ChalkQL type, for what <see cref="DbType"/> cannot
    /// say, such as which of the two timestamps, or a <c>DECIMAL</c>'s precision and scale. Null when
    /// it is not declared this way. A parameter bound to a list after <c>IN</c> is declared by its
    /// element type, which holds for every element.
    /// </summary>
    public ChalkType? ChalkType { get; set; }

    /// <summary>
    /// The type set, or, when none was, the one the value suggests. Only a type set explicitly can
    /// declare the parameter's type.
    /// </summary>
    public override DbType DbType
    {
        get => _dbType ?? Infer(_value);
        set => _dbType = value;
    }

    /// <summary>True when <see cref="DbType"/> was set rather than inferred from the value.</summary>
    public bool IsDbTypeSet => _dbType is not null;

    /// <summary>Only <see cref="ParameterDirection.Input"/> runs: a statement returns its rows, nothing else.</summary>
    public override ParameterDirection Direction { get; set; } = ParameterDirection.Input;

    public override bool IsNullable { get; set; }

    [AllowNull]
    public override string ParameterName
    {
        get => _name;
        set => _name = value ?? string.Empty;
    }

    public override int Size { get; set; }

    [AllowNull]
    public override string SourceColumn
    {
        get => _sourceColumn;
        set => _sourceColumn = value ?? string.Empty;
    }

    public override bool SourceColumnNullMapping { get; set; }

    public override DataRowVersion SourceVersion { get; set; } = DataRowVersion.Current;

    public override object? Value
    {
        get => _value;
        set => _value = value;
    }

    public override byte Precision { get; set; }

    public override byte Scale { get; set; }

    public override void ResetDbType() => _dbType = null;

    /// <summary>
    /// The type the parameter is declared as, or null where the statement types it: the
    /// <see cref="ChalkType"/>, else a <see cref="DbType"/> set explicitly that names exactly one
    /// ChalkQL type. Declared nullable, since any parameter may be bound NULL.
    /// </summary>
    internal ChalkType? Declared
    {
        get
        {
            if (ChalkType is { } stated)
            {
                return stated with { Nullable = true };
            }

            return _dbType switch
            {
                System.Data.DbType.Boolean => Catalog.ChalkType.Bool(nullable: true),
                System.Data.DbType.SByte => Catalog.ChalkType.Int8(nullable: true),
                System.Data.DbType.Int16 => Catalog.ChalkType.Int16(nullable: true),
                System.Data.DbType.Int32 => Catalog.ChalkType.Int32(nullable: true),
                System.Data.DbType.Int64 => Catalog.ChalkType.Int64(nullable: true),
                System.Data.DbType.Single => Catalog.ChalkType.Float32(nullable: true),
                System.Data.DbType.Double => Catalog.ChalkType.Float64(nullable: true),
                System.Data.DbType.String
                    or System.Data.DbType.AnsiString
                    or System.Data.DbType.StringFixedLength
                    or System.Data.DbType.AnsiStringFixedLength => Catalog.ChalkType.String(nullable: true),
                System.Data.DbType.Binary => Catalog.ChalkType.Binary(nullable: true),
                System.Data.DbType.Guid => Catalog.ChalkType.Uuid(nullable: true),
                System.Data.DbType.Date => Catalog.ChalkType.Date(nullable: true),
                System.Data.DbType.Time => Catalog.ChalkType.Time(nullable: true),
                System.Data.DbType.DateTime2 => Catalog.ChalkType.Timestamp(nullable: true),
                System.Data.DbType.DateTimeOffset => Catalog.ChalkType.TimestampTz(nullable: true),
                System.Data.DbType.Decimal or System.Data.DbType.VarNumeric when Precision > 0 =>
                    Catalog.ChalkType.Decimal(Precision, Scale, nullable: true),
                _ => null,
            };
        }
    }

    /// <summary>The value as a statement binds it: <see cref="DBNull"/> is NULL.</summary>
    internal object? Bound => _value is DBNull ? null : _value;

    private static DbType Infer(object? value) => value switch
    {
        bool => System.Data.DbType.Boolean,
        sbyte => System.Data.DbType.SByte,
        byte => System.Data.DbType.Byte,
        short => System.Data.DbType.Int16,
        ushort => System.Data.DbType.UInt16,
        int => System.Data.DbType.Int32,
        uint => System.Data.DbType.UInt32,
        long => System.Data.DbType.Int64,
        ulong => System.Data.DbType.UInt64,
        float => System.Data.DbType.Single,
        double => System.Data.DbType.Double,
        decimal => System.Data.DbType.Decimal,
        string or char => System.Data.DbType.String,
        DateTime => System.Data.DbType.DateTime,
        DateTimeOffset => System.Data.DbType.DateTimeOffset,
        DateOnly => System.Data.DbType.Date,
        TimeOnly or TimeSpan => System.Data.DbType.Time,
        Guid => System.Data.DbType.Guid,
        byte[] or ReadOnlyMemory<byte> => System.Data.DbType.Binary,
        _ => System.Data.DbType.Object,
    };
}
