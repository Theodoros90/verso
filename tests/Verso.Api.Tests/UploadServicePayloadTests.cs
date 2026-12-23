using System.Text;
using Verso.Application.Documents;
using Verso.Application.Executions;
using Verso.Application.Uploads;
using Verso.Domain.Ingestion;

namespace Verso.Api.Tests;

/// <summary>
/// The run payload of an upload (ADR 0023) and the memory it takes: a text file that cannot fit the data limit is never decoded,
/// and the content checks read the bytes without building strings. Synthetic data only; no database.
/// </summary>
public sealed class UploadServicePayloadTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private const int OneMb = 1_048_576;

    private static readonly UploadType Csv = UploadRules.Types["CSV"];

    private static Upload Staged(byte[] content) =>
        Upload.Stage(Guid.NewGuid(), "customers.csv", ".csv", "text/csv", content, DocumentKeys.Sha256Hex(content), "synthetic.operator", DateTimeOffset.UtcNow);

    private static byte[] SyntheticCsv(int bytes)
    {
        var line = Encoding.UTF8.GetBytes("42,Synthetic customer,XX00SYNTHETIC\n");
        var content = new byte[bytes];
        for (var i = 0; i < bytes; i++)
        {
            content[i] = line[i % line.Length];
        }

        return content;
    }

    [Fact]
    public void A_text_file_more_than_three_times_the_data_limit_is_never_decoded()
    {
        var content = SyntheticCsv(3 * ExecutionService.MaxDataChars + 1);
        var upload = Staged(content);
        using (UploadService.Payload(upload, content, Csv)) { } // warm up

        var before = GC.GetAllocatedBytesForCurrentThread();
        using var payload = UploadService.Payload(upload, content, Csv);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.False(payload.RootElement.TryGetProperty("content", out _));
        Assert.Equal(content.Length, payload.RootElement.GetProperty("upload").GetProperty("size").GetInt64());
        output.WriteLine($"Reference-only payload of a {content.Length:N0}-byte CSV: allocated {allocated:N0} bytes.");
        Assert.True(allocated < 64 * 1024,$"Allocated {allocated:N0} bytes for the reference-only payload of a {content.Length:N0}-byte file.");
    }

    [Fact]
    public void A_text_file_within_the_data_limit_still_carries_its_text()
    {
        var content = SyntheticCsv(500_000);
        using var payload = UploadService.Payload(Staged(content), content, Csv);

        Assert.Equal(Encoding.UTF8.GetString(content).Trim(), payload.RootElement.GetProperty("content").GetString());
    }

    [Fact]
    public void Checking_and_building_the_payload_of_a_5_MB_csv_allocates_under_4_times_its_size()
    {
        var content = SyntheticCsv(5 * OneMb);
        var accepted = UploadRules.ParseAccept("CSV");
        var upload = Staged(content);
        Assert.Null(UploadRules.Check("customers.csv", content, accepted)); // warm up
        using (UploadService.Payload(upload, content, Csv)) { }

        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Null(UploadRules.Check("customers.csv", content, accepted));
        using (UploadService.Payload(upload, content, Csv)) { }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        output.WriteLine($"Check + payload of a {content.Length:N0}-byte CSV: allocated {allocated:N0} bytes.");
        Assert.True(allocated < 4L * content.Length,$"Allocated {allocated:N0} bytes for a {content.Length:N0}-byte CSV.");
    }

    [Fact]
    public void An_excel_workbook_carries_its_first_sheet_as_csv_text()
    {
        var content = MinimalWorkbook("""<row r="1"><c r="A1" t="inlineStr"><is><t>name</t></is></c><c r="B1" t="inlineStr"><is><t>amount</t></is></c></row><row r="2"><c r="A2" t="inlineStr"><is><t>Synthetic, Ltd</t></is></c><c r="B2"><v>12.5</v></c></row>""");
        var xlsx = UploadRules.Types["XLSX"];
        Assert.Null(UploadRules.Check("customers.xlsx", content, [xlsx]));
        var upload = Upload.Stage(Guid.NewGuid(), "customers.xlsx", xlsx.Extension, xlsx.ContentType, content, DocumentKeys.Sha256Hex(content), "synthetic.operator", DateTimeOffset.UtcNow);

        using var payload = UploadService.Payload(upload, content, xlsx);

        Assert.Equal("name,amount\r\n\"Synthetic, Ltd\",12.5\r\n", payload.RootElement.GetProperty("content").GetString());
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", payload.RootElement.GetProperty("upload").GetProperty("contentType").GetString());
    }

    internal static byte[] MinimalWorkbook(string sheetData)
    {
        const string rels = "http://schemas.openxmlformats.org/package/2006/relationships";
        const string office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        using var buffer = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(buffer, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string path, string xml)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open());
                writer.Write(xml);
            }

            Add("_rels/.rels", $"""<Relationships xmlns="{rels}"><Relationship Id="rId1" Type="{office}/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
            Add("xl/workbook.xml", $"""<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="{office}"><sheets><sheet name="S" sheetId="1" r:id="rId1"/></sheets></workbook>""");
            Add("xl/_rels/workbook.xml.rels", $"""<Relationships xmlns="{rels}"><Relationship Id="rId1" Type="{office}/worksheet" Target="worksheets/sheet1.xml"/></Relationships>""");
            Add("xl/worksheets/sheet1.xml", $"""<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>{sheetData}</sheetData></worksheet>""");
        }

        return buffer.ToArray();
    }

    [Theory]
    [InlineData(900_000)] // fits: the text is carried
    [InlineData(3_000_000)] // the largest file still decoded; its text is too long and dropped (the worst case)
    public void Checking_and_building_the_payload_of_a_text_file_up_to_3_MB_allocates_under_8_times_its_size(int size)
    {
        var content = SyntheticCsv(size);
        var accepted = UploadRules.ParseAccept("CSV");
        var upload = Staged(content);
        Assert.Null(UploadRules.Check("customers.csv", content, accepted)); // warm up
        using (UploadService.Payload(upload, content, Csv)) { }

        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Null(UploadRules.Check("customers.csv", content, accepted));
        using (var payload = UploadService.Payload(upload, content, Csv))
        {
            Assert.Equal(size < ExecutionService.MaxDataChars, payload.RootElement.TryGetProperty("content", out _));
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        output.WriteLine($"Check + payload of a {content.Length:N0}-byte CSV: allocated {allocated:N0} bytes.");
        Assert.True(allocated < 8L * content.Length,$"Allocated {allocated:N0} bytes for a {content.Length:N0}-byte CSV.");
    }
}
