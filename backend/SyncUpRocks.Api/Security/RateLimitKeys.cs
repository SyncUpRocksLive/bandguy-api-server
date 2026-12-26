namespace SyncUpRocks.Api.Security;

public static class RateLimitKeys
{
    /// <summary>
    /// Upload throttling is per account. Fall back to the client IP only when no account claim is present,
    /// because the session principal keeps Keycloak's short "sub" claim (see AuthClaimTypes).
    /// </summary>
    public static string UploadKey(HttpContext context) =>
        context.User.FindFirst(AuthClaimTypes.Subject)?.Value
        ?? context.Connection.RemoteIpAddress?.ToString()
        ?? "anonymous";
}
