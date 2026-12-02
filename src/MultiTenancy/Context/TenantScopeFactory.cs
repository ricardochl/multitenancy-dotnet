using Microsoft.Extensions.DependencyInjection;

namespace MultiTenancy;

/// <summary>
/// For work outside a request (queues, Task.Run, scheduled jobs). Capture the tenant id in the
/// request and open a new scope with its own TenantContext and its own DbContext.
/// Never reuse the request's DbContext.
/// </summary>
public interface ITenantScopeFactory
{
    /// <summary>Throws when the tenant is not in the catalog or is suspended.</summary>
    AsyncServiceScope Create(long tenantId);
}

internal sealed class TenantScopeFactory(IServiceScopeFactory scopes, ITenantCatalog catalog) : ITenantScopeFactory
{
    public AsyncServiceScope Create(long tenantId)
    {
        var info = catalog.GetTenant(tenantId)
            ?? throw new InvalidOperationException($"Tenant {tenantId} is not in the catalog.");
        if (info.Status == TenantStatus.Suspended)
            throw new InvalidOperationException($"Tenant {tenantId} is suspended.");

        var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Set(info);
        return scope;
    }
}
