using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Sealing;

namespace Verso.Api.Tests;

/// <summary>The Seal PDF step in a real run (ADR 0085). The seals are a fake; real ones are covered by CertificatePdfSealsTests.</summary>
[Collection(ApiTestGroup.Name)]
public sealed class SealPdfExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfSeals _seals = new();
    private readonly FakeEmailSender _email = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private static JsonObject Node(string id, string type, JsonNode config) => new()
    {
        ["id"] = id, ["type"] = type, ["title"] = id, ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = config,
    };

    private static JsonObject Edge(string source, string port, string target, string targetPort = "in") =>
        new() { ["id"] = $"{source}-{target}", ["source"] = source, ["sourcePort"] = port, ["target"] = target, ["targetPort"] = targetPort };

    /// <summary>Generate PDF, Seal PDF, Send email with the document, Archive.</summary>
    private async Task<string> PublishAsync()
    {
        var templateId = await Kit.PublishInvoiceTemplateAsync();
        return await Kit.PublishDefinitionAsync(new JsonObject
        {
            ["nodes"] = new JsonArray(
                Node("trigger", "api-trigger", new JsonObject { ["path"] = "/hooks/invoices", ["auth"] = "hmac-sha256" }),
                Node("pdf", "generate-pdf", new JsonObject { ["templateId"] = templateId.ToString(), ["templateVersion"] = "latest-published", ["fileName"] = "{{invoice.number}}.pdf" }),
                Node("seal", "seal-pdf", new JsonObject { ["seal"] = "bank", ["reason"] = "Issued by the bank", ["fileName"] = "" }),
                Node("send", "send-email", new JsonObject { ["to"] = "{{customer.email}}", ["subject"] = "Invoice", ["body"] = "Attached.", ["attach"] = "document" }),
                Node("archive", "archive", new JsonObject { ["folderPattern"] = "invoices", ["retention"] = "7y", ["metadata"] = new JsonArray() })),
            ["edges"] = new JsonArray(Edge("trigger", "out", "pdf"), Edge("pdf", "success", "seal"), Edge("seal", "success", "send"), Edge("send", "sent", "archive")),
        });
    }

    private Task RunEngineAsync(Guid id) => Kit.RunEngineAsync(id, new FakePdfPrinter(), _store, _jobs, email: _email, seals: _seals);

    private async Task<(Guid Id, string Key, JsonElement Done)> RunAsync()
    {
        var key = await PublishAsync();
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample.DeepClone());
        await RunEngineAsync(id);
        return (id, key, await Kit.GetExecutionAsync(id));
    }

    private static JsonElement Step(JsonElement execution, string nodeId) => execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId);

    [Fact]
    public async Task Sealed_copy_is_what_later_steps_send_and_archive()
    {
        var (id, key, done) = await RunAsync();

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var request = Assert.Single(_seals.Requests);
        Assert.Equal(("bank", key, "Issued by the bank"), (request.Seal, request.WorkflowKey, request.Reason));

        var documents = done.GetProperty("documents").EnumerateArray().ToList();
        var source = documents.Single(d => d.GetProperty("nodeId").GetString() == "pdf");
        var sealedCopy = documents.Single(d => d.GetProperty("nodeId").GetString() == "seal");
        Assert.Equal(source.GetProperty("fileName").GetString(), sealedCopy.GetProperty("fileName").GetString());
        Assert.Equal("Archived", sealedCopy.GetProperty("status").GetString());
        Assert.EndsWith("%SEALED", Encoding.ASCII.GetString(Assert.Single(Assert.Single(_email.Sent).Attachments).Content), StringComparison.Ordinal);

        var result = Step(done, "seal").GetProperty("result");
        Assert.Equal("PAdES B-B", result.GetProperty("level").GetString());
        Assert.Equal("Synthetic Bank Seal", result.GetProperty("certificate").GetString());
        Assert.Equal(source.GetProperty("id").GetGuid(), result.GetProperty("sourceDocumentId").GetGuid());

        var audit = await Kit.WithDbAsync(db => db.AuditEntries.AsNoTracking().SingleAsync(a => a.EntityId == id.ToString() && a.Action == "DocumentSealed"));
        using var details = JsonDocument.Parse(audit.Details!);
        Assert.Equal("bank", details.RootElement.GetProperty("seal").GetString());
        Assert.Equal(sealedCopy.GetProperty("id").GetGuid(), details.RootElement.GetProperty("documentId").GetGuid());
        Assert.Equal(new string('a', 64), details.RootElement.GetProperty("thumbprint").GetString());
    }

    [Fact]
    public async Task Refused_seal_fails_the_run_and_nothing_unsealed_goes_out()
    {
        _seals.Failure = new PdfSealException("seal.workflow_not_allowed", "Not this workflow.");
        var (_, _, done) = await RunAsync();

        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal("seal.workflow_not_allowed", done.GetProperty("failureCode").GetString());
        Assert.Empty(_email.Sent);
        Assert.Empty(_jobs.Scheduled);
    }

    [Fact]
    public async Task Timestamp_trouble_is_retried_and_the_seal_is_made_once()
    {
        _seals.Failure = new PdfSealException("seal.timestamp_failed", "No answer.", retryable: true);
        var (id, _, _) = await RunAsync();
        Assert.Single(_jobs.Scheduled);
        Assert.Empty(_email.Sent);

        _seals.Failure = null;
        await RunEngineAsync(id);
        await RunEngineAsync(id); // delivered again after the end: nothing more happens
        Assert.Equal("Succeeded", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
        Assert.Equal(2, _seals.Requests.Count);
        Assert.Single(_email.Sent);
    }

    [Fact]
    public async Task Sealed_copy_that_reaches_protect_pdf_through_a_join_is_not_locked()
    {
        // After a Wait for branches the designer can't know which document goes on, so the Worker refuses.
        var templateId = await Kit.PublishInvoiceTemplateAsync();
        var key = await Kit.PublishDefinitionAsync(new JsonObject
        {
            ["nodes"] = new JsonArray(
                Node("trigger", "api-trigger", new JsonObject { ["path"] = "/hooks/invoices", ["auth"] = "hmac-sha256" }),
                Node("pdf", "generate-pdf", new JsonObject { ["templateId"] = templateId.ToString(), ["templateVersion"] = "latest-published", ["fileName"] = "{{invoice.number}}.pdf" }),
                Node("fork", "parallel-branches", Defaults("parallel-branches")),
                Node("seal", "seal-pdf", new JsonObject { ["seal"] = "bank" }),
                Node("mail", "send-email", new JsonObject { ["to"] = "{{customer.email}}", ["subject"] = "Invoice", ["body"] = "Soon.", ["attach"] = "none" }),
                Node("join", "wait-branches", Defaults("wait-branches")),
                Node("lock", "protect-pdf", new JsonObject { ["password"] = "generated", ["length"] = 12, ["resultName"] = "protection" }),
                Node("archive", "archive", new JsonObject { ["folderPattern"] = "invoices", ["retention"] = "7y", ["metadata"] = new JsonArray() })),
            ["edges"] = new JsonArray(
                Edge("trigger", "out", "pdf"), Edge("pdf", "success", "fork"), Edge("fork", Port("parallel-branches", 0), "seal"), Edge("fork", Port("parallel-branches", 1), "mail"),
                Edge("seal", "success", "join", Verso.Application.Executions.Fanout.A), Edge("mail", "sent", "join", Verso.Application.Executions.Fanout.B), Edge("join", Port("wait-branches", 0), "lock"), Edge("lock", "success", "archive")),
        });
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample.DeepClone());
        await RunEngineAsync(id);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal("seal.changed_after", done.GetProperty("failureCode").GetString());
    }

    private static JsonNode Defaults(string type) => JsonNode.Parse(Verso.Application.Workflows.NodeCatalog.Find(type)!.Defaults.GetRawText())!;

    private static string Port(string type, int index) => Verso.Application.Workflows.NodeCatalog.Find(type)!.Outputs[index].Id;

    [Fact]
    public async Task Publish_audit_names_the_seal()
    {
        var key = await PublishAsync();
        var details = await Kit.WithDbAsync(async db =>
        {
            var id = (await db.Workflows.AsNoTracking().SingleAsync(w => w.Key == key)).Id.ToString();
            return (await db.AuditEntries.AsNoTracking().SingleAsync(a => a.EntityId == id && a.Action == "WorkflowPublished")).Details!;
        });

        using var doc = JsonDocument.Parse(details);
        var seal = Assert.Single(doc.RootElement.GetProperty("pdfSeals").EnumerateArray());
        Assert.Equal(("seal", "bank", "Issued by the bank"), (seal.GetProperty("nodeId").GetString(), seal.GetProperty("seal").GetString(), seal.GetProperty("reason").GetString()));
    }
}
