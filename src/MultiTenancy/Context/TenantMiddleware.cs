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

        if (TokenLivesTooLong(http.User, options.Value.MaxTokenLifetimeMinutes))
        {
            log.LogWarning("Token of tenant {TenantId} rejected: lifetime above {Max} minutes", tenantId, options.Value.MaxTokenLifetimeMinutes);
            await Reject(http, StatusCodes.Status401Unauthorized, "The token lives longer than this deployment accepts.");
            return;
        }

        var info = catalog.GetTenant(tenantId);
        if (info is null)
        {
            log.LogWarning("Tenant {TenantId} from the token is not in the catalog", tenantId);
            await Reject(http, StatusCodes.Status403Forbidden, "Unknown tenant.");
            return;
        }

        // A tenant without a database is a catalog error. Never let it through to fail later with a 500.
        var database = catalog.GetDatabase(info.DatabaseId);
        if (database is null)
        {
            log.LogError("Tenant {TenantId} points to database '{DatabaseId}', which is not in the catalog", tenantId, info.DatabaseId);
            await Reject(http, StatusCodes.Status403Forbidden, "Tenant has no database.");
            return;
        }

        // A tenant of another deployment (for example, a dedicated one): tell the client where to go.
        var cell = options.Value.CellId;
        if (!string.IsNullOrEmpty(cell) && database.CellId != cell)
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

    // exp - iat above the limit. With a limit set, a token with no exp or iat cannot be checked, so it is refused.
    private static bool TokenLivesTooLong(ClaimsPrincipal user, int maxMinutes)
    {
        if (maxMinutes <= 0) return false;
        if (!long.TryParse(user.FindFirstValue("exp"), out var exp) || !long.TryParse(user.FindFirstValue("iat"), out var iat))
            return true;
        return exp - iat > maxMinutes * 60L;
    }

    private static Task Reject(HttpContext http, int status, string detail) =>
        Results.Problem(detail, statusCode: status).ExecuteAsync(http);
}
