using System.Net;
using System.Text;
using Verso.Application.Printing;
using Verso.Infrastructure.Printing;

namespace Verso.Api.Tests;

/// <summary>
/// The real IPP client over real TLS against <see cref="ScriptedIppPrinter"/> (ADR 0084): what it sends, what it refuses before sending, and which failures
/// leave the outcome unknown. No real printer has been tried.
/// </summary>
public sealed class HttpPrinterClientTests
{
    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.7 synthetic");
    private readonly HttpPrinterClient _client = new(IPAddress.IsLoopback); // only so that the test's own printer can be reached

    private static PrinterSettings Settings(ScriptedIppPrinter printer, string? thumbprint = null, string? user = null, double seconds = 10) =>
        new("127.0.0.1", printer.Port, "/ipp/print", thumbprint ?? printer.Thumbprint, user, user is null ? null : "pw-not-real", TimeSpan.FromSeconds(seconds));

    private static PrintPlan Plan(int copies = 1, string sides = "long-edge", string paper = "printer-default", string tray = "", string color = "printer-default") =>
        new("verso-0123456789abcdef0123456789abcdef", Pdf, copies, sides, paper, tray, color);

    private static string Ascii(byte[] body) => Encoding.ASCII.GetString(body);

    [Fact]
    public async Task Test_connection_reads_what_the_printer_offers_and_prints_nothing()
    {
        await using var printer = new ScriptedIppPrinter();

        var result = await _client.ProbeAsync(Settings(printer), CancellationToken.None);

        Assert.True(result.Ok, result.Code);
        Assert.Equal(printer.Thumbprint, result.PresentedThumbprint);
        Assert.False(result.CertificateTrusted); // self-signed: accepted because it is pinned
        var c = result.Capabilities!;
        Assert.Equal((true, true, 99), (c.AcceptsPdf, c.AcceptingJobs, c.MaxCopies));
        Assert.Equal(["a4", "letter"], c.Papers);
        Assert.Equal(["auto", "tray-1", "tray-2"], c.Trays);
        Assert.Equal(["one-sided", "long-edge", "short-edge"], c.Sides);
        Assert.Equal(["color", "monochrome"], c.Colors);
        Assert.Equal([IppOperation.GetPrinterAttributes], printer.Operations);
    }

    [Fact]
    public async Task A_printer_without_pdf_fails_the_test_and_gets_no_job()
    {
        await using var printer = new ScriptedIppPrinter();
        printer.Offers["document-format-supported"] = ["application/octet-stream", "image/pwg-raster"];

        Assert.Equal("print.pdf_not_supported", (await _client.ProbeAsync(Settings(printer), CancellationToken.None)).Code);
        Assert.Equal(PrintResult.Known("print.pdf_not_supported"), await _client.PrintAsync(Settings(printer), Plan(), CancellationToken.None));
        Assert.DoesNotContain(IppOperation.PrintJob, printer.Operations);
    }

    [Fact]
    public async Task A_job_is_validated_then_sent_once_with_its_options_and_the_document_at_the_end()
    {
        await using var printer = new ScriptedIppPrinter();

        var result = await _client.PrintAsync(Settings(printer, user: "print"), Plan(copies: 2, paper: "a4", color: "monochrome"), CancellationToken.None);

        Assert.Equal(PrintResult.Accepted(41), result);
        Assert.Equal([IppOperation.GetPrinterAttributes, IppOperation.ValidateJob, IppOperation.PrintJob], printer.Operations);
        var (_, head, body) = printer.Requests.Last();
        Assert.StartsWith("POST /ipp/print HTTP/1.1", head, StringComparison.Ordinal);
        Assert.Contains("Content-Type: application/ipp", head, StringComparison.Ordinal);
        Assert.Contains("Authorization: Basic " + Convert.ToBase64String("print:pw-not-real"u8), head, StringComparison.Ordinal);
        var text = Ascii(body);
        Assert.EndsWith("\u0003%PDF-1.7 synthetic", text, StringComparison.Ordinal);
        foreach (var expected in new[] { $"ipps://127.0.0.1:{printer.Port}/ipp/print", "verso-0123456789abcdef0123456789abcdef", "ipp-attribute-fidelity", "application/pdf", "two-sided-long-edge", "iso_a4_210x297mm", "monochrome" })
        {
            Assert.Contains(expected, text, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("media-col", text, StringComparison.Ordinal);
        Assert.Equal(2, printer.Connections); // the job travels on a connection of its own
    }

    [Fact]
    public async Task A_tray_is_sent_as_a_media_collection_and_never_with_media()
    {
        await using var printer = new ScriptedIppPrinter();

        Assert.True((await _client.PrintAsync(Settings(printer), Plan(paper: "a4", tray: "tray-2"), CancellationToken.None)).Ok);

        var text = Ascii(printer.Requests.Last().Body);
        Assert.Contains("media-col", text, StringComparison.Ordinal);
        Assert.Contains("tray-2", text, StringComparison.Ordinal);
        Assert.DoesNotContain("iso_a4", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(100, "long-edge", "printer-default", "", "printer-default")]
    [InlineData(1, "long-edge", "a3", "", "printer-default")]
    [InlineData(1, "long-edge", "printer-default", "tray-9", "printer-default")]
    public async Task An_option_the_printer_does_not_offer_is_refused_before_the_job(int copies, string sides, string paper, string tray, string color)
    {
        await using var printer = new ScriptedIppPrinter();

        Assert.Equal("print.option_not_supported", (await _client.PrintAsync(Settings(printer), Plan(copies, sides, paper, tray, color), CancellationToken.None)).Code);
        Assert.Equal([IppOperation.GetPrinterAttributes], printer.Operations);
    }

    [Fact]
    public async Task One_sided_needs_no_support_but_two_sided_does()
    {
        await using var printer = new ScriptedIppPrinter();
        printer.Offers.Remove("sides-supported");

        Assert.True((await _client.PrintAsync(Settings(printer), Plan(sides: "one-sided"), CancellationToken.None)).Ok);
        Assert.Equal("print.option_not_supported", (await _client.PrintAsync(Settings(printer), Plan(), CancellationToken.None)).Code);
    }

    [Fact]
    public async Task A_printer_that_takes_no_jobs_is_retryable()
    {
        await using var printer = new ScriptedIppPrinter();
        printer.Offers["printer-is-accepting-jobs"] = [false];

        Assert.Equal(PrintResult.Known("print.not_accepting", retryable: true), await _client.PrintAsync(Settings(printer), Plan(), CancellationToken.None));
    }

    [Theory]
    [InlineData(0x0403, "print.unauthorized")]
    [InlineData(0x040B, "print.option_not_supported")]
    [InlineData(0x0400, "print.rejected")]
    public async Task A_job_that_does_not_validate_is_not_sent(int status, string code)
    {
        await using var printer = new ScriptedIppPrinter();
        printer.Answers[IppOperation.ValidateJob] = () => ScriptedIppPrinter.Ipp(status);

        Assert.Equal(PrintResult.Known(code), await _client.PrintAsync(Settings(printer), Plan(), CancellationToken.None));
        Assert.DoesNotContain(IppOperation.PrintJob, printer.Operations);
    }

    [Theory]
    [InlineData(0x0400, "print.rejected", false, false)]
    [InlineData(0x0401, "print.unauthorized", false, false)]
    [InlineData(0x040A, "print.pdf_not_supported", false, false)]
    [InlineData(0x040E, "print.option_not_supported", false, false)]
    [InlineData(0x0506, "print.not_accepting", true, false)]
    [InlineData(0x0507, "print.not_accepting", true, false)]
    [InlineData(0x0508, "print.job_cancelled", false, false)]
    [InlineData(0x0405, "print.outcome_unknown", false, true)] // the printer timed out reading the document
    [InlineData(0x0500, "print.outcome_unknown", false, true)]
    [InlineData(0x0504, "print.outcome_unknown", false, true)]
    [InlineData(0x0300, "print.outcome_unknown", false, true)]
    public async Task The_answer_to_the_job_decides_what_is_known(int status, string code, bool retryable, bool unknown)
    {
        await using var printer = new ScriptedIppPrinter();
        printer.Answers[IppOperation.PrintJob] = () => ScriptedIppPrinter.Ipp(status);

        var result = await _client.PrintAsync(Settings(printer), Plan(), CancellationToken.None);

        Assert.Equal((code, retryable, unknown), (result.Code, result.Retryable, result.OutcomeUnknown));
        Assert.Single(printer.Operations, IppOperation.PrintJob);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task An_accepted_job_whose_options_the_printer_changed_says_so(int status)
    {
        await using var printer = new ScriptedIppPrinter();
        printer.Answers[IppOperation.PrintJob] = () => ScriptedIppPrinter.Ipp(status, ("job-id", [7]), ("job-state", [3]));

        Assert.Equal(PrintResult.Accepted(7, changed: true), await _client.PrintAsync(Settings(printer), Plan(), CancellationToken.None));
    }

    [Theory]
    [InlineData(401, "print.unauthorized", false)]
    [InlineData(413, "print.rejected", false)]
    [InlineData(408, "print.outcome_unknown", true)]
    [InlineData(500, "print.outcome_unknown", true)]
    [InlineData(503, "print.outcome_unknown", true)]
    [InlineData(202, "print.outcome_unknown", true)]
    public async Task An_http_answer_to_the_job_without_ipp(int http, string code, bool unknown)
    {
        await using var printer = new ScriptedIppPrinter();
        printer.Answers[IppOperation.PrintJob] = () => new ScriptedIppPrinter.Reply(http, "x"u8.ToArray());

        var result = await _client.PrintAsync(Settings(printer), Plan(), CancellationToken.None);

        Assert.Equal((code, unknown), (result.Code, result.OutcomeUnknown));
        Assert.Single(printer.Operations, IppOperation.PrintJob);
    }

    [Fact]
    public async Task A_connection_lost_or_a_damaged_answer_after_the_job_was_sent_is_unknown_and_never_sent_again()
    {
        await using var printer = new ScriptedIppPrinter();
        printer.Answers[IppOperation.PrintJob] = () => null;
        Assert.Equal(PrintResult.Unknown(), await _client.PrintAsync(Settings(printer), Plan(), CancellationToken.None));
        Assert.Single(printer.Operations, IppOperation.PrintJob);

        printer.Answers[IppOperation.PrintJob] = () => new ScriptedIppPrinter.Reply(200, "<html>busy</html>"u8.ToArray());
        Assert.Equal(PrintResult.Unknown(), await _client.PrintAsync(Settings(printer), Plan(), CancellationToken.None));
        Assert.Equal(2, printer.Operations.Count(o => o == IppOperation.PrintJob));
    }

    [Fact]
    public async Task A_connection_lost_before_the_job_is_known_and_retryable()
    {
        await using var printer = new ScriptedIppPrinter();
        printer.Answers[IppOperation.ValidateJob] = () => null;

        Assert.Equal(PrintResult.Known("print.unreachable", retryable: true), await _client.PrintAsync(Settings(printer), Plan(), CancellationToken.None));
        Assert.DoesNotContain(IppOperation.PrintJob, printer.Operations);
    }

    [Fact]
    public async Task A_redirect_is_never_followed()
    {
        await using var printer = new ScriptedIppPrinter();
        printer.Answers[IppOperation.GetPrinterAttributes] = () => new ScriptedIppPrinter.Reply(302, []);

        Assert.Equal("print.path_not_found", (await _client.ProbeAsync(Settings(printer), CancellationToken.None)).Code);
        Assert.Single(printer.Requests);
    }

    [Fact]
    public async Task Another_certificate_than_the_pinned_one_or_an_untrusted_one_stops_before_any_request()
    {
        await using var printer = new ScriptedIppPrinter();

        var mismatch = await _client.ProbeAsync(Settings(printer, thumbprint: new string('A', 64)), CancellationToken.None);
        var untrusted = await _client.ProbeAsync(Settings(printer, thumbprint: ""), CancellationToken.None);

        Assert.Equal(("print.certificate_mismatch", printer.Thumbprint), (mismatch.Code, mismatch.PresentedThumbprint));
        Assert.Equal(("print.certificate_untrusted", printer.Thumbprint), (untrusted.Code, untrusted.PresentedThumbprint));
        Assert.Equal(PrintResult.Known("print.certificate_mismatch"), await _client.PrintAsync(Settings(printer, thumbprint: new string('A', 64)), Plan(), CancellationToken.None));
        Assert.Empty(printer.Requests); // no login, no document
    }

    [Fact]
    public async Task The_loopback_and_an_unreachable_printer_are_refused()
    {
        await using var printer = new ScriptedIppPrinter();
        Assert.Equal("print.blocked_address", (await new HttpPrinterClient().ProbeAsync(Settings(printer), CancellationToken.None)).Code); // as the Worker registers it
        Assert.Equal(0, printer.Connections);

        var settings = Settings(printer);
        await printer.DisposeAsync();
        Assert.Equal(PrintResult.Known("print.unreachable", retryable: true), await _client.PrintAsync(settings, Plan(), CancellationToken.None));
    }

    [Fact]
    public async Task A_port_without_tls_is_refused_and_gets_no_ipp()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var plain = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var first = new byte[1024];
            var read = await client.GetStream().ReadAsync(first);
            await client.GetStream().WriteAsync("HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\n\r\n"u8.ToArray());
            return first[..read];
        });

        var result = await _client.ProbeAsync(new PrinterSettings("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, "/ipp/print", "", null, null, TimeSpan.FromSeconds(10)), CancellationToken.None);

        Assert.Equal("print.tls_failed", result.Code);
        Assert.Equal(0x16, (await plain)[0]); // a TLS hello, nothing else
    }

    [Theory]
    [InlineData(3, "none", PrinterJobState.Open)]
    [InlineData(5, "job-printing", PrinterJobState.Open)]
    [InlineData(5, "printer-stopped-partly", PrinterJobState.NeedsAttention)]
    [InlineData(6, "printer-stopped", PrinterJobState.NeedsAttention)]
    [InlineData(7, "job-canceled-at-device", PrinterJobState.Cancelled)]
    [InlineData(8, "aborted-by-system", PrinterJobState.Aborted)]
    [InlineData(9, "job-completed-successfully", PrinterJobState.Completed)]
    public async Task The_state_of_a_job(int state, string reason, PrinterJobState expected)
    {
        await using var printer = new ScriptedIppPrinter();
        printer.Answers[IppOperation.GetJobAttributes] = () => ScriptedIppPrinter.Job(state, reason);

        Assert.Equal(PrintJobStatus.Of(expected), await _client.JobStatusAsync(Settings(printer), 41, CancellationToken.None));
    }

    [Fact]
    public async Task A_job_the_printer_forgot_is_gone_and_a_failed_question_is_an_error_not_a_state()
    {
        await using var printer = new ScriptedIppPrinter();
        printer.Answers[IppOperation.GetJobAttributes] = () => ScriptedIppPrinter.Ipp(0x0406);
        Assert.Equal(PrintJobStatus.Of(PrinterJobState.Gone), await _client.JobStatusAsync(Settings(printer), 41, CancellationToken.None));

        printer.Answers[IppOperation.GetJobAttributes] = () => null;
        Assert.Equal(PrintJobStatus.Failed("print.unreachable"), await _client.JobStatusAsync(Settings(printer), 41, CancellationToken.None));
    }
}
