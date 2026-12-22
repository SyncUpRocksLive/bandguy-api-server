using System.Collections.Concurrent;
using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using SyncUpRocks.Api.Caches;
using SyncUpRocks.Api.Security;
using SyncUpRocks.Data.Access.Musician.Interfaces;
using SyncUpRocks.Data.Access.Quotas;
using SyncUpRocks.Data.Access.S3;
using SyncUpRocks.Data.Importers.SetList.v1;
using SyncUpRocks.Types;

namespace SyncUpRocks.Api.Controllers;

/// <summary>
/// TODO: Replace this - with better, safer methds. As well as backed by postgresql datalayer
/// </summary>
[Authorize]
[ApiController]
[Route("api/legacy")]
public class DeprecatedController(
    ILogger<DeprecatedController> _logger,
    UserMappingCache _userMappingCache,
    IMusicianDataAccess _musicianDataAccess,
    SongInformationCache _songInformationCache,
    IS3DataTransfer _dataTransfer,
    IS3ClientProvider _s3ClientProvider,
    SetlistImporter _setListImporter,
    IOptionsMonitor<TierLimitsOptions> _tierLimits) : ControllerBase
{
    #region sets

    public record SetSongOverview(
        long Id,
        string Name,
        int SetOrder,
        int? Tracks = null,
        long? CreatedAtMsUtc = null,
        int? DurationMs = null,
        string? Configuration = null
    );

    public record SetOverview(
        long MusicianId,
        long Id,
        string Name,
        long CreatedAtMsUtc,
        SetSongOverview[] Songs
    );

    [HttpGet("user/songs/overview/{userId:Guid}")]
    public async Task<ActionResult<ApiResponseBase<SetSongOverview[]>>> GetSongs(Guid userId)
    {
        var user = await _userMappingCache.FindUserFromExternalGuid(userId);
        if (user == null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var songs = await _musicianDataAccess.Song.GetSongs(user.Id, false);

        var remapped = songs.Where(s => !s.InTrash).Select(s => new SetSongOverview(
            s.Id!.Value,
            s.Name,
            s.SetOrder,
            null,
            s.CreatedAt.ToUnixTimeMilliseconds(),
            s.DurationMilliseconds,
            null)).ToArray();

        return new ApiResponseBase<SetSongOverview[]>(true, remapped);
    }

    [HttpGet("user/sets/overview/{userId:Guid}")]
    public async Task<ActionResult<ApiResponseBase<SetOverview[]>>> GetSets(Guid userId)
    {
        var user = await _userMappingCache.FindUserFromExternalGuid(userId);
        if (user == null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var setlistOverview = await _musicianDataAccess.Setlist.GetSetListsSongsOverview(user.Id);
        var remapped = setlistOverview
        .GroupBy(x => x.SetlistId) // Grouping by ID is fastest
        .Select(group => {
            // Grab the first row for the Setlist metadata
            var first = group.First();

            return new SetOverview(
                MusicianId: first.OwnerId,
                Id: first.SetlistId!.Value,
                Name: first.SetlistName,
                // Using Milliseconds for seamless Svelte/JS Date interop
                CreatedAtMsUtc: first.SetlistCreatedAt.ToUnixTimeMilliseconds(),
                Songs: group
                    .OrderBy(s => s.SongSetOrder)
                    .Where(s => s.SongId.HasValue)
                    .Select(s => new SetSongOverview(
                        Id: s.SongId!.Value,
                        Name: s.SongName,
                        SetOrder: s.SongSetOrder
                    ))
                    .ToArray()
            );
        })
        .ToArray();

        return new ApiResponseBase<SetOverview[]>(true, remapped);
    }

    /// <summary>
    /// Create or rename a setlist
    /// </summary>
    /// <returns></returns>
    [HttpPost("user/sets/save")]
    [Authorize(Policy = AuthPolicies.EditSongs)]
    public async Task<ActionResult<ApiResponseBase<SetOverview>>> SaveSetlist(long? setlistId, string setlistName)
    {
        var currentuser = this.GetApiPrincipal();
        var user = await _userMappingCache.FindUserFromExternalGuid(currentuser.UserId);
        if (user == null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        if (string.IsNullOrWhiteSpace(setlistName))
            return BadRequest(new ApiResponseDefault(false, "Invalid Setlist Name"));

        // TODO: Catch any contraint naming errors...
        var saveDto = new SetlistDefinition
        {
            Id = setlistId,
            OwnerId = user.Id,
            Name = setlistName,
            CreatedAt = DateTimeOffset.UtcNow
        };

        if (setlistId == null)
        {
            var limits = _tierLimits.CurrentValue.ForTier(User.FindFirst(TierLimitsOptions.TierClaimType)?.Value);
            var (connection, transaction) = await _musicianDataAccess.CreateTransactionConnection(IsolationLevel.ReadCommitted);
            try
            {
                await _musicianDataAccess.AcquireAccountQuotaLock(user.Id, connection, transaction);
                var usage = await _musicianDataAccess.GetCurrentUsage(user.Id, connection, transaction);
                if (!limits.CanCreateSetlist(usage.Sets))
                {
                    transaction.Rollback();
                    return Conflict(QuotaExceeded<SetOverview>(
                        $"Your tier allows up to {limits.Setlists} setlists. Delete a setlist before creating another."));
                }

                await _musicianDataAccess.Setlist.SaveSetlist(saveDto, connection, transaction);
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
            await _musicianDataAccess.Setlist.SaveSetlist(saveDto);
        }

        return Ok(new ApiResponseBase<SetOverview>(true, new SetOverview(saveDto.OwnerId, saveDto.Id!.Value, saveDto.Name, saveDto.CreatedAt.ToUnixTimeMilliseconds(), [])));
    }

    [HttpDelete("user/sets/delete/{setlistId}")]
    [Authorize(Policy = AuthPolicies.EditSongs)]
    public async Task<ActionResult<ApiResponseBase<SetOverview[]>>> DeleteSetlist(long setlistId)
    {
        var currentuser = this.GetApiPrincipal();
        var user = await _userMappingCache.FindUserFromExternalGuid(currentuser.UserId);
        if (user == null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        await _musicianDataAccess.Setlist.DeleteSetlist(setlistId, user.Id);
        return Ok(new ApiResponseDefault(true));
    }

    [HttpDelete("user/songs/delete/{songId}")]
    [Authorize(Policy = AuthPolicies.EditSongs)]
    public async Task<ActionResult<ApiResponseBase<ApiResponseDefault>>> DeleteSong(long songId)
    {
        var currentuser = this.GetApiPrincipal();
        var user = await _userMappingCache.FindUserFromExternalGuid(currentuser.UserId);
        if (user == null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        await _musicianDataAccess.Song.PutSongToTrash(songId, user.Id);
        return Ok(new ApiResponseDefault(true));
    }

    public record SongSaveRequest(
        long? Id,
        string Name,
        int DurationMilliseconds,
        long CreatedAtMsUtc,
        string? Configuration
    );

    [HttpPost("user/songs/save")]
    [Authorize(Policy = AuthPolicies.EditSongs)]
    public async Task<ActionResult<ApiResponseBase<SongSaveRequest>>> SaveSong([FromBody] SongSaveRequest song)
    {
        var currentuser = this.GetApiPrincipal();
        var user = await _userMappingCache.FindUserFromExternalGuid(currentuser.UserId);
        if (user == null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        if (song.Id is long existingSongId)
        {
            var existingSong = await _musicianDataAccess.Song.GetSong(existingSongId);
            if (existingSong == null || existingSong.OwnerId != user.Id)
                return NotFound(new ApiResponseDefault(false, $"No song found with id='{existingSongId}'"));
        }

        var newDto = new SongDefinition
        {
            Id = song.Id,
            Name = song.Name,
            DurationMilliseconds = song.DurationMilliseconds,
            CreatedAt = DateTimeOffset.UtcNow,
            OwnerId = user.Id,
            Configuration = !string.IsNullOrWhiteSpace(song.Configuration) ? JsonSerializer.Deserialize<Dictionary<string, object?>>(song.Configuration) : null
        };

        if (song.Id == null)
        {
            var limits = _tierLimits.CurrentValue.ForTier(User.FindFirst(TierLimitsOptions.TierClaimType)?.Value);
            var (connection, transaction) = await _musicianDataAccess.CreateTransactionConnection(IsolationLevel.ReadCommitted);
            try
            {
                await _musicianDataAccess.AcquireAccountQuotaLock(user.Id, connection, transaction);
                var usage = await _musicianDataAccess.GetCurrentUsage(user.Id, connection, transaction);
                if (!limits.CanCreateSongs(usage.Songs, 1))
                {
                    transaction.Rollback();
                    return Conflict(QuotaExceeded<SongSaveRequest>(
                        $"Your tier allows up to {limits.Songs} songs in your library. Delete a song before creating another."));
                }

                await _musicianDataAccess.Song.SaveSong(newDto, connection, transaction);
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
            await _musicianDataAccess.Song.SaveSong(newDto);
        }

        return Ok(new ApiResponseBase<SongSaveRequest>(true, new SongSaveRequest(
            newDto.Id,
            newDto.Name,
            newDto.DurationMilliseconds,
            newDto.CreatedAt.ToUnixTimeMilliseconds(),
            song.Configuration
        )));
    }

    public record TrackCreateRequest(
        long? Id,
        long SongId,
        string Name,
        string Type,
        string Format,
        long CreatedAtMsUtc,
        string? Configuration
    );

    public record TrackCreateResponse(
        long Id,
        string Name
    );

    [HttpPost("user/songs/tracks/create")]
    [Authorize(Policy = AuthPolicies.EditSongs)]
    public async Task<ActionResult<ApiResponseBase<TrackCreateResponse>>> CreateTrack([FromBody] TrackCreateRequest track)
    {
        var currentuser = this.GetApiPrincipal();
        var user = await _userMappingCache.FindUserFromExternalGuid(currentuser.UserId);
        if (user == null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var song = await _musicianDataAccess.Song.GetSong(track.SongId);
        if (song == null || song.InTrash)
            return BadRequest(new ApiResponseDefault(false, "Invalid Song!"));

        if (song.OwnerId != user.Id)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var newDto = new TrackDefinition
        {
            SongId = track.SongId,
            Name = track.Name,
            Type = track.Type,
            Format = track.Format,
            CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(track.CreatedAtMsUtc),
            Configuration = !string.IsNullOrWhiteSpace(track.Configuration) ? JsonSerializer.Deserialize<Dictionary<string, object?>>(track.Configuration) : null
        };
        await _musicianDataAccess.Song.SaveSongTrack(newDto);

        return Ok(new ApiResponseBase<TrackCreateResponse>(true, new TrackCreateResponse(newDto.Id!.Value, newDto.Name)));
    }

    public record TrackUpdateRequest(
        string Name,
        string Type,
        string Format,
        string? Configuration
    );

    [HttpPut("user/songs/{songId}/tracks/{trackId}")]
    [Authorize(Policy = AuthPolicies.EditSongs)]
    public async Task<ActionResult<ApiResponseBase<Track>>> SaveTrack(
        long songId,
        long trackId,
        [FromBody] TrackUpdateRequest track)
    {
        var currentuser = this.GetApiPrincipal();
        var user = await _userMappingCache.FindUserFromExternalGuid(currentuser.UserId);
        if (user == null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var (song, existingTrack) = await _musicianDataAccess.Song.GetSongAndTrack(songId, trackId);
        if (song == null || song.InTrash)
            return NotFound(new ApiResponseDefault(false, $"No song found with id='{songId}'"));
        if (song.OwnerId != user.Id)
            return Unauthorized(new ApiResponseDefault(false, "Cannot edit another user's song."));
        if (existingTrack == null)
            return NotFound(new ApiResponseDefault(false, $"No track found with id='{trackId}'"));

        existingTrack.Name = track.Name;
        existingTrack.Type = track.Type;
        existingTrack.Format = track.Format;
        existingTrack.Configuration = !string.IsNullOrWhiteSpace(track.Configuration)
            ? JsonSerializer.Deserialize<Dictionary<string, object?>>(track.Configuration)
            : null;

        await _musicianDataAccess.Song.SaveSongTrack(existingTrack);

        var fileSizeBytes = 0L;
        if (existingTrack.FileSetId.HasValue)
        {
            var completeSong = await _musicianDataAccess.GetSongComplete(songId);
            fileSizeBytes = completeSong?.LatestFileVersions
                .Where(version => version.FilesetId == existingTrack.FileSetId)
                .Sum(version => version.FileSizeBytes) ?? 0;
        }

        return Ok(new ApiResponseBase<Track>(true, new Track(
            existingTrack.Id!.Value,
            existingTrack.SongId,
            existingTrack.FileSetId ?? 0,
            fileSizeBytes,
            existingTrack.Name,
            existingTrack.Type,
            existingTrack.Format,
            existingTrack.CreatedAt.ToUnixTimeMilliseconds(),
            existingTrack.VersionNumber,
            existingTrack.Configuration is not null ? JsonSerializer.Serialize(existingTrack.Configuration) : null
        )));
    }

    [HttpDelete("user/songs/{songId}/tracks/{trackId}/delete")]
    [Authorize(Policy = AuthPolicies.EditSongs)]
    public async Task<ActionResult<ApiResponseBase<ApiResponseDefault>>> DeleteSong(long songId, long trackId)
    {
        var currentuser = this.GetApiPrincipal();
        var user = await _userMappingCache.FindUserFromExternalGuid(currentuser.UserId);
        if (user == null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        await _musicianDataAccess.Song.DeleteTrack(songId, trackId, user.Id);
        return Ok(new ApiResponseDefault(true));
    }

    [HttpPost("user/sets/overview/save/")]
    [Authorize(Policy = AuthPolicies.EditSongs)]
    public async Task<ActionResult<ApiResponseBase<ApiResponseDefault>>> SaveSetlistSongs(long setlistId, [FromBody] SetSongOverview[] songs)
    {
        var currentuser = this.GetApiPrincipal();
        var user = await _userMappingCache.FindUserFromExternalGuid(currentuser.UserId);
        if (user == null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        if (songs.Length == 0)
            return BadRequest(new ApiResponseDefault(false, "Cannot Remove all objects from Setlist"));

        if (songs.Length > 100)
            return BadRequest(new ApiResponseDefault(false, "Too Many Songs"));

        if (!songs.All(s => s.Id > 0))
            return BadRequest(new ApiResponseDefault(false, "Songs add to set must exist already"));

        var existingSet = await _musicianDataAccess.Setlist.GetSetlistSongsBySetlistId(setlistId);
        if (existingSet.Count == 0)
            return NotFound(new ApiResponseDefault(false, "Setlist not found"));

        if (!existingSet.All(s => s.OwnerId == user.Id))
            return Unauthorized(new ApiResponseDefault(false, "Cannot Edit Other User Setlists"));

        // Ensure all IDs are valid songs, owned by current user. Shortcut - load all user songs
        // FUTURE: Postgres supports ARRAYS! Should use ANY(@Ids) in sql query.
        var userSongIds = (await _musicianDataAccess.Song.GetSongs(user.Id, false)).Select(us => us.Id).ToHashSet();
        if (!songs.All(s => userSongIds.Contains(s.Id)))
            return BadRequest(new ApiResponseDefault(false, "Invalid Song List"));

        // TODO: Change replace implementation to update/insert/delete vs drop and replace
        await _musicianDataAccess.Setlist.ReplaceSetlistSongs(setlistId, user.Id, [.. songs.Select(s => new SetlistSongDefinition { SongId = s.Id, SetOrder = s.SetOrder })]);

        return Ok(new ApiResponseDefault(true));
    }

    public record Track(     
        long Id,
        long SongId,
        long FileSetId,
        long FileSizeBytes,
        string Name,
        string Type,
        string Format,
        long CreatedAtMsUtc,
        long? VersionNumber,
        string? Configuration
    );

    public record Song(
        long Id,
        long MusicianId,
        string Name,
        int DurationMilliseconds,
        long CreatedAtMsUtc,
        int SetOrder,
        string? Configuration,
        long TotalFileSizeBytes,
        Track[] Tracks
    );

    public record SetComplete(
        long MusicianId,
        long Id,
        string Name,
        long CreatedAtMsUtc,
        Song[] Songs
    );


    [HttpGet("user/sets/complete/{setlistId}")]
    public async Task<ActionResult<ApiResponseBase<SetComplete>>> GetCompleteSets(long setlistId, bool useCache = true)
    {
        var data = await _songInformationCache.GetCompleteMusicianSetlist(setlistId, useCache);
        if (data == null)
            return NotFound(new ApiResponseDefault(false, $"No setlist found with id='{setlistId}'"));

        // 1. Create a lookup for Tracks grouped by SongId for O(n) speed
        var tracksBySong = data.Tracks
            .ToLookup(t => t.SongId);
        var fileSizeByFilesetId = data.LatestFileVersions
            .Where(version => version.FilesetId.HasValue)
            .GroupBy(version => version.FilesetId!.Value)
            .ToDictionary(group => group.Key, group => group.Sum(version => version.FileSizeBytes));

        // 2. Project the Songs and nest their respective Tracks
        var songDtos = data.Songs
            .Where(s => s.Id.HasValue)
            .Select(s => new Song(
                Id: s.Id!.Value,
                MusicianId: data.Set.OwnerId,
                Name: s.Name,
                DurationMilliseconds: s.DurationMilliseconds,
                CreatedAtMsUtc: s.CreatedAt.ToUnixTimeMilliseconds(),
                SetOrder: s.SetOrder,
                Configuration: s.Configuration != null ? JsonSerializer.Serialize(s.Configuration) : null,
                TotalFileSizeBytes: tracksBySong[s.Id!.Value]
                    .Sum(t => t.FileSetId.HasValue ? fileSizeByFilesetId.GetValueOrDefault(t.FileSetId.Value) : 0),
                Tracks: tracksBySong[s.Id!.Value]
                    .Select(t => new Track(
                        Id: t.Id ?? 0,
                        SongId: t.SongId,
                        FileSetId: t.FileSetId ?? 0,
                        FileSizeBytes: t.FileSetId.HasValue ? fileSizeByFilesetId.GetValueOrDefault(t.FileSetId.Value) : 0,
                        Name: t.Name,
                        Type: t.Type,
                        Format: t.Format,
                        CreatedAtMsUtc: t.CreatedAt.ToUnixTimeMilliseconds(),
                        VersionNumber: t.VersionNumber,
                        Configuration: t.Configuration != null ? JsonSerializer.Serialize(t.Configuration) : null
                    ))
                    .ToArray()
            ))
            .ToArray();

        // 3. Assemble the final SetComplete record
        return new ApiResponseBase<SetComplete>(true, new SetComplete(
            MusicianId: data.Set.OwnerId,
            Id: data.Set.Id!.Value,
            Name: data.Set.Name,
            CreatedAtMsUtc: data.Set.CreatedAt.ToUnixTimeMilliseconds(),
            Songs: songDtos
        ));
    }

    [HttpGet("user/songs/complete/{songId}")]
    public async Task<ActionResult<ApiResponseBase<Song>>> GetCompleteSong(long songId)
    {
        var data = await _musicianDataAccess.GetSongComplete(songId);
        if (data == null)
            return NotFound(new ApiResponseDefault(false, $"No song found with id='{songId}'"));

        // 1. Create a lookup for Tracks grouped by SongId for O(n) speed
        var tracksBySong = data.Tracks
            .ToLookup(t => t.SongId);
        var fileSizeByFilesetId = data.LatestFileVersions
            .Where(version => version.FilesetId.HasValue)
            .GroupBy(version => version.FilesetId!.Value)
            .ToDictionary(group => group.Key, group => group.Sum(version => version.FileSizeBytes));
        var songTracks = tracksBySong[data.Song.Id!.Value];

        // 2. Project the Songs and nest their respective Tracks
        var songDto = new Song(
                Id: data.Song.Id!.Value,
                MusicianId: data.Song.OwnerId,
                Name: data.Song.Name,
                DurationMilliseconds: data.Song.DurationMilliseconds,
                CreatedAtMsUtc: data.Song.CreatedAt.ToUnixTimeMilliseconds(),
                SetOrder: 0,
                Configuration: data.Song.Configuration != null ? JsonSerializer.Serialize(data.Song.Configuration) : null,
                TotalFileSizeBytes: songTracks
                    .Sum(t => t.FileSetId.HasValue ? fileSizeByFilesetId.GetValueOrDefault(t.FileSetId.Value) : 0),
                Tracks: songTracks
                    .Select(t => new Track(
                        Id: t.Id ?? 0,
                        SongId: t.SongId,
                        FileSetId: t.FileSetId ?? 0,
                        FileSizeBytes: t.FileSetId.HasValue ? fileSizeByFilesetId.GetValueOrDefault(t.FileSetId.Value) : 0,
                        Name: t.Name,
                        Type: t.Type,
                        Format: t.Format,
                        CreatedAtMsUtc: t.CreatedAt.ToUnixTimeMilliseconds(),
                        VersionNumber: t.VersionNumber,
                        Configuration: t.Configuration != null ? JsonSerializer.Serialize(t.Configuration) : null
                    ))
                    .ToArray()
            );

        // 3. Assemble the final SetComplete record
        return new ApiResponseBase<Song>(true, songDto);
    }

    [HttpGet("user/file/{filesetId}/{fileVersionId}/data")]
    public async Task<ActionResult> GetFilesetVersionDataById(long filesetId, long fileVersionId, CancellationToken token)
    {
        // FUTURE: optimize query - use fileVersionId
        var fileversions = await _musicianDataAccess.Fileset.GetFileVersions(filesetId, false);

        var version = fileversions.FirstOrDefault(f => f.Id == fileVersionId);
        if (version == null)
            return NotFound(new ApiResponseDefault(false, $"No file version found with version id='{fileVersionId}'"));

        var stream = await _dataTransfer.GetDataStream(version.FileProviderId!.Value, version.FileLocation);
        return File(stream, "application/lrc");
    }

    [HttpGet("user/file/{filesetId}/data")]
    public async Task<ActionResult> GetFilesetVersionDataByVersion(long filesetId, long? fileVersion, CancellationToken token)
    {
        var fileversions = await _musicianDataAccess.Fileset.GetFileVersions(filesetId, false);

        var version = fileVersion != null ? 
            fileversions.FirstOrDefault(f => f.VersionNumber == fileVersion) : 
            fileversions.OrderByDescending(f => f.VersionNumber).FirstOrDefault();

        if (version == null)
            return NotFound(new ApiResponseDefault(false, $"No file version found with version ='{fileVersion}'"));

        _logger.LogInformation("GetFilesetVersionDataByByVersion: user asked for: filesetId={filesetId} fileVersion={fileVersion}, found: versionId={version}", filesetId, fileVersion, version.Id);

        var stream = await _dataTransfer.GetDataStream(version.FileProviderId!.Value, version.FileLocation);
        return File(stream, "application/lrc");
    }

    #endregion

    IReadOnlyList<string> SupportedContentTypes = [ "application/text", "application/lrc", "text/plain", "application/octet-stream"];

    [HttpPost("user/songs/{songId}/tracks/{trackId}/fileset/new")]
    [Authorize(Policy = AuthPolicies.EditSongs)]
    [EnableRateLimiting("upload_limit")]
    [RequestSizeLimit(15000)]
    public async Task<ActionResult<ApiResponseBase<Track>>> UserNewFilesetData(IFormFile file, long songId, long trackId)
    {
        // TODO: Refactor this out to a new class in Data Importer project
        // Grab configuration - sanity check
        var provider = await _s3ClientProvider.GetFileProviderClient("data-store");
        if (provider == null || !provider.Buckets.TryGetValue("song", out var songBucket))
        {
            _logger.LogWarning("No Song Bucket!");
            throw new InvalidOperationException("No bucket configuration available");
        }

        var apiUser = this.GetApiPrincipal();
        var localUser = await _userMappingCache.FindUserFromExternalGuid(apiUser.UserId);
        if (localUser == null)
            return Unauthorized(new ApiResponseDefault(false, "Invalid User"));

        // Basic validations
        if (songId <= 0 || trackId <= 0)
            return BadRequest(new ApiResponseDefault(false, "Invalid IDs"));

        if (file == null || file.Length == 0)
            return BadRequest(new ApiResponseDefault(false, "No file uploaded."));

        // Transport cap. LyricSanitizer.MaxBytes is the same number, so the editor can refuse
        // an oversized lyric before it ever reaches this 413.
        if (file.Length > LyricSanitizer.MaxBytes)
            return StatusCode(StatusCodes.Status413PayloadTooLarge, new ApiResponseDefault(false, "File exceeds limit."));

        if (!SupportedContentTypes.Contains(file.ContentType.ToLowerInvariant()))
            return BadRequest(new ApiResponseDefault(false, ("Unsupported Content Type")));

        using var uploadStream = file.OpenReadStream();
        if (!uploadStream.CanSeek)
        {
            _logger.LogError("In this case, we need to save file to disk so we can seek, examine, checksum, etc it");
            return BadRequest(new ApiResponseDefault(false, "Unsuported Upload - no seek"));
        }

        // Find Track - if track has no filesetId, one will be created
        var (song, track) = await _musicianDataAccess.Song.GetSongAndTrack(songId, trackId);
        if (song == null || song.InTrash)
            return BadRequest(new ApiResponseDefault(false, "Song does not exist"));

        if (track == null)
            return BadRequest(new ApiResponseDefault(false, "Track does not exist"));

        if (song.OwnerId != localUser.Id)
            return BadRequest(new ApiResponseDefault(false, "Invalid Owner"));

        // Read through stream, ensuring content looks legit - line counts, line length, and allowed lyric characters.
        // The frontend sanitises first; this is the server side double check before anything is stored.
        // For lyrics the stream that is checksummed and stored is the *cleaned* text, so what
        // was validated is exactly what lands in the bucket (no carriage returns, no
        // blank lines). Otherwise the stored bytes could differ from the checked ones.
        using var sanitizedLyricStream = new MemoryStream();
        Stream storedStream = uploadStream;
        var storedLength = file.Length;
        if (IsLyricFormat(track.Format))
        {
            using var lyricBuffer = new MemoryStream();
            await uploadStream.CopyToAsync(lyricBuffer);
            uploadStream.Position = 0;

            // Strict UTF-8, no encoding detection: invalid bytes are reported, not silently accepted.
            // A byte order mark is not special-cased - it decodes to U+FEFF, which the sanitizer strips.
            if (!LyricSanitizer.TryDecodeUtf8(lyricBuffer.ToArray(), out var lyricContent, out var encodingError))
                return BadRequest(new ApiResponseDefault(false, encodingError));

            var sanitized = LyricSanitizer.Sanitize(lyricContent);
            if (sanitized.StrippedCharacters > 0)
            {
                _logger.LogWarning("Song={SongId} Track={TrackId} lyric upload contained {StrippedCharacters} unsupported character(s)", songId, trackId, sanitized.StrippedCharacters);
                return BadRequest(new ApiResponseDefault(false, $"Lyrics contain {sanitized.StrippedCharacters} unsupported character(s). Only letters, numbers, spaces and LRC punctuation ([ ] {{ }} , : . ! ? @ # ( ) - + & ' ~ \" *) are allowed."));
            }

            // Validate the sanitized text: the sanitizer drops blank lines, so the line budget
            // has to be measured on what is actually stored.
            if (!LyricSanitizer.TryValidate(sanitized.Text, out var lyricError))
                return BadRequest(new ApiResponseDefault(false, lyricError));

            var sanitizedBytes = LyricSanitizer.EncodeUtf8(sanitized.Text);
            sanitizedLyricStream.Write(sanitizedBytes);
            sanitizedLyricStream.Position = 0;
            storedStream = sanitizedLyricStream;
            storedLength = sanitizedBytes.Length;
        }

        var filesetVersion = new FileVersionDefinition
        {
            ContentType = file.ContentType,
            ChecksumSha256 = await Checksums.GetSha256Hash(storedStream),
            FileLocation = "--",
            FileProviderId = provider.Id,
            FileSizeBytes = storedLength,
            UploadedAt = DateTimeOffset.UtcNow
        };

        // Create a transaction for multiple updates/adds now (not keeping transaction held while scanning file above)
        var (connection, transaction) = await _musicianDataAccess.CreateTransactionConnection();
        try
        {
            if (track.FileSetId == null)
            {
                _logger.LogInformation("Song={SongId} Track={TrackId} had no fileset. Creating now", songId, trackId);
                var fileset = new FilesetDefinition
                {
                    CreatedAt = DateTimeOffset.UtcNow,
                    IsDeleted = false,
                    OwnerId = localUser.Id
                };
                await _musicianDataAccess.Fileset.SaveFileset(fileset, connection, transaction);
                track.FileSetId = fileset.Id;
            }
            else
            {
                _logger.LogInformation("Song={SongId} Track={TrackId} has filesetId={FilesetId}. Appending new version", songId, trackId, track.FileSetId);
            }

            // Save this first, upload after and update
            filesetVersion.FilesetId = track.FileSetId;

            await _musicianDataAccess.Fileset.SaveFilesetVersion(filesetVersion, connection, transaction);

            // Reset track to point at whatever latest song data became (also, save updated fileset id)
            track.VersionNumber = filesetVersion.VersionNumber;
            await _musicianDataAccess.Song.SaveSongTrack(track, connection, transaction);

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

        await _dataTransfer.UploadData(provider, songBucket, storedStream, key, filesetVersion.ContentType, new() {
                    { "owner_id", song.OwnerId.ToString() },
                    { "fileset_version_id", (filesetVersion.Id!.Value).ToString() }
                });

        await _musicianDataAccess.Fileset.SaveFilesetVersion(filesetVersion);

        return Ok(new ApiResponseBase<Track>(true, new Track(
            track.Id!.Value,
            song.Id!.Value,
            filesetVersion.FilesetId!.Value,
            storedLength,
            track.Name,
            track.Type,
            track.Format,
            track.CreatedAt.ToUnixTimeMilliseconds(),
            filesetVersion.VersionNumber,
            JsonSerializer.Serialize(track.Configuration))));
    }

    private static bool IsLyricFormat(string? format)
        => string.Equals(format, "LYRIC", StringComparison.OrdinalIgnoreCase);

    [HttpPost("user/setslist/import")]
    [Authorize(Policy = AuthPolicies.EditSongs)]
    [EnableRateLimiting("upload_limit")]
    [RequestSizeLimit(100 * 1024)]
    public async Task<IActionResult> UserImportSetlist(IFormFile file)
    {
        var apiUser = this.GetApiPrincipal();
        var localUser = await _userMappingCache.FindUserFromExternalGuid(apiUser.UserId);
        if (localUser == null)
            return Forbid("Invalid User");

        // 1. Basic validation
        if (file == null || file.Length == 0)
            return BadRequest("No file uploaded.");

        // 2. Strict Size Check (Redundant if attribute is used, but good for safety)
        if (file.Length > 100 * 1024)
            return StatusCode(StatusCodes.Status413PayloadTooLarge, "File exceeds 1MB limit.");

        // 3. Extension Check
        var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (extension != ".zip")
            return BadRequest("Only .zip files are allowed.");

        try
        {
            // TODO: handle decompress as stream - all the way down.
            string tempFilePath = Path.GetTempFileName();
            using (var uploadStream = file.OpenReadStream())
            using (var fileStream = new FileStream(tempFilePath, FileMode.Create, FileAccess.Write))
            {
                // Efficiently copy the upload contents to the local temp file
                await uploadStream.CopyToAsync(fileStream);
            }

            var limits = _tierLimits.CurrentValue.ForTier(User.FindFirst(TierLimitsOptions.TierClaimType)?.Value);
            var request = new ImportRequest(
                tempFilePath,
                "musician",
                localUser.Id,
                true,
                default,
                limits.Setlists,
                limits.Songs);
            var result = await _setListImporter.TryLoadAsync(request);
            
            // TODO: Return ID / NAME
            if (result.success)
                return Ok(new { message = "Playlist imported successfully" });

            return BadRequest($"Failed: {result.failure}");
        }
        catch (QuotaExceededException ex)
        {
            return Conflict(QuotaExceeded<object>(ex.Message));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unable to import setlist");
            return StatusCode(500, "Internal server error during import.");
        }
    }

    private static ApiResponseBase<T> QuotaExceeded<T>(string message) =>
        new(false, default, message, QuotaExceededException.ErrorCode);
}
