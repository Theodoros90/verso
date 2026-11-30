using Verso.Application.Ingestion;

namespace Verso.Worker;

/// <summary>
/// The Database query input poll (ADR 0025; runs only here): every 15 seconds the Worker looks for workflows whose scheduled query is due (one Worker
/// per workflow at a time). A failing pass is logged and the next one tries again; the state is in the database.
/// </summary>
internal sealed partial class DatabasePollingService(IServiceScopeFactory scopes, ILogger<DatabasePollingService> logger) : BackgroundService
{
    internal static readonly TimeSpan Tick = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var result = await scope.ServiceProvider.GetRequiredService<DatabasePolling>().RunOnceAsync(stoppingToken);
                if (result.Polled > 0)
                {
                    LogPass(logger, result.Polled, result.Started, result.Skipped, result.Failed);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogPassFailed(logger, ex.GetType().Name); // e.g. database not migrated yet; the next pass tries again. Never the message: it may quote data.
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Database input pass: {Polled} polled, {Started} run(s) started, {Skipped} row(s) skipped, {Failed} poll(s) failed")]
    private static partial void LogPass(ILogger logger, int polled, int started, int skipped, int failed);

    [LoggerMessage(Level = LogLevel.Error, Message = "Database input pass failed ({ErrorType})")]
    private static partial void LogPassFailed(ILogger logger, string errorType);
}
