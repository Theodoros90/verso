using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.S3;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>The Amazon S3 input's settings and design-time rules (ADR 0099).</summary>
public sealed class S3FolderNodeTests
{
    private static readonly Guid TemplateId = Guid.Parse("01a1c000-0000-7000-8000-000000000001");

    private static JsonObject Config(params (string Name, JsonNode? Value)[] changes)
    {
        var config = new JsonObject
        {
            ["connection"] = "bank-s3", ["bucket"] = "loan-documents", ["subfolders"] = false, ["folder"] = "Inbound/Δάνεια 2026",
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
            ["id"] = "trigger", ["type"] = NodeCatalog.S3Folder, ["title"] = "Amazon S3", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 }, ["config"] = config,
        };
        using var doc = JsonDocument.Parse(definition.ToJsonString());
        var (parsed, _) = WorkflowDefinitionParser.Parse(doc.RootElement);
        return [.. GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef> { [TemplateId] = new(TemplateId, "Commercial invoice", new HashSet<int> { 1 }) })
            .Issues.Where(i => i.NodeId == "trigger" && i.Severity == GraphValidator.Error)];
    }

    [Fact]
    public void A_complete_step_is_valid() => Assert.Empty(Issues(Config()));

    [Theory]
    [InlineData("bucket", "https://example.com/loans")]
    [InlineData("bucket", "Loans")]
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
    [InlineData("eu-central-1", true)]
    [InlineData("ap-southeast-2", true)]
    [InlineData("cn-north-1", false)]
    [InlineData("eu-central-1.evil.example", false)]
    [InlineData("eu-central-1/x", false)]
    [InlineData("eu-central-1\n", false)]
    [InlineData("", false)]
    public void Only_a_region_is_accepted_never_an_address(string region, bool valid) => Assert.Equal(valid, S3Rules.IsValidRegion(region));

    [Theory]
    [InlineData("loan-documents", true)]
    [InlineData("loan--documents", true)]
    [InlineData("in", false)]
    [InlineData("Loans", false)]
    [InlineData("-loans", false)]
    [InlineData("loans/in", false)]
    [InlineData("loans.bank", false)]
    [InlineData("loans\n", false)]
    [InlineData("xn--loans", false)]
    [InlineData("loans-s3alias", false)]
    [InlineData("loans--euc1-az1--x-s3", false)]
    [InlineData(null, false)]
    public void A_bucket_is_a_name(string? bucket, bool valid) => Assert.Equal(valid, S3Rules.IsValidBucket(bucket));

    [Fact]
    public void Old_and_changed_files_are_left_alone_unless_the_author_says_otherwise()
    {
        var plain = Parse(Config());
        Assert.False(plain.RunExisting || plain.RunChanged);
        var both = Parse(Config(("existing", "run"), ("changed", "run-again")));
        Assert.True(both.RunExisting && both.RunChanged);
    }

    [Fact]
    public void Another_folder_is_another_source_but_another_pattern_is_not()
    {
        var one = Parse(Config());
        Assert.Equal(one.SourceKey("bank1"), Parse(Config(("pattern", ""))).SourceKey("bank1"));
        Assert.NotEqual(one.SourceKey("bank1"), one.SourceKey("bank2"));
        Assert.NotEqual(one.SourceKey("bank1"), Parse(Config(("folder", "inbound/Δάνεια 2026"))).SourceKey("bank1")); // capitals count in S3
        Assert.NotEqual(one.SourceKey("bank1"), Parse(Config(("subfolders", true))).SourceKey("bank1"));
        Assert.True(one.Matches("Loan.PDF"));
        Assert.False(one.Matches("loan.pdf.exe"));
    }

    [Fact]
    public void The_secret_access_key_is_never_printed() =>
        Assert.DoesNotContain("hidden", new S3Settings("AKIAIOSFODNN7EXAMPLE", "hidden", "eu-central-1", TimeSpan.FromSeconds(1)).ToString(), StringComparison.Ordinal);

    private static S3InputSettings Parse(JsonObject config) => S3InputSettings.Parse(JsonDocument.Parse(config.ToJsonString()).RootElement);
}
