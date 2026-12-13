using System.Net.Http.Json;
using System.Text.Json;

namespace Verso.Api.Tests;

/// <summary>The Parallel branches step in a real run (ADR 0009): both paths run, Branch A then Branch B, and a resumed run doesn't repeat finished steps.</summary>
[Collection(ApiTestGroup.Name)]
public sealed class ExecutionParallelBranchesTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _printer = new();
    private readonly RecordingExecutionJobs _jobs = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private static JsonElement Step(JsonElement execution, string nodeId) =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == nodeId);

    [Fact]
    public async Task BothPaths_RunAndTheRunSucceeds()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(parallelBranches: true);
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);

        await Kit.RunEngineAsync(id, _printer, _store, _jobs);

        var e = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", e.GetProperty("status").GetString());
        Assert.Equal("branch-a", Step(e, "fork").GetProperty("outputPort").GetString());
        foreach (var node in new[] { "pdf", "archive", "pdf2", "archive2" })
        {
            Assert.Equal("Succeeded", Step(e, node).GetProperty("status").GetString());
        }

        var documents = e.GetProperty("documents").EnumerateArray().ToList();
        Assert.Equal(2, documents.Count);
        Assert.All(documents, d => Assert.Equal(JsonValueKind.Object, d.GetProperty("archive").ValueKind)); // each path archived its own document
        Assert.Equal(2, documents.Select(d => d.GetProperty("fileName").GetString()).Distinct().Count());
    }

    [Fact]
    public async Task ResumedRun_DoesNotRepeatFinishedSteps()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(parallelBranches: true);
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);
        _store.FailWrites = true;

        await Kit.RunEngineAsync(id, _printer, _store, _jobs); // the first PDF step fails once and a retry is scheduled
        _store.FailWrites = false;
        await Kit.RunEngineAsync(id, _printer, _store, _jobs);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal(1, Step(done, "fork").GetProperty("attempt").GetInt32());
        Assert.Equal(2, done.GetProperty("documents").GetArrayLength());
        foreach (var node in new[] { "pdf", "archive", "pdf2", "archive2" })
        {
            Assert.Equal("Succeeded", Step(done, node).GetProperty("status").GetString());
        }
    }

    [Fact]
    public async Task JoinedPaths_RunBothThenTheStepsAfterTheJoin()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(parallelBranches: true, joinBranches: true);
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);

        await Kit.RunEngineAsync(id, _printer, _store, _jobs);

        var e = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", e.GetProperty("status").GetString());
        foreach (var node in new[] { "pdf", "pdf2", "join", "archive" })
        {
            Assert.Equal("Succeeded", Step(e, node).GetProperty("status").GetString());
        }

        Assert.Equal("out", Step(e, "join").GetProperty("outputPort").GetString());
        var documents = e.GetProperty("documents").EnumerateArray().ToList();
        Assert.Equal(2, documents.Count);
        // Branch B ran last, so the archive step after the join stored its document and Branch A's stays unarchived.
        var archived = documents.Single(d => d.GetProperty("archive").ValueKind == JsonValueKind.Object);
        Assert.Equal("pdf2", archived.GetProperty("nodeId").GetString());
    }

    /// <summary>
    /// trigger → fork; Branch A → mapA (invoice.number → <paramref name="toA"/>) → join; Branch B → mapB (customer.name → <paramref name="toB"/>) → join;
    /// join (<paramref name="data"/>) → check: Yes when both values reached the steps after the join.
    /// </summary>
    private async Task<string> PublishMergeWorkflowAsync(string? data, string toA = "account.ref", string toB = "rates.customer", bool approval = false)
    {
        var joinConfig = data is null ? """{ "name": "Both paths done" }""" : $$"""{ "name": "Both paths done", "data": "{{data}}" }""";
        var definition = System.Text.Json.Nodes.JsonNode.Parse($$"""
            { "nodes": [
                { "id": "trigger", "type": "api-trigger", "title": "API trigger", "position": { "x": 0, "y": 80 }, "config": { "path": "/hooks/merge", "auth": "hmac-sha256" } },
                { "id": "fork", "type": "parallel-branches", "title": "Parallel branches", "position": { "x": 200, "y": 80 }, "config": { "name": "Two sources" } },
                { "id": "mapA", "type": "map-fields", "title": "Map A", "position": { "x": 400, "y": 0 }, "config": { "rows": [ { "from": "invoice.number", "to": "{{toA}}", "transform": "as-is" } ] } },
                { "id": "mapB", "type": "map-fields", "title": "Map B", "position": { "x": 400, "y": 160 }, "config": { "rows": [ { "from": "customer.name", "to": "{{toB}}", "transform": "as-is" } ] } },
                { "id": "join", "type": "wait-branches", "title": "Wait for branches", "position": { "x": 600, "y": 80 }, "config": {{joinConfig}} },
                { "id": "check", "type": "if-else", "title": "Both values here?", "position": { "x": 800, "y": 80 },
                  "config": { "conditions": [ { "join": "and", "field": "{{toA}}", "op": "is-not-empty", "compare": "value", "value": "" },
                                              { "join": "and", "field": "{{toB}}", "op": "is-not-empty", "compare": "value", "value": "" } ] } } ],
              "edges": [
                { "id": "e1", "source": "trigger", "sourcePort": "out", "target": "fork", "targetPort": "in" },
                { "id": "e2", "source": "fork", "sourcePort": "branch-a", "target": "mapA", "targetPort": "in" },
                { "id": "e3", "source": "fork", "sourcePort": "branch-b", "target": "mapB", "targetPort": "in" },
                { "id": "e4", "source": "mapA", "sourcePort": "success", "target": "join", "targetPort": "branch-a" },
                { "id": "e5", "source": "mapB", "sourcePort": "success", "target": "join", "targetPort": "branch-b" },
                { "id": "e6", "source": "join", "sourcePort": "out", "target": "check", "targetPort": "in" } ] }
            """)!;
        if (approval)
        {
            // join → approve (approved) → check: the run parks after the join, and the approval resumes it from the step rows.
            definition["nodes"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse("""{ "id": "approve", "type": "approval", "title": "Manual review", "position": { "x": 700, "y": 200 }, "config": { "approver": "operator", "escalateAfter": "24h" } }"""));
            definition["edges"]!.AsArray().Single(e => (string?)e!["id"] == "e6")!["target"] = "approve";
            definition["edges"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse("""{ "id": "e7", "source": "approve", "sourcePort": "approved", "target": "check", "targetPort": "in" }"""));
        }

        return await Kit.PublishDefinitionAsync(definition);
    }

    [Fact]
    public async Task MergingJoin_TheStepsAfterItSeeBothPathsData()
    {
        var key = await PublishMergeWorkflowAsync("merge");
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);

        await Kit.RunEngineAsync(id, _printer, _store, _jobs);

        var e = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", e.GetProperty("status").GetString());
        Assert.Equal("yes", Step(e, "check").GetProperty("outputPort").GetString());
        var result = Step(e, "join").GetProperty("result");
        Assert.Equal("merge", result.GetProperty("data").GetString());
        Assert.Equal(1, result.GetProperty("merged").GetInt32());
        Assert.Equal(["account"], result.GetProperty("fromA").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal("fork", result.GetProperty("document").GetString());
        Assert.DoesNotContain("INV-2026-003901", result.GetRawText(), StringComparison.Ordinal); // paths, never values
    }

    [Theory]
    [InlineData("branch-b")]
    [InlineData(null)] // a step saved before ADR 0038 keeps Branch B's data
    public async Task BranchBJoin_TheStepsAfterItSeeOnlyBranchBsData(string? data)
    {
        var key = await PublishMergeWorkflowAsync(data);
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);

        await Kit.RunEngineAsync(id, _printer, _store, _jobs);

        var e = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", e.GetProperty("status").GetString());
        Assert.Equal("no", Step(e, "check").GetProperty("outputPort").GetString());
        Assert.Equal("branch-b", Step(e, "join").GetProperty("result").GetProperty("data").GetString());
    }

    [Fact]
    public async Task MergingJoin_BothPathsWritingDifferentValues_FailsTheRun()
    {
        var key = await PublishMergeWorkflowAsync("merge", toA: "shared.value", toB: "shared.value");
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);

        await Kit.RunEngineAsync(id, _printer, _store, _jobs);

        var e = await Kit.GetExecutionAsync(id);
        Assert.Equal("Failed", e.GetProperty("status").GetString());
        Assert.Equal("join.data_conflict", e.GetProperty("failureCode").GetString());
        Assert.Equal(1, Step(e, "join").GetProperty("attempt").GetInt32()); // not retried: it would conflict again
        var message = e.GetProperty("failureMessage").GetString()!;
        Assert.Contains("shared.value", message, StringComparison.Ordinal);
        Assert.DoesNotContain("Kestrel", message, StringComparison.Ordinal); // never the values
        Assert.DoesNotContain("INV-2026-003901", message, StringComparison.Ordinal);
        Assert.NotEqual("Succeeded", Step(e, "check").GetProperty("status").GetString());
    }

    [Fact]
    public async Task MergingJoin_TheDocumentOfThePathThatMadeOneContinues()
    {
        // Branch A generates the PDF, Branch B only maps: the archive step after the join stores Branch A's document.
        var templateId = await Kit.PublishInvoiceTemplateAsync();
        var definition = System.Text.Json.Nodes.JsonNode.Parse($$"""
            { "nodes": [
                { "id": "trigger", "type": "api-trigger", "title": "API trigger", "position": { "x": 0, "y": 80 }, "config": { "path": "/hooks/merge", "auth": "hmac-sha256" } },
                { "id": "fork", "type": "parallel-branches", "title": "Parallel branches", "position": { "x": 200, "y": 80 }, "config": { "name": "Two tasks" } },
                { "id": "pdf", "type": "generate-pdf", "title": "Generate PDF", "position": { "x": 400, "y": 0 },
                  "config": { "templateId": "{{templateId}}", "templateVersion": "latest-published", "fileName": "{{"{{"}}invoice.number{{"}}"}}.pdf" } },
                { "id": "mapB", "type": "map-fields", "title": "Map B", "position": { "x": 400, "y": 160 }, "config": { "rows": [ { "from": "customer.name", "to": "extra.customer", "transform": "as-is" } ] } },
                { "id": "join", "type": "wait-branches", "title": "Wait for branches", "position": { "x": 600, "y": 80 }, "config": { "name": "Both", "data": "merge" } },
                { "id": "archive", "type": "archive", "title": "Archive", "position": { "x": 800, "y": 80 },
                  "config": { "folderPattern": "merged", "retention": "7y", "metadata": [ { "key": "Customer", "value": "{{"{{"}}extra.customer{{"}}"}}" } ] } } ],
              "edges": [
                { "id": "e1", "source": "trigger", "sourcePort": "out", "target": "fork", "targetPort": "in" },
                { "id": "e2", "source": "fork", "sourcePort": "branch-a", "target": "pdf", "targetPort": "in" },
                { "id": "e3", "source": "fork", "sourcePort": "branch-b", "target": "mapB", "targetPort": "in" },
                { "id": "e4", "source": "pdf", "sourcePort": "success", "target": "join", "targetPort": "branch-a" },
                { "id": "e5", "source": "mapB", "sourcePort": "success", "target": "join", "targetPort": "branch-b" },
                { "id": "e6", "source": "join", "sourcePort": "out", "target": "archive", "targetPort": "in" } ] }
            """)!;
        var key = await Kit.PublishDefinitionAsync(definition);
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);

        await Kit.RunEngineAsync(id, _printer, _store, _jobs);

        var e = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", e.GetProperty("status").GetString());
        Assert.Equal("a", Step(e, "join").GetProperty("result").GetProperty("document").GetString());
        var document = Assert.Single(e.GetProperty("documents").EnumerateArray());
        Assert.Equal(JsonValueKind.Object, document.GetProperty("archive").ValueKind);
    }

    [Fact]
    public async Task MergingJoin_ResumedAfterTheJoin_MergesAgainWithoutRepeatingSteps()
    {
        var key = await PublishMergeWorkflowAsync("merge", approval: true);
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);
        await Kit.RunEngineAsync(id, _printer, _store, _jobs);
        Assert.Equal("AwaitingApproval", (await Kit.GetExecutionAsync(id)).GetProperty("status").GetString());
        using var approver = fixture.Factory.CreateClientAs("dev.operator");

        using var decided = await approver.PostAsJsonAsync(new Uri($"/api/v1/executions/{id}/approvals/approve", UriKind.Relative), new { decision = "approved" });
        Assert.Equal(System.Net.HttpStatusCode.Accepted, decided.StatusCode);
        await Kit.RunEngineAsync(id, _printer, _store, _jobs); // resumes: both paths and the join are restored from their rows

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal("yes", Step(done, "check").GetProperty("outputPort").GetString()); // Branch A's value is there again
        foreach (var node in new[] { "mapA", "mapB", "join" })
        {
            Assert.Equal(1, Step(done, node).GetProperty("attempt").GetInt32());
        }
    }

    [Fact]
    public async Task JoinedPaths_ResumedRun_DoesNotRepeatFinishedSteps()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(parallelBranches: true, joinBranches: true);
        var id = await Kit.SubmitNewAsync(key, ExecutionTestKit.Sample);
        _store.FailWrites = true;

        await Kit.RunEngineAsync(id, _printer, _store, _jobs); // the first PDF step fails once and a retry is scheduled
        _store.FailWrites = false;
        await Kit.RunEngineAsync(id, _printer, _store, _jobs);

        var done = await Kit.GetExecutionAsync(id);
        Assert.Equal("Succeeded", done.GetProperty("status").GetString());
        Assert.Equal(1, Step(done, "join").GetProperty("attempt").GetInt32());
        Assert.Equal("Succeeded", Step(done, "archive").GetProperty("status").GetString());
    }
}
