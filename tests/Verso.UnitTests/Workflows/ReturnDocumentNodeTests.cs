using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Executions;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>The Return document step (ADR 0086): catalog entry, the graph rules, and the limits on waiting callers.</summary>
public sealed class ReturnDocumentNodeTests
{
    private static JsonObject Node(string id, string type, JsonObject? config = null) =>
        new() { ["id"] = id, ["type"] = type, ["title"] = id, ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = config ?? [] };

    private static JsonObject Edge(string source, string port, string target) =>
        new() { ["id"] = $"{source}-{port}-{target}", ["source"] = source, ["sourcePort"] = port, ["target"] = target, ["targetPort"] = "in" };

    /// <summary>The issues about returning a document, and any about the 'return' node itself.</summary>
    private static List<WorkflowIssueDto> Validate(JsonObject[] nodes, JsonObject[] edges)
    {
        using var doc = JsonDocument.Parse(new JsonObject { ["nodes"] = new JsonArray([.. nodes]), ["edges"] = new JsonArray([.. edges]) }.ToJsonString());
        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return [.. GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>()).Issues.Where(i => i.Code.StartsWith("return.", StringComparison.Ordinal) || i.NodeId == "return")];
    }

    private static JsonObject Trigger() => Node("trigger", "api-trigger", new JsonObject { ["path"] = "/hooks/x", ["auth"] = "none" });

    private static JsonObject Return(string id = "return") => Node(id, "return-document");

    [Fact]
    public void Catalog_has_return_document_and_it_is_real_in_a_test_run()
    {
        var type = Assert.Single(NodeCatalog.All, t => t.Type == NodeCatalog.ReturnDocument);
        using var config = JsonDocument.Parse("{}");

        Assert.Equal("output", type.Category);
        Assert.Equal(["success"], type.Outputs.Select(p => p.Id));
        Assert.False(NodeCatalog.ProducesDocument(NodeCatalog.ReturnDocument));
        Assert.False(NodeCatalog.ChangesOutsideWorld(NodeCatalog.ReturnDocument));
        Assert.False(TestRunStep.Simulates(true, NodeCatalog.ReturnDocument, config.RootElement));
    }

    [Fact]
    public void The_run_may_end_at_the_step_or_go_on()
    {
        Assert.Empty(Validate([Trigger(), Node("pdf", "generate-pdf"), Return()], [Edge("trigger", "out", "pdf"), Edge("pdf", "success", "return")]));
        Assert.Empty(Validate([Trigger(), Node("pdf", "generate-pdf"), Return(), Node("archive", "archive")],
            [Edge("trigger", "out", "pdf"), Edge("pdf", "success", "return"), Edge("return", "success", "archive")]));
    }

    [Fact]
    public void One_answer_per_run()
    {
        var chained = Validate([Trigger(), Return("first"), Return()], [Edge("trigger", "out", "first"), Edge("first", "success", "return")]);
        Assert.Contains(chained, i => i.Code == "return.multiple" && i.NodeId == "return" && i.Severity == "error");

        var parallel = Validate([Trigger(), Node("fork", "parallel-branches"), Return("first"), Return()],
            [Edge("trigger", "out", "fork"), Edge("fork", Fanout.A, "first"), Edge("fork", Fanout.B, "return")]);
        Assert.Equal(["first", "return"], parallel.Where(i => i.Code == "return.multiple").Select(i => i.NodeId!).Order());

        var either = Validate([Trigger(), Node("if", "if-else"), Return("first"), Return()],
            [Edge("trigger", "out", "if"), Edge("if", "yes", "first"), Edge("if", "no", "return")]);
        Assert.DoesNotContain(either, i => i.Code == "return.multiple");
    }

    [Fact]
    public void Not_inside_a_loop_but_fine_after_it()
    {
        JsonObject[] nodes = [Trigger(), Node("each", "for-each", new JsonObject { ["field"] = "lines" }), Return()];
        Assert.Contains(Validate(nodes, [Edge("trigger", "out", "each"), Edge("each", "each", "return")]), i => i.Code == "return.in_loop" && i.Severity == "error");
        Assert.DoesNotContain(Validate([.. nodes.Select(n => (JsonObject)n.DeepClone()), Node("pdf", "generate-pdf")],
            [Edge("trigger", "out", "each"), Edge("each", "each", "pdf"), Edge("each", "done", "return")]), i => i.Code == "return.in_loop");
    }

    [Theory]
    [InlineData("seal-pdf", true)]
    [InlineData("protect-pdf", true)]
    [InlineData("generate-pdf", false)] // another document
    public void Warns_when_the_document_is_locked_or_sealed_afterwards(string later, bool warned)
    {
        var issues = Validate([Trigger(), Return(), Node("later", later)], [Edge("trigger", "out", "return"), Edge("return", "success", "later")]);
        Assert.Equal(warned, issues.Any(i => i.Code == "return.changed_after" && i.Severity == "warning"));
    }

    [Fact]
    public void Warns_when_no_system_submits_the_runs()
    {
        var issues = Validate([Node("trigger", "scheduled-trigger"), Return()], [Edge("trigger", "out", "return")]);
        Assert.Contains(issues, i => i.Code == "return.no_caller" && i.Severity == "warning");
    }

    [Theory]
    [InlineData(20, 30, 20)]
    [InlineData(45, 30, 30)]
    [InlineData(500, 500, 60)] // the ceiling
    [InlineData(20, 0, 0)] // turned off
    [InlineData(0, 30, 0)]
    public void The_wait_is_reduced_to_the_limit(int asked, int max, int expected) =>
        Assert.Equal(expected, new ReturnDocumentOptions { MaxWaitSeconds = max }.WaitFor(asked));

    [Fact]
    public void Places_are_limited_per_user_and_in_all_and_given_back_once()
    {
        var places = new WaitingPlaces(new ReturnDocumentOptions { MaxWaitingRequests = 3, MaxWaitingRequestsPerUser = 2 });
        var first = places.TryTake("a");
        Assert.NotNull(first);
        Assert.NotNull(places.TryTake("a"));
        Assert.Null(places.TryTake("a")); // its own limit
        Assert.NotNull(places.TryTake("b"));
        Assert.Null(places.TryTake("c")); // everyone's limit

        first.Dispose();
        first.Dispose(); // counts once
        Assert.NotNull(places.TryTake("c"));
        Assert.Null(places.TryTake("a"));
    }
}
