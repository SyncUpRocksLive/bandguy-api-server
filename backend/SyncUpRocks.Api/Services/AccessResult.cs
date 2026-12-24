namespace SyncUpRocks.Api.Services;

public enum AccessOutcome
{
    Ok,
    NotFound,
    Forbidden,
    Conflict,
    BadRequest
}

/// <summary>
/// Outcome of an ownership-checked write. Controllers translate the outcome to a status code; the access
/// services own the rule, not the HTTP shape.
/// </summary>
public sealed record AccessResult<T>(AccessOutcome Outcome, T? Value = default, string? Message = null, string? Code = null)
{
    public static AccessResult<T> Ok(T value) => new(AccessOutcome.Ok, value);

    public static AccessResult<T> NotFound(string message) => new(AccessOutcome.NotFound, Message: message);

    public static AccessResult<T> Forbidden(string message) => new(AccessOutcome.Forbidden, Message: message);

    public static AccessResult<T> Conflict(string message, string? code = null) => new(AccessOutcome.Conflict, Message: message, Code: code);

    public static AccessResult<T> BadRequest(string message) => new(AccessOutcome.BadRequest, Message: message);
}
