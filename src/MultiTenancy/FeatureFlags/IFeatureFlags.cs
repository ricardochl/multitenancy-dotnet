namespace MultiTenancy;

/// <summary>
/// The only entry point to feature flags. Controllers, services and /me/context only know this
/// interface, so switching provider (database tables, PostHog, anything else) does not touch them.
/// </summary>
public interface IFeatureFlags
{
    /// <summary>Is the flag on for the tenant in context? Without a tenant, false.</summary>
    bool IsEnabled(string key, TenantContext tenant);

    /// <summary>All flags evaluated. This is what the frontend receives in /me/context.</summary>
    IReadOnlyDictionary<string, bool> EvaluateAll(TenantContext tenant);
}

/// <summary>Evaluates in memory with the catalog rules. Never hits the database per request.</summary>
internal sealed class CatalogFeatureFlags(ITenantCatalog catalog) : IFeatureFlags
{
    public bool IsEnabled(string key, TenantContext t) =>
        t.IsResolved && catalog.Flags.Evaluate(key, t.TenantId, t.Tier, t.Plan);

    public IReadOnlyDictionary<string, bool> EvaluateAll(TenantContext t)
    {
        var rules = catalog.Flags; // a single snapshot for the whole dictionary
        return rules.Keys.ToDictionary(
            k => k,
            k => t.IsResolved && rules.Evaluate(k, t.TenantId, t.Tier, t.Plan));
    }
}
