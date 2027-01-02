using System.Data;

namespace SyncUpRocks.Data.Access.Musician.Interfaces;

public record MusicianSetlistComplete(
    SetlistDefinition Set,
    SongDefinition[] Songs,
    TrackDefinition[] Tracks,
    FilesetDefinition[] Filesets,
    FileVersionDefinition[] LatestFileVersions);

public record MusicianSongComplete(
    SongDefinition Song,
    TrackDefinition[] Tracks,
    FilesetDefinition[] Filesets,
    FileVersionDefinition[] LatestFileVersions);

public sealed record MusicianCurrentUsage(long Songs, long Sets, long Bands, long TotalDataBytes);

/// <summary>Effective tier and limits for the calling account, so the client can show quota state without guessing.</summary>
public sealed record MusicianPlan(
    string TierName,
    MusicianPlanLimits Limits,
    MusicianCurrentUsage Usage,
    IReadOnlyList<MusicianTierInfo> Tiers);

/// <summary>One configured tier with its nominal pricing, so clients can offer tier comparisons and upsell prompts.</summary>
public sealed record MusicianTierInfo(string Name, decimal PriceMonthlyUsd, MusicianPlanLimits Limits);

public sealed record MusicianPlanLimits(
    int Setlists,
    int Songs,
    int Bands,
    int ActiveJamSessions,
    int ClientsPerJam,
    int AudioTracksPerSong,
    int AudioUploadMegabytes,
    int AudioBitrateKbps,
    int StorageMegabytes);

public interface IMusicianDataAccess
{
    /// <summary>
    /// Low Level Access
    /// </summary>
    public IMusicianSetlistAccess Setlist { get; }

    /// <summary>
    /// Low Level Access
    /// </summary>
    public IMusicianSongAccess Song { get; }

    /// <summary>
    /// Low Level Access
    /// </summary>
    public IMusicianFilesetAccess Fileset { get; }

    /// <summary>
    /// Low Level Access
    /// </summary>
    public Task<(IDbConnection connection, IDbTransaction transaction)> CreateTransactionConnection();

    public Task<(IDbConnection connection, IDbTransaction transaction)> CreateTransactionConnection(IsolationLevel isolationLevel);

    public Task AcquireAccountQuotaLock(long ownerId, IDbConnection connection, IDbTransaction transaction);

    public Task<MusicianCurrentUsage> GetCurrentUsage(
        long ownerId,
        IDbConnection? connection = null,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Get a complete SetList - all songs, tracks, file definitions by filesetId
    /// </summary>
    public Task<MusicianSetlistComplete?> GetSetlistComplete(long setlistId);

    public Task<MusicianSongComplete?> GetSongComplete(long songId);
}

