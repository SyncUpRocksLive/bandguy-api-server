namespace SyncUpRocks.Api.Services;

/// <summary>
/// A live site-news item. Times are epoch milliseconds like the rest of the API; a null window bound is open
/// ended, so a client never has to interpret dates to decide whether to show it.
/// </summary>
public record NewsItem(
    long Id,
    string Slug,
    string Title,
    string DescriptionMarkdown,
    long? PublishedAtMsUtc,
    long? ShowAfterMsUtc,
    long? StopShowingAtMsUtc,
    string[] Categories,
    bool Pinned,
    string? Icon,
    string? LinkUrl,
    string? LinkLabel);
