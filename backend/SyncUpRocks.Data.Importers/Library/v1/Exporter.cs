using System.IO.Compression;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SyncUpRocks.Data.Access.Musician.Interfaces;
using SyncUpRocks.Data.Access.S3;
using SyncUpRocks.Data.Importers.DrumTab.v1;

namespace SyncUpRocks.Data.Importers.Library.v1;

/// <summary>
/// Builds a complete, owner-scoped library archive from the latest stored versions. The archive contains a
/// manifest plus the raw files; database ids, fileset/version ids and S3 locations never leave the server.
/// </summary>
public class SongArchiveExporter(
    ILogger<SongArchiveExporter> logger,
    IMusicianDataAccess musicianDataAccess,
    IS3DataTransfer s3DataTransfer)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public async Task<LibraryExportResult> ExportSongAsync(long ownerId, long songId, CancellationToken cancellationToken = default)
    {
        var data = await musicianDataAccess.GetSongComplete(songId);
        if (data?.Song.Id is null)
            return new(LibraryExportStatus.NotFound, Failure: $"No song found with id='{songId}'");

        if (data.Song.OwnerId != ownerId)
            return new(LibraryExportStatus.Forbidden, Failure: "Cannot export another user's song.");

        return await BuildArchiveAsync(
            ownerId,
            LibraryArchiveManifest.SongKind,
            setlist: null,
            [data.Song],
            data.Tracks,
            data.LatestFileVersions,
            cancellationToken);
    }

    public async Task<LibraryExportResult> ExportSetlistAsync(long ownerId, long setlistId, CancellationToken cancellationToken = default)
    {
        var data = await musicianDataAccess.GetSetlistComplete(setlistId);
        if (data?.Set.Id is null)
            return new(LibraryExportStatus.NotFound, Failure: $"No setlist found with id='{setlistId}'");

        if (data.Set.OwnerId != ownerId)
            return new(LibraryExportStatus.Forbidden, Failure: "Cannot export another user's setlist.");

        return await BuildArchiveAsync(
            ownerId,
            LibraryArchiveManifest.SetlistKind,
            new LibraryArchiveSetlist { Name = data.Set.Name },
            data.Songs,
            data.Tracks,
            data.LatestFileVersions,
            cancellationToken);
    }

    private async Task<LibraryExportResult> BuildArchiveAsync(
        long ownerId,
        string kind,
        LibraryArchiveSetlist? setlist,
        IReadOnlyCollection<SongDefinition> songs,
        IReadOnlyCollection<TrackDefinition> allTracks,
        IReadOnlyCollection<FileVersionDefinition> latestVersions,
        CancellationToken cancellationToken)
    {
        var versionsByFileset = latestVersions
            .Where(version => version.FilesetId.HasValue)
            .GroupBy(version => version.FilesetId!.Value)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(version => version.VersionNumber).First());

        var tracksBySong = allTracks.ToLookup(track => track.SongId);
        var manifest = new LibraryArchiveManifestDocument
        {
            Kind = kind,
            ExportedAt = DateTimeOffset.UtcNow,
            Setlist = setlist
        };

        long totalBytes = 0;
        var files = new List<(LibraryArchiveTrack Track, FileVersionDefinition Version)>();
        var songsInOrder = songs.OrderBy(song => song.SetOrder).ThenBy(song => song.Id).ToArray();

        for (var songIndex = 0; songIndex < songsInOrder.Length; songIndex++)
        {
            var song = songsInOrder[songIndex];
            var archiveSong = new LibraryArchiveSong
            {
                Name = song.Name,
                DurationMilliseconds = song.DurationMilliseconds,
                Configuration = ToJson(song.Configuration),
                Tracks = []
            };

            var tracks = tracksBySong[song.Id!.Value]
                .OrderBy(track => track.CreatedAt)
                .ThenBy(track => track.Id)
                .ToArray();

            for (var trackIndex = 0; trackIndex < tracks.Length; trackIndex++)
            {
                var track = tracks[trackIndex];
                var archiveTrack = new LibraryArchiveTrack
                {
                    Name = track.Name,
                    Type = track.Type,
                    Format = track.Format,
                    Configuration = ToJson(track.Configuration)
                };

                if (track.FileSetId is long filesetId)
                {
                    if (!versionsByFileset.TryGetValue(filesetId, out var version))
                        return new(LibraryExportStatus.Failed, Failure: $"Song '{song.Name}' track '{track.Name}' has no stored file version.");

                    if (version.FileProviderId is null)
                        return new(LibraryExportStatus.Failed, Failure: $"Song '{song.Name}' track '{track.Name}' has no file provider.");

                    totalBytes += version.FileSizeBytes;
                    var maxExportBytes = LibraryArchiveLimits.MaxExportBytesFor(kind);
                    if (totalBytes > maxExportBytes)
                        return new(LibraryExportStatus.TooLarge, Failure: $"Export is larger than {maxExportBytes / (1024 * 1024)} MB.");

                    archiveTrack.ContentType = string.IsNullOrWhiteSpace(version.ContentType)
                        ? "application/octet-stream"
                        : version.ContentType;
                    archiveTrack.File = $"songs/song-{songIndex + 1}/{trackIndex}{ExtensionFor(track.Format, archiveTrack.ContentType)}";
                    files.Add((archiveTrack, version));
                }

                archiveSong.Tracks = [.. archiveSong.Tracks, archiveTrack];
            }

            manifest.Songs = [.. manifest.Songs, archiveSong];
        }

        var tempPath = Path.Combine(Path.GetTempPath(), $"library-export-{Guid.NewGuid():N}.zip");

        try
        {
            await using (var fileStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            using (var archive = new ZipArchive(fileStream, ZipArchiveMode.Create, leaveOpen: false))
            {
                var manifestEntry = archive.CreateEntry(LibraryArchiveManifest.ManifestFileName, CompressionLevel.Fastest);
                await using (var manifestStream = manifestEntry.Open())
                    await JsonSerializer.SerializeAsync(manifestStream, manifest, JsonOptions, cancellationToken);

                foreach (var (track, version) in files)
                {
                    await using var source = await s3DataTransfer.GetDataStream(version.FileProviderId!.Value, version.FileLocation);
                    var entry = archive.CreateEntry(track.File!, CompressionLevel.Fastest);
                    await using var target = entry.Open();
                    await source.CopyToAsync(target, cancellationToken);
                }
            }

            var baseName = kind == LibraryArchiveManifest.SetlistKind
                ? setlist?.Name ?? "setlist"
                : songsInOrder.FirstOrDefault()?.Name ?? "song";

            return new(LibraryExportStatus.Ok, tempPath, $"{SafeFileName(baseName)}.zip");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to export {Kind} archive for owner {OwnerId}", kind, ownerId);
            TryDelete(tempPath);
            return new(LibraryExportStatus.Failed, Failure: $"Failed to build export archive: {ex.Message}");
        }
    }

    private static JsonElement? ToJson(Dictionary<string, object?>? configuration) =>
        configuration is null ? null : JsonSerializer.SerializeToElement(configuration);

    private static string ExtensionFor(string format, string contentType)
    {
        var normalizedFormat = (format ?? "").Trim().ToLowerInvariant();
        if (normalizedFormat == "audio") return ".webm";
        if (normalizedFormat == "lyric") return ".lrc";
        if (normalizedFormat is "text" or "tab") return ".txt";
        if (normalizedFormat is "markercue" or "metronome") return ".json";
        if (normalizedFormat == "drumtab") return DrumPatternFormat.FileExtension;

        var normalizedType = (contentType ?? "").ToLowerInvariant();
        if (normalizedType.Contains("json")) return ".json";
        if (normalizedType.Contains("lrc")) return ".lrc";
        if (normalizedType.Contains("mpeg") || normalizedType.Contains("mp3")) return ".mp3";
        if (normalizedType.Contains("ogg")) return ".ogg";
        if (normalizedType.StartsWith("audio/")) return ".webm";
        if (normalizedType.StartsWith("text/")) return ".txt";
        return ".bin";
    }

    private static string SafeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(value.Trim().Select(c => invalid.Contains(c) ? '-' : c).ToArray());
        cleaned = cleaned.Replace(' ', '-');
        return string.IsNullOrWhiteSpace(cleaned) ? "library" : cleaned;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { }
    }
}
