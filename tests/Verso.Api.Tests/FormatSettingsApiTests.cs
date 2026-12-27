using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Executions;
using Verso.Rendering.Binding;
using Verso.Rendering;

namespace Verso.Api.Tests;

/// <summary>Format settings (ADR 0049): the admin-only setting, its audit, and versions freezing it when published.</summary>
[Collection(ApiTestGroup.Name)]
public sealed partial class FormatSettingsApiTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private const string Route = "/api/v1/format-settings";
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    private static readonly JsonObject European = new()
    {
        ["datePattern"] = "dd/MM/yyyy", ["timePattern"] = "HH:mm", ["dateTimePattern"] = "dd/MM/yyyy HH:mm",
        ["decimalSeparator"] = ",", ["thousandsSeparator"] = ".", ["currencySymbol"] = "€", ["currencyPosition"] = "after", ["currencySpaced"] = true,
    };

    internal static JsonObject Defaults()
    {
        var d = FormatOptions.Default;
        return new JsonObject
        {
            ["datePattern"] = d.DatePattern, ["timePattern"] = d.TimePattern, ["dateTimePattern"] = d.DateTimePattern,
            ["decimalSeparator"] = d.DecimalSeparator, ["thousandsSeparator"] = d.ThousandsSeparator, ["currencySymbol"] = d.CurrencySymbol,
            ["currencyPosition"] = d.CurrencyPosition, ["currencySpaced"] = d.CurrencySpaced,
        };
    }

    public void Dispose()
    {
        // The setting is shared by every test in the collection: leave the defaults behind.
        using var reset = _client.PutAsJsonAsync(new Uri(Route, UriKind.Relative), Defaults()).GetAwaiter().GetResult();
        _store.Dispose();
        _client.Dispose();
    }

    private async Task<JsonElement> PutAsync(JsonNode body, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var response = await _client.PutAsJsonAsync(new Uri(Route, UriKind.Relative), body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, text);
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    [Fact]
    public async Task Put_ThenGet_ReturnsTheSettings_ForEverySignedInRole()
    {
        await PutAsync(European);

        using var viewer = fixture.Factory.CreateClientAs("dev.viewer");
        var read = await viewer.GetFromJsonAsync<JsonElement>(Route);
        Assert.Equal("dd/MM/yyyy", read.GetProperty("datePattern").GetString());
        Assert.Equal("after", read.GetProperty("currencyPosition").GetString());
        Assert.True(read.GetProperty("currencySpaced").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, read.GetProperty("updatedAt").ValueKind);
    }

    [Fact]
    public async Task Put_InvalidValues_Returns400_NamingTheFields()
    {
        var body = (JsonObject)European.DeepClone();
        body["datePattern"] = "yyyy-QQ";
        body["thousandsSeparator"] = ",";
        var problem = await PutAsync(body, HttpStatusCode.BadRequest);

        var errors = problem.GetProperty("errors");
        Assert.True(errors.TryGetProperty("datePattern", out _), problem.GetRawText());
        Assert.True(errors.TryGetProperty("thousandsSeparator", out _), problem.GetRawText());
    }

    [Theory]
    [InlineData("dev.template-author")]
    [InlineData("dev.workflow-author")]
    [InlineData("dev.operator")]
    public async Task Put_ByNonAdministrator_Returns403(string user)
    {
        using var other = fixture.Factory.CreateClientAs(user);
        using var response = await other.PutAsJsonAsync(new Uri(Route, UriKind.Relative), European);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Put_IsAudited_WithOldAndNewValues_AndRepeatingItAddsNothing()
    {
        await PutAsync(Defaults());
        var before = await AuditCountAsync();

        await PutAsync(European);
        await PutAsync(European);

        Assert.Equal(before + 1, await AuditCountAsync());
        var audit = await _client.GetStringAsync($"/api/v1/audit?entityType=FormatSettings&entityId=1");
        Assert.Contains("FormatSettingsChanged", audit, StringComparison.Ordinal);
        Assert.Contains("dd/MM/yyyy", audit, StringComparison.Ordinal);
        Assert.Contains("dd MMM yyyy", audit, StringComparison.Ordinal);
    }

    private Task<int> AuditCountAsync() =>
        Kit.WithDbAsync(db => db.AuditEntries.CountAsync(a => a.EntityType == "FormatSettings" && a.Action == "FormatSettingsChanged"));

    [Fact]
    public async Task PublishedVersions_KeepTheFormatsOfTheirPublishing_WhateverChangesLater()
    {
        // Published with the European settings…
        await PutAsync(European);
        var templateId = await Kit.PublishInvoiceTemplateAsync();
        var european = await Kit.PublishDefinitionAsync(Definition(templateId));

        // …then the settings go back to the defaults, and another workflow is published with the same template version.
        await PutAsync(Defaults());
        var later = await Kit.PublishDefinitionAsync(Definition(templateId));

        var (europeanFile, europeanHtml) = await RunAsync(european);
        var (laterFile, laterHtml) = await RunAsync(later);

        // The file name follows each workflow version's frozen settings ('/' isn't allowed in a file name, so it becomes '_').
        Assert.Equal("INV-2026-003901 02_11_2026.pdf", europeanFile);
        Assert.Equal("INV-2026-003901 02 Nov 2026.pdf", laterFile);
        // The document follows the template version's frozen settings, in both runs.
        Assert.Matches(EuropeanMoney(), europeanHtml);
        Assert.Matches(EuropeanMoney(), laterHtml);
        Assert.DoesNotContain("€1", laterHtml, StringComparison.Ordinal);

        var frozen = await Kit.WithDbAsync(db => db.TemplateVersions.Where(v => v.TemplateId == templateId).Select(v => v.Formats).SingleAsync());
        Assert.Equal("dd/MM/yyyy", FormatOptions.FromJson(frozen)!.DatePattern);
    }

    [Fact]
    public async Task ArchiveReplaceMatching_UsesTheDefaultFormats_SoAFormatChangeStillMatchesOlderDocuments()
    {
        // ADR 0014's match key must not depend on the format settings: a version published after a format change has to keep
        // replacing documents archived by versions published before it.
        await PutAsync(European);
        var templateId = await Kit.PublishInvoiceTemplateAsync();
        var definition = Definition(templateId);
        definition["nodes"]![2]!["config"]!["metadata"] = JsonNode.Parse("""[ { "key": "Period", "value": "{{invoice.date|date}}", "match": true } ]""");
        var key = await Kit.PublishDefinitionAsync(definition);

        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);
        await Kit.RunEngineAsync(id, new CapturingPrinter(), _store, _jobs);

        var record = await Kit.WithDbAsync(db => db.ArchiveRecords.Join(db.Documents.Where(d => d.ExecutionId == id), a => a.DocumentId, d => d.Id, (a, _) => a).SingleAsync());
        var workflowId = await Kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == key).Select(w => w.Id).SingleAsync());
        Assert.Contains("02/11/2026", record.Metadata, StringComparison.Ordinal); // shown with the version's formats
        Assert.Equal(Verso.Application.Documents.ArchiveMatch.Key(workflowId, [new("Period", "02 Nov 2026")]), record.MatchKey);
    }

    [GeneratedRegex(@"\d,\d\d €")]
    private static partial Regex EuropeanMoney();

    private async Task<(string FileName, string Html)> RunAsync(string workflowKey)
    {
        var printer = new CapturingPrinter();
        var id = await Kit.SubmitNewAsync(workflowKey, ExecutionTestKit.Sample);
        await Kit.RunEngineAsync(id, printer, _store, _jobs);
        var execution = await Kit.GetExecutionAsync(id);
        Assert.True(execution.GetProperty("status").GetString() == "Succeeded", execution.GetRawText());
        return (execution.GetProperty("documents")[0].GetProperty("fileName").GetString()!, printer.Html);
    }

    private static JsonNode Definition(Guid templateId) => JsonNode.Parse($$"""
        { "nodes": [
            { "id": "trigger", "type": "api-trigger", "title": "API trigger", "position": { "x": 0, "y": 80 }, "config": { "path": "/hooks/invoices", "auth": "hmac-sha256" } },
            { "id": "pdf", "type": "generate-pdf", "title": "Generate invoice PDF", "position": { "x": 260, "y": 80 },
              "config": { "templateId": "{{templateId}}", "templateVersion": "latest-published", "fileName": "{{"{{"}}invoice.number{{"}}"}} {{"{{"}}invoice.date|date{{"}}"}}.pdf" } },
            { "id": "archive", "type": "archive", "title": "Archive", "position": { "x": 520, "y": 80 },
              "config": { "folderPattern": "invoices", "retention": "7y", "metadata": [] } } ],
          "edges": [ { "id": "e1", "source": "trigger", "sourcePort": "out", "target": "pdf", "targetPort": "in" },
                     { "id": "e2", "source": "pdf", "sourcePort": "success", "target": "archive", "targetPort": "in" } ] }
        """)!;

    private sealed class CapturingPrinter : IPdfPrinter
    {
        public string Html { get; private set; } = "";

        public Task<PdfOutput> PrintAsync(PrintDocument document, CancellationToken cancellationToken)
        {
            Html = document.BodyHtml;
            return Task.FromResult(new PdfOutput("%PDF-1.7\n%%EOF\n"u8.ToArray(), 0, 1));
        }
    }
}
