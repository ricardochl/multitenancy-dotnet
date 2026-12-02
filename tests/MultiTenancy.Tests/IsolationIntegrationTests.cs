using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Npgsql;

namespace MultiTenancy.Tests;

/// <summary>Runs only when MULTITENANCY_TEST_BUSINESS points to a business database (see below).</summary>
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

/// <summary>
/// The test that proves tenants stay apart when physical connections are reused from the pool:
/// real Npgsql pool, real PostgreSQL, the real policies, the connection opened by the library.
/// </summary>
public class IsolationIntegrationTests
{
    private static string ConnectionString => Environment.GetEnvironmentVariable(RequiresDatabaseFactAttribute.Variable)!;

    private sealed class FixedConnectionString : IConnectionStringProvider
    {
        public string Get(string databaseId, ConnectionMode mode) => ConnectionString;
    }

    private static TenantConnections ConnectionsFor(long tenantId)
    {
        var tenant = new TenantContext();
        tenant.Set(new TenantInfo(tenantId, $"Tenant {tenantId}", TenantTier.Shared, TenantStatus.Active, "shared", "pro"));
        return new TenantConnections(tenant, new FixedConnectionString(), new HttpContextAccessor(),
            Options.Create(new MultiTenancyOptions { ApplyPostgresSession = true }));
    }

    private static async Task<long> CountAsync(NpgsqlConnection cn, string marker)
    {
        await using var cmd = new NpgsqlCommand("select count(*) from sales where description = @m", cn);
        cmd.Parameters.AddWithValue("m", marker);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    [RequiresDatabaseFact]
    public async Task Tenants_alternating_on_the_same_pool_never_see_each_other()
    {
        const long a = 910_001, b = 910_002;
        var marker = $"isolation-{Guid.NewGuid():N}";
        try
        {
            foreach (var tenantId in new[] { a, b })
            {
                await using var cn = await ConnectionsFor(tenantId).OpenAsync();
                await using var insert = new NpgsqlCommand(
                    "insert into sales (tenant_id, description, amount) values (@t, @m, 1)", cn);
                insert.Parameters.AddWithValue("t", tenantId);
                insert.Parameters.AddWithValue("m", marker);
                await insert.ExecuteNonQueryAsync();
            }

            // 50 rounds alternating tenants: the pool hands the same physical connection to both.
            for (var i = 0; i < 50; i++)
            {
                var tenantId = i % 2 == 0 ? a : b;
                await using var cn = await ConnectionsFor(tenantId).OpenAsync();
                Assert.Equal(1, await CountAsync(cn, marker));   // only its own row, never 2
            }

            // A connection opened WITHOUT the library, right after, must fail closed: it inherits nothing.
            await using var raw = new NpgsqlConnection(ConnectionString);
            await raw.OpenAsync();
            Assert.Equal(0, await CountAsync(raw, marker));
        }
        finally
        {
            foreach (var tenantId in new[] { a, b })
            {
                await using var cn = await ConnectionsFor(tenantId).OpenAsync();
                await using var delete = new NpgsqlCommand("delete from sales where description = @m", cn);
                delete.Parameters.AddWithValue("m", marker);
                await delete.ExecuteNonQueryAsync();
            }
        }
    }

    [RequiresDatabaseFact]
    public async Task A_tenant_cannot_write_a_row_of_another_tenant()
    {
        await using var cn = await ConnectionsFor(910_001).OpenAsync();
        await using var insert = new NpgsqlCommand(
            "insert into sales (tenant_id, description, amount) values (910002, 'forged', 1)", cn);

        var ex = await Assert.ThrowsAsync<PostgresException>(() => insert.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, ex.SqlState);
    }
}
