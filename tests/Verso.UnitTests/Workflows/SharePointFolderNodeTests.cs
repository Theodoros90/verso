using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.SharePoint;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>The SharePoint folder input's settings and design-time rules (ADR 0097).</summary>
public sealed class SharePointFolderNodeTests
{
    private static readonly Guid TemplateId = Guid.Parse("01a1c000-0000-7000-8000-000000000001");

    private static JsonObject Config(params (string Name, JsonNode? Value)[] changes)
    {
        var config = new JsonObject
        {
            ["connection"] = "bank-sharepoint", ["site"] = "https://bank.sharepoint.com/sites/Loans", ["library"] = "Documents", ["folder"] = "Inbound/Δάνεια 2026",
            ["pattern"] = "*.pdf", ["accept"] = "PDF, XLSX", ["maxSize"] = "10mb", ["poll"] = "hourly",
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
            ["id"] = "trigger", ["type"] = NodeCatalog.SharePointFolder, ["title"] = "SharePoint folder", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 }, ["config"] = config,
        };
        using var doc = JsonDocument.Parse(definition.ToJsonString());
        var (parsed, _) = WorkflowDefinitionParser.Parse(doc.RootElement);
        return [.. GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef> { [TemplateId] = new(TemplateId, "Commercial invoice", new HashSet<int> { 1 }) })
            .Issues.Where(i => i.NodeId == "trigger" && i.Severity == GraphValidator.Error)];
    }

    [Fact]
    public void A_complete_step_is_valid() => Assert.Empty(Issues(Config()));

    [Theory]
    [InlineData("site", "https://example.com/sites/Loans")]
    [InlineData("library", "Documents/Inbound")]
    [InlineData("folder", "Inbound/../Private")]
    [InlineData("folder", "Inbound//Loans")]
    [InlineData("pattern", "a/b*.pdf")]
    [InlineData("accept", "DOCX")]
    [InlineData("accept", "PDF, ZIP")]
    [InlineData("poll", "every-minute")]
    [InlineData("existing", "maybe")]
    public void A_setting_the_Worker_can_not_use_is_refused(string field, string value) => Assert.Contains(Issues(Config((field, value))), i => i.Field == field);

    [Fact]
    public void A_custom_check_needs_at_least_a_minute()
    {
        Assert.Contains(Issues(Config(("poll", "custom"))), i => i.Field == "pollMs" && i.Message.Contains("60000", StringComparison.Ordinal));
        Assert.Contains(Issues(Config(("poll", "custom"), ("pollMs", 30_000))), i => i.Field == "pollMs");
        Assert.Empty(Issues(Config(("poll", "custom"), ("pollMs", 60_000))));
        Assert.Equal(TimeSpan.FromMinutes(1), Parse(Config(("poll", "custom"), ("pollMs", 1))).Interval); // whatever was saved, the Worker never checks more often
    }

    [Theory]
    [InlineData("https://Bank.SharePoint.com/sites/Loans/", "https://bank.sharepoint.com/sites/Loans")]
    [InlineData("https://bank.sharepoint.com", "https://bank.sharepoint.com")]
    [InlineData(" https://bank.sharepoint.com/teams/Ops ", "https://bank.sharepoint.com/teams/Ops")]
    [InlineData("http://bank.sharepoint.com/sites/Loans", null)]
    [InlineData("https://bank.sharepoint.com:8443/sites/Loans", null)]
    [InlineData("https://user@bank.sharepoint.com/sites/Loans", null)]
    [InlineData("https://bank.sharepoint.com.evil.example/sites/Loans", null)]
    [InlineData("https://a.b.sharepoint.com/sites/Loans", null)]
    [InlineData("https://bank-my.sharepoint.com", null)]
    [InlineData("https://bank.sharepoint.com/sites/../x", null)]
    [InlineData("https://bank.sharepoint.com/sites/Loans?x=1", null)]
    [InlineData("https://bank.sharepoint.com/Shared%20Documents", null)]
    public void Only_SharePoint_Online_sites_are_accepted(string address, string? expected) => Assert.Equal(expected, SharePointRules.NormaliseSite(address));

    [Fact]
    public void Old_and_changed_files_are_left_alone_unless_the_author_says_otherwise()
    {
        var plain = Parse(Config());
        Assert.False(plain.RunExisting || plain.RunChanged);
        var both = Parse(Config(("existing", "run"), ("changed", "run-again")));
        Assert.True(both.RunExisting && both.RunChanged);
    }

    [Fact]
    public void Another_folder_is_another_source_but_the_pattern_and_capitals_are_not()
    {
        var one = Parse(Config());
        Assert.Equal(one.SourceKey, Parse(Config(("pattern", ""), ("library", "documents"))).SourceKey);
        Assert.NotEqual(one.SourceKey, Parse(Config(("folder", ""))).SourceKey);
        Assert.True(one.Matches("Loan.PDF"));
        Assert.False(one.Matches("loan.pdf.exe"));
    }

    [Fact]
    public void The_client_secret_is_never_printed() =>
        Assert.DoesNotContain("hidden", new SharePointSettings("t", "c", "hidden", TimeSpan.FromSeconds(1)).ToString(), StringComparison.Ordinal);

    private static SharePointInputSettings Parse(JsonObject config) => SharePointInputSettings.Parse(JsonDocument.Parse(config.ToJsonString()).RootElement);
}
