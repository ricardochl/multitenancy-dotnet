using System.Security.Claims;

namespace MultiTenancy;

/// <summary>Names of the authorization policies the library registers.</summary>
public static class MultiTenancyPolicies
{
    /// <summary>Deployment credential that may download the catalog of its cell.</summary>
    public const string CatalogReader = "multitenancy.catalog-reader";

    /// <summary>Operator that may force a catalog sync.</summary>
    public const string CatalogSync = "multitenancy.catalog-sync";

    /// <summary>Deployment credential that may lease tenant IDs for its cell.</summary>
    public const string CatalogAllocator = "multitenancy.catalog-allocator";
}

internal static class PolicyRules
{
    public static bool IsDeploymentCredential(ClaimsPrincipal user, MultiTenancyOptions o) =>
        !string.IsNullOrWhiteSpace(user.FindFirstValue(o.Endpoints.CellClaim))
        && !HasTenant(user, o)
        && HasScope(user, o.Endpoints.ScopeClaim, o.Endpoints.CatalogReadScope);

    public static bool IsAllocator(ClaimsPrincipal user, MultiTenancyOptions o) =>
        !string.IsNullOrWhiteSpace(user.FindFirstValue(o.Endpoints.CellClaim))
        && !HasTenant(user, o)
        && HasScope(user, o.Endpoints.ScopeClaim, o.Endpoints.CatalogAllocateScope);

    public static bool IsOperator(ClaimsPrincipal user, MultiTenancyOptions o) =>
        !HasTenant(user, o)
        && HasScope(user, o.Endpoints.ScopeClaim, o.Endpoints.CatalogSyncScope);

    // A token that carries a tenant is a user token: it is never a deployment credential or an operator.
    private static bool HasTenant(ClaimsPrincipal user, MultiTenancyOptions o) =>
        user.FindFirst(o.Claims.TenantId) is not null;

    internal static bool HasScope(ClaimsPrincipal user, string claimType, string scope) =>
        user.FindAll(claimType)
            .SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Contains(scope, StringComparer.Ordinal);
}
