using Microsoft.AspNetCore.Mvc.Testing;

namespace MultiTenancy.E2E;

/// <summary>
/// Starts the sample API in memory with a catalog taken from configuration, so most tests need no
/// catalog database. Only the data tests (<see cref="RequiresDatabaseFactAttribute"/>) need PostgreSQL.
/// </summary>
public sealed class SampleApiFactory(string cellId = "local") : WebApplicationFactory<Program>
{
    public const string SharedTenant = "5617";      // active, flag override ON
    public const string OtherTenant = "4100";       // active, no override
    public const string SuspendedTenant = "9999";
    public const string MigratingTenant = "8000";
    public const string NoDatabaseTenant = "8100";  // catalog error: its database does not exist
    public const string CentralApiUrl = "http://central.test";

    public static string BusinessConnection =>
        Environment.GetEnvironmentVariable(RequiresDatabaseFactAttribute.Variable)
        ?? "Host=localhost;Database=business_shared;Username=app_business;Password=app_business";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development"); // turns on /dev/token (Sample:DevTokens)

        // UseSetting, not ConfigureAppConfiguration: the sample reads some values while it builds.
        var settings = new Dictionary<string, string>
        {
            ["MultiTenancy:CatalogSource"] = "Configuration",
            ["MultiTenancy:CellId"] = cellId,
            ["MultiTenancy:Catalog:ApiUrl"] = CentralApiUrl,
            ["MultiTenancy:Catalog:Databases:0:DatabaseId"] = "shared",
            ["MultiTenancy:Catalog:Databases:0:WriteConnectionName"] = "BusinessShared",
            ["ConnectionStrings:BusinessShared"] = BusinessConnection,
        };
        AddTenant(settings, 0, SharedTenant, "Fogon Grill", "Active", "pro", "shared");
        AddTenant(settings, 1, OtherTenant, "Corner Store", "Active", "basic", "shared");
        AddTenant(settings, 2, SuspendedTenant, "Suspended Customer", "Suspended", "basic", "shared");
        AddTenant(settings, 3, MigratingTenant, "Moving Customer", "Migrating", "pro", "shared");
        AddTenant(settings, 4, NoDatabaseTenant, "Broken Customer", "Active", "pro", "does-not-exist");

        settings["MultiTenancy:Catalog:FeatureFlags:0:Key"] = "new_cash_close";
        settings["MultiTenancy:Catalog:FeatureFlags:0:DefaultOn"] = "false";
        settings["MultiTenancy:Catalog:FeatureFlags:0:Overrides:" + SharedTenant] = "true";

        foreach (var (key, value) in settings) builder.UseSetting(key, value);
    }

    private static void AddTenant(Dictionary<string, string> s, int i, string id, string name, string status, string plan, string db)
    {
        var p = $"MultiTenancy:Catalog:Tenants:{i}:";
        s[p + "TenantId"] = id;
        s[p + "Name"] = name;
        s[p + "Tier"] = "Shared";
        s[p + "Status"] = status;
        s[p + "Plan"] = plan;
        s[p + "DatabaseId"] = db;
    }
}

/// <summary>Runs only when MULTITENANCY_TEST_BUSINESS points to the sample business database.</summary>
public sealed class RequiresDatabaseFactAttribute : FactAttribute
{
    public const string Variable = "MULTITENANCY_TEST_BUSINESS";

    public RequiresDatabaseFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Variable)))
            Skip = $"Set {Variable} to run. Example (after docker compose up -d): " +
                   "Host=localhost;Database=business_shared;Username=app_business;Password=app_business";
    }
}
