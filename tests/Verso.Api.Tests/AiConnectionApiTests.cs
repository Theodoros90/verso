using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Verso.Application;
using Verso.Application.Connections;
using Verso.Application.Mail;
using Verso.Infrastructure.Connections;

namespace Verso.Api.Tests;

/// <summary>AI connections (ADR 0087): administrators only, a write-only encrypted secret, the provider fixed, safe defaults per provider, audited, tested by the Worker (fake HTTP).</summary>
[Collection(ApiTestGroup.Name)]
public sealed class AiConnectionApiTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private const string Secret = "ai-key-not-real-0123";
    private const string Address = "https://ai.private-office.example/v1";
    private static readonly object[] Models = [new { name = "m-1", label = "Small", kind = "standard" }, new { name = "m-2", label = "", kind = "reasoning" }];
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose() => _client.Dispose();

    private static string UniqueKey() => $"ai-{Guid.NewGuid():N}"[..20];

    private static Dictionary<string, object?> Body(string key, bool azure = false) => new()
    {
        ["key"] = key, ["name"] = "AI " + key, ["provider"] = azure ? "azure-openai" : "self-hosted", ["address"] = azure ? "Bank-AI.openai.azure.com" : Address,
        ["authType"] = "api-key", ["secret"] = Secret, ["models"] = Models, ["processingLocation"] = azure ? "EU Data Zone" : null,
    };

    private async Task<JsonElement> CreateAsync(object body)
    {
        using var response = await _client.PostAsJsonAsync("/api/v1/ai-connections", body);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await ExecutionTestKit.ReadAsync(response);
    }

    private static async Task<HashSet<string>> ErrorsAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        return [.. (await ExecutionTestKit.ReadAsync(response)).GetProperty("errors").EnumerateObject().Select(e => e.Name)];
    }

    private async Task<Guid> WorkflowIdAsync()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync();
        return await Kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == key).Select(w => w.Id).SingleAsync());
    }

    [Fact]
    public async Task A_self_hosted_connection_allows_everything_and_a_cloud_one_nothing_until_an_administrator_says_so()
    {
        var local = await CreateAsync(Body(UniqueKey()));
        Assert.True(local.GetProperty("allWorkflows").GetBoolean() && local.GetProperty("allowMappings").GetBoolean() && local.GetProperty("allowAssistant").GetBoolean() && local.GetProperty("allowPrompts").GetBoolean() && local.GetProperty("allowPictures").GetBoolean() && local.GetProperty("allowChecks").GetBoolean());

        var cloud = await CreateAsync(Body(UniqueKey(), azure: true));
        Assert.True(local.GetProperty("allowTemplateText").GetBoolean());
        Assert.False(cloud.GetProperty("allowTemplateText").GetBoolean());
        Assert.False(cloud.GetProperty("allowChecks").GetBoolean() || cloud.GetProperty("allowPictures").GetBoolean() || cloud.GetProperty("allowPrompts").GetBoolean() || cloud.GetProperty("allWorkflows").GetBoolean() || cloud.GetProperty("allowMappings").GetBoolean() || cloud.GetProperty("allowAssistant").GetBoolean());
        Assert.Empty(cloud.GetProperty("workflows").EnumerateArray());
        Assert.Equal("bank-ai.openai.azure.com", cloud.GetProperty("address").GetString());
        Assert.Equal("EU Data Zone", cloud.GetProperty("processingLocation").GetString());
    }

    [Fact]
    public async Task The_secret_is_stored_encrypted_and_stays_out_of_answers_options_and_audit()
    {
        var key = UniqueKey();
        var created = await CreateAsync(Body(key));

        Assert.True(created.GetProperty("hasSecret").GetBoolean());
        Assert.DoesNotContain(Secret, created.GetRawText(), StringComparison.Ordinal);
        var stored = await Kit.WithDbAsync(db => db.AiConnections.AsNoTracking().SingleAsync(c => c.Key == key));
        Assert.DoesNotContain(Secret, stored.SecretProtected!, StringComparison.Ordinal);

        using var author = fixture.Factory.CreateClientAs("dev.workflow-author");
        var option = (await author.GetFromJsonAsync<JsonElement>("/api/v1/ai-connection-options")).EnumerateArray().Single(o => o.GetProperty("key").GetString() == key);
        Assert.Equal(["m-1", "m-2"], option.GetProperty("models").EnumerateArray().Select(m => m.GetProperty("name").GetString()));
        Assert.DoesNotContain("private-office", option.GetRawText(), StringComparison.Ordinal);

        var audits = await Kit.WithDbAsync(db => db.AuditEntries.AsNoTracking().Where(a => a.Details!.Contains(key)).Select(a => new { a.Action, a.Details }).ToListAsync());
        Assert.Equal(new HashSet<string> { "AiConnectionCreated", "AiConnectionPermissionsChanged", "AiConnectionSecretChanged" }, audits.Select(a => a.Action).ToHashSet());
        Assert.All(audits, a => Assert.True(!a.Details!.Contains(Secret, StringComparison.Ordinal) && !a.Details.Contains("private-office", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Bad_input_is_named_field_by_field()
    {
        async Task<HashSet<string>> With(bool azure, params (string Name, object? Value)[] changes)
        {
            var body = Body(UniqueKey(), azure);
            foreach (var (name, value) in changes)
            {
                body[name] = value;
            }

            using var response = await _client.PostAsJsonAsync("/api/v1/ai-connections", body);
            return await ErrorsAsync(response);
        }

        Assert.Equal(["provider"], await With(false, ("provider", "mistral")));
        Assert.Equal(["address"], await With(false, ("address", "https://bank-ai.openai.azure.com/openai/v1")));
        Assert.Equal(["address"], await With(true, ("address", Address)));
        Assert.Equal(["processingLocation"], await With(true, ("processingLocation", " ")));
        Assert.Equal(["allWorkflows"], await With(true, ("allWorkflows", true)));
        Assert.Equal(["authType"], await With(true, ("authType", "none"), ("secret", null)));
        Assert.Equal(["clientId", "tenantId"], (await With(true, ("authType", "entra"))).Order());
        Assert.Equal(["secret"], await With(false, ("secret", null)));
        Assert.Equal(["models"], await With(false, ("models", Array.Empty<object>())));
        Assert.Equal(["models"], await With(false, ("models", new[] { Models[0], Models[0] })));
        Assert.Equal(["workflowIds"], await With(false, ("workflowIds", new[] { Guid.NewGuid() })));
    }

    [Fact]
    public async Task A_custom_rest_endpoint_keeps_its_request_and_the_other_local_providers_ignore_one()
    {
        const string template = """{ "messages": "{{messages}}" }""";
        Dictionary<string, object?> Rest(string provider = "custom-rest")
        {
            var body = Body(UniqueKey());
            (body["provider"], body["address"], body["clientId"], body["requestTemplate"], body["answerPath"]) = (provider, "https://ai.private-office.example/ask", "X-Own-Key", template, "reply.text");
            return body;
        }

        var rest = Rest();
        var created = await CreateAsync(rest);
        Assert.Equal((template, "reply.text", "X-Own-Key"), (created.GetProperty("requestTemplate").GetString(), created.GetProperty("answerPath").GetString(), created.GetProperty("clientId").GetString()));
        Assert.True(created.GetProperty("allWorkflows").GetBoolean() && created.GetProperty("allowAssistant").GetBoolean());

        (rest["requestTemplate"], rest["secret"]) = ("""{ "chat": "{{messages}}" }""", null);
        var id = created.GetProperty("id").GetGuid();
        using var saved = await _client.PutAsJsonAsync($"/api/v1/ai-connections/{id}", rest);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var updated = await Kit.WithDbAsync(db => db.AuditEntries.AsNoTracking().Where(a => a.Action == "AiConnectionUpdated" && a.EntityId == id.ToString()).SingleAsync());
        Assert.Equal(["requestTemplate"], JsonDocument.Parse(updated.Details!).RootElement.GetProperty("changed").EnumerateArray().Select(c => c.GetString()));

        foreach (var provider in new[] { "ollama", "vllm" })
        {
            var other = await CreateAsync(Rest(provider));
            Assert.Equal((provider, "", "", ""), (other.GetProperty("provider").GetString(), other.GetProperty("requestTemplate").GetString(), other.GetProperty("answerPath").GetString(), other.GetProperty("clientId").GetString()));
            Assert.True(other.GetProperty("allWorkflows").GetBoolean());
        }

        var bad = Rest();
        (bad["requestTemplate"], bad["answerPath"], bad["clientId"]) = ("{}", "a b", "Host");
        using var refused = await _client.PostAsJsonAsync("/api/v1/ai-connections", bad);
        Assert.Equal(["answerPath", "clientId", "requestTemplate"], (await ErrorsAsync(refused)).Order());
    }

    private static Dictionary<string, object?> CloudBody(string provider, string address, string authType, string secret, string model, string? project = null, string? clientId = null) => new()
    {
        ["key"] = UniqueKey(), ["name"] = "Cloud " + provider, ["provider"] = provider, ["address"] = address, ["authType"] = authType, ["secret"] = secret,
        ["tenantId"] = project, ["clientId"] = clientId, ["models"] = new[] { new { name = model, label = "", kind = "reasoning", largeForms = true } },
    };

    private static Dictionary<string, object?> Bedrock(string model = "eu.anthropic.claude-sonnet-5-6") => CloudBody("aws-bedrock", "eu-central-1", "access-key", Secret, model, clientId: "AKIAIOSFODNN7EXAMPLE");

    private static (string File, string Pem) GoogleKey(int bits = 2048)
    {
        using var rsa = System.Security.Cryptography.RSA.Create(bits);
        var pem = rsa.ExportPkcs8PrivateKeyPem();
        return (JsonSerializer.Serialize(new { type = "service_account", project_id = "other", private_key = pem, client_email = "verso@bank-ai-prod.iam.gserviceaccount.com", token_uri = "https://evil.example/token" }), pem);
    }

    [Fact]
    public async Task The_providers_of_adr_0088_allow_nothing_and_get_their_location_from_the_choices()
    {
        var google = CloudBody("google-gemini", "eu", "service-account", GoogleKey().File, "gemini-2.5-flash", project: "bank-ai-prod");
        var mixed = Bedrock();
        mixed["models"] = new[] { new { name = "eu.anthropic.claude-sonnet-5-6", label = "", kind = "reasoning", largeForms = true }, new { name = "global.amazon.nova-pro-v1:0", label = "", kind = "standard", largeForms = false } };
        foreach (var (body, location, large) in new[]
        {
            (CloudBody("openai", "eu", "api-key", Secret, "gpt-5"), "Europe", false),
            (CloudBody("anthropic", "global", "api-key", Secret, "claude-sonnet-5-6"), "Worldwide", true),
            (google, "EU", false), (mixed, "EU, Worldwide", true),
        })
        {
            body["processingLocation"] = "typed and ignored";
            var dto = await CreateAsync(body);
            Assert.Equal(location, dto.GetProperty("processingLocation").GetString());
            Assert.False(dto.GetProperty("allWorkflows").GetBoolean() || dto.GetProperty("allowMappings").GetBoolean() || dto.GetProperty("allowAssistant").GetBoolean());
            Assert.Equal(large, dto.GetProperty("models")[0].GetProperty("largeForms").GetBoolean()); // only where the limit exists
        }
    }

    [Fact]
    public async Task Of_a_google_key_file_only_the_account_and_the_key_are_kept()
    {
        var (file, pem) = GoogleKey(4096);
        var body = CloudBody("google-gemini", "eu", "service-account", file, "gemini-2.5-flash", project: "bank-ai-prod");
        var dto = await CreateAsync(body);

        Assert.Equal("verso@bank-ai-prod.iam.gserviceaccount.com", dto.GetProperty("clientId").GetString());
        Assert.DoesNotContain("PRIVATE KEY", dto.GetRawText(), StringComparison.Ordinal);
        var key = (string)body["key"]!;
        var stored = await Kit.WithDbAsync(db => db.AiConnections.AsNoTracking().SingleAsync(c => c.Key == key));
        Assert.Equal(pem, fixture.Factory.Services.GetRequiredService<ISecretProtector>().Unprotect(stored.SecretProtected!, AiConnectionContexts.For(key)));

        body["secret"] = null; // an ordinary save keeps the key and its account
        body["name"] = "Renamed";
        using var saved = await _client.PutAsJsonAsync($"/api/v1/ai-connections/{dto.GetProperty("id").GetGuid()}", body);
        var again = await ExecutionTestKit.ReadAsync(saved);
        Assert.Equal(("Renamed", "verso@bank-ai-prod.iam.gserviceaccount.com", true), (again.GetProperty("name").GetString(), again.GetProperty("clientId").GetString(), again.GetProperty("hasSecret").GetBoolean()));
    }

    [Fact]
    public async Task Bad_choices_for_the_new_providers_are_named()
    {
        async Task<HashSet<string>> Post(Dictionary<string, object?> body)
        {
            using var response = await _client.PostAsJsonAsync("/api/v1/ai-connections", body);
            return await ErrorsAsync(response);
        }

        Assert.Equal(["address"], await Post(CloudBody("anthropic", "eu", "api-key", Secret, "claude-sonnet-5-6")));
        Assert.Equal(["authType"], await Post(CloudBody("openai", "eu", "bearer", Secret, "gpt-5")));
        Assert.Equal(["tenantId"], await Post(CloudBody("google-gemini", "eu", "service-account", GoogleKey().File, "gemini-2.5-flash", project: "Bank AI")));
        foreach (var file in new[] { Secret, "[]", "{}", GoogleKey(1024).File, GoogleKey().File.Replace("PRIVATE", "PUBLIC", StringComparison.Ordinal), GoogleKey().File.Replace("gserviceaccount.com", "evil.example", StringComparison.Ordinal) })
        {
            Assert.Equal(["secret"], await Post(CloudBody("google-gemini", "eu", "service-account", file, "gemini-2.5-flash", project: "bank-ai-prod")));
        }

        Assert.Equal(["models"], await Post(Bedrock("us.anthropic.claude-sonnet-5-6")));
        var temporary = Bedrock();
        temporary["clientId"] = "ASIAIOSFODNN7EXAMPLE";
        Assert.Equal(["clientId"], await Post(temporary));
    }

    [Fact]
    public async Task An_aws_secret_key_does_not_carry_over_to_another_access_key_id()
    {
        var body = Bedrock();
        var url = $"/api/v1/ai-connections/{(await CreateAsync(body)).GetProperty("id").GetGuid()}";
        body["secret"] = null;
        using (var same = await _client.PutAsJsonAsync(url, body))
        {
            Assert.Equal(HttpStatusCode.OK, same.StatusCode);
        }

        body["clientId"] = "AKIAIOSFODNN7ANOTHER";
        using var other = await _client.PutAsJsonAsync(url, body);
        Assert.Equal(["secret"], await ErrorsAsync(other));
    }

    [Fact]
    public async Task A_key_belongs_to_one_connection_whichever_kind_it_is()
    {
        object Api(string key) => new { key, name = "API " + key, baseUrl = "https://api.example.test", testPath = "/", authType = "None" };
        var (first, second) = (UniqueKey(), UniqueKey());

        await CreateAsync(Body(first));
        using var api = await _client.PostAsJsonAsync("/api/v1/api-connections", Api(first));
        Assert.Equal(HttpStatusCode.Conflict, api.StatusCode);

        using var older = await _client.PostAsJsonAsync("/api/v1/api-connections", Api(second));
        Assert.True(older.StatusCode == HttpStatusCode.Created, await older.Content.ReadAsStringAsync());
        using var ai = await _client.PostAsJsonAsync("/api/v1/ai-connections", Body(second));
        Assert.Equal(HttpStatusCode.Conflict, ai.StatusCode);
    }

    [Fact]
    public async Task The_provider_never_changes_a_new_sign_in_needs_a_new_secret_and_left_out_permissions_stay()
    {
        var workflow = await WorkflowIdAsync();
        var key = UniqueKey();
        var body = Body(key, azure: true);
        body["workflowIds"] = new[] { workflow };
        var created = await CreateAsync(body);
        Assert.Equal(workflow, Assert.Single(created.GetProperty("workflows").EnumerateArray()).GetProperty("id").GetGuid());
        var url = $"/api/v1/ai-connections/{created.GetProperty("id").GetGuid()}";

        using (var moved = await _client.PutAsJsonAsync(url, Body(key)))
        {
            Assert.Contains("provider", await ErrorsAsync(moved));
        }

        var plain = Body(key, azure: true);
        plain["secret"] = null;
        plain["name"] = "Renamed";
        using (var renamed = await _client.PutAsJsonAsync(url, plain))
        {
            var dto = await ExecutionTestKit.ReadAsync(renamed);
            Assert.Equal(("Renamed", true, 1), (dto.GetProperty("name").GetString(), dto.GetProperty("hasSecret").GetBoolean(), dto.GetProperty("workflows").GetArrayLength()));
        }

        plain["authType"] = "entra";
        (plain["tenantId"], plain["clientId"]) = (Guid.NewGuid(), Guid.NewGuid());
        using var entra = await _client.PutAsJsonAsync(url, plain);
        Assert.Equal(["secret"], await ErrorsAsync(entra));
    }

    [Theory]
    [InlineData(true, false, "Succeeded", null)]
    [InlineData(true, true, "Succeeded", null)]
    [InlineData(false, true, "Failed", "ai.cloud_disabled")]
    public async Task Test_connection_sends_a_made_up_invoice_and_keeps_only_the_outcome(bool cloudEnabled, bool pictures, string status, string? code)
    {
        var body = Body(UniqueKey(), azure: true);
        body["models"] = new object[] { new { name = "m-1", label = "", kind = "standard", pictures = !pictures }, new { name = "m-2", label = "", kind = "reasoning", pictures } };
        var created = await CreateAsync(body); // no permission is on: a test needs none
        var id = created.GetProperty("id").GetGuid();
        using (var unknown = await _client.PostAsJsonAsync($"/api/v1/ai-connections/{id}/tests", new { model = "m-9" }))
        {
            Assert.Equal(["model"], await ErrorsAsync(unknown));
        }

        using var requested = await _client.PostAsJsonAsync($"/api/v1/ai-connections/{id}/tests", new { model = "m-2" });
        Assert.Equal(HttpStatusCode.Accepted, requested.StatusCode);
        var testId = (await ExecutionTestKit.ReadAsync(requested)).GetProperty("id").GetGuid();

        const string answer = """{ "choices": [ { "finish_reason": "stop", "message": { "role": "assistant", "content": "{ \"invoiceNumber\": \"TEST-1001\", \"total\": 12.5 }" } } ] }""";
        var handler = new ApiFetchTests.FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") }));
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IVersoDbContext>();
            var client = new AiModelClient(db, fixture.Factory.Services.GetRequiredService<ISecretProtector>(), new HttpAiChatSender(() => handler), new ApiConnectionOptions(), new AiConnectionOptions { CloudEnabled = cloudEnabled }, TimeProvider.System);
            await new AiConnectionTestRunner(db, client, TimeProvider.System).RunAsync(testId, CancellationToken.None);
            await new AiConnectionTestRunner(db, client, TimeProvider.System).RunAsync(testId, CancellationToken.None); // a repeated job does nothing
        }

        var test = await _client.GetFromJsonAsync<JsonElement>($"/api/v1/ai-connections/tests/{testId}");
        Assert.Equal((status, code), (test.GetProperty("status").GetString(), test.GetProperty("code").GetString()));
        Assert.DoesNotContain("TEST-1001", test.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(cloudEnabled ? 1 : 0, handler.Bodies.Count);
        Assert.All(handler.Bodies, b => Assert.Contains("TEST INVOICE", b, StringComparison.Ordinal));
        Assert.All(handler.Bodies, b => Assert.Equal(pictures, b.Contains("data:image/png;base64,", StringComparison.Ordinal))); // only for a model that reads pictures (ADR 0090)
    }

    [Fact]
    public async Task Page_pictures_are_a_permission_of_their_own_which_is_audited_and_a_custom_rest_model_never_reads_them()
    {
        var key = UniqueKey();
        var body = Body(key, azure: true);
        body["models"] = new object[] { new { name = "m-1", label = "", kind = "standard", pictures = true } };
        (body["allWorkflows"], body["workflowIds"], body["allowPictures"]) = (false, new[] { await WorkflowIdAsync() }, true);
        var created = await CreateAsync(body);
        Assert.True(created.GetProperty("allowPictures").GetBoolean() && created.GetProperty("models")[0].GetProperty("pictures").GetBoolean());
        Assert.False(created.GetProperty("allowPrompts").GetBoolean() || created.GetProperty("allowChecks").GetBoolean());

        var option = (await _client.GetFromJsonAsync<JsonElement>("/api/v1/ai-connection-options")).EnumerateArray().Single(o => o.GetProperty("key").GetString() == key);
        Assert.True(option.GetProperty("allowsPictures").GetBoolean() && option.GetProperty("models")[0].GetProperty("pictures").GetBoolean());

        var audit = await Kit.WithDbAsync(db => db.AuditEntries.AsNoTracking().Where(a => a.Action == "AiConnectionPermissionsChanged" && a.Details!.Contains(key)).Select(a => a.Details!).SingleAsync());
        using var details = JsonDocument.Parse(audit);
        Assert.True(details.RootElement.GetProperty("allowPictures").GetBoolean());

        var rest = Body(UniqueKey());
        (rest["provider"], rest["clientId"], rest["requestTemplate"], rest["answerPath"], rest["models"]) =
            ("custom-rest", "X-Own-Key", """{ "model": "{{model}}", "system": "{{system}}", "prompt": "{{prompt}}", "format": "{{schema}}" }""", "response", body["models"]);
        Assert.False((await CreateAsync(rest)).GetProperty("models")[0].GetProperty("pictures").GetBoolean());
    }

    [Fact]
    public async Task A_switched_off_connection_is_not_offered_and_can_not_be_tested()
    {
        var key = UniqueKey();
        var id = (await CreateAsync(Body(key))).GetProperty("id").GetGuid();
        using var off = await _client.PostAsync(new Uri($"/api/v1/ai-connections/{id}/deactivate", UriKind.Relative), null);
        Assert.False((await ExecutionTestKit.ReadAsync(off)).GetProperty("isActive").GetBoolean());

        using var test = await _client.PostAsJsonAsync($"/api/v1/ai-connections/{id}/tests", new { model = "m-1" });
        Assert.Equal(HttpStatusCode.Conflict, test.StatusCode);
        var options = await _client.GetFromJsonAsync<JsonElement>("/api/v1/ai-connection-options");
        Assert.DoesNotContain(options.EnumerateArray(), o => o.GetProperty("key").GetString() == key);
    }
}
