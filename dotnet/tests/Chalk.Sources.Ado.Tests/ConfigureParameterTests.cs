using System.Data;
using System.Data.Common;
using Chalk.Catalog;
using Chalk.Ir;

namespace Chalk.Sources.Ado.Tests;

/// <summary>
/// <see cref="AdoProviderTraits.ConfigureParameter"/>: the host sets a provider's own type on each
/// parameter ChalkQL binds, as ODP.NET needs <c>BinaryDouble</c> to send a <c>double</c> exactly.
/// The fake has no provider type, so a test marks the parameter with a <see cref="DbType"/> no Chalk
/// type maps to, <see cref="DbType.VarNumeric"/>, standing for one.
/// </summary>
public sealed class ConfigureParameterTests
{
    private static readonly IReadOnlyList<ColumnDescriptor> Columns =
    [
        new() { Name = "id", Type = ChalkType.Int64() },
        new() { Name = "v", Type = ChalkType.Int64() },
    ];

    /// <summary>
    /// The host's path: a query sent with a double and a string. The hook runs on both, after ChalkQL
    /// has bound them, and what it sets is what the provider runs the query with.
    /// </summary>
    [Fact]
    public async Task The_hook_sets_the_providers_own_type_on_each_parameter_sent()
    {
        var provider = new FakeProvider { Rows = [[1L, 10L]] };
        var seen = new List<(string Name, object? Value, TypeKind Kind)>();
        var source = Build(provider, new AdoProviderTraits
        {
            ConfigureParameter = (parameter, type) =>
            {
                seen.Add((parameter.ParameterName, parameter.Value, type.Kind));
                if (type.Kind == TypeKind.Fp64)
                {
                    parameter.DbType = DbType.VarNumeric;
                }
            },
        });

        var rows = await PushAsync(
            source,
            Request("SELECT id, v FROM t WHERE x = ? AND s = ?", [0.1 + 0.2, "a"], [ChalkType.Float64(), ChalkType.String()]));

        Assert.Equal(1, rows);
        Assert.Equal([(0.1 + 0.2, TypeKind.Fp64), ("a", TypeKind.String)], seen.Select(s => (s.Value, s.Kind)));
        var bound = Assert.Single(provider.Bound);
        Assert.Equal((0.1 + 0.2, DbType.VarNumeric), (bound[0].Value, bound[0].DbType));
        Assert.Equal(("a", DbType.String), (bound[1].Value, bound[1].DbType));
    }

    /// <summary>
    /// The hook runs last, so on a provider that refused a modern shape it is given the classic
    /// stand-in that was bound, not the value it refused.
    /// </summary>
    [Fact]
    public async Task The_hook_is_given_the_stand_in_a_refusing_provider_was_bound()
    {
        var provider = new FakeProvider { RefusesModernParameters = true, Rows = [[1L, 10L]] };
        object? given = null;
        var source = Build(provider, new AdoProviderTraits { ConfigureParameter = (parameter, _) => given = parameter.Value });

        await PushAsync(source, Request("SELECT id, v FROM t WHERE d = ?", [new DateOnly(2026, 3, 1)], [ChalkType.Date()]));

        Assert.Equal(new DateTime(2026, 3, 1), given);
    }

    /// <summary>A NULL parameter is offered too, with its Chalk type, since a provider types a NULL as well.</summary>
    [Fact]
    public async Task A_null_parameter_is_offered_with_its_type()
    {
        var provider = new FakeProvider { Rows = [[1L, 10L]] };
        var seen = new List<(object? Value, TypeKind Kind)>();
        var source = Build(provider, new AdoProviderTraits
        {
            ConfigureParameter = (parameter, type) => seen.Add((parameter.Value, type.Kind)),
        });

        await PushAsync(source, Request("SELECT id, v FROM t WHERE x = ?", [null], [ChalkType.Float64(nullable: true)]));

        Assert.Equal([(DBNull.Value, TypeKind.Fp64)], seen);
    }

    /// <summary>
    /// A fetch of the host's or a vendor's own binds through the request overload and gets the hook
    /// with it; the four-argument overload, which has no source to read traits from, sets only what
    /// ChalkQL sets.
    /// </summary>
    [Fact]
    public void The_request_overload_runs_the_hook_and_the_four_argument_overload_does_not()
    {
        var calls = 0;
        var traits = new AdoProviderTraits { ConfigureParameter = (_, _) => calls++ };
        using var viaRequest = new FakeProvider().Connect().CreateCommand();
        using var viaFourArguments = new FakeProvider().Connect().CreateCommand();

        AdoParameters.Bind(viaRequest, FetchRequest(traits, [1.5], [ChalkType.Float64()]));
        Assert.Equal(1, calls);

        AdoParameters.Bind(viaFourArguments, ["p0"], [1.5], [ChalkType.Float64()]);
        Assert.Equal(1, calls);
    }

    private static AdoSource Build(FakeProvider provider, AdoProviderTraits traits) =>
        new AdoSourceBuilder("fake", provider.Connect, "main")
            .Dialect(DialectProfiles.Ansi)
            .Provider(traits)
            .AddTable("t", Columns)
            .Build();

    private static RemoteQueryRequest Request(
        string sql, IReadOnlyList<object?> parameters, IReadOnlyList<ChalkType> types) => new()
    {
        QueryText = sql,
        PushedPlan = new Rel(),
        Parameters = parameters,
        ParameterTypes = types,
        OutputSchema = ArrowTypeMapping.ToArrowSchema(Columns),
        BatchSize = 4,
    };

    private static RemoteFetchRequest FetchRequest(
        AdoProviderTraits traits, IReadOnlyList<object?> values, IReadOnlyList<ChalkType> types) => new()
    {
        SourceId = "fake",
        Subject = "t",
        Connection = new FakeProvider().Connect(),
        Sql = "SELECT 1",
        ParameterNames = [.. values.Select((_, i) => "p" + i)],
        Parameters = values,
        ParameterTypes = types,
        OutputSchema = ArrowTypeMapping.ToArrowSchema([]),
        ColumnTypes = [],
        Arena = new ExecutionArena(),
        Stats = new ExecutionStats(),
        BatchSize = 4096,
        Timeout = null,
        Profile = DialectProfiles.Ansi,
        Traits = traits,
    };

    private static async Task<int> PushAsync(AdoSource source, RemoteQueryRequest request)
    {
        using var arena = new ExecutionArena();
        var rows = 0;
        await foreach (var batch in source.ExecuteQueryAsync(
            request, new ScanContext { Stats = new ExecutionStats(), Arena = arena }, TestContext.Current.CancellationToken))
        {
            rows += batch.Length;
            batch.Dispose();
        }

        return rows;
    }
}
