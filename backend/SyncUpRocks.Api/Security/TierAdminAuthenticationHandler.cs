using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace SyncUpRocks.Api.Security;

/// <summary>
/// Scheme for operator tooling only. Deliberately separate from the cookie/OIDC scheme so a signed-in browser can
/// never satisfy an admin policy, and header based so there is no CSRF surface.
/// </summary>
public sealed class TierAdminAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    TierAdminTokenValidator validator)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "TierAdmin";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!validator.TryValidate(Request.Headers[TierAdminTokenValidator.HeaderName], out var actor) || actor is null)
            return Task.FromResult(AuthenticateResult.Fail("Invalid tier admin token."));

        var identity = new ClaimsIdentity(
            [new Claim("sub", actor.Operator), new Claim("jti", actor.TokenId)],
            Scheme.Name);

        return Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}
