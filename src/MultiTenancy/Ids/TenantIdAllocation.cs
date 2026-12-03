using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace MultiTenancy;

/// <summary>
/// Gives the ID of a NEW organization. Creating an organization must call this and insert the ID it returns:
/// never let the database generate it. Every ID comes from one sequence in the central catalog, so two
/// organizations never share one, at any tier, and an organization keeps its ID when it moves to another cell.
/// </summary>
public interface ITenantIdAllocator
{
    Task<long> NextAsync(CancellationToken ct = default);
}

/// <summary>Where this deployment gets the IDs of new organizations.</summary>
public enum IdAllocationMode
{
    /// <summary>Tiers 1 and 2: the central catalog database (the sequence is local to this deployment).</summary>
    CatalogSequence,

    /// <summary>Tier 3: one ID per call from the central API (POST /catalog/tenant-ids).</summary>
    CentralApi,

    /// <summary>Tier 4: a pack of IDs leased in advance and stored in the business database. No call per sign-up.</summary>
    LocalPool,
}

public sealed class IdAllocatorOptions
{
    public IdAllocationMode Mode { get; set; } = IdAllocationMode.CatalogSequence;

    /// <summary>CatalogSequence: connection string (ConnectionStrings:&lt;name&gt;) with the catalog_allocator role.</summary>
    public string CatalogAllocatorConnectionName { get; set; } = "CatalogAllocator";

    /// <summary>LocalPool: connection string of the business database that holds the pool (sec.tenant_id_pool).</summary>
    public string PoolConnectionName { get; set; } = "BusinessPool";

    /// <summary>LocalPool: how many IDs to ask for on each refill.</summary>
    public int LeaseSize { get; set; } = 1000;

    /// <summary>LocalPool: ask for a new lease when the free IDs fall below this percentage of <see cref="LeaseSize"/>.</summary>
    public int LowStockPercent { get; set; } = 20;

    /// <summary>LocalPool: how often the stock is checked, in minutes.</summary>
    public int RefillIntervalMinutes { get; set; } = 30;

    /// <summary>Largest lease the central endpoint hands out in one call.</summary>
    public int MaxLeaseSize { get; set; } = 10_000;
}

/// <summary>The pool of a customer-hosted deployment has no free IDs. Only creating organizations stops.</summary>
public sealed class TenantIdPoolExhaustedException(Exception? inner = null)
    : InvalidOperationException("There are no tenant IDs left in the pool. Ask Yalo for a new lease.", inner);

internal static class IdPoolRules
{
    /// <summary>Free IDs below which the pool is "low".</summary>
    public static int LowStockThreshold(IdAllocatorOptions o) =>
        Math.Max(1, (int)Math.Ceiling(o.LeaseSize * Math.Clamp(o.LowStockPercent, 0, 100) / 100.0));

    public static bool NeedsRefill(int remaining, IdAllocatorOptions o) => remaining < LowStockThreshold(o);
}

/// <summary>Wire format of the lease endpoint.</summary>
public sealed record LeaseResponse(IReadOnlyList<long> Ids);

/// <summary>Tiers 1 and 2: calls catalog.next_tenant_id() with the catalog_allocator role.</summary>
internal sealed class CatalogSequenceTenantIdAllocator(NpgsqlDataSource catalog) : ITenantIdAllocator
{
    public async Task<long> NextAsync(CancellationToken ct = default)
    {
        await using var cmd = catalog.CreateCommand("select catalog.next_tenant_id()");
        return (long)(await cmd.ExecuteScalarAsync(ct))!;
    }
}

/// <summary>Issues leases from the central catalog: used by the central lease endpoint.</summary>
internal interface ILeaseIssuer
{
    Task<IReadOnlyList<long>> LeaseAsync(string cellId, int count, CancellationToken ct);
}

internal sealed class CatalogLeaseIssuer(NpgsqlDataSource catalog) : ILeaseIssuer
{
    public async Task<IReadOnlyList<long>> LeaseAsync(string cellId, int count, CancellationToken ct)
    {
        await using var cmd = catalog.CreateCommand("select catalog.lease_tenant_ids(@cell, @count)");
        cmd.Parameters.AddWithValue("cell", cellId);
        cmd.Parameters.AddWithValue("count", count);
        var ids = new List<long>(count);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) ids.Add(r.GetInt64(0));
        return ids;
    }
}

/// <summary>Tier 3: asks the central API for one ID (a lease of one) every time an organization is created.</summary>
internal sealed class CentralApiTenantIdAllocator(HttpClient http, CentralApiOptions central) : ITenantIdAllocator
{
    public async Task<long> NextAsync(CancellationToken ct = default)
    {
        var ids = await CentralLease.RequestAsync(http, central, 1, ct);
        return ids[0];
    }
}

internal static class CentralLease
{
    public static async Task<IReadOnlyList<long>> RequestAsync(HttpClient http, CentralApiOptions central, int count, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{central.Url.TrimEnd('/')}/tenant-ids?count={count}");
        if (!string.IsNullOrEmpty(central.AccessToken))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", central.AccessToken);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<LeaseResponse>(CentralApiCatalogSource.Json, ct);
        if (body is null || body.Ids.Count != count)
            throw new InvalidDataException($"The central API returned {body?.Ids.Count ?? 0} IDs; {count} were asked.");
        return body.Ids;
    }
}

/// <summary>Tier 4: takes the next ID of the pool in the business database (sec.take_tenant_id()).</summary>
internal sealed class LocalPoolTenantIdAllocator(NpgsqlDataSource pool) : ITenantIdAllocator
{
    private const string PoolEmptySqlState = "YT001";

    public async Task<long> NextAsync(CancellationToken ct = default)
    {
        try
        {
            await using var cmd = pool.CreateCommand("select sec.take_tenant_id()");
            return (long)(await cmd.ExecuteScalarAsync(ct))!;
        }
        catch (PostgresException ex) when (ex.SqlState == PoolEmptySqlState)
        {
            throw new TenantIdPoolExhaustedException(ex);
        }
    }
}

/// <summary>
/// Tier 4: keeps the pool stocked. When the free IDs fall below the threshold it asks the central API for a
/// new lease and stores it. If the central API cannot be reached it only logs: the deployment keeps working
/// with what is left, and the health check warns before the pool runs out.
/// </summary>
internal sealed class TenantIdPoolRefillService(
    NpgsqlDataSource pool,
    HttpClient http,
    IOptions<MultiTenancyOptions> options,
    ILogger<TenantIdPoolRefillService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var idOptions = options.Value.IdAllocator;
        var interval = TimeSpan.FromMinutes(Math.Max(1, idOptions.RefillIntervalMinutes));
        using var timer = new PeriodicTimer(interval);
        do
        {
            try { await RefillIfNeededAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { log.LogError(ex, "The tenant ID pool could not be refilled"); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task RefillIfNeededAsync(CancellationToken ct)
    {
        var o = options.Value;
        var remaining = await PoolStock.RemainingAsync(pool, ct);
        if (!IdPoolRules.NeedsRefill(remaining, o.IdAllocator)) return;

        var ids = await CentralLease.RequestAsync(http, o.CentralApi, o.IdAllocator.LeaseSize, ct);
        await using var cmd = pool.CreateCommand("select sec.add_tenant_ids(@ids)");
        cmd.Parameters.AddWithValue("ids", ids.ToArray());
        var added = (int)(await cmd.ExecuteScalarAsync(ct))!;
        log.LogInformation("Tenant ID pool refilled: {Added} new IDs (there were {Remaining} left)", added, remaining);
    }
}

internal static class PoolStock
{
    public static async Task<int> RemainingAsync(NpgsqlDataSource pool, CancellationToken ct)
    {
        await using var cmd = pool.CreateCommand("select sec.tenant_id_pool_remaining()");
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }
}

/// <summary>
/// Degraded when the pool is low or empty. It is NOT tagged "ready" on purpose: an empty pool only stops
/// creating organizations, so it must not take the instance out of rotation. Map it where you want to watch it.
/// </summary>
internal sealed class TenantIdPoolHealthCheck(NpgsqlDataSource pool, IOptions<MultiTenancyOptions> options) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            var o = options.Value.IdAllocator;
            var remaining = await PoolStock.RemainingAsync(pool, ct);
            var data = new Dictionary<string, object> { ["remaining"] = remaining };
            if (remaining == 0)
                return HealthCheckResult.Degraded("The tenant ID pool is empty: new organizations cannot be created.", data: data);
            return IdPoolRules.NeedsRefill(remaining, o)
                ? HealthCheckResult.Degraded($"The tenant ID pool is low: {remaining} IDs left.", data: data)
                : HealthCheckResult.Healthy($"{remaining} IDs left.", data);
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("The tenant ID pool could not be read.", ex);
        }
    }
}
