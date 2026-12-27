using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Verso.Domain.Connections;
using Verso.Domain.Executions;

namespace Verso.Application.Webhooks;

/// <summary>The events a webhook can send (ADR 0083). Their names are part of the contract with receivers.</summary>
public static class WebhookEvents
{
    public const string Succeeded = "run.succeeded";
    public const string Rejected = "run.rejected";
    public const string Failed = "run.failed";
    public const string Waiting = "run.waiting";

    public static readonly IReadOnlyList<string> All = [Succeeded, Rejected, Failed, Waiting];

    /// <summary>The webhook event of an execution event, or null for one that is not sent (steps, automatic retries, waits for an event or a signature).</summary>
    public static string? For(string executionEventType) => executionEventType switch
    {
        ExecutionEventTypes.Succeeded => Succeeded,
        ExecutionEventTypes.Rejected => Rejected,
        ExecutionEventTypes.Failed => Failed,
        ExecutionEventTypes.ApprovalRequested => Waiting, // an Approval or a Human review: a person has to act
        _ => null,
    };
}

/// <summary>
/// The signature of the public Standard Webhooks specification: base64 of HMAC-SHA256 over <c>{id}.{timestamp}.{body}</c>, with the bytes behind the
/// secret's <c>whsec_</c> prefix as the key.
/// </summary>
public static class WebhookSignature
{
    public const string SecretPrefix = "whsec_";
    private const int SecretBytes = 32;

    public static string NewSecret() => SecretPrefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(SecretBytes));

    public static string Sign(string secret, string id, long timestamp, string body)
    {
        ArgumentNullException.ThrowIfNull(secret);
        var key = Convert.FromBase64String(secret.StartsWith(SecretPrefix, StringComparison.Ordinal) ? secret[SecretPrefix.Length..] : secret);
        var signed = string.Create(CultureInfo.InvariantCulture, $"{id}.{timestamp}.{body}");
        return "v1," + Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(signed)));
    }
}

/// <summary>
/// Adds one delivery per matching webhook to the save that ends a run or parks it at a person (ADR 0083, point 5). The message holds ids, keys, codes and
/// times only: never run data, a file name, a step's title or a failure message, because those can hold customer data or text an author typed.
/// </summary>
public static class WebhookOutbox
{
    public const int MaxDocuments = 50;

    /// <summary>Only adds rows; the caller saves them together with the run.</summary>
    public static async Task AddAsync(IVersoDbContext db, Execution execution, ExecutionEvent ev, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(execution);
        ArgumentNullException.ThrowIfNull(ev);
        if (execution.IsTest || WebhookEvents.For(ev.Type) is not { } type)
        {
            return;
        }

        var workflowId = execution.WorkflowId.ToString("D");
        var active = await db.Webhooks.AsNoTracking().Where(w => w.IsActive).Select(w => new { w.Id, w.Events, w.WorkflowIds }).ToListAsync(ct);
        var matching = active.Where(w => w.Events.Split(',').Contains(type) && (w.WorkflowIds.Length == 0 || w.WorkflowIds.Split(',').Contains(workflowId))).ToList();
        if (matching.Count == 0)
        {
            return;
        }

        var documents = new JsonArray();
        var documentCount = 0;
        if (type == WebhookEvents.Succeeded)
        {
            var made = db.Documents.AsNoTracking().Where(d => d.ExecutionId == execution.Id);
            documentCount = await made.CountAsync(ct);
            foreach (var d in await made.OrderBy(d => d.CreatedAt).ThenBy(d => d.Id).Take(MaxDocuments).Select(d => new { d.Id, d.ContentType, d.SizeBytes }).ToListAsync(ct))
            {
                documents.Add(new JsonObject { ["id"] = d.Id, ["contentType"] = d.ContentType, ["sizeBytes"] = d.SizeBytes });
            }
        }

        var body = Body(type, execution, ev, documents, documentCount);
        foreach (var webhook in matching)
        {
            db.WebhookDeliveries.Add(WebhookDelivery.Create(webhook.Id, type, execution.Id, execution.WorkflowKey, body, ev.OccurredAt));
        }
    }

    private static string Body(string type, Execution execution, ExecutionEvent ev, JsonArray documents, int documentCount)
    {
        var data = new JsonObject
        {
            ["runId"] = execution.Id,
            ["workflow"] = new JsonObject { ["key"] = execution.WorkflowKey, ["version"] = execution.WorkflowVersionNumber },
            ["status"] = execution.Status.ToString(),
            ["attempt"] = execution.Attempt,
            ["correlationId"] = execution.CorrelationId,
            ["submittedAt"] = Time(execution.SubmittedAt),
        };
        if (execution.CompletedAt is { } completed)
        {
            data["completedAt"] = Time(completed);
        }

        if (execution.FailureCode is { } code)
        {
            data["code"] = code;
        }

        if (ev.NodeId is { } nodeId && execution.Steps.FirstOrDefault(s => s.NodeId == nodeId) is { } step)
        {
            data["step"] = new JsonObject { ["id"] = nodeId, ["type"] = step.NodeType };
        }

        if (type == WebhookEvents.Waiting)
        {
            data["dueAt"] = DueAt(ev);
        }

        if (type == WebhookEvents.Succeeded)
        {
            data["documents"] = documents;
            data["documentCount"] = documentCount;
        }

        return Envelope(type, ev.OccurredAt, data);
    }

    /// <summary>A message with made-up values, for "Send test".</summary>
    public static string TestBody(string webhookKey, DateTimeOffset now) =>
        Envelope(WebhookDelivery.TestEvent, now, new JsonObject { ["webhook"] = webhookKey, ["message"] = "Test message from Verso." });

    private static string Envelope(string type, DateTimeOffset at, JsonObject data) =>
        new JsonObject { ["type"] = type, ["timestamp"] = Time(at), ["data"] = data }.ToJsonString();

    private static string Time(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static JsonNode? DueAt(ExecutionEvent ev)
    {
        if (ev.Data is null)
        {
            return null;
        }

        using var data = JsonDocument.Parse(ev.Data);
        return data.RootElement.TryGetProperty("dueAt", out var due) && due.ValueKind == JsonValueKind.String && due.TryGetDateTimeOffset(out var at) ? Time(at) : null;
    }
}

/// <summary>Verso's own wording for the code of a failed attempt (never the receiver's text).</summary>
public static class WebhookFailures
{
    public static string For(string code) => code switch
    {
        "api.unauthorized" => "The receiver refused the sign-in (HTTP 401 or 403). Check the connection's secret.",
        "api.not_found" => "The receiver doesn't know this address (HTTP 404). Check the connection's address and the webhook's path.",
        "api.rate_limited" => "The receiver is limiting requests (HTTP 429).",
        "api.redirect_not_followed" => "The receiver answered with a redirect, which Verso does not follow.",
        "api.client_error" => "The receiver refused the message (an HTTP 4xx answer).",
        "api.server_error" => "The receiver reported an error on its side (an HTTP 5xx answer).",
        "api.timeout" => "The receiver did not answer within 10 seconds.",
        "api.unreachable" => "The receiver could not be reached. Check the address, the network and the firewall.",
        "api.certificate_untrusted" => "The receiver's certificate is not trusted by the Worker server.",
        "api.blocked_address" => "The address resolves to a loopback or link-local address, which Verso does not connect to.",
        "api.host_not_allowed" => "The administrator has not allowed the Worker to call this host (ApiConnections:AllowedHosts).",
        "api.token_failed" => "The access token could not be requested.",
        "api.secret_unreadable" => "The connection's secret can't be read: the Worker's Secrets:MasterKey is missing or differs from the API's.",
        "webhook.secret_unreadable" => "The signing secret can't be read: the Worker's Secrets:MasterKey is missing or differs from the API's. Set it, or replace the secret.",
        "api.connection_unavailable" => "The API connection no longer exists or is switched off.",
        "api.sending_not_allowed" => "The API connection doesn't allow sending. Switch on \"Allow workflows to send\".",
        WebhookDelivery.ExpiredCode => "It was not sent within 72 hours of its event.",
        _ => "The message could not be sent.",
    };
}
