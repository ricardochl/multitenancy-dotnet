using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace MultiTenancy.Tests;

public class CentralCatalogTests : IDisposable
{
    private readonly string _snapshotPath = Path.Combine(Path.GetTempPath(), $"catalog-{Guid.NewGuid():N}.json");

    public void Dispose()
    {
        if (File.Exists(_snapshotPath)) File.Delete(_snapshotPath);
    }

    // Central catalog with two cells: the shared one and a dedicated one ("bodega").
    private static CatalogSnapshot CentralSnapshot() => new(
        7,
        new Dictionary<long, TenantInfo>
        {
            [5617] = new(5617, "Shared tenant", TenantTier.Shared, TenantStatus.Active, "shared", "pro"),
            [6001] = new(6001, "Bodega Centro", TenantTier.DedicatedInfrastructure, TenantStatus.Active, "bodega_main", "pro"),
            [6002] = new(6002, "Bodega Norte", TenantTier.DedicatedInfrastructure, TenantStatus.Suspended, "bodega_main", "basic"),
        },
        new Dictionary<string, DatabaseInfo>
        {
            ["shared"] = new("shared", "central", "BusinessShared", null, "https://api.central.example"),
            ["bodega_main"] = new("bodega_main", "bodega", "Business", "BusinessReplica", "https://api.bodega.example"),
        },
        new FeatureFlagRules(
            new Dictionary<string, FeatureFlag>
            {
                ["new_cash_close"] = new("new_cash_close", false, 10, new HashSet<int> { 3 }, new HashSet<string>(), false),
            },
            new Dictionary<(string, long), bool>
            {
                [("new_cash_close", 5617)] = true,
                [("new_cash_close", 6002)] = false,
            }));

    [Fact]
    public void A_cell_only_gets_its_own_databases_tenants_and_overrides()
    {
        var document = CatalogDocument.ForCell(CentralSnapshot(), "bodega");

        Assert.Equal(7, document.Version);
        Assert.Equal(new[] { "bodega_main" }, document.Databases.Select(d => d.DatabaseId));
        Assert.Equal(new[] { 6001L, 6002L }, document.Tenants.Select(t => t.TenantId).Order());
        Assert.Equal(new[] { 6002L }, document.Overrides.Select(o => o.TenantId)); // not the override of 5617
        Assert.Single(document.FeatureFlags);
    }

    [Fact]
    public void Document_round_trips_through_json()
    {
        var document = CatalogDocument.ForCell(CentralSnapshot(), "bodega");
        var json = JsonSerializer.Serialize(document, CentralApiCatalogSource.Json);
        var snapshot = JsonSerializer.Deserialize<CatalogDocument>(json, CentralApiCatalogSource.Json)!.ToSnapshot();

        Assert.Equal(TenantStatus.Suspended, snapshot.Tenants[6002].Status);
        Assert.Equal(TenantTier.DedicatedInfrastructure, snapshot.Tenants[6001].Tier);
        Assert.Equal("BusinessReplica", snapshot.Databases["bodega_main"].ReadConnectionName);
        Assert.True(snapshot.Flags.Evaluate("new_cash_close", 6001, TenantTier.DedicatedInfrastructure, "pro"));  // by tier
        Assert.False(snapshot.Flags.Evaluate("new_cash_close", 6002, TenantTier.DedicatedInfrastructure, "basic")); // override
    }

    [Fact]
    public async Task Downloads_its_cell_and_writes_the_local_copy()
    {
        var source = Source(new CentralStub(CentralSnapshot(), "bodega"));

        Assert.Equal(7, await source.GetVersionAsync(CancellationToken.None));
        var snapshot = await source.LoadAsync(CancellationToken.None);

        Assert.Equal(2, snapshot.Tenants.Count);
        Assert.True(File.Exists(_snapshotPath));
    }

    [Fact]
    public async Task The_local_copy_is_there_for_a_startup_while_the_central_catalog_is_down()
    {
        // First run: central up, the copy gets written.
        var up = Source(new CentralStub(CentralSnapshot(), "bodega"));
        await up.GetVersionAsync(CancellationToken.None);
        await up.LoadAsync(CancellationToken.None);

        // Restart with the central catalog down: the source itself still fails; the copy is a separate call.
        var down = Source(new CentralStub(null, "bodega"));
        await Assert.ThrowsAnyAsync<Exception>(() => down.GetVersionAsync(CancellationToken.None));

        var snapshot = await down.LoadLocalCopyAsync(CancellationToken.None);
        Assert.NotNull(snapshot);
        Assert.Equal(7, snapshot!.Version);
        Assert.Equal(2, snapshot.Tenants.Count);
    }

    [Fact]
    public async Task Without_a_local_copy_there_is_nothing_to_fall_back_to()
    {
        var down = Source(new CentralStub(null, "bodega"));
        await Assert.ThrowsAnyAsync<Exception>(() => down.GetVersionAsync(CancellationToken.None));
        Assert.Null(await down.LoadLocalCopyAsync(CancellationToken.None));
    }

    [Fact]
    public void A_flag_that_is_off_for_every_tenant_of_the_cell_is_not_sent()
    {
        var snapshot = CentralSnapshot() with
        {
            Flags = new FeatureFlagRules(
                new Dictionary<string, FeatureFlag>
                {
                    ["new_cash_close"] = new("new_cash_close", false, 0, new HashSet<int> { 3 }, new HashSet<string>(), false),
                    // not yet released: nobody has it, and the dedicated customer must not even learn its name
                    ["secret_module"] = new("secret_module", false, 0, new HashSet<int>(), new HashSet<string>(), false),
                    // released to the shared tier only
                    ["shared_only"] = new("shared_only", false, 0, new HashSet<int> { 1 }, new HashSet<string>(), false),
                    // would apply to the cell, but it is killed
                    ["killed"] = new("killed", true, 0, new HashSet<int>(), new HashSet<string>(), true),
                },
                new Dictionary<(string, long), bool>
                {
                    [("secret_module", 5617)] = true,   // an override of a tenant of ANOTHER cell
                }),
        };

        var document = CatalogDocument.ForCell(snapshot, "bodega");

        Assert.Equal(new[] { "new_cash_close" }, document.FeatureFlags.Select(f => f.Key));
        Assert.Empty(document.Overrides);
    }

    [Fact]
    public void The_cell_still_evaluates_the_same_after_the_filter()
    {
        var full = CentralSnapshot();
        var cell = CatalogDocument.ForCell(full, "bodega").ToSnapshot();

        foreach (var tenant in cell.Tenants.Values)
            Assert.Equal(
                full.Flags.Evaluate("new_cash_close", tenant.TenantId, tenant.Tier, tenant.Plan),
                cell.Flags.Evaluate("new_cash_close", tenant.TenantId, tenant.Tier, tenant.Plan));
    }

    private CentralApiCatalogSource Source(HttpMessageHandler handler) =>
        new(new HttpClient(handler),
            new CentralApiOptions { Url = "https://central.example/catalog", SnapshotPath = _snapshotPath },
            NullLogger<CentralApiCatalogSource>.Instance);

    /// <summary>Plays the central endpoint. null = the central infrastructure is down.</summary>
    private sealed class CentralStub(CatalogSnapshot? central, string cell) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (central is null)
                throw new HttpRequestException("Connection refused");

            object body = request.RequestUri!.AbsolutePath.EndsWith("/version")
                ? new { version = central.Version }
                : CatalogDocument.ForCell(central, cell);

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(body, CentralApiCatalogSource.Json), Encoding.UTF8, "application/json"),
            });
        }
    }
}
