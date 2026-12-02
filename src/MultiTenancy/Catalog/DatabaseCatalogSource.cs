using System.Data;
using Npgsql;

namespace MultiTenancy;

/// <summary>Reads the catalog database with the catalog_reader role. Read only.</summary>
internal sealed class DatabaseCatalogSource(NpgsqlDataSource catalog) : ICatalogSource
{
    public async Task<long> GetVersionAsync(CancellationToken ct)
    {
        await using var cmd = catalog.CreateCommand("select value from catalog.version where id = 1");
        return (long)(await cmd.ExecuteScalarAsync(ct))!;
    }

    public async Task<CatalogSnapshot> LoadAsync(CancellationToken ct)
    {
        await using var cn = await catalog.OpenConnectionAsync(ct);
        // Repeatable read: version, tenants, databases and flags come from the same snapshot.
        await using var tx = await cn.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);

        long version;
        await using (var cmd = new NpgsqlCommand("select value from catalog.version where id = 1", cn, tx))
            version = (long)(await cmd.ExecuteScalarAsync(ct))!;

        var databases = new Dictionary<string, DatabaseInfo>();
        await using (var cmd = new NpgsqlCommand(
            """
            select d.database_id, d.cell_id, d.write_connection_name, d.read_connection_name, c.api_url
            from catalog.databases d join catalog.cells c using (cell_id)
            """, cn, tx))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                var d = new DatabaseInfo(
                    r.GetString(0), r.GetString(1), r.GetString(2),
                    r.IsDBNull(3) ? null : r.GetString(3), r.GetString(4));
                databases[d.DatabaseId] = d;
            }
        }

        var tenants = new Dictionary<long, TenantInfo>();
        await using (var cmd = new NpgsqlCommand(
            "select tenant_id, name, tier, status, database_id, plan from catalog.tenants", cn, tx))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                var t = new TenantInfo(
                    r.GetInt64(0), r.GetString(1), (TenantTier)r.GetInt16(2),
                    ParseStatus(r.GetString(3)), r.GetString(4), r.GetString(5));
                tenants[t.TenantId] = t;
            }
        }

        var flags = new Dictionary<string, FeatureFlag>();
        await using (var cmd = new NpgsqlCommand(
            "select flag_key, default_on, percentage, tiers, plans, kill_switch from catalog.feature_flags", cn, tx))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                var key = r.GetString(0);
                flags[key] = new FeatureFlag(
                    key,
                    DefaultOn: r.GetBoolean(1),
                    Percentage: r.GetInt16(2),
                    Tiers: r.GetFieldValue<short[]>(3).Select(n => (int)n).ToHashSet(),
                    Plans: r.GetFieldValue<string[]>(4).ToHashSet(),
                    KillSwitch: r.GetBoolean(5));
            }
        }

        var overrides = new Dictionary<(string, long), bool>();
        await using (var cmd = new NpgsqlCommand(
            "select flag_key, tenant_id, enabled from catalog.feature_flag_overrides", cn, tx))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
                overrides[(r.GetString(0), r.GetInt64(1))] = r.GetBoolean(2);
        }

        await tx.CommitAsync(ct);
        return new CatalogSnapshot(version, tenants, databases, new FeatureFlagRules(flags, overrides));
    }

    internal static TenantStatus ParseStatus(string status) => status switch
    {
        "active" => TenantStatus.Active,
        "migrating" => TenantStatus.Migrating,
        "suspended" => TenantStatus.Suspended,
        _ => throw new InvalidDataException($"Unknown tenant status: {status}"),
    };
}
