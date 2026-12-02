namespace MultiTenancy.Tests;

public class FeatureFlagRulesTests
{
    private static FeatureFlag Flag(
        string key, bool defaultOn = false, int percentage = 0,
        int[]? tiers = null, string[]? plans = null, bool killSwitch = false) =>
        new(key, defaultOn, percentage, (tiers ?? []).ToHashSet(), (plans ?? []).ToHashSet(), killSwitch);

    private static FeatureFlagRules Rules(FeatureFlag[] flags, params (string Key, long Tenant, bool Enabled)[] overrides) =>
        new(flags.ToDictionary(f => f.Key),
            overrides.ToDictionary(o => (o.Key, o.Tenant), o => o.Enabled));

    [Fact]
    public void Unknown_flag_is_off() =>
        Assert.False(FeatureFlagRules.Empty.Evaluate("missing", 1, TenantTier.Shared, "pro"));

    [Fact]
    public void Kill_switch_wins_over_override_and_default()
    {
        var r = Rules([Flag("x", defaultOn: true, killSwitch: true)], ("x", 1, true));
        Assert.False(r.Evaluate("x", 1, TenantTier.Shared, "pro"));
    }

    [Fact]
    public void Override_wins_over_plan_and_percentage()
    {
        var r = Rules([Flag("x", percentage: 100, plans: ["pro"])], ("x", 1, false));
        Assert.False(r.Evaluate("x", 1, TenantTier.Shared, "pro"));
        Assert.True(r.Evaluate("x", 2, TenantTier.Shared, "pro"));
    }

    [Fact]
    public void By_tier()
    {
        var r = Rules([Flag("x", tiers: [4])]);
        Assert.True(r.Evaluate("x", 1, TenantTier.CustomerHosted, "basic"));
        Assert.False(r.Evaluate("x", 1, TenantTier.Shared, "basic"));
    }

    [Fact]
    public void By_plan()
    {
        var r = Rules([Flag("x", plans: ["pro"])]);
        Assert.True(r.Evaluate("x", 1, TenantTier.Shared, "pro"));
        Assert.False(r.Evaluate("x", 1, TenantTier.Shared, "basic"));
    }

    [Fact]
    public void Default_when_no_rule_applies() =>
        Assert.True(Rules([Flag("x", defaultOn: true)]).Evaluate("x", 1, TenantTier.Shared, "basic"));

    [Fact]
    public void Bucket_is_stable_and_between_0_and_99()
    {
        for (long tenant = 1; tenant <= 1000; tenant++)
        {
            var bucket = FeatureFlagRules.Bucket("x", tenant);
            Assert.InRange(bucket, 0, 99);
            Assert.Equal(bucket, FeatureFlagRules.Bucket("x", tenant));
        }
    }

    [Fact]
    public void Raising_the_percentage_never_turns_a_tenant_off()
    {
        var at10 = Rules([Flag("x", percentage: 10)]);
        var at30 = Rules([Flag("x", percentage: 30)]);
        for (long tenant = 1; tenant <= 1000; tenant++)
            if (at10.Evaluate("x", tenant, TenantTier.Shared, "basic"))
                Assert.True(at30.Evaluate("x", tenant, TenantTier.Shared, "basic"));
    }

    [Fact]
    public void Percentage_splits_roughly_as_requested()
    {
        var r = Rules([Flag("x", percentage: 25)]);
        var on = Enumerable.Range(1, 10_000).Count(t => r.Evaluate("x", t, TenantTier.Shared, "basic"));
        Assert.InRange(on, 2_200, 2_800);
    }

    [Fact]
    public void Known_bucket_values()
    {
        // Same values any other implementation computes (SQL, Python, TypeScript...).
        Assert.Equal(93, FeatureFlagRules.Bucket("new_cash_close", 5617));
        Assert.Equal(38, FeatureFlagRules.Bucket("new_cash_close", 4100));
        Assert.Equal(84, FeatureFlagRules.Bucket("new_cash_close", 7001));
    }
}
