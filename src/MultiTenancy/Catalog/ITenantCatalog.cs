namespace MultiTenancy;

/// <summary>
/// The only entry point to the catalog. Nobody queries the catalog tables directly, so another
/// source (for example, configuration in a customer-hosted deployment) can be swapped in
/// without touching the applications.
/// </summary>
public interface ITenantCatalog
{
    /// <summary>null when the tenant is not in the catalog.</summary>
    TenantInfo? GetTenant(long tenantId);

    /// <summary>null when the database is not in the catalog.</summary>
    DatabaseInfo? GetDatabase(string databaseId);

    FeatureFlagRules Flags { get; }

    /// <summary>Loaded version. 0 = the catalog could not be read yet.</summary>
    long Version { get; }
}

/// <summary>The whole catalog at a point in time. Immutable.</summary>
public sealed record CatalogSnapshot(
    long Version,
    IReadOnlyDictionary<long, TenantInfo> Tenants,
    IReadOnlyDictionary<string, DatabaseInfo> Databases,
    FeatureFlagRules Flags)
{
    public static CatalogSnapshot Empty { get; } = new(
        0,
        new Dictionary<long, TenantInfo>(),
        new Dictionary<string, DatabaseInfo>(),
        FeatureFlagRules.Empty);
}

/// <summary>
/// In-memory catalog. A background service swaps the snapshot when the source changes.
/// While nothing has been loaded the snapshot is empty: no tenant gets in and every flag is off.
/// </summary>
public sealed class CachedTenantCatalog : ITenantCatalog
{
    private volatile CatalogSnapshot _snapshot = CatalogSnapshot.Empty;

    public TenantInfo? GetTenant(long tenantId) => _snapshot.Tenants.GetValueOrDefault(tenantId);
    public DatabaseInfo? GetDatabase(string databaseId) => _snapshot.Databases.GetValueOrDefault(databaseId);
    public FeatureFlagRules Flags => _snapshot.Flags;
    public long Version => _snapshot.Version;

    /// <summary>The whole snapshot currently in memory.</summary>
    public CatalogSnapshot Snapshot => _snapshot;

    internal void Replace(CatalogSnapshot snapshot) => _snapshot = snapshot;
}
