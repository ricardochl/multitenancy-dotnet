using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace MultiTenancy.E2E;

/// <summary>Tokens like the real login would issue. Same key, issuer and audience as sample appsettings.json.</summary>
public static class Tokens
{
    private const string Key = "sample-only-replace-with-a-secrets-manager-0123456789";
    private const string Issuer = "sample-login";
    private const string Audience = "sample-api-central";

    /// <summary>A token with exactly the lifetime and audience asked for, to test what the API refuses.</summary>
    public static string Mint(IEnumerable<Claim> claims, TimeSpan lifetime, string audience = Audience)
    {
        var now = DateTime.UtcNow;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Issuer = Issuer,
            Audience = audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = now + lifetime,
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256),
        });
    }

    public static string User(string tenant, TimeSpan? lifetime = null, string audience = Audience) =>
        Mint([new Claim("tenant_id", tenant), new Claim("sub", "e2e-user")], lifetime ?? TimeSpan.FromMinutes(30), audience);

    /// <summary>A token with no tenant: an operator (catalog:sync) or a deployment credential.</summary>
    public static string Operator() =>
        Mint([new Claim("scope", "catalog:sync"), new Claim("sub", "e2e-operator")], TimeSpan.FromMinutes(30));

    public static HttpClient As(this HttpClient client, string token)
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>A new client of the same API with its own token, so each test acts as one user.</summary>
    public static HttpClient ClientFor(this SampleApiFactory factory, string token) => factory.CreateClient().As(token);
}
