using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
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
            auth.AddPolicy(MultiTenancyPolicies.CatalogAllocator, p => p
                .RequireAuthenticatedUser()
                .RequireAssertion(c => PolicyRules.IsAllocator(c.User, o)));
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

    /// <summary>
    /// Central side of tiers 3 and 4: POST {pattern}?count=n leases n tenant IDs to the cell of the caller
    /// and returns them. Tier 3 asks for one each time it creates an organization; tier 4 asks for a pack
    /// when its pool runs low. The cell comes from the token, never from the URL.
    /// Needs <see cref="AddTenantIdLeaseIssuer"/>. Protected by <see cref="MultiTenancyPolicies.CatalogAllocator"/>
    /// by default: a deployment credential with the catalog:allocate scope and no tenant.
    /// </summary>
    public static RouteHandlerBuilder MapTenantIdLeases(
        this IEndpointRouteBuilder app, string pattern = "/catalog/tenant-ids", string? policy = null) =>
        app.MapPost(pattern, async (HttpContext http, int? count, IOptions<MultiTenancyOptions> o, ILeaseIssuer issuer, CancellationToken ct) =>
        {
            var cell = CellOf(http, o.Value);
            if (cell is null) return Results.Problem("The token has no cell.", statusCode: StatusCodes.Status403Forbidden);
            var n = count ?? 1;
            if (n < 1 || n > o.Value.IdAllocator.MaxLeaseSize)
                return Results.Problem($"count must be between 1 and {o.Value.IdAllocator.MaxLeaseSize}.", statusCode: StatusCodes.Status400BadRequest);
            try
            {
                return Results.Ok(new LeaseResponse(await issuer.LeaseAsync(cell, n, ct)));
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.RaiseException)
            {
                return Results.Problem(ex.MessageText, statusCode: StatusCodes.Status400BadRequest);
            }
        })
        .RequireAuthorization(policy ?? MultiTenancyPolicies.CatalogAllocator);

    /// <summary>
    /// Registers the allocator of new organization IDs for the configured <see cref="IdAllocatorOptions.Mode"/>
    /// (MultiTenancy:IdAllocator). Call it after <see cref="AddMultiTenancy"/>. Creating an organization asks
    /// <see cref="ITenantIdAllocator"/> for the ID and inserts it.
    /// </summary>
    public static IServiceCollection AddTenantIdAllocation(this IServiceCollection services, IConfiguration configuration)
    {
        var o = configuration.GetSection("MultiTenancy").Get<MultiTenancyOptions>() ?? new MultiTenancyOptions();
        var ids = o.IdAllocator;

        switch (ids.Mode)
        {
            case IdAllocationMode.CatalogSequence:
                services.AddSingleton(_ => NpgsqlDataSource.Create(Connection(configuration, ids.CatalogAllocatorConnectionName)));
                services.AddSingleton<ITenantIdAllocator>(sp => new CatalogSequenceTenantIdAllocator(sp.GetRequiredService<NpgsqlDataSource>()));
                break;

            case IdAllocationMode.CentralApi:
                services.AddHttpClient(nameof(CentralApiTenantIdAllocator), c => c.Timeout = TimeSpan.FromSeconds(o.CentralApi.TimeoutSeconds));
                services.AddSingleton<ITenantIdAllocator>(sp => new CentralApiTenantIdAllocator(
                    sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(CentralApiTenantIdAllocator)),
                    sp.GetRequiredService<IOptions<MultiTenancyOptions>>().Value.CentralApi));
                break;

            case IdAllocationMode.LocalPool:
                services.AddSingleton(_ => NpgsqlDataSource.Create(Connection(configuration, ids.PoolConnectionName)));
                services.AddSingleton<ITenantIdAllocator>(sp => new LocalPoolTenantIdAllocator(sp.GetRequiredService<NpgsqlDataSource>()));
                // Without a central API URL the pool is not renewed by itself: Yalo loads new IDs by hand.
                if (!string.IsNullOrWhiteSpace(o.CentralApi.Url))
                {
                    services.AddHttpClient(nameof(TenantIdPoolRefillService), c => c.Timeout = TimeSpan.FromSeconds(o.CentralApi.TimeoutSeconds));
                    services.AddHostedService(sp => new TenantIdPoolRefillService(
                        sp.GetRequiredService<NpgsqlDataSource>(),
                        sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(TenantIdPoolRefillService)),
                        sp.GetRequiredService<IOptions<MultiTenancyOptions>>(),
                        sp.GetRequiredService<ILogger<TenantIdPoolRefillService>>()));
                }
                services.AddHealthChecks().Add(new HealthCheckRegistration(
                    "tenant-id-pool",
                    sp => new TenantIdPoolHealthCheck(sp.GetRequiredService<NpgsqlDataSource>(), sp.GetRequiredService<IOptions<MultiTenancyOptions>>()),
                    failureStatus: null,
                    tags: ["ids"]));
                break;

            default:
                throw new InvalidOperationException($"Unknown IdAllocator mode '{ids.Mode}'.");
        }
        return services;
    }

    /// <summary>Central only: lets <see cref="MapTenantIdLeases"/> issue leases (connection string with the catalog_allocator role).</summary>
    public static IServiceCollection AddTenantIdLeaseIssuer(this IServiceCollection services, IConfiguration configuration)
    {
        var name = configuration.GetSection("MultiTenancy:IdAllocator").Get<IdAllocatorOptions>()?.CatalogAllocatorConnectionName
                   ?? new IdAllocatorOptions().CatalogAllocatorConnectionName;
        services.AddSingleton<ILeaseIssuer>(_ => new CatalogLeaseIssuer(NpgsqlDataSource.Create(Connection(configuration, name))));
        return services;
    }

    private static string Connection(IConfiguration configuration, string name) =>
        configuration.GetConnectionString(name)
        ?? throw new InvalidOperationException($"Missing ConnectionStrings:{name}.");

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
