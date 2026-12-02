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

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.MapInboundClaims = false; // keep "tenant_id" and "sub" as they are
        o.TokenValidationParameters = new()
        {
            ValidateIssuer = false,
            ValidateAudience = false,
            IssuerSigningKey = signingKey,
        };
    });
builder.Services.AddAuthorization();
builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
    p.WithOrigins("http://localhost:4200").AllowAnyHeader().AllowAnyMethod()));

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
app.MapHealthChecks("/health"); // unhealthy until the tenant catalog is loaded

// Central side of tier 3: dedicated deployments download the catalog of their cell from here.
app.MapCatalogEndpoint();   // GET /catalog and /catalog/version, filtered by the cell_id claim

// Sync this deployment's catalog now. In production, restrict it to operators with a policy.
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

// Sample only: issues tokens like the real login and a deployment credential would.
if (!app.Environment.IsProduction())
{
    app.MapGet("/dev/token", (long tenant) =>
    {
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity([new Claim("tenant_id", tenant.ToString()), new Claim("sub", "demo-user")]),
            Expires = DateTime.UtcNow.AddHours(8),
            SigningCredentials = new SigningCredentials(signingKey, SecurityAlgorithms.HmacSha256),
        });
        return new { token };
    });

    // Credential of a dedicated deployment to read the central catalog of its cell.
    app.MapGet("/dev/catalog-token", (string cell) =>
    {
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity([new Claim("cell_id", cell), new Claim("sub", $"deployment-{cell}")]),
            Expires = DateTime.UtcNow.AddDays(30),
            SigningCredentials = new SigningCredentials(signingKey, SecurityAlgorithms.HmacSha256),
        });
        return new { token };
    });
}

app.Run();

record NewSale(string Description, decimal Amount);
