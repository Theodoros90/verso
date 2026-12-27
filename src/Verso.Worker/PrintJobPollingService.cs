using Verso.Application.Printing;

namespace Verso.Worker;

/// <summary>
/// Print document follow-up (ADR 0084; runs only here): every ten seconds, the print jobs whose next check is due are looked up at their printer (each once a
/// minute); once an hour, jobs that ended more than seven days ago are removed. A failing pass is logged and the next one tries again.
/// </summary>
internal sealed partial class PrintJobPollingService(IServiceScopeFactory scopes, TimeProvider clock, ILogger<PrintJobPollingService> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan CleanUpInterval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DateTimeOffset? lastCleanUp = null;
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var polling = scope.ServiceProvider.GetRequiredService<PrintJobPolling>();
                var resumed = await polling.PollAsync(stoppingToken);
                if (resumed > 0)
                {
                    LogResumed(logger, resumed);
                }

                var now = clock.GetUtcNow();
                if (lastCleanUp is null || now - lastCleanUp >= CleanUpInterval)
                {
                    var removed = await polling.CleanUpAsync(stoppingToken);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Print document: {Count} run(s) resumed")]
    private static partial void LogResumed(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Print document clean-up: {Removed} finished job(s) removed")]
    private static partial void LogRemoved(ILogger logger, int removed);

    [LoggerMessage(Level = LogLevel.Error, Message = "Print document polling pass failed")]
    private static partial void LogPassFailed(ILogger logger, Exception exception);
}
