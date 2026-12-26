using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace SyncUpRocks.Api.Controllers;

public sealed record ServerInfoResponse(string ApiVersion, IReadOnlyDictionary<string, bool> Features);

/// <summary>
/// Client-facing build identification for support. Only signed-in accounts see it; no identity,
/// configuration, or infrastructure details are exposed here.
/// </summary>
[Authorize]
[ApiController]
[Route("api/server_info")]
public sealed class ServerInfoController : ControllerBase
{
    private static readonly string ApiVersion =
        Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.0";

    // Advisory client hints only. Authorization and entitlements stay server-side.
    private static readonly IReadOnlyDictionary<string, bool> Features = new Dictionary<string, bool>();

    [HttpGet]
    public ActionResult<ServerInfoResponse> Get() => new ServerInfoResponse(ApiVersion, Features);
}
