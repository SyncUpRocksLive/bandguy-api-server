using System.Data;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SyncUpRocks.Data.Access.Musician.Interfaces;
using SyncUpRocks.Data.Access.Quotas;
using SyncUpRocks.Data.Access.S3;
using SyncUpRocks.Data.Importers.DrumTab.v1;
using SyncUpRocks.Data.Importers.SetList.v1;
using SyncUpRocks.Data.Transformers;
using SyncUpRocks.Types;

namespace SyncUpRocks.Data.Importers.Library.v1;

/// <summary>
/// Imports the self-describing v1 library archive produced by <see cref="SongArchiveExporter"/>. Everything
/// needed to recreate a song - name, duration, configuration, tracks and the latest file bytes - is in the
/// archive; ids and storage locations are generated here.
/// </summary>
public class SongArchiveImporter(
    ILogger<SongArchiveImporter> logger,
    IMusicianDataAccess musicianDataAccess,
    IS3DataTransfer s3DataTransfer,
    IS3ClientProvider s3ClientProvider,
    IAudioTranscoder audioTranscoder)
{
    private static readonly HashSet<string> SupportedContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "application/text",
        "application/lrc",
        "text/plain",
        "application/octet-stream",
        "application/json",
        "audio/mpeg",
        "audio/mp3",
        "audio/ogg",
        "application/ogg",
        "audio/webm",
        "video/webm",
        DrumPatternFormat.ContentType
    };

    public static bool HasManifest(string archivePath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(archivePath);
            return archive.GetEntry(LibraryArchiveManifest.ManifestFileName) is not null;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    public Task<LibraryImportResult> ImportSongAsync(LibraryImportRequest request) =>
        ImportAsync(request, LibraryImportKind.Song);

    public Task<LibraryImportResult> ImportSetlistAsync(LibraryImportRequest request) =>
        ImportAsync(request, LibraryImportKind.Setlist);

    private async Task<LibraryImportResult> ImportAsync(LibraryImportRequest request, LibraryImportKind kind)
    {
        if (string.IsNullOrWhiteSpace(request.FilePath) || !File.Exists(request.FilePath))
            return new(false, Failure: "Invalid input.");

        var archiveInfo = new FileInfo(request.FilePath);
        var maxRawBytes = LibraryArchiveLimits.MaxRawBytes(kind);
        if (archiveInfo.Length > maxRawBytes)
            return new(false, Failure: $"Archive exceeds {maxRawBytes / (1024 * 1024)} MB.");

        var tempFolder = Path.Combine(Path.GetTempPath(), $"library-import-{Guid.NewGuid():N}");

        using var scope = logger.BeginScope(new Dictionary<string, object>
        {
            ["FilePath"] = request.FilePath,
            ["ResourceOwnerId"] = request.ResourceOwnerId,
            ["Kind"] = kind.ToString()
        });

        try
        {
            logger.LogInformation("Beginning library import");

            if (!ArchiveExtractor.TryExtract(
                request.FilePath,
                tempFolder,
                LibraryArchiveLimits.MaxEntries,
                LibraryArchiveLimits.MaxBytesPerEntry,
                LibraryArchiveLimits.MaxExpandedBytes(kind),
                out var extractError))
                throw new InvalidOperationException(extractError ?? "Invalid archive.");

            var manifestPath = Path.Combine(tempFolder, LibraryArchiveManifest.ManifestFileName);
            var manifestInfo = new FileInfo(manifestPath);
            if (!manifestInfo.Exists || manifestInfo.Length > LibraryArchiveLimits.MaxManifestBytes)
                throw new InvalidOperationException("Invalid or missing manifest.json.");

            await using var manifestStream = File.OpenRead(manifestPath);
            var manifest = await JsonSerializer.DeserializeAsync<LibraryArchiveManifestDocument>(manifestStream, cancellationToken: request.CancellationToken)
                ?? throw new InvalidOperationException("Failed to deserialize manifest.json.");

            ValidateManifest(manifest, kind);
            await PrepareFilesAsync(
                manifest,
                tempFolder,
                request.AudioBitrateKbps ?? AudioLimits.OpusBitrateKbps,
                request.CancellationToken);

            var provider = await GetFileProviderAsync();
            var (resourceId, resourceName) = await CreateDatabaseEntitiesAsync(request, kind, manifest, provider.Id);
            await UploadFilesAsync(request, manifest, provider, resourceName);

            return new(true, resourceId, resourceName);
        }
        catch (JsonException ex)
        {
            return new(false, Failure: $"Invalid manifest: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            return new(false, Failure: ex.Message);
        }
        catch (QuotaExceededException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected library import error");
            return new(false, Failure: $"Unexpected error: {ex.Message}");
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempFolder))
                    Directory.Delete(tempFolder, recursive: true);
            }
            catch (IOException) { }
        }
    }

    private static void ValidateManifest(LibraryArchiveManifestDocument manifest, LibraryImportKind kind)
    {
        if (!string.Equals(manifest.Format, LibraryArchiveManifest.FormatName, StringComparison.Ordinal))
            throw new InvalidOperationException("Unsupported archive format.");

        if (manifest.ArchiveVersion != LibraryArchiveManifest.Version)
            throw new InvalidOperationException($"Unsupported archive version {manifest.ArchiveVersion}.");

        var expectedKind = kind == LibraryImportKind.Song
            ? LibraryArchiveManifest.SongKind
            : LibraryArchiveManifest.SetlistKind;

        if (!string.Equals(manifest.Kind, expectedKind, StringComparison.Ordinal))
            throw new InvalidOperationException($"Archive contains a {manifest.Kind}, not a {expectedKind}.");

        if (manifest.Songs.Length == 0)
            throw new InvalidOperationException("Archive contains no songs.");

        if (kind == LibraryImportKind.Song && manifest.Songs.Length != 1)
            throw new InvalidOperationException("A song archive must contain exactly one song.");

        if (manifest.Songs.Length > LibraryArchiveLimits.MaxSongs)
            throw new InvalidOperationException($"Archive contains {manifest.Songs.Length} songs; the limit is {LibraryArchiveLimits.MaxSongs}.");

        if (kind == LibraryImportKind.Setlist && string.IsNullOrWhiteSpace(manifest.Setlist?.Name))
            throw new InvalidOperationException("Setlist name is missing.");

        foreach (var song in manifest.Songs)
        {
            if (string.IsNullOrWhiteSpace(song.Name))
                throw new InvalidOperationException("A song is missing its name.");

            if (song.DurationMilliseconds < 0)
                throw new InvalidOperationException($"Song '{song.Name}' has an invalid duration.");

            if (song.Tracks.Length > LibraryArchiveLimits.MaxTracksPerSong)
                throw new InvalidOperationException($"Song '{song.Name}' has {song.Tracks.Length} tracks; the limit is {LibraryArchiveLimits.MaxTracksPerSong}.");

            foreach (var track in song.Tracks)
            {
                if (string.IsNullOrWhiteSpace(track.Name)
                    || string.IsNullOrWhiteSpace(track.Type)
                    || string.IsNullOrWhiteSpace(track.Format))
                    throw new InvalidOperationException($"Song '{song.Name}' has a track missing its name, type or format.");

                if (!string.IsNullOrWhiteSpace(track.File) && !LibraryArchiveLimits.IsSafeRelativePath(track.File))
                    throw new InvalidOperationException($"Song '{song.Name}' track '{track.Name}' has an unsafe file path.");

                _ = ReadConfiguration(
                    track.Configuration,
                    $"Song '{song.Name}' track '{track.Name}'",
                    ConfigurationLimits.MaxTrackConfigurationBytes);
            }

            _ = ReadConfiguration(song.Configuration, $"Song '{song.Name}'", ConfigurationLimits.MaxSongConfigurationBytes);
        }
    }

    private async Task PrepareFilesAsync(LibraryArchiveManifestDocument manifest, string tempFolder, int targetBitrateKbps, CancellationToken cancellationToken)
    {
        foreach (var song in manifest.Songs)
        {
            foreach (var track in song.Tracks)
            {
                if (string.IsNullOrWhiteSpace(track.File))
                    continue;

                if (!ArchiveExtractor.TryResolveFile(tempFolder, track.File, out var path))
                    throw new InvalidOperationException($"Song '{song.Name}' track '{track.Name}' file escapes the archive.");

                var fileInfo = new FileInfo(path);
                if (!fileInfo.Exists || fileInfo.Length <= 0)
                    throw new InvalidOperationException($"Song '{song.Name}' track '{track.Name}' file is missing or empty.");

                if (fileInfo.Length > LibraryArchiveLimits.MaxBytesPerEntry)
                    throw new InvalidOperationException($"Song '{song.Name}' track '{track.Name}' file is too large.");

                track.ResolvedContentType = ResolveContentType(track);

                if (IsLyricFormat(track.Format))
                    await SanitizeLyricAsync(track, path, cancellationToken);

                if (IsAudioFormat(track.Format))
                    await NormalizeAudioAsync(track, path, targetBitrateKbps, cancellationToken);

                if (IsDrumTabFormat(track.Format))
                {
                    var drumBytes = await File.ReadAllBytesAsync(path, cancellationToken);
                    if (!DrumPatternValidator.TryValidate(drumBytes, out var drumError))
                        throw new InvalidOperationException($"Invalid drum-tab track '{track.Name}': {drumError}");
                }

                fileInfo.Refresh();
                track.FileInfo = fileInfo;

                await using var stream = fileInfo.OpenRead();
                track.ChecksumSha256 = await Checksums.GetSha256Hash(stream);
            }
        }
    }

    private async Task SanitizeLyricAsync(LibraryArchiveTrack track, string path, CancellationToken cancellationToken)
    {
        var rawBytes = await File.ReadAllBytesAsync(path, cancellationToken);
        var decoded = LyricSanitizer.TryDecodeUtf8(rawBytes, out var rawText, out var decodeError);
        if (!decoded)
        {
            rawText = Encoding.UTF8.GetString(rawBytes);
            logger.LogWarning("Import repaired track '{TrackName}': {DecodeError}", track.Name, decodeError);
        }

        var sanitized = LyricSanitizer.Sanitize(rawText);
        if (!LyricSanitizer.TryValidate(sanitized.Text, out var lyricError))
            throw new InvalidOperationException($"Invalid lyric track '{track.Name}': {lyricError}");

        if (!decoded || sanitized.StrippedCharacters > 0)
        {
            await File.WriteAllTextAsync(path, sanitized.Text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken);
            logger.LogWarning(
                "Import cleaned track '{TrackName}': removed {StrippedCharacters} unsupported character(s), normalised {NormalizedCharacters}",
                track.Name,
                sanitized.StrippedCharacters,
                sanitized.NormalizedCharacters);
        }
    }

    private async Task NormalizeAudioAsync(LibraryArchiveTrack track, string path, int targetBitrateKbps, CancellationToken cancellationToken)
    {
        AudioTranscodeResult transcode;
        await using (var input = File.OpenRead(path))
            transcode = await audioTranscoder.ToOpusWebmAsync(input, targetBitrateKbps, AudioLimits.MaxStoredBytes, cancellationToken);

        using (transcode)
        {
            if (!transcode.Success || transcode.FilePath is null)
                throw new InvalidOperationException($"Invalid audio track '{track.Name}': {transcode.Error}");

            await using var source = transcode.OpenRead();
            await using var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
            await source.CopyToAsync(target, cancellationToken);
        }

        track.ResolvedContentType = AudioLimits.StoredContentType;
    }

    private async Task<(long Id, string Name)> CreateDatabaseEntitiesAsync(
        LibraryImportRequest request,
        LibraryImportKind kind,
        LibraryArchiveManifestDocument manifest,
        long fileProviderId)
    {
        var setlistAccess = musicianDataAccess.Setlist;
        var songAccess = musicianDataAccess.Song;
        var filesetAccess = musicianDataAccess.Fileset;
        var (connection, transaction) = await musicianDataAccess.CreateTransactionConnection(IsolationLevel.ReadCommitted);

        try
        {
            await musicianDataAccess.AcquireAccountQuotaLock(request.ResourceOwnerId, connection, transaction);

            var existingSongs = await songAccess.GetSongs(request.ResourceOwnerId, false, connection, transaction);
            var usage = await musicianDataAccess.GetCurrentUsage(request.ResourceOwnerId, connection, transaction);

            if (request.MaxSongs is int maxSongs && usage.Songs + manifest.Songs.Length > maxSongs)
                throw new QuotaExceededException($"Your tier allows up to {maxSongs} songs in your library. Remove songs from this import or delete existing songs.");

            if (kind == LibraryImportKind.Setlist && request.MaxSetlists is int maxSetlists && usage.Sets >= maxSetlists)
                throw new QuotaExceededException($"Your tier allows up to {maxSetlists} setlists. Delete a setlist before importing another.");

            var incomingBytes = manifest.Songs.SelectMany(song => song.Tracks).Sum(track => track.FileInfo?.Length ?? 0);
            if (request.StorageBytes is long maxStorageBytes
                && (incomingBytes > maxStorageBytes || usage.TotalDataBytes > maxStorageBytes - incomingBytes))
                throw new QuotaExceededException(
                    $"Your tier allows up to {maxStorageBytes / (1024 * 1024)} MB of stored data. Delete content or upgrade before importing more.");

            var existingNames = new HashSet<string>(existingSongs.Select(song => song.Name), StringComparer.OrdinalIgnoreCase);

            SetlistDefinition? setlist = null;
            if (kind == LibraryImportKind.Setlist)
            {
                setlist = new SetlistDefinition
                {
                    Id = null,
                    Name = manifest.Setlist!.Name.Trim(),
                    CreatedAt = DateTimeOffset.UtcNow,
                    OwnerId = request.ResourceOwnerId
                };
                await setlistAccess.SaveSetlist(setlist, connection, transaction);
            }

            long? singleSongId = null;
            string? singleSongName = null;
            var setOrder = 0;

            foreach (var archiveSong in manifest.Songs)
            {
                archiveSong.Name = UniqueName(archiveSong.Name.Trim(), existingNames);

                var song = new SongDefinition
                {
                    OwnerId = request.ResourceOwnerId,
                    Name = archiveSong.Name,
                    CreatedAt = DateTimeOffset.UtcNow,
                    DurationMilliseconds = archiveSong.DurationMilliseconds,
                    InTrash = false,
                    Configuration = ReadConfiguration(
                        archiveSong.Configuration,
                        $"Song '{archiveSong.Name}'",
                        ConfigurationLimits.MaxSongConfigurationBytes)
                };
                await songAccess.SaveSong(song, connection, transaction);

                foreach (var archiveTrack in archiveSong.Tracks)
                {
                    TrackDefinition track;

                    if (archiveTrack.FileInfo is not null)
                    {
                        var fileset = new FilesetDefinition
                        {
                            OwnerId = request.ResourceOwnerId,
                            IsDeleted = false,
                            CreatedAt = DateTimeOffset.UtcNow
                        };
                        await filesetAccess.SaveFileset(fileset, connection, transaction);

                        var version = new FileVersionDefinition
                        {
                            ContentType = archiveTrack.ResolvedContentType ?? "application/octet-stream",
                            FileProviderId = fileProviderId,
                            FileSizeBytes = archiveTrack.FileInfo.Length,
                            FilesetId = fileset.Id,
                            FileLocation = "--",
                            UploadedAt = DateTimeOffset.UtcNow,
                            VersionNumber = 1,
                            ChecksumSha256 = archiveTrack.ChecksumSha256 ?? ""
                        };
                        await filesetAccess.SaveFilesetVersion(version, connection, transaction);
                        archiveTrack.FileVersion = version;

                        track = new TrackDefinition
                        {
                            FileSetId = fileset.Id,
                            CreatedAt = fileset.CreatedAt,
                            Type = archiveTrack.Type,
                            Format = archiveTrack.Format,
                            SongId = song.Id!.Value,
                            VersionNumber = 1,
                            Name = archiveTrack.Name,
                            Configuration = ReadConfiguration(
                                archiveTrack.Configuration,
                                $"Song '{archiveSong.Name}' track '{archiveTrack.Name}'",
                                ConfigurationLimits.MaxTrackConfigurationBytes)
                        };
                    }
                    else
                    {
                        track = new TrackDefinition
                        {
                            CreatedAt = DateTimeOffset.UtcNow,
                            Type = archiveTrack.Type,
                            Format = archiveTrack.Format,
                            SongId = song.Id!.Value,
                            Name = archiveTrack.Name,
                            Configuration = ReadConfiguration(
                                archiveTrack.Configuration,
                                $"Song '{archiveSong.Name}' track '{archiveTrack.Name}'",
                                ConfigurationLimits.MaxTrackConfigurationBytes)
                        };
                    }

                    await songAccess.SaveSongTrack(track, connection, transaction);
                }

                if (setlist is not null)
                {
                    await setlistAccess.SaveSetlistSong(new SetlistSongDefinition
                    {
                        SetListId = setlist.Id,
                        SongId = song.Id,
                        SetOrder = setOrder
                    }, connection, transaction);
                    setOrder += 10;
                }
                else
                {
                    singleSongId = song.Id;
                    singleSongName = song.Name;
                }
            }

            transaction.Commit();

            return setlist is not null
                ? (setlist.Id!.Value, setlist.Name)
                : (singleSongId!.Value, singleSongName!);
        }
        finally
        {
            transaction.Dispose();
            connection.Dispose();
        }
    }

    private async Task UploadFilesAsync(
        LibraryImportRequest request,
        LibraryArchiveManifestDocument manifest,
        FileProviderClientConfiguration provider,
        string resourceName)
    {
        var songBucket = provider.Buckets.TryGetValue("song", out var bucket) ? bucket : null;
        if (songBucket is null)
        {
            logger.LogWarning("No Song Bucket configured; imported tracks {ResourceName} have no stored files.", resourceName);
            return;
        }

        var folderHash = request.ResourceOwnerId % 500;

        foreach (var archiveTrack in manifest.Songs.SelectMany(song => song.Tracks))
        {
            var version = archiveTrack.FileVersion;
            if (version?.Id is null || archiveTrack.FileInfo is null)
                continue;

            try
            {
                await using var stream = archiveTrack.FileInfo.OpenRead();
                var key = $"songs/musician/{folderHash}/year={version.UploadedAt.Year}/dt={version.UploadedAt:yyyyMMdd}/{version.Id}";
                version.FileLocation = $"s3://{songBucket}/{key}";

                await s3DataTransfer.UploadData(provider, songBucket, stream, key, version.ContentType, new()
                {
                    { "owner_id", request.ResourceOwnerId.ToString() },
                    { "fileset_version_id", version.Id.Value.ToString() }
                });

                await musicianDataAccess.Fileset.SaveFilesetVersion(version);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed uploading imported track '{TrackName}' for {ResourceName}", archiveTrack.Name, resourceName);
            }
        }
    }

    private async Task<FileProviderClientConfiguration> GetFileProviderAsync()
    {
        var provider = await s3ClientProvider.GetFileProviderClient("data-store");
        if (provider is null || !provider.Buckets.TryGetValue("song", out _))
            throw new InvalidOperationException("No bucket configuration available.");

        if ((await s3DataTransfer.ListBuckets("data-store")).Count == 0)
            throw new InvalidOperationException("No buckets available.");

        return provider;
    }

    private static string ResolveContentType(LibraryArchiveTrack track)
    {
        var contentType = !string.IsNullOrWhiteSpace(track.ContentType)
            ? track.ContentType.Trim()
            : InferContentType(track.Format);

        if (!SupportedContentTypes.Contains(contentType))
            throw new InvalidOperationException($"Track '{track.Name}' has unsupported content type '{contentType}'.");

        return contentType;
    }

    private static string InferContentType(string format) => (format ?? "").Trim().ToLowerInvariant() switch
    {
        "audio" => "audio/webm",
        "lyric" => "application/text",
        "text" or "tab" => "text/plain",
        "markercue" or "metronome" => "application/json",
        "drumtab" => DrumPatternFormat.ContentType,
        _ => "application/octet-stream"
    };

    private static bool IsLyricFormat(string? format) =>
        string.Equals(format, "LYRIC", StringComparison.OrdinalIgnoreCase);

    private static bool IsAudioFormat(string? format) =>
        string.Equals(format, "AUDIO", StringComparison.OrdinalIgnoreCase);

    private static bool IsDrumTabFormat(string? format) =>
        string.Equals(format, "DRUMTAB", StringComparison.OrdinalIgnoreCase);

    private static Dictionary<string, object?>? ReadConfiguration(JsonElement? element, string context, int maxBytes)
    {
        if (element is null || element.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;

        if (element.Value.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"{context} configuration must be an object.");

        var raw = element.Value.GetRawText();
        if (Encoding.UTF8.GetByteCount(raw) > maxBytes)
            throw new InvalidOperationException($"{context} configuration is too large (max {maxBytes / 1024} KB).");

        return JsonSerializer.Deserialize<Dictionary<string, object?>>(raw);
    }

    private static string UniqueName(string name, HashSet<string> existingNames)
    {
        if (string.IsNullOrWhiteSpace(name))
            name = "Untitled";

        if (existingNames.Add(name))
            return name;

        for (var copy = 1; copy <= 100; copy++)
        {
            var candidate = $"{name} - Copy {copy}";
            if (existingNames.Add(candidate))
                return candidate;
        }

        var fallback = $"{name} - {Guid.NewGuid():N}";
        existingNames.Add(fallback);
        return fallback;
    }
}
