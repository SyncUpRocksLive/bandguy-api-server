using SyncUpRocks.Api.Controllers.User;

namespace SyncUpRocks.Api.Services;

/// <summary>
/// Periodic jam-channel maintenance: push safe state snapshots to registered SSE connections and terminate
/// channels whose host has been missing past the grace window. A successful state write keeps proxies from
/// idling the stream; a failed write lets the SSE finally block unregister the dead connection.
/// </summary>
public sealed class JamChannelMaintenance(
    IConfiguration configuration,
    JamTicketService jamTickets,
    ILogger<JamChannelMaintenance> logger) : BackgroundService
{
    private const int DefaultIntervalSeconds = 30;
    private const int DefaultHostLostGraceSeconds = 300;
    private const int DefaultTombstoneSeconds = 60;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var intervalSeconds = Math.Max(1, configuration.GetValue("Jam:StateBroadcastSeconds", DefaultIntervalSeconds));
        var grace = TimeSpan.FromSeconds(
            Math.Max(intervalSeconds * 2, configuration.GetValue("Jam:HostLostGraceSeconds", DefaultHostLostGraceSeconds)));
        var tombstone = TimeSpan.FromSeconds(
            Math.Max(1, configuration.GetValue("Jam:ClosingTombstoneSeconds", DefaultTombstoneSeconds)));

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(intervalSeconds));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var sent = UserJamController.BroadcastChannelStates(channel => channel.HostUser is Guid hostUser
                    ? jamTickets.Issue(hostUser, channel.Identifier, channel.ConnectionIdentifier, channel.OwnershipEpoch)
                    : null);
                var terminated = UserJamController.ReapLostHosts(DateTimeOffset.UtcNow, grace, tombstone);

                if (sent > 0)
                    logger.LogTrace("Broadcast jam channel state to {ChannelCount} channel(s)", sent);

                if (terminated > 0)
                    logger.LogInformation("Terminated {ChannelCount} jam channel(s) after host loss", terminated);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to maintain jam channels");
            }
        }
    }
}
