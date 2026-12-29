using System.Collections.Concurrent;
using System.Data;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SyncUpRocks.Data.Access.Account;
using SyncUpRocks.Data.Access.Musician.Interfaces;
using SyncUpRocks.Data.Access.Quotas;

namespace SyncUpRocks.Integration.Tests;

[Collection("JamChannels")]
public sealed class TierLimitsApiTests(TierLimitsApiFactory factory) : IClassFixture<TierLimitsApiFactory>
{
    [Fact]
    public async Task ConfiguredTierLimitsBindAndEnforceDifferentJamSessionCaps()
    {
        var limits = factory.Services.GetRequiredService<IOptionsMonitor<TierLimitsOptions>>().CurrentValue;
        var basic = limits.Find(QuotaSubjectKind.Musician, "Basic");

        Assert.NotNull(basic);
        Assert.Equal(5, basic.Setlists);
        Assert.Equal(15, basic.Songs);
        Assert.Equal(1, basic.ActiveJamSessions);
        Assert.Equal(5, basic.ClientsPerJam);

        using var client = factory.CreateClient();
        var basicUser = Guid.NewGuid();
        using var basicCreate = await CreateChannel(client, basicUser, null, "basic one");
        Assert.Equal(HttpStatusCode.OK, basicCreate.StatusCode);
        using (var basicBody = JsonDocument.Parse(await basicCreate.Content.ReadAsStringAsync()))
        {
            var basicChannel = basicBody.RootElement.GetProperty("data");
            Assert.Equal("Basic", basicChannel.GetProperty("tierName").GetString());
            Assert.Equal(5, basicChannel.GetProperty("clientsPerJam").GetInt32());
        }

        using var basicSecond = await CreateChannel(client, basicUser, null, "basic two");
        Assert.Equal(HttpStatusCode.Conflict, basicSecond.StatusCode);

        var proUser = Guid.NewGuid();
        using var proCreate = await CreateChannel(client, proUser, "Pro", "pro first");
        Assert.Equal(HttpStatusCode.OK, proCreate.StatusCode);
        string proIdentifier;
        using (var proBody = JsonDocument.Parse(await proCreate.Content.ReadAsStringAsync()))
        {
            var proChannel = proBody.RootElement.GetProperty("data");
            Assert.Equal("Pro", proChannel.GetProperty("tierName").GetString());
            Assert.Equal(10, proChannel.GetProperty("clientsPerJam").GetInt32());
            proIdentifier = proChannel.GetProperty("identifier").GetString()!;
        }

        using var retake = await RetakeChannel(client, proUser, null, proIdentifier, "1234", "retaken-connection");
        Assert.Equal(HttpStatusCode.OK, retake.StatusCode);
        using (var retakeBody = JsonDocument.Parse(await retake.Content.ReadAsStringAsync()))
        {
            var retakenChannel = retakeBody.RootElement.GetProperty("data");
            Assert.Equal("Pro", retakenChannel.GetProperty("tierName").GetString());
            Assert.Equal(10, retakenChannel.GetProperty("clientsPerJam").GetInt32());
            Assert.Equal("retaken-connection", retakenChannel.GetProperty("connectionIdentifier").GetString());
        }

        using var proSecond = await CreateChannel(client, proUser, "Pro", "pro second");
        Assert.Equal(HttpStatusCode.OK, proSecond.StatusCode);
        using var proThird = await CreateChannel(client, proUser, "Pro", "pro third");
        Assert.Equal(HttpStatusCode.Conflict, proThird.StatusCode);
    }

    [Fact]
    public async Task CurrentUsageEndpointReturnsUsageForAuthenticatedUser()
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/musician/usage");
        request.Headers.Add("X-Test-User", Guid.NewGuid().ToString());

        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var usage = body.RootElement.GetProperty("data");
        Assert.Equal(12, usage.GetProperty("songs").GetInt64());
        Assert.Equal(3, usage.GetProperty("sets").GetInt64());
        Assert.Equal(0, usage.GetProperty("bands").GetInt64());
        Assert.Equal(0, usage.GetProperty("totalDataBytes").GetInt64());
    }

    [Fact]
    public async Task PlanEndpointReportsTheEntitlementTierAndItsLimits()
    {
        using var client = factory.CreateClient();

        using var basicPlan = await GetPlan(client, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.OK, basicPlan.StatusCode);
        using (var body = JsonDocument.Parse(await basicPlan.Content.ReadAsStringAsync()))
        {
            var plan = body.RootElement.GetProperty("data");
            Assert.Equal("Basic", plan.GetProperty("tierName").GetString());
            Assert.Equal(5, plan.GetProperty("limits").GetProperty("setlists").GetInt32());
            Assert.Equal(15, plan.GetProperty("limits").GetProperty("songs").GetInt32());
            Assert.Equal(64, plan.GetProperty("limits").GetProperty("audioBitrateKbps").GetInt32());
            Assert.Equal(30, plan.GetProperty("limits").GetProperty("storageMegabytes").GetInt32());
            Assert.Equal(0, plan.GetProperty("usage").GetProperty("totalDataBytes").GetInt64());
        }

        var proUser = Guid.NewGuid();
        factory.Accounts.SetTier(proUser, "Pro");
        using var proPlan = await GetPlan(client, proUser);
        using (var body = JsonDocument.Parse(await proPlan.Content.ReadAsStringAsync()))
        {
            var plan = body.RootElement.GetProperty("data");
            Assert.Equal("Pro", plan.GetProperty("tierName").GetString());
            Assert.Equal(10, plan.GetProperty("limits").GetProperty("setlists").GetInt32());
            Assert.Equal(128, plan.GetProperty("limits").GetProperty("audioBitrateKbps").GetInt32());
        }

        // An entitlement pointing at a tier the deployment does not configure must degrade, not fail.
        var unknownTierUser = Guid.NewGuid();
        factory.Accounts.SetTier(unknownTierUser, "Unobtainium");
        using var fallbackPlan = await GetPlan(client, unknownTierUser);
        Assert.Equal(HttpStatusCode.OK, fallbackPlan.StatusCode);
        using (var body = JsonDocument.Parse(await fallbackPlan.Content.ReadAsStringAsync()))
        {
            var plan = body.RootElement.GetProperty("data");
            Assert.Equal("Basic", plan.GetProperty("tierName").GetString());
            Assert.Equal(5, plan.GetProperty("limits").GetProperty("setlists").GetInt32());
        }
    }

    private static async Task<HttpResponseMessage> GetPlan(HttpClient client, Guid userId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/musician/plan");
        request.Headers.Add("X-Test-User", userId.ToString());
        return await client.SendAsync(request);
    }

    private async Task<HttpResponseMessage> CreateChannel(HttpClient client, Guid userId, string? tier, string name)
    {
        if (tier is not null)
            factory.Accounts.SetTier(userId, tier);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/musician/jam/channel/create");
        request.Headers.Add("X-Test-User", userId.ToString());
        request.Content = JsonContent.Create(new
        {
            connectionIdentifier = $"connection-{name}",
            friendlyName = name,
            code = "1234"
        });

        return await client.SendAsync(request);
    }

    private async Task<HttpResponseMessage> RetakeChannel(
        HttpClient client,
        Guid userId,
        string? tier,
        string identifier,
        string code,
        string connectionIdentifier)
    {
        if (tier is not null)
            factory.Accounts.SetTier(userId, tier);

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/musician/jam/channel/join/{identifier}/{code}/{connectionIdentifier}");
        request.Headers.Add("X-Test-User", userId.ToString());

        return await client.SendAsync(request);
    }
}

public sealed class TierLimitsApiFactory : WebApplicationFactory<Program>
{
    /// <summary>Account ids and entitlement tiers the fakes hand to the API.</summary>
    public InMemoryAccounts Accounts { get; } = new(distinctIdPerUser: true);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TierLimits:Musician:Basic:Setlists"] = "5",
                ["TierLimits:Musician:Basic:Songs"] = "15",
                ["TierLimits:Musician:Basic:ActiveJamSessions"] = "1",
                ["TierLimits:Musician:Basic:ClientsPerJam"] = "5",
                ["TierLimits:Musician:Basic:AudioTracksPerSong"] = "1",
                ["TierLimits:Musician:Basic:AudioUploadMegabytes"] = "25",
                ["TierLimits:Musician:Basic:AudioBitrateKbps"] = "64",
                ["TierLimits:Musician:Basic:StorageMegabytes"] = "30",
                ["TierLimits:Musician:Pro:Setlists"] = "10",
                ["TierLimits:Musician:Pro:Songs"] = "30",
                ["TierLimits:Musician:Pro:ActiveJamSessions"] = "2",
                ["TierLimits:Musician:Pro:ClientsPerJam"] = "10",
                ["TierLimits:Musician:Pro:AudioTracksPerSong"] = "3",
                ["TierLimits:Musician:Pro:AudioUploadMegabytes"] = "50",
                ["TierLimits:Musician:Pro:AudioBitrateKbps"] = "128",
                ["TierLimits:Musician:Pro:StorageMegabytes"] = "250",
                ["Jam:StateBroadcastSeconds"] = "1"
            });
        });

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IUserAccountService>();
            services.AddSingleton<IUserAccountService>(new TestUserAccountService(Accounts));
            services.RemoveAll<IEntitlementService>();
            services.AddSingleton<IEntitlementService>(new TestEntitlementService(Accounts));
            services.RemoveAll<IMusicianDataAccess>();
            services.AddSingleton<IMusicianDataAccess, TestMusicianDataAccess>();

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

/// <summary>
/// Account ids and entitlement tiers behind the fakes. Entitlements are resolved from app.entitlements by subject id,
/// so two users of one test can hold different tiers only if they map to different musician ids.
/// </summary>
public sealed class InMemoryAccounts(bool distinctIdPerUser = false)
{
    private readonly ConcurrentDictionary<Guid, long> _ids = new();
    private readonly ConcurrentDictionary<long, string> _tiers = new();
    private long _next = 41;

    public long IdFor(Guid externalUuid) =>
        distinctIdPerUser
            ? _ids.GetOrAdd(externalUuid, _ => Interlocked.Increment(ref _next))
            : 42;

    public void SetTier(Guid externalUuid, string tier) => _tiers[IdFor(externalUuid)] = tier;

    public string? TierFor(long musicianId) => _tiers.TryGetValue(musicianId, out var tier) ? tier : null;
}

public sealed class TestUserAccountService(InMemoryAccounts accounts) : IUserAccountService
{
    public Task<UserAccount?> GetUserByExternalUuid(Guid uuid, CancellationToken cancellationToken) =>
        Task.FromResult<UserAccount?>(new() { Id = accounts.IdFor(uuid), ExternalUuidId = uuid });

    public Task SaveUser(UserAccount user, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<UserAccount> GetOrCreateUserAsync(ClaimsPrincipal principal, CancellationToken cancellationToken) =>
        Task.FromResult(new UserAccount());
}

public sealed class TestEntitlementService(InMemoryAccounts accounts) : IEntitlementService
{
    public Task<string?> GetActiveTier(QuotaSubject subject, CancellationToken cancellationToken = default) =>
        Task.FromResult(subject.IsBand ? null : accounts.TierFor(subject.Id));

    // Tier tests only exercise the read path; the admin surface has its own fake (TierAdminApiTests).
    public Task<EntitlementMusician?> ResolveMusician(string who, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<EntitlementRecord>> ListForMusician(long musicianId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<EntitlementRecord> Grant(EntitlementGrant grant, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<EntitlementRecord>> Revoke(long musicianId, string? plan, string? changedBy, string? reason, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}

public sealed class TestMusicianDataAccess : IMusicianDataAccess
{
    public IMusicianSetlistAccess Setlist => throw new NotSupportedException();
    public IMusicianSongAccess Song => throw new NotSupportedException();
    public IMusicianFilesetAccess Fileset => throw new NotSupportedException();

    public Task<(IDbConnection connection, IDbTransaction transaction)> CreateTransactionConnection() =>
        throw new NotSupportedException();

    public Task<(IDbConnection connection, IDbTransaction transaction)> CreateTransactionConnection(IsolationLevel isolationLevel) =>
        throw new NotSupportedException();

    public Task AcquireAccountQuotaLock(long ownerId, IDbConnection connection, IDbTransaction transaction) =>
        throw new NotSupportedException();

    public Task<MusicianCurrentUsage> GetCurrentUsage(
        long ownerId,
        IDbConnection? connection = null,
        IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new MusicianCurrentUsage(12, 3, 0, 0));

    public Task<MusicianSetlistComplete?> GetSetlistComplete(long setlistId) =>
        throw new NotSupportedException();

    public Task<MusicianSongComplete?> GetSongComplete(long songId) =>
        throw new NotSupportedException();
}

public sealed class TestAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "IntegrationTest";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Guid.TryParse(Request.Headers["X-Test-User"], out var userId))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var claims = new List<Claim>
        {
            new("sub", userId.ToString())
        };
        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}
