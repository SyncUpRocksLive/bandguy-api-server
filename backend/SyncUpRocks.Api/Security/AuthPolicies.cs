namespace SyncUpRocks.Api.Security;

/// <summary>
/// Named authorization policies and the identity provider roles backing them.
/// </summary>
public static class AuthPolicies
{
    /// <summary>
    /// Allows editing Mixing Room content (songs, tracks, setlists, uploads).
    /// Reads/downloads only require an authenticated user.
    /// </summary>
    public const string EditSongs = "edit.songs";

    /// <summary>Keycloak realm role granted to accounts that own the Mixing Room.</summary>
    public const string MixingStationRole = "mixing-station";

    /// <summary>
    /// Operator tooling. Only the <see cref="TierAdminAuthenticationHandler"/> scheme satisfies it, so being signed in
    /// as a user (cookie/OIDC) grants nothing here.
    /// </summary>
    public const string TierAdmin = "tier.admin";
}
