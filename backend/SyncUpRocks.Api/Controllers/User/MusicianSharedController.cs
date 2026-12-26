using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SyncUpRocks.Api.Caches;
using SyncUpRocks.Api.Security;
using SyncUpRocks.Api.Services;
using SyncUpRocks.Data.Access.Account;

namespace SyncUpRocks.Api.Controllers.User;

/// <summary>
/// Read-only access to another musician's library for jam participants - the host and their guests.
///
/// The route carries the owner's id and every request must present the jam ticket the host received for that
/// jam (<see cref="JamTicketService.HeaderName"/>). A ticket names its host, so it only ever opens the library of
/// the account that issued it, and it expires. Nothing here can modify the owner's assets.
/// </summary>
[Authorize]
[ApiController]
[Route("api/musician/shared/{userid:guid}")]
public class MusicianSharedController(
    ILogger<MusicianSharedController> logger,
    UserMappingCache userMappingCache,
    SongReadAccess songReadAccess,
    JamTicketService jamTickets) : ControllerBase
{
    [FromRoute]
    public Guid Userid { get; init; }

    [HttpGet]
    public ActionResult<ApiResponseBase<string>> Get()
    {
        return new ApiResponseBase<string>(true, $"APIs for Public UserProfile - {Userid}");
    }

    #region reads

    [HttpGet("songs/overview")]
    public async Task<ActionResult<ApiResponseBase<SongOverviewItem[]>>> GetSongsOverview(CancellationToken cancellationToken)
    {
        var owner = await AuthorizeSharedRead("songs/overview", cancellationToken);
        if (owner is null)
            return SharedReadDenied();

        var songs = await songReadAccess.GetSongsOverview(owner.Id);
        return Ok(new ApiResponseBase<SongOverviewItem[]>(true, songs));
    }

    [HttpGet("sets/overview")]
    public async Task<ActionResult<ApiResponseBase<SetOverviewItem[]>>> GetSetsOverview(CancellationToken cancellationToken)
    {
        var owner = await AuthorizeSharedRead("sets/overview", cancellationToken);
        if (owner is null)
            return SharedReadDenied();

        var setlists = await songReadAccess.GetSetlistsOverview(owner.Id);
        return Ok(new ApiResponseBase<SetOverviewItem[]>(true, setlists));
    }

    [HttpGet("sets/complete/{setlistId}")]
    public async Task<ActionResult<ApiResponseBase<SetCompleteItem>>> GetCompleteSet(
        long setlistId,
        CancellationToken cancellationToken,
        bool useCache = true)
    {
        var owner = await AuthorizeSharedRead($"sets/complete/{setlistId}", cancellationToken);
        if (owner is null)
            return SharedReadDenied();

        var setlist = await songReadAccess.GetSetlistComplete(setlistId, useCache);
        if (setlist is null || setlist.MusicianId != owner.Id)
            return NotFound(new ApiResponseDefault(false, $"No setlist found with id='{setlistId}'"));

        return Ok(new ApiResponseBase<SetCompleteItem>(true, setlist));
    }

    [HttpGet("songs/complete/{songId}")]
    public async Task<ActionResult<ApiResponseBase<SongItem>>> GetCompleteSong(long songId, CancellationToken cancellationToken)
    {
        var owner = await AuthorizeSharedRead($"songs/complete/{songId}", cancellationToken);
        if (owner is null)
            return SharedReadDenied();

        var song = await songReadAccess.GetSongComplete(songId);
        if (song is null || song.MusicianId != owner.Id)
            return NotFound(new ApiResponseDefault(false, $"No song found with id='{songId}'"));

        return Ok(new ApiResponseBase<SongItem>(true, song));
    }

    [HttpGet("file/{filesetId}/{fileVersionId}/data")]
    public async Task<IActionResult> GetFileVersionDataById(long filesetId, long fileVersionId, CancellationToken cancellationToken)
    {
        var owner = await AuthorizeSharedRead($"file/{filesetId}/{fileVersionId}/data", cancellationToken);
        if (owner is null)
            return SharedReadDenied();

        var fileset = await songReadAccess.GetFileset(filesetId);
        if (fileset is null || fileset.OwnerId != owner.Id || fileset.IsDeleted)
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
        var owner = await AuthorizeSharedRead($"file/{filesetId}/data", cancellationToken);
        if (owner is null)
            return SharedReadDenied();

        var fileset = await songReadAccess.GetFileset(filesetId);
        if (fileset is null || fileset.OwnerId != owner.Id || fileset.IsDeleted)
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

    /// <summary>
    /// Validate the jam ticket and resolve the route owner. The ticket must be valid (signature, expiry) and must
    /// name this owner; anything else is a denial, logged as an audit line. Returns null when denied.
    /// </summary>
    private async Task<UserAccount?> AuthorizeSharedRead(string resource, CancellationToken cancellationToken)
    {
        var caller = this.GetApiPrincipal();

        if (!jamTickets.TryValidate(Request.Headers[JamTicketService.HeaderName], out var ticket) || ticket is null)
        {
            logger.LogWarning(
                "Shared read denied: no valid jam ticket. Caller={Caller} Owner={Owner} Resource={Resource}",
                caller.UserId,
                Userid,
                resource);
            return null;
        }

        if (ticket.HostUser != Userid)
        {
            logger.LogWarning(
                "Shared read denied: jam ticket names host {TicketHost}, route owner is {Owner}. Caller={Caller} Channel={Channel} Resource={Resource}",
                ticket.HostUser,
                Userid,
                caller.UserId,
                ticket.ChannelIdentifier,
                resource);
            return null;
        }

        var owner = await userMappingCache.FindUserFromExternalGuid(Userid, cancellationToken);
        if (owner is null)
        {
            logger.LogWarning(
                "Shared read denied: unknown owner {Owner}. Caller={Caller} Resource={Resource}",
                Userid,
                caller.UserId,
                resource);
            return null;
        }

        logger.LogInformation(
            "Shared read granted: Caller={Caller} Owner={Owner} Channel={Channel} Resource={Resource}",
            caller.UserId,
            Userid,
            ticket.ChannelIdentifier,
            resource);
        return owner;
    }

    private ObjectResult SharedReadDenied() =>
        StatusCode(StatusCodes.Status403Forbidden, new ApiResponseDefault(false, "A valid jam ticket is required."));
}
