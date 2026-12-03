using System.Net.Http.Json;
using System.Text.Json;

namespace MultiTenancy.E2E;

/// <summary>The backend decides the flag per tenant, whatever the frontend shows. No database needed.</summary>
public class FeatureFlagTests(SampleApiFactory factory) : IClassFixture<SampleApiFactory>
{
    private static async Task<string> CloseMessageAsync(HttpClient client)
    {
        var response = await client.PostAsync("/cash-register/close", null);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString()!;
    }

    [Fact]
    public async Task A_tenant_with_the_override_runs_the_new_flow()
    {
        var message = await CloseMessageAsync(factory.ClientFor(Tokens.User(SampleApiFactory.SharedTenant)));
        Assert.StartsWith("NEW closing flow", message);
    }

    [Fact]
    public async Task A_tenant_without_the_override_runs_the_current_flow()
    {
        var message = await CloseMessageAsync(factory.ClientFor(Tokens.User(SampleApiFactory.OtherTenant)));
        Assert.StartsWith("CURRENT closing flow", message);
    }

    [Fact]
    public async Task The_context_the_frontend_receives_carries_the_same_decision()
    {
        var on = await factory.ClientFor(Tokens.User(SampleApiFactory.SharedTenant)).GetFromJsonAsync<JsonElement>("/me/context");
        var off = await factory.ClientFor(Tokens.User(SampleApiFactory.OtherTenant)).GetFromJsonAsync<JsonElement>("/me/context");

        Assert.True(on.GetProperty("flags").GetProperty("new_cash_close").GetBoolean());
        Assert.False(off.GetProperty("flags").GetProperty("new_cash_close").GetBoolean());
    }
}
