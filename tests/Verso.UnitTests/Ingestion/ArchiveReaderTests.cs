using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Verso.Application.Ingestion;
using Verso.Application.Uploads;
using Verso.Archives;
using Verso.TestFixtures;

namespace Verso.UnitTests.Ingestion;

/// <summary>
/// ADR 0072 addendum 1: 7z and RAR archives read with SharpCompress by the rules of a ZIP. 7z files are fixtures made with 7-Zip
/// (tests/fixtures/archives/README.md); RAR files are written by <see cref="RarBuilder"/>.
/// </summary>
public sealed class ArchiveReaderTests
{
    private const long OneMb = 1024 * 1024;

    private static readonly SharpCompressArchiveReader Reader = new();

    private static readonly byte[] Csv = Text("id,amount\n1,10.50\n2,20.00\n");
    private static readonly byte[] Json = Text("""{"invoice":{"number":"INV-7"}}""");

    private static byte[] Text(string s) => Encoding.UTF8.GetBytes(s);

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "archives", name));

    private static (IReadOnlyList<ZipEntryFile>? Entries, ZipProblem? Problem) Unpack(ArchiveFormat format, byte[] content, ZipLimits? limits = null) =>
        ArchivePackage.Unpack(format, content, limits ?? new ZipLimits(OneMb), Reader);

    [Theory]
    [InlineData("stored.7z")]
    [InlineData("ppmd.7z")]
    [InlineData("bzip2.7z")]
    [InlineData("deflate.7z")]
    public void Reads_a_7z_with_each_method_folders_flattened(string fixture)
    {
        var (entries, problem) = Unpack(ArchiveFormat.SevenZip, Fixture(fixture));

        Assert.Null(problem);
        Assert.NotNull(entries);
        Assert.Equal(["a.csv", "b.json"], entries.Select(e => e.Name));
        Assert.Equal(Csv, entries[0].Content);
        Assert.Equal(Json, entries[1].Content);
        Assert.Equal([1, 2], entries.Select(e => e.Number));
    }

    [Fact]
    public void Reads_a_solid_7z_in_order()
    {
        var (entries, problem) = Unpack(ArchiveFormat.SevenZip, Fixture("lzma2-solid.7z"));

        Assert.Null(problem);
        Assert.NotNull(entries);
        Assert.Equal(["a.csv", "c.txt", "b.json"], entries.Select(e => e.Name));
        Assert.Equal(3000, entries[1].Content.Length);
    }

    [Theory]
    [InlineData("encrypted-files.7z")]
    [InlineData("encrypted-names.7z")]
    public void An_encrypted_7z_is_refused(string fixture)
    {
        var (entries, problem) = Unpack(ArchiveFormat.SevenZip, Fixture(fixture));

        Assert.Null(entries);
        Assert.Equal("zip.encrypted", problem!.Code);
    }

    [Fact]
    public void A_7z_of_folders_only_has_no_entries()
    {
        Assert.Equal("zip.no_entries", Unpack(ArchiveFormat.SevenZip, Fixture("folders-only.7z")).Problem!.Code);
    }

    [Fact]
    public void A_7z_bomb_is_stopped_by_the_entry_limit_and_by_the_ratio()
    {
        var bomb = Fixture("zeros.7z"); // 2 MiB of zeros in about 500 bytes

        Assert.Equal("zip.entry_too_large", Unpack(ArchiveFormat.SevenZip, bomb, new ZipLimits(OneMb, MaxRatio: 1_000_000)).Problem!.Code);
        Assert.Equal("zip.too_large", Unpack(ArchiveFormat.SevenZip, bomb, new ZipLimits(10 * OneMb)).Problem!.Code); // over 100 × its size
        Assert.Equal("zip.too_large", Unpack(ArchiveFormat.SevenZip, bomb, new ZipLimits(10 * OneMb, MaxTotalBytes: OneMb, MaxRatio: 1_000_000)).Problem!.Code);
    }

    [Fact]
    public void Junk_in_a_solid_7z_is_read_and_counted_against_the_total()
    {
        var (entries, problem) = Unpack(ArchiveFormat.SevenZip, Fixture("solid-junk.7z"), new ZipLimits(10 * OneMb, MaxTotalBytes: OneMb, MaxRatio: 1_000_000));

        Assert.Null(entries);
        Assert.Equal("zip.too_large", problem!.Code); // the 2 MiB .DS_Store is never kept, but it is decompressed
        var (kept, ok) = Unpack(ArchiveFormat.SevenZip, Fixture("solid-junk.7z"), new ZipLimits(10 * OneMb, MaxRatio: 1_000_000));
        Assert.Null(ok);
        Assert.Equal(["a.csv"], kept!.Select(e => e.Name));
    }

    [Fact]
    public void A_7z_whose_header_declares_a_next_header_outside_the_file_or_over_1_MB_is_refused_before_SharpCompress()
    {
        var good = Fixture("stored.7z");
        Assert.True(SevenZipGuard.HeaderIsSane(good));

        var huge = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt64LittleEndian(huge.AsSpan(20, 8), 0x7FFF_FFFF_FFFF); // GHSA-7JCQ-G98G-83V5
        Assert.False(SevenZipGuard.HeaderIsSane(huge));
        Assert.Equal("zip.unreadable", Unpack(ArchiveFormat.SevenZip, huge).Problem!.Code);

        var beyond = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt64LittleEndian(beyond.AsSpan(12, 8), (ulong)good.Length);
        Assert.False(SevenZipGuard.HeaderIsSane(beyond));

        var big = new byte[SevenZipGuard.SignatureHeaderBytes + (2 * OneMb)];
        good.AsSpan(0, 12).CopyTo(big);
        BinaryPrimitives.WriteUInt64LittleEndian(big.AsSpan(20, 8), (ulong)(SevenZipGuard.MaxNextHeaderBytes + 1)); // inside the file, but over 1 MB
        Assert.False(SevenZipGuard.HeaderIsSane(big));
        Assert.False(SevenZipGuard.HeaderIsSane(good.AsSpan(0, 20)));
    }

    [Fact]
    public void A_truncated_or_mislabelled_7z_is_unreadable()
    {
        var good = Fixture("lzma2-solid.7z");
        Assert.Equal("zip.unreadable", Unpack(ArchiveFormat.SevenZip, good[..(good.Length - 40)]).Problem!.Code);
        Assert.Equal("zip.unreadable", Unpack(ArchiveFormat.SevenZip, RarBuilder.Rar5(("a.csv", Csv))).Problem!.Code);
        Assert.Equal("zip.unreadable", Unpack(ArchiveFormat.Rar, good).Problem!.Code);
    }

    public static TheoryData<string> RarVersions => new() { "rar4", "rar5" };

    private static byte[] Rar(string version, params (string Name, byte[] Data)[] files) =>
        version == "rar4" ? RarBuilder.Rar4(files) : RarBuilder.Rar5(files);

    [Theory]
    [MemberData(nameof(RarVersions))]
    public void Reads_a_rar_with_folders_flattened_junk_skipped_and_names_numbered(string version)
    {
        var rar = Rar(version, ("docs/a.csv", Csv), ("__MACOSX/a.csv", Csv), ("Thumbs.db", [1]), ("other/a.csv", Json), ("b.json", Json));

        var (entries, problem) = Unpack(ArchiveFormat.Rar, rar);

        Assert.Null(problem);
        Assert.NotNull(entries);
        Assert.Equal(["a.csv", "a (2).csv", "b.json"], entries.Select(e => e.Name));
        Assert.Equal(Csv, entries[0].Content);
        Assert.Equal(Json, entries[1].Content);
    }

    [Theory]
    [InlineData("rar4", "../evil.json")]
    [InlineData("rar4", "in/../../evil.json")]
    [InlineData("rar5", "../evil.json")]
    [InlineData("rar5", "C:/evil.json")]
    [InlineData("rar5", "/etc/evil.json")]
    [InlineData("rar5", "a\u0001.json")]
    public void An_attack_name_in_a_rar_refuses_it(string version, string name)
    {
        var (entries, problem) = Unpack(ArchiveFormat.Rar, Rar(version, ("a.csv", Csv), (name, Json)));

        Assert.Null(entries);
        Assert.Equal("zip.entry_name", problem!.Code);
        Assert.DoesNotContain("evil", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_encrypted_rar_file_or_encrypted_rar_headers_are_refused()
    {
        Assert.Equal("zip.encrypted", Unpack(ArchiveFormat.Rar, RarBuilder.Rar4(0, ("a.csv", Csv, RarBuilder.Rar4Encrypted))).Problem!.Code);
        Assert.Equal("zip.encrypted", Unpack(ArchiveFormat.Rar, RarBuilder.Rar4(RarBuilder.Rar4HeadersEncrypted, ("a.csv", Csv, 0))).Problem!.Code);
    }

    [Fact]
    public void A_rar_split_into_volumes_is_refused()
    {
        var rar4 = RarBuilder.Rar4(RarBuilder.Rar4Volume | RarBuilder.Rar4FirstVolume, ("a.csv", Csv, RarBuilder.Rar4SplitAfter));
        var rar5 = RarBuilder.Rar5(RarBuilder.Rar5Volume, ("a.csv", Csv, RarBuilder.Rar5SplitAfter));
        var rar5Whole = RarBuilder.Rar5(RarBuilder.Rar5Volume, ("a.csv", Csv, 0)); // one volume of several, even with whole files in it

        Assert.Equal("zip.multi_volume", Unpack(ArchiveFormat.Rar, rar4).Problem!.Code);
        Assert.Equal("zip.multi_volume", Unpack(ArchiveFormat.Rar, rar5).Problem!.Code);
        Assert.Equal("zip.multi_volume", Unpack(ArchiveFormat.Rar, rar5Whole).Problem!.Code);
    }

    [Fact]
    public void Rar_limits_are_counted_while_reading()
    {
        var many = RarBuilder.Rar5([.. Enumerable.Range(1, 101).Select(i => ($"f{i}.csv", Csv))]);
        Assert.Equal("zip.too_many_entries", Unpack(ArchiveFormat.Rar, many).Problem!.Code);
        Assert.Equal(100, Unpack(ArchiveFormat.Rar, RarBuilder.Rar5([.. Enumerable.Range(1, 100).Select(i => ($"f{i}.csv", Csv))])).Entries!.Count);

        var big = RarBuilder.Rar4(("big.csv", new byte[2048]));
        Assert.Equal("zip.entry_too_large", Unpack(ArchiveFormat.Rar, big, new ZipLimits(1024)).Problem!.Code);
        Assert.Equal("zip.too_large", Unpack(ArchiveFormat.Rar, big, new ZipLimits(OneMb, MaxTotalBytes: 1024)).Problem!.Code);
    }

    [Fact]
    public void A_damaged_rar_or_one_of_nothing_is_refused()
    {
        var rar = RarBuilder.Rar5(("a.csv", Csv), ("b.json", Json));
        Assert.Equal("zip.unreadable", Unpack(ArchiveFormat.Rar, rar[..20]).Problem!.Code);
        Assert.Equal("zip.no_entries", Unpack(ArchiveFormat.Rar, RarBuilder.Rar4(("Thumbs.db", [1]))).Problem!.Code);
    }

    [Fact]
    public void Unpacking_past_the_time_limit_is_refused()
    {
        Assert.Equal("zip.timeout", Unpack(ArchiveFormat.Rar, RarBuilder.Rar5(("a.csv", Csv)), new ZipLimits(OneMb, MaxSeconds: 0)).Problem!.Code);
        Assert.Equal("zip.timeout", Unpack(ArchiveFormat.SevenZip, Fixture("stored.7z"), new ZipLimits(OneMb, MaxSeconds: 0)).Problem!.Code);
        Assert.Equal("zip.timeout", ZipPackage.Unpack(ZipPackageTests.Zip(("a.csv", Csv)), new ZipLimits(OneMb, MaxSeconds: 0)).Problem!.Code);
    }

    [Fact]
    public void Without_a_reader_only_zip_is_read()
    {
        var (_, problem) = ArchivePackage.Unpack(ArchiveFormat.SevenZip, Fixture("stored.7z"), new ZipLimits(OneMb), reader: null);
        Assert.Equal("zip.unreadable", problem!.Code);
        Assert.NotNull(ArchivePackage.Unpack(ArchiveFormat.Zip, ZipPackageTests.Zip(("a.csv", Csv)), new ZipLimits(OneMb), reader: null).Entries);
    }

    [Fact]
    public void Formats_are_known_by_extension_and_leading_bytes()
    {
        Assert.Equal(ArchiveFormat.SevenZip, ArchiveFormats.Of("Batch.7Z"));
        Assert.Equal(ArchiveFormat.Rar, ArchiveFormats.Of("batch.rar"));
        Assert.Equal(ArchiveFormat.Zip, ArchiveFormats.Of("batch.zip"));
        Assert.Null(ArchiveFormats.Of("batch.part1.r00"));
        Assert.True(ArchiveFormats.LooksLike(ArchiveFormat.SevenZip, Fixture("stored.7z")));
        Assert.True(ArchiveFormats.LooksLike(ArchiveFormat.Rar, RarBuilder.Rar4(("a.csv", Csv))));
        Assert.True(ArchiveFormats.LooksLike(ArchiveFormat.Rar, RarBuilder.Rar5(("a.csv", Csv))));
        Assert.False(ArchiveFormats.LooksLike(ArchiveFormat.Rar, Fixture("stored.7z")));
    }

    [Fact]
    public void Settings_unpack_7z_and_rar_only_when_chosen()
    {
        using var zipOnly = JsonDocument.Parse("""{"zip":"unpack"}""");
        var settings = ZipSettings.Parse(zipOnly.RootElement);
        Assert.Equal(ArchiveFormat.Zip, settings.Unpacks("a.zip"));
        Assert.Null(settings.Unpacks("a.7z"));
        Assert.Null(settings.Unpacks("a.rar"));
        Assert.Equal(["zip"], settings.FormatCodes);

        using var all = JsonDocument.Parse("""{"zip":"unpack","archiveFormats":"zip-7z-rar"}""");
        var every = ZipSettings.Parse(all.RootElement);
        Assert.Equal(ArchiveFormat.SevenZip, every.Unpacks("a.7z"));
        Assert.Equal(ArchiveFormat.Rar, every.Unpacks("a.RAR"));
        Assert.Null(every.Unpacks("a.csv"));
        Assert.Equal(["zip", "7z", "rar"], every.FormatCodes);

        using var off = JsonDocument.Parse("""{"zip":"refuse","archiveFormats":"zip-7z-rar"}""");
        Assert.Null(ZipSettings.Parse(off.RootElement).Unpacks("a.7z"));
    }

    [Fact]
    public void Prepare_reads_a_rar_with_the_format_in_the_zip_field_and_refuses_an_archive_inside()
    {
        var rar = RarBuilder.Rar5(("a.csv", Csv), ("in/b.json", Json));
        var (runs, problem) = ZipInput.Prepare("batch.rar", rar, new ZipSettings(true, false, true), OneMb, DataOf, ArchiveFormat.Rar, Reader);
        Assert.Null(problem);
        using (runs)
        {
            var info = runs!.Runs[1].Data.RootElement.GetProperty("zip");
            Assert.Equal("batch.rar", info.GetProperty("name").GetString());
            Assert.Equal("b.json", info.GetProperty("entry").GetString());
            Assert.Equal("rar", info.GetProperty("format").GetString());
        }

        var nested = RarBuilder.Rar5(("a.csv", Csv), ("inner.7z", Fixture("stored.7z")));
        var (none, refused) = ZipInput.Prepare("batch.rar", nested, new ZipSettings(true, false, true), OneMb, DataOf, ArchiveFormat.Rar, Reader);
        Assert.Null(none);
        Assert.Equal("zip.entry_refused", refused!.Code);
        Assert.Contains("file.unsupported_type", refused.Message, StringComparison.Ordinal);
        Assert.Contains("RAR archive", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Upload_rules_take_7z_and_rar_only_with_other_types_and_check_their_start()
    {
        Assert.NotNull(UploadRules.ValidateAccept("7Z"));
        Assert.NotNull(UploadRules.ValidateAccept("ZIP, 7Z, RAR"));
        Assert.Null(UploadRules.ValidateAccept("7Z, RAR, PDF"));
        var types = UploadRules.ParseAccept("7Z, RAR, PDF");
        Assert.True(UploadRules.AcceptsArchive(types, ArchiveFormat.SevenZip));
        Assert.True(UploadRules.AcceptsArchive(types, ArchiveFormat.Rar));
        Assert.False(UploadRules.AcceptsZip(types));
        Assert.Equal([".pdf"], UploadRules.InsideZip(types).Select(t => t.Extension));
        Assert.Null(UploadRules.Check("a.7z", Fixture("stored.7z"), types));
        Assert.Null(UploadRules.Check("a.rar", RarBuilder.Rar4(("a.pdf", Text("%PDF-1"))), types));
        Assert.Equal("upload.content_mismatch", UploadRules.Check("a.rar", Fixture("stored.7z"), types)!.Code);
        Assert.Equal("upload.content_mismatch", UploadRules.Check("a.7z", Text("%PDF-1"), types)!.Code);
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
}
