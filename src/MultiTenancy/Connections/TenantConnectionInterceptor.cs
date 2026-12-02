using System.Data.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;

namespace MultiTenancy;

/// <summary>
/// EF Core interceptor for the business DbContext:
/// 1. Before opening, points the connection to the tenant's database (primary or replica).
/// 2. After opening, sets app.tenant_id for row-level security.
/// Registered with <c>AddMultiTenancyInterceptors(sp)</c>. Scoped: one per request.
/// </summary>
public sealed class TenantConnectionInterceptor(
    TenantContext tenant,
    IConnectionStringProvider connectionStrings,
    IHttpContextAccessor http,
    IOptions<MultiTenancyOptions> options) : DbConnectionInterceptor
{
    public override InterceptionResult ConnectionOpening(
        DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
    {
        PointToTenantDatabase(connection);
        return result;
    }

    public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
        DbConnection connection, ConnectionEventData eventData, InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        PointToTenantDatabase(connection);
        return ValueTask.FromResult(result);
    }

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        if (options.Value.ApplyPostgresSession) PostgresSession.Apply(connection, tenant);
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        if (options.Value.ApplyPostgresSession) await PostgresSession.ApplyAsync(connection, tenant, cancellationToken);
    }

    private void PointToTenantDatabase(DbConnection connection)
    {
        if (!tenant.IsResolved)
            throw new InvalidOperationException(
                "Tried to open the business database without a tenant in context. " +
                "In a background job, use ITenantScopeFactory.");

        connection.ConnectionString = connectionStrings.Get(tenant.DatabaseId, ConnectionModeRule.Resolve(http.HttpContext));
    }
}
