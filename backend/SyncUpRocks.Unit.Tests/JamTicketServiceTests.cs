using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using SyncUpRocks.Api.Services;

namespace SyncUpRocks.Unit.Tests;

public sealed class JamTicketServiceTests
{
    private const string Key = "unit-test-jam-ticket-signing-key-0123456789";

    [Fact]
    public void IssuedTicketRoundTripsAndCarriesChannelFacts()
    {
        var service = CreateService(Key);
        var host = Guid.NewGuid();

        var issued = service.Issue(host, "channel-1", "connection-1", 3);

        Assert.NotNull(issued);
        Assert.True(service.TryValidate(issued!.Token, out var validated));
        Assert.NotNull(validated);
        Assert.Equal(host, validated!.HostUser);
        Assert.Equal("channel-1", validated.ChannelIdentifier);
        Assert.Equal("connection-1", validated.ConnectionIdentifier);
        Assert.Equal(3, validated.OwnershipEpoch);
        Assert.True(validated.ExpiresAtUtc > DateTimeOffset.UtcNow);
    }

    [Fact]
    public void TicketIsReusedWhileItIsFarFromExpiry()
    {
        var clock = new TestTimeProvider();
        var service = CreateService(Key, clock, ttlSeconds: 300, refreshBeforeSeconds: 60);
        var host = Guid.NewGuid();

        var first = service.Issue(host, "channel-1", "connection-1", 0);

        // Two more state broadcasts inside the refresh window must not mint a new token.
        clock.Advance(TimeSpan.FromSeconds(30));
        var second = service.Issue(host, "channel-1", "connection-1", 0);
        clock.Advance(TimeSpan.FromSeconds(30));
        var third = service.Issue(host, "channel-1", "connection-1", 0);
        clock.Advance(TimeSpan.FromSeconds(120));
        var fourth = service.Issue(host, "channel-1", "connection-1", 0);

        Assert.Same(first, second);
        Assert.Same(first, third);
        Assert.Same(first, fourth);
    }

    [Fact]
    public void TicketIsReplacedOnceItEntersTheRefreshWindow()
    {
        var clock = new TestTimeProvider();
        var service = CreateService(Key, clock, ttlSeconds: 300, refreshBeforeSeconds: 60);
        var host = Guid.NewGuid();

        var first = service.Issue(host, "channel-1", "connection-1", 0);
        Assert.NotNull(first);

        // 300s lifetime, 60s refresh window: still current at 230s, replaced at 250s.
        clock.Advance(TimeSpan.FromSeconds(230));
        Assert.Same(first, service.Issue(host, "channel-1", "connection-1", 0));

        clock.Advance(TimeSpan.FromSeconds(20));
        var renewed = service.Issue(host, "channel-1", "connection-1", 0);

        Assert.NotNull(renewed);
        Assert.NotEqual(first!.Token, renewed!.Token);
        Assert.Same(renewed, service.Issue(host, "channel-1", "connection-1", 0));
    }

    [Fact]
    public void TicketIsReplacedWhenOwnershipMoves()
    {
        var clock = new TestTimeProvider();
        var service = CreateService(Key, clock);
        var host = Guid.NewGuid();

        var first = service.Issue(host, "channel-1", "connection-1", 0);
        var otherConnection = service.Issue(host, "channel-1", "connection-2", 1);
        var otherChannel = service.Issue(host, "channel-2", "connection-1", 0);

        Assert.NotEqual(first!.Token, otherConnection!.Token);
        Assert.NotEqual(first.Token, otherChannel!.Token);
    }

    [Fact]
    public void RefreshWindowNeverExceedsHalfTheLifetime()
    {
        var clock = new TestTimeProvider();
        var service = CreateService(Key, clock, ttlSeconds: 60, refreshBeforeSeconds: 60);
        var host = Guid.NewGuid();

        var first = service.Issue(host, "channel-1", "connection-1", 0);

        // 60s lifetime caps the window at 30s, so a ticket with 45s left is still reused.
        clock.Advance(TimeSpan.FromSeconds(15));
        Assert.Same(first, service.Issue(host, "channel-1", "connection-1", 0));

        clock.Advance(TimeSpan.FromSeconds(20));
        Assert.NotEqual(first!.Token, service.Issue(host, "channel-1", "connection-1", 0)!.Token);
    }

    [Fact]
    public void TamperedTokenIsRejected()
    {
        var service = CreateService(Key);
        var issued = service.Issue(Guid.NewGuid(), "channel-1", "connection-1", 1)!.Token;

        var parts = issued.Split('.');
        var tampered = $"{parts[0]}.{parts[1]}.{new string('A', parts[2].Length)}";

        Assert.False(service.TryValidate(tampered, out var validated));
        Assert.Null(validated);
    }

    [Fact]
    public void TokenSignedWithAnotherKeyIsRejected()
    {
        var issuer = CreateService(Key);
        var validator = CreateService("another-unit-test-signing-key-0123456789abc");
        var issued = issuer.Issue(Guid.NewGuid(), "channel-1", "connection-1", 1)!.Token;

        Assert.False(validator.TryValidate(issued, out _));
    }

    [Fact]
    public void ExpiredTokenIsRejected()
    {
        var clock = new TestTimeProvider();
        var service = CreateService(Key, clock);
        var host = Guid.NewGuid();

        var issuedAt = DateTimeOffset.UtcNow;
        var expired = new JwtSecurityToken(
            issuer: "syncuprocks-api",
            audience: "jam-shared-read",
            claims:
            [
                new Claim("sub", host.ToString()),
                new Claim("chid", "channel-1"),
                new Claim("cid", "connection-1"),
                new Claim("ep", "1")
            ],
            notBefore: issuedAt.AddMinutes(-10).UtcDateTime,
            expires: issuedAt.AddMinutes(-5).UtcDateTime,
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)),
                SecurityAlgorithms.HmacSha256));

        Assert.False(service.TryValidate(new JwtSecurityTokenHandler().WriteToken(expired), out _));
    }

    [Fact]
    public void WithoutSigningKeyTicketsAreNeitherIssuedNorAccepted()
    {
        var service = CreateService(null);

        Assert.Null(service.Issue(Guid.NewGuid(), "channel-1", "connection-1", 1));
        Assert.False(service.TryValidate("anything", out _));
    }

    [Fact]
    public void MissingTokenIsRejected()
    {
        var service = CreateService(Key);

        Assert.False(service.TryValidate(null, out _));
        Assert.False(service.TryValidate("   ", out _));
    }

    private static JamTicketService CreateService(
        string? signingKey,
        TimeProvider? timeProvider = null,
        int ttlSeconds = 300,
        int refreshBeforeSeconds = 60) =>
        new(
            new TestOptionsMonitor<JamTicketOptions>(new JamTicketOptions
            {
                TtlSeconds = ttlSeconds,
                RefreshBeforeSeconds = refreshBeforeSeconds,
                SigningKey = signingKey
            }),
            timeProvider ?? TimeProvider.System,
            NullLogger<JamTicketService>.Instance);

    private sealed class TestOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue { get; } = value;

        public T Get(string? name) => CurrentValue;

        public IDisposable OnChange(Action<T, string?> listener) => new NoopDisposable();

        private sealed class NoopDisposable : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }
}

/// <summary>Manually advanced clock; keeps the ticket tests free of real waits.</summary>
internal sealed class TestTimeProvider : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan delta) => _now = _now.Add(delta);
}
