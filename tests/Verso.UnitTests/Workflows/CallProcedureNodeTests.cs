using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Executions;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>The Call stored procedure node (ADR 0039): its catalog entry, its outputs from the effect, the name check and the design-time checks of the graph validator.</summary>
public sealed class CallProcedureNodeTests
{
    private static JsonObject Config(string effect = "reads", string? procedure = "dbo.GetAccountSummary", string? resultName = "account", string parameters = "accountNo = account.number")
    {
        var config = new JsonObject { ["connection"] = "core-banking", ["effect"] = effect, ["parameters"] = parameters, ["maxRows"] = 1, ["timeoutSeconds"] = 15 };
        if (procedure is not null) config["procedure"] = procedure;
        if (resultName is not null) config["resultName"] = resultName;
        return config;
    }

    private static JsonElement Element(JsonObject config) => JsonDocument.Parse(config.ToJsonString()).RootElement;

    private static JsonObject Node(string id, string type, JsonObject config, int x) =>
        new() { ["id"] = id, ["type"] = type, ["title"] = id, ["position"] = new JsonObject { ["x"] = x, ["y"] = 0 }, ["config"] = config };

    /// <summary>trigger → p → archive, p leaving by <paramref name="port"/> (found, or done for a procedure that changes data).</summary>
    private static WorkflowValidationDto Validate(JsonObject config, string? port = null)
    {
        port ??= (string?)config["effect"] == "changes" ? "done" : "found";
        var nodes = new JsonArray(
            Node("trigger", "api-trigger", new JsonObject { ["path"] = "/hooks/x", ["auth"] = "none" }, 0),
            Node("p", "call-procedure", config, 200),
            Node("archive", "archive", new JsonObject { ["folderPattern"] = "x", ["retention"] = "7y", ["metadata"] = new JsonArray() }, 400));
        var edges = new JsonArray(
            new JsonObject { ["id"] = "e1", ["source"] = "trigger", ["sourcePort"] = "out", ["target"] = "p", ["targetPort"] = "in" },
            new JsonObject { ["id"] = "e2", ["source"] = "p", ["sourcePort"] = port, ["target"] = "archive", ["targetPort"] = "in" });
        using var doc = JsonDocument.Parse(new JsonObject { ["nodes"] = nodes, ["edges"] = edges }.ToJsonString());
        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>());
    }

    private static List<WorkflowIssueDto> Errors(WorkflowValidationDto result) => [.. result.Issues.Where(i => i.Severity == GraphValidator.Error)];

    [Fact]
    public void Catalog_HasTheNode_WithItsSettings()
    {
        var type = Assert.Single(NodeCatalog.All, t => t.Type == "call-procedure");

        Assert.Equal(NodeCatalog.CallProcedure, type.Type);
        Assert.Equal(["in"], type.Inputs.Select(p => p.Id));
        var properties = type.ConfigSchema.GetProperty("properties");
        var connection = properties.GetProperty("connection");
        Assert.Equal("database-connection", connection.GetProperty("x-widget").GetString());
        Assert.True(connection.GetProperty("x-requires-procedures").GetBoolean());
        Assert.Equal(["reads", "changes"], properties.GetProperty("effect").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(StoredProcedureStep.MaxNameLength, properties.GetProperty("procedure").GetProperty("maxLength").GetInt32());
        Assert.Equal("reads", properties.GetProperty("resultName").GetProperty("x-showWhen").GetProperty("equals").GetString());
        Assert.False(properties.TryGetProperty("outputs", out _)); // no output parameters (owner decision 2026-12-13)
        Assert.Equal("reads", type.Defaults.GetProperty("effect").GetString());
    }

    [Fact]
    public void Ports_FollowTheEffect()
    {
        Assert.Equal(["found", "not-found", "failed"], StoredProcedureStep.Ports(Element(Config())).Select(p => p.Id));
        Assert.Equal(["done", "failed"], StoredProcedureStep.Ports(Element(Config("changes"))).Select(p => p.Id));
        Assert.Equal(["done", "failed"], NodeCatalog.OutputsOf(NodeCatalog.All.Single(t => t.Type == "call-procedure"), Element(Config("changes"))).Select(p => p.Id));
        Assert.True(StoredProcedureStep.Ports(Element(Config("changes"))).Single(p => p.Id == "done").Required);
        Assert.Equal("reads", StoredProcedureStep.Effect(Element(new JsonObject { ["effect"] = "other" })));
    }

    [Fact]
    public void OnlyAProcedureThatChangesData_ChangesTheOutsideWorld()
    {
        Assert.False(NodeCatalog.ChangesOutsideWorld("call-procedure", Element(Config())));
        Assert.True(NodeCatalog.ChangesOutsideWorld("call-procedure", Element(Config("changes"))));
        Assert.True(NodeCatalog.ChangesOutsideWorld("write-database", Element(new JsonObject())));
        Assert.False(NodeCatalog.ChangesOutsideWorld("query-database", Element(new JsonObject())));
    }

    [Theory]
    [InlineData("GetAccount")]
    [InlineData("dbo.GetAccount")]
    [InlineData("  billing.mark_sent_2  ")]
    [InlineData("_private.x")]
    public void CheckName_AcceptsOneOrTwoPartNames(string name) => Assert.Null(StoredProcedureStep.CheckName(name));

    [Theory]
    [InlineData("", "procedure.bad_name")]
    [InlineData("db.dbo.GetAccount", "procedure.bad_name")]
    [InlineData("[dbo].[GetAccount]", "procedure.bad_name")]
    [InlineData("dbo.GetAccount;DROP TABLE x", "procedure.bad_name")]
    [InlineData("dbo.Get Account", "procedure.bad_name")]
    [InlineData("dbo.1Get", "procedure.bad_name")]
    [InlineData("dbo.", "procedure.bad_name")]
    [InlineData("sys.objects_proc", "procedure.system_not_allowed")]
    [InlineData("INFORMATION_SCHEMA.x", "procedure.system_not_allowed")]
    [InlineData("mysql.x", "procedure.system_not_allowed")]
    [InlineData("sp_executesql", "procedure.system_not_allowed")]
    [InlineData("dbo.SP_who", "procedure.system_not_allowed")]
    [InlineData("master_xp_.xp_cmdshell", "procedure.system_not_allowed")]
    public void CheckName_RefusesOtherNames(string name, string code) => Assert.Equal(code, StoredProcedureStep.CheckName(name)?.Code);

    [Fact]
    public void CheckName_RefusesAPartLongerThan128()
    {
        Assert.Null(StoredProcedureStep.CheckName("a" + new string('b', 127)));
        Assert.Equal("procedure.bad_name", StoredProcedureStep.CheckName("a" + new string('b', 128))?.Code);
    }

    [Fact]
    public void AValidNode_HasNoErrors_ForBothEffects()
    {
        Assert.Empty(Errors(Validate(Config())));
        Assert.Empty(Errors(Validate(Config("changes", resultName: null)))); // a procedure that changes data keeps no data: no result name
    }

    [Theory]
    [InlineData("dbo.sp_executesql", "procedure")]
    [InlineData("a.b.c", "procedure")]
    public void ABadName_IsAnError_OnTheProcedureField(string name, string field)
    {
        var issue = Assert.Single(Errors(Validate(Config(procedure: name))));
        Assert.Equal(field, issue.Field);
        Assert.Equal(StoredProcedureStep.CheckName(name)!.Value.Message, issue.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("iteration")]
    public void AReadingProcedure_NeedsAUsableResultName(string resultName)
    {
        Assert.Contains(Errors(Validate(Config(resultName: resultName))), i => i.Field == "resultName");
    }

    [Fact]
    public void BadParameterLines_AreAnError()
    {
        Assert.Contains(Errors(Validate(Config(parameters: "accountNo = account.number\naccountNo = other.x"))), i => i.Field == "parameters");
    }

    [Fact]
    public void TheMainOutputMustBeConnected_AndTheOthersExplainWhatHappens()
    {
        var reads = Validate(Config(), port: "not-found");
        Assert.Contains(Errors(reads), i => i.NodeId == "p" && i.Port == "found");

        var changes = Validate(Config("changes", resultName: null), port: "failed");
        Assert.Contains(Errors(changes), i => i.NodeId == "p" && i.Port == "done");

        var connected = Validate(Config());
        Assert.Contains(connected.Issues, i => i.NodeId == "p" && i.Port == "failed" && i.Message.Contains("Rejected", StringComparison.Ordinal));
        Assert.Contains(connected.Issues, i => i.NodeId == "p" && i.Port == "not-found" && i.Message == "A procedure that returns no row ends the run here.");
    }

    [Fact]
    public void AProcedureThatChangesData_HasNoNotFoundOutput()
    {
        var result = Validate(Config("changes", resultName: null));
        Assert.DoesNotContain(result.Issues, i => i.NodeId == "p" && i.Port == "not-found");
        Assert.DoesNotContain(result.Issues, i => i.NodeId == "p" && i.Port == "found");
    }
}
