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
using SyncUpRocks.Data.Access.News;

namespace SyncUpRocks.Integration.Tests;

/// <summary>
/// The news endpoint is for the signed-in account only, and never shows anything older than that account.
/// </summary>
public sealed class NewsApiTests(NewsApiFactory factory) : IClassFixture<NewsApiFactory>
{
    [Fact]
    public async Task NewsRequiresAuthentication()
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/api/user/profile/{Guid.NewGuid()}/news");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task NewsRejectsARouteForAnotherAccount()
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User", Guid.NewGuid().ToString());

        using var response = await client.GetAsync($"/api/user/profile/{Guid.NewGuid()}/news");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task NewsRejectsAnAccountThatIsNotRegistered()
    {
        var userId = Guid.NewGuid();
        factory.Accounts.UnknownUsers.Add(userId);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User", userId.ToString());

        using var response = await client.GetAsync($"/api/user/profile/{userId}/news");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task NewsIsScopedToTheAccountAgeAndCappedAtTenNewest()
    {
        var userId = Guid.NewGuid();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User", userId.ToString());

        using var response = await client.GetAsync($"/api/user/profile/{userId}/news?category=Music");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var query = Assert.Single(factory.News.Queries);
        Assert.Equal(factory.Accounts.CreatedAt, query.PublishedNotBeforeUtc);
        Assert.Equal(10, query.Limit);
        Assert.Equal("music", query.Category);
        Assert.InRange(query.AsOfUtc, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var items = body.RootElement.GetProperty("data").EnumerateArray().ToArray();
        var item = Assert.Single(items);
        Assert.Equal("hello-world", item.GetProperty("slug").GetString());
        Assert.Equal(["music"], item.GetProperty("categories").EnumerateArray().Select(c => c.GetString()!).ToArray());
        Assert.Equal(1_767_225_600_000L, item.GetProperty("publishedAtMsUtc").GetInt64());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("stopShowingAtMsUtc").ValueKind);
        Assert.True(item.GetProperty("pinned").GetBoolean());
    }
}

public sealed class NewsApiFactory : WebApplicationFactory<Program>
{
    public NewsTestAccounts Accounts { get; } = new();
    public NewsTestAccess News { get; } = new();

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
            services.RemoveAll<INewsAccess>();
            services.AddSingleton<IUserAccountService>(new NewsTestUserAccountService(Accounts));
            services.AddSingleton<INewsAccess>(News);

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

public sealed class NewsTestAccounts
{
    public HashSet<Guid> UnknownUsers { get; } = [];

    public DateTimeOffset CreatedAt { get; } = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
}

public sealed class NewsTestUserAccountService(NewsTestAccounts accounts) : IUserAccountService
{
    public Task<UserAccount?> GetUserByExternalUuid(Guid uuid, CancellationToken cancellationToken) =>
        Task.FromResult(accounts.UnknownUsers.Contains(uuid)
            ? null
            : new UserAccount { Id = 42, ExternalUuidId = uuid, CreatedAt = accounts.CreatedAt });

    public Task SaveUser(UserAccount user, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<UserAccount> GetOrCreateUserAsync(ClaimsPrincipal principal, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}

public sealed record NewsQuery(DateTimeOffset AsOfUtc, DateTimeOffset PublishedNotBeforeUtc, string? Category, int Limit);

public sealed class NewsTestAccess : INewsAccess
{
    private readonly Lock _gate = new();
    private readonly List<NewsQuery> _queries = [];

    public IReadOnlyList<NewsQuery> Queries
    {
        get { lock (_gate) return _queries.ToArray(); }
    }

    public Task<IList<NewsDefinition>> GetVisible(DateTimeOffset asOfUtc, DateTimeOffset publishedNotBeforeUtc,
        string? category = null, int limit = 10,
        System.Data.IDbConnection? connection = null, System.Data.IDbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        lock (_gate) _queries.Add(new NewsQuery(asOfUtc, publishedNotBeforeUtc, category, limit));

        IList<NewsDefinition> items =
        [
            new NewsDefinition
            {
                Id = 1,
                Slug = "hello-world",
                Title = "Hello world",
                DescriptionMarkdown = "First post",
                PublishedAt = DateTimeOffset.FromUnixTimeMilliseconds(1_767_225_600_000L),
                Categories = ["music"],
                Pinned = true
            }
        ];

        return Task.FromResult(items);
    }
}
