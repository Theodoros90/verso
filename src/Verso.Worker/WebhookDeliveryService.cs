using Verso.Application.Webhooks;

namespace Verso.Worker;

/// <summary>
/// Webhooks (ADR 0083; runs only here): every 5 seconds, sends the due messages, up to <see cref="MaxAtOnce"/> webhooks at once, each one message at a time.
/// Also gives up messages past their 72 hours, and once an hour removes those finished more than 30 days ago. A failing pass is logged and the next tries again.
/// </summary>
internal sealed partial class WebhookDeliveryService(IServiceScopeFactory scopes, TimeProvider clock, ILogger<WebhookDeliveryService> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan CleanUpInterval = TimeSpan.FromHours(1);
    internal const int MaxAtOnce = 4;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DateTimeOffset? lastCleanUp = null;
        do
        {
            try
            {
                IReadOnlyList<Guid> due;
                await using (var scope = scopes.CreateAsyncScope())
                {
                    var webhooks = scope.ServiceProvider.GetRequiredService<WebhookSending>();
                    await webhooks.ExpireAsync(stoppingToken);
                    var now = clock.GetUtcNow();
                    if (lastCleanUp is null || now - lastCleanUp >= CleanUpInterval)
                    {
                        await webhooks.CleanUpAsync(stoppingToken);
                        lastCleanUp = now;
                    }

                    due = await webhooks.DueAsync(stoppingToken);
                }

                await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = MaxAtOnce, CancellationToken = stoppingToken }, SendAsync);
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

    private async ValueTask SendAsync(Guid webhookId, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<WebhookSending>().SendAsync(webhookId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogPassFailed(logger, ex); // one webhook's trouble doesn't stop the others
        }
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

    [LoggerMessage(Level = LogLevel.Error, Message = "Webhook delivery pass failed")]
    private static partial void LogPassFailed(ILogger logger, Exception exception);
}
