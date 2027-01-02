using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Verso.Application;
using Verso.Application.Ingestion;
using Verso.Infrastructure.Ingestion;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Verso.Application.Executions;
using Verso.Application.Connections;
using Verso.Application.Mail;
using Verso.Infrastructure.Persistence;

namespace Verso.Api.Tests;

/// <summary>
/// tools/db/least-privilege.sql, applied to its own database: the API and the Worker run the whole MVP flow under
/// their roles (proving the grants suffice), and the write-once rules hold even for code that tries to break them.
/// Each identity is a loginless database user; every EF connection switches to it with EXECUTE AS USER.
/// (The Hangfire client keeps the test's own identity: its connections aren't EF's.)
/// </summary>
public sealed class LeastPrivilegeFixture : IAsyncLifetime
{
    public const string ApiUser = "verso_api_test";
    public const string WorkerUser = "verso_worker_test";

    private readonly TestDatabase _database = new("grants");

    internal string ConnectionString { get; private set; } = "";
    internal WebApplicationFactory<Program> Api { get; private set; } = null!;
    internal VersoApiFactory BaseFactory { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _database.MigrateAsync();
        ConnectionString = new SqlConnectionStringBuilder(_database.ConnectionString) { Pooling = false }.ConnectionString; // EXECUTE AS can't return to a pool

        await using (var connection = new SqlConnection(_database.ConnectionString))
        {
            await connection.OpenAsync();
            foreach (var batch in Script().Split(["\nGO\n"], StringSplitOptions.RemoveEmptyEntries))
            {
                await Execute(connection, batch);
            }

            await Execute(connection, $"""
                CREATE USER [{ApiUser}] WITHOUT LOGIN;    ALTER ROLE verso_api ADD MEMBER [{ApiUser}];
                CREATE USER [{WorkerUser}] WITHOUT LOGIN; ALTER ROLE verso_worker ADD MEMBER [{WorkerUser}];
                """);
            await Execute(connection, Script()); // idempotent: a second run changes nothing and doesn't fail
        }

        BaseFactory = new VersoApiFactory(_database.ConnectionString);
        Api = BaseFactory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.ConfigureDbContext<VersoDbContext>(o => o.UseSqlServer(ConnectionString).AddInterceptors(new RunAs(ApiUser)))));
    }

    public async Task DisposeAsync()
    {
        await Api.DisposeAsync();
        await BaseFactory.DisposeAsync();
        await _database.DropAsync();
    }

    internal VersoDbContext WorkerDb() =>
        new(new DbContextOptionsBuilder<VersoDbContext>().UseSqlServer(ConnectionString).AddInterceptors(new RunAs(WorkerUser)).Options);

    internal VersoDbContext DbAs(string user) =>
        new(new DbContextOptionsBuilder<VersoDbContext>().UseSqlServer(ConnectionString).AddInterceptors(new RunAs(user)).Options);

    private static string Script()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Verso.slnx")))
        {
            dir = dir.Parent;
        }

        return File.ReadAllText(Path.Combine(dir!.FullName, "tools", "db", "least-privilege.sql")).ReplaceLineEndings("\n");
    }

    private static async Task Execute(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Runs every connection of a context as the given database user.</summary>
    private sealed class RunAs(string user) : DbConnectionInterceptor
    {
        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"EXECUTE AS USER = '{user}'";
            command.ExecuteNonQuery();
        }

        public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"EXECUTE AS USER = '{user}'";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}

[Collection(ApiTestGroup.Name)] // keeps Hangfire hosts from configuring themselves in parallel
public sealed class LeastPrivilegeTests(LeastPrivilegeFixture grants) : IClassFixture<LeastPrivilegeFixture>, IDisposable
{
    private readonly TestDocumentStore _store = new();

    public void Dispose() => _store.Dispose();

    [Fact]
    public async Task TheWholeFlow_RunsUnderTheApiAndWorkerRoles()
    {
        using var client = grants.Api.CreateClient();
        var kit = new ExecutionTestKit(grants.BaseFactory, client);

        var key = await kit.PublishInvoiceWorkflowAsync();               // API: author, publish
        var ok = await kit.SubmitNewAsync(key, ExecutionTestKit.Sample);   // API: submit
        var rejected = await kit.SubmitNewAsync(key, ExecutionTestKit.Broken);
        await RunAsWorkerAsync(ok);                                        // Worker: validate, PDF, archive, audit
        await RunAsWorkerAsync(rejected);
        await using (var db = grants.WorkerDb())
        {
            Assert.Equal(0, await new ExecutionDispatcher(db, new RecordingExecutionJobs(), TimeProvider.System).RunOnceAsync(CancellationToken.None));
        }

        var done = await kit.GetExecutionAsync(ok);                        // API: read
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal("Rejected", (await kit.GetExecutionAsync(rejected)).GetProperty("status").GetString());
        using var input = await client.GetAsync(new Uri($"/api/v1/executions/{ok}/input", UriKind.Relative)); // API: audited read
        Assert.Equal(HttpStatusCode.OK, input.StatusCode);
        using var audit = await client.GetAsync(new Uri("/api/v1/audit?pageSize=5", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, audit.StatusCode);
        using var health = await client.GetAsync(new Uri("/api/health", UriKind.Relative));
        Assert.Contains("\"pendingMigrations\":0", await health.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }


    [Fact]
    public async Task Deduplicate_ClaimsReleasesAndCleansUpUnderTheWorkerRole()
    {
        using var client = grants.Api.CreateClient();
        var kit = new ExecutionTestKit(grants.BaseFactory, client);
        var key = await kit.PublishInvoiceWorkflowAsync(dedupConfig: new JsonObject
        {
            ["mode"] = "real", ["key"] = "invoice.number", ["scope"] = "across-runs", ["retention"] = "30d",
        });
        var incomplete = ExecutionTestKit.Sample.DeepClone();
        incomplete["customer"]!.AsObject().Remove("vatNumber"); // passes the step, then can't make a complete document

        var rejected = await kit.SubmitNewAsync(key, incomplete);
        await RunAsWorkerAsync(rejected);                                  // Worker: claim, then release (DELETE) when the run is Rejected
        var first = await kit.SubmitNewAsync(key, ExecutionTestKit.Sample);
        await RunAsWorkerAsync(first);                                     // Worker: claim again (the key was given back)
        var second = await kit.SubmitNewAsync(key, ExecutionTestKit.Sample);
        await RunAsWorkerAsync(second);                                    // Worker: duplicate
        await using (var db = grants.WorkerDb())
        {
            await new Verso.Infrastructure.Ingestion.DedupKeyStore(db).CleanupAsync(DateTimeOffset.UtcNow, CancellationToken.None); // Worker: hourly clean-up
        }

        Assert.Equal("Rejected", (await kit.GetExecutionAsync(rejected)).GetProperty("status").GetString());
        var outputs = new List<string?>();
        foreach (var id in new[] { first, second })
        {
            var run = await kit.GetExecutionAsync(id);
            Assert.Equal("Succeeded", run.GetProperty("status").GetString());
            outputs.Add(run.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == "dedup").GetProperty("outputPort").GetString());
        }

        Assert.Equal(["unique", "duplicate"], outputs);
    }

    [Fact]
    public async Task WaitForEvent_ParksResolvesTimesOutAndCleansUpUnderTheApiAndWorkerRoles()
    {
        using var client = grants.Api.CreateClient();
        var kit = new ExecutionTestKit(grants.BaseFactory, client);
        var eventName = $"lp.signed-{Guid.NewGuid():N}";
        var key = await kit.PublishInvoiceWorkflowAsync(waitConfig: ExecutionWaitEventTests.Wait(eventName: eventName));

        var received = await kit.SubmitNewAsync(key, ExecutionTestKit.Sample);
        await RunAsWorkerAsync(received);                                                                // Worker: park the run (INSERT a wait)
        using (var response = await client.PostAsJsonAsync(new Uri("/api/v1/events", UriKind.Relative), // API: resolve the wait, queue the run
                   new { @event = eventName, key = "INV-2026-003901", data = new { status = "completed" } }))
        {
            Assert.Equal(1, (await ExecutionTestKit.ReadAsync(response)).GetProperty("matched").GetInt32());
        }

        await RunAsWorkerAsync(received);                                                                // Worker: continue down 'received'

        var timedOut = await kit.SubmitNewAsync(key, ExecutionTestKit.Sample);
        await RunAsWorkerAsync(timedOut);
        await using (var db = grants.WorkerDb())
        {
            var events = new EventService(db, new RecordingExecutionJobs(), new Verso.Application.WorkerUser(), new ShiftedClock(TimeSpan.FromDays(8)), NullLogger<EventService>.Instance);
            Assert.True(await events.TimeOutDueAsync(CancellationToken.None) >= 1);                       // Worker: resolve by 'timeout'
            Assert.True(await events.CleanUpAsync(CancellationToken.None) >= 1);                          // Worker: remove resolved waits (DELETE)
        }

        await RunAsWorkerAsync(timedOut);

        Assert.Equal("Succeeded", (await kit.GetExecutionAsync(received)).GetProperty("status").GetString());
        var rejected = await kit.GetExecutionAsync(timedOut);
        Assert.Equal("Rejected", rejected.GetProperty("status").GetString());
        Assert.Equal("event.timed_out", rejected.GetProperty("failureCode").GetString());
    }

    [Fact]
    public async Task ApiConnectionTest_RunsUnderTheApiAndWorkerRoles()
    {
        using var client = grants.Api.CreateClient();
        var key = $"lpapi-{Guid.NewGuid():N}"[..20];
        using var created = await client.PostAsJsonAsync(new Uri("/api/v1/api-connections", UriKind.Relative),                        // API: create, encrypted secret
            new { key, name = "LP api", baseUrl = "https://api.example.test/v1", testPath = "/status", authType = "Bearer", secret = "lp-api-secret" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await ExecutionTestKit.ReadAsync(created)).GetProperty("id").GetGuid();

        using var test = await client.PostAsync(new Uri($"/api/v1/api-connections/{id}/tests", UriKind.Relative), null);                // API: request a test
        Assert.Equal(HttpStatusCode.Accepted, test.StatusCode);
        var testId = (await ExecutionTestKit.ReadAsync(test)).GetProperty("id").GetGuid();

        var probe = new RecordingApiProbe();
        var protector = grants.BaseFactory.Services.GetRequiredService<ISecretProtector>();
        await using (var db = grants.WorkerDb())
        {
            await new ApiConnectionTestRunner(db, protector, probe, new ApiConnectionOptions(), TimeProvider.System).RunAsync(testId, CancellationToken.None); // Worker: call, record
        }

        Assert.Equal("lp-api-secret", Assert.Single(probe.Seen).Secret); // decrypted in the Worker only
        using var done = await client.GetAsync(new Uri($"/api/v1/api-connections/tests/{testId}", UriKind.Relative));                  // API: read the result
        Assert.Equal("Succeeded", (await ExecutionTestKit.ReadAsync(done)).GetProperty("status").GetString());
        await using (var db = grants.WorkerDb())
        {
            Assert.Equal(1, await new ApiConnectionTestRunner(db, protector, probe, new ApiConnectionOptions(), new ShiftedClock(TimeSpan.FromDays(2))).CleanupAsync(CancellationToken.None)); // Worker: cleanup
        }
    }

    [Fact]
    public async Task Webhooks_AreRecordedSentAndCleanedUpUnderTheApiAndWorkerRoles()
    {
        using var client = grants.Api.CreateClient();
        var connection = $"lphook-{Guid.NewGuid():N}"[..20];
        using var api = await client.PostAsJsonAsync(new Uri("/api/v1/api-connections", UriKind.Relative),
            new { key = connection, name = "LP hook", baseUrl = "https://hooks.example.test", testPath = "/", authType = "None", allowSending = true });
        Assert.Equal(HttpStatusCode.Created, api.StatusCode);
        using var created = await client.PostAsJsonAsync(new Uri("/api/v1/webhooks", UriKind.Relative),                                  // API: create, encrypted secret
            new { key = connection, name = "LP hook", connection, path = "/verso", events = WebhookEvents });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var test = await client.PostAsync(new Uri($"/api/v1/webhooks/{connection}/test", UriKind.Relative), null);                  // API: queue a test message
        Assert.Equal(HttpStatusCode.OK, test.StatusCode);

        var sender = new RecordingWebhookSender();
        var protector = grants.BaseFactory.Services.GetRequiredService<ISecretProtector>();
        Verso.Application.Webhooks.WebhookSending Sending(Verso.Application.IVersoDbContext db, TimeProvider clock) =>
            new(db, protector, sender, new ApiConnectionOptions(), clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<Verso.Application.Webhooks.WebhookSending>.Instance);
        await using (var db = grants.WorkerDb())
        {
            var id = Assert.Single(await Sending(db, TimeProvider.System).DueAsync(CancellationToken.None));
            db.WebhookDeliveries.Add(Verso.Domain.Connections.WebhookDelivery.Create(id, "run.failed", Guid.NewGuid(), "wf", "{}", DateTimeOffset.UtcNow)); // Worker: records a run's message
            await db.SaveChangesAsync();
            Assert.Equal(2, await Sending(db, TimeProvider.System).SendAsync(id, CancellationToken.None));                                  // Worker: lock, send, record
        }

        Assert.Equal(2, sender.Requests.Count);
        using var deactivated = await client.PostAsync(new Uri($"/api/v1/webhooks/{connection}/deactivate", UriKind.Relative), null);    // API: changes it afterwards
        Assert.Equal(HttpStatusCode.OK, deactivated.StatusCode);
        await using (var db = grants.WorkerDb())
        {
            Assert.Equal(2, await Sending(db, new ShiftedClock(TimeSpan.FromDays(31))).CleanUpAsync(CancellationToken.None));              // Worker: cleanup
        }
    }

    private static readonly string[] WebhookEvents = ["run.failed"];

    private sealed class RecordingWebhookSender : Verso.Application.Webhooks.IWebhookSender
    {
        public List<Verso.Application.Webhooks.WebhookRequest> Requests { get; } = [];

        public Task<Verso.Application.Webhooks.WebhookSendResult> SendAsync(ApiConnectionSettings settings, Verso.Application.Webhooks.WebhookRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(new Verso.Application.Webhooks.WebhookSendResult(null, 200, 1));
        }
    }

    [Fact]
    public async Task Assistant_AsksAnswersAndCleansUpUnderTheApiAndWorkerRoles()
    {
        await using var api = grants.Api.WithWebHostBuilder(b => b.UseSetting("Assistant:Connection", "lp-model").UseSetting("Assistant:Model", "lp-model"));
        using var client = api.CreateClient();
        using var asked = await client.PostAsJsonAsync(new Uri("/api/v1/assistant/messages", UriKind.Relative), new { question = "Why did runs fail?" }); // API: context, record
        Assert.Equal(HttpStatusCode.Accepted, asked.StatusCode);
        var id = (await ExecutionTestKit.ReadAsync(asked)).GetProperty("id").GetGuid();

        var completion = """{ "choices": [ { "finish_reason": "stop", "message": { "role": "assistant", "content": "{ \"answer\": \"None failed.\", \"actions\": [] }" } } ] }""";
        var handler = new ApiFetchTests.FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(completion, System.Text.Encoding.UTF8, "application/json") }));
        var protector = grants.BaseFactory.Services.GetRequiredService<ISecretProtector>();
        var devModel = AiExtractDevModel.Create("https://localhost:11434/v1", isDevelopment: true).Model;
        await using (var db = grants.WorkerDb())
        {
            await new Verso.Application.Assistant.AssistantRunner(db, protector, new Verso.Infrastructure.Connections.HttpAiChatSender(() => handler), new ApiConnectionOptions(), TimeProvider.System, devModel)
                .RunAsync(id, CancellationToken.None); // Worker: ask, record
        }

        using var done = await client.GetAsync(new Uri($"/api/v1/assistant/messages/{id}", UriKind.Relative)); // API: read the answer
        Assert.Equal("None failed.", (await ExecutionTestKit.ReadAsync(done)).GetProperty("answer").GetString());
        await using (var db = grants.WorkerDb())
        {
            Assert.True(await new Verso.Application.Assistant.AssistantRunner(db, protector, new Verso.Infrastructure.Connections.HttpAiChatSender(() => handler), new ApiConnectionOptions(), new ShiftedClock(TimeSpan.FromDays(2)))
                .CleanupAsync(CancellationToken.None) >= 1); // Worker: cleanup
        }
    }

    [Fact]
    public async Task AiConnectionTest_RunsUnderTheApiAndWorkerRoles_WithItsAudit()
    {
        using var client = grants.Api.CreateClient();
        var key = $"lpai-{Guid.NewGuid():N}"[..20];
        using var created = await client.PostAsJsonAsync(new Uri("/api/v1/ai-connections", UriKind.Relative), new                       // API: create, encrypted key
        {
            key, name = "LP ai", provider = "azure-openai", address = "lp-ai.openai.azure.com", authType = "api-key", secret = "lp-ai-key-not-real",
            models = new[] { new { name = "m-1", label = "", kind = "standard" } }, processingLocation = "EU",
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await ExecutionTestKit.ReadAsync(created)).GetProperty("id").GetGuid();
        using var test = await client.PostAsJsonAsync(new Uri($"/api/v1/ai-connections/{id}/tests", UriKind.Relative), new { model = "m-1" }); // API: request a test
        Assert.Equal(HttpStatusCode.Accepted, test.StatusCode);
        var testId = (await ExecutionTestKit.ReadAsync(test)).GetProperty("id").GetGuid();

        const string completion = """{ "choices": [ { "finish_reason": "stop", "message": { "content": "{ \"invoiceNumber\": \"TEST-1001\", \"total\": 12.5 }" } } ] }""";
        var handler = new ApiFetchTests.FakeHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(completion, System.Text.Encoding.UTF8, "application/json") }));
        var protector = grants.BaseFactory.Services.GetRequiredService<ISecretProtector>();
        AiConnectionTestRunner Runner(Verso.Application.IVersoDbContext db, TimeProvider clock) => new(
            db, new AiModelClient(db, protector, new Verso.Infrastructure.Connections.HttpAiChatSender(() => handler), new ApiConnectionOptions(), new AiConnectionOptions { CloudEnabled = true }, clock), clock);
        await using (var db = grants.WorkerDb())
        {
            await Runner(db, TimeProvider.System).RunAsync(testId, CancellationToken.None); // Worker: read, audit, send (fake), record
            Assert.Equal(2, db.AuditEntries.Count(a => a.EntityId == testId.ToString() && a.Action.StartsWith("AiCloudRequest")));
        }

        using var done = await client.GetAsync(new Uri($"/api/v1/ai-connections/tests/{testId}", UriKind.Relative));
        Assert.Equal("Succeeded", (await ExecutionTestKit.ReadAsync(done)).GetProperty("status").GetString());
        await using (var db = grants.WorkerDb())
        {
            Assert.True(await Runner(db, new ShiftedClock(TimeSpan.FromDays(2))).CleanupAsync(CancellationToken.None) >= 1); // Worker: cleanup
        }
    }

    [Fact]
    public async Task SmsConnectionTest_RunsUnderTheApiAndWorkerRoles()
    {
        using var client = grants.Api.CreateClient();
        var key = $"lpsms-{Guid.NewGuid():N}"[..20];
        using var created = await client.PostAsJsonAsync(new Uri("/api/v1/sms-connections", UriKind.Relative),                        // API: create, encrypted API key
            new { key, name = "LP sms", baseUrl = "https://sms.example.test/v3", sender = "LpSender", secret = "lp-sms-key-not-real" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await ExecutionTestKit.ReadAsync(created)).GetProperty("id").GetGuid();

        using var test = await client.PostAsJsonAsync(new Uri($"/api/v1/sms-connections/{id}/tests", UriKind.Relative), new { recipient = "+35799000000" }); // API: request a test
        Assert.Equal(HttpStatusCode.Accepted, test.StatusCode);
        var testId = (await ExecutionTestKit.ReadAsync(test)).GetProperty("id").GetGuid();

        var probe = new RecordingSmsProbe();
        var protector = grants.BaseFactory.Services.GetRequiredService<ISecretProtector>();
        await using (var db = grants.WorkerDb())
        {
            await new SmsConnectionTestRunner(db, protector, probe, new SmsConnectionOptions(), TimeProvider.System).RunAsync(testId, CancellationToken.None); // Worker: send (fake), record
        }

        Assert.Equal("lp-sms-key-not-real", Assert.Single(probe.Seen).Settings.ApiKey); // decrypted in the Worker only
        using var done = await client.GetAsync(new Uri($"/api/v1/sms-connections/tests/{testId}", UriKind.Relative));                  // API: read the result
        Assert.Equal("Succeeded", (await ExecutionTestKit.ReadAsync(done)).GetProperty("status").GetString());
        await using (var db = grants.WorkerDb())
        {
            Assert.Equal(1, await new SmsConnectionTestRunner(db, protector, probe, new SmsConnectionOptions(), new ShiftedClock(TimeSpan.FromDays(2))).CleanupAsync(CancellationToken.None)); // Worker: cleanup
        }
    }

    [Fact]
    public async Task DatabaseConnectionTest_RunsUnderTheApiAndWorkerRoles()
    {
        using var client = grants.Api.CreateClient();
        var key = $"lpdb-{Guid.NewGuid():N}"[..20];
        using var created = await client.PostAsJsonAsync(new Uri("/api/v1/database-connections", UriKind.Relative),                      // API: create, encrypted password
            new { key, name = "LP database", server = "sql.example.test", userName = "reader", password = "lp-db-secret" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await ExecutionTestKit.ReadAsync(created)).GetProperty("id").GetGuid();

        using var test = await client.PostAsync(new Uri($"/api/v1/database-connections/{id}/tests", UriKind.Relative), null);           // API: request a test
        Assert.Equal(HttpStatusCode.Accepted, test.StatusCode);
        var testId = (await ExecutionTestKit.ReadAsync(test)).GetProperty("id").GetGuid();

        var probe = new RecordingDatabaseProbe();
        await using (var db = grants.WorkerDb())
        {
            var protector = grants.BaseFactory.Services.GetRequiredService<ISecretProtector>();
            await new DatabaseConnectionTestRunner(db, protector, probe, new DatabaseConnectionOptions(), TimeProvider.System).RunAsync(testId, CancellationToken.None); // Worker: connect, record
        }

        Assert.Equal("lp-db-secret", Assert.Single(probe.Seen).Password); // decrypted in the Worker only
        using var done = await client.GetAsync(new Uri($"/api/v1/database-connections/tests/{testId}", UriKind.Relative));               // API: read the result
        Assert.Equal("Succeeded", (await ExecutionTestKit.ReadAsync(done)).GetProperty("status").GetString());
        await using (var db = grants.WorkerDb())
        {
            var protector = grants.BaseFactory.Services.GetRequiredService<ISecretProtector>();
            Assert.Equal(1, await new DatabaseConnectionTestRunner(db, protector, probe, new DatabaseConnectionOptions(), new ShiftedClock(TimeSpan.FromDays(2))).CleanupAsync(CancellationToken.None)); // Worker: cleanup
        }
    }

    [Fact]
    public async Task MailboxConnectionTest_RunsUnderTheApiAndWorkerRoles()
    {
        using var client = grants.Api.CreateClient();
        var key = $"lpmb-{Guid.NewGuid():N}"[..20];
        using var created = await client.PostAsJsonAsync(new Uri("/api/v1/mailbox-connections", UriKind.Relative),                       // API: create, encrypted secret
            new { key, name = "LP mailbox", provider = "imap", address = "lp@example.test", server = "imap.example.test", security = "tls", userName = "reader", secret = "lp-mb-secret" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await ExecutionTestKit.ReadAsync(created)).GetProperty("id").GetGuid();

        using var test = await client.PostAsync(new Uri($"/api/v1/mailbox-connections/{id}/tests", UriKind.Relative), null);            // API: request a test
        Assert.Equal(HttpStatusCode.Accepted, test.StatusCode);
        var testId = (await ExecutionTestKit.ReadAsync(test)).GetProperty("id").GetGuid();

        var reader = new RecordingMailboxReader("imap");
        await using (var db = grants.WorkerDb())
        {
            var protector = grants.BaseFactory.Services.GetRequiredService<ISecretProtector>();
            await new Verso.Application.Mailboxes.MailboxConnectionTestRunner(db, protector, new Verso.Application.Mailboxes.MailboxReaders([reader]), new Verso.Application.Mailboxes.MailboxConnectionOptions(), TimeProvider.System).RunAsync(testId, CancellationToken.None); // Worker: sign in, record
        }

        Assert.Equal("lp-mb-secret", Assert.Single(reader.Seen).Secret); // decrypted in the Worker only
        using var done = await client.GetAsync(new Uri($"/api/v1/mailbox-connections/tests/{testId}", UriKind.Relative));               // API: read the result
        Assert.Equal("Succeeded", (await ExecutionTestKit.ReadAsync(done)).GetProperty("status").GetString());
        await using (var db = grants.WorkerDb())
        {
            var protector = grants.BaseFactory.Services.GetRequiredService<ISecretProtector>();
            Assert.Equal(1, await new Verso.Application.Mailboxes.MailboxConnectionTestRunner(db, protector, new Verso.Application.Mailboxes.MailboxReaders([reader]), new Verso.Application.Mailboxes.MailboxConnectionOptions(), new ShiftedClock(TimeSpan.FromDays(2))).CleanupAsync(CancellationToken.None)); // Worker: cleanup
        }
    }

    [Fact]
    public async Task SftpConnectionTestAndUpload_RunUnderTheApiAndWorkerRoles()
    {
        using var client = grants.Api.CreateClient();
        var key = $"lpsf-{Guid.NewGuid():N}"[..20];
        var pinned = "SHA256:" + new string('d', 43);
        using var created = await client.PostAsJsonAsync(new Uri("/api/v1/sftp-connections", UriKind.Relative),                         // API: create, encrypted secret
            new { key, name = "LP sftp", host = "sftp.example.test", userName = "uploader", authMethod = "password", hostKeyFingerprint = pinned, secret = "lp-sftp-secret", allowUploads = true });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await ExecutionTestKit.ReadAsync(created)).GetProperty("id").GetGuid();

        using var test = await client.PostAsync(new Uri($"/api/v1/sftp-connections/{id}/tests", UriKind.Relative), null);              // API: request a test
        Assert.Equal(HttpStatusCode.Accepted, test.StatusCode);
        var testId = (await ExecutionTestKit.ReadAsync(test)).GetProperty("id").GetGuid();

        var sftp = new RecordingSftpClient { ProbeResult = Verso.Application.Sftp.SftpProbeResult.Success(2, pinned) };
        var protector = grants.BaseFactory.Services.GetRequiredService<ISecretProtector>();
        await using (var db = grants.WorkerDb())
        {
            await new Verso.Application.Sftp.SftpConnectionTestRunner(db, protector, sftp, new Verso.Application.Sftp.SftpConnectionOptions(), TimeProvider.System).RunAsync(testId, CancellationToken.None); // Worker: connect, record
        }

        Assert.Equal("lp-sftp-secret", Assert.Single(sftp.Probed).Secret); // decrypted in the Worker only
        using var done = await client.GetAsync(new Uri($"/api/v1/sftp-connections/tests/{testId}", UriKind.Relative));                 // API: read the result
        Assert.Equal("Succeeded", (await ExecutionTestKit.ReadAsync(done)).GetProperty("status").GetString());

        await using (var db = grants.WorkerDb())
        {
            var upload = new Verso.Application.Sftp.SftpUploadService(db, protector, sftp, new Verso.Application.Sftp.SftpConnectionOptions());      // Worker: the step reads the connection
            Assert.True((await upload.RunAsync(key, new Verso.Application.Sftp.SftpUploadPlan("/in", "a.pdf", ".verso-x.part", [1], false), CancellationToken.None)).Ok);
            Assert.Equal(1, await new Verso.Application.Sftp.SftpConnectionTestRunner(db, protector, sftp, new Verso.Application.Sftp.SftpConnectionOptions(), new ShiftedClock(TimeSpan.FromDays(2))).CleanupAsync(CancellationToken.None)); // Worker: cleanup
        }
    }

    [Fact]
    public async Task AzureBlobConnectionTestAndPoll_RunUnderTheApiAndWorkerRoles()
    {
        using var client = grants.Api.CreateClient();
        var key = $"lpab-{Guid.NewGuid():N}"[..20];
        using var created = await client.PostAsJsonAsync(new Uri("/api/v1/azure-blob-connections", UriKind.Relative),                   // API: create, encrypted secret
            new { key, name = "LP Azure Blob", tenantId = Guid.NewGuid(), clientId = Guid.NewGuid(), account = "bankdocuments", containers = new[] { FakeAzureBlob.Container }, clientSecret = "lp-azure-secret", allowReading = true });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await ExecutionTestKit.ReadAsync(created)).GetProperty("id").GetGuid();
        using var test = await client.PostAsync(new Uri($"/api/v1/azure-blob-connections/{id}/tests", UriKind.Relative), null);        // API: request a test
        Assert.Equal(HttpStatusCode.Accepted, test.StatusCode);
        var testId = (await ExecutionTestKit.ReadAsync(test)).GetProperty("id").GetGuid();

        var folder = $"lp-{Guid.NewGuid():N}";
        var workflowKey = await new ExecutionTestKit(grants.BaseFactory, client).PublishInvoiceWorkflowAsync(trigger: AzureBlobTests.Trigger(key, folder, existing: "run"));
        var server = new FakeAzureBlob();
        server.Add(folder, "a.csv", "number,total\nINV-1,10\n");
        var protector = grants.BaseFactory.Services.GetRequiredService<ISecretProtector>();
        await using var db = grants.WorkerDb();
        await new Verso.Application.AzureBlob.AzureBlobConnectionTestRunner(db, protector, server, TimeProvider.System).RunAsync(testId, CancellationToken.None);     // Worker: run the test
        Assert.Equal("Succeeded", (await ExecutionTestKit.ReadAsync(await client.GetAsync(new Uri($"/api/v1/azure-blob-connections/tests/{testId}", UriKind.Relative)))).GetProperty("status").GetString());
        await new Verso.Application.AzureBlob.AzureBlobFolderPolling(db, protector, server, new Verso.Application.AzureBlob.AzureBlobInputOptions(),                 // Worker: poll, stage, submit, remember
            new RecordingExecutionJobs(), TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance).RunOnceAsync(CancellationToken.None);
        Assert.Equal(1, await db.Executions.CountAsync(e => e.WorkflowKey == workflowKey));
        Assert.True(await new Verso.Application.AzureBlob.AzureBlobConnectionTestRunner(db, protector, server, new ShiftedClock(TimeSpan.FromDays(2))).CleanupAsync(CancellationToken.None) >= 1);
    }

    [Fact]
    public async Task S3ConnectionTestAndPoll_RunUnderTheApiAndWorkerRoles()
    {
        using var client = grants.Api.CreateClient();
        var key = $"lps3-{Guid.NewGuid():N}"[..20];
        using var created = await client.PostAsJsonAsync(new Uri("/api/v1/s3-connections", UriKind.Relative),                   // API: create, encrypted secret
            new { key, name = "LP Amazon S3", accessKeyId = "AKIAIOSFODNN7EXAMPLE", region = "eu-central-1", buckets = new[] { FakeS3.Bucket }, secretAccessKey = "lp-s3-secret", allowReading = true });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await ExecutionTestKit.ReadAsync(created)).GetProperty("id").GetGuid();
        using var test = await client.PostAsync(new Uri($"/api/v1/s3-connections/{id}/tests", UriKind.Relative), null);        // API: request a test
        Assert.Equal(HttpStatusCode.Accepted, test.StatusCode);
        var testId = (await ExecutionTestKit.ReadAsync(test)).GetProperty("id").GetGuid();

        var folder = $"lp-{Guid.NewGuid():N}";
        var workflowKey = await new ExecutionTestKit(grants.BaseFactory, client).PublishInvoiceWorkflowAsync(trigger: S3Tests.Trigger(key, folder, existing: "run"));
        var server = new FakeS3();
        server.Add(folder, "a.csv", "number,total\nINV-1,10\n");
        var protector = grants.BaseFactory.Services.GetRequiredService<ISecretProtector>();
        await using var db = grants.WorkerDb();
        await new Verso.Application.S3.S3ConnectionTestRunner(db, protector, server, TimeProvider.System).RunAsync(testId, CancellationToken.None);     // Worker: run the test
        Assert.Equal("Succeeded", (await ExecutionTestKit.ReadAsync(await client.GetAsync(new Uri($"/api/v1/s3-connections/tests/{testId}", UriKind.Relative)))).GetProperty("status").GetString());
        await new Verso.Application.S3.S3FolderPolling(db, protector, server, new Verso.Application.S3.S3InputOptions(),                 // Worker: poll, stage, submit, remember
            new RecordingExecutionJobs(), TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance).RunOnceAsync(CancellationToken.None);
        Assert.Equal(1, await db.Executions.CountAsync(e => e.WorkflowKey == workflowKey));
        Assert.True(await new Verso.Application.S3.S3ConnectionTestRunner(db, protector, server, new ShiftedClock(TimeSpan.FromDays(2))).CleanupAsync(CancellationToken.None) >= 1);
    }

    [Fact]
    public async Task SharePointConnectionTestAndPoll_RunUnderTheApiAndWorkerRoles()
    {
        using var client = grants.Api.CreateClient();
        var key = $"lpsp-{Guid.NewGuid():N}"[..20];
        using var created = await client.PostAsJsonAsync(new Uri("/api/v1/sharepoint-connections", UriKind.Relative),                    // API: create, encrypted secret
            new { key, name = "LP SharePoint", tenantId = Guid.NewGuid(), clientId = Guid.NewGuid(), sites = new[] { FakeSharePoint.Site }, clientSecret = "lp-sharepoint-secret", allowReading = true });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await ExecutionTestKit.ReadAsync(created)).GetProperty("id").GetGuid();
        using var test = await client.PostAsync(new Uri($"/api/v1/sharepoint-connections/{id}/tests", UriKind.Relative), null);         // API: request a test
        Assert.Equal(HttpStatusCode.Accepted, test.StatusCode);
        var testId = (await ExecutionTestKit.ReadAsync(test)).GetProperty("id").GetGuid();

        var library = $"LP {Guid.NewGuid():N}";
        var workflowKey = await new ExecutionTestKit(grants.BaseFactory, client).PublishInvoiceWorkflowAsync(trigger: SharePointTests.Trigger(key, library, existing: "run"));
        var server = new FakeSharePoint();
        server.Add(library, "a.csv", "number,total\nINV-1,10\n");
        var list = $"LP list {Guid.NewGuid():N}";
        var listWorkflow = await new ExecutionTestKit(grants.BaseFactory, client).PublishInvoiceWorkflowAsync(trigger: SharePointListTests.Trigger(key, list, existing: "run"));
        server.AddItem(list, "1", new System.Text.Json.Nodes.JsonObject { ["Title"] = "a", ["Amount"] = 1 });
        var protector = grants.BaseFactory.Services.GetRequiredService<ISecretProtector>();
        await using var db = grants.WorkerDb();
        await new Verso.Application.SharePoint.SharePointConnectionTestRunner(db, protector, server, TimeProvider.System).RunAsync(testId, CancellationToken.None);   // Worker: run the test
        Assert.Equal("Succeeded", (await ExecutionTestKit.ReadAsync(await client.GetAsync(new Uri($"/api/v1/sharepoint-connections/tests/{testId}", UriKind.Relative)))).GetProperty("status").GetString());
        await new Verso.Application.SharePoint.SharePointFolderPolling(db, protector, server, new Verso.Application.SharePoint.SharePointInputOptions(),            // Worker: poll, stage, submit, remember
            new RecordingExecutionJobs(), TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance).RunOnceAsync(CancellationToken.None);
        Assert.Equal(1, await db.Executions.CountAsync(e => e.WorkflowKey == workflowKey));
        var lists = new Verso.Application.SharePoint.SharePointListPolling(db, protector, server, new Verso.Application.SharePoint.SharePointInputOptions(),        // Worker: plan, then poll the list
            new RecordingExecutionJobs(), TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
        await lists.RunOnceAsync(CancellationToken.None);
        await db.SharePointWatches.Where(w => w.WorkflowKey == listWorkflow).ExecuteUpdateAsync(s => s.SetProperty(w => w.NextDueAt, DateTimeOffset.UtcNow));
        await lists.RunOnceAsync(CancellationToken.None);
        Assert.Equal(1, await db.Executions.CountAsync(e => e.WorkflowKey == listWorkflow));
        Assert.True(await new Verso.Application.SharePoint.SharePointConnectionTestRunner(db, protector, server, new ShiftedClock(TimeSpan.FromDays(2))).CleanupAsync(CancellationToken.None) >= 1);
    }

    [Fact]
    public async Task FtpsConnectionTestAndPoll_RunUnderTheApiAndWorkerRoles()
    {
        using var client = grants.Api.CreateClient();
        var key = $"lpft-{Guid.NewGuid():N}"[..20];
        using var created = await client.PostAsJsonAsync(new Uri("/api/v1/ftps-connections", UriKind.Relative),                         // API: create, encrypted password
            new { key, name = "LP ftps", host = "ftps.example.test", userName = "reader", encryption = "explicit", password = "lp-ftps-secret", allowReading = true });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await ExecutionTestKit.ReadAsync(created)).GetProperty("id").GetGuid();

        using var test = await client.PostAsync(new Uri($"/api/v1/ftps-connections/{id}/tests", UriKind.Relative), null);              // API: request a test
        Assert.Equal(HttpStatusCode.Accepted, test.StatusCode);
        var testId = (await ExecutionTestKit.ReadAsync(test)).GetProperty("id").GetGuid();

        var ftps = new RecordingFtpsClient();
        var protector = grants.BaseFactory.Services.GetRequiredService<ISecretProtector>();
        await using (var db = grants.WorkerDb())
        {
            await new Verso.Application.Ftps.FtpsConnectionTestRunner(db, protector, ftps, new Verso.Application.Ftps.FtpsConnectionOptions(), TimeProvider.System).RunAsync(testId, CancellationToken.None); // Worker: connect, record
        }

        Assert.Equal("lp-ftps-secret", Assert.Single(ftps.Probed).Password); // decrypted in the Worker only
        using var done = await client.GetAsync(new Uri($"/api/v1/ftps-connections/tests/{testId}", UriKind.Relative));                 // API: read the result
        Assert.Equal("Succeeded", (await ExecutionTestKit.ReadAsync(done)).GetProperty("status").GetString());

        await using (var db = grants.WorkerDb())
        {
            var polling = new Verso.Application.Ftps.FtpsFolderPolling(db, protector, ftps, new Verso.Application.Ftps.FtpsConnectionOptions(), new Verso.Application.Ftps.FtpsInputOptions(),
                new RecordingExecutionJobs(), TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
            await polling.RunOnceAsync(CancellationToken.None);                                                                            // Worker: reads watches and connections
            Assert.Equal(1, await new Verso.Application.Ftps.FtpsConnectionTestRunner(db, protector, ftps, new Verso.Application.Ftps.FtpsConnectionOptions(), new ShiftedClock(TimeSpan.FromDays(2))).CleanupAsync(CancellationToken.None)); // Worker: cleanup
        }
    }

    [Fact]
    public async Task PrinterConnectionTestAndPrintJobs_RunUnderTheApiAndWorkerRoles()
    {
        using var client = grants.Api.CreateClient();
        var key = $"lppr-{Guid.NewGuid():N}"[..20];
        using var created = await client.PostAsJsonAsync(new Uri("/api/v1/printer-connections", UriKind.Relative),                      // API: create, encrypted password
            new { key, name = "LP printer", host = "printer.example.test", authType = "basic", userName = "print", password = "lp-print-secret", allowPrinting = true });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await ExecutionTestKit.ReadAsync(created)).GetProperty("id").GetGuid();
        using var test = await client.PostAsync(new Uri($"/api/v1/printer-connections/{id}/tests", UriKind.Relative), null);           // API: request a test
        Assert.Equal(HttpStatusCode.Accepted, test.StatusCode);
        var testId = (await ExecutionTestKit.ReadAsync(test)).GetProperty("id").GetGuid();

        var printer = new FakePrinterClient();
        var protector = grants.BaseFactory.Services.GetRequiredService<ISecretProtector>();
        var options = new Verso.Application.Printing.PrinterConnectionOptions();
        await using (var db = grants.WorkerDb())
        {
            await new Verso.Application.Printing.PrinterConnectionTestRunner(db, protector, printer, options, TimeProvider.System).RunAsync(testId, CancellationToken.None); // Worker: result, and what the printer offers
        }

        Assert.Equal("lp-print-secret", Assert.Single(printer.Settings).Password); // decrypted in the Worker only
        using var done = await client.GetAsync(new Uri($"/api/v1/printer-connections/tests/{testId}", UriKind.Relative));              // API: read the result
        Assert.Equal("Succeeded", (await ExecutionTestKit.ReadAsync(done)).GetProperty("status").GetString());
        using var choices = await client.GetAsync(new Uri("/api/v1/printer-connection-options", UriKind.Relative));
        Assert.Contains("tray-2", await choices.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        await using (var db = grants.WorkerDb())
        {
            var now = TimeProvider.System.GetUtcNow();
            db.PrintJobWaits.Add(Verso.Domain.Ingestion.PrintJobWait.Create(Guid.NewGuid(), "print", 0, key, 7, now.AddDays(-9), now.AddDays(-8), now.AddDays(-9)));
            await db.SaveChangesAsync();                                                                                                    // Worker: the wait of a run (here: one that is gone)
            var service = new Verso.Application.Printing.PrintDocumentService(db, protector, printer, options);
            await new Verso.Application.Printing.PrintJobPolling(db, service, new RecordingExecutionJobs(), TimeProvider.System, NullLogger<Verso.Application.Printing.PrintJobPolling>.Instance).PollAsync(CancellationToken.None);
            var later = new ShiftedClock(TimeSpan.FromDays(8));
            Assert.Equal(1, await new Verso.Application.Printing.PrintJobPolling(db, service, new RecordingExecutionJobs(), later, NullLogger<Verso.Application.Printing.PrintJobPolling>.Instance).CleanUpAsync(CancellationToken.None));
            Assert.Equal(1, await new Verso.Application.Printing.PrinterConnectionTestRunner(db, protector, printer, options, later).CleanupAsync(CancellationToken.None));
        }
    }

    [Fact]
    public async Task EmailRelayTest_RunsUnderTheApiAndWorkerRoles()
    {
        using var client = grants.Api.CreateClient();
        var key = $"lp-{Guid.NewGuid():N}"[..20];
        using var created = await client.PostAsJsonAsync(new Uri("/api/v1/email-relays", UriKind.Relative),                       // API: create a relay, encrypted password
            new { key, name = "LP relay", host = "smtp.relay.example", fromAddress = "verso@bank.example", userName = "svc", password = "lp-secret-pass" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var relayId = (await ExecutionTestKit.ReadAsync(created)).GetProperty("id").GetGuid();

        using var test = await client.PostAsJsonAsync(new Uri($"/api/v1/email-relays/{relayId}/tests", UriKind.Relative), new { toAddress = "me@bank.example" }); // API: request a test
        Assert.Equal(HttpStatusCode.Accepted, test.StatusCode);
        var testId = (await ExecutionTestKit.ReadAsync(test)).GetProperty("id").GetGuid();

        var email = new FakeEmailSender();
        await using (var db = grants.WorkerDb())
        {
            await new EmailRelayTestRunner(db, email, TimeProvider.System).RunAsync(testId, CancellationToken.None);             // Worker: send it, record the result
        }

        Assert.Equal(key, Assert.Single(email.Sent).Relay);
        using var done = await client.GetAsync(new Uri($"/api/v1/email-relays/tests/{testId}", UriKind.Relative));               // API: read the result
        Assert.Equal("Succeeded", (await ExecutionTestKit.ReadAsync(done)).GetProperty("status").GetString());
        await using (var db = grants.WorkerDb())
        {
            Assert.Equal(1, await new EmailRelayTestRunner(db, email, new ShiftedClock(TimeSpan.FromDays(2))).CleanupAsync(CancellationToken.None)); // Worker: cleanup
        }
    }

    [Fact]
    public async Task FolderInput_RunsUnderTheApiAndWorkerRoles()
    {
        var root = Path.Combine(Path.GetTempPath(), "verso-test-folders", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "in"));
        Directory.CreateDirectory(Path.Combine(root, "out"));
        try
        {
            var folders = new LocalFolderAccess(Options.Create(new FolderAccessOptions
            {
                Locations = new()
                {
                    ["lp-in"] = new() { Name = "In", Path = Path.Combine(root, "in"), Input = true },
                    ["lp-out"] = new() { Name = "Out", Path = Path.Combine(root, "out"), Output = true },
                },
            }));
            var jobs = new RecordingExecutionJobs();
            async Task<FolderPassResult> PassAsync(Func<FolderIngestion, Task<FolderPassResult>> action)
            {
                await using var db = grants.WorkerDb();
                var executions = new ExecutionService(db, jobs, new WorkerUser(), TimeProvider.System, NullLogger<ExecutionService>.Instance);
                return await action(new FolderIngestion(db, folders, executions, new FolderIngestionOptions { SettleTime = TimeSpan.Zero }, TimeProvider.System, NullLogger<FolderIngestion>.Instance));
            }

            await PassAsync(async i => { await i.SyncLocationsAsync(CancellationToken.None); return null!; }); // Worker: report locations
            using var client = grants.Api.CreateClient();
            var kit = new ExecutionTestKit(grants.BaseFactory, client);
            var trigger = JsonNode.Parse("""
                { "id": "trigger", "type": "folder-input", "title": "Folder", "position": { "x": 0, "y": 80 },
                  "config": { "sourceLocation": "lp-in", "sourceSubfolder": "", "pattern": "*.json", "includeSubfolders": false, "interval": "every-minute",
                              "processedLocation": "lp-out", "processedSubfolder": "processed", "failedLocation": "lp-out", "failedSubfolder": "failed" } }
                """)!;
            await kit.PublishInvoiceWorkflowAsync(trigger: trigger);                                     // API: validate against locations, publish

            using var test = await client.PostAsJsonAsync(new Uri("/api/v1/folder-access-tests", UriKind.Relative),
                new { targets = new[] { new { role = "source", location = "lp-in", subfolder = "" } } });       // API: request a test
            Assert.Equal(HttpStatusCode.Accepted, test.StatusCode);
            var testId = (await ExecutionTestKit.ReadAsync(test)).GetProperty("id").GetGuid();
            await using (var db = grants.WorkerDb())
            {
                await new FolderAccessTestRunner(db, folders, TimeProvider.System).RunAsync(testId, CancellationToken.None); // Worker: run it
            }

            var sample = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "invoice", "sample.json"));
            File.WriteAllText(Path.Combine(root, "in", "a.json"), sample);
            File.WriteAllText(Path.Combine(root, "in", "copy.json"), sample);
            var busy = Path.Combine(root, "in", "busy.json");
            File.WriteAllText(busy, "{}");
            using (new FileStream(busy, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                await PassAsync(i => i.RunOnceAsync(CancellationToken.None));                             // Worker: claim, submit, duplicate, release a busy file
            }

            var execution = Assert.Single(jobs.Enqueued);
            await RunAsWorkerAsync(execution);
            await PassAsync(i => i.RunOnceAsync(CancellationToken.None));                                 // Worker: move files
            await using (var db = grants.WorkerDb())
            {
                await new FolderAccessTestRunner(db, folders, new ShiftedClock(TimeSpan.FromDays(2))).CleanupAsync(CancellationToken.None); // Worker: cleanup
            }

            Assert.True(File.Exists(Path.Combine(root, "out", "processed", "a.json")));
            Assert.True(File.Exists(Path.Combine(root, "out", "failed", "copy.json")));
            var workflowId = await kit.WithDbAsync(db => db.FolderWatches.Select(w => w.WorkflowId).SingleAsync());
            using var status = await client.GetAsync(new Uri($"/api/v1/workflows/{workflowId}/folder-input", UriKind.Relative)); // API: read status
            Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task FileUpload_RunsUnderTheApiAndWorkerRoles()
    {
        using var client = grants.Api.CreateClient();
        var kit = new ExecutionTestKit(grants.BaseFactory, client);
        var trigger = JsonNode.Parse("""
            { "id": "trigger", "type": "file-upload", "title": "File upload", "position": { "x": 0, "y": 80 },
              "config": { "accept": "PDF", "maxSize": "1mb", "who": "staff" } }
            """)!;
        var key = await kit.PublishInvoiceWorkflowAsync(trigger: trigger);
        static byte[] Pdf() => System.Text.Encoding.ASCII.GetBytes($"%PDF-1.7\n% synthetic {Guid.NewGuid():N}\n%%EOF\n");
        async Task<(HttpStatusCode Status, Guid ExecutionId)> UploadAsync(byte[] bytes)
        {
            using var form = new MultipartFormDataContent { { new ByteArrayContent(bytes), "file", "statement.pdf" } };
            using var response = await client.PostAsync(new Uri($"/api/v1/workflows/{key}/uploads", UriKind.Relative), form);
            var status = response.StatusCode;
            var body = await ExecutionTestKit.ReadAsync(response);
            Assert.True(body.TryGetProperty("executionId", out var id), $"{(int)status}: {body}");
            return (status, id.GetGuid());
        }

        var (accepted, executionId) = await UploadAsync(Pdf());                                          // API: stage, start the run, link it
        Assert.Equal(HttpStatusCode.Accepted, accepted);
        await RunAsWorkerAsync(executionId);                                                             // Worker: take the file
        var uploadStep = (await kit.GetExecutionAsync(executionId)).GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == "trigger");
        Assert.Equal("Succeeded", uploadStep.GetProperty("status").GetString());

        var again = Pdf();
        var (_, first) = await UploadAsync(again);
        await kit.WithDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE [ingestion].[Uploads] SET [Status] = 'Expired', [Content] = NULL WHERE [ExecutionId] = {first}"));
        var (reuploaded, second) = await UploadAsync(again);                                             // API: drop the expired row, start a new run
        Assert.Equal(HttpStatusCode.Accepted, reuploaded);
        Assert.NotEqual(first, second);

        var workflowId = await kit.WithDbAsync(db => db.Uploads.Where(u => u.ExecutionId == executionId).Select(u => u.WorkflowId).SingleAsync());
        var orphan = Verso.Domain.Ingestion.Upload.Stage(workflowId, "orphan.pdf", ".pdf", "application/pdf", Pdf(), new string('c', 64), "synthetic", DateTimeOffset.UtcNow.AddDays(-2));
        await kit.WithDbAsync(db => { db.Uploads.Add(orphan); return db.SaveChangesAsync(); });
        await using (var db = grants.WorkerDb())
        {
            Assert.True(await new Verso.Application.Uploads.UploadRetention(db, TimeProvider.System, Options.Create(new Verso.Application.Uploads.UploadOptions())).RunOnceAsync(CancellationToken.None) >= 1); // Worker: retention
        }

        Assert.False(await kit.WithDbAsync(db => db.Uploads.AnyAsync(u => u.Id == orphan.Id)));
    }

    // ----- Deleting never-run workflows (ADR 0057): only through workflows.DeleteNeverRunWorkflow, which the API may execute -----

    private static async Task<(Guid Id, string Key)> NewWorkflowAsync(HttpClient client)
    {
        var key = $"del-{Guid.NewGuid():N}"[..24];
        using var created = await client.PostAsJsonAsync(new Uri("/api/v1/workflows", UriKind.Relative), new { key, name = "Delete me" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return ((await ExecutionTestKit.ReadAsync(created)).GetProperty("id").GetGuid(), key);
    }

    private static async Task DeactivateAsync(HttpClient client, Guid id)
    {
        using var response = await client.PostAsync(new Uri($"/api/v1/workflows/{id}/deactivate", UriKind.Relative), null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<int> DeleteAsApiAsync(Guid id)
    {
        await using var db = grants.DbAs(LeastPrivilegeFixture.ApiUser);
        var result = new SqlParameter("@r", System.Data.SqlDbType.Int) { Direction = System.Data.ParameterDirection.Output };
        await db.Database.ExecuteSqlRawAsync("EXEC [workflows].[DeleteNeverRunWorkflow] @WorkflowId = @id, @Result = @r OUTPUT", new SqlParameter("@id", id), result);
        return (int)result.Value;
    }

    private static Task<bool> WorkflowExistsAsync(ExecutionTestKit kit, Guid id) =>
        kit.WithDbAsync(async db => await db.Workflows.AnyAsync(w => w.Id == id) || await db.WorkflowVersions.AnyAsync(v => v.WorkflowId == id));

    [Fact]
    public async Task DeleteNeverRunWorkflow_RemovesADeactivatedUnrunWorkflow_WithItsVersionsAndWatcher()
    {
        using var client = grants.Api.CreateClient();
        var kit = new ExecutionTestKit(grants.BaseFactory, client);
        var (id, key) = await NewWorkflowAsync(client);
        await kit.WithDbAsync(db => { db.ErpWatches.Add(Verso.Domain.Ingestion.ErpWatch.Start(id, "erp", key, "erp", "0 * * * * | UTC", null)); db.ScheduleWatches.Add(Verso.Domain.Ingestion.ScheduleWatch.Start(id, "trigger", key, "0 * * * *", null)); return db.SaveChangesAsync(); });
        await DeactivateAsync(client, id);

        Assert.Equal(0, await DeleteAsApiAsync(id));

        Assert.False(await WorkflowExistsAsync(kit, id));
        Assert.False(await kit.WithDbAsync(db => db.ScheduleWatches.AnyAsync(w => w.WorkflowId == id)));
        Assert.False(await kit.WithDbAsync(db => db.ErpWatches.AnyAsync(w => w.WorkflowId == id)));
    }

    [Fact]
    public async Task DeleteNeverRunWorkflow_RefusesAnUnknownOrActiveWorkflow()
    {
        using var client = grants.Api.CreateClient();
        var kit = new ExecutionTestKit(grants.BaseFactory, client);
        var (id, _) = await NewWorkflowAsync(client);

        Assert.Equal(1, await DeleteAsApiAsync(Guid.NewGuid()));
        Assert.Equal(2, await DeleteAsApiAsync(id));
        Assert.True(await WorkflowExistsAsync(kit, id));
    }

    [Fact]
    public async Task DeleteNeverRunWorkflow_RefusesAWorkflowThatHasRun()
    {
        using var client = grants.Api.CreateClient();
        var kit = new ExecutionTestKit(grants.BaseFactory, client);
        var key = await kit.PublishInvoiceWorkflowAsync();
        await kit.SubmitNewAsync(key, ExecutionTestKit.Sample);
        var id = await kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == key).Select(w => w.Id).SingleAsync());
        await DeactivateAsync(client, id);

        Assert.Equal(3, await DeleteAsApiAsync(id));
        Assert.True(await WorkflowExistsAsync(kit, id));
    }

    [Fact]
    public async Task DeleteNeverRunWorkflow_RefusesAWorkflowWithAnInputRecord()
    {
        using var client = grants.Api.CreateClient();
        var kit = new ExecutionTestKit(grants.BaseFactory, client);
        var (id, _) = await NewWorkflowAsync(client);
        var upload = Verso.Domain.Ingestion.Upload.Stage(id, "kept.pdf", ".pdf", "application/pdf", System.Text.Encoding.ASCII.GetBytes("%PDF-1.7\n%%EOF\n"), new string('d', 64), "synthetic", DateTimeOffset.UtcNow);
        await kit.WithDbAsync(db => { db.Uploads.Add(upload); return db.SaveChangesAsync(); });
        await DeactivateAsync(client, id);

        Assert.Equal(4, await DeleteAsApiAsync(id));
        Assert.True(await WorkflowExistsAsync(kit, id));
        Assert.True(await kit.WithDbAsync(db => db.Uploads.AnyAsync(u => u.Id == upload.Id)));
    }

    // ----- Deleting unused templates (ADR 0058): only through templates.DeleteUnusedTemplate, which the API may execute -----

    private async Task<int> DeleteTemplateAsApiAsync(Guid id)
    {
        await using var db = grants.DbAs(LeastPrivilegeFixture.ApiUser);
        var result = new SqlParameter("@r", System.Data.SqlDbType.Int) { Direction = System.Data.ParameterDirection.Output };
        await db.Database.ExecuteSqlRawAsync("EXEC [templates].[DeleteUnusedTemplate] @TemplateId = @id, @Result = @r OUTPUT", new SqlParameter("@id", id), result);
        return (int)result.Value;
    }

    private static Task<bool> TemplateExistsAsync(ExecutionTestKit kit, Guid id) =>
        kit.WithDbAsync(async db => await db.Templates.AnyAsync(t => t.Id == id) || await db.TemplateVersions.AnyAsync(v => v.TemplateId == id));

    /// <summary>The template the invoice workflow <paramref name="workflowKey"/> refers to (its id is in the definition text).</summary>
    private static async Task<Guid> TemplateOfAsync(ExecutionTestKit kit, string workflowKey)
    {
        var definition = await kit.WithDbAsync(db => db.WorkflowVersions.Where(v => db.Workflows.Any(w => w.Id == v.WorkflowId && w.Key == workflowKey)).Select(v => v.Definition).SingleAsync());
        var ids = await kit.WithDbAsync(db => db.Templates.Select(t => t.Id).ToListAsync());
        return ids.Single(id => definition.Contains(id.ToString(), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DeleteUnusedTemplate_RemovesAnUnusedTemplate_WithItsVersionsAndPreviews()
    {
        using var client = grants.Api.CreateClient();
        var kit = new ExecutionTestKit(grants.BaseFactory, client);
        var id = await kit.PublishInvoiceTemplateAsync();
        var versionId = await kit.WithDbAsync(db => db.TemplateVersions.Where(v => v.TemplateId == id).Select(v => v.Id).FirstAsync());
        await kit.WithDbAsync(db =>
        {
            db.PdfPreviews.Add(new Verso.Domain.Templates.PdfPreview(id, versionId, "Preview", Verso.Domain.Templates.PageSettings.DefaultA4, "{}", "{}", "synthetic", DateTimeOffset.UtcNow));
            return db.SaveChangesAsync();
        });

        Assert.Equal(0, await DeleteTemplateAsApiAsync(id));

        Assert.False(await TemplateExistsAsync(kit, id));
        Assert.False(await kit.WithDbAsync(db => db.PdfPreviews.AnyAsync(p => p.TemplateId == id)));
    }

    [Fact]
    public async Task DeleteUnusedTemplate_RefusesAnUnknownTemplate_AndOneAWorkflowRefersTo()
    {
        using var client = grants.Api.CreateClient();
        var kit = new ExecutionTestKit(grants.BaseFactory, client);
        var key = await kit.PublishInvoiceWorkflowAsync();
        var used = await TemplateOfAsync(kit, key);

        Assert.Equal(1, await DeleteTemplateAsApiAsync(Guid.NewGuid()));
        Assert.Equal(2, await DeleteTemplateAsApiAsync(used));
        Assert.True(await TemplateExistsAsync(kit, used));
    }

    [Fact]
    public async Task DeleteUnusedTemplate_RefusesATemplateARunOrADocumentUsed()
    {
        using var client = grants.Api.CreateClient();
        var kit = new ExecutionTestKit(grants.BaseFactory, client);
        var key = await kit.PublishInvoiceWorkflowAsync();
        var run = await kit.SubmitNewAsync(key, ExecutionTestKit.Sample);
        await RunAsWorkerAsync(run); // a document of the run exists
        var ranWith = await kit.WithDbAsync(db => db.Documents.Where(d => d.ExecutionId == run).Select(d => d.TemplateVersionId).FirstAsync());

        // Two unused templates stand in for ones a workflow no longer names: one a run pinned, one a document came from.
        var viaRun = await kit.PublishInvoiceTemplateAsync();
        var viaDocument = await kit.PublishInvoiceTemplateAsync();
        var runVersion = await kit.WithDbAsync(db => db.TemplateVersions.Where(v => v.TemplateId == viaRun).Select(v => v.Id).FirstAsync());
        var documentVersion = await kit.WithDbAsync(db => db.TemplateVersions.Where(v => v.TemplateId == viaDocument).Select(v => v.Id).FirstAsync());
        await kit.WithDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE [executions].[Executions] SET [ResolvedTemplateVersions] = {$"{{\"generate\":\"{runVersion}\"}}"} WHERE [Id] = {run}"));
        await kit.WithDbAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE [documents].[Documents] SET [TemplateVersionId] = {documentVersion} WHERE [ExecutionId] = {run}"));

        Assert.NotNull(ranWith);
        Assert.Equal(3, await DeleteTemplateAsApiAsync(viaRun));
        Assert.Equal(3, await DeleteTemplateAsApiAsync(viaDocument));
        Assert.True(await TemplateExistsAsync(kit, viaRun));
        Assert.True(await TemplateExistsAsync(kit, viaDocument));
    }

    private sealed class ShiftedClock(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + offset;
    }

    [Theory]
    [InlineData(LeastPrivilegeFixture.ApiUser, "UPDATE [audit].[AuditEntries] SET [ActorName] = N'x'")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [audit].[AuditEntries]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "UPDATE [audit].[AuditEntries] SET [ActorName] = N'x'")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "DELETE FROM [audit].[AuditEntries]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "UPDATE [documents].[ArchiveRecords] SET [FolderPath] = N'x'")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "DELETE FROM [documents].[ArchiveRecords]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "DELETE FROM [documents].[Documents]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "DELETE FROM [executions].[ExecutionEvents]")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [mail].[EmailRelays]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "DELETE FROM [mail].[EmailRelays]")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[Webhooks]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "DELETE FROM [connections].[Webhooks]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "UPDATE [connections].[Webhooks] SET [Path] = N'/x'")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "UPDATE [connections].[Webhooks] SET [IsActive] = 1")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[WebhookDeliveries]")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[ApiConnections]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "DELETE FROM [connections].[ApiConnections]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "UPDATE [connections].[ApiConnections] SET [BaseUrl] = N'x'")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[ApiConnectionTests]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "INSERT INTO [connections].[ApiConnectionTests] ([Id], [ConnectionId], [ConnectionKey], [Status], [RequestedBy], [RequestedAt]) VALUES (NEWID(), NEWID(), N'x', N'Queued', N'x', SYSDATETIMEOFFSET())")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[SmsConnections]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "DELETE FROM [connections].[SmsConnections]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "UPDATE [connections].[SmsConnections] SET [BaseUrl] = N'x'")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[SmsConnectionTests]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "INSERT INTO [connections].[SmsConnectionTests] ([Id], [ConnectionId], [ConnectionKey], [Status], [RequestedBy], [RequestedAt]) VALUES (NEWID(), NEWID(), N'x', N'Queued', N'x', SYSDATETIMEOFFSET())")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[MailboxConnections]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "DELETE FROM [connections].[MailboxConnections]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "UPDATE [connections].[MailboxConnections] SET [Server] = N'x'")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[MailboxConnectionTests]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "INSERT INTO [connections].[MailboxConnectionTests] ([Id], [ConnectionId], [ConnectionKey], [Status], [RequestedBy], [RequestedAt]) VALUES (NEWID(), NEWID(), N'x', N'Queued', N'x', SYSDATETIMEOFFSET())")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[SftpConnections]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "DELETE FROM [connections].[SftpConnections]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "UPDATE [connections].[SftpConnections] SET [Host] = N'x'")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "UPDATE [connections].[SftpConnections] SET [AllowUploads] = 1")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[SftpConnectionTests]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "INSERT INTO [connections].[SftpConnectionTests] ([Id], [ConnectionId], [ConnectionKey], [Status], [RequestedBy], [RequestedAt]) VALUES (NEWID(), NEWID(), N'x', N'Queued', N'x', SYSDATETIMEOFFSET())")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[FtpsConnections]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "DELETE FROM [connections].[FtpsConnections]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "UPDATE [connections].[FtpsConnections] SET [AllowReading] = 1")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "UPDATE [connections].[FtpsConnections] SET [AllowUploads] = 1")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[FtpsConnectionTests]")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[SharePointConnections]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "DELETE FROM [connections].[SharePointConnections]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "UPDATE [connections].[SharePointConnections] SET [AllowReading] = 1")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[SharePointConnectionTests]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "INSERT INTO [connections].[SharePointConnectionTests] ([Id], [ConnectionId], [ConnectionKey], [Status], [RequestedBy], [RequestedAt]) VALUES (NEWID(), NEWID(), N'x', N'Queued', N'x', SYSDATETIMEOFFSET())")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "DELETE FROM [ingestion].[SharePointItems]")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[AzureBlobConnections]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "DELETE FROM [connections].[AzureBlobConnections]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "UPDATE [connections].[AzureBlobConnections] SET [AllowReading] = 1")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[AzureBlobConnectionTests]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "INSERT INTO [connections].[AzureBlobConnectionTests] ([Id], [ConnectionId], [ConnectionKey], [Status], [RequestedBy], [RequestedAt]) VALUES (NEWID(), NEWID(), N'x', N'Queued', N'x', SYSDATETIMEOFFSET())")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "DELETE FROM [ingestion].[AzureBlobItems]")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[S3Connections]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "DELETE FROM [connections].[S3Connections]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "UPDATE [connections].[S3Connections] SET [AllowReading] = 1")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[S3ConnectionTests]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "INSERT INTO [connections].[S3ConnectionTests] ([Id], [ConnectionId], [ConnectionKey], [Status], [RequestedBy], [RequestedAt]) VALUES (NEWID(), NEWID(), N'x', N'Queued', N'x', SYSDATETIMEOFFSET())")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "DELETE FROM [ingestion].[S3Items]")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[AiConnections]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "DELETE FROM [connections].[AiConnections]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "UPDATE [connections].[AiConnections] SET [AllowAssistant] = 1")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[AiConnectionTests]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "INSERT INTO [connections].[AiConnectionTests] ([Id], [ConnectionId], [ConnectionKey], [Model], [Status], [RequestedBy], [RequestedAt]) VALUES (NEWID(), NEWID(), N'x', N'm', N'Queued', N'x', SYSDATETIMEOFFSET())")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[PrinterConnections]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "DELETE FROM [connections].[PrinterConnections]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "UPDATE [connections].[PrinterConnections] SET [AllowPrinting] = 1")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "UPDATE [connections].[PrinterConnections] SET [Host] = N'x'")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[PrinterConnectionTests]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "INSERT INTO [connections].[PrinterConnectionTests] ([Id], [ConnectionId], [ConnectionKey], [Status], [RequestedBy], [RequestedAt]) VALUES (NEWID(), NEWID(), N'x', N'Queued', N'x', SYSDATETIMEOFFSET())")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "INSERT INTO [connections].[FtpsConnectionTests] ([Id], [ConnectionId], [ConnectionKey], [Status], [RequestedBy], [RequestedAt]) VALUES (NEWID(), NEWID(), N'x', N'Queued', N'x', SYSDATETIMEOFFSET())")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[MappingSuggestions]")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [templates].[TextRequests]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "INSERT INTO [templates].[TextRequests] ([Id], [TemplateId], [Email], [ConnectionKey], [Model], [Language], [Tone], [Length], [Description], [Fields], [Status], [RequestedBy], [RequestedAt]) VALUES (NEWID(), NEWID(), 0, N'x', N'x', N'en', N'x', N'x', N'x', N'[]', N'Queued', N'x', SYSDATETIMEOFFSET())")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "INSERT INTO [connections].[MappingSuggestions] ([Id], [ConnectionKey], [Model], [SourceFields], [TargetFields], [Status], [RequestedBy], [RequestedAt]) VALUES (NEWID(), N'x', N'x', N'[]', N'[]', N'Queued', N'x', SYSDATETIMEOFFSET())")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[DatabaseConnections]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "DELETE FROM [connections].[DatabaseConnections]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "UPDATE [connections].[DatabaseConnections] SET [Server] = N'x'")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [connections].[DatabaseConnectionTests]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "INSERT INTO [connections].[DatabaseConnectionTests] ([Id], [ConnectionId], [ConnectionKey], [Status], [RequestedBy], [RequestedAt]) VALUES (NEWID(), NEWID(), N'x', N'Queued', N'x', SYSDATETIMEOFFSET())")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [mail].[EmailRelayTests]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "INSERT INTO [mail].[EmailRelayTests] ([Id], [RelayId], [RelayKey], [Status], [RequestedBy], [RequestedAt]) VALUES (NEWID(), NEWID(), N'x', N'Queued', N'x', SYSDATETIMEOFFSET())")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "UPDATE [mail].[EmailRelays] SET [Host] = N'x'")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "INSERT INTO [documents].[ArchiveRecords] ([Id], [DocumentId], [ArchivedAt], [Retention], [FolderPath], [Metadata], [SearchText]) VALUES (NEWID(), NEWID(), SYSDATETIMEOFFSET(), '7y', N'x', N'{{}}', N'')")] // {{}}: ExecuteSqlRaw reads braces as format placeholders
    [InlineData(LeastPrivilegeFixture.ApiUser, "UPDATE [documents].[Documents] SET [FileName] = N'x'")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [templates].[TemplateVersions]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "UPDATE [templates].[TemplateVersions] SET [UpdatedBy] = N'x'")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "UPDATE [workflows].[WorkflowVersions] SET [UpdatedBy] = N'x'")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [workflows].[Workflows]")]        // only through the procedure (ADR 0057)
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [workflows].[WorkflowVersions]")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "DECLARE @r int; EXEC [workflows].[DeleteNeverRunWorkflow] @WorkflowId = '00000000-0000-0000-0000-000000000000', @Result = @r OUTPUT")] // the Worker never deletes workflows
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [templates].[Templates]")]        // only through the procedure (ADR 0058)
    [InlineData(LeastPrivilegeFixture.WorkerUser, "DECLARE @r int; EXEC [templates].[DeleteUnusedTemplate] @TemplateId = '00000000-0000-0000-0000-000000000000', @Result = @r OUTPUT")] // the Worker never deletes templates
    [InlineData(LeastPrivilegeFixture.ApiUser, "CREATE TABLE [dbo].[Sneaky] ([Id] int)")]
    [InlineData(LeastPrivilegeFixture.WorkerUser, "ALTER TABLE [audit].[AuditEntries] ADD [Sneaky] int NULL")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "UPDATE [ingestion].[FolderFiles] SET [Status] = N'Completed'")]      // only the Worker changes ingestion records
    [InlineData(LeastPrivilegeFixture.ApiUser, "INSERT INTO [ingestion].[FolderLocations] ([Key], [Name], [AllowInput], [AllowOutput], [Enabled], [ReportedBy], [UpdatedAt]) VALUES ('c-drive', N'C', 1, 1, 1, N'x', SYSDATETIMEOFFSET())")] // only the Worker reports locations
    [InlineData(LeastPrivilegeFixture.WorkerUser, "DELETE FROM [ingestion].[FolderLocations]")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [ingestion].[DedupKeys]")] // only the Worker claims and releases Deduplicate keys (ADR 0033)
    [InlineData(LeastPrivilegeFixture.ApiUser, "INSERT INTO [ingestion].[DedupKeys] ([Id], [WorkflowId], [KeyPath], [KeyHash], [ExecutionId], [NodeId], [Iteration], [ClaimedAt], [ExpiresAt]) VALUES (NEWID(), NEWID(), N'x', REPLICATE('0', 64), NEWID(), N'x', 0, SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET())")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [ingestion].[EventWaits]")] // only the Worker parks runs and removes resolved waits (ADR 0036)
    [InlineData(LeastPrivilegeFixture.ApiUser, "INSERT INTO [ingestion].[EventWaits] ([Id], [WorkflowId], [ExecutionId], [NodeId], [Iteration], [EventName], [KeyHash], [CreatedAt], [DueAt]) VALUES (NEWID(), NEWID(), NEWID(), N'x', 0, N'x', REPLICATE('0', 64), SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET())")]
    [InlineData(LeastPrivilegeFixture.ApiUser, "DELETE FROM [assistant].[Messages]")] // only the Worker cleans up Assistant messages (ADR 0045)
    [InlineData(LeastPrivilegeFixture.WorkerUser, "INSERT INTO [assistant].[Messages] ([Id], [ConversationId], [ConnectionKey], [Model], [Question], [Context], [Status], [AskedBy], [AskedAt]) VALUES (NEWID(), NEWID(), N'x', N'x', N'x', N'x', N'Queued', N'x', SYSDATETIMEOFFSET())")]
    public async Task ForbiddenChanges_AreRefusedByTheDatabase(string user, string sql)
    {
        await using var db = grants.DbAs(user);

        var ex = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlRawAsync(sql));

        Assert.Contains(ex.Number, PermissionDenied);
    }

    /// <summary>SQL Server "permission denied" errors: object, column, CREATE, ALTER (missing object or permission).</summary>
    private static readonly int[] PermissionDenied = [229, 230, 262, 1088, 4902];

    private async Task RunAsWorkerAsync(Guid executionId)
    {
        await using var db = grants.WorkerDb();
        await new ExecutionEngine(db, new FakePdfPrinter(), new FakeDocxWriter(), new FakePdfCombiner(), new FakePdfProtector(), new FakePdfPasswords(), new FakePdfSeals(), new FakeEmailSender(), new FakePrintSpooler(), new FakeDatabaseQuery(), new FakeDatabaseWrite(), new FakeApiFetch(), new FakeApiDelivery(), new FakeSoapCall(), new FakeAiExtract(), new FakeSmsSend(), new FakeSftpUpload(), new FakeFtpsUpload(), new FakeMetadataFolderWriter(), new FakeSignatureSend(), new FakePrintDocuments(), new FakeSharePointFetch(), new FakeSharePointLookup(), new FakeAzureBlobFetch(), new FakeS3Fetch(), new Verso.Scripting.JintScriptRunner(), new Verso.Infrastructure.Ingestion.DedupKeyStore(db), _store, new RecordingExecutionJobs(), TimeProvider.System, NullLogger<ExecutionEngine>.Instance)
            .RunAsync(executionId, CancellationToken.None);
    }
}
