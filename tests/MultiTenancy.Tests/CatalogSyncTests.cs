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
        public CatalogSnapshot? LocalCopy { get; set; }
        public CatalogSnapshot? Next { get; set; }

        public Task<long> GetVersionAsync(CancellationToken ct) =>
            Down ? throw new HttpRequestException("central down") : Task.FromResult(Version);

        public Task<CatalogSnapshot> LoadAsync(CancellationToken ct)
        {
            Loads++;
            return Task.FromResult(Next ?? (CatalogSnapshot.Empty with { Version = Version }));
        }

        public Task<CatalogSnapshot?> LoadLocalCopyAsync(CancellationToken ct) => Task.FromResult(LocalCopy);
    }

    private static (CatalogRefreshService Sync, CachedTenantCatalog Cache) Create(FakeSource source, MultiTenancyOptions? options = null)
    {
        var cache = new CachedTenantCatalog();
        var sync = new CatalogRefreshService(source, cache,
            Options.Create(options ?? new MultiTenancyOptions { RefreshIntervalSeconds = 86_400 }),
            NullLogger<CatalogRefreshService>.Instance);
        return (sync, cache);
    }

    private static CatalogSnapshot WithTenants(long version, params TenantInfo[] tenants) => new(
        version,
        tenants.ToDictionary(t => t.TenantId),
        new Dictionary<string, DatabaseInfo> { ["shared"] = new("shared", "central", "BusinessShared", null, "https://api.example") },
        FeatureFlagRules.Empty);

    private static TenantInfo Tenant(long id, string database = "shared") =>
        new(id, $"Tenant {id}", TenantTier.Shared, TenantStatus.Active, database, "pro");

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

    [Fact]
    public async Task At_startup_with_the_source_down_it_runs_on_the_local_copy_and_says_so()
    {
        var source = new FakeSource { Down = true, LocalCopy = WithTenants(5, Tenant(1)) };
        var (sync, cache) = Create(source);

        var result = await sync.SyncAsync();

        Assert.Equal(5, cache.Version);
        Assert.NotNull(cache.GetTenant(1));
        Assert.NotNull(result.Error);   // the caller still learns the source did not answer
    }

    [Fact]
    public async Task A_forced_sync_during_an_outage_is_an_error_not_a_reload_of_the_old_copy()
    {
        var source = new FakeSource { LocalCopy = WithTenants(1, Tenant(1)) };
        var (sync, _) = Create(source);
        await sync.SyncAsync();             // running normally

        source.Down = true;
        var result = await sync.SyncAsync(force: true);

        Assert.False(result.Reloaded);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task A_tenant_that_points_to_a_missing_database_is_dropped_and_the_rest_load()
    {
        var source = new FakeSource { Next = WithTenants(1, Tenant(1), Tenant(2, database: "ghost")) };
        var (sync, cache) = Create(source);

        await sync.SyncAsync();

        Assert.NotNull(cache.GetTenant(1));
        Assert.Null(cache.GetTenant(2));
    }

    [Fact]
    public async Task Tenants_outside_the_allowed_id_range_are_dropped()
    {
        var source = new FakeSource { Next = WithTenants(1, Tenant(8001), Tenant(5617)) };
        var options = new MultiTenancyOptions
        {
            RefreshIntervalSeconds = 86_400,
            TenantIdRange = new TenantIdRange { From = 8000, To = 8999 },
        };
        var (sync, cache) = Create(source, options);

        await sync.SyncAsync();

        Assert.NotNull(cache.GetTenant(8001));
        Assert.Null(cache.GetTenant(5617));
    }

    [Fact]
    public async Task The_id_range_is_not_applied_to_a_central_catalog_so_a_tenant_that_moved_in_keeps_its_id()
    {
        var source = new FakeSource { Next = WithTenants(1, Tenant(8001), Tenant(5617)) };
        var options = new MultiTenancyOptions
        {
            RefreshIntervalSeconds = 86_400,
            CatalogSource = CatalogSourceKind.CentralApi,
            TenantIdRange = new TenantIdRange { From = 8000, To = 8999 },
        };
        var (sync, cache) = Create(source, options);

        await sync.SyncAsync();

        Assert.NotNull(cache.GetTenant(8001));
        Assert.NotNull(cache.GetTenant(5617));
    }
}
