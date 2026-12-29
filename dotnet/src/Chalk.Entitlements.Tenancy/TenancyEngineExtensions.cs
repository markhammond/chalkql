using Chalk.Catalog;
using Chalk.Client;
using Chalk.Sources;

namespace Chalk.Entitlements.Tenancy;

/// <summary>Changing the tenancy policy an engine runs under while it runs.</summary>
public static class TenancyEngineExtensions
{
    /// <summary>
    /// Puts <paramref name="engine"/> under another compiled policy, in one refresh: roles with other rules, tables
    /// with other restrictions, columns with other disclosures. Returns the new epoch.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Compile the new policy against <see cref="ChalkEngine.Catalog"/>, change to it, and bind each principal
    /// with it from then on. In between, the engine applies the new policy to the values the old binding gives,
    /// and refuses a statement whose policy reads a name it does not give. See
    /// <see cref="RefreshBuilder.Entitle"/> for what happens to statements, executions and views.
    /// </para>
    /// <para>
    /// A table the new policy leaves <see cref="Table.Unrestricted"/> is open to every caller. One it does not
    /// mention at all, while the engine has it under a policy, refuses the change and names it: what is left out
    /// by mistake is not opened. Tables of a schema the policy was not compiled against are left alone.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">The policy does not mention a table that is under one. Nothing changes.</exception>
    public static ValueTask<long> ChangePolicyAsync(
        this ChalkEngine engine, TenancyEntitlements entitlements, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(entitlements);
        var spoken = entitlements.Schemas.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var declared = entitlements.Policy.Tables
            .Select(t => TenancyCompiler.Qualified(t.Schema, t.Name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var policies = new List<(IRefreshTarget Table, TableEntitlementDescriptor Policy)>();
        var missing = new List<string>();
        foreach (var schema in engine.Catalog.Schemas.Where(s => spoken.Contains(s.Name)))
        {
            foreach (var table in schema.Tables)
            {
                var name = TenancyCompiler.Qualified(schema.Name, table.Name);
                if (entitlements.For(schema.Name, table.Name) is { } policy)
                {
                    policies.Add((RefreshTarget.Table(schema.Name, table.Name), policy));
                }
                else if (table.Entitlement is not null && !declared.Contains(name))
                {
                    missing.Add($"'{name}'");
                }
                else if (table.Entitlement is not null)
                {
                    policies.Add((RefreshTarget.Table(schema.Name, table.Name), new TableEntitlementDescriptor()));
                }
            }
        }

        if (missing.Count > 0)
        {
            throw new ArgumentException(
                $"the policy does not mention {string.Join(", ", missing)}, which the engine has under a policy now. "
                + "Declare each one: with its restrictions, or Unrestricted() to open it to every caller.",
                nameof(entitlements));
        }

        return engine.RefreshAsync(refresh =>
        {
            foreach (var (table, policy) in policies)
            {
                refresh.Entitle(table, policy);
            }
        }, ct);
    }
}
