using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SyncUpRocks.Api.Security;
using SyncUpRocks.Api.Services;
using SyncUpRocks.Data.Access.Account;
using SyncUpRocks.Data.Access.Quotas;

namespace SyncUpRocks.Api.Controllers.Admin;

public sealed record TierAdminMusician(long Id, string Username, string Email, string ExternalUuid);

public sealed record TierAdminEntitlement(
    long Id,
    string Plan,
    string Tier,
    string Status,
    int? Seats,
    DateTimeOffset ValidFrom,
    DateTimeOffset? ValidTo,
    string? ChangedBy,
    string? Reason);

public sealed record TierAdminView(
    TierAdminMusician Musician,
    string EffectiveTier,
    TierAdminEntitlement[] Entitlements);

public sealed record TierAdminGrantRequest(string Tier, string? Plan, int? Seats, DateTimeOffset? Until, string? Reason);

/// <summary>
/// Operator surface for quota tiers, used by local tooling rather than the browser. Authenticated by the
/// <see cref="TierAdminAuthenticationHandler"/> scheme: a short-lived token signed with the jam signing key but with
/// the <see cref="ApiTokens.TierAdminAudience"/> audience, so no cookie, session or jam ticket can reach it.
/// </summary>
[ApiController]
[Route("api/admin/tiers")]
[Authorize(Policy = AuthPolicies.TierAdmin, AuthenticationSchemes = TierAdminAuthenticationHandler.SchemeName)]
public class TierAdminController(
    IEntitlementService entitlements,
    QuotaLimits quotaLimits,
    ILogger<TierAdminController> logger) : ControllerBase
{
    [HttpGet("{who}")]
    public async Task<ActionResult<ApiResponseBase<TierAdminView>>> Get(string who, CancellationToken cancellationToken)
    {
        var musician = await entitlements.ResolveMusician(who, cancellationToken);
        if (musician is null)
            return NotFound(new ApiResponseDefault(false, $"No single account matches '{who}'."));

        var subject = QuotaSubject.Musician(musician.Id);
        var view = new TierAdminView(
            ToWire(musician),
            await EffectiveTier(subject, cancellationToken),
            (await entitlements.ListForMusician(musician.Id, cancellationToken)).Select(ToWire).ToArray());

        return Ok(new ApiResponseBase<TierAdminView>(true, view));
    }

    [HttpPost("{who}")]
    public async Task<ActionResult<ApiResponseBase<TierAdminView>>> Grant(
        string who,
        [FromBody] TierAdminGrantRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Tier))
            return BadRequest(new ApiResponseDefault(false, "A tier name is required."));

        var musician = await entitlements.ResolveMusician(who, cancellationToken);
        if (musician is null)
            return NotFound(new ApiResponseDefault(false, $"No single account matches '{who}'."));

        var seats = request.Seats is > 0 ? request.Seats : null;
        var plan = string.IsNullOrWhiteSpace(request.Plan)
            ? $"{(seats is null ? "comp" : "band")}_{request.Tier.Trim().ToLowerInvariant()}"
            : request.Plan.Trim();

        var granted = await entitlements.Grant(new EntitlementGrant(
            musician.Id,
            request.Tier.Trim(),
            plan,
            seats,
            request.Until,
            Operator,
            request.Reason), cancellationToken);

        var subject = QuotaSubject.Musician(musician.Id);
        await Invalidate(subject, "grant", musician, granted.Tier, cancellationToken);

        var view = new TierAdminView(
            ToWire(musician),
            await EffectiveTier(subject, cancellationToken),
            (await entitlements.ListForMusician(musician.Id, cancellationToken)).Select(ToWire).ToArray());

        return Ok(new ApiResponseBase<TierAdminView>(true, view));
    }

    [HttpDelete("{who}")]
    public async Task<ActionResult<ApiResponseBase<TierAdminView>>> Revoke(
        string who,
        CancellationToken cancellationToken,
        string? plan = null,
        string? reason = null)
    {
        var musician = await entitlements.ResolveMusician(who, cancellationToken);
        if (musician is null)
            return NotFound(new ApiResponseDefault(false, $"No single account matches '{who}'."));

        var revoked = await entitlements.Revoke(musician.Id, plan, Operator, reason, cancellationToken);

        var subject = QuotaSubject.Musician(musician.Id);
        if (revoked.Count > 0)
            await Invalidate(subject, "revoke", musician, string.Join(",", revoked.Select(row => row.Plan)), cancellationToken);

        var view = new TierAdminView(
            ToWire(musician),
            await EffectiveTier(subject, cancellationToken),
            (await entitlements.ListForMusician(musician.Id, cancellationToken)).Select(ToWire).ToArray());

        return Ok(new ApiResponseBase<TierAdminView>(true, view));
    }

    /// <summary>Read the tier straight from the database: the admin view must never show a cached answer.</summary>
    private async Task<string> EffectiveTier(QuotaSubject subject, CancellationToken cancellationToken) =>
        await entitlements.GetActiveTier(subject, cancellationToken) ?? TierLimitsOptions.DefaultTierName;

    /// <summary>
    /// Drop the cached tier so the change applies on the caller's next request instead of after the quota cache TTL.
    /// </summary>
    private async Task Invalidate(
        QuotaSubject subject,
        string action,
        EntitlementMusician musician,
        string tier,
        CancellationToken cancellationToken)
    {
        await quotaLimits.Invalidate(subject);

        logger.LogInformation(
            "Tier admin {Action}: operator={Operator} musician={MusicianId} username={Username} tier={Tier}",
            action,
            Operator,
            musician.Id,
            musician.Username,
            tier);
    }

    private string Operator => User.FindFirst("sub")?.Value ?? "unknown";

    private static TierAdminMusician ToWire(EntitlementMusician musician) =>
        new(musician.Id, musician.Username, musician.Email, musician.ExternalUuid.ToString());

    private static TierAdminEntitlement ToWire(EntitlementRecord record) =>
        new(record.Id, record.Plan, record.Tier, record.Status, record.Seats, record.ValidFrom, record.ValidTo, record.ChangedBy, record.Reason);
}
