using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace MultiTenancy;

/// <summary>
/// Unhealthy while no catalog has been loaded. Use it as the readiness check of the load balancer,
/// so a new instance only receives traffic once it knows its tenants.
/// </summary>
internal sealed class CatalogHealthCheck(ITenantCatalog catalog) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default) =>
        Task.FromResult(catalog.Version > 0
            ? HealthCheckResult.Healthy($"Catalog version {catalog.Version}")
            : HealthCheckResult.Unhealthy("The tenant catalog has not been loaded yet"));
}
