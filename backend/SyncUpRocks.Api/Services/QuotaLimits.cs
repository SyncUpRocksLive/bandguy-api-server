using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Options;
using SyncUpRocks.Data.Access.Account;
using SyncUpRocks.Data.Access.Quotas;

namespace SyncUpRocks.Api.Services;

/// <summary>
/// Resolves the limits charged to a quota subject. The tier lives in app.entitlements, not in the auth ticket, so a
/// downgrade takes effect without a re-login; the lookup is cached briefly and can be invalidated on entitlement writes.
/// </summary>
public sealed class QuotaLimits(
    HybridCache cache,
    IEntitlementService entitlements,
    IOptionsMonitor<TierLimitsOptions> options,
    ILogger<QuotaLimits> logger)
{
    private static readonly HybridCacheEntryOptions CacheOptions = new()
    {
        Expiration = TimeSpan.FromSeconds(60)
    };

    /// <summary>
    /// Effective tier name: an entitlement naming a tier that is not configured in appsettings degrades to the default
    /// tier instead of breaking the request, so the reported name always matches the limits actually applied.
    /// </summary>
    public async Task<string> GetTierName(QuotaSubject subject, CancellationToken cancellationToken = default)
    {
        var tierName = await cache.GetOrCreateAsync(
            CacheKey(subject),
            async cancel => await entitlements.GetActiveTier(subject, cancel) ?? TierLimitsOptions.DefaultTierName,
            CacheOptions,
            cancellationToken: cancellationToken);

        if (options.CurrentValue.Find(subject.Kind, tierName) is not null)
            return tierName;

        logger.LogWarning(
            "No {SubjectKind} limits configured for tier '{Tier}'; using '{DefaultTier}'.",
            subject.Kind,
            tierName,
            TierLimitsOptions.DefaultTierName);

        return TierLimitsOptions.DefaultTierName;
    }

    public async Task<TierQuotaOptions> GetLimits(QuotaSubject subject, CancellationToken cancellationToken = default) =>
        ForTier(subject.Kind, await GetTierName(subject, cancellationToken));

    /// <summary>All configured tiers for a subject kind, in appsettings order, for tier comparisons.</summary>
    public IReadOnlyDictionary<string, TierQuotaOptions> TiersFor(QuotaSubjectKind kind) =>
        options.CurrentValue.For(kind);

    public TierQuotaOptions ForTier(QuotaSubjectKind kind, string? tierName)
    {
        return options.CurrentValue.Find(kind, tierName)
            ?? options.CurrentValue.Find(kind, TierLimitsOptions.DefaultTierName)
            ?? throw new InvalidOperationException(
                $"No {kind} limits are configured for tier '{TierLimitsOptions.DefaultTierName}'.");
    }

    public ValueTask Invalidate(QuotaSubject subject) => cache.RemoveAsync(CacheKey(subject));

    private static string CacheKey(QuotaSubject subject) => $"QuotaTier::{subject}";
}
