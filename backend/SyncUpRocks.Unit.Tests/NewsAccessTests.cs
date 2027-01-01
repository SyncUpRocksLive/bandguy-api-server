using Dapper;
using Microsoft.Extensions.Options;
using Npgsql;
using SyncUpRocks.Data.Access;
using SyncUpRocks.Data.Access.News;
using Xunit;

namespace SyncUpRocks.Unit.Tests;

/// <summary>
/// app.news visibility is a window: published, not before show_after, not at/after stop_showing_at.
/// </summary>
public class NewsAccessTests : IClassFixture<DataAccessFixture>
{
    private readonly INewsAccess _news;
    private readonly string _connectionString;

    public NewsAccessTests(DataAccessFixture dataAccess)
    {
        _connectionString = dataAccess.ConnectionStrings.BandguyDatabase;
        _news = new NewsAccess(new ValueBasedOptionsMonitor<ConnectionStrings>(dataAccess.ConnectionStrings));
    }

    [Fact]
    public async Task OnlyItemsInsideTheirWindowAreReturned()
    {
        var asOf = DateTimeOffset.UtcNow;
        // An account that predates every fixture row: the age filter must not hide any of them.
        var accountCreatedAt = asOf.AddDays(-30);
        var prefix = $"news-test-{Guid.NewGuid():N}";
        var live = $"{prefix}-live";
        var future = $"{prefix}-future";
        var stopped = $"{prefix}-stopped";
        var draft = $"{prefix}-draft";
        var openEnded = $"{prefix}-open";
        var otherCategory = $"{prefix}-gig";

        try
        {
            await Insert(live, asOf.AddMinutes(-5), asOf.AddMinutes(-5), null, ["syncup"]);
            await Insert(future, asOf.AddMinutes(-5), asOf.AddMinutes(30), null, ["syncup"]);
            await Insert(stopped, asOf.AddHours(-2), null, asOf.AddMinutes(-1), ["syncup"]);
            await Insert(draft, null, null, null, ["syncup"]);
            await Insert(openEnded, asOf.AddMinutes(-1), null, null, ["syncup"]);
            await Insert(otherCategory, asOf.AddMinutes(-1), null, null, ["gig"]);

            var all = await _news.GetVisible(asOf, accountCreatedAt, limit: 50);
            var visibleSlugs = all.Select(n => n.Slug).Where(s => s.StartsWith(prefix)).ToArray();

            Assert.Contains(live, visibleSlugs);
            Assert.Contains(openEnded, visibleSlugs);
            Assert.DoesNotContain(future, visibleSlugs);
            Assert.DoesNotContain(stopped, visibleSlugs);
            Assert.DoesNotContain(draft, visibleSlugs);
            // Category only filters when asked for; the item itself is live.
            Assert.Contains(otherCategory, visibleSlugs);

            var syncup = await _news.GetVisible(asOf, accountCreatedAt, category: "syncup", limit: 50);
            var syncupSlugs = syncup.Select(n => n.Slug).Where(s => s.StartsWith(prefix)).ToArray();
            Assert.Equal([live, openEnded], syncupSlugs.OrderBy(s => s).ToArray());

            var gigs = await _news.GetVisible(asOf, accountCreatedAt, category: "gig", limit: 50);
            Assert.Equal([otherCategory], gigs.Select(n => n.Slug).Where(s => s.StartsWith(prefix)).ToArray());

            // An account created after an item was published never sees that item.
            var newerAccount = await _news.GetVisible(asOf, asOf.AddMinutes(-2), limit: 50);
            var newerSlugs = newerAccount.Select(n => n.Slug).Where(s => s.StartsWith(prefix)).ToArray();
            Assert.Contains(openEnded, newerSlugs);
            Assert.DoesNotContain(live, newerSlugs);
        }
        finally
        {
            using var connection = new NpgsqlConnection(_connectionString);
            await connection.ExecuteAsync("DELETE FROM app.news WHERE slug LIKE @Prefix || '%';", new { Prefix = prefix });
        }
    }

    private async Task Insert(string slug, DateTimeOffset? publishedAt, DateTimeOffset? showAfter,
        DateTimeOffset? stopShowingAt, string[] categories)
    {
        using var connection = new NpgsqlConnection(_connectionString);
        await connection.ExecuteAsync(@"
            INSERT INTO app.news (slug, title, description_markdown, published_at, show_after, stop_showing_at, categories)
            VALUES (@Slug, @Title, '', @PublishedAt, @ShowAfter, @StopShowingAt, @Categories);",
            new { Slug = slug, Title = slug, PublishedAt = publishedAt, ShowAfter = showAfter, StopShowingAt = stopShowingAt, Categories = categories });
    }
}
