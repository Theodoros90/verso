using System.Text;
using Verso.Application.Ftps;
using Verso.Application.Sftp;
using Verso.Ftp;

namespace Verso.Api.Tests;

/// <summary>
/// The real FluentFTP client of the Upload to FTPS step (ADR 0080, points 4 and 5) against <see cref="ScriptedFtpsServer"/>, over TLS on the loopback address:
/// a temporary name, a size check and a rename that never loses the old file or reports a delivery it can't be sure of.
/// </summary>
public sealed class FtpsUploadClientTests
{
    private const string Temp = ".verso-0123456789abcdef0123456789abcdef.part";
    private static readonly byte[] Content = Encoding.ASCII.GetBytes("%PDF-1.7 synthetic\r\nline\n");
    private static readonly byte[] Old = [1, 2, 3];

    private static async Task<FtpsUploadResult> UploadAsync(ScriptedFtpsServer server, bool overwrite = false, string folder = "/in", string? thumbprint = null, string name = "INV-1.pdf")
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        return await new FluentFtpsClient().UploadAsync(
            new FtpsSettings("127.0.0.1", server.Port, "svc", "pw-not-real", "explicit", thumbprint ?? server.Thumbprint, TimeSpan.FromSeconds(4)),
            new SftpUploadPlan(folder, name, Temp, Content, overwrite), limit.Token);
    }

    private static void AssertKnown(FtpsUploadResult result, string code, bool retryable)
    {
        Assert.Equal((code, false, retryable), (result.Code, result.OutcomeUnknown, result.Retryable));
        Assert.DoesNotContain("/secret", result.Message, StringComparison.Ordinal); // Verso's words, never the server's
    }

    private static string[] Names(ScriptedFtpsServer server) => [.. server.Files.Keys.Order(StringComparer.Ordinal)];

    [Fact]
    public async Task A_file_is_written_under_a_temporary_name_checked_and_renamed()
    {
        await using var server = new ScriptedFtpsServer();
        server.Files["other.pdf"] = Old;

        var result = await UploadAsync(server);

        Assert.True(result.Ok, result.Code);
        Assert.False(result.Replaced);
        Assert.Equal(["INV-1.pdf", "other.pdf"], Names(server));
        Assert.Equal(Content, server.Files["INV-1.pdf"]); // binary: line ends unchanged
        var commands = server.Commands.ToList();
        Assert.True(commands.IndexOf("AUTH TLS") < commands.FindIndex(c => c.StartsWith("USER", StringComparison.Ordinal))); // the login only over TLS
        Assert.Contains("PROT P", commands);
        Assert.DoesNotContain("CCC", commands);
        Assert.Contains($"STOR /in/{Temp}", commands);
        Assert.Single(commands, c => c.StartsWith("RNTO", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_certificate_that_is_not_the_pinned_one_stops_before_the_login()
    {
        await using var server = new ScriptedFtpsServer();

        AssertKnown(await UploadAsync(server, thumbprint: new string('A', 64)), "ftps.certificate_mismatch", retryable: false);

        Assert.DoesNotContain(server.Commands, c => c.StartsWith("USER", StringComparison.Ordinal));
        Assert.Empty(server.Files);
    }

    [Theory]
    [InlineData("INV-1.pdf")]
    [InlineData("inv-1.PDF")] // the same file on a Windows server
    public async Task A_name_already_taken_stops_before_anything_is_written(string existing)
    {
        await using var server = new ScriptedFtpsServer();
        server.Files[existing] = Old;

        AssertKnown(await UploadAsync(server), "ftps.file_exists", retryable: false);

        Assert.Equal(Old, server.Files[existing]);
        Assert.DoesNotContain(server.Commands, c => c.StartsWith("STOR", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_file_that_appears_while_writing_is_not_replaced()
    {
        await using var server = new ScriptedFtpsServer(); // this server would replace silently
        server.Stored = () => server.Files["INV-1.pdf"] = Old;

        AssertKnown(await UploadAsync(server), "ftps.file_exists", retryable: false);

        Assert.Equal(["INV-1.pdf"], Names(server));
        Assert.Equal(Old, server.Files["INV-1.pdf"]);
    }

    [Theory]
    [InlineData(false)] // the server replaces the file itself
    [InlineData(true)] // it refuses: the old file is moved aside, then deleted
    public async Task Overwrite_replaces_the_old_file_and_leaves_nothing_else(bool refusesToReplace)
    {
        await using var server = new ScriptedFtpsServer { RefusesToReplace = refusesToReplace };
        server.Files["INV-1.pdf"] = Old;

        var result = await UploadAsync(server, overwrite: true);

        Assert.True(result.Ok, result.Code);
        Assert.True(result.Replaced);
        Assert.Equal(["INV-1.pdf"], Names(server));
        Assert.Equal(Content, server.Files["INV-1.pdf"]);
    }

    [Fact]
    public async Task The_old_file_is_moved_back_when_the_new_one_cant_be_put_in_place()
    {
        await using var server = new ScriptedFtpsServer { RefusesToReplace = true, OnRename = n => n == 3 ? "553 no" : null };
        server.Files["INV-1.pdf"] = Old;

        AssertKnown(await UploadAsync(server, overwrite: true), "ftps.write_failed", retryable: false);

        Assert.Equal(["INV-1.pdf"], Names(server));
        Assert.Equal(Old, server.Files["INV-1.pdf"]);
    }

    [Fact]
    public async Task A_refused_rename_is_a_known_failure_and_the_temporary_file_is_removed()
    {
        await using var server = new ScriptedFtpsServer { OnRename = _ => "550 no" };

        AssertKnown(await UploadAsync(server), "ftps.write_failed", retryable: false);

        Assert.Empty(server.Files);
    }

    [Theory]
    [InlineData("drop")]
    [InlineData("rename+drop")]
    [InlineData("421 closing")]
    public async Task A_rename_without_a_clear_answer_is_an_unknown_outcome(string answer)
    {
        await using var server = new ScriptedFtpsServer { OnRename = _ => answer };

        var result = await UploadAsync(server);

        Assert.Equal(("ftps.outcome_unknown", true, false), (result.Code, result.OutcomeUnknown, result.Retryable));
        Assert.Single(server.Commands, c => c.StartsWith("RNTO", StringComparison.Ordinal)); // never sent twice
    }

    [Fact]
    public async Task A_wrong_or_missing_size_never_reaches_the_final_name()
    {
        await using (var wrong = new ScriptedFtpsServer { Size = s => s + 1 })
        {
            AssertKnown(await UploadAsync(wrong), "ftps.size_mismatch", retryable: true);
            Assert.Empty(wrong.Files);
        }

        await using var none = new ScriptedFtpsServer { Size = _ => null };
        AssertKnown(await UploadAsync(none), "ftps.size_unavailable", retryable: false);
        Assert.Empty(none.Files);
    }

    [Fact]
    public async Task Trouble_before_the_rename_can_be_retried()
    {
        await using (var refusing = new ScriptedFtpsServer { RefusesDataConnections = true })
        {
            AssertKnown(await UploadAsync(refusing), "ftps.data_connection_refused", retryable: true);
        }

        await using var dropping = new ScriptedFtpsServer { DropsOnStore = true };
        var result = await UploadAsync(dropping);
        Assert.False(result.Ok);
        Assert.True(result.Retryable, result.Code);
        Assert.False(result.OutcomeUnknown);
        Assert.Empty(dropping.Files);
    }

    [Fact]
    public async Task A_missing_folder_is_said_so_without_the_servers_text()
    {
        await using var server = new ScriptedFtpsServer();

        AssertKnown(await UploadAsync(server, folder: "/elsewhere"), "ftps.folder_not_found", retryable: false);

        Assert.Empty(server.Files);
    }
}
