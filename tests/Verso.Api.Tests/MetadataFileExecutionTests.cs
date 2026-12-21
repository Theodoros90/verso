using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Executions;
using Verso.Application.Sftp;
using Verso.Domain.Executions;

namespace Verso.Api.Tests;

/// <summary>
/// The Write metadata file step in a real run (ADR 0046, engine side): the XML is filled from the run data with every value encoded and goes once to the
/// SFTP service or the local writer under a temporary name derived from the run; a value or file name the data can't make, or a file already there,
/// rejects the run; trouble before the rename is retried; anything after it (or a crash mid-write) is an unknown outcome, never retried; a succeeded
/// write is never repeated on resume. The server and the folder are fakes; the real folder is covered by LocalMetadataFolderWriterTests.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class MetadataFileExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private const string Xml = """<?xml version="1.0" encoding="UTF-8"?><document><id>{{invoice.number}}</id><customer ref="{{customer.vatNumber}}">{{customer.name}}</customer><file name="{{verso.document.fileName}}" sha256="{{verso.document.sha256}}" run="{{verso.executionId}}"/></document>""";

    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _printer = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private readonly FakeSftpUpload _sftp = new();
    private readonly FakeMetadataFolderWriter _folder = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private static JsonObject Sftp(string xml = Xml, string fileName = "{{invoice.number}}.xml", string ifExists = "fail") => new()
    {
        ["target"] = "sftp", ["connection"] = "print-house", ["folder"] = "/in/meta", ["fileName"] = fileName, ["ifExists"] = ifExists, ["xml"] = xml,
    };

    private static JsonObject Folder(string fileName = "{{invoice.number}}.xml", string ifExists = "fail") => new()
    {
        ["target"] = "folder", ["location"] = "dms-inbox", ["folder"] = "invoices/2026", ["fileName"] = fileName, ["ifExists"] = ifExists, ["xml"] = Xml,
    };

    private static JsonElement Step(JsonElement execution, string nodeId = "meta") =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId);

    private Task RunEngineAsync(Guid id, CancellationToken ct = default) => Kit.RunEngineAsync(id, _printer, _store, _jobs, sftp: _sftp, metadataFolder: _folder, ct: ct);

    private async Task<(Guid Id, JsonElement Done)> RunAsync(JsonObject config, JsonNode? data = null)
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(metadataConfig: config);
        var id = await Kit.SubmitNewAsync(key, data ?? ExecutionTestKit.Sample);
        await RunEngineAsync(id);
        return (id, await Kit.GetExecutionAsync(id));
    }

    private static JsonNode WithCustomerName(string name)
    {
        var data = ExecutionTestKit.Sample;
        data["customer"]!["name"] = name;
        return data;
    }

    private int Calls => _sftp.CallCount + _folder.Writes.Count;

    private Task<List<string>> EventTypesAsync(Guid id) =>
        Kit.WithDbAsync(db => db.ExecutionEvents.Where(e => e.ExecutionId == id).OrderBy(e => e.Id).Select(e => e.Type).ToListAsync());

    private Task<List<string?>> WriteAuditAsync(Guid id) =>
        Kit.WithDbAsync(db => db.AuditEntries.Where(a => a.EntityId == id.ToString() && a.Action == "MetadataFileWritten").Select(a => a.Details).ToListAsync());

    private async Task AssertFailedWithoutRetryAsync(Guid id, JsonElement done, string code)
    {
        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal(code, done.GetProperty("failureCode").GetString());
        Assert.Equal("Failed", Step(done).GetProperty("status").GetString());
        Assert.Empty(_jobs.Scheduled);
        Assert.DoesNotContain(ExecutionEventTypes.RetryScheduled, await EventTypesAsync(id));
        Assert.Equal("Pending", Step(done, "archive").GetProperty("status").GetString());
        Assert.Empty(await WriteAuditAsync(id));
    }

    [Fact]
    public async Task Writes_the_filled_in_xml_once_to_the_sftp_service()
    {
        var (id, done) = await RunAsync(Sftp());

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var (connection, plan) = Assert.Single(_sftp.Requests);
        Assert.Equal("print-house", connection);
        Assert.Equal("/in/meta", plan.Folder);
        Assert.Equal("INV-2026-003901.xml", plan.FileName);
        Assert.Equal(UploadSftpStep.TempName(id, "meta", 0), plan.TempName);
        Assert.False(plan.Overwrite);
        Assert.False(plan.Content.AsSpan().StartsWith(Encoding.UTF8.GetPreamble())); // UTF-8 without a byte-order mark
        var xml = XDocument.Parse(Encoding.UTF8.GetString(plan.Content)).Root!;
        Assert.Equal("INV-2026-003901", xml.Element("id")!.Value);
        Assert.Equal("CY99887766K", xml.Element("customer")!.Attribute("ref")!.Value);
        Assert.Equal("INV-2026-003901.pdf", xml.Element("file")!.Attribute("name")!.Value);
        Assert.Equal(id.ToString("D"), xml.Element("file")!.Attribute("run")!.Value);
        Assert.Matches("^[0-9a-f]{64}$", xml.Element("file")!.Attribute("sha256")!.Value);
        Assert.Equal("Succeeded", Step(done, "archive").GetProperty("status").GetString());

        var step = Step(done);
        Assert.Equal("written", step.GetProperty("outputPort").GetString());
        var result = step.GetProperty("result");
        Assert.Equal(["target", "key", "folder", "fileName", "format", "sizeBytes", "sha256", "replaced", "durationMs"], result.EnumerateObject().Select(p => p.Name));
        Assert.Equal("xml", result.GetProperty("format").GetString()); // a step saved without a format writes XML
        Assert.Equal(plan.Content.Length, result.GetProperty("sizeBytes").GetInt32());
        Assert.DoesNotContain("Kestrel", step.GetRawText(), StringComparison.Ordinal); // no value of the file in the result

        var audit = Assert.Single(await WriteAuditAsync(id));
        using var details = JsonDocument.Parse(audit!);
        Assert.Equal(["executionId", "nodeId", "iteration", "target", "key", "folder", "fileName", "format", "sizeBytes", "sha256", "replaced"], details.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.DoesNotContain("Kestrel", audit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Writes_a_json_file_with_values_as_json_and_the_format_in_the_result()
    {
        var config = Sftp(fileName: "{{invoice.number}}.json");
        config["format"] = "json";
        config["json"] = """{ "id": "{{invoice.number}}", "customer": {{customer.name}}, "size": {{verso.document.sizeBytes}} }""";
        var (_, done) = await RunAsync(config, WithCustomerName("Smith \"& Sons\""));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var (_, plan) = Assert.Single(_sftp.Requests);
        Assert.Equal("INV-2026-003901.json", plan.FileName);
        var json = JsonDocument.Parse(plan.Content).RootElement;
        Assert.Equal("INV-2026-003901", json.GetProperty("id").GetString());
        Assert.Equal("Smith \"& Sons\"", json.GetProperty("customer").GetString());
        Assert.Equal(JsonValueKind.Number, json.GetProperty("size").ValueKind);
        Assert.Equal("json", Step(done).GetProperty("result").GetProperty("format").GetString());
    }

    [Fact]
    public async Task Writes_a_csv_file_to_the_local_location_with_quoted_values()
    {
        var config = Folder(fileName: "{{invoice.number}}.csv");
        config["format"] = "csv";
        config["separator"] = ";";
        config["csv"] = "id;customer\n{{invoice.number}};{{customer.name}}";
        var (_, done) = await RunAsync(config, WithCustomerName("Smith; Sons"));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var write = Assert.Single(_folder.Writes);
        Assert.Equal("INV-2026-003901.csv", write.FileName);
        Assert.Equal("id;customer\r\nINV-2026-003901;\"Smith; Sons\"\r\n", Encoding.UTF8.GetString(write.Content));
    }

    [Fact]
    public async Task A_text_value_with_a_line_break_rejects_the_run_and_writes_nothing()
    {
        var config = Folder(fileName: "{{invoice.number}}.ctl");
        config["format"] = "text";
        config["text"] = "CUSTOMER={{customer.name}}";
        var (_, done) = await RunAsync(config, WithCustomerName("Kestrel\nINJECTED=1"));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal(0, Calls);
        Assert.Contains("metadata.character_invalid", Step(done).GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("INJECTED", done.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Writes_to_a_local_location_with_the_trimmed_sub_folder()
    {
        _folder.Replaced = false;

        var (id, done) = await RunAsync(Folder());

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal(0, _sftp.CallCount);
        var write = Assert.Single(_folder.Writes);
        Assert.Equal("dms-inbox", write.Location);
        Assert.Equal("invoices/2026", write.SubFolder);
        Assert.Equal("INV-2026-003901.xml", write.FileName);
        Assert.Equal(UploadSftpStep.TempName(id, "meta", 0), write.TempName);
        Assert.Equal("folder", Step(done).GetProperty("result").GetProperty("target").GetString());
        Assert.Single(await WriteAuditAsync(id));
    }

    [Fact]
    public async Task Values_are_encoded_so_they_cannot_change_the_structure()
    {
        const string name = "A & B </customer><evil a=\"1\"/> 'x' \"y\"";

        var (_, done) = await RunAsync(Sftp(), WithCustomerName(name));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var text = Encoding.UTF8.GetString(Assert.Single(_sftp.Requests).Plan.Content);
        var root = XDocument.Parse(text).Root!;
        Assert.Null(root.Element("evil"));
        Assert.Equal(name, root.Element("customer")!.Value);
        Assert.DoesNotContain("<evil", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_file_name_takes_the_documents_name_with_xml_and_overwrite_is_passed_on()
    {
        _sftp.Replaced = true;

        var (_, done) = await RunAsync(Sftp(fileName: "", ifExists: "overwrite"));

        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        var plan = Assert.Single(_sftp.Requests).Plan;
        Assert.EndsWith(".xml", plan.FileName, StringComparison.Ordinal);
        Assert.True(plan.Overwrite);
        Assert.True(Step(done).GetProperty("result").GetProperty("replaced").GetBoolean());
    }

    [Theory]
    [InlineData("<a>{{invoice.missing}}</a>", "metadata.value_missing", "invoice.missing")]
    [InlineData("<a>{{lines}}</a>", "metadata.value_invalid", "lines")]
    [InlineData("<a>{{customer}}</a>", "metadata.value_invalid", "customer")]
    public async Task A_value_the_data_cant_give_rejects_without_writing(string xml, string code, string field)
    {
        var (id, done) = await RunAsync(Sftp(xml));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("data.metadata_invalid", done.GetProperty("failureCode").GetString());
        Assert.Equal("failed", Step(done).GetProperty("outputPort").GetString());
        var issue = Assert.Single(Step(done).GetProperty("result").GetProperty("issues").EnumerateArray());
        Assert.Equal(code, issue.GetProperty("code").GetString());
        Assert.Equal(field, issue.GetProperty("field").GetString());
        Assert.Equal(0, Calls);
        Assert.Empty(await WriteAuditAsync(id));
    }

    [Fact]
    public async Task A_character_xml_cannot_hold_rejects_without_naming_the_value()
    {
        var (_, done) = await RunAsync(Sftp(), WithCustomerName("Kestrel\u0001Ltd"));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        var issue = Assert.Single(Step(done).GetProperty("result").GetProperty("issues").EnumerateArray());
        Assert.Equal("metadata.character_invalid", issue.GetProperty("code").GetString());
        Assert.DoesNotContain("Kestrel", issue.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(0, Calls);
    }

    [Theory]
    [InlineData("{{issuer.email}}.xml")] // "@" is not allowed in a file name (a name not ending in .xml is refused at design time, MetadataFileStepTests)
    public async Task A_file_name_the_data_cant_make_rejects_without_writing(string fileName)
    {
        var (_, done) = await RunAsync(Sftp(fileName: fileName));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        var issue = Assert.Single(Step(done).GetProperty("result").GetProperty("issues").EnumerateArray());
        Assert.Equal("metadata.file_name_invalid", issue.GetProperty("code").GetString());
        Assert.Equal(0, Calls);
    }

    [Fact]
    public async Task A_finished_file_over_the_limit_rejects()
    {
        var (_, done) = await RunAsync(Sftp("<a>{{customer.name}}</a>"), WithCustomerName(new string('x', 300 * 1024)));

        Assert.Equal("Rejected", done.GetProperty("status").GetString());
        Assert.Equal("metadata.too_large", Step(done).GetProperty("result").GetProperty("issues")[0].GetProperty("code").GetString());
        Assert.Equal(0, Calls);
    }

    [Fact]
    public async Task A_file_already_there_rejects_as_data_on_both_targets()
    {
        _sftp.Failure = SftpUploadResult.Known("sftp.file_exists", retryable: false);
        var (_, sftpDone) = await RunAsync(Sftp());
        Assert.Equal("Rejected", sftpDone.GetProperty("status").GetString());
        Assert.Equal("file.exists", Step(sftpDone).GetProperty("result").GetProperty("issues")[0].GetProperty("code").GetString());

        _folder.Failure = new MetadataFileException("file.exists", "A file with this name is already in the folder.", retryable: false);
        var (_, folderDone) = await RunAsync(Folder());
        Assert.Equal("Rejected", folderDone.GetProperty("status").GetString());
        Assert.Equal("data.metadata_invalid", folderDone.GetProperty("failureCode").GetString());
        Assert.Equal("file.exists", Step(folderDone).GetProperty("result").GetProperty("issues")[0].GetProperty("code").GetString());
        Assert.Empty(_jobs.Scheduled);
    }

    [Theory]
    [InlineData("sftp.uploads_not_allowed")]
    [InlineData("sftp.host_key_mismatch")]
    public async Task An_sftp_configuration_fault_fails_the_run_without_retry(string code)
    {
        _sftp.Failure = SftpUploadResult.Known(code, retryable: false);

        var (id, done) = await RunAsync(Sftp());

        await AssertFailedWithoutRetryAsync(id, done, code);
        Assert.Equal(1, _sftp.CallCount);
    }

    [Theory]
    [InlineData("file.location_unknown")]
    [InlineData("file.path_not_allowed")]
    [InlineData("file.folder_not_found")]
    [InlineData("file.permission_denied")]
    public async Task A_local_configuration_fault_fails_the_run_without_retry(string code)
    {
        _folder.Failure = new MetadataFileException(code, "x", retryable: false);

        var (id, done) = await RunAsync(Folder());

        await AssertFailedWithoutRetryAsync(id, done, code);
        Assert.Single(_folder.Writes);
    }

    [Fact]
    public async Task Trouble_before_the_rename_is_retried_and_then_succeeds()
    {
        _folder.Failure = new MetadataFileException("file.unavailable", "x", retryable: true);
        _folder.FailTimes = 1;

        var (id, paused) = await RunAsync(Folder());

        Assert.Equal("Running", paused.GetProperty("status").GetString());
        Assert.Single(_jobs.Scheduled);
        Assert.Contains(ExecutionEventTypes.RetryScheduled, await EventTypesAsync(id));

        await RunEngineAsync(id);

        Assert.Equal("Succeeded", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
        Assert.Equal(2, _folder.Writes.Count);
        Assert.Equal(_folder.Writes[0].TempName, _folder.Writes[1].TempName);
        Assert.Single(await WriteAuditAsync(id));
    }

    [Fact]
    public async Task An_unknown_outcome_fails_without_retry_on_both_targets()
    {
        _sftp.Failure = SftpUploadResult.Unknown();
        var (id, done) = await RunAsync(Sftp());
        await AssertFailedWithoutRetryAsync(id, done, "metadata.outcome_unknown");
        Assert.Equal(MetadataMessages.OutcomeUnknown, Step(done).GetProperty("error").GetString());

        _folder.Failure = new MetadataFileException("metadata.outcome_unknown", "x", retryable: false, outcomeUnknown: true);
        var (id2, done2) = await RunAsync(Folder());
        await AssertFailedWithoutRetryAsync(id2, done2, "metadata.outcome_unknown");
    }

    [Fact]
    public async Task An_unexpected_exception_fails_unknown_without_its_text()
    {
        _folder.Failure = null;
        _folder.During = (_, _) => throw new InvalidOperationException("share said \\\\secret\\path");

        var (id, done) = await RunAsync(Folder());

        await AssertFailedWithoutRetryAsync(id, done, "metadata.outcome_unknown");
        Assert.DoesNotContain("secret", done.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_write_found_running_is_not_run_again_until_an_operator_retries()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(metadataConfig: Folder());
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);

        using (var shutdown = new CancellationTokenSource())
        {
            _folder.During = (_, _) => shutdown.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunEngineAsync(id, shutdown.Token));
            _folder.During = null;
        }

        Assert.Equal("Running", Step(await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());

        await RunEngineAsync(id); // the redelivered job does not write again

        var failed = await Kit.GetExecutionAsync(id);
        Assert.Equal("Failed", failed.GetProperty("status").GetString());
        Assert.Equal("metadata.outcome_unknown", failed.GetProperty("failureCode").GetString());
        Assert.Single(_folder.Writes);
        Assert.Empty(_jobs.Scheduled);

        using (var retry = await _client.PostAsync(new Uri($"/api/v1/executions/{id}/retry", UriKind.Relative), null))
        {
            Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
        }

        await RunEngineAsync(id);
        Assert.Equal("Succeeded", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
        Assert.Equal(2, _folder.Writes.Count);
    }

    [Fact]
    public async Task A_succeeded_write_is_not_repeated_when_a_later_step_is_retried()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(metadataConfig: Sftp());
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);
        _sftp.During = (_, _) => _store.FailWrites = true; // the Archive step after the write hits a storage outage (retryable)
        await RunEngineAsync(id);
        _sftp.During = null;
        _store.FailWrites = false;
        Assert.Single(_jobs.Scheduled);

        await RunEngineAsync(id);

        Assert.Equal("Succeeded", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
        Assert.Equal(1, _sftp.CallCount);
        Assert.Single(await WriteAuditAsync(id));
    }

    [Fact]
    public void Run_time_limit_or_a_surprise_while_writing_is_a_non_retryable_unknown_failure()
    {
        using var config = JsonDocument.Parse("""{ "target": "folder", "location": "dms-inbox", "xml": "<a/>" }""");
        using var limit = new CancellationTokenSource();
        limit.Cancel();

        var (code, message, retryable) = ExecutionEngine.Describe(new OperationCanceledException(), "write-metadata", limit.Token, config.RootElement);
        Assert.Equal("execution.timeout", code);
        Assert.False(retryable);
        Assert.Equal($"The run exceeded its time limit of 5 minutes while the metadata file was being written. {MetadataMessages.OutcomeUnknown}", message);
        Assert.Equal(("metadata.outcome_unknown", MetadataMessages.OutcomeUnknown, false),
            ExecutionEngine.Describe(new InvalidOperationException("x"), "write-metadata", CancellationToken.None, config.RootElement));
    }
}
