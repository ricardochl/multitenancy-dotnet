using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;

namespace MultiTenancy;

public enum ConnectionMode { Write, Read }

/// <summary>Use the read replica even when the HTTP method is not GET.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class UseReadReplicaAttribute : Attribute { }

/// <summary>Use the primary even on GET (for example, a GET that must read what was just written).</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class UsePrimaryAttribute : Attribute { }

/// <summary>Resolves a catalog database and a mode to a connection string.</summary>
public interface IConnectionStringProvider
{
    string Get(string databaseId, ConnectionMode mode);
}

internal sealed class ConnectionStringProvider(
    ITenantCatalog catalog,
    IConfiguration configuration,
    IOptions<MultiTenancyOptions> options) : IConnectionStringProvider
{
    public string Get(string databaseId, ConnectionMode mode)
    {
        var db = catalog.GetDatabase(databaseId)
            ?? throw new InvalidOperationException($"Database '{databaseId}' is not in the catalog.");

        // The catalog stores the NAME; the connection string (with its password) lives in configuration or a secrets manager.
        var name = mode == ConnectionMode.Read && db.ReadConnectionName is not null
            ? db.ReadConnectionName
            : db.WriteConnectionName;
        var connectionString = configuration.GetConnectionString(name)
            ?? throw new InvalidOperationException($"Missing ConnectionStrings:{name} for database '{databaseId}'.");

        if (options.Value.ApplyPostgresSession)
            ConnectionStringGuard.Check(connectionString, name);

        return new NpgsqlConnectionStringBuilder(connectionString)
        {
            ApplicationName = options.Value.ApplicationName,
        }.ConnectionString;
    }
}

/// <summary>
/// app.tenant_id is a SESSION setting, so a physical connection must never be shared between requests
/// without being reset. Two connection string options break that and are refused:
/// Multiplexing (many logical connections on one physical one) and No Reset On Close (the pool does not
/// clear the session when the connection goes back).
/// </summary>
internal static partial class ConnectionStringGuard
{
    [GeneratedRegex(@"(^|;)\s*multiplexing\s*=\s*(true|yes|1)\s*(;|$)", RegexOptions.IgnoreCase)]
    private static partial Regex Multiplexing();

    [GeneratedRegex(@"(^|;)\s*no[ _]?reset[ _]?on[ _]?close\s*=\s*(true|yes|1)\s*(;|$)", RegexOptions.IgnoreCase)]
    private static partial Regex NoResetOnClose();

    public static void Check(string connectionString, string name)
    {
        if (Multiplexing().IsMatch(connectionString))
            throw new InvalidOperationException(
                $"ConnectionStrings:{name} enables Multiplexing. It shares one physical connection between requests, " +
                "so app.tenant_id would leak between tenants. Remove it.");
        if (NoResetOnClose().IsMatch(connectionString))
            throw new InvalidOperationException(
                $"ConnectionStrings:{name} sets No Reset On Close. The pool would give the next request a connection " +
                "that still has the previous tenant's app.tenant_id. Remove it.");
    }
}

/// <summary>Chooses primary or read replica for the current request.</summary>
public static class ConnectionModeRule
{
    /// <summary>
    /// GET and HEAD use the replica; everything else the primary. Endpoint attributes win over the
    /// method. Outside a request (background jobs), primary.
    /// </summary>
    public static ConnectionMode Resolve(HttpContext? http)
    {
        if (http is null) return ConnectionMode.Write;

        var metadata = http.GetEndpoint()?.Metadata;
        if (metadata?.GetMetadata<UsePrimaryAttribute>() is not null) return ConnectionMode.Write;
        if (metadata?.GetMetadata<UseReadReplicaAttribute>() is not null) return ConnectionMode.Read;

        return HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method)
            ? ConnectionMode.Read
            : ConnectionMode.Write;
    }
}

/// <summary>
/// For code that does not use EF Core (Dapper, plain Npgsql). Never write new NpgsqlConnection:
/// ask here and get it open, on the tenant's database, with app.tenant_id already set.
/// </summary>
public interface ITenantConnections
{
    Task<NpgsqlConnection> OpenAsync(ConnectionMode? mode = null, CancellationToken ct = default);
}

internal sealed class TenantConnections(
    TenantContext tenant,
    IConnectionStringProvider connectionStrings,
    IHttpContextAccessor http,
    IOptions<MultiTenancyOptions> options) : ITenantConnections
{
    public async Task<NpgsqlConnection> OpenAsync(ConnectionMode? mode = null, CancellationToken ct = default)
    {
        if (!tenant.IsResolved)
            throw new InvalidOperationException("There is no tenant in the current context: cannot open a business connection.");

        var cn = new NpgsqlConnection(
            connectionStrings.Get(tenant.DatabaseId, mode ?? ConnectionModeRule.Resolve(http.HttpContext)));
        await cn.OpenAsync(ct);
        if (options.Value.ApplyPostgresSession)
            await PostgresSession.ApplyAsync(cn, tenant, ct);
        return cn;
    }
}

/// <summary>Sets in the PostgreSQL session the values used by row-level security and auditing.</summary>
internal static class PostgresSession
{
    private const string Sql =
        "select set_config('app.tenant_id', @tenant, false), set_config('app.user_id', @user, false)";

    // false = session level. Physical connections go back to the pool, so this runs on EVERY open,
    // also with empty values when there is no tenant, so a connection never inherits another request's tenant.
    public static async Task ApplyAsync(DbConnection cn, TenantContext t, CancellationToken ct)
    {
        await using var cmd = Build(cn, t);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public static void Apply(DbConnection cn, TenantContext t)
    {
        using var cmd = Build(cn, t);
        cmd.ExecuteNonQuery();
    }

    private static DbCommand Build(DbConnection cn, TenantContext t)
    {
        var cmd = cn.CreateCommand();
        cmd.CommandText = Sql;
        Add(cmd, "tenant", t.IsResolved ? t.TenantId.ToString() : "");
        Add(cmd, "user", t.UserId ?? "");
        return cmd;
    }

    private static void Add(DbCommand cmd, string name, string value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }
}
