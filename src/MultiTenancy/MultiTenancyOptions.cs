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

    /// <summary>
    /// Longest lifetime (exp - iat) accepted for a user token, in minutes. 0 = no limit.
    /// A JWT cannot be revoked, so the shorter it lives, the sooner a suspension reaches every token.
    /// Recommended once the login issues short tokens with refresh: 60 or less.
    /// </summary>
    public int MaxTokenLifetimeMinutes { get; set; }

    /// <summary>
    /// OPTIONAL, for blocks of IDs that were reserved by hand (catalog.tenant_id_ranges). A tenant outside
    /// the range is dropped from the catalog (and logged). It is NOT applied when the catalog comes from
    /// CentralApi: the central catalog already decides which tenants belong to the cell, and an organization
    /// that moved in keeps its ID. New IDs come from <see cref="ITenantIdAllocator"/>, not from a range.
    /// Both null = no restriction.
    /// </summary>
    public TenantIdRange? TenantIdRange { get; set; }

    /// <summary>How new organizations get their ID. See <see cref="ITenantIdAllocator"/>.</summary>
    public IdAllocatorOptions IdAllocator { get; set; } = new();

    /// <summary>Scopes and claim names that protect the catalog endpoints.</summary>
    public EndpointSecurityOptions Endpoints { get; set; } = new();
}

/// <summary>Inclusive range of tenant IDs. Either end may be null (open).</summary>
public sealed class TenantIdRange
{
    public long? From { get; set; }
    public long? To { get; set; }

    internal bool Contains(long tenantId) =>
        (From is null || tenantId >= From) && (To is null || tenantId <= To);
}

/// <summary>
/// How <c>MapCatalogEndpoint</c> and <c>MapCatalogSync</c> decide who may call them.
/// A deployment credential has the cell claim and the read scope and NO tenant claim;
/// an operator has the sync scope and NO tenant claim. A user token can never be either.
/// </summary>
public sealed class EndpointSecurityOptions
{
    /// <summary>Claim that names the cell a deployment credential belongs to.</summary>
    public string CellClaim { get; set; } = "cell_id";

    /// <summary>Claim with the scopes, space separated (OAuth "scope") or one claim per scope.</summary>
    public string ScopeClaim { get; set; } = "scope";

    /// <summary>Scope required to download the catalog of a cell.</summary>
    public string CatalogReadScope { get; set; } = "catalog:read";

    /// <summary>Scope required to force a sync.</summary>
    public string CatalogSyncScope { get; set; } = "catalog:sync";

    /// <summary>Scope required to lease tenant IDs (POST /catalog/tenant-ids).</summary>
    public string CatalogAllocateScope { get; set; } = "catalog:allocate";
}

/// <summary>Names of the token claims that carry the tenant and the user.</summary>
public sealed class ClaimNames
{
    public string TenantId { get; set; } = "tenant_id";
    public string UserId { get; set; } = "sub";
    public string BranchId { get; set; } = "branch_id";
}
