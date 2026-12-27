using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Verso.Application.Connections;
using Verso.Application.Executions;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>The Call SOAP service node (ADR 0082): catalog entry, design-time checks, the envelope, and what is kept of an answer or fault.</summary>
public sealed class CallSoapNodeTests
{
    private const string Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    private static JsonElement Element(JsonNode node) => JsonSerializer.Deserialize<JsonElement>(node.ToJsonString());

    private static JsonObject Config(string field = "effect", string value = "reads")
    {
        var config = new JsonObject
        {
            ["connection"] = "core", ["path"] = "/Customers.svc", ["effect"] = "reads", ["resultName"] = "soap",
            ["body"] = "<GetCustomer xmlns=\"urn:c\"><id>{{customer.id}}</id></GetCustomer>",
        };
        config[field] = value;
        return config;
    }

    private static WorkflowValidationDto Validate(JsonObject config, params (string Id, string Type, JsonObject Config)[] before)
    {
        var nodes = new JsonArray(Node("t", "api-trigger", new JsonObject { ["path"] = "/hooks/x", ["auth"] = "hmac-sha256" }));
        var edges = new JsonArray();
        var last = ("t", "out");
        foreach (var (id, type, c) in before)
        {
            nodes.Add(Node(id, type, c));
            edges.Add(Edge(last, id));
            last = (id, "success");
        }

        nodes.Add(Node("s", "call-soap", config));
        edges.Add(Edge(last, "s"));
        var (parsed, errors) = WorkflowDefinitionParser.Parse(Element(new JsonObject { ["nodes"] = nodes, ["edges"] = edges }));
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>());

        static JsonObject Node(string id, string type, JsonObject c) =>
            new() { ["id"] = id, ["type"] = type, ["title"] = id, ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = c };
        static JsonObject Edge((string Id, string Port) from, string to) =>
            new() { ["id"] = "e" + to, ["source"] = from.Id, ["sourcePort"] = from.Port, ["target"] = to, ["targetPort"] = "in" };
    }

    private static SoapEnvelope Read(string body, string ns = SoapEnvelope.Namespace11) =>
        SoapEnvelope.Read(Encoding.UTF8.GetBytes($"<s:Envelope xmlns:s=\"{ns}\" xmlns:xsi=\"{Xsi}\"><s:Header/><s:Body>{body}</s:Body></s:Envelope>"))!;

    [Fact]
    public void Catalog_has_the_step_with_its_three_outputs()
    {
        var type = Assert.Single(NodeCatalog.All, t => t.Type == "call-soap");
        Assert.Equal(["done", "fault", "failed"], NodeCatalog.OutputsOf(type, type.Defaults).Select(p => p.Id));
        Assert.Equal(["connection", "effect"], ConfigSchemaValidator.Validate(type.ConfigSchema, type.Defaults).Select(e => e.Field));
        Assert.Empty(CallSoapStep.Check(type.Defaults));
    }

    [Fact]
    public void Only_an_explicit_reads_is_repeated_and_run_in_a_test()
    {
        Assert.False(NodeCatalog.ChangesOutsideWorld("call-soap", Element(Config())));
        Assert.True(NodeCatalog.ChangesOutsideWorld("call-soap", Element(Config("effect", "changes"))));
        Assert.True(NodeCatalog.ChangesOutsideWorld("call-soap", Element(Config("effect", ""))));
        Assert.False(TestRunStep.Simulates(true, "call-soap", Element(Config())));
        Assert.True(TestRunStep.Simulates(true, "call-soap", Element(Config("effect", "changes"))));
        Assert.Equal("done", TestRunStep.Port("call-soap", Element(Config("effect", "changes"))));
    }

    [Theory]
    [InlineData("body", "<a>", "xml.template_invalid")]
    [InlineData("body", "<a/><b/>", "xml.template_invalid")]
    [InlineData("body", "<!DOCTYPE a><a/>", "xml.dtd_not_allowed")]
    [InlineData("body", "<a>{{verso.other}}</a>", "xml.reserved_unknown")]
    [InlineData("body", "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"/>", "soap.envelope_in_body")]
    [InlineData("header", "<w:Security xmlns:w=\"http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd\"/>", "soap.security_in_template")]
    [InlineData("header", "<x/></soap:Header><soap:Body/><soap:Header>", "xml.template_invalid")]
    [InlineData("action", "urn:a\" evil", "config.invalid")]
    [InlineData("action", "urn:{{customer.id}}", "config.invalid")]
    [InlineData("path", "/a/../b", "config.invalid")]
    [InlineData("values", "name GetCustomer", "config.invalid")]
    [InlineData("values", "a = X.y[].z", "config.invalid")]
    [InlineData("values", "a = X.y\na = X.z", "config.invalid")]
    [InlineData("resultName", "iteration", "config.invalid")]
    [InlineData("version", "2.0", null)]
    [InlineData("effect", "", null)]
    public void Mistakes_are_errors_on_their_setting(string field, string value, string? code)
    {
        var issue = Assert.Single(Validate(Config(field, value)).Issues, i => i.NodeId == "s" && i.Severity == GraphValidator.Error && i.Field is not null);
        Assert.Equal(field, issue.Field);
        if (code is not null)
        {
            Assert.Equal(code, issue.Code);
        }
    }

    [Theory]
    [InlineData("body", "<a>{{verso.document.content}}{{verso.requestId}}</a>")]
    [InlineData("header", "<a xmlns=\"urn:h\">{{verso.requestId}}</a><b xmlns=\"urn:h\"/>")]
    [InlineData("action", "http://example.com/ICustomers/GetCustomer")]
    [InlineData("values", "name = R.customer.full-name\nids = R.customer.@id[]\n")]
    public void Valid_settings_have_no_error(string field, string value) =>
        Assert.DoesNotContain(Validate(Config(field, value)).Issues, i => i.NodeId == "s" && i.Severity == GraphValidator.Error && i.Field is not null);

    [Theory]
    [InlineData("<a>{{verso.document.content}}<p>{{protection.password}}</p></a>", GraphValidator.Error, "protect.password_with_document")]
    [InlineData("<a><p>{{protection.password}}</p></a>", GraphValidator.Warning, "protect.password_used_elsewhere")]
    public void A_pdf_password_in_the_request_is_reported(string body, string severity, string code)
    {
        var protect = new JsonObject { ["passwordSource"] = "generated", ["resultName"] = "protection" };
        var issue = Assert.Single(Validate(Config("body", body), ("p", "protect-pdf", protect)).Issues, i => i.NodeId == "s" && i.Code.StartsWith("protect.", StringComparison.Ordinal));
        Assert.Equal((severity, code), (issue.Severity, issue.Code));
    }

    [Theory]
    [InlineData("1.1", SoapEnvelope.Namespace11)]
    [InlineData("1.2", SoapEnvelope.Namespace12)]
    public void The_envelope_holds_the_filled_header_and_body_and_a_value_stays_text(string version, string ns)
    {
        var config = Config("body", "<t:Get xmlns:t=\"urn:c\" kind=\"{{k}}\"><t:id>{{k}}</t:id></t:Get>");
        config["version"] = version;
        config["header"] = "<Tenant xmlns=\"urn:h\">{{k}}</Tenant><Trace xmlns=\"urn:h\"/>";
        var data = Element(new JsonObject { ["k"] = "</t:id><evil/>\" & ü" });
        var reserved = new Dictionary<string, string>();
        var header = CallSoapStep.ParseHeader(Element(config)).Template!.Render(data, reserved, indent: false, fragment: true, CancellationToken.None);
        var body = CallSoapStep.ParseBody(Element(config)).Template!.Render(data, reserved, indent: false, fragment: true, CancellationToken.None);

        var root = XDocument.Parse(Encoding.UTF8.GetString(SoapEnvelope.Write(version, header.Bytes!, body.Bytes!))).Root!;

        XNamespace s = ns;
        Assert.Equal(s + "Envelope", root.Name);
        Assert.Equal([s + "Header", s + "Body"], root.Elements().Select(e => e.Name));
        Assert.Equal([XName.Get("Tenant", "urn:h"), XName.Get("Trace", "urn:h")], root.Element(s + "Header")!.Elements().Select(e => e.Name));
        var get = Assert.Single(root.Element(s + "Body")!.Elements());
        Assert.Equal("</t:id><evil/>\" & ü", get.Attribute("kind")!.Value);
        Assert.Equal("</t:id><evil/>\" & ü", Assert.Single(get.Elements()).Value);
    }

    [Fact]
    public void The_whole_answer_is_kept_as_text_with_nil_as_null()
    {
        var kept = CallSoapStep.Keep(Read("<r:Resp xmlns:r=\"urn:r\"><r:no>00170</r:no><r:end xsi:nil=\"true\"/><r:acc id=\"1\">x</r:acc></r:Resp>").Content, []).Kept!;
        Assert.Equal("""{"Resp":{"no":"00170","end":null,"acc":{"@id":"1","#text":"x"}}}""", kept.ToJsonString());
    }

    [Theory]
    [InlineData("", "[]")]
    [InlineData("<a>1</a>", """["1"]""")]
    [InlineData("<a>1</a><a>2</a>", """["1","2"]""")]
    public void A_list_value_is_a_list_whatever_the_number_of_elements(string accounts, string expected)
    {
        var values = CallSoapStep.ParseValues("name = R.name\naccounts = R.l.a[]\nmissing = R.x.y").Items;
        var kept = CallSoapStep.Keep(Read($"<R><name>N</name><l>{accounts}</l></R>").Content, values).Kept!;
        Assert.Equal(expected, kept["accounts"]!.ToJsonString());
        Assert.Equal("N", (string?)kept["name"]);
        Assert.True(kept.ContainsKey("missing"));
        Assert.Null(kept["missing"]);
    }

    [Fact]
    public void An_answer_too_deep_or_too_large_is_not_kept()
    {
        var deep = string.Concat(Enumerable.Repeat("<a>", 40)) + string.Concat(Enumerable.Repeat("</a>", 40));
        Assert.Equal("soap.answer_invalid", CallSoapStep.Keep(Read(deep).Content, []).Problem);
        var large = $"<R><big>{new string('x', CallSoapStep.MaxKeptBytes)}</big><no>1</no></R>";
        Assert.Equal("soap.answer_too_large", CallSoapStep.Keep(Read(large).Content, []).Problem);
        Assert.Equal("""{"no":"1"}""", CallSoapStep.Keep(Read(large).Content, CallSoapStep.ParseValues("no = R.no").Items).Kept!.ToJsonString());
    }

    [Theory]
    [InlineData("s:Client", "Client", "sender")]
    [InlineData("s:Client.Authentication", "Client.Authentication", "sender")]
    [InlineData("s:Server", "Server", "receiver")]
    [InlineData("app:E1001<!-- -->", "E1001", "receiver")]
    [InlineData("a b\"&lt;c", "abc", "receiver")]
    [InlineData("", "unknown", "receiver")]
    public void A_soap11_fault_gives_a_safe_code_and_a_side(string faultcode, string code, string side)
    {
        var fault = Read($"<s:Fault><faultcode>{faultcode}</faultcode><faultstring> Not found </faultstring><detail><no>7</no></detail></s:Fault>").Fault!;
        Assert.Equal((code, side, "Not found"), (fault.Code, fault.Side, fault.Reason));
        Assert.Equal("""{"no":"7"}""", fault.Detail!.ToJsonString());
        Assert.DoesNotContain("Not found", fault.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_soap12_fault_gives_code_subcode_and_the_english_reason()
    {
        var fault = Read("""
            <s:Fault><s:Code><s:Value>s:Sender</s:Value><s:Subcode><s:Value xmlns:m="urn:m">m:BadId</s:Value></s:Subcode></s:Code>
            <s:Reason><s:Text xml:lang="el">Λάθος</s:Text><s:Text xml:lang="en-US">Wrong id</s:Text></s:Reason></s:Fault>
            """, SoapEnvelope.Namespace12).Fault!;
        Assert.Equal(("Sender", "BadId", "Wrong id", "sender"), (fault.Code, fault.Subcode, fault.Reason, fault.Side));
        Assert.Null(fault.Detail);
    }

    [Fact]
    public void Long_fault_texts_are_cut_and_large_details_left_out()
    {
        var fault = Read($"<s:Fault><faultcode>s:Server</faultcode><faultstring>{new string('r', 5000)}</faultstring><detail>{new string('d', 20000)}</detail></s:Fault>").Fault!;
        Assert.Equal(1000, fault.Reason.Length);
        Assert.Null(fault.Detail);
    }

    [Theory]
    [InlineData("<html><body/></html>")]
    [InlineData("{}")]
    [InlineData("<Envelope xmlns=\"urn:other\"><Body/></Envelope>")]
    [InlineData("<!DOCTYPE x [<!ENTITY e \"v\">]><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body>&e;</s:Body></s:Envelope>")]
    [InlineData("<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"/>")]
    public void Anything_but_an_envelope_with_a_body_is_not_an_answer(string text) => Assert.Null(SoapEnvelope.Read(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public void The_content_types_charset_is_used_and_an_unknown_one_ignored()
    {
        var text = "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><a>é</a></s:Body></s:Envelope>";
        Assert.Equal("é", SoapEnvelope.Read(Encoding.Latin1.GetBytes(text), "iso-8859-1")!.Content!.Value);
        Assert.Equal("é", SoapEnvelope.Read(Encoding.UTF8.GetBytes(text), "no-such-charset")!.Content!.Value);
        Assert.Null(SoapEnvelope.Read(Encoding.Latin1.GetBytes(text), "utf-8"));
    }

    [Theory]
    [InlineData("api.timeout", true, false, "api.timeout", true)]
    [InlineData("api.server_error", true, false, "api.server_error", true)]
    [InlineData("api.rate_limited", false, false, "api.rate_limited", true)]
    [InlineData("api.unauthorized", false, false, "api.unauthorized", false)]
    [InlineData("soap.answer_invalid", true, false, "soap.answer_invalid", false)]
    [InlineData("api.timeout", true, true, "soap.outcome_unknown", false)]
    [InlineData("soap.answer_too_large", true, true, "soap.outcome_unknown", false)]
    [InlineData("api.unreachable", false, true, "api.unreachable", false)]
    [InlineData("api.rate_limited", false, true, "api.rate_limited", false)]
    public void A_failure_means_what_the_effect_allows(string code, bool arrived, bool changes, string expected, bool retryable)
    {
        var result = SoapCallService.ForEffect(arrived ? SoapCallResult.Doubtful(code) : SoapCallResult.NotDone(code), changes);
        Assert.Equal((expected, retryable), (result.Code, result.Retryable));
    }
}
