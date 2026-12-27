using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Verso.Api.Tests;

/// <summary>
/// The Protect PDF step in a real run (ADR 0056): the run's PDF is locked as a new document that later steps send, a generated password reaches a later
/// Send SMS through the data (and is derived again on resume, only with the same master key), a data-built password comes from the run data, and no
/// password is ever kept in the run's history, events or audit. The protector and the passwords are fakes; PDFsharp is covered by PdfProtectTests.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class ProtectPdfExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
{
    /// <summary>What <see cref="FakePdfPasswords"/> gives the step 'protect' outside a loop.</summary>
    private const string Password = "Pw-0-protect";

    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _printer = new();
    private readonly FakePdfProtector _protector = new();
    private readonly FakePdfPasswords _passwords = new();
    private readonly FakeSmsSend _sms = new();
    private readonly FakeEmailSender _email = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private Task RunEngineAsync(Guid id, bool captureLogs = false) =>
        Kit.RunEngineAsync(id, _printer, _store, _jobs, sms: _sms, email: _email, protector: _protector, passwords: _passwords, captureLogs: captureLogs);

    private static JsonNode Data(string? dob = null)
    {
        var data = ExecutionTestKit.Sample.DeepClone();
        data["customer"]!["mobile"] = "+357 99 000009";
        if (dob is not null)
        {
            data["customer"]!["dob"] = dob;
        }

        return data;
    }

    private static JsonObject Node(string id, string type, string title, JsonNode config) => new()
    {
        ["id"] = id, ["type"] = type, ["title"] = title, ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = config,
    };

    private static JsonObject Trigger() => Node("trigger", "api-trigger", "API trigger", new JsonObject { ["path"] = "/hooks/invoices", ["auth"] = "hmac-sha256" });

    private static JsonObject Pdf(Guid templateId) => Node("pdf", "generate-pdf", "Generate PDF",
        new JsonObject { ["templateId"] = templateId.ToString(), ["templateVersion"] = "latest-published", ["fileName"] = "{{invoice.number}}.pdf" });

    private static JsonObject Docx(Guid templateId) => Node("pdf", "generate-docx", "Generate DOCX",
        new JsonObject { ["templateId"] = templateId.ToString(), ["templateVersion"] = "latest-published", ["fileName"] = "{{invoice.number}}.docx", ["protect"] = "allow" });

    private static JsonObject Protect(JsonObject? config = null) => Node("protect", "protect-pdf", "Protect PDF",
        config ?? new JsonObject { ["password"] = "generated", ["length"] = 12, ["resultName"] = "protection", ["allowPrint"] = true, ["allowCopy"] = false, ["fileName"] = "" });

    private static JsonObject Sms(string text = "Pw {{protection.password}}") => Node("sms", "send-sms", "Send SMS",
        new JsonObject { ["connection"] = "brevo-sms", ["to"] = "{{customer.mobile}}", ["text"] = text });

    private static JsonObject Email() => Node("send", "send-email", "Send email",
        new JsonObject { ["to"] = "{{customer.email}}", ["subject"] = "Invoice {{invoice.number}}", ["body"] = "Dear {{customer.name}}, your invoice is attached.", ["attach"] = "document" });

    private static JsonObject Approval() => Node("approve", "approval", "Manual review", new JsonObject { ["approver"] = "operator", ["escalateAfter"] = "24h" });

    private static JsonObject Archive() => Node("archive", "archive", "Archive",
        new JsonObject { ["folderPattern"] = "invoices", ["retention"] = "7y", ["metadata"] = new JsonArray() });

    /// <summary>
    /// The steps one after the other: each pair is a node and the output port that leads to the next one. A last port that isn't empty leads to an Archive
    /// (a step whose main output must be connected can't end the path).
    /// </summary>
    private static JsonObject Chain(params (JsonObject Node, string Port)[] steps)
    {
        if (steps[^1].Port.Length > 0)
        {
            steps = [.. steps, (Archive(), "")];
        }

        var nodes = new JsonArray();
        var edges = new JsonArray();
        for (var i = 0; i < steps.Length; i++)
        {
            nodes.Add(steps[i].Node);
            if (i > 0)
            {
                edges.Add(new JsonObject
                {
                    ["id"] = $"e{i}", ["source"] = (string)steps[i - 1].Node["id"]!, ["sourcePort"] = steps[i - 1].Port, ["target"] = (string)steps[i].Node["id"]!, ["targetPort"] = "in",
                });
            }
        }

        return new JsonObject { ["nodes"] = nodes, ["edges"] = edges };
    }

    private async Task<(Guid Id, JsonElement Done)> RunAsync(JsonObject definition, JsonNode? data = null, bool captureLogs = false)
    {
        var key = await Kit.PublishDefinitionAsync(definition);
        var id = await Kit.SubmitNewAsync(key, data ?? Data());
        await RunEngineAsync(id, captureLogs);
        return (id, await Kit.GetExecutionAsync(id));
    }

    private static JsonElement Step(JsonElement execution, string nodeId, int iteration = 0) =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId && s.GetProperty("iteration").GetInt32() == iteration);

    private static List<JsonElement> Documents(JsonElement execution, string nodeId) =>
        [.. execution.GetProperty("documents").EnumerateArray().Where(d => d.GetProperty("nodeId").GetString() == nodeId)];

    private async Task AssertFailedNotRetriedAsync(Guid id, JsonElement done, string code)
    {
        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal(code, done.GetProperty("failureCode").GetString());
        Assert.Equal("Failed", Step(done, "protect").GetProperty("status").GetString());
        Assert.Empty(_jobs.Scheduled);
        Assert.DoesNotContain("RetryScheduled", await Kit.GetEventTypesAsync(id));
        Assert.Empty(Documents(done, "protect"));
        Assert.Empty(_sms.Requests);
    }

    [Fact]
    public async Task Generated_password_protects_the_pdf_and_reaches_the_sms_text()
    {
        var templateId = await Kit.PublishInvoiceTemplateAsync();
        var (_, done) = await RunAsync(Chain((Trigger(), "out"), (Pdf(templateId), "success"), (Protect(), "success"), (Email(), "sent"), (Sms(), "sent")));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal("Pw " + Password, Assert.Single(_sms.Requests).Text);

        var options = Assert.Single(_protector.Calls);
        Assert.Equal(Password, options.UserPassword);
        Assert.True(options.AllowPrint);
        Assert.False(options.AllowCopy);

        var source = Assert.Single(Documents(done, "pdf"));
        var locked = Assert.Single(Documents(done, "protect"));
        Assert.Equal("application/pdf", locked.GetProperty("contentType").GetString());
        Assert.Equal(source.GetProperty("fileName").GetString(), locked.GetProperty("fileName").GetString()); // empty file name: the source's

        var attachment = Assert.Single(Assert.Single(_email.Sent).Attachments);
        Assert.EndsWith("%PROTECTED", Encoding.ASCII.GetString(attachment.Content), StringComparison.Ordinal);
        Assert.Equal(locked.GetProperty("sha256").GetString(), Verso.Application.Documents.DocumentKeys.Sha256Hex(attachment.Content));

        var result = Step(done, "protect").GetProperty("result");
        Assert.Equal(locked.GetProperty("id").GetGuid(), result.GetProperty("documentId").GetGuid());
        Assert.Equal(source.GetProperty("id").GetGuid(), result.GetProperty("sourceDocumentId").GetGuid());
        Assert.Equal("generated", result.GetProperty("password").GetString());
        Assert.Equal("AES-256", result.GetProperty("encryption").GetString());
        Assert.True(result.GetProperty("allowPrint").GetBoolean());
        Assert.False(result.GetProperty("allowCopy").GetBoolean());
        Assert.Equal(_passwords.KeyId, result.GetProperty("keyId").GetString());
        Assert.Equal("success", Step(done, "protect").GetProperty("outputPort").GetString());
    }

    [Fact]
    public async Task The_open_original_is_archived_on_its_own_branch_and_the_locked_copy_is_sent_on_the_other()
    {
        // The flow of ADR 0056 section 7 and docs/samples/protect-pdf-demo.md.
        var templateId = await Kit.PublishInvoiceTemplateAsync();
        static JsonObject Edge(string source, string port, string target) =>
            new() { ["id"] = $"{source}-{target}", ["source"] = source, ["sourcePort"] = port, ["target"] = target, ["targetPort"] = "in" };
        var definition = new JsonObject
        {
            ["nodes"] = new JsonArray(Trigger(), Pdf(templateId), Node("fork", "parallel-branches", "Parallel branches", new JsonObject { ["name"] = "Keep and send" }), Archive(), Protect(), Email(), Sms(),
                Node("archive2", "archive", "Archive locked copy", new JsonObject { ["folderPattern"] = "locked", ["retention"] = "7y", ["metadata"] = new JsonArray() })),
            ["edges"] = new JsonArray(Edge("trigger", "out", "pdf"), Edge("pdf", "success", "fork"), Edge("fork", "branch-a", "archive"), Edge("fork", "branch-b", "protect"),
                Edge("protect", "success", "send"), Edge("send", "sent", "sms"), Edge("sms", "sent", "archive2")),
        };

        var (_, done) = await RunAsync(definition);

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Object, Assert.Single(Documents(done, "pdf")).GetProperty("archive").ValueKind);
        var locked = Assert.Single(Documents(done, "protect"));
        Assert.Equal(JsonValueKind.Object, locked.GetProperty("archive").ValueKind);
        Assert.NotEqual(Assert.Single(Documents(done, "pdf")).GetProperty("sha256").GetString(), locked.GetProperty("sha256").GetString());
        var attachment = Assert.Single(Assert.Single(_email.Sent).Attachments);
        Assert.Equal(locked.GetProperty("sha256").GetString(), Verso.Application.Documents.DocumentKeys.Sha256Hex(attachment.Content));
        Assert.Equal("Pw " + Password, Assert.Single(_sms.Requests).Text);
    }

    [Fact]
    public async Task Password_never_persisted()
    {
        var templateId = await Kit.PublishInvoiceTemplateAsync();
        var (id, done) = await RunAsync(Chain((Trigger(), "out"), (Pdf(templateId), "success"), (Protect(), "success"), (Email(), "sent"), (Sms(), "sent")), captureLogs: true);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal("Pw " + Password, Assert.Single(_sms.Requests).Text); // the password really was made and used

        Assert.Contains(fixture.Factory.Logs.Entries, e => e.Category.Contains("ExecutionEngine", StringComparison.Ordinal)); // the engine's lines were captured
        Assert.DoesNotContain(fixture.Factory.Logs.Entries, e => e.AllText.Contains(Password, StringComparison.Ordinal));

        Assert.DoesNotContain(Password, done.GetRawText(), StringComparison.Ordinal);
        var events = await _client.GetStringAsync(new Uri($"/api/v1/executions/{id}/events", UriKind.Relative));
        Assert.DoesNotContain(Password, events, StringComparison.Ordinal);
        var audit = await Kit.WithDbAsync(db => db.AuditEntries.Select(a => a.Details).ToListAsync());
        Assert.DoesNotContain(audit, d => d != null && d.Contains(Password, StringComparison.Ordinal));
        var stored = await Kit.WithDbAsync(db => db.ExecutionSteps.Where(s => s.ExecutionId == id).Select(s => s.Result).ToListAsync());
        Assert.DoesNotContain(stored, r => r != null && r.Contains(Password, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Data_password_from_the_run_data()
    {
        var templateId = await Kit.PublishInvoiceTemplateAsync();
        var protect = Protect(new JsonObject { ["password"] = "data", ["passwordTemplate"] = "{{customer.dob}}", ["allowPrint"] = false, ["allowCopy"] = true, ["fileName"] = "{{invoice.number}}-locked.pdf" });
        var (_, done) = await RunAsync(Chain((Trigger(), "out"), (Pdf(templateId), "success"), (protect, "success"), (Email(), "sent")), Data(dob: "19800101"));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var options = Assert.Single(_protector.Calls);
        Assert.Equal("19800101", options.UserPassword);
        Assert.False(options.AllowPrint);
        Assert.True(options.AllowCopy);

        var result = Step(done, "protect").GetProperty("result");
        Assert.Equal("data", result.GetProperty("password").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("keyId").ValueKind);
        Assert.Equal("INV-2026-003901-locked.pdf", Assert.Single(Documents(done, "protect")).GetProperty("fileName").GetString());
        Assert.DoesNotContain("19800101", Step(done, "protect").GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Data_password_missing_value_takes_failed_and_unconnected_ends_rejected_data_protect_invalid()
    {
        var templateId = await Kit.PublishInvoiceTemplateAsync();
        var protect = Protect(new JsonObject { ["password"] = "data", ["passwordTemplate"] = "{{customer.dob}}" });
        var (_, done) = await RunAsync(Chain((Trigger(), "out"), (Pdf(templateId), "success"), (protect, "success"), (Sms("Your invoice is on its way."), "sent")));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.protect_invalid", done.GetProperty("failureCode").GetString());
        var step = Step(done, "protect");
        Assert.Equal("failed", step.GetProperty("outputPort").GetString());
        var issue = Assert.Single(step.GetProperty("result").GetProperty("issues").EnumerateArray());
        Assert.Equal("protect.password_missing", issue.GetProperty("code").GetString());
        Assert.Contains("customer.dob", issue.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Empty(_protector.Calls);
        Assert.Empty(Documents(done, "protect"));
        Assert.Empty(_sms.Requests);
    }

    [Fact]
    public async Task No_document_fails_protect_no_document()
    {
        var (id, done) = await RunAsync(Chain((Trigger(), "out"), (Protect(), "success"), (Sms(), "sent")));

        await AssertFailedNotRetriedAsync(id, done, "protect.no_document");
        Assert.Empty(_protector.Calls);
    }

    [Fact]
    public async Task Docx_document_fails_protect_not_pdf()
    {
        var templateId = await Kit.PublishInvoiceTemplateAsync();
        var (id, done) = await RunAsync(Chain((Trigger(), "out"), (Docx(templateId), "success"), (Protect(), "success"), (Sms(), "sent")));

        await AssertFailedNotRetriedAsync(id, done, "protect.not_pdf");
        Assert.Empty(_protector.Calls);
    }

    [Fact]
    public async Task Protector_refusal_fails_protect_invalid_pdf_not_retried()
    {
        _protector.Refuse = true;
        var templateId = await Kit.PublishInvoiceTemplateAsync();
        var (id, done) = await RunAsync(Chain((Trigger(), "out"), (Pdf(templateId), "success"), (Protect(), "success"), (Sms(), "sent")));

        await AssertFailedNotRetriedAsync(id, done, "protect.invalid_pdf");
        Assert.Single(_protector.Calls);
        Assert.DoesNotContain(Password, done.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_master_key_fails_protect_no_master_key()
    {
        _passwords.IsConfigured = false;
        var templateId = await Kit.PublishInvoiceTemplateAsync();
        var (id, done) = await RunAsync(Chain((Trigger(), "out"), (Pdf(templateId), "success"), (Protect(), "success"), (Sms(), "sent")));

        await AssertFailedNotRetriedAsync(id, done, "protect.no_master_key");
        Assert.Empty(_protector.Calls);
    }

    private async Task<Guid> ParkedAtApprovalAsync()
    {
        var templateId = await Kit.PublishInvoiceTemplateAsync();
        var (id, parked) = await RunAsync(Chain((Trigger(), "out"), (Pdf(templateId), "success"), (Protect(), "success"), (Approval(), "approved"), (Sms(), "sent")));
        Assert.Equal("AwaitingApproval", parked.GetProperty("status").GetString());
        Assert.Single(_protector.Calls);
        Assert.Empty(_sms.Requests);

        using var approver = fixture.Factory.CreateClientAs("dev.operator");
        using var response = await approver.PostAsJsonAsync(new Uri($"/api/v1/executions/{id}/approvals/approve", UriKind.Relative), new { decision = "approved", comment = (string?)null });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return id;
    }

    [Fact]
    public async Task Resume_after_approval_rebuilds_the_same_password()
    {
        var id = await ParkedAtApprovalAsync();

        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal("Pw " + Password, Assert.Single(_sms.Requests).Text);
        Assert.Equal(Password, Assert.Single(_protector.Calls).UserPassword); // the document was not locked a second time
        Assert.Single(Documents(done, "protect"));
        Assert.DoesNotContain(Password, done.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Resume_with_a_changed_master_key_fails_protect_restore()
    {
        var id = await ParkedAtApprovalAsync();
        _passwords.KeyId = "fedcba9876543210";

        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal("protect.restore", done.GetProperty("failureCode").GetString());
        Assert.Contains("master key has changed", done.GetProperty("failureMessage").GetString(), StringComparison.Ordinal);
        Assert.Empty(_sms.Requests);
        Assert.Empty(_jobs.Scheduled);
    }

    [Fact]
    public async Task For_each_items_get_their_own_document_and_password()
    {
        var templateId = await Kit.PublishInvoiceTemplateAsync();
        var loop = Node("loop", "for-each", "For each line", new JsonObject { ["field"] = "lines", ["mode"] = "each", ["item"] = "item" });
        var definition = Chain((Trigger(), "out"), (loop, "each"), (Pdf(templateId), "success"), (Protect(), "success"), (Sms(), ""));
        definition["edges"]!.AsArray().Add(new JsonObject { ["id"] = "back", ["source"] = "sms", ["sourcePort"] = "sent", ["target"] = "loop", ["targetPort"] = "in" });

        var (_, done) = await RunAsync(definition);

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal(["Pw-1-protect", "Pw-2-protect", "Pw-3-protect"], _protector.Calls.Select(c => c.UserPassword));
        Assert.Equal(["Pw Pw-1-protect", "Pw Pw-2-protect", "Pw Pw-3-protect"], _sms.Requests.Select(r => r.Text));
        var locked = Documents(done, "protect");
        Assert.Equal([1, 2, 3], locked.Select(d => d.GetProperty("iteration").GetInt32()).Order());
        for (var i = 1; i <= 3; i++)
        {
            Assert.Equal(
                locked.Single(d => d.GetProperty("iteration").GetInt32() == i).GetProperty("id").GetGuid(),
                Step(done, "protect", i).GetProperty("result").GetProperty("documentId").GetGuid());
        }
    }

    [Fact]
    public async Task Test_run_protects_for_real_and_simulates_the_sms()
    {
        var templateId = await Kit.PublishInvoiceTemplateAsync();
        var key = await Kit.PublishDefinitionAsync(Chain((Trigger(), "out"), (Pdf(templateId), "success"), (Protect(), "success"), (Sms(), "sent")));
        var workflowId = await Kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == key).Select(w => w.Id).SingleAsync());
        using var start = await _client.PostAsJsonAsync(new Uri($"/api/v1/workflows/{workflowId}/test-runs", UriKind.Relative), new JsonObject { ["data"] = Data() });
        Assert.True(start.StatusCode == HttpStatusCode.Accepted, await start.Content.ReadAsStringAsync());
        var id = (await ExecutionTestKit.ReadAsync(start)).GetProperty("executionId").GetGuid();

        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.True(done.GetProperty("isTest").GetBoolean());
        Assert.Equal(Password, Assert.Single(_protector.Calls).UserPassword);
        Assert.Single(Documents(done, "protect"));
        Assert.Equal("success", Step(done, "protect").GetProperty("outputPort").GetString());
        Assert.Empty(_sms.Requests);
        Assert.True(Step(done, "sms").GetProperty("result").GetProperty("simulated").GetBoolean());
    }
}
