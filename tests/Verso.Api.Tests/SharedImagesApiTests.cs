using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Executions;
using Verso.Rendering;

namespace Verso.Api.Tests;

/// <summary>
/// Shared images (ADR 0050): administrators keep them, templates name them by key, publishing freezes their picture, and republishing
/// brings a new picture to the templates that use it.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class SharedImagesApiTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private const string Route = "/api/v1/shared-images";

    // Two different real 1×1 PNGs.
    private const string Red = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";
    private const string Clear = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=";

    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    /// <summary>Keys are shared by every test of the collection, so each test makes its own.</summary>
    private static string NewKey() => "logo-" + Guid.NewGuid().ToString("N")[..10];

    private async Task<JsonElement> CreateAsync(string key, string dataUri = Red, HttpStatusCode expected = HttpStatusCode.Created)
    {
        using var response = await _client.PostAsJsonAsync(new Uri(Route, UriKind.Relative), new { key, name = "Company logo", dataUri });
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, text);
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    private async Task<JsonElement> ReplaceAsync(string key, string dataUri)
    {
        using var response = await _client.PutAsJsonAsync(new Uri($"{Route}/{key}", UriKind.Relative), new { name = "Company logo", dataUri });
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    private async Task<JsonElement> SummaryAsync(string key) =>
        (await _client.GetFromJsonAsync<JsonElement>(Route)).EnumerateArray().Single(i => i.GetProperty("key").GetString() == key);

    [Fact]
    public async Task Create_ThenEveryRoleReadsIt_WithItsPicture()
    {
        var key = NewKey();
        var created = await CreateAsync(key);
        Assert.Equal(1, created.GetProperty("revision").GetInt32());
        Assert.Equal("image/png", created.GetProperty("contentType").GetString());

        using var viewer = fixture.Factory.CreateClientAs("dev.viewer");
        var read = await viewer.GetFromJsonAsync<JsonElement>($"{Route}/{key}");
        Assert.Equal(Red, read.GetProperty("dataUri").GetString());
        var list = await viewer.GetFromJsonAsync<JsonElement>(Route);
        Assert.Contains(list.EnumerateArray(), i => i.GetProperty("key").GetString() == key && !i.TryGetProperty("dataUri", out _));
    }

    [Theory]
    [InlineData("dev.template-author")]
    [InlineData("dev.operator")]
    public async Task Changes_ByNonAdministrator_Return403(string user)
    {
        var key = NewKey();
        await CreateAsync(key);
        using var other = fixture.Factory.CreateClientAs(user);

        using var create = await other.PostAsJsonAsync(new Uri(Route, UriKind.Relative), new { key = NewKey(), name = "x", dataUri = Red });
        using var replace = await other.PutAsJsonAsync(new Uri($"{Route}/{key}", UriKind.Relative), new { name = "x", dataUri = Clear });
        using var republish = await other.PostAsync(new Uri($"{Route}/{key}/republish", UriKind.Relative), null);

        Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, replace.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, republish.StatusCode);
    }

    [Theory]
    [InlineData("data:image/png;base64,R0lGODlhAQABAAAAACw=", "dataUri")] // GIF bytes labelled PNG
    [InlineData("https://example.com/logo.png", "dataUri")]
    [InlineData("data:image/svg+xml;base64,PHN2Zz48L3N2Zz4=", "dataUri")]
    public async Task Create_RefusesAnythingButARealPngOrJpeg(string dataUri, string field)
    {
        var problem = await CreateAsync(NewKey(), dataUri, HttpStatusCode.BadRequest);

        Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _), problem.GetRawText());
    }

    [Fact]
    public async Task Create_BadOrTakenKey_IsRefused()
    {
        var key = NewKey();
        await CreateAsync(key);

        var bad = await CreateAsync("Company Logo", Red, HttpStatusCode.BadRequest);
        var taken = await CreateAsync(key, Red, HttpStatusCode.Conflict);

        Assert.True(bad.GetProperty("errors").TryGetProperty("key", out _), bad.GetRawText());
        Assert.Equal("shared_image.key_taken", taken.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Replace_SamePictureAgain_IsNotANewRevision_AndChangesAreAudited()
    {
        var key = NewKey();
        await CreateAsync(key);

        var same = await ReplaceAsync(key, Red);
        var replaced = await ReplaceAsync(key, Clear);

        Assert.Equal(1, same.GetProperty("revision").GetInt32());
        Assert.Equal(2, replaced.GetProperty("revision").GetInt32());
        var audit = await _client.GetStringAsync($"/api/v1/audit?entityType=SharedImage&entityId={key}");
        Assert.Contains("SharedImageCreated", audit, StringComparison.Ordinal);
        Assert.Contains("SharedImageReplaced", audit, StringComparison.Ordinal);
        Assert.DoesNotContain("iVBORw0KGgo", audit, StringComparison.Ordinal); // sizes and hashes, never the picture
    }

    [Fact]
    public async Task Publish_ATemplateNamingAnUnknownSharedImage_Returns409()
    {
        var (templateId, etag) = await SaveTemplateDraftAsync(NewKey());

        using var publish = await SendAsync(HttpMethod.Post, $"/api/v1/templates/{templateId}/draft/publish", etag);

        var problem = await ExecutionTestKit.ReadAsync(publish);
        Assert.Equal(HttpStatusCode.Conflict, publish.StatusCode);
        Assert.Equal("template.shared_image_unknown", problem.GetProperty("code").GetString());
    }

    [Fact]
    public async Task DraftPreview_ShowsTheCurrentPicture()
    {
        var key = NewKey();
        await CreateAsync(key);
        var (templateId, _) = await SaveTemplateDraftAsync(key);
        await ReplaceAsync(key, Clear);

        using var preview = await _client.PostAsJsonAsync(new Uri($"/api/v1/templates/{templateId}/draft/preview/html", UriKind.Relative), new { });
        var body = await ExecutionTestKit.ReadAsync(preview);

        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.Contains(Clear, body.GetProperty("html").GetString(), StringComparison.Ordinal);
        Assert.Equal(0, body.GetProperty("issues").GetArrayLength());
    }

    [Fact]
    public async Task PublishedVersions_KeepTheirPicture_UntilRepublished_WhichLeavesDraftsAlone()
    {
        var key = NewKey();
        await CreateAsync(key);
        var templateId = await PublishTemplateAsync(key);
        var workflow = await Kit.PublishDefinitionAsync(Definition(templateId));
        Assert.Contains(Red, await RunAsync(workflow), StringComparison.Ordinal);

        // A new picture: the published version keeps the old one, and the list says one template is on an older picture.
        await ReplaceAsync(key, Clear);
        Assert.Contains(Red, await RunAsync(workflow), StringComparison.Ordinal);
        var summary = await SummaryAsync(key);
        Assert.Equal((1, 1), (summary.GetProperty("templates").GetInt32(), summary.GetProperty("outdated").GetInt32()));

        // Someone is editing the template meanwhile.
        using var startDraft = await SendAsync(HttpMethod.Post, $"/api/v1/templates/{templateId}/draft", null);
        Assert.Equal(HttpStatusCode.Created, startDraft.StatusCode);

        using var republish = await _client.PostAsync(new Uri($"{Route}/{key}/republish", UriKind.Relative), null);
        var result = await ExecutionTestKit.ReadAsync(republish);
        Assert.Equal(HttpStatusCode.OK, republish.StatusCode);
        var done = Assert.Single(result.GetProperty("templates").EnumerateArray());
        Assert.Equal(2, done.GetProperty("versionNumber").GetInt32());

        // The workflow uses the latest published version, so its next run has the new picture; the draft is still there.
        var html = await RunAsync(workflow);
        Assert.Contains(Clear, html, StringComparison.Ordinal);
        Assert.DoesNotContain(Red, html, StringComparison.Ordinal);
        var versions = await Kit.WithDbAsync(db => db.TemplateVersions.Where(v => v.TemplateId == templateId).OrderBy(v => v.VersionNumber).ToListAsync());
        Assert.Equal(3, versions.Count);
        Assert.Contains(versions, v => v.Status == Domain.Templates.TemplateVersionStatus.Draft);
        Assert.Equal(versions.Single(v => v.VersionNumber == 1).ContentHash, versions.Single(v => v.VersionNumber == 2).ContentHash);
        Assert.Equal(versions.Single(v => v.VersionNumber == 1).Formats, versions.Single(v => v.VersionNumber == 2).Formats);

        // Nothing left to republish.
        summary = await SummaryAsync(key);
        Assert.Equal(0, summary.GetProperty("outdated").GetInt32());
        using var again = await _client.PostAsync(new Uri($"{Route}/{key}/republish", UriKind.Relative), null);
        Assert.Equal(0, (await ExecutionTestKit.ReadAsync(again)).GetProperty("templates").GetArrayLength());

        // The frozen picture of version 1 can still be read, for the designer's read-only view.
        var v1 = await _client.GetFromJsonAsync<JsonElement>($"/api/v1/templates/{templateId}/versions/{versions.Single(v => v.VersionNumber == 1).Id}");
        var revision = v1.GetProperty("images").GetProperty(key).GetGuid();
        var frozen = await _client.GetFromJsonAsync<JsonElement>($"{Route}/{key}?revision={revision}");
        Assert.Equal(Red, frozen.GetProperty("dataUri").GetString());
    }

    [Fact]
    public async Task Import_OfATemplateNamingASharedImageMissingHere_KeepsItAsADraft_AndFreezesOtherwise()
    {
        var present = NewKey();
        await CreateAsync(present);
        var missing = NewKey();
        JsonObject Template(string templateKey, string imageKey) => new()
        {
            ["key"] = templateKey, ["name"] = "Imported letter", ["documentType"] = "Invoice", ["published"] = true,
            ["pageSettings"] = new JsonObject { ["size"] = "A4", ["orientation"] = "portrait", ["marginsMm"] = new JsonObject { ["top"] = 18, ["right"] = 16, ["bottom"] = 18, ["left"] = 16 } },
            ["layout"] = JsonNode.Parse($$"""{ "layoutSchemaVersion": 1, "body": { "blocks": [ { "id": "logo", "type": "image", "props": { "shared": "{{imageKey}}" } } ] } }"""),
            ["dataSchema"] = new JsonObject { ["type"] = "object" },
            ["sampleData"] = new JsonObject(),
        };
        var withMissing = "M" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        var withPresent = "P" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        var package = new JsonObject
        {
            ["product"] = "Verso configuration package", ["schemaVersion"] = 1,
            ["templates"] = new JsonArray(Template(withMissing, missing), Template(withPresent, present)), ["workflows"] = new JsonArray(),
        };

        using var response = await _client.PostAsJsonAsync(new Uri("/api/v1/configuration/import", UriKind.Relative), new { package });
        var result = await ExecutionTestKit.ReadAsync(response);

        Assert.True(response.StatusCode == HttpStatusCode.OK, result.GetRawText());
        var items = result.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("key").GetString()!, i => i.GetProperty("message").GetString()!);
        Assert.Contains($"'{missing}'", items[withMissing], StringComparison.Ordinal);
        Assert.Equal("Published as version 1.", items[withPresent]);
        var versions = await Kit.WithDbAsync(db => db.Templates.Where(t => t.Key == withMissing || t.Key == withPresent)
            .Join(db.TemplateVersions, t => t.Id, v => v.TemplateId, (t, v) => new { t.Key, v.Status, v.Images }).ToListAsync());
        Assert.Equal(Domain.Templates.TemplateVersionStatus.Draft, versions.Single(v => v.Key == withMissing).Status);
        Assert.Contains(present, versions.Single(v => v.Key == withPresent).Images, StringComparison.Ordinal);
    }

    // ----- helpers -----

    private async Task<(Guid TemplateId, string ETag)> SaveTemplateDraftAsync(string imageKey)
    {
        var key = "S" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        using var create = await _client.PostAsJsonAsync(new Uri("/api/v1/templates", UriKind.Relative), new { key, name = "Letter with logo" });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var id = (await ExecutionTestKit.ReadAsync(create)).GetProperty("id").GetGuid();
        using var draft = await _client.GetAsync(new Uri($"/api/v1/templates/{id}/draft", UriKind.Relative));
        var body = new JsonObject
        {
            ["pageSettings"] = new JsonObject { ["size"] = "A4", ["orientation"] = "portrait", ["marginsMm"] = new JsonObject { ["top"] = 18, ["right"] = 16, ["bottom"] = 18, ["left"] = 16 } },
            ["layout"] = JsonNode.Parse($$"""
                { "layoutSchemaVersion": 1, "body": { "blocks": [
                    { "id": "logo", "type": "image", "props": { "shared": "{{imageKey}}", "alt": "Logo" } },
                    { "id": "number", "type": "field", "props": { "binding": "invoice.number" } } ] } }
                """),
            ["dataSchema"] = new JsonObject { ["type"] = "object" },
            ["sampleData"] = ExecutionTestKit.Sample,
        };
        using var save = await SendAsync(HttpMethod.Put, $"/api/v1/templates/{id}/draft", draft.Headers.ETag!.ToString(), body);
        Assert.True(save.StatusCode == HttpStatusCode.OK, await save.Content.ReadAsStringAsync());
        return (id, save.Headers.ETag!.ToString());
    }

    private async Task<Guid> PublishTemplateAsync(string imageKey)
    {
        var (id, etag) = await SaveTemplateDraftAsync(imageKey);
        using var publish = await SendAsync(HttpMethod.Post, $"/api/v1/templates/{id}/draft/publish", etag);
        Assert.True(publish.StatusCode == HttpStatusCode.OK, await publish.Content.ReadAsStringAsync());
        return id;
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string uri, string? etag, JsonNode? body = null)
    {
        var request = new HttpRequestMessage(method, new Uri(uri, UriKind.Relative)) { Content = body is null ? null : JsonContent.Create(body) };
        if (etag is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        }

        return _client.SendAsync(request);
    }

    private async Task<string> RunAsync(string workflowKey)
    {
        var printer = new CapturingPrinter();
        var id = await Kit.SubmitNewAsync(workflowKey, ExecutionTestKit.Sample);
        await Kit.RunEngineAsync(id, printer, _store, _jobs);
        var execution = await Kit.GetExecutionAsync(id);
        Assert.True(execution.GetProperty("status").GetString() == "Succeeded", execution.GetRawText());
        return printer.Html;
    }

    private static JsonNode Definition(Guid templateId) => JsonNode.Parse($$"""
        { "nodes": [
            { "id": "trigger", "type": "api-trigger", "title": "API trigger", "position": { "x": 0, "y": 80 }, "config": { "path": "/hooks/invoices", "auth": "hmac-sha256" } },
            { "id": "pdf", "type": "generate-pdf", "title": "Generate letter PDF", "position": { "x": 260, "y": 80 },
              "config": { "templateId": "{{templateId}}", "templateVersion": "latest-published", "fileName": "letter.pdf" } },
            { "id": "archive", "type": "archive", "title": "Archive", "position": { "x": 520, "y": 80 },
              "config": { "folderPattern": "letters", "retention": "7y", "metadata": [] } } ],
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
