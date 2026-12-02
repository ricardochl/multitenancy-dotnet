using System.Security.Cryptography;
using System.Text;

namespace MultiTenancy;

/// <summary>A row of catalog.feature_flags.</summary>
public sealed record FeatureFlag(
    string Key,
    bool DefaultOn,
    int Percentage,
    IReadOnlySet<int> Tiers,
    IReadOnlySet<string> Plans,
    bool KillSwitch);

/// <summary>
/// All flag rules at a point in time. Immutable: when the tables change, a new instance
/// is built and swapped in whole.
/// </summary>
public sealed class FeatureFlagRules
{
    private readonly IReadOnlyDictionary<string, FeatureFlag> _flags;
    private readonly IReadOnlyDictionary<(string Key, long TenantId), bool> _overrides;

    public FeatureFlagRules(
        IReadOnlyDictionary<string, FeatureFlag> flags,
        IReadOnlyDictionary<(string Key, long TenantId), bool> overrides)
    {
        _flags = flags;
        _overrides = overrides;
    }

    public static FeatureFlagRules Empty { get; } =
        new(new Dictionary<string, FeatureFlag>(), new Dictionary<(string, long), bool>());

    public IEnumerable<string> Keys => _flags.Keys;

    /// <summary>Flag definitions, to export the rules (for example, to a dedicated deployment).</summary>
    public IEnumerable<FeatureFlag> Definitions => _flags.Values;

    /// <summary>Per-tenant overrides, to export the rules.</summary>
    public IReadOnlyDictionary<(string Key, long TenantId), bool> Overrides => _overrides;

    /// <summary>
    /// Order: kill switch → tenant override → tier or plan → percentage → default.
    /// An unknown flag is false.
    /// </summary>
    public bool Evaluate(string key, long tenantId, TenantTier tier, string plan)
    {
        if (!_flags.TryGetValue(key, out var f)) return false;
        if (f.KillSwitch) return false;
        if (_overrides.TryGetValue((key, tenantId), out var forced)) return forced;
        if (f.Tiers.Contains((int)tier)) return true;
        if (f.Plans.Contains(plan)) return true;
        if (f.Percentage > 0 && Bucket(key, tenantId) < f.Percentage) return true;
        return f.DefaultOn;
    }

    /// <summary>
    /// A number from 0 to 99 that never changes for the same flag and tenant, so raising a
    /// rollout from 10 % to 20 % keeps the first 10 % on. Never string.GetHashCode(): it changes
    /// between processes.
    /// </summary>
    public static int Bucket(string key, long tenantId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{key}:{tenantId}"));
        return (int)(BitConverter.ToUInt32(hash, 0) % 100);
    }
}
