namespace SyncUpRocks.Data.Access.Quotas;

public sealed class TierQuotaOptions
{
    public int Setlists { get; set; }
    public int Songs { get; set; }
    public int ActiveJamSessions { get; set; }
    public int ClientsPerJam { get; set; }
    public int AudioTracksPerSong { get; set; }
    public int AudioUploadMegabytes { get; set; }
    public int AudioStoredMegabytes { get; set; }

    public bool CanCreateSetlist(long currentCount) => currentCount >= 0 && currentCount < Setlists;

    public bool CanCreateSongs(long currentCount, int additionalCount) =>
        currentCount >= 0 && additionalCount >= 0 && (long)currentCount + additionalCount <= Songs;

    public bool CanCreateJamSession(int currentCount) => currentCount >= 0 && currentCount < ActiveJamSessions;

    public bool CanCreateAudioTrack(long currentCount) => currentCount >= 0 && currentCount < AudioTracksPerSong;

    public long AudioUploadBytes => AudioUploadMegabytes * 1024L * 1024L;

    public long AudioStoredBytes => AudioStoredMegabytes * 1024L * 1024L;
}

public sealed class TierLimitsOptions : Dictionary<string, TierQuotaOptions>
{
    public const string SectionName = "TierLimits";
    public const string DefaultTierName = "Basic";
    public const string TierClaimType = "tier";

    public TierLimitsOptions() : base(StringComparer.OrdinalIgnoreCase)
    {
    }

    public TierQuotaOptions ForTier(string? tierName)
    {
        var selectedTier = string.IsNullOrWhiteSpace(tierName) ? DefaultTierName : tierName;

        return TryGetValue(selectedTier, out var limits)
            ? limits
            : throw new InvalidOperationException($"No limits are configured for tier '{selectedTier}'.");
    }
}

public sealed class QuotaExceededException(string message) : Exception(message)
{
    public const string ErrorCode = "quota_exceeded";
}
