using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Executions;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>The Print document node (ADR 0084): catalog entry, settings and design-time checks.</summary>
public sealed class PrintDocumentNodeTests
{
    private static JsonObject Config(string connection = "office") => new()
    {
        ["connection"] = connection, ["copies"] = 1, ["sides"] = "long-edge", ["paper"] = "printer-default", ["tray"] = "", ["color"] = "printer-default", ["waitFor"] = "accepted", ["giveUpAfterHours"] = 24,
    };

    private static JsonObject Config(string field, JsonNode value)
    {
        var config = Config();
        config[field] = value;
        return config;
    }

    private static JsonObject Protect() => new() { ["password"] = "generated", ["length"] = 12, ["resultName"] = "protection", ["allowPrint"] = true, ["allowCopy"] = false, ["fileName"] = "" };

    /// <summary>trigger → the given steps in a chain, each from the previous one's named output → archive.</summary>
    private static WorkflowValidationDto Validate(params (string Id, string Type, JsonObject Config, string Port)[] chain)
    {
        static JsonObject Node(string id, string type, JsonObject config) => new() { ["id"] = id, ["type"] = type, ["title"] = id, ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = config };
        var nodes = new JsonArray(Node("trigger", "api-trigger", new JsonObject { ["path"] = "/hooks/x", ["auth"] = "none" }));
        var edges = new JsonArray();
        var previous = ("trigger", "out");
        foreach (var (id, type, config, port) in chain.Append(("archive", "archive", new JsonObject { ["folderPattern"] = "x", ["retention"] = "7y", ["metadata"] = new JsonArray() }, "")))
        {
            nodes.Add(Node(id, type, config));
            edges.Add(new JsonObject { ["id"] = "to-" + id, ["source"] = previous.Item1, ["sourcePort"] = previous.Item2, ["target"] = id, ["targetPort"] = "in" });
            previous = (id, port);
        }

        using var doc = JsonDocument.Parse(new JsonObject { ["nodes"] = nodes, ["edges"] = edges }.ToJsonString());
        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>());
    }

    private static List<string?> ErrorFields(JsonObject config) =>
        [.. Validate(("p", "print-document", config, "success")).Issues.Where(i => i.Severity == GraphValidator.Error && i.NodeId == "p").Select(i => i.Field)];

    private static JsonElement Element(JsonObject o) => JsonDocument.Parse(o.ToJsonString()).RootElement;

    [Fact]
    public void The_step_needs_a_printer_and_has_no_simulated_mode()
    {
        var type = Assert.Single(NodeCatalog.All, t => t.Type == NodeCatalog.PrintDocument);

        Assert.Equal("output", type.Category);
        Assert.Equal(["success", "failed"], type.Outputs.Select(p => p.Id));
        Assert.Equal("printer-connection", type.ConfigSchema.GetProperty("properties").GetProperty("connection").GetProperty("x-widget").GetString());
        Assert.Equal(["connection"], ErrorFields(Config("")));
        Assert.Empty(ErrorFields(Config()));
    }

    [Fact]
    public void Settings_outside_their_choices_are_errors()
    {
        Assert.Equal(["copies"], ErrorFields(Config("copies", 11)));
        Assert.Equal(["copies"], ErrorFields(Config("copies", 0)));
        Assert.Equal(["sides"], ErrorFields(Config("sides", "both")));
        Assert.Equal(["paper"], ErrorFields(Config("paper", "a0")));
        Assert.Equal(["tray"], ErrorFields(Config("tray", "tray{{x}}")));
        Assert.Equal(["giveUpAfterHours"], ErrorFields(Config("giveUpAfterHours", 73)));
        Assert.Empty(ErrorFields(Config("tray", "Large Capacity 2")));
    }

    [Fact]
    public void It_changes_the_outside_world_and_is_simulated_in_a_test_run()
    {
        Assert.True(NodeCatalog.ChangesOutsideWorld(NodeCatalog.PrintDocument, Element(Config())));
        Assert.True(TestRunStep.Simulates(true, NodeCatalog.PrintDocument, Element(Config())));
        Assert.False(TestRunStep.Simulates(false, NodeCatalog.PrintDocument, Element(Config())));
    }

    [Fact]
    public void The_failed_port_note_says_the_run_ends_as_failed() =>
        Assert.Contains(Validate(("p", "print-document", Config(), "success")).Issues, i => i.NodeId == "p" && i.Port == "failed" && i.Message.Contains("as Failed", StringComparison.Ordinal));

    [Fact]
    public void Printing_the_locked_copy_is_an_error_but_not_on_the_failed_path_or_after_another_document()
    {
        static bool Refused(WorkflowValidationDto v) => v.Issues.Any(i => i.Code == "print.protected_pdf" && i.Severity == GraphValidator.Error && i.NodeId == "p");
        var email = new JsonObject { ["to"] = "a@example.test", ["subject"] = "Hello", ["body"] = "x", ["attach"] = "none" };

        Assert.True(Refused(Validate(("lock", "protect-pdf", Protect(), "success"), ("p", "print-document", Config(), "success"))));
        Assert.True(Refused(Validate(("lock", "protect-pdf", Protect(), "success"), ("mail", "send-email", email, "success"), ("p", "print-document", Config(), "success"))));
        Assert.False(Refused(Validate(("lock", "protect-pdf", Protect(), "failed"), ("p", "print-document", Config(), "success"))));
        Assert.False(Refused(Validate(("p", "print-document", Config(), "success"), ("lock", "protect-pdf", Protect(), "success"))));
        Assert.False(Refused(Validate(("lock", "protect-pdf", Protect(), "success"), ("pdf", "generate-pdf", [], "success"), ("p", "print-document", Config(), "success"))));
    }

    [Fact]
    public void The_job_name_is_stable_per_step_and_item_and_says_nothing_about_the_document()
    {
        var run = Guid.NewGuid();
        var name = PrintDocumentStep.JobName(run, "print", 0);

        Assert.Matches("^verso-[0-9a-f]{32}$", name);
        Assert.Equal(name, PrintDocumentStep.JobName(run, "print", 0));
        Assert.NotEqual(name, PrintDocumentStep.JobName(run, "print", 1));
    }
}
