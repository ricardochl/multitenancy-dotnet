namespace MultiTenancy;

/// <summary>
/// Wire format of the catalog served by the central endpoint and stored in the local snapshot
/// file of a dedicated deployment. Plain records so it serializes the same way everywhere.
/// </summary>
public sealed record CatalogDocument(
    long Version,
    IReadOnlyList<CatalogDocument.Database> Databases,
    IReadOnlyList<CatalogDocument.Tenant> Tenants,
    IReadOnlyList<CatalogDocument.Flag> FeatureFlags,
    IReadOnlyList<CatalogDocument.Override> Overrides)
{
    public sealed record Database(string DatabaseId, string CellId, string WriteConnectionName, string? ReadConnectionName, string ApiUrl);
    public sealed record Tenant(long TenantId, string Name, int Tier, string Status, string DatabaseId, string Plan);
    public sealed record Flag(string Key, bool DefaultOn, int Percentage, int[] Tiers, string[] Plans, bool KillSwitch);
    public sealed record Override(string Key, long TenantId, bool Enabled);

    /// <summary>
    /// The part of a full catalog that belongs to one cell: its databases, the tenants that live in
    /// them, every flag definition and only the overrides of those tenants. Nothing about other customers.
    /// </summary>
    public static CatalogDocument ForCell(CatalogSnapshot snapshot, string cellId)
    {
        var databases = snapshot.Databases.Values.Where(d => d.CellId == cellId).ToList();
        var databaseIds = databases.Select(d => d.DatabaseId).ToHashSet();
        var tenants = snapshot.Tenants.Values.Where(t => databaseIds.Contains(t.DatabaseId)).ToList();
        var tenantIds = tenants.Select(t => t.TenantId).ToHashSet();

        return new CatalogDocument(
            snapshot.Version,
            databases.Select(d => new Database(d.DatabaseId, d.CellId, d.WriteConnectionName, d.ReadConnectionName, d.ApiUrl)).ToList(),
            tenants.Select(t => new Tenant(t.TenantId, t.Name, (int)t.Tier, StatusText(t.Status), t.DatabaseId, t.Plan)).ToList(),
            snapshot.Flags.Definitions.Select(f => new Flag(f.Key, f.DefaultOn, f.Percentage, f.Tiers.ToArray(), f.Plans.ToArray(), f.KillSwitch)).ToList(),
            snapshot.Flags.Overrides.Where(o => tenantIds.Contains(o.Key.TenantId))
                .Select(o => new Override(o.Key.Key, o.Key.TenantId, o.Value)).ToList());
    }

    public CatalogSnapshot ToSnapshot() => new(
        Version,
        Tenants.ToDictionary(
            t => t.TenantId,
            t => new TenantInfo(t.TenantId, t.Name, (TenantTier)t.Tier, DatabaseCatalogSource.ParseStatus(t.Status), t.DatabaseId, t.Plan)),
        Databases.ToDictionary(
            d => d.DatabaseId,
            d => new DatabaseInfo(d.DatabaseId, d.CellId, d.WriteConnectionName, d.ReadConnectionName, d.ApiUrl)),
        new FeatureFlagRules(
            FeatureFlags.ToDictionary(
                f => f.Key,
                f => new FeatureFlag(f.Key, f.DefaultOn, f.Percentage, f.Tiers.ToHashSet(), f.Plans.ToHashSet(), f.KillSwitch)),
            Overrides.ToDictionary(o => (o.Key, o.TenantId), o => o.Enabled)));

    private static string StatusText(TenantStatus status) => status switch
    {
        TenantStatus.Active => "active",
        TenantStatus.Migrating => "migrating",
        TenantStatus.Suspended => "suspended",
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };
}
