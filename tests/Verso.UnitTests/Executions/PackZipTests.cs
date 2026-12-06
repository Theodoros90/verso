using System.IO.Compression;
using System.Text;
using Verso.Application.Documents;
using Verso.Application.Executions;
using Verso.Domain.Documents;

namespace Verso.UnitTests.Executions;

public sealed class PackZipTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 9, 30, 0, TimeSpan.Zero);

    private static List<(string Name, string Text)> Read(byte[] zip)
    {
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        return archive.Entries.Select(e =>
        {
            using var reader = new StreamReader(e.Open(), Encoding.UTF8);
            return (e.FullName, reader.ReadToEnd());
        }).ToList();
    }

    [Fact]
    public void Build_PutsEveryPartInOrder_UnderItsFileName()
    {
        var zip = PackZip.Build([new PackPart("a.pdf", "A"u8.ToArray()), new PackPart("b.docx", "B"u8.ToArray())], Now);

        Assert.Equal([("a.pdf", "A"), ("b.docx", "B")], Read(zip));
    }

    [Fact]
    public void Build_NumbersARepeatedName_IgnoringCase()
    {
        var zip = PackZip.Build(
            [new PackPart("pack.pdf", "1"u8.ToArray()), new PackPart("PACK.pdf", "2"u8.ToArray()), new PackPart("pack.pdf", "3"u8.ToArray()), new PackPart("notes", "4"u8.ToArray()), new PackPart("notes", "5"u8.ToArray())],
            Now);

        Assert.Equal(["pack.pdf", "PACK (2).pdf", "pack (3).pdf", "notes", "notes (2)"], Read(zip).Select(e => e.Name));
    }

    [Fact]
    public void Build_KeepsEntryNamesFlat_EvenForANameWithSlashes()
    {
        var zip = PackZip.Build([new PackPart("../evil/x.pdf", "X"u8.ToArray()), new PackPart(@"..\y.pdf", "Y"u8.ToArray())], Now);

        Assert.All(Read(zip), e => Assert.DoesNotContain('/', e.Name));
        Assert.All(Read(zip), e => Assert.DoesNotContain('\\', e.Name));
    }

    [Fact]
    public void Build_StampsEntriesWithTheGivenTime()
    {
        var zip = PackZip.Build([new PackPart("a.pdf", "A"u8.ToArray())], Now);

        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        Assert.Equal(Now.UtcDateTime, archive.Entries[0].LastWriteTime.UtcDateTime);
    }

    [Fact]
    public void ZipDocuments_HaveTheirOwnContentTypeAndExtension()
    {
        Assert.Equal("application/zip", Document.ZipContentType);
        Assert.Equal(".zip", DocumentNames.ExtensionFor(Document.ZipContentType));
        Assert.Equal("INV-1-pack.zip", DocumentNames.FileName("INV-1-pack.zip", DocumentNames.Zip));
    }
}
