using Verso.Application.Executions;

namespace Verso.Worker;

/// <summary>
/// Wait for event timeouts (ADR 0036; runs only here): every 30 seconds, waits past their due time resume their runs down the step's
/// <c>timeout</c> output; once an hour, waits resolved more than seven days ago are removed. A failing pass is logged and the next one tries again.
/// </summary>
internal sealed partial class EventTimeoutService(IServiceScopeFactory scopes, TimeProvider clock, ILogger<EventTimeoutService> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan CleanUpInterval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DateTimeOffset? lastCleanUp = null;
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var events = scope.ServiceProvider.GetRequiredService<EventService>();
                var timedOut = await events.TimeOutDueAsync(stoppingToken);
                if (timedOut > 0)
                {
                    LogTimedOut(logger, timedOut);
                }

                var now = clock.GetUtcNow();
                if (lastCleanUp is null || now - lastCleanUp >= CleanUpInterval)
                {
                    var removed = await events.CleanUpAsync(stoppingToken);
                    lastCleanUp = now;
                    if (removed > 0)
                    {
                        LogRemoved(logger, removed);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogPassFailed(logger, ex); // e.g. database not migrated yet; the next pass tries again
            }
        }
        while (await DelayAsync(stoppingToken));
    }

    private async Task<bool> DelayAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(Interval, clock, ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Wait for event: {Count} wait(s) timed out")]
    private static partial void LogTimedOut(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Wait for event clean-up: {Removed} resolved wait(s) removed")]
    private static partial void LogRemoved(ILogger logger, int removed);

    [LoggerMessage(Level = LogLevel.Error, Message = "Wait for event timeout pass failed")]
    private static partial void LogPassFailed(ILogger logger, Exception exception);
}
