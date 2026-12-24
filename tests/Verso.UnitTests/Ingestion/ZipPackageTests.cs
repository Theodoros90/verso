using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Verso.Application.Ingestion;
using Verso.Application.Uploads;

namespace Verso.UnitTests.Ingestion;

/// <summary>ADR 0072: reading ZIPs in memory, the limits against zip bombs and attack names, and turning a ZIP into runs.</summary>
public sealed class ZipPackageTests
{
    private const long OneMb = 1024 * 1024;

    internal static byte[] Zip(params (string Name, byte[] Content)[] entries) => Zip(CompressionLevel.Optimal, entries);

    internal static byte[] Zip(CompressionLevel level, params (string Name, byte[] Content)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name, level);
                using var stream = entry.Open();
                stream.Write(content);
            }
        }

        return buffer.ToArray();
    }

    private static byte[] Text(string s) => Encoding.UTF8.GetBytes(s);

    [Fact]
    public void Reads_stored_and_deflated_files_in_order_with_folders_flattened()
    {
        var stored = Zip(CompressionLevel.NoCompression, ("a.json", Text("""{"n":1}""")));
        var (entries, problem) = ZipPackage.Unpack(Zip(("in/2026/b.csv", Text("x,y\n1,2")), ("a.json", Text("""{"n":1}"""))), new ZipLimits(OneMb));
        Assert.Null(problem);
        Assert.NotNull(entries);
        Assert.Equal(["b.csv", "a.json"], entries.Select(e => e.Name));
        Assert.Equal([1, 2], entries.Select(e => e.Number));
        Assert.Equal("x,y\n1,2", Encoding.UTF8.GetString(entries[0].Content));
        Assert.Equal(64, entries[0].Sha256.Length);

        Assert.Single(ZipPackage.Unpack(stored, new ZipLimits(OneMb)).Entries!);
    }

    [Fact]
    public void Junk_and_folder_entries_are_skipped_and_repeated_names_numbered()
    {
        var zip = Zip(("docs/", []), ("__MACOSX/._a.pdf", Text("junk")), (".DS_Store", Text("junk")), ("x/Thumbs.db", Text("junk")),
            ("one/a.pdf", Text("%PDF-1")), ("two/a.pdf", Text("%PDF-2")), ("two/A.pdf", Text("%PDF-3")));
        var (entries, problem) = ZipPackage.Unpack(zip, new ZipLimits(OneMb));
        Assert.Null(problem);
        Assert.Equal(["a.pdf", "a (2).pdf", "A (3).pdf"], entries!.Select(e => e.Name));
    }

    [Theory]
    [InlineData("../evil.json")]
    [InlineData("in/../../evil.json")]
    [InlineData("/etc/evil.json")]
    [InlineData("\\evil.json")]
    [InlineData("C:/evil.json")]
    [InlineData("a\u0001.json")]
    public void An_attack_name_refuses_the_whole_zip(string name)
    {
        var (entries, problem) = ZipPackage.Unpack(Zip(("good.json", Text("{}")), (name, Text("{}"))), new ZipLimits(OneMb));
        Assert.Null(entries);
        Assert.Equal("zip.entry_name", problem!.Code);
        Assert.DoesNotContain("evil", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_name_over_260_characters_is_refused()
    {
        var (_, problem) = ZipPackage.Unpack(Zip((new string('a', 261) + ".json", Text("{}"))), new ZipLimits(OneMb));
        Assert.Equal("zip.entry_name", problem!.Code);
    }

    [Fact]
    public void An_encrypted_zip_is_refused()
    {
        var zip = Zip(("a.json", Text("{}")));
        SetFlag(zip, 0x01); // general-purpose bit 0: encrypted
        var (entries, problem) = ZipPackage.Unpack(zip, new ZipLimits(OneMb));
        Assert.Null(entries);
        Assert.Equal("zip.encrypted", problem!.Code);
    }

    [Fact]
    public void An_unknown_compression_method_or_a_damaged_zip_is_unreadable()
    {
        var zip = Zip(("a.json", Text("""{"a":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"}""")));
        SetMethod(zip, 14); // LZMA
        Assert.Equal("zip.unreadable", ZipPackage.Unpack(zip, new ZipLimits(OneMb)).Problem!.Code);

        var truncated = Zip(("a.json", Text("{}")))[..^10]; // central directory cut off
        Assert.Equal("zip.unreadable", ZipPackage.Unpack(truncated, new ZipLimits(OneMb)).Problem!.Code);
        Assert.Equal("zip.unreadable", ZipPackage.Unpack(Text("not a zip"), new ZipLimits(OneMb)).Problem!.Code);
    }

    [Fact]
    public void An_empty_zip_or_one_of_junk_only_has_no_entries()
    {
        Assert.Equal("zip.no_entries", ZipPackage.Unpack(Zip(), new ZipLimits(OneMb)).Problem!.Code);
        Assert.Equal("zip.no_entries", ZipPackage.Unpack(Zip(("__MACOSX/x", Text("j")), ("dir/", [])), new ZipLimits(OneMb)).Problem!.Code);
    }

    [Fact]
    public void Too_many_entries_are_refused()
    {
        var zip = Zip([.. Enumerable.Range(1, 4).Select(i => ($"{i}.json", Text("{}")))]);
        Assert.Equal("zip.too_many_entries", ZipPackage.Unpack(zip, new ZipLimits(OneMb, MaxEntries: 3)).Problem!.Code);
        Assert.Null(ZipPackage.Unpack(zip, new ZipLimits(OneMb, MaxEntries: 4)).Problem);
    }

    [Fact]
    public void A_bomb_is_stopped_at_the_limits_whatever_sizes_it_declares()
    {
        // One entry of 5 MB of zeros compresses to a few KB: over the per-file limit.
        var big = Zip(("zeros.txt", new byte[5 * OneMb]));
        Assert.True(big.Length < 64 * 1024);
        var (entries, problem) = ZipPackage.Unpack(big, new ZipLimits(OneMb, MaxRatio: 100_000));
        Assert.Null(entries);
        Assert.Equal("zip.entry_too_large", problem!.Code);
        Assert.Equal("zip.too_large", ZipPackage.Unpack(big, new ZipLimits(10 * OneMb)).Problem!.Code); // the 100:1 ratio stops it first

        // Three entries each within the per-file limit, together far more than 100 times the ZIP's size.
        var many = Zip(("a.txt", new byte[OneMb]), ("b.txt", new byte[OneMb]), ("c.txt", new byte[OneMb]));
        Assert.Equal("zip.too_large", ZipPackage.Unpack(many, new ZipLimits(2 * OneMb)).Problem!.Code);

        // And the absolute ceiling.
        var normal = Zip(("a.json", Text(new string(' ', 1000) + "{}")), ("b.json", Text(new string(' ', 1000) + "{}")));
        Assert.Equal("zip.too_large", ZipPackage.Unpack(normal, new ZipLimits(OneMb, MaxTotalBytes: 1500)).Problem!.Code);
    }

    [Fact]
    public void Prepare_gives_each_file_its_data_with_the_zip_field()
    {
        var zip = Zip(("a.json", Text("""{"invoice":{"number":"A-1"},"zip":"theirs"}""")), ("b.csv", Text("x\n1")));
        var (runs, problem) = ZipInput.Prepare("batch.zip", zip, new ZipSettings(true, false), OneMb, DataOf);
        Assert.Null(problem);
        using (runs)
        {
            Assert.Equal(2, runs!.Runs.Count);
            var first = runs.Runs[0].Data.RootElement;
            Assert.Equal("A-1", first.GetProperty("invoice").GetProperty("number").GetString());
            var info = first.GetProperty("zip");
            Assert.Equal("batch.zip", info.GetProperty("name").GetString());
            Assert.Equal("a.json", info.GetProperty("entry").GetString());
            Assert.Equal(1, info.GetProperty("number").GetInt32());
            Assert.Equal(2, info.GetProperty("of").GetInt32());
            Assert.Equal("x\n1", runs.Runs[1].Data.RootElement.GetProperty("content").GetString());
        }
    }

    [Fact]
    public void Prepare_refuses_the_zip_for_one_bad_file_unless_bad_files_are_skipped()
    {
        var zip = Zip(("a.json", Text("{}")), ("notes.docx", Text("PK")), ("inner.zip", Zip(("c.json", Text("{}")))), ("b.json", Text("{}")));
        var (refused, problem) = ZipInput.Prepare("batch.zip", zip, new ZipSettings(true, false), OneMb, DataOf);
        Assert.Null(refused);
        Assert.Equal("zip.entry_refused", problem!.Code);
        Assert.Contains("File 2", problem.Message, StringComparison.Ordinal);

        var (runs, none) = ZipInput.Prepare("batch.zip", zip, new ZipSettings(true, true), OneMb, DataOf);
        Assert.Null(none);
        using (runs)
        {
            Assert.Equal(2, runs!.Runs.Count);
            Assert.Equal(2, runs.Skipped);
            Assert.Equal([1, 2], runs.Runs.Select(r => r.Data.RootElement.GetProperty("zip").GetProperty("number").GetInt32()));
            Assert.Equal("b.json", runs.Runs[1].Data.RootElement.GetProperty("zip").GetProperty("entry").GetString());
        }

        var (_, nothing) = ZipInput.Prepare("x.zip", Zip(("notes.docx", Text("x"))), new ZipSettings(true, true), OneMb, DataOf);
        Assert.Equal("zip.no_entries", nothing!.Code);
    }

    [Fact]
    public void Prepare_refuses_a_file_whose_data_is_over_the_run_data_limit_before_any_run()
    {
        var random = new Random(72);
        var letters = new char[Application.Executions.ExecutionService.MaxDataChars];
        for (var i = 0; i < letters.Length; i++)
        {
            letters[i] = (char)('a' + random.Next(26)); // hardly compressible, so the ZIP stays within the 100:1 ratio
        }

        var huge = Text("x\n" + new string(letters));
        var (runs, problem) = ZipInput.Prepare("x.zip", Zip(("a.json", Text("{}")), ("b.csv", huge)), new ZipSettings(true, false), 10 * OneMb, DataOf);
        Assert.Null(runs);
        Assert.Contains("file.data_refused", problem!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Entry_keys_are_stable_and_distinct()
    {
        Assert.Equal(ZipInput.EntryKey("sftp:", "sftp:abc", 1), ZipInput.EntryKey("sftp:", "sftp:abc", 1));
        Assert.NotEqual(ZipInput.EntryKey("sftp:", "sftp:abc", 1), ZipInput.EntryKey("sftp:", "sftp:abc", 2));
        Assert.Equal(5 + 32, ZipInput.EntryKey("sftp:", "sftp:abc", 1).Length);
    }

    [Fact]
    public void Settings_default_to_refuse()
    {
        using var empty = JsonDocument.Parse("{}");
        Assert.Equal(ZipSettings.Off, ZipSettings.Parse(empty.RootElement));
        using var set = JsonDocument.Parse("""{"zip":"unpack","zipBadEntries":"skip"}""");
        Assert.Equal(new ZipSettings(true, true), ZipSettings.Parse(set.RootElement));
    }

    [Fact]
    public void Upload_rules_accept_zip_only_with_other_types_and_check_its_start()
    {
        Assert.NotNull(UploadRules.ValidateAccept("ZIP"));
        Assert.Null(UploadRules.ValidateAccept("ZIP, PDF"));
        var types = UploadRules.ParseAccept("ZIP, PDF");
        Assert.True(UploadRules.AcceptsZip(types));
        Assert.Equal([".pdf"], UploadRules.InsideZip(types).Select(t => t.Extension));
        Assert.Null(UploadRules.Check("a.zip", Zip(("a.pdf", Text("%PDF-1"))), types));
        Assert.Equal("upload.empty", UploadRules.Check("a.zip", Zip(), types)!.Code);
        Assert.Equal("upload.content_mismatch", UploadRules.Check("a.zip", Text("%PDF-1"), types)!.Code);
        Assert.Equal("upload.type_not_allowed", UploadRules.Check("a.zip", Zip(("a.pdf", Text("%PDF-1"))), UploadRules.ParseAccept("PDF"))!.Code);
    }

    /// <summary>A small stand-in for the inputs' own reader: a JSON object, CSV as text, anything else refused.</summary>
    private static (JsonDocument? Data, string? Reason) DataOf(string name, byte[] content)
    {
        if (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            var document = JsonDocument.Parse(content);
            return document.RootElement.ValueKind == JsonValueKind.Object ? (document, null) : (null, "file.invalid_json");
        }

        return name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
            ? (JsonDocument.Parse(JsonSerializer.Serialize(new { content = Encoding.UTF8.GetString(content) })), null)
            : (null, "file.unsupported_type");
    }

    /// <summary>Sets general-purpose flag bits on every local and central directory header.</summary>
    internal static void SetFlag(byte[] zip, ushort flag)
    {
        Patch(zip, [0x50, 0x4B, 0x03, 0x04], 6, current => (ushort)(current | flag));
        Patch(zip, [0x50, 0x4B, 0x01, 0x02], 8, current => (ushort)(current | flag));
    }

    private static void SetMethod(byte[] zip, ushort method)
    {
        Patch(zip, [0x50, 0x4B, 0x03, 0x04], 8, _ => method);
        Patch(zip, [0x50, 0x4B, 0x01, 0x02], 10, _ => method);
    }

    private static void Patch(byte[] zip, byte[] signature, int offset, Func<ushort, ushort> change)
    {
        for (var i = 0; i + 4 <= zip.Length; i++)
        {
            if (zip.AsSpan(i, 4).SequenceEqual(signature))
            {
                var current = (ushort)(zip[i + offset] | (zip[i + offset + 1] << 8));
                var updated = change(current);
                zip[i + offset] = (byte)updated;
                zip[i + offset + 1] = (byte)(updated >> 8);
            }
        }
    }
}
