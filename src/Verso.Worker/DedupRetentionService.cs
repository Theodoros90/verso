using Verso.Application.Executions;

namespace Verso.Worker;

/// <summary>
/// Deduplicate key clean-up (ADR 0033; runs only here): once an hour, expired keys, the keys of Rejected or Failed runs and the Current batch keys of
/// finished runs are removed. A run gives its keys back when it finishes; this pass catches up when that failed. A failing pass is logged and the
/// next one tries again.
/// </summary>
internal sealed partial class DedupRetentionService(IServiceScopeFactory scopes, TimeProvider clock, ILogger<DedupRetentionService> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var removed = await scope.ServiceProvider.GetRequiredService<IDedupKeys>().CleanupAsync(clock.GetUtcNow(), stoppingToken);
                if (removed > 0)
                {
                    LogPass(logger, removed);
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

    private static async Task<bool> DelayAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(Interval, ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Deduplicate clean-up: {Removed} key(s) removed")]
    private static partial void LogPass(ILogger logger, int removed);

    [LoggerMessage(Level = LogLevel.Error, Message = "Deduplicate clean-up failed")]
    private static partial void LogPassFailed(ILogger logger, Exception exception);
}
