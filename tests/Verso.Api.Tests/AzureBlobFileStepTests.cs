using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Verso.Application;
using Verso.Application.Connections;
using Verso.Application.Documents;
using Verso.Application.Executions;
using Verso.Application.Mail;
using Verso.Application.Mailboxes;
using Verso.Application.AzureBlob;
using Verso.Application.Uploads;
using Verso.Infrastructure.Persistence;

namespace Verso.Api.Tests;

/// <summary>The Get Azure Blob file step in real runs (ADR 0098, stage 2) against a fake Azure Blob Storage. Synthetic data only; nothing is ever contacted.</summary>
[Collection(ApiTestGroup.Name)]
public sealed class AzureBlobFileStepTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private const string Pdf = "%PDF-1.7 synthetic contract";
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly string _folder = $"contracts-{Guid.NewGuid():N}";
    private readonly FakeAzureBlob _server = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private readonly FakeAiExtract _model = new() { Result = FakeAiExtract.Answer("""{ "number": "C-77" }"""), PdfText = "Contract number: C-77" };
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    /// <summary>The API host's own store, so the review endpoint reads what the Worker stored.</summary>
    private IDocumentStore Store => fixture.Factory.Services.GetRequiredService<IDocumentStore>();

    public void Dispose() => _client.Dispose();

    private sealed class Operator : ICurrentUser
    {
        public string Id => "synthetic.operator";
        public string Name => "Synthetic Operator";
        public IReadOnlyCollection<string> Roles => [Verso.Application.Roles.Operator];
    }

    private async Task<string> ConnectionAsync(bool allowReading = true)
    {
        var key = $"ab-{Guid.NewGuid():N}"[..20];
        using var response = await _client.PostAsJsonAsync("/api/v1/azure-blob-connections", new
        {
            key, name = "Bank " + key, tenantId = "11111111-1111-1111-1111-111111111111", clientId = "22222222-2222-2222-2222-222222222222", account = "bankdocuments",
            containers = new[] { FakeAzureBlob.Container }, clientSecret = "azure-secret-not-real-0123", allowReading,
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return key;
    }

    private static JsonObject Node(string id, string type, JsonNode config, int x) => new()
    {
        ["id"] = id, ["type"] = type, ["title"] = "Step " + id, ["position"] = new JsonObject { ["x"] = x, ["y"] = 80 }, ["config"] = config,
    };

    private static JsonObject Edge(string from, string port, string to) => new()
    {
        ["id"] = $"{from}-{port}-{to}", ["source"] = from, ["sourcePort"] = port, ["target"] = to, ["targetPort"] = "in",
    };

    private static JsonObject ApiTrigger() => Node("trigger", "api-trigger", JsonNode.Parse("""{ "path": "/hooks/contracts", "auth": "hmac-sha256" }""")!, 0);

    private JsonObject Get(string connection, string accept = "PDF, CSV, DAT") => Node("get", "get-azure-blob-file", new JsonObject
    {
        ["connection"] = connection, ["container"] = FakeAzureBlob.Container, ["path"] = _folder + "/{{contract.file}}",
        ["accept"] = accept, ["maxSize"] = "1mb", ["resultName"] = "contract",
    }, 260);

    private static JsonObject IfFilled(string field) => Node("done", "if-else", new JsonObject
    {
        ["conditions"] = new JsonArray(new JsonObject { ["join"] = "and", ["field"] = field, ["op"] = "is-not-empty", ["compare"] = "value", ["value"] = "" }),
        ["yesLabel"] = "Yes", ["noLabel"] = "No",
    }, 1000);

    private static JsonObject Extract() => Node("extract", "ai-extract", new JsonObject
    {
        ["connection"] = "model-server", ["model"] = "qwen2.5:7b", ["source"] = "azure-blob", ["azureBlobFile"] = "contract",
        ["fields"] = "number: text required", ["resultName"] = "extracted", ["timeoutSeconds"] = 30,
    }, 520);

    private static JsonObject Definition(JsonObject[] nodes, params JsonObject[] edges) => new()
    {
        ["nodes"] = new JsonArray([.. nodes]), ["edges"] = new JsonArray([.. edges]),
    };

    private static JsonObject Data(string file) => new() { ["contract"] = new JsonObject { ["file"] = file } };

    private async Task RunAsync(Guid id)
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var fetch = new AzureBlobFileFetch(scope.ServiceProvider.GetRequiredService<VersoDbContext>(), fixture.Factory.Services.GetRequiredService<ISecretProtector>(), _server);
        await Kit.RunEngineAsync(id, new FakePdfPrinter(), Store, _jobs, aiExtract: _model, azureBlob: fetch);
    }

    private static JsonElement Step(JsonElement execution, string nodeId) =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId);

    private Task<List<string>> AuditAsync(string action, string contains) =>
        Kit.WithDbAsync(db => db.AuditEntries.AsNoTracking().Where(a => a.Action == action && (a.EntityId == contains || a.Details!.Contains(contains))).Select(a => a.Details ?? "").ToListAsync());

    /// <summary>Submits to trigger → get → done and runs it once.</summary>
    private async Task<(Guid Id, JsonElement Run)> GetOnlyAsync(string file, string? connection = null, string accept = "PDF, CSV, DAT")
    {
        connection ??= await ConnectionAsync();
        var key = await Kit.PublishDefinitionAsync(Definition([ApiTrigger(), Get(connection, accept), IfFilled("contract.name")], Edge("trigger", "out", "get"), Edge("get", "found", "done")));
        var id = await Kit.SubmitNewAsync(key, Data(file));
        await RunAsync(id);
        return (id, await Kit.GetExecutionAsync(id));
    }

    [Fact]
    public async Task A_PDF_becomes_the_runs_document_and_only_its_size_and_hash_are_audited()
    {
        _server.Add(_folder, "secret-name.pdf", Pdf);
        var connection = await ConnectionAsync();
        var archive = Node("archive", "archive", JsonNode.Parse("""{ "folderPattern": "contracts", "retention": "7y", "metadata": [ { "key": "File", "value": "{{contract.name}}" } ] }""")!, 520);
        var key = await Kit.PublishDefinitionAsync(Definition([ApiTrigger(), Get(connection), archive], Edge("trigger", "out", "get"), Edge("get", "found", "archive")));
        var id = await Kit.SubmitNewAsync(key, Data("secret-name.pdf"));
        await RunAsync(id);

        var run = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", run.GetProperty("status").GetString());
        var result = Step(run, "get").GetProperty("result");
        Assert.Equal(("secret-name.pdf", Pdf.Length), (result.GetProperty("fileName").GetString(), result.GetProperty("size").GetInt32()));
        var document = await Kit.WithDbAsync(db => db.Documents.AsNoTracking().SingleAsync(d => d.ExecutionId == id));
        Assert.Equal(("get", "secret-name.pdf", result.GetProperty("sha256").GetString()), (document.NodeId, document.FileName, document.Sha256));
        Assert.Equal(1, await Kit.WithDbAsync(db => db.ArchiveRecords.CountAsync(a => a.DocumentId == document.Id)));
        Assert.Equal([_folder + "/secret-name.pdf"], _server.Found);

        var audit = Assert.Single(await AuditAsync("AzureBlobFileFetched", id.ToString()));
        Assert.Contains(document.Sha256, audit, StringComparison.Ordinal);
        Assert.Contains(connection, audit, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-name", audit, StringComparison.Ordinal);
        Assert.Contains(await AuditAsync("WorkflowPublished", _folder), d => d.Contains("azureBlobReads", StringComparison.Ordinal) && d.Contains(_folder + "/{{contract.file}}", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("rates.csv", "number,total\nC-77,10\n", "csv", "utf-8")]
    [InlineData("legacy.dat", "number,total\nΓ-77,10\n", "csv", "windows-1253")]
    public async Task A_text_files_content_can_be_parsed(string name, string text, string format, string encoding)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        _server.Add(_folder, name, Encoding.GetEncoding(encoding).GetBytes(text));
        var parse = Node("parse", "parse", new JsonObject { ["source"] = "contract.content", ["format"] = format, ["encoding"] = encoding, ["recordPath"] = "", ["numbers"] = true }, 520);
        var key = await Kit.PublishDefinitionAsync(Definition([ApiTrigger(), Get(await ConnectionAsync()), parse, IfFilled("number")],
            Edge("trigger", "out", "get"), Edge("get", "found", "parse"), Edge("parse", "success", "done")));
        var id = await Kit.SubmitNewAsync(key, Data(name));
        await RunAsync(id);

        var run = await Kit.GetExecutionAsync(id);
        Assert.Equal("yes", Step(run, "done").GetProperty("outputPort").GetString());
        Assert.Equal(0, await Kit.WithDbAsync(db => db.Documents.CountAsync(d => d.ExecutionId == id))); // only a PDF is the run's document
    }

    [Theory]
    [InlineData(300_000, "yes")] // two bytes a letter, but one character of data each
    [InlineData(1_000_000, "no")] // over the data limit: the file is there, its text isn't
    public async Task A_files_text_is_added_while_the_data_stays_within_its_limit(int letters, string port)
    {
        _server.Add(_folder, "greek.csv", new string('α', letters));
        var get = Get(await ConnectionAsync());
        get["config"]!["maxSize"] = "10mb";
        var key = await Kit.PublishDefinitionAsync(Definition([ApiTrigger(), get, IfFilled("contract.content")], Edge("trigger", "out", "get"), Edge("get", "found", "done")));
        var id = await Kit.SubmitNewAsync(key, Data("greek.csv"));
        await RunAsync(id);
        Assert.Equal(port, Step(await Kit.GetExecutionAsync(id), "done").GetProperty("outputPort").GetString());
    }

    [Fact]
    public async Task No_file_at_the_path_takes_not_found()
    {
        _server.Add(_folder, "Missing.pdf", Pdf); // capitals make it another file
        var (_, run) = await GetOnlyAsync("missing.pdf");
        Assert.Equal(("Succeeded", "not-found"), (run.GetProperty("status").GetString(), Step(run, "get").GetProperty("outputPort").GetString()));
    }

    [Theory]
    [InlineData("a.docx", "upload.type_not_allowed")]
    [InlineData("big.csv", "upload.too_large")]
    [InlineData("old.csv", "azureblob.archived")]
    [InlineData("log.csv", "azureblob.kind_unsupported")]
    [InlineData("fake.pdf", "upload.content_mismatch")]
    [InlineData("../a.csv", "azureblob.value_invalid")]
    [InlineData("..", "azureblob.value_invalid")]
    [InlineData("", "azureblob.value_invalid")]
    public async Task A_path_or_file_that_can_not_be_used_ends_the_run_as_rejected(string file, string code)
    {
        _server.Add(_folder, "a.docx", "x");
        _server.Add(_folder, "big.csv", new string('a', 1_100_000));
        _server.Add(_folder, "old.csv", "a,b\n", archived: true);
        _server.Add(_folder, "log.csv", "a,b\n", block: false);
        _server.Add(_folder, "fake.pdf", "not a pdf");
        var (id, run) = await GetOnlyAsync(file);

        Assert.Equal(("Rejected", "data.azureblob_invalid"), (run.GetProperty("status").GetString(), run.GetProperty("failureCode").GetString()));
        Assert.Equal(code, Assert.Single(Step(run, "get").GetProperty("result").GetProperty("issues").EnumerateArray()).GetProperty("code").GetString());
        Assert.Equal(file == "fake.pdf" ? ["fake.pdf"] : [], _server.Read); // only the content check needs the file itself
        Assert.Equal(code == "azureblob.value_invalid" ? 0 : 1, _server.Opened.Count);
        Assert.Empty(await AuditAsync("AzureBlobFileFetched", id.ToString()));
    }

    [Fact]
    public async Task Without_the_reading_switch_the_run_fails_and_nothing_connects()
    {
        _server.Add(_folder, "a.pdf", Pdf);
        var (_, run) = await GetOnlyAsync("a.pdf", await ConnectionAsync(allowReading: false));
        Assert.Equal(("Failed", "azureblob.reading_not_allowed"), (run.GetProperty("status").GetString(), run.GetProperty("failureCode").GetString()));
        Assert.Empty(_server.Opened);
    }

    [Theory]
    [InlineData("azureblob.file_not_found", "Succeeded", "not-found")] // removed since it was found
    [InlineData("azureblob.archived", "Rejected", "failed")]
    [InlineData("azureblob.access_denied", "Failed", null)]
    public async Task What_happens_when_the_download_fails(string code, string status, string? port)
    {
        _server.Add(_folder, "a.pdf", Pdf);
        _server.ReadFails["a.pdf"] = new AzureBlobException(code);
        var (_, run) = await GetOnlyAsync("a.pdf");
        Assert.Equal((status, port), (run.GetProperty("status").GetString(), Step(run, "get").GetProperty("outputPort").GetString()));
        Assert.Empty(_jobs.Scheduled);
    }

    [Fact]
    public async Task A_retry_waits_as_long_as_Azure_asked_and_a_file_replaced_meanwhile_is_asked_for_again()
    {
        _server.Add(_folder, "a.pdf", Pdf);
        _server.ReadFails["a.pdf"] = new AzureBlobException("azureblob.throttled", TimeSpan.FromMinutes(7));
        var (id, _) = await GetOnlyAsync("a.pdf");
        Assert.Equal((id, TimeSpan.FromMinutes(7)), Assert.Single(_jobs.Scheduled));

        _server.ReadFails["a.pdf"] = new AzureBlobException("azureblob.file_changed");
        await RunAsync(id);
        Assert.Equal(TimeSpan.FromSeconds(10), _jobs.Scheduled.Last().Delay); // no time given: Verso's own wait before the third attempt
    }

    [Fact]
    public async Task A_resumed_run_uses_the_stored_copy_and_the_model_reads_the_fetched_file()
    {
        _server.Add(_folder, "a.pdf", Pdf);
        var archive = Node("archive", "archive", JsonNode.Parse("""{ "folderPattern": "contracts", "retention": "7y", "metadata": [ { "key": "File", "value": "{{contract.name}}" } ] }""")!, 780);
        var key = await Kit.PublishDefinitionAsync(Definition([ApiTrigger(), Get(await ConnectionAsync()), Extract(), archive],
            Edge("trigger", "out", "get"), Edge("get", "found", "extract"), Edge("extract", "extracted", "archive")));
        var id = await Kit.SubmitNewAsync(key, Data("a.pdf"));
        _model.Failure = AiExtractResult.Failure("api.unauthorized", retryable: false);
        await RunAsync(id);
        Assert.Equal("Failed", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());

        _model.Failure = null;
        _server.Add(_folder, "a.pdf", Pdf + " changed since", version: "2");
        using (var retry = await _client.PostAsync(new Uri($"/api/v1/executions/{id}/retry", UriKind.Relative), null))
        {
            Assert.True(retry.IsSuccessStatusCode);
        }

        await RunAsync(id);
        var run = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", run.GetProperty("status").GetString());
        Assert.Equal("C-77", Step(run, "extract").GetProperty("result").GetProperty("fields").GetProperty("number").GetString());
        Assert.Equal(["a.pdf"], _server.Read); // fetched once
        Assert.Contains("C-77", _model.Requests[^1].DocumentText, StringComparison.Ordinal);
        Assert.Equal(1, await Kit.WithDbAsync(db => db.ArchiveRecords.CountAsync(a => db.Documents.Any(d => d.Id == a.DocumentId && d.ExecutionId == id))));
    }

    [Fact]
    public async Task A_review_shows_the_fetched_file_and_not_the_uploaded_one()
    {
        _server.Add(_folder, "a.pdf", Pdf);
        _model.Result = FakeAiExtract.Answer("""{ "number": null }"""); // needs a person
        var trigger = Node("trigger", "file-upload", JsonNode.Parse("""{ "accept": "TXT", "maxSize": "1mb", "who": "staff" }""")!, 0);
        var get = Get(await ConnectionAsync());
        get["config"]!["path"] = _folder + "/a.pdf";
        var review = Node("review", "human-review", JsonNode.Parse("""{ "field": "extracted", "reviewer": "operator", "escalateAfter": "24h" }""")!, 780);
        var key = await Kit.PublishDefinitionAsync(Definition([trigger, get, Extract(), review, IfFilled("extracted.number")],
            Edge("trigger", "out", "get"), Edge("get", "found", "extract"), Edge("extract", "extracted", "done"), Edge("extract", "needs-review", "review"), Edge("review", "approved", "done")));

        Guid id;
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<VersoDbContext>();
            var user = new Operator();
            var uploads = new UploadService(db, new ExecutionService(db, _jobs, user, TimeProvider.System, NullLogger<ExecutionService>.Instance),
                user, TimeProvider.System, Options.Create(new UploadOptions()), NullLogger<UploadService>.Instance);
            var accepted = await uploads.AcceptAsync(key, "note.txt", Encoding.UTF8.GetBytes("the uploaded note"), null, CancellationToken.None);
            id = accepted.Value!.Execution.ExecutionId;
        }

        await RunAsync(id);
        Assert.Equal("AwaitingApproval", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());

        using var reviewer = fixture.Factory.CreateClientAs("dev.operator");
        using var response = await reviewer.GetAsync(new Uri($"/api/v1/executions/{id}/reviews/review/document", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal(Pdf, await response.Content.ReadAsStringAsync());
    }
}
