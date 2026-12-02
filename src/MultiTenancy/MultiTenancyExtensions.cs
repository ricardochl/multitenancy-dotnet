using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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
        services.AddSingleton<ICatalogSource>(sp =>
        {
            var o = sp.GetRequiredService<IOptions<MultiTenancyOptions>>().Value;
            if (o.CatalogSource == CatalogSourceKind.Configuration)
                return new ConfigurationCatalogSource(configuration);

            var connectionString = configuration.GetConnectionString(o.CatalogConnectionName)
                ?? throw new InvalidOperationException($"Missing ConnectionStrings:{o.CatalogConnectionName}.");
            return new DatabaseCatalogSource(NpgsqlDataSource.Create(connectionString));
        });
        services.AddSingleton<CachedTenantCatalog>();
        services.AddSingleton<ITenantCatalog>(sp => sp.GetRequiredService<CachedTenantCatalog>());
        services.AddHostedService<CatalogRefreshService>();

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
}

/// <summary>What /me/context returns.</summary>
public sealed record TenantContextResponse(
    long TenantId,
    string Name,
    int Tier,
    string Plan,
    string? ApiUrl,
    IReadOnlyDictionary<string, bool> Flags);
