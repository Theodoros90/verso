using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Verso.Application.Connections;
using Verso.Application.Mail;
using Verso.Domain.Audit;
using Verso.Domain.Connections;

namespace Verso.Application.Webhooks;

/// <param name="Signature">The <c>webhook-signature</c> header: one signature, or two separated by a space while a replaced secret still counts.</param>
public sealed record WebhookRequest(string Path, string Id, long Timestamp, string Signature, string Body, TimeSpan Timeout);

/// <param name="Code">Null when delivered (any 2xx).</param>
public sealed record WebhookSendResult(string? Code, int? HttpStatus, long DurationMs)
{
    public bool Ok => Code is null;
}

/// <summary>Sends one webhook message; failures are results, never exceptions (except the caller's cancellation). Worker only.</summary>
public interface IWebhookSender
{
    Task<WebhookSendResult> SendAsync(ApiConnectionSettings settings, WebhookRequest request, CancellationToken ct);
}

/// <summary>
/// The Worker's side of webhooks (ADR 0083, point 6). A webhook's messages are sent one at a time by the Worker that holds its lock; different webhooks can
/// be served at once, each with its own instance of this class. A failed attempt is repeated on the delivery's own schedule; after
/// <see cref="SlowAfterFailures"/> failures in a row the webhook slows to one attempt a minute. Nothing here touches a run.
/// </summary>
public sealed partial class WebhookSending(
    IVersoDbContext db, ISecretProtector secrets, IWebhookSender sender, ApiConnectionOptions options, TimeProvider clock, ILogger<WebhookSending> logger)
{
    public const string ActorId = "verso.webhooks";
    public const string ActorName = "Verso Worker (webhooks)";
    public const int SlowAfterFailures = 10;
    public static readonly TimeSpan SlowPause = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    /// <summary>Longer than one attempt can take; renewed before each message, so it only runs out when a Worker died.</summary>
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);
    private const int MaxPerPass = 100;
    private const int ExpireBatch = 200;

    /// <summary>The webhooks that have something to send now.</summary>
    public async Task<IReadOnlyList<Guid>> DueAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return await db.Webhooks.AsNoTracking()
            .Where(w => w.IsActive && (w.LockedUntil == null || w.LockedUntil <= now) && (w.PausedUntil == null || w.PausedUntil <= now)
                && db.WebhookDeliveries.Any(d => d.WebhookId == w.Id && d.State == WebhookDeliveryState.Pending && d.NextAttemptAt <= now && d.ExpiresAt > now))
            .Select(w => w.Id).ToListAsync(ct);
    }

    /// <summary>Sends the due messages of one webhook, oldest first. Returns how many attempts were made; 0 when another Worker is at it.</summary>
    public async Task<int> SendAsync(Guid webhookId, CancellationToken ct)
    {
        var lockId = Guid.NewGuid();
        var now = clock.GetUtcNow();
        if (await db.Webhooks.Where(w => w.Id == webhookId && (w.LockedUntil == null || w.LockedUntil <= now))
                .ExecuteUpdateAsync(s => s.SetProperty(w => w.LockId, lockId).SetProperty(w => w.LockedUntil, now + Lease), ct) == 0)
        {
            return 0;
        }

        var sent = 0;
        try
        {
            while (sent < MaxPerPass && !ct.IsCancellationRequested)
            {
                now = clock.GetUtcNow();
                if (await db.Webhooks.Where(w => w.Id == webhookId && w.LockId == lockId).ExecuteUpdateAsync(s => s.SetProperty(w => w.LockedUntil, now + Lease), ct) == 0)
                {
                    break; // this pass stalled and another Worker took over
                }

                // Read again for each message: it may have been changed or switched off meanwhile.
                var webhook = await db.Webhooks.AsNoTracking().SingleAsync(w => w.Id == webhookId, ct);
                if (!webhook.IsActive || webhook.PausedUntil > now)
                {
                    break;
                }

                var delivery = await db.WebhookDeliveries
                    .Where(d => d.WebhookId == webhookId && d.State == WebhookDeliveryState.Pending && d.NextAttemptAt <= now && d.ExpiresAt > now)
                    .OrderBy(d => d.NextAttemptAt).ThenBy(d => d.CreatedAt).ThenBy(d => d.Id).FirstOrDefaultAsync(ct);
                if (delivery is null)
                {
                    break;
                }

                await AttemptAsync(webhook, delivery, ct);
                sent++;
            }
        }
        finally
        {
            await db.Webhooks.Where(w => w.Id == webhookId && w.LockId == lockId)
                .ExecuteUpdateAsync(s => s.SetProperty(w => w.LockId, (Guid?)null).SetProperty(w => w.LockedUntil, (DateTimeOffset?)null), CancellationToken.None);
        }

        return sent;
    }

    private async Task AttemptAsync(Webhook webhook, WebhookDelivery delivery, CancellationToken ct)
    {
        var result = await TrySendAsync(webhook, delivery, ct);
        var now = clock.GetUtcNow();

        // The message has left (or not) by now: its outcome is recorded even while the Worker is stopping.
        if (result.Ok)
        {
            delivery.Delivered(result.HttpStatus!.Value, result.DurationMs, now);
            await db.SaveChangesAsync(CancellationToken.None);
            await db.Webhooks.Where(w => w.Id == webhook.Id).ExecuteUpdateAsync(s => s
                .SetProperty(w => w.FailuresInRow, 0).SetProperty(w => w.LastCode, (string?)null).SetProperty(w => w.LastDeliveredAt, now)
                .SetProperty(w => w.PausedUntil, (DateTimeOffset?)null), CancellationToken.None);
            return;
        }

        delivery.Failed(result.Code!, result.HttpStatus, result.DurationMs, now);
        LogAttemptFailed(logger, webhook.Key, delivery.Id, delivery.Attempts, result.Code!);
        if (delivery.State == WebhookDeliveryState.GivenUp)
        {
            AuditGivenUp(webhook, delivery, now);
        }

        await db.SaveChangesAsync(CancellationToken.None);
        var pausedUntil = webhook.FailuresInRow + 1 >= SlowAfterFailures ? now + SlowPause : (DateTimeOffset?)null;
        await db.Webhooks.Where(w => w.Id == webhook.Id).ExecuteUpdateAsync(s => s
            .SetProperty(w => w.FailuresInRow, w => w.FailuresInRow + 1).SetProperty(w => w.LastCode, result.Code).SetProperty(w => w.PausedUntil, pausedUntil), CancellationToken.None);
    }

    /// <summary>The checks in the order of Deliver via API: connection, hosts, the sending switch, and only then the secrets.</summary>
    private async Task<WebhookSendResult> TrySendAsync(Webhook webhook, WebhookDelivery delivery, CancellationToken ct)
    {
        var (connection, problem) = await ApiConnectionResolver.FindAsync(db, options, webhook.Connection, ct);
        if (connection is null)
        {
            return new WebhookSendResult(problem, null, 0);
        }

        if (!connection.AllowSending)
        {
            return new WebhookSendResult("api.sending_not_allowed", null, 0);
        }

        var now = clock.GetUtcNow();
        var timestamp = now.ToUnixTimeSeconds();
        var id = delivery.Id.ToString("N");
        if (Signature(webhook, id, timestamp, delivery.Body, now) is not { } signature)
        {
            return new WebhookSendResult("webhook.secret_unreadable", null, 0);
        }

        var (settings, secretProblem) = ApiConnectionResolver.Settings(connection, secrets, Timeout);
        if (settings is null)
        {
            return new WebhookSendResult(secretProblem, null, 0);
        }

        try
        {
            return await sender.SendAsync(settings, new WebhookRequest(webhook.Path, id, timestamp, signature, delivery.Body, Timeout), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new WebhookSendResult("webhook.send_failed", null, 0); // a sender should not throw; say nothing about why
        }
    }

    private string? Signature(Webhook webhook, string id, long timestamp, string body, DateTimeOffset now)
    {
        var context = WebhookContexts.For(webhook.Key);
        if (secrets.Unprotect(webhook.SecretProtected, context) is not { Length: > 0 } current)
        {
            return null;
        }

        var signature = WebhookSignature.Sign(current, id, timestamp, body);
        return webhook.PreviousSecretProtected is { } old && webhook.PreviousSecretUntil > now && secrets.Unprotect(old, context) is { Length: > 0 } previous
            ? signature + " " + WebhookSignature.Sign(previous, id, timestamp, body)
            : signature;
    }

    /// <summary>Gives up messages past their 72 hours, those of webhooks that are switched off too.</summary>
    public async Task<int> ExpireAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var expired = await db.WebhookDeliveries.Where(d => d.State == WebhookDeliveryState.Pending && d.ExpiresAt <= now)
            .OrderBy(d => d.ExpiresAt).Take(ExpireBatch).ToListAsync(ct);
        if (expired.Count == 0)
        {
            return 0;
        }

        var ids = expired.Select(d => d.WebhookId).Distinct().ToList();
        var webhooks = await db.Webhooks.AsNoTracking().Where(w => ids.Contains(w.Id)).ToDictionaryAsync(w => w.Id, ct);
        foreach (var delivery in expired)
        {
            delivery.Expire(now);
            AuditGivenUp(webhooks[delivery.WebhookId], delivery, now);
        }

        await db.SaveChangesAsync(ct);
        return expired.Count;
    }

    /// <summary>Removes messages finished more than <see cref="Retention"/> ago.</summary>
    public Task<int> CleanUpAsync(CancellationToken ct)
    {
        var before = clock.GetUtcNow() - Retention;
        return db.WebhookDeliveries.Where(d => d.State != WebhookDeliveryState.Pending && d.CompletedAt < before).ExecuteDeleteAsync(ct);
    }

    private void AuditGivenUp(Webhook webhook, WebhookDelivery delivery, DateTimeOffset now) =>
        db.AuditEntries.Add(AuditEntry.Record(
            WebhookService.Actions.DeliveryGivenUp, WebhookService.EntityType, webhook.Key, ActorId, ActorName, now,
            JsonSerializer.Serialize(new { deliveryId = delivery.Id, @event = delivery.Event, executionId = delivery.ExecutionId, attempts = delivery.Attempts, code = delivery.Code, httpStatus = delivery.HttpStatus }),
            null));

    [LoggerMessage(Level = LogLevel.Warning, Message = "Webhook {Key}: message {DeliveryId}, attempt {Attempt} failed ({Code})")]
    private static partial void LogAttemptFailed(ILogger logger, string key, Guid deliveryId, int attempt, string code);
}
