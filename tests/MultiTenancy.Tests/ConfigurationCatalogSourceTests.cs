using Microsoft.Extensions.Configuration;

namespace MultiTenancy.Tests;

public class ConfigurationCatalogSourceTests
{
    [Fact]
    public async Task Loads_tenants_databases_and_flags_from_configuration()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MultiTenancy:Catalog:ApiUrl"] = "https://api.customer.example",
            ["MultiTenancy:Catalog:Databases:0:DatabaseId"] = "main",
            ["MultiTenancy:Catalog:Databases:0:WriteConnectionName"] = "Business",
            ["MultiTenancy:Catalog:Tenants:0:TenantId"] = "8001",
            ["MultiTenancy:Catalog:Tenants:0:Name"] = "Downtown",
            ["MultiTenancy:Catalog:Tenants:0:DatabaseId"] = "main",
            ["MultiTenancy:Catalog:Tenants:0:Plan"] = "pro",
            ["MultiTenancy:Catalog:FeatureFlags:0:Key"] = "new_cash_close",
            ["MultiTenancy:Catalog:FeatureFlags:0:DefaultOn"] = "true",
            ["MultiTenancy:Catalog:FeatureFlags:0:Overrides:8001"] = "false",
        }).Build();

        var snapshot = await new ConfigurationCatalogSource(configuration).LoadAsync(CancellationToken.None);

        var tenant = Assert.Single(snapshot.Tenants.Values);
        Assert.Equal(TenantTier.CustomerHosted, tenant.Tier); // default tier for configuration catalogs
        Assert.Equal("https://api.customer.example", snapshot.Databases["main"].ApiUrl);
        Assert.False(snapshot.Flags.Evaluate("new_cash_close", 8001, tenant.Tier, tenant.Plan));
        Assert.True(snapshot.Flags.Evaluate("new_cash_close", 8002, tenant.Tier, tenant.Plan));
    }
}
