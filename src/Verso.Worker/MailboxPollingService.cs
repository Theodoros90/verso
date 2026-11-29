using Verso.Application.Mailboxes;

namespace Verso.Worker;

/// <summary>
/// The Email inbox poll (ADR 0024; runs only here): every 15 seconds the Worker looks for mailboxes whose poll is due (each workflow's mailbox is read
/// at most once per <c>Mailbox:PollInterval</c>, by one Worker at a time). A failing pass is logged and the next one tries again; the state is in the database.
/// </summary>
internal sealed partial class MailboxPollingService(IServiceScopeFactory scopes, ILogger<MailboxPollingService> logger) : BackgroundService
{
    internal static readonly TimeSpan Tick = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var result = await scope.ServiceProvider.GetRequiredService<MailboxPolling>().RunOnceAsync(stoppingToken);
                if (result.Started + result.Rejected + result.Failed > 0)
                {
                    LogPass(logger, result.Polled, result.Started, result.Rejected, result.Failed);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogPassFailed(logger, ex.GetType().Name); // e.g. database not migrated yet; the next pass tries again. Never the message: it may quote mail.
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Mailbox pass: {Polled} polled, {Started} run(s) started, {Rejected} email(s) rejected, {Failed} poll(s) failed")]
    private static partial void LogPass(ILogger logger, int polled, int started, int rejected, int failed);

    [LoggerMessage(Level = LogLevel.Error, Message = "Mailbox pass failed ({ErrorType})")]
    private static partial void LogPassFailed(ILogger logger, string errorType);
}
