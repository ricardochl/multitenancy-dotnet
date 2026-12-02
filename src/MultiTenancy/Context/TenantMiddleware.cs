using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MultiTenancy;

/// <summary>
/// Runs after UseAuthentication. Takes the tenant from the token (never from the body, the URL or a
/// header), looks it up in the catalog and fills the <see cref="TenantContext"/>.
/// Anonymous routes go through without a tenant.
/// </summary>
internal sealed class TenantMiddleware(
    RequestDelegate next,
    IOptions<MultiTenancyOptions> options,
    ILogger<TenantMiddleware> log)
{
    public async Task InvokeAsync(HttpContext http, TenantContext tenant, ITenantCatalog catalog)
    {
        var claims = options.Value.Claims;
        var tenantClaim = http.User.FindFirstValue(claims.TenantId);

        if (http.User.Identity?.IsAuthenticated != true || tenantClaim is null)
        {
            await next(http);
            return;
        }

        if (!long.TryParse(tenantClaim, out var tenantId))
        {
            await Reject(http, StatusCodes.Status403Forbidden, "Invalid tenant in the token.");
            return;
        }

        var info = catalog.GetTenant(tenantId);
        if (info is null)
        {
            log.LogWarning("Tenant {TenantId} from the token is not in the catalog", tenantId);
            await Reject(http, StatusCodes.Status403Forbidden, "Unknown tenant.");
            return;
        }

        // A tenant of another deployment (for example, a dedicated one): tell the client where to go.
        var cell = options.Value.CellId;
        if (!string.IsNullOrEmpty(cell) && catalog.GetDatabase(info.DatabaseId) is { } database && database.CellId != cell)
        {
            await Results.Problem(
                "This tenant is served by another deployment.",
                statusCode: StatusCodes.Status421MisdirectedRequest,
                extensions: new Dictionary<string, object?> { ["apiUrl"] = database.ApiUrl })
                .ExecuteAsync(http);
            return;
        }

        if (info.Status == TenantStatus.Suspended)
        {
            await Reject(http, StatusCodes.Status403Forbidden, "Tenant suspended.");
            return;
        }

        // While a tenant is being moved to another database, it is read only.
        if (info.Status == TenantStatus.Migrating && ConnectionModeRule.Resolve(http) == ConnectionMode.Write)
        {
            await Reject(http, StatusCodes.Status423Locked, "Tenant is migrating: read only.");
            return;
        }

        tenant.Set(info,
            userId: http.User.FindFirstValue(claims.UserId),
            branchId: long.TryParse(http.User.FindFirstValue(claims.BranchId), out var b) ? b : null);

        // Every log line of the request carries the tenant and its database.
        using (log.BeginScope(new Dictionary<string, object>
        {
            ["TenantId"] = tenant.TenantId,
            ["DatabaseId"] = tenant.DatabaseId,
        }))
        {
            await next(http);
        }
    }

    private static Task Reject(HttpContext http, int status, string detail) =>
        Results.Problem(detail, statusCode: status).ExecuteAsync(http);
}
