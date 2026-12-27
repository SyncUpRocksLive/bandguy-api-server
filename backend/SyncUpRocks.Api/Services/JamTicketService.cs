using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using SyncUpRocks.Api.Security;

namespace SyncUpRocks.Api.Services;

public sealed class JamTicketOptions
{
    public const string SectionName = "Jam:Ticket";

    /// <summary>Ticket lifetime.</summary>
    public int TtlSeconds { get; set; } = 3600;

    /// <summary>
    /// Remaining lifetime below which a channel's ticket is replaced. Above this window the same ticket is
    /// handed out again, so the periodic state broadcast does not churn the value guests are using.
    /// </summary>
    public int RefreshBeforeSeconds { get; set; } = 60;

    /// <summary>
    /// HMAC signing key shared by all API instances. When unset the shared read endpoints refuse every request
    /// (fail closed) instead of falling back to a key nobody else knows.
    /// </summary>
    public string? SigningKey { get; set; }
}

/// <summary>
/// Short-lived, jam-scoped, read-only grant. A holder may read the host's songs/setlists/files while it is valid;
/// it can never write. Issued to the host (delivered through the SSE state snapshot, then pushed to guests over
/// WebRTC) and validated statelessly by the shared read endpoints.
/// </summary>
public sealed record JamTicket(
    string Token,
    Guid HostUser,
    string ChannelIdentifier,
    string ConnectionIdentifier,
    int OwnershipEpoch,
    DateTimeOffset ExpiresAtUtc);

public sealed class JamTicketService(
    IOptionsMonitor<JamTicketOptions> options,
    TimeProvider timeProvider,
    ILogger<JamTicketService> logger)
{
    public const string HeaderName = "X-Jam-Ticket";

    private const string Issuer = ApiTokens.Issuer;
    private const string Audience = ApiTokens.JamSharedReadAudience;
    private const int MinimumKeyBytes = ApiTokens.MinimumKeyBytes;
    private const string SubjectClaim = "sub";
    private static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, JamTicket> _current = new(StringComparer.Ordinal);
    private long _nextPruneUtcTicks;

    private bool _missingKeyLogged;

    /// <summary>
    /// Current ticket for a channel, minted only when there is none, the ownership facts changed, or the
    /// remaining lifetime dropped below the refresh window. Called on every state broadcast, so steady state
    /// must not produce a new token.
    /// </summary>
    public JamTicket? Issue(Guid hostUser, string channelIdentifier, string connectionIdentifier, int ownershipEpoch)
    {
        var key = SigningKey();
        if (key is null)
            return null;

        var now = timeProvider.GetUtcNow();
        var ttl = Ttl();
        PruneIfDue(now);

        if (_current.TryGetValue(channelIdentifier, out var cached)
            && cached.HostUser == hostUser
            && cached.ConnectionIdentifier == connectionIdentifier
            && cached.OwnershipEpoch == ownershipEpoch
            && cached.ExpiresAtUtc - now > RefreshWindow(ttl))
        {
            return cached;
        }

        var ticket = Mint(key, hostUser, channelIdentifier, connectionIdentifier, ownershipEpoch, now, ttl);
        _current[channelIdentifier] = ticket;
        logger.LogDebug(
            "Issued a jam ticket for channel {ChannelIdentifier}, connection {ConnectionIdentifier}, epoch {OwnershipEpoch}, expires {ExpiresAtUtc}",
            channelIdentifier,
            connectionIdentifier,
            ownershipEpoch,
            ticket.ExpiresAtUtc);

        return ticket;
    }

    public bool TryValidate(string? token, out JamTicket? ticket)
    {
        ticket = null;
        if (string.IsNullOrWhiteSpace(token))
            return false;

        var key = SigningKey();
        if (key is null)
            return false;

        try
        {
            var handler = new JwtSecurityTokenHandler();
            handler.ValidateToken(token, new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = key,
                ValidateIssuer = true,
                ValidIssuer = Issuer,
                ValidateAudience = true,
                ValidAudience = Audience,
                ValidateLifetime = true,
                RequireExpirationTime = true,
                RequireSignedTokens = true,
                ClockSkew = TimeSpan.FromSeconds(1)
            }, out var validated);

            // Read the raw payload: claim-type mapping is disabled process wide, and we keep the short names.
            if (validated is not JwtSecurityToken jwt)
                return false;

            var host = Claim(jwt, SubjectClaim);
            var channel = Claim(jwt, "chid");
            var connection = Claim(jwt, "cid");
            var epoch = Claim(jwt, "ep");

            if (!Guid.TryParse(host, out var hostUser)
                || string.IsNullOrWhiteSpace(channel)
                || string.IsNullOrWhiteSpace(connection)
                || !int.TryParse(epoch, out var ownershipEpoch))
                return false;

            ticket = new JamTicket(
                token,
                hostUser,
                channel,
                connection,
                ownershipEpoch,
                jwt.ValidTo == DateTime.MinValue
                    ? DateTimeOffset.UnixEpoch
                    : new DateTimeOffset(jwt.ValidTo, TimeSpan.Zero));

            return true;
        }
        catch (SecurityTokenException ex)
        {
            logger.LogDebug("Rejected jam ticket: {Reason}", ex.Message);
            return false;
        }
        catch (ArgumentException ex)
        {
            logger.LogDebug("Rejected jam ticket: {Reason}", ex.Message);
            return false;
        }
    }

    private JamTicket Mint(
        SymmetricSecurityKey key,
        Guid hostUser,
        string channelIdentifier,
        string connectionIdentifier,
        int ownershipEpoch,
        DateTimeOffset issuedAt,
        TimeSpan ttl)
    {
        var expiresAt = issuedAt.Add(ttl);

        var token = new JwtSecurityToken(
            issuer: Issuer,
            audience: Audience,
            claims:
            [
                new Claim(SubjectClaim, hostUser.ToString()),
                new Claim("chid", channelIdentifier),
                new Claim("cid", connectionIdentifier),
                new Claim("ep", ownershipEpoch.ToString()),
                new Claim("jti", Guid.NewGuid().ToString("N"))
            ],
            notBefore: issuedAt.UtcDateTime,
            expires: expiresAt.UtcDateTime,
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));

        return new JamTicket(
            new JwtSecurityTokenHandler().WriteToken(token),
            hostUser,
            channelIdentifier,
            connectionIdentifier,
            ownershipEpoch,
            expiresAt);
    }

    /// <summary>Drop tickets for channels that have expired; their jam is over and a new mint is required anyway.</summary>
    private void PruneIfDue(DateTimeOffset now)
    {
        var nowTicks = now.UtcTicks;
        var due = Interlocked.Read(ref _nextPruneUtcTicks);
        if (nowTicks < due || Interlocked.CompareExchange(ref _nextPruneUtcTicks, now.Add(PruneInterval).UtcTicks, due) != due)
            return;

        foreach (var (channel, ticket) in _current)
        {
            // Value-matched removal: a channel re-minted between enumeration and here keeps its live ticket.
            if (ticket.ExpiresAtUtc <= now)
                _current.TryRemove(new KeyValuePair<string, JamTicket>(channel, ticket));
        }
    }

    private SymmetricSecurityKey? SigningKey()
    {
        var raw = options.CurrentValue.SigningKey;
        if (string.IsNullOrWhiteSpace(raw) || Encoding.UTF8.GetByteCount(raw) < MinimumKeyBytes)
        {
            if (!_missingKeyLogged)
            {
                _missingKeyLogged = true;
                logger.LogWarning(
                    "Jam:Ticket:SigningKey is missing or shorter than {MinimumKeyBytes} bytes; jam shared reads will be refused",
                    MinimumKeyBytes);
            }

            return null;
        }

        return new SymmetricSecurityKey(Encoding.UTF8.GetBytes(raw));
    }

    private TimeSpan Ttl() => TimeSpan.FromSeconds(Math.Max(30, options.CurrentValue.TtlSeconds));

    /// <summary>Never larger than half the lifetime, so short lifetimes still reuse their ticket.</summary>
    private TimeSpan RefreshWindow(TimeSpan ttl)
    {
        var configured = TimeSpan.FromSeconds(Math.Max(0, options.CurrentValue.RefreshBeforeSeconds));
        var cap = TimeSpan.FromSeconds(ttl.TotalSeconds / 2);
        return configured < cap ? configured : cap;
    }

    private static string? Claim(JwtSecurityToken token, string name) =>
        token.Payload.TryGetValue(name, out var value) ? value?.ToString() : null;
}
