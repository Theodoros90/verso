using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Verso.Application;
using Verso.Application.Connections;
using Verso.Application.Mail;
using Verso.Application.Webhooks;
using Verso.Domain.Connections;
using Verso.Infrastructure.Connections;

namespace Verso.Api.Tests;

/// <summary>
/// Event webhooks (ADR 0083): administrators keep them and see the secret once; a run that ends or waits for a person records its messages in the same save,
/// never with run data; the Worker signs, sends, repeats and gives up. HTTP is faked with a message handler: no test touches the network.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class WebhookTests(MigratedDatabaseFixture fixture) : IAsyncLifetime, IDisposable
{
    private const string Host = "hooks.receiver.example";
    private const string ConnectionSecret = "hook-connection-s3cret";
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _printer = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>Other tests in this database finish runs too: nothing of this test may keep listening.</summary>
    public Task DisposeAsync() => Kit.WithDbAsync(db => db.Webhooks.ExecuteUpdateAsync(s => s.SetProperty(w => w.IsActive, false)));

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private static readonly string[] FailedOnly = ["run.failed"];
    private static readonly string[] RejectedOnly = ["run.rejected"];
    private static readonly string[] UnknownEvent = ["run.started"];

    private sealed class ShiftedClock(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + offset;
    }

    /// <summary>The receiver: records each request and answers what the test says.</summary>
    private sealed class Receiver(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Seen { get; } = [];

        public static Receiver Answering(HttpStatusCode status) => new(() => new HttpResponseMessage(status));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen.Add((request, await request.Content!.ReadAsStringAsync(cancellationToken)));
            return answer();
        }
    }

    private static string Header(HttpRequestMessage request, string name) => Assert.Single(request.Headers.GetValues(name));

    private async Task<string> CreateConnectionAsync(bool allowSending = true)
    {
        var key = $"hook-{Guid.NewGuid():N}"[..20];
        using var response = await _client.PostAsJsonAsync(new Uri("/api/v1/api-connections", UriKind.Relative),
            new { key, name = "Receiver", baseUrl = $"https://{Host}/in", testPath = "/status", authType = "Bearer", secret = ConnectionSecret, allowSending });
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return key;
    }

    private async Task<(string Key, string Secret)> CreateWebhookAsync(string[]? events = null, Guid[]? workflowIds = null, string? connection = null)
    {
        var key = $"w-{Guid.NewGuid():N}"[..20];
        using var response = await PostAsync("", new { key, name = "Monitoring", connection = connection ?? await CreateConnectionAsync(), path = "/verso", events = events ?? FailedOnly, workflowIds });
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (key, (await ExecutionTestKit.ReadAsync(response)).GetProperty("secret").GetString()!);
    }

    private Task<HttpResponseMessage> PostAsync(string path, object? body = null) => _client.PostAsJsonAsync(new Uri("/api/v1/webhooks" + path, UriKind.Relative), body ?? new { });

    private async Task<JsonElement> WebhookAsync(string key)
    {
        using var response = await _client.GetAsync(new Uri("/api/v1/webhooks", UriKind.Relative));
        return (await ExecutionTestKit.ReadAsync(response)).EnumerateArray().Single(w => w.GetProperty("key").GetString() == key);
    }

    private async Task<List<JsonElement>> DeliveriesAsync(string key)
    {
        using var response = await _client.GetAsync(new Uri($"/api/v1/webhooks/{key}/deliveries", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return [.. (await ExecutionTestKit.ReadAsync(response)).GetProperty("items").EnumerateArray()];
    }

    private Task<Guid> WebhookIdAsync(string key) => Kit.WithDbAsync(db => db.Webhooks.Where(w => w.Key == key).Select(w => w.Id).SingleAsync());

    private Task<Guid> WorkflowIdAsync(string key) => Kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == key).Select(w => w.Id).SingleAsync());

    private async Task<T> SendingAsync<T>(HttpMessageHandler receiver, Func<WebhookSending, Task<T>> action, TimeSpan offset = default, ApiConnectionOptions? options = null)
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        return await action(new WebhookSending(
            scope.ServiceProvider.GetRequiredService<IVersoDbContext>(), scope.ServiceProvider.GetRequiredService<ISecretProtector>(),
            new HttpWebhookSender(() => receiver), options ?? new ApiConnectionOptions(), new ShiftedClock(offset), NullLogger<WebhookSending>.Instance));
    }

    private async Task<int> SendAsync(string key, HttpMessageHandler receiver, TimeSpan offset = default, ApiConnectionOptions? options = null)
    {
        var id = await WebhookIdAsync(key);
        return await SendingAsync(receiver, s => s.SendAsync(id, CancellationToken.None), offset, options);
    }

    private async Task<Guid> RunAsync(string workflowKey, JsonNode? data = null)
    {
        var id = await Kit.SubmitNewAsync(workflowKey, data ?? ExecutionTestKit.Sample);
        await Kit.RunEngineAsync(id, _printer, _store, _jobs);
        return id;
    }

    private Task<List<WebhookDelivery>> MessagesAsync(string key) => Kit.WithDbAsync(async db =>
    {
        var id = await db.Webhooks.Where(w => w.Key == key).Select(w => w.Id).SingleAsync();
        return await db.WebhookDeliveries.AsNoTracking().Where(d => d.WebhookId == id).OrderBy(d => d.CreatedAt).ThenBy(d => d.Id).ToListAsync();
    });

    private Task<List<string>> AuditAsync(string key) =>
        Kit.WithDbAsync(db => db.AuditEntries.Where(a => a.EntityType == "Webhook" && a.EntityId == key).OrderBy(a => a.Sequence).Select(a => a.Action).ToListAsync());

    // ---- Configuration ----

    [Fact]
    public async Task The_secret_is_shown_once_and_is_never_in_the_list_the_audit_or_the_table()
    {
        var (key, secret) = await CreateWebhookAsync(["run.failed", "run.succeeded"]);

        Assert.StartsWith("whsec_", secret, StringComparison.Ordinal);
        var listed = await WebhookAsync(key);
        Assert.True(listed.GetProperty("allWorkflows").GetBoolean());
        Assert.Equal(["run.failed", "run.succeeded"], listed.GetProperty("events").EnumerateArray().Select(e => e.GetString()));
        Assert.DoesNotContain(secret, listed.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(secret, await Kit.WithDbAsync(db => db.Webhooks.Where(w => w.Key == key).Select(w => w.SecretProtected).SingleAsync()), StringComparison.Ordinal);
        var audit = await Kit.WithDbAsync(db => db.AuditEntries.Where(a => a.EntityId == key).Select(a => a.Details).ToListAsync());
        Assert.DoesNotContain(audit, d => d!.Contains(secret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task What_cannot_work_is_refused_field_by_field()
    {
        var noSending = await CreateConnectionAsync(allowSending: false);
        using var response = await PostAsync("", new { key = "Bad Key", name = "", connection = noSending, path = "/a/../b", events = UnknownEvent, workflowIds = Array.Empty<Guid>() });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await ExecutionTestKit.ReadAsync(response)).GetProperty("errors");
        Assert.Equal(["connection", "events", "key", "name", "path", "workflowIds"], errors.EnumerateObject().Select(e => e.Name).Order(StringComparer.Ordinal));
        Assert.Contains("Allow workflows to send", errors.GetProperty("connection")[0].GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/runs/{{invoice.number}}")]
    [InlineData("/runs?x=1")]
    [InlineData("runs")]
    [InlineData("//other.example/x")]
    public async Task A_path_with_fields_a_query_or_another_host_is_refused(string path)
    {
        using var response = await PostAsync("", new { key = "path-test", name = "n", connection = await CreateConnectionAsync(), path, events = FailedOnly });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await ExecutionTestKit.ReadAsync(response)).GetProperty("errors").TryGetProperty("path", out _));
    }

    [Fact]
    public async Task At_most_20_are_active_and_a_key_is_used_once()
    {
        var connection = await CreateConnectionAsync();
        var keys = new List<string>();
        for (var i = 0; i < WebhookService.MaxActive; i++)
        {
            keys.Add((await CreateWebhookAsync(connection: connection)).Key);
        }

        object Request(string key) => new { key, name = "One more", connection, path = "/verso", events = FailedOnly };
        using var tooMany = await PostAsync("", Request("one-too-many"));
        Assert.Equal((HttpStatusCode.Conflict, "webhook.too_many"), (tooMany.StatusCode, (await ExecutionTestKit.ReadAsync(tooMany)).GetProperty("code").GetString()));
        using var taken = await PostAsync("", Request(keys[0]));
        Assert.Equal("webhook.key_taken", (await ExecutionTestKit.ReadAsync(taken)).GetProperty("code").GetString());

        using var off = await PostAsync($"/{keys[0]}/deactivate");
        Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        await CreateWebhookAsync(connection: connection);
        using var on = await PostAsync($"/{keys[0]}/activate");
        Assert.Equal(HttpStatusCode.Conflict, on.StatusCode);
    }

    [Fact]
    public async Task A_change_is_audited_with_old_and_new_values()
    {
        var connection = await CreateConnectionAsync();
        var (key, _) = await CreateWebhookAsync(connection: connection);
        using var response = await _client.PutAsJsonAsync(new Uri($"/api/v1/webhooks/{key}", UriKind.Relative), new { name = "Renamed", connection, path = "/v2", events = RejectedOnly });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var details = await Kit.WithDbAsync(db => db.AuditEntries.Where(a => a.EntityId == key && a.Action == "WebhookChanged").Select(a => a.Details).SingleAsync());
        var change = JsonNode.Parse(details!)!;
        Assert.Equal(("/verso", "/v2"), ((string?)change["from"]!["path"], (string?)change["to"]!["path"]));
    }

    // ---- What a run records ----

    [Fact]
    public async Task A_finished_run_records_one_message_per_matching_webhook_without_any_run_data()
    {
        var workflow = await Kit.PublishInvoiceWorkflowAsync();
        var workflowId = await WorkflowIdAsync(workflow);
        var (matching, _) = await CreateWebhookAsync(["run.succeeded"], [workflowId]);
        var (every, _) = await CreateWebhookAsync(["run.succeeded", "run.failed"]);
        var (otherEvent, _) = await CreateWebhookAsync(["run.failed"], [workflowId]);
        var (otherWorkflow, _) = await CreateWebhookAsync(["run.succeeded"], [await WorkflowIdAsync(await Kit.PublishInvoiceWorkflowAsync())]);

        var run = await RunAsync(workflow);

        Assert.Empty(await MessagesAsync(otherEvent));
        Assert.Empty(await MessagesAsync(otherWorkflow));
        var message = Assert.Single(await MessagesAsync(matching));
        Assert.Equal(message.Body, Assert.Single(await MessagesAsync(every)).Body);
        var body = JsonNode.Parse(message.Body)!;
        Assert.Equal("run.succeeded", (string?)body["type"]);
        var data = body["data"]!;
        Assert.Equal((run.ToString(), workflow, 1, "Succeeded", 1), ((string?)data["runId"], (string?)data["workflow"]!["key"], (int)data["workflow"]!["version"]!, (string?)data["status"], (int)data["attempt"]!));
        Assert.Equal(1, (int)data["documentCount"]!);
        Assert.Equal("application/pdf", (string?)Assert.Single(data["documents"]!.AsArray())!["contentType"]);
        Assert.Equal(["attempt", "completedAt", "correlationId", "documentCount", "documents", "runId", "status", "submittedAt", "workflow"], data.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));

        // Every text value of the submitted data, and the file name made from it.
        foreach (var value in Texts(ExecutionTestKit.Sample).Where(v => v.Length > 5))
        {
            Assert.DoesNotContain(value, message.Body, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static IEnumerable<string> Texts(JsonNode? node) => node switch
    {
        JsonObject o => o.SelectMany(p => Texts(p.Value)),
        JsonArray a => a.SelectMany(Texts),
        JsonValue v when v.TryGetValue<string>(out var s) => [s],
        _ => [],
    };

    [Fact]
    public async Task A_rejected_run_names_the_code_and_the_step_but_not_its_title()
    {
        var workflow = await Kit.PublishInvoiceWorkflowAsync();
        var (key, _) = await CreateWebhookAsync(["run.rejected"], [await WorkflowIdAsync(workflow)]);

        await RunAsync(workflow, ExecutionTestKit.Broken);

        var message = Assert.Single(await MessagesAsync(key));
        var data = JsonNode.Parse(message.Body)!["data"]!;
        Assert.Equal(("data.invalid", "validate", "validate"), ((string?)data["code"], (string?)data["step"]!["id"], (string?)data["step"]!["type"]));
        Assert.DoesNotContain("Validate invoice data", message.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Automatic_step_retries_are_silent_and_an_operators_retry_sends_a_second_event()
    {
        var workflow = await Kit.PublishInvoiceWorkflowAsync();
        var (key, _) = await CreateWebhookAsync(["run.failed", "run.succeeded"], [await WorkflowIdAsync(workflow)]);
        var run = await Kit.SubmitNewAsync(workflow, ExecutionTestKit.Sample);
        _store.FailWrites = true; // a storage outage: retryable, three attempts
        await Kit.RunEngineAsync(run, _printer, _store, _jobs);
        await Kit.RunEngineAsync(run, _printer, _store, _jobs);
        Assert.Empty(await MessagesAsync(key));
        await Kit.RunEngineAsync(run, _printer, _store, _jobs);

        Assert.Equal("run.failed", Assert.Single(await MessagesAsync(key)).Event);
        _store.FailWrites = false;
        using var retry = await _client.PostAsync(new Uri($"/api/v1/executions/{run}/retry", UriKind.Relative), null);
        Assert.True(retry.IsSuccessStatusCode, await retry.Content.ReadAsStringAsync());
        await Kit.RunEngineAsync(run, _printer, _store, _jobs);

        var messages = await MessagesAsync(key);
        Assert.Equal(["run.failed", "run.succeeded"], messages.Select(m => m.Event));
        Assert.Equal([1, 2], messages.Select(m => (int)JsonNode.Parse(m.Body)!["data"]!["attempt"]!));
    }

    [Fact]
    public async Task A_run_waiting_for_a_person_is_sent_once_with_its_due_time()
    {
        var workflow = await Kit.PublishInvoiceWorkflowAsync(approvalConfig: new JsonObject { ["approver"] = "operator", ["escalateAfter"] = "24h" });
        var (key, _) = await CreateWebhookAsync(["run.waiting"], [await WorkflowIdAsync(workflow)]);

        var run = await RunAsync(workflow);
        await Kit.RunEngineAsync(run, _printer, _store, _jobs); // a job delivered twice

        var data = JsonNode.Parse(Assert.Single(await MessagesAsync(key)).Body)!["data"]!;
        Assert.Equal(("AwaitingApproval", "approval"), ((string?)data["status"], (string?)data["step"]!["type"]));
        Assert.EndsWith("Z", (string?)data["dueAt"], StringComparison.Ordinal);
        Assert.Null(data["completedAt"]);
    }

    [Fact]
    public async Task A_test_run_and_a_switched_off_webhook_record_nothing()
    {
        var workflow = await Kit.PublishInvoiceWorkflowAsync();
        var id = await WorkflowIdAsync(workflow);
        var (key, _) = await CreateWebhookAsync(["run.succeeded"], [id]);
        using var started = await _client.PostAsJsonAsync(new Uri($"/api/v1/workflows/{id}/test-runs", UriKind.Relative), new JsonObject { ["data"] = ExecutionTestKit.Sample });
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        var test = (await ExecutionTestKit.ReadAsync(started)).GetProperty("executionId").GetGuid();
        await Kit.RunEngineAsync(test, _printer, _store, _jobs);
        Assert.Equal("Succeeded", (await Kit.GetExecutionAsync(test)).GetProperty("status").GetString());
        Assert.Empty(await MessagesAsync(key));

        using var off = await PostAsync($"/{key}/deactivate");
        await RunAsync(workflow);
        Assert.Empty(await MessagesAsync(key));
    }

    // ---- Sending ----

    [Fact]
    public async Task A_message_is_posted_to_the_connections_host_signed_and_recorded_as_delivered()
    {
        var (key, secret) = await CreateWebhookAsync();
        using var test = await PostAsync($"/{key}/test");
        Assert.Equal(HttpStatusCode.OK, test.StatusCode);
        var receiver = Receiver.Answering(HttpStatusCode.NoContent);

        Assert.Equal(1, await SendAsync(key, receiver));

        var (request, body) = Assert.Single(receiver.Seen);
        Assert.Equal((HttpMethod.Post, $"https://{Host}/in/verso"), (request.Method, request.RequestUri!.ToString()));
        Assert.Equal("application/json", request.Content!.Headers.ContentType!.ToString());
        Assert.Equal($"Bearer {ConnectionSecret}", request.Headers.Authorization!.ToString());
        Assert.Equal("webhook.test", (string?)JsonNode.Parse(body)!["type"]);
        var id = Header(request, "webhook-id");
        Assert.Equal(WebhookSignature.Sign(secret, id, long.Parse(Header(request, "webhook-timestamp"), System.Globalization.CultureInfo.InvariantCulture), body), Header(request, "webhook-signature"));

        var delivery = Assert.Single(await DeliveriesAsync(key));
        Assert.Equal(("Delivered", 1, 204), (delivery.GetProperty("state").GetString(), delivery.GetProperty("attempts").GetInt32(), delivery.GetProperty("httpStatus").GetInt32()));
        Assert.Equal(id, delivery.GetProperty("id").GetGuid().ToString("N"));
        Assert.NotEqual(JsonValueKind.Null, (await WebhookAsync(key)).GetProperty("lastDeliveredAt").ValueKind);
        Assert.Equal(0, await SendAsync(key, receiver)); // nothing left
    }

    private async Task<string> WebhookWithAMessageAsync(int messages = 1)
    {
        var (key, _) = await CreateWebhookAsync();
        var id = await WebhookIdAsync(key);
        await Kit.WithDbAsync(async db =>
        {
            for (var i = 0; i < messages; i++)
            {
                db.WebhookDeliveries.Add(WebhookDelivery.Create(id, "run.failed", Guid.NewGuid(), "wf", """{"type":"run.failed"}""", DateTimeOffset.UtcNow.AddMilliseconds(-1000 + i)));
            }

            return await db.SaveChangesAsync();
        });
        return key;
    }

    [Theory]
    [InlineData(302, "api.redirect_not_followed")]
    [InlineData(401, "api.unauthorized")]
    [InlineData(404, "api.not_found")]
    [InlineData(422, "api.client_error")]
    [InlineData(503, "api.server_error")]
    public async Task Any_other_answer_is_tried_again_a_minute_later_with_the_same_id_and_body(int status, string code)
    {
        var key = await WebhookWithAMessageAsync();
        var receiver = Receiver.Answering((HttpStatusCode)status);
        Assert.Equal(1, await SendAsync(key, receiver));

        var failed = Assert.Single(await DeliveriesAsync(key));
        Assert.Equal(("Pending", code, status), (failed.GetProperty("state").GetString(), failed.GetProperty("code").GetString(), failed.GetProperty("httpStatus").GetInt32()));
        Assert.Equal(1, (await WebhookAsync(key)).GetProperty("failuresInRow").GetInt32());
        Assert.Equal(0, await SendAsync(key, receiver)); // not yet
        var ok = Receiver.Answering(HttpStatusCode.OK);
        Assert.Equal(1, await SendAsync(key, ok, TimeSpan.FromMinutes(2)));

        Assert.Equal(Header(receiver.Seen[0].Request, "webhook-id"), Header(ok.Seen[0].Request, "webhook-id"));
        Assert.Equal(receiver.Seen[0].Body, ok.Seen[0].Body);
        Assert.NotEqual(Header(receiver.Seen[0].Request, "webhook-timestamp"), Header(ok.Seen[0].Request, "webhook-timestamp"));
        Assert.Equal(0, (await WebhookAsync(key)).GetProperty("failuresInRow").GetInt32());
    }

    [Fact]
    public async Task A_lost_connection_is_a_failed_attempt_too()
    {
        var key = await WebhookWithAMessageAsync();
        Assert.Equal(1, await SendAsync(key, new Receiver(() => throw new HttpRequestException(HttpRequestError.ConnectionError))));
        Assert.Equal("api.unreachable", Assert.Single(await DeliveriesAsync(key)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task After_the_last_attempt_the_message_is_given_up_audited_and_can_be_sent_again()
    {
        var key = await WebhookWithAMessageAsync();
        var down = Receiver.Answering(HttpStatusCode.InternalServerError);
        for (var attempt = 0; attempt < WebhookDelivery.MaxAttempts; attempt++)
        {
            await Kit.WithDbAsync(db => db.WebhookDeliveries.ExecuteUpdateAsync(s => s.SetProperty(d => d.NextAttemptAt, DateTimeOffset.UtcNow.AddMinutes(-1))));
            Assert.Equal(1, await SendAsync(key, down));
        }

        var given = Assert.Single(await DeliveriesAsync(key));
        Assert.Equal(("GivenUp", 8), (given.GetProperty("state").GetString(), given.GetProperty("attempts").GetInt32()));
        Assert.Equal(1, (await WebhookAsync(key)).GetProperty("givenUp").GetInt32());
        Assert.Contains("WebhookDeliveryGivenUp", await AuditAsync(key));

        var id = given.GetProperty("id").GetGuid();
        using var resend = await PostAsync($"/{key}/deliveries/{id}/resend");
        Assert.Equal(HttpStatusCode.OK, resend.StatusCode);
        using var again = await PostAsync($"/{key}/deliveries/{id}/resend");
        Assert.Equal((HttpStatusCode.Conflict, "webhook.delivery_pending"), (again.StatusCode, (await ExecutionTestKit.ReadAsync(again)).GetProperty("code").GetString()));
        var up = Receiver.Answering(HttpStatusCode.OK);
        Assert.Equal(1, await SendAsync(key, up));
        Assert.Equal(id.ToString("N"), Header(up.Seen[0].Request, "webhook-id"));
        Assert.Contains("WebhookDeliveryResent", await AuditAsync(key));
    }

    [Fact]
    public async Task After_ten_failures_in_a_row_one_message_a_minute_is_tried_until_one_succeeds()
    {
        var key = await WebhookWithAMessageAsync(messages: 13);
        var down = Receiver.Answering(HttpStatusCode.ServiceUnavailable);
        Assert.Equal(10, await SendAsync(key, down));
        Assert.Equal(0, await SendAsync(key, down));
        Assert.Equal(1, await SendAsync(key, down, TimeSpan.FromSeconds(61)));

        // The receiver is back: everything due goes out in one pass (the first ten are due for their second attempt by now).
        Assert.Equal(13, await SendAsync(key, Receiver.Answering(HttpStatusCode.OK), TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task A_message_older_than_72_hours_is_given_up_unsent_and_finished_ones_go_after_30_days()
    {
        var key = await WebhookWithAMessageAsync();
        var receiver = Receiver.Answering(HttpStatusCode.OK);
        Assert.Equal(0, await SendAsync(key, receiver, TimeSpan.FromHours(73)));
        Assert.Empty(receiver.Seen);

        await SendingAsync(receiver, s => s.ExpireAsync(CancellationToken.None), TimeSpan.FromHours(73));
        Assert.Equal(("GivenUp", "webhook.expired"), (Assert.Single(await DeliveriesAsync(key)).GetProperty("state").GetString(), (await DeliveriesAsync(key))[0].GetProperty("code").GetString()));
        await SendingAsync(receiver, s => s.CleanUpAsync(CancellationToken.None), TimeSpan.FromDays(32));
        Assert.Single(await DeliveriesAsync(key));
        await SendingAsync(receiver, s => s.CleanUpAsync(CancellationToken.None), TimeSpan.FromDays(34));
        Assert.Empty(await DeliveriesAsync(key));
    }

    [Fact]
    public async Task Two_workers_at_once_send_a_message_once()
    {
        var key = await WebhookWithAMessageAsync();
        var second = -1;
        var receiver = new Receiver(() =>
        {
            second = Task.Run(() => SendAsync(key, Receiver.Answering(HttpStatusCode.OK))).GetAwaiter().GetResult(); // while the first is sending
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        Assert.Equal(1, await SendAsync(key, receiver));

        Assert.Equal(0, second);
        Assert.Single(receiver.Seen);
    }

    [Fact]
    public async Task A_replaced_secret_signs_too_until_it_is_ended()
    {
        var (key, old) = await CreateWebhookAsync();
        using var replaced = await PostAsync($"/{key}/secret");
        var current = (await ExecutionTestKit.ReadAsync(replaced)).GetProperty("secret").GetString()!;
        Assert.NotEqual(old, current);

        async Task<string[]> SecretsUsedAsync()
        {
            using var test = await PostAsync($"/{key}/test");
            var receiver = Receiver.Answering(HttpStatusCode.OK);
            Assert.Equal(1, await SendAsync(key, receiver));
            var (request, body) = receiver.Seen[0];
            var timestamp = long.Parse(Header(request, "webhook-timestamp"), System.Globalization.CultureInfo.InvariantCulture);
            var signatures = Header(request, "webhook-signature").Split(' ');
            return [.. signatures.Select(s => s == WebhookSignature.Sign(current, Header(request, "webhook-id"), timestamp, body) ? "current"
                : s == WebhookSignature.Sign(old, Header(request, "webhook-id"), timestamp, body) ? "old" : "unknown")];
        }

        Assert.Equal(["current", "old"], await SecretsUsedAsync());
        using var ended = await PostAsync($"/{key}/secret/end-previous");
        Assert.Equal(JsonValueKind.Null, (await ExecutionTestKit.ReadAsync(ended)).GetProperty("previousSecretUntil").ValueKind);
        Assert.Equal(["current"], await SecretsUsedAsync());
        Assert.Contains("WebhookPreviousSecretEnded", await AuditAsync(key));
    }

    [Fact]
    public async Task Nothing_leaves_when_the_connection_no_longer_allows_it()
    {
        var connection = await CreateConnectionAsync();
        var (key, _) = await CreateWebhookAsync(connection: connection);
        using var test = await PostAsync($"/{key}/test");
        var receiver = Receiver.Answering(HttpStatusCode.OK);
        await SendAsync(key, receiver, options: new ApiConnectionOptions { AllowedHosts = ["other.example"] });
        Assert.Equal("api.host_not_allowed", Assert.Single(await DeliveriesAsync(key)).GetProperty("code").GetString());

        await Kit.WithDbAsync(db => db.ApiConnections.Where(c => c.Key == connection).ExecuteUpdateAsync(s => s.SetProperty(c => c.AllowSending, false)));
        using var second = await PostAsync($"/{key}/test");
        await SendAsync(key, receiver);
        Assert.Equal("api.sending_not_allowed", (await DeliveriesAsync(key))[0].GetProperty("code").GetString());
        Assert.Empty(receiver.Seen);
    }

    [Fact]
    public async Task Waiting_messages_are_held_while_the_webhook_is_off_and_go_out_when_it_is_on_again()
    {
        var key = await WebhookWithAMessageAsync();
        var id = await WebhookIdAsync(key);
        var receiver = Receiver.Answering(HttpStatusCode.OK);
        Task<IReadOnlyList<Guid>> DueAsync() => SendingAsync(receiver, s => s.DueAsync(CancellationToken.None));
        Assert.Contains(id, await DueAsync());

        using var off = await PostAsync($"/{key}/deactivate");
        Assert.DoesNotContain(id, await DueAsync());
        Assert.Equal(0, await SendAsync(key, receiver));
        using var refused = await PostAsync($"/{key}/test");
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);

        using var on = await PostAsync($"/{key}/activate");
        Assert.Equal(1, await SendAsync(key, receiver));
    }
}
