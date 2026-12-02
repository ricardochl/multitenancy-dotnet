using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MultiTenancy;

/// <summary>Syncs the tenant catalog on demand, without waiting for the next scheduled refresh.</summary>
public interface ICatalogSync
{
    /// <summary>
    /// Checks the source now and reloads when the version changed. With <paramref name="force"/>,
    /// reloads even when the version is the same (for example, to rewrite a damaged local copy).
    /// </summary>
    Task<CatalogSyncResult> SyncAsync(bool force = false, CancellationToken ct = default);
}

public sealed record CatalogSyncResult(long PreviousVersion, long Version, bool Reloaded, string? Error);

/// <summary>
/// Loads the catalog on startup and then, every RefreshIntervalSeconds, checks the version. When it
/// changed, reloads and swaps the snapshot. When the source does not answer, keeps the last good
/// snapshot. <see cref="ICatalogSync"/> runs the same check on demand.
/// </summary>
internal sealed class CatalogRefreshService(
    ICatalogSource source,
    CachedTenantCatalog cache,
    IOptions<MultiTenancyOptions> options,
    ILogger<CatalogRefreshService> log) : BackgroundService, ICatalogSync
{
    // The scheduled refresh and an on-demand sync never run at the same time.
    private readonly SemaphoreSlim _gate = new(1, 1);

    public override async Task StartAsync(CancellationToken ct)
    {
        // First load before serving requests.
        await SyncAsync(force: false, ct);
        await base.StartAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.RefreshIntervalSeconds));
        while (await timer.WaitForNextTickAsync(ct))
            await SyncAsync(force: false, ct);
    }

    public async Task<CatalogSyncResult> SyncAsync(bool force = false, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        var previous = cache.Version;
        try
        {
            var version = await source.GetVersionAsync(ct);
            if (version == previous && !force)
                return new CatalogSyncResult(previous, previous, Reloaded: false, Error: null);

            cache.Replace(CatalogValidator.Sanitize(await source.LoadAsync(ct), options.Value, log));
            log.LogInformation("Tenant catalog loaded: version {Version}", cache.Version);
            return new CatalogSyncResult(previous, cache.Version, Reloaded: true, Error: null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Startup with the source down: run on the local copy, if the source keeps one.
            if (previous == 0 && await TryLocalCopyAsync(ex, ct) is { } fromCopy)
                return fromCopy;

            if (previous == 0)
                log.LogError(ex, "Could not read the tenant catalog: no tenant can get in until it answers");
            else
                log.LogWarning(ex, "Could not read the tenant catalog; keeping version {Version}", previous);
            return new CatalogSyncResult(previous, previous, Reloaded: false, Error: ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    // Only reached while nothing is loaded. The result still carries an error, so a caller of the sync
    // endpoint knows the deployment is on a copy and the source did not answer.
    private async Task<CatalogSyncResult?> TryLocalCopyAsync(Exception sourceError, CancellationToken ct)
    {
        try
        {
            var copy = await source.LoadLocalCopyAsync(ct);
            if (copy is null) return null;

            cache.Replace(CatalogValidator.Sanitize(copy, options.Value, log));
            log.LogWarning(sourceError, "Catalog source unreachable; running on the local copy (version {Version})", cache.Version);
            return new CatalogSyncResult(0, cache.Version, Reloaded: true,
                Error: $"Source unreachable, running on the local copy of version {cache.Version}: {sourceError.Message}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "The local catalog copy could not be used");
            return null;
        }
    }
}
