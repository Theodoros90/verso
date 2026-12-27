using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Documents;
using Verso.Application.Executions;
using Verso.Rendering;

namespace Verso.Api.Tests;

/// <summary>Send email with the path's HTML email as the message and its latest other document attached (ADR 0077).</summary>
[Collection(ApiTestGroup.Name)]
public sealed class ExecutionHtmlEmailWithAttachmentTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _printer = new();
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

    private static JsonObject Trigger() => Node("trigger", "api-trigger", new JsonObject { ["path"] = "/hooks/invoices", ["auth"] = "hmac-sha256" });

    private static JsonObject Pdf(Guid template, string id = "pdf", string fileName = "{{invoice.number}}.pdf") => Node(id, "generate-pdf",
        new JsonObject { ["templateId"] = template.ToString(), ["templateVersion"] = "latest-published", ["fileName"] = fileName });

    private static JsonObject Html(string body = "Dear {{customer.name}}, a designed message.") => Node("html", "generate-email", new JsonObject
    {
        ["layout"] = "invoice", ["subject"] = "Not used", ["preheader"] = "", ["body"] = body, ["buttonLabel"] = "", ["buttonUrl"] = "",
        ["footer"] = "", ["fileName"] = "message.html", ["darkMode"] = false,
    });

    private static JsonObject Protect() => Node("protect", "protect-pdf", new JsonObject
    {
        ["password"] = "generated", ["length"] = 12, ["resultName"] = "protection", ["allowPrint"] = true, ["allowCopy"] = false, ["fileName"] = "",
    });

    private static JsonObject Pack() => Node("pack", "assemble-pack",
        new JsonObject { ["mode"] = "real", ["name"] = "Pack", ["received"] = false, ["format"] = "zip", ["filename"] = "all.zip" });

    private static JsonObject Send(string attach = "html-and-document") => Node("send", "send-email", new JsonObject
    {
        ["to"] = "{{customer.email}}", ["subject"] = "Invoice {{invoice.number}}", ["body"] = "Plain text for {{customer.name}}.", ["attach"] = attach,
    });

    private static JsonObject Archive() => Node("archive", "archive", new JsonObject { ["folderPattern"] = "invoices", ["retention"] = "7y", ["metadata"] = new JsonArray() });

    private static JsonObject Graph(JsonObject[] nodes, params (string From, string Port, string To, string In)[] edges) => new()
    {
        ["nodes"] = new JsonArray([.. nodes]),
        ["edges"] = new JsonArray([.. edges.Select((e, i) => new JsonObject
        {
            ["id"] = $"e{i}", ["source"] = e.From, ["sourcePort"] = e.Port, ["target"] = e.To, ["targetPort"] = e.In,
        })]),
    };

    /// <summary>The steps one after the other, each from the previous one's main output, ending with an Archive.</summary>
    private static JsonObject Chain(params JsonObject[] steps)
    {
        steps = [Trigger(), .. steps, Archive()];
        return Graph(steps, [.. steps.Zip(steps.Skip(1), (a, b) => ((string)a["id"]!, MainOutput((string)a["type"]!), (string)b["id"]!, "in"))]);
    }

    private static string MainOutput(string type) => type switch { "api-trigger" => "out", "send-email" => "sent", "approval" => "approved", _ => Verso.Application.Workflows.NodeCatalog.Find(type)!.Outputs[0].Id };

    private async Task<(Guid Id, JsonElement Done)> RunAsync(JsonObject definition, JsonNode? data = null, IPdfPrinter? printer = null)
    {
        var id = await Kit.SubmitNewAsync(await Kit.PublishDefinitionAsync(definition), data ?? ExecutionTestKit.Sample);
        await Kit.RunEngineAsync(id, printer ?? _printer, _store, _jobs, email: _email);
        return (id, await Kit.GetExecutionAsync(id));
    }

    private static string Sha(JsonElement execution, string nodeId) =>
        execution.GetProperty("documents").EnumerateArray().Single(d => d.GetProperty("nodeId").GetString() == nodeId).GetProperty("sha256").GetString()!;

    private static void AssertSucceeded(JsonElement done) => Assert.True(done.GetProperty("status").GetString() == "Succeeded", done.GetRawText());

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothOrders_GiveOneMessage_WithTheHtmlBodyAndThePdf(bool pdfFirst)
    {
        var template = await Kit.PublishInvoiceTemplateAsync();
        var (_, done) = await RunAsync(pdfFirst ? Chain(Pdf(template), Html(), Send()) : Chain(Html(), Pdf(template), Send()));

        AssertSucceeded(done);
        var mail = Assert.Single(_email.Sent);
        Assert.Equal("Invoice INV-2026-003901", mail.Subject); // the step's subject, not the HTML email's
        Assert.Contains("a designed message", mail.Html, StringComparison.Ordinal);
        Assert.StartsWith("Plain text for", mail.Text, StringComparison.Ordinal);
        var file = Assert.Single(mail.Attachments);
        Assert.Equal(("INV-2026-003901.pdf", "application/pdf"), (file.FileName, file.ContentType));
        Assert.Equal(Sha(done, "pdf"), DocumentKeys.Sha256Hex(file.Content));

        var result = done.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == "send").GetProperty("result");
        Assert.True(result.GetProperty("htmlBody").GetBoolean());
        Assert.Equal("INV-2026-003901.pdf", result.GetProperty("attachment").GetString());
        Assert.DoesNotContain("designed message", result.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AfterProtectPdf_TheLockedCopyIsAttached_NeverTheOpenOriginal()
    {
        var template = await Kit.PublishInvoiceTemplateAsync();
        var (_, done) = await RunAsync(Chain(Pdf(template), Protect(), Html(), Send()));

        AssertSucceeded(done);
        var file = Assert.Single(Assert.Single(_email.Sent).Attachments);
        Assert.EndsWith("%PROTECTED", Encoding.ASCII.GetString(file.Content), StringComparison.Ordinal);
        Assert.Equal(Sha(done, "protect"), DocumentKeys.Sha256Hex(file.Content));
    }

    [Fact]
    public async Task APack_IsAttachedInPlaceOfItsParts()
    {
        var template = await Kit.PublishInvoiceTemplateAsync();
        var (_, done) = await RunAsync(Chain(Pdf(template), Pack(), Html(), Send()));

        AssertSucceeded(done);
        var file = Assert.Single(Assert.Single(_email.Sent).Attachments);
        Assert.Equal(("all.zip", "application/zip"), (file.FileName, file.ContentType));
    }

    [Fact]
    public async Task TheOldChoice_StillSendsTheHtmlAlone()
    {
        var template = await Kit.PublishInvoiceTemplateAsync();
        var (_, done) = await RunAsync(Chain(Pdf(template), Html(), Send("document")));

        AssertSucceeded(done);
        var mail = Assert.Single(_email.Sent);
        Assert.NotNull(mail.Html);
        Assert.Empty(mail.Attachments);
    }

    [Theory]
    [InlineData("pdf", "email.no_document")]
    [InlineData("html", "email.no_html")]
    public async Task AFileMissingOnTheTakenPath_FailsTheRun_AndNothingIsSent(string skipped, string code)
    {
        // The skipped step is only on the If / else path this run doesn't take.
        var template = await Kit.PublishInvoiceTemplateAsync();
        var check = Node("check", "if-else", JsonNode.Parse("""{ "conditions": [ { "join": "and", "field": "invoice.number", "op": "is-empty", "compare": "value", "value": "" } ] }""")!);
        var other = skipped == "pdf" ? "html" : "pdf";
        var definition = Graph([Trigger(), check, Pdf(template), Html(), Send(), Archive()],
            ("trigger", "out", "check", "in"), ("check", "yes", skipped, "in"), ("check", "no", other, "in"), (skipped, "success", other, "in"),
            (other, "success", "send", "in"), ("send", "sent", "archive", "in"));

        var (_, done) = await RunAsync(definition);

        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal(code, done.GetProperty("failureCode").GetString());
        Assert.Empty(_email.Sent);
        Assert.Empty(_jobs.Scheduled);
    }

    [Fact]
    public async Task ADocumentOverTenMegabytes_FailsTheRun_AndNothingIsSent()
    {
        var template = await Kit.PublishInvoiceTemplateAsync();
        var (_, done) = await RunAsync(Chain(Pdf(template), Html(), Send()), printer: new LargePrinter());

        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal("email.attachment_too_large", done.GetProperty("failureCode").GetString());
        Assert.Empty(_email.Sent);
    }

    [Fact]
    public async Task ADamagedStoredFile_IsRetried_AndNothingIsSent()
    {
        var template = await Kit.PublishInvoiceTemplateAsync();
        // Damage the PDF as soon as the HTML email (the next document) has been stored.
        _store.AfterWrite = key =>
        {
            if (key.EndsWith(".html", StringComparison.Ordinal))
            {
                foreach (var pdf in _store.Files("staging").Where(f => f.EndsWith(".pdf", StringComparison.Ordinal)))
                {
                    File.WriteAllText(pdf, "damaged");
                }
            }
        };
        await RunAsync(Chain(Pdf(template), Html(), Send()));

        Assert.Empty(_email.Sent);
        Assert.NotEmpty(_jobs.Scheduled);
    }

    [Fact]
    public async Task AResumedRun_FindsBothFilesAgain()
    {
        var template = await Kit.PublishInvoiceTemplateAsync();
        _email.Failure = new EmailSendException("email.relay_unavailable", "down", retryable: true);
        _email.FailTimes = 1;
        var (id, waiting) = await RunAsync(Chain(Pdf(template), Html(), Send()));
        Assert.Equal("Running", waiting.GetProperty("status").GetString());

        await Kit.RunEngineAsync(id, _printer, _store, _jobs, email: _email);

        AssertSucceeded(await Kit.GetExecutionAsync(id));
        var mail = Assert.Single(_email.Sent);
        Assert.Contains("a designed message", mail.Html, StringComparison.Ordinal);
        Assert.Equal("INV-2026-003901.pdf", Assert.Single(mail.Attachments).FileName);
        Assert.Equal(1, _printer.Calls);
    }

    [Fact]
    public async Task InAForEach_EachItemSendsItsOwnFiles()
    {
        var template = await Kit.PublishInvoiceTemplateAsync();
        var data = ExecutionTestKit.Sample.DeepClone();
        data["batch"] = new JsonArray(new JsonObject { ["ref"] = "A" }, new JsonObject { ["ref"] = "B" });
        var loop = Node("loop", "for-each", new JsonObject { ["field"] = "batch", ["mode"] = "each", ["item"] = "item" });
        var definition = Graph([Trigger(), loop, Pdf(template, fileName: "{{item.ref}}.pdf"), Html("Message for {{item.ref}}."), Send()],
            ("trigger", "out", "loop", "in"), ("loop", "each", "pdf", "in"), ("pdf", "success", "html", "in"), ("html", "success", "send", "in"), ("send", "sent", "loop", "in"));

        var (_, done) = await RunAsync(definition, data);

        AssertSucceeded(done);
        Assert.Equal(["A.pdf", "B.pdf"], _email.Sent.Select(m => Assert.Single(m.Attachments).FileName));
        Assert.Contains("Message for A.", _email.Sent[0].Html, StringComparison.Ordinal);
        Assert.Contains("Message for B.", _email.Sent[1].Html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("merge", true)]
    [InlineData("branch-b", false)]
    public async Task FilesFromBothBranches_MeetAfterTheJoin_OnlyWhenBothPathsAreKept(string join, bool sent)
    {
        var template = await Kit.PublishInvoiceTemplateAsync();
        var definition = Graph(
            [Trigger(), Node("fork", "parallel-branches", new JsonObject { ["name"] = "Two" }), Pdf(template), Html(), Node("join", "wait-branches", new JsonObject { ["name"] = "Both", ["data"] = join }), Send(), Archive()],
            ("trigger", "out", "fork", "in"), ("fork", "branch-a", "pdf", "in"), ("fork", "branch-b", "html", "in"),
            ("pdf", "success", "join", "branch-a"), ("html", "success", "join", "branch-b"), ("join", "out", "send", "in"), ("send", "sent", "archive", "in"));

        var (_, done) = await RunAsync(definition);

        if (sent)
        {
            AssertSucceeded(done);
            var mail = Assert.Single(_email.Sent);
            Assert.NotNull(mail.Html);
            Assert.Equal("INV-2026-003901.pdf", Assert.Single(mail.Attachments).FileName);
        }
        else
        {
            Assert.Equal("email.no_document", done.GetProperty("failureCode").GetString());
            Assert.Empty(_email.Sent);
        }
    }

    private sealed class LargePrinter : IPdfPrinter
    {
        public async Task<PdfOutput> PrintAsync(PrintDocument document, CancellationToken cancellationToken)
        {
            var output = await new FakePdfPrinter().PrintAsync(document, cancellationToken);
            return output with { Content = [.. output.Content, .. new byte[ExecutionEngine.MaxEmailAttachmentBytes]] };
        }
    }
}
