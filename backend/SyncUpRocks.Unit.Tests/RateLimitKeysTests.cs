using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using SyncUpRocks.Api.Security;

namespace SyncUpRocks.Unit.Tests;

public sealed class RateLimitKeysTests
{
    [Fact]
    public void UploadKeyUsesSubjectClaim()
    {
        var context = ContextWith(
            IPAddress.Parse("10.0.0.5"),
            new Claim(AuthClaimTypes.Subject, "user-a"),
            new Claim(ClaimTypes.NameIdentifier, "mapped-name-would-be-ignored"));

        Assert.Equal("user-a", RateLimitKeys.UploadKey(context));
    }

    [Fact]
    public void UploadKeySeparatesAccountsBehindOneIp()
    {
        var ip = IPAddress.Parse("10.0.0.5");
        var first = RateLimitKeys.UploadKey(ContextWith(ip, new Claim(AuthClaimTypes.Subject, "user-a")));
        var second = RateLimitKeys.UploadKey(ContextWith(ip, new Claim(AuthClaimTypes.Subject, "user-b")));

        Assert.NotEqual(first, second);
    }

    [Fact]
    public void UploadKeyFallsBackToIpWhenSubjectIsMissing()
    {
        Assert.Equal("10.0.0.5", RateLimitKeys.UploadKey(ContextWith(IPAddress.Parse("10.0.0.5"))));
    }

    [Fact]
    public void UploadKeyFallsBackToAnonymousWithoutSubjectOrIp()
    {
        Assert.Equal("anonymous", RateLimitKeys.UploadKey(new DefaultHttpContext()));
    }

    private static DefaultHttpContext ContextWith(IPAddress ip, params Claim[] claims)
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"))
        };
        context.Connection.RemoteIpAddress = ip;
        return context;
    }
}
