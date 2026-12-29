using System.Text.Json;
using System.Text.Json.Serialization;
using SyncUpRocks.Data.Access.Musician.Interfaces;

namespace SyncUpRocks.Data.Importers.Library.v1;

public static class LibraryArchiveManifest
{
    public const string FormatName = "syncuprocks.library";
    public const int Version = 1;
    public const string ManifestFileName = "manifest.json";
    public const string SongKind = "song";
    public const string SetlistKind = "setlist";
}

public static class LibraryArchiveLimits
{
    public const int MaxSongs = 100;
    public const int MaxTracksPerSong = 20;
    public const int MaxEntries = 3000;
    public const long MaxBytesPerEntry = 24 * 1024 * 1024;
    public const long MaxSongArchiveFileSize = 15 * 1024 * 1024;
    public const long MaxSetlistArchiveFileSize = 50 * 1024 * 1024;
    public const long MaxSongExpandedBytes = 20 * 1024 * 1024;
    public const long MaxSetlistExpandedBytes = 64 * 1024 * 1024;
    public const long MaxManifestBytes = 256 * 1024;

    public static long MaxRawBytes(LibraryImportKind kind) =>
        kind == LibraryImportKind.Song ? MaxSongArchiveFileSize : MaxSetlistArchiveFileSize;

    public static long MaxExpandedBytes(LibraryImportKind kind) =>
        kind == LibraryImportKind.Song ? MaxSongExpandedBytes : MaxSetlistExpandedBytes;

    public static long MaxExportBytesFor(string kind) =>
        kind == LibraryArchiveManifest.SongKind ? MaxSongArchiveFileSize : MaxSetlistArchiveFileSize;

    public static bool IsSafeRelativePath(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && !Path.IsPathRooted(value)
        && !value.Contains('\\')
        && !value.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(segment => segment is "." or "..");
}

public sealed class LibraryArchiveManifestDocument
{
    [JsonPropertyName("format")]
    public string Format { get; set; } = LibraryArchiveManifest.FormatName;

    [JsonPropertyName("version")]
    public int ArchiveVersion { get; set; } = LibraryArchiveManifest.Version;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "";

    [JsonPropertyName("exported_at")]
    public DateTimeOffset ExportedAt { get; set; }

    [JsonPropertyName("setlist")]
    public LibraryArchiveSetlist? Setlist { get; set; }

    [JsonPropertyName("songs")]
    public LibraryArchiveSong[] Songs { get; set; } = [];
}

public sealed class LibraryArchiveSetlist
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";
}

public sealed class LibraryArchiveSong
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("duration_ms")]
    public int DurationMilliseconds { get; set; }

    [JsonPropertyName("configuration")]
    public JsonElement? Configuration { get; set; }

    [JsonPropertyName("tracks")]
    public LibraryArchiveTrack[] Tracks { get; set; } = [];
}

public sealed class LibraryArchiveTrack
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("format")]
    public string Format { get; set; } = "";

    [JsonPropertyName("configuration")]
    public JsonElement? Configuration { get; set; }

    [JsonPropertyName("file")]
    public string? File { get; set; }

    [JsonPropertyName("content_type")]
    public string? ContentType { get; set; }

    [JsonIgnore]
    public FileInfo? FileInfo { get; set; }

    [JsonIgnore]
    public string? ChecksumSha256 { get; set; }

    [JsonIgnore]
    public string? ResolvedContentType { get; set; }

    [JsonIgnore]
    public FileVersionDefinition? FileVersion { get; set; }
}

public sealed record LibraryImportRequest(
    string FilePath,
    long ResourceOwnerId,
    int? MaxSetlists = null,
    int? MaxSongs = null,
    int? AudioBitrateKbps = null,
    long? StorageBytes = null,
    CancellationToken CancellationToken = default);

public enum LibraryImportKind
{
    Song,
    Setlist
}

public sealed record LibraryImportResult(
    bool Success,
    long? ResourceId = null,
    string? ResourceName = null,
    string? Failure = null);

public enum LibraryExportStatus
{
    Ok,
    NotFound,
    Forbidden,
    TooLarge,
    Failed
}

public sealed record LibraryExportResult(
    LibraryExportStatus Status,
    string? FilePath = null,
    string? FileName = null,
    string? Failure = null);
