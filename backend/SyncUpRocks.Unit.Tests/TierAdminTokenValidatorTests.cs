using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using SyncUpRocks.Api.Security;
using SyncUpRocks.Api.Services;

namespace SyncUpRocks.Unit.Tests;

public sealed class TierAdminTokenValidatorTests
{
    private const string Key = "unit-test-tier-admin-signing-key-0123456789";

    [Fact]
    public void AcceptsATokenWithTheAdminAudienceAndCarriesTheOperator()
    {
        var validator = CreateValidator(Key);

        Assert.True(validator.TryValidate(Mint(ApiTokens.TierAdminAudience, "pjcast", Key), out var actor));
        Assert.NotNull(actor);
        Assert.Equal("pjcast", actor!.Operator);
    }

    [Fact]
    public void RefusesAJamTicketSignedWithTheSameKey()
    {
        // Same key, same issuer - the audience is the only thing keeping the two capabilities apart.
        var validator = CreateValidator(Key);

        Assert.False(validator.TryValidate(Mint(ApiTokens.JamSharedReadAudience, "pjcast", Key), out var actor));
        Assert.Null(actor);
    }

    [Fact]
    public void RefusesATokenSignedWithAnotherKey()
    {
        var validator = CreateValidator(Key);

        Assert.False(validator.TryValidate(
            Mint(ApiTokens.TierAdminAudience, "pjcast", "some-other-key-0123456789-0123456789"),
            out _));
    }

    [Fact]
    public void RefusesATokenWithoutAnOperator()
    {
        var validator = CreateValidator(Key);

        Assert.False(validator.TryValidate(Mint(ApiTokens.TierAdminAudience, null, Key), out _));
    }

    [Fact]
    public void RefusesAnExpiredToken()
    {
        var validator = CreateValidator(Key);

        Assert.False(validator.TryValidate(
            Mint(ApiTokens.TierAdminAudience, "pjcast", Key, TimeSpan.FromMinutes(-5)),
            out _));
    }

    [Fact]
    public void RefusesEverythingWhenNoSigningKeyIsConfigured()
    {
        var validator = CreateValidator(null);

        Assert.False(validator.TryValidate(Mint(ApiTokens.TierAdminAudience, "pjcast", Key), out _));
    }

    [Fact]
    public void FallsBackToTheJamSigningKey()
    {
        var validator = new TierAdminTokenValidator(
            new TestOptionsMonitor<TierAdminTokenOptions>(new TierAdminTokenOptions()),
            new TestOptionsMonitor<JamTicketOptions>(new JamTicketOptions { SigningKey = Key }),
            NullLogger<TierAdminTokenValidator>.Instance);

        Assert.True(validator.TryValidate(Mint(ApiTokens.TierAdminAudience, "pjcast", Key), out _));
    }

    // Minted by tools/entitlement_admin.py in syncup-infra-production; guards the Python/C# token contract.
    private const string CliAdminToken = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJpc3MiOiJzeW5jdXByb2Nrcy1hcGkiLCJhdWQiOiJ0aWVyLWFkbWluIiwic3ViIjoicGpjYXN0IiwiaWF0IjoxNzk4MzQ1MjQ0LCJuYmYiOjE3OTgzNDUyMzksImV4cCI6MjE1ODM0NTI0NCwianRpIjoiYWM3YTUxZTQ4ZGNhYzgwODQ1NmM2MzEwYjEzNzI2MTQifQ.-ZMwmVWHPDkB6Xiwk-c1MYH1EHcwph1RclinYgk5I6M";
    private const string CliJamAudienceToken = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJpc3MiOiJzeW5jdXByb2Nrcy1hcGkiLCJhdWQiOiJqYW0tc2hhcmVkLXJlYWQiLCJzdWIiOiJwamNhc3QiLCJpYXQiOjE3OTgzNDUyNDQsIm5iZiI6MTc5ODM0NTIzOSwiZXhwIjoyMTU4MzQ1MjQ0LCJqdGkiOiJjNjA5ODQ4MmZiNjFjMzRiOWE0OWI4MTg2OWViNjgzOCJ9.l7OzpPr7HZ6IB6pCxYcktYpmuA9zMi8xxWp0OuCeHA4";

    [Fact]
    public void AcceptsATokenMintedByTheOperatorCli()
    {
        var validator = CreateValidator(Key);

        Assert.True(validator.TryValidate(CliAdminToken, out var actor));
        Assert.Equal("pjcast", actor!.Operator);
    }

    [Fact]
    public void TheCliTokenMintedForTheJamAudienceIsRefused()
    {
        var validator = CreateValidator(Key);

        Assert.False(validator.TryValidate(CliJamAudienceToken, out _));
    }

    [Fact]
    public void AnAdminTokenIsNotAValidJamTicket()
    {
        var jamTickets = new JamTicketService(
            new TestOptionsMonitor<JamTicketOptions>(new JamTicketOptions { SigningKey = Key }),
            TimeProvider.System,
            NullLogger<JamTicketService>.Instance);

        Assert.False(jamTickets.TryValidate(CliAdminToken, out _));
    }

    private static TierAdminTokenValidator CreateValidator(string? signingKey) =>
        new(
            new TestOptionsMonitor<TierAdminTokenOptions>(new TierAdminTokenOptions { SigningKey = signingKey }),
            new TestOptionsMonitor<JamTicketOptions>(new JamTicketOptions()),
            NullLogger<TierAdminTokenValidator>.Instance);

    private static string Mint(string audience, string? subject, string key, TimeSpan? expiresIn = null)
    {
        var claims = new List<Claim> { new("jti", Guid.NewGuid().ToString("N")) };
        if (subject is not null)
            claims.Add(new Claim("sub", subject));

        var lifetime = expiresIn ?? TimeSpan.FromMinutes(5);
        var expires = DateTime.UtcNow.Add(lifetime);
        var notBefore = expires.AddSeconds(-Math.Max(60, Math.Abs(lifetime.TotalSeconds)));

        var token = new JwtSecurityToken(
            issuer: ApiTokens.Issuer,
            audience: audience,
            claims: claims,
            notBefore: notBefore,
            expires: expires,
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)),
                SecurityAlgorithms.HmacSha256));

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
