using System.Data.Common;
using Chalk.Catalog;

namespace Chalk.Sources.Ado;

/// <summary>
/// What a host or a vendor package knows about its ADO.NET provider, declared once on
/// <see cref="AdoSourceBuilder.Provider"/> so the reader never has to find it out for itself (D263,
/// ADR 0046).
/// </summary>
/// <remarks>
/// <para>
/// Four traits today: D149's text strategy, D397's classifier for a provider's time limits,
/// whether a provider reports a computed integer as a decimal, and a hook that sets a provider's
/// own type on each parameter.
/// <c>Chalk.Sources.Ado</c> otherwise names
/// no provider (D263): the reader decides the synchronous null check by reflection over the type
/// itself, and decides the text strategy from this declaration when there is one, or measures it
/// once per process per column type when there is not — the same measurement the reader always
/// ran, just now the fallback rather than the only path.
/// </para>
/// <para>
/// Extensible on purpose: a nullable property here says nothing about the others, so a future trait
/// — a batch-size hint, a native-array capability — is another nullable property added the same
/// way, and a host that declared only <see cref="Text"/> keeps compiling and keeps meaning the same
/// thing. Nothing beyond <see cref="Text"/> is declared here yet; ADR 0046 §2 says what else was
/// considered and set aside for a case that asks for it.
/// </para>
/// </remarks>
public sealed class AdoProviderTraits
{
    /// <summary>
    /// How this provider's reader should reach a TEXT value's bytes (D149) — declared instead of
    /// measured. Null (the default) leaves it to <c>AdoBatchReader</c>'s per-process, per-column-type
    /// probe, exactly as an undeclared provider is read today. Never <see cref="TextStrategy.Undecided"/>:
    /// that value means "not declared", which leaving this null already says, and
    /// <see cref="AdoSourceBuilder.Provider"/> refuses it.
    /// </summary>
    public TextStrategy? Text { get; init; }

    /// <summary>
    /// <para>
    /// Whether a provider exception is a time limit the connection or the database enforced: the
    /// provider's own command timeout, or the server's statement limit (D397). The source then reports
    /// it as a <see cref="SourceTimeoutException"/> whose <see cref="SourceTimeoutException.Limit"/> is
    /// <see cref="SourceTimeLimit.Connection"/>, rather than a <see cref="SourceExecutionException"/>.
    /// </para>
    /// <para>
    /// Null, the default, leaves it to what every provider shares: a <see cref="TimeoutException"/>
    /// in the exception's chain (Npgsql's command timeout, for one), and SQLSTATE 57014,
    /// PostgreSQL's cancelled statement, which a cancel the caller or ChalkQL sent does not reach. A
    /// provider whose time limits carry neither says so here, from the code that references it, as an
    /// EF Core provider package does. MySqlConnector's carry only its own error codes,
    /// <c>CommandTimeoutExpired</c> for its command timeout and <c>QueryTimeout</c> (3024) for
    /// <c>max_execution_time</c>:
    /// <c>e =&gt; e is MySqlException { ErrorCode: MySqlErrorCode.CommandTimeoutExpired or MySqlErrorCode.QueryTimeout }</c>.
    /// </para>
    /// </summary>
    public Func<DbException, bool>? IsTimeout { get; init; }

    /// <summary>
    /// <para>
    /// Whether this provider reports an integer as a <c>decimal</c>, so that a column ChalkQL
    /// declares an integer is read from one. ODP.NET does for every Oracle <c>NUMBER</c> that isn't
    /// <c>NUMBER(p, 0)</c> with <c>p</c> under 19: a <c>COUNT</c>, a <c>SUM</c>, a constant, and a
    /// <c>NUMBER(19)</c> column that holds any <c>long</c>.
    /// </para>
    /// <para>
    /// True, each value is converted, checked: a value with a fraction, or one the declared integer
    /// can't hold, fails the scan with a <see cref="SourceContractException"/> naming the column and
    /// the value. Null or false, the default, leaves a decimal in an integer column the contract error
    /// it has always been.
    /// </para>
    /// </summary>
    public bool? WholeDecimalsAsIntegers { get; init; }

    /// <summary>
    /// <para>
    /// Sets what ChalkQL cannot on each parameter it binds: the provider's own type, where the
    /// <see cref="System.Data.DbType"/> its Chalk type names does not keep the value exact. Called
    /// after ChalkQL has bound the parameter's name, value and <see cref="System.Data.DbType"/>, with
    /// the parameter's Chalk type, for every parameter of every query sent; null, the default, sets
    /// nothing.
    /// </para>
    /// <para>
    /// ODP.NET binds a <c>double</c> as an Oracle NUMBER of 15 significant digits, so
    /// <c>0.1 + 0.2</c> reaches Oracle as 0.3; its own <c>BinaryDouble</c> carries the IEEE value:
    /// <c>(p, t) =&gt; { if (t.Kind == TypeKind.Fp64) ((OracleParameter)p).OracleDbType = OracleDbType.BinaryDouble; }</c>.
    /// </para>
    /// </summary>
    public Action<DbParameter, ChalkType>? ConfigureParameter { get; init; }
}
