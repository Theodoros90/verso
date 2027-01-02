using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Verso.Api.Tests;

/// <summary>
/// An EDIFACT file in a real run (ADR 0100): an invoice through to the PDF, two messages in a For each, a damaged file, and the same interchange
/// stopped by a Deduplicate step. Synthetic data only.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class EdiExecutionTests(MigratedDatabaseFixture fixture) : IDisposable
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

    /// <summary>Gives the data the sample invoice template needs.</summary>
    private const string Layout = """
        [BGM = invoice required until NAD]
        number   = BGM 2 | text required
        date     = DTM(1.1=137) 1.2 | date by-code
        dueDate  = DTM(1.1=13) 1.2 | date by-code
        currency = CUX(1.1=2) 1.2
        poNumber = RFF(1.1=ON) 1.2
        [NAD(1=SU) = issuer required until FII]
        name      = NAD 4.1
        address   = NAD 5.1
        vatNumber = RFF(1.1=VA) 1.2
        email     = COM(1.2=EM) 1.1
        [NAD(1=BY) = customer required until FII]
        name      = NAD 4.1
        address   = NAD 5.1
        vatNumber = RFF(1.1=VA) 1.2
        email     = COM(1.2=EM) 1.1
        [FII = payment]
        iban      = FII 2.1
        bic       = FII 3.1
        reference = RFF(1.1=PQ) 1.2
        terms     = FTX 4.1
        [LIN = lines[] required]
        description = IMD 3.4
        qty         = QTY(1.1=47) 1.2 | number
        unit        = QTY(1.1=47) 1.3
        unitPrice   = PRI 1.2 | number
        vatRate     = TAX 5.4 | number
        amount      = MOA(1.1=203) 1.2 | number
        [UNS = totals required]
        net   = MOA(1.1=79) 1.2 | number
        vat   = MOA(1.1=124) 1.2 | number
        gross = MOA(1.1=77) 1.2 | number required
        """;

    private static readonly string[] Body =
    [
        "BGM+380+INV-EDI-1+9", "DTM+137:20270102:102", "DTM+13:20270201:102", "RFF+ON:PO-1", "CUX+2:EUR:4",
        "NAD+SU+S-200::92++Halcyon Énergie Ltd+1 Example St, Nicosia", "RFF+VA:CY10293847X", "COM+billing@supplier.example:EM",
        "NAD+BY+B-100::92++Kestrel?'s Logistics+2 Example St, Limassol", "RFF+VA:CY99887766K", "COM+ap@buyer.example:EM",
        "FII+RB+CY82000000000000000000000000:Halcyon+TESTCY2N", "RFF+PQ:INV-EDI-1", "FTX+AAB+++Within 30 days",
        "LIN+1++ITEM-1:SA", "IMD+F++:::Paper A4", "QTY+47:10:PCE", "PRI+AAA:5.00", "TAX+7+VAT+++:::19", "MOA+203:50.00",
        "LIN+2++ITEM-2:SA", "IMD+F++:::Toner", "QTY+47:2:PCE", "PRI+AAA:60.00", "TAX+7+VAT+++:::19", "MOA+203:120.00",
        "UNS+S", "MOA+79:170.00", "MOA+124:32.30", "MOA+77:202.30",
    ];

    /// <summary>As an input sends a file that isn't UTF-8: its bytes as base64. The É is one byte in ISO 8859-1, which UNOC states.</summary>
    private static JsonObject InvoiceFile(string reference, int count)
    {
        var text = $"UNA:+.? '\r\nUNB+UNOC:3+SUPPLIER1:ZZZ+BUYER1:ZZZ+270102:0930+{reference}'\r\nUNH+1+INVOIC:D:96A:UN'\r\n{string.Join("'\r\n", Body)}'\r\nUNT+{count}+1'\r\nUNZ+1+{reference}'\r\n";
        return new JsonObject { ["content"] = Convert.ToBase64String(Encoding.Latin1.GetBytes(text)), ["contentEncoding"] = "base64" };
    }

    private static JsonObject ParseConfig(string layout = Layout, string records = "one") => new()
    {
        ["source"] = "content", ["format"] = "edi", ["encoding"] = "utf-8", ["records"] = records, ["listField"] = "invoices",
        ["ediMessage"] = "INVOIC", ["ediVersions"] = "D:96A", ["ediLayout"] = layout, ["ediEncoding"] = "from-file", ["ediTest"] = "refuse",
    };

    private async Task<JsonElement> RunAsync(string key, JsonNode data)
    {
        var id = await Kit.SubmitNewAsync(key, data);
        await Kit.RunEngineAsync(id, _printer, _store, _jobs);
        return await Kit.GetExecutionAsync(id);
    }

    private static JsonElement Step(JsonElement execution, string type) =>
        execution.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("type").GetString() == type);

    [Fact]
    public async Task An_invoice_becomes_a_pdf()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(parseConfig: ParseConfig());
        var done = await RunAsync(key, InvoiceFile("1", Body.Length + 2));

        Assert.True(done.GetProperty("status").GetString() == "Succeeded", done.GetRawText());
        Assert.Equal("INV-EDI-1.pdf", done.GetProperty("documents")[0].GetProperty("fileName").GetString());
        var result = Step(done, "parse").GetProperty("result");
        Assert.Equal(("edi", "edifact", 1, Body.Length + 4), (result.GetProperty("format").GetString(), result.GetProperty("standard").GetString(),
            result.GetProperty("messages").GetInt32(), result.GetProperty("segments").GetInt32()));
        Assert.Empty(result.GetProperty("unread").EnumerateObject());
    }

    [Fact]
    public async Task A_damaged_file_ends_rejected_without_its_values()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(parseConfig: ParseConfig());
        var done = await RunAsync(key, InvoiceFile("2", Body.Length + 1));

        Assert.Equal(("Rejected", "data.unparseable"), (done.GetProperty("status").GetString(), done.GetProperty("failureCode").GetString()));
        Assert.Equal("parse.edi_envelope", Step(done, "parse").GetProperty("result").GetProperty("issues")[0].GetProperty("code").GetString());
        Assert.DoesNotContain("Kestrel", done.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(0, _printer.Calls);
    }

    [Fact]
    public async Task The_same_interchange_sent_again_is_a_duplicate()
    {
        var key = await Kit.PublishInvoiceWorkflowAsync(parseConfig: ParseConfig(),
            dedupConfig: new JsonObject { ["mode"] = "real", ["key"] = "interchange.key", ["scope"] = "across-runs", ["retention"] = "90d" });
        string? Port(JsonElement run) => Step(run, "deduplicate").GetProperty("outputPort").GetString();

        Assert.Equal("unique", Port(await RunAsync(key, InvoiceFile("3", Body.Length + 2))));
        Assert.Equal("duplicate", Port(await RunAsync(key, InvoiceFile("3", Body.Length + 2))));
        Assert.Equal("unique", Port(await RunAsync(key, InvoiceFile("4", Body.Length + 2))));
        Assert.Equal(2, _printer.Calls);
    }

    [Fact]
    public async Task A_for_each_handles_every_message_of_a_file()
    {
        static JsonObject Node(string id, string type, JsonObject config) => new()
        {
            ["id"] = id, ["type"] = type, ["title"] = id, ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = config,
        };
        static JsonObject Edge(string source, string port, string target) => new()
        {
            ["id"] = source + target, ["source"] = source, ["sourcePort"] = port, ["target"] = target, ["targetPort"] = "in",
        };
        var key = await Kit.PublishDefinitionAsync(new JsonObject
        {
            ["nodes"] = new JsonArray(
                Node("trigger", "api-trigger", new JsonObject { ["path"] = "/hooks/edi", ["auth"] = "hmac-sha256" }),
                Node("parse", "parse", ParseConfig("number = BGM 2 | text required", "all")),
                Node("each", "for-each", new JsonObject { ["field"] = "invoices", ["mode"] = "each", ["item"] = "item" }),
                Node("text", "generate-text", new JsonObject
                {
                    ["text"] = "{{item.number}} {{item.message.reference}} {{interchange.sender}}", ["lineEnd"] = "crlf", ["recordLength"] = "", ["encoding"] = "utf-8",
                    ["overflow"] = "refuse", ["fileName"] = "{{item.number}}.txt",
                }),
                Node("archive", "archive", new JsonObject { ["folderPattern"] = "invoices", ["retention"] = "7y", ["metadata"] = new JsonArray() })),
            ["edges"] = new JsonArray(Edge("trigger", "out", "parse"), Edge("parse", "success", "each"), Edge("each", "each", "text"), Edge("text", "success", "archive")),
        });

        // Typed straight into the submitted data, without an input's marker.
        var done = await RunAsync(key, new JsonObject
        {
            ["content"] = "UNB+UNOA:3+S1+R1+270102:0930+7'UNH+A+INVOIC:D:96A:UN'BGM+380+INV-A'UNT+3+A'UNH+B+INVOIC:D:96A:UN'BGM+380+INV-B'UNT+3+B'UNZ+2+7'",
        });

        Assert.True(done.GetProperty("status").GetString() == "Succeeded", done.GetRawText());
        Assert.Equal(["INV-A.txt", "INV-B.txt"], done.GetProperty("documents").EnumerateArray().Select(d => d.GetProperty("fileName").GetString()).Order());
    }
}
