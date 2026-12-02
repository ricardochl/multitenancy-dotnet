using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MultiTenancy.Tests;

public class TenantMiddlewareTests
{
    private sealed class FixedCatalog(params TenantInfo[] tenants) : ITenantCatalog
    {
        private static readonly DatabaseInfo[] Databases =
        [
            new("shared", "central", "BusinessShared", null, "https://api.central.example"),
            new("dedicated", "central", "BusinessDedicated", null, "https://api.central.example"),
            new("bodega_main", "bodega", "Business", null, "https://api.bodega.example"),
        ];

        public TenantInfo? GetTenant(long id) => tenants.FirstOrDefault(t => t.TenantId == id);
        public DatabaseInfo? GetDatabase(string databaseId) => Databases.FirstOrDefault(d => d.DatabaseId == databaseId);
        public FeatureFlagRules Flags => FeatureFlagRules.Empty;
        public long Version => 1;
    }

    private static readonly TenantInfo Active = new(10, "Active", TenantTier.Shared, TenantStatus.Active, "shared", "pro");
    private static readonly TenantInfo Suspended = new(20, "Suspended", TenantTier.Shared, TenantStatus.Suspended, "shared", "pro");
    private static readonly TenantInfo Migrating = new(30, "Migrating", TenantTier.DedicatedDatabase, TenantStatus.Migrating, "dedicated", "pro");

    private sealed record Run(HttpContext Http, TenantContext Tenant, Func<Task> Invoke, Func<bool> CalledNext);

    private static readonly TenantInfo OtherCell = new(40, "Bodega", TenantTier.DedicatedInfrastructure, TenantStatus.Active, "bodega_main", "pro");

    private static Run Arrange(string method, long? tenantId, params TenantInfo[] catalog) =>
        Arrange(new MultiTenancyOptions(), method, tenantId, catalog);

    private static Run Arrange(MultiTenancyOptions options, string method, long? tenantId, params TenantInfo[] catalog)
    {
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
        };
        http.Request.Method = method;
        http.Response.Body = new MemoryStream();
        if (tenantId is not null)
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("tenant_id", tenantId.Value.ToString()), new Claim("sub", "user-1")], "test"));
        }

        var calledNext = false;
        var middleware = new TenantMiddleware(
            _ => { calledNext = true; return Task.CompletedTask; },
            Options.Create(options),
            NullLogger<TenantMiddleware>.Instance);

        var tenant = new TenantContext();
        return new Run(http, tenant, () => middleware.InvokeAsync(http, tenant, new FixedCatalog(catalog)), () => calledNext);
    }

    [Fact]
    public async Task Active_tenant_fills_the_context()
    {
        var run = Arrange("GET", 10, Active);
        await run.Invoke();
        Assert.True(run.CalledNext());
        Assert.True(run.Tenant.IsResolved);
        Assert.Equal(10, run.Tenant.TenantId);
        Assert.Equal("user-1", run.Tenant.UserId);
        Assert.Equal("shared", run.Tenant.DatabaseId);
    }

    [Fact]
    public async Task Anonymous_request_goes_through_without_tenant()
    {
        var run = Arrange("GET", null, Active);
        await run.Invoke();
        Assert.True(run.CalledNext());
        Assert.False(run.Tenant.IsResolved);
    }

    [Fact]
    public async Task Tenant_not_in_catalog_is_403()
    {
        var run = Arrange("GET", 777, Active);
        await run.Invoke();
        Assert.False(run.CalledNext());
        Assert.False(run.Tenant.IsResolved);
        Assert.Equal(StatusCodes.Status403Forbidden, run.Http.Response.StatusCode);
    }

    [Fact]
    public async Task Suspended_tenant_is_403()
    {
        var run = Arrange("GET", 20, Suspended);
        await run.Invoke();
        Assert.False(run.CalledNext());
        Assert.Equal(StatusCodes.Status403Forbidden, run.Http.Response.StatusCode);
    }

    [Fact]
    public async Task Migrating_tenant_can_read()
    {
        var run = Arrange("GET", 30, Migrating);
        await run.Invoke();
        Assert.True(run.CalledNext());
        Assert.Equal(TenantStatus.Migrating, run.Tenant.Status);
    }

    [Fact]
    public async Task Migrating_tenant_cannot_write()
    {
        var run = Arrange("POST", 30, Migrating);
        await run.Invoke();
        Assert.False(run.CalledNext());
        Assert.Equal(StatusCodes.Status423Locked, run.Http.Response.StatusCode);
    }

    [Fact]
    public async Task Tenant_of_another_cell_is_421_with_its_api_url()
    {
        var run = Arrange(new MultiTenancyOptions { CellId = "central" }, "GET", 40, OtherCell);
        await run.Invoke();
        Assert.False(run.CalledNext());
        Assert.Equal(StatusCodes.Status421MisdirectedRequest, run.Http.Response.StatusCode);

        run.Http.Response.Body.Position = 0;
        var body = await new StreamReader(run.Http.Response.Body).ReadToEndAsync();
        Assert.Contains("https://api.bodega.example", body);
    }

    [Fact]
    public async Task Without_a_cell_every_tenant_in_the_catalog_is_served()
    {
        var run = Arrange("GET", 40, OtherCell);
        await run.Invoke();
        Assert.True(run.CalledNext());
    }

    [Fact]
    public void Context_cannot_be_set_twice()
    {
        var t = new TenantContext();
        t.Set(Active);
        Assert.Throws<InvalidOperationException>(() => t.Set(Active));
    }
}
