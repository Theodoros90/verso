using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Executions;
using Verso.Application.Mail;
using Verso.Domain.Audit;
using Verso.Domain.Connections;

namespace Verso.Application.Connections;

/// <summary>
/// AI connection use cases (ADR 0087). Every change is audited: approved models and permissions with their new values, other fields by name, never the
/// secret, which is encrypted before it reaches the database and never returned.
/// </summary>
public sealed class AiConnectionService(IVersoDbContext db, ICurrentUser user, TimeProvider clock, ISecretProtector secrets)
{
    public const string EntityType = "AiConnection";
    private const int MaxSecretLength = 2000;
    private const int MaxKeyFileLength = 10_000;

    public static class Actions
    {
        public const string Created = "AiConnectionCreated";
        public const string Updated = "AiConnectionUpdated";
        public const string PermissionsChanged = "AiConnectionPermissionsChanged";
        public const string SecretChanged = "AiConnectionSecretChanged";
        public const string Deactivated = "AiConnectionDeactivated";
        public const string Activated = "AiConnectionActivated";
    }

    public async Task<IReadOnlyList<AiConnectionDto>> ListAsync(bool includeInactive, CancellationToken ct) =>
        await ToDtosAsync(await db.AiConnections.AsNoTracking().Where(c => includeInactive || c.IsActive).OrderBy(c => c.Key).ToListAsync(ct), ct);

    public async Task<IReadOnlyList<AiConnectionOptionDto>> ListOptionsAsync(CancellationToken ct) =>
        [.. (await db.AiConnections.AsNoTracking().Where(c => c.IsActive).OrderBy(c => c.Name).ToListAsync(ct)).Select(c => new AiConnectionOptionDto(
            c.Key, c.Name, c.Provider, AiProviders.ReadModels(c.Models), c.AllWorkflows, AiProviders.ReadWorkflowIds(c.WorkflowIds), c.AllowMappings, c.AllowPrompts, c.AllowPictures, c.AllowChecks))];

    public async Task<Result<AiConnectionDto>> CreateAsync(SaveAiConnectionRequest request, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var key = request.Key?.Trim() ?? "";
        if (!DatabaseServers.IsValidKey(key))
        {
            errors["key"] = ["A key of 2–64 characters is required: lower-case letters, digits and hyphens."];
        }

        var provider = request.Provider?.Trim() ?? "";
        if (!AiProviders.All.Contains(provider))
        {
            errors["provider"] = [$"The provider must be one of: {string.Join(", ", AiProviders.All)}."];
            return AppError.Validation(errors);
        }

        var local = !AiProviders.IsCloud(provider);
        var content = Content(request, provider, errors);
        var permissions = await PermissionsAsync(request, provider, new AiConnectionPermissions(local, "", local, local, local, local, local, local), errors, ct);
        (content, var secret) = Secret(request, content, stored: null, errors);
        if (errors.Count > 0)
        {
            return AppError.Validation(errors);
        }

        if (await KeyUsedAsync(key, ct))
        {
            return KeyTaken(key);
        }

        var now = clock.GetUtcNow();
        var connection = AiConnection.Create(key, provider, content, permissions, user.Id, now);
        db.AiConnections.Add(connection);
        Audit(Actions.Created, connection.Id, now, new { key, name = content.Name, provider, authType = content.AuthType, models = AiProviders.ReadModels(content.Models), processingLocation = content.ProcessingLocation });
        Audit(Actions.PermissionsChanged, connection.Id, now, Describe(key, permissions));
        if (secret is not null)
        {
            connection.SetSecret(secrets.Protect(secret, AiConnectionContexts.For(key)), user.Id, now);
            Audit(Actions.SecretChanged, connection.Id, now, new { key, action = "set" });
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            if (await KeyUsedAsync(key, CancellationToken.None))
            {
                return KeyTaken(key);
            }

            throw;
        }

        return (await ToDtosAsync([connection], ct))[0];
    }

    public async Task<Result<AiConnectionDto>> UpdateAsync(Guid id, SaveAiConnectionRequest request, CancellationToken ct)
    {
        if (await db.AiConnections.SingleOrDefaultAsync(c => c.Id == id, ct) is not { } connection)
        {
            return NotFound(id);
        }

        var errors = new Dictionary<string, string[]>();
        if (!string.IsNullOrWhiteSpace(request.Provider) && request.Provider.Trim() != connection.Provider)
        {
            errors["provider"] = ["The provider can't be changed. Create another connection."];
        }

        var content = Content(request, connection.Provider, errors);
        var permissions = await PermissionsAsync(request, connection.Provider, connection.Permissions, errors, ct);
        // The kind of secret differs per sign-in type, so a stored one doesn't carry over to another type; an AWS secret key belongs to its access key id.
        var keepsSecret = connection.SecretProtected is not null && request.ClearSecret != true && content.AuthType == connection.AuthType
            && (content.AuthType != AiProviders.AccessKey || content.ClientId == connection.ClientId);
        (content, var secret) = Secret(request, content, keepsSecret ? connection : null, errors);
        if (errors.Count > 0)
        {
            return AppError.Validation(errors);
        }

        var now = clock.GetUtcNow();
        var old = connection.Content;
        if (content != old)
        {
            var changed = new List<string>();
            void Note(string name, string before, string after)
            {
                if (before != after)
                {
                    changed.Add(name);
                }
            }

            Note("name", old.Name, content.Name);
            Note("address", old.Address, content.Address);
            Note("authType", old.AuthType, content.AuthType);
            Note("tenantId", old.TenantId, content.TenantId);
            Note("clientId", old.ClientId, content.ClientId);
            Note("models", old.Models, content.Models);
            Note("processingLocation", old.ProcessingLocation, content.ProcessingLocation);
            Note("requestTemplate", old.RequestTemplate, content.RequestTemplate);
            Note("answerPath", old.AnswerPath, content.AnswerPath);
            connection.Update(content, user.Id, now);
            Audit(Actions.Updated, id, now, new { key = connection.Key, changed, models = AiProviders.ReadModels(content.Models), processingLocation = content.ProcessingLocation });
        }

        if (permissions != connection.Permissions)
        {
            connection.SetPermissions(permissions, user.Id, now);
            Audit(Actions.PermissionsChanged, id, now, Describe(connection.Key, permissions));
        }

        if (secret is not null)
        {
            connection.SetSecret(secrets.Protect(secret, AiConnectionContexts.For(connection.Key)), user.Id, now);
            Audit(Actions.SecretChanged, id, now, new { key = connection.Key, action = "set" });
        }
        else if (!keepsSecret && connection.SecretProtected is not null)
        {
            connection.SetSecret(null, user.Id, now);
            Audit(Actions.SecretChanged, id, now, new { key = connection.Key, action = "cleared" });
        }

        await db.SaveChangesAsync(ct);
        return (await ToDtosAsync([connection], ct))[0];
    }

    public async Task<Result<AiConnectionDto>> SetActiveAsync(Guid id, bool active, CancellationToken ct)
    {
        if (await db.AiConnections.SingleOrDefaultAsync(c => c.Id == id, ct) is not { } connection)
        {
            return NotFound(id);
        }

        if (connection.IsActive != active) // repeating the same change writes nothing
        {
            var now = clock.GetUtcNow();
            connection.SetActive(active, user.Id, now);
            Audit(active ? Actions.Activated : Actions.Deactivated, id, now, new { key = connection.Key });
            await db.SaveChangesAsync(ct);
        }

        return (await ToDtosAsync([connection], ct))[0];
    }

    private static AiConnectionContent Content(SaveAiConnectionRequest r, string provider, Dictionary<string, string[]> errors)
    {
        var name = (r.Name ?? "").Trim();
        if (name.Length is 0 or > 100)
        {
            errors["name"] = ["A name of 1–100 characters is required."];
        }

        var azure = provider == AiProviders.AzureOpenAi;
        var address = (r.Address ?? "").Trim();
        if (AiProviders.IsCloud(provider))
        {
            address = address.ToLowerInvariant();
        }

        if (!AiProviders.IsValidAddress(provider, address))
        {
            errors["address"] = [provider switch
            {
                AiProviders.AzureOpenAi => "Enter the resource's host name, such as bank-ai.openai.azure.com or bank-ai.services.ai.azure.com.",
                AiProviders.CustomRest => "Enter the endpoint's whole address starting with https:// (no login, no ? query), such as https://ai.bank.internal/api/generate. For a cloud provider choose that provider.",
                _ when !AiProviders.IsCloud(provider) => "Enter the server's OpenAI-compatible address starting with https:// (no login, no ? query), such as https://ai.bank.internal/v1. For a cloud provider choose that provider.",
                AiProviders.AwsBedrock => "Enter the AWS region, such as eu-central-1.",
                _ => $"Choose where data is processed: {string.Join(", ", AiProviders.Locations(provider))}.",
            }];
        }

        var allowed = AiProviders.AuthTypes(provider);
        var authType = r.AuthType?.Trim() ?? "";
        if (!allowed.Contains(authType))
        {
            errors["authType"] = [$"The sign-in must be one of: {string.Join(", ", allowed)}."];
        }

        string tenant = "", client = "";
        if (authType == AiProviders.Entra)
        {
            if (Guid.TryParse(r.TenantId?.Trim(), out var tenantId))
            {
                tenant = tenantId.ToString("D");
            }
            else
            {
                errors["tenantId"] = ["Enter the Directory (tenant) ID, such as 00000000-0000-0000-0000-000000000000."];
            }

            if (Guid.TryParse(r.ClientId?.Trim(), out var clientId))
            {
                client = clientId.ToString("D");
            }
            else
            {
                errors["clientId"] = ["Enter the Application (client) ID, such as 00000000-0000-0000-0000-000000000000."];
            }
        }

        if (provider == AiProviders.GoogleGemini)
        {
            tenant = (r.TenantId ?? "").Trim();
            if (!AiProviders.IsGoogleProject(tenant))
            {
                errors["tenantId"] = ["Enter the Google Cloud project id (not its name or number), such as bank-ai-prod."];
            }
        }

        if (provider == AiProviders.AwsBedrock)
        {
            client = (r.ClientId ?? "").Trim();
            if (!AiProviders.IsAwsAccessKeyId(client))
            {
                errors["clientId"] = ["Enter the access key id of an IAM user, which starts with AKIA. Temporary keys (ASIA) can't be used."];
            }
        }

        string template = "", answerPath = "";
        if (provider == AiProviders.CustomRest)
        {
            template = (r.RequestTemplate ?? "").Trim();
            answerPath = (r.AnswerPath ?? "").Trim();
            if (AiRestTemplate.Problem(template) is { } wrong)
            {
                errors["requestTemplate"] = [wrong];
            }

            if (!AiRestTemplate.IsValidPath(answerPath))
            {
                errors["answerPath"] = ["Enter where the model's answer is in the reply, such as response or choices[0].message.content."];
            }

            if (authType == AiProviders.ApiKey)
            {
                client = (r.ClientId ?? "").Trim();
                if (!AiProviders.IsKeyHeader(client))
                {
                    errors["clientId"] = ["Enter the name of the header the endpoint takes its key in, such as X-API-Key."];
                }
            }
        }

        var location = azure ? (r.ProcessingLocation ?? "").Trim() : "";
        if (azure && (location.Length is 0 or > 100 || location.Any(char.IsControl)))
        {
            errors["processingLocation"] = ["Write where the deployment processes data, such as EU Data Zone (1–100 characters)."];
        }

        var models = Models(r.Models, provider, errors);
        if (!errors.ContainsKey("models") && !errors.ContainsKey("address"))
        {
            if (models.Select(m => AiProviders.ModelProblem(provider, address, m.Name)).FirstOrDefault(p => p is not null) is { } problem)
            {
                errors["models"] = [problem];
            }
            else
            {
                location = AiProviders.ProcessingLocations(provider, address, models, location);
            }
        }

        return new AiConnectionContent(name, address, authType, tenant, client, AiProviders.WriteModels(models), location, template, answerPath);
    }

    private static List<AiModelDto> Models(IReadOnlyList<AiModelDto>? models, string provider, Dictionary<string, string[]> errors)
    {
        var clean = (models ?? []).Where(m => m is not null).Select(m => new AiModelDto(m.Name?.Trim() ?? "", m.Label?.Trim() ?? "", m.Kind?.Trim() ?? "", m.LargeForms && AiProviders.LimitsEmptyValues(provider), m.Pictures && provider != AiProviders.CustomRest)).ToList();
        if (clean.Count is 0 or > AiProviders.MaxModels)
        {
            errors["models"] = [$"List 1 to {AiProviders.MaxModels} approved models."];
        }
        else if (clean.FirstOrDefault(m => !Regex.IsMatch(m.Name, ExtractFieldsStep.ModelPattern, RegexOptions.CultureInvariant)) is not null)
        {
            errors["models"] = ["A model name has 1–100 characters: letters, digits and . _ : / -."];
        }
        else if (clean.Any(m => m.Label.Length > 100 || m.Label.Any(char.IsControl)))
        {
            errors["models"] = ["A model's label can be at most 100 characters."];
        }
        else if (clean.Any(m => m.Kind is not (AiProviders.Standard or AiProviders.Reasoning)))
        {
            errors["models"] = ["A model's kind must be standard or reasoning."];
        }
        else if (clean.DistinctBy(m => m.Name, StringComparer.Ordinal).Count() != clean.Count)
        {
            errors["models"] = ["Each model can be listed once."];
        }

        return clean;
    }

    private async Task<AiConnectionPermissions> PermissionsAsync(SaveAiConnectionRequest r, string provider, AiConnectionPermissions saved, Dictionary<string, string[]> errors, CancellationToken ct)
    {
        var all = r.AllWorkflows ?? (r.WorkflowIds is null && saved.AllWorkflows);
        if (all && AiProviders.IsCloud(provider))
        {
            errors["allWorkflows"] = ["For a cloud provider, choose the workflows that may use it."];
        }

        var ids = r.WorkflowIds is null ? saved.WorkflowIds : string.Join(',', r.WorkflowIds.Distinct().Order().Select(i => i.ToString("D")));
        if (all)
        {
            ids = "";
        }
        else if (r.WorkflowIds is not null)
        {
            var wanted = r.WorkflowIds.Distinct().ToList();
            if (wanted.Count > AiProviders.MaxWorkflows)
            {
                errors["workflowIds"] = [$"Choose at most {AiProviders.MaxWorkflows} workflows."];
            }
            else if (await db.Workflows.CountAsync(w => wanted.Contains(w.Id), ct) != wanted.Count)
            {
                errors["workflowIds"] = ["One of the workflows no longer exists. Choose again."];
            }
        }

        return new AiConnectionPermissions(all, ids, r.AllowMappings ?? saved.AllowMappings, r.AllowAssistant ?? saved.AllowAssistant, r.AllowPrompts ?? saved.AllowPrompts, r.AllowPictures ?? saved.AllowPictures, r.AllowChecks ?? saved.AllowChecks, r.AllowTemplateText ?? saved.AllowTemplateText);
    }

    /// <summary>
    /// The secret to store (null: none typed), and the content with the part Verso reads from it: of a Google key file only the account's e-mail address and
    /// the private key are kept. <paramref name="stored"/>: the connection whose stored secret stays in use when none is typed.
    /// </summary>
    private (AiConnectionContent Content, string? Secret) Secret(SaveAiConnectionRequest r, AiConnectionContent content, AiConnection? stored, Dictionary<string, string[]> errors)
    {
        var google = content.AuthType == AiProviders.ServiceAccount;
        CheckSecret(r, content.AuthType, stored is not null, errors);
        if (string.IsNullOrEmpty(r.Secret) || errors.ContainsKey("secret"))
        {
            return (google && stored is not null ? content with { ClientId = stored.ClientId } : content, null);
        }

        if (!google)
        {
            return (content, r.Secret);
        }

        if (ReadKeyFile(r.Secret) is not var (email, key))
        {
            errors["secret"] = ["Paste the whole JSON key file of a Google service account, as Google Cloud made it."];
            return (content, null);
        }

        return (content with { ClientId = email }, key);
    }

    /// <summary>The account and private key of a Google key file; null when it isn't one or the key can't be used. Any other address in the file is ignored.</summary>
    private static (string Email, string Key)? ReadKeyFile(string text)
    {
        try
        {
            using var file = JsonDocument.Parse(text);
            string Value(string name) => file.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            if (file.RootElement.ValueKind != JsonValueKind.Object || Value("type") != "service_account" || !AiProviders.IsGoogleEmail(Value("client_email")))
            {
                return null;
            }

            using var rsa = RSA.Create();
            rsa.ImportFromPem(Value("private_key"));
            return rsa.KeySize >= 2048 ? (Value("client_email"), rsa.ExportPkcs8PrivateKeyPem()) : null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or CryptographicException)
        {
            return null;
        }
    }

    private void CheckSecret(SaveAiConnectionRequest r, string authType, bool hasStored, Dictionary<string, string[]> errors)
    {
        var file = authType == AiProviders.ServiceAccount;
        if (string.IsNullOrEmpty(r.Secret))
        {
            if (authType != AiProviders.None && !hasStored && !errors.ContainsKey("authType"))
            {
                errors["secret"] = ["This sign-in needs a key or secret."];
            }
        }
        else if (authType == AiProviders.None)
        {
            errors["secret"] = ["No secret is needed without a sign-in."];
        }
        else if (file ? r.Secret.Length > MaxKeyFileLength : r.Secret.Length > MaxSecretLength || r.Secret.Any(char.IsControl))
        {
            errors["secret"] = [file ? $"The key file can be at most {MaxKeyFileLength} characters." : $"The secret can be at most {MaxSecretLength} characters and has no control characters."];
        }
        else if (!secrets.IsConfigured)
        {
            errors["secret"] = ["A secret can't be stored yet: the administrator must set Secrets:MasterKey for the API and the Worker (see the runbook)."];
        }
    }

    /// <summary>A key belongs to one connection, AI or API: a step names only the key, and it must never come to mean another provider.</summary>
    private async Task<bool> KeyUsedAsync(string key, CancellationToken ct) =>
        await db.AiConnections.AnyAsync(c => c.Key == key, ct) || await db.ApiConnections.AnyAsync(c => c.Key == key, ct);

    private async Task<List<AiConnectionDto>> ToDtosAsync(IReadOnlyList<AiConnection> connections, CancellationToken ct)
    {
        var ids = connections.SelectMany(c => AiProviders.ReadWorkflowIds(c.WorkflowIds)).Distinct().ToList();
        var workflows = ids.Count == 0 ? [] : await db.Workflows.AsNoTracking().Where(w => ids.Contains(w.Id)).Select(w => new AiConnectionWorkflowDto(w.Id, w.Key, w.Name)).ToListAsync(ct);
        return [.. connections.Select(c =>
        {
            var mine = AiProviders.ReadWorkflowIds(c.WorkflowIds).ToHashSet();
            return new AiConnectionDto(
                c.Id, c.Key, c.Name, c.Provider, c.Address, c.AuthType, c.TenantId, c.ClientId, c.SecretProtected is not null, AiProviders.ReadModels(c.Models),
                c.ProcessingLocation, c.AllWorkflows, [.. workflows.Where(w => mine.Contains(w.Id)).OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase)],
                c.AllowMappings, c.AllowAssistant, c.IsActive, c.UpdatedAt, c.UpdatedBy, c.RequestTemplate, c.AnswerPath, c.AllowPrompts, c.AllowPictures, c.AllowChecks, c.AllowTemplateText);
        })];
    }

    private static object Describe(string key, AiConnectionPermissions p) =>
        new { key, allWorkflows = p.AllWorkflows, workflowIds = AiProviders.ReadWorkflowIds(p.WorkflowIds), allowMappings = p.AllowMappings, allowAssistant = p.AllowAssistant, allowPrompts = p.AllowPrompts, allowPictures = p.AllowPictures, allowChecks = p.AllowChecks, allowTemplateText = p.AllowTemplateText };

    private void Audit(string action, Guid id, DateTimeOffset now, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(action, EntityType, id.ToString(), user.Id, user.Name, now, JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));

    private static AppError NotFound(Guid id) => AppError.NotFound("ai_connection.not_found", $"AI connection {id} was not found.");

    private static AppError KeyTaken(string key) => AppError.Conflict("ai_connection.key_taken", $"An AI or API connection with the key '{key}' already exists.");
}

/// <summary>API side of "Test connection": records the request (audited) and queues the Worker. The API never calls a model.</summary>
public sealed class AiConnectionTests(IVersoDbContext db, ICurrentUser user, TimeProvider clock, IAiConnectionTestJobs jobs)
{
    public const string EntityType = "AiConnectionTest";
    public const string RequestedAction = "AiConnectionTestRequested";
    public static readonly TimeSpan RetentionPeriod = TimeSpan.FromHours(24);

    public async Task<Result<AiConnectionTestDto>> RequestAsync(Guid connectionId, RequestAiConnectionTestRequest request, CancellationToken ct)
    {
        if (await db.AiConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Id == connectionId, ct) is not { } connection)
        {
            return AppError.NotFound("ai_connection.not_found", $"AI connection {connectionId} was not found.");
        }

        if (!connection.IsActive)
        {
            return AppError.Conflict("ai_connection.inactive", "This connection is switched off. Turn it on to test it.");
        }

        var model = request.Model?.Trim() ?? "";
        if (AiProviders.ReadModels(connection.Models).All(m => m.Name != model))
        {
            return AppError.Validation(new Dictionary<string, string[]> { ["model"] = ["Choose one of the connection's approved models."] });
        }

        var now = clock.GetUtcNow();
        var test = AiConnectionTest.Create(connection.Id, connection.Key, model, user.Id, now);
        db.AiConnectionTests.Add(test);
        db.AuditEntries.Add(AuditEntry.Record(
            RequestedAction, EntityType, test.Id.ToString(), user.Id, user.Name, now,
            JsonSerializer.Serialize(new { connection = connection.Key, model }), Activity.Current?.TraceId.ToHexString()));
        await db.SaveChangesAsync(ct);

        try
        {
            jobs.Enqueue(test.Id);
        }
        catch
        {
            test.Fail("ai.test_not_queued", "The test could not be queued. Is the job storage reachable?", null, now);
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        return ToDto(test);
    }

    public async Task<Result<AiConnectionTestDto>> GetAsync(Guid testId, CancellationToken ct) =>
        await db.AiConnectionTests.AsNoTracking().SingleOrDefaultAsync(t => t.Id == testId, ct) is { } test
            ? ToDto(test)
            : AppError.NotFound("ai_connection_test.not_found", $"AI connection test {testId} was not found (tests are kept for 24 hours).");

    private static AiConnectionTestDto ToDto(AiConnectionTest t) =>
        new(t.Id, t.ConnectionKey, t.Model, t.Status.ToString(), t.Code, t.Message, t.ElapsedMs, t.RequestedAt, t.CompletedAt);
}

/// <summary>Worker side of "Test connection": one Extract fields request about a made-up invoice, in the exact form the chosen model gets, with a made-up picture for a model marked as reading pictures (ADR 0090). Not retried.</summary>
public sealed class AiConnectionTestRunner(IVersoDbContext db, AiModelClient client, TimeProvider clock)
{
    public const string SampleText = "TEST INVOICE. Invoice number: TEST-1001. Total: 12.50 EUR.";
    private static readonly IReadOnlyList<ExtractField> Fields = [new("invoiceNumber", ExtractFieldsStep.Text, true), new("total", ExtractFieldsStep.Number, true)];
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(150); // the first request with a new form can take 90 seconds at Anthropic and AWS

    public async Task RunAsync(Guid testId, CancellationToken ct)
    {
        if (await db.AiConnectionTests.SingleOrDefaultAsync(t => t.Id == testId, ct) is not { IsFinished: false } test)
        {
            return; // gone (cleaned up) or already run
        }

        test.Start();
        await db.SaveChangesAsync(ct);

        try
        {
            var models = await db.AiConnections.AsNoTracking().Where(c => c.Key == test.ConnectionKey).Select(c => c.Models).SingleOrDefaultAsync(ct);
            var pictures = models is not null && AiProviders.ReadModels(models).Any(m => m.Name == test.Model && m.Pictures);
            var result = await client.AskAsync(
                test.ConnectionKey, test.Model, ExtractFieldsStep.RequestBody(test.Model, Fields, SampleText, pictures ? [SamplePicture()] : null),
                new AiUse(AiUse.TestConnection, AiConnectionTests.EntityType, test.Id.ToString()), ExtractFieldsStep.MaxResponseBytes, Timeout, ct);
            var elapsed = (int)Math.Min(int.MaxValue, result.DurationMs);
            var code = result.Code ?? (Fields.All(f => result.Answer!.Value.TryGetProperty(f.Name, out _)) ? null : "ai.bad_answer");
            if (code is null)
            {
                test.Succeed(elapsed, clock.GetUtcNow());
            }
            else
            {
                test.Fail(code, AiExtractMessages.For(code), elapsed, clock.GetUtcNow());
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            test.Fail("ai.test_failed", "The test could not be run.", null, clock.GetUtcNow());
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>A grey PNG of 256 x 256 pixels, white with a dark band: only shows whether the model takes a picture at all.</summary>
    public static byte[] SamplePicture() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAQAAAAEACAAAAAB5Gfe6AAABP0lEQVR42u3aQREAAAjDMOTg3yDY2N1SCXl3rrwBAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACAcYMsDAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAgA4AfwAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABPTbi9tsZF543QAAAABJRU5ErkJggg==");

    /// <summary>Deletes tests older than 24 hours.</summary>
    public Task<int> CleanupAsync(CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow() - AiConnectionTests.RetentionPeriod;
        return db.AiConnectionTests.Where(t => t.RequestedAt < cutoff).ExecuteDeleteAsync(ct);
    }
}
