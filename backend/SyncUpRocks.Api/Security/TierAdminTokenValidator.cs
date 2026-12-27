using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using SyncUpRocks.Api.Services;

namespace SyncUpRocks.Api.Security;

public sealed class TierAdminTokenOptions
{
    public const string SectionName = "TierAdmin";

    /// <summary>
    /// Overrides the shared signing key. Left unset, the validator falls back to <c>Jam:Ticket:SigningKey</c>:
    /// both tokens use the same secret and are told apart by audience.
    /// </summary>
    public string? SigningKey { get; set; }
}

public sealed record TierAdminActor(string Operator, string TokenId);

/// <summary>
/// Validates the short-lived operator token minted by tooling. It shares the jam signing key but not the audience,
/// so a jam ticket can never satisfy the admin policy and an admin token can never open shared reads.
/// </summary>
public sealed class TierAdminTokenValidator(
    IOptionsMonitor<TierAdminTokenOptions> options,
    IOptionsMonitor<JamTicketOptions> jamOptions,
    ILogger<TierAdminTokenValidator> logger)
{
    public const string HeaderName = "X-Tier-Admin";
    private static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(1);

    private bool _missingKeyLogged;

    public bool TryValidate(string? token, out TierAdminActor? actor)
    {
        actor = null;
        if (string.IsNullOrWhiteSpace(token))
            return false;

        var raw = ApiTokens.SigningKey(options.CurrentValue.SigningKey ?? jamOptions.CurrentValue.SigningKey);
        if (raw is null)
        {
            if (!_missingKeyLogged)
            {
                _missingKeyLogged = true;
                logger.LogWarning(
                    "No signing key for tier admin tokens (TierAdmin:SigningKey or Jam:Ticket:SigningKey); admin calls are refused");
            }

            return false;
        }

        try
        {
            new JwtSecurityTokenHandler().ValidateToken(token, new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(raw)),
                ValidateIssuer = true,
                ValidIssuer = ApiTokens.Issuer,
                ValidateAudience = true,
                ValidAudience = ApiTokens.TierAdminAudience,
                ValidateLifetime = true,
                RequireExpirationTime = true,
                RequireSignedTokens = true,
                ClockSkew = ClockSkew
            }, out var validated);

            if (validated is not JwtSecurityToken jwt)
                return false;

            var op = jwt.Claims.FirstOrDefault(claim => claim.Type == "sub")?.Value;
            if (string.IsNullOrWhiteSpace(op))
                return false;

            actor = new TierAdminActor(op, jwt.Claims.FirstOrDefault(claim => claim.Type == "jti")?.Value ?? "");
            return true;
        }
        catch (SecurityTokenException ex)
        {
            logger.LogDebug("Rejected tier admin token: {Reason}", ex.Message);
            return false;
        }
        catch (ArgumentException ex)
        {
            logger.LogDebug("Rejected tier admin token: {Reason}", ex.Message);
            return false;
        }
    }
}
