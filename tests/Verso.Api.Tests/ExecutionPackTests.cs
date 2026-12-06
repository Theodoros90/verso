using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Verso.Application;
using Verso.Application.Executions;
using Verso.Application.Uploads;
using Verso.Infrastructure.Persistence;

namespace Verso.Api.Tests;

/// <summary>
/// The Assemble document pack step in a real run (ADR 0035): the documents the run generated earlier (and, when asked, the file it started with) become
/// one ZIP package or one combined PDF, which Archive then stores; nothing to pack ends the run Rejected; a step saved before stays simulated.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class ExecutionPackTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _printer = new();
    private readonly FakePdfCombiner _combiner = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    private static JsonObject Pack(string format = "zip", bool received = false, string? mode = "real") =>
        mode is null
            ? new JsonObject { ["name"] = "Agreement pack", ["files"] = "agreement.pdf\nterms.pdf", ["format"] = format, ["filename"] = $"agreement-pack.{format}" }
            : new JsonObject { ["mode"] = mode, ["name"] = "Agreement pack", ["received"] = received, ["format"] = format, ["filename"] = $"{{{{invoice.number}}}}-pack.{format}" };

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private static List<string> EntryNames(byte[] zip)
    {
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        return archive.Entries.Select(e => e.FullName).ToList();
    }

    private static JsonElement Step(JsonElement execution, string nodeId) =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId);

    [Fact]
    public async Task WordAndPdf_BecomeOneArchivedZip_InTheOrderTheyWereMade()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(docxEditing: "allow", packConfig: Pack());
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);

        await Kit.RunEngineAsync(id, _printer, _store, _jobs, combiner: _combiner);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal(0, _combiner.Calls);
        var pack = Assert.Single(done.GetProperty("documents").EnumerateArray(), d => d.GetProperty("nodeId").GetString() == "pack");
        Assert.Equal("INV-2026-003901-pack.zip", pack.GetProperty("fileName").GetString());
        Assert.Equal("application/zip", pack.GetProperty("contentType").GetString());
        Assert.Equal("Archived", pack.GetProperty("status").GetString());

        var archived = Assert.Single(_store.Files("archive"));
        Assert.EndsWith(".zip", archived);
        Assert.Equal(["INV-2026-003901.docx", "INV-2026-003901-copy.pdf"], EntryNames(await File.ReadAllBytesAsync(archived)));

        var result = Step(done, "pack").GetProperty("result");
        Assert.Equal("real", result.GetProperty("mode").GetString());
        Assert.Equal("zip", result.GetProperty("format").GetString());
        Assert.Equal(2, result.GetProperty("documents").GetInt32());
        Assert.Equal(0, result.GetProperty("skipped").GetInt32());
        Assert.Equal(0, result.GetProperty("received").GetInt32());
    }

    [Fact]
    public async Task PdfPack_JoinsOnlyThePdfs_AndCountsTheRestAsSkipped()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(docxEditing: "allow", packConfig: Pack(format: "pdf"));
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);

        await Kit.RunEngineAsync(id, _printer, _store, _jobs, combiner: _combiner);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal(["INV-2026-003901-copy.pdf"], _combiner.LastTitles);
        Assert.Equal(true, _combiner.LastBookmarks);
        var pack = Assert.Single(done.GetProperty("documents").EnumerateArray(), d => d.GetProperty("nodeId").GetString() == "pack");
        Assert.Equal("INV-2026-003901-pack.pdf", pack.GetProperty("fileName").GetString());
        Assert.Equal("application/pdf", pack.GetProperty("contentType").GetString());
        var result = Step(done, "pack").GetProperty("result");
        Assert.Equal(1, result.GetProperty("documents").GetInt32());
        Assert.Equal(1, result.GetProperty("skipped").GetInt32());
        Assert.Equal(1, result.GetProperty("pages").GetInt32());
    }

    [Fact]
    public async Task AStepSavedBefore_StaysSimulated()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(packConfig: Pack(mode: null));
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);

        await Kit.RunEngineAsync(id, _printer, _store, _jobs, combiner: _combiner);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.DoesNotContain(done.GetProperty("documents").EnumerateArray(), d => d.GetProperty("nodeId").GetString() == "pack");
        var result = Step(done, "pack").GetProperty("result");
        Assert.True(result.GetProperty("simulated").GetBoolean());
        Assert.False(result.GetProperty("assembled").GetBoolean());
    }

    // --- Runs started by a File upload ---

    private sealed class Operator : ICurrentUser
    {
        public string Id => "synthetic.operator";
        public string Name => "Synthetic Operator";
        public IReadOnlyCollection<string> Roles => [Verso.Application.Roles.Operator];
    }

    /// <summary>File upload → pack → archive.</summary>
    private static JsonObject UploadThenPack(JsonObject pack) => new()
    {
        ["nodes"] = new JsonArray(
            new JsonObject
            {
                ["id"] = "trigger", ["type"] = "file-upload", ["title"] = "File upload", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
                ["config"] = new JsonObject { ["accept"] = "PDF, TXT", ["maxSize"] = "1mb", ["who"] = "staff" },
            },
            new JsonObject { ["id"] = "pack", ["type"] = "assemble-pack", ["title"] = "Assemble document pack", ["position"] = new JsonObject { ["x"] = 260, ["y"] = 80 }, ["config"] = pack },
            JsonNode.Parse("""{ "id": "archive", "type": "archive", "title": "Archive", "position": { "x": 520, "y": 80 }, "config": { "folderPattern": "packs", "retention": "7y", "metadata": [] } }""")),
        ["edges"] = new JsonArray(
            JsonNode.Parse("""{ "id": "e1", "source": "trigger", "sourcePort": "out", "target": "pack", "targetPort": "in" }"""),
            JsonNode.Parse("""{ "id": "e2", "source": "pack", "sourcePort": "success", "target": "archive", "targetPort": "in" }""")),
    };

    private async Task<Guid> UploadAsync(string key, string fileName, byte[] content)
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<VersoDbContext>();
        var user = new Operator();
        var service = new UploadService(db, new ExecutionService(db, _jobs, user, TimeProvider.System, NullLogger<ExecutionService>.Instance),
            user, TimeProvider.System, Options.Create(new UploadOptions()), NullLogger<UploadService>.Instance);
        var result = await service.AcceptAsync(key, fileName, content, null, CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value!.Execution.ExecutionId;
    }

    [Fact]
    public async Task TheReceivedFile_GoesIntoTheZip_WhenAsked()
    {
        var pack = Pack(received: true);
        pack["filename"] = "evidence-pack.zip";
        var key = await Kit.PublishDefinitionAsync(UploadThenPack(pack));
        var id = await UploadAsync(key, "evidence.txt", Encoding.UTF8.GetBytes("Synthetic evidence"));

        await Kit.RunEngineAsync(id, _printer, _store, _jobs, combiner: _combiner);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var result = Step(done, "pack").GetProperty("result");
        Assert.Equal(1, result.GetProperty("received").GetInt32());
        Assert.Equal(1, result.GetProperty("documents").GetInt32());
        var stored = Assert.Single(_store.Files("archive"));
        using var archive = new ZipArchive(new MemoryStream(await File.ReadAllBytesAsync(stored)), ZipArchiveMode.Read);
        var entry = Assert.Single(archive.Entries);
        Assert.Equal("evidence.txt", entry.FullName);
        using var reader = new StreamReader(entry.Open());
        Assert.Equal("Synthetic evidence", await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task NothingToPack_EndsTheRunRejected()
    {
        var key = await Kit.PublishDefinitionAsync(UploadThenPack(Pack(received: false)));
        var id = await UploadAsync(key, "evidence.txt", Encoding.UTF8.GetBytes("Synthetic evidence"));

        await Kit.RunEngineAsync(id, _printer, _store, _jobs, combiner: _combiner);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("pack.invalid", done.GetProperty("failureCode").GetString());
        var issue = Step(done, "pack").GetProperty("result").GetProperty("issues")[0];
        Assert.Equal("pack.no_documents", issue.GetProperty("code").GetString());
    }
}
