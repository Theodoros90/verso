using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Verso.Application.Connections;
using Verso.Application.Documents;
using Verso.Application.Executions;
using Verso.Infrastructure.Documents;
using Verso.Infrastructure.Persistence;
using Verso.Rendering;
using Verso.Rendering.Docx;

namespace Verso.Api.Tests;

/// <summary>
/// Helpers for execution tests: publish the invoice template and an "Invoice standard" workflow through the API,
/// submit data, and run the engine as the Worker would (with a fake printer; real printing is covered by
/// Verso.Pdf.Tests) against a real local document store in a temporary folder.
/// </summary>
internal sealed class ExecutionTestKit(VersoApiFactory factory, HttpClient client)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Validate rules used by the standard test workflow (the valid fixture passes all of them).</summary>
    public static readonly JsonNode StandardRules = JsonNode.Parse("""
        { "required": ["invoice.number", "invoice.date", "customer.name", "customer.address", "lines", "totals.gross"],
          "types": [
            { "field": "invoice.date", "type": "date" }, { "field": "invoice.dueDate", "type": "date" },
            { "field": "totals.gross", "type": "number" }, { "field": "customer.email", "type": "email" },
            { "field": "customer.vatNumber", "type": "eu-vat" }, { "field": "payment.iban", "type": "iban" } ] }
        """)!;

    public static string Fixture(string relative) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", relative));

    public static JsonNode Sample => JsonNode.Parse(Fixture("invoice/sample.json"))!;

    public static JsonNode Broken => JsonNode.Parse(Fixture("invoice/broken.json"))!;

    /// <summary>Publishes the invoice template (v1) and a workflow trigger → validate → generate-pdf → archive. Returns the workflow key.</summary>
    public async Task<string> PublishInvoiceWorkflowAsync(JsonNode? rules = null, JsonNode? trigger = null, JsonNode? parseConfig = null, JsonNode? mapConfig = null, JsonNode? transformConfig = null, JsonNode? mergeConfig = null, JsonNode? ifConfig = null, JsonNode? switchConfig = null, string switchPort = "mid", JsonNode? forEachConfig = null, bool forEachBackEdge = false, JsonNode? approvalConfig = null, bool approvalDeclinedToPdf = false, string? docxEditing = null, JsonNode? emailConfig = null, JsonNode? combineConfig = null, JsonNode? sendConfig = null, JsonNode? printConfig = null, bool parallelBranches = false, bool joinBranches = false, Guid? templateCategoryId = null, bool archiveMatchInvoice = false, JsonNode? queryConfig = null, string queryAt = "after-validate", bool queryNotFoundToPdf = false, JsonNode? writeConfig = null, string writeAt = "after-validate", JsonNode? fetchConfig = null, string fetchAt = "after-validate", bool fetchNotFoundToPdf = false, JsonNode? secondFetchConfig = null, JsonNode? smsConfig = null, string smsAt = "after-validate", JsonNode? lookupConfig = null, bool lookupMissingToPdf = false, bool lookupFailedToPdf = false, string lookupAt = "after-validate", JsonNode? dedupConfig = null, string dedupAt = "after-validate", bool dedupDuplicateToPdf = false, bool dedupFailedToPdf = false, JsonNode? waitConfig = null, string waitAt = "after-validate", bool waitTimeoutToPdf = false, JsonNode? procedureConfig = null, string procedureAt = "after-validate", bool procedureNotFoundToPdf = false, JsonNode? sftpConfig = null, JsonNode? metadataConfig = null, JsonNode? deliverConfig = null, JsonNode? signatureConfig = null, bool notSignedToArchive = false, JsonNode? packConfig = null, JsonNode? commandConfig = null, JsonNode? folderConfig = null, JsonNode? donePackConfig = null, JsonNode? ftpsConfig = null, JsonNode? printDocumentConfig = null, bool printFailedToArchive = false)
    {
        var templateId = await PublishInvoiceTemplateAsync(templateCategoryId);
        var key = "inv-" + Guid.NewGuid().ToString("N")[..12];
        using var create = await client.PostAsJsonAsync(new Uri("/api/v1/workflows", UriKind.Relative), new { key, name = "Invoice standard" });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var workflowId = (await ReadAsync(create)).GetProperty("id").GetGuid();

        var definition = JsonNode.Parse($$"""
            { "nodes": [
                { "id": "trigger", "type": "api-trigger", "title": "API trigger", "position": { "x": 0, "y": 80 }, "config": { "path": "/hooks/invoices", "auth": "hmac-sha256" } },
                { "id": "validate", "type": "validate", "title": "Validate invoice data", "position": { "x": 260, "y": 80 }, "config": {} },
                { "id": "pdf", "type": "generate-pdf", "title": "Generate invoice PDF", "position": { "x": 520, "y": 80 },
                  "config": { "templateId": "{{templateId}}", "templateVersion": "latest-published", "fileName": "{{"{{"}}invoice.number{{"}}"}}.pdf" } },
                { "id": "archive", "type": "archive", "title": "Archive", "position": { "x": 780, "y": 80 },
                  "config": { "folderPattern": "invoices/{{"{{"}}invoice.date|year{{"}}"}}/{{"{{"}}invoice.date|month{{"}}"}}", "retention": "7y",
                              "metadata": [ { "key": "InvoiceNumber", "value": "{{"{{"}}invoice.number{{"}}"}}" }, { "key": "Customer", "value": "{{"{{"}}customer.name{{"}}"}}" } ] } } ],
              "edges": [
                { "id": "e1", "source": "trigger", "sourcePort": "out", "target": "validate", "targetPort": "in" },
                { "id": "e2", "source": "validate", "sourcePort": "valid", "target": "pdf", "targetPort": "in" },
                { "id": "e3", "source": "pdf", "sourcePort": "success", "target": "archive", "targetPort": "in" } ] }
            """)!;
        if (docxEditing is not null)
        {
            // The document step is a Word step instead of a PDF step.
            var document = definition["nodes"]!.AsArray().Single(n => (string?)n!["id"] == "pdf")!;
            document["type"] = "generate-docx";
            document["config"]!["fileName"] = "{{invoice.number}}.docx";
            document["config"]!["protect"] = docxEditing;
        }

        if (emailConfig is not null)
        {
            // The document step is an HTML email step (no template involved).
            var document = definition["nodes"]!.AsArray().Single(n => (string?)n!["id"] == "pdf")!;
            document["type"] = "generate-email";
            document["config"] = emailConfig.DeepClone();
        }

        if (sendConfig is not null)
        {
            // trigger → validate → pdf → send → archive: the mail carries the PDF; Archive still stores it.
            var nodes = definition["nodes"]!.AsArray();
            var edges = definition["edges"]!.AsArray();
            nodes.Add(JsonNode.Parse("""{ "id": "send", "type": "send-email", "title": "Send email", "position": { "x": 780, "y": 200 }, "config": {} }""")!);
            nodes.Single(n => (string?)n!["id"] == "send")!["config"] = sendConfig.DeepClone();
            edges.Remove(edges.Single(e => (string?)e!["id"] == "e3"));
            edges.Add(JsonNode.Parse("""{ "id": "e3", "source": "pdf", "sourcePort": "success", "target": "send", "targetPort": "in" }"""));
            edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "send", "sourcePort": "sent", "target": "archive", "targetPort": "in" }"""));
        }

        if (printConfig is not null)
        {
            // trigger → validate → pdf → print → archive: the PDF is spooled for printing; Archive still stores it.
            var nodes = definition["nodes"]!.AsArray();
            var edges = definition["edges"]!.AsArray();
            nodes.Add(JsonNode.Parse("""{ "id": "print", "type": "print-queue", "title": "Print queue", "position": { "x": 780, "y": 200 }, "config": {} }""")!);
            nodes.Single(n => (string?)n!["id"] == "print")!["config"] = printConfig.DeepClone();
            edges.Remove(edges.Single(e => (string?)e!["id"] == "e3"));
            edges.Add(JsonNode.Parse("""{ "id": "e3", "source": "pdf", "sourcePort": "success", "target": "print", "targetPort": "in" }"""));
            edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "print", "sourcePort": "queued", "target": "archive", "targetPort": "in" }"""));
        }

        if (sftpConfig is not null)
        {
            // trigger → validate → pdf → sftp → archive: the PDF is uploaded (ADR 0040); Archive still stores it.
            var nodes = definition["nodes"]!.AsArray();
            var edges = definition["edges"]!.AsArray();
            nodes.Add(JsonNode.Parse("""{ "id": "sftp", "type": "upload-sftp", "title": "Upload to SFTP", "position": { "x": 780, "y": 200 }, "config": {} }""")!);
            nodes.Single(n => (string?)n!["id"] == "sftp")!["config"] = sftpConfig.DeepClone();
            edges.Remove(edges.Single(e => (string?)e!["id"] == "e3"));
            edges.Add(JsonNode.Parse("""{ "id": "e3", "source": "pdf", "sourcePort": "success", "target": "sftp", "targetPort": "in" }"""));
            edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "sftp", "sourcePort": "success", "target": "archive", "targetPort": "in" }"""));
        }

        if (ftpsConfig is not null)
        {
            // trigger → validate → pdf → ftps → archive: the PDF is uploaded (ADR 0080); Archive still stores it.
            var nodes = definition["nodes"]!.AsArray();
            var edges = definition["edges"]!.AsArray();
            nodes.Add(JsonNode.Parse("""{ "id": "ftps", "type": "upload-ftps", "title": "Upload to FTPS", "position": { "x": 780, "y": 200 }, "config": {} }""")!);
            nodes.Single(n => (string?)n!["id"] == "ftps")!["config"] = ftpsConfig.DeepClone();
            edges.Remove(edges.Single(e => (string?)e!["id"] == "e3"));
            edges.Add(JsonNode.Parse("""{ "id": "e3", "source": "pdf", "sourcePort": "success", "target": "ftps", "targetPort": "in" }"""));
            edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "ftps", "sourcePort": "success", "target": "archive", "targetPort": "in" }"""));
        }

        if (printDocumentConfig is not null)
        {
            // trigger → validate → pdf → print → archive: the PDF is printed (ADR 0084); Archive still stores it. printFailedToArchive also connects 'failed'.
            var nodes = definition["nodes"]!.AsArray();
            var edges = definition["edges"]!.AsArray();
            nodes.Add(JsonNode.Parse("""{ "id": "print", "type": "print-document", "title": "Print document", "position": { "x": 780, "y": 200 }, "config": {} }""")!);
            nodes.Single(n => (string?)n!["id"] == "print")!["config"] = printDocumentConfig.DeepClone();
            edges.Remove(edges.Single(e => (string?)e!["id"] == "e3"));
            edges.Add(JsonNode.Parse("""{ "id": "e3", "source": "pdf", "sourcePort": "success", "target": "print", "targetPort": "in" }"""));
            edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "print", "sourcePort": "success", "target": "archive", "targetPort": "in" }"""));
            if (printFailedToArchive)
            {
                edges.Add(JsonNode.Parse("""{ "id": "e5", "source": "print", "sourcePort": "failed", "target": "archive", "targetPort": "in" }"""));
            }
        }

        if (metadataConfig is not null)
        {
            // trigger → validate → pdf → metadata → archive: the control file is written (ADR 0046); Archive still stores the PDF.
            var nodes = definition["nodes"]!.AsArray();
            var edges = definition["edges"]!.AsArray();
            nodes.Add(JsonNode.Parse("""{ "id": "meta", "type": "write-metadata", "title": "Write metadata file", "position": { "x": 780, "y": 200 }, "config": {} }""")!);
            nodes.Single(n => (string?)n!["id"] == "meta")!["config"] = metadataConfig.DeepClone();
            edges.Remove(edges.Single(e => (string?)e!["id"] == "e3"));
            edges.Add(JsonNode.Parse("""{ "id": "e3", "source": "pdf", "sourcePort": "success", "target": "meta", "targetPort": "in" }"""));
            edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "meta", "sourcePort": "written", "target": "archive", "targetPort": "in" }"""));
        }

        if (folderConfig is not null)
        {
            // trigger → validate → pdf → folder → archive: the PDF is saved in a folder (ADR 0059); Archive still stores it.
            var nodes = definition["nodes"]!.AsArray();
            var edges = definition["edges"]!.AsArray();
            nodes.Add(JsonNode.Parse("""{ "id": "folder", "type": "folder-output", "title": "Folder output", "position": { "x": 780, "y": 200 }, "config": {} }""")!);
            nodes.Single(n => (string?)n!["id"] == "folder")!["config"] = folderConfig.DeepClone();
            if (packConfig is null)
            {
                edges.Remove(edges.Single(e => (string?)e!["id"] == "e3"));
                edges.Add(JsonNode.Parse("""{ "id": "e3", "source": "pdf", "sourcePort": "success", "target": "folder", "targetPort": "in" }"""));
                edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "folder", "sourcePort": "saved", "target": "archive", "targetPort": "in" }"""));
            }
            else
            {
                // with a pack too: … → pack → folder → archive (the ZIP is what the folder gets)
                edges.Add(JsonNode.Parse("""{ "id": "e6", "source": "folder", "sourcePort": "saved", "target": "archive", "targetPort": "in" }"""));
            }
        }

        if (deliverConfig is not null)
        {
            // trigger → validate → pdf → deliver → archive: the PDF is posted (ADR 0041); Archive still stores it.
            var nodes = definition["nodes"]!.AsArray();
            var edges = definition["edges"]!.AsArray();
            nodes.Add(JsonNode.Parse("""{ "id": "deliver", "type": "deliver-api", "title": "Deliver via API", "position": { "x": 780, "y": 200 }, "config": {} }""")!);
            nodes.Single(n => (string?)n!["id"] == "deliver")!["config"] = deliverConfig.DeepClone();
            edges.Remove(edges.Single(e => (string?)e!["id"] == "e3"));
            edges.Add(JsonNode.Parse("""{ "id": "e3", "source": "pdf", "sourcePort": "success", "target": "deliver", "targetPort": "in" }"""));
            edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "deliver", "sourcePort": "delivered", "target": "archive", "targetPort": "in" }"""));
        }

        if (signatureConfig is not null)
        {
            // trigger → validate → pdf → sign → archive: the PDF is sent for signature (ADR 0042); Archive stores the signed PDF ('signed', or the
            // simulated 'submitted'). notSignedToArchive also connects 'not-signed' to Archive.
            var nodes = definition["nodes"]!.AsArray();
            var edges = definition["edges"]!.AsArray();
            nodes.Add(JsonNode.Parse("""{ "id": "sign", "type": "request-signature", "title": "Request e-signature", "position": { "x": 780, "y": 200 }, "config": {} }""")!);
            nodes.Single(n => (string?)n!["id"] == "sign")!["config"] = signatureConfig.DeepClone();
            var real = signatureConfig["connection"] is JsonValue c && c.GetValue<string>().Length > 0;
            edges.Remove(edges.Single(e => (string?)e!["id"] == "e3"));
            edges.Add(JsonNode.Parse("""{ "id": "e3", "source": "pdf", "sourcePort": "success", "target": "sign", "targetPort": "in" }"""));
            edges.Add(JsonNode.Parse($$"""{ "id": "e4", "source": "sign", "sourcePort": "{{(real ? "signed" : "submitted")}}", "target": "archive", "targetPort": "in" }"""));
            if (notSignedToArchive)
            {
                edges.Add(JsonNode.Parse("""{ "id": "e5", "source": "sign", "sourcePort": "not-signed", "target": "archive", "targetPort": "in" }"""));
            }
        }

        if (combineConfig is not null)
        {
            // trigger → validate → pdf → pdf2 → combine → archive: two PDFs from the same template, then one pack.
            var nodes = definition["nodes"]!.AsArray();
            var edges = definition["edges"]!.AsArray();
            var pdf = nodes.Single(n => (string?)n!["id"] == "pdf")!;
            var second = pdf.DeepClone();
            second["id"] = "pdf2";
            second["title"] = "Generate second PDF";
            second["config"]!["fileName"] = "{{invoice.number}}-copy.pdf";
            nodes.Add(second);
            nodes.Add(JsonNode.Parse("""{ "id": "combine", "type": "combine-pdfs", "title": "Combine PDFs", "position": { "x": 1040, "y": 80 }, "config": {} }""")!);
            nodes.Single(n => (string?)n!["id"] == "combine")!["config"] = combineConfig.DeepClone();
            edges.Remove(edges.Single(e => (string?)e!["id"] == "e3"));
            edges.Add(JsonNode.Parse("""{ "id": "e3", "source": "pdf", "sourcePort": "success", "target": "pdf2", "targetPort": "in" }"""));
            edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "pdf2", "sourcePort": "success", "target": "combine", "targetPort": "in" }"""));
            edges.Add(JsonNode.Parse("""{ "id": "e5", "source": "combine", "sourcePort": "success", "target": "archive", "targetPort": "in" }"""));
        }

        if (packConfig is not null)
        {
            // trigger → validate → document → pdf2 → pack → archive: the first document step (a PDF, or Word with docxEditing), then always a PDF, then one pack.
            var nodes = definition["nodes"]!.AsArray();
            var edges = definition["edges"]!.AsArray();
            var first = nodes.Single(n => (string?)n!["id"] == "pdf")!;
            var second = first.DeepClone();
            second["id"] = "pdf2";
            second["type"] = "generate-pdf";
            second["title"] = "Generate second PDF";
            second["config"]!.AsObject().Remove("protect");
            second["config"]!["fileName"] = "{{invoice.number}}-copy.pdf";
            nodes.Add(second);
            nodes.Add(JsonNode.Parse("""{ "id": "pack", "type": "assemble-pack", "title": "Assemble document pack", "position": { "x": 1040, "y": 80 }, "config": {} }""")!);
            nodes.Single(n => (string?)n!["id"] == "pack")!["config"] = packConfig.DeepClone();
            edges.Remove(edges.Single(e => (string?)e!["id"] == "e3"));
            edges.Add(JsonNode.Parse("""{ "id": "e3", "source": "pdf", "sourcePort": "success", "target": "pdf2", "targetPort": "in" }"""));
            edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "pdf2", "sourcePort": "success", "target": "pack", "targetPort": "in" }"""));
            var afterPack = folderConfig is not null ? "folder" : "archive";
            edges.Add(JsonNode.Parse($$"""{ "id": "e5", "source": "pack", "sourcePort": "success", "target": "{{afterPack}}", "targetPort": "in" }"""));
        }

        if (archiveMatchInvoice)
        {
            // Archive replaces an earlier document of this workflow with the same invoice number (ADR 0014).
            definition["nodes"]!.AsArray().Single(n => (string?)n!["id"] == "archive")!["config"]!["metadata"]![0]!["match"] = true;
        }

        definition["nodes"]![1]!["config"] = (rules ?? StandardRules).DeepClone();
        if (trigger is not null) definition["nodes"]![0] = trigger.DeepClone();
        if (parseConfig is not null)
        {
            // trigger → parse (success) → validate …
            definition["nodes"]!.AsArray().Insert(1, JsonNode.Parse("""{ "id": "parse", "type": "parse", "title": "Parse content", "position": { "x": 130, "y": 80 }, "config": {} }"""));
            definition["nodes"]![1]!["config"] = parseConfig.DeepClone();
            definition["edges"]![0]!["target"] = "parse";
            definition["edges"]!.AsArray().Add(JsonNode.Parse("""{ "id": "e0", "source": "parse", "sourcePort": "success", "target": "validate", "targetPort": "in" }"""));
        }

        if (mapConfig is not null)
        {
            // … → map-fields (success) → validate
            var map = JsonNode.Parse("""{ "id": "map", "type": "map-fields", "title": "Map fields", "position": { "x": 130, "y": 200 }, "config": {} }""")!;
            map["config"] = mapConfig.DeepClone();
            definition["nodes"]!.AsArray().Add(map);
            definition["edges"]!.AsArray().First(e => (string?)e!["target"] == "validate")!["target"] = "map";
            definition["edges"]!.AsArray().Add(JsonNode.Parse("""{ "id": "e9", "source": "map", "sourcePort": "success", "target": "validate", "targetPort": "in" }"""));
        }

        if (transformConfig is not null)
        {
            // … → transform (success) → validate
            var transform = JsonNode.Parse("""{ "id": "transform", "type": "transform", "title": "Transform data", "position": { "x": 130, "y": 320 }, "config": {} }""")!;
            transform["config"] = transformConfig.DeepClone();
            definition["nodes"]!.AsArray().Add(transform);
            definition["edges"]!.AsArray().First(e => (string?)e!["target"] == "validate")!["target"] = "transform";
            definition["edges"]!.AsArray().Add(JsonNode.Parse("""{ "id": "e8", "source": "transform", "sourcePort": "success", "target": "validate", "targetPort": "in" }"""));
        }

        if (mergeConfig is not null)
        {
            // … → merge-data (success) → validate
            var merge = JsonNode.Parse("""{ "id": "merge", "type": "merge-data", "title": "Merge data", "position": { "x": 130, "y": 440 }, "config": {} }""")!;
            merge["config"] = mergeConfig.DeepClone();
            definition["nodes"]!.AsArray().Add(merge);
            definition["edges"]!.AsArray().First(e => (string?)e!["target"] == "validate")!["target"] = "merge";
            definition["edges"]!.AsArray().Add(JsonNode.Parse("""{ "id": "e7", "source": "merge", "sourcePort": "success", "target": "validate", "targetPort": "in" }"""));
        }

        if (ifConfig is not null)
        {
            // … → if-else: yes → validate, no → (nothing: the run ends there)
            var branch = JsonNode.Parse("""{ "id": "branch", "type": "if-else", "title": "If / else", "position": { "x": 130, "y": 480 }, "config": {} }""")!;
            branch["config"] = ifConfig.DeepClone();
            definition["nodes"]!.AsArray().Add(branch);
            definition["edges"]!.AsArray().First(e => (string?)e!["target"] == "validate")!["target"] = "branch";
            definition["edges"]!.AsArray().Add(JsonNode.Parse("""{ "id": "e9", "source": "branch", "sourcePort": "yes", "target": "validate", "targetPort": "in" }"""));
        }

        if (switchConfig is not null)
        {
            // … → switch: its <switchPort> output → validate; the other outputs are left open (the run ends there)
            var route = JsonNode.Parse("""{ "id": "route", "type": "switch", "title": "Switch", "position": { "x": 130, "y": 520 }, "config": {} }""")!;
            route["config"] = switchConfig.DeepClone();
            definition["nodes"]!.AsArray().Add(route);
            definition["edges"]!.AsArray().First(e => (string?)e!["target"] == "validate")!["target"] = "route";
            definition["edges"]!.AsArray().Add(JsonNode.Parse($$"""{ "id": "e10", "source": "route", "sourcePort": "{{switchPort}}", "target": "validate", "targetPort": "in" }"""));
        }

        if (forEachConfig is not null)
        {
            // validate (valid) → for-each: its 'each' output → pdf → archive. With a back edge the pdf step returns to the for-each instead of archiving.
            var loop = JsonNode.Parse("""{ "id": "loop", "type": "for-each", "title": "For each line", "position": { "x": 400, "y": 200 }, "config": {} }""")!;
            loop["config"] = forEachConfig.DeepClone();
            var nodes = definition["nodes"]!.AsArray();
            var edges = definition["edges"]!.AsArray();
            nodes.Add(loop);
            edges.First(e => (string?)e!["id"] == "e2")!["target"] = "loop";
            edges.Add(JsonNode.Parse("""{ "id": "e11", "source": "loop", "sourcePort": "each", "target": "pdf", "targetPort": "in" }"""));
            if (forEachBackEdge)
            {
                nodes.Remove(nodes.First(n => (string?)n!["id"] == "archive"));
                edges.Remove(edges.First(e => (string?)e!["id"] == "e3"));
                edges.Add(JsonNode.Parse("""{ "id": "e12", "source": "pdf", "sourcePort": "success", "target": "loop", "targetPort": "in" }"""));
            }
        }

        if (donePackConfig is not null)
        {
            // for-each 'done' → batchpack (ADR 0061): one step that runs once, after the last item.
            var nodes = definition["nodes"]!.AsArray();
            var edges = definition["edges"]!.AsArray();
            nodes.Add(JsonNode.Parse("""{ "id": "batchpack", "type": "assemble-pack", "title": "Pack of all items", "position": { "x": 900, "y": 320 }, "config": {} }""")!);
            nodes.Single(n => (string?)n!["id"] == "batchpack")!["config"] = donePackConfig.DeepClone();
            edges.Add(JsonNode.Parse("""{ "id": "e20", "source": "loop", "sourcePort": "done", "target": "batchpack", "targetPort": "in" }"""));
            var archiveAll = nodes.Single(n => (string?)n!["id"] == "archive")!.DeepClone();
            archiveAll["id"] = "archive2";
            nodes.Add(archiveAll);
            edges.Add(JsonNode.Parse("""{ "id": "e21", "source": "batchpack", "sourcePort": "success", "target": "archive2", "targetPort": "in" }"""));
        }

        if (approvalConfig is not null)
        {
            // validate (valid) → approval: approved → whatever validate led to (pdf, or the loop); declined → nothing (rejects the run), or pdf
            var approval = JsonNode.Parse("""{ "id": "approve", "type": "approval", "title": "Manual review", "position": { "x": 400, "y": 320 }, "config": {} }""")!;
            approval["config"] = approvalConfig.DeepClone();
            var edges = definition["edges"]!.AsArray();
            var after = edges.First(e => (string?)e!["id"] == "e2")!;
            var target = (string)after["target"]!;
            after["target"] = "approve";
            definition["nodes"]!.AsArray().Add(approval);
            edges.Add(JsonNode.Parse($$"""{ "id": "e13", "source": "approve", "sourcePort": "approved", "target": "{{target}}", "targetPort": "in" }"""));
            if (approvalDeclinedToPdf)
            {
                edges.Add(JsonNode.Parse("""{ "id": "e14", "source": "approve", "sourcePort": "rejected", "target": "pdf", "targetPort": "in" }"""));
            }
        }

        if (parallelBranches)
        {
            // validate (valid) → fork: Branch A → pdf → archive; Branch B → pdf2 → archive2 (a second PDF and its own archive step).
            var nodes = definition["nodes"]!.AsArray();
            var edges = definition["edges"]!.AsArray();
            nodes.Add(JsonNode.Parse("""{ "id": "fork", "type": "parallel-branches", "title": "Parallel branches", "position": { "x": 400, "y": 200 }, "config": { "name": "Independent tasks" } }""")!);
            var pdf2 = nodes.Single(n => (string?)n!["id"] == "pdf")!.DeepClone();
            pdf2["id"] = "pdf2";
            pdf2["title"] = "Generate second PDF";
            pdf2["config"]!["fileName"] = "{{invoice.number}}-copy.pdf";
            nodes.Add(pdf2);
            var archive2 = nodes.Single(n => (string?)n!["id"] == "archive")!.DeepClone();
            archive2["id"] = "archive2";
            archive2["title"] = "Archive copy";
            nodes.Add(archive2);
            edges.First(e => (string?)e!["id"] == "e2")!["target"] = "fork";
            edges.Add(JsonNode.Parse("""{ "id": "f1", "source": "fork", "sourcePort": "branch-a", "target": "pdf", "targetPort": "in" }""")!);
            edges.Add(JsonNode.Parse("""{ "id": "f2", "source": "fork", "sourcePort": "branch-b", "target": "pdf2", "targetPort": "in" }""")!);
            edges.Add(JsonNode.Parse("""{ "id": "f3", "source": "pdf2", "sourcePort": "success", "target": "archive2", "targetPort": "in" }""")!);
            if (joinBranches)
            {
                // … and the paths meet: pdf → join:Branch A, pdf2 → join:Branch B, join → archive (archive2 is dropped).
                nodes.Remove(nodes.Single(n => (string?)n!["id"] == "archive2"));
                nodes.Add(JsonNode.Parse("""{ "id": "join", "type": "wait-branches", "title": "Wait for branches", "position": { "x": 900, "y": 80 }, "config": { "name": "Both paths done" } }""")!);
                edges.Remove(edges.Single(e => (string?)e!["id"] == "e3"));
                edges.Remove(edges.Single(e => (string?)e!["id"] == "f3"));
                edges.Add(JsonNode.Parse("""{ "id": "j1", "source": "pdf", "sourcePort": "success", "target": "join", "targetPort": "branch-a" }""")!);
                edges.Add(JsonNode.Parse("""{ "id": "j2", "source": "pdf2", "sourcePort": "success", "target": "join", "targetPort": "branch-b" }""")!);
                edges.Add(JsonNode.Parse("""{ "id": "j3", "source": "join", "sourcePort": "out", "target": "archive", "targetPort": "in" }""")!);
            }
        }

        if (queryConfig is not null)
        {
            // A Query database step: by default validate (valid) → query (found) → whatever validate led to; "branch-b": fork (Branch B) → query → pdf2;
            // "in-loop": loop (each) → query → pdf. With queryNotFoundToPdf the 'not-found' output also goes to that next step.
            var nodes = definition["nodes"]!.AsArray();
            var edges = definition["edges"]!.AsArray();
            var query = JsonNode.Parse("""{ "id": "query", "type": "query-database", "title": "Query database", "position": { "x": 400, "y": 440 }, "config": {} }""")!;
            query["config"] = queryConfig.DeepClone();
            nodes.Add(query);
            var edgeId = queryAt switch { "branch-b" => "f2", "in-loop" => "e11", _ => "e2" };
            var before = edges.First(e => (string?)e!["id"] == edgeId)!;
            var target = (string)before["target"]!;
            before["target"] = "query";
            edges.Add(JsonNode.Parse($$"""{ "id": "q1", "source": "query", "sourcePort": "found", "target": "{{target}}", "targetPort": "in" }"""));
            if (queryNotFoundToPdf)
            {
                edges.Add(JsonNode.Parse($$"""{ "id": "q2", "source": "query", "sourcePort": "not-found", "target": "{{target}}", "targetPort": "in" }"""));
            }
        }

        if (writeConfig is not null)
        {
            // A Write to database step: by default validate (valid) → write (written) → whatever validate led to (the approval, the loop or pdf);
            // "in-loop": loop (each) → write → pdf; "in-loop-branch": loop (each) → if / else (yes, always taken) → write → pdf, its 'no' left open.
            // Its 'failed' output is left open (the run ends Rejected there).
            var nodes = definition["nodes"]!.AsArray();
            var edges = definition["edges"]!.AsArray();
            var write = JsonNode.Parse("""{ "id": "write", "type": "write-database", "title": "Write to database", "position": { "x": 400, "y": 560 }, "config": {} }""")!;
            write["config"] = writeConfig.DeepClone();
            nodes.Add(write);
            var before = edges.First(e => (string?)e!["id"] == (writeAt is "in-loop" or "in-loop-branch" ? "e11" : "e2"))!;
            var target = (string)before["target"]!;
            if (writeAt == "in-loop-branch")
            {
                nodes.Add(JsonNode.Parse("""
                    { "id": "loopif", "type": "if-else", "title": "If / else in the loop", "position": { "x": 400, "y": 680 },
                      "config": { "conditions": [ { "field": "customer.name", "op": "is-not-empty", "value": "" } ], "yesLabel": "Yes", "noLabel": "No" } }
                    """)!);
                before["target"] = "loopif";
                edges.Add(JsonNode.Parse("""{ "id": "w0", "source": "loopif", "sourcePort": "yes", "target": "write", "targetPort": "in" }"""));
            }
            else
            {
                before["target"] = "write";
            }

            edges.Add(JsonNode.Parse($$"""{ "id": "w1", "source": "write", "sourcePort": "written", "target": "{{target}}", "targetPort": "in" }"""));
        }

        if (fetchConfig is not null)
        {
            // A Fetch from API step: by default validate (valid) → fetch (found) → whatever validate led to (the approval, the loop or pdf);
            // "in-loop": loop (each) → fetch → pdf. With fetchNotFoundToPdf the 'not-found' output also goes to that next step. 'failed' is left open.
            var nodes = definition["nodes"]!.AsArray();
            var edges = definition["edges"]!.AsArray();
            var fetch = JsonNode.Parse("""{ "id": "fetch", "type": "fetch-api", "title": "Fetch from API", "position": { "x": 400, "y": 800 }, "config": {} }""")!;
            fetch["config"] = fetchConfig.DeepClone();
            nodes.Add(fetch);
            var before = edges.First(e => (string?)e!["id"] == (fetchAt == "in-loop" ? "e11" : "e2"))!;
            var target = (string)before["target"]!;
            before["target"] = "fetch";
            edges.Add(JsonNode.Parse($$"""{ "id": "a1", "source": "fetch", "sourcePort": "found", "target": "{{target}}", "targetPort": "in" }"""));
            if (fetchNotFoundToPdf)
            {
                edges.Add(JsonNode.Parse($$"""{ "id": "a2", "source": "fetch", "sourcePort": "not-found", "target": "{{target}}", "targetPort": "in" }"""));
            }

            if (secondFetchConfig is not null)
            {
                // … fetch (found) → fetch2 (found) → that next step: a second Fetch from API step that can use the first one's answer.
                var second = JsonNode.Parse("""{ "id": "fetch2", "type": "fetch-api", "title": "Fetch again", "position": { "x": 400, "y": 920 }, "config": {} }""")!;
                second["config"] = secondFetchConfig.DeepClone();
                nodes.Add(second);
                edges.First(e => (string?)e!["id"] == "a1")!["target"] = "fetch2";
                edges.Add(JsonNode.Parse($$"""{ "id": "a3", "source": "fetch2", "sourcePort": "found", "target": "{{target}}", "targetPort": "in" }"""));
            }
        }

        if (lookupConfig is not null)
        {
            // A Lookup / enrich step (ADR 0032): validate (valid) → lookup (found) → whatever validate led to. With lookupMissingToPdf its 'missing'
            // output, with lookupFailedToPdf its 'failed' output, also goes to that next step; otherwise they are left open.
            var nodes = definition["nodes"]!.AsArray();
            var edges = definition["edges"]!.AsArray();
            var lookup = JsonNode.Parse("""{ "id": "lookup", "type": "lookup-enrich", "title": "Lookup / enrich data", "position": { "x": 400, "y": 1160 }, "config": {} }""")!;
            lookup["config"] = lookupConfig.DeepClone();
            nodes.Add(lookup);
            // lookupAt "in-loop": loop (each) → lookup → pdf; "branch-b": fork (Branch B) → lookup → pdf2.
            var before = edges.First(e => (string?)e!["id"] == lookupAt switch { "in-loop" => "e11", "branch-b" => "f2", _ => "e2" })!;
            var target = (string)before["target"]!;
            before["target"] = "lookup";
            edges.Add(JsonNode.Parse($$"""{ "id": "l1", "source": "lookup", "sourcePort": "found", "target": "{{target}}", "targetPort": "in" }"""));
            if (lookupMissingToPdf)
            {
                edges.Add(JsonNode.Parse($$"""{ "id": "l2", "source": "lookup", "sourcePort": "missing", "target": "{{target}}", "targetPort": "in" }"""));
            }

            if (lookupFailedToPdf)
            {
                edges.Add(JsonNode.Parse($$"""{ "id": "l3", "source": "lookup", "sourcePort": "failed", "target": "{{target}}", "targetPort": "in" }"""));
            }
        }

        if (dedupConfig is not null)
        {
            // A Deduplicate step (ADR 0033): validate (valid) → dedup (unique) → whatever validate led to; "in-loop": loop (each) → dedup → pdf.
            // With dedupDuplicateToPdf its duplicate output, with dedupFailedToPdf its failed output, also goes to that next step; otherwise left open.
            var nodes = definition["nodes"]!.AsArray();
            var edges = definition["edges"]!.AsArray();
            var dedup = JsonNode.Parse("""{ "id": "dedup", "type": "deduplicate", "title": "Deduplicate", "position": { "x": 400, "y": 1280 }, "config": {} }""")!;
            dedup["config"] = dedupConfig.DeepClone();
            nodes.Add(dedup);
            // "after-query": query (found) → dedup → whatever the query led to.
            var before = edges.First(e => (string?)e!["id"] == dedupAt switch { "in-loop" => "e11", "after-query" => "q1", _ => "e2" })!;
            var target = (string)before["target"]!;
            before["target"] = "dedup";
            edges.Add(JsonNode.Parse($$"""{ "id": "d1", "source": "dedup", "sourcePort": "unique", "target": "{{target}}", "targetPort": "in" }"""));
            if (dedupDuplicateToPdf)
            {
                edges.Add(JsonNode.Parse($$"""{ "id": "d2", "source": "dedup", "sourcePort": "duplicate", "target": "{{target}}", "targetPort": "in" }"""));
            }

            if (dedupFailedToPdf)
            {
                edges.Add(JsonNode.Parse($$"""{ "id": "d3", "source": "dedup", "sourcePort": "failed", "target": "{{target}}", "targetPort": "in" }"""));
            }
        }

        if (waitConfig is not null)
        {
            // A Wait for event step (ADR 0036): validate (valid) → wait (received) → whatever validate led to; "in-loop": loop (each) → wait → pdf.
            // With waitTimeoutToPdf its timeout output also goes to that next step; its failed output is left open (Rejected there).
            var nodes = definition["nodes"]!.AsArray();
            var edges = definition["edges"]!.AsArray();
            var wait = JsonNode.Parse("""{ "id": "wait", "type": "wait-event", "title": "Wait for event", "position": { "x": 400, "y": 1440 }, "config": {} }""")!;
            wait["config"] = waitConfig.DeepClone();
            nodes.Add(wait);
            var before = edges.First(e => (string?)e!["id"] == (waitAt == "in-loop" ? "e11" : "e2"))!;
            var target = (string)before["target"]!;
            before["target"] = "wait";
            edges.Add(JsonNode.Parse($$"""{ "id": "w1", "source": "wait", "sourcePort": "received", "target": "{{target}}", "targetPort": "in" }"""));
            if (waitTimeoutToPdf)
            {
                edges.Add(JsonNode.Parse($$"""{ "id": "w2", "source": "wait", "sourcePort": "timeout", "target": "{{target}}", "targetPort": "in" }"""));
            }
        }

        if (smsConfig is not null)
        {
            // A Send SMS step: by default validate (valid) → sms (sent) → whatever validate led to (the approval, the loop or pdf);
            // "in-loop": loop (each) → sms → pdf. Its 'failed' output is left open (the run ends Rejected there).
            var nodes = definition["nodes"]!.AsArray();
            var edges = definition["edges"]!.AsArray();
            var sms = JsonNode.Parse("""{ "id": "sms", "type": "send-sms", "title": "Send SMS", "position": { "x": 400, "y": 1040 }, "config": {} }""")!;
            sms["config"] = smsConfig.DeepClone();
            nodes.Add(sms);
            var before = edges.First(e => (string?)e!["id"] == (smsAt == "in-loop" ? "e11" : "e2"))!;
            var target = (string)before["target"]!;
            before["target"] = "sms";
            edges.Add(JsonNode.Parse($$"""{ "id": "s1", "source": "sms", "sourcePort": "sent", "target": "{{target}}", "targetPort": "in" }"""));
        }

        if (commandConfig is not null)
        {
            // A Run command step (ADR 0052): validate (valid) → cmd (found) → whatever validate led to; 'not-found' and 'failed' are left open.
            var edges = definition["edges"]!.AsArray();
            var cmd = JsonNode.Parse("""{ "id": "cmd", "type": "run-command", "title": "Run command", "position": { "x": 400, "y": 1640 }, "config": {} }""")!;
            cmd["config"] = commandConfig.DeepClone();
            definition["nodes"]!.AsArray().Add(cmd);
            var before = edges.First(e => (string?)e!["id"] == "e2")!;
            var target = (string)before["target"]!;
            before["target"] = "cmd";
            edges.Add(JsonNode.Parse($$"""{ "id": "c1", "source": "cmd", "sourcePort": "found", "target": "{{target}}", "targetPort": "in" }"""));
        }

        if (procedureConfig is not null)
        {
            // A Call stored procedure step (ADR 0039): validate (valid) → proc (found, or done when it changes data) → whatever validate led to;
            // "in-loop": loop (each) → proc → pdf. With procedureNotFoundToPdf its 'not-found' output also goes there; 'failed' is left open (Rejected there).
            var nodes = definition["nodes"]!.AsArray();
            var edges = definition["edges"]!.AsArray();
            var proc = JsonNode.Parse("""{ "id": "proc", "type": "call-procedure", "title": "Call stored procedure", "position": { "x": 400, "y": 1560 }, "config": {} }""")!;
            proc["config"] = procedureConfig.DeepClone();
            nodes.Add(proc);
            var before = edges.First(e => (string?)e!["id"] == (procedureAt == "in-loop" ? "e11" : "e2"))!;
            var target = (string)before["target"]!;
            before["target"] = "proc";
            var main = (string?)procedureConfig["effect"] == "changes" ? "done" : "found";
            edges.Add(JsonNode.Parse($$"""{ "id": "p1", "source": "proc", "sourcePort": "{{main}}", "target": "{{target}}", "targetPort": "in" }"""));
            if (procedureNotFoundToPdf)
            {
                edges.Add(JsonNode.Parse($$"""{ "id": "p2", "source": "proc", "sourcePort": "not-found", "target": "{{target}}", "targetPort": "in" }"""));
            }
        }

        using var draft = await client.GetAsync(new Uri($"/api/v1/workflows/{workflowId}/draft", UriKind.Relative));
        using var save = await SendAsync(HttpMethod.Put, $"/api/v1/workflows/{workflowId}/draft", draft.Headers.ETag!.ToString(), new JsonObject { ["definition"] = definition });
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        using var publish = await SendAsync(HttpMethod.Post, $"/api/v1/workflows/{workflowId}/draft/publish", save.Headers.ETag!.ToString());
        Assert.True(publish.StatusCode == HttpStatusCode.OK, await publish.Content.ReadAsStringAsync());
        return key;
    }

    /// <summary>Creates a workflow, saves <paramref name="definition"/> as its draft and publishes it; returns the key.</summary>
    public async Task<string> PublishDefinitionAsync(JsonNode definition, string name = "Test workflow")
    {
        var key = "wf-" + Guid.NewGuid().ToString("N")[..12];
        using var create = await client.PostAsJsonAsync(new Uri("/api/v1/workflows", UriKind.Relative), new { key, name });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var workflowId = (await ReadAsync(create)).GetProperty("id").GetGuid();
        using var draft = await client.GetAsync(new Uri($"/api/v1/workflows/{workflowId}/draft", UriKind.Relative));
        using var save = await SendAsync(HttpMethod.Put, $"/api/v1/workflows/{workflowId}/draft", draft.Headers.ETag!.ToString(), new JsonObject { ["definition"] = definition.DeepClone() });
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        using var publish = await SendAsync(HttpMethod.Post, $"/api/v1/workflows/{workflowId}/draft/publish", save.Headers.ETag!.ToString());
        Assert.True(publish.StatusCode == HttpStatusCode.OK, await publish.Content.ReadAsStringAsync());
        return key;
    }

    /// <summary>A workflow with several inputs (ADR 0095), each leading to the same Validate, Generate PDF and Archive steps.</summary>
    public async Task<string> PublishWithInputsAsync(params JsonObject[] inputs)
    {
        var templateId = await PublishInvoiceTemplateAsync();
        var definition = JsonNode.Parse($$"""
            { "nodes": [
                { "id": "validate", "type": "validate", "title": "Validate", "position": { "x": 260, "y": 80 }, "config": {{StandardRules.ToJsonString()}} },
                { "id": "pdf", "type": "generate-pdf", "title": "PDF", "position": { "x": 520, "y": 80 },
                  "config": { "templateId": "{{templateId}}", "templateVersion": "latest-published", "fileName": "invoice.pdf" } },
                { "id": "archive", "type": "archive", "title": "Archive", "position": { "x": 780, "y": 80 }, "config": { "folderPattern": "invoices", "retention": "7y", "metadata": [] } } ],
              "edges": [
                { "id": "e1", "source": "validate", "sourcePort": "valid", "target": "pdf", "targetPort": "in" },
                { "id": "e2", "source": "pdf", "sourcePort": "success", "target": "archive", "targetPort": "in" } ] }
            """)!;
        foreach (var input in inputs)
        {
            var id = (string)input["id"]!;
            definition["nodes"]!.AsArray().Add(input.DeepClone());
            definition["edges"]!.AsArray().Add(new JsonObject { ["id"] = "in-" + id, ["source"] = id, ["sourcePort"] = "out", ["target"] = "validate", ["targetPort"] = "in" });
        }

        return await PublishDefinitionAsync(definition);
    }

    /// <summary>The same input step under another node id, so a workflow can have it twice.</summary>
    public static JsonObject As(JsonObject input, string id)
    {
        input["id"] = id;
        input["title"] = "Input " + id;
        return input;
    }

    /// <summary>The input step each run of a workflow started at: a run has a step row for no input but its own.</summary>
    public Task<List<(string NodeId, string Key)>> StartsAsync(string workflowKey, string nodeType) => WithDbAsync(async db =>
        (await db.Executions.AsNoTracking().Where(e => e.WorkflowKey == workflowKey)
            .SelectMany(e => e.Steps.Where(s => s.NodeType == nodeType).Select(s => new { s.NodeId, e.IdempotencyKey })).ToListAsync())
        .Select(s => (s.NodeId, s.IdempotencyKey)).OrderBy(s => s.NodeId, StringComparer.Ordinal).ToList());

    public async Task<Guid> PublishInvoiceTemplateAsync(Guid? categoryId = null)
    {
        var key = "X" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        using var create = await client.PostAsJsonAsync(new Uri("/api/v1/templates", UriKind.Relative), new { key, name = "Commercial invoice", categoryId });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var id = (await ReadAsync(create)).GetProperty("id").GetGuid();
        using var draft = await client.GetAsync(new Uri($"/api/v1/templates/{id}/draft", UriKind.Relative));
        var body = new JsonObject
        {
            ["pageSettings"] = new JsonObject { ["size"] = "A4", ["orientation"] = "portrait", ["marginsMm"] = new JsonObject { ["top"] = 18, ["right"] = 16, ["bottom"] = 18, ["left"] = 16 } },
            ["layout"] = JsonNode.Parse(Fixture("invoice/layout.json")),
            ["dataSchema"] = new JsonObject { ["type"] = "object" },
            ["sampleData"] = Sample,
        };
        using var save = await SendAsync(HttpMethod.Put, $"/api/v1/templates/{id}/draft", draft.Headers.ETag!.ToString(), body);
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        using var publish = await SendAsync(HttpMethod.Post, $"/api/v1/templates/{id}/draft/publish", save.Headers.ETag!.ToString());
        Assert.Equal(HttpStatusCode.OK, publish.StatusCode);
        return id;
    }

    public Task<HttpResponseMessage> SubmitAsync(string workflowKey, string? idempotencyKey, JsonNode? data)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/api/v1/workflows/{workflowKey}/executions", UriKind.Relative))
        {
            Content = JsonContent.Create(new JsonObject { ["data"] = data?.DeepClone() }),
        };
        if (idempotencyKey is not null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        }

        return client.SendAsync(request);
    }

    /// <summary>Submits and asserts 202; returns the execution id.</summary>
    public async Task<Guid> SubmitNewAsync(string workflowKey, JsonNode data)
    {
        using var response = await SubmitAsync(workflowKey, Guid.NewGuid().ToString(), data);
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        return (await ReadAsync(response)).GetProperty("executionId").GetGuid();
    }

    public async Task<JsonElement> GetExecutionAsync(Guid id)
    {
        using var response = await client.GetAsync(new Uri($"/api/v1/executions/{id}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadAsync(response);
    }

    /// <summary>The types of the execution's events, oldest first.</summary>
    public async Task<List<string>> GetEventTypesAsync(Guid id)
    {
        using var response = await client.GetAsync(new Uri($"/api/v1/executions/{id}/events", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await ReadAsync(response)).EnumerateArray().Select(e => e.GetProperty("type").GetString()!).ToList();
    }

    /// <summary>One job run of the execution, as the Worker's Hangfire job would do it.</summary>
    public async Task RunEngineAsync(Guid executionId, IPdfPrinter printer, IDocumentStore store, RecordingExecutionJobs jobs, IDocxWriter? docx = null, IPdfCombiner? combiner = null, IEmailSender? email = null, IPrintSpooler? spooler = null, IDatabaseQuery? query = null, IDatabaseWrite? write = null, IApiFetch? apiFetch = null, ISmsSend? sms = null, IAiExtract? aiExtract = null, bool captureLogs = false, Verso.Application.Sftp.ISftpUpload? sftp = null, Verso.Application.Ftps.IFtpsUpload? ftps = null, IMetadataFolderWriter? metadataFolder = null, IApiDelivery? apiDelivery = null, ISoapCall? soap = null, Verso.Application.Signatures.ISignatureSend? signatures = null, IPdfProtector? protector = null, IPdfPasswords? passwords = null, Verso.Application.Sealing.IPdfSeals? seals = null, Verso.Application.Forms.FormLinkSettings? formLinks = null, Verso.Application.Printing.IPrintDocuments? printing = null, Verso.Application.SharePoint.ISharePointFileFetch? sharePoint = null, Verso.Application.SharePoint.ISharePointLookup? sharePointLookup = null, Verso.Application.AzureBlob.IAzureBlobFileFetch? azureBlob = null, Verso.Application.S3.IS3FileFetch? s3 = null, CancellationToken ct = default)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<VersoDbContext>();
        // captureLogs: the engine logs through the host's logger, so the test host's capture (factory.Logs) sees every line.
        var logger = captureLogs ? scope.ServiceProvider.GetRequiredService<ILogger<ExecutionEngine>>() : NullLogger<ExecutionEngine>.Instance;
        await new ExecutionEngine(db, printer, docx ?? new FakeDocxWriter(), combiner ?? new FakePdfCombiner(), protector ?? new FakePdfProtector(), passwords ?? new FakePdfPasswords(), seals ?? new FakePdfSeals(), email ?? new FakeEmailSender(), spooler ?? new FakePrintSpooler(), query ?? new FakeDatabaseQuery(), write ?? new FakeDatabaseWrite(), apiFetch ?? new FakeApiFetch(), apiDelivery ?? new FakeApiDelivery(), soap ?? new FakeSoapCall(), aiExtract ?? new FakeAiExtract(), sms ?? new FakeSmsSend(), sftp ?? new FakeSftpUpload(), ftps ?? new FakeFtpsUpload(), metadataFolder ?? new FakeMetadataFolderWriter(), signatures ?? new FakeSignatureSend(), printing ?? new FakePrintDocuments(), sharePoint ?? new FakeSharePointFetch(), sharePointLookup ?? new FakeSharePointLookup(), azureBlob ?? new FakeAzureBlobFetch(), s3 ?? new FakeS3Fetch(), new Verso.Scripting.JintScriptRunner(), scope.ServiceProvider.GetRequiredService<IDedupKeys>(), store, jobs, TimeProvider.System, logger, formLinks).RunAsync(executionId, ct);
    }

    public async Task<T> WithDbAsync<T>(Func<VersoDbContext, Task<T>> action)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<VersoDbContext>());
    }

    public static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync(), Json);

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string uri, string etag, JsonNode? body = null)
    {
        var request = new HttpRequestMessage(method, new Uri(uri, UriKind.Relative));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        request.Headers.TryAddWithoutValidation("If-Match", etag);
        return client.SendAsync(request);
    }
}

/// <summary>Stands in for Chromium: returns a small PDF-like byte array per call (unique, so re-prints are detectable).</summary>
internal sealed class FakePdfPrinter : IPdfPrinter
{
    private int _calls;

    public int Calls => _calls;

    public Task<PdfOutput> PrintAsync(PrintDocument document, CancellationToken cancellationToken)
    {
        var call = Interlocked.Increment(ref _calls);
        return Task.FromResult(new PdfOutput(Encoding.ASCII.GetBytes($"%PDF-1.7\n% fake document {call} {Guid.NewGuid():N}\n%%EOF\n"), 0, 1));
    }
}

/// <summary>A real local file store in a temporary folder, with switches to simulate outages and Worker shutdowns.</summary>
internal sealed class TestDocumentStore : IDocumentStore, IDisposable
{
    private readonly LocalFileDocumentStore _inner;

    public TestDocumentStore(string? root = null)
    {
        Root = root ?? Path.Combine(Path.GetTempPath(), "verso-test-store", Guid.NewGuid().ToString("N"));
        _inner = new LocalFileDocumentStore(Options.Create(new DocumentStoreOptions { RootPath = Root }));
    }

    public string Root { get; }

    /// <summary>Writes throw <see cref="IOException"/> while true (a storage outage).</summary>
    public bool FailWrites { get; set; }

    /// <summary>Called after a successful write with its key; may cancel a token to simulate the Worker stopping.</summary>
    public Action<string>? AfterWrite { get; set; }

    public string Provider => _inner.Provider;

    public async Task WriteAsync(string key, byte[] content, CancellationToken ct)
    {
        if (FailWrites)
        {
            throw new IOException("Simulated storage outage.");
        }

        await _inner.WriteAsync(key, content, ct);
        AfterWrite?.Invoke(key);
        ct.ThrowIfCancellationRequested();
    }

    public Task<byte[]?> ReadAsync(string key, CancellationToken ct) => _inner.ReadAsync(key, ct);

    public Task DeleteAsync(string key, CancellationToken ct) => _inner.DeleteAsync(key, ct);

    public string[] Files(string prefix) =>
        Directory.Exists(Path.Combine(Root, prefix)) ? Directory.GetFiles(Path.Combine(Root, prefix), "*", SearchOption.AllDirectories) : [];

    public void Dispose()
    {
        if (Directory.Exists(Root))
        {
            Directory.Delete(Root, recursive: true);
        }
    }
}

internal sealed class RecordingExecutionJobs : IExecutionJobs
{
    public ConcurrentQueue<Guid> Enqueued { get; } = new();
    public ConcurrentQueue<(Guid Id, TimeSpan Delay)> Scheduled { get; } = new();

    public void Enqueue(Guid executionId) => Enqueued.Enqueue(executionId);

    public void Schedule(Guid executionId, TimeSpan delay) => Scheduled.Enqueue((executionId, delay));
}

/// <summary>Stands in for the print system's spool: remembers every job, or fails as told.</summary>
internal sealed class FakePrintSpooler : IPrintSpooler
{
    public List<PrintJob> Jobs { get; } = [];
    public PrintSpoolException? Failure { get; set; }

    public Task SpoolAsync(PrintJob job, CancellationToken ct)
    {
        if (Failure is not null)
        {
            throw Failure;
        }

        Jobs.Add(job);
        return Task.CompletedTask;
    }
}

/// <summary>Stands in for the SMTP relay: remembers every message, or fails as told.</summary>
internal sealed class FakeEmailSender : IEmailSender
{
    public List<EmailMessage> Sent { get; } = [];
    public EmailSendException? Failure { get; set; }
    /// <summary>Fails this many sends (with <see cref="Failure"/>) and then works.</summary>
    public int FailTimes { get; set; } = int.MaxValue;
    private int _failed;

    public Task<string> SendAsync(EmailMessage message, CancellationToken ct)
    {
        if (Failure is not null && _failed < FailTimes)
        {
            _failed++;
            throw Failure;
        }

        Sent.Add(message);
        return Task.FromResult($"<fake-{Sent.Count}@verso>");
    }
}

/// <summary>Stands in for the PDF combiner: returns small unique bytes, and remembers the titles it was given, in order, and the bookmarks setting.</summary>
internal sealed class FakePdfCombiner : IPdfCombiner
{
    private int _calls;

    public int Calls => _calls;
    public List<string> LastTitles { get; } = [];
    public bool? LastBookmarks { get; private set; }

    public CombinedPdf Combine(IReadOnlyList<PdfPart> parts, bool bookmarks)
    {
        var call = Interlocked.Increment(ref _calls);
        LastTitles.Clear();
        LastTitles.AddRange(parts.Select(p => p.Title));
        LastBookmarks = bookmarks;
        return new CombinedPdf(Encoding.ASCII.GetBytes($"%PDF-1.7\n% fake combined {call} parts={parts.Count} {Guid.NewGuid():N}\n%%EOF\n"), parts.Count);
    }
}

/// <summary>Stands in for PDFsharp's protector (ADR 0056): appends a marker to the bytes and records every option set it got.</summary>
internal sealed class FakePdfProtector : IPdfProtector
{
    private readonly List<PdfProtection> _calls = [];

    /// <summary>While true, every call throws <see cref="PdfProtectException"/> (a damaged or already protected PDF).</summary>
    public bool Refuse { get; set; }

    public IReadOnlyList<PdfProtection> Calls
    {
        get
        {
            lock (_calls)
            {
                return [.. _calls];
            }
        }
    }

    public byte[] Protect(byte[] pdf, PdfProtection options)
    {
        lock (_calls)
        {
            _calls.Add(options);
        }

        if (Refuse)
        {
            throw new PdfProtectException("The document can't be read as a PDF, or it is already protected.");
        }

        return [.. pdf, .. "%PROTECTED"u8.ToArray()];
    }
}

/// <summary>Stands in for the certificate seals (ADR 0085): appends a marker and records every request, or fails as told.</summary>
internal sealed class FakePdfSeals : Verso.Application.Sealing.IPdfSeals
{
    public List<Verso.Application.Sealing.PdfSealRequest> Requests { get; } = [];

    public Verso.Application.Sealing.PdfSealException? Failure { get; set; }

    public Task<Verso.Application.Sealing.PdfSealResult> SealAsync(Verso.Application.Sealing.PdfSealRequest request, CancellationToken ct)
    {
        Requests.Add(request);
        return Failure is { } failure
            ? Task.FromException<Verso.Application.Sealing.PdfSealResult>(failure)
            : Task.FromResult(new Verso.Application.Sealing.PdfSealResult([.. request.Pdf, .. "%SEALED"u8], "Synthetic Bank Seal", new string('a', 64), new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero), null));
    }
}

/// <summary>Stands in for the master-key passwords (ADR 0056): a predictable password per item and step, and a settable key id.</summary>
internal sealed class FakePdfPasswords : IPdfPasswords
{
    public bool IsConfigured { get; set; } = true;

    public string KeyId { get; set; } = "0123456789abcdef";

    public string Derive(Guid executionId, string nodeId, int iteration, int length) => "Pw-" + iteration + "-" + nodeId;
}

/// <summary>Stands in for the Word writer: returns small unique bytes per call, and remembers what it was asked to write.</summary>
internal sealed class FakeDocxWriter : IDocxWriter
{
    private int _calls;

    public int Calls => _calls;

    public byte[] Write(ResolvedDocument document, DocxProtection protection)
    {
        var call = Interlocked.Increment(ref _calls);
        return Encoding.ASCII.GetBytes($"PK fake docx {call} {protection} {Guid.NewGuid():N}");
    }
}
