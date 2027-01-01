using System.Text;

namespace SyncUpRocks.Types;

/// <summary>
/// Hard caps for JSON configuration stored on songs and tracks. These are independent of the account's
/// file-storage quota: configuration lives in JSONB, not S3.
/// </summary>
public static class ConfigurationLimits
{
    public const int MaxSongConfigurationBytes = 64 * 1024;
    public const int MaxTrackConfigurationBytes = 64 * 1024;
    public const int MaxSetlistConfigurationBytes = 8 * 1024;

    /// <summary>Pacing is a short list of gaps; anything longer is a client bug, not a setlist.</summary>
    public const int MaxSetlistTransitions = 200;

    public static bool IsWithinLimit(string? configuration, int maxBytes) =>
        string.IsNullOrEmpty(configuration) || Encoding.UTF8.GetByteCount(configuration) <= maxBytes;

    public static string TooLargeMessage(string subject, int maxBytes) =>
        $"{subject} configuration is too large (max {maxBytes / 1024} KB).";
}
