using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Verso.Application;
using Verso.Application.Assistant;
using Verso.Application.Connections;
using Verso.Domain.Executions;
using Verso.Infrastructure.Connections;
using Verso.Infrastructure.Security;

namespace Verso.Api.Tests;

/// <summary>
/// The Assistant (ADR 0045): any Verso role asks; the API builds the context the person's roles allow (masked run data only for those who may read
/// payloads), records the question (audited without text) and queues the Worker, which posts one chat-completions request whose schema lets actions name
/// only ids from the context, and keeps only what Verso's check accepts. A person reads only their own messages. All HTTP is faked.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class AssistantTests(MigratedDatabaseFixture fixture)
{
    private const string Model = "qwen2.5:7b-instruct";
    private static readonly AesGcmSecretProtector Protector = new(AesGcmSecretProtector.GenerateKey());
    private static readonly AiExtractDevModel DevModel = AiExtractDevModel.Create("https://localhost:11434/v1", isDevelopment: true).Model!;

    private WebApplicationFactory<Program> SetUp(string connection = "assistant-model") =>
        fixture.Factory.WithWebHostBuilder(b => b.UseSetting("Assistant:Connection", connection).UseSetting("Assistant:Model", Model));

    private static string Completion(string content, string finish = "stop") =>
        JsonSerializer.Serialize(new { id = "chatcmpl-1", choices = new[] { new { index = 0, finish_reason = finish, message = new { role = "assistant", content } } } });

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static string Answer(string text, params (string Kind, string Id)[] actions) =>
        new JsonObject
        {
            ["answer"] = text,
            ["actions"] = new JsonArray([.. actions.Select(a => (JsonNode)new JsonObject { ["kind"] = a.Kind, ["id"] = a.Id })]),
        }.ToJsonString();

    /// <summary>A run of a made-up workflow that failed (or was rejected) just now, with personal data in its input.</summary>
    private async Task<Guid> FailedRunAsync(bool rejected = false)
    {
        var now = DateTimeOffset.UtcNow;
        var payload = """{ "customer": { "name": "Maria Georgiou", "email": "maria@example.test" }, "invoice": { "number": "INV-7", "total": 125.5, "note": "call +357 99 123456" } }""";
        var execution = Execution.Submit(Guid.NewGuid(), $"asst-{Guid.NewGuid():N}"[..16], Guid.NewGuid(), 3, "{}", Guid.NewGuid().ToString("N"), "corr", payload, "hash", [], "tests", now);
        if (rejected)
        {
            execution.Reject("data.invalid", "customer.address is required.", now);
        }
        else
        {
            execution.Fail("email.send_failed", "The SMTP relay refused the message (550 5.7.1).", now);
        }

        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IVersoDbContext>();
        db.Executions.Add(execution);
        await db.SaveChangesAsync(CancellationToken.None);
        return execution.Id;
    }

    private static async Task<JsonElement> AskAsync(HttpClient client, string question, Guid? conversationId = null)
    {
        var response = await client.PostAsJsonAsync("/api/v1/assistant/messages", new { conversationId, question });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Queued", json.GetProperty("status").GetString());
        return json;
    }

    private async Task<ApiFetchTests.FakeHandler> RunAsync(Guid id, Func<HttpResponseMessage> respond, bool dev = true)
    {
        var handler = new ApiFetchTests.FakeHandler((_, _) => Task.FromResult(respond()));
        using var scope = fixture.Factory.Services.CreateScope();
        await Runner(scope, handler, dev: dev).RunAsync(id, CancellationToken.None);
        return handler;
    }

    private static AssistantRunner Runner(IServiceScope scope, HttpMessageHandler handler, TimeProvider? clock = null, bool dev = true) =>
        new(scope.ServiceProvider.GetRequiredService<IVersoDbContext>(), Protector, new HttpAiChatSender(() => handler), new ApiConnectionOptions(), clock ?? TimeProvider.System,
            dev ? DevModel : null);

    private async Task<string> StoredContextAsync(Guid id)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IVersoDbContext>();
        return (await db.AssistantMessages.AsNoTracking().SingleAsync(m => m.Id == id)).Context;
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, Guid id) =>
        await (await client.GetAsync($"/api/v1/assistant/messages/{id}")).Content.ReadFromJsonAsync<JsonElement>();

    [Fact]
    public async Task The_page_says_which_provider_answers()
    {
        var key = $"ai-{Guid.NewGuid():N}"[..20];
        using (var admin = fixture.Factory.CreateClient())
        using (var created = await admin.PostAsJsonAsync("/api/v1/ai-connections", new
        {
            key, name = "Cloud", provider = "azure-openai", address = "bank-ai.openai.azure.com", authType = "api-key", secret = "not-a-real-key", processingLocation = "EU",
            models = new[] { new { name = Model, label = "", kind = "standard" } },
        }))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        await using var cloud = SetUp(key);
        using var viewer = cloud.CreateClient();
        Assert.Equal("azure-openai", (await viewer.GetFromJsonAsync<JsonElement>("/api/v1/assistant")).GetProperty("provider").GetString());
        await using var older = SetUp();
        using var second = older.CreateClient();
        Assert.Equal(JsonValueKind.Null, (await second.GetFromJsonAsync<JsonElement>("/api/v1/assistant")).GetProperty("provider").ValueKind);
    }

    [Fact]
    public async Task Without_a_model_server_the_assistant_says_it_is_not_set_up_and_takes_no_question()
    {
        using var viewer = fixture.Factory.CreateClientAs("dev.viewer");
        var page = await viewer.GetFromJsonAsync<JsonElement>("/api/v1/assistant");
        Assert.False(page.GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, page.GetProperty("model").ValueKind);

        var asked = await viewer.PostAsJsonAsync("/api/v1/assistant/messages", new { question = "Why did runs fail?" });
        Assert.Equal(HttpStatusCode.Conflict, asked.StatusCode);
        Assert.Equal("assistant.not_set_up", (await asked.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        using var nobody = fixture.Factory.CreateClientAs("dev.no-access");
        Assert.Equal(HttpStatusCode.Forbidden, (await nobody.GetAsync("/api/v1/assistant")).StatusCode);
    }

    [Fact]
    public async Task The_context_follows_the_role_and_run_data_reaches_only_auditors_masked()
    {
        var runId = await FailedRunAsync();
        await using var api = SetUp();

        using var viewer = api.CreateClientAs("dev.viewer");
        var page = await viewer.GetFromJsonAsync<JsonElement>("/api/v1/assistant");
        Assert.True(page.GetProperty("enabled").GetBoolean());
        Assert.Equal(Model, page.GetProperty("model").GetString());
        Assert.True(page.GetProperty("seen").GetProperty("problems24h").GetInt32() >= 1);
        Assert.False(page.GetProperty("seen").GetProperty("runData").GetBoolean());

        var asked = await AskAsync(viewer, "Why did today's runs fail?");
        var viewerMessage = asked.GetProperty("id").GetGuid();
        Assert.False(asked.TryGetProperty("context", out _)); // never returned
        var viewerContext = await StoredContextAsync(viewerMessage);
        Assert.Contains(runId.ToString(), viewerContext, StringComparison.Ordinal);
        Assert.Contains("email.send_failed", viewerContext, StringComparison.Ordinal);
        Assert.DoesNotContain("INV-7", viewerContext, StringComparison.Ordinal); // no run data for a Viewer
        Assert.DoesNotContain("Maria", viewerContext, StringComparison.Ordinal);
        await RunAsync(viewerMessage, () => Json(Completion(Answer("ok"))));

        using var auditor = api.CreateClientAs("dev.auditor");
        var auditorMessage = (await AskAsync(auditor, "What data did the failed run get?")).GetProperty("id").GetGuid();
        var auditorContext = await StoredContextAsync(auditorMessage);
        Assert.Contains("INV-7", auditorContext, StringComparison.Ordinal); // run data, masked
        Assert.Contains("125.5", auditorContext, StringComparison.Ordinal);
        Assert.DoesNotContain("Maria", auditorContext, StringComparison.Ordinal);
        Assert.DoesNotContain("maria@example.test", auditorContext, StringComparison.Ordinal);
        Assert.DoesNotContain("123456", auditorContext, StringComparison.Ordinal);
        Assert.Contains(PersonalDataMasker.Mask, auditorContext, StringComparison.Ordinal);
        await RunAsync(auditorMessage, () => Json(Completion(Answer("ok"))));

        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IVersoDbContext>();
        var audit = await db.AuditEntries.AsNoTracking().SingleAsync(a => a.EntityId == auditorMessage.ToString());
        Assert.Equal(AssistantService.AskedAction, audit.Action);
        Assert.DoesNotContain("failed run", audit.Details, StringComparison.Ordinal); // counts and sizes, never the text
        Assert.Contains("\"runData\":true", audit.Details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_model_gets_the_context_as_data_and_Verso_keeps_only_actions_on_ids_from_the_context()
    {
        var failed = await FailedRunAsync();
        var rejected = await FailedRunAsync(rejected: true);
        await using var api = SetUp();
        using var admin = api.CreateClientAs("dev.admin");

        var first = await AskAsync(admin, "Why did the run fail?");
        var id = first.GetProperty("id").GetGuid();
        var answer = Answer(
            "The relay refused it. Retry it.",
            ("retry-run", failed.ToString()),
            ("retry-run", rejected.ToString()), // rejected: data must be fixed first
            ("open-run", rejected.ToString()),
            ("open-run", Guid.NewGuid().ToString()), // not in the context
            ("delete-run", failed.ToString()), // unknown kind
            ("retry-run", failed.ToString())); // repeat
        var handler = await RunAsync(id, () => Json(Completion(answer)));

        Assert.Equal("https://localhost:11434/v1/chat/completions", Assert.Single(handler.Uris));
        using (var body = JsonDocument.Parse(Assert.Single(handler.Bodies)))
        {
            var root = body.RootElement;
            Assert.False(root.TryGetProperty("tools", out _));
            var messages = root.GetProperty("messages").EnumerateArray().ToList();
            Assert.Equal(2, messages.Count);
            Assert.DoesNotContain(failed.ToString(), messages[0].GetProperty("content").GetString(), StringComparison.Ordinal); // context is data, not instructions
            Assert.Contains("<question>\nWhy did the run fail?\n</question>", messages[1].GetProperty("content").GetString(), StringComparison.Ordinal);
            var ids = root.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema").GetProperty("properties")
                .GetProperty("actions").GetProperty("items").GetProperty("properties").GetProperty("id").GetProperty("enum").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Contains(failed.ToString(), ids);
            Assert.Contains(rejected.ToString(), ids);
        }

        var result = await GetAsync(admin, id);
        Assert.Equal("Succeeded", result.GetProperty("status").GetString());
        Assert.Equal("The relay refused it. Retry it.", result.GetProperty("answer").GetString());
        var actions = result.GetProperty("actions").EnumerateArray().Select(a => (a.GetProperty("kind").GetString(), a.GetProperty("id").GetString())).ToList();
        Assert.Equal([("retry-run", failed.ToString()), ("open-run", rejected.ToString())], actions);
        Assert.StartsWith("Retry run: ", result.GetProperty("actions")[0].GetProperty("label").GetString(), StringComparison.Ordinal);
        Assert.Equal(4, result.GetProperty("dropped").GetInt32());

        // The next question continues the conversation: the earlier turn goes with it, and the page gets the conversation back.
        var second = await AskAsync(admin, "And how do I fix it?", first.GetProperty("conversationId").GetGuid());
        var secondId = second.GetProperty("id").GetGuid();
        Assert.Equal(first.GetProperty("conversationId").GetGuid(), second.GetProperty("conversationId").GetGuid());
        var again = await RunAsync(secondId, () => Json(Completion(Answer("Update the SPF record."))));
        using (var body = JsonDocument.Parse(Assert.Single(again.Bodies)))
        {
            var messages = body.RootElement.GetProperty("messages").EnumerateArray().ToList();
            Assert.Equal(4, messages.Count);
            Assert.Contains("Why did the run fail?", messages[1].GetProperty("content").GetString(), StringComparison.Ordinal);
            Assert.Contains("The relay refused it.", messages[2].GetProperty("content").GetString(), StringComparison.Ordinal);
        }

        var page = await admin.GetFromJsonAsync<JsonElement>("/api/v1/assistant");
        Assert.Equal([id, secondId], page.GetProperty("conversation").EnumerateArray().Select(m => m.GetProperty("id").GetGuid()));
    }

    [Fact]
    public async Task Only_the_asker_reads_a_message_and_one_question_runs_at_a_time()
    {
        await using var api = SetUp();
        using var operatorClient = api.CreateClientAs("dev.operator");
        var id = (await AskAsync(operatorClient, "Anything failed?")).GetProperty("id").GetGuid();

        var busy = await operatorClient.PostAsJsonAsync("/api/v1/assistant/messages", new { question = "Another?" });
        Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
        Assert.Equal("assistant.busy", (await busy.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        using var other = api.CreateClientAs("dev.template-author");
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/v1/assistant/messages/{id}")).StatusCode);
        var foreign = await other.PostAsJsonAsync("/api/v1/assistant/messages", new { conversationId = id, question = "Continue theirs" });
        Assert.Equal(HttpStatusCode.BadRequest, foreign.StatusCode); // someone else's conversation

        var empty = await other.PostAsJsonAsync("/api/v1/assistant/messages", new { question = "  " });
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);

        await RunAsync(id, () => Json(Completion(Answer("No."))));
        var next = (await AskAsync(operatorClient, "Another?")).GetProperty("id").GetGuid(); // the earlier one finished
        await RunAsync(next, () => Json(Completion(Answer("No."))));
    }

    [Fact]
    public async Task Failures_are_Verso_codes_and_an_unknown_connection_sends_nothing_and_old_messages_are_cleaned_up()
    {
        await using var api = SetUp("no-such-connection");
        using var author = api.CreateClientAs("dev.workflow-author");

        var prose = (await AskAsync(author, "Why?")).GetProperty("id").GetGuid();
        await RunAsync(prose, () => Json(Completion("It failed because of the relay.")));
        Assert.Equal("ai.bad_answer", (await GetAsync(author, prose)).GetProperty("code").GetString());

        var emptyAnswer = (await AskAsync(author, "Why?")).GetProperty("id").GetGuid();
        await RunAsync(emptyAnswer, () => Json(Completion("""{ "answer": " ", "actions": [] }""")));
        Assert.Equal("ai.bad_answer", (await GetAsync(author, emptyAnswer)).GetProperty("code").GetString());

        var unknown = (await AskAsync(author, "Why?")).GetProperty("id").GetGuid();
        var handler = await RunAsync(unknown, () => Json(Completion(Answer("x"))), dev: false);
        Assert.Empty(handler.Requests);
        var failed = await GetAsync(author, unknown);
        Assert.Equal("Failed", failed.GetProperty("status").GetString());
        Assert.Equal("api.connection_unavailable", failed.GetProperty("code").GetString());

        using (var scope = fixture.Factory.Services.CreateScope())
        {
            Assert.True(await Runner(scope, new ApiFetchTests.FakeHandler((_, _) => throw new InvalidOperationException()), new Shifted(TimeSpan.FromDays(2)))
                .CleanupAsync(CancellationToken.None) >= 3);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await author.GetAsync($"/api/v1/assistant/messages/{prose}")).StatusCode);
    }

    [Fact]
    public void The_masker_hides_personal_keys_and_patterns_but_keeps_amounts_dates_and_codes()
    {
        var masked = PersonalDataMasker.MaskNode(JsonNode.Parse("""
            { "customer": { "fullName": "A B", "address": { "street": "1 Road", "city": "Nicosia" }, "phones": ["+357 99 123456"] },
              "invoice": { "number": "INV-7", "total": 1234.5, "issued": "2026-12-14", "ref": "pay to CY17002001280000001200527600 or a@b.cy" },
              "accountNumber": 12345678901 }
            """))!.ToJsonString();
        Assert.DoesNotContain("A B", masked, StringComparison.Ordinal);
        Assert.DoesNotContain("Nicosia", masked, StringComparison.Ordinal);
        Assert.DoesNotContain("123456", masked, StringComparison.Ordinal);
        Assert.DoesNotContain("CY17", masked, StringComparison.Ordinal);
        Assert.DoesNotContain("a@b.cy", masked, StringComparison.Ordinal);
        Assert.DoesNotContain("12345678901", masked, StringComparison.Ordinal);
        Assert.Contains("INV-7", masked, StringComparison.Ordinal);
        Assert.Contains("1234.5", masked, StringComparison.Ordinal);
        Assert.Contains("2026-12-14", masked, StringComparison.Ordinal);
    }

    [Fact]
    public void Template_field_paths_come_from_the_data_schema()
    {
        var paths = AssistantContextBuilder.SchemaPaths("""
            { "type": "object", "properties": { "invoice": { "type": "object", "properties": { "number": { "type": "string" } } },
              "lines": { "type": "array", "items": { "type": "object", "properties": { "amount": { "type": "number" } } } } } }
            """).ToList();
        Assert.Equal(["invoice.number", "lines[].amount"], paths);
    }

    [Fact]
    public void A_context_over_the_limit_first_loses_workflow_settings_then_the_oldest_entries()
    {
        static JsonObject Workflow(int n) => new()
        {
            ["id"] = $"w{n}",
            ["steps"] = new JsonArray(new JsonObject { ["type"] = "send-email", ["title"] = "Send", ["settings"] = new string('s', 500) }),
        };
        JsonObject Context() => new()
        {
            ["workflows"] = new JsonArray([.. Enumerable.Range(0, 10).Select(n => (JsonNode)Workflow(n))]),
            ["templates"] = new JsonArray(),
            ["failedOrRejectedRuns"] = new JsonArray(new JsonObject { ["id"] = "r1" }),
        };

        var trimmed = JsonNode.Parse(AssistantContextBuilder.Fit(Context(), 4_000))!;
        var workflows = trimmed["workflows"]!.AsArray();
        Assert.Equal(10, workflows.Count); // every workflow kept
        Assert.NotNull(workflows[0]!["steps"]![0]!["settings"]); // the most recent keep their settings
        Assert.Null(workflows[9]!["steps"]![0]!["settings"]);
        Assert.True(trimmed.ToJsonString().Length <= 4_000);

        var cut = AssistantContextBuilder.Fit(Context(), 300);
        Assert.True(cut.Length <= 300);
        Assert.Contains("w0", cut, StringComparison.Ordinal);
        Assert.Equal(4_000, new AssistantOptions { MaxContextChars = 100 }.ContextLimit); // clamped
    }

    [Fact]
    public void Run_counts_of_very_many_workflows_do_not_push_the_failed_runs_out_of_the_context()
    {
        var context = new JsonObject
        {
            ["runsLast24Hours"] = new JsonArray([.. Enumerable.Range(0, 200).Select(n => (JsonNode)new JsonObject { ["workflow"] = $"workflow-{n}", ["status"] = "Succeeded", ["count"] = 200 - n })]),
            ["workflows"] = new JsonArray(new JsonObject { ["id"] = "w1", ["steps"] = new JsonArray() }),
            ["templates"] = new JsonArray(new JsonObject { ["id"] = "t1" }),
            ["failedOrRejectedRuns"] = new JsonArray(new JsonObject { ["id"] = "r1" }),
        };

        var fitted = AssistantContextBuilder.Fit(context, 4_000);

        Assert.True(fitted.Length <= 4_000);
        foreach (var kept in new[] { "r1", "w1", "t1", "workflow-0" })
        {
            Assert.Contains($"\"{kept}\"", fitted, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("workflow-199", fitted, StringComparison.Ordinal); // the smallest counts go first
    }

    private sealed class Shifted(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + offset;
    }
}
