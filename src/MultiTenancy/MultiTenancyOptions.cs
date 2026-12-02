namespace MultiTenancy;

public sealed class MultiTenancyOptions
{
    /// <summary>PostgreSQL application_name, to know which application ran each query.</summary>
    public string ApplicationName { get; set; } = "multitenancy";

    /// <summary>Where the catalog comes from: Database (tiers 1-2), CentralApi (tier 3), Configuration (tier 4).</summary>
    public CatalogSourceKind CatalogSource { get; set; } = CatalogSourceKind.Database;

    /// <summary>Name of the catalog database connection string (ConnectionStrings:&lt;name&gt;).</summary>
    public string CatalogConnectionName { get; set; } = "Catalog";

    /// <summary>
    /// How often the catalog version is checked, from 1 second to 1 day. It is how long a change takes
    /// to arrive; for anything urgent in between, call the sync endpoint (MapCatalogSync).
    /// </summary>
    public int RefreshIntervalSeconds { get; set; } = 10;

    /// <summary>
    /// Sets app.tenant_id on every business database connection so row-level security filters.
    /// Requires PostgreSQL and the sec.current_tenant() function in the database.
    /// </summary>
    public bool ApplyPostgresSession { get; set; } = true;

    public ClaimNames Claims { get; set; } = new();

    /// <summary>
    /// The cell this deployment serves (catalog.cells.cell_id). A tenant whose database lives in another
    /// cell is answered with 421 and the API URL it must use. Empty = serve every tenant in the catalog.
    /// </summary>
    public string? CellId { get; set; }

    /// <summary>Used when <see cref="CatalogSource"/> is CentralApi.</summary>
    public CentralApiOptions CentralApi { get; set; } = new();
}

/// <summary>Names of the token claims that carry the tenant and the user.</summary>
public sealed class ClaimNames
{
    public string TenantId { get; set; } = "tenant_id";
    public string UserId { get; set; } = "sub";
    public string BranchId { get; set; } = "branch_id";
}
