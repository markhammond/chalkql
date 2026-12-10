using Chalk.Client;
using Chalk.Entitlements;

namespace Chalk.Data;

/// <summary>
/// The engine a data source prepares and runs statements through: a plain one, or one an access policy
/// wraps (D213). The entitled engine prepares, so every plan carries its policy and its checks; the
/// engine underneath runs what was prepared, as it does for any host.
/// </summary>
internal abstract class StatementHost
{
    /// <summary>The engine that runs what is prepared.</summary>
    public abstract ChalkEngine Engine { get; }

    /// <summary>True when an access policy wraps the engine.</summary>
    public abstract bool Entitled { get; }

    public abstract ValueTask<PreparedQuery> PrepareAsync(
        string sql, RequestContext? preparedFor, PrepareOptions options, CancellationToken ct);

    public static StatementHost Of(ChalkEngine engine) => new Plain(engine);

    public static StatementHost Of(EntitledEngine engine) => new Wrapped(engine);

    private sealed class Plain(ChalkEngine engine) : StatementHost
    {
        public override ChalkEngine Engine => engine;

        public override bool Entitled => false;

        public override ValueTask<PreparedQuery> PrepareAsync(
            string sql, RequestContext? preparedFor, PrepareOptions options, CancellationToken ct) =>
            engine.PrepareAsync(sql, preparedFor, options, ct);
    }

    private sealed class Wrapped(EntitledEngine entitled) : StatementHost
    {
        public override ChalkEngine Engine => entitled.Engine;

        public override bool Entitled => true;

        public override async ValueTask<PreparedQuery> PrepareAsync(
            string sql, RequestContext? preparedFor, PrepareOptions options, CancellationToken ct) =>
            (await entitled.PrepareAsync(sql, preparedFor, options, ct).ConfigureAwait(false)).Query;
    }
}
