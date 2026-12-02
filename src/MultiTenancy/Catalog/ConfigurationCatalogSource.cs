using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;

namespace MultiTenancy;

/// <summary>
/// Catalog read from configuration (section MultiTenancy:Catalog). Meant for customer-hosted
/// deployments (tier 4), where the customer operates the infrastructure and there is no
/// connection to our catalog database. Changes in configuration (reloadOnChange) are picked up
/// on the next refresh.
/// </summary>
internal sealed class ConfigurationCatalogSource : ICatalogSource
{
    private readonly IConfiguration _section;
    private long _version = 1;

    public ConfigurationCatalogSource(IConfiguration configuration)
    {
        _section = configuration.GetSection("MultiTenancy:Catalog");
        ChangeToken.OnChange(_section.GetReloadToken, () => Interlocked.Increment(ref _version));
    }

    public Task<long> GetVersionAsync(CancellationToken ct) => Task.FromResult(Interlocked.Read(ref _version));

    public Task<CatalogSnapshot> LoadAsync(CancellationToken ct)
    {
        var model = _section.Get<CatalogConfiguration>() ?? new CatalogConfiguration();

        var databases = model.Databases.ToDictionary(
            d => d.DatabaseId,
            d => new DatabaseInfo(d.DatabaseId, "local", d.WriteConnectionName, d.ReadConnectionName, model.ApiUrl));

        var tenants = model.Tenants.ToDictionary(
            t => t.TenantId,
            t => new TenantInfo(t.TenantId, t.Name, t.Tier, t.Status, t.DatabaseId, t.Plan));

        var flags = model.FeatureFlags.ToDictionary(
            f => f.Key,
            f => new FeatureFlag(f.Key, f.DefaultOn, f.Percentage, f.Tiers.ToHashSet(), f.Plans.ToHashSet(), f.KillSwitch));

        var overrides = model.FeatureFlags
            .SelectMany(f => f.Overrides.Select(o => (Key: (f.Key, long.Parse(o.Key)), o.Value)))
            .ToDictionary(x => x.Key, x => x.Value);

        return Task.FromResult(new CatalogSnapshot(
            Interlocked.Read(ref _version), tenants, databases, new FeatureFlagRules(flags, overrides)));
    }

    internal sealed class CatalogConfiguration
    {
        public string ApiUrl { get; set; } = "";
        public List<TenantConfiguration> Tenants { get; set; } = [];
        public List<DatabaseConfiguration> Databases { get; set; } = [];
        public List<FlagConfiguration> FeatureFlags { get; set; } = [];
    }

    internal sealed class TenantConfiguration
    {
        public long TenantId { get; set; }
        public string Name { get; set; } = "";
        public TenantTier Tier { get; set; } = TenantTier.CustomerHosted;
        public TenantStatus Status { get; set; } = TenantStatus.Active;
        public string DatabaseId { get; set; } = "";
        public string Plan { get; set; } = "";
    }

    internal sealed class DatabaseConfiguration
    {
        public string DatabaseId { get; set; } = "";
        public string WriteConnectionName { get; set; } = "";
        public string? ReadConnectionName { get; set; }
    }

    internal sealed class FlagConfiguration
    {
        public string Key { get; set; } = "";
        public bool DefaultOn { get; set; }
        public int Percentage { get; set; }
        public List<int> Tiers { get; set; } = [];
        public List<string> Plans { get; set; } = [];
        public bool KillSwitch { get; set; }
        /// <summary>Tenant id (as text, because configuration keys are strings) → enabled.</summary>
        public Dictionary<string, bool> Overrides { get; set; } = new();
    }
}
