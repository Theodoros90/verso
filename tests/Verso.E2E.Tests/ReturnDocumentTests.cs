using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Verso.E2E.Tests;

/// <summary>
/// ADR 0086 against the running API and Worker: one request submits the data and its answer is the PDF Chromium printed. The document is not archived.
/// No browser page: the caller is another system. Synthetic data only.
/// </summary>
[Collection(E2EGroup.Name)]
public sealed class ReturnDocumentTests(E2EEnvironment env)
{
    [Fact]
    public async Task One_request_returns_the_generated_pdf()
    {
        using var admin = env.ApiClient("dev.admin");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var layout = JsonNode.Parse("""
            { "layoutSchemaVersion": 1, "header": { "heightMm": 10, "elements": [] }, "footer": { "heightMm": 10, "elements": [] },
              "body": { "blocks": [ { "id": "t1", "type": "text", "props": { "text": "Statement {{number}}" } } ] } }
            """)!;
        var template = await PublishAsync(admin, "templates", $"E2E-RET-{tag.ToUpperInvariant()}", new JsonObject
        {
            ["layout"] = layout, ["dataSchema"] = new JsonObject { ["type"] = "object" }, ["sampleData"] = new JsonObject { ["number"] = "S-1" },
        });
        await PublishAsync(admin, "workflows", $"e2e-return-{tag}", new JsonObject
        {
            ["definition"] = JsonNode.Parse($$"""
                { "nodes": [
                    { "id": "start", "type": "api-trigger", "title": "API", "position": { "x": 0, "y": 0 }, "config": { "path": "/hooks/x", "auth": "none" } },
                    { "id": "pdf", "type": "generate-pdf", "title": "PDF", "position": { "x": 260, "y": 0 },
                      "config": { "templateId": "{{template}}", "templateVersion": "latest-published", "fileName": "statement.pdf" } },
                    { "id": "return", "type": "return-document", "title": "Return", "position": { "x": 520, "y": 0 }, "config": {} } ],
                  "edges": [
                    { "id": "e1", "source": "start", "sourcePort": "out", "target": "pdf", "targetPort": "in" },
                    { "id": "e2", "source": "pdf", "sourcePort": "success", "target": "return", "targetPort": "in" } ] }
                """),
        });

        using var system = env.ApiClient("dev.operator");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/api/v1/workflows/e2e-return-{tag}/executions", UriKind.Relative))
        {
            Content = JsonContent.Create(new JsonObject { ["data"] = new JsonObject { ["number"] = "S-77" } }),
        };
        request.Headers.Add("Idempotency-Key", tag);
        request.Headers.Add("Prefer", "wait=30");
        using var response = await system.SendAsync(request);

        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, Encoding.UTF8.GetString(bytes));
        Assert.Equal("document", Assert.Single(response.Headers.GetValues("Verso-Result")));
        Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(bytes, 0, 8), StringComparison.Ordinal);
    }

    /// <summary>Creates, saves and publishes a template or a workflow; returns its id.</summary>
    private static async Task<Guid> PublishAsync(HttpClient client, string kind, string key, JsonObject changes)
    {
        using var create = await client.PostAsJsonAsync(new Uri($"/api/v1/{kind}", UriKind.Relative), new { key, name = key });
        Assert.True(create.StatusCode == HttpStatusCode.Created, await create.Content.ReadAsStringAsync());
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync());
        var id = created.RootElement.GetProperty("id").GetGuid();

        using var draft = await client.GetAsync(new Uri($"/api/v1/{kind}/{id}/draft", UriKind.Relative));
        var current = JsonNode.Parse(await draft.Content.ReadAsStringAsync())!.AsObject();
        if (current["pageSettings"] is { } page)
        {
            changes["pageSettings"] = page.DeepClone();
        }

        using var save = await SendAsync(client, HttpMethod.Put, $"/api/v1/{kind}/{id}/draft", draft.Headers.ETag!.ToString(), changes);
        Assert.True(save.StatusCode == HttpStatusCode.OK, await save.Content.ReadAsStringAsync());
        using var publish = await SendAsync(client, HttpMethod.Post, $"/api/v1/{kind}/{id}/draft/publish", save.Headers.ETag!.ToString(), null);
        Assert.True(publish.StatusCode == HttpStatusCode.OK, await publish.Content.ReadAsStringAsync());
        return id;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string uri, string etag, JsonNode? body)
    {
        using var request = new HttpRequestMessage(method, new Uri(uri, UriKind.Relative)) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        return await client.SendAsync(request);
    }
}
