using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Verso.Application;
using Verso.Application.Mail;
using Verso.Application.Executions;
using Verso.Application.Signatures;
using Verso.Domain.Executions;

namespace Verso.Api.Tests;

/// <summary>Stands in for DocuSign behind <see cref="SignatureService"/> for the follow-up: answers a status and a signed PDF per envelope. Never connects.</summary>
internal sealed class FakeDocuSignClient : IDocuSignClient
{
    public Dictionary<string, SignatureStatusResult> Statuses { get; } = [];
    public SignatureDownloadResult Download { get; set; } = SignatureDownloadResult.Of(Encoding.ASCII.GetBytes("%PDF-1.7 signed by everyone"));
    public List<string> StatusAsked { get; } = [];
    public List<DocuSignSettings> Settings { get; } = [];

    public Task<SignatureProbeResult> ProbeAsync(DocuSignSettings settings, CancellationToken ct)
    {
        Settings.Add(settings);
        return Task.FromResult(SignatureProbeResult.Success("Verso Demo Account"));
    }

    public Task<SignatureSendResult> SendAsync(DocuSignSettings settings, EnvelopeDraft draft, CancellationToken ct)
    {
        Settings.Add(settings);
        return Task.FromResult(SignatureSendResult.Success(Guid.NewGuid().ToString(), 201, 3));
    }

    public Task<SignatureStatusResult> StatusAsync(DocuSignSettings settings, string envelopeId, CancellationToken ct)
    {
        Settings.Add(settings);
        StatusAsked.Add(envelopeId);
        return Task.FromResult(Statuses.TryGetValue(envelopeId, out var status) ? status : SignatureStatusResult.Of("sent"));
    }

    public Task<SignatureDownloadResult> DownloadAsync(DocuSignSettings settings, string envelopeId, int maxBytes, CancellationToken ct) => Task.FromResult(Download);
}

/// <summary>
/// The Request e-signature step in a real run (ADR 0042): the run's PDF goes to DocuSign once as an envelope to the signers built from the data, and the
/// run waits; the Worker's follow-up resumes it down 'signed' with the signed PDF as the document, or 'not-signed' when declined, voided, past due or
/// unreadable for too long. Data that can't make the envelope, or an envelope DocuSign refuses as invalid, rejects the run; every other failure fails it
/// and is never retried; a step found Running is an unknown outcome. The sending is a <see cref="FakeSignatureSend"/>, DocuSign behind the follow-up a
/// <see cref="FakeDocuSignClient"/>.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class RequestSignatureExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _printer = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private readonly FakeSignatureSend _send = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private static JsonObject Sign(string connection = "docusign-demo", string recipients = "{{customer.name}} <{{customer.email}}>", string order = "sequential", string expires = "7d") => new()
    {
        ["connection"] = connection,
        ["recipients"] = recipients,
        ["subject"] = "Please sign {{invoice.number}}",
        ["message"] = "Invoice {{invoice.number}} for {{customer.name}}",
        ["anchor"] = "",
        ["order"] = order,
        ["expires"] = expires,
    };

    private static JsonElement Step(JsonElement execution, string nodeId) =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId);

    private Task RunEngineAsync(Guid id, CancellationToken ct = default) => Kit.RunEngineAsync(id, _printer, _store, _jobs, signatures: _send, ct: ct);

    private async Task<(Guid Id, JsonElement Done)> RunAsync(JsonObject config, JsonNode? data = null, bool notSignedToArchive = false)
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(signatureConfig: config, notSignedToArchive: notSignedToArchive);
        var id = await Kit.SubmitNewAsync(key, data ?? ExecutionTestKit.Sample);
        await RunEngineAsync(id);
        return (id, await Kit.GetExecutionAsync(id));
    }

    /// <summary>An active connection with a stored key and the switch on, through the API (the key is never parsed there).</summary>
    private async Task<string> CreateConnectionAsync()
    {
        var key = $"ds-{Guid.NewGuid():N}"[..20];
        var response = await _client.PostAsJsonAsync("/api/v1/signature-connections", new
        {
            key, name = "DocuSign " + key, environment = "demo", integrationKey = Guid.NewGuid().ToString(), userId = Guid.NewGuid().ToString(),
            accountId = Guid.NewGuid().ToString(), timeoutSeconds = 20, privateKey = SignatureConnectionApiTests.FakeKey, allowSending = true,
        });
        response.EnsureSuccessStatusCode();
        return key;
    }

    /// <summary>
    /// The follow-up as the Worker runs it, <paramref name="elapsed"/> after the request was made: the request's times are moved that far into the past
    /// (the clock stays real, so nothing the follow-up records is dated in the future). Polls until this run's request has been looked at (other open
    /// requests may come first in a pass; each one looked at is not due again for an interval).
    /// </summary>
    private async Task PollAsync(Guid executionId, FakeDocuSignClient docuSign, TimeSpan elapsed, bool untilLooked = true)
    {
        var before = await Kit.WithDbAsync(db => db.SignatureRequests.AsNoTracking().SingleAsync(r => r.ExecutionId == executionId));
        await Kit.WithDbAsync(db => db.SignatureRequests.Where(r => r.Id == before.Id).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.CreatedAt, before.CreatedAt - elapsed)
            .SetProperty(r => r.DueAt, before.DueAt - elapsed)
            .SetProperty(r => r.NextCheckAt, before.NextCheckAt - elapsed)));

        for (var pass = 0; pass < 20; pass++)
        {
            using (var scope = fixture.Factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<IVersoDbContext>();
                var service = new SignatureService(db, fixture.Factory.Services.GetRequiredService<ISecretProtector>(), docuSign);
                await new SignaturePolling(db, service, _store, _jobs, new SignaturePollingOptions(), TimeProvider.System, NullLogger<SignaturePolling>.Instance)
                    .PollAsync(CancellationToken.None);
            }

            var request = await Kit.WithDbAsync(db => db.SignatureRequests.AsNoTracking().SingleAsync(r => r.ExecutionId == executionId));
            if (!untilLooked || request.ResolvedAt is not null || request.LastCheckedAt is not null || request.LastError is not null)
            {
                return;
            }
        }

        Assert.Fail("The follow-up never looked at the request.");
    }

    private Task<List<string?>> AuditAsync(Guid id, string action) =>
        Kit.WithDbAsync(db => db.AuditEntries.Where(a => a.EntityId == id.ToString() && a.Action == action).Select(a => a.Details).ToListAsync());

    private Task<List<string>> EventTypesAsync(Guid id) =>
        Kit.WithDbAsync(db => db.ExecutionEvents.Where(e => e.ExecutionId == id).OrderBy(e => e.Id).Select(e => e.Type).ToListAsync());

    /// <summary>Sends for real through <paramref name="connection"/> and leaves the run waiting; the envelope id is unique to the test.</summary>
    private async Task<(Guid Id, string EnvelopeId)> SendAndWaitAsync(string connection, bool notSignedToArchive = false)
    {
        var envelopeId = Guid.NewGuid().ToString();
        _send.Result = SignatureSendResult.Success(envelopeId, 201, 4);
        var (id, waiting) = await RunAsync(Sign(connection), notSignedToArchive: notSignedToArchive);
        Assert.Equal("AwaitingApproval", waiting.GetProperty("status").GetString());
        return (id, envelopeId);
    }

    [Fact]
    public async Task Sends_the_runs_pdf_once_to_the_signers_from_the_data_and_waits()
    {
        var (id, done) = await RunAsync(Sign(recipients: "{{customer.name}} <{{customer.email}}>\n{{issuer.email}}"));

        Assert.Equal("AwaitingApproval", done.GetProperty("status").GetString());
        var step = Step(done, "sign");
        Assert.Equal("Waiting", step.GetProperty("status").GetString());
        Assert.Equal("Pending", Step(done, "archive").GetProperty("status").GetString());

        var (connection, draft) = Assert.Single(_send.Calls);
        Assert.Equal("docusign-demo", connection);
        Assert.Equal("Please sign INV-2026-003901", draft.Subject);
        Assert.Equal("Invoice INV-2026-003901 for Kestrel Logistics Ltd", draft.Message);
        Assert.Equal("INV-2026-003901.pdf", draft.DocumentName);
        Assert.Equal("pdf", draft.DocumentExtension);
        Assert.StartsWith("%PDF-1.7", Encoding.ASCII.GetString(draft.Content), StringComparison.Ordinal);
        Assert.Equal(7, draft.ExpireDays);
        Assert.Null(draft.Anchor);
        Assert.Equal(RequestSignatureStep.RequestKey(id, "sign", 0), draft.RequestKey);
        Assert.Matches("^verso-[0-9a-f]{32}$", draft.RequestKey);
        Assert.Equal(2, draft.Signers.Count);
        Assert.Equal(("Kestrel Logistics Ltd", "ap@kestrel-logistics.example", 1), (draft.Signers[0].Name, draft.Signers[0].Email, draft.Signers[0].RoutingOrder));
        Assert.Equal(2, draft.Signers[1].RoutingOrder); // sequential: one after the other
        Assert.Equal(draft.Signers[1].Email, draft.Signers[1].Name); // a bare address is its own name

        var result = step.GetProperty("result");
        Assert.Equal(FakeSignatureSend.EnvelopeId, result.GetProperty("envelopeId").GetString());
        Assert.Equal(2, result.GetProperty("signers").GetInt32());
        Assert.Equal(draft.RequestKey, result.GetProperty("requestKey").GetString());
        foreach (var hidden in new[] { "kestrel-logistics.example", "Kestrel Logistics", "Please sign" })
        {
            Assert.DoesNotContain(hidden, result.GetRawText(), StringComparison.Ordinal);
        }

        var request = await Kit.WithDbAsync(db => db.SignatureRequests.AsNoTracking().SingleAsync(r => r.ExecutionId == id));
        Assert.Equal(FakeSignatureSend.EnvelopeId, request.EnvelopeId);
        Assert.Equal("sign", request.NodeId);
        Assert.Null(request.ResolvedAt);
        Assert.InRange(request.DueAt - request.CreatedAt, TimeSpan.FromDays(8) - TimeSpan.FromSeconds(1), TimeSpan.FromDays(8) + TimeSpan.FromSeconds(1));
        Assert.Equal(request.CreatedAt + SignaturePollingOptions.FirstCheck, request.NextCheckAt);
        Assert.Contains(ExecutionEventTypes.SignatureRequested, await EventTypesAsync(id));

        var audit = Assert.Single(await AuditAsync(id, "SignatureRequestSent"));
        using var details = JsonDocument.Parse(audit!);
        Assert.Equal(["executionId", "nodeId", "iteration", "connection", "envelopeId", "signers", "requestKey"], details.RootElement.EnumerateObject().Select(p => p.Name));

        await RunEngineAsync(id); // a redelivered job does not send again while the run waits
        Assert.Equal(1, _send.CallCount);
        Assert.Equal("AwaitingApproval", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Any_order_gives_every_signer_the_same_routing_order()
    {
        await RunAsync(Sign(recipients: "{{customer.email}}\n{{issuer.email}}", order: "any", expires: "30d"));

        var draft = Assert.Single(_send.Calls).Draft;
        Assert.All(draft.Signers, s => Assert.Equal(1, s.RoutingOrder));
        Assert.Equal(30, draft.ExpireDays);
    }

    [Fact]
    public async Task A_completed_envelope_resumes_the_run_down_signed_with_the_signed_pdf_as_its_document()
    {
        var connection = await CreateConnectionAsync();
        var (id, envelopeId) = await SendAndWaitAsync(connection);
        var docuSign = new FakeDocuSignClient();

        await PollAsync(id, docuSign, TimeSpan.FromMinutes(5), untilLooked: false); // not due yet: DocuSign is not asked
        Assert.DoesNotContain(envelopeId, docuSign.StatusAsked);

        docuSign.Statuses[envelopeId] = SignatureStatusResult.Of("completed");
        await PollAsync(id, docuSign, TimeSpan.FromMinutes(16));

        Assert.Contains(id, _jobs.Enqueued);
        Assert.Equal(SignatureConnectionApiTests.FakeKey, docuSign.Settings[^1].PrivateKeyPem); // decrypted in memory, in the Worker only
        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var step = Step(done, "sign");
        Assert.Equal("signed", step.GetProperty("outputPort").GetString());
        var result = step.GetProperty("result");
        Assert.Equal("completed", result.GetProperty("envelopeStatus").GetString());
        Assert.Equal("INV-2026-003901-signed.pdf", result.GetProperty("signedDocument").GetProperty("fileName").GetString());
        Assert.Equal("Succeeded", Step(done, "archive").GetProperty("status").GetString());

        var signed = await Kit.WithDbAsync(db => db.Documents.AsNoTracking().SingleAsync(d => d.ExecutionId == id && d.NodeId == "sign"));
        Assert.Equal("INV-2026-003901-signed.pdf", signed.FileName);
        Assert.True(await Kit.WithDbAsync(db => db.ArchiveRecords.AnyAsync(a => a.DocumentId == signed.Id))); // the signed PDF is what gets archived

        var request = await Kit.WithDbAsync(db => db.SignatureRequests.AsNoTracking().SingleAsync(r => r.ExecutionId == id));
        Assert.NotNull(request.ResolvedAt);
        Assert.Contains(ExecutionEventTypes.SignatureResolved, await EventTypesAsync(id));
        Assert.Single(await AuditAsync(id, "SignatureRequestCompleted"));
        Assert.Equal(1, _send.CallCount);
    }

    [Theory]
    [InlineData("declined")]
    [InlineData("voided")]
    public async Task A_declined_or_voided_envelope_ends_the_run_rejected_when_not_signed_is_not_connected(string status)
    {
        var connection = await CreateConnectionAsync();
        var (id, envelopeId) = await SendAndWaitAsync(connection);
        var docuSign = new FakeDocuSignClient();
        docuSign.Statuses[envelopeId] = SignatureStatusResult.Of(status);

        await PollAsync(id, docuSign, TimeSpan.FromMinutes(16));
        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("signature.not_signed", done.GetProperty("failureCode").GetString());
        Assert.Equal("not-signed", Step(done, "sign").GetProperty("outputPort").GetString());
        Assert.Equal(status, Step(done, "sign").GetProperty("result").GetProperty("envelopeStatus").GetString());
        Assert.Empty(await Kit.WithDbAsync(db => db.Documents.Where(d => d.ExecutionId == id && d.NodeId == "sign").ToListAsync()));
    }

    [Fact]
    public async Task An_envelope_still_out_at_the_due_time_goes_down_not_signed_as_expired()
    {
        var connection = await CreateConnectionAsync();
        var (id, _) = await SendAndWaitAsync(connection, notSignedToArchive: true);

        await PollAsync(id, new FakeDocuSignClient(), TimeSpan.FromDays(8) + TimeSpan.FromMinutes(1));
        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString()); // not-signed is connected: the unsigned PDF is archived
        Assert.Equal("not-signed", Step(done, "sign").GetProperty("outputPort").GetString());
        Assert.Equal("expired", Step(done, "sign").GetProperty("result").GetProperty("envelopeStatus").GetString());
    }

    [Fact]
    public async Task A_status_that_cant_be_read_is_tried_again_and_only_long_past_due_the_run_goes_on_as_unchecked()
    {
        var connection = await CreateConnectionAsync();
        var (id, envelopeId) = await SendAndWaitAsync(connection);
        var docuSign = new FakeDocuSignClient();
        docuSign.Statuses[envelopeId] = SignatureStatusResult.Failure("signature.unreachable");

        await PollAsync(id, docuSign, TimeSpan.FromMinutes(16));

        var request = await Kit.WithDbAsync(db => db.SignatureRequests.AsNoTracking().SingleAsync(r => r.ExecutionId == id));
        Assert.Null(request.ResolvedAt);
        Assert.Equal("signature.unreachable", request.LastError);
        Assert.True(request.NextCheckAt > DateTimeOffset.UtcNow + TimeSpan.FromMinutes(14)); // not before another interval
        Assert.Equal("AwaitingApproval", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());

        await Kit.WithDbAsync(async db =>
        {
            await db.SignatureRequests.Where(r => r.ExecutionId == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.LastError, (string?)null));
            return 0;
        });
        await PollAsync(id, docuSign, TimeSpan.FromDays(16));
        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        var result = Step(done, "sign").GetProperty("result");
        Assert.Equal("unchecked", result.GetProperty("envelopeStatus").GetString());
        Assert.Equal("signature.unreachable", result.GetProperty("lastError").GetString());
    }

    [Fact]
    public async Task A_switched_off_connection_keeps_the_request_open_and_never_asks_DocuSign()
    {
        var connection = await CreateConnectionAsync();
        var (id, envelopeId) = await SendAndWaitAsync(connection);
        var connectionId = await Kit.WithDbAsync(db => db.SignatureConnections.Where(c => c.Key == connection).Select(c => c.Id).SingleAsync());
        await _client.PostAsync(new Uri($"/api/v1/signature-connections/{connectionId}/deactivate", UriKind.Relative), null);
        var docuSign = new FakeDocuSignClient();

        await PollAsync(id, docuSign, TimeSpan.FromMinutes(16));

        Assert.DoesNotContain(envelopeId, docuSign.StatusAsked);
        var request = await Kit.WithDbAsync(db => db.SignatureRequests.AsNoTracking().SingleAsync(r => r.ExecutionId == id));
        Assert.Equal("signature.connection_unavailable", request.LastError);
        Assert.Null(request.ResolvedAt);
    }

    [Theory]
    [InlineData("{{customer.missing}}", "customer.missing", "signature.value_missing")]
    [InlineData("{{customer.name}}", "recipients", "signature.recipient_invalid")]
    [InlineData("{{lines}}", "lines", "signature.value_invalid")]
    public async Task Signers_the_data_cant_make_reject_without_sending(string recipients, string field, string code)
    {
        var (id, done) = await RunAsync(Sign(recipients: recipients));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.signature_invalid", done.GetProperty("failureCode").GetString());
        Assert.Equal("failed", Step(done, "sign").GetProperty("outputPort").GetString());
        var issue = Assert.Single(Step(done, "sign").GetProperty("result").GetProperty("issues").EnumerateArray());
        Assert.Equal(field, issue.GetProperty("field").GetString());
        Assert.Equal(code, issue.GetProperty("code").GetString());
        Assert.Equal(0, _send.CallCount);
        Assert.Empty(await AuditAsync(id, "SignatureRequestSent"));
        Assert.Empty(await Kit.WithDbAsync(db => db.SignatureRequests.Where(r => r.ExecutionId == id).ToListAsync()));
    }

    [Fact]
    public async Task An_envelope_docusign_refuses_as_invalid_rejects_as_data()
    {
        _send.Result = SignatureSendResult.Refused("INVALID_EMAIL_ADDRESS_FOR_RECIPIENT", 400, 5);

        var (id, done) = await RunAsync(Sign());

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.signature_invalid", done.GetProperty("failureCode").GetString());
        var issue = Assert.Single(Step(done, "sign").GetProperty("result").GetProperty("issues").EnumerateArray());
        Assert.Equal("signature.rejected", issue.GetProperty("code").GetString());
        Assert.Equal("INVALID_EMAIL_ADDRESS_FOR_RECIPIENT", issue.GetProperty("errorCode").GetString());
        Assert.Equal(1, _send.CallCount);
        Assert.Empty(_jobs.Scheduled);
        Assert.Empty(await Kit.WithDbAsync(db => db.SignatureRequests.Where(r => r.ExecutionId == id).ToListAsync()));
    }

    [Theory]
    [InlineData("signature.sending_not_allowed")]
    [InlineData("signature.connection_unavailable")]
    [InlineData("signature.consent_required")]
    [InlineData("signature.outcome_unknown")]
    public async Task Every_other_failure_fails_the_run_without_retry(string code)
    {
        _send.Result = code == "signature.outcome_unknown" ? SignatureSendResult.Unknown(503) : SignatureSendResult.NotSent(code);

        var (id, done) = await RunAsync(Sign());

        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal(code, done.GetProperty("failureCode").GetString());
        Assert.Equal(1, _send.CallCount);
        Assert.Empty(_jobs.Scheduled);
        Assert.DoesNotContain(ExecutionEventTypes.RetryScheduled, await EventTypesAsync(id));
        Assert.Empty(await AuditAsync(id, "SignatureRequestSent"));
        if (code == "signature.outcome_unknown")
        {
            Assert.Contains(RequestSignatureStep.RequestKey(id, "sign", 0), done.GetProperty("failureMessage").GetString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task An_unexpected_exception_fails_unknown_without_retry_and_without_its_text()
    {
        _send.Throw = new InvalidOperationException("docusign said ap@kestrel-logistics.example");

        var (_, done) = await RunAsync(Sign());

        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal("signature.outcome_unknown", done.GetProperty("failureCode").GetString());
        Assert.DoesNotContain("docusign said", done.GetRawText(), StringComparison.Ordinal);
        Assert.Empty(_jobs.Scheduled);
    }

    [Fact]
    public async Task A_request_found_running_is_not_sent_again()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(signatureConfig: Sign());
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);

        using (var shutdown = new CancellationTokenSource())
        {
            _send.During = (_, _) => shutdown.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunEngineAsync(id, shutdown.Token));
            _send.During = null;
        }

        Assert.Equal("Running", Step(await Kit.GetExecutionAsync(id), "sign").GetProperty("status").GetString());

        await RunEngineAsync(id);

        var failed = await Kit.GetExecutionAsync(id);
        Assert.Equal("Failed", failed.GetProperty("status").GetString());
        Assert.Equal("signature.outcome_unknown", failed.GetProperty("failureCode").GetString());
        Assert.Equal(1, _send.CallCount);
        Assert.Empty(_jobs.Scheduled);
    }

    [Fact]
    public async Task A_step_without_a_connection_stays_simulated()
    {
        var (id, done) = await RunAsync(new JsonObject
        {
            ["connection"] = "", ["conn"] = "Qualified e-signature", ["document"] = "agreement.pdf", ["signers"] = "customer@example.com",
            ["order"] = "sequential", ["expires"] = "7d",
        });

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal("submitted", Step(done, "sign").GetProperty("outputPort").GetString());
        Assert.True(Step(done, "sign").GetProperty("result").GetProperty("simulated").GetBoolean());
        Assert.Equal(0, _send.CallCount);
        Assert.Empty(await Kit.WithDbAsync(db => db.SignatureRequests.Where(r => r.ExecutionId == id).ToListAsync()));
    }

    [Fact]
    public void Run_time_limit_or_a_surprise_while_sending_is_a_non_retryable_unknown_failure()
    {
        using var config = JsonDocument.Parse("""{ "connection": "docusign-demo", "recipients": "a@b.example", "subject": "s" }""");
        using var simulated = JsonDocument.Parse("""{ "conn": "Qualified e-signature" }""");

        var (code, _, retryable) = ExecutionEngine.Describe(new InvalidOperationException("x"), "request-signature", CancellationToken.None, config.RootElement);
        Assert.Equal("signature.outcome_unknown", code);
        Assert.False(retryable);
        Assert.True(ExecutionEngine.Describe(new InvalidOperationException("x"), "request-signature", CancellationToken.None, simulated.RootElement).Retryable);
    }
}
