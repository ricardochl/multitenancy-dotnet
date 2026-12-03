using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;

namespace MultiTenancy.E2E;

/// <summary>
/// The point of the whole library, seen from the outside: a user of tenant A writes and reads over HTTP,
/// and tenant B never sees it. Real PostgreSQL with the sample schema and row-level security
/// (docker compose up -d). Rows written by these tests carry a unique marker and are deleted at the end.
/// </summary>
public class DataIsolationTests(SampleApiFactory factory) : IClassFixture<SampleApiFactory>
{
    private static async Task<JsonElement[]> SalesAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement[]>("/sales"))!;

    [RequiresDatabaseFact]
    public async Task A_sale_written_by_one_tenant_is_invisible_to_the_other()
    {
        var marker = $"e2e-{Guid.NewGuid():N}";
        var a = factory.ClientFor(Tokens.User(SampleApiFactory.SharedTenant));
        var b = factory.ClientFor(Tokens.User(SampleApiFactory.OtherTenant));
        try
        {
            var created = await a.PostAsJsonAsync("/sales", new { description = marker, amount = 12.5 });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);

            Assert.Contains(await SalesAsync(a), s => s.GetProperty("description").GetString() == marker);
            Assert.DoesNotContain(await SalesAsync(b), s => s.GetProperty("description").GetString() == marker);
        }
        finally
        {
            await DeleteAsync(SampleApiFactory.SharedTenant, marker);
        }
    }

    [RequiresDatabaseFact]
    public async Task The_tenant_of_a_new_row_comes_from_the_token_not_from_the_body()
    {
        var marker = $"e2e-{Guid.NewGuid():N}";
        var a = factory.ClientFor(Tokens.User(SampleApiFactory.SharedTenant));
        var b = factory.ClientFor(Tokens.User(SampleApiFactory.OtherTenant));
        try
        {
            // The body tries to write into tenant B's data. It has no tenant field the API would read.
            await a.PostAsJsonAsync("/sales", new { description = marker, amount = 1, tenantId = long.Parse(SampleApiFactory.OtherTenant), tenant_id = long.Parse(SampleApiFactory.OtherTenant) });

            Assert.DoesNotContain(await SalesAsync(b), s => s.GetProperty("description").GetString() == marker);
            Assert.Contains(await SalesAsync(a), s => s.GetProperty("description").GetString() == marker);
        }
        finally
        {
            await DeleteAsync(SampleApiFactory.SharedTenant, marker);
            await DeleteAsync(SampleApiFactory.OtherTenant, marker);
        }
    }

    [RequiresDatabaseFact]
    public async Task The_summary_without_EF_Core_also_counts_only_the_own_tenant()
    {
        var marker = $"e2e-{Guid.NewGuid():N}";
        var a = factory.ClientFor(Tokens.User(SampleApiFactory.SharedTenant));
        var b = factory.ClientFor(Tokens.User(SampleApiFactory.OtherTenant));
        try
        {
            var before = await b.GetFromJsonAsync<JsonElement>("/sales/summary");
            await a.PostAsJsonAsync("/sales", new { description = marker, amount = 100 });
            var after = await b.GetFromJsonAsync<JsonElement>("/sales/summary");

            Assert.Equal(before.GetProperty("count").GetInt64(), after.GetProperty("count").GetInt64());
            Assert.Equal(before.GetProperty("total").GetDecimal(), after.GetProperty("total").GetDecimal());
        }
        finally
        {
            await DeleteAsync(SampleApiFactory.SharedTenant, marker);
        }
    }

    [RequiresDatabaseFact]
    public async Task Alternating_tenants_many_times_over_the_same_pool_never_mixes_their_data()
    {
        var markerA = $"e2e-a-{Guid.NewGuid():N}";
        var markerB = $"e2e-b-{Guid.NewGuid():N}";
        var a = factory.ClientFor(Tokens.User(SampleApiFactory.SharedTenant));
        var b = factory.ClientFor(Tokens.User(SampleApiFactory.OtherTenant));
        try
        {
            await a.PostAsJsonAsync("/sales", new { description = markerA, amount = 1 });
            await b.PostAsJsonAsync("/sales", new { description = markerB, amount = 1 });

            for (var i = 0; i < 30; i++)
            {
                var forA = await SalesAsync(a);
                var forB = await SalesAsync(b);
                Assert.DoesNotContain(forA, s => s.GetProperty("description").GetString() == markerB);
                Assert.DoesNotContain(forB, s => s.GetProperty("description").GetString() == markerA);
            }
        }
        finally
        {
            await DeleteAsync(SampleApiFactory.SharedTenant, markerA);
            await DeleteAsync(SampleApiFactory.OtherTenant, markerB);
        }
    }

    [RequiresDatabaseFact]
    public async Task Concurrent_requests_of_two_tenants_never_see_each_other()
    {
        var markerA = $"e2e-a-{Guid.NewGuid():N}";
        var markerB = $"e2e-b-{Guid.NewGuid():N}";
        var a = factory.ClientFor(Tokens.User(SampleApiFactory.SharedTenant));
        var b = factory.ClientFor(Tokens.User(SampleApiFactory.OtherTenant));
        try
        {
            await a.PostAsJsonAsync("/sales", new { description = markerA, amount = 1 });
            await b.PostAsJsonAsync("/sales", new { description = markerB, amount = 1 });

            var calls = Enumerable.Range(0, 40).Select(async i =>
            {
                var own = i % 2 == 0 ? a : b;
                var foreign = i % 2 == 0 ? markerB : markerA;
                var sales = await SalesAsync(own);
                Assert.DoesNotContain(sales, s => s.GetProperty("description").GetString() == foreign);
            });
            await Task.WhenAll(calls);
        }
        finally
        {
            await DeleteAsync(SampleApiFactory.SharedTenant, markerA);
            await DeleteAsync(SampleApiFactory.OtherTenant, markerB);
        }
    }

    // Cleanup through the same restricted account: with RLS it can only delete the tenant's own rows.
    private static async Task DeleteAsync(string tenant, string marker)
    {
        await using var cn = new NpgsqlConnection(SampleApiFactory.BusinessConnection);
        await cn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "select set_config('app.tenant_id', @t, false); delete from sales where description = @m", cn);
        cmd.Parameters.AddWithValue("t", tenant);
        cmd.Parameters.AddWithValue("m", marker);
        await cmd.ExecuteNonQueryAsync();
    }
}
