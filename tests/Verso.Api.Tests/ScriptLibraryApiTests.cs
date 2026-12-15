using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Executions;

namespace Verso.Api.Tests;

/// <summary>
/// Shared JavaScript functions (ADR 0051): the admin-only library, its audit, workflow versions freezing it when published, republishing, and test
/// runs using the current text.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class ScriptLibraryApiTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private const string Route = "/api/v1/script-library";
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _printer = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    /// <summary>The library is shared by every test in the collection: leave it empty behind.</summary>
    public void Dispose()
    {
        SaveAsync("").GetAwaiter().GetResult();
        _store.Dispose();
        _client.Dispose();
    }

    private async Task<JsonElement> GetAsync() => await _client.GetFromJsonAsync<JsonElement>(Route);

    /// <summary>Saves over whatever revision is current.</summary>
    private async Task<JsonElement> SaveAsync(string script)
    {
        var revision = (await GetAsync()).GetProperty("revision").GetInt32();
        return await PutAsync(new JsonObject { ["script"] = script, ["revision"] = revision });
    }

    private async Task<JsonElement> PutAsync(JsonNode body, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var response = await _client.PutAsJsonAsync(new Uri(Route, UriKind.Relative), body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, text);
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    private static string Band(string high) => $"function band(gross) {{ return gross > 1000 ? '{high}' : 'L'; }}";

    /// <summary>The invoice number comes from a shared function: <c>INV-{band}-{seq}</c>.</summary>
    private static readonly JsonNode TransformConfig = JsonNode.Parse("""
        { "rules": [
            { "target": "totals.gross", "operation": "add", "a": "totals.net", "b": "totals.vat" },
            { "target": "invoice.number", "operation": "script", "script": "return 'INV-' + band(data.totals.gross) + '-' + data.seq;" } ] }
        """)!;

    private static readonly JsonNode DocumentRules = JsonNode.Parse("""{ "required": ["invoice.number"], "types": [ { "field": "totals.gross", "type": "number" } ] }""")!;

    private static JsonObject Record()
    {
        var record = (JsonObject)ExecutionTestKit.Sample.DeepClone();
        record["invoice"]!.AsObject().Remove("number");
        record["totals"]!.AsObject().Remove("gross");
        record["seq"] = "003901";
        return record;
    }

    private async Task<JsonElement> RunAsync(string workflowKey)
    {
        var id = await Kit.SubmitNewAsync(workflowKey, Record());
        await Kit.RunEngineAsync(id, _printer, _store, _jobs);
        return await Kit.GetExecutionAsync(id);
    }

    private static string FileName(JsonElement execution)
    {
        Assert.True(execution.GetProperty("status").GetString() == "Succeeded", execution.GetRawText());
        return execution.GetProperty("documents")[0].GetProperty("fileName").GetString()!;
    }

    [Fact]
    public async Task Put_ThenGet_ReturnsTheText_ForEverySignedInRole_AndEachSaveIsTheNextRevision()
    {
        var first = await SaveAsync(Band("H"));
        var second = await SaveAsync(Band("HIGH"));
        Assert.Equal(first.GetProperty("revision").GetInt32() + 1, second.GetProperty("revision").GetInt32());

        using var viewer = fixture.Factory.CreateClientAs("dev.viewer");
        var read = await viewer.GetFromJsonAsync<JsonElement>(Route);
        Assert.Equal(Band("HIGH"), read.GetProperty("script").GetString());
        Assert.Equal(second.GetProperty("revision").GetInt32(), read.GetProperty("revision").GetInt32());
        Assert.NotEqual(JsonValueKind.Null, read.GetProperty("updatedAt").ValueKind);
    }

    [Theory]
    [InlineData("dev.template-author")]
    [InlineData("dev.workflow-author")]
    [InlineData("dev.operator")]
    public async Task WritingAndRepublishing_ByNonAdministrators_Return403(string user)
    {
        using var other = fixture.Factory.CreateClientAs(user);
        using var put = await other.PutAsJsonAsync(new Uri(Route, UriKind.Relative), new { script = "", revision = 0 });
        Assert.Equal(HttpStatusCode.Forbidden, put.StatusCode);
        using var republish = await other.PostAsync(new Uri(Route + "/republish", UriKind.Relative), null);
        Assert.Equal(HttpStatusCode.Forbidden, republish.StatusCode);
    }

    [Fact]
    public async Task Put_OverAnotherRevision_Returns409_AndATooLongText400()
    {
        var current = (await SaveAsync(Band("H"))).GetProperty("revision").GetInt32();

        var stale = await PutAsync(new JsonObject { ["script"] = Band("X"), ["revision"] = current - 1 }, HttpStatusCode.Conflict);
        Assert.Equal("script_library.changed", stale.GetProperty("code").GetString());

        var tooLong = await PutAsync(new JsonObject { ["script"] = new string('x', ScriptLimits.MaxLibraryLength + 1), ["revision"] = current }, HttpStatusCode.BadRequest);
        Assert.True(tooLong.GetProperty("errors").TryGetProperty("script", out _), tooLong.GetRawText());
        Assert.Equal(Band("H"), (await GetAsync()).GetProperty("script").GetString());
    }

    [Fact]
    public async Task Put_IsAudited_WithTheOldAndNewText_AndSavingTheSameTextAddsNothing()
    {
        await SaveAsync(Band("BEFORE"));
        var before = await AuditCountAsync();

        await SaveAsync(Band("AFTER"));
        var again = await SaveAsync(Band("AFTER"));

        Assert.Equal(before + 1, await AuditCountAsync());
        Assert.Equal(Band("AFTER"), again.GetProperty("script").GetString());
        var audit = await _client.GetStringAsync("/api/v1/audit?entityType=ScriptLibrary&entityId=1");
        Assert.Contains("ScriptLibraryChanged", audit, StringComparison.Ordinal);
        Assert.Contains("BEFORE", audit, StringComparison.Ordinal);
        Assert.Contains("AFTER", audit, StringComparison.Ordinal);
    }

    private Task<int> AuditCountAsync() =>
        Kit.WithDbAsync(db => db.AuditEntries.CountAsync(a => a.EntityType == "ScriptLibrary" && a.Action == "ScriptLibraryChanged"));

    [Fact]
    public async Task APublishedVersion_KeepsTheFunctionsOfItsPublishing_UntilItIsRepublished()
    {
        var revision = (await SaveAsync(Band("H"))).GetProperty("revision").GetInt32();
        var key = await Kit.PublishInvoiceWorkflowAsync(DocumentRules, transformConfig: TransformConfig);
        Assert.Equal("INV-H-003901.pdf", FileName(await RunAsync(key)));

        // A change to the library leaves the published version as it was…
        await SaveAsync(Band("NEW"));
        Assert.Equal("INV-H-003901.pdf", FileName(await RunAsync(key)));
        var library = await GetAsync();
        Assert.True(library.GetProperty("outdated").GetInt32() >= 1, library.GetRawText());

        var frozen = await Kit.WithDbAsync(db => db.WorkflowVersions.Where(v => db.Workflows.Any(w => w.Id == v.WorkflowId && w.Key == key)).Select(v => v.Scripts).SingleAsync());
        Assert.Contains($"\"revision\":{revision}", frozen, StringComparison.Ordinal);

        // …until republishing publishes it again with the current functions, as the next version.
        using var response = await _client.PostAsync(new Uri(Route + "/republish", UriKind.Relative), null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var republished = await ExecutionTestKit.ReadAsync(response);
        var mine = republished.GetProperty("workflows").EnumerateArray().Single(w => w.GetProperty("key").GetString() == key);
        Assert.Equal(2, mine.GetProperty("versionNumber").GetInt32());

        Assert.Equal("INV-NEW-003901.pdf", FileName(await RunAsync(key)));
        Assert.Equal(0, (await GetAsync()).GetProperty("outdated").GetInt32());

        // The republished version has the same definition and hash; only the frozen functions differ.
        var versions = await Kit.WithDbAsync(db => db.WorkflowVersions.Where(v => db.Workflows.Any(w => w.Id == v.WorkflowId && w.Key == key)).OrderBy(v => v.VersionNumber)
            .Select(v => new { v.Definition, v.ContentHash, v.Scripts }).ToListAsync());
        Assert.Equal(versions[0].Definition, versions[1].Definition);
        Assert.Equal(versions[0].ContentHash, versions[1].ContentHash);
        Assert.NotEqual(versions[0].Scripts, versions[1].Scripts);
    }

    [Fact]
    public async Task AWorkflowWithoutAJavaScriptRule_FreezesNothing()
    {
        await SaveAsync(Band("H"));
        var key = await Kit.PublishInvoiceWorkflowAsync();
        var frozen = await Kit.WithDbAsync(db => db.WorkflowVersions.Where(v => db.Workflows.Any(w => w.Id == v.WorkflowId && w.Key == key)).Select(v => v.Scripts).SingleAsync());
        Assert.Null(frozen);
    }

    [Fact]
    public async Task ATestRun_UsesTheCurrentFunctions()
    {
        await SaveAsync(Band("H"));
        var key = await Kit.PublishInvoiceWorkflowAsync(DocumentRules, transformConfig: TransformConfig);
        await SaveAsync(Band("CURRENT"));

        var workflowId = await Kit.WithDbAsync(db => db.Workflows.Where(w => w.Key == key).Select(w => w.Id).SingleAsync());
        using var start = await _client.PostAsJsonAsync(new Uri($"/api/v1/workflows/{workflowId}/test-runs", UriKind.Relative), new JsonObject { ["data"] = Record() });
        Assert.True(start.StatusCode == HttpStatusCode.Accepted, await start.Content.ReadAsStringAsync());
        var id = (await ExecutionTestKit.ReadAsync(start)).GetProperty("executionId").GetGuid();
        await Kit.RunEngineAsync(id, _printer, _store, _jobs);

        Assert.Equal("INV-CURRENT-003901.pdf", FileName(await Kit.GetExecutionAsync(id)));
    }

    [Fact]
    public async Task ARuleCallingAFunctionThatIsNotThere_EndsRejected()
    {
        await SaveAsync("");
        var key = await Kit.PublishInvoiceWorkflowAsync(DocumentRules, transformConfig: TransformConfig);
        var e = await RunAsync(key);

        Assert.Equal("Rejected", e.GetProperty("status").GetString());
        Assert.Equal("data.untransformable", e.GetProperty("failureCode").GetString());
    }
}
