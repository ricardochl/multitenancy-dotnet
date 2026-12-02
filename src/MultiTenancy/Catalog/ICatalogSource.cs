namespace MultiTenancy;

/// <summary>Where the catalog comes from: the catalog database, or configuration.</summary>
public interface ICatalogSource
{
    /// <summary>Cheap call, repeated every few seconds.</summary>
    Task<long> GetVersionAsync(CancellationToken ct);

    /// <summary>Full load. Only called when the version changed.</summary>
    Task<CatalogSnapshot> LoadAsync(CancellationToken ct);

    /// <summary>
    /// Last resort, used only at startup when the source does not answer and nothing is loaded yet:
    /// the last good copy kept on disk. null = there is none. A running deployment never calls it, so
    /// a forced sync during an outage is reported as an error instead of "reloading" the old copy.
    /// </summary>
    Task<CatalogSnapshot?> LoadLocalCopyAsync(CancellationToken ct) => Task.FromResult<CatalogSnapshot?>(null);
}

public enum CatalogSourceKind
{
    /// <summary>The catalog PostgreSQL database (tiers 1 and 2, in the shared infrastructure).</summary>
    Database,
    /// <summary>The central catalog endpoint, filtered by cell, with a local copy (tier 3).</summary>
    CentralApi,
    /// <summary>The application configuration (tier 4, or any deployment without a reachable catalog).</summary>
    Configuration,
}
