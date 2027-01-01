using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SyncUpRocks.Api.Caches;
using SyncUpRocks.Api.Security;
using SyncUpRocks.Api.Services;
using SyncUpRocks.Data.Access.News;

namespace SyncUpRocks.Api.Controllers.User;

[ApiController]
[Route("api/user/profile/{userid:guid}")]
public class UserProfileControler(INewsAccess newsAccess, UserMappingCache userMappingCache) : ControllerBase
{
    private const int NewsLimit = 10;

    [FromRoute]
    public Guid Userid { get; init; }

    [HttpGet]
    public ActionResult<ApiResponseBase<string>> Get()
    {
        // NOTE: On first account login/setup, we may need to init basic profile data...
        return new ApiResponseBase<string>(true, $"APIs for UserProfile - {Userid} TODO: Return non-secret profile data for logged in user");
    }

    /// <summary>
    /// Site news for the signed-in account: at most <see cref="NewsLimit"/> items, and never anything published
    /// before the account existed. The route carries the user because per-user read state (app.news_reads) will
    /// hang off it; until then the caller is still verified against it.
    /// </summary>
    [Authorize]
    [HttpGet("news")]
    public async Task<ActionResult<ApiResponseBase<NewsItem[]>>> GetNews(
        [FromQuery] string? category,
        CancellationToken cancellationToken)
    {
        if (this.GetApiPrincipal().UserId != Userid)
            return Forbid();

        var account = await userMappingCache.FindUserFromExternalGuid(Userid, cancellationToken);
        if (account is null)
            return BadRequest(new ApiResponseDefault(false, "Invalid User!"));

        var normalizedCategory = string.IsNullOrWhiteSpace(category) ? null : category.Trim().ToLowerInvariant();

        var items = await newsAccess.GetVisible(DateTimeOffset.UtcNow, account.CreatedAt, normalizedCategory, NewsLimit, cancellationToken: cancellationToken);

        return Ok(new ApiResponseBase<NewsItem[]>(true, items
            .Select(n => new NewsItem(
                n.Id,
                n.Slug,
                n.Title,
                n.DescriptionMarkdown,
                n.PublishedAt?.ToUnixTimeMilliseconds(),
                n.ShowAfter?.ToUnixTimeMilliseconds(),
                n.StopShowingAt?.ToUnixTimeMilliseconds(),
                n.Categories,
                n.Pinned,
                n.Icon,
                n.LinkUrl,
                n.LinkLabel))
            .ToArray()));
    }
}
