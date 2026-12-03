using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using MultiTenancy;
using Sample.Api;

var builder = WebApplication.CreateBuilder(args);
var signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(builder.Configuration["Jwt:Key"]!));

// Each deployment has its OWN audience (and, in production, its own signing key): a token issued for
// the central API is not valid in a dedicated deployment, and the other way around.
var issuer = builder.Configuration["Jwt:Issuer"]!;
var audience = builder.Configuration["Jwt:Audience"]!;

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.MapInboundClaims = false; // keep "tenant_id" and "sub" as they are
        o.TokenValidationParameters = new()
        {
            ValidateIssuer = true,
            ValidIssuer = issuer,
            ValidateAudience = true,
            ValidAudience = audience,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(30),
            IssuerSigningKey = signingKey,
        };
    });
builder.Services.AddAuthorization();
// Only the origins, headers and methods the app needs. In production, the real origins of the frontend.
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
    .WithOrigins(builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? ["http://localhost:4200"])
    .WithHeaders("Authorization", "Content-Type")
    .WithMethods("GET", "POST")));

// ── MultiTenancy: this is everything an API registers ────────────────────────
builder.Services.AddMultiTenancy(builder.Configuration, o => o.ApplicationName = "sample-api");
builder.Services.AddDbContext<BusinessDb>((sp, o) => o.UseNpgsql().AddMultiTenancyInterceptors(sp));
// ─────────────────────────────────────────────────────────────────────────────

var app = builder.Build();
app.UseCors();
app.UseAuthentication();
app.UseMultiTenancy();      // after UseAuthentication
app.UseAuthorization();

app.MapTenantContext();     // GET /me/context for the frontend
app.MapTenantHealthChecks(); // /health/live: the process is up · /health/ready: it knows its tenants

// Central side of tier 3: dedicated deployments download the catalog of their cell from here.
// Only a deployment credential (cell_id claim + catalog:read scope, no tenant) gets in.
app.MapCatalogEndpoint();   // GET /catalog and /catalog/version, filtered by the cell_id claim

// Sync this deployment's catalog now. Only an operator (catalog:sync scope, no tenant) gets in.
app.MapCatalogSync();       // POST /catalog/sync[?force=true]

var api = app.MapGroup("").RequireAuthorization();

// EF Core: the interceptor points to the tenant's database and sets app.tenant_id; RLS filters.
api.MapGet("/sales", (BusinessDb db) =>
    db.Sales.OrderByDescending(s => s.SoldAt)
        .Select(s => new { s.Id, s.Description, s.Amount, s.SoldAt })
        .ToListAsync());

api.MapPost("/sales", async (NewSale body, BusinessDb db) =>
{
    // The body has no tenant: BusinessDb.SaveChangesAsync sets it from the context.
    var sale = new Sale { Description = body.Description, Amount = body.Amount };
    db.Sales.Add(sale);
    await db.SaveChangesAsync();
    return Results.Created($"/sales/{sale.Id}", new { sale.Id });
});

// Without EF Core (Dapper, plain Npgsql): the connection comes from the library, never from new NpgsqlConnection.
api.MapGet("/sales/summary", async (ITenantConnections connections) =>
{
    await using var cn = await connections.OpenAsync();
    await using var cmd = cn.CreateCommand();
    cmd.CommandText = "select count(*), coalesce(sum(amount), 0) from sales"; // no WHERE: RLS filters
    await using var r = await cmd.ExecuteReaderAsync();
    await r.ReadAsync();
    return new { count = r.GetInt64(0), total = r.GetDecimal(1) };
});

// Feature flag: the backend decides even if the frontend already hid the button.
api.MapPost("/cash-register/close", (TenantContext t, IFeatureFlags flags) =>
    flags.IsEnabled("new_cash_close", t)
        ? new { message = $"NEW closing flow ran for {t.Name}" }
        : new { message = $"CURRENT closing flow ran for {t.Name}" });

// Background job: capture the tenant id and open a scope of its own.
api.MapPost("/reports", (TenantContext t, ITenantScopeFactory scopes, ILogger<Program> log) =>
{
    var tenantId = t.TenantId;
    _ = Task.Run(async () =>
    {
        await using var scope = scopes.Create(tenantId);
        var db = scope.ServiceProvider.GetRequiredService<BusinessDb>();
        var total = await db.Sales.SumAsync(s => s.Amount);
        log.LogInformation("Report for tenant {TenantId}: total {Total}", tenantId, total);
    });
    return Results.Accepted();
});

// Sample only: issues tokens like the real login, a deployment credential and an operator would.
// Off unless Sample:DevTokens is true (set only in the sample's Development, Tier3 and CustomerHosted
// settings). It is a token factory: never enable it in an environment anyone else can reach.
if (builder.Configuration.GetValue<bool>("Sample:DevTokens"))
{
    if (app.Environment.IsProduction())
        throw new InvalidOperationException("Sample:DevTokens cannot be enabled in Production.");
    app.Logger.LogWarning("Sample:DevTokens is ON: anyone who can reach this API can mint tokens. Local use only.");

    string Mint(Claim[] claims, TimeSpan lifetime)
    {
        var now = DateTime.UtcNow;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Issuer = issuer,
            Audience = audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = now + lifetime,
            SigningCredentials = new SigningCredentials(signingKey, SecurityAlgorithms.HmacSha256),
        });
    }

    // A user of a tenant. Short-lived: a token cannot be revoked, so it must expire soon.
    app.MapGet("/dev/token", (long tenant) =>
        new { token = Mint([new Claim("tenant_id", tenant.ToString()), new Claim("sub", "demo-user")], TimeSpan.FromMinutes(55)) });

    // Credential of a dedicated deployment to read the central catalog of its cell.
    app.MapGet("/dev/catalog-token", (string cell) =>
        new { token = Mint([new Claim("cell_id", cell), new Claim("scope", "catalog:read"), new Claim("sub", $"deployment-{cell}")], TimeSpan.FromDays(30)) });

    // An operator of the team: may force a catalog sync.
    app.MapGet("/dev/operator-token", () =>
        new { token = Mint([new Claim("scope", "catalog:sync"), new Claim("sub", "operator")], TimeSpan.FromHours(1)) });
}

app.Run();

record NewSale(string Description, decimal Amount);

// Lets the e2e tests (tests/MultiTenancy.E2E) start this API in memory with WebApplicationFactory<Program>.
public partial class Program;
