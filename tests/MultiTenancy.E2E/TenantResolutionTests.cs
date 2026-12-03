using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace MultiTenancy.E2E;

/// <summary>
/// The whole pipeline over HTTP: token → authentication → middleware → catalog. None of these tests
/// reaches the business database, so they run with no PostgreSQL.
/// </summary>
public class TenantResolutionTests(SampleApiFactory factory) : IClassFixture<SampleApiFactory>
{
    [Fact]
    public async Task Without_a_token_the_API_answers_401()
    {
        var response = await factory.CreateClient().GetAsync("/sales");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_token_for_another_deployment_answers_401()
    {
        var token = Tokens.User(SampleApiFactory.SharedTenant, audience: "sample-api-bodega");
        var response = await factory.ClientFor(token).GetAsync("/me/context");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_token_that_lives_longer_than_the_deployment_accepts_answers_401()
    {
        var token = Tokens.User(SampleApiFactory.SharedTenant, lifetime: TimeSpan.FromHours(3));
        var response = await factory.ClientFor(token).GetAsync("/me/context");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task The_tenant_comes_from_the_token_and_the_context_describes_it()
    {
        var response = await factory.ClientFor(Tokens.User(SampleApiFactory.SharedTenant)).GetAsync("/me/context");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(5617, body.GetProperty("tenantId").GetInt64());
        Assert.Equal("Fogon Grill", body.GetProperty("name").GetString());
        Assert.Equal("pro", body.GetProperty("plan").GetString());
    }

    [Fact]
    public async Task A_tenant_in_the_query_string_or_a_header_is_ignored()
    {
        var client = factory.ClientFor(Tokens.User(SampleApiFactory.SharedTenant));
        client.DefaultRequestHeaders.Add("X-Tenant-Id", SampleApiFactory.OtherTenant);

        var response = await client.GetAsync($"/me/context?tenant_id={SampleApiFactory.OtherTenant}&tenant={SampleApiFactory.OtherTenant}");

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(5617, body.GetProperty("tenantId").GetInt64());
    }

    [Fact]
    public async Task An_unknown_tenant_answers_403()
    {
        var response = await factory.ClientFor(Tokens.User("123456")).GetAsync("/me/context");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_tenant_that_is_not_a_number_answers_403()
    {
        var response = await factory.ClientFor(Tokens.User("abc")).GetAsync("/me/context");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_suspended_tenant_is_cut_off_even_with_a_valid_token()
    {
        var response = await factory.ClientFor(Tokens.User(SampleApiFactory.SuspendedTenant)).GetAsync("/me/context");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_tenant_whose_database_is_missing_from_the_catalog_answers_403_not_500()
    {
        var response = await factory.ClientFor(Tokens.User(SampleApiFactory.NoDatabaseTenant)).GetAsync("/me/context");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_migrating_tenant_can_read_but_not_write()
    {
        var client = factory.ClientFor(Tokens.User(SampleApiFactory.MigratingTenant));

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/me/context")).StatusCode);

        var write = await client.PostAsJsonAsync("/sales", new { description = "during the move", amount = 1 });
        Assert.Equal(HttpStatusCode.Locked, write.StatusCode);
    }

    [Fact]
    public async Task A_token_with_no_tenant_gets_no_context()
    {
        var response = await factory.ClientFor(Tokens.Operator()).GetAsync("/me/context");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_tenant_of_another_deployment_gets_421_with_the_address_of_its_own()
    {
        // The catalog says the tenant's database lives in cell "local"; this deployment is cell "central".
        await using var central = new SampleApiFactory(cellId: "central");

        var response = await central.ClientFor(Tokens.User(SampleApiFactory.SharedTenant)).GetAsync("/me/context");

        Assert.Equal(HttpStatusCode.MisdirectedRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(SampleApiFactory.CentralApiUrl, body.GetProperty("apiUrl").GetString());
    }
}
