using Dapper;
using Microsoft.Extensions.Options;
using Npgsql;
using SyncUpRocks.Data.Access;

namespace SyncUpRocks.Api.Security;

public class AuthSessionPruner(
    IOptionsMonitor<ConnectionStrings> _connectionMonitor,
    ILogger<AuthSessionPruner> _logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);

        // Never fatal: the API may boot while Postgres is down or unmigrated.
        do
        {
            try
            {
                await using var conn = new NpgsqlConnection(_connectionMonitor.CurrentValue.WebApiDatabase);

                var removed = await conn.ExecuteAsync(new CommandDefinition(
                    @"DELETE FROM app.auth_sessions
                      WHERE expires_at < now()
                         OR last_seen_at < now() - make_interval(days => @IdleDays)",
                    new { IdleDays = PostgresTicketStore.IdleTimeoutDays },
                    cancellationToken: stoppingToken));

                _logger.LogInformation("AuthSessionPruner: {Count} expired auth sessions", removed);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
            {
                _logger.LogDebug("app.auth_sessions does not exist yet - skipping auth session prune");
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to prune expired auth sessions");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
