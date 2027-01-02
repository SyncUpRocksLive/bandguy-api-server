namespace SyncUpRocks.Data.Access.Quotas;

public sealed class TierQuotaOptions
{
    /// <summary>Nominal monthly price in USD; 0 means the tier is free (e.g. while the beta has no payments).</summary>
    public decimal PriceMonthlyUsd { get; set; }

    /// <summary>Ladder position, 1 = lowest. Config-only sort key; not sent to clients.</summary>
    public int TierLevel { get; set; }

    public int Setlists { get; set; }
    public int Songs { get; set; }
    /// <summary>Bands this subject may create. Zero is valid: the free tier can join a band but not create one.</summary>
    public int Bands { get; set; }
    public int ActiveJamSessions { get; set; }
    public int ClientsPerJam { get; set; }
    public int AudioTracksPerSong { get; set; }
    public int AudioUploadMegabytes { get; set; }
    public int AudioBitrateKbps { get; set; }
    public int StorageMegabytes { get; set; }

    public bool CanCreateSetlist(long currentCount) => currentCount >= 0 && currentCount < Setlists;

    public bool CanCreateBand(long currentCount) => currentCount >= 0 && currentCount < Bands;

    public bool CanCreateSongs(long currentCount, int additionalCount) =>
        currentCount >= 0 && additionalCount >= 0 && (long)currentCount + additionalCount <= Songs;

    public bool CanCreateJamSession(int currentCount) => currentCount >= 0 && currentCount < ActiveJamSessions;

    public bool CanCreateAudioTrack(long currentCount) => currentCount >= 0 && currentCount < AudioTracksPerSong;

    public long AudioUploadBytes => AudioUploadMegabytes * 1024L * 1024L;

    public long StorageBytes => StorageMegabytes * 1024L * 1024L;

    public bool CanStore(long currentBytes, long additionalBytes) =>
        currentBytes >= 0
        && additionalBytes >= 0
        && additionalBytes <= StorageBytes
        && currentBytes <= StorageBytes - additionalBytes;

    public static bool IsComplete(TierQuotaOptions? limits) =>
        limits is not null
        && limits.Setlists > 0
        && limits.Songs > 0
        && limits.Bands >= 0
        && limits.ActiveJamSessions > 0
        && limits.ClientsPerJam > 0
        && limits.AudioTracksPerSong >= 0
        && limits.AudioUploadMegabytes > 0
        && limits.AudioBitrateKbps > 0
        && limits.StorageMegabytes > 0;
}

/// <summary>
/// Limits per tier, split by quota subject because a musician and a band are never limited by each other's tier.
/// </summary>
public sealed class TierLimitsOptions
{
    public const string SectionName = "TierLimits";
    public const string DefaultTierName = "Basic";

    /// <summary>Tier name -> limits charged to a single musician account.</summary>
    public Dictionary<string, TierQuotaOptions> Musician { get; init; } = new();

    /// <summary>Tier name -> limits charged to a band, independent of any member's account tier.</summary>
    public Dictionary<string, TierQuotaOptions> Band { get; init; } = new();

    public IReadOnlyDictionary<string, TierQuotaOptions> For(QuotaSubjectKind kind) =>
        kind == QuotaSubjectKind.Band ? Band : Musician;

    /// <summary>
    /// Tier names are stored in app.entitlements, so they are matched case-insensitively. Returns null for an unknown
    /// tier; the caller decides which default applies.
    /// </summary>
    public TierQuotaOptions? Find(QuotaSubjectKind kind, string? tierName)
    {
        if (string.IsNullOrWhiteSpace(tierName))
            return null;

        foreach (var (name, limits) in For(kind))
        {
            if (string.Equals(name, tierName, StringComparison.OrdinalIgnoreCase))
                return limits;
        }

        return null;
    }
}

public sealed class QuotaExceededException(string message) : Exception(message)
{
    public const string ErrorCode = "quota_exceeded";
}
