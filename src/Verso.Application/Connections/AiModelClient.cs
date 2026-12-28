using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Executions;
using Verso.Application.Mail;
using Verso.Domain.Audit;
using Verso.Domain.Connections;

namespace Verso.Application.Connections;

/// <summary>What a model is asked for, so the connection's permissions can be checked and a cloud request audited (ADR 0087).</summary>
/// <param name="EntityType">With <paramref name="EntityId"/>: what the audit entry belongs to (the run, the question, the request for suggestions, the test).</param>
public sealed record AiUse(string Feature, string EntityType, string EntityId, Guid? WorkflowId = null, string? NodeId = null, int Iteration = 0)
{
    public const string ExtractFields = "extract-fields";
    public const string ClassifyDocument = "classify-document";
    public const string DraftText = "draft-text";
    public const string SuggestMappings = "suggest-mappings";
    public const string Assistant = "assistant";
    public const string TestConnection = "test-connection";
}

/// <summary>
/// The one way every AI feature reaches a model (ADR 0087; Worker only): finds the connection (an AI connection, else an API connection of the older setup),
/// checks what it allows before the secret is decrypted, gives the request the form the provider needs, audits a request that leaves the bank before it is
/// sent, posts it and reads the answer. Failures are codes, never exceptions (except cancellation and a database that can't take the audit entry: then
/// nothing is sent). Nothing here logs the request, the answer or the secret.
/// </summary>
/// <param name="direct">Test connection always uses the guarded sender, also when Development sends everything else to a local model.</param>
public sealed class AiModelClient(
    IVersoDbContext db, ISecretProtector secrets, IAiChatSender sender, ApiConnectionOptions apiOptions, AiConnectionOptions options, TimeProvider clock,
    AiExtractDevModel? devModel = null, IGuardedAiChatSender? direct = null)
{
    public const string SentAction = "AiCloudRequestSent";
    public const string AnsweredAction = "AiCloudRequestAnswered";
    public const int MaxSchemaProperties = 100;

    private sealed record Target(ApiConnectionSettings Settings, string? Provider, string Kind, string Location);

    public async Task<AiExtractResult> AskAsync(string connectionKey, string model, string body, AiUse? use, int maxResponseBytes, TimeSpan timeout, CancellationToken ct)
    {
        var request = JsonNode.Parse(body)!.AsObject();
        var testing = use?.Feature == AiUse.TestConnection;
        var (target, problem) = await FindAsync(connectionKey, model, request, use, testing, timeout, ct);
        if (target is null)
        {
            return AiExtractResult.Failure(problem!, retryable: false);
        }

        var characters = AiRequestForm.Characters(request);
        AiRequestForm.Apply(request, target.Provider, target.Kind);
        var cloud = target.Provider is not null && AiProviders.IsCloud(target.Provider);
        if (cloud)
        {
            // Before the request: data must not leave the bank without a record of it.
            Audit(SentAction, use, new { feature = use?.Feature, nodeId = use?.NodeId, iteration = use?.Iteration, connection = connectionKey, provider = target.Provider, model, processingLocation = target.Location, characters });
            await db.SaveChangesAsync(ct);
        }

        var result = await PostAsync(testing ? direct ?? sender : sender, target.Settings, request.ToJsonString(), maxResponseBytes, timeout, ct) with { Provider = target.Provider };
        if (cloud)
        {
            Audit(AnsweredAction, use, new { feature = use?.Feature, nodeId = use?.NodeId, iteration = use?.Iteration, connection = connectionKey, model, code = result.Code ?? "ok", durationMs = result.DurationMs, promptTokens = result.PromptTokens, answerTokens = result.AnswerTokens });
            await db.SaveChangesAsync(CancellationToken.None);
        }

        return result;
    }

    private static async Task<AiExtractResult> PostAsync(IAiChatSender via, ApiConnectionSettings settings, string body, int maxResponseBytes, TimeSpan timeout, CancellationToken ct)
    {
        ApiFetchResult answered;
        try
        {
            answered = await via.PostAsync(settings, ExtractFieldsStep.ChatPath, body, maxResponseBytes, timeout, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return AiExtractResult.Failure("api.timeout", retryable: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return AiExtractResult.Failure("api.unreachable", retryable: true); // a sender should not throw; if it does, say nothing about why
        }

        if (!answered.Ok)
        {
            return AiExtractResult.Failure(answered.Code!, answered.Retryable, answered.DurationMs);
        }

        return answered.HttpStatus == 404
            ? AiExtractResult.Failure("ai.endpoint_not_found", retryable: false, answered.DurationMs)
            : AiExtractService.Interpret(answered.Body, answered.DurationMs);
    }

    private async Task<(Target? Target, string? Code)> FindAsync(string key, string model, JsonObject request, AiUse? use, bool testing, TimeSpan timeout, CancellationToken ct)
    {
        if (devModel is not null && !testing)
        {
            // Development only: the developer's local model server, no authentication, no stored connection or secret involved.
            return (new Target(new ApiConnectionSettings(devModel.BaseUrl.ToString(), "", ApiAuthTypes.None, "", "", "", "", timeout), null, AiProviders.Standard, ""), null);
        }

        if (await db.AiConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Key == key, ct) is { } connection)
        {
            return FromAiConnection(connection, model, request, use, testing, timeout);
        }

        // The older setup: an ordinary API connection. Only a server inside the bank, like a self-hosted AI connection.
        var (api, problem) = await ApiConnectionResolver.FindAsync(db, apiOptions, key, ct);
        if (api is null)
        {
            return (null, problem);
        }

        if (AiProviders.IsAzureHost(ApiUrls.HostOf(api.BaseUrl)))
        {
            return (null, "ai.address_not_internal");
        }

        var (settings, secretProblem) = ApiConnectionResolver.Settings(api, secrets, timeout);
        return settings is null ? (null, secretProblem) : (new Target(settings with { OnlyNetworks = options.InternalNetworks }, null, AiProviders.Standard, ""), null);
    }

    private (Target? Target, string? Code) FromAiConnection(AiConnection c, string model, JsonObject request, AiUse? use, bool testing, TimeSpan timeout)
    {
        if (!c.IsActive)
        {
            return (null, "api.connection_unavailable");
        }

        if (!AiProviders.All.Contains(c.Provider) || !AiProviders.IsValidAddress(c.Provider, c.Address))
        {
            return (null, "api.bad_request"); // a stored address the save rules would refuse is never used
        }

        var cloud = AiProviders.IsCloud(c.Provider);
        if (cloud && !options.CloudEnabled)
        {
            return (null, "ai.cloud_disabled");
        }

        if (!testing && !Allows(c, use, cloud))
        {
            return (null, "ai.use_not_allowed");
        }

        if (AiProviders.ReadModels(c.Models).FirstOrDefault(m => m.Name == model) is not { } approved)
        {
            return (null, "ai.model_not_allowed");
        }

        if (cloud && AiRequestForm.SchemaProperties(request) > MaxSchemaProperties)
        {
            return (null, "ai.schema_too_large");
        }

        var secret = "";
        if (c.SecretProtected is not null)
        {
            secret = secrets.Unprotect(c.SecretProtected, AiConnectionContexts.For(c.Key)) ?? "";
        }

        if (secret.Length == 0 && c.AuthType != AiProviders.None)
        {
            return (null, "api.secret_unreadable");
        }

        var (type, name, tokenUrl, scope) = AiProviders.Auth(c.AuthType, c.TenantId, c.ClientId);
        var settings = new ApiConnectionSettings(AiProviders.BaseUrl(c.Provider, c.Address), "", type, name, secret, tokenUrl, scope, timeout) { OnlyNetworks = cloud ? null : options.InternalNetworks };
        return (new Target(settings, c.Provider, approved.Kind, c.ProcessingLocation), null);
    }

    private static bool Allows(AiConnection c, AiUse? use, bool cloud) => use?.Feature switch
    {
        AiUse.SuggestMappings => c.AllowMappings,
        AiUse.Assistant => c.AllowAssistant,
        AiUse.ExtractFields or AiUse.ClassifyDocument or AiUse.DraftText =>
            (c.AllWorkflows && !cloud) || (!c.AllWorkflows && use.WorkflowId is { } id && AiProviders.ReadWorkflowIds(c.WorkflowIds).Contains(id)),
        _ => false,
    };

    private void Audit(string action, AiUse? use, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(
            action, use?.EntityType ?? "AiConnection", use?.EntityId ?? "", ExecutionEngine.ActorId, ExecutionEngine.ActorName, clock.GetUtcNow(),
            JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));
}

/// <summary>Gives a chat request the form a provider and kind of model need (ADR 0087, section 5). The prompts and the schema's fields never change.</summary>
public static class AiRequestForm
{
    /// <summary>Added to a reasoning model's answer limit, which also covers its hidden reasoning. A starting point, not yet checked against a real model.</summary>
    public const int ReasoningAllowance = 8000;

    public static void Apply(JsonObject request, string? provider, string kind)
    {
        ArgumentNullException.ThrowIfNull(request);
        var cloud = provider is not null && AiProviders.IsCloud(provider);
        var reasoning = kind == AiProviders.Reasoning;
        if (!cloud && !reasoning)
        {
            return;
        }

        if (request["max_tokens"] is { } limit)
        {
            request["max_completion_tokens"] = limit.GetValue<int>() + (reasoning ? ReasoningAllowance : 0);
            request.Remove("max_tokens");
        }

        if (reasoning)
        {
            request.Remove("temperature");
        }

        if (cloud)
        {
            request["store"] = false;
        }

        if (Schema(request) is { } schema)
        {
            RemoveMaxItems(schema);
        }
    }

    /// <summary>How many properties the answer's schema has, in all its objects together.</summary>
    public static int SchemaProperties(JsonObject request) => Schema(request) is { } schema ? Count(schema) : 0;

    /// <summary>The characters of all messages together.</summary>
    public static int Characters(JsonObject request) =>
        request?["messages"] is JsonArray messages ? messages.Sum(m => m?["content"] is JsonValue v && v.TryGetValue<string>(out var text) ? text.Length : 0) : 0;

    private static JsonObject? Schema(JsonObject request) => request?["response_format"]?["json_schema"]?["schema"] as JsonObject;

    private static int Count(JsonObject schema) => ((schema["properties"] as JsonObject)?.Count ?? 0) + Children(schema).Sum(Count);

    private static void RemoveMaxItems(JsonObject schema)
    {
        schema.Remove("maxItems"); // the keyword only: a field an author named maxItems is a key of "properties"
        foreach (var child in Children(schema))
        {
            RemoveMaxItems(child);
        }
    }

    private static IEnumerable<JsonObject> Children(JsonObject schema)
    {
        foreach (var property in schema["properties"] as JsonObject ?? [])
        {
            if (property.Value is JsonObject child)
            {
                yield return child;
            }
        }

        if (schema["items"] is JsonObject items)
        {
            yield return items;
        }
    }
}
