using Verso.Application.Ingestion;

namespace Verso.Worker;

/// <summary>
/// The Scheduled trigger (ADR 0026; runs only here): every 15 seconds the Worker looks for workflows whose scheduled time has come (one Worker per
/// workflow at a time) and starts their run. A failing pass is logged and the next one tries again; the state is in the database.
/// </summary>
internal sealed partial class ScheduledTriggerService(IServiceScopeFactory scopes, ILogger<ScheduledTriggerService> logger) : BackgroundService
{
    internal static readonly TimeSpan Tick = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var result = await scope.ServiceProvider.GetRequiredService<ScheduledTriggerPolling>().RunOnceAsync(stoppingToken);
                if (result.Fired > 0)
                {
                    LogPass(logger, result.Fired, result.Started, result.Failed);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogPassFailed(logger, ex.GetType().Name); // e.g. database not migrated yet; the next pass tries again. Never the message.
            }
        }
        while (await DelayAsync(stoppingToken));
    }

    private static async Task<bool> DelayAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(Tick, ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Scheduled trigger pass: {Fired} due, {Started} run(s) started, {Failed} failed")]
    private static partial void LogPass(ILogger logger, int fired, int started, int failed);

    [LoggerMessage(Level = LogLevel.Error, Message = "Scheduled trigger pass failed ({ErrorType})")]
    private static partial void LogPassFailed(ILogger logger, string errorType);
}
