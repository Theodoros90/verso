using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Workflows;
using Verso.Domain.Templates;

namespace Verso.UnitTests.Workflows;

public sealed class GraphValidatorTests
{
    private static readonly Guid TemplateId = Guid.Parse("01a1c000-0000-7000-8000-000000000001");

    private static readonly Dictionary<Guid, TemplateRef> PublishedTemplate = new()
    {
        [TemplateId] = new TemplateRef(TemplateId, "Commercial invoice", new HashSet<int> { 1, 2 }),
    };

    /// <summary>The "Invoice standard" workflow from the M6 acceptance criteria: trigger → validate → generate PDF → archive.</summary>
    internal static JsonObject InvoiceStandard(Guid templateId, string version = "latest-published") => (JsonObject)JsonNode.Parse($$"""
        { "nodes": [
            { "id": "trigger", "type": "api-trigger", "title": "API trigger", "position": { "x": 0, "y": 80 }, "config": { "path": "/hooks/invoices", "auth": "hmac-sha256" } },
            { "id": "validate", "type": "validate", "title": "Validate invoice data", "position": { "x": 260, "y": 80 },
              "config": { "required": ["invoice.number", "customer.name"], "types": [ { "field": "invoice.date", "type": "date" }, { "field": "totals.gross", "type": "number" } ] } },
            { "id": "pdf", "type": "generate-pdf", "title": "Generate invoice PDF", "position": { "x": 520, "y": 80 },
              "config": { "templateId": "{{templateId}}", "templateVersion": "{{version}}", "fileName": "{{"{{"}}invoice.number{{"}}"}}.pdf" } },
            { "id": "archive", "type": "archive", "title": "Archive", "position": { "x": 780, "y": 80 },
              "config": { "folderPattern": "invoices/{{"{{"}}invoice.date|year{{"}}"}}", "retention": "7y", "metadata": [ { "key": "InvoiceNumber", "value": "{{"{{"}}invoice.number{{"}}"}}" } ] } } ],
          "edges": [
            { "id": "e1", "source": "trigger", "sourcePort": "out", "target": "validate", "targetPort": "in" },
            { "id": "e2", "source": "validate", "sourcePort": "valid", "target": "pdf", "targetPort": "in" },
            { "id": "e3", "source": "pdf", "sourcePort": "success", "target": "archive", "targetPort": "in" } ] }
        """)!;

    private static WorkflowValidationDto Validate(JsonNode definition, IReadOnlyDictionary<Guid, TemplateRef>? templates = null)
    {
        using var doc = JsonDocument.Parse(definition.ToJsonString());
        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return GraphValidator.Validate(parsed!, templates ?? PublishedTemplate);
    }

    private static List<string> Codes(WorkflowValidationDto v, string severity = GraphValidator.Error) =>
        [.. v.Issues.Where(i => i.Severity == severity).Select(i => $"{i.NodeId}:{i.Code}")];

    [Fact]
    public void InvoiceStandard_IsValid_WithWarningsOnlyForTheOptionalPorts()
    {
        var result = Validate(InvoiceStandard(TemplateId));

        Assert.True(result.Valid);
        Assert.Empty(Codes(result));
        Assert.Equal(["validate:port.unconnected", "pdf:port.unconnected"], Codes(result, GraphValidator.Warning));
        Assert.Contains(result.Issues, i => i.Port == "invalid" && i.Message == "Invalid records will end the run as Rejected.");
    }

    [Fact]
    public void TemplateWithoutPublishedVersion_IsAnError()
    {
        var draftOnly = new Dictionary<Guid, TemplateRef> { [TemplateId] = new(TemplateId, "Commercial invoice", new HashSet<int>()) };

        var result = Validate(InvoiceStandard(TemplateId), draftOnly);

        Assert.False(result.Valid);
        var issue = Assert.Single(result.Issues, i => i.Code == "template.not_published");
        Assert.Equal("pdf", issue.NodeId);
        Assert.Equal("templateVersion", issue.Field);
    }

    /// <summary>The standard workflow with a Generate HTML email step in place of the PDF.</summary>
    private static JsonObject WithEmail(JsonObject config)
    {
        var definition = InvoiceStandard(TemplateId);
        var pdf = definition["nodes"]!.AsArray().Single(n => (string)n!["id"]! == "pdf")!;
        (pdf["type"], pdf["config"]) = ("generate-email", config);
        return definition;
    }

    [Fact]
    public void ATemplateOfTheOtherKind_IsRefused_InBothDirections()
    {
        var email = new Dictionary<Guid, TemplateRef> { [TemplateId] = PublishedTemplate[TemplateId] with { Kind = TemplateKind.Email } };
        var step = new JsonObject { ["source"] = "template", ["templateId"] = TemplateId.ToString(), ["templateVersion"] = "latest-published", ["fileName"] = "a.html" };

        Assert.Contains("pdf:template.wrong_kind", Codes(Validate(InvoiceStandard(TemplateId), email)));
        Assert.Contains("pdf:template.wrong_kind", Codes(Validate(WithEmail((JsonObject)step.DeepClone()))));
        Assert.True(Validate(WithEmail((JsonObject)step.DeepClone()), email).Valid);

        step["templateId"] = "";
        var issue = Assert.Single(Validate(WithEmail(step), email).Issues, i => i.Severity == GraphValidator.Error);
        Assert.Equal(("config.required", "templateId"), (issue.Code, issue.Field));
    }

    [Fact]
    public void AnEmailTypedInTheStep_StillNeedsItsOwnTexts_AndASavedOneIsUnchanged()
    {
        JsonObject Saved() => (JsonObject)JsonNode.Parse("""{ "layout": "invoice", "subject": "Hello", "body": "Hello", "fileName": "a.html", "darkMode": true }""")!;
        Assert.True(Validate(WithEmail(Saved())).Valid);

        foreach (var field in new[] { "layout", "subject", "body", "darkMode" })
        {
            var config = Saved();
            config.Remove(field);
            Assert.Equal(field, Assert.Single(Validate(WithEmail(config)).Issues, i => i.Code == "config.required").Field);
        }
    }

    [Fact]
    public void SpecificVersion_MustBePublished_AndTheTemplateMustExist()
    {
        Assert.Contains("pdf:template.not_published", Codes(Validate(InvoiceStandard(TemplateId, "3"))));
        Assert.True(Validate(InvoiceStandard(TemplateId, "2")).Valid);
        Assert.Contains("pdf:template.not_found", Codes(Validate(InvoiceStandard(Guid.NewGuid()))));
    }

    [Fact]
    public void DisconnectedGraph_ReportsEachProblemOnItsNode()
    {
        var def = InvoiceStandard(TemplateId);
        def["edges"]!.AsArray().RemoveAt(2); // pdf → archive

        var codes = Codes(Validate(def));

        Assert.Contains("pdf:port.unconnected", codes);   // required 'success'
        Assert.Contains("archive:node.unreachable", codes);
    }

    [Fact]
    public void Cycles_DuplicateOutputs_UnknownPortsAndNodes_AreErrors()
    {
        var def = InvoiceStandard(TemplateId);
        var edges = def["edges"]!.AsArray();
        edges.Add(JsonNode.Parse("""{ "id": "loop", "source": "pdf", "sourcePort": "failed", "target": "validate", "targetPort": "in" }"""));
        edges.Add(JsonNode.Parse("""{ "id": "dup", "source": "validate", "sourcePort": "valid", "target": "archive", "targetPort": "in" }"""));
        edges.Add(JsonNode.Parse("""{ "id": "bad", "source": "trigger", "sourcePort": "nope", "target": "archive", "targetPort": "in" }"""));
        edges.Add(JsonNode.Parse("""{ "id": "ghost", "source": "trigger", "sourcePort": "out", "target": "missing", "targetPort": "in" }"""));

        var issues = Validate(def).Issues.Where(i => i.Severity == GraphValidator.Error).ToList();

        Assert.Contains(issues, i => i.Code == "graph.cycle" && i.EdgeId == "loop");
        Assert.Contains(issues, i => i.Code == "edge.duplicate_output" && i.EdgeId == "dup");
        Assert.Contains(issues, i => i.Code == "edge.unknown_port" && i.EdgeId == "bad");
        Assert.Contains(issues, i => i.Code == "edge.unknown_node" && i.EdgeId == "ghost");
    }

    [Fact]
    public void Triggers_AtLeastOne()
    {
        var none = InvoiceStandard(TemplateId);
        none["nodes"]!.AsArray().RemoveAt(0);
        none["edges"]!.AsArray().RemoveAt(0);
        Assert.Contains(":graph.no_trigger", Codes(Validate(none)));
    }

    /// <summary>ADR 0095: several inputs of one kind share the workflow's steps.</summary>
    [Fact]
    public void SeveralInputs_OfOneType_AreValid()
    {
        var two = InvoiceStandard(TemplateId);
        AddInput(two, "t2", "api-trigger", """{ "path": "/hooks/invoices", "auth": "hmac-sha256" }""");
        AddInput(two, "t3", "api-trigger", """{ "path": "/hooks/other", "auth": "none" }""");

        var result = Validate(two);

        Assert.True(result.Valid, string.Join("; ", Codes(result)));
    }

    private static void AddInput(JsonNode definition, string id, string type, string config)
    {
        definition["nodes"]!.AsArray().Add(JsonNode.Parse($$"""{ "id": "{{id}}", "type": "{{type}}", "title": "Input {{id}}", "position": { "x": 0, "y": 300 }, "config": {{config}} }"""));
        definition["edges"]!.AsArray().Add(JsonNode.Parse($$"""{ "id": "e-{{id}}", "source": "{{id}}", "sourcePort": "out", "target": "validate", "targetPort": "in" }"""));
    }

    private static string FolderConfig(string source, string processed, string failed, string pattern = "*.json", bool includeSubfolders = false) => new JsonObject
    {
        ["sourcePath"] = source, ["pattern"] = pattern, ["includeSubfolders"] = includeSubfolders, ["interval"] = "every-minute", ["processedPath"] = processed, ["failedPath"] = failed,
    }.ToJsonString();

    private static List<WorkflowIssueDto> PairIssues(string type, string first, string second)
    {
        var definition = InvoiceStandard(TemplateId);
        AddInput(definition, "a", type, first);
        AddInput(definition, "b", type, second);
        return [.. Validate(definition).Issues.Where(i => i.Code is "input.destination_read" or "input.same_source" or "form.several_customer_forms")];
    }

    /// <summary>ADR 0095: files one Folder input moves away must not land where the other one reads.</summary>
    [Fact]
    public void TwoFolderInputs_AreCheckedAgainstEachOther()
    {
        Assert.Empty(PairIssues("folder-input", FolderConfig(@"C:\in\a", @"C:\done\a", @"C:\bad\a"), FolderConfig(@"C:\in\b", @"C:\done\a", @"C:\bad\a"))); // shared destinations are fine

        var chained = Assert.Single(PairIssues("folder-input", FolderConfig(@"C:\in\a", @"C:\in\b", @"C:\bad\a"), FolderConfig(@"C:\in\b", @"C:\done\b", @"C:\bad\b")));
        Assert.Equal((GraphValidator.Error, "input.destination_read", "a", "processedPath"), (chained.Severity, chained.Code, chained.NodeId, chained.Field));

        var same = Assert.Single(PairIssues("folder-input", FolderConfig(@"C:\in", @"C:\done\a", @"C:\bad\a"), FolderConfig(@"C:\in", @"C:\done\b", @"C:\bad\b")));
        Assert.Equal((GraphValidator.Warning, "input.same_source", "b"), (same.Severity, same.Code, same.NodeId));

        Assert.Empty(PairIssues("folder-input", FolderConfig(@"C:\in", @"C:\done\a", @"C:\bad\a"), FolderConfig(@"C:\in", @"C:\done\b", @"C:\bad\b", "*.xml"))); // one folder, two kinds of file
    }

    [Fact]
    public void TwoSftpInputs_AreCheckedAgainstEachOther()
    {
        static string Config(string connection, string folder, string processed) => $$"""
            { "connection": "{{connection}}", "folder": "{{folder}}", "pattern": "", "poll": "every-minute", "processedFolder": "{{processed}}", "failedFolder": "/failed" }
            """;

        Assert.Empty(PairIssues("sftp-folder", Config("bank", "/a", "/done"), Config("bank", "/b", "/done")));
        Assert.Empty(PairIssues("sftp-folder", Config("bank", "/a", "/b"), Config("partner", "/b", "/done"))); // two servers
        Assert.Equal(["input.destination_read"], PairIssues("sftp-folder", Config("bank", "/a", "/b"), Config("bank", "/b", "/done")).Select(i => i.Code));
        Assert.Equal(["input.same_source"], PairIssues("sftp-folder", Config("bank", "/a", "/done"), Config("bank", "/a", "/done")).Select(i => i.Code));
    }

    [Fact]
    public void Forms_AnyNumberForStaff_ButOneForCustomers()
    {
        static string Form(string access) => $$"""
            { "name": "Request", "access": "{{access}}", "fields": [ { "label": "Customer", "path": "customer.id", "type": "text", "required": true } ] }
            """;

        Assert.Empty(PairIssues("form-submission", Form("staff"), Form("staff")));
        Assert.Empty(PairIssues("form-submission", Form("staff"), Form("portal-customers")));
        var second = Assert.Single(PairIssues("form-submission", Form("portal-customers"), Form("portal-customers")));
        Assert.Equal(("form.several_customer_forms", "b"), (second.Code, second.NodeId));
    }

    /// <summary>ADR 0055: inputs of different types may share the workflow's steps; a step reached from only one of them still counts as reachable.</summary>
    [Fact]
    public void SeveralInputs_OfDifferentTypes_AreValid_AndEachReachesItsSteps()
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]!.AsArray().Add(JsonNode.Parse("""{ "id": "manual", "type": "manual-trigger", "title": "Run by hand", "position": { "x": 0, "y": 300 }, "config": { "ask": "Invoice number", "field": "invoice.number" } }"""));
        definition["nodes"]!.AsArray().Add(JsonNode.Parse("""{ "id": "check", "type": "validate", "title": "Check by hand", "position": { "x": 120, "y": 300 }, "config": { "required": ["invoice.number"], "types": [] } }"""));
        definition["edges"]!.AsArray().Add(JsonNode.Parse("""{ "id": "m1", "source": "manual", "sourcePort": "out", "target": "check", "targetPort": "in" }"""));
        definition["edges"]!.AsArray().Add(JsonNode.Parse("""{ "id": "m2", "source": "check", "sourcePort": "valid", "target": "pdf", "targetPort": "in" }""")); // meets the API path at the PDF

        var result = Validate(definition);

        Assert.True(result.Valid, string.Join("; ", Codes(result)));
        Assert.DoesNotContain(result.Issues, i => i.Code == "node.unreachable");
    }

    [Fact]
    public void SeveralInputs_AStepNoInputReaches_IsUnreachable()
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]!.AsArray().Add(ErpTrigger("erp"));
        definition["edges"]!.AsArray().Add(JsonNode.Parse("""{ "id": "e9", "source": "erp", "sourcePort": "out", "target": "validate", "targetPort": "in" }"""));
        definition["nodes"]!.AsArray().Add(JsonNode.Parse("""{ "id": "lonely", "type": "archive", "title": "Lonely", "position": { "x": 0, "y": 600 }, "config": { "folderPattern": "x", "retention": "7y", "metadata": [] } }"""));

        var issue = Assert.Single(Validate(definition).Issues, i => i.Code == "node.unreachable");
        Assert.Equal("lonely", issue.NodeId);
        Assert.Contains("any of the inputs", issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Settings_AreCheckedAgainstTheNodeSchema()
    {
        var def = InvoiceStandard(TemplateId);
        var nodes = def["nodes"]!.AsArray();
        nodes[1]!["config"] = JsonNode.Parse("""{ "required": [], "types": [] }""");                                    // no rules
        nodes[2]!["config"]!["fileName"] = "";                                                                            // required
        nodes[3]!["config"]!["retention"] = "forever";                                                                     // not in enum
        nodes[3]!["config"]!["metadata"] = JsonNode.Parse("""[ { "key": "1bad", "value": "x" } ]""");                     // pattern
        nodes[3]!["config"]!["colour"] = "red";                                                                            // unknown

        var issues = Validate(def).Issues;

        Assert.Contains(issues, i => i.NodeId == "validate" && i.Code == "config.required" && i.Message.StartsWith("Add at least one rule", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.NodeId == "pdf" && i.Field == "fileName" && i.Message == "Output filename pattern is required.");
        Assert.Contains(issues, i => i.NodeId == "archive" && i.Field == "retention");
        Assert.Contains(issues, i => i.NodeId == "archive" && i.Field == "metadata[0].key");
        Assert.Contains(issues, i => i.NodeId == "archive" && i.Field == "colour" && i.Code == "config.unknown");
    }

    [Fact]
    public void UnknownNodeType_IsAnErrorOnThatNode()
    {
        var def = InvoiceStandard(TemplateId);
        def["nodes"]!.AsArray()[3]!["type"] = "print-letter";

        Assert.Contains("archive:node.unknown_type", Codes(Validate(def)));
    }

    [Fact]
    public void Parser_RejectsBrokenStructure_WithFieldPaths()
    {
        using var doc = JsonDocument.Parse("""
            { "nodes": [ { "id": "a b", "type": "validate", "title": "x", "position": { "x": "1", "y": 0 }, "config": [] },
                         { "id": "n", "type": "validate", "title": "x", "position": { "x": 1, "y": 0 }, "config": {}, "extra": 1 },
                         { "id": "n", "type": "validate", "title": "x", "position": { "x": 1, "y": 0 }, "config": {} } ],
              "edges": [], "meta": {} }
            """);

        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);

        Assert.Null(parsed);
        Assert.Contains("definition.meta", errors.Keys);
        Assert.Contains("definition.nodes[0].id", errors.Keys);
        Assert.Contains("definition.nodes[0].position", errors.Keys);
        Assert.Contains("definition.nodes[0].config", errors.Keys);
        Assert.Contains("definition.nodes[1].extra", errors.Keys);
        Assert.Contains("definition.nodes[2].id", errors.Keys); // duplicate
    }

    [Theory]
    [InlineData("samplePayload", "", true)]
    [InlineData("samplePayload", "{ \"invoice\": { \"number\": \"INV-1\" } }", true)]
    [InlineData("samplePayload", "[1, 2]", false)]
    [InlineData("samplePayload", "{ not json", false)]
    [InlineData("expectedSchema", "{ \"type\": \"object\" }", true)]
    [InlineData("expectedSchema", "\"object\"", false)]
    [InlineData("expectedSchema", "{ type: object }", false)]
    public void ApiTrigger_SchemaAndSample_MustBeBlankOrAJsonObject(string field, string text, bool valid)
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]![0]!["config"]![field] = text;

        var result = Validate(definition);

        Assert.Equal(valid, !result.Issues.Any(i => i.NodeId == "trigger" && i.Code == "config.invalid" && i.Field == field));
    }

    [Theory]
    [InlineData(null, "config.required")]
    [InlineData("hooks/invoices", "config.invalid")]
    [InlineData("/hooks/in voices", "config.invalid")]
    public void ApiTrigger_Path_IsRequiredAndStartsWithASlash(string? path, string code)
    {
        var definition = InvoiceStandard(TemplateId);
        var config = definition["nodes"]![0]!["config"]!.AsObject();
        if (path is null) config.Remove("path");
        else config["path"] = path;

        var result = Validate(definition);

        Assert.Contains(result.Issues, i => i.NodeId == "trigger" && i.Code == code && i.Field == "path");
        Assert.False(result.Valid);
    }

    [Fact]
    public void ApiTrigger_Defaults_AreValid()
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]![0]!["config"] = JsonNode.Parse(NodeCatalog.Find(NodeCatalog.ApiTrigger)!.Defaults.GetRawText());

        var result = Validate(definition);

        Assert.True(result.Valid);
        Assert.DoesNotContain(result.Issues, i => i.NodeId == "trigger");
    }


    private static JsonNode ErpTrigger(string id = "trigger", string entity = "Invoices") => JsonNode.Parse($$"""
        { "id": "{{id}}", "type": "erp-connector", "title": "ERP connector", "position": { "x": 0, "y": 80 },
          "config": { "system": "sap-s4hana", "entity": "{{entity}}", "mode": "nightly" } }
        """)!;

    [Fact]
    public void ErpConnector_CanBeTheTrigger()
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]![0] = ErpTrigger();

        var result = Validate(definition);

        Assert.True(result.Valid);
        Assert.DoesNotContain(result.Issues, i => i.NodeId == "trigger");
    }

    [Fact]
    public void ErpConnector_NextToAnApiTrigger_IsASecondInput_ThatMustBeConnected()
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]!.AsArray().Add(ErpTrigger("erp"));
        Assert.Equal(["erp:port.unconnected"], Codes(Validate(definition)));

        definition["edges"]!.AsArray().Add(JsonNode.Parse("""{ "id": "e9", "source": "erp", "sourcePort": "out", "target": "validate", "targetPort": "in" }"""));
        Assert.Empty(Codes(Validate(definition)));
    }

    [Fact]
    public void ErpConnector_NeedsARecordType_AndAKnownSystem()
    {
        var definition = InvoiceStandard(TemplateId);
        var erp = ErpTrigger(entity: " ");
        erp["config"]!["system"] = "salesforce";
        definition["nodes"]![0] = erp;

        var result = Validate(definition);

        Assert.Contains(result.Issues, i => i.NodeId == "trigger" && i.Code == "config.required" && i.Field == "entity");
        Assert.Contains(result.Issues, i => i.NodeId == "trigger" && i.Field == "system");
    }

    private static JsonObject RealErpTrigger(string system = "dynamics-365", string path = "/companies(1)/salesInvoices", string filter = "status eq 'Open'", string query = "", string listPath = "", string keyFields = "id", string cron = "*/15 * * * *") =>
        new JsonObject
        {
            ["id"] = "trigger", ["type"] = "erp-connector", ["title"] = "ERP connector", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
            ["config"] = new JsonObject
            {
                ["system"] = system, ["connection"] = "erp", ["path"] = path, ["filter"] = filter, ["query"] = query, ["listPath"] = listPath, ["keyFields"] = keyFields, ["cron"] = cron, ["tz"] = "UTC",
            },
        };

    /// <summary>ADR 0096: with a connection the step needs a path, key fields and a schedule; the simulated settings are not asked for.</summary>
    [Theory]
    [InlineData("dynamics-365", "id")]
    [InlineData("sap-s4hana", "CompanyCode, AccountingDocument, FiscalYear")]
    [InlineData("oracle-netsuite", "")] // always the id its list gives
    [InlineData("other", "header.id")]
    public void ErpConnector_WithAConnection_IsValid(string system, string keyFields)
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]![0] = RealErpTrigger(system, keyFields: keyFields);

        Assert.DoesNotContain(Validate(definition).Issues, i => i.NodeId == "trigger");
    }

    public static TheoryData<string, string> BadErpSettings => new()
    {
        { "path", "" }, { "path", "invoices" }, { "path", "/a/../b" }, { "path", "/a?b=1" }, { "path", "/a/{{customer.id}}" },
        { "filter", "id eq '{{customer.id}}'" }, { "query", "$top = 5" }, { "query", "nothing" },
        { "keyFields", "" }, { "keyFields", "a b" }, { "keyFields", "a, a" }, { "keyFields", "a,b,c,d,e,f" },
        { "cron", "" }, { "cron", "0 0 31 2 *" },
    };

    [Theory]
    [MemberData(nameof(BadErpSettings))]
    public void ErpConnector_WithAConnection_SaysWhichSettingIsWrong(string field, string value)
    {
        var definition = InvoiceStandard(TemplateId);
        var trigger = RealErpTrigger();
        trigger["config"]![field] = value;
        definition["nodes"]![0] = trigger;

        Assert.Contains(Validate(definition).Issues, i => i.NodeId == "trigger" && i.Field == field && i.Severity == "error");
    }

    [Fact]
    public void FileUpload_CanBeTheTrigger_AndNeedsAcceptedTypesAndKnownOptions()
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]![0] = JsonNode.Parse("""
            { "id": "trigger", "type": "file-upload", "title": "File upload", "position": { "x": 0, "y": 80 },
              "config": { "accept": "PDF, XML, CSV", "maxSize": "25mb", "who": "staff" } }
            """);
        Assert.True(Validate(definition).Valid);

        definition["nodes"]![0]!["config"] = JsonNode.Parse("""{ "accept": "", "maxSize": "1gb", "who": "staff" }""");
        var result = Validate(definition);

        Assert.Contains(result.Issues, i => i.NodeId == "trigger" && i.Code == "config.required" && i.Field == "accept");
        Assert.Contains(result.Issues, i => i.NodeId == "trigger" && i.Field == "maxSize");
        Assert.False(result.Valid);
    }

    [Theory]
    [InlineData("sftp-folder")]
    [InlineData("ftps-folder")]
    public void RemoteFolderInput_CustomPollNeedsItsMilliseconds(string type)
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]![0] = new JsonObject
        {
            ["id"] = "trigger", ["type"] = type, ["title"] = "Remote folder", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
            ["config"] = new JsonObject { ["connection"] = "partner", ["folder"] = "/inbound", ["pattern"] = "*.json", ["poll"] = "custom", ["processedFolder"] = "/inbound/done", ["failedFolder"] = "/inbound/bad" },
        };
        Assert.Contains(Validate(definition).Issues, i => i.NodeId == "trigger" && i.Field == "pollMs" && i.Severity == GraphValidator.Error);

        definition["nodes"]![0]!["config"]!["pollMs"] = 30_000;
        Assert.DoesNotContain(Validate(definition).Issues, i => i.NodeId == "trigger" && i.Severity == GraphValidator.Error);

        definition["nodes"]![0]!["config"]!["pollMs"] = 5_000; // below the 15-second minimum
        Assert.Contains(Validate(definition).Issues, i => i.NodeId == "trigger" && i.Field == "pollMs");
    }

    private static JsonObject SftpTrigger(string host, string folder = "/inbound", string pattern = "*.xml") => new JsonObject
    {
        ["id"] = "trigger", ["type"] = "sftp-folder", ["title"] = "SFTP folder", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
        ["config"] = new JsonObject { ["host"] = host, ["folder"] = folder, ["pattern"] = pattern, ["poll"] = "every-5-minutes" },
    };

    [Theory]
    [InlineData("sftp.example.com", "/inbound", "*.xml", true)]
    [InlineData("sftp.example.com", "/in bound/2026", "", true)]
    [InlineData("", "/inbound", "*.xml", false)]                       // host is required
    [InlineData("user:secret@sftp.example.com", "/inbound", "", false)] // no credentials in the host
    [InlineData("sftp://sftp.example.com", "/inbound", "", false)]     // no URL
    [InlineData("sftp.example.com", "inbound", "", false)]             // folder starts with /
    [InlineData("sftp.example.com", "/inbound", "../*.xml", false)]    // file pattern has no path parts
    public void SftpFolder_NeedsAPlainHostAndAFolder(string host, string folder, string pattern, bool valid)
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]![0] = SftpTrigger(host, folder, pattern);

        var result = Validate(definition);

        Assert.Equal(valid, !result.Issues.Any(i => i.NodeId == "trigger" && i.Severity == GraphValidator.Error));
    }

    [Theory]
    [InlineData("/inbound/processed", "/inbound/failed", null)]
    [InlineData("", "/inbound/failed", "processedFolder")]          // where processed files go is required with a connection
    [InlineData("/inbound", "/inbound/failed", "processedFolder")]  // never the folder that is read
    [InlineData("/inbound/processed", "", "failedFolder")]
    public void SftpFolder_WithAConnection_NeedsNoHostButTheFoldersFilesMoveTo(string processed, string failed, string? field)
    {
        var definition = InvoiceStandard(TemplateId);
        var trigger = SftpTrigger("");
        var config = trigger["config"]!.AsObject();
        config["connection"] = "partner-sftp";
        config["processedFolder"] = processed;
        config["failedFolder"] = failed;
        definition["nodes"]![0] = trigger;

        var errors = Validate(definition).Issues.Where(i => i.NodeId == "trigger" && i.Severity == GraphValidator.Error).ToList();

        if (field is null)
        {
            Assert.Empty(errors);
        }
        else
        {
            Assert.Contains(errors, i => i.Field == field);
        }
    }

    [Theory]
    [InlineData("Agreement request", "staff", "{\"customerId\":\"C-001\"}", true)]
    [InlineData("Agreement request", "portal-customers", "{}", true)]
    [InlineData("", "staff", "{}", false)]                  // form name is required
    [InlineData("Agreement request", "everyone", "{}", false)] // access is one of the listed choices
    [InlineData("Agreement request", "staff", "{not json", false)]
    [InlineData("Agreement request", "staff", "[1]", false)]  // a JSON object, not a list
    public void FormSubmission_NeedsANameAnAccessChoiceAndASampleObject(string name, string access, string sample, bool valid)
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]![0] = new JsonObject
        {
            ["id"] = "trigger", ["type"] = "form-submission", ["title"] = "Form submission", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
            ["config"] = new JsonObject { ["name"] = name, ["access"] = access, ["sample"] = sample },
        };

        var result = Validate(definition);

        Assert.Equal(valid, !result.Issues.Any(i => i.NodeId == "trigger" && i.Severity == GraphValidator.Error));
    }

    [Theory]
    [InlineData("staff", """[ { "label": "Customer ID", "path": "customerId", "type": "text", "required": true } ]""", null)]
    [InlineData("staff", """[ { "label": "Kind", "path": "kind", "type": "choice", "options": "A, B" } ]""", null)]
    [InlineData("portal-customers", """[ { "label": "Customer ID", "path": "customerId", "type": "text" } ]""", null)] // a customer form (ADR 0071)
    [InlineData("portal-customers", """[ { "label": "ID scan", "path": "scan", "type": "file" } ]""", "config.invalid")] // no files on a customer form
    [InlineData("portal-customers", """[ { "label": "Ref", "path": "formRequest.ref", "type": "text" } ]""", "config.invalid")] // reserved for the link's values
    [InlineData("staff", """[ { "label": "ID scan", "path": "scan", "type": "file", "accept": "PDF, PNG", "maxSize": "10mb" } ]""", null)] // ADR 0070
    [InlineData("staff", """[ { "label": "ID scan", "path": "scan", "type": "file", "accept": "EXE" } ]""", "config.invalid")]
    [InlineData("staff", """[ { "label": "Holders", "path": "holders", "type": "list", "min": 1, "max": 4 }, { "label": "Name", "path": "name", "type": "text", "section": "holders" } ]""", null)]
    [InlineData("staff", """[ { "label": "Name", "path": "name", "type": "text", "section": "holders" }, { "label": "Holders", "path": "holders", "type": "list" } ]""", "config.invalid")] // the section comes first
    [InlineData("staff", """[ { "label": "Holders", "path": "holders", "type": "list", "min": 5, "max": 2 } ]""", "config.invalid")]
    [InlineData("staff", """[ { "label": "Urgent", "path": "urgent", "type": "yes-no" }, { "label": "Reason", "path": "reason", "type": "text", "showField": "urgent", "showOp": "equals", "showValue": "true" } ]""", null)]
    [InlineData("staff", """[ { "label": "Reason", "path": "reason", "type": "text", "showField": "urgent", "showOp": "equals", "showValue": "true" }, { "label": "Urgent", "path": "urgent", "type": "yes-no" } ]""", "config.invalid")] // an earlier field only
    [InlineData("staff", """[ { "label": "Urgent", "path": "urgent", "type": "yes-no" }, { "label": "Reason", "path": "reason", "type": "text", "showField": "urgent", "showOp": "equals" } ]""", "config.invalid")] // a comparison needs a value
    [InlineData("staff", """[ { "label": "Customer ID", "path": "customer id", "type": "text" } ]""", "config.invalid")]
    [InlineData("staff", """[ { "label": "A", "path": "a", "type": "text" }, { "label": "B", "path": "a.b", "type": "text" } ]""", "config.invalid")]
    [InlineData("staff", """[ { "label": "Kind", "path": "kind", "type": "choice", "options": "" } ]""", "config.invalid")]
    [InlineData("staff", """[ { "label": "Kind", "path": "kind", "type": "colour" } ]""", "config.invalid")] // the type is one of the listed ones
    public void FormSubmission_WithFields_IsAStaffFormEveryFieldOfWhichCanBeFilledIn(string access, string fields, string? code)
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]![0] = new JsonObject
        {
            ["id"] = "trigger", ["type"] = "form-submission", ["title"] = "Form submission", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
            ["config"] = new JsonObject { ["name"] = "Agreement request", ["access"] = access, ["fields"] = JsonNode.Parse(fields) },
        };

        var result = Validate(definition);

        var errors = result.Issues.Where(i => i.NodeId == "trigger" && i.Severity == GraphValidator.Error).ToList();
        if (code is null)
        {
            Assert.Empty(errors);
            // A form checks the data, so its Failed output matters: left unconnected, the validator says what happens.
            Assert.Contains(result.Issues, i => i.NodeId == "trigger" && i.Code == "port.unconnected" && i.Port == "failed");
        }
        else
        {
            Assert.Contains(errors, i => i.Code == code);
        }
    }

    [Fact]
    public void FormSubmission_WithoutFields_NeedsItsSample_AndHasNoFailedWarning()
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]![0] = new JsonObject
        {
            ["id"] = "trigger", ["type"] = "form-submission", ["title"] = "Form submission", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
            ["config"] = new JsonObject { ["name"] = "Agreement request", ["access"] = "staff" },
        };

        var result = Validate(definition);

        Assert.Contains(result.Issues, i => i.NodeId == "trigger" && i.Severity == GraphValidator.Error && i.Field == "fields");
        Assert.DoesNotContain(result.Issues, i => i.NodeId == "trigger" && i.Port == "failed");
    }

    [Theory]
    [InlineData("Core banking", "SELECT * FROM customers WHERE customer_id = :customerId", "{\"customerId\":\"C-001\"}", true)]
    [InlineData("Core banking", "  select 1", "{}", true)]
    [InlineData("", "SELECT 1", "{}", false)]                       // connection is required
    [InlineData("Core banking", "DELETE FROM customers", "{}", false)] // read-only: SELECT only
    [InlineData("Core banking", "SELECT 1", "{not json", false)]    // parameters are a JSON object
    [InlineData("Core banking", "SELECT 1", "[1]", false)]
    public void DatabaseQuery_NeedsAConnectionAReadOnlyQueryAndJsonParameters(string conn, string query, string args, bool valid)
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]![0] = new JsonObject
        {
            ["id"] = "trigger", ["type"] = "database-query", ["title"] = "Database query", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
            ["config"] = new JsonObject { ["conn"] = conn, ["query"] = query, ["params"] = args },
        };

        var result = Validate(definition);

        Assert.Equal(valid, !result.Issues.Any(i => i.NodeId == "trigger" && i.Severity == GraphValidator.Error));
    }

    [Theory]
    [InlineData("SELECT id, name FROM customers WHERE status = 'NEW'", "id", "*/15 * * * *", null)]
    [InlineData("WITH n AS (SELECT id FROM t) SELECT id FROM n", "id", "0 7 * * MON-FRI", null)]
    [InlineData("", "id", "*/15 * * * *", "sql")]                                       // the SELECT is required
    [InlineData("DELETE FROM customers WHERE id = 1", "id", "*/15 * * * *", "sql")]      // read-only: SqlGuard
    [InlineData("SELECT id FROM customers WHERE branch = @branch", "id", "* * * * *", "sql")] // no run data: no @parameters
    [InlineData("SELECT id FROM customers", "", "*/15 * * * *", "keyColumn")]          // the key column is required
    [InlineData("SELECT id FROM customers", "id", "", "cron")]                          // the schedule is required
    [InlineData("SELECT id FROM customers", "id", "* * L * *", "cron")]                 // unsupported cron syntax
    [InlineData("SELECT id FROM customers", "id", "0 0 31 2 *", "cron")]                // never comes round
    public void DatabaseQuery_WithAConnection_NeedsAParameterFreeSelectAKeyColumnAndASchedule(string sql, string keyColumn, string cron, string? badField)
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]![0] = new JsonObject
        {
            ["id"] = "trigger", ["type"] = "database-query", ["title"] = "Database query", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
            ["config"] = new JsonObject { ["connection"] = "core-db", ["sql"] = sql, ["keyColumn"] = keyColumn, ["cron"] = cron, ["tz"] = "Europe/Nicosia", ["maxRows"] = 50, ["timeoutSeconds"] = 30 },
        };

        var errors = Validate(definition).Issues.Where(i => i.NodeId == "trigger" && i.Severity == GraphValidator.Error).ToList();

        if (badField is null)
        {
            Assert.Empty(errors);
        }
        else
        {
            Assert.Contains(errors, e => e.Field == badField);
        }
    }

    [Theory]
    [InlineData("X core-db")]   // the whole key must match, not only its end
    [InlineData("Core-DB")]
    public void DatabaseQuery_RefusesAConnectionKeyOfTheWrongShape(string connection)
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]![0] = new JsonObject
        {
            ["id"] = "trigger", ["type"] = "database-query", ["title"] = "Database query", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
            ["config"] = new JsonObject { ["connection"] = connection, ["sql"] = "SELECT id FROM t", ["keyColumn"] = "id", ["cron"] = "0 * * * *", ["tz"] = "UTC" },
        };

        Assert.Contains(Validate(definition).Issues, i => i.NodeId == "trigger" && i.Severity == GraphValidator.Error && i.Field == "connection");
    }

    [Fact]
    public void DatabaseQuery_WithAConnection_DoesNotNeedTheSimulatedSettings()
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]![0] = new JsonObject
        {
            ["id"] = "trigger", ["type"] = "database-query", ["title"] = "Database query", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
            ["config"] = new JsonObject { ["connection"] = "core-db", ["sql"] = "SELECT id FROM t", ["keyColumn"] = "id", ["cron"] = "0 * * * *", ["tz"] = "UTC" },
        };

        Assert.DoesNotContain(Validate(definition).Issues, i => i.NodeId == "trigger" && i.Severity == GraphValidator.Error);
    }

    [Theory]
    [InlineData("accounts@example.com", "Inbox", true)]
    [InlineData("accounts@example.com", "Accounts/Invoices", true)]
    [InlineData("", "Inbox", false)]                              // mailbox is required
    [InlineData("accounts", "Inbox", false)]                      // not an address
    [InlineData("Accounts <accounts@example.com>", "Inbox", false)] // no display name
    [InlineData("accounts@example.com", "", false)]               // folder is required
    public void EmailInbox_NeedsAMailboxAddressAndAFolder(string mailbox, string folder, bool valid)
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]![0] = new JsonObject
        {
            ["id"] = "trigger", ["type"] = "email-inbox", ["title"] = "Email inbox", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
            ["config"] = new JsonObject { ["mailbox"] = mailbox, ["folder"] = folder, ["attachments"] = true },
        };

        var result = Validate(definition);

        Assert.Equal(valid, !result.Issues.Any(i => i.NodeId == "trigger" && i.Severity == GraphValidator.Error));
    }

    [Theory]
    [InlineData("connection", "X accounts")]        // the whole value must match its pattern, not only its end
    [InlineData("connection", "Accounts")]
    [InlineData("mailbox", "Name <accounts@example.com")]
    [InlineData("processedFolder", "../Secret")]
    [InlineData("processedFolder", "/Processed")]
    public void EmailInbox_RefusesValuesWhoseEndOnlyMatchesThePattern(string field, string value)
    {
        var config = new JsonObject { ["connection"] = "accounts", ["folder"] = "Inbox", ["attachments"] = true, ["processedFolder"] = "Processed" };
        config[field] = value;
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]![0] = new JsonObject
        {
            ["id"] = "trigger", ["type"] = "email-inbox", ["title"] = "Email inbox", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
            ["config"] = config,
        };

        Assert.Contains(Validate(definition).Issues, i => i.NodeId == "trigger" && i.Severity == GraphValidator.Error && i.Field == field);
    }

    [Theory]
    [InlineData("0 1 * * *", "Europe/Nicosia", true)]
    [InlineData("*/15 8-18 * * 1-5", "UTC", true)]
    [InlineData("0 1 * *", "UTC", false)]            // four fields
    [InlineData("0 1 * * * *", "UTC", false)]        // six fields
    [InlineData("0 1 * * *; rm -rf /", "UTC", false)] // no other characters
    [InlineData("", "UTC", false)]                   // required
    [InlineData("0 1 * * *", "Mars/Olympus", false)] // known time zones only
    public void ScheduledTrigger_NeedsFiveCronFieldsAndAKnownTimeZone(string cron, string tz, bool valid)
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]![0] = new JsonObject
        {
            ["id"] = "trigger", ["type"] = "scheduled-trigger", ["title"] = "Scheduled trigger", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
            ["config"] = new JsonObject { ["cron"] = cron, ["tz"] = tz },
        };

        var result = Validate(definition);

        Assert.Equal(valid, !result.Issues.Any(i => i.NodeId == "trigger" && i.Severity == GraphValidator.Error));
    }

    [Theory]
    [InlineData("0 1 * * *", "{\"reportType\":\"monthly\"}", true)]
    [InlineData("0 1 * * *", "", true)]
    [InlineData("0 1 * * *", "{\"schedule\":1}", false)] // reserved for the fire time
    [InlineData("0 1 * * *", "[1]", false)]
    [InlineData("0 1 * * *", "{ not json", false)]
    [InlineData("0 0 31 2 *", "", false)]                // never comes round
    [InlineData("0 25 * * *", "", false)]                // an hour that doesn't exist
    public void ScheduledTrigger_SwitchedOn_NeedsASchedulableCronAndJsonObjectData(string cron, string data, bool valid)
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]![0] = new JsonObject
        {
            ["id"] = "trigger", ["type"] = "scheduled-trigger", ["title"] = "Scheduled trigger", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
            ["config"] = new JsonObject { ["cron"] = cron, ["tz"] = "UTC", ["enabled"] = true, ["data"] = data },
        };

        var result = Validate(definition);

        Assert.Equal(valid, !result.Issues.Any(i => i.NodeId == "trigger" && i.Severity == GraphValidator.Error));
    }

    [Fact]
    public void ScheduledTrigger_SwitchedOff_KeepsTheOldRules()
    {
        // A step stored before ADR 0026 (no "enabled") is not checked further, so existing drafts still validate.
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]![0] = new JsonObject
        {
            ["id"] = "trigger", ["type"] = "scheduled-trigger", ["title"] = "Scheduled trigger", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
            ["config"] = new JsonObject { ["cron"] = "0 0 31 2 *", ["tz"] = "UTC" },
        };

        Assert.DoesNotContain(Validate(definition).Issues, i => i.NodeId == "trigger" && i.Severity == GraphValidator.Error);
    }

    [Theory]
    [InlineData("template-leads", "Invoice number", true)]
    [InlineData("workspace", "", true)]                // "ask" is optional
    [InlineData("credit-control", null, true)]
    [InlineData("everyone", "Invoice number", false)]  // known groups only
    [InlineData("", "Invoice number", true)]           // optional since 2026-12-06 (information only)
    public void ManualTrigger_TeamIsOptionalButKnown(string who, string? ask, bool valid)
    {
        var definition = InvoiceStandard(TemplateId);
        var config = new JsonObject { ["who"] = who };
        if (ask is not null) config["ask"] = ask;
        definition["nodes"]![0] = new JsonObject
        {
            ["id"] = "trigger", ["type"] = "manual-trigger", ["title"] = "Manual trigger", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 },
            ["config"] = config,
        };

        var result = Validate(definition);

        Assert.Equal(valid, !result.Issues.Any(i => i.NodeId == "trigger" && i.Severity == GraphValidator.Error));
    }

    private static JsonObject WithEmailStep(string label, string url)
    {
        var definition = InvoiceStandard(TemplateId);
        var step = definition["nodes"]!.AsArray().Single(n => (string?)n!["id"] == "pdf")!;
        step["type"] = "generate-email";
        step["config"] = JsonNode.Parse($$"""
            { "layout": "invoice", "subject": "Invoice", "preheader": "", "body": "Hello", "buttonLabel": "{{label}}", "buttonUrl": "{{url}}", "footer": "", "fileName": "x.html", "darkMode": true }
            """);
        return definition;
    }

    [Fact]
    public void EmailStep_NeedsNoTemplate_AndAnEmptyButtonIsFine()
    {
        var result = Validate(WithEmailStep("", ""), new Dictionary<Guid, TemplateRef>());

        Assert.True(result.Valid);
        Assert.Empty(Codes(result));
    }

    [Theory]
    [InlineData("Pay", "", "pdf:config.invalid")]
    [InlineData("", "https://pay.example.test", "pdf:config.invalid")]
    [InlineData("Pay", "javascript:alert(1)", "pdf:config.invalid")]
    [InlineData("Pay", "https://pay.example.test/{{invoice.number}}", null)] // a link built from data is checked when the run happens
    [InlineData("Pay", "mailto:billing@example.test", null)]
    public void EmailStep_ButtonNeedsBothParts_AndALiteralLinkMustBeHttpOrMailto(string label, string url, string? expected)
    {
        var result = Validate(WithEmailStep(label, url), new Dictionary<Guid, TemplateRef>());

        Assert.Equal(expected is null ? [] : [expected], Codes(result));
    }

    [Theory]
    [InlineData("sftp.example.com", "/in", true)]
    [InlineData("", "/in", false)]                                // host is required
    [InlineData("user:secret@sftp.example.com", "/in", false)]    // no credentials in the host
    [InlineData("sftp://sftp.example.com", "/in", false)]         // no URL
    [InlineData("sftp.example.com", "in", false)]                 // folder starts with /
    [InlineData("sftp.example.com", "", false)]                   // folder is required
    public void UploadSftp_NeedsAPlainHostAndAFolder(string host, string folder, bool valid)
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]!.AsArray().Add(JsonNode.Parse($$"""
            { "id": "sftp", "type": "upload-sftp", "title": "Upload to SFTP", "position": { "x": 780, "y": 260 }, "config": { "host": "{{host}}", "folder": "{{folder}}" } }
            """));
        var edges = definition["edges"]!.AsArray();
        edges.Single(e => (string?)e!["id"] == "e3")!["target"] = "sftp";
        edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "sftp", "sourcePort": "success", "target": "archive", "targetPort": "in" }"""));

        var result = Validate(definition);

        var errors = result.Issues.Where(i => i.Severity == GraphValidator.Error).Select(i => $"{i.NodeId}:{i.Code}").ToList();
        Assert.True(valid == (errors.Count == 0), string.Join("; ", errors));
    }

    [Theory]
    [InlineData("https://api.partner.com/documents", true)]
    [InlineData("https://api.partner.com:8443/v1/documents", true)]
    [InlineData("", false)]                                          // required for a simulated step (no connection)
    [InlineData("http://api.partner.com/documents", false)]          // https only
    [InlineData("https://user:secret@api.partner.com/documents", false)] // no credentials in the URL
    [InlineData("https://api.partner.com/documents?key=abc", false)] // no query string
    [InlineData("api.partner.com/documents", false)]                 // needs the scheme
    public void DeliverApi_NeedsAnHttpsAddress(string url, bool valid)
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]!.AsArray().Add(JsonNode.Parse($$"""
            { "id": "api", "type": "deliver-api", "title": "Deliver via API", "position": { "x": 780, "y": 260 }, "config": { "url": "{{url}}" } }
            """));
        var edges = definition["edges"]!.AsArray();
        edges.Single(e => (string?)e!["id"] == "e3")!["target"] = "api";
        edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "api", "sourcePort": "delivered", "target": "archive", "targetPort": "in" }"""));

        var result = Validate(definition);

        var errors = result.Issues.Where(i => i.Severity == GraphValidator.Error).Select(i => $"{i.NodeId}:{i.Code}").ToList();
        Assert.True(valid == (errors.Count == 0), string.Join("; ", errors));
    }

    [Theory]
    [InlineData("Microsoft Dynamics 365", "customer.id", "customer.profile", "continue", true)]
    [InlineData("Core banking", "customer.id", "customer.profile", "fail", true)]
    [InlineData("", "customer.id", "customer.profile", "continue", false)]            // connection is required
    [InlineData("Core banking", "", "customer.profile", "continue", false)]           // key field is required
    [InlineData("Core banking", "customer id", "customer.profile", "continue", false)] // a field path, not free text
    [InlineData("Core banking", "customer.id", "", "continue", false)]                // result field is required
    [InlineData("Core banking", "customer.id", "customer.profile", "ignore", false)]  // one of the listed choices
    public void LookupEnrich_NeedsAConnectionTwoFieldsAndAMissChoice(string conn, string key, string destination, string missing, bool valid)
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]!.AsArray().Add(JsonNode.Parse($$"""
            { "id": "lookup", "type": "lookup-enrich", "title": "Lookup / enrich data", "position": { "x": 780, "y": 260 }, "config": { "conn": "{{conn}}", "key": "{{key}}", "destination": "{{destination}}", "missing": "{{missing}}" } }
            """));
        var edges = definition["edges"]!.AsArray();
        edges.Single(e => (string?)e!["id"] == "e3")!["target"] = "lookup";
        edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "lookup", "sourcePort": "found", "target": "archive", "targetPort": "in" }"""));

        var result = Validate(definition);

        var errors = result.Issues.Where(i => i.Severity == GraphValidator.Error).Select(i => $"{i.NodeId}:{i.Code}").ToList();
        Assert.True(valid == (errors.Count == 0), string.Join("; ", errors));
    }

    // ADR 0032: the rules of each place the step can look up. Each row: the config's extra settings, then the field that must be reported (null: valid).
    [Theory]
    [InlineData("""{ "source": "none", "conn": "" }""", "conn")]
    [InlineData("""{ "source": "none", "conn": "Core banking" }""", null)]
    [InlineData("""{ "conn": "Core banking" }""", null)] // saved before ADR 0032: no source
    [InlineData("""{ "source": "database", "table": "dbo.Customers", "matchColumn": "CustomerId", "columns": "Name, Email" }""", "databaseConnection")]
    [InlineData("""{ "source": "database", "databaseConnection": "core-db", "table": "dbo.Cust omers", "matchColumn": "CustomerId", "columns": "Name" }""", "table")]
    [InlineData("""{ "source": "database", "databaseConnection": "core-db", "table": "", "matchColumn": "CustomerId", "columns": "Name" }""", "table")]
    [InlineData("""{ "source": "database", "databaseConnection": "core-db", "table": "dbo.Customers", "matchColumn": "Customer Id", "columns": "Name" }""", "matchColumn")]
    [InlineData("""{ "source": "database", "databaseConnection": "core-db", "table": "dbo.Customers", "matchColumn": "CustomerId", "columns": "" }""", "columns")]
    [InlineData("""{ "source": "database", "databaseConnection": "core-db", "table": "dbo.Customers", "matchColumn": "CustomerId", "columns": "Name, [x]" }""", "columns")]
    [InlineData("""{ "source": "database", "databaseConnection": "core-db", "table": "dbo.Customers", "matchColumn": "CustomerId", "columns": "Name, Email" }""", null)]
    // Review finding 4: a name SqlGuard refuses (such as Open or Lock) is reported at publish, not on every run.
    [InlineData("""{ "source": "database", "databaseConnection": "core-db", "table": "dbo.Customers", "matchColumn": "CustomerId", "columns": "Name, Open" }""", "columns")]
    [InlineData("""{ "source": "database", "databaseConnection": "core-db", "table": "dbo.Customers", "matchColumn": "Lock", "columns": "Name" }""", "matchColumn")]
    [InlineData("""{ "source": "database", "databaseConnection": "core-db", "table": "dbo.Commit", "matchColumn": "CustomerId", "columns": "Name" }""", "table")]
    [InlineData("""{ "source": "api", "path": "/customers/{{customer.id}}" }""", "apiConnection")]
    [InlineData("""{ "source": "api", "apiConnection": "crm-api", "path": "customers" }""", "path")]
    [InlineData("""{ "source": "api", "apiConnection": "crm-api", "path": "" }""", "path")]
    [InlineData("""{ "source": "api", "apiConnection": "crm-api", "path": "/customers/{{customer.id}}" }""", null)]
    public void LookupEnrich_ChecksTheSettingsOfItsSource(string settings, string? reportedField)
    {
        var config = JsonNode.Parse(settings)!.AsObject();
        config["key"] = "customer.id";
        config["destination"] = "customer.profile";
        config["missing"] = "continue";
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "lookup", ["type"] = "lookup-enrich", ["title"] = "Lookup / enrich data",
            ["position"] = new JsonObject { ["x"] = 780, ["y"] = 260 }, ["config"] = config,
        });
        var edges = definition["edges"]!.AsArray();
        edges.Single(e => (string?)e!["id"] == "e3")!["target"] = "lookup";
        edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "lookup", "sourcePort": "found", "target": "archive", "targetPort": "in" }"""));

        var errors = Validate(definition).Issues.Where(i => i.Severity == GraphValidator.Error).ToList();

        if (reportedField is null)
        {
            Assert.True(errors.Count == 0, string.Join("; ", errors.Select(e => $"{e.NodeId}:{e.Field}:{e.Message}")));
        }
        else
        {
            Assert.Contains(errors, e => e.NodeId == "lookup" && e.Field == reportedField);
        }
    }

    [Theory]
    [InlineData("invoice.number", "current-batch", "30d", "unique", true)]
    [InlineData("invoice.number", "across-runs", "90d", "duplicate", true)]
    [InlineData("", "current-batch", "30d", "unique", false)]               // business key is required
    [InlineData("invoice number", "current-batch", "30d", "unique", false)] // a field path, not free text
    [InlineData("invoice.number", "forever", "30d", "unique", false)]       // one of the listed scopes
    [InlineData("invoice.number", "across-runs", "1y", "unique", false)]    // one of the listed retentions
    [InlineData("invoice.number", "current-batch", "30d", "maybe", false)]  // one of the listed outcomes
    public void Deduplicate_NeedsAKeyFieldAndListedChoices(string key, string scope, string retention, string preview, bool valid)
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]!.AsArray().Add(JsonNode.Parse($$"""
            { "id": "dedup", "type": "deduplicate", "title": "Deduplicate", "position": { "x": 780, "y": 260 }, "config": { "key": "{{key}}", "scope": "{{scope}}", "retention": "{{retention}}", "preview": "{{preview}}" } }
            """));
        var edges = definition["edges"]!.AsArray();
        edges.Single(e => (string?)e!["id"] == "e3")!["target"] = "dedup";
        edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "dedup", "sourcePort": "unique", "target": "archive", "targetPort": "in" }"""));

        var result = Validate(definition);

        var errors = result.Issues.Where(i => i.Severity == GraphValidator.Error).Select(i => $"{i.NodeId}:{i.Code}").ToList();
        Assert.True(valid == (errors.Count == 0), string.Join("; ", errors));
    }

    /// <summary>trigger → validate → pdf → dedup → archive with the given Deduplicate settings, optionally inside a For each loop over lines (ADR 0033).</summary>
    private static List<WorkflowIssueDto> DedupIssues(string settings, bool inLoop = false)
    {
        var definition = InvoiceStandard(TemplateId);
        var nodes = definition["nodes"]!.AsArray();
        var edges = definition["edges"]!.AsArray();
        nodes.Add(new JsonObject
        {
            ["id"] = "dedup", ["type"] = "deduplicate", ["title"] = "Deduplicate",
            ["position"] = new JsonObject { ["x"] = 780, ["y"] = 260 }, ["config"] = JsonNode.Parse(settings),
        });
        edges.Single(e => (string?)e!["id"] == "e3")!["target"] = "dedup";
        edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "dedup", "sourcePort": "unique", "target": "archive", "targetPort": "in" }"""));
        if (inLoop)
        {
            nodes.Add(JsonNode.Parse("""{ "id": "loop", "type": "for-each", "title": "For each line", "position": { "x": 130, "y": 200 }, "config": { "field": "lines", "mode": "each", "item": "item" } }"""));
            edges.Single(e => (string?)e!["id"] == "e1")!["target"] = "loop";
            edges.Add(JsonNode.Parse("""{ "id": "e9", "source": "loop", "sourcePort": "each", "target": "validate", "targetPort": "in" }"""));
        }

        return Validate(definition).Issues.Where(i => i.NodeId == "dedup").ToList();
    }

    [Theory]
    [InlineData("""{ "mode": "real", "key": "invoice.number", "scope": "across-runs", "retention": "30d" }""", null)]       // real: no preview needed
    [InlineData("""{ "mode": "simulated", "key": "invoice.number", "scope": "across-runs", "retention": "30d" }""", "preview")] // simulated: preview decides
    [InlineData("""{ "key": "invoice.number", "scope": "across-runs", "retention": "30d", "preview": "unique" }""", null)]  // saved before ADR 0033
    [InlineData("""{ "key": "invoice.number", "scope": "across-runs", "retention": "30d" }""", "preview")]
    [InlineData("""{ "mode": "sometimes", "key": "invoice.number", "scope": "across-runs", "retention": "30d", "preview": "unique" }""", "mode")]
    public void Deduplicate_NeedsAPreviewOnlyWhileSimulated(string settings, string? reportedField)
    {
        var errors = DedupIssues(settings).Where(i => i.Severity == GraphValidator.Error).ToList();

        if (reportedField is null)
        {
            Assert.True(errors.Count == 0, string.Join("; ", errors.Select(e => $"{e.Field}:{e.Message}")));
        }
        else
        {
            Assert.Contains(errors, e => e.Field == reportedField);
        }
    }

    [Theory]
    [InlineData("real", "current-batch", false, true)]
    [InlineData("real", "current-batch", true, false)]
    [InlineData("real", "across-runs", false, false)]
    [InlineData("simulated", "current-batch", false, false)]
    public void Deduplicate_WarnsWhenARealCurrentBatchCheckIsOutsideAForEachLoop(string mode, string scope, bool inLoop, bool warned)
    {
        var issues = DedupIssues($$"""{ "mode": "{{mode}}", "key": "invoice.number", "scope": "{{scope}}", "retention": "30d", "preview": "unique" }""", inLoop);

        Assert.Equal(warned, issues.Any(i => i.Code == "dedup.batch_outside_loop" && i.Severity == GraphValidator.Warning && i.Field == "scope"));
        Assert.DoesNotContain(issues, i => i.Severity == GraphValidator.Error);
    }

    /// <summary>trigger → validate → fork; Branch A → pdf → archive; Branch B → pdf2 → archive2 (or, when <paramref name="shareArchive"/>, → pdf2 → the same archive).</summary>
    private static JsonObject WithFork(bool shareArchive = false)
    {
        var definition = InvoiceStandard(TemplateId);
        var nodes = definition["nodes"]!.AsArray();
        var edges = definition["edges"]!.AsArray();
        nodes.Add(JsonNode.Parse("""{ "id": "fork", "type": "parallel-branches", "title": "Parallel branches", "position": { "x": 400, "y": 80 }, "config": { "name": "Independent tasks" } }"""));
        var pdf2 = nodes.Single(n => (string?)n!["id"] == "pdf")!.DeepClone();
        pdf2["id"] = "pdf2";
        nodes.Add(pdf2);
        edges.Single(e => (string?)e!["id"] == "e2")!["target"] = "fork";
        edges.Add(JsonNode.Parse("""{ "id": "f1", "source": "fork", "sourcePort": "branch-a", "target": "pdf", "targetPort": "in" }"""));
        edges.Add(JsonNode.Parse("""{ "id": "f2", "source": "fork", "sourcePort": "branch-b", "target": "pdf2", "targetPort": "in" }"""));
        if (shareArchive)
        {
            edges.Add(JsonNode.Parse("""{ "id": "f3", "source": "pdf2", "sourcePort": "success", "target": "archive", "targetPort": "in" }"""));
        }
        else
        {
            var archive2 = nodes.Single(n => (string?)n!["id"] == "archive")!.DeepClone();
            archive2["id"] = "archive2";
            nodes.Add(archive2);
            edges.Add(JsonNode.Parse("""{ "id": "f3", "source": "pdf2", "sourcePort": "success", "target": "archive2", "targetPort": "in" }"""));
        }

        return definition;
    }

    [Fact]
    public void ParallelBranches_WithTwoSeparatePaths_IsValid()
    {
        var result = Validate(WithFork());

        Assert.Empty(Codes(result));
    }

    [Fact]
    public void ParallelBranches_BothPathsRejoining_IsAnError()
    {
        var result = Validate(WithFork(shareArchive: true));

        Assert.Contains("archive:parallel.shared_step", Codes(result));
        Assert.False(result.Valid);
    }

    [Fact]
    public void ParallelBranches_NeedsBothBranchesConnected()
    {
        var definition = WithFork();
        var edges = definition["edges"]!.AsArray();
        edges.Remove(edges.Single(e => (string?)e!["id"] == "f2"));

        var result = Validate(definition);

        Assert.Contains("fork:port.unconnected", Codes(result));
    }

    [Fact]
    public void ParallelBranches_ASecondForkIsAnError()
    {
        var definition = WithFork();
        definition["nodes"]!.AsArray().Add(JsonNode.Parse("""{ "id": "fork2", "type": "parallel-branches", "title": "More branches", "position": { "x": 400, "y": 200 }, "config": { "name": "Again" } }"""));

        var result = Validate(definition);

        Assert.Contains("fork2:parallel.multiple", Codes(result));
    }

    /// <summary>trigger → validate → fork; Branch A → pdf → join:Branch A; Branch B → pdf2 → join:Branch B; join → archive.</summary>
    private static JsonObject WithJoin()
    {
        var definition = WithFork();
        var nodes = definition["nodes"]!.AsArray();
        var edges = definition["edges"]!.AsArray();
        nodes.Remove(nodes.Single(n => (string?)n!["id"] == "archive2"));
        nodes.Add(JsonNode.Parse("""{ "id": "join", "type": "wait-branches", "title": "Wait for branches", "position": { "x": 900, "y": 80 }, "config": { "name": "Both paths done" } }"""));
        edges.Remove(edges.Single(e => (string?)e!["id"] == "e3"));
        edges.Remove(edges.Single(e => (string?)e!["id"] == "f3"));
        edges.Add(JsonNode.Parse("""{ "id": "j1", "source": "pdf", "sourcePort": "success", "target": "join", "targetPort": "branch-a" }"""));
        edges.Add(JsonNode.Parse("""{ "id": "j2", "source": "pdf2", "sourcePort": "success", "target": "join", "targetPort": "branch-b" }"""));
        edges.Add(JsonNode.Parse("""{ "id": "j3", "source": "join", "sourcePort": "out", "target": "archive", "targetPort": "in" }"""));
        return definition;
    }

    [Fact]
    public void WaitForBranches_JoiningBothPaths_IsValid()
    {
        var result = Validate(WithJoin());

        Assert.Empty(Codes(result));
    }

    [Fact]
    public void WaitForBranches_PathsOnTheWrongInputs_IsAnError()
    {
        var definition = WithJoin();
        var edges = definition["edges"]!.AsArray();
        edges.Single(e => (string?)e!["id"] == "j1")!["targetPort"] = "branch-b";
        edges.Single(e => (string?)e!["id"] == "j2")!["targetPort"] = "branch-a";

        var result = Validate(definition);

        Assert.Contains("join:join.wrong_input", Codes(result));
    }

    [Fact]
    public void WaitForBranches_NeedsBothInputsConnected()
    {
        var definition = WithJoin();
        var edges = definition["edges"]!.AsArray();
        edges.Remove(edges.Single(e => (string?)e!["id"] == "j2"));

        var result = Validate(definition);

        Assert.Contains("join:join.input_unconnected", Codes(result));
    }

    /// <summary><see cref="WithJoin"/> with the join set to <paramref name="data"/> and a Map fields step at the start of each path writing <paramref name="toA"/> / <paramref name="toB"/>.</summary>
    private static JsonObject WithMergingJoin(string data, string toA, string toB)
    {
        var definition = WithJoin();
        var nodes = definition["nodes"]!.AsArray();
        var edges = definition["edges"]!.AsArray();
        nodes.Single(n => (string?)n!["id"] == "join")!["config"]!["data"] = data;
        foreach (var (id, port, next, to) in new[] { ("mapA", "f1", "pdf", toA), ("mapB", "f2", "pdf2", toB) })
        {
            nodes.Add(JsonNode.Parse($$"""{ "id": "{{id}}", "type": "map-fields", "title": "Map {{id}}", "position": { "x": 450, "y": 300 }, "config": { "rows": [ { "from": "invoice.number", "to": "{{to}}", "transform": "as-is" } ] } }"""));
            edges.Single(e => (string?)e!["id"] == port)!["target"] = id;
            edges.Add(JsonNode.Parse($$"""{ "id": "{{id}}-out", "source": "{{id}}", "sourcePort": "success", "target": "{{next}}", "targetPort": "in" }"""));
        }

        return definition;
    }

    [Fact]
    public void WaitForBranches_MergingPathsThatWriteDifferentFields_WarnsOnlyAboutTwoDocuments()
    {
        var result = Validate(WithMergingJoin("merge", "account.number", "rates.base"));

        Assert.True(result.Valid);
        var warnings = Codes(result, GraphValidator.Warning);
        Assert.Contains("join:join.two_documents", warnings);
        Assert.DoesNotContain("join:join.same_result", warnings);
    }

    [Theory]
    [InlineData("account", "account")]
    [InlineData("customer.name", "customer")] // one path inside the other
    public void WaitForBranches_MergingPathsThatWriteTheSameField_Warns(string toA, string toB)
    {
        var result = Validate(WithMergingJoin("merge", toA, toB));

        Assert.True(result.Valid); // a warning: both paths may write the same value
        var issue = Assert.Single(result.Issues, i => i.Code == "join.same_result");
        Assert.Equal("warning", issue.Severity);
        Assert.Contains($"'{toB}'", issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WaitForBranches_KeepingBranchBsData_DoesNotWarn()
    {
        var result = Validate(WithMergingJoin("branch-b", "account", "account"));

        Assert.Empty(Codes(result));
        Assert.DoesNotContain(result.Issues, i => i.Code.StartsWith("join.", StringComparison.Ordinal));
    }

    [Fact]
    public void WaitForBranches_UnknownDataSetting_IsAnError()
    {
        var result = Validate(WithMergingJoin("both", "a", "b"));

        Assert.False(result.Valid);
        Assert.Contains(result.Issues, i => i.NodeId == "join" && i.Severity == "error");
    }

    [Fact]
    public void WaitForBranches_WithoutAParallelBranchesStep_IsAnError()
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]!.AsArray().Add(JsonNode.Parse("""{ "id": "join", "type": "wait-branches", "title": "Wait for branches", "position": { "x": 600, "y": 300 }, "config": {} }"""));

        var result = Validate(definition);

        Assert.Contains("join:join.no_fork", Codes(result));
    }

    [Theory]
    [InlineData("signature.completed", "document.id", "7d", "received", true)]
    [InlineData("payment-received_v2", "invoice.number", "1h", "timeout", true)]
    [InlineData("", "document.id", "7d", "received", false)]                    // event name is required
    [InlineData("signature completed", "document.id", "7d", "received", false)] // no spaces in the name
    [InlineData("signature.completed", "", "7d", "received", false)]            // correlation key is required
    [InlineData("signature.completed", "document id", "7d", "received", false)] // a field path, not free text
    [InlineData("signature.completed", "document.id", "2d", "received", false)] // one of the listed waits
    [InlineData("signature.completed", "document.id", "7d", "maybe", false)]    // one of the listed outcomes
    public void WaitEvent_NeedsANameAKeyFieldAndListedChoices(string name, string correlation, string timeout, string preview, bool valid)
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]!.AsArray().Add(JsonNode.Parse($$"""
            { "id": "wait", "type": "wait-event", "title": "Wait for event", "position": { "x": 780, "y": 260 }, "config": { "event": "{{name}}", "correlation": "{{correlation}}", "timeout": "{{timeout}}", "preview": "{{preview}}" } }
            """));
        var edges = definition["edges"]!.AsArray();
        edges.Single(e => (string?)e!["id"] == "e3")!["target"] = "wait";
        edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "wait", "sourcePort": "received", "target": "archive", "targetPort": "in" }"""));

        var result = Validate(definition);

        var errors = result.Issues.Where(i => i.Severity == GraphValidator.Error).Select(i => $"{i.NodeId}:{i.Code}").ToList();
        Assert.True(valid == (errors.Count == 0), string.Join("; ", errors));
    }

    [Theory]
    [InlineData("real", null, "event", true)]           // for real: no preview needed
    [InlineData("real", null, "signature", true)]
    [InlineData("real", null, "", true)]                // result name optional (default event)
    [InlineData("real", null, "sig nature", false)]     // a field name, not free text
    [InlineData("simulated", null, "event", false)]     // simulated still chooses its preview path
    [InlineData(null, null, "event", false)]            // a step saved before ADR 0036 is simulated
    [InlineData(null, "received", null, true)]
    public void WaitEvent_ForReal_NeedsNoPreview(string? mode, string? preview, string? resultName, bool valid)
    {
        var definition = InvoiceStandard(TemplateId);
        var config = new JsonObject { ["event"] = "signature.completed", ["correlation"] = "invoice.number", ["timeout"] = "7d" };
        if (mode is not null) config["mode"] = mode;
        if (preview is not null) config["preview"] = preview;
        if (resultName is not null) config["resultName"] = resultName;
        definition["nodes"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "wait", ["type"] = "wait-event", ["title"] = "Wait for event", ["position"] = new JsonObject { ["x"] = 780, ["y"] = 260 }, ["config"] = config,
        });
        var edges = definition["edges"]!.AsArray();
        edges.Single(e => (string?)e!["id"] == "e3")!["target"] = "wait";
        edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "wait", "sourcePort": "received", "target": "archive", "targetPort": "in" }"""));

        var result = Validate(definition);

        var errors = result.Issues.Where(i => i.Severity == GraphValidator.Error).Select(i => $"{i.NodeId}:{i.Code}:{i.Field}").ToList();
        Assert.True(valid == (errors.Count == 0), string.Join("; ", errors));
    }

    [Fact]
    public void WaitEvent_ForReal_HasAFailedOutput_ThatWarnsWhenUnconnected()
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]!.AsArray().Add(JsonNode.Parse("""
            { "id": "wait", "type": "wait-event", "title": "Wait for event", "position": { "x": 780, "y": 260 }, "config": { "mode": "real", "event": "signature.completed", "correlation": "invoice.number", "timeout": "7d" } }
            """));
        var edges = definition["edges"]!.AsArray();
        edges.Single(e => (string?)e!["id"] == "e3")!["target"] = "wait";
        edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "wait", "sourcePort": "received", "target": "archive", "targetPort": "in" }"""));

        var result = Validate(definition);

        var failed = Assert.Single(result.Issues, i => i.NodeId == "wait" && i.Port == "failed");
        Assert.Equal(GraphValidator.Warning, failed.Severity);
        Assert.Contains("Rejected", failed.Message);
        var timeout = Assert.Single(result.Issues, i => i.NodeId == "wait" && i.Port == "timeout");
        Assert.Contains("Rejected", timeout.Message);
    }

    [Theory]
    [InlineData("Qualified e-signature", "agreement.pdf", "customer@example.com", "sequential", "7d", true)]
    [InlineData("Qualified e-signature", "terms v2.pdf", "a@example.com, b@example.com", "any", "30d", true)]
    [InlineData("", "agreement.pdf", "customer@example.com", "sequential", "7d", false)]          // provider is required
    [InlineData("Qualified e-signature", "", "customer@example.com", "sequential", "7d", false)]  // document is required
    [InlineData("Qualified e-signature", "../agreement.pdf", "customer@example.com", "sequential", "7d", false)] // a name, not a path
    [InlineData("Qualified e-signature", "agreement.pdf", "", "sequential", "7d", false)]         // at least one signer
    [InlineData("Qualified e-signature", "agreement.pdf", "not-an-address", "sequential", "7d", false)]
    [InlineData("Qualified e-signature", "agreement.pdf", "Customer <c@example.com>", "sequential", "7d", false)] // no display names
    [InlineData("Qualified e-signature", "agreement.pdf", "customer@example.com", "random", "7d", false)]  // one of the listed orders
    [InlineData("Qualified e-signature", "agreement.pdf", "customer@example.com", "sequential", "1y", false)] // one of the listed expiries
    public void RequestSignature_NeedsAProviderADocumentAndSigners(string conn, string document, string signers, string order, string expires, bool valid)
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "sign", ["type"] = "request-signature", ["title"] = "Request e-signature", ["position"] = new JsonObject { ["x"] = 780, ["y"] = 260 },
            ["config"] = new JsonObject { ["conn"] = conn, ["document"] = document, ["signers"] = signers, ["order"] = order, ["expires"] = expires },
        });
        var edges = definition["edges"]!.AsArray();
        edges.Single(e => (string?)e!["id"] == "e3")!["target"] = "sign";
        edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "sign", "sourcePort": "submitted", "target": "archive", "targetPort": "in" }"""));

        var result = Validate(definition);

        var errors = result.Issues.Where(i => i.Severity == GraphValidator.Error).Select(i => $"{i.NodeId}:{i.Code}").ToList();
        Assert.True(valid == (errors.Count == 0), string.Join("; ", errors));
    }

    [Theory]
    [InlineData("Agreement pack", "agreement.pdf\nterms.pdf", "zip", "agreement-pack.zip", true)]
    [InlineData("Agreement pack", "agreement.pdf\r\nterms.pdf", "pdf", "pack.pdf", true)]
    [InlineData("", "agreement.pdf", "zip", "pack.zip", false)]                  // pack name is required
    [InlineData("Agreement pack", "", "zip", "pack.zip", false)]                 // at least one file
    [InlineData("Agreement pack", "docs/agreement.pdf", "zip", "pack.zip", false)] // plain file names, no folders
    [InlineData("Agreement pack", "agreement.pdf", "zip", "pack.pdf", false)]    // the name's extension matches the format
    [InlineData("Agreement pack", "agreement.pdf", "pdf", "pack.zip", false)]
    [InlineData("Agreement pack", "agreement.pdf", "docx", "pack.docx", false)]  // one of the listed formats
    public void AssemblePack_NeedsANameFilesAndAMatchingOutputName(string name, string files, string format, string filename, bool valid)
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "pack", ["type"] = "assemble-pack", ["title"] = "Assemble document pack", ["position"] = new JsonObject { ["x"] = 780, ["y"] = 260 },
            ["config"] = new JsonObject { ["name"] = name, ["files"] = files, ["format"] = format, ["filename"] = filename },
        });
        var edges = definition["edges"]!.AsArray();
        edges.Single(e => (string?)e!["id"] == "e3")!["target"] = "pack";
        edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "pack", "sourcePort": "success", "target": "archive", "targetPort": "in" }"""));

        var result = Validate(definition);

        var errors = result.Issues.Where(i => i.Severity == GraphValidator.Error).Select(i => $"{i.NodeId}:{i.Code}").ToList();
        Assert.True(valid == (errors.Count == 0), string.Join("; ", errors));
    }

    [Theory]
    [InlineData("real", "", "zip", "{{invoice.number}}-pack.zip", true)]        // for real: no example files needed, fields allowed in the name
    [InlineData("real", "", "pdf", "{{invoice.number}}-pack.pdf", true)]
    [InlineData("real", "", "zip", "{{invoice.number}}-pack.pdf", false)]      // the extension still matches the format
    [InlineData("real", "", "zip", "{{invoice.number}}", false)]
    [InlineData("simulated", "", "zip", "pack.zip", false)]                     // simulated still lists its example files
    [InlineData(null, "", "zip", "pack.zip", false)]                            // a step saved before ADR 0035 is simulated
    public void AssemblePack_ForReal_NeedsNoExampleFiles(string? mode, string files, string format, string filename, bool valid)
    {
        var definition = InvoiceStandard(TemplateId);
        var config = new JsonObject { ["name"] = "Agreement pack", ["files"] = files, ["format"] = format, ["filename"] = filename, ["received"] = true };
        if (mode is not null) config["mode"] = mode;
        definition["nodes"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "pack", ["type"] = "assemble-pack", ["title"] = "Assemble document pack", ["position"] = new JsonObject { ["x"] = 780, ["y"] = 260 },
            ["config"] = config,
        });
        var edges = definition["edges"]!.AsArray();
        edges.Single(e => (string?)e!["id"] == "e3")!["target"] = "pack";
        edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "pack", "sourcePort": "success", "target": "archive", "targetPort": "in" }"""));

        var result = Validate(definition);

        var errors = result.Issues.Where(i => i.Severity == GraphValidator.Error).Select(i => $"{i.NodeId}:{i.Code}:{i.Field}").ToList();
        Assert.True(valid == (errors.Count == 0), string.Join("; ", errors));
    }

    [Fact]
    public void AssemblePack_ListsAtMostTwentyFiles()
    {
        var definition = InvoiceStandard(TemplateId);
        definition["nodes"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "pack", ["type"] = "assemble-pack", ["title"] = "Assemble document pack", ["position"] = new JsonObject { ["x"] = 780, ["y"] = 260 },
            ["config"] = new JsonObject { ["name"] = "Big pack", ["files"] = string.Join('\n', Enumerable.Range(1, 21).Select(i => $"doc{i}.pdf")), ["format"] = "zip", ["filename"] = "big.zip" },
        });
        var edges = definition["edges"]!.AsArray();
        edges.Single(e => (string?)e!["id"] == "e3")!["target"] = "pack";
        edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "pack", "sourcePort": "success", "target": "archive", "targetPort": "in" }"""));

        var result = Validate(definition);

        Assert.Contains("pack:config.invalid", Codes(result));
    }

    [Fact]
    public void Catalog_DefaultsSatisfyTheirOwnSchemas_ExceptRequiredUserInput()
    {
        foreach (var type in NodeCatalog.All)
        {
            var errors = ConfigSchemaValidator.Validate(type.ConfigSchema, type.Defaults);
            // These need user input: generate-pdf and generate-docx a template, merge-data its two key fields, print-queue the key of a configured queue. (Folder input needs its paths typed; that is checked by the graph rules.)
            // Everything else is valid out of the box.
            var expected = type.Type switch
            {
                NodeCatalog.GeneratePdf or NodeCatalog.GenerateDocx => ["templateId"],
                // SFTP folder (ADR 0044) and Upload to SFTP (ADR 0040): a connection OR a simulated host, which the graph rules ask for (UploadSftpNodeTests), not the schema.
                NodeCatalog.MergeData => ["key", "lookupKey"],
                NodeCatalog.IfElse => ["conditions[0].field"],
                NodeCatalog.SwitchRoute => ["field"],
                NodeCatalog.ForEach => ["field"],
                NodeCatalog.PrintQueue => ["queue"],
                NodeCatalog.FolderOutput or NodeCatalog.AppendExcel => ["location"], // the key of a configured folder location (ADR 0059, ADR 0065)
                NodeCatalog.RunCommand => ["command"],
                NodeCatalog.CreateFormLink => ["workflow"], // the key of the workflow with the customer form (ADR 0071)
                NodeCatalog.QueryDatabase or NodeCatalog.WriteDatabase or NodeCatalog.CallProcedure or NodeCatalog.FetchApi or NodeCatalog.SendSms => ["connection"],
                NodeCatalog.CallSoap => ["connection", "effect"], // the author must say whether the operation changes data (ADR 0082)
                NodeCatalog.PrintDocument => ["connection"], // the printer (ADR 0084)
                NodeCatalog.SealPdf => ["seal"], // the key of a seal configured in the Worker (ADR 0085)
                NodeCatalog.SharePointFolder => ["connection", "site"], // no simulated mode; the site is one the administrator listed (ADR 0097)
                NodeCatalog.AzureBlobFolder => ["connection", "container"], // no simulated mode; the container is one the administrator listed (ADR 0098)
                NodeCatalog.S3Folder => ["connection", "bucket"], // no simulated mode; the bucket is one the administrator listed (ADR 0099)
                NodeCatalog.SharePointList => ["connection", "site", "list"], // likewise (ADR 0097)
                NodeCatalog.GetAzureBlobFile => ["connection", "container", "path"], // likewise (ADR 0098)
                NodeCatalog.GetS3File => ["connection", "bucket", "path"], // likewise (ADR 0099)
                NodeCatalog.GetSharePointFile => ["connection", "site", "path"], // likewise, and which file (ADR 0097)
                NodeCatalog.FtpsFolder or NodeCatalog.UploadFtps => ["connection"], // FTPS folder (ADR 0064) and Upload to FTPS (ADR 0080): no simulated mode, an FTPS connection is required
                NodeCatalog.AiExtract or NodeCatalog.AiClassify or NodeCatalog.AiDraft or NodeCatalog.AiPrompt or NodeCatalog.AiCheck => ["connection", "model"], // the bank's model server and the model it runs (ADR 0027)
                // Deliver via API (ADR 0041): a connection OR a simulated address, which the graph rules ask for (DeliverApiNodeTests), not the schema.
                _ => Array.Empty<string>(),
            };
            Assert.Equal(expected, errors.Select(e => e.Field).ToArray());
        }
    }
}
