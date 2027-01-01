namespace SyncUpRocks.Api.Services;

/// <summary>
/// Wire contracts for the owner (Musician) and shared (MusicianShared) read endpoints. Field names and shapes
/// mirror what the mixing room and jam already consume.
/// </summary>
public record SongOverviewItem(
    long Id,
    string Name,
    int SetOrder,
    int? Tracks = null,
    long? CreatedAtMsUtc = null,
    int? DurationMs = null,
    string? Configuration = null,
    long? TotalSizeBytes = null);

public record SetOverviewItem(
    long MusicianId,
    long Id,
    string Name,
    long CreatedAtMsUtc,
    SongOverviewItem[] Songs);

public record TrackItem(
    long Id,
    long SongId,
    long FileSetId,
    long FileSizeBytes,
    string Name,
    string Type,
    string Format,
    long CreatedAtMsUtc,
    int? VersionNumber,
    string? Configuration,
    long? FileUploadedAtMsUtc);

public record SongItem(
    long Id,
    long MusicianId,
    string Name,
    int DurationMilliseconds,
    long CreatedAtMsUtc,
    int SetOrder,
    string? Configuration,
    long TotalFileSizeBytes,
    TrackItem[] Tracks);

public record SetCompleteItem(
    long MusicianId,
    long Id,
    string Name,
    long CreatedAtMsUtc,
    SongItem[] Songs,
    string? Configuration);

public record SetlistConfigurationRequest(string? Configuration);

public record SongSaveRequest(
    long? Id,
    string Name,
    int DurationMilliseconds,
    long CreatedAtMsUtc,
    string? Configuration);

public record TrackCreateRequest(
    long? Id,
    long SongId,
    string Name,
    string Type,
    string Format,
    long CreatedAtMsUtc,
    string? Configuration);

public record TrackCreateResponse(
    long Id,
    string Name);

public record TrackUpdateRequest(
    string Name,
    string Type,
    string Format,
    string? Configuration);
