using System.Security.Claims;

namespace MultiTenancy.Tests;

public class PolicyRulesTests
{
    private static readonly MultiTenancyOptions Options = new();

    private static ClaimsPrincipal User(params Claim[] claims) =>
        new(new ClaimsIdentity(claims, "test"));

    [Fact]
    public void A_deployment_credential_has_a_cell_the_read_scope_and_no_tenant()
    {
        var credential = User(new Claim("cell_id", "bodega"), new Claim("scope", "catalog:read"));
        Assert.True(PolicyRules.IsDeploymentCredential(credential, Options));
    }

    [Fact]
    public void A_user_token_is_never_a_deployment_credential_even_with_a_cell_and_the_scope()
    {
        var user = User(new Claim("tenant_id", "5617"), new Claim("cell_id", "bodega"), new Claim("scope", "catalog:read"));
        Assert.False(PolicyRules.IsDeploymentCredential(user, Options));
    }

    [Fact]
    public void A_credential_without_the_read_scope_or_without_a_cell_is_refused()
    {
        Assert.False(PolicyRules.IsDeploymentCredential(User(new Claim("cell_id", "bodega")), Options));
        Assert.False(PolicyRules.IsDeploymentCredential(User(new Claim("scope", "catalog:read")), Options));
        Assert.False(PolicyRules.IsDeploymentCredential(User(new Claim("cell_id", " "), new Claim("scope", "catalog:read")), Options));
    }

    [Fact]
    public void Scopes_can_come_space_separated_or_as_one_claim_each()
    {
        Assert.True(PolicyRules.IsDeploymentCredential(
            User(new Claim("cell_id", "b"), new Claim("scope", "openid catalog:read")), Options));
        Assert.True(PolicyRules.IsDeploymentCredential(
            User(new Claim("cell_id", "b"), new Claim("scope", "openid"), new Claim("scope", "catalog:read")), Options));
        Assert.False(PolicyRules.IsDeploymentCredential(
            User(new Claim("cell_id", "b"), new Claim("scope", "catalog:readwrite")), Options));   // no partial matches
    }

    [Fact]
    public void Only_a_deployment_credential_with_the_allocate_scope_can_lease_ids()
    {
        Assert.True(PolicyRules.IsAllocator(User(new Claim("cell_id", "comidas"), new Claim("scope", "catalog:allocate")), Options));
        // the read scope is not enough, and neither is the allocate scope without a cell
        Assert.False(PolicyRules.IsAllocator(User(new Claim("cell_id", "comidas"), new Claim("scope", "catalog:read")), Options));
        Assert.False(PolicyRules.IsAllocator(User(new Claim("scope", "catalog:allocate")), Options));
        // a user token never leases IDs
        Assert.False(PolicyRules.IsAllocator(
            User(new Claim("tenant_id", "5617"), new Claim("cell_id", "comidas"), new Claim("scope", "catalog:allocate")), Options));
    }

    [Fact]
    public void Only_an_operator_without_a_tenant_can_sync()
    {
        Assert.True(PolicyRules.IsOperator(User(new Claim("scope", "catalog:sync")), Options));
        Assert.False(PolicyRules.IsOperator(User(new Claim("tenant_id", "5617"), new Claim("scope", "catalog:sync")), Options));
        Assert.False(PolicyRules.IsOperator(User(new Claim("sub", "someone")), Options));
        Assert.False(PolicyRules.IsOperator(User(new Claim("scope", "catalog:read")), Options));
    }
}

public class ConnectionStringGuardTests
{
    private const string Good = "Host=db;Database=business;Username=app_business;Password=x";

    [Fact]
    public void A_normal_connection_string_passes() => ConnectionStringGuard.Check(Good, "Business");

    [Theory]
    [InlineData("Multiplexing=true")]
    [InlineData("multiplexing = True")]
    [InlineData("Multiplexing=yes")]
    public void Multiplexing_is_refused(string option) =>
        Assert.Throws<InvalidOperationException>(() => ConnectionStringGuard.Check($"{Good};{option}", "Business"));

    [Theory]
    [InlineData("No Reset On Close=true")]
    [InlineData("NoResetOnClose=true")]
    [InlineData("no_reset_on_close = 1")]
    public void No_reset_on_close_is_refused(string option) =>
        Assert.Throws<InvalidOperationException>(() => ConnectionStringGuard.Check($"{Good};{option}", "Business"));

    [Fact]
    public void Turning_them_off_explicitly_is_fine() =>
        ConnectionStringGuard.Check($"{Good};Multiplexing=false;No Reset On Close=false", "Business");
}

public class IdPoolRulesTests
{
    [Theory]
    [InlineData(1000, 20, 200)]
    [InlineData(50, 20, 10)]
    [InlineData(10, 5, 1)]      // never below one
    [InlineData(1000, 0, 1)]
    [InlineData(1000, 150, 1000)] // percentage is capped at 100
    public void The_low_stock_threshold_is_a_percentage_of_the_lease(int leaseSize, int percent, int expected)
    {
        var o = new IdAllocatorOptions { LeaseSize = leaseSize, LowStockPercent = percent };
        Assert.Equal(expected, IdPoolRules.LowStockThreshold(o));
    }

    [Fact]
    public void The_pool_needs_a_refill_only_below_the_threshold()
    {
        var o = new IdAllocatorOptions { LeaseSize = 1000, LowStockPercent = 20 };
        Assert.True(IdPoolRules.NeedsRefill(199, o));
        Assert.False(IdPoolRules.NeedsRefill(200, o));
        Assert.True(IdPoolRules.NeedsRefill(0, o));
    }
}
