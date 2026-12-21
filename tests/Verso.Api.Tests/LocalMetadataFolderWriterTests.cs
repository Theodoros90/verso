using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Options;
using Verso.Application.Executions;
using Verso.Infrastructure.Ingestion;

namespace Verso.Api.Tests;

/// <summary>
/// The local metadata writer (ADR 0046) on a real temporary folder: temporary file then rename, no leftovers, fail versus overwrite, a sub-folder that
/// must exist and stay inside the location, a junction out of the location refused, and messages that never hold a path.
/// </summary>
public sealed class LocalMetadataFolderWriterTests : IDisposable
{
    private const string Temp = ".verso-0123456789abcdef0123456789abcdef.part";
    private readonly string _outside = Directory.CreateTempSubdirectory("verso-outside-").FullName;
    private readonly string _root = Directory.CreateTempSubdirectory("verso-location-").FullName;

    public void Dispose()
    {
        foreach (var dir in Directory.GetDirectories(_root, "*", SearchOption.AllDirectories).Where(d => new DirectoryInfo(d).LinkTarget is not null || new DirectoryInfo(d).Attributes.HasFlag(FileAttributes.ReparsePoint)))
        {
            Directory.Delete(dir); // removes the junction itself, never what it points to
        }

        Directory.Delete(_root, recursive: true);
        Directory.Delete(_outside, recursive: true);
    }

    private LocalMetadataFolderWriter Writer(string? path = null)
    {
        var options = new FileOutputOptions();
        options.Locations["dms-inbox"] = new FileOutputLocation { Name = "DMS", Path = path ?? _root };
        return new LocalMetadataFolderWriter(Options.Create(options));
    }

    private static MetadataFileWrite Write(string subFolder = "", string fileName = "INV-1.xml", bool overwrite = false, string location = "dms-inbox", string content = "<a/>") =>
        new(location, subFolder, fileName, Temp, Encoding.UTF8.GetBytes(content), overwrite);

    private static string[] Names(string dir) => [.. Directory.GetFileSystemEntries(dir).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task Writes_the_file_and_leaves_no_temporary_file()
    {
        var replaced = await Writer().WriteAsync(Write(), CancellationToken.None);

        Assert.False(replaced);
        Assert.Equal(["INV-1.xml"], Names(_root));
        Assert.Equal("<a/>", await File.ReadAllTextAsync(Path.Combine(_root, "INV-1.xml")));
    }

    [Fact]
    public async Task Writes_an_empty_trigger_file()
    {
        // ADR 0046 addendum 1: a plain-text step with an empty template writes a zero-byte file, such as INV-1.ok.
        await Writer().WriteAsync(Write(fileName: "INV-1.ok", content: ""), CancellationToken.None);

        Assert.Equal(["INV-1.ok"], Names(_root));
        Assert.Equal(0, new FileInfo(Path.Combine(_root, "INV-1.ok")).Length);
    }

    [Fact]
    public async Task Writes_into_an_existing_sub_folder()
    {
        Directory.CreateDirectory(Path.Combine(_root, "invoices", "2026"));

        await Writer().WriteAsync(Write("invoices/2026"), CancellationToken.None);

        Assert.Equal(["INV-1.xml"], Names(Path.Combine(_root, "invoices", "2026")));
        Assert.DoesNotContain("INV-1.xml", Names(Path.Combine(_root, "invoices"))); // not in the parent folder
    }

    [Fact]
    public async Task An_existing_file_is_kept_unless_the_step_says_overwrite()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "INV-1.xml"), "old");

        var failure = await Assert.ThrowsAsync<MetadataFileException>(() => Writer().WriteAsync(Write(), CancellationToken.None));

        Assert.Equal("file.exists", failure.Code);
        Assert.False(failure.OutcomeUnknown);
        Assert.Equal("old", await File.ReadAllTextAsync(Path.Combine(_root, "INV-1.xml")));
        Assert.Equal(["INV-1.xml"], Names(_root)); // the temporary file is gone

        var replaced = await Writer().WriteAsync(Write(overwrite: true), CancellationToken.None);

        Assert.True(replaced);
        Assert.Equal("<a/>", await File.ReadAllTextAsync(Path.Combine(_root, "INV-1.xml")));
        Assert.Equal(["INV-1.xml"], Names(_root));
    }

    [Fact]
    public async Task A_retry_reuses_its_own_temporary_file()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, Temp), "half");

        await Writer().WriteAsync(Write(), CancellationToken.None);

        Assert.Equal(["INV-1.xml"], Names(_root));
    }

    [Fact]
    public async Task An_unknown_location_is_refused_without_naming_a_path()
    {
        var failure = await Assert.ThrowsAsync<MetadataFileException>(() => Writer().WriteAsync(Write(location: "other"), CancellationToken.None));

        Assert.Equal("file.location_unknown", failure.Code);
        Assert.False(failure.Retryable);
        Assert.DoesNotContain(_root, failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_missing_location_or_sub_folder_is_not_created()
    {
        var gone = Path.Combine(_root, "gone");
        var location = await Assert.ThrowsAsync<MetadataFileException>(() => Writer(gone).WriteAsync(Write(), CancellationToken.None));
        Assert.Equal("file.folder_not_found", location.Code);
        Assert.False(location.Retryable);
        Assert.DoesNotContain(_root, location.Message, StringComparison.OrdinalIgnoreCase);

        var sub = await Assert.ThrowsAsync<MetadataFileException>(() => Writer().WriteAsync(Write("nope/deeper"), CancellationToken.None));
        Assert.Equal("file.folder_not_found", sub.Code);
        Assert.False(Directory.Exists(Path.Combine(_root, "nope")));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("a/../..")]
    [InlineData("/etc")]
    [InlineData("C:/Windows")]
    [InlineData("..\\x")]
    public async Task A_sub_folder_that_leaves_the_location_is_refused(string subFolder)
    {
        var failure = await Assert.ThrowsAsync<MetadataFileException>(() => Writer().WriteAsync(Write(subFolder), CancellationToken.None));

        Assert.Equal("file.path_not_allowed", failure.Code);
        Assert.Empty(Names(_outside));
    }

    [Theory]
    [InlineData("../x.xml")]
    [InlineData("sub/x.xml")]
    [InlineData("..xml")]
    [InlineData(".hidden.xml")]
    public async Task A_file_name_with_a_path_is_refused(string fileName)
    {
        var failure = await Assert.ThrowsAsync<MetadataFileException>(() => Writer().WriteAsync(Write(fileName: fileName), CancellationToken.None));

        Assert.Equal("file.path_not_allowed", failure.Code);
        Assert.Empty(Names(_root));
    }

    [Fact]
    public async Task A_junction_below_the_location_is_refused_even_when_it_points_outside()
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(Path.Combine(_root, "link"), _outside);
        }
        else
        {
            // A junction needs no administrator rights, unlike a symbolic link.
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(_root, "link")}\" \"{_outside}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!;
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
        }

        var failure = await Assert.ThrowsAsync<MetadataFileException>(() => Writer().WriteAsync(Write("link"), CancellationToken.None));

        Assert.Equal("file.path_not_allowed", failure.Code);
        Assert.Empty(Names(_outside));
    }
}
