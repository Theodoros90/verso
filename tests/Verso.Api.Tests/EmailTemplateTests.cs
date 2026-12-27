using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Executions;

namespace Verso.Api.Tests;

/// <summary>Email templates (ADR 0079) through the real API and database: kept as a template, used by Generate HTML email, sent with inline pictures.</summary>
[Collection(ApiTestGroup.Name)]
public sealed class EmailTemplateTests(MigratedDatabaseFixture fixture) : IDisposable
{
    // Two different real 1×1 PNGs.
    private const string Red = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";
    private const string Clear = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=";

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

    // ----- Helpers -----

    private static JsonObject Email(string text = "Dear {{customer.name}}, version one.", string subject = "Your invoice {{invoice.number}}", params JsonObject[] more) => new()
    {
        ["emailSchemaVersion"] = 1, ["subject"] = subject, ["theme"] = new JsonObject { ["darkMode"] = false },
        ["blocks"] = new JsonArray([new JsonObject { ["id"] = "message", ["type"] = "text", ["props"] = new JsonObject { ["text"] = text } }, .. more]),
    };

    private static JsonObject Logo(string key, string id = "logo") => new()
    {
        ["id"] = id, ["type"] = "image", ["props"] = new JsonObject { ["shared"] = key, ["alt"] = "Example Bank", ["widthPx"] = 120 },
    };

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string uri, string? etag = null, JsonNode? body = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(uri, UriKind.Relative)) { Content = body is null ? null : JsonContent.Create(body) };
        if (etag is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        }

        return await _client.SendAsync(request);
    }

    private async Task<(Guid Id, string Key)> CreateAsync(string? kind = "email")
    {
        var key = "E" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        using var create = await _client.PostAsJsonAsync(new Uri("/api/v1/templates", UriKind.Relative), new { key, name = "Invoice message", kind });
        Assert.True(create.StatusCode == HttpStatusCode.Created, await create.Content.ReadAsStringAsync());
        return ((await ExecutionTestKit.ReadAsync(create)).GetProperty("id").GetGuid(), key);
    }

    private async Task<HttpResponseMessage> SaveAsync(Guid id, JsonObject layout, string? etag = null)
    {
        if (etag is null)
        {
            using var draft = await _client.GetAsync(new Uri($"/api/v1/templates/{id}/draft", UriKind.Relative));
            etag = draft.Headers.ETag!.ToString();
        }

        return await SendAsync(HttpMethod.Put, $"/api/v1/templates/{id}/draft", etag, new JsonObject
        {
            ["layout"] = layout.DeepClone(), ["dataSchema"] = new JsonObject { ["type"] = "object" }, ["sampleData"] = ExecutionTestKit.Sample,
        });
    }

    /// <summary>Saves the layout as the draft (starting one when the template has none) and publishes it.</summary>
    private async Task PublishAsync(Guid id, JsonObject layout, bool newDraft = false)
    {
        string? etag = null;
        if (newDraft)
        {
            using var start = await SendAsync(HttpMethod.Post, $"/api/v1/templates/{id}/draft");
            Assert.True(start.StatusCode == HttpStatusCode.Created, await start.Content.ReadAsStringAsync());
            etag = start.Headers.ETag!.ToString();
        }

        using var save = await SaveAsync(id, layout, etag);
        Assert.True(save.StatusCode == HttpStatusCode.OK, await save.Content.ReadAsStringAsync());
        using var publish = await SendAsync(HttpMethod.Post, $"/api/v1/templates/{id}/draft/publish", save.Headers.ETag!.ToString());
        Assert.True(publish.StatusCode == HttpStatusCode.OK, await publish.Content.ReadAsStringAsync());
    }

    private async Task<Guid> NewPublishedAsync(JsonObject layout)
    {
        var (id, _) = await CreateAsync();
        await PublishAsync(id, layout);
        return id;
    }

    private async Task<string> NewSharedImageAsync(string dataUri = Red)
    {
        var key = "logo-" + Guid.NewGuid().ToString("N")[..10];
        using var response = await _client.PostAsJsonAsync(new Uri("/api/v1/shared-images", UriKind.Relative), new { key, name = "Logo", dataUri });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return key;
    }

    private static JsonObject Node(string id, string type, JsonNode config) => new()
    {
        ["id"] = id, ["type"] = type, ["title"] = id, ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = config,
    };

    private static JsonObject Html(Guid template, string version = "latest-published") => Node("html", "generate-email", new JsonObject
    {
        ["source"] = "template", ["templateId"] = template.ToString(), ["templateVersion"] = version, ["fileName"] = "{{invoice.number}}.html",
    });

    private static JsonObject Pdf(Guid template) => Node("pdf", "generate-pdf",
        new JsonObject { ["templateId"] = template.ToString(), ["templateVersion"] = "latest-published", ["fileName"] = "{{invoice.number}}.pdf" });

    private static JsonObject Protect() => Node("protect", "protect-pdf", new JsonObject
    {
        ["password"] = "generated", ["length"] = 12, ["resultName"] = "protection", ["allowPrint"] = true, ["allowCopy"] = false, ["fileName"] = "",
    });

    private static JsonObject Send(string attach = "document") => Node("send", "send-email", new JsonObject
    {
        ["to"] = "{{customer.email}}", ["subjectFrom"] = "html-email", ["body"] = "Plain text.", ["attach"] = attach,
    });

    private static JsonObject Chain(params JsonObject[] steps)
    {
        steps = [Node("trigger", "api-trigger", new JsonObject { ["path"] = "/hooks/invoices", ["auth"] = "hmac-sha256" }), .. steps,
            Node("archive", "archive", new JsonObject { ["folderPattern"] = "invoices", ["retention"] = "7y", ["metadata"] = new JsonArray() })];
        static string Main(string type) => Verso.Application.Workflows.NodeCatalog.Find(type)!.Outputs[0].Id;
        return new JsonObject
        {
            ["nodes"] = new JsonArray([.. steps]),
            ["edges"] = new JsonArray([.. steps.Zip(steps.Skip(1), (a, b) => (JsonNode)new JsonObject
            {
                ["id"] = $"{a["id"]}-{b["id"]}", ["source"] = (string)a["id"]!, ["sourcePort"] = Main((string)a["type"]!), ["target"] = (string)b["id"]!, ["targetPort"] = "in",
            })]),
        };
    }

    private async Task<JsonElement> RunAsync(string workflow, JsonNode? data = null)
    {
        var id = await Kit.SubmitNewAsync(workflow, data ?? ExecutionTestKit.Sample);
        await Kit.RunEngineAsync(id, _printer, _store, _jobs, email: _email);
        return await Kit.GetExecutionAsync(id);
    }

    private static void AssertSucceeded(JsonElement done) => Assert.True(done.GetProperty("status").GetString() == "Succeeded", done.GetRawText());

    // ----- Templates -----

    [Fact]
    public async Task AnEmailTemplate_StartsWithAnExample_AndIsListedByItsKind()
    {
        var (email, _) = await CreateAsync();
        var (document, _) = await CreateAsync(kind: null);

        var draft = await _client.GetFromJsonAsync<JsonElement>($"/api/v1/templates/{email}/draft");
        Assert.Equal(1, draft.GetProperty("layout").GetProperty("emailSchemaVersion").GetInt32());
        Assert.NotEqual(0, draft.GetProperty("layout").GetProperty("blocks").GetArrayLength());
        Assert.Equal("email", (await _client.GetFromJsonAsync<JsonElement>($"/api/v1/templates/{email}")).GetProperty("kind").GetString());
        Assert.Equal("document", (await _client.GetFromJsonAsync<JsonElement>($"/api/v1/templates/{document}")).GetProperty("kind").GetString());

        async Task<List<Guid>> List(string kind) => [.. (await _client.GetFromJsonAsync<JsonElement>($"/api/v1/templates?kind={kind}&pageSize=100")).GetProperty("items").EnumerateArray().Select(t => t.GetProperty("id").GetGuid())];
        var emails = await List("email");
        Assert.Contains(email, emails);
        Assert.DoesNotContain(document, emails);
        Assert.DoesNotContain(email, await List("document"));

        var audit = await Kit.WithDbAsync(db => db.AuditEntries.Where(a => a.Action == "TemplateCreated" && a.EntityId == email.ToString()).Select(a => a.Details).SingleAsync());
        Assert.Contains("email", audit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnknownKind_AndTheOtherKindsLayout_AreRefused()
    {
        using var unknown = await _client.PostAsJsonAsync(new Uri("/api/v1/templates", UriKind.Relative), new { key = "EX-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(), name = "X", kind = "letter" });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        using var list = await _client.GetAsync(new Uri("/api/v1/templates?kind=letter", UriKind.Relative));
        Assert.Equal(HttpStatusCode.BadRequest, list.StatusCode);

        var (email, _) = await CreateAsync();
        using var page = await SaveAsync(email, new JsonObject { ["layoutSchemaVersion"] = 1 });
        Assert.Equal(HttpStatusCode.BadRequest, page.StatusCode);
        var bad = Email(more: new JsonObject { ["id"] = "b", ["type"] = "button", ["props"] = new JsonObject { ["label"] = "Pay", ["link"] = "https://{{customer.name}}/pay" } });
        using var link = await SaveAsync(email, bad);
        Assert.Equal(HttpStatusCode.BadRequest, link.StatusCode);
        Assert.Contains("props.link", await link.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThePreview_IsHtmlOnly()
    {
        var (id, _) = await CreateAsync();
        using (await SaveAsync(id, Email()))
        using (var html = await SendAsync(HttpMethod.Post, $"/api/v1/templates/{id}/draft/preview/html", body: new JsonObject()))
        {
            Assert.Equal(HttpStatusCode.OK, html.StatusCode);
            Assert.Contains("version one", (await ExecutionTestKit.ReadAsync(html)).GetProperty("html").GetString(), StringComparison.Ordinal);
        }

        using var pdf = await SendAsync(HttpMethod.Post, $"/api/v1/templates/{id}/draft/preview/pdf", body: new JsonObject());
        Assert.Equal(HttpStatusCode.Conflict, pdf.StatusCode);
        Assert.Contains("template.no_pdf_preview", await pdf.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExportAndImport_CarryTheKind_AndAPackageWithoutItHoldsDocuments()
    {
        var id = await NewPublishedAsync(Email());
        using var export = await _client.PostAsJsonAsync(new Uri("/api/v1/configuration/export", UriKind.Relative), new { templateIds = new[] { id }, workflowIds = Array.Empty<Guid>(), environment = "Test" });
        Assert.True(export.IsSuccessStatusCode, await export.Content.ReadAsStringAsync());
        var package = JsonNode.Parse(await export.Content.ReadAsStringAsync())!;
        var template = package["templates"]![0]!;
        Assert.Equal("email", (string?)template["kind"]);

        async Task<string> Import(string key)
        {
            template["key"] = key;
            using var response = await _client.PostAsJsonAsync(new Uri("/api/v1/configuration/import", UriKind.Relative), new { package });
            return $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}";
        }

        var newKey = "I" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        Assert.StartsWith("200", await Import(newKey), StringComparison.Ordinal);
        Assert.Equal("Email", await Kit.WithDbAsync(async db => (await db.Templates.Where(t => t.Key == newKey).Select(t => t.Kind).SingleAsync()).ToString()));

        // The same email layout in a package that says nothing about its kind is a document's, and not a valid one.
        template.AsObject().Remove("kind");
        var refused = "J" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        Assert.StartsWith("400", await Import(refused), StringComparison.Ordinal);
        Assert.False(await Kit.WithDbAsync(db => db.Templates.AnyAsync(t => t.Key == refused)));
    }

    // ----- Runs -----

    [Fact]
    public async Task TheMessage_ComesFromTheTemplate_WithItsSubjectAndInlinePictures_AndThePdfAttached()
    {
        var key = await NewSharedImageAsync();
        var email = await NewPublishedAsync(Email(more: [Logo(key), Logo(key, "logo-2")]));
        var invoice = await Kit.PublishInvoiceTemplateAsync();

        var done = await RunAsync(await Kit.PublishDefinitionAsync(Chain(Html(email), Pdf(invoice), Send("html-and-document"))));

        AssertSucceeded(done);
        var mail = Assert.Single(_email.Sent);
        Assert.Equal("Your invoice INV-2026-003901", mail.Subject);
        Assert.Contains("version one", mail.Html, StringComparison.Ordinal);
        Assert.Equal("INV-2026-003901.pdf", Assert.Single(mail.Attachments).FileName);
        var picture = Assert.Single(mail.Pictures!); // used twice, sent once
        Assert.Equal(Convert.FromBase64String(Red[(Red.IndexOf(',') + 1)..]), picture.Content);
        Assert.DoesNotContain("data:image", mail.Html, StringComparison.Ordinal);
        Assert.Equal(3, mail.Html!.Split("cid:" + picture.ContentId).Length);

        // The stored file keeps its pictures, and the run's history has neither the subject nor the text.
        var stored = await File.ReadAllTextAsync(Assert.Single(_store.Files(""), f => f.EndsWith(".html", StringComparison.Ordinal)));
        Assert.Contains(Red, stored, StringComparison.Ordinal);
        Assert.DoesNotContain("Your invoice", done.GetProperty("steps").GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANewVersion_ReachesTheNextRun_AndAPinnedStepKeepsItsOwn()
    {
        var template = await NewPublishedAsync(Email());
        var latest = await Kit.PublishDefinitionAsync(Chain(Html(template), Send()));
        var pinned = await Kit.PublishDefinitionAsync(Chain(Html(template, "1"), Send()));
        await PublishAsync(template, Email("Dear {{customer.name}}, version two."), newDraft: true);

        AssertSucceeded(await RunAsync(latest));
        AssertSucceeded(await RunAsync(pinned));

        Assert.Contains("version two", _email.Sent[0].Html, StringComparison.Ordinal);
        Assert.Contains("version one", _email.Sent[1].Html, StringComparison.Ordinal);
        Assert.Empty(_email.Sent[0].Pictures ?? []);
    }

    [Fact]
    public async Task ANewLogo_ReachesTheEmailOnlyWhenTheTemplateIsPublishedAgain()
    {
        var key = await NewSharedImageAsync();
        var template = await NewPublishedAsync(Email(more: Logo(key)));
        var workflow = await Kit.PublishDefinitionAsync(Chain(Html(template), Send()));

        using (var replace = await _client.PutAsJsonAsync(new Uri($"/api/v1/shared-images/{key}", UriKind.Relative), new { name = "Logo", dataUri = Clear }))
        {
            Assert.Equal(HttpStatusCode.OK, replace.StatusCode);
        }

        AssertSucceeded(await RunAsync(workflow));
        using (var republish = await SendAsync(HttpMethod.Post, $"/api/v1/shared-images/{key}/republish"))
        {
            Assert.Equal(HttpStatusCode.OK, republish.StatusCode);
        }

        AssertSucceeded(await RunAsync(workflow));
        Assert.Equal([Red, Clear], _email.Sent.Select(m => "data:image/png;base64," + Convert.ToBase64String(Assert.Single(m.Pictures!).Content)));
    }

    [Fact]
    public async Task DataTheTemplateNeedsAndTheRunLacks_TakesFailed_AndNothingIsSent()
    {
        var template = await NewPublishedAsync(Email("{{customer.nickname}}"));
        var done = await RunAsync(await Kit.PublishDefinitionAsync(Chain(Html(template), Send())));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Contains("binding.missing", done.GetProperty("steps").GetRawText(), StringComparison.Ordinal);
        Assert.Empty(_email.Sent);
    }

    [Fact]
    public async Task APasswordAddedToTheTemplateLater_IsCaughtWhenARunIsSubmitted()
    {
        var email = await NewPublishedAsync(Email());
        var invoice = await Kit.PublishInvoiceTemplateAsync();
        var workflow = await Kit.PublishDefinitionAsync(Chain(Pdf(invoice), Protect(), Html(email), Send("html-and-document")));
        AssertSucceeded(await RunAsync(workflow));

        await PublishAsync(email, Email("Open it with {{protection.password}}"), newDraft: true);
        using var refused = await Kit.SubmitAsync(workflow, Guid.NewGuid().ToString(), ExecutionTestKit.Sample);

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("protect.password_with_document", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Single(_email.Sent);
        Assert.Equal(1, await Kit.WithDbAsync(db => db.Executions.CountAsync(e => e.WorkflowKey == workflow))); // nothing was started
    }

    [Fact]
    public async Task ATemplateUsedByAnEmailStep_CannotBeDeleted()
    {
        var template = await NewPublishedAsync(Email());
        await Kit.PublishDefinitionAsync(Chain(Html(template), Send()));

        using var response = await SendAsync(HttpMethod.Delete, $"/api/v1/templates/{template}");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("template.delete_in_workflow", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }
}
