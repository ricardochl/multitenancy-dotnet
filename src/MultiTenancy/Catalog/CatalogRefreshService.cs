using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MultiTenancy;

/// <summary>
/// Loads the catalog on startup and then, every N seconds, checks the version. When it changed,
/// reloads and swaps the snapshot. When the source does not answer, keeps the last good snapshot.
/// </summary>
internal sealed class CatalogRefreshService(
    ICatalogSource source,
    CachedTenantCatalog cache,
    IOptions<MultiTenancyOptions> options,
    ILogger<CatalogRefreshService> log) : BackgroundService
{
    public override async Task StartAsync(CancellationToken ct)
    {
        // First load before serving requests.
        await RefreshAsync(ct);
        await base.StartAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.RefreshIntervalSeconds));
        while (await timer.WaitForNextTickAsync(ct))
            await RefreshAsync(ct);
    }

    internal async Task RefreshAsync(CancellationToken ct)
    {
        try
        {
            var version = await source.GetVersionAsync(ct);
            if (version == cache.Version) return;

            cache.Replace(await source.LoadAsync(ct));
            log.LogInformation("Tenant catalog loaded: version {Version}", cache.Version);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (cache.Version == 0)
                log.LogError(ex, "Could not read the tenant catalog: no tenant can get in until it answers");
            else
                log.LogWarning(ex, "Could not read the tenant catalog; keeping version {Version}", cache.Version);
        }
    }
}
