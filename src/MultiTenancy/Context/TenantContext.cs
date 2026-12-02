namespace MultiTenancy;

/// <summary>Where a tenant runs and who operates it.</summary>
public enum TenantTier
{
    /// <summary>Everything shared; row-level security keeps tenants apart.</summary>
    Shared = 1,
    /// <summary>Shared infrastructure, dedicated business database.</summary>
    DedicatedDatabase = 2,
    /// <summary>Dedicated infrastructure operated by us.</summary>
    DedicatedInfrastructure = 3,
    /// <summary>Dedicated infrastructure operated by the customer.</summary>
    CustomerHosted = 4,
}

public enum TenantStatus { Active, Migrating, Suspended }

/// <summary>A row of catalog.tenants.</summary>
public sealed record TenantInfo(
    long TenantId,
    string Name,
    TenantTier Tier,
    TenantStatus Status,
    string DatabaseId,
    string Plan);

/// <summary>A row of catalog.databases, with the API URL of its cell.</summary>
public sealed record DatabaseInfo(
    string DatabaseId,
    string CellId,
    string WriteConnectionName,
    string? ReadConnectionName,
    string ApiUrl);

/// <summary>
/// The tenant of the current request. One per request (scoped). Filled by the tenant
/// middleware from the token and the catalog, or by <see cref="ITenantScopeFactory"/> in a
/// background job. Never filled from the body, the URL or a header.
/// </summary>
public sealed class TenantContext
{
    /// <summary>false on anonymous routes or outside a request.</summary>
    public bool IsResolved { get; private set; }

    public long TenantId { get; private set; }
    public string Name { get; private set; } = "";
    public TenantTier Tier { get; private set; }
    public TenantStatus Status { get; private set; }
    public string Plan { get; private set; } = "";

    /// <summary>The tenant's business database (catalog.tenants.database_id).</summary>
    public string DatabaseId { get; private set; } = "";

    public string? UserId { get; private set; }
    public long? BranchId { get; private set; }

    internal void Set(TenantInfo info, string? userId = null, long? branchId = null)
    {
        if (IsResolved)
            throw new InvalidOperationException("The tenant context was already set in this scope.");

        TenantId = info.TenantId;
        Name = info.Name;
        Tier = info.Tier;
        Status = info.Status;
        Plan = info.Plan;
        DatabaseId = info.DatabaseId;
        UserId = userId;
        BranchId = branchId;
        IsResolved = true;
    }

    /// <summary>Throws when there is no tenant. Use it in code that must never run without one.</summary>
    public long RequireTenantId() =>
        IsResolved ? TenantId : throw new InvalidOperationException("There is no tenant in the current context.");
}
