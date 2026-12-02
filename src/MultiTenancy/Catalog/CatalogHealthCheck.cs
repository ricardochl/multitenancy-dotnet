using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace MultiTenancy;

/// <summary>
/// Unhealthy while no catalog has been loaded. Tagged "ready": it belongs to READINESS only
/// (<c>MapTenantHealthChecks</c> serves it at /health/ready). Never use it as a liveness probe: a catalog
/// outage would make the orchestrator kill and restart every instance that has no copy to start from.
/// </summary>
internal sealed class CatalogHealthCheck(ITenantCatalog catalog) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default) =>
        Task.FromResult(catalog.Version > 0
            ? HealthCheckResult.Healthy($"Catalog version {catalog.Version}")
            : HealthCheckResult.Unhealthy("The tenant catalog has not been loaded yet"));
}
