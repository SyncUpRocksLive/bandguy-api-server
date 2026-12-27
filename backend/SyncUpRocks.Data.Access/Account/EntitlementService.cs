using Dapper;
using Microsoft.Extensions.Options;
using Npgsql;
using SyncUpRocks.Data.Access.Quotas;

namespace SyncUpRocks.Data.Access.Account;

public interface IEntitlementService
{
    /// <summary>
    /// Active tier name for the subject, or null when nothing is active and the default tier applies. Tier is read from
    /// the database rather than the auth ticket so upgrades and downgrades take effect without a re-login.
    /// </summary>
    Task<string?> GetActiveTier(QuotaSubject subject, CancellationToken cancellationToken = default);

    /// <summary>Resolve an account by numeric id, external uuid, username or email. Null when nothing matches.</summary>
    Task<EntitlementMusician?> ResolveMusician(string who, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<EntitlementRecord>> ListForMusician(long musicianId, CancellationToken cancellationToken = default);

    /// <summary>Create the active entitlement for the subject+plan, or update the existing active one.</summary>
    Task<EntitlementRecord> Grant(EntitlementGrant grant, CancellationToken cancellationToken = default);

    /// <summary>Cancel the active entitlement(s) for the musician; empty when there was nothing to cancel.</summary>
    Task<IReadOnlyList<EntitlementRecord>> Revoke(long musicianId, string? plan, string? changedBy, string? reason, CancellationToken cancellationToken = default);
}

public sealed record EntitlementMusician(long Id, string Username, string Email, Guid ExternalUuid);

public sealed record EntitlementRecord(
    long Id,
    string Plan,
    string Tier,
    string Status,
    int? Seats,
    DateTimeOffset ValidFrom,
    DateTimeOffset? ValidTo,
    string? ChangedBy,
    string? Reason);

/// <summary>Row shape Dapper materialises; converted to <see cref="EntitlementRecord"/> below.</summary>
internal sealed class EntitlementRow
{
    public long Id { get; set; }
    public string Plan { get; set; } = "";
    public string Tier { get; set; } = "";
    public string Status { get; set; } = "";
    public int? Seats { get; set; }
    public DateTime ValidFrom { get; set; }
    public DateTime? ValidTo { get; set; }
    public string? ChangedBy { get; set; }
    public string? Reason { get; set; }

    public EntitlementRecord ToRecord() => new(
        Id,
        Plan,
        Tier,
        Status,
        Seats,
        new DateTimeOffset(DateTime.SpecifyKind(ValidFrom, DateTimeKind.Utc)),
        ValidTo is null ? null : new DateTimeOffset(DateTime.SpecifyKind(ValidTo.Value, DateTimeKind.Utc)),
        ChangedBy,
        Reason);
}

public sealed record EntitlementGrant(
    long MusicianId,
    string Tier,
    string Plan,
    int? Seats,
    DateTimeOffset? ValidTo,
    string? ChangedBy,
    string? Reason);

public class EntitlementService(IOptionsMonitor<ConnectionStrings> connectionMonitor) : IEntitlementService
{
    private const string ActiveEntitlementSql = """
        SELECT tier
        FROM app.entitlements
        WHERE status = 'active'
          AND valid_from <= NOW()
          AND (valid_to IS NULL OR valid_to > NOW())
        """;

    private const string ResolveMusicianSql = """
        SELECT id AS Id, username AS Username, email AS Email, external_uuid AS ExternalUuid
        FROM app.musicians
        WHERE id::text = @Who
           OR external_uuid::text = @Who
           OR LOWER(username) = LOWER(@Who)
           OR LOWER(email) = LOWER(@Who)
        ORDER BY id
        LIMIT 2
        """;

    private const string ListSql = """
        SELECT id AS Id, plan AS Plan, tier AS Tier, status AS Status, seats AS Seats,
               valid_from AS ValidFrom, valid_to AS ValidTo, changed_by AS ChangedBy, reason AS Reason
        FROM app.entitlements
        WHERE musician_id = @MusicianId
        ORDER BY status = 'active' DESC, valid_from DESC, id DESC
        """;

    // Conflict target mirrors uq_entitlement_musician_plan, which only covers active rows.
    private const string GrantSql = """
        INSERT INTO app.entitlements (musician_id, plan, tier, status, seats, valid_from, valid_to, changed_by, reason)
        VALUES (@MusicianId, @Plan, @Tier, 'active', @Seats, NOW(), @ValidTo, @ChangedBy, @Reason)
        ON CONFLICT (musician_id, plan) WHERE musician_id IS NOT NULL AND status = 'active'
        DO UPDATE SET
            tier = EXCLUDED.tier,
            seats = EXCLUDED.seats,
            valid_from = NOW(),
            valid_to = EXCLUDED.valid_to,
            changed_by = EXCLUDED.changed_by,
            reason = EXCLUDED.reason
        RETURNING id AS Id, plan AS Plan, tier AS Tier, status AS Status, seats AS Seats,
                  valid_from AS ValidFrom, valid_to AS ValidTo, changed_by AS ChangedBy, reason AS Reason
        """;

    private const string RevokeSql = """
        UPDATE app.entitlements
        SET status = 'cancelled', valid_to = NOW(), changed_by = @ChangedBy, reason = @Reason
        WHERE musician_id = @MusicianId
          AND status = 'active'
          AND (@Plan IS NULL OR plan = @Plan)
        RETURNING id AS Id, plan AS Plan, tier AS Tier, status AS Status, seats AS Seats,
                  valid_from AS ValidFrom, valid_to AS ValidTo, changed_by AS ChangedBy, reason AS Reason
        """;

    public async Task<string?> GetActiveTier(QuotaSubject subject, CancellationToken cancellationToken = default)
    {
        using var conn = new NpgsqlConnection(connectionMonitor.CurrentValue.BandguyDatabase);

        var sql = subject.IsBand
            ? $"{ActiveEntitlementSql} AND band_id = @SubjectId ORDER BY valid_from DESC, id DESC LIMIT 1"
            : $"{ActiveEntitlementSql} AND musician_id = @SubjectId ORDER BY valid_from DESC, id DESC LIMIT 1";

        return await conn.ExecuteScalarAsync<string?>(new CommandDefinition(
            sql,
            new { SubjectId = subject.Id },
            cancellationToken: cancellationToken));
    }

    public async Task<EntitlementMusician?> ResolveMusician(string who, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(who))
            return null;

        using var conn = new NpgsqlConnection(connectionMonitor.CurrentValue.BandguyDatabase);

        var matches = await conn.QueryAsync<EntitlementMusician>(new CommandDefinition(
            ResolveMusicianSql,
            new { Who = who.Trim() },
            cancellationToken: cancellationToken));

        var found = matches.ToList();
        return found.Count == 1 ? found[0] : null;
    }

    public async Task<IReadOnlyList<EntitlementRecord>> ListForMusician(long musicianId, CancellationToken cancellationToken = default)
    {
        using var conn = new NpgsqlConnection(connectionMonitor.CurrentValue.BandguyDatabase);

        var rows = await conn.QueryAsync<EntitlementRow>(new CommandDefinition(
            ListSql,
            new { MusicianId = musicianId },
            cancellationToken: cancellationToken));

        return rows.Select(row => row.ToRecord()).ToList();
    }

    public async Task<EntitlementRecord> Grant(EntitlementGrant grant, CancellationToken cancellationToken = default)
    {
        using var conn = new NpgsqlConnection(connectionMonitor.CurrentValue.BandguyDatabase);

        var row = await conn.QuerySingleAsync<EntitlementRow>(new CommandDefinition(
            GrantSql,
            new
            {
                grant.MusicianId,
                grant.Plan,
                grant.Tier,
                grant.Seats,
                ValidTo = grant.ValidTo?.UtcDateTime,
                grant.ChangedBy,
                grant.Reason
            },
            cancellationToken: cancellationToken));

        return row.ToRecord();
    }

    public async Task<IReadOnlyList<EntitlementRecord>> Revoke(
        long musicianId,
        string? plan,
        string? changedBy,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        using var conn = new NpgsqlConnection(connectionMonitor.CurrentValue.BandguyDatabase);

        var rows = await conn.QueryAsync<EntitlementRow>(new CommandDefinition(
            RevokeSql,
            new { MusicianId = musicianId, Plan = string.IsNullOrWhiteSpace(plan) ? null : plan, ChangedBy = changedBy, Reason = reason },
            cancellationToken: cancellationToken));

        return rows.Select(row => row.ToRecord()).ToList();
    }
}
