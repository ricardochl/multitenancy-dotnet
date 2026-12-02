using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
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
            .Validate(o => o.RefreshIntervalSeconds is >= 1 and <= 86_400, "RefreshIntervalSeconds must be between 1 and 86400 (one day).")
            .Validate(o => o.MaxTokenLifetimeMinutes >= 0, "MaxTokenLifetimeMinutes cannot be negative.")
            .Validate(o => o.TenantIdRange is not { From: { } f, To: { } t } || f <= t, "TenantIdRange.From must be less than or equal to To.")
            .ValidateOnStart();

        // Policies of the catalog endpoints. They are part of the library so that mapping an endpoint
        // is never "any authenticated caller": see MultiTenancyPolicies.
        services.AddAuthorization();
        services.AddOptions<AuthorizationOptions>().Configure<IOptions<MultiTenancyOptions>>((auth, mt) =>
        {
            var o = mt.Value;
            auth.AddPolicy(MultiTenancyPolicies.CatalogReader, p => p
                .RequireAuthenticatedUser()
                .RequireAssertion(c => PolicyRules.IsDeploymentCredential(c.User, o)));
            auth.AddPolicy(MultiTenancyPolicies.CatalogSync, p => p
                .RequireAuthenticatedUser()
                .RequireAssertion(c => PolicyRules.IsOperator(c.User, o)));
        });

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
        services.AddSingleton<CatalogRefreshService>();
        services.AddSingleton<ICatalogSync>(sp => sp.GetRequiredService<CatalogRefreshService>());
        services.AddHostedService(sp => sp.GetRequiredService<CatalogRefreshService>());
        services.AddHealthChecks().AddCheck<CatalogHealthCheck>("tenant-catalog", tags: [ReadyTag]);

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
    /// Two probes, because they answer different questions:
    /// <c>{prefix}/live</c> = the process is running (checks nothing; a restart cannot fix a catalog outage);
    /// <c>{prefix}/ready</c> = it knows its tenants (includes the catalog check; takes the instance out of rotation).
    /// Point the orchestrator's liveness probe to /live and the load balancer to /ready.
    /// </summary>
    public static IEndpointRouteBuilder MapTenantHealthChecks(this IEndpointRouteBuilder app, string prefix = "/health")
    {
        prefix = prefix.TrimEnd('/');
        app.MapHealthChecks($"{prefix}/live", new HealthCheckOptions { Predicate = _ => false });
        app.MapHealthChecks($"{prefix}/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains(ReadyTag) });
        return app;
    }

    /// <summary>
    /// Central side of tier 3: serves the catalog of ONE cell to its dedicated deployment.
    /// The cell comes from a claim of the caller's token (never from the URL), so a deployment can
    /// only read its own tenants. Maps GET {pattern} and GET {pattern}/version.
    /// Protected by <see cref="MultiTenancyPolicies.CatalogReader"/> by default: only a deployment credential
    /// (cell claim + catalog:read scope, no tenant). Pass <paramref name="policy"/> to use your own.
    /// </summary>
    public static RouteGroupBuilder MapCatalogEndpoint(
        this IEndpointRouteBuilder app, string pattern = "/catalog", string? policy = null)
    {
        var group = app.MapGroup(pattern).RequireAuthorization(policy ?? MultiTenancyPolicies.CatalogReader);

        group.MapGet("/version", (HttpContext http, IOptions<MultiTenancyOptions> o, ITenantCatalog catalog) =>
            CellOf(http, o.Value) is null
                ? Results.Problem("The token has no cell.", statusCode: StatusCodes.Status403Forbidden)
                : Results.Ok(new CentralApiCatalogSource.VersionResponse(catalog.Version)));

        group.MapGet("", (HttpContext http, IOptions<MultiTenancyOptions> o, CachedTenantCatalog catalog) =>
            CellOf(http, o.Value) is { } cell
                ? Results.Ok(CatalogDocument.ForCell(catalog.Snapshot, cell))
                : Results.Problem("The token has no cell.", statusCode: StatusCodes.Status403Forbidden));

        return group;
    }

    /// <summary>
    /// POST {pattern}: syncs the tenant catalog now instead of waiting for the next scheduled refresh.
    /// Meant for deployments with a long interval (for example, daily in tier 3): call it after an
    /// urgent change in the central catalog, such as a kill switch or a suspension.
    /// <c>?force=true</c> reloads even when the version did not change.
    /// Protected by <see cref="MultiTenancyPolicies.CatalogSync"/> by default: only an operator
    /// (catalog:sync scope, no tenant). Pass <paramref name="policy"/> to use your own.
    /// </summary>
    public static RouteHandlerBuilder MapCatalogSync(
        this IEndpointRouteBuilder app, string pattern = "/catalog/sync", string? policy = null) =>
        app.MapPost(pattern, async (ICatalogSync sync, bool? force, CancellationToken ct) =>
        {
            var result = await sync.SyncAsync(force ?? false, ct);
            return result.Error is null
                ? Results.Ok(result)
                : Results.Problem(
                    $"The catalog source did not answer: {result.Error}. Now on version {result.Version}.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
        })
        .RequireAuthorization(policy ?? MultiTenancyPolicies.CatalogSync);

    private static string? CellOf(HttpContext http, MultiTenancyOptions o)
    {
        var cell = http.User.FindFirst(o.Endpoints.CellClaim)?.Value;
        return string.IsNullOrWhiteSpace(cell) ? null : cell;
    }

    internal const string ReadyTag = "ready";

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
