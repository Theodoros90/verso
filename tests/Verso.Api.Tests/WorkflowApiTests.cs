using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Verso.Api.Tests;

/// <summary>M6 acceptance through the real API and database.</summary>
[Collection(ApiTestGroup.Name)]
public sealed class WorkflowApiTests(MigratedDatabaseFixture fixture)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _client = fixture.Factory.CreateClient();

    [Fact]
    public async Task NodeTypes_ListsTheCatalog_WithPortsSchemaAndDefaults()
    {
        using var response = await _client.GetAsync(new Uri("/api/v1/node-types", UriKind.Relative));
        var types = (await ReadAsync(response)).EnumerateArray().ToList();

        Assert.Equal(["api-trigger", "erp-connector", "file-upload", "sftp-folder", "ftps-folder", "sharepoint-folder", "azure-blob-folder", "s3-folder", "sharepoint-list", "email-inbox", "database-query", "form-submission", "scheduled-trigger", "manual-trigger", "folder-input", "parse", "map-fields", "transform", "lookup-enrich", "deduplicate", "merge-data", "query-database", "run-command", "request-form", "call-procedure", "fetch-api", "get-sharepoint-file", "get-azure-blob-file", "get-s3-file", "call-soap", "write-database", "send-sms", "if-else", "switch", "parallel-branches", "wait-branches", "wait-event", "for-each", "approval", "validate", "generate-pdf", "generate-docx", "generate-email", "generate-excel", "generate-xml", "generate-csv", "generate-text", "generate-json", "combine-pdfs", "protect-pdf", "seal-pdf", "assemble-pack", "send-email", "print-queue", "print-document", "folder-output", "append-excel", "upload-sftp", "upload-ftps", "write-metadata", "deliver-api", "request-signature", "return-document", "archive", "ai-extract", "ai-classify", "human-review", "ai-draft", "ai-prompt", "ai-check", "redact-data"], types.Select(t => t.GetProperty("type").GetString()));
        var validate = types.Single(t => t.GetProperty("type").GetString() == "validate");
        Assert.Equal("process", validate.GetProperty("category").GetString());
        Assert.Equal(["valid", "invalid"], validate.GetProperty("outputs").EnumerateArray().Select(p => p.GetProperty("id").GetString()));
        Assert.False(validate.GetProperty("outputs")[1].GetProperty("required").GetBoolean());
        Assert.Equal("object", validate.GetProperty("configSchema").GetProperty("type").GetString());
        Assert.Equal("latest-published", types.Single(t => t.GetProperty("type").GetString() == "generate-pdf").GetProperty("defaults").GetProperty("templateVersion").GetString());
    }

    [Fact]
    public async Task Create_StartsWithATriggerOnlyDraft_AndValidatesTheKey()
    {
        var key = NewKey();
        using var created = await _client.PostAsJsonAsync(new Uri("/api/v1/workflows", UriKind.Relative), new { key, name = "Invoice standard" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await ReadAsync(created)).GetProperty("id").GetGuid();

        var draft = await GetDraftAsync(id);
        var nodes = draft.Body.GetProperty("definition").GetProperty("nodes").EnumerateArray().ToList();
        Assert.Equal("api-trigger", Assert.Single(nodes).GetProperty("type").GetString());

        using var duplicate = await _client.PostAsJsonAsync(new Uri("/api/v1/workflows", UriKind.Relative), new { key, name = "Again" });
        Assert.Equal("workflow.key_taken", (await ReadAsync(duplicate)).GetProperty("code").GetString());

        using var badKey = await _client.PostAsJsonAsync(new Uri("/api/v1/workflows", UriKind.Relative), new { key = "Invoice Standard", name = "x" });
        Assert.Equal(HttpStatusCode.BadRequest, badKey.StatusCode);
        Assert.True((await ReadAsync(badKey)).GetProperty("errors").TryGetProperty("key", out _));
    }

    [Fact]
    public async Task AcceptanceScenario_InvoiceStandard_DraftTemplateRejected_ThenPublished_AndRoundTripsExactly()
    {
        var (templateId, templateEtag) = await CreateInvoiceTemplateAsync();
        var id = await CreateWorkflowAsync();
        var definition = InvoiceStandard(templateId);

        // Save: graph problems don't block saving a draft.
        var save = await PutDraftAsync(id, (await GetDraftAsync(id)).ETag, definition);
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);

        // Reload: positions and settings come back exactly as saved.
        var reloaded = await GetDraftAsync(id);
        Assert.True(JsonNode.DeepEquals(definition, JsonNode.Parse(reloaded.Body.GetProperty("definition").GetRawText())));

        // The template has only a draft: publishing the workflow is rejected, with the issue on the PDF node.
        using (var rejected = await PublishAsync(id, reloaded.ETag))
        {
            var problem = await ReadAsync(rejected);
            Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
            Assert.Equal("workflow.invalid", problem.GetProperty("code").GetString());
            Assert.Contains(problem.GetProperty("issues").EnumerateArray(), i =>
                i.GetProperty("code").GetString() == "template.not_published" && i.GetProperty("nodeId").GetString() == "pdf");
        }

        // Publish the template, then the workflow publishes as version 1.
        using (var publishTemplate = await SendWithIfMatchAsync(HttpMethod.Post, $"/api/v1/templates/{templateId}/draft/publish", templateEtag))
        {
            Assert.Equal(HttpStatusCode.OK, publishTemplate.StatusCode);
        }

        using var published = await PublishAsync(id, reloaded.ETag);
        var version = await ReadAsync(published);
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        Assert.Equal(1, version.GetProperty("versionNumber").GetInt32());
        Assert.Equal("Published", version.GetProperty("status").GetString());
        Assert.Equal(64, version.GetProperty("contentHash").GetString()!.Length);

        // Published versions are frozen: no draft until a new one is started.
        using (var noDraft = await _client.GetAsync(new Uri($"/api/v1/workflows/{id}/draft", UriKind.Relative)))
        {
            Assert.Equal("workflow.no_draft", (await ReadAsync(noDraft)).GetProperty("code").GetString());
        }

        using var started = await _client.PostAsync(new Uri($"/api/v1/workflows/{id}/draft", UriKind.Relative), null);
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        Assert.True(JsonNode.DeepEquals(definition, JsonNode.Parse((await ReadAsync(started)).GetProperty("definition").GetRawText())));

        // History and audit
        using var versions = await _client.GetAsync(new Uri($"/api/v1/workflows/{id}/versions", UriKind.Relative));
        Assert.Equal(["Draft", "Published"], (await ReadAsync(versions)).EnumerateArray().Select(v => v.GetProperty("status").GetString()));
        using var audit = await _client.GetAsync(new Uri($"/api/v1/audit?entityType=Workflow&entityId={id}", UriKind.Relative));
        Assert.Equal(["WorkflowCreated", "WorkflowDraftSaved", "WorkflowPublished", "WorkflowDraftCreated"],
            (await ReadAsync(audit)).GetProperty("items").EnumerateArray().Select(a => a.GetProperty("action").GetString()));
    }

    [Fact]
    public async Task Publish_AuditsTheSqlAndConnectionOfAQueryDatabaseStep_NeverAParameterValue()
    {
        const string Sql = "SELECT name FROM customers WHERE id = @id";
        var id = await CreateWorkflowAsync();
        var definition = JsonNode.Parse($$"""
            { "nodes": [
                { "id": "trigger", "type": "api-trigger", "title": "API trigger", "position": { "x": 0, "y": 80 }, "config": { "path": "/hooks/x", "auth": "none" } },
                { "id": "q", "type": "query-database", "title": "Look up customer", "position": { "x": 260, "y": 80 },
                  "config": { "connection": "core-banking", "sql": "{{Sql}}", "parameters": "id = customer.id", "resultName": "db", "maxRows": 1, "timeoutSeconds": 15 } },
                { "id": "archive", "type": "archive", "title": "Archive", "position": { "x": 520, "y": 80 }, "config": { "folderPattern": "x", "retention": "7y", "metadata": [] } } ],
              "edges": [
                { "id": "e1", "source": "trigger", "sourcePort": "out", "target": "q", "targetPort": "in" },
                { "id": "e2", "source": "q", "sourcePort": "found", "target": "archive", "targetPort": "in" } ] }
            """)!;
        var draft = await GetDraftAsync(id);
        using (var save = await PutDraftAsync(id, draft.ETag, definition))
        {
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        }

        using var published = await PublishAsync(id, (await GetDraftAsync(id)).ETag);
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Verso.Application.IVersoDbContext>();
        var entry = Assert.Single(await db.AuditEntries.AsNoTracking().Where(a => a.EntityId == id.ToString() && a.Action == "WorkflowPublished").ToListAsync());
        using var details = JsonDocument.Parse(entry.Details!);
        var query = Assert.Single(details.RootElement.GetProperty("databaseQueries").EnumerateArray());
        Assert.Equal("q", query.GetProperty("nodeId").GetString());
        Assert.Equal("core-banking", query.GetProperty("connection").GetString());
        Assert.Equal(Sql, query.GetProperty("sql").GetString());
        Assert.DoesNotContain("customer.id", entry.Details, StringComparison.Ordinal); // the data paths are not needed in the audit either
    }

    [Fact]
    public async Task Publish_AuditsTheScriptOfEachJavaScriptRule()
    {
        // ADR 0048: every script a published version runs is in the publish audit, with its step, rule number and target; the other rules are not.
        const string Script = "return data.amount > 1000 ? 'High' : 'Low';";
        var id = await CreateWorkflowAsync();
        var definition = JsonNode.Parse($$"""
            { "nodes": [
                { "id": "trigger", "type": "api-trigger", "title": "API trigger", "position": { "x": 0, "y": 80 }, "config": { "path": "/hooks/x", "auth": "none" } },
                { "id": "t", "type": "transform", "title": "Transform", "position": { "x": 260, "y": 80 },
                  "config": { "rules": [
                    { "target": "name", "operation": "uppercase", "a": "name" },
                    { "target": "band", "operation": "script", "script": "{{Script}}" } ] } },
                { "id": "archive", "type": "archive", "title": "Archive", "position": { "x": 520, "y": 80 }, "config": { "folderPattern": "x", "retention": "7y", "metadata": [] } } ],
              "edges": [
                { "id": "e1", "source": "trigger", "sourcePort": "out", "target": "t", "targetPort": "in" },
                { "id": "e2", "source": "t", "sourcePort": "success", "target": "archive", "targetPort": "in" } ] }
            """)!;
        var draft = await GetDraftAsync(id);
        using (var save = await PutDraftAsync(id, draft.ETag, definition))
        {
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        }

        using var published = await PublishAsync(id, (await GetDraftAsync(id)).ETag);
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Verso.Application.IVersoDbContext>();
        var entry = Assert.Single(await db.AuditEntries.AsNoTracking().Where(a => a.EntityId == id.ToString() && a.Action == "WorkflowPublished").ToListAsync());
        using var details = JsonDocument.Parse(entry.Details!);
        var script = Assert.Single(details.RootElement.GetProperty("scripts").EnumerateArray());
        Assert.Equal("t", script.GetProperty("nodeId").GetString());
        Assert.Equal(2, script.GetProperty("rule").GetInt32());
        Assert.Equal("band", script.GetProperty("target").GetString());
        Assert.Equal(Script, script.GetProperty("script").GetString());
    }

    [Fact]
    public async Task Publish_AuditsTheSqlAndConnectionOfAWriteDatabaseStep_NeverAParameterValueOrPath()
    {
        const string Sql = "UPDATE customers SET status = @status WHERE id = @id";
        var id = await CreateWorkflowAsync();
        var definition = JsonNode.Parse($$"""
            { "nodes": [
                { "id": "trigger", "type": "api-trigger", "title": "API trigger", "position": { "x": 0, "y": 80 }, "config": { "path": "/hooks/x", "auth": "none" } },
                { "id": "w", "type": "write-database", "title": "Update customer", "position": { "x": 260, "y": 80 },
                  "config": { "connection": "core-banking", "sql": "{{Sql}}", "parameters": "status = customer.newStatus\nid = customer.id", "maxRows": 1, "timeoutSeconds": 15 } },
                { "id": "archive", "type": "archive", "title": "Archive", "position": { "x": 520, "y": 80 }, "config": { "folderPattern": "x", "retention": "7y", "metadata": [] } } ],
              "edges": [
                { "id": "e1", "source": "trigger", "sourcePort": "out", "target": "w", "targetPort": "in" },
                { "id": "e2", "source": "w", "sourcePort": "written", "target": "archive", "targetPort": "in" } ] }
            """)!;
        var draft = await GetDraftAsync(id);
        using (var save = await PutDraftAsync(id, draft.ETag, definition))
        {
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        }

        using var published = await PublishAsync(id, (await GetDraftAsync(id)).ETag);
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Verso.Application.IVersoDbContext>();
        var entry = Assert.Single(await db.AuditEntries.AsNoTracking().Where(a => a.EntityId == id.ToString() && a.Action == "WorkflowPublished").ToListAsync());
        using var details = JsonDocument.Parse(entry.Details!);
        var write = Assert.Single(details.RootElement.GetProperty("databaseWrites").EnumerateArray());
        Assert.Equal("w", write.GetProperty("nodeId").GetString());
        Assert.Equal("core-banking", write.GetProperty("connection").GetString());
        Assert.Equal(Sql, write.GetProperty("sql").GetString());
        Assert.False(details.RootElement.TryGetProperty("databaseQueries", out _));
        Assert.False(details.RootElement.TryGetProperty("apiFetches", out _)); // no fetch step: the entry's shape is unchanged
        Assert.False(details.RootElement.TryGetProperty("smsSends", out _));
        Assert.DoesNotContain("customer.id", entry.Details, StringComparison.Ordinal);
        Assert.DoesNotContain("customer.newStatus", entry.Details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Publish_AuditsThePathTemplateAndQueryNamesOfAFetchApiStep_NeverADataPathOrValue()
    {
        var id = await CreateWorkflowAsync();
        var definition = JsonNode.Parse("""
            { "nodes": [
                { "id": "trigger", "type": "api-trigger", "title": "API trigger", "position": { "x": 0, "y": 80 }, "config": { "path": "/hooks/x", "auth": "none" } },
                { "id": "f", "type": "fetch-api", "title": "Get rate", "position": { "x": 260, "y": 80 },
                  "config": { "connection": "rates", "path": "/customers/{{customer.number}}/rate", "query": "base = invoice.currency\nsymbols = invoice.target", "resultName": "api", "maxResponseKB": 64, "timeoutSeconds": 15 } },
                { "id": "archive", "type": "archive", "title": "Archive", "position": { "x": 520, "y": 80 }, "config": { "folderPattern": "x", "retention": "7y", "metadata": [] } } ],
              "edges": [
                { "id": "e1", "source": "trigger", "sourcePort": "out", "target": "f", "targetPort": "in" },
                { "id": "e2", "source": "f", "sourcePort": "found", "target": "archive", "targetPort": "in" } ] }
            """)!;
        var draft = await GetDraftAsync(id);
        using (var save = await PutDraftAsync(id, draft.ETag, definition))
        {
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        }

        using var published = await PublishAsync(id, (await GetDraftAsync(id)).ETag);
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Verso.Application.IVersoDbContext>();
        var entry = Assert.Single(await db.AuditEntries.AsNoTracking().Where(a => a.EntityId == id.ToString() && a.Action == "WorkflowPublished").ToListAsync());
        using var details = JsonDocument.Parse(entry.Details!);
        var fetch = Assert.Single(details.RootElement.GetProperty("apiFetches").EnumerateArray());
        Assert.Equal(["connection", "nodeId", "path", "queryNames"], fetch.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("f", fetch.GetProperty("nodeId").GetString());
        Assert.Equal("rates", fetch.GetProperty("connection").GetString());
        Assert.Equal("/customers/{{customer.number}}/rate", fetch.GetProperty("path").GetString());
        Assert.Equal(["base", "symbols"], fetch.GetProperty("queryNames").EnumerateArray().Select(n => n.GetString()));
        Assert.DoesNotContain("invoice.currency", entry.Details, StringComparison.Ordinal);
        Assert.DoesNotContain("invoice.target", entry.Details, StringComparison.Ordinal);
        Assert.False(details.RootElement.TryGetProperty("databaseQueries", out _));
        Assert.False(details.RootElement.TryGetProperty("databaseWrites", out _));
    }

    [Fact]
    public async Task Publish_AuditsWhereEachRealLookupReads_NeverTheKeyPath()
    {
        var id = await CreateWorkflowAsync();
        var definition = JsonNode.Parse("""
            { "nodes": [
                { "id": "trigger", "type": "api-trigger", "title": "API trigger", "position": { "x": 0, "y": 80 }, "config": { "path": "/hooks/x", "auth": "none" } },
                { "id": "db", "type": "lookup-enrich", "title": "Customer from CRM", "position": { "x": 260, "y": 80 },
                  "config": { "source": "database", "databaseConnection": "crm-db", "table": "dbo.Customers", "matchColumn": "CustomerId", "columns": "Name, Email",
                              "key": "customer.crmKey", "destination": "customer.profile", "missing": "continue" } },
                { "id": "api", "type": "lookup-enrich", "title": "Rating", "position": { "x": 520, "y": 80 },
                  "config": { "source": "api", "apiConnection": "rating-api", "path": "/ratings/{{customer.number}}",
                              "key": "customer.ratingKey", "destination": "customer.rating", "missing": "continue" } },
                { "id": "sim", "type": "lookup-enrich", "title": "Simulated", "position": { "x": 780, "y": 80 },
                  "config": { "conn": "Microsoft Dynamics 365", "key": "customer.id", "destination": "customer.x", "missing": "continue" } },
                { "id": "archive", "type": "archive", "title": "Archive", "position": { "x": 1040, "y": 80 }, "config": { "folderPattern": "x", "retention": "7y", "metadata": [] } } ],
              "edges": [
                { "id": "e1", "source": "trigger", "sourcePort": "out", "target": "db", "targetPort": "in" },
                { "id": "e2", "source": "db", "sourcePort": "found", "target": "api", "targetPort": "in" },
                { "id": "e3", "source": "api", "sourcePort": "found", "target": "sim", "targetPort": "in" },
                { "id": "e4", "source": "sim", "sourcePort": "found", "target": "archive", "targetPort": "in" } ] }
            """)!;
        var draft = await GetDraftAsync(id);
        using (var save = await PutDraftAsync(id, draft.ETag, definition))
        {
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        }

        using var published = await PublishAsync(id, (await GetDraftAsync(id)).ETag);
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Verso.Application.IVersoDbContext>();
        var entry = Assert.Single(await db.AuditEntries.AsNoTracking().Where(a => a.EntityId == id.ToString() && a.Action == "WorkflowPublished").ToListAsync());
        using var details = JsonDocument.Parse(entry.Details!);
        var lookups = details.RootElement.GetProperty("lookups").EnumerateArray().ToList();
        Assert.Equal(2, lookups.Count); // the simulated step reads nothing

        var fromDb = lookups.Single(l => l.GetProperty("nodeId").GetString() == "db");
        Assert.Equal("database", fromDb.GetProperty("source").GetString());
        Assert.Equal("crm-db", fromDb.GetProperty("connection").GetString());
        Assert.Equal("SELECT Name, Email FROM dbo.Customers WHERE CustomerId = @key", fromDb.GetProperty("sql").GetString());

        var fromApi = lookups.Single(l => l.GetProperty("nodeId").GetString() == "api");
        Assert.Equal("api", fromApi.GetProperty("source").GetString());
        Assert.Equal("rating-api", fromApi.GetProperty("connection").GetString());
        Assert.Equal("/ratings/{{customer.number}}", fromApi.GetProperty("path").GetString());

        Assert.DoesNotContain("customer.crmKey", entry.Details, StringComparison.Ordinal);
        Assert.DoesNotContain("customer.ratingKey", entry.Details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Publish_AuditsWhatEachRealDeduplicateStepRemembers()
    {
        var id = await CreateWorkflowAsync();
        var definition = JsonNode.Parse("""
            { "nodes": [
                { "id": "trigger", "type": "api-trigger", "title": "API trigger", "position": { "x": 0, "y": 80 }, "config": { "path": "/hooks/x", "auth": "none" } },
                { "id": "real", "type": "deduplicate", "title": "Invoice seen?", "position": { "x": 260, "y": 80 },
                  "config": { "mode": "real", "key": "invoice.number", "scope": "across-runs", "retention": "90d" } },
                { "id": "sim", "type": "deduplicate", "title": "Simulated", "position": { "x": 520, "y": 80 },
                  "config": { "key": "invoice.number", "scope": "current-batch", "retention": "30d", "preview": "unique" } },
                { "id": "archive", "type": "archive", "title": "Archive", "position": { "x": 780, "y": 80 }, "config": { "folderPattern": "x", "retention": "7y", "metadata": [] } } ],
              "edges": [
                { "id": "e1", "source": "trigger", "sourcePort": "out", "target": "real", "targetPort": "in" },
                { "id": "e2", "source": "real", "sourcePort": "unique", "target": "sim", "targetPort": "in" },
                { "id": "e3", "source": "sim", "sourcePort": "unique", "target": "archive", "targetPort": "in" } ] }
            """)!;
        var draft = await GetDraftAsync(id);
        using (var save = await PutDraftAsync(id, draft.ETag, definition))
        {
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        }

        using var published = await PublishAsync(id, (await GetDraftAsync(id)).ETag);
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Verso.Application.IVersoDbContext>();
        var entry = Assert.Single(await db.AuditEntries.AsNoTracking().Where(a => a.EntityId == id.ToString() && a.Action == "WorkflowPublished").ToListAsync());
        using var details = JsonDocument.Parse(entry.Details!);
        var dedup = Assert.Single(details.RootElement.GetProperty("deduplications").EnumerateArray()); // the simulated step remembers nothing
        Assert.Equal("real", dedup.GetProperty("nodeId").GetString());
        Assert.Equal("invoice.number", dedup.GetProperty("key").GetString());
        Assert.Equal("across-runs", dedup.GetProperty("scope").GetString());
        Assert.Equal("90d", dedup.GetProperty("retention").GetString());
    }

    [Fact]
    public async Task Publish_AuditsTheConnectionAndTemplatesOfASendSmsStep_NeverAValue_AndOnlyOnPublish()
    {
        var id = await CreateWorkflowAsync();
        var definition = JsonNode.Parse("""
            { "nodes": [
                { "id": "trigger", "type": "api-trigger", "title": "API trigger", "position": { "x": 0, "y": 80 }, "config": { "path": "/hooks/x", "auth": "none" } },
                { "id": "s", "type": "send-sms", "title": "Tell customer", "position": { "x": 260, "y": 80 },
                  "config": { "connection": "brevo-bank", "to": "{{customer.mobile}}", "text": "Dear {{customer.name}}, your statement is ready." } },
                { "id": "archive", "type": "archive", "title": "Archive", "position": { "x": 520, "y": 80 }, "config": { "folderPattern": "x", "retention": "7y", "metadata": [] } } ],
              "edges": [
                { "id": "e1", "source": "trigger", "sourcePort": "out", "target": "s", "targetPort": "in" },
                { "id": "e2", "source": "s", "sourcePort": "sent", "target": "archive", "targetPort": "in" } ] }
            """)!;
        var draft = await GetDraftAsync(id);
        using (var save = await PutDraftAsync(id, draft.ETag, definition))
        {
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        }

        using (var scope0 = fixture.Factory.Services.CreateScope())
        {
            var db0 = scope0.ServiceProvider.GetRequiredService<Verso.Application.IVersoDbContext>();
            Assert.Empty(await db0.AuditEntries.AsNoTracking().Where(a => a.EntityId == id.ToString() && a.Action == "WorkflowPublished").ToListAsync()); // a draft save audits no send
        }

        using var published = await PublishAsync(id, (await GetDraftAsync(id)).ETag);
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Verso.Application.IVersoDbContext>();
        var entry = Assert.Single(await db.AuditEntries.AsNoTracking().Where(a => a.EntityId == id.ToString() && a.Action == "WorkflowPublished").ToListAsync());
        using var details = JsonDocument.Parse(entry.Details!);
        var send = Assert.Single(details.RootElement.GetProperty("smsSends").EnumerateArray());
        Assert.Equal(["connection", "nodeId", "text", "to"], send.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("s", send.GetProperty("nodeId").GetString());
        Assert.Equal("brevo-bank", send.GetProperty("connection").GetString());
        Assert.Equal("{{customer.mobile}}", send.GetProperty("to").GetString());
        Assert.Equal("Dear {{customer.name}}, your statement is ready.", send.GetProperty("text").GetString());
        Assert.False(details.RootElement.TryGetProperty("databaseQueries", out _));
        Assert.False(details.RootElement.TryGetProperty("databaseWrites", out _));
        Assert.False(details.RootElement.TryGetProperty("apiFetches", out _));
    }

    [Fact]
    public async Task Publish_AuditsTheServerFolderAndFileNameOfEachRealSftpUpload()
    {
        var id = await CreateWorkflowAsync();
        var definition = JsonNode.Parse("""
            { "nodes": [
                { "id": "trigger", "type": "api-trigger", "title": "API trigger", "position": { "x": 0, "y": 80 }, "config": { "path": "/hooks/x", "auth": "none" } },
                { "id": "real", "type": "upload-sftp", "title": "To partner", "position": { "x": 260, "y": 80 },
                  "config": { "connection": "partner-sftp", "host": "", "folder": "/in/invoices", "fileName": "INV-{{invoice.number}}.pdf", "ifExists": "overwrite" } },
                { "id": "sim", "type": "upload-sftp", "title": "Simulated", "position": { "x": 520, "y": 80 },
                  "config": { "connection": "", "host": "sftp.example.com", "folder": "/in" } },
                { "id": "archive", "type": "archive", "title": "Archive", "position": { "x": 780, "y": 80 }, "config": { "folderPattern": "x", "retention": "7y", "metadata": [] } } ],
              "edges": [
                { "id": "e1", "source": "trigger", "sourcePort": "out", "target": "real", "targetPort": "in" },
                { "id": "e2", "source": "real", "sourcePort": "success", "target": "sim", "targetPort": "in" },
                { "id": "e3", "source": "sim", "sourcePort": "success", "target": "archive", "targetPort": "in" } ] }
            """)!;
        var draft = await GetDraftAsync(id);
        using (var save = await PutDraftAsync(id, draft.ETag, definition))
        {
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        }

        using var published = await PublishAsync(id, (await GetDraftAsync(id)).ETag);
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Verso.Application.IVersoDbContext>();
        var entry = Assert.Single(await db.AuditEntries.AsNoTracking().Where(a => a.EntityId == id.ToString() && a.Action == "WorkflowPublished").ToListAsync());
        using var details = JsonDocument.Parse(entry.Details!);
        var upload = Assert.Single(details.RootElement.GetProperty("sftpUploads").EnumerateArray()); // the simulated step connects to nothing
        Assert.Equal(["connection", "fileName", "folder", "ifExists", "nodeId"], upload.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("real", upload.GetProperty("nodeId").GetString());
        Assert.Equal("partner-sftp", upload.GetProperty("connection").GetString());
        Assert.Equal("/in/invoices", upload.GetProperty("folder").GetString());
        Assert.Equal("INV-{{invoice.number}}.pdf", upload.GetProperty("fileName").GetString());
        Assert.Equal("overwrite", upload.GetProperty("ifExists").GetString());
    }

    [Fact]
    public async Task Publish_audit_records_pdf_protections_without_values()
    {
        var id = await CreateWorkflowAsync();
        var definition = JsonNode.Parse("""
            { "nodes": [
                { "id": "trigger", "type": "api-trigger", "title": "API trigger", "position": { "x": 0, "y": 80 }, "config": { "path": "/hooks/x", "auth": "none" } },
                { "id": "protect", "type": "protect-pdf", "title": "Protect", "position": { "x": 260, "y": 80 },
                  "config": { "password": "data", "passwordTemplate": "{{customer.dob}}", "allowPrint": true, "allowCopy": false } },
                { "id": "archive", "type": "archive", "title": "Archive", "position": { "x": 520, "y": 80 }, "config": { "folderPattern": "x", "retention": "7y", "metadata": [] } } ],
              "edges": [
                { "id": "e1", "source": "trigger", "sourcePort": "out", "target": "protect", "targetPort": "in" },
                { "id": "e2", "source": "protect", "sourcePort": "success", "target": "archive", "targetPort": "in" } ] }
            """)!;
        var draft = await GetDraftAsync(id);
        using (var save = await PutDraftAsync(id, draft.ETag, definition))
        {
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        }

        using var published = await PublishAsync(id, (await GetDraftAsync(id)).ETag);
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Verso.Application.IVersoDbContext>();
        var entry = Assert.Single(await db.AuditEntries.AsNoTracking().Where(a => a.EntityId == id.ToString() && a.Action == "WorkflowPublished").ToListAsync());
        using var details = JsonDocument.Parse(entry.Details!);
        var protection = Assert.Single(details.RootElement.GetProperty("pdfProtections").EnumerateArray());
        Assert.Equal(["allowCopy", "allowPrint", "length", "nodeId", "password", "passwordTemplate"], protection.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("protect", protection.GetProperty("nodeId").GetString());
        Assert.Equal("data", protection.GetProperty("password").GetString());
        Assert.Equal("{{customer.dob}}", protection.GetProperty("passwordTemplate").GetString());
        Assert.Equal(JsonValueKind.Null, protection.GetProperty("length").ValueKind);
        Assert.True(protection.GetProperty("allowPrint").GetBoolean());
        Assert.False(protection.GetProperty("allowCopy").GetBoolean());
    }

    [Fact]
    public async Task Publish_AuditsTheConnectionAndSignerTemplatesOfEachRealSignatureRequest()
    {
        var id = await CreateWorkflowAsync();
        var definition = JsonNode.Parse("""
            { "nodes": [
                { "id": "trigger", "type": "api-trigger", "title": "API trigger", "position": { "x": 0, "y": 80 }, "config": { "path": "/hooks/x", "auth": "none" } },
                { "id": "real", "type": "request-signature", "title": "Sign", "position": { "x": 260, "y": 80 },
                  "config": { "connection": "docusign-demo", "recipients": "{{customer.name}} <{{customer.email}}>", "subject": "Please sign {{invoice.number}}", "message": "", "anchor": "/sn{n}/", "order": "any", "expires": "30d" } },
                { "id": "sim", "type": "request-signature", "title": "Simulated", "position": { "x": 520, "y": 80 },
                  "config": { "connection": "", "conn": "Qualified e-signature", "document": "a.pdf", "signers": "a@b.example", "order": "sequential", "expires": "7d" } },
                { "id": "archive", "type": "archive", "title": "Archive", "position": { "x": 780, "y": 80 }, "config": { "folderPattern": "x", "retention": "7y", "metadata": [] } } ],
              "edges": [
                { "id": "e1", "source": "trigger", "sourcePort": "out", "target": "real", "targetPort": "in" },
                { "id": "e2", "source": "real", "sourcePort": "signed", "target": "sim", "targetPort": "in" },
                { "id": "e3", "source": "sim", "sourcePort": "submitted", "target": "archive", "targetPort": "in" } ] }
            """)!;
        var draft = await GetDraftAsync(id);
        using (var save = await PutDraftAsync(id, draft.ETag, definition))
        {
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        }

        using var published = await PublishAsync(id, (await GetDraftAsync(id)).ETag);
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Verso.Application.IVersoDbContext>();
        var entry = Assert.Single(await db.AuditEntries.AsNoTracking().Where(a => a.EntityId == id.ToString() && a.Action == "WorkflowPublished").ToListAsync());
        using var details = JsonDocument.Parse(entry.Details!);
        var request = Assert.Single(details.RootElement.GetProperty("signatureRequests").EnumerateArray()); // the simulated step sends nothing
        Assert.Equal(["anchor", "connection", "expiresInDays", "nodeId", "order", "recipients"], request.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("real", request.GetProperty("nodeId").GetString());
        Assert.Equal("docusign-demo", request.GetProperty("connection").GetString());
        Assert.Equal("{{customer.name}} <{{customer.email}}>", request.GetProperty("recipients").GetString());
        Assert.Equal("any", request.GetProperty("order").GetString());
        Assert.Equal(30, request.GetProperty("expiresInDays").GetInt32());
        Assert.Equal("/sn{n}/", request.GetProperty("anchor").GetString());
    }

    [Fact]
    public async Task Publish_AuditsTheConnectionPathAndBodyOfEachRealApiDelivery()
    {
        var id = await CreateWorkflowAsync();
        var definition = JsonNode.Parse("""
            { "nodes": [
                { "id": "trigger", "type": "api-trigger", "title": "API trigger", "position": { "x": 0, "y": 80 }, "config": { "path": "/hooks/x", "auth": "none" } },
                { "id": "real", "type": "deliver-api", "title": "To partner", "position": { "x": 260, "y": 80 },
                  "config": { "connection": "partner-api", "url": "", "path": "/customers/{{customer.id}}/documents", "body": "data", "dataPath": "invoice", "resultName": "delivery", "maxResponseKB": 64, "timeoutSeconds": 30 } },
                { "id": "sim", "type": "deliver-api", "title": "Simulated", "position": { "x": 520, "y": 80 },
                  "config": { "connection": "", "url": "https://api.partner.example/documents" } },
                { "id": "archive", "type": "archive", "title": "Archive", "position": { "x": 780, "y": 80 }, "config": { "folderPattern": "x", "retention": "7y", "metadata": [] } } ],
              "edges": [
                { "id": "e1", "source": "trigger", "sourcePort": "out", "target": "real", "targetPort": "in" },
                { "id": "e2", "source": "real", "sourcePort": "delivered", "target": "sim", "targetPort": "in" },
                { "id": "e3", "source": "sim", "sourcePort": "delivered", "target": "archive", "targetPort": "in" } ] }
            """)!;
        var draft = await GetDraftAsync(id);
        using (var save = await PutDraftAsync(id, draft.ETag, definition))
        {
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        }

        using var published = await PublishAsync(id, (await GetDraftAsync(id)).ETag);
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Verso.Application.IVersoDbContext>();
        var entry = Assert.Single(await db.AuditEntries.AsNoTracking().Where(a => a.EntityId == id.ToString() && a.Action == "WorkflowPublished").ToListAsync());
        using var details = JsonDocument.Parse(entry.Details!);
        var delivery = Assert.Single(details.RootElement.GetProperty("apiDeliveries").EnumerateArray()); // the simulated step sends nothing
        Assert.Equal(["body", "connection", "dataPath", "filePart", "formFields", "json", "method", "nodeId", "path", "resultName"], delivery.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("real", delivery.GetProperty("nodeId").GetString());
        Assert.Equal("partner-api", delivery.GetProperty("connection").GetString());
        Assert.Equal("/customers/{{customer.id}}/documents", delivery.GetProperty("path").GetString());
        Assert.Equal("data", delivery.GetProperty("body").GetString());
        Assert.Equal("invoice", delivery.GetProperty("dataPath").GetString());
        Assert.Equal("delivery", delivery.GetProperty("resultName").GetString());
    }

    [Fact]
    public async Task Validate_ReportsPerNodeIssues_ForSavedOrUnsavedDefinitions()
    {
        var (templateId, _) = await CreateInvoiceTemplateAsync();
        var id = await CreateWorkflowAsync();

        // Saved draft (trigger only): its required output isn't connected.
        using (var saved = await _client.PostAsync(new Uri($"/api/v1/workflows/{id}/draft/validate", UriKind.Relative), null))
        {
            var result = await ReadAsync(saved);
            Assert.False(result.GetProperty("valid").GetBoolean());
            Assert.Contains(result.GetProperty("issues").EnumerateArray(), i => i.GetProperty("nodeId").GetString() == "trigger" && i.GetProperty("code").GetString() == "port.unconnected");
        }

        // Unsaved edits: disconnected archive node.
        var definition = InvoiceStandard(templateId);
        definition["edges"]!.AsArray().RemoveAt(2);
        using var unsaved = await _client.PostAsJsonAsync(new Uri($"/api/v1/workflows/{id}/draft/validate", UriKind.Relative), new { definition });
        var issues = (await ReadAsync(unsaved)).GetProperty("issues").EnumerateArray().ToList();
        Assert.Contains(issues, i => i.GetProperty("nodeId").GetString() == "archive" && i.GetProperty("code").GetString() == "node.unreachable");
        Assert.Contains(issues, i => i.GetProperty("nodeId").GetString() == "pdf" && i.GetProperty("port").GetString() == "success");
    }

    [Fact]
    public async Task MapFields_WarnsAboutTemplateFieldsNoRowMaps_ReadFromThePublishedTemplate()
    {
        var model = JsonNode.Parse("""
            { "type": "object", "properties": {
                "invoice": { "type": "object", "properties": { "number": { "type": "string" } } },
                "customer": { "type": "object", "properties": { "name": { "type": "string" } } },
                "lines": { "type": "array", "items": { "type": "object", "properties": { "amount": { "type": "number" } } } } } }
            """);
        var (templateId, etag) = await CreateInvoiceTemplateAsync(model);
        var id = await CreateWorkflowAsync();
        var definition = InvoiceStandard(templateId);
        var map = JsonNode.Parse("""
            { "id": "map", "type": "map-fields", "title": "Map fields", "position": { "x": 130, "y": 200 },
              "config": { "rows": [ { "from": "no", "to": "invoice.number", "transform": "as-is" } ] } }
            """)!;
        definition["nodes"]!.AsArray().Add(map);
        definition["edges"]!.AsArray().First(e => (string?)e!["target"] == "validate")!["target"] = "map";
        definition["edges"]!.AsArray().Add(JsonNode.Parse("""{ "id": "e9", "source": "map", "sourcePort": "success", "target": "validate", "targetPort": "in" }"""));

        async Task<string?> WarningAsync()
        {
            using var response = await _client.PostAsJsonAsync(new Uri($"/api/v1/workflows/{id}/draft/validate", UriKind.Relative), new { definition });
            return (await ReadAsync(response)).GetProperty("issues").EnumerateArray()
                .FirstOrDefault(i => i.GetProperty("code").GetString() == "map.unmapped") is { ValueKind: JsonValueKind.Object } w ? w.GetProperty("message").GetString() : null;
        }

        // A template with no published version has no model to compare with yet.
        Assert.Null(await WarningAsync());

        using (var publishTemplate = await SendWithIfMatchAsync(HttpMethod.Post, $"/api/v1/templates/{templateId}/draft/publish", etag))
        {
            Assert.Equal(HttpStatusCode.OK, publishTemplate.StatusCode);
        }

        var message = await WarningAsync();
        Assert.NotNull(message);
        Assert.Contains("customer.name, lines", message, StringComparison.Ordinal);
        Assert.DoesNotContain("invoice.number", message, StringComparison.Ordinal);
        Assert.Contains("Commercial invoice", message, StringComparison.Ordinal);

        // Mapping the rest silences it.
        map["config"]!["rows"]!.AsArray().Add(JsonNode.Parse("""{ "from": "n", "to": "customer.name", "transform": "as-is" }"""));
        map["config"]!["rows"]!.AsArray().Add(JsonNode.Parse("""{ "from": "l", "to": "lines", "transform": "as-is" }"""));
        Assert.Null(await WarningAsync());
    }

    [Fact]
    public async Task TransformData_NeedsRules_EachWithWhatItsOperationReads()
    {
        var (templateId, _) = await CreateInvoiceTemplateAsync(null);
        var id = await CreateWorkflowAsync();
        var definition = InvoiceStandard(templateId);
        var transform = JsonNode.Parse("""{ "id": "transform", "type": "transform", "title": "Transform data", "position": { "x": 130, "y": 200 }, "config": { "rules": [] } }""")!;
        definition["nodes"]!.AsArray().Add(transform);
        definition["edges"]!.AsArray().First(e => (string?)e!["target"] == "validate")!["target"] = "transform";
        definition["edges"]!.AsArray().Add(JsonNode.Parse("""{ "id": "e8", "source": "transform", "sourcePort": "success", "target": "validate", "targetPort": "in" }"""));

        async Task<List<JsonElement>> ErrorsAsync()
        {
            using var response = await _client.PostAsJsonAsync(new Uri($"/api/v1/workflows/{id}/draft/validate", UriKind.Relative), new { definition });
            return [.. (await ReadAsync(response)).GetProperty("issues").EnumerateArray()
                .Where(i => i.GetProperty("nodeId").GetString() == "transform" && i.GetProperty("severity").GetString() == "error")
                .Select(i => i.Clone())];
        }

        Assert.Contains(await ErrorsAsync(), i => i.GetProperty("code").GetString() == "config.required");

        transform["config"] = JsonNode.Parse("""
            { "rules": [ { "target": "totals.gross", "operation": "add", "a": "totals.net", "b": "" },
                         { "target": "totals.vat", "operation": "round", "a": "totals.vat", "b": "" } ] }
            """);
        var errors = await ErrorsAsync();
        var error = Assert.Single(errors);
        Assert.Equal("rules[0]", error.GetProperty("field").GetString());
        Assert.Contains("Rule 1", error.GetProperty("message").GetString(), StringComparison.Ordinal);

        transform["config"]!["rules"]![0]!["b"] = "totals.vat";
        Assert.Empty(await ErrorsAsync());
    }

    [Fact]
    public async Task MergeData_NeedsAUsableLookupTable()
    {
        var (templateId, _) = await CreateInvoiceTemplateAsync(null);
        var id = await CreateWorkflowAsync();
        var definition = InvoiceStandard(templateId);
        var merge = JsonNode.Parse("""
            { "id": "merge", "type": "merge-data", "title": "Merge data", "position": { "x": 130, "y": 200 },
              "config": { "key": "customer.id", "lookupKey": "id", "lookup": "[]", "source": "", "into": "customer", "overwrite": false, "strategy": "keep" } }
            """)!;
        definition["nodes"]!.AsArray().Add(merge);
        definition["edges"]!.AsArray().First(e => (string?)e!["target"] == "validate")!["target"] = "merge";
        definition["edges"]!.AsArray().Add(JsonNode.Parse("""{ "id": "e8", "source": "merge", "sourcePort": "success", "target": "validate", "targetPort": "in" }"""));

        async Task<List<string>> ErrorsAsync()
        {
            using var response = await _client.PostAsJsonAsync(new Uri($"/api/v1/workflows/{id}/draft/validate", UriKind.Relative), new { definition });
            return [.. (await ReadAsync(response)).GetProperty("issues").EnumerateArray()
                .Where(i => i.GetProperty("nodeId").GetString() == "merge" && i.GetProperty("severity").GetString() == "error")
                .Select(i => i.GetProperty("message").GetString()!)];
        }

        Assert.Contains(await ErrorsAsync(), m => m.Contains("at least one", StringComparison.Ordinal));

        merge["config"]!["lookup"] = """[ { "id": "C-1", "name": "A" }, { "id": "C-1", "name": "B" } ]""";
        Assert.Contains(await ErrorsAsync(), m => m.Contains("repeats", StringComparison.Ordinal));

        merge["config"]!["lookup"] = """[ { "id": "C-1", "name": "A" }, { "id": "C-2", "name": "B" } ]""";
        Assert.Empty(await ErrorsAsync());
    }

    [Fact]
    public async Task Save_RejectsStructurallyBrokenDefinitions_AndRequiresIfMatch()
    {
        var id = await CreateWorkflowAsync();
        var etag = (await GetDraftAsync(id)).ETag;

        using (var noIfMatch = await PutDraftAsync(id, null, InvoiceStandard(Guid.NewGuid())))
        {
            Assert.Equal(HttpStatusCode.PreconditionRequired, noIfMatch.StatusCode);
        }

        using (var broken = await PutDraftAsync(id, etag, JsonNode.Parse("""{ "nodes": [ { "id": "x" } ], "edges": [] }""")!))
        {
            Assert.Equal(HttpStatusCode.BadRequest, broken.StatusCode);
            Assert.True((await ReadAsync(broken)).GetProperty("errors").TryGetProperty("definition.nodes[0].type", out _));
        }

        using (var ok = await PutDraftAsync(id, etag, InvoiceStandard(Guid.NewGuid())))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        using var stale = await PutDraftAsync(id, etag, InvoiceStandard(Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
    }

    [Fact]
    public async Task List_ShowsPublishStateAndDrafts()
    {
        var id = await CreateWorkflowAsync();

        using var response = await _client.GetAsync(new Uri("/api/v1/workflows?pageSize=100", UriKind.Relative));
        var item = (await ReadAsync(response)).GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == id);

        Assert.True(item.GetProperty("hasDraft").GetBoolean());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("latestPublishedVersion").ValueKind);
    }

    // ----- Helpers -----

    // ----- Deleting a workflow that never ran (ADR 0057) -----

    private Task<HttpResponseMessage> DeleteAsync(Guid id, HttpClient? client = null) =>
        (client ?? _client).DeleteAsync(new Uri($"/api/v1/workflows/{id}", UriKind.Relative));

    private async Task DeactivateAsync(Guid id)
    {
        using var response = await _client.PostAsync(new Uri($"/api/v1/workflows/{id}/deactivate", UriKind.Relative), null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task<string> CodeOfAsync(HttpResponseMessage response) => (await ReadAsync(response)).GetProperty("code").GetString()!;

    [Fact]
    public async Task Delete_RemovesADeactivatedUnrunWorkflow_AuditsIt_AndFreesItsKey()
    {
        using var created = await _client.PostAsJsonAsync(new Uri("/api/v1/workflows", UriKind.Relative), new { key = NewKey(), name = "Mistake" });
        var body = await ReadAsync(created);
        var (id, key) = (body.GetProperty("id").GetGuid(), body.GetProperty("key").GetString()!);
        await DeactivateAsync(id);

        using var deleted = await DeleteAsync(id);

        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var gone = await _client.GetAsync(new Uri($"/api/v1/workflows/{id}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        var kit = new ExecutionTestKit(fixture.Factory, _client);
        var audit = await kit.WithDbAsync(db => db.AuditEntries.Where(a => a.EntityId == id.ToString() && a.Action == "WorkflowDeleted").ToListAsync());
        Assert.Contains($"\"key\":\"{key}\"", Assert.Single(audit).Details, StringComparison.Ordinal);
        using var again = await DeleteAsync(id);
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        using var reused = await _client.PostAsJsonAsync(new Uri("/api/v1/workflows", UriKind.Relative), new { key, name = "Second try" });
        Assert.Equal(HttpStatusCode.Created, reused.StatusCode);
    }

    [Fact]
    public async Task Delete_RefusesAnActiveWorkflow()
    {
        var id = await CreateWorkflowAsync();

        using var response = await DeleteAsync(id);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("workflow.delete_active", await CodeOfAsync(response));
    }

    [Fact]
    public async Task Delete_RefusesAWorkflowThatHasRun_EvenOnlyAsATestRun()
    {
        var kit = new ExecutionTestKit(fixture.Factory, _client);
        var runKey = await kit.PublishInvoiceWorkflowAsync();
        await kit.SubmitNewAsync(runKey, ExecutionTestKit.Sample);
        var testKey = await kit.PublishInvoiceWorkflowAsync();
        var testId = await kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == testKey).Select(w => w.Id).SingleAsync());
        using (var start = await _client.PostAsJsonAsync(new Uri($"/api/v1/workflows/{testId}/test-runs", UriKind.Relative), new JsonObject { ["data"] = ExecutionTestKit.Sample.DeepClone() }))
        {
            Assert.Equal(HttpStatusCode.Accepted, start.StatusCode);
        }

        foreach (var key in new[] { runKey, testKey })
        {
            var id = await kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == key).Select(w => w.Id).SingleAsync());
            await DeactivateAsync(id);
            using var response = await DeleteAsync(id);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("workflow.delete_has_runs", await CodeOfAsync(response));
            Assert.True(await kit.WithDbAsync(db => db.WorkflowVersions.AnyAsync(v => v.WorkflowId == id)));
        }
    }

    [Fact]
    public async Task Delete_RefusesAWorkflowWithAnInputRecord()
    {
        var id = await CreateWorkflowAsync();
        var kit = new ExecutionTestKit(fixture.Factory, _client);
        var upload = Verso.Domain.Ingestion.Upload.Stage(id, "kept.pdf", ".pdf", "application/pdf", System.Text.Encoding.ASCII.GetBytes("%PDF-1.7\n%%EOF\n"), new string('e', 64), "synthetic", DateTimeOffset.UtcNow);
        await kit.WithDbAsync(db => { db.Uploads.Add(upload); return db.SaveChangesAsync(); });
        await DeactivateAsync(id);

        using var response = await DeleteAsync(id);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("workflow.delete_has_records", await CodeOfAsync(response));
    }

    [Fact]
    public async Task Delete_IsForAdministratorsOnly_AndUnknownIdsAre404()
    {
        var id = await CreateWorkflowAsync();
        await DeactivateAsync(id);
        using var author = fixture.Factory.CreateClientAs("dev.workflow-author");

        using var forbidden = await DeleteAsync(id, author);
        using var unknown = await DeleteAsync(Guid.NewGuid());

        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("workflow.not_found", await CodeOfAsync(unknown));
    }

    private static string NewKey() => "wf-" + Guid.NewGuid().ToString("N")[..10];

    private static JsonObject InvoiceStandard(Guid templateId) => (JsonObject)JsonNode.Parse($$"""
        { "nodes": [
            { "id": "trigger", "type": "api-trigger", "title": "API trigger", "position": { "x": 0, "y": 80 }, "config": { "path": "/hooks/invoices", "auth": "hmac-sha256" } },
            { "id": "validate", "type": "validate", "title": "Validate invoice data", "position": { "x": 262.5, "y": 80 },
              "config": { "required": ["invoice.number", "customer.name"], "types": [ { "field": "invoice.date", "type": "date" } ] } },
            { "id": "pdf", "type": "generate-pdf", "title": "Generate invoice PDF", "position": { "x": 520, "y": 96.25 },
              "config": { "templateId": "{{templateId}}", "templateVersion": "latest-published", "fileName": "{{"{{"}}invoice.number{{"}}"}}.pdf" } },
            { "id": "archive", "type": "archive", "title": "Archive", "position": { "x": 780, "y": 80 },
              "config": { "folderPattern": "invoices/{{"{{"}}invoice.date|year{{"}}"}}", "retention": "10y", "metadata": [ { "key": "InvoiceNumber", "value": "{{"{{"}}invoice.number{{"}}"}}" } ] } } ],
          "edges": [
            { "id": "e1", "source": "trigger", "sourcePort": "out", "target": "validate", "targetPort": "in" },
            { "id": "e2", "source": "validate", "sourcePort": "valid", "target": "pdf", "targetPort": "in" },
            { "id": "e3", "source": "pdf", "sourcePort": "success", "target": "archive", "targetPort": "in" } ] }
        """)!;

    private async Task<Guid> CreateWorkflowAsync()
    {
        using var response = await _client.PostAsJsonAsync(new Uri("/api/v1/workflows", UriKind.Relative), new { key = NewKey(), name = "Invoice standard" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await ReadAsync(response)).GetProperty("id").GetGuid();
    }

    /// <summary>A template with the invoice layout saved in its draft (not published). Returns the draft ETag.</summary>
    private async Task<(Guid Id, string ETag)> CreateInvoiceTemplateAsync(JsonNode? dataSchema = null)
    {
        var key = "W" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        using var create = await _client.PostAsJsonAsync(new Uri("/api/v1/templates", UriKind.Relative), new { key, name = "Commercial invoice" });
        var id = (await ReadAsync(create)).GetProperty("id").GetGuid();
        using var draft = await _client.GetAsync(new Uri($"/api/v1/templates/{id}/draft", UriKind.Relative));
        var body = new JsonObject
        {
            ["pageSettings"] = new JsonObject { ["size"] = "A4", ["orientation"] = "portrait", ["marginsMm"] = new JsonObject { ["top"] = 18, ["right"] = 16, ["bottom"] = 18, ["left"] = 16 } },
            ["layout"] = JsonNode.Parse(Fixture("invoice/layout.json")),
            ["dataSchema"] = dataSchema ?? new JsonObject { ["type"] = "object" },
            ["sampleData"] = JsonNode.Parse(Fixture("invoice/sample.json")),
        };
        var request = new HttpRequestMessage(HttpMethod.Put, new Uri($"/api/v1/templates/{id}/draft", UriKind.Relative)) { Content = JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation("If-Match", draft.Headers.ETag!.ToString());
        using var saved = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        return (id, saved.Headers.ETag!.ToString());
    }

    private static string Fixture(string relative) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", relative));

    private async Task<(JsonElement Body, string ETag)> GetDraftAsync(Guid id)
    {
        using var response = await _client.GetAsync(new Uri($"/api/v1/workflows/{id}/draft", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await ReadAsync(response), response.Headers.ETag!.ToString());
    }

    private Task<HttpResponseMessage> PutDraftAsync(Guid id, string? etag, JsonNode definition)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, new Uri($"/api/v1/workflows/{id}/draft", UriKind.Relative))
        {
            Content = JsonContent.Create(new JsonObject { ["definition"] = definition.DeepClone() }),
        };
        if (etag is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        }

        return _client.SendAsync(request);
    }

    private Task<HttpResponseMessage> PublishAsync(Guid id, string etag) => SendWithIfMatchAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/draft/publish", etag);

    private Task<HttpResponseMessage> SendWithIfMatchAsync(HttpMethod method, string uri, string etag)
    {
        var request = new HttpRequestMessage(method, new Uri(uri, UriKind.Relative));
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        return _client.SendAsync(request);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync(), Json);
}
