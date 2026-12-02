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
    public async Task Starts_from_the_local_copy_when_the_central_catalog_is_down()
    {
        // First run: central up, the copy gets written.
        var up = Source(new CentralStub(CentralSnapshot(), "bodega"));
        await up.GetVersionAsync(CancellationToken.None);
        await up.LoadAsync(CancellationToken.None);

        // Restart with the central catalog down.
        var down = Source(new CentralStub(null, "bodega"));
        Assert.Equal(7, await down.GetVersionAsync(CancellationToken.None));
        var snapshot = await down.LoadAsync(CancellationToken.None);

        Assert.Equal(2, snapshot.Tenants.Count);
    }

    [Fact]
    public async Task Without_a_local_copy_a_central_outage_is_an_error()
    {
        var down = Source(new CentralStub(null, "bodega"));
        await Assert.ThrowsAnyAsync<Exception>(() => down.GetVersionAsync(CancellationToken.None));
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
