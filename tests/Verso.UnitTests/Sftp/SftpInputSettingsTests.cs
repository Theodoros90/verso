using System.Text.Json;
using Verso.Application.Sftp;

namespace Verso.UnitTests.Sftp;

/// <summary>The settings of an SFTP folder input with a connection (ADR 0044): parsing, the design-time problems and the file pattern.</summary>
public sealed class SftpInputSettingsTests
{
    private static SftpInputSettings? Parse(string config)
    {
        using var document = JsonDocument.Parse(config);
        return SftpInputSettings.Parse(document.RootElement);
    }

    private static SftpInputSettings Connected(string folder = "/inbound", string processed = "/inbound/processed", string failed = "/inbound/failed", string pattern = "*.xml") =>
        Parse($$"""{ "connection": "partner", "folder": "{{folder}}", "pattern": "{{pattern}}", "poll": "hourly", "processedFolder": "{{processed}}", "failedFolder": "{{failed}}" }""")!;

    [Theory]
    [InlineData("""{ "host": "sftp.example.com", "folder": "/inbound", "poll": "every-5-minutes" }""")] // saved before ADR 0044
    [InlineData("""{ "connection": "  ", "host": "sftp.example.com", "folder": "/inbound" }""")]
    public void A_step_without_a_connection_stays_simulated(string config) => Assert.Null(Parse(config));

    [Fact]
    public void A_connected_step_reads_its_folders_and_interval()
    {
        var settings = Parse("""{ "connection": "partner", "folder": " /inbound/ ", "pattern": "*.json", "poll": "every-minute", "processedFolder": "/done/", "failedFolder": "/bad" }""")!;

        Assert.Equal(("partner", "/inbound", "*.json", "/done", "/bad"), (settings.Connection, settings.Folder, settings.Pattern, settings.ProcessedFolder, settings.FailedFolder));
        Assert.Equal(TimeSpan.FromMinutes(1), settings.Interval);
        Assert.Empty(settings.Problems());
    }

    [Theory]
    [InlineData("every-minute", 1)]
    [InlineData("every-5-minutes", 5)]
    [InlineData("hourly", 60)]
    [InlineData("every-15-minutes", 15)]
    [InlineData("whenever", 5)]
    [InlineData("custom", 5)] // custom without milliseconds
    public void The_poll_setting_gives_the_interval(string poll, int minutes) => Assert.Equal(TimeSpan.FromMinutes(minutes), SftpInputSettings.IntervalOf(poll));

    [Theory]
    [InlineData(30_000, 30_000)]
    [InlineData(500, 15_000)] // never shorter than the Worker's 15-second look for due checks
    [InlineData(999_999_999, 86_400_000)] // at most a day
    public void A_custom_poll_takes_its_milliseconds_within_limits(int pollMs, int expectedMs)
    {
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), SftpInputSettings.IntervalOf("custom", pollMs));
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs),
            Parse($$"""{ "connection": "partner", "folder": "/in", "poll": "custom", "pollMs": {{pollMs}}, "processedFolder": "/done", "failedFolder": "/bad" }""")!.Interval);
    }

    [Theory]
    [InlineData("/inbound", "", "/inbound/failed", "processedFolder")]
    [InlineData("/inbound", "/inbound/processed", "", "failedFolder")]
    [InlineData("/inbound", "/inbound", "/inbound/failed", "processedFolder")]   // would read its own processed files again
    [InlineData("/inbound", "/inbound/processed", "/inbound/", "failedFolder")]
    [InlineData("/in/../etc", "/inbound/processed", "/inbound/failed", "folder")]
    [InlineData("inbound", "/inbound/processed", "/inbound/failed", "folder")]   // not absolute
    [InlineData("/inbound", "/inbound/proc$essed", "/inbound/failed", "processedFolder")]
    public void Problems_name_the_folder_to_fix(string folder, string processed, string failed, string field) =>
        Assert.Contains(Connected(folder, processed, failed).Problems(), p => p.Field == field);

    [Fact]
    public void A_bad_pattern_is_a_problem() => Assert.Contains(Connected(pattern: "../*.xml").Problems(), p => p.Field == "pattern");

    [Theory]
    [InlineData("*.xml", "invoice.xml", true)]
    [InlineData("*.xml", "INVOICE.XML", true)]  // case does not matter
    [InlineData("*.xml", "invoice.xml.bak", false)]
    [InlineData("inv-??.json", "inv-01.json", true)]
    [InlineData("inv-??.json", "inv-001.json", false)]
    [InlineData("", "anything.pdf", true)]       // no pattern: every file
    [InlineData("a.b", "aXb", false)]            // a dot is a dot
    public void The_pattern_matches_whole_names(string pattern, string name, bool matches) =>
        Assert.Equal(matches, Connected(pattern: pattern).Matches(name));
}
