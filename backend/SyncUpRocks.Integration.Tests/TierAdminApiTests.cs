using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using SyncUpRocks.Api.Security;
using SyncUpRocks.Data.Access.Account;
using SyncUpRocks.Data.Access.Musician.Interfaces;
using SyncUpRocks.Data.Access.Quotas;

namespace SyncUpRocks.Integration.Tests;

/// <summary>
/// The operator surface: tokens signed with the jam key but carrying the tier-admin audience. Proves the audience
/// boundary (a jam ticket is refused), the account lookup, and that a grant is effective on the very next call
/// because the controller drops the quota cache.
/// </summary>
[Collection("JamChannels")]
public sealed class TierAdminApiTests(TierAdminApiFactory factory) : IClassFixture<TierAdminApiFactory>
{
    private const string SigningKey = "integration-test-tier-admin-signing-key-0123456789";

    // The fakes and the quota cache are singletons per host, so each test starts from an empty ledger.
    private readonly InMemoryEntitlementService store =
        (InMemoryEntitlementService)factory.Services.GetRequiredService<IEntitlementService>();
    private const long MusicianId = 7;
    private static readonly Guid MusicianExternalId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    [Fact]
    public async Task AdminRoutesRejectAnonymousAndJamTickets()
    {
        ResetState();
        using var client = factory.CreateClient();

        using var anonymous = await client.GetAsync("/api/admin/tiers/pjcast");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        using var jamTicket = new HttpRequestMessage(HttpMethod.Get, "/api/admin/tiers/pjcast");
        jamTicket.Headers.Add(TierAdminTokenValidator.HeaderName,
            MintToken(ApiTokens.JamSharedReadAudience, "pjcast", DateTimeOffset.UtcNow.AddMinutes(5)));
        using var jamResponse = await client.SendAsync(jamTicket);
        Assert.Equal(HttpStatusCode.Unauthorized, jamResponse.StatusCode);

        using var wrongKey = new HttpRequestMessage(HttpMethod.Get, "/api/admin/tiers/pjcast");
        wrongKey.Headers.Add(TierAdminTokenValidator.HeaderName, MintToken(
            ApiTokens.TierAdminAudience, "pjcast", DateTimeOffset.UtcNow.AddMinutes(5), "not-the-key-0123456789012345678901234"));
        using var wrongKeyResponse = await client.SendAsync(wrongKey);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongKeyResponse.StatusCode);
    }

    [Fact]
    public async Task GrantIsEffectiveOnTheNextUserCallWithoutWaitingForTheCache()
    {
        ResetState();
        using var client = factory.CreateClient();

        using var planBefore = await GetPlan(client);
        using (var body = JsonDocument.Parse(await planBefore.Content.ReadAsStringAsync()))
            Assert.Equal("Basic", body.RootElement.GetProperty("data").GetProperty("tierName").GetString());

        using var grant = await Admin(client, HttpMethod.Post, "/api/admin/tiers/pjcast", new
        {
            tier = "Silver",
            reason = "comp: hit Basic limits"
        });
        Assert.Equal(HttpStatusCode.OK, grant.StatusCode);
        using (var body = JsonDocument.Parse(await grant.Content.ReadAsStringAsync()))
        {
            var data = body.RootElement.GetProperty("data");
            Assert.Equal("Silver", data.GetProperty("effectiveTier").GetString());
            var entitlement = data.GetProperty("entitlements")[0];
            Assert.Equal("comp_silver", entitlement.GetProperty("plan").GetString());
            Assert.Equal("pjcast", entitlement.GetProperty("changedBy").GetString());
        }

        // No cache wait: the controller invalidated the subject's tier on write.
        using var planAfter = await GetPlan(client);
        using (var body = JsonDocument.Parse(await planAfter.Content.ReadAsStringAsync()))
        {
            var plan = body.RootElement.GetProperty("data");
            Assert.Equal("Silver", plan.GetProperty("tierName").GetString());
            Assert.Equal(25, plan.GetProperty("limits").GetProperty("setlists").GetInt32());
            Assert.Equal(96, plan.GetProperty("limits").GetProperty("audioBitrateKbps").GetInt32());
        }

        using var revoke = await Admin(client, HttpMethod.Delete, "/api/admin/tiers/pjcast?plan=comp_silver", null);
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
        using (var body = JsonDocument.Parse(await revoke.Content.ReadAsStringAsync()))
            Assert.Equal("Basic", body.RootElement.GetProperty("data").GetProperty("effectiveTier").GetString());

        using var planRevoked = await GetPlan(client);
        using (var body = JsonDocument.Parse(await planRevoked.Content.ReadAsStringAsync()))
            Assert.Equal("Basic", body.RootElement.GetProperty("data").GetProperty("tierName").GetString());
    }

    [Fact]
    public async Task UnknownAccountIsNotFoundAndSeatsProduceABandPlan()
    {
        ResetState();
        using var client = factory.CreateClient();

        using var missing = await Admin(client, HttpMethod.Get, "/api/admin/tiers/nobody@example.com", null);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        using var grant = await Admin(client, HttpMethod.Post, "/api/admin/tiers/pj@example.com", new
        {
            tier = "Silver",
            seats = 5,
            until = "2027-01-31T00:00:00Z"
        });
        Assert.Equal(HttpStatusCode.OK, grant.StatusCode);
        using (var body = JsonDocument.Parse(await grant.Content.ReadAsStringAsync()))
        {
            var entitlement = body.RootElement.GetProperty("data").GetProperty("entitlements")[0];
            Assert.Equal("band_silver", entitlement.GetProperty("plan").GetString());
            Assert.Equal(5, entitlement.GetProperty("seats").GetInt32());
        }
    }

    private void ResetState()
    {
        store.Reset();
        factory.Services.GetRequiredService<SyncUpRocks.Api.Services.QuotaLimits>()
            .Invalidate(QuotaSubject.Musician(MusicianId))
            .AsTask()
            .GetAwaiter()
            .GetResult();
    }

    private static async Task<HttpResponseMessage> Admin(HttpClient client, HttpMethod method, string url, object? body)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Add(TierAdminTokenValidator.HeaderName,
            MintToken(ApiTokens.TierAdminAudience, "pjcast", DateTimeOffset.UtcNow.AddMinutes(5)));
        if (body is not null)
            request.Content = JsonContent.Create(body);

        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> GetPlan(HttpClient client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/musician/plan");
        request.Headers.Add("X-Test-User", MusicianExternalId.ToString());
        return await client.SendAsync(request);
    }

    private static string MintToken(string audience, string subject, DateTimeOffset expires, string? key = null)
    {
        var token = new JwtSecurityToken(
            issuer: ApiTokens.Issuer,
            audience: audience,
            claims: [new Claim("sub", subject), new Claim("jti", Guid.NewGuid().ToString("N"))],
            notBefore: DateTime.UtcNow.AddSeconds(-5),
            expires: expires.UtcDateTime,
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key ?? SigningKey)),
                SecurityAlgorithms.HmacSha256));

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}

public sealed class TierAdminApiFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TierAdmin:SigningKey"] = "integration-test-tier-admin-signing-key-0123456789",
                ["Jam:Ticket:SigningKey"] = "integration-test-jam-ticket-signing-key-012345",
                ["TierLimits:Musician:Basic:Setlists"] = "5",
                ["TierLimits:Musician:Basic:Songs"] = "15",
                ["TierLimits:Musician:Basic:ActiveJamSessions"] = "1",
                ["TierLimits:Musician:Basic:ClientsPerJam"] = "5",
                ["TierLimits:Musician:Basic:AudioTracksPerSong"] = "1",
                ["TierLimits:Musician:Basic:AudioUploadMegabytes"] = "25",
                ["TierLimits:Musician:Basic:AudioBitrateKbps"] = "64",
                ["TierLimits:Musician:Basic:StorageMegabytes"] = "30",
                ["TierLimits:Musician:Silver:Setlists"] = "25",
                ["TierLimits:Musician:Silver:Songs"] = "100",
                ["TierLimits:Musician:Silver:ActiveJamSessions"] = "2",
                ["TierLimits:Musician:Silver:ClientsPerJam"] = "10",
                ["TierLimits:Musician:Silver:AudioTracksPerSong"] = "3",
                ["TierLimits:Musician:Silver:AudioUploadMegabytes"] = "30",
                ["TierLimits:Musician:Silver:AudioBitrateKbps"] = "96",
                ["TierLimits:Musician:Silver:StorageMegabytes"] = "250"
            });
        });

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IUserAccountService>();
            services.AddSingleton<IUserAccountService, TierAdminUserAccountService>();
            services.RemoveAll<IEntitlementService>();
            services.AddSingleton<IEntitlementService, InMemoryEntitlementService>();
            services.RemoveAll<IMusicianDataAccess>();
            services.AddSingleton<IMusicianDataAccess, TierAdminMusicianDataAccess>();

            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = TestAuthenticationHandler.SchemeName;
                options.DefaultChallengeScheme = TestAuthenticationHandler.SchemeName;
            }).AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(
                TestAuthenticationHandler.SchemeName,
                _ => { });
        });
    }
}

public sealed class TierAdminUserAccountService : IUserAccountService
{
    public Task<UserAccount?> GetUserByExternalUuid(Guid uuid, CancellationToken cancellationToken) =>
        Task.FromResult<UserAccount?>(new() { Id = 7, ExternalUuidId = uuid, Username = "pjcast", Email = "pj@example.com" });

    public Task SaveUser(UserAccount user, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<UserAccount> GetOrCreateUserAsync(ClaimsPrincipal principal, CancellationToken cancellationToken) =>
        Task.FromResult(new UserAccount());
}

public sealed class TierAdminMusicianDataAccess : IMusicianDataAccess
{
    public IMusicianSetlistAccess Setlist => throw new NotSupportedException();
    public IMusicianSongAccess Song => throw new NotSupportedException();
    public IMusicianFilesetAccess Fileset => throw new NotSupportedException();

    public Task<(System.Data.IDbConnection connection, System.Data.IDbTransaction transaction)> CreateTransactionConnection() =>
        throw new NotSupportedException();

    public Task<(System.Data.IDbConnection connection, System.Data.IDbTransaction transaction)> CreateTransactionConnection(
        System.Data.IsolationLevel isolationLevel) => throw new NotSupportedException();

    public Task AcquireAccountQuotaLock(long ownerId, System.Data.IDbConnection connection, System.Data.IDbTransaction transaction) =>
        throw new NotSupportedException();

    public Task<MusicianCurrentUsage> GetCurrentUsage(
        long ownerId,
        System.Data.IDbConnection? connection = null,
        System.Data.IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new MusicianCurrentUsage(1, 1, 0, 0));

    public Task<MusicianSetlistComplete?> GetSetlistComplete(long setlistId) => throw new NotSupportedException();

    public Task<MusicianSongComplete?> GetSongComplete(long songId) => throw new NotSupportedException();
}

/// <summary>In-memory stand-in for app.musicians + app.entitlements.</summary>
public sealed class InMemoryEntitlementService : IEntitlementService
{
    private static readonly Guid ExternalId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private readonly ConcurrentDictionary<long, List<EntitlementRecord>> _records = new();
    private long _nextId = 1;

    public Task<string?> GetActiveTier(QuotaSubject subject, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var active = Rows(subject.Id)
            .Where(row => row.Status == "active" && row.ValidFrom <= now && (row.ValidTo is null || row.ValidTo > now))
            .OrderByDescending(row => row.ValidFrom)
            .FirstOrDefault();

        return Task.FromResult(active?.Tier);
    }

    public Task<EntitlementMusician?> ResolveMusician(string who, CancellationToken cancellationToken = default)
    {
        var match = who.Trim().ToLowerInvariant() switch
        {
            "pjcast" or "pj@example.com" or "7" => Musician(),
            _ when who.Trim() == ExternalId.ToString() => Musician(),
            _ => null
        };

        return Task.FromResult(match);
    }

    public Task<IReadOnlyList<EntitlementRecord>> ListForMusician(long musicianId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<EntitlementRecord>>(Rows(musicianId).OrderByDescending(row => row.Id).ToList());

    public Task<EntitlementRecord> Grant(EntitlementGrant grant, CancellationToken cancellationToken = default)
    {
        var rows = Rows(grant.MusicianId);
        var existing = rows.FirstOrDefault(row => row.Plan == grant.Plan && row.Status == "active");
        if (existing is not null)
            rows.Remove(existing);

        var record = new EntitlementRecord(
            Interlocked.Increment(ref _nextId),
            grant.Plan,
            grant.Tier,
            "active",
            grant.Seats,
            DateTimeOffset.UtcNow,
            grant.ValidTo,
            grant.ChangedBy,
            grant.Reason);

        rows.Add(record);
        return Task.FromResult(record);
    }

    public Task<IReadOnlyList<EntitlementRecord>> Revoke(
        long musicianId,
        string? plan,
        string? changedBy,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        var rows = Rows(musicianId);
        var revoked = rows
            .Where(row => row.Status == "active" && (plan is null || row.Plan == plan))
            .ToList();

        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            if (!revoked.Contains(row))
                continue;

            rows[index] = row with
            {
                Status = "cancelled",
                ValidTo = DateTimeOffset.UtcNow,
                ChangedBy = changedBy,
                Reason = reason
            };
        }

        return Task.FromResult<IReadOnlyList<EntitlementRecord>>(revoked);
    }

    public void Reset() => _records.Clear();

    private List<EntitlementRecord> Rows(long musicianId) => _records.GetOrAdd(musicianId, _ => []);

    private static EntitlementMusician Musician() => new(7, "pjcast", "pj@example.com", ExternalId);
}
