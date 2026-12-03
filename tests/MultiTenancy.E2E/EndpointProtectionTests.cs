using System.Net;

namespace MultiTenancy.E2E;

/// <summary>Who may call the operational endpoints. None of these reaches a database.</summary>
public class EndpointProtectionTests(SampleApiFactory factory) : IClassFixture<SampleApiFactory>
{
    [Fact]
    public async Task Health_live_answers_without_a_token()
    {
        var response = await factory.CreateClient().GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Health_ready_answers_when_the_catalog_is_loaded()
    {
        var response = await factory.CreateClient().GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task The_catalog_sync_refuses_a_request_with_no_token()
    {
        var response = await factory.CreateClient().PostAsync("/catalog/sync", null);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_user_of_a_tenant_cannot_force_a_catalog_sync()
    {
        var client = factory.ClientFor(Tokens.User(SampleApiFactory.SharedTenant));
        var response = await client.PostAsync("/catalog/sync", null);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_user_of_a_tenant_cannot_download_the_central_catalog()
    {
        var client = factory.ClientFor(Tokens.User(SampleApiFactory.SharedTenant));
        var response = await client.GetAsync("/catalog");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task An_operator_token_is_not_enough_to_download_the_central_catalog()
    {
        // The operator has catalog:sync, not catalog:read, and no cell_id.
        var response = await factory.ClientFor(Tokens.Operator()).GetAsync("/catalog");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
