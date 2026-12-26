using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using SyncUpRocks.Api.Services;
using SyncUpRocks.Data.Access.Musician.Interfaces;

namespace SyncUpRocks.Api.Controllers;

/// <summary>
/// Serves stored file versions with validators, so a browser reuses the bytes it already has instead of pulling
/// them out of S3 again.
///
/// <c>private</c> is deliberate: the URL is not user-scoped (authorization rides on the auth cookie), so only the
/// caller's own browser cache may store the response - a shared cache must never be able to hand one account's
/// audio to another. Version-explicit URLs are immutable (row id and checksum never change for a stored version);
/// the "latest" alias is not, so it may only be revalidated.
/// </summary>
public static class FileVersionResults
{
    private const string ImmutableCacheControl = "private, max-age=31536000, immutable";
    private const string RevalidateCacheControl = "private, no-cache";

    public static bool IsNotModified(this ControllerBase controller, FileVersionDefinition version)
    {
        var requestHeaders = controller.Request.GetTypedHeaders();
        var tag = ETag(version).Tag.Value;

        if (requestHeaders.IfNoneMatch.Count > 0)
        {
            // Weak comparison is required for If-None-Match on GET.
            return requestHeaders.IfNoneMatch.Any(candidate =>
                candidate.Tag.Value == "*" || string.Equals(candidate.Tag.Value, tag, StringComparison.Ordinal));
        }

        return requestHeaders.IfModifiedSince is { } since && version.UploadedAt <= since;
    }

    public static IActionResult NotModified(this ControllerBase controller, FileVersionDefinition version, bool immutable)
    {
        Apply(controller, version, immutable);
        return controller.StatusCode(StatusCodes.Status304NotModified);
    }

    public static IActionResult FileVersionResult(this ControllerBase controller, FileVersionContent content, bool immutable)
    {
        Apply(controller, content.Version, immutable);
        controller.Response.Headers.ContentDisposition = "inline";

        return new FileStreamResult(content.Stream, content.ContentType)
        {
            EntityTag = ETag(content.Version),
            LastModified = content.Version.UploadedAt
        };
    }

    private static void Apply(ControllerBase controller, FileVersionDefinition version, bool immutable)
    {
        var response = controller.Response;
        var headers = response.GetTypedHeaders();

        response.Headers.CacheControl = immutable ? ImmutableCacheControl : RevalidateCacheControl;
        headers.ETag = ETag(version);
        headers.LastModified = version.UploadedAt;
    }

    /// <summary>
    /// A stored version never changes, so its checksum is a stable strong validator. Older rows can lack one, in
    /// which case the immutable row id is still unique for the lifetime of the database.
    /// </summary>
    private static EntityTagHeaderValue ETag(FileVersionDefinition version) =>
        string.IsNullOrWhiteSpace(version.ChecksumSha256)
            ? new EntityTagHeaderValue($"\"v{version.Id}\"")
            : new EntityTagHeaderValue($"\"{version.ChecksumSha256}\"");
}
