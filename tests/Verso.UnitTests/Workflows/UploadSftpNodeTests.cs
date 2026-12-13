using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Executions;
using Verso.Application.Sftp;
using Verso.Application.Workflows;

namespace Verso.UnitTests.Workflows;

/// <summary>The Upload to SFTP node (ADR 0040): catalog entry, design-time checks, the file-name and folder rules, and the SFTP connection rules.</summary>
public sealed class UploadSftpNodeTests
{
    private static JsonObject Config(string connection = "partner-sftp", string? host = "", string folder = "/in", string fileName = "INV-{{invoice.number}}.pdf", string ifExists = "fail") =>
        new() { ["connection"] = connection, ["host"] = host, ["folder"] = folder, ["fileName"] = fileName, ["ifExists"] = ifExists };

    private static WorkflowValidationDto Validate(JsonObject config)
    {
        var definition = new JsonObject
        {
            ["nodes"] = new JsonArray(
                new JsonObject { ["id"] = "trigger", ["type"] = "api-trigger", ["title"] = "Trigger", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["config"] = new JsonObject { ["path"] = "/hooks/x", ["auth"] = "none" } },
                new JsonObject { ["id"] = "s", ["type"] = "upload-sftp", ["title"] = "SFTP", ["position"] = new JsonObject { ["x"] = 200, ["y"] = 0 }, ["config"] = config },
                new JsonObject { ["id"] = "archive", ["type"] = "archive", ["title"] = "Archive", ["position"] = new JsonObject { ["x"] = 400, ["y"] = 0 }, ["config"] = new JsonObject { ["folderPattern"] = "x", ["retention"] = "7y", ["metadata"] = new JsonArray() } }),
            ["edges"] = new JsonArray(
                new JsonObject { ["id"] = "e1", ["source"] = "trigger", ["sourcePort"] = "out", ["target"] = "s", ["targetPort"] = "in" },
                new JsonObject { ["id"] = "e2", ["source"] = "s", ["sourcePort"] = "success", ["target"] = "archive", ["targetPort"] = "in" }),
        };
        using var doc = JsonDocument.Parse(definition.ToJsonString());
        var (parsed, errors) = WorkflowDefinitionParser.Parse(doc.RootElement);
        Assert.True(parsed is not null, string.Join("; ", errors.Select(e => $"{e.Key}: {e.Value[0]}")));
        return GraphValidator.Validate(parsed!, new Dictionary<Guid, TemplateRef>());
    }

    private static List<WorkflowIssueDto> Errors(JsonObject config) =>
        [.. Validate(config).Issues.Where(i => i.Severity == GraphValidator.Error && i.NodeId == "s")];

    private static JsonElement Element(JsonObject o) => JsonDocument.Parse(o.ToJsonString()).RootElement;

    [Fact]
    public void Catalog_HasTheConnectionDropdown_AndDefaultsToASimulatedStep()
    {
        var type = Assert.Single(NodeCatalog.All, t => t.Type == NodeCatalog.UploadSftp);
        var properties = type.ConfigSchema.GetProperty("properties");

        Assert.Equal("sftp-connection", properties.GetProperty("connection").GetProperty("x-widget").GetString());
        Assert.Equal(["success", "failed"], type.Outputs.Select(p => p.Id));
        Assert.Equal(["folder"], type.ConfigSchema.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal("", type.Defaults.GetProperty("connection").GetString());
        Assert.Equal("fail", type.Defaults.GetProperty("ifExists").GetString());
        Assert.False(UploadSftpStep.IsReal(type.Defaults));
    }

    [Fact]
    public void A_real_step_changes_the_outside_world_and_a_simulated_one_does_not()
    {
        Assert.True(NodeCatalog.ChangesOutsideWorld(NodeCatalog.UploadSftp, Element(Config())));
        Assert.False(NodeCatalog.ChangesOutsideWorld(NodeCatalog.UploadSftp, Element(Config(connection: "", host: "sftp.example.com"))));
    }

    [Fact]
    public void A_good_real_step_has_no_errors() => Assert.Empty(Errors(Config()));

    [Fact]
    public void A_simulated_step_saved_before_still_validates() => Assert.Empty(Errors(Config(connection: "", host: "sftp.partner.example", fileName: "")));

    [Fact]
    public void A_step_with_neither_a_connection_nor_a_host_is_an_error_on_the_connection()
    {
        var issue = Assert.Single(Errors(Config(connection: "", host: "")));
        Assert.Equal("connection", issue.Field);
    }

    [Theory]
    [InlineData("/in/../etc")]
    [InlineData("/in//x")]
    [InlineData("/./in")]
    public void A_folder_with_dot_or_empty_parts_is_an_error(string folder) =>
        Assert.Contains(Errors(Config(folder: folder)), i => i.Field == "folder");

    [Theory]
    [InlineData("{{invoice.number")]
    [InlineData("a}}.pdf")]
    [InlineData("{{ 1bad }}.pdf")]
    [InlineData("../{{invoice.number}}.pdf")]
    [InlineData("in/{{invoice.number}}.pdf")]
    [InlineData(".hidden-{{invoice.number}}")]
    public void A_bad_file_name_template_is_an_error_on_the_file_name(string fileName)
    {
        var issue = Assert.Single(Errors(Config(fileName: fileName)));
        Assert.Equal("fileName", issue.Field);
    }

    [Fact]
    public void The_failed_port_note_explains_where_the_run_ends() =>
        Assert.Contains(Validate(Config()).Issues, i => i.NodeId == "s" && i.Port == "failed" && i.Message.Contains("Rejected", StringComparison.Ordinal));

    [Theory]
    [InlineData("/", true)]
    [InlineData("/in", true)]
    [InlineData("/in/invoices/", true)]
    [InlineData("/In Box/2026", true)]
    [InlineData("in", false)]
    [InlineData("/in/..", false)]
    [InlineData("/in\\x", false)]
    [InlineData("/in/ x", false)]
    public void Folder_rule(string folder, bool valid) => Assert.Equal(valid, UploadSftpStep.IsValidFolder(folder));

    [Theory]
    [InlineData("INV-2026-1.pdf", true)]
    [InlineData("statement 2026_11.pdf", true)]
    [InlineData(".verso.part", false)]
    [InlineData("a..pdf", false)]
    [InlineData("a/b.pdf", false)]
    [InlineData("a.pdf.", false)]
    [InlineData(" a.pdf", false)]
    [InlineData("é.pdf", false)]
    [InlineData("a@b.pdf", false)]
    public void File_name_rule(string name, bool valid) => Assert.Equal(valid, UploadSftpStep.IsValidFileName(name));

    [Fact]
    public void A_file_name_of_201_characters_is_refused() => Assert.False(UploadSftpStep.IsValidFileName(new string('a', 197) + ".pdf"));

    [Fact]
    public void The_temporary_name_is_a_dot_file_that_a_retry_reuses()
    {
        var id = Guid.NewGuid();
        var name = UploadSftpStep.TempName(id, "sftp", 0);

        Assert.Matches("^\\.verso-[0-9a-f]{32}\\.part$", name);
        Assert.Equal(name, UploadSftpStep.TempName(id, "sftp", 0));
        Assert.NotEqual(name, UploadSftpStep.TempName(id, "sftp", 1));
        Assert.NotEqual(name, UploadSftpStep.TempName(Guid.NewGuid(), "sftp", 0));
    }

    [Fact]
    public void Resolving_the_file_name_fills_in_values_and_never_reports_them()
    {
        using var data = JsonDocument.Parse("""{ "invoice": { "number": "INV-7", "total": 12.5, "who": "a/b" } }""");

        Assert.Equal("INV-7 12.5.pdf", UploadSftpStep.ResolveFileName("{{invoice.number}} {{invoice.total}}.pdf", data.RootElement, "x.pdf").Name);
        Assert.Equal("doc.pdf", UploadSftpStep.ResolveFileName("", data.RootElement, "doc.pdf").Name);

        var (name, issues) = UploadSftpStep.ResolveFileName("{{invoice.who}}.pdf", data.RootElement, "x.pdf");
        Assert.Null(name);
        Assert.DoesNotContain("a/b", JsonSerializer.Serialize(issues), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SHA256:" + "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQ", true)]
    [InlineData("SHA256:" + "abc+/fghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQ", true)]
    [InlineData("sha256:" + "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQ", false)]
    [InlineData("SHA256:" + "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOP", false)]
    [InlineData("MD5:16:27:ac:a5:76:28:2d:36:63:1b:56:4d:eb:df:a6:48", false)]
    [InlineData("", false)]
    public void Fingerprint_rule(string fingerprint, bool valid) => Assert.Equal(valid, SftpRules.IsValidFingerprint(fingerprint));

    [Fact]
    public void A_fingerprint_is_computed_as_ssh_keygen_prints_it()
    {
        var fingerprint = SftpRules.Fingerprint("host key blob"u8);
        Assert.True(SftpRules.IsValidFingerprint(fingerprint));
        Assert.Equal(fingerprint, SftpRules.NormaliseFingerprint("  " + fingerprint + "=  "));
    }

    [Theory]
    [InlineData("169.254.169.254", true)]
    [InlineData("224.0.0.251", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("::", true)]
    [InlineData("fe80::1", true)]
    [InlineData("ff02::1", true)]
    [InlineData("::ffff:169.254.1.1", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.20.30.40", false)]
    [InlineData("203.0.113.7", false)]
    [InlineData("::1", false)]
    public void Blocked_addresses(string address, bool blocked) => Assert.Equal(blocked, SftpAddresses.IsBlocked(IPAddress.Parse(address)));

    [Theory]
    [InlineData("sftp.partner.example", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("user@sftp.example", false)]
    [InlineData("sftp.example:22", false)]
    [InlineData("-sftp.example", false)]
    [InlineData("", false)]
    public void Host_rule(string host, bool valid) => Assert.Equal(valid, SftpRules.IsValidHost(host));

    [Fact]
    public void Settings_never_print_the_secret()
    {
        var settings = new SftpSettings("h", 22, "u", "password", "pw-not-real", "pass-not-real", "", TimeSpan.FromSeconds(1));
        Assert.DoesNotContain("pw-not-real", settings.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("pass-not-real", settings.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Allowed_servers_are_matched_ignoring_case_and_empty_allows_all()
    {
        Assert.True(new SftpConnectionOptions().Allows("any.example"));
        Assert.True(new SftpConnectionOptions { AllowedServers = ["SFTP.Partner.example"] }.Allows("sftp.partner.example"));
        Assert.False(new SftpConnectionOptions { AllowedServers = ["sftp.partner.example"] }.Allows("sftp.other.example"));
    }
}
