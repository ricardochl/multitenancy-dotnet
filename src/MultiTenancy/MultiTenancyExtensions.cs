using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace MultiTenancy;

public static class MultiTenancyExtensions
{
    /// <summary>
    /// Registers everything: tenant context, catalog with background refresh, connection strings,
    /// EF Core interceptor, raw connections, feature flags and tenant scopes.
    /// </summary>
    public static IServiceCollection AddMultiTenancy(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<MultiTenancyOptions>? configure = null)
    {
        var options = services.AddOptions<MultiTenancyOptions>().Bind(configuration.GetSection("MultiTenancy"));
        if (configure is not null) options.Configure(configure);
        options
            .Validate(o => o.RefreshIntervalSeconds is >= 1 and <= 300, "RefreshIntervalSeconds must be between 1 and 300.")
            .ValidateOnStart();

        services.AddHttpContextAccessor();
        services.AddScoped<TenantContext>();

        // Catalog: one source for tenants, databases and feature flags.
        services.AddHttpClient(CentralCatalogHttpClient);
        services.AddSingleton<ICatalogSource>(sp =>
        {
            var o = sp.GetRequiredService<IOptions<MultiTenancyOptions>>().Value;
            switch (o.CatalogSource)
            {
                case CatalogSourceKind.Configuration:
                    return new ConfigurationCatalogSource(configuration);

                case CatalogSourceKind.CentralApi:
                    if (string.IsNullOrWhiteSpace(o.CentralApi.Url))
                        throw new InvalidOperationException("MultiTenancy:CentralApi:Url is required when CatalogSource is CentralApi.");
                    var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(CentralCatalogHttpClient);
                    http.Timeout = TimeSpan.FromSeconds(o.CentralApi.TimeoutSeconds);
                    return new CentralApiCatalogSource(http, o.CentralApi,
                        sp.GetRequiredService<ILogger<CentralApiCatalogSource>>());

                default:
                    var connectionString = configuration.GetConnectionString(o.CatalogConnectionName)
                        ?? throw new InvalidOperationException($"Missing ConnectionStrings:{o.CatalogConnectionName}.");
                    return new DatabaseCatalogSource(NpgsqlDataSource.Create(connectionString));
            }
        });
        services.AddSingleton<CachedTenantCatalog>();
        services.AddSingleton<ITenantCatalog>(sp => sp.GetRequiredService<CachedTenantCatalog>());
        services.AddHostedService<CatalogRefreshService>();
        services.AddHealthChecks().AddCheck<CatalogHealthCheck>("tenant-catalog");

        services.AddSingleton<IConnectionStringProvider, ConnectionStringProvider>();
        services.AddScoped<TenantConnectionInterceptor>();
        services.AddScoped<ITenantConnections, TenantConnections>();
        services.AddSingleton<IFeatureFlags, CatalogFeatureFlags>();
        services.AddSingleton<ITenantScopeFactory, TenantScopeFactory>();
        return services;
    }

    /// <summary>Adds the interceptor that points the business DbContext to the tenant's database.</summary>
    public static DbContextOptionsBuilder AddMultiTenancyInterceptors(this DbContextOptionsBuilder options, IServiceProvider sp) =>
        options.AddInterceptors(sp.GetRequiredService<TenantConnectionInterceptor>());

    /// <summary>Always after UseAuthentication and before UseAuthorization.</summary>
    public static IApplicationBuilder UseMultiTenancy(this IApplicationBuilder app) =>
        app.UseMiddleware<TenantMiddleware>();

    /// <summary>GET /me/context: tenant, tier, plan, API URL and evaluated flags, for the frontend.</summary>
    public static RouteHandlerBuilder MapTenantContext(this IEndpointRouteBuilder app, string pattern = "/me/context") =>
        app.MapGet(pattern, (TenantContext t, ITenantCatalog catalog, IFeatureFlags flags) =>
            t.IsResolved
                ? Results.Ok(new TenantContextResponse(
                    t.TenantId,
                    t.Name,
                    (int)t.Tier,
                    t.Plan,
                    catalog.GetDatabase(t.DatabaseId)?.ApiUrl,
                    flags.EvaluateAll(t)))
                : Results.Problem("The token has no tenant.", statusCode: StatusCodes.Status403Forbidden))
            .RequireAuthorization();

    /// <summary>
    /// Central side of tier 3: serves the catalog of ONE cell to its dedicated deployment.
    /// The cell comes from a claim of the caller's token (never from the URL), so a deployment can
    /// only read its own tenants. Maps GET {pattern} and GET {pattern}/version.
    /// Requires authentication; add a policy with <c>.RequireAuthorization("policy")</c> on the result.
    /// </summary>
    public static RouteGroupBuilder MapCatalogEndpoint(
        this IEndpointRouteBuilder app, string pattern = "/catalog", string cellClaim = "cell_id")
    {
        var group = app.MapGroup(pattern).RequireAuthorization();

        group.MapGet("/version", (HttpContext http, ITenantCatalog catalog) =>
            CellOf(http, cellClaim) is null
                ? Results.Problem("The token has no cell.", statusCode: StatusCodes.Status403Forbidden)
                : Results.Ok(new CentralApiCatalogSource.VersionResponse(catalog.Version)));

        group.MapGet("", (HttpContext http, CachedTenantCatalog catalog) =>
            CellOf(http, cellClaim) is { } cell
                ? Results.Ok(CatalogDocument.ForCell(catalog.Snapshot, cell))
                : Results.Problem("The token has no cell.", statusCode: StatusCodes.Status403Forbidden));

        return group;
    }

    private static string? CellOf(HttpContext http, string claim) => http.User.FindFirst(claim)?.Value;

    internal const string CentralCatalogHttpClient = "MultiTenancy.CentralCatalog";
}

/// <summary>What /me/context returns.</summary>
public sealed record TenantContextResponse(
    long TenantId,
    string Name,
    int Tier,
    string Plan,
    string? ApiUrl,
    IReadOnlyDictionary<string, bool> Flags);
