using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Executions;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>The Seal PDF step (ADR 0085): catalog entry, settings and the order rules.</summary>
public sealed class SealPdfNodeTests
{
    private static JsonObject Node(string id, string type, JsonObject config) =>
        new() { ["id"] = id, ["type"] = type, ["title"] = id, ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = config };

    /// <summary>trigger, then the given steps in a chain, each from the named port of the one before. The last port is left open, which is not what is tested here.</summary>
    private static List<WorkflowIssueDto> Validate(params (string Id, string Type, JsonObject Config, string Port)[] chain)
    {
        var nodes = new JsonArray(Node("trigger", "api-trigger", new JsonObject { ["path"] = "/hooks/x", ["auth"] = "none" }));
        var edges = new JsonArray();
        var previous = ("trigger", "out");
        foreach (var (id, type, config, port) in chain)
        {
            nodes.Add(Node(id, type, config));
            edges.Add(new JsonObject { ["id"] = "e-" + id, ["source"] = previous.Item1, ["sourcePort"] = previous.Item2, ["target"] = id, ["targetPort"] = "in" });
            previous = (id, port);
        }

        using var doc = JsonDocument.Parse(new JsonObject { ["nodes"] = nodes, ["edges"] = edges }.ToJsonString());
        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return [.. GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>()).Issues.Where(i => i.Code != "port.unconnected" && (i.Code.StartsWith("seal.", StringComparison.Ordinal) || i.NodeId == "seal"))];
    }

    private static (string, string, JsonObject, string) Seal(string id = "seal", string key = "bank", string reason = "Issued by the bank") =>
        (id, "seal-pdf", new JsonObject { ["seal"] = key, ["reason"] = reason, ["fileName"] = "" }, "success");

    private static (string, string, JsonObject, string) Protect(string port = "success") =>
        ("lock", "protect-pdf", new JsonObject { ["password"] = "generated", ["length"] = 12, ["resultName"] = "protection" }, port);

    private static (string, string, JsonObject, string) Combine() => ("combine", "combine-pdfs", new JsonObject { ["order"] = "generated", ["bookmarks"] = true, ["fileName"] = "a.pdf" }, "success");

    private static (string, string, JsonObject, string) Pack(string format) =>
        ("pack", "assemble-pack", new JsonObject { ["mode"] = "real", ["name"] = "Pack", ["format"] = format, ["filename"] = "p." + format }, "success");

    private static (string, string, JsonObject, string) Sign(string connection = "docusign") =>
        ("sign", "request-signature", new JsonObject { ["connection"] = connection }, "signed");

    private static (string, string, JsonObject, string) Pdf() => ("pdf", "generate-pdf", [], "success");

    private static bool Has(List<WorkflowIssueDto> issues, string code, string nodeId, string severity = "error") =>
        issues.Any(i => i.Code == code && i.NodeId == nodeId && i.Severity == severity);

    [Fact]
    public void Catalog_has_seal_pdf_with_one_port_and_it_makes_a_document()
    {
        var type = Assert.Single(NodeCatalog.All, t => t.Type == NodeCatalog.SealPdf);

        Assert.Equal("doc", type.Category);
        Assert.Equal(["success"], type.Outputs.Select(p => p.Id));
        Assert.True(NodeCatalog.ProducesDocument(NodeCatalog.SealPdf));
        Assert.False(NodeCatalog.ChangesOutsideWorld(NodeCatalog.SealPdf));
    }

    [Fact]
    public void A_test_run_never_seals()
    {
        using var config = JsonDocument.Parse("""{ "seal": "bank" }""");
        Assert.True(TestRunStep.Simulates(true, NodeCatalog.SealPdf, config.RootElement));
        Assert.False(TestRunStep.Simulates(false, NodeCatalog.SealPdf, config.RootElement));
        Assert.Equal("success", TestRunStep.Port(NodeCatalog.SealPdf, config.RootElement));
    }

    [Fact]
    public void A_seal_key_is_needed_and_the_reason_is_fixed_text()
    {
        Assert.Empty(Validate(Seal()));
        Assert.Contains(Validate(Seal(key: "")), i => i.Severity == "error");
        Assert.Contains(Validate(Seal(key: "../bank")), i => i.Severity == "error");
        Assert.Contains(Validate(Seal(reason: "For {{customer.name}}")), i => i.Field == "reason");
        Assert.Contains(Validate(Seal(reason: "a\nb")), i => i.Field == "reason");
    }

    [Fact]
    public void A_locked_pdf_cant_be_sealed_and_a_sealed_one_cant_be_locked()
    {
        Assert.True(Has(Validate(Protect(), Seal()), "seal.protected_pdf", "seal"));
        Assert.True(Has(Validate(Seal(), Protect()), "seal.changed_after", "lock"));

        Assert.Empty(Validate(Protect("failed"), Seal())); // that branch has the open original
        Assert.False(Has(Validate(Protect(), Pdf(), Seal()), "seal.protected_pdf", "seal")); // another document
        Assert.False(Has(Validate(Seal(), Pdf(), Protect()), "seal.changed_after", "lock"));
    }

    [Fact]
    public void A_signed_document_cant_be_sealed()
    {
        Assert.True(Has(Validate(Sign(), Seal()), "seal.already_signed", "seal"));
        Assert.True(Has(Validate(Seal(), Seal("second")), "seal.already_signed", "second"));
        Assert.False(Has(Validate(Sign(), Pdf(), Seal()), "seal.already_signed", "seal"));
    }

    [Fact]
    public void Combining_after_the_seal_is_an_error_and_a_zip_is_not()
    {
        Assert.True(Has(Validate(Seal(), Combine()), "seal.changed_after", "combine"));
        Assert.True(Has(Validate(Seal(), Pdf(), Combine()), "seal.changed_after", "combine")); // it takes every PDF of the run
        Assert.True(Has(Validate(Seal(), Pack("pdf")), "seal.changed_after", "pack"));
        Assert.Empty(Validate(Seal(), Pack("zip")));
        Assert.Empty(Validate(Combine(), Seal()));
    }

    [Fact]
    public void Sending_the_sealed_copy_for_signature_is_a_warning()
    {
        Assert.True(Has(Validate(Seal(), Sign()), "seal.signature_after", "sign", "warning"));
        Assert.DoesNotContain(Validate(Seal(), Sign("")), i => i.Code == "seal.signature_after"); // simulated
    }
}
