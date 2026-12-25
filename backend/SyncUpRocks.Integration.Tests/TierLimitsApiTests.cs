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

        Assert.Equal(5, limits.ForTier("Basic").Setlists);
        Assert.Equal(15, limits.ForTier("Basic").Songs);
        Assert.Equal(1, limits.ForTier("Basic").ActiveJamSessions);
        Assert.Equal(5, limits.ForTier("Basic").ClientsPerJam);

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
            Assert.Equal("Basic", retakenChannel.GetProperty("tierName").GetString());
            Assert.Equal(5, retakenChannel.GetProperty("clientsPerJam").GetInt32());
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
        Assert.Equal(0, usage.GetProperty("totalDataMegabytes").GetDecimal());
    }

    private static async Task<HttpResponseMessage> CreateChannel(HttpClient client, Guid userId, string? tier, string name)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/musician/jam/channel/create");
        request.Headers.Add("X-Test-User", userId.ToString());
        if (tier is not null)
            request.Headers.Add("X-Test-Tier", tier);
        request.Content = JsonContent.Create(new
        {
            connectionIdentifier = $"connection-{name}",
            friendlyName = name,
            code = "1234"
        });

        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> RetakeChannel(
        HttpClient client,
        Guid userId,
        string? tier,
        string identifier,
        string code,
        string connectionIdentifier)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/musician/jam/channel/join/{identifier}/{code}/{connectionIdentifier}");
        request.Headers.Add("X-Test-User", userId.ToString());
        if (tier is not null)
            request.Headers.Add("X-Test-Tier", tier);

        return await client.SendAsync(request);
    }
}

public sealed class TierLimitsApiFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TierLimits:Basic:Setlists"] = "5",
                ["TierLimits:Basic:Songs"] = "15",
                ["TierLimits:Basic:ActiveJamSessions"] = "1",
                ["TierLimits:Basic:ClientsPerJam"] = "5",
                ["TierLimits:Basic:AudioTracksPerSong"] = "1",
                ["TierLimits:Basic:AudioUploadMegabytes"] = "25",
                ["TierLimits:Basic:AudioStoredMegabytes"] = "6",
                ["TierLimits:Pro:Setlists"] = "10",
                ["TierLimits:Pro:Songs"] = "30",
                ["TierLimits:Pro:ActiveJamSessions"] = "2",
                ["TierLimits:Pro:ClientsPerJam"] = "10",
                ["TierLimits:Pro:AudioTracksPerSong"] = "3",
                ["TierLimits:Pro:AudioUploadMegabytes"] = "50",
                ["TierLimits:Pro:AudioStoredMegabytes"] = "12",
                ["Jam:StateBroadcastSeconds"] = "1"
            });
        });

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IUserAccountService>();
            services.AddSingleton<IUserAccountService, TestUserAccountService>();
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

public sealed class TestUserAccountService : IUserAccountService
{
    public Task<UserAccount?> GetUserByExternalUuid(Guid uuid, CancellationToken cancellationToken) =>
        Task.FromResult<UserAccount?>(new() { Id = 42, ExternalUuidId = uuid });

    public Task SaveUser(UserAccount user, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<UserAccount> GetOrCreateUserAsync(ClaimsPrincipal principal, CancellationToken cancellationToken) =>
        Task.FromResult(new UserAccount());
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
        var tier = Request.Headers["X-Test-Tier"].ToString();
        if (!string.IsNullOrWhiteSpace(tier))
            claims.Add(new Claim(TierLimitsOptions.TierClaimType, tier));

        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}
