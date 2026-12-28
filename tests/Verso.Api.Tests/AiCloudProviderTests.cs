using System.Net;
using System.Security.Cryptography;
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
/// OpenAI, Anthropic, Google Gemini and AWS Bedrock (ADR 0088): the exact request each gets, how its answers become Verso's codes, and that nothing is
/// decrypted or sent without the bank's approval of that provider. All HTTP is faked: no provider was ever called.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class AiCloudProviderTests(MigratedDatabaseFixture fixture)
{
    private const string Secret = "cl0ud-s3cret-marker";
    private const string Marker = "Total 12.50 for Kestrel";
    private const string Good = """{ "invoiceNumber": "INV-1" }""";
    private static readonly AesGcmSecretProtector Protector = new(AesGcmSecretProtector.GenerateKey());
    private static readonly Guid Workflow = Guid.NewGuid();
    private static readonly string[] Providers = [AiProviders.OpenAi, AiProviders.Anthropic, AiProviders.GoogleGemini, AiProviders.AwsBedrock];
    private static readonly AiConnectionOptions Approved = new() { CloudEnabled = true, CloudProviders = AiProviders.Cloud };

    private static readonly IReadOnlyList<ExtractField> Fields =
        [new("invoiceNumber", "text", true), new("maxItems", "number", false), new("lines", "list", false, [new("amount", "number", true)])];

    private static string Model(string provider) => provider switch
    {
        AiProviders.OpenAi => "gpt-5", AiProviders.Anthropic => "claude-sonnet-5-6", AiProviders.GoogleGemini => "gemini-2.5-flash", _ => "eu.amazon.nova-pro-v1:0",
    };

    private static string Body(string feature, string model) => feature switch
    {
        AiUse.ExtractFields => ExtractFieldsStep.RequestBody(model, Fields, Marker),
        AiUse.ClassifyDocument => ClassifyDocumentStep.RequestBody(model, [new("invoice", "An invoice"), new("letter", "")], Marker),
        AiUse.DraftText => DraftTextStep.RequestBody(model, "Write a note.", [new("total", Marker)], 50),
        AiUse.SuggestMappings => MappingSuggest.RequestBody(model, ["inv_no"], ["invoice.number"]),
        _ => AssistantPrompt.RequestBody(model, "{}", [("Before?", "Yes.")], Marker),
    };

    private static AiUse Use(string feature = AiUse.ExtractFields) => new(feature, "Execution", Guid.NewGuid().ToString(), Workflow, "node-1", 0);

    private static HttpResponseMessage Json(string body, int status = 200) => new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>A good or stopped answer in the provider's own form.</summary>
    private static string Answer(string provider, string text = Good, string? stop = null) => provider switch
    {
        AiProviders.OpenAi => JsonSerializer.Serialize(new { choices = new[] { new { finish_reason = stop ?? "stop", message = new { content = text } } }, usage = new { prompt_tokens = 321, completion_tokens = 45 } }),
        AiProviders.Anthropic => JsonSerializer.Serialize(new { content = new object[] { new { type = "thinking", thinking = "", signature = "x" }, new { type = "text", text } }, stop_reason = stop ?? "end_turn", usage = new { input_tokens = 321, output_tokens = 45 } }),
        AiProviders.GoogleGemini => JsonSerializer.Serialize(new { candidates = new[] { new { content = new { role = "model", parts = new object[] { new { text = "hidden", thought = true }, new { text } } }, finishReason = stop ?? "STOP" } }, usageMetadata = new { promptTokenCount = 321, candidatesTokenCount = 45 } }),
        _ => JsonSerializer.Serialize(new { output = new { message = new { role = "assistant", content = new object[] { new { reasoningContent = new { } }, new { text } } } }, stopReason = stop ?? "end_turn", usage = new { inputTokens = 321, outputTokens = 45 } }),
    };

    private async Task<string> ConnectionAsync(string provider, string kind = AiProviders.Standard, string? address = null, bool largeForms = false, string? stored = null, string? secret = null, AiConnectionPermissions? permissions = null)
    {
        var key = $"ai-{Guid.NewGuid():N}"[..20];
        var now = DateTimeOffset.UtcNow;
        var content = new AiConnectionContent(
            "AI " + key, address ?? provider switch { AiProviders.Anthropic => "us", AiProviders.AwsBedrock => "eu-central-1", _ => "eu" }, AiProviders.AuthTypes(provider)[0],
            provider == AiProviders.GoogleGemini ? "bank-ai-prod" : "",
            provider switch { AiProviders.GoogleGemini => "verso@bank-ai-prod.iam.gserviceaccount.com", AiProviders.AwsBedrock => "AKIAIOSFODNN7EXAMPLE", _ => "" },
            JsonSerializer.Serialize(new[] { new { name = Model(provider), label = "", kind, largeForms, pictures = true } }), "saved location");
        var connection = AiConnection.Create(key, provider, content, permissions ?? new AiConnectionPermissions(false, Workflow.ToString("D"), true, true), "tests", now);
        connection.SetSecret(stored ?? Protector.Protect(secret ?? (provider == AiProviders.GoogleGemini ? Pem.Value : Secret), AiConnectionContexts.For(key)), "tests", now);
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IVersoDbContext>();
        db.AiConnections.Add(connection);
        await db.SaveChangesAsync(CancellationToken.None);
        return key;
    }

    private static readonly Lazy<string> Pem = new(() =>
    {
        using var rsa = RSA.Create(2048);
        return rsa.ExportPkcs8PrivateKeyPem();
    });

    private async Task<(AiExtractResult Result, ApiFetchTests.FakeHandler Handler)> AskAsync(string provider, string key, AiUse use, Func<HttpResponseMessage>? respond = null, AiConnectionOptions? options = null, string? body = null)
    {
        var handler = new ApiFetchTests.FakeHandler((request, _) => Task.FromResult(request.RequestUri!.Host == "oauth2.googleapis.com" ? Json("""{ "access_token": "tok-1" }""") : respond?.Invoke() ?? Json(Answer(provider))));
        using var scope = fixture.Factory.Services.CreateScope();
        var client = new AiModelClient(scope.ServiceProvider.GetRequiredService<IVersoDbContext>(), Protector, new HttpAiChatSender(() => handler), new ApiConnectionOptions(), options ?? Approved, TimeProvider.System);
        var result = await client.AskAsync(key, Model(provider), body ?? Body(use.Feature, Model(provider)), use, 64 * 1024, TimeSpan.FromSeconds(20), CancellationToken.None);
        return (result, handler);
    }

    private async Task<List<(string Action, string Details)>> AuditAsync(AiUse use)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var rows = await scope.ServiceProvider.GetRequiredService<IVersoDbContext>().AuditEntries.AsNoTracking()
            .Where(a => a.EntityId == use.EntityId).OrderBy(a => a.OccurredAt).Select(a => new { a.Action, a.Details }).ToListAsync();
        return [.. rows.Select(r => (r.Action, r.Details ?? ""))];
    }

    [Theory]
    [InlineData(AiProviders.OpenAi, """[{ "type": "image_url", "image_url": { "url": "data:image/png;base64,+/v7" } }, { "type": "text", "text": "TEXT" }]""")]
    [InlineData(AiProviders.Anthropic, """[{ "type": "image", "source": { "type": "base64", "media_type": "image/png", "data": "+/v7" } }, { "type": "text", "text": "TEXT" }]""")]
    [InlineData(AiProviders.GoogleGemini, """[{ "inlineData": { "mimeType": "image/png", "data": "+/v7" } }, { "text": "TEXT" }]""")]
    [InlineData(AiProviders.AwsBedrock, """[{ "image": { "format": "png", "source": { "bytes": "+/v7" } } }, { "text": "TEXT" }]""")]
    public async Task Each_provider_gets_a_picture_in_its_own_form_before_the_text(string provider, string expected)
    {
        var key = await ConnectionAsync(provider, permissions: new AiConnectionPermissions(false, Workflow.ToString("D"), false, false, false, true));

        var (result, handler) = await AskAsync(provider, key, Use(), body: ExtractFieldsStep.RequestBody(Model(provider), Fields, "Page two", [[0xFB, 0xFB, 0xFB]]));

        Assert.True(result.Ok, result.Code);
        var gemini = provider == AiProviders.GoogleGemini;
        var user = JsonNode.Parse(handler.Bodies[^1])![gemini ? "contents" : "messages"]!.AsArray().Single(m => m!["role"]!.GetValue<string>() == "user")!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected.Replace("TEXT", "<document>\\nPage two\\n</document>", StringComparison.Ordinal)), user[gemini ? "parts" : "content"]), user.ToJsonString());
        Assert.Contains("\"+/v7\"", handler.Bodies[^1].Replace(AiRequestForm.PicturePrefix, "", StringComparison.Ordinal), StringComparison.Ordinal); // + written as it is, not as six characters
    }

    public static TheoryData<string, string> Every()
    {
        var data = new TheoryData<string, string>();
        foreach (var provider in Providers)
        {
            foreach (var feature in new[] { AiUse.ExtractFields, AiUse.ClassifyDocument, AiUse.DraftText, AiUse.SuggestMappings, AiUse.Assistant })
            {
                data.Add(provider, feature);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Every))]
    public async Task Each_provider_gets_the_same_question_in_its_own_form(string provider, string feature)
    {
        foreach (var kind in new[] { AiProviders.Standard, AiProviders.Reasoning })
        {
            var (result, handler) = await AskAsync(provider, await ConnectionAsync(provider, kind), Use(feature));

            Assert.True(result.Ok, result.Code);
            Assert.Equal((provider, 321, 45), (result.Provider, result.PromptTokens, result.AnswerTokens));
            Assert.Equal("INV-1", result.Answer!.Value.GetProperty("invoiceNumber").GetString()); // hidden reasoning is never part of the answer
            var request = handler.Requests[^1];
            Assert.Equal(provider switch
            {
                AiProviders.OpenAi => "https://eu.api.openai.com/v1/chat/completions",
                AiProviders.Anthropic => "https://api.anthropic.com/v1/messages",
                AiProviders.GoogleGemini => "https://aiplatform.eu.rep.googleapis.com/v1/projects/bank-ai-prod/locations/eu/publishers/google/models/gemini-2.5-flash:generateContent",
                _ => "https://bedrock-runtime.eu-central-1.amazonaws.com/model/eu.amazon.nova-pro-v1%3A0/converse",
            }, handler.Uris[^1]);

            var chat = JsonNode.Parse(Body(feature, Model(provider)))!.AsObject();
            var said = chat["messages"]!.AsArray().Select(m => (Role: m!["role"]!.GetValue<string>(), Text: m["content"]!.GetValue<string>())).ToList();
            var turns = said.Where(m => m.Role != "system").ToList();
            var limit = chat["max_tokens"]!.GetValue<int>() + (kind == AiProviders.Reasoning ? AiRequestForm.ReasoningAllowance : 0);
            var temperature = kind == AiProviders.Standard;
            var sent = JsonNode.Parse(handler.Bodies[^1])!.AsObject();
            Assert.DoesNotContain("\"maxItems\":1", handler.Bodies[^1], StringComparison.Ordinal);
            JsonNode Turns(Func<string, string> role, string part, Func<string, JsonNode> text) =>
                new JsonArray([.. turns.Select(t => (JsonNode)new JsonObject { ["role"] = role(t.Role), [part] = text(t.Text) })]);
            JsonNode Part(string text) => new JsonArray(new JsonObject { ["text"] = text });

            switch (provider)
            {
                case AiProviders.OpenAi:
                    Assert.Equal("Bearer " + Secret, request.Headers.Authorization!.ToString());
                    Assert.True(JsonNode.DeepEquals(chat["messages"], sent["messages"]));
                    Assert.False(sent["store"]!.GetValue<bool>());
                    Assert.Equal((limit, temperature), (sent["max_completion_tokens"]!.GetValue<int>(), sent.ContainsKey("temperature")));
                    break;
                case AiProviders.Anthropic:
                    Assert.Equal((Secret, "2026-10-21"), (request.Headers.GetValues("x-api-key").Single(), request.Headers.GetValues("anthropic-version").Single()));
                    Assert.Equal(["inference_geo", "max_tokens", "messages", "model", "output_config", "system"], sent.Select(p => p.Key).Order(StringComparer.Ordinal)); // so never a temperature
                    Assert.Equal(("us", limit, Model(provider), said[0].Text), (sent["inference_geo"]!.GetValue<string>(), sent["max_tokens"]!.GetValue<int>(), sent["model"]!.GetValue<string>(), sent["system"]!.GetValue<string>()));
                    Assert.True(JsonNode.DeepEquals(Turns(r => r, "content", t => t), sent["messages"]));
                    Assert.Equal("json_schema", sent["output_config"]!["format"]!["type"]!.GetValue<string>());
                    Assert.False(sent["output_config"]!["format"]!["schema"]!["additionalProperties"]!.GetValue<bool>());
                    break;
                case AiProviders.GoogleGemini:
                    Assert.Equal("Bearer tok-1", request.Headers.Authorization!.ToString());
                    Assert.True(JsonNode.DeepEquals(Part(said[0].Text), sent["systemInstruction"]!["parts"]));
                    Assert.True(JsonNode.DeepEquals(Turns(r => r == "assistant" ? "model" : r, "parts", Part), sent["contents"]));
                    var config = sent["generationConfig"]!.AsObject();
                    Assert.Equal((limit, temperature, "application/json"), (config["maxOutputTokens"]!.GetValue<int>(), config.ContainsKey("temperature"), config["responseMimeType"]!.GetValue<string>()));
                    Assert.Equal("OBJECT", config["responseSchema"]!["type"]!.GetValue<string>());
                    Assert.DoesNotContain("additionalProperties", handler.Bodies[^1], StringComparison.Ordinal);
                    break;
                default:
                    Assert.StartsWith("AWS4-HMAC-SHA256 Credential=AKIAIOSFODNN7EXAMPLE/", request.Headers.GetValues("Authorization").Single(), StringComparison.Ordinal);
                    Assert.Contains("/eu-central-1/bedrock/aws4_request", request.Headers.GetValues("Authorization").Single(), StringComparison.Ordinal);
                    Assert.True(JsonNode.DeepEquals(Part(said[0].Text), sent["system"]));
                    Assert.True(JsonNode.DeepEquals(Turns(r => r, "content", Part), sent["messages"]));
                    Assert.Equal((limit, temperature), (sent["inferenceConfig"]!["maxTokens"]!.GetValue<int>(), sent["inferenceConfig"]!.AsObject().ContainsKey("temperature")));
                    var format = sent["outputConfig"]!["textFormat"]!["structure"]!["jsonSchema"]!;
                    Assert.Equal(chat["response_format"]!["json_schema"]!["name"]!.GetValue<string>(), format["name"]!.GetValue<string>());
                    Assert.Equal("object", JsonNode.Parse(format["schema"]!.GetValue<string>())!["type"]!.GetValue<string>()); // the schema is a string there
                    break;
            }

            Assert.DoesNotContain(handler.Bodies, b => b.Contains(Secret, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Gemini_gets_its_own_schema_form_and_keeps_every_field()
    {
        var (_, handler) = await AskAsync(AiProviders.GoogleGemini, await ConnectionAsync(AiProviders.GoogleGemini), Use());

        var expected = JsonNode.Parse("""
            { "type": "OBJECT", "required": ["invoiceNumber", "maxItems", "lines"], "properties": {
              "invoiceNumber": { "type": "STRING", "nullable": true }, "maxItems": { "type": "NUMBER", "nullable": true },
              "lines": { "type": "ARRAY", "nullable": true, "items": { "type": "OBJECT", "required": ["amount"], "properties": { "amount": { "type": "NUMBER", "nullable": true } } } } } }
            """);
        var sent = JsonNode.Parse(handler.Bodies[^1])!["generationConfig"]!["responseSchema"];
        Assert.True(JsonNode.DeepEquals(expected, sent), sent!.ToJsonString());
    }

    [Fact]
    public async Task Google_signs_in_with_a_statement_signed_by_the_account_and_never_sends_the_key()
    {
        var key = await ConnectionAsync(AiProviders.GoogleGemini);
        var (_, handler) = await AskAsync(AiProviders.GoogleGemini, key, Use());

        Assert.Equal("https://oauth2.googleapis.com/token", handler.Uris[0]);
        var form = handler.Bodies[0].Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
        Assert.Equal("urn:ietf:params:oauth:grant-type:jwt-bearer", form["grant_type"]);
        var parts = form["assertion"].Split('.');
        static byte[] Decode(string s) => Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/').PadRight((s.Length + 3) / 4 * 4, '='));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(Pem.Value);
        Assert.True(rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Decode(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        using var claims = JsonDocument.Parse(Decode(parts[1]));
        Assert.Equal(("verso@bank-ai-prod.iam.gserviceaccount.com", "https://oauth2.googleapis.com/token", AiProviders.GoogleScope), (
            claims.RootElement.GetProperty("iss").GetString(), claims.RootElement.GetProperty("aud").GetString(), claims.RootElement.GetProperty("scope").GetString()));

        var (unusable, none) = await AskAsync(AiProviders.GoogleGemini, await ConnectionAsync(AiProviders.GoogleGemini, secret: "not a key"), Use());
        Assert.Equal("api.token_failed", unusable.Code);
        Assert.Empty(none.Uris);
    }

    /// <summary>The stored secret is unreadable, so any refusal but "secret unreadable" also proves it was not needed.</summary>
    [Theory]
    [InlineData("not-approved", "ai.provider_not_enabled")]
    [InlineData("cloud-off", "ai.cloud_disabled")]
    [InlineData("no-permission", "ai.use_not_allowed")]
    [InlineData("all-workflows", "ai.use_not_allowed")]
    [InlineData("bad-location", "api.bad_request")]
    [InlineData("nothing-wrong", "api.secret_unreadable")]
    public async Task Each_control_holds_for_each_provider_before_the_secret_and_sends_nothing(string control, string code)
    {
        foreach (var provider in Providers)
        {
            var key = await ConnectionAsync(provider, address: control == "bad-location" ? "evil.example" : null, stored: "not-a-protected-value", permissions: control switch
            {
                "no-permission" => new AiConnectionPermissions(false, "", true, true),
                "all-workflows" => new AiConnectionPermissions(true, "", true, true),
                _ => null,
            });
            var options = control switch
            {
                "not-approved" => new AiConnectionOptions { CloudEnabled = true, CloudProviders = [.. AiProviders.Cloud.Where(p => p != provider)] },
                "cloud-off" => new AiConnectionOptions { CloudProviders = AiProviders.Cloud },
                _ => Approved,
            };
            var uses = control is "not-approved" or "cloud-off" ? new[] { Use(), Use(AiUse.TestConnection) } : [Use()]; // a test needs the bank's approval too
            foreach (var use in uses)
            {
                var (result, handler) = await AskAsync(provider, key, use, options: options, body: Body(AiUse.ExtractFields, Model(provider)));
                Assert.Equal((provider, code, false), (provider, result.Code, result.Retryable));
                Assert.Empty(handler.Uris);
                Assert.Empty(await AuditAsync(use));
            }
        }
    }

    [Fact]
    public async Task Claude_and_bedrock_take_sixteen_values_that_may_be_empty_unless_the_model_takes_large_forms()
    {
        // A list counts as one value and each of its columns as another.
        string Form(int plain) => ExtractFieldsStep.RequestBody("m", [.. Enumerable.Range(1, plain).Select(i => new ExtractField($"f{i}", "text", false)), new("lines", "list", false, [new("a", "text", false), new("b", "text", false)])], Marker);
        foreach (var provider in Providers)
        {
            var limited = provider is AiProviders.Anthropic or AiProviders.AwsBedrock;
            var key = await ConnectionAsync(provider);
            Assert.True((await AskAsync(provider, key, Use(), body: Form(13))).Result.Ok);
            var (result, handler) = await AskAsync(provider, key, Use(), body: Form(14));
            Assert.Equal(limited ? "ai.schema_too_large" : null, result.Code);
            Assert.Equal(limited, handler.Uris.Count == 0);
            Assert.True((await AskAsync(provider, await ConnectionAsync(provider, largeForms: true), Use(), body: Form(14))).Result.Ok);
        }
    }

    [Fact]
    public async Task The_audit_names_the_provider_and_where_that_model_is_processed()
    {
        foreach (var (provider, location) in new[] { (AiProviders.OpenAi, "Europe"), (AiProviders.Anthropic, "United States"), (AiProviders.GoogleGemini, "EU"), (AiProviders.AwsBedrock, "EU") })
        {
            var use = Use();
            await AskAsync(provider, await ConnectionAsync(provider), use);
            var rows = await AuditAsync(use);
            Assert.Equal([AiModelClient.SentAction, AiModelClient.AnsweredAction], rows.Select(r => r.Action));
            using var sent = JsonDocument.Parse(rows[0].Details);
            Assert.Equal((provider, location), (sent.RootElement.GetProperty("provider").GetString(), sent.RootElement.GetProperty("processingLocation").GetString()));
            Assert.All(rows, r => Assert.True(!r.Details.Contains(Marker, StringComparison.Ordinal) && !r.Details.Contains(Secret, StringComparison.Ordinal)));
        }
    }

    [Theory]
    [InlineData(AiProviders.OpenAi, "content_filter", "ai.content_filtered", false)]
    [InlineData(AiProviders.OpenAi, "length", "ai.answer_truncated", false)]
    [InlineData(AiProviders.Anthropic, "refusal", "ai.refused", false)]
    [InlineData(AiProviders.Anthropic, "max_tokens", "ai.answer_truncated", false)]
    [InlineData(AiProviders.Anthropic, "schema_enforcement_failed", "ai.bad_answer", true)]
    [InlineData(AiProviders.Anthropic, "something_new", "ai.bad_answer", false)]
    [InlineData(AiProviders.GoogleGemini, "SAFETY", "ai.content_filtered", false)]
    [InlineData(AiProviders.GoogleGemini, "FINISH_REASON_SPII", "ai.content_filtered", false)]
    [InlineData(AiProviders.GoogleGemini, "BLOCKLIST", "ai.content_filtered", false)]
    [InlineData(AiProviders.GoogleGemini, "PROHIBITED_CONTENT", "ai.content_filtered", false)]
    [InlineData(AiProviders.GoogleGemini, "RECITATION", "ai.content_filtered", false)]
    [InlineData(AiProviders.GoogleGemini, "FINISH_REASON_MAX_TOKENS", "ai.answer_truncated", false)]
    [InlineData(AiProviders.GoogleGemini, "FINISH_REASON_STOP", null, false)]
    [InlineData(AiProviders.GoogleGemini, "SOMETHING_NEW", "ai.bad_answer", false)]
    [InlineData(AiProviders.AwsBedrock, "content_filtered", "ai.content_filtered", false)]
    [InlineData(AiProviders.AwsBedrock, "guardrail_intervened", "ai.content_filtered", false)]
    [InlineData(AiProviders.AwsBedrock, "max_tokens", "ai.answer_truncated", false)]
    [InlineData(AiProviders.AwsBedrock, "malformed_model_output", "ai.bad_answer", true)]
    [InlineData(AiProviders.AwsBedrock, "something_new", "ai.bad_answer", false)]
    public async Task Why_a_model_stopped_becomes_a_code_even_when_there_is_a_usable_text(string provider, string stop, string? code, bool retryable)
    {
        var (result, handler) = await AskAsync(provider, await ConnectionAsync(provider), Use(), () => Json(Answer(provider, stop: stop)));

        Assert.Equal((code, retryable, 321), (result.Code, result.Retryable, result.PromptTokens));
        Assert.Equal(provider == AiProviders.GoogleGemini ? 2 : 1, handler.Uris.Count); // the client itself never tries again
    }

    [Theory]
    [InlineData(AiProviders.GoogleGemini, 200, """{ "promptFeedback": { "blockReason": "SAFETY" } }""", "ai.content_filtered", false)]
    [InlineData(AiProviders.GoogleGemini, 200, """{ "candidates": [ { "finishReason": "STOP" } ] }""", "ai.bad_answer", false)]
    [InlineData(AiProviders.GoogleGemini, 400, """{ "error": { "code": 400, "message": "The specified schema produces a constraint that has too many states for serving. TEXT", "status": "INVALID_ARGUMENT" } }""", "ai.schema_too_large", false)]
    [InlineData(AiProviders.Anthropic, 200, "[]", "ai.bad_answer", false)]
    [InlineData(AiProviders.Anthropic, 200, """{ "stop_reason": "end_turn", "content": [] }""", "ai.bad_answer", false)]
    [InlineData(AiProviders.Anthropic, 400, """{ "type": "error", "error": { "type": "invalid_request_error", "message": "TEXT" } }""", "api.client_error", false)]
    [InlineData(AiProviders.Anthropic, 529, "{}", "api.server_error", true)]
    [InlineData(AiProviders.AwsBedrock, 400, """{ "message": "TEXT" }""", "api.client_error", false)]
    [InlineData(AiProviders.AwsBedrock, 403, "{}", "api.unauthorized", false)]
    [InlineData(AiProviders.AwsBedrock, 408, "{}", "api.server_error", true)]
    [InlineData(AiProviders.AwsBedrock, 424, "{}", "api.server_error", true)]
    [InlineData(AiProviders.AwsBedrock, 429, "{}", "api.rate_limited", true)]
    [InlineData(AiProviders.AwsBedrock, 503, "{}", "api.server_error", true)]
    [InlineData(AiProviders.OpenAi, 408, "{}", "api.client_error", false)]
    public async Task Other_answers_become_a_code_and_never_the_providers_text(string provider, int status, string body, string code, bool retryable)
    {
        var (result, _) = await AskAsync(provider, await ConnectionAsync(provider), Use(), () => Json(body, status));

        Assert.Equal((code, retryable), (result.Code, result.Retryable));
        Assert.DoesNotContain("TEXT", result.Message, StringComparison.Ordinal);
    }
}
