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
using SyncUpRocks.Api.Services;
using SyncUpRocks.Data.Access.Account;
using SyncUpRocks.Data.Access.Musician.Interfaces;

namespace SyncUpRocks.Integration.Tests;

/// <summary>
/// Jam shared reads are opened by a jam ticket, not by the route id alone; the owner routes stay private to the
/// account that owns the content.
/// </summary>
[Collection("JamChannels")]
public sealed class SharedReadAuthorizationTests(SharedReadApiFactory factory) : IClassFixture<SharedReadApiFactory>
{
    private const long LocalOwnerId = 42;

    [Fact]
    public async Task SharedReadRequiresAValidJamTicket()
    {
        var hostUser = Guid.NewGuid();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User", Guid.NewGuid().ToString());

        using var noTicket = await client.GetAsync($"/api/musician/shared/{hostUser}/songs/complete/1001");
        Assert.Equal(HttpStatusCode.Forbidden, noTicket.StatusCode);

        client.DefaultRequestHeaders.Add("X-Jam-Ticket", "not-a-ticket");
        using var badTicket = await client.GetAsync($"/api/musician/shared/{hostUser}/songs/complete/1001");
        Assert.Equal(HttpStatusCode.Forbidden, badTicket.StatusCode);
    }

    [Fact]
    public async Task SharedReadRejectsATicketForAnotherHost()
    {
        var routeOwner = Guid.NewGuid();
        var ticketOwner = Guid.NewGuid();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User", Guid.NewGuid().ToString());
        client.DefaultRequestHeaders.Add("X-Jam-Ticket", IssueTicket(ticketOwner));

        using var response = await client.GetAsync($"/api/musician/shared/{routeOwner}/songs/complete/1001");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task SharedReadReturnsTheHostSongToATicketHolder()
    {
        var hostUser = Guid.NewGuid();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User", Guid.NewGuid().ToString());
        client.DefaultRequestHeaders.Add("X-Jam-Ticket", IssueTicket(hostUser));

        using var response = await client.GetAsync($"/api/musician/shared/{hostUser}/songs/complete/1001");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(body.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal(1001, body.RootElement.GetProperty("data").GetProperty("id").GetInt64());
    }

    [Fact]
    public async Task SharedReadHidesASongOwnedByAnotherAccount()
    {
        var hostUser = Guid.NewGuid();
        factory.SongData.SongOwnerId = LocalOwnerId + 1;
        try
        {
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Test-User", Guid.NewGuid().ToString());
            client.DefaultRequestHeaders.Add("X-Jam-Ticket", IssueTicket(hostUser));

            using var response = await client.GetAsync($"/api/musician/shared/{hostUser}/songs/complete/1001");

            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        finally
        {
            factory.SongData.SongOwnerId = LocalOwnerId;
        }
    }

    [Fact]
    public async Task OwnerReadOnlySeesTheCallersOwnSongs()
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User", Guid.NewGuid().ToString());

        using var own = await client.GetAsync("/api/musician/songs/complete/1001");
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);

        factory.SongData.SongOwnerId = LocalOwnerId + 1;
        try
        {
            using var foreign = await client.GetAsync("/api/musician/songs/complete/1001");
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        }
        finally
        {
            factory.SongData.SongOwnerId = LocalOwnerId;
        }
    }

    private string IssueTicket(Guid hostUser)
    {
        var tickets = factory.Services.GetRequiredService<JamTicketService>();
        var ticket = tickets.Issue(hostUser, "channel-1", "connection-1", 0);
        Assert.NotNull(ticket);
        return ticket!.Token;
    }
}

public sealed class SharedReadApiFactory : WebApplicationFactory<Program>
{
    public SongReadTestData SongData { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jam:Ticket:SigningKey"] = "integration-test-jam-ticket-signing-key-012345",
                ["Jam:Ticket:TtlSeconds"] = "3600"
            });
        });

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IUserAccountService>();
            services.AddSingleton<IUserAccountService, TestUserAccountService>();
            services.RemoveAll<IMusicianDataAccess>();
            services.AddSingleton<IMusicianDataAccess>(SongData);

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
/// Song access fake for the shared-read tests: returns one complete song per id, owned by
/// <see cref="SongOwnerId"/>. Everything else is not supported and would surface as a 500.
/// </summary>
public sealed class SongReadTestData : IMusicianDataAccess
{
    private static readonly DateTimeOffset Created = DateTimeOffset.UnixEpoch;
    private readonly Lock _gate = new();

    private long _songOwnerId = 42;

    public long SongOwnerId
    {
        get { lock (_gate) return _songOwnerId; }
        set { lock (_gate) _songOwnerId = value; }
    }

    public long CurrentSongOwnerId
    {
        get { lock (_gate) return _songOwnerId; }
    }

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
        Task.FromResult(new MusicianCurrentUsage(1, 0, 0, 0));

    public Task<MusicianSetlistComplete?> GetSetlistComplete(long setlistId) =>
        Task.FromResult<MusicianSetlistComplete?>(null);

    public Task<MusicianSongComplete?> GetSongComplete(long songId) =>
        Task.FromResult<MusicianSongComplete?>(new MusicianSongComplete(
            new SongDefinition
            {
                Id = songId,
                OwnerId = CurrentSongOwnerId,
                Name = "Test Song",
                DurationMilliseconds = 210000,
                CreatedAt = Created
            },
            [],
            [],
            []));
}
