using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Executions;
using Verso.Rendering;
using Verso.Rendering.Binding;

namespace Verso.Api.Tests;

/// <summary>Several named format sets, one the default, and the choice of one per template and workflow (ADR 0053).</summary>
[Collection(ApiTestGroup.Name)]
public sealed class FormatSetsApiTests(MigratedDatabaseFixture fixture) : IAsyncLifetime, IDisposable
{
    private const string Route = "/api/v1/format-sets";
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    /// <summary>
    /// A new database has no set, and the first one made becomes the default. Saving the default settings makes the set "default", so a test's own set is
    /// an ordinary one whichever test runs first.
    /// </summary>
    public async Task InitializeAsync()
    {
        using var response = await _client.PutAsJsonAsync(new Uri("/api/v1/format-settings", UriKind.Relative), FormatSettingsApiTests.Defaults());
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose()
    {
        // Sets can't be deleted and are shared by every test in the collection: leave the original one as the default.
        using var restore = _client.PostAsync(new Uri($"{Route}/default/default", UriKind.Relative), null).GetAwaiter().GetResult();
        _store.Dispose();
        _client.Dispose();
    }

    private static string NewKey() => "fs-" + Guid.NewGuid().ToString("N")[..10];

    private static JsonObject Body(string key, string name = "Greek / EUR", string datePattern = "dd/MM/yyyy") => new()
    {
        ["key"] = key, ["name"] = name,
        ["datePattern"] = datePattern, ["timePattern"] = "HH:mm", ["dateTimePattern"] = datePattern + " HH:mm",
        ["decimalSeparator"] = ",", ["thousandsSeparator"] = ".", ["currencySymbol"] = "€", ["currencyPosition"] = "after", ["currencySpaced"] = true,
    };

    private async Task<JsonElement> CreateAsync(string key, string name = "Greek / EUR", string datePattern = "dd/MM/yyyy")
    {
        using var response = await _client.PostAsJsonAsync(new Uri(Route, UriKind.Relative), Body(key, name, datePattern));
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await ExecutionTestKit.ReadAsync(response);
    }

    private async Task<HttpResponseMessage> PostAsync(string path) => await _client.PostAsync(new Uri(path, UriKind.Relative), null);

    [Fact]
    public async Task List_ContainsTheDefaultSet_ForEverySignedInRole()
    {
        using var viewer = fixture.Factory.CreateClientAs("dev.viewer");
        var list = await viewer.GetFromJsonAsync<JsonElement>(Route);

        var defaults = list.EnumerateArray().Where(s => s.GetProperty("isDefault").GetBoolean()).ToList();
        var only = Assert.Single(defaults);
        Assert.Equal("default", only.GetProperty("key").GetString());
        Assert.True(only.GetProperty("isActive").GetBoolean());
    }

    [Fact]
    public async Task Create_AddsAnActiveNonDefaultSet_AndIsAudited()
    {
        var key = NewKey();
        var created = await CreateAsync(key);

        Assert.Equal(key, created.GetProperty("key").GetString());
        Assert.False(created.GetProperty("isDefault").GetBoolean());
        Assert.True(created.GetProperty("isActive").GetBoolean());
        Assert.Equal("dd/MM/yyyy", created.GetProperty("datePattern").GetString());

        var list = await _client.GetFromJsonAsync<JsonElement>(Route);
        Assert.Contains(list.EnumerateArray(), s => s.GetProperty("key").GetString() == key);
        Assert.Equal(1, await Kit.WithDbAsync(db => db.AuditEntries.CountAsync(a => a.Action == "FormatSetCreated" && a.Details!.Contains(key))));
    }

    [Fact]
    public async Task Create_Rejects_ADuplicateKey_BadValues_AndNonAdministrators()
    {
        var key = NewKey();
        await CreateAsync(key);

        using var duplicate = await _client.PostAsJsonAsync(new Uri(Route, UriKind.Relative), Body(key));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        var bad = Body("Bad Key", name: "");
        bad["datePattern"] = "yyyy-QQ";
        using var invalid = await _client.PostAsJsonAsync(new Uri(Route, UriKind.Relative), bad);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var errors = (await ExecutionTestKit.ReadAsync(invalid)).GetProperty("errors");
        Assert.True(errors.TryGetProperty("key", out _));
        Assert.True(errors.TryGetProperty("name", out _));
        Assert.True(errors.TryGetProperty("datePattern", out _));

        using var author = fixture.Factory.CreateClientAs("dev.template-author");
        using var forbidden = await author.PostAsJsonAsync(new Uri(Route, UriKind.Relative), Body(NewKey()));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task Update_ChangesTheValuesAndName_NeverTheKey_AndUnknownKeysAre404()
    {
        var key = NewKey();
        await CreateAsync(key);

        var body = Body("ignored-" + NewKey(), name: "Greek, short dates", datePattern: "dd.MM.yy");
        using var response = await _client.PutAsJsonAsync(new Uri($"{Route}/{key}", UriKind.Relative), body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var updated = await ExecutionTestKit.ReadAsync(response);
        Assert.Equal(key, updated.GetProperty("key").GetString());
        Assert.Equal("Greek, short dates", updated.GetProperty("name").GetString());
        Assert.Equal("dd.MM.yy", updated.GetProperty("datePattern").GetString());

        using var missing = await _client.PutAsJsonAsync(new Uri($"{Route}/no-such-format", UriKind.Relative), Body("x"));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Default_CanMove_ButOnlyToAnActiveSet_AndTheDefaultCannotBeDeactivated()
    {
        var key = NewKey();
        await CreateAsync(key);

        using var deactivateDefault = await PostAsync($"{Route}/default/deactivate");
        Assert.Equal(HttpStatusCode.Conflict, deactivateDefault.StatusCode);

        using var deactivate = await PostAsync($"{Route}/{key}/deactivate");
        Assert.Equal(HttpStatusCode.OK, deactivate.StatusCode);
        using var inactiveDefault = await PostAsync($"{Route}/{key}/default");
        Assert.Equal(HttpStatusCode.Conflict, inactiveDefault.StatusCode);

        using var activate = await PostAsync($"{Route}/{key}/activate");
        Assert.Equal(HttpStatusCode.OK, activate.StatusCode);
        using var makeDefault = await PostAsync($"{Route}/{key}/default");
        Assert.Equal(HttpStatusCode.OK, makeDefault.StatusCode);

        var list = await _client.GetFromJsonAsync<JsonElement>(Route);
        var defaults = list.EnumerateArray().Where(s => s.GetProperty("isDefault").GetBoolean()).Select(s => s.GetProperty("key").GetString()).ToList();
        Assert.Equal([key], defaults);
        // The old default-format endpoints follow the default set.
        var legacy = await _client.GetFromJsonAsync<JsonElement>("/api/v1/format-settings");
        Assert.Equal("dd/MM/yyyy", legacy.GetProperty("datePattern").GetString());
    }

    [Fact]
    public async Task ATemplateWithAChoice_FreezesThatSet_AndOthersFreezeTheDefault()
    {
        var key = NewKey();
        await CreateAsync(key, datePattern: "yyyy.MM.dd");
        var templateId = await Kit.PublishInvoiceTemplateAsync(); // no choice: the default set

        // Unknown and deactivated sets can't be chosen; a set can.
        Assert.Equal(HttpStatusCode.BadRequest, (await SetFormatAsync("templates", templateId, "no-such-format")).StatusCode);
        var inactive = NewKey();
        await CreateAsync(inactive);
        using (await PostAsync($"{Route}/{inactive}/deactivate")) { }
        Assert.Equal(HttpStatusCode.BadRequest, (await SetFormatAsync("templates", templateId, inactive)).StatusCode);
        using var chosen = await SetFormatAsync("templates", templateId, key);
        Assert.Equal(HttpStatusCode.OK, chosen.StatusCode);
        Assert.Equal(key, (await ExecutionTestKit.ReadAsync(chosen)).GetProperty("formatKey").GetString());

        await PublishNextVersionAsync("templates", templateId);

        var formats = await Kit.WithDbAsync(db => db.TemplateVersions.Where(v => v.TemplateId == templateId).OrderBy(v => v.VersionNumber).Select(v => v.Formats).ToListAsync());
        Assert.Equal(2, formats.Count);
        Assert.Equal("dd MMM yyyy", FormatOptions.FromJson(formats[0])!.DatePattern); // version 1 was published before the choice
        Assert.Equal("yyyy.MM.dd", FormatOptions.FromJson(formats[1])!.DatePattern);

        // Choosing the same set again changes nothing, and clearing the choice goes back to the default.
        var audits = () => Kit.WithDbAsync(db => db.AuditEntries.CountAsync(a => a.Action == "TemplateFormatChanged" && a.EntityId == templateId.ToString()));
        var before = await audits();
        using (await SetFormatAsync("templates", templateId, key)) { }
        Assert.Equal(before, await audits());
        using var cleared = await SetFormatAsync("templates", templateId, null);
        Assert.Equal(JsonValueKind.Null, (await ExecutionTestKit.ReadAsync(cleared)).GetProperty("formatKey").ValueKind);
        Assert.Equal(before + 1, await audits());
    }

    [Fact]
    public async Task AWorkflowWithAChoice_WritesItsFileNamesInThatSet()
    {
        var key = NewKey();
        await CreateAsync(key, datePattern: "yyyy.MM.dd");
        var templateId = await Kit.PublishInvoiceTemplateAsync();
        var workflowKey = await Kit.PublishDefinitionAsync(Definition(templateId));
        var workflowId = await Kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == workflowKey).Select(w => w.Id).SingleAsync());

        using var chosen = await SetFormatAsync("workflows", workflowId, key);
        Assert.Equal(HttpStatusCode.OK, chosen.StatusCode);
        await PublishNextVersionAsync("workflows", workflowId);

        var id = await Kit.SubmitNewAsync(workflowKey, ExecutionTestKit.Sample);
        await Kit.RunEngineAsync(id, new StubPrinter(), _store, _jobs);
        var fileName = await Kit.WithDbAsync(db => db.Documents.Where(d => d.ExecutionId == id).Select(d => d.FileName).SingleAsync());
        Assert.Equal("INV-2026-003901 2026.11.02.pdf", fileName);

        using var forbidden = await fixture.Factory.CreateClientAs("dev.operator").PutAsJsonAsync(new Uri($"/api/v1/workflows/{workflowId}/format", UriKind.Relative), new { formatKey = (string?)null });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    private Task<HttpResponseMessage> SetFormatAsync(string kind, Guid id, string? formatKey) =>
        _client.PutAsJsonAsync(new Uri($"/api/v1/{kind}/{id}/format", UriKind.Relative), new { formatKey });

    /// <summary>Starts a draft from the latest published version and publishes it unchanged as the next version.</summary>
    private async Task PublishNextVersionAsync(string kind, Guid id)
    {
        using var start = await _client.PostAsync(new Uri($"/api/v1/{kind}/{id}/draft", UriKind.Relative), null);
        Assert.True(start.StatusCode == HttpStatusCode.Created, await start.Content.ReadAsStringAsync());
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/api/v1/{kind}/{id}/draft/publish", UriKind.Relative));
        request.Headers.TryAddWithoutValidation("If-Match", start.Headers.ETag!.ToString());
        using var publish = await _client.SendAsync(request);
        Assert.True(publish.StatusCode == HttpStatusCode.OK, await publish.Content.ReadAsStringAsync());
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

    private sealed class StubPrinter : IPdfPrinter
    {
        public Task<PdfOutput> PrintAsync(PrintDocument document, CancellationToken cancellationToken) =>
            Task.FromResult(new PdfOutput("%PDF-1.7\n%%EOF\n"u8.ToArray(), 0, 1));
    }
}
