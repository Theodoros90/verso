using System.Text;
using Verso.Application.Documents;
using Verso.Application.Ingestion;
using Verso.Application.Sftp;
using Verso.Application.Uploads;
using Verso.Domain.Ingestion;

namespace Verso.Api.Tests;

/// <summary>
/// ADR 0069: how a .txt or .dat file (such as a fixed-width file) reaches a run from the SFTP and FTPS folder inputs (which share
/// <see cref="SftpFolderPolling.DataOf"/>) and from File upload: untrimmed, as text when UTF-8, else base64, with a marker. Synthetic data; no database.
/// </summary>
public sealed class FlatTextFileInputTests
{
    private static readonly byte[] Greek = [0x44, 0xC1, 0xEB, 0xF6, 0xE1, 0x0D, 0x0A]; // "DΑλφα" in Windows-1253: not UTF-8

    private static Upload Staged(string name, string extension, byte[] content) =>
        Upload.Stage(Guid.NewGuid(), name, extension, "text/plain", content, DocumentKeys.Sha256Hex(content), "synthetic.operator", DateTimeOffset.UtcNow);

    [Fact]
    public void Sftp_and_ftps_inputs_pass_a_utf8_flat_file_as_untrimmed_text()
    {
        var (data, reason) = SftpFolderPolling.DataOf("accounts.TXT", [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("  ACC001 Μαρία  \n")]);
        Assert.Null(reason);
        using (data)
        {
            Assert.Equal("  ACC001 Μαρία  \n", data!.RootElement.GetProperty("content").GetString());
            Assert.Equal(FlatTextFile.Utf8, data.RootElement.GetProperty(FlatTextFile.EncodingField).GetString());
        }
    }

    [Fact]
    public void Sftp_and_ftps_inputs_pass_a_code_page_file_as_base64_and_refuse_a_blank_one()
    {
        var (data, _) = SftpFolderPolling.DataOf("legacy.dat", Greek);
        using (data)
        {
            Assert.Equal(Convert.ToBase64String(Greek), data!.RootElement.GetProperty("content").GetString());
            Assert.Equal(FlatTextFile.Base64, data.RootElement.GetProperty(FlatTextFile.EncodingField).GetString());
        }

        Assert.Equal("file.empty", SftpFolderPolling.DataOf("blank.dat", " \r\n\u001a"u8.ToArray()).Reason);
    }

    [Fact]
    public void An_uploaded_txt_or_dat_file_carries_its_content_and_marker()
    {
        var text = Encoding.UTF8.GetBytes("   ACC001\r\n");
        using (var payload = UploadService.Payload(Staged("accounts.txt", ".txt", text), text, UploadRules.Types["TXT"]))
        {
            Assert.Equal("   ACC001\r\n", payload.RootElement.GetProperty("content").GetString());
            Assert.Equal(FlatTextFile.Utf8, payload.RootElement.GetProperty(FlatTextFile.EncodingField).GetString());
            Assert.Equal("accounts.txt", payload.RootElement.GetProperty("upload").GetProperty("fileName").GetString());
        }

        using (var payload = UploadService.Payload(Staged("legacy.dat", ".dat", Greek), Greek, UploadRules.Types["DAT"]))
        {
            Assert.Equal(Convert.ToBase64String(Greek), payload.RootElement.GetProperty("content").GetString());
            Assert.Equal(FlatTextFile.Base64, payload.RootElement.GetProperty(FlatTextFile.EncodingField).GetString());
        }
    }

    [Fact]
    public void An_edi_file_reaches_a_run_like_a_dat_file()
    {
        // ADR 0100: text when it is UTF-8 (ASCII included), else its bytes as base64 for the character set the file states.
        var ascii = "UNA:+.? 'UNB+UNOA:3'\r\n"u8.ToArray();
        byte[] latin = [.. "UNB+UNOC:3'FTX+Caf"u8, 0xE9, (byte)'\''];
        foreach (var (bytes, content, marker) in new[] { (ascii, Encoding.ASCII.GetString(ascii), FlatTextFile.Utf8), (latin, Convert.ToBase64String(latin), FlatTextFile.Base64) })
        {
            var (data, _) = SftpFolderPolling.DataOf("INVOICE.EDI", bytes);
            using var payload = UploadService.Payload(Staged("invoice.edi", ".edi", bytes), bytes, UploadRules.Types["EDI"]);
            using (data)
            {
                foreach (var root in new[] { data!.RootElement, payload.RootElement })
                {
                    Assert.Equal(content, root.GetProperty("content").GetString());
                    Assert.Equal(marker, root.GetProperty(FlatTextFile.EncodingField).GetString());
                }
            }
        }
    }

    [Fact]
    public void An_uploaded_flat_file_over_the_data_limit_carries_the_reference_only()
    {
        var big = new byte[Verso.Application.Executions.ExecutionService.MaxDataChars];
        Array.Fill(big, (byte)0xC1); // not UTF-8: as base64 it is a third longer than the limit
        using var payload = UploadService.Payload(Staged("big.dat", ".dat", big), big, UploadRules.Types["DAT"]);
        Assert.False(payload.RootElement.TryGetProperty("content", out _));
        Assert.False(payload.RootElement.TryGetProperty(FlatTextFile.EncodingField, out _));
    }
}
