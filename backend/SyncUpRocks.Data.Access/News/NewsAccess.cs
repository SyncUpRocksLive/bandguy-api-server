using System.Data;
using Dapper;
using Microsoft.Extensions.Options;
using Npgsql;

namespace SyncUpRocks.Data.Access.News;

public class NewsDefinition
{
    public long Id { get; set; }
    public string Slug { get; set; } = "";
    public string Title { get; set; } = "";
    public string DescriptionMarkdown { get; set; } = "";
    public DateTimeOffset? PublishedAt { get; set; }
    public DateTimeOffset? ShowAfter { get; set; }
    public DateTimeOffset? StopShowingAt { get; set; }
    public string[] Categories { get; set; } = [];
    public bool Pinned { get; set; }
    public string? Icon { get; set; }
    public string? LinkUrl { get; set; }
    public string? LinkLabel { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public interface INewsAccess
{
    /// <summary>
    /// Items live at <paramref name="asOfUtc"/>, published at or after <paramref name="publishedNotBeforeUtc"/>,
    /// newest first and pinned first.
    /// </summary>
    Task<IList<NewsDefinition>> GetVisible(DateTimeOffset asOfUtc, DateTimeOffset publishedNotBeforeUtc,
        string? category = null, int limit = 10,
        IDbConnection? connection = null, IDbTransaction? transaction = null, CancellationToken cancellationToken = default);
}

public class NewsAccess(IOptionsMonitor<ConnectionStrings> _connectionMonitor) : INewsAccess
{
    public async Task<IList<NewsDefinition>> GetVisible(DateTimeOffset asOfUtc, DateTimeOffset publishedNotBeforeUtc,
        string? category = null, int limit = 10,
        IDbConnection? connection = null, IDbTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        const string sql = @"
            SELECT
                id AS Id,
                slug AS Slug,
                title AS Title,
                description_markdown AS DescriptionMarkdown,
                published_at AS PublishedAt,
                show_after AS ShowAfter,
                stop_showing_at AS StopShowingAt,
                categories AS Categories,
                pinned AS Pinned,
                icon AS Icon,
                link_url AS LinkUrl,
                link_label AS LinkLabel,
                created_at AS CreatedAt,
                updated_at AS UpdatedAt
            FROM app.news
            WHERE published_at IS NOT NULL
                AND published_at <= @AsOfUtc
                -- Never show a new account a backlog: nothing older than the account itself.
                AND published_at >= @PublishedNotBeforeUtc
                AND (show_after IS NULL OR show_after <= @AsOfUtc)
                AND (stop_showing_at IS NULL OR stop_showing_at > @AsOfUtc)
                AND (@Category IS NULL OR @Category = ANY(categories))
            ORDER BY pinned DESC, published_at DESC
            LIMIT @Limit;";

        var command = new CommandDefinition(
            sql,
            new { AsOfUtc = asOfUtc, PublishedNotBeforeUtc = publishedNotBeforeUtc, Category = category, Limit = limit },
            transaction,
            cancellationToken: cancellationToken);

        if (connection != null)
            return (await connection.QueryAsync<NewsDefinition>(command.CommandText, command.Parameters, transaction)).AsList();

        using var conn = new NpgsqlConnection(_connectionMonitor.CurrentValue.BandguyDatabase);
        return (await conn.QueryAsync<NewsDefinition>(command)).AsList();
    }
}
