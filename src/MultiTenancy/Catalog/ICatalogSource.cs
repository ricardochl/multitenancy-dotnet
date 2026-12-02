namespace MultiTenancy;

/// <summary>Where the catalog comes from: the catalog database, or configuration.</summary>
public interface ICatalogSource
{
    /// <summary>Cheap call, repeated every few seconds.</summary>
    Task<long> GetVersionAsync(CancellationToken ct);

    /// <summary>Full load. Only called when the version changed.</summary>
    Task<CatalogSnapshot> LoadAsync(CancellationToken ct);
}

public enum CatalogSourceKind
{
    /// <summary>The catalog PostgreSQL database (tiers 1, 2 and 3).</summary>
    Database,
    /// <summary>The application configuration (tier 4, or any deployment without a reachable catalog).</summary>
    Configuration,
}
