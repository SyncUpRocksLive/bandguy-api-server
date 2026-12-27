namespace SyncUpRocks.Api.Security;

/// <summary>
/// Shared facts about the HS256 tokens this API mints and validates. Everything is signed with the same
/// <c>Jam:Ticket:SigningKey</c>, so the audience is what keeps them from being used for each other.
/// </summary>
public static class ApiTokens
{
    public const string Issuer = "syncuprocks-api";

    /// <summary>Read-only grant handed to jam participants: read one host's library.</summary>
    public const string JamSharedReadAudience = "jam-shared-read";

    /// <summary>Operator tooling: inspect and change quota entitlements.</summary>
    public const string TierAdminAudience = "tier-admin";

    public const int MinimumKeyBytes = 32;

    public static string? SigningKey(string? raw) =>
        string.IsNullOrWhiteSpace(raw) || System.Text.Encoding.UTF8.GetByteCount(raw) < MinimumKeyBytes
            ? null
            : raw;
}
