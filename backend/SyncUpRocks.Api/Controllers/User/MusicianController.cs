using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SyncUpRocks.Api.Caches;
using SyncUpRocks.Api.Security;
using SyncUpRocks.Api.Services;
using SyncUpRocks.Data.Access.Musician.Interfaces;
using SyncUpRocks.Data.Access.Quotas;
using SyncUpRocks.Data.Importers.Library.v1;

namespace SyncUpRocks.Api.Controllers.User;

/// <summary>
/// Owner-facing library API used by the Mixing Room. Every route reads and writes the calling account's own
/// songs/setlists/files; the owner is always taken from the authenticated principal, never from the request.
/// </summary>
[Authorize]
[ApiController]
[Route("api/musician")]
public class MusicianController(
    UserMappingCache userMappingCache,
    IMusicianDataAccess musicianDataAccess,
    SongReadAccess songReadAccess,
    SongWriteAccess songWriteAccess,
    SongArchiveExporter songArchiveExporter,
    QuotaLimits quotaLimits) : ControllerBase
{
    [HttpGet]
    public ActionResult<ApiResponseBase<string>> Get()
    {
        return new ApiResponseBase<string>(true, "APIs for UserProfile private");
    }

    [HttpGet("usage")]
    public async Task<ActionResult<ApiResponseBase<MusicianCurrentUsage>>> GetCurrentUsage(CancellationToken cancellationToken)
    {
        var user = await CurrentUser(cancellationToken);
        if (user is null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var usage = await musicianDataAccess.GetCurrentUsage(user.Id, cancellationToken: cancellationToken);
        return Ok(new ApiResponseBase<MusicianCurrentUsage>(true, usage));
    }

    [HttpGet("plan")]
    public async Task<ActionResult<ApiResponseBase<MusicianPlan>>> GetPlan(CancellationToken cancellationToken)
    {
        var user = await CurrentUser(cancellationToken);
        if (user is null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var subject = QuotaSubject.Musician(user.Id);
        var tierName = await quotaLimits.GetTierName(subject, cancellationToken);
        var limits = await quotaLimits.GetLimits(subject, cancellationToken);
        var usage = await musicianDataAccess.GetCurrentUsage(user.Id, cancellationToken: cancellationToken);

        // Config binding enumerates tier keys alphabetically, so order the ladder explicitly.
        var tiers = quotaLimits.TiersFor(QuotaSubjectKind.Musician)
            .OrderBy(tier => tier.Value.TierLevel)
            .ThenBy(tier => tier.Value.PriceMonthlyUsd)
            .ThenBy(tier => tier.Value.Songs)
            .Select(tier => new MusicianTierInfo(tier.Key, tier.Value.PriceMonthlyUsd, ToLimits(tier.Value)))
            .ToList();

        return Ok(new ApiResponseBase<MusicianPlan>(true, new MusicianPlan(
            tierName,
            ToLimits(limits),
            usage,
            tiers)));
    }

    private static MusicianPlanLimits ToLimits(TierQuotaOptions limits) => new(
        limits.Setlists,
        limits.Songs,
        limits.Bands,
        limits.ActiveJamSessions,
        limits.ClientsPerJam,
        limits.AudioTracksPerSong,
        limits.AudioUploadMegabytes,
        limits.AudioBitrateKbps,
        limits.StorageMegabytes);

    #region reads

    [HttpGet("songs/overview")]
    public async Task<ActionResult<ApiResponseBase<SongOverviewItem[]>>> GetSongsOverview(CancellationToken cancellationToken)
    {
        var user = await CurrentUser(cancellationToken);
        if (user is null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var songs = await songReadAccess.GetSongsOverview(user.Id);
        return Ok(new ApiResponseBase<SongOverviewItem[]>(true, songs));
    }

    [HttpGet("sets/overview")]
    public async Task<ActionResult<ApiResponseBase<SetOverviewItem[]>>> GetSetsOverview(CancellationToken cancellationToken)
    {
        var user = await CurrentUser(cancellationToken);
        if (user is null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var setlists = await songReadAccess.GetSetlistsOverview(user.Id);
        return Ok(new ApiResponseBase<SetOverviewItem[]>(true, setlists));
    }

    [HttpGet("sets/complete/{setlistId}")]
    public async Task<ActionResult<ApiResponseBase<SetCompleteItem>>> GetCompleteSet(
        long setlistId,
        CancellationToken cancellationToken,
        bool useCache = true)
    {
        var user = await CurrentUser(cancellationToken);
        if (user is null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var setlist = await songReadAccess.GetSetlistComplete(setlistId, useCache);
        if (setlist is null || setlist.MusicianId != user.Id)
            return NotFound(new ApiResponseDefault(false, $"No setlist found with id='{setlistId}'"));

        return Ok(new ApiResponseBase<SetCompleteItem>(true, setlist));
    }

    [HttpGet("songs/complete/{songId}")]
    public async Task<ActionResult<ApiResponseBase<SongItem>>> GetCompleteSong(long songId, CancellationToken cancellationToken)
    {
        var user = await CurrentUser(cancellationToken);
        if (user is null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var song = await songReadAccess.GetSongComplete(songId);
        if (song is null || song.MusicianId != user.Id)
            return NotFound(new ApiResponseDefault(false, $"No song found with id='{songId}'"));

        return Ok(new ApiResponseBase<SongItem>(true, song));
    }

    [HttpGet("songs/{songId}/export")]
    public async Task<IActionResult> ExportSong(long songId, CancellationToken cancellationToken)
    {
        var user = await CurrentUser(cancellationToken);
        if (user is null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var result = await songArchiveExporter.ExportSongAsync(user.Id, songId, cancellationToken);
        return ToArchiveFile(result);
    }

    [HttpGet("sets/{setlistId}/export")]
    public async Task<IActionResult> ExportSetlist(long setlistId, CancellationToken cancellationToken)
    {
        var user = await CurrentUser(cancellationToken);
        if (user is null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var result = await songArchiveExporter.ExportSetlistAsync(user.Id, setlistId, cancellationToken);
        return ToArchiveFile(result);
    }

    private IActionResult ToArchiveFile(LibraryExportResult result)
    {
        if (result.Status == LibraryExportStatus.NotFound)
            return NotFound(new ApiResponseDefault(false, result.Failure ?? "Not found."));

        if (result.Status == LibraryExportStatus.Forbidden)
            return Forbid();

        if (result.Status != LibraryExportStatus.Ok || result.FilePath is null)
            return BadRequest(new ApiResponseDefault(false, result.Failure ?? "Unable to build export."));

        var stream = new FileStream(
            result.FilePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);

        return File(stream, "application/zip", result.FileName ?? "library.zip");
    }

    [HttpGet("file/{filesetId}/{fileVersionId}/data")]
    public async Task<IActionResult> GetFileVersionDataById(long filesetId, long fileVersionId, CancellationToken cancellationToken)
    {
        var user = await CurrentUser(cancellationToken);
        if (user is null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var fileset = await songReadAccess.GetFileset(filesetId);
        if (fileset is null || fileset.OwnerId != user.Id || fileset.IsDeleted)
            return NotFound(new ApiResponseDefault(false, $"No fileset found with id='{filesetId}'"));

        var version = await songReadAccess.GetFileVersion(filesetId, fileVersionId, null);
        if (version is null)
            return NotFound(new ApiResponseDefault(false, $"No file version found with version id='{fileVersionId}'"));

        if (this.IsNotModified(version))
            return this.NotModified(version, immutable: true);

        var content = await songReadAccess.OpenFileVersion(version);
        if (content is null)
            return NotFound(new ApiResponseDefault(false, $"No file version found with version id='{fileVersionId}'"));

        return this.FileVersionResult(content, immutable: true);
    }

    [HttpGet("file/{filesetId}/data")]
    public async Task<IActionResult> GetFileVersionDataByVersion(long filesetId, int? fileVersion, CancellationToken cancellationToken)
    {
        var user = await CurrentUser(cancellationToken);
        if (user is null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var fileset = await songReadAccess.GetFileset(filesetId);
        if (fileset is null || fileset.OwnerId != user.Id || fileset.IsDeleted)
            return NotFound(new ApiResponseDefault(false, $"No fileset found with id='{filesetId}'"));

        var version = await songReadAccess.GetFileVersion(filesetId, null, fileVersion);
        if (version is null)
            return NotFound(new ApiResponseDefault(false, $"No file version found with version='{fileVersion}'"));

        // No version in the URL means "latest", which changes on re-upload - revalidate rather than cache.
        var immutable = fileVersion is not null;

        if (this.IsNotModified(version))
            return this.NotModified(version, immutable);

        var content = await songReadAccess.OpenFileVersion(version);
        if (content is null)
            return NotFound(new ApiResponseDefault(false, $"No file version found with version='{fileVersion}'"));

        return this.FileVersionResult(content, immutable);
    }

    #endregion

    #region setlists

    [HttpPost("sets/save")]
    [Authorize(Policy = AuthPolicies.EditSongs)]
    public async Task<IActionResult> SaveSetlist(long? setlistId, string setlistName, CancellationToken cancellationToken)
    {
        var user = await CurrentUser(cancellationToken);
        if (user is null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var result = await songWriteAccess.SaveSetlist(user.Id, await Limits(user, cancellationToken), setlistId, setlistName);
        return this.ToApiResponse(result);
    }

    [HttpDelete("sets/delete/{setlistId}")]
    [Authorize(Policy = AuthPolicies.EditSongs)]
    public async Task<IActionResult> DeleteSetlist(long setlistId, CancellationToken cancellationToken)
    {
        var user = await CurrentUser(cancellationToken);
        if (user is null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var result = await songWriteAccess.DeleteSetlist(user.Id, setlistId);
        return this.ToApiResponse(result);
    }

    [HttpPost("sets/overview/save")]
    [Authorize(Policy = AuthPolicies.EditSongs)]
    public async Task<IActionResult> SaveSetlistSongs(long setlistId, [FromBody] SongOverviewItem[] songs, CancellationToken cancellationToken)
    {
        var user = await CurrentUser(cancellationToken);
        if (user is null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var result = await songWriteAccess.SaveSetlistSongs(user.Id, setlistId, songs ?? []);
        return this.ToApiResponse(result);
    }

    /// <summary>Setlist pacing: which gaps count in, which ones break, which just go.</summary>
    [HttpPost("sets/{setlistId}/configuration")]
    [Authorize(Policy = AuthPolicies.EditSongs)]
    public async Task<IActionResult> SaveSetlistConfiguration(
        long setlistId,
        [FromBody] SetlistConfigurationRequest request,
        CancellationToken cancellationToken)
    {
        var user = await CurrentUser(cancellationToken);
        if (user is null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var result = await songWriteAccess.SaveSetlistConfiguration(user.Id, setlistId, request?.Configuration);
        return this.ToApiResponse(result);
    }

    #endregion

    #region songs

    [HttpPost("songs/save")]
    [Authorize(Policy = AuthPolicies.EditSongs)]
    public async Task<IActionResult> SaveSong([FromBody] SongSaveRequest song, CancellationToken cancellationToken)
    {
        var user = await CurrentUser(cancellationToken);
        if (user is null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var result = await songWriteAccess.SaveSong(user.Id, await Limits(user, cancellationToken), song);
        return this.ToApiResponse(result);
    }

    [HttpDelete("songs/delete/{songId}")]
    [Authorize(Policy = AuthPolicies.EditSongs)]
    public async Task<IActionResult> DeleteSong(long songId, CancellationToken cancellationToken)
    {
        var user = await CurrentUser(cancellationToken);
        if (user is null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var result = await songWriteAccess.PutSongToTrash(user.Id, songId);
        return this.ToApiResponse(result);
    }

    #endregion

    #region tracks

    [HttpPost("songs/tracks/create")]
    [Authorize(Policy = AuthPolicies.EditSongs)]
    public async Task<IActionResult> CreateTrack([FromBody] TrackCreateRequest track, CancellationToken cancellationToken)
    {
        var user = await CurrentUser(cancellationToken);
        if (user is null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var result = await songWriteAccess.CreateTrack(user.Id, await Limits(user, cancellationToken), track);
        return this.ToApiResponse(result);
    }

    [HttpPut("songs/{songId}/tracks/{trackId}")]
    [Authorize(Policy = AuthPolicies.EditSongs)]
    public async Task<IActionResult> SaveTrack(long songId, long trackId, [FromBody] TrackUpdateRequest track, CancellationToken cancellationToken)
    {
        var user = await CurrentUser(cancellationToken);
        if (user is null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var result = await songWriteAccess.SaveTrack(user.Id, songId, trackId, track);
        return this.ToApiResponse(result);
    }

    [HttpDelete("songs/{songId}/tracks/{trackId}/delete")]
    [Authorize(Policy = AuthPolicies.EditSongs)]
    public async Task<IActionResult> DeleteTrack(long songId, long trackId, CancellationToken cancellationToken)
    {
        var user = await CurrentUser(cancellationToken);
        if (user is null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var result = await songWriteAccess.DeleteTrack(user.Id, songId, trackId);
        return this.ToApiResponse(result);
    }

    [HttpPost("songs/{songId}/tracks/{trackId}/fileset/new")]
    [Authorize(Policy = AuthPolicies.EditSongs)]
    [EnableRateLimiting("upload_limit")]
    [RequestSizeLimit(31 * 1024 * 1024)] // 30 MB hard cap; the service applies the tier limit on top
    public async Task<IActionResult> UploadTrackFile([FromForm] IFormFile file, long songId, long trackId, CancellationToken cancellationToken)
    {
        var user = await CurrentUser(cancellationToken);
        if (user is null)
            return Unauthorized(new ApiResponseDefault(false, "Invalid User"));

        var result = await songWriteAccess.UploadTrackFile(user.Id, await Limits(user, cancellationToken), songId, trackId, file, cancellationToken);
        return this.ToApiResponse(result);
    }

    #endregion

    [HttpPost("songs/import")]
    [Authorize(Policy = AuthPolicies.EditSongs)]
    [EnableRateLimiting("upload_limit")]
    [RequestSizeLimit(15 * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 15 * 1024 * 1024)]
    public async Task<IActionResult> ImportSong([FromForm] IFormFile file, CancellationToken cancellationToken)
    {
        var user = await CurrentUser(cancellationToken);
        if (user is null)
            return Unauthorized(new ApiResponseDefault(false, "Invalid User"));

        var result = await songWriteAccess.ImportSong(user.Id, await Limits(user, cancellationToken), file, cancellationToken);
        if (result.Outcome != AccessOutcome.Ok)
            return this.ToApiResponse(result);

        return Ok(new { message = result.Value });
    }

    [HttpPost("sets/import")]
    [Authorize(Policy = AuthPolicies.EditSongs)]
    [EnableRateLimiting("upload_limit")]
    [RequestSizeLimit(50 * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 50 * 1024 * 1024)]
    public async Task<IActionResult> ImportSetlist([FromForm] IFormFile file, CancellationToken cancellationToken)
    {
        var user = await CurrentUser(cancellationToken);
        if (user is null)
            return Unauthorized(new ApiResponseDefault(false, "Invalid User"));

        var result = await songWriteAccess.ImportSetlist(user.Id, await Limits(user, cancellationToken), file, cancellationToken);
        if (result.Outcome != AccessOutcome.Ok)
            return this.ToApiResponse(result);

        return Ok(new { message = result.Value });
    }

    private async Task<Data.Access.Account.UserAccount?> CurrentUser(CancellationToken cancellationToken)
    {
        var principal = this.GetApiPrincipal();
        return await userMappingCache.FindUserFromExternalGuid(principal.UserId, cancellationToken);
    }

    private Task<TierQuotaOptions> Limits(Data.Access.Account.UserAccount user, CancellationToken cancellationToken) =>
        quotaLimits.GetLimits(QuotaSubject.Musician(user.Id), cancellationToken);
}
