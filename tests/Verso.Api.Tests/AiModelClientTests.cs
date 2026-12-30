using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Verso.Application;
using Verso.Application.Assistant;
using Verso.Application.Connections;
using Verso.Application.Executions;
using Verso.Domain.Connections;
using Verso.Infrastructure.Connections;
using Verso.Infrastructure.Security;

namespace Verso.Api.Tests;

/// <summary>
/// How every AI feature reaches a model (ADR 0087): the form each provider and kind of model gets, every permission refused on its own before the secret is
/// decrypted and with nothing sent, the audit of requests that leave the bank, and the provider's own refusals. All HTTP is faked; the address rule is
/// tested with the real handler and addresses it refuses before connecting.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class AiModelClientTests(MigratedDatabaseFixture fixture)
{
    private const string Secret = "ai-s3cret-marker";
    private const string Marker = "Total 12.50 for Kestrel";
    private static readonly AesGcmSecretProtector Protector = new(AesGcmSecretProtector.GenerateKey());
    private static readonly Guid Workflow = Guid.NewGuid();
    private static readonly AiConnectionOptions CloudOn = new() { CloudEnabled = true };

    private static readonly IReadOnlyList<ExtractField> Fields =
        [new("invoiceNumber", "text", true), new("maxItems", "number", false), new("lines", "list", false, [new("amount", "number", true)])];

    private static string Completion(string content, string finish = "stop", string? refusal = null) => JsonSerializer.Serialize(new
    {
        id = "chatcmpl-1",
        choices = new[] { new { index = 0, finish_reason = finish, message = new { role = "assistant", content, refusal } } },
        usage = new { prompt_tokens = 321, completion_tokens = 45 },
    });

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Good() => Json(Completion("""{ "invoiceNumber": "INV-1" }"""));

    private static string Body(string feature, string model) => feature switch
    {
        AiUse.ExtractFields => ExtractFieldsStep.RequestBody(model, Fields, Marker),
        AiUse.ClassifyDocument => ClassifyDocumentStep.RequestBody(model, [new("invoice", "An invoice"), new("letter", "")], Marker),
        AiUse.DraftText => DraftTextStep.RequestBody(model, "Write a note.", [new("total", Marker)], 50),
        AiUse.RunPrompt => AiPromptStep.RequestBody(model, "Rate {{note}}.", AiPromptStep.ParseAnswer("urgency: choice(low, high) required").Items, [new("note", "\"" + Marker + "\"")], Marker),
        AiUse.CheckData => AiCheckStep.RequestBody(model, "", ["missing"], [new("note", "\"" + Marker + "\"")], []),
        AiUse.RedactData => RedactDataStep.RequestBody(model, "", [new("note", "\"" + Marker + "\"")]),
        AiUse.SuggestMappings => MappingSuggest.RequestBody(model, ["inv_no"], ["invoice.number"]),
        _ => AssistantPrompt.RequestBody(model, "{}", [], Marker),
    };

    private static AiUse Use(string feature, Guid? workflow = null) => new(feature, "Execution", Guid.NewGuid().ToString(), workflow ?? Workflow, "node-1", 2);

    private async Task<string> ConnectionAsync(
        string provider = AiProviders.AzureOpenAi, string? address = null, string authType = AiProviders.ApiKey, string kind = AiProviders.Standard,
        AiConnectionPermissions? permissions = null, bool active = true, string? stored = null, (string Template, string Path, string Header)? rest = null, bool pictures = false)
    {
        var key = $"ai-{Guid.NewGuid():N}"[..20];
        var now = DateTimeOffset.UtcNow;
        var entra = authType == AiProviders.Entra;
        var content = new AiConnectionContent(
            "AI " + key, address ?? (provider == AiProviders.AzureOpenAi ? "bank-ai.openai.azure.com" : "https://ai.bank.example/v1"), authType,
            entra ? "11111111-1111-1111-1111-111111111111" : "", entra ? "22222222-2222-2222-2222-222222222222" : rest?.Header ?? "",
            $$"""[{ "name": "m-1", "label": "Model", "kind": "{{kind}}", "pictures": {{(pictures ? "true" : "false")}} }]""", provider == AiProviders.AzureOpenAi ? "EU Data Zone" : "", rest?.Template ?? "", rest?.Path ?? "");
        var connection = AiConnection.Create(key, provider, content, permissions ?? new AiConnectionPermissions(false, Workflow.ToString("D"), true, true, true, AllowChecks: true, AllowTemplateText: true), "tests", now);
        if (authType != AiProviders.None)
        {
            connection.SetSecret(stored ?? Protector.Protect(Secret, AiConnectionContexts.For(key)), "tests", now);
        }

        if (!active)
        {
            connection.SetActive(false, "tests", now);
        }

        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IVersoDbContext>();
        db.AiConnections.Add(connection);
        await db.SaveChangesAsync(CancellationToken.None);
        return key;
    }

    private async Task<(AiExtractResult Result, ApiFetchTests.FakeHandler Handler)> AskAsync(
        string key, AiUse? use, Func<HttpRequestMessage, HttpResponseMessage>? respond = null, AiConnectionOptions? options = null, string model = "m-1", string? body = null, ApiConnectionOptions? api = null)
    {
        var handler = new ApiFetchTests.FakeHandler((request, _) => Task.FromResult(respond?.Invoke(request) ?? Good()));
        using var scope = fixture.Factory.Services.CreateScope();
        var client = new AiModelClient(scope.ServiceProvider.GetRequiredService<IVersoDbContext>(), Protector, new HttpAiChatSender(() => handler), api ?? new ApiConnectionOptions(), options ?? CloudOn, TimeProvider.System);
        var result = await client.AskAsync(key, model, body ?? Body(use?.Feature ?? AiUse.ExtractFields, model), use, 64 * 1024, TimeSpan.FromSeconds(20), CancellationToken.None);
        return (result, handler);
    }

    private async Task<List<(string Action, string Details)>> AuditAsync(AiUse use)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var rows = await scope.ServiceProvider.GetRequiredService<IVersoDbContext>().AuditEntries.AsNoTracking()
            .Where(a => a.EntityId == use.EntityId).OrderBy(a => a.OccurredAt).Select(a => new { a.Action, a.Details }).ToListAsync();
        return [.. rows.Select(r => (r.Action, r.Details ?? ""))];
    }

    public static TheoryData<string> Features => [AiUse.ExtractFields, AiUse.ClassifyDocument, AiUse.DraftText, AiUse.RunPrompt, AiUse.CheckData, AiUse.SuggestMappings, AiUse.Assistant];

    [Theory]
    [MemberData(nameof(Features))]
    [InlineData(AiUse.RedactData)] // not in Features: it never goes to a cloud provider
    public async Task A_self_hosted_standard_model_gets_the_request_unchanged(string feature)
    {
        var key = await ConnectionAsync(AiProviders.SelfHosted, authType: AiProviders.Bearer);
        var use = Use(feature);

        var (result, handler) = await AskAsync(key, use, options: new AiConnectionOptions());

        Assert.True(result.Ok, result.Code);
        Assert.Equal(AiProviders.SelfHosted, result.Provider);
        Assert.Equal((321, 45), (result.PromptTokens, result.AnswerTokens));
        Assert.Equal("https://ai.bank.example/v1/chat/completions", Assert.Single(handler.Uris));
        Assert.Equal(Secret, Assert.Single(handler.Requests).Headers.Authorization!.Parameter);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Body(feature, "m-1")), JsonNode.Parse(Assert.Single(handler.Bodies))));
        Assert.Empty(await AuditAsync(use)); // nothing left the bank
    }

    [Theory]
    [InlineData(AiProviders.Ollama)]
    [InlineData(AiProviders.Vllm)]
    public async Task Ollama_and_vllm_are_called_like_any_compatible_server(string provider)
    {
        var use = Use(AiUse.ExtractFields);
        var (result, handler) = await AskAsync(await ConnectionAsync(provider, authType: AiProviders.Bearer), use, options: new AiConnectionOptions());

        Assert.True(result.Ok, result.Code);
        Assert.Equal(provider, result.Provider);
        Assert.Equal("https://ai.bank.example/v1/chat/completions", Assert.Single(handler.Uris));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Body(AiUse.ExtractFields, "m-1")), JsonNode.Parse(Assert.Single(handler.Bodies))));
        Assert.Empty(await AuditAsync(use));
    }

    private const string RestTemplate = """{ "model": "{{model}}", "system": "{{system}}", "prompt": "{{prompt}}", "format": "{{schema}}", "limit": "{{maxTokens}}", "stream": false }""";

    [Theory]
    [MemberData(nameof(Features))]
    public async Task A_custom_rest_endpoint_gets_the_administrators_own_request(string feature)
    {
        var use = Use(feature);
        var key = await ConnectionAsync(AiProviders.CustomRest, "https://ai.bank.example/api/generate", rest: (RestTemplate, "data[0].response", "X-Own-Key"));

        var (result, handler) = await AskAsync(key, use, _ => Json("""{ "data": [ { "response": "{ \"invoiceNumber\": \"INV-1\" }" } ] }"""), new AiConnectionOptions());

        Assert.True(result.Ok, result.Code);
        Assert.Equal((AiProviders.CustomRest, "INV-1"), (result.Provider, result.Answer!.Value.GetProperty("invoiceNumber").GetString()));
        Assert.Equal("https://ai.bank.example/api/generate", Assert.Single(handler.Uris));
        Assert.Equal(Secret, Assert.Single(handler.Requests).Headers.GetValues("X-Own-Key").Single());
        var chat = JsonNode.Parse(Body(feature, "m-1"))!;
        Assert.True(JsonNode.DeepEquals(new JsonObject
        {
            ["model"] = "m-1", ["system"] = chat["messages"]![0]!["content"]!.DeepClone(), ["prompt"] = chat["messages"]![1]!["content"]!.DeepClone(),
            ["format"] = chat["response_format"]!["json_schema"]!["schema"]!.DeepClone(), ["limit"] = chat["max_tokens"]!.DeepClone(), ["stream"] = false,
        }, JsonNode.Parse(Assert.Single(handler.Bodies))));
        Assert.Empty(await AuditAsync(use)); // nothing left the bank
    }

    [Theory]
    [InlineData("""{ "response": { "invoiceNumber": "INV-1" } }""", null)] // the object itself
    [InlineData("""{ "response": "Sorry, no." }""", "ai.bad_answer")]
    [InlineData("""{ "other": "{}" }""", "ai.bad_answer")]
    [InlineData("[]", "ai.bad_answer")]
    public async Task A_custom_rest_answer_is_the_object_or_a_failure(string body, string? code)
    {
        var key = await ConnectionAsync(AiProviders.CustomRest, "https://ai.bank.example/api/generate", authType: AiProviders.None, rest: (RestTemplate, "response", ""));
        Assert.Equal(code, (await AskAsync(key, Use(AiUse.ExtractFields), _ => Json(body))).Result.Code);
    }

    [Theory]
    [InlineData("""{ "p": "{{prompt}}" }""", "response")]
    [InlineData(RestTemplate, "")]
    public async Task A_stored_request_the_save_rules_refuse_is_never_sent(string template, string path)
    {
        var key = await ConnectionAsync(AiProviders.CustomRest, "https://ai.bank.example/x", stored: "not-decryptable", rest: (template, path, "X-Own-Key"));
        var (result, handler) = await AskAsync(key, Use(AiUse.ExtractFields));
        Assert.Equal("api.bad_request", result.Code);
        Assert.Empty(handler.Uris);
    }

    [Theory]
    [MemberData(nameof(Features))]
    public async Task Azure_gets_its_own_form_of_the_same_request(string feature)
    {
        foreach (var kind in new[] { AiProviders.Standard, AiProviders.Reasoning })
        {
            var (result, handler) = await AskAsync(await ConnectionAsync(kind: kind), Use(feature));

            Assert.True(result.Ok, result.Code);
            Assert.Equal("https://bank-ai.openai.azure.com/openai/v1/chat/completions", Assert.Single(handler.Uris));
            var request = Assert.Single(handler.Requests);
            Assert.Equal(Secret, Assert.Single(request.Headers.GetValues("api-key")));
            Assert.Null(request.Headers.Authorization);

            var original = JsonNode.Parse(Body(feature, "m-1"))!.AsObject();
            var sent = JsonNode.Parse(Assert.Single(handler.Bodies))!.AsObject();
            var reasoning = kind == AiProviders.Reasoning;
            Assert.False(sent["store"]!.GetValue<bool>());
            Assert.False(sent.ContainsKey("max_tokens"));
            Assert.Equal(original["max_tokens"]!.GetValue<int>() + (reasoning ? AiRequestForm.ReasoningAllowance : 0), sent["max_completion_tokens"]!.GetValue<int>());
            Assert.Equal(!reasoning, sent.ContainsKey("temperature"));
            Assert.True(JsonNode.DeepEquals(original["messages"], sent["messages"]));
            Assert.DoesNotContain("\"maxItems\":2", sent.ToJsonString(), StringComparison.Ordinal); // the keyword (always a number)
        }
    }

    [Fact]
    public async Task A_field_named_like_the_removed_schema_keyword_is_still_asked_for()
    {
        var (_, handler) = await AskAsync(await ConnectionAsync(), Use(AiUse.ExtractFields));

        var schema = JsonNode.Parse(Assert.Single(handler.Bodies))!["response_format"]!["json_schema"]!["schema"]!;
        Assert.IsType<JsonObject>(schema["properties"]!["maxItems"]);
        Assert.False(schema["properties"]!["lines"]!.AsObject().ContainsKey("maxItems"));
        Assert.NotNull(schema["properties"]!["lines"]!["items"]);
    }

    [Fact]
    public async Task A_reasoning_model_in_the_bank_gets_the_reasoning_form_without_the_cloud_parts()
    {
        var (_, handler) = await AskAsync(await ConnectionAsync(AiProviders.SelfHosted, kind: AiProviders.Reasoning), Use(AiUse.ClassifyDocument));

        var sent = JsonNode.Parse(Assert.Single(handler.Bodies))!.AsObject();
        Assert.True(sent.ContainsKey("max_completion_tokens"));
        Assert.False(sent.ContainsKey("temperature"));
        Assert.False(sent.ContainsKey("store"));
    }

    [Fact]
    public async Task Entra_signs_in_for_a_token_first_and_sends_it_as_bearer()
    {
        var key = await ConnectionAsync(authType: AiProviders.Entra);
        var (result, handler) = await AskAsync(key, Use(AiUse.ExtractFields), r => r.RequestUri!.Host == "login.microsoftonline.com" ? Json("""{ "access_token": "tok-1", "token_type": "Bearer" }""") : Good());

        Assert.True(result.Ok, result.Code);
        Assert.Equal("https://login.microsoftonline.com/11111111-1111-1111-1111-111111111111/oauth2/v2.0/token", handler.Uris[0]);
        Assert.Contains(Uri.EscapeDataString(AiProviders.EntraScope), handler.Bodies[0], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Marker, Uri.UnescapeDataString(handler.Bodies[0]), StringComparison.Ordinal);
        Assert.Equal("tok-1", handler.Requests[1].Headers.Authorization!.Parameter);

        var (refused, once) = await AskAsync(key, Use(AiUse.ExtractFields), _ => Json("""{ "error": "invalid_client" }""", HttpStatusCode.Unauthorized));
        Assert.False(refused.Ok);
        Assert.Equal("api.token_failed", refused.Code);
        Assert.Single(once.Uris); // no document without a sign-in
    }

    /// <summary>Each control alone. The stored secret is unreadable, so any refusal but "secret unreadable" also proves it was not needed.</summary>
    [Theory]
    [InlineData("cloud-off", "ai.cloud_disabled")]
    [InlineData("other-workflow", "ai.use_not_allowed")]
    [InlineData("no-workflow", "ai.use_not_allowed")]
    [InlineData("no-use", "ai.use_not_allowed")]
    [InlineData("cloud-all-workflows", "ai.use_not_allowed")]
    [InlineData("mappings", "ai.use_not_allowed")]
    [InlineData("assistant", "ai.use_not_allowed")]
    [InlineData("prompts", "ai.use_not_allowed")]
    [InlineData("prompts-other-workflow", "ai.use_not_allowed")]
    [InlineData("checks", "ai.use_not_allowed")]
    [InlineData("template-text", "ai.use_not_allowed")]
    [InlineData("checks-other-workflow", "ai.use_not_allowed")]
    [InlineData("model", "ai.model_not_allowed")]
    [InlineData("schema", "ai.schema_too_large")]
    [InlineData("inactive", "api.connection_unavailable")]
    [InlineData("address", "api.bad_request")]
    [InlineData("self-hosted-azure", "api.bad_request")]
    [InlineData("nothing-wrong", "api.secret_unreadable")]
    public async Task Each_control_refuses_on_its_own_before_the_secret_and_sends_nothing(string control, string code)
    {
        var mine = new AiConnectionPermissions(false, Workflow.ToString("D"), true, true, true, AllowChecks: true, AllowTemplateText: true);
        var key = await ConnectionAsync(
            provider: control == "self-hosted-azure" ? AiProviders.SelfHosted : AiProviders.AzureOpenAi,
            address: control switch { "address" => "evil.example", "self-hosted-azure" => "https://bank-ai.cognitiveservices.azure.com/openai/v1", _ => null },
            permissions: control switch
            {
                "cloud-all-workflows" => mine with { AllWorkflows = true, WorkflowIds = "" },
                "mappings" => mine with { AllowMappings = false },
                "assistant" => mine with { AllowAssistant = false },
                "prompts" => mine with { AllowPrompts = false }, // the workflow is on the list, which is not enough (ADR 0089)
                "template-text" => mine with { AllowTemplateText = false }, // ADR 0093
                "checks" => mine with { AllowChecks = false }, // nor is Run AI prompt's permission (ADR 0091)
                _ => mine,
            },
            active: control != "inactive", stored: "not-a-protected-value");
        var use = control switch
        {
            "other-workflow" => Use(AiUse.ExtractFields, Guid.NewGuid()),
            "no-workflow" => new AiUse(AiUse.DraftText, "Execution", Guid.NewGuid().ToString()),
            "no-use" => null,
            "mappings" => Use(AiUse.SuggestMappings),
            "assistant" => Use(AiUse.Assistant),
            "prompts" => Use(AiUse.RunPrompt),
            "checks" => Use(AiUse.CheckData),
            "template-text" => Use(AiUse.WriteTemplateText),
            "checks-other-workflow" => Use(AiUse.CheckData, Guid.NewGuid()),
            "prompts-other-workflow" => Use(AiUse.RunPrompt, Guid.NewGuid()),
            _ => Use(AiUse.ExtractFields),
        };
        var many = ExtractFieldsStep.RequestBody("m-1", [.. Enumerable.Range(1, AiModelClient.MaxSchemaProperties + 1).Select(i => new ExtractField($"f{i}", "text", false))], Marker);

        var (result, handler) = await AskAsync(key, use, options: control == "cloud-off" ? new AiConnectionOptions() : CloudOn, model: control == "model" ? "m-2" : "m-1", body: control == "schema" ? many : null);

        Assert.Equal(code, result.Code);
        Assert.False(result.Retryable);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
        Assert.Empty(handler.Uris);
        if (use is not null)
        {
            Assert.Empty(await AuditAsync(use)); // nothing was sent, so nothing says it was
        }
    }

    /// <summary>ADR 0094: the text isn't masked yet, so no permission, provider or switch lets Redact data use the cloud, and nothing is sent or decrypted.</summary>
    [Theory]
    [InlineData(AiProviders.AzureOpenAi)]
    [InlineData(AiProviders.OpenAi)]
    [InlineData(AiProviders.Anthropic)]
    [InlineData(AiProviders.GoogleGemini)]
    [InlineData(AiProviders.AwsBedrock)]
    public async Task Redact_data_never_uses_a_cloud_provider(string provider)
    {
        var key = await ConnectionAsync(provider, address: provider switch { AiProviders.AzureOpenAi => null, AiProviders.AwsBedrock => "eu-central-1", AiProviders.Anthropic => "global", _ => "eu" }, stored: "not-a-protected-value");
        if (provider == AiProviders.GoogleGemini)
        {
            using var scope = fixture.Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IVersoDbContext>();
            var row = await db.AiConnections.SingleAsync(c => c.Key == key);
            row.Update(row.Content with { TenantId = "bank-project-1" }, "tests", DateTimeOffset.UtcNow); // its project, without which it isn't used at all
            await db.SaveChangesAsync(CancellationToken.None);
        }

        var use = Use(AiUse.RedactData);
        foreach (var options in new[] { CloudOn, new AiConnectionOptions { CloudEnabled = true, CloudProviders = [provider] } })
        {
            var (result, handler) = await AskAsync(key, use, options: options);
            Assert.Equal(("redact.cloud_not_allowed", false), (result.Code, result.Retryable));
            Assert.Empty(handler.Uris);
        }

        Assert.Empty(await AuditAsync(use));
    }

    [Fact]
    public async Task Redact_data_needs_the_workflow_on_the_banks_own_server_too()
    {
        var (result, handler) = await AskAsync(await ConnectionAsync(AiProviders.SelfHosted, authType: AiProviders.Bearer), Use(AiUse.RedactData, Guid.NewGuid()), options: new AiConnectionOptions());
        Assert.Equal("ai.use_not_allowed", result.Code);
        Assert.Empty(handler.Uris);
    }

    /// <summary>ADR 0090: the connection and the model must each allow pictures, on a cloud provider and in the bank. The stored secret is unreadable, as above.</summary>
    [Theory]
    [InlineData(AiProviders.AzureOpenAi, false, true, "ai.use_not_allowed")]
    [InlineData(AiProviders.AzureOpenAi, true, false, "ai.pictures_not_supported")]
    [InlineData(AiProviders.AzureOpenAi, true, true, "api.secret_unreadable")]
    [InlineData(AiProviders.SelfHosted, false, true, "ai.use_not_allowed")]
    [InlineData(AiProviders.SelfHosted, true, false, "ai.pictures_not_supported")]
    [InlineData(AiProviders.SelfHosted, true, true, "api.secret_unreadable")]
    [InlineData(AiProviders.CustomRest, true, true, "ai.pictures_not_supported")]
    public async Task Pictures_need_the_connections_permission_and_a_model_that_reads_them(string provider, bool allowed, bool reads, string code)
    {
        var use = Use(AiUse.ExtractFields);
        var key = await ConnectionAsync(provider, provider == AiProviders.CustomRest ? "https://ai.bank.example/x" : null, stored: "not-a-protected-value", pictures: reads,
            permissions: new AiConnectionPermissions(false, Workflow.ToString("D"), true, true, true, allowed), rest: provider == AiProviders.CustomRest ? (RestTemplate, "response", "X-Own-Key") : null);

        var (result, handler) = await AskAsync(key, use, body: ExtractFieldsStep.RequestBody("m-1", Fields, "", [[1, 2, 3, 4], [5, 6]]));

        Assert.Equal(code, result.Code);
        Assert.False(result.Retryable);
        Assert.Empty(handler.Uris);
        Assert.Empty(await AuditAsync(use));
    }

    [Fact]
    public async Task Pictures_that_leave_the_bank_are_counted_in_the_audit_and_a_bank_server_gets_them_unchanged()
    {
        var allowed = new AiConnectionPermissions(false, Workflow.ToString("D"), false, false, false, true);
        var use = Use(AiUse.ExtractFields);
        var body = ExtractFieldsStep.RequestBody("m-1", Fields, "", [[1, 2, 3, 4], [5, 6]]);

        var (azure, sent) = await AskAsync(await ConnectionAsync(pictures: true, permissions: allowed), use, body: body);
        Assert.True(azure.Ok, azure.Code);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(body)!["messages"], JsonNode.Parse(Assert.Single(sent.Bodies))!["messages"]));
        using var audit = JsonDocument.Parse((await AuditAsync(use))[0].Details);
        Assert.Equal((2, 6), (audit.RootElement.GetProperty("pictures").GetInt32(), audit.RootElement.GetProperty("pictureBytes").GetInt32()));
        Assert.DoesNotContain(Convert.ToBase64String([1, 2, 3, 4]), audit.RootElement.GetRawText(), StringComparison.Ordinal);

        var (local, unchanged) = await AskAsync(await ConnectionAsync(AiProviders.SelfHosted, pictures: true, permissions: allowed), Use(AiUse.ExtractFields), body: body);
        Assert.True(local.Ok, local.Code);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(body), JsonNode.Parse(Assert.Single(unchanged.Bodies))));
    }

    [Fact]
    public async Task A_request_that_leaves_the_bank_is_audited_before_it_is_sent_and_again_with_its_result()
    {
        var key = await ConnectionAsync();
        var use = Use(AiUse.ExtractFields);
        List<(string Action, string Details)> whileSending = [];

        var (result, _) = await AskAsync(key, use, _ =>
        {
            whileSending = AuditAsync(use).GetAwaiter().GetResult();
            return Good();
        });

        Assert.True(result.Ok, result.Code);
        Assert.Equal(AiModelClient.SentAction, Assert.Single(whileSending).Action);
        var rows = await AuditAsync(use);
        Assert.Equal([AiModelClient.SentAction, AiModelClient.AnsweredAction], rows.Select(r => r.Action));
        using var sent = JsonDocument.Parse(rows[0].Details);
        Assert.Equal((key, AiProviders.AzureOpenAi, "m-1", "EU Data Zone", "node-1"), (
            sent.RootElement.GetProperty("connection").GetString(), sent.RootElement.GetProperty("provider").GetString(), sent.RootElement.GetProperty("model").GetString(),
            sent.RootElement.GetProperty("processingLocation").GetString(), sent.RootElement.GetProperty("nodeId").GetString()));
        Assert.True(sent.RootElement.GetProperty("characters").GetInt32() > Marker.Length);
        using var answered = JsonDocument.Parse(rows[1].Details);
        Assert.Equal(("ok", 321), (answered.RootElement.GetProperty("code").GetString(), answered.RootElement.GetProperty("promptTokens").GetInt32()));
        Assert.All(rows, r => Assert.True(!r.Details.Contains(Marker, StringComparison.Ordinal) && !r.Details.Contains(Secret, StringComparison.Ordinal) && !r.Details.Contains("INV-1", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("filter-400", "ai.content_filtered", false, true)]
    [InlineData("filter-finish", "ai.content_filtered", false, true)]
    [InlineData("refusal", "ai.refused", false, true)]
    [InlineData("length", "ai.answer_truncated", false, false)]
    [InlineData("other-400", "api.client_error", false, false)]
    [InlineData("429", "api.rate_limited", true, false)]
    [InlineData("404", "ai.endpoint_not_found", false, false)]
    public async Task What_the_provider_answers_becomes_a_code_and_never_its_text(string answer, string code, bool retryable, bool declined)
    {
        var use = Use(AiUse.ExtractFields);
        var (result, handler) = await AskAsync(await ConnectionAsync(), use, _ => answer switch
        {
            "filter-400" => Json("""{ "error": { "code": "content_filter", "message": "PROVIDER-TEXT" } }""", HttpStatusCode.BadRequest),
            "filter-finish" => Json(Completion("", "content_filter")),
            "refusal" => Json(Completion("", refusal: "PROVIDER-TEXT")),
            "length" => Json(Completion("{ \"invoice", "length")),
            "other-400" => Json("""{ "error": { "code": "invalid_request", "message": "PROVIDER-TEXT" } }""", HttpStatusCode.BadRequest),
            "429" => Json("{}", HttpStatusCode.TooManyRequests),
            _ => Json("{}", HttpStatusCode.NotFound),
        });

        Assert.Equal((code, retryable, declined), (result.Code, result.Retryable, result.Declined));
        Assert.DoesNotContain("PROVIDER-TEXT", result.Message, StringComparison.Ordinal);
        Assert.Single(handler.Uris);
        var rows = await AuditAsync(use);
        Assert.Contains($"\"code\":\"{code}\"", rows[1].Details, StringComparison.Ordinal);
        Assert.DoesNotContain(rows, r => r.Details.Contains("PROVIDER-TEXT", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_older_api_connection_still_works_but_not_with_an_Azure_address()
    {
        async Task<string> Older(string baseUrl)
        {
            var key = $"old-{Guid.NewGuid():N}"[..20];
            using var scope = fixture.Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IVersoDbContext>();
            db.ApiConnections.Add(ApiConnection.Create(key, "Old", baseUrl, "/models", "None", "", "", "", 30, "tests", DateTimeOffset.UtcNow));
            await db.SaveChangesAsync(CancellationToken.None);
            return key;
        }

        var (ok, _) = await AskAsync(await Older("https://ai.bank.example/v1"), Use(AiUse.ExtractFields));
        Assert.True(ok.Ok, ok.Code);
        Assert.Null(ok.Provider);

        foreach (var cloud in new[] { "https://bank-ai.openai.azure.com/openai/v1", "https://eu.api.openai.com/v1", "https://api.anthropic.com/v1", "https://aiplatform.googleapis.com/v1", "https://bedrock-runtime.eu-central-1.amazonaws.com/v1" })
        {
            var (refused, handler) = await AskAsync(await Older(cloud), Use(AiUse.ExtractFields));
            Assert.Equal("ai.address_not_internal", refused.Code);
            Assert.Empty(handler.Uris);
        }
    }

    /// <summary>The Assistant and Suggest mappings each ask with their own permission; one doesn't stand in for the other.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task The_assistant_and_suggest_mappings_need_their_own_permission(bool mappings, bool assistant)
    {
        var key = await ConnectionAsync(permissions: new AiConnectionPermissions(false, "", mappings, assistant));
        var suggestion = MappingSuggestion.Create(key, "m-1", """["inv_no"]""", """["invoice.number"]""", "tests", DateTimeOffset.UtcNow);
        var question = Verso.Domain.Assistant.AssistantMessage.Create(null, key, "m-1", "Why?", "{}", "tests", DateTimeOffset.UtcNow);
        var handler = new ApiFetchTests.FakeHandler((r, _) => Task.FromResult(Json(Completion("""{ "mappings": [], "answer": "None failed.", "actions": [] }"""))));
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IVersoDbContext>();
        db.MappingSuggestions.Add(suggestion);
        db.AssistantMessages.Add(question);
        await db.SaveChangesAsync(CancellationToken.None);

        await new MappingSuggestionRunner(db, Protector, new HttpAiChatSender(() => handler), new ApiConnectionOptions(), TimeProvider.System, ai: CloudOn).RunAsync(suggestion.Id, CancellationToken.None);
        await new AssistantRunner(db, Protector, new HttpAiChatSender(() => handler), new ApiConnectionOptions(), TimeProvider.System, ai: CloudOn).RunAsync(question.Id, CancellationToken.None);

        Assert.Equal(mappings ? null : "ai.use_not_allowed", suggestion.Code);
        Assert.Equal(assistant ? null : "ai.use_not_allowed", question.Code);
        Assert.Single(handler.Uris);
        var audited = await db.AuditEntries.AsNoTracking().Where(a => a.Action == AiModelClient.SentAction && (a.EntityId == suggestion.Id.ToString() || a.EntityId == question.Id.ToString())).SingleAsync();
        Assert.Equal((mappings ? suggestion.Id : question.Id).ToString(), audited.EntityId);
    }

    [Theory]
    [InlineData("https://203.0.113.7/v1", "ai.address_not_internal")] // a public (documentation) address, refused before any connection is made
    [InlineData("https://[2001:db8::7]/v1", "ai.address_not_internal")]
    [InlineData("https://169.254.1.1/v1", "api.blocked_address")]
    public async Task The_real_sender_refuses_a_server_outside_the_bank(string address, string code)
    {
        foreach (var provider in AiProviders.Local)
        {
            var key = await ConnectionAsync(provider, address, rest: (RestTemplate, "response", "X-Own-Key"));
            using var scope = fixture.Factory.Services.CreateScope();
            var client = new AiModelClient(scope.ServiceProvider.GetRequiredService<IVersoDbContext>(), Protector, new HttpAiChatSender(), new ApiConnectionOptions(), new AiConnectionOptions(), TimeProvider.System);

            var result = await client.AskAsync(key, "m-1", Body(AiUse.ExtractFields, "m-1"), Use(AiUse.ExtractFields), 1024, TimeSpan.FromSeconds(5), CancellationToken.None);

            Assert.Equal(code, result.Code);
            Assert.False(result.Retryable);
        }
    }
}
