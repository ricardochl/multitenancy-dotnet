using Microsoft.Extensions.Logging;

namespace MultiTenancy;

/// <summary>
/// Last check before a loaded catalog goes live. A tenant that points to a database that is not in the
/// catalog, or (when a range is configured and the catalog is not the central one) whose ID is outside that
/// range, is dropped (and logged):
/// it gets a clean 403 instead of a 500, and one bad row never blocks the rest of the catalog.
/// </summary>
internal static class CatalogValidator
{
    public static CatalogSnapshot Sanitize(CatalogSnapshot snapshot, MultiTenancyOptions options, ILogger log)
    {
        var valid = new Dictionary<long, TenantInfo>(snapshot.Tenants.Count);
        foreach (var (id, tenant) in snapshot.Tenants)
        {
            if (!snapshot.Databases.ContainsKey(tenant.DatabaseId))
            {
                log.LogError("Tenant {TenantId} dropped: database '{DatabaseId}' is not in the catalog", id, tenant.DatabaseId);
                continue;
            }
            if (options.CatalogSource != CatalogSourceKind.CentralApi && options.TenantIdRange is { } range && !range.Contains(id))
            {
                log.LogError("Tenant {TenantId} dropped: outside the tenant ID range of this deployment", id);
                continue;
            }
            valid[id] = tenant;
        }

        return valid.Count == snapshot.Tenants.Count ? snapshot : snapshot with { Tenants = valid };
    }
}
