using Verso.Application.Signatures;

namespace Verso.Worker;

/// <summary>
/// Request e-signature follow-up (ADR 0042; runs only here): every minute, the envelopes whose next check is due are asked for their status (each at most
/// once per <c>ESignature:PollInterval</c>, at least 15 minutes); once an hour, requests resolved more than seven days ago are removed. A failing pass is
/// logged and the next one tries again.
/// </summary>
internal sealed partial class SignaturePollingService(IServiceScopeFactory scopes, TimeProvider clock, ILogger<SignaturePollingService> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan CleanUpInterval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DateTimeOffset? lastCleanUp = null;
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var polling = scope.ServiceProvider.GetRequiredService<SignaturePolling>();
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Request e-signature: {Count} run(s) resumed")]
    private static partial void LogResumed(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Request e-signature clean-up: {Removed} resolved request(s) removed")]
    private static partial void LogRemoved(ILogger logger, int removed);

    [LoggerMessage(Level = LogLevel.Error, Message = "Request e-signature polling pass failed")]
    private static partial void LogPassFailed(ILogger logger, Exception exception);
}
