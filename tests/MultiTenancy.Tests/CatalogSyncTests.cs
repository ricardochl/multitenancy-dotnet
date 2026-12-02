using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MultiTenancy.Tests;

public class CatalogSyncTests
{
    private sealed class FakeSource : ICatalogSource
    {
        public long Version { get; set; } = 1;
        public bool Down { get; set; }
        public int Loads { get; private set; }

        public Task<long> GetVersionAsync(CancellationToken ct) =>
            Down ? throw new HttpRequestException("central down") : Task.FromResult(Version);

        public Task<CatalogSnapshot> LoadAsync(CancellationToken ct)
        {
            Loads++;
            return Task.FromResult(CatalogSnapshot.Empty with { Version = Version });
        }
    }

    private static (CatalogRefreshService Sync, CachedTenantCatalog Cache) Create(FakeSource source)
    {
        var cache = new CachedTenantCatalog();
        var sync = new CatalogRefreshService(source, cache,
            Options.Create(new MultiTenancyOptions { RefreshIntervalSeconds = 86_400 }),
            NullLogger<CatalogRefreshService>.Instance);
        return (sync, cache);
    }

    [Fact]
    public async Task Sync_loads_when_the_version_changed()
    {
        var source = new FakeSource();
        var (sync, cache) = Create(source);
        await sync.SyncAsync();

        source.Version = 2;
        var result = await sync.SyncAsync();

        Assert.True(result.Reloaded);
        Assert.Equal(1, result.PreviousVersion);
        Assert.Equal(2, cache.Version);
    }

    [Fact]
    public async Task Sync_does_nothing_when_the_version_is_the_same()
    {
        var source = new FakeSource();
        var (sync, _) = Create(source);
        await sync.SyncAsync();

        var result = await sync.SyncAsync();

        Assert.False(result.Reloaded);
        Assert.Equal(1, source.Loads);
    }

    [Fact]
    public async Task Forced_sync_reloads_even_with_the_same_version()
    {
        var source = new FakeSource();
        var (sync, _) = Create(source);
        await sync.SyncAsync();

        var result = await sync.SyncAsync(force: true);

        Assert.True(result.Reloaded);
        Assert.Equal(2, source.Loads);
    }

    [Fact]
    public async Task Failed_sync_keeps_the_catalog_and_reports_the_error()
    {
        var source = new FakeSource();
        var (sync, cache) = Create(source);
        await sync.SyncAsync();

        source.Down = true;
        var result = await sync.SyncAsync();

        Assert.NotNull(result.Error);
        Assert.Equal(1, cache.Version);
    }
}
