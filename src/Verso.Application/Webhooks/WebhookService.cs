using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Connections;
using Verso.Application.Mail;
using Verso.Application.Templates;
using Verso.Domain;
using Verso.Domain.Audit;
using Verso.Domain.Connections;

namespace Verso.Application.Webhooks;

// Event webhooks (ADR 0083, docs/api.md#webhooks): administrators choose which events of which workflows are posted to another system.

public sealed record WebhookWorkflowDto(Guid Id, string Key, string Name);

/// <param name="AllWorkflows">True: every workflow, also ones created later. False: only <paramref name="Workflows"/>.</param>
/// <param name="PreviousSecretUntil">Until then messages are also signed with the replaced secret; null when there is none.</param>
/// <param name="FailuresInRow">Failed attempts since the last delivered message.</param>
/// <param name="Problem">Why the last attempt failed, in Verso's words; null after a delivery.</param>
/// <param name="Pending">Messages waiting to be sent or tried again.</param>
/// <param name="GivenUp">Messages given up in the last 30 days.</param>
public sealed record WebhookDto(
    string Key, string Name, string Connection, string Path, IReadOnlyList<string> Events, bool AllWorkflows, IReadOnlyList<WebhookWorkflowDto> Workflows, bool IsActive,
    DateTimeOffset? PreviousSecretUntil, DateTimeOffset? LastDeliveredAt, int FailuresInRow, string? Problem, int Pending, int GivenUp, DateTimeOffset UpdatedAt, string UpdatedBy);

/// <param name="Key">Only used when creating: a key never changes.</param>
/// <param name="WorkflowIds">Null means every workflow; otherwise 1 to 50 workflows.</param>
public sealed record SaveWebhookRequest(string? Key, string? Name, string? Connection, string? Path, IReadOnlyList<string>? Events, IReadOnlyList<Guid>? WorkflowIds);

/// <param name="Secret">The signing secret (<c>whsec_…</c>). Shown in this answer only; it can't be read again.</param>
public sealed record WebhookSecretDto(WebhookDto Webhook, string Secret);

/// <param name="State"><c>Pending</c>, <c>Delivered</c> or <c>GivenUp</c>.</param>
/// <param name="Problem">Why the last attempt failed, in Verso's words.</param>
public sealed record WebhookDeliveryDto(
    Guid Id, string Event, Guid? ExecutionId, string WorkflowKey, string State, int Attempts, DateTimeOffset CreatedAt, DateTimeOffset? NextAttemptAt, DateTimeOffset? CompletedAt,
    int? HttpStatus, string? Code, string? Problem, long? DurationMs);

public static class WebhookContexts
{
    public static string For(string key) => $"webhook:{key}";
}

/// <summary>The API's side of webhooks: administrators keep them, see their messages and ask for a test. The API never calls a receiver.</summary>
public sealed partial class WebhookService(IVersoDbContext db, ICurrentUser user, ISecretProtector secrets, TimeProvider clock)
{
    public const string EntityType = "Webhook";
    public const int MaxActive = 20;
    public const int MaxWorkflows = 50;

    public static class Actions
    {
        public const string Created = "WebhookCreated";
        public const string Changed = "WebhookChanged";
        public const string SecretReplaced = "WebhookSecretReplaced";
        public const string PreviousSecretEnded = "WebhookPreviousSecretEnded";
        public const string Activated = "WebhookActivated";
        public const string Deactivated = "WebhookDeactivated";
        public const string TestRequested = "WebhookTestRequested";
        public const string DeliveryResent = "WebhookDeliveryResent";
        public const string DeliveryGivenUp = "WebhookDeliveryGivenUp";
    }

    public async Task<IReadOnlyList<WebhookDto>> ListAsync(CancellationToken ct) =>
        await ToDtosAsync(await db.Webhooks.AsNoTracking().OrderBy(w => w.Name).ThenBy(w => w.Key).ToListAsync(ct), ct);

    public async Task<Result<WebhookSecretDto>> CreateAsync(SaveWebhookRequest request, CancellationToken ct)
    {
        var (content, errors) = await ReadAsync(request, ct);
        var key = request.Key?.Trim() ?? "";
        if (!KeyRegex().IsMatch(key))
        {
            errors["key"] = ["Use lower-case letters, digits and -, starting with a letter (at most 48 characters)."];
        }

        if (errors.Count > 0)
        {
            return AppError.Validation(errors);
        }

        if (!secrets.IsConfigured)
        {
            return NoMasterKey();
        }

        if (await db.Webhooks.AnyAsync(w => w.Key == key, ct))
        {
            return KeyTaken(key);
        }

        if (await TooManyAsync(ct))
        {
            return TooMany();
        }

        var now = clock.GetUtcNow();
        var secret = WebhookSignature.NewSecret();
        var webhook = Webhook.Create(key, content!, secrets.Protect(secret, WebhookContexts.For(key)), user.Id, now);
        db.Webhooks.Add(webhook);
        Audit(Actions.Created, key, now, new { to = Details(content!) });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            if (await db.Webhooks.AnyAsync(w => w.Key == key, CancellationToken.None))
            {
                return KeyTaken(key);
            }

            throw;
        }

        return new WebhookSecretDto(await ToDtoAsync(webhook, ct), secret);
    }

    public async Task<Result<WebhookDto>> UpdateAsync(string key, SaveWebhookRequest request, CancellationToken ct)
    {
        if (await FindAsync(key, ct) is not { } webhook)
        {
            return NotFound(key);
        }

        var (content, errors) = await ReadAsync(request, ct);
        if (errors.Count > 0)
        {
            return AppError.Validation(errors);
        }

        var before = webhook.Content;
        if (before != content)
        {
            var now = clock.GetUtcNow();
            webhook.Update(content!, user.Id, now);
            Audit(Actions.Changed, webhook.Key, now, new { from = Details(before), to = Details(content!) });
            await db.SaveChangesAsync(ct);
        }

        return await ToDtoAsync(webhook, ct);
    }

    /// <summary>Switched off, no new messages are recorded; those waiting go out if it is switched on again within their 72 hours.</summary>
    public async Task<Result<WebhookDto>> SetActiveAsync(string key, bool active, CancellationToken ct)
    {
        if (await FindAsync(key, ct) is not { } webhook)
        {
            return NotFound(key);
        }

        if (active && !webhook.IsActive && await TooManyAsync(ct))
        {
            return TooMany();
        }

        var now = clock.GetUtcNow();
        if (webhook.SetActive(active, user.Id, now))
        {
            Audit(active ? Actions.Activated : Actions.Deactivated, webhook.Key, now, new { });
            await db.SaveChangesAsync(ct);
        }

        return await ToDtoAsync(webhook, ct);
    }

    /// <summary>Makes a new signing secret. The old one signs too for 24 hours, so the receiver can change over.</summary>
    public async Task<Result<WebhookSecretDto>> ReplaceSecretAsync(string key, CancellationToken ct)
    {
        if (await FindAsync(key, ct) is not { } webhook)
        {
            return NotFound(key);
        }

        if (!secrets.IsConfigured)
        {
            return NoMasterKey();
        }

        var now = clock.GetUtcNow();
        var secret = WebhookSignature.NewSecret();
        webhook.ReplaceSecret(secrets.Protect(secret, WebhookContexts.For(webhook.Key)), user.Id, now);
        Audit(Actions.SecretReplaced, webhook.Key, now, new { previousUntil = webhook.PreviousSecretUntil });
        await db.SaveChangesAsync(ct);
        return new WebhookSecretDto(await ToDtoAsync(webhook, ct), secret);
    }

    public async Task<Result<WebhookDto>> EndPreviousSecretAsync(string key, CancellationToken ct)
    {
        if (await FindAsync(key, ct) is not { } webhook)
        {
            return NotFound(key);
        }

        var now = clock.GetUtcNow();
        if (webhook.EndPreviousSecret(user.Id, now))
        {
            Audit(Actions.PreviousSecretEnded, webhook.Key, now, new { });
        }

        await db.SaveChangesAsync(ct);
        return await ToDtoAsync(webhook, ct);
    }

    /// <summary>Queues a <c>webhook.test</c> message with made-up values; the Worker tries it once.</summary>
    public async Task<Result<WebhookDeliveryDto>> TestAsync(string key, CancellationToken ct)
    {
        if (await FindAsync(key, ct) is not { } webhook)
        {
            return NotFound(key);
        }

        if (!webhook.IsActive)
        {
            return Inactive();
        }

        var now = clock.GetUtcNow();
        var delivery = WebhookDelivery.Create(webhook.Id, WebhookDelivery.TestEvent, null, "", WebhookOutbox.TestBody(webhook.Key, now), now);
        db.WebhookDeliveries.Add(delivery);
        Audit(Actions.TestRequested, webhook.Key, now, new { deliveryId = delivery.Id });
        await db.SaveChangesAsync(ct);
        return ToDto(delivery);
    }

    /// <summary>The webhook's messages, newest first (finished ones are kept 30 days).</summary>
    public async Task<Result<PageResult<WebhookDeliveryDto>>> DeliveriesAsync(string key, int page, int pageSize, CancellationToken ct)
    {
        if (await FindAsync(key, ct) is not { } webhook)
        {
            return NotFound(key);
        }

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var query = db.WebhookDeliveries.AsNoTracking().Where(d => d.WebhookId == webhook.Id);
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Id).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new PageResult<WebhookDeliveryDto>([.. rows.Select(ToDto)], page, pageSize, total);
    }

    /// <summary>Sends a delivered or given-up message again: the same id and body, so the receiver can tell it is a repeat.</summary>
    public async Task<Result<WebhookDeliveryDto>> ResendAsync(string key, Guid deliveryId, CancellationToken ct)
    {
        if (await FindAsync(key, ct) is not { } webhook)
        {
            return NotFound(key);
        }

        if (await db.WebhookDeliveries.SingleOrDefaultAsync(d => d.Id == deliveryId && d.WebhookId == webhook.Id, ct) is not { } delivery)
        {
            return AppError.NotFound("webhook.delivery_not_found", "This message was not found. Finished messages are kept 30 days.");
        }

        if (!webhook.IsActive)
        {
            return Inactive();
        }

        var now = clock.GetUtcNow();
        try
        {
            delivery.Resend(now);
            Audit(Actions.DeliveryResent, webhook.Key, now, new { deliveryId, @event = delivery.Event, executionId = delivery.ExecutionId });
            await db.SaveChangesAsync(ct);
        }
        catch (DomainRuleException ex)
        {
            return AppError.Conflict(ex.Code, ex.Message);
        }
        catch (DbUpdateConcurrencyException)
        {
            return AppError.Conflict("webhook.delivery_pending", "This message was sent again at the same moment.");
        }

        return ToDto(delivery);
    }

    private async Task<(WebhookContent? Content, Dictionary<string, string[]> Errors)> ReadAsync(SaveWebhookRequest request, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var name = request.Name?.Trim() ?? "";
        if (name.Length is 0 or > 100 || name.Any(char.IsControl))
        {
            errors["name"] = ["Enter a name (at most 100 characters)."];
        }

        var connectionKey = request.Connection?.Trim() ?? "";
        var connection = connectionKey.Length == 0 ? null : await db.ApiConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Key == connectionKey, ct);
        if (connection is null || !connection.IsActive)
        {
            errors["connection"] = ["Choose an active API connection."];
        }
        else if (!connection.AllowSending)
        {
            errors["connection"] = ["This connection doesn't allow sending. Switch on \"Allow workflows to send\" in Connections first."];
        }

        var path = request.Path?.Trim() ?? "";
        if (!ApiFetchService.IsValidPath(path) || path.Contains('{', StringComparison.Ordinal) || path.Contains('}', StringComparison.Ordinal))
        {
            errors["path"] = ["Enter a path starting with /, at most 500 characters, without ?, #, { }, spaces or a \"..\" part."];
        }

        var events = (request.Events ?? []).Distinct().Order(StringComparer.Ordinal).ToList();
        if (events.Count == 0 || events.Any(e => !WebhookEvents.All.Contains(e)))
        {
            errors["events"] = [$"Choose at least one of: {string.Join(", ", WebhookEvents.All)}."];
        }

        var workflowIds = request.WorkflowIds?.Distinct().Order().ToList();
        if (workflowIds is { Count: 0 or > MaxWorkflows })
        {
            errors["workflowIds"] = [$"Choose 1 to {MaxWorkflows} workflows, or all workflows."];
        }
        else if (workflowIds is not null && await db.Workflows.CountAsync(w => workflowIds.Contains(w.Id), ct) != workflowIds.Count)
        {
            errors["workflowIds"] = ["One of the workflows no longer exists. Choose again."];
        }

        return errors.Count > 0
            ? (null, errors)
            : (new WebhookContent(name, connection!.Key, path, string.Join(',', events), string.Join(',', (workflowIds ?? []).Select(id => id.ToString("D")))), errors);
    }

    private static object Details(WebhookContent c) => new { name = c.Name, connection = c.Connection, path = c.Path, events = Split(c.Events), workflowIds = Split(c.WorkflowIds) };

    private static string[] Split(string list) => list.Split(',', StringSplitOptions.RemoveEmptyEntries);

    private async Task<WebhookDto> ToDtoAsync(Webhook webhook, CancellationToken ct) => (await ToDtosAsync([webhook], ct))[0];

    private async Task<IReadOnlyList<WebhookDto>> ToDtosAsync(IReadOnlyList<Webhook> webhooks, CancellationToken ct)
    {
        var ids = webhooks.Select(w => w.Id).ToList();
        var workflowIds = webhooks.SelectMany(w => Split(w.WorkflowIds)).Select(Guid.Parse).Distinct().ToList();
        var workflows = workflowIds.Count == 0
            ? []
            : await db.Workflows.AsNoTracking().Where(w => workflowIds.Contains(w.Id)).Select(w => new WebhookWorkflowDto(w.Id, w.Key, w.Name)).ToListAsync(ct);
        var counts = await db.WebhookDeliveries.AsNoTracking().Where(d => ids.Contains(d.WebhookId) && d.State != WebhookDeliveryState.Delivered)
            .GroupBy(d => new { d.WebhookId, d.State }).Select(g => new { g.Key.WebhookId, g.Key.State, Count = g.Count() }).ToListAsync(ct);
        int Count(Guid id, WebhookDeliveryState state) => counts.SingleOrDefault(c => c.WebhookId == id && c.State == state)?.Count ?? 0;

        var now = clock.GetUtcNow();
        return
        [
            .. webhooks.Select(w => new WebhookDto(
                w.Key, w.Name, w.Connection, w.Path, Split(w.Events), w.WorkflowIds.Length == 0,
                [.. workflows.Where(f => w.WorkflowIds.Contains(f.Id.ToString("D"), StringComparison.Ordinal)).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)],
                w.IsActive, w.PreviousSecretUntil > now ? w.PreviousSecretUntil : null, w.LastDeliveredAt, w.FailuresInRow, w.LastCode is { } code ? WebhookFailures.For(code) : null,
                Count(w.Id, WebhookDeliveryState.Pending), Count(w.Id, WebhookDeliveryState.GivenUp), w.UpdatedAt, w.UpdatedBy)),
        ];
    }

    private static WebhookDeliveryDto ToDto(WebhookDelivery d) => new(
        d.Id, d.Event, d.ExecutionId, d.WorkflowKey, d.State.ToString(), d.Attempts, d.CreatedAt, d.State == WebhookDeliveryState.Pending ? d.NextAttemptAt : null, d.CompletedAt,
        d.HttpStatus, d.Code, d.Code is { } code ? WebhookFailures.For(code) : null, d.DurationMs);

    private Task<Webhook?> FindAsync(string key, CancellationToken ct) => db.Webhooks.SingleOrDefaultAsync(w => w.Key == key, ct);

    private async Task<bool> TooManyAsync(CancellationToken ct) => await db.Webhooks.CountAsync(w => w.IsActive, ct) >= MaxActive;

    private void Audit(string action, string key, DateTimeOffset now, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(action, EntityType, key, user.Id, user.Name, now, JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));

    private static AppError NotFound(string key) => AppError.NotFound("webhook.not_found", $"Webhook '{key}' was not found.");

    private static AppError KeyTaken(string key) => AppError.Conflict("webhook.key_taken", $"A webhook with the key '{key}' already exists.");

    private static AppError TooMany() => AppError.Conflict("webhook.too_many", $"At most {MaxActive} webhooks can be active. Switch one off first.");

    private static AppError Inactive() => AppError.Conflict("webhook.inactive", "This webhook is switched off. Switch it on first.");

    private static AppError NoMasterKey() =>
        AppError.Conflict("webhook.no_master_key", "A signing secret can't be stored yet: the administrator must set Secrets:MasterKey for the API and the Worker (see the runbook).");

    [GeneratedRegex("^[a-z][a-z0-9-]{0,47}$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyRegex();
}
