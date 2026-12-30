using System.Text.Json;
using Verso.Application.Ingestion;

namespace Verso.UnitTests.Ingestion;

/// <summary>The pure parts of the ERP connector (ADR 0096): reading each system's list, keys, what becomes run data, and the request texts.</summary>
public sealed class ErpInputTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static string Payload(string system, string record)
    {
        using var payload = ErpRecords.Payload(system, Json(record));
        return payload!.RootElement.GetRawText();
    }

    [Theory]
    [InlineData(ErpInputSettings.Dynamics, """{ "@odata.context": "x", "value": [ { "id": "1" }, { "id": "2" } ] }""", "", 2)]
    [InlineData(ErpInputSettings.Sap, """{ "d": { "results": [ { "id": "1" } ] } }""", "", 1)]
    [InlineData(ErpInputSettings.Sap, """{ "d": [ { "id": "1" } ] }""", "", 1)]
    [InlineData(ErpInputSettings.Sap, """{ "value": [ { "id": "1" } ] }""", "", 1)]
    [InlineData(ErpInputSettings.NetSuite, """{ "items": [ { "id": "107", "links": [] } ], "hasMore": false }""", "", 1)]
    [InlineData(ErpInputSettings.Other, """[ { "id": 1 }, { "id": 2 }, { "id": 3 } ]""", "", 3)]
    [InlineData(ErpInputSettings.Other, """{ "data": { "invoices": [ { "id": 1 } ] } }""", "data.invoices", 1)]
    [InlineData(ErpInputSettings.Dynamics, """{ "value": [] }""", "", 0)]
    public void The_list_is_found_where_each_system_keeps_it(string system, string body, string listPath, int count) =>
        Assert.Equal(count, ErpRecords.List(system, Json(body), listPath)!.Count);

    [Theory]
    [InlineData(ErpInputSettings.Dynamics, """{ "items": [] }""", "")]
    [InlineData(ErpInputSettings.NetSuite, """{ "value": [] }""", "")]
    [InlineData(ErpInputSettings.Other, """{ "data": [] }""", "")]
    [InlineData(ErpInputSettings.Other, """{ "data": {} }""", "data")]
    [InlineData(ErpInputSettings.Sap, "\"text\"", "")]
    public void An_answer_without_a_list_there_gives_none(string system, string body, string listPath) =>
        Assert.Null(ErpRecords.List(system, Json(body), listPath));

    [Theory]
    [InlineData("""{ "value": [], "@odata.nextLink": "https://x/y" }""", true)]
    [InlineData("""{ "d": { "results": [], "__next": "https://x/y" } }""", true)]
    [InlineData("""{ "items": [], "hasMore": true }""", true)]
    [InlineData("""{ "items": [], "hasMore": false }""", false)]
    [InlineData("[]", false)]
    public void More_records_elsewhere_are_noticed(string body, bool more) => Assert.Equal(more, ErpRecords.HasMore(Json(body)));

    [Fact]
    public void A_key_may_have_several_fields_and_each_needs_a_value()
    {
        var record = Json("""{ "CompanyCode": "1010", "Doc": 90000012, "Year": "2026", "Blank": " ", "Flag": true, "None": null, "head": { "id": "H-1" } }""");

        Assert.Equal(["1010", "90000012", "2026"], ErpRecords.Key(record, ["CompanyCode", "Doc", "Year"]));
        Assert.Equal(["H-1"], ErpRecords.Key(record, ["head.id"]));
        foreach (var bad in new[] { "Blank", "Flag", "None", "Missing", "head" })
        {
            Assert.Null(ErpRecords.Key(record, ["Doc", bad]));
        }
    }

    [Fact]
    public void Run_keys_differ_by_connection_path_and_every_key_value_and_can_not_run_together()
    {
        string[] fields = ["a", "b"];
        var keys = new[]
        {
            ErpInputKeys.RunKey("erp", "/x", fields, ["1", "23"]), ErpInputKeys.RunKey("erp", "/x", fields, ["12", "3"]),
            ErpInputKeys.RunKey("erp", "/y", fields, ["1", "23"]), ErpInputKeys.RunKey("erp2", "/x", fields, ["1", "23"]),
        };

        Assert.Equal(4, keys.Distinct().Count());
        Assert.All(keys, k => Assert.Matches("^erp:[0-9a-f]{32}$", k));
        Assert.Equal(keys[0], ErpInputKeys.RunKey("erp", "/x", fields, ["1", "23"]));
    }

    [Fact]
    public void OData_bookkeeping_is_left_out_and_numbers_keep_their_digits() =>
        Assert.Equal(
            """{"record":{"id":"1","amount":100.10,"lines":[{"qty":2}]}}""",
            Payload(ErpInputSettings.Dynamics, """{ "@odata.etag": "W/1", "id": "1", "amount": 100.10, "lines@odata.context": "x", "lines": [ { "@odata.etag": "W/2", "qty": 2 } ] }"""));

    [Fact]
    public void SAP_dates_become_ISO_and_expanded_lists_plain_ones() =>
        Assert.Equal(
            """{"record":{"Doc":"9","Created":"2025-12-30T00:00:00","Changed":"2025-12-30T10:30:00Z","Items":[{"Net":"5.00"}]}}""",
            Payload(ErpInputSettings.Sap, """
                { "__metadata": { "uri": "x" }, "Doc": "9", "Created": "\/Date(1767052800000)\/", "Changed": "\/Date(1767090600000+0000)\/",
                  "Partner": { "__deferred": { "uri": "x" } }, "Items": { "results": [ { "__metadata": {}, "Net": "5.00" } ] } }
                """));

    [Fact]
    public void NetSuite_links_are_left_out_and_another_systems_record_is_taken_as_it_is()
    {
        Assert.Equal("""{"record":{"id":"107","entity":{"id":"5"}}}""", Payload(ErpInputSettings.NetSuite, """{ "links": [ {} ], "id": "107", "entity": { "links": [], "id": "5" } }"""));
        Assert.Equal("""{"record":{"id":1,"links":["a"],"at":"/Date(0)/"}}""", Payload(ErpInputSettings.Other, """{ "id": 1, "links": ["a"], "at": "/Date(0)/" }"""));
    }

    [Fact]
    public void A_record_that_can_not_be_run_data_gives_no_payload()
    {
        Assert.Null(ErpRecords.Payload(ErpInputSettings.Other, Json("""{ "id": "\ud800" }""")));
        Assert.Null(ErpRecords.Payload(ErpInputSettings.Other, Json("{ \"id\": \"" + new string('x', 1_000_001) + "\" }")));
    }

    [Theory]
    [InlineData("postingDate ge {{today}}", "postingDate ge 2026-01-03")]
    [InlineData("postingDate ge {{ today - 7 }}", "postingDate ge 2025-12-27")]
    [InlineData("dateCreated ON_OR_AFTER \"{{today-7 | M/d/yyyy}}\"", "dateCreated ON_OR_AFTER \"12/27/2025\"")]
    [InlineData("status eq 'Open'", "status eq 'Open'")]
    public void Dates_are_put_in(string text, string expected)
    {
        Assert.Null(ErpRequestText.Problem(text));
        Assert.Equal(expected, ErpRequestText.Resolve(text, new DateOnly(2026, 1, 3)));
    }

    [Theory]
    [InlineData("id eq '{{customer.id}}'")]
    [InlineData("{{today | yy}}")]
    [InlineData("{{today+1}}")]
    [InlineData("a }} b")]
    public void Anything_else_in_braces_is_refused(string text) => Assert.NotNull(ErpRequestText.Problem(text));

    [Fact]
    public void Query_lines_are_name_and_value_and_never_what_Verso_sets_itself()
    {
        var (items, problem) = ErpRequestText.ParseQuery("sap-client = 100\n\n$expand = lines($filter=qty gt 1)", ErpInputSettings.Sap);
        Assert.Null(problem);
        Assert.Equal([new("sap-client", "100"), new("$expand", "lines($filter=qty gt 1)")], items);

        Assert.NotNull(ErpRequestText.ParseQuery("$top = 5", ErpInputSettings.Dynamics).Problem);
        Assert.NotNull(ErpRequestText.ParseQuery("LIMIT = 5", ErpInputSettings.NetSuite).Problem);
        Assert.Null(ErpRequestText.ParseQuery("limit = 5", ErpInputSettings.Other).Problem);
        Assert.NotNull(ErpRequestText.ParseQuery("just text", ErpInputSettings.Other).Problem);
        Assert.NotNull(ErpRequestText.ParseQuery("a = 1\na = 2", ErpInputSettings.Other).Problem);
    }
}
