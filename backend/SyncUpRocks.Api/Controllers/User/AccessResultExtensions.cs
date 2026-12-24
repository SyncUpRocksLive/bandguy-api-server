using Microsoft.AspNetCore.Mvc;
using SyncUpRocks.Api.Services;

namespace SyncUpRocks.Api.Controllers.User;

public static class AccessResultExtensions
{
    /// <summary>
    /// Translate an ownership-checked write outcome into the API's status/response shape. A resource the caller
    /// does not own reports as missing so the response never confirms that someone else's id exists.
    /// </summary>
    public static IActionResult ToApiResponse<T>(this ControllerBase controller, AccessResult<T> result) =>
        result.Outcome switch
        {
            AccessOutcome.Ok => controller.Ok(new ApiResponseBase<T>(true, result.Value)),
            AccessOutcome.NotFound => controller.NotFound(new ApiResponseDefault(false, result.Message)),
            AccessOutcome.Forbidden => controller.StatusCode(
                StatusCodes.Status403Forbidden,
                new ApiResponseDefault(false, result.Message)),
            AccessOutcome.Conflict => controller.Conflict(
                new ApiResponseBase<T>(false, default, result.Message, result.Code)),
            _ => controller.BadRequest(new ApiResponseDefault(false, result.Message))
        };
}
