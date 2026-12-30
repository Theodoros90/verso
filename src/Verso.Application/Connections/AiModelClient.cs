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
    public const string RunPrompt = "run-prompt";
    public const string CheckData = "check-data";
    public const string RedactData = "redact-data";
    public const string SuggestMappings = "suggest-mappings";
    public const string Assistant = "assistant";
    public const string WriteTemplateText = "write-template-text";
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
    /// <summary>Azure OpenAI's limit on the properties of an answer schema.</summary>
    public const int MaxSchemaProperties = 100;
    /// <summary>The values that may be empty most Claude and Bedrock models take in an answer schema (ADR 0088, section 5).</summary>
    public const int MaxEmptyValues = 16;

    /// <param name="Address">The location part of the request's path or body, and <paramref name="Project"/> Google's project; <paramref name="Template"/> and <paramref name="AnswerPath"/>: a custom REST endpoint's own form.</param>
    private sealed record Target(ApiConnectionSettings Settings, string? Provider, string Kind, string Location, string Address = "", string Project = "", string Template = "", string AnswerPath = "");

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
        var (pictures, pictureBytes) = AiRequestForm.Pictures(request);
        AiRequestForm.Apply(request, target.Provider, target.Kind);
        var cloud = target.Provider is not null && AiProviders.IsCloud(target.Provider);
        if (cloud)
        {
            // Before the request: data must not leave the bank without a record of it.
            Audit(SentAction, use, new { feature = use?.Feature, nodeId = use?.NodeId, iteration = use?.Iteration, connection = connectionKey, provider = target.Provider, model, processingLocation = target.Location, characters, pictures, pictureBytes });
            await db.SaveChangesAsync(ct);
        }

        var (path, sent) = AiFormats.Request(target.Provider, target.Address, target.Project, model, request, target.Template);
        var result = await PostAsync(testing ? direct ?? sender : sender, target, path, sent, maxResponseBytes, timeout, ct) with { Provider = target.Provider };
        if (cloud)
        {
            Audit(AnsweredAction, use, new { feature = use?.Feature, nodeId = use?.NodeId, iteration = use?.Iteration, connection = connectionKey, model, code = result.Code ?? "ok", durationMs = result.DurationMs, promptTokens = result.PromptTokens, answerTokens = result.AnswerTokens });
            await db.SaveChangesAsync(CancellationToken.None);
        }

        return result;
    }

    private static async Task<AiExtractResult> PostAsync(IAiChatSender via, Target target, string path, string body, int maxResponseBytes, TimeSpan timeout, CancellationToken ct)
    {
        ApiFetchResult answered;
        try
        {
            answered = await via.PostAsync(target.Settings, path, body, maxResponseBytes, timeout, ct);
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
            : AiFormats.Interpret(target.Provider, answered.Body, answered.DurationMs, target.AnswerPath);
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

        if (AiProviders.IsCloudHost(ApiUrls.HostOf(api.BaseUrl)))
        {
            return (null, "ai.address_not_internal");
        }

        if (AiRequestForm.Pictures(request).Count > 0)
        {
            return (null, "ai.pictures_not_supported"); // no list of models, so nobody approved one for pictures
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

        if (!AiProviders.All.Contains(c.Provider) || !AiProviders.IsValidAddress(c.Provider, c.Address)
            || (c.Provider == AiProviders.GoogleGemini && !AiProviders.IsGoogleProject(c.TenantId))
            || (c.Provider == AiProviders.CustomRest && (AiRestTemplate.Problem(c.RequestTemplate) is not null || !AiRestTemplate.IsValidPath(c.AnswerPath))))
        {
            return (null, "api.bad_request"); // a stored address or request the save rules would refuse is never used
        }

        var cloud = AiProviders.IsCloud(c.Provider);
        if (cloud && use?.Feature == AiUse.RedactData)
        {
            return (null, "redact.cloud_not_allowed"); // the text isn't masked yet: no permission can allow this (ADR 0094)
        }

        if (cloud && !options.CloudEnabled)
        {
            return (null, "ai.cloud_disabled");
        }

        if (cloud && !options.CloudProviders.Contains(c.Provider))
        {
            return (null, "ai.provider_not_enabled");
        }

        var pictures = AiRequestForm.Pictures(request).Count > 0;
        if (!testing && (!Allows(c, use, cloud) || (pictures && !c.AllowPictures)))
        {
            return (null, "ai.use_not_allowed");
        }

        if (AiProviders.ReadModels(c.Models).FirstOrDefault(m => m.Name == model) is not { } approved || AiProviders.ModelProblem(c.Provider, c.Address, model) is not null)
        {
            return (null, "ai.model_not_allowed");
        }

        if (pictures && (!approved.Pictures || c.Provider == AiProviders.CustomRest))
        {
            return (null, "ai.pictures_not_supported");
        }

        if ((c.Provider == AiProviders.AzureOpenAi && AiRequestForm.SchemaProperties(request) > MaxSchemaProperties)
            || (AiProviders.LimitsEmptyValues(c.Provider) && !approved.LargeForms && AiRequestForm.EmptyValues(request) > MaxEmptyValues))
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

        var settings = AiProviders.Settings(c.Provider, c.Address, c.AuthType, c.TenantId, c.ClientId, secret, timeout) with { OnlyNetworks = cloud ? null : options.InternalNetworks };
        var location = AiProviders.ProcessingLocation(c.Provider, c.Address, model, c.ProcessingLocation);
        return (new Target(settings, c.Provider, approved.Kind, location, c.Address, c.TenantId, c.RequestTemplate, c.AnswerPath), null);
    }

    private static bool Allows(AiConnection c, AiUse? use, bool cloud) => use?.Feature switch
    {
        AiUse.SuggestMappings => c.AllowMappings,
        AiUse.Assistant => c.AllowAssistant,
        AiUse.WriteTemplateText => c.AllowTemplateText, // ADR 0093
        AiUse.ExtractFields or AiUse.ClassifyDocument or AiUse.DraftText => AllowsWorkflow(c, use, cloud),
        AiUse.RunPrompt => c.AllowPrompts && AllowsWorkflow(c, use, cloud), // a prompt can send any field, so the workflow alone is not enough (ADR 0089)
        AiUse.CheckData => c.AllowChecks && AllowsWorkflow(c, use, cloud), // a check usually sends whole records (ADR 0091)
        AiUse.RedactData => !cloud && AllowsWorkflow(c, use, cloud), // ADR 0094
        _ => false,
    };

    private static bool AllowsWorkflow(AiConnection c, AiUse use, bool cloud) =>
        (c.AllWorkflows && !cloud) || (!c.AllWorkflows && use.WorkflowId is { } id && AiProviders.ReadWorkflowIds(c.WorkflowIds).Contains(id));

    private void Audit(string action, AiUse? use, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(
            action, use?.EntityType ?? "AiConnection", use?.EntityId ?? "", ExecutionEngine.ActorId, ExecutionEngine.ActorName, clock.GetUtcNow(),
            JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));
}

/// <summary>Gives a chat request what a provider and kind of model need (ADR 0087, section 5); <see cref="AiFormats"/> then translates it where needed. The prompts and the schema's fields never change.</summary>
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

        if (cloud && AiProviders.UsesChatForm(provider))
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

    /// <summary>How many values of the answer's schema may be empty (a type and <c>null</c>), in all its objects together.</summary>
    public static int EmptyValues(JsonObject request) => Schema(request) is { } schema ? CountEmpty(schema) : 0;

    /// <summary>The characters of all messages together, pictures not counted.</summary>
    public static int Characters(JsonObject request) => request?["messages"] is JsonArray messages ? messages.Sum(m => Read(m).Text.Length) : 0;

    /// <summary>How many pictures the messages hold, and their size (ADR 0090).</summary>
    public static (int Count, long Bytes) Pictures(JsonObject request)
    {
        var all = request?["messages"] is JsonArray messages ? messages.SelectMany(m => Read(m).Pictures).ToList() : [];
        return (all.Count, all.Sum(p => (p.Length / 4 * 3L) - (p.EndsWith("==", StringComparison.Ordinal) ? 2 : p.EndsWith('=') ? 1 : 0)));
    }

    /// <summary>What a data address of a picture starts with; Verso only sends PNG.</summary>
    public const string PicturePrefix = "data:image/png;base64,";

    /// <summary>For a body with pictures: base64's + is written as it is. The default writes six characters for it, which would push five pictures past 20 MB.</summary>
    public static readonly JsonSerializerOptions PictureJson = new(JsonSerializerOptions.Default) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The content of a user message: the pictures first, then the text. Without pictures the text alone, as before ADR 0090.</summary>
    public static JsonNode Content(string text, IReadOnlyList<byte[]>? pictures) => pictures is null or [] ? JsonValue.Create(text) : new JsonArray(
        [.. pictures.Select(p => (JsonNode)new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = PicturePrefix + Convert.ToBase64String(p) } }),
        new JsonObject { ["type"] = "text", ["text"] = text }]);

    /// <summary>The text of a message and its pictures as base64; the reverse of <see cref="Content"/>.</summary>
    internal static (string Text, IReadOnlyList<string> Pictures) Read(JsonNode? message) => message?["content"] switch
    {
        JsonArray parts => (
            string.Concat(parts.Where(p => p?["text"] is not null).Select(p => p!["text"]!.GetValue<string>())),
            [.. parts.Where(p => p?["image_url"] is not null).Select(p => p!["image_url"]!["url"]!.GetValue<string>()[PicturePrefix.Length..])]),
        JsonValue value when value.TryGetValue<string>(out var text) => (text, []),
        _ => ("", []),
    };

    private static JsonObject? Schema(JsonObject request) => request?["response_format"]?["json_schema"]?["schema"] as JsonObject;

    private static int Count(JsonObject schema) => ((schema["properties"] as JsonObject)?.Count ?? 0) + Children(schema).Sum(Count);

    private static int CountEmpty(JsonObject schema) => (schema["type"] is JsonArray ? 1 : 0) + Children(schema).Sum(CountEmpty);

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
