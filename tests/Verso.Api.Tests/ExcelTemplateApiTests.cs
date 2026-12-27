using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Documents;
using Verso.Application.Ingestion;
using Verso.UnitTests.Ingestion;

namespace Verso.Api.Tests;

/// <summary>
/// Excel templates (ADR 0078): administrators keep workbooks designed in Excel, Generate Excel steps fill them, a published version keeps the file it was
/// published with, and republishing brings the current one. How a workbook is checked and filled is covered by ExcelTemplateTests.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class ExcelTemplateApiTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private const string Route = "/api/v1/excel-templates";
    private const string CustomerMarker = "Eleni Marker-7741";

    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _printer = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private readonly FakeMetadataFolderWriter _folder = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private static string UniqueKey() => "xt-" + Guid.NewGuid().ToString("N")[..10];

    private static byte[] Workbook(string title = "Statement for {{customer.name}}") => new ExcelTemplateSample(title).ToBytes();

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{response.StatusCode}: {text}");
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    private async Task<JsonElement> CreateAsync(string key, byte[] file, HttpStatusCode expected = HttpStatusCode.Created, string name = "Monthly statement")
    {
        using var response = await _client.PostAsJsonAsync(Route, new { key, name, file = Convert.ToBase64String(file) });
        return await ReadAsync(response, expected);
    }

    private async Task<string> CreateNewAsync(byte[]? file = null)
    {
        var key = UniqueKey();
        await CreateAsync(key, file ?? Workbook());
        return key;
    }

    private async Task<JsonElement> UpdateAsync(string key, byte[]? file, int revision, string name = "Monthly statement", HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var response = await _client.PutAsJsonAsync($"{Route}/{key}", new { name, file = file is null ? null : Convert.ToBase64String(file), revision });
        return await ReadAsync(response, expected);
    }

    private async Task<JsonElement> PostAsync(string path, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var response = await _client.PostAsync(new Uri($"{Route}/{path}", UriKind.Relative), null);
        return await ReadAsync(response, expected);
    }

    private async Task<JsonElement> GetAsync(string key) =>
        (await _client.GetFromJsonAsync<JsonElement>(Route)).EnumerateArray().Single(t => t.GetProperty("key").GetString() == key);

    private Task<List<string?>> AuditAsync(string entityId, string action) =>
        Kit.WithDbAsync(db => db.AuditEntries.Where(a => a.EntityId == entityId && a.Action == action).Select(a => a.Details).ToListAsync());

    private static JsonObject Definition(string template)
    {
        static JsonObject Node(string id, string type, string title, JsonNode config) => new()
        {
            ["id"] = id, ["type"] = type, ["title"] = title, ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = config,
        };
        static JsonObject Edge(string source, string port, string target) => new()
        {
            ["id"] = $"{source}-{target}", ["source"] = source, ["sourcePort"] = port, ["target"] = target, ["targetPort"] = "in",
        };
        return new JsonObject
        {
            ["nodes"] = new JsonArray(
                Node("trigger", "api-trigger", "API trigger", new JsonObject { ["path"] = "/hooks/statements", ["auth"] = "hmac-sha256" }),
                Node("excel", "generate-excel", "Generate Excel", new JsonObject { ["source"] = "template", ["template"] = template, ["fileName"] = "statement-{{customer.id}}.xlsx" }),
                Node("folder", "folder-output", "Folder output", new JsonObject { ["location"] = "ledgers", ["folder"] = "", ["fileName"] = "", ["ifExists"] = "overwrite" }),
                Node("archive", "archive", "Archive", new JsonObject { ["folderPattern"] = "statements", ["retention"] = "7y", ["metadata"] = new JsonArray() })),
            ["edges"] = new JsonArray(Edge("trigger", "out", "excel"), Edge("excel", "success", "folder"), Edge("folder", "saved", "archive")),
        };
    }

    private static JsonObject Data(bool withName = true)
    {
        var customer = new JsonObject { ["id"] = "C-9" };
        if (withName)
        {
            customer["name"] = CustomerMarker;
        }

        return new JsonObject
        {
            ["customer"] = customer,
            ["lines"] = new JsonArray(
                new JsonObject { ["date"] = "2026-12-01", ["description"] = "Opening balance", ["amount"] = 1000.5 },
                new JsonObject { ["date"] = "2026-12-02", ["description"] = "Card payment", ["amount"] = -20 },
                new JsonObject { ["date"] = "2026-12-03", ["description"] = "Transfer", ["amount"] = 75 }),
        };
    }

    private async Task<JsonElement> RunAsync(string workflow, JsonNode? data = null)
    {
        var id = await Kit.SubmitNewAsync(workflow, data ?? Data());
        await Kit.RunEngineAsync(id, _printer, _store, _jobs, metadataFolder: _folder);
        return await Kit.GetExecutionAsync(id);
    }

    private static JsonElement ExcelStep(JsonElement execution) =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == "excel");

    private static string Csv(byte[] workbook)
    {
        var (csv, problem) = ExcelWorkbook.ToCsv(workbook);
        Assert.Null(problem);
        return csv!;
    }

    // Keeping templates -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Create_says_what_the_workbook_holds_and_every_role_reads_the_list()
    {
        var file = Workbook();
        var key = UniqueKey();
        var created = await CreateAsync(key, file);

        Assert.Equal(1, created.GetProperty("revision").GetInt32());
        Assert.Equal(file.Length, created.GetProperty("sizeBytes").GetInt32());
        using var viewer = fixture.Factory.CreateClientAs("dev.viewer");
        var read = (await viewer.GetFromJsonAsync<JsonElement>(Route)).EnumerateArray().Single(t => t.GetProperty("key").GetString() == key);
        var sheets = read.GetProperty("sheets").EnumerateArray().ToList();
        Assert.Equal(["Statement", "Summary"], sheets.Select(s => s.GetProperty("name").GetString()));
        Assert.Equal("lines", sheets[0].GetProperty("list").GetString());
        Assert.True(sheets[0].GetProperty("hasNotes").GetBoolean());
        Assert.Contains(sheets[0].GetProperty("placeholders").EnumerateArray(), p => p.GetString()!.Contains("customer.name", StringComparison.Ordinal));

        var audit = Assert.Single(await AuditAsync(key, "ExcelTemplateCreated"));
        Assert.Contains(DocumentKeys.Sha256Hex(file), audit, StringComparison.Ordinal);
        Assert.DoesNotContain("customer.name", audit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Create_lists_every_problem_of_a_workbook_it_cannot_fill()
    {
        var file = new ExcelTemplateSample().With("xl/worksheets/sheet1.xml", "SUM(Lines[Amount])", "SUM(C6:C6)").ToBytes();
        var errors = (await CreateAsync(UniqueKey(), file, HttpStatusCode.BadRequest)).GetProperty("errors").GetProperty("file");
        Assert.Contains(errors.EnumerateArray(), e => e.GetString()!.Contains("C2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Create_refuses_a_file_that_is_missing_too_large_or_not_a_workbook()
    {
        async Task<string> ProblemAsync(object body)
        {
            using var response = await _client.PostAsJsonAsync(Route, body);
            return (await ReadAsync(response, HttpStatusCode.BadRequest)).GetProperty("errors").GetProperty("file")[0].GetString()!;
        }

        Assert.Contains("Choose", await ProblemAsync(new { key = UniqueKey(), name = "A" }), StringComparison.Ordinal);
        Assert.Contains("base64", await ProblemAsync(new { key = UniqueKey(), name = "A", file = "not base64!" }), StringComparison.Ordinal);
        // One byte over the limit still fits the request, so the answer names the limit.
        Assert.Contains("1 MB", await ProblemAsync(new { key = UniqueKey(), name = "A", file = Convert.ToBase64String(new byte[(1024 * 1024) + 1]) }), StringComparison.Ordinal);
        Assert.NotEmpty(await ProblemAsync(new { key = UniqueKey(), name = "A", file = Convert.ToBase64String("not a workbook"u8) }));
    }

    [Fact]
    public async Task Create_refuses_a_taken_key_a_bad_key_and_an_empty_name()
    {
        var key = await CreateNewAsync();
        Assert.Equal("excel_template.key_taken", (await CreateAsync(key, Workbook(), HttpStatusCode.Conflict)).GetProperty("code").GetString());
        var errors = (await CreateAsync("Bad Key", Workbook(), HttpStatusCode.BadRequest, name: " ")).GetProperty("errors");
        Assert.True(errors.TryGetProperty("key", out _));
        Assert.True(errors.TryGetProperty("name", out _));
    }

    [Fact]
    public async Task Only_administrators_change_or_download_a_template()
    {
        var key = await CreateNewAsync();
        using var author = fixture.Factory.CreateClientAs("dev.workflow-author");
        using var create = await author.PostAsJsonAsync(Route, new { key = UniqueKey(), name = "A", file = "" });
        using var update = await author.PutAsJsonAsync($"{Route}/{key}", new { name = "A", revision = 1 });
        using var download = await author.GetAsync(new Uri($"{Route}/{key}/file", UriKind.Relative));
        using var deactivate = await author.PostAsync(new Uri($"{Route}/{key}/deactivate", UriKind.Relative), null);
        using var republish = await author.PostAsync(new Uri($"{Route}/{key}/republish", UriKind.Relative), null);
        Assert.All([create, update, download, deactivate, republish], r => Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode));
    }

    [Fact]
    public async Task Download_gives_back_the_current_file_byte_for_byte()
    {
        var key = await CreateNewAsync();
        var second = Workbook("Second {{customer.name}}");
        await UpdateAsync(key, second, 1);

        using var response = await _client.GetAsync(new Uri($"{Route}/{key}/file", UriKind.Relative));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ExcelWorkbook.ContentType, response.Content.Headers.ContentType!.MediaType);
        Assert.Equal($"{key}-2.xlsx", response.Content.Headers.ContentDisposition!.FileName);
        Assert.Equal(second, await response.Content.ReadAsByteArrayAsync());
        using var missing = await _client.GetAsync(new Uri($"{Route}/no-such-template/file", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Update_names_the_revision_it_replaces_and_the_same_file_is_not_a_new_one()
    {
        var key = await CreateNewAsync();
        var second = Workbook("Second {{customer.name}}");
        Assert.Equal(2, (await UpdateAsync(key, second, 1)).GetProperty("revision").GetInt32());
        Assert.Equal("excel_template.changed", (await UpdateAsync(key, Workbook(), 1, expected: HttpStatusCode.Conflict)).GetProperty("code").GetString());

        var renamed = await UpdateAsync(key, second, 2, name: "Statement");
        Assert.Equal(2, renamed.GetProperty("revision").GetInt32());
        Assert.Equal("Statement", renamed.GetProperty("name").GetString());

        Assert.Single(await AuditAsync(key, "ExcelTemplateReplaced"));
        Assert.Single(await AuditAsync(key, "ExcelTemplateRenamed"));
        // The first file is kept for the versions that froze it.
        Assert.Equal(2, await Kit.WithDbAsync(db => db.ExcelTemplateRevisions.CountAsync(r => db.ExcelTemplates.Any(t => t.Id == r.ExcelTemplateId && t.Key == key))));
    }

    // Filling them in runs ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_run_fills_the_template_and_later_steps_take_the_workbook()
    {
        var key = await CreateNewAsync();
        var done = await RunAsync(await Kit.PublishDefinitionAsync(Definition(key)));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var write = Assert.Single(_folder.Writes);
        Assert.Equal("statement-C-9.xlsx", write.FileName);
        var csv = Csv(write.Content);
        Assert.StartsWith($"Statement for {CustomerMarker}", csv, StringComparison.Ordinal);
        Assert.Contains("2026-12-01,Opening balance,1000.5", csv, StringComparison.Ordinal);
        Assert.Contains("2026-12-03,Transfer,75", csv, StringComparison.Ordinal);

        var document = Assert.Single(done.GetProperty("documents").EnumerateArray());
        Assert.Equal(DocumentKeys.Sha256Hex(write.Content), document.GetProperty("sha256").GetString());
        Assert.Equal("Archived", document.GetProperty("status").GetString());
        var result = ExcelStep(done).GetProperty("result");
        Assert.Equal(key, result.GetProperty("template").GetString());
        Assert.Equal(1, result.GetProperty("templateRevision").GetInt32());
        Assert.Equal(3, result.GetProperty("rows").GetInt32());
        Assert.DoesNotContain(CustomerMarker, result.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_missing_value_rejects_the_run_and_names_the_cell()
    {
        var done = await RunAsync(await Kit.PublishDefinitionAsync(Definition(await CreateNewAsync())), Data(withName: false));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("document.data_incomplete", done.GetProperty("failureCode").GetString());
        Assert.Equal("failed", ExcelStep(done).GetProperty("outputPort").GetString());
        Assert.Contains("A1", ExcelStep(done).GetProperty("result").GetProperty("issues").GetRawText(), StringComparison.Ordinal);
        Assert.Empty(done.GetProperty("documents").EnumerateArray());
        Assert.Empty(_folder.Writes);
    }

    [Fact]
    public async Task A_published_version_keeps_its_file_until_republished()
    {
        var key = await CreateNewAsync();
        var workflow = await Kit.PublishDefinitionAsync(Definition(key));
        var updated = await UpdateAsync(key, Workbook("Second {{customer.name}}"), 1);
        Assert.Equal((1, 1), (updated.GetProperty("workflows").GetInt32(), updated.GetProperty("outdated").GetInt32()));
        await RunAsync(workflow);
        Assert.StartsWith("Statement for", Csv(_folder.Writes[^1].Content), StringComparison.Ordinal);

        var republished = Assert.Single((await PostAsync($"{key}/republish")).GetProperty("workflows").EnumerateArray());
        Assert.Equal(2, republished.GetProperty("versionNumber").GetInt32());
        var done = await RunAsync(workflow);
        Assert.StartsWith("Second", Csv(_folder.Writes[^1].Content), StringComparison.Ordinal);
        Assert.Equal(2, ExcelStep(done).GetProperty("result").GetProperty("templateRevision").GetInt32());
        Assert.Equal(0, (await GetAsync(key)).GetProperty("outdated").GetInt32());
        Assert.Empty((await PostAsync($"{key}/republish")).GetProperty("workflows").EnumerateArray());

        var versions = await Kit.WithDbAsync(db => db.WorkflowVersions.Where(v => db.Workflows.Any(w => w.Id == v.WorkflowId && w.Key == workflow)).OrderBy(v => v.VersionNumber)
            .Select(v => new { v.Definition, v.ContentHash }).ToListAsync());
        Assert.Equal(versions[0], versions[1]);
        Assert.Single(await AuditAsync(key, "ExcelTemplateWorkflowsRepublished"));
    }

    [Fact]
    public async Task Publishing_records_the_template_and_its_hash()
    {
        var file = Workbook();
        var key = await CreateNewAsync(file);
        var workflow = await Kit.PublishDefinitionAsync(Definition(key));

        var id = await Kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == workflow).Select(w => w.Id).SingleAsync());
        var details = JsonDocument.Parse(Assert.Single(await AuditAsync(id.ToString(), "WorkflowPublished"))!).RootElement;
        var template = Assert.Single(details.GetProperty("excelSheets").EnumerateArray()).GetProperty("template");
        Assert.Equal(key, template.GetProperty("key").GetString());
        Assert.Equal(1, template.GetProperty("revision").GetInt32());
        Assert.Equal(DocumentKeys.Sha256Hex(file), template.GetProperty("sha256").GetString());
    }

    [Fact]
    public async Task A_deactivated_or_unknown_template_cannot_be_published_but_published_versions_keep_running()
    {
        var key = await CreateNewAsync();
        var workflow = await Kit.PublishDefinitionAsync(Definition(key));
        Assert.False((await PostAsync($"{key}/deactivate")).GetProperty("isActive").GetBoolean());

        Assert.Equal("Succeeded", (await RunAsync(workflow)).GetProperty("status").GetString());
        var inactive = await Assert.ThrowsAnyAsync<Exception>(() => Kit.PublishDefinitionAsync(Definition(key)));
        Assert.Contains("excel.template_inactive", inactive.Message, StringComparison.Ordinal);
        var unknown = await Assert.ThrowsAnyAsync<Exception>(() => Kit.PublishDefinitionAsync(Definition("no-such-template")));
        Assert.Contains("excel.template_unknown", unknown.Message, StringComparison.Ordinal);
        Assert.Equal("excel_template.inactive", (await PostAsync($"{key}/republish", HttpStatusCode.Conflict)).GetProperty("code").GetString());

        Assert.True((await PostAsync($"{key}/activate")).GetProperty("isActive").GetBoolean());
        await PostAsync("no-such-template/activate", HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_test_run_uses_the_current_file()
    {
        var key = await CreateNewAsync();
        var workflow = await Kit.PublishDefinitionAsync(Definition(key));
        await UpdateAsync(key, Workbook("Second {{customer.name}}"), 1);

        var workflowId = await Kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == workflow).Select(w => w.Id).SingleAsync());
        using var start = await _client.PostAsJsonAsync($"/api/v1/workflows/{workflowId}/test-runs", new JsonObject { ["data"] = Data() });
        var id = (await ReadAsync(start, HttpStatusCode.Accepted)).GetProperty("executionId").GetGuid();
        await Kit.RunEngineAsync(id, _printer, _store, _jobs, metadataFolder: _folder);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal(2, ExcelStep(done).GetProperty("result").GetProperty("templateRevision").GetInt32());
        Assert.Empty(_folder.Writes);
    }

    [Fact]
    public async Task A_file_that_is_not_the_one_published_fails_the_run()
    {
        var key = await CreateNewAsync();
        var workflow = await Kit.PublishDefinitionAsync(Definition(key));
        // Only a change made directly in the database can do this: Verso never updates a revision.
        await Kit.WithDbAsync(db => db.ExcelTemplateRevisions.Where(r => db.ExcelTemplates.Any(t => t.Id == r.ExcelTemplateId && t.Key == key))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Content, new byte[] { 1, 2, 3 })));

        var done = await RunAsync(workflow);

        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal("excel.template_unavailable", done.GetProperty("failureCode").GetString());
        Assert.Empty(_jobs.Scheduled);
        Assert.Empty(_folder.Writes);
    }
}
