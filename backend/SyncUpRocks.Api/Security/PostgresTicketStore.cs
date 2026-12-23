using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Npgsql;
using SyncUpRocks.Data.Access;

namespace SyncUpRocks.Api.Security;

public class PostgresTicketStore(
    IOptionsMonitor<ConnectionStrings> _connectionMonitor,
    IDataProtectionProvider _dataProtection,
    ILogger<PostgresTicketStore> _logger) : ITicketStore
{
    private static readonly TimeSpan FallbackLifetime = TimeSpan.FromDays(90);

    private const int MaxUserAgentLength = 512;

    // Same key ring as the cookies, separate purpose.
    private readonly IDataProtector _protector =
        _dataProtection.CreateProtector("SyncUpRocks.Api.Security.PostgresTicketStore", "v1");

    public async Task<string> StoreAsync(AuthenticationTicket ticket, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var key = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        await UpsertAsync(key, ticket, httpContext, cancellationToken);
        return key;
    }

    public Task RenewAsync(string key, AuthenticationTicket ticket, HttpContext httpContext, CancellationToken cancellationToken)
        => UpsertAsync(key, ticket, httpContext, cancellationToken);

    // Ticket property carrying bandguy.app.musicians.id; set in OnTokenValidated.
    public const string MusicianIdPropertyKey = "SyncUpRocks.Api.MusicianId";

    private static readonly TimeSpan RevalidateAfter = TimeSpan.FromHours(24);
    private static readonly TimeSpan TouchAfter = TimeSpan.FromHours(1);

    public const int IdleTimeoutDays = 60;

    public async Task<AuthenticationTicket?> RetrieveAsync(string key, HttpContext httpContext, CancellationToken cancellationToken)
    {
        try
        {
            await using var conn = new NpgsqlConnection(_connectionMonitor.CurrentValue.WebApiDatabase);

            var row = await conn.QuerySingleOrDefaultAsync<AuthSessionRow?>(new CommandDefinition(
                @"SELECT ticket_data  AS TicketData,
                         musician_id   AS MusicianId,
                         last_seen_at  AS LastSeenAt,
                         validated_at  AS ValidatedAt
                  FROM app.auth_sessions
                  WHERE id = @Id
                    AND expires_at > now()
                    AND last_seen_at > now() - make_interval(days => @IdleDays)",
                new { Id = key, IdleDays = IdleTimeoutDays },
                cancellationToken: cancellationToken));

            if (row is null)
                return null;

            // Throttled activity tracking; feeds the idle timeout and a future device list.
            if (row.LastSeenAt < DateTime.UtcNow.Subtract(TouchAfter))
            {
                try
                {
                    await conn.ExecuteAsync(new CommandDefinition(
                        "UPDATE app.auth_sessions SET last_seen_at = now() WHERE id = @Id",
                        new { Id = key },
                        cancellationToken: cancellationToken));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "Failed to touch auth session {SessionId}", key);
                }
            }

            // Long sessions must not outlive a disabled (or deleted) account.
            if (row.MusicianId is not null && row.ValidatedAt < DateTime.UtcNow.Subtract(RevalidateAfter))
            {
                if (!await IsUserActiveAsync(row.MusicianId.Value, cancellationToken))
                {
                    _logger.LogInformation("Signing out disabled user {MusicianId} (session {SessionId})", row.MusicianId, key);
                    await RemoveAsync(key, httpContext, cancellationToken);
                    return null;
                }

                try
                {
                    await conn.ExecuteAsync(new CommandDefinition(
                        "UPDATE app.auth_sessions SET validated_at = now() WHERE id = @Id",
                        new { Id = key },
                        cancellationToken: cancellationToken));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "Failed to mark auth session {SessionId} validated", key);
                }
            }

            try
            {
                return DeserializeTicket(_protector.Unprotect(row.TicketData));
            }
            catch (Exception ex) when (ex is CryptographicException or JsonException)
            {
                // Keys rotated or format changed: force a re-login instead of a 500.
                _logger.LogWarning(ex, "Discarding unreadable auth session {SessionId}", key);
                await RemoveAsync(key, httpContext, cancellationToken);
                return null;
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            _logger.LogError("app.auth_sessions is missing - apply the dbmate webapi migrations");
            return null;
        }
    }

    public async Task RemoveAsync(string key, HttpContext httpContext, CancellationToken cancellationToken)
    {
        try
        {
            await using var conn = new NpgsqlConnection(_connectionMonitor.CurrentValue.WebApiDatabase);
            await conn.ExecuteAsync(new CommandDefinition(
                "DELETE FROM app.auth_sessions WHERE id = @Id",
                new { Id = key },
                cancellationToken: cancellationToken));
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            _logger.LogError("app.auth_sessions is missing - apply the dbmate webapi migrations");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Best effort: a failed delete must not abort sign-out and leave the cookie behind.
            // The row stays until expiry and is pruned then.
            _logger.LogWarning(ex, "Failed to remove auth session {SessionId}", key);
        }
    }

    // Required interface members; the handler uses the HttpContext overloads.

    public Task<string> StoreAsync(AuthenticationTicket ticket)
        => StoreAsync(ticket, null!, CancellationToken.None);

    public Task RenewAsync(string key, AuthenticationTicket ticket)
        => RenewAsync(key, ticket, null!, CancellationToken.None);

    public Task<AuthenticationTicket?> RetrieveAsync(string key)
        => RetrieveAsync(key, null!, CancellationToken.None);

    public Task RemoveAsync(string key)
        => RemoveAsync(key, null!, CancellationToken.None);

    // --- Storage ------------------------------------------------------------

    private async Task<bool> IsUserActiveAsync(long musicianId, CancellationToken cancellationToken)
    {
        await using var conn = new NpgsqlConnection(_connectionMonitor.CurrentValue.BandguyDatabase);
        return await conn.ExecuteScalarAsync<bool?>(new CommandDefinition(
            "SELECT NOT is_disabled FROM app.musicians WHERE id = @Id",
            new { Id = musicianId },
            cancellationToken: cancellationToken)) ?? false; // missing row => not active
    }

    private async Task UpsertAsync(string key, AuthenticationTicket ticket, HttpContext? httpContext, CancellationToken cancellationToken)
    {
        var expiresUtc = ticket.Properties.ExpiresUtc ?? DateTimeOffset.UtcNow.Add(FallbackLifetime);
        var ticketData = _protector.Protect(SerializeTicket(ticket));
        var principal = ticket.Principal;

        var userAgent = httpContext?.Request.Headers.UserAgent.ToString();
        ticket.Properties.Items.TryGetValue(MusicianIdPropertyKey, out var musicianIdValue);
        var musicianId = long.TryParse(musicianIdValue, out var parsedMusicianId) ? parsedMusicianId : (long?)null;

        await using var conn = new NpgsqlConnection(_connectionMonitor.CurrentValue.WebApiDatabase);
        await conn.ExecuteAsync(new CommandDefinition(
            @"INSERT INTO app.auth_sessions
                  (id, ticket_data, musician_id, username, display_name, user_agent, last_seen_at, validated_at, expires_at)
              VALUES
                  (@Id, @TicketData, @MusicianId, @Username, @DisplayName, @UserAgent, now(), now(), @ExpiresAt)
              ON CONFLICT (id) DO UPDATE SET
                  ticket_data   = EXCLUDED.ticket_data,
                  musician_id   = EXCLUDED.musician_id,
                  username      = EXCLUDED.username,
                  display_name  = EXCLUDED.display_name,
                  user_agent    = EXCLUDED.user_agent,
                  last_seen_at  = now(),
                  validated_at  = now(),
                  renewed_at    = now(),
                  expires_at    = EXCLUDED.expires_at",
            new
            {
                Id = key,
                TicketData = ticketData,
                MusicianId = musicianId,
                Username = principal.FindFirst("preferred_username")?.Value,
                DisplayName = principal.FindFirst("name")?.Value,
                UserAgent = string.IsNullOrEmpty(userAgent) ? null : userAgent[..Math.Min(userAgent.Length, MaxUserAgentLength)],
                ExpiresAt = expiresUtc.UtcDateTime,
            },
            cancellationToken: cancellationToken));
    }

    // AuthenticationTicket is not [Serializable] in modern .NET, so keep our own
    // explicit shape (claims + Properties.Items, which holds the tokens).
    private static byte[] SerializeTicket(AuthenticationTicket ticket)
    {
        var dto = new TicketDto
        {
            AuthenticationScheme = ticket.AuthenticationScheme,
            IssuedUtc = ticket.Properties.IssuedUtc,
            ExpiresUtc = ticket.Properties.ExpiresUtc,
            IsPersistent = ticket.Properties.IsPersistent,
            AllowRefresh = ticket.Properties.AllowRefresh,
            Items = ticket.Properties.Items.ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
            Identities = ticket.Principal.Identities.Select(identity => new IdentityDto
            {
                AuthenticationType = identity.AuthenticationType,
                NameClaimType = identity.NameClaimType,
                RoleClaimType = identity.RoleClaimType,
                Claims = identity.Claims.Select(claim => new ClaimDto
                {
                    Type = claim.Type,
                    Value = claim.Value,
                    ValueType = claim.ValueType,
                    Issuer = claim.Issuer,
                    OriginalIssuer = claim.OriginalIssuer,
                }).ToList(),
            }).ToList(),
        };

        return JsonSerializer.SerializeToUtf8Bytes(dto);
    }

    private static AuthenticationTicket? DeserializeTicket(byte[] payload)
    {
        var dto = JsonSerializer.Deserialize<TicketDto>(payload);
        if (dto?.Identities is null or { Count: 0 })
            return null;

        var principal = new ClaimsPrincipal(dto.Identities.Select(identity => new ClaimsIdentity(
            identity.Claims.Select(claim => new Claim(
                claim.Type,
                claim.Value,
                claim.ValueType ?? ClaimValueTypes.String,
                claim.Issuer,
                claim.OriginalIssuer)),
            identity.AuthenticationType,
            identity.NameClaimType,
            identity.RoleClaimType)));

        var properties = new AuthenticationProperties
        {
            IssuedUtc = dto.IssuedUtc,
            ExpiresUtc = dto.ExpiresUtc,
            IsPersistent = dto.IsPersistent ?? false,
            AllowRefresh = dto.AllowRefresh,
        };

        if (dto.Items is not null)
        {
            foreach (var (key, value) in dto.Items)
                properties.Items[key] = value;
        }

        return new AuthenticationTicket(principal, properties,
            dto.AuthenticationScheme ?? CookieAuthenticationDefaults.AuthenticationScheme);
    }

    private sealed class AuthSessionRow
    {
        public byte[] TicketData { get; set; } = [];
        public long? MusicianId { get; set; }
        public DateTime LastSeenAt { get; set; }
        public DateTime ValidatedAt { get; set; }
    }

    private sealed class TicketDto
    {
        public string? AuthenticationScheme { get; set; }
        public DateTimeOffset? IssuedUtc { get; set; }
        public DateTimeOffset? ExpiresUtc { get; set; }
        public bool? IsPersistent { get; set; }
        public bool? AllowRefresh { get; set; }
        public Dictionary<string, string?>? Items { get; set; }
        public List<IdentityDto> Identities { get; set; } = [];
    }

    private sealed class IdentityDto
    {
        public string? AuthenticationType { get; set; }
        public string? NameClaimType { get; set; }
        public string? RoleClaimType { get; set; }
        public List<ClaimDto> Claims { get; set; } = [];
    }

    private sealed class ClaimDto
    {
        public string Type { get; set; } = "";
        public string Value { get; set; } = "";
        public string? ValueType { get; set; }
        public string Issuer { get; set; } = ClaimsIdentity.DefaultIssuer;
        public string OriginalIssuer { get; set; } = ClaimsIdentity.DefaultIssuer;
    }
}
