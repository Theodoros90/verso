using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.SharePoint;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>The settings, filters and design-time rules of the SharePoint list input and the SharePoint lookup (ADR 0097, stage 3).</summary>
public sealed class SharePointListNodeTests
{
    private static readonly Guid TemplateId = Guid.Parse("01a1c000-0000-7000-8000-000000000001");
    private const string Site = "https://bank.sharepoint.com/sites/Loans";

    private static JsonObject Condition(string column = "Status", string comparison = "eq", string type = "text", string value = "Approved") =>
        new() { ["column"] = column, ["comparison"] = comparison, ["type"] = type, ["value"] = value };

    private static JsonObject Config(params (string Name, JsonNode? Value)[] changes)
    {
        var config = new JsonObject
        {
            ["connection"] = "bank-sharepoint", ["site"] = Site, ["list"] = "Αιτήσεις: loans", ["columns"] = "Title, Loan_x0020_Number",
            ["filter"] = new JsonArray(Condition()), ["existing"] = "skip", ["cron"] = "0 8 * * 1-5", ["tz"] = "Europe/Nicosia",
        };
        foreach (var (name, value) in changes)
        {
            config[name] = value;
        }

        return config;
    }

    private static List<WorkflowIssueDto> Issues(JsonObject config)
    {
        var definition = GraphValidatorTests.InvoiceStandard(TemplateId);
        definition["nodes"]![0] = new JsonObject
        {
            ["id"] = "trigger", ["type"] = NodeCatalog.SharePointList, ["title"] = "SharePoint list", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 }, ["config"] = config,
        };
        return Validate(definition, "trigger");
    }

    private static List<WorkflowIssueDto> Validate(JsonNode definition, string nodeId)
    {
        using var doc = JsonDocument.Parse(definition.ToJsonString());
        var (parsed, _) = WorkflowDefinitionParser.Parse(doc.RootElement);
        return [.. GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef> { [TemplateId] = new(TemplateId, "Commercial invoice", new HashSet<int> { 1 }) })
            .Issues.Where(i => i.NodeId == nodeId && i.Severity == GraphValidator.Error)];
    }

    private static SharePointListSettings Parse(JsonObject config) => SharePointListSettings.Parse(JsonDocument.Parse(config.ToJsonString()).RootElement);

    [Fact]
    public void A_complete_step_is_valid()
    {
        Assert.Empty(Issues(Config()));
        Assert.Empty(Issues(Config(("filter", new JsonArray()))));
        Assert.True(Parse(Config()).CanPoll);
    }

    [Theory]
    [InlineData("site", "https://example.com/sites/Loans")]
    [InlineData("columns", "Title, Loan Number")]
    [InlineData("columns", "Title, title")]
    [InlineData("columns", "Title)&$filter=x")]
    [InlineData("list", "")]
    [InlineData("cron", "0 8 31 2 *")]
    [InlineData("cron", "99 8 * * *")]
    [InlineData("existing", "maybe")]
    public void A_setting_the_Worker_can_not_use_is_refused(string field, string value) => Assert.Contains(Issues(Config((field, value))), i => i.Field == field);

    [Theory]
    [InlineData("Loan Number", "eq", "text", "x", "column")]
    [InlineData("Status", "contains", "text", "x", "comparison")]
    [InlineData("Amount", "startswith", "number", "1", "comparison")]
    [InlineData("Amount", "eq", "number", "1 or 1 eq 1", "value")]
    [InlineData("Amount", "eq", "number", "1,000", "value")]
    [InlineData("Due", "ge", "date", "31/12/2026", "value")]
    [InlineData("Status", "eq", "text", " ", "value")]
    public void A_condition_that_can_not_be_written_names_its_field(string column, string comparison, string type, string value, string field)
    {
        var config = Config(("filter", new JsonArray(Condition(), Condition(column, comparison, type, value))));
        Assert.Contains(Issues(config), i => i.Field == $"filter[1].{field}");
        Assert.False(Parse(config).CanPoll);
    }

    [Fact]
    public void A_filter_holds_quoted_values_so_none_becomes_syntax()
    {
        var conditions = new SharePointCondition[]
        {
            new("Status", "eq", "text", "x' or 'a' eq 'a"), new("Title", "startswith", "text", "Δάνειο"), new("Amount", "le", "number", "-12.50"), new("Due", "gt", "date", "2026-12-31"),
        };
        Assert.Equal("fields/Status eq 'x'' or ''a'' eq ''a' and startswith(fields/Title,'Δάνειο') and fields/Amount le -12.50 and fields/Due gt '2026-12-31T00:00:00Z'",
            SharePointListRules.Filter(conditions));
        Assert.Throws<SharePointException>(() => SharePointListRules.Filter([new("a b", "eq", "text", "x")]));
    }

    [Fact]
    public void Another_list_or_filter_is_another_source_but_the_columns_and_schedule_are_not()
    {
        var one = Parse(Config());
        Assert.Equal(one.SourceKey, Parse(Config(("columns", "Title"), ("cron", "0 9 * * *"))).SourceKey);
        Assert.NotEqual(one.SourceKey, Parse(Config(("list", "Other"))).SourceKey);
        Assert.NotEqual(one.SourceKey, Parse(Config(("filter", new JsonArray()))).SourceKey);
    }

    [Theory]
    [InlineData("sharePointConnection", "", "sharePointConnection")]
    [InlineData("site", "", "site")]
    [InlineData("site", "https://example.com", "site")]
    [InlineData("list", "", "list")]
    [InlineData("listColumn", "Customer Id", "listColumn")]
    [InlineData("listColumns", "", "listColumns")]
    [InlineData("listColumnType", "date", "listColumnType")]
    [InlineData("listColumnType", "number", null)]
    public void The_lookup_checks_the_settings_of_its_SharePoint_source(string field, string value, string? reported)
    {
        var config = new JsonObject
        {
            ["source"] = "sharepoint", ["sharePointConnection"] = "bank-sharepoint", ["site"] = Site, ["list"] = "Customers", ["listColumn"] = "CustomerNumber",
            ["listColumns"] = "Title, Email", ["key"] = "customer.id", ["destination"] = "customer.profile", ["missing"] = "continue",
        };
        Assert.Empty(Lookup(config));
        config[field] = value;
        var issues = Lookup(config);
        Assert.Equal(reported is null ? [] : [reported], issues.Select(i => i.Field).Distinct());
    }

    private static List<WorkflowIssueDto> Lookup(JsonObject config)
    {
        var definition = GraphValidatorTests.InvoiceStandard(TemplateId);
        definition["nodes"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "lookup", ["type"] = NodeCatalog.LookupEnrich, ["title"] = "Lookup", ["position"] = new JsonObject { ["x"] = 780, ["y"] = 260 }, ["config"] = config.DeepClone(),
        });
        var edges = definition["edges"]!.AsArray();
        edges.Single(e => (string?)e!["id"] == "e3")!["target"] = "lookup";
        edges.Add(JsonNode.Parse("""{ "id": "e4", "source": "lookup", "sourcePort": "found", "target": "archive", "targetPort": "in" }"""));
        return Validate(definition, "lookup");
    }
}
