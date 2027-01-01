using System.Data;
using System.Text.Json;
using SyncUpRocks.Data.Access.Musician.Interfaces;
using SyncUpRocks.Data.Access.Quotas;
using SyncUpRocks.Data.Access.S3;
using SyncUpRocks.Data.Importers.DrumTab.v1;
using SyncUpRocks.Data.Importers.Library.v1;
using SyncUpRocks.Data.Importers.SetList.v1;
using SyncUpRocks.Data.Transformers;
using SyncUpRocks.Types;

namespace SyncUpRocks.Api.Services;

/// <summary>
/// Write side of a musician's library. Every call takes the calling account's local id and verifies ownership
/// before touching rows: the SQL layer updates/renames by id only, so the check has to live here.
/// </summary>
public class SongWriteAccess(
    ILogger<SongWriteAccess> logger,
    IMusicianDataAccess musicianDataAccess,
    IS3DataTransfer dataTransfer,
    IS3ClientProvider s3ClientProvider,
    IAudioTranscoder audioTranscoder,
    SetlistImporter setlistImporter,
    SongArchiveImporter songArchiveImporter)
{
    private static readonly string[] SupportedContentTypes =
        ["application/text", "application/lrc", "text/plain", "application/octet-stream"];

    private static readonly string[] SupportedAudioContentTypes =
        ["audio/mpeg", "audio/mp3", "audio/ogg", "application/ogg", "audio/webm", "video/webm", "application/octet-stream"];

    private static readonly string[] SupportedDrumContentTypes =
        [DrumPatternFormat.ContentType, "application/octet-stream"];

    #region setlists

    public async Task<AccessResult<SetOverviewItem>> SaveSetlist(
        long ownerId,
        TierQuotaOptions limits,
        long? setlistId,
        string setlistName)
    {
        if (string.IsNullOrWhiteSpace(setlistName))
            return AccessResult<SetOverviewItem>.BadRequest("Invalid Setlist Name");

        var saveDto = new SetlistDefinition
        {
            Id = setlistId,
            OwnerId = ownerId,
            Name = setlistName,
            CreatedAt = DateTimeOffset.UtcNow
        };

        if (setlistId is null)
        {
            var (connection, transaction) = await musicianDataAccess.CreateTransactionConnection(IsolationLevel.ReadCommitted);
            try
            {
                await musicianDataAccess.AcquireAccountQuotaLock(ownerId, connection, transaction);
                var usage = await musicianDataAccess.GetCurrentUsage(ownerId, connection, transaction);
                if (!limits.CanCreateSetlist(usage.Sets))
                {
                    transaction.Rollback();
                    return AccessResult<SetOverviewItem>.Conflict(
                        $"Your tier allows up to {limits.Setlists} setlists. Delete a setlist before creating another.",
                        QuotaExceededException.ErrorCode);
                }

                await musicianDataAccess.Setlist.SaveSetlist(saveDto, connection, transaction);
                transaction.Commit();
            }
            finally
            {
                transaction.Dispose();
                connection.Dispose();
            }
        }
        else
        {
            if (!await OwnsSetlist(ownerId, setlistId.Value))
                return AccessResult<SetOverviewItem>.NotFound($"No setlist found with id='{setlistId}'");

            await musicianDataAccess.Setlist.SaveSetlist(saveDto);
        }

        return AccessResult<SetOverviewItem>.Ok(new SetOverviewItem(
            saveDto.OwnerId,
            saveDto.Id!.Value,
            saveDto.Name,
            saveDto.CreatedAt.ToUnixTimeMilliseconds(),
            []));
    }

    public async Task<AccessResult<bool>> DeleteSetlist(long ownerId, long setlistId)
    {
        await musicianDataAccess.Setlist.DeleteSetlist(setlistId, ownerId);
        return AccessResult<bool>.Ok(true);
    }

    /// <summary>
    /// Setlist pacing (per-gap count-in / break). The frontend owns the shape; the boundary only checks that it is
    /// a JSON object, within the size cap, with a bounded `transitions` array.
    /// </summary>
    public async Task<AccessResult<bool>> SaveSetlistConfiguration(long ownerId, long setlistId, string? configuration)
    {
        if (!TryParseConfiguration(
                configuration,
                ConfigurationLimits.MaxSetlistConfigurationBytes,
                "Setlist",
                out var parsed,
                out var configurationError))
            return AccessResult<bool>.BadRequest(configurationError!);

        if (parsed is not null && parsed.TryGetValue("transitions", out var rawTransitions)
            && rawTransitions is JsonElement transitions
            && transitions.ValueKind == JsonValueKind.Array
            && transitions.GetArrayLength() > ConfigurationLimits.MaxSetlistTransitions)
            return AccessResult<bool>.BadRequest("Too many setlist transitions.");

        if (!await OwnsSetlist(ownerId, setlistId))
            return AccessResult<bool>.NotFound($"No setlist found with id='{setlistId}'");

        await musicianDataAccess.Setlist.SaveSetlistConfiguration(setlistId, ownerId, configuration);
        return AccessResult<bool>.Ok(true);
    }

    public async Task<AccessResult<bool>> SaveSetlistSongs(long ownerId, long setlistId, SongOverviewItem[] songs)
    {
        if (songs.Length == 0)
            return AccessResult<bool>.BadRequest("Cannot Remove all objects from Setlist");

        if (songs.Length > 100)
            return AccessResult<bool>.BadRequest("Too Many Songs");

        if (!songs.All(s => s.Id > 0))
            return AccessResult<bool>.BadRequest("Songs add to set must exist already");

        var existingSet = await musicianDataAccess.Setlist.GetSetlistSongsBySetlistId(setlistId);
        if (existingSet.Count == 0)
            return AccessResult<bool>.NotFound("Setlist not found");

        if (!existingSet.All(s => s.OwnerId == ownerId))
            return AccessResult<bool>.Forbidden("Cannot Edit Other User Setlists");

        // FUTURE: Postgres supports ARRAYS! Should use ANY(@Ids) in sql query.
        var userSongIds = (await musicianDataAccess.Song.GetSongs(ownerId, false)).Select(us => us.Id).ToHashSet();
        if (!songs.All(s => userSongIds.Contains(s.Id)))
            return AccessResult<bool>.BadRequest("Invalid Song List");

        await musicianDataAccess.Setlist.ReplaceSetlistSongs(
            setlistId,
            ownerId,
            [.. songs.Select(s => new SetlistSongDefinition { SongId = s.Id, SetOrder = s.SetOrder })]);

        return AccessResult<bool>.Ok(true);
    }

    #endregion

    #region songs

    public async Task<AccessResult<SongSaveRequest>> SaveSong(long ownerId, TierQuotaOptions limits, SongSaveRequest song)
    {
        if (!TryParseConfiguration(
                song.Configuration,
                ConfigurationLimits.MaxSongConfigurationBytes,
                "Song",
                out var configuration,
                out var configurationError))
            return AccessResult<SongSaveRequest>.BadRequest(configurationError!);

        if (song.Id is long existingSongId)
        {
            var existingSong = await musicianDataAccess.Song.GetSong(existingSongId);
            if (existingSong == null || existingSong.OwnerId != ownerId)
                return AccessResult<SongSaveRequest>.NotFound($"No song found with id='{existingSongId}'");
        }

        var newDto = new SongDefinition
        {
            Id = song.Id,
            Name = song.Name,
            DurationMilliseconds = song.DurationMilliseconds,
            CreatedAt = DateTimeOffset.UtcNow,
            OwnerId = ownerId,
            Configuration = configuration
        };

        if (song.Id is null)
        {
            var (connection, transaction) = await musicianDataAccess.CreateTransactionConnection(IsolationLevel.ReadCommitted);
            try
            {
                await musicianDataAccess.AcquireAccountQuotaLock(ownerId, connection, transaction);
                var usage = await musicianDataAccess.GetCurrentUsage(ownerId, connection, transaction);
                if (!limits.CanCreateSongs(usage.Songs, 1))
                {
                    transaction.Rollback();
                    return AccessResult<SongSaveRequest>.Conflict(
                        $"Your tier allows up to {limits.Songs} songs in your library. Delete a song before creating another.",
                        QuotaExceededException.ErrorCode);
                }

                await musicianDataAccess.Song.SaveSong(newDto, connection, transaction);
                transaction.Commit();
            }
            finally
            {
                transaction.Dispose();
                connection.Dispose();
            }
        }
        else
        {
            await musicianDataAccess.Song.SaveSong(newDto);
        }

        return AccessResult<SongSaveRequest>.Ok(song with
        {
            Id = newDto.Id,
            Name = newDto.Name,
            DurationMilliseconds = newDto.DurationMilliseconds,
            CreatedAtMsUtc = newDto.CreatedAt.ToUnixTimeMilliseconds()
        });
    }

    public async Task<AccessResult<bool>> PutSongToTrash(long ownerId, long songId)
    {
        await musicianDataAccess.Song.PutSongToTrash(songId, ownerId);
        return AccessResult<bool>.Ok(true);
    }

    #endregion

    #region tracks

    public async Task<AccessResult<TrackCreateResponse>> CreateTrack(long ownerId, TierQuotaOptions limits, TrackCreateRequest track)
    {
        if (!TryParseConfiguration(
                track.Configuration,
                ConfigurationLimits.MaxTrackConfigurationBytes,
                "Track",
                out var configuration,
                out var configurationError))
            return AccessResult<TrackCreateResponse>.BadRequest(configurationError!);

        var song = await musicianDataAccess.Song.GetSong(track.SongId);
        if (song == null || song.InTrash)
            return AccessResult<TrackCreateResponse>.BadRequest("Invalid Song!");

        if (song.OwnerId != ownerId)
            return AccessResult<TrackCreateResponse>.Forbidden("Invalid User!");

        if (IsAudioFormat(track.Format))
        {
            var completeSong = await musicianDataAccess.GetSongComplete(track.SongId);
            var audioTrackCount = completeSong?.Tracks.Count(t => IsAudioFormat(t.Format)) ?? 0;
            if (!limits.CanCreateAudioTrack(audioTrackCount))
                return AccessResult<TrackCreateResponse>.Conflict(
                    $"Your tier allows {limits.AudioTracksPerSong} audio track per song.",
                    QuotaExceededException.ErrorCode);
        }

        var newDto = new TrackDefinition
        {
            SongId = track.SongId,
            Name = track.Name,
            Type = track.Type,
            Format = track.Format,
            CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(track.CreatedAtMsUtc),
            Configuration = configuration
        };

        await musicianDataAccess.Song.SaveSongTrack(newDto);

        return AccessResult<TrackCreateResponse>.Ok(new TrackCreateResponse(newDto.Id!.Value, newDto.Name));
    }

    public async Task<AccessResult<TrackItem>> SaveTrack(long ownerId, long songId, long trackId, TrackUpdateRequest track)
    {
        if (!TryParseConfiguration(
                track.Configuration,
                ConfigurationLimits.MaxTrackConfigurationBytes,
                "Track",
                out var configuration,
                out var configurationError))
            return AccessResult<TrackItem>.BadRequest(configurationError!);

        var (song, existingTrack) = await musicianDataAccess.Song.GetSongAndTrack(songId, trackId);
        if (song == null || song.InTrash)
            return AccessResult<TrackItem>.NotFound($"No song found with id='{songId}'");

        if (song.OwnerId != ownerId)
            return AccessResult<TrackItem>.Forbidden("Cannot edit another user's song.");

        if (existingTrack == null)
            return AccessResult<TrackItem>.NotFound($"No track found with id='{trackId}'");

        existingTrack.Name = track.Name;
        existingTrack.Type = track.Type;
        existingTrack.Format = track.Format;
        existingTrack.Configuration = configuration;

        await musicianDataAccess.Song.SaveSongTrack(existingTrack);

        var fileSizeBytes = 0L;
        long? fileUploadedAtMsUtc = null;
        if (existingTrack.FileSetId.HasValue)
        {
            var completeSong = await musicianDataAccess.GetSongComplete(songId);
            var versions = completeSong?.LatestFileVersions
                .Where(version => version.FilesetId == existingTrack.FileSetId)
                .ToArray() ?? [];

            fileSizeBytes = versions.Sum(version => version.FileSizeBytes);
            fileUploadedAtMsUtc = versions.Length > 0
                ? versions.Max(version => version.UploadedAt).ToUnixTimeMilliseconds()
                : null;
        }

        return AccessResult<TrackItem>.Ok(new TrackItem(
            existingTrack.Id!.Value,
            existingTrack.SongId,
            existingTrack.FileSetId ?? 0,
            fileSizeBytes,
            existingTrack.Name,
            existingTrack.Type,
            existingTrack.Format,
            existingTrack.CreatedAt.ToUnixTimeMilliseconds(),
            existingTrack.VersionNumber,
            existingTrack.Configuration is not null ? JsonSerializer.Serialize(existingTrack.Configuration) : null,
            fileUploadedAtMsUtc));
    }

    public async Task<AccessResult<bool>> DeleteTrack(long ownerId, long songId, long trackId)
    {
        await musicianDataAccess.Song.DeleteTrack(songId, trackId, ownerId);
        return AccessResult<bool>.Ok(true);
    }

    /// <summary>
    /// Store a new file version for a track: validate, sanitize lyrics, write the versionset rows, upload to the
    /// song bucket, then point the track at the new version.
    /// </summary>
    public async Task<AccessResult<TrackItem>> UploadTrackFile(
        long ownerId,
        TierQuotaOptions limits,
        long songId,
        long trackId,
        IFormFile? file,
        CancellationToken cancellationToken = default)
    {
        var provider = await s3ClientProvider.GetFileProviderClient("data-store");
        if (provider == null || !provider.Buckets.TryGetValue("song", out var songBucket))
        {
            logger.LogWarning("No Song Bucket!");
            throw new InvalidOperationException("No bucket configuration available");
        }

        if (songId <= 0 || trackId <= 0)
            return AccessResult<TrackItem>.BadRequest("Invalid IDs");

        if (file == null || file.Length == 0)
            return AccessResult<TrackItem>.BadRequest("No file uploaded.");

        // Outermost bound this endpoint accepts; lyric and audio limits are enforced once the track format is known.
        if (file.Length > AudioLimits.MaxUploadBytes)
            return AccessResult<TrackItem>.BadRequest("File exceeds limit.");

        using var uploadStream = file.OpenReadStream();
        if (!uploadStream.CanSeek)
        {
            logger.LogError("In this case, we need to save file to disk so we can seek, examine, checksum, etc it");
            return AccessResult<TrackItem>.BadRequest("Unsuported Upload - no seek");
        }

        var (song, track) = await musicianDataAccess.Song.GetSongAndTrack(songId, trackId);
        if (song == null || song.InTrash)
            return AccessResult<TrackItem>.BadRequest("Song does not exist");

        if (track == null)
            return AccessResult<TrackItem>.BadRequest("Track does not exist");

        if (song.OwnerId != ownerId)
            return AccessResult<TrackItem>.Forbidden("Invalid Owner");

        var isAudio = IsAudioFormat(track.Format);
        var isDrumTab = IsDrumTabFormat(track.Format);
        if (isDrumTab)
        {
            if (file.Length > DrumPatternFormat.MaxBytes)
                return AccessResult<TrackItem>.BadRequest("Drum pattern exceeds the 1 MB limit.");
        }
        else if (!isAudio && file.Length > LyricSanitizer.MaxBytes)
        {
            return AccessResult<TrackItem>.BadRequest("File exceeds limit.");
        }

        var contentType = (file.ContentType ?? string.Empty).ToLowerInvariant();
        var supportedContentTypes = isAudio
            ? SupportedAudioContentTypes
            : isDrumTab
                ? SupportedDrumContentTypes
                : SupportedContentTypes;
        if (!supportedContentTypes.Contains(contentType))
            return AccessResult<TrackItem>.BadRequest("Unsupported Content Type");

        if (isAudio)
        {
            if (file.Length > limits.AudioUploadBytes)
                return AccessResult<TrackItem>.Conflict(
                    $"Your tier allows audio uploads up to {limits.AudioUploadMegabytes} MB.",
                    QuotaExceededException.ErrorCode);

            // The transcode owns a temp directory and the read stream points into it: both are disposed on the way
            // out, so the encoded audio is never buffered in memory.
            using var transcode = await audioTranscoder.ToOpusWebmAsync(uploadStream, limits.AudioBitrateKbps, AudioLimits.MaxStoredBytes, cancellationToken);
            if (!transcode.Success)
                return AccessResult<TrackItem>.BadRequest(transcode.Error ?? "The audio could not be processed.");

            using var transcoded = transcode.OpenRead();
            return await StoreVersion(transcoded, transcode.Length, AudioLimits.StoredContentType);
        }

        if (isDrumTab)
        {
            using var drumBuffer = new MemoryStream();
            await uploadStream.CopyToAsync(drumBuffer);
            var drumBytes = drumBuffer.ToArray();

            if (!DrumPatternValidator.TryValidate(drumBytes, out var drumError))
                return AccessResult<TrackItem>.BadRequest(drumError ?? "The drum pattern is not valid.");

            drumBuffer.Position = 0;
            return await StoreVersion(drumBuffer, drumBuffer.Length, DrumPatternFormat.ContentType);
        }

        if (IsLyricFormat(track.Format))
        {
            using var lyricBuffer = new MemoryStream();
            await uploadStream.CopyToAsync(lyricBuffer);
            uploadStream.Position = 0;

            // Strict UTF-8, no encoding detection: invalid bytes are reported, not silently accepted.
            if (!LyricSanitizer.TryDecodeUtf8(lyricBuffer.ToArray(), out var lyricContent, out var encodingError))
                return AccessResult<TrackItem>.BadRequest(encodingError);

            var sanitized = LyricSanitizer.Sanitize(lyricContent);
            if (sanitized.StrippedCharacters > 0)
            {
                logger.LogWarning(
                    "Song={SongId} Track={TrackId} lyric upload contained {StrippedCharacters} unsupported character(s)",
                    songId,
                    trackId,
                    sanitized.StrippedCharacters);
                return AccessResult<TrackItem>.BadRequest(
                    $"Lyrics contain {sanitized.StrippedCharacters} unsupported character(s). Only letters, numbers, spaces and LRC punctuation ([ ] {{ }} , : . ! ? @ # ( ) - + & ' ~ \" *) are allowed.");
            }

            if (!LyricSanitizer.TryValidate(sanitized.Text, out var lyricError))
                return AccessResult<TrackItem>.BadRequest(lyricError);

            ReplaceWithSanitizedLyric(lyricBuffer, sanitized.Text);
            return await StoreVersion(lyricBuffer, lyricBuffer.Length, file.ContentType);
        }

        return await StoreVersion(uploadStream, file.Length, file.ContentType);

        // Shared tail: checksum, versionset row, S3 upload. Takes a stream so callers decide where the bytes live.
        async Task<AccessResult<TrackItem>> StoreVersion(Stream content, long length, string storedContentType)
        {
            var filesetVersion = new FileVersionDefinition
            {
                ContentType = storedContentType,
                ChecksumSha256 = await Checksums.GetSha256Hash(content),
                FileLocation = "--",
                FileProviderId = provider.Id,
                FileSizeBytes = length,
                UploadedAt = DateTimeOffset.UtcNow
            };

            // Transactions are short: the file was validated above, the upload happens after the commit.
            var (connection, transaction) = await musicianDataAccess.CreateTransactionConnection();
            try
            {
                await musicianDataAccess.AcquireAccountQuotaLock(ownerId, connection, transaction);
                var usage = await musicianDataAccess.GetCurrentUsage(ownerId, connection, transaction);

                // Replacing a file does not double-count the version it supersedes.
                var replacedBytes = 0L;
                if (track.FileSetId is long filesetId)
                {
                    var latest = (await musicianDataAccess.Fileset.GetFileVersions(
                        filesetId,
                        onlyLatest: true,
                        connection,
                        transaction)).FirstOrDefault();
                    replacedBytes = latest?.FileSizeBytes ?? 0;
                }

                if (!limits.CanStore(Math.Max(0, usage.TotalDataBytes - replacedBytes), length))
                {
                    transaction.Rollback();
                    return AccessResult<TrackItem>.Conflict(
                        $"Your tier allows up to {limits.StorageMegabytes} MB of stored data. Delete content or upgrade before uploading more.",
                        QuotaExceededException.ErrorCode);
                }

                if (track.FileSetId == null)
                {
                    logger.LogInformation("Song={SongId} Track={TrackId} had no fileset. Creating now", songId, trackId);
                    var fileset = new FilesetDefinition
                    {
                        CreatedAt = DateTimeOffset.UtcNow,
                        IsDeleted = false,
                        OwnerId = ownerId
                    };
                    await musicianDataAccess.Fileset.SaveFileset(fileset, connection, transaction);
                    track.FileSetId = fileset.Id;
                }
                else
                {
                    logger.LogInformation(
                        "Song={SongId} Track={TrackId} has filesetId={FilesetId}. Appending new version",
                        songId,
                        trackId,
                        track.FileSetId);
                }

                filesetVersion.FilesetId = track.FileSetId;

                await musicianDataAccess.Fileset.SaveFilesetVersion(filesetVersion, connection, transaction);

                track.VersionNumber = filesetVersion.VersionNumber;
                await musicianDataAccess.Song.SaveSongTrack(track, connection, transaction);

                transaction.Commit();
            }
            finally
            {
                transaction.Dispose();
                connection.Dispose();
            }

            // Upload to S3, then after, add the FilesetVersion entry, and update track to point at this version
            var folderHash = song.OwnerId % 500;
            string key = $"songs/musician/{folderHash}/year={filesetVersion.UploadedAt.Year}/dt={filesetVersion.UploadedAt:yyyyMMdd}/{filesetVersion.Id}";
            filesetVersion.FileLocation = $"s3://{songBucket}/{key}";

            await dataTransfer.UploadData(provider, songBucket, content, key, filesetVersion.ContentType, new()
            {
                { "owner_id", song.OwnerId.ToString() },
                { "fileset_version_id", (filesetVersion.Id!.Value).ToString() }
            });

            await musicianDataAccess.Fileset.SaveFilesetVersion(filesetVersion);

            return AccessResult<TrackItem>.Ok(new TrackItem(
                track.Id!.Value,
                song.Id!.Value,
                filesetVersion.FilesetId!.Value,
                length,
                track.Name,
                track.Type,
                track.Format,
                track.CreatedAt.ToUnixTimeMilliseconds(),
                filesetVersion.VersionNumber,
                track.Configuration is not null ? JsonSerializer.Serialize(track.Configuration) : null,
                filesetVersion.UploadedAt.ToUnixTimeMilliseconds()));
        }
    }

    #endregion

    public async Task<AccessResult<string>> ImportSong(long ownerId, TierQuotaOptions limits, IFormFile? file, CancellationToken cancellationToken)
    {
        var validation = ValidateImportArchive(file, LibraryImportKind.Song);
        if (validation is not null)
            return validation;

        var tempFilePath = Path.GetTempFileName();
        try
        {
            await SaveUploadAsync(file!, tempFilePath, cancellationToken);

            var result = await songArchiveImporter.ImportSongAsync(new LibraryImportRequest(
                tempFilePath,
                ownerId,
                MaxSongs: limits.Songs,
                AudioBitrateKbps: limits.AudioBitrateKbps,
                StorageBytes: limits.StorageBytes,
                CancellationToken: cancellationToken));

            return result.Success
                ? AccessResult<string>.Ok(result.ResourceName ?? "Song")
                : AccessResult<string>.BadRequest($"Failed: {result.Failure}");
        }
        catch (QuotaExceededException ex)
        {
            return AccessResult<string>.Conflict(ex.Message, QuotaExceededException.ErrorCode);
        }
        finally
        {
            try { File.Delete(tempFilePath); } catch (IOException) { /* best effort */ }
        }
    }

    public async Task<AccessResult<string>> ImportSetlist(long ownerId, TierQuotaOptions limits, IFormFile? file, CancellationToken cancellationToken)
    {
        var validation = ValidateImportArchive(file, LibraryImportKind.Setlist);
        if (validation is not null)
            return validation;

        var tempFilePath = Path.GetTempFileName();
        try
        {
            await SaveUploadAsync(file!, tempFilePath, cancellationToken);

            if (SongArchiveImporter.HasManifest(tempFilePath))
            {
                var result = await songArchiveImporter.ImportSetlistAsync(new LibraryImportRequest(
                    tempFilePath,
                    ownerId,
                    MaxSetlists: limits.Setlists,
                    MaxSongs: limits.Songs,
                    AudioBitrateKbps: limits.AudioBitrateKbps,
                    StorageBytes: limits.StorageBytes,
                    CancellationToken: cancellationToken));

                return result.Success
                    ? AccessResult<string>.Ok(result.ResourceName ?? "Setlist")
                    : AccessResult<string>.BadRequest($"Failed: {result.Failure}");
            }

            // Legacy v1 setlist archives are lyric-only and stay within their original 100 KB budget.
            if (file!.Length > 100 * 1024)
                return AccessResult<string>.BadRequest("File exceeds 100KB limit.");

            var request = new ImportRequest(
                tempFilePath,
                "musician",
                ownerId,
                true,
                default,
                limits.Setlists,
                limits.Songs,
                limits.StorageBytes);

            var legacyResult = await setlistImporter.TryLoadAsync(request);
            if (legacyResult.success)
                return AccessResult<string>.Ok("Playlist imported successfully");

            return AccessResult<string>.BadRequest($"Failed: {legacyResult.failure}");
        }
        catch (QuotaExceededException ex)
        {
            return AccessResult<string>.Conflict(ex.Message, QuotaExceededException.ErrorCode);
        }
        finally
        {
            try { File.Delete(tempFilePath); } catch (IOException) { /* best effort */ }
        }
    }

    private static AccessResult<string>? ValidateImportArchive(IFormFile? file, LibraryImportKind kind)
    {
        if (file == null || file.Length == 0)
            return AccessResult<string>.BadRequest("No file uploaded.");

        var maxBytes = LibraryArchiveLimits.MaxRawBytes(kind);
        if (file.Length > maxBytes)
            return AccessResult<string>.BadRequest($"File exceeds {maxBytes / (1024 * 1024)} MB limit.");

        if (Path.GetExtension(file.FileName).ToLowerInvariant() != ".zip")
            return AccessResult<string>.BadRequest("Only .zip files are allowed.");

        return null;
    }

    private static async Task SaveUploadAsync(IFormFile file, string destination, CancellationToken cancellationToken)
    {
        await using var uploadStream = file.OpenReadStream();
        await using var fileStream = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await uploadStream.CopyToAsync(fileStream, cancellationToken);
    }

    private async Task<bool> OwnsSetlist(long ownerId, long setlistId)
    {
        var setlists = await musicianDataAccess.Setlist.GetSetLists(ownerId);
        return setlists.Any(s => s.Id == setlistId);
    }

    /// <summary>Replaces the uploaded lyric bytes with the sanitized bytes, never appending.</summary>
    public static void ReplaceWithSanitizedLyric(MemoryStream buffer, string sanitizedText)
    {
        var sanitizedBytes = LyricSanitizer.EncodeUtf8(sanitizedText);
        buffer.SetLength(0);
        buffer.Write(sanitizedBytes);
    }

    private static bool IsLyricFormat(string? format)
        => string.Equals(format, "LYRIC", StringComparison.OrdinalIgnoreCase);

    private static bool IsAudioFormat(string? format)
        => string.Equals(format, "AUDIO", StringComparison.OrdinalIgnoreCase);

    private static bool IsDrumTabFormat(string? format)
        => string.Equals(format, "DRUMTAB", StringComparison.OrdinalIgnoreCase);

    private static bool TryParseConfiguration(
        string? configuration,
        int maxBytes,
        string subject,
        out Dictionary<string, object?>? parsed,
        out string? error)
    {
        parsed = null;
        error = null;

        if (string.IsNullOrWhiteSpace(configuration))
            return true;

        if (!ConfigurationLimits.IsWithinLimit(configuration, maxBytes))
        {
            error = ConfigurationLimits.TooLargeMessage(subject, maxBytes);
            return false;
        }

        try
        {
            parsed = JsonSerializer.Deserialize<Dictionary<string, object?>>(configuration);
            return true;
        }
        catch (JsonException)
        {
            error = $"{subject} configuration must be valid JSON.";
            return false;
        }
    }
}
