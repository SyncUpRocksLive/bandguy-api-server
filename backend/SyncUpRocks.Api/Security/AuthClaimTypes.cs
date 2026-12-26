namespace SyncUpRocks.Api.Security;

/// <summary>
/// Claims are used exactly as Keycloak issues them: StartupExtensions disables inbound claim type
/// mapping (MapInboundClaims = false), so these stay short names instead of the WS-Fed claim URIs.
/// </summary>
public static class AuthClaimTypes
{
    public const string Subject = "sub";
    public const string Roles = "roles";
}
