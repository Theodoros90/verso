using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Verso.Application.Executions;
using Verso.Application.Ftps;
using Verso.Application.Printing;
using Verso.Infrastructure.Connections;

namespace Verso.Infrastructure.Printing;

/// <summary>
/// IPP over HTTPS to one printer (ADR 0084). TLS 1.2 / 1.3 only, no redirects, only allowed addresses (checked when connecting), the certificate pinned or
/// trusted by Windows. Print-Job is sent once, on a connection of its own, so no layer below can repeat it on a stale one.
/// </summary>
/// <param name="allowed">Which addresses may be connected to; tests let the loopback server through. Null: the rules of every outbound call (<see cref="IpGuard"/>).</param>
public sealed class HttpPrinterClient(Func<IPAddress, bool>? allowed = null) : IPrinterClient
{
    /// <summary>A printer may take its time over a document: at least this long for Print-Job.</summary>
    private static readonly TimeSpan MinPrintTimeout = TimeSpan.FromMinutes(2);

    private static readonly string[] PrinterAttributes =
    [
        "document-format-supported", "printer-is-accepting-jobs", "copies-supported", "sides-supported", "media-supported", "media-source-supported", "print-color-mode-supported",
    ];

    private readonly Func<IPAddress, bool> _allowed = allowed ?? IpGuard.IsAllowed;

    public async Task<PrinterProbeResult> ProbeAsync(PrinterSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        using var session = new Session(settings, _allowed, showTrust: true);
        var reply = await session.SendAsync(AttributesRequest(settings), settings.Timeout, ct);
        var code = reply.Code ?? RefusalBeforeSending(reply.Answer!.Status).Code;
        var capabilities = code is null ? Capabilities(reply.Answer!) : null;
        if (capabilities is { AcceptsPdf: false })
        {
            code = "print.pdf_not_supported"; // shown with what it does offer
        }

        return new PrinterProbeResult(code, capabilities, session.PresentedThumbprint, session.Trusted);
    }

    public async Task<PrintResult> PrintAsync(PrinterSettings settings, PrintPlan plan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(plan);
        using (var session = new Session(settings, _allowed))
        {
            var attributes = await session.SendAsync(AttributesRequest(settings), settings.Timeout, ct);
            if (Refused(attributes) is { } refused)
            {
                return refused;
            }

            var offers = attributes.Answer!;
            var capabilities = Capabilities(offers);
            if (!capabilities.AcceptsPdf)
            {
                return PrintResult.Known("print.pdf_not_supported");
            }

            if (!capabilities.AcceptingJobs)
            {
                return PrintResult.Known("print.not_accepting", retryable: true);
            }

            if (!Supports(offers, capabilities, plan))
            {
                return PrintResult.Known("print.option_not_supported");
            }

            var validated = await session.SendAsync(JobRequest(IppOperation.ValidateJob, settings, plan, []), settings.Timeout, ct);
            const ushort operationNotSupported = 0x0501; // every printer must have it; one that doesn't is judged by its answer to Print-Job
            if (validated.Answer?.Status != operationNotSupported && Refused(validated) is { } invalid)
            {
                return invalid;
            }
        }

        using var printing = new Session(settings, _allowed);
        var reply = await printing.SendAsync(
            JobRequest(IppOperation.PrintJob, settings, plan, plan.Pdf), settings.Timeout > MinPrintTimeout ? settings.Timeout : MinPrintTimeout, ct);
        if (reply.Code is not null)
        {
            return reply.NoJob ? PrintResult.Known(reply.Code, reply.Retryable) : PrintResult.Unknown();
        }

        var answer = reply.Answer!;
        if (!answer.IsSuccess)
        {
            return RefusalOfJob(answer.Status);
        }

        return answer.Number("job-state") switch
        {
            7 => PrintResult.Known("print.job_cancelled"),
            8 => PrintResult.Known("print.job_aborted"),
            _ => PrintResult.Accepted(answer.Number("job-id"), changed: answer.Status != 0),
        };
    }

    public async Task<PrintJobStatus> JobStatusAsync(PrinterSettings settings, int jobId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var request = new IppRequestWriter(IppOperation.GetJobAttributes, Session.RequestId, PrinterUri(settings));
        request.AddInteger("job-id", jobId);
        request.AddName("requesting-user-name", "verso");
        request.AddKeywords("requested-attributes", "job-state", "job-state-reasons");

        using var session = new Session(settings, _allowed);
        var reply = await session.SendAsync(request.ToArray(), settings.Timeout, ct);
        if (reply.Code is not null)
        {
            return PrintJobStatus.Failed(reply.Code);
        }

        var answer = reply.Answer!;
        if (answer.Status is 0x0406 or 0x0407) // not found, gone
        {
            return PrintJobStatus.Of(PrinterJobState.Gone);
        }

        if (RefusalBeforeSending(answer.Status).Code is { } code)
        {
            return PrintJobStatus.Failed(code);
        }

        var stopped = answer.Strings("job-state-reasons").Any(r => r.StartsWith("printer-stopped", StringComparison.Ordinal));
        return answer.Number("job-state") switch
        {
            9 => PrintJobStatus.Of(PrinterJobState.Completed),
            7 => PrintJobStatus.Of(PrinterJobState.Cancelled),
            8 => PrintJobStatus.Of(PrinterJobState.Aborted),
            4 or 6 => PrintJobStatus.Of(PrinterJobState.NeedsAttention), // held, stopped
            3 or 5 => PrintJobStatus.Of(stopped ? PrinterJobState.NeedsAttention : PrinterJobState.Open),
            _ => PrintJobStatus.Failed("print.protocol_error"),
        };
    }

    private static string PrinterUri(PrinterSettings s) => $"ipps://{s.Host}:{s.Port}{s.Path}";

    private static byte[] AttributesRequest(PrinterSettings settings)
    {
        var request = new IppRequestWriter(IppOperation.GetPrinterAttributes, Session.RequestId, PrinterUri(settings));
        request.AddName("requesting-user-name", "verso");
        request.AddKeywords("requested-attributes", PrinterAttributes);
        return request.ToArray();
    }

    /// <summary>Validate-Job and Print-Job carry the same attributes; only Print-Job has the document.</summary>
    private static byte[] JobRequest(IppOperation operation, PrinterSettings settings, PrintPlan plan, byte[] document)
    {
        var request = new IppRequestWriter(operation, Session.RequestId, PrinterUri(settings));
        request.AddName("requesting-user-name", "verso");
        request.AddName("job-name", plan.JobName);
        request.AddBoolean("ipp-attribute-fidelity", true); // refuse the job rather than ignore an option
        request.AddMimeType("document-format", "application/pdf");
        request.BeginJobAttributes();
        request.AddInteger("copies", plan.Copies);
        request.AddKeywords("sides", PrintDocumentStep.IppSides[plan.Sides]);
        var hasPaper = PrintDocumentStep.IppPapers.TryGetValue(plan.Paper, out var paper);
        if (plan.Tray.Length > 0)
        {
            request.AddMediaCollection(hasPaper ? (paper.Width, paper.Height) : null, plan.Tray); // media and media-col exclude each other
        }
        else if (hasPaper)
        {
            request.AddKeywords("media", paper.Name);
        }

        if (plan.Color != PrintDocumentStep.PrinterDefault)
        {
            request.AddKeywords("print-color-mode", plan.Color);
        }

        return request.ToArray(document);
    }

    private static PrinterCapabilitiesDto Capabilities(IppResponse a)
    {
        var sides = a.Strings("sides-supported");
        var media = a.Strings("media-supported");
        var colors = a.Strings("print-color-mode-supported");
        return new PrinterCapabilitiesDto(
            a.Strings("document-format-supported").Contains("application/pdf", StringComparer.OrdinalIgnoreCase),
            a.Flag("printer-is-accepting-jobs") ?? true,
            [.. PrintDocumentStep.IppPapers.Where(p => media.Contains(p.Value.Name, StringComparer.Ordinal)).Select(p => p.Key)],
            [.. a.Strings("media-source-supported").Where(t => t.Length is > 0 and <= PrintDocumentStep.MaxTrayLength && !t.Any(char.IsControl)).Distinct(StringComparer.Ordinal).Take(50)],
            [.. PrintDocumentStep.IppSides.Where(s => sides.Contains(s.Value, StringComparer.Ordinal)).Select(s => s.Key)],
            [.. PrintDocumentStep.Colors.Keys.Where(c => colors.Contains(c, StringComparer.Ordinal))],
            Math.Clamp(a.Largest("copies-supported") ?? 1, 1, 9999));
    }

    /// <summary>Whether the printer says it can do what the step asks. One copy on one side needs no support.</summary>
    private static bool Supports(IppResponse offers, PrinterCapabilitiesDto can, PrintPlan plan) =>
        plan.Copies <= can.MaxCopies
        && (plan.Sides == PrintDocumentStep.OneSided || can.Sides.Contains(plan.Sides))
        && (plan.Paper == PrintDocumentStep.PrinterDefault || can.Papers.Contains(plan.Paper))
        && (plan.Tray.Length == 0 || offers.Strings("media-source-supported").Contains(plan.Tray, StringComparer.Ordinal))
        && (plan.Color == PrintDocumentStep.PrinterDefault || can.Colors.Contains(plan.Color));

    /// <summary>A failure before Print-Job: the printer has no job.</summary>
    private static PrintResult? Refused(Reply reply)
    {
        if (reply.Code is not null)
        {
            return PrintResult.Known(reply.Code, reply.Retryable);
        }

        var (code, retryable) = RefusalBeforeSending(reply.Answer!.Status);
        return code is null ? null : PrintResult.Known(code, retryable);
    }

    private static (string? Code, bool Retryable) RefusalBeforeSending(ushort status) => status switch
    {
        < 0x0100 => (null, false),
        0x0401 or 0x0402 or 0x0403 => ("print.unauthorized", false),
        0x0406 or 0x0407 => ("print.path_not_found", false),
        0x040A => ("print.pdf_not_supported", false),
        0x040B or 0x040E => ("print.option_not_supported", false),
        0x0506 or 0x0507 => ("print.not_accepting", true),
        0x0501 or 0x0503 or 0x0509 => ("print.rejected", false),
        >= 0x0500 => ("print.printer_error", true),
        _ => ("print.rejected", false),
    };

    /// <summary>
    /// A refused Print-Job. The clear refusals made no job; an error of the printer's own (or its timeout while reading the document) may have left one, so
    /// that is an unknown outcome.
    /// </summary>
    private static PrintResult RefusalOfJob(ushort status)
    {
        if (status is 0x0405 or 0x0500 or 0x0502 or 0x0504 or 0x0505 or > 0x0509 or (>= 0x0100 and < 0x0400))
        {
            return PrintResult.Unknown();
        }

        if (status == 0x0508)
        {
            return PrintResult.Known("print.job_cancelled");
        }

        var (code, retryable) = RefusalBeforeSending(status);
        return PrintResult.Known(code!, retryable);
    }

    /// <param name="NoJob">Whether it is certain that a Print-Job answered (or not) this way made no job.</param>
    private sealed record Reply(IppResponse? Answer, string? Code, bool Retryable, bool NoJob);

    /// <summary>One HTTP client for one printer, and the certificate it showed.</summary>
    private sealed class Session : IDisposable
    {
        public const int RequestId = 1;

        private readonly PrinterSettings _settings;
        private readonly Func<IPAddress, bool> _allowed;
        private readonly bool _showTrust;
        private readonly HttpClient _http;
        private string? _certificateProblem;

        public Session(PrinterSettings settings, Func<IPAddress, bool> allowed, bool showTrust = false)
        {
            _settings = settings;
            _allowed = allowed;
            _showTrust = showTrust;
#pragma warning disable CA2000 // disposed with the HttpClient
            _http = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
                ConnectTimeout = settings.Timeout,
                ConnectCallback = ConnectAsync,
                SslOptions = new SslClientAuthenticationOptions
                {
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    RemoteCertificateValidationCallback = (_, certificate, _, _) => Accept(certificate),
                },
            }) { Timeout = Timeout.InfiniteTimeSpan };
#pragma warning restore CA2000
        }

        public string? PresentedThumbprint { get; private set; }
        public bool? Trusted { get; private set; }

        public void Dispose() => _http.Dispose();

        public async Task<Reply> SendAsync(byte[] body, TimeSpan timeout, CancellationToken ct)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeout);
            var connected = false;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"https://{_settings.Host}:{_settings.Port}{_settings.Path}"))
                {
                    Version = HttpVersion.Version11,
                    VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                    Content = new BodyContent(body, () => connected = true),
                };
                if (_settings.UserName is not null)
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_settings.UserName}:{_settings.Password}")));
                }

                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    return ForHttpStatus((int)response.StatusCode);
                }

                await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
                using var bytes = new MemoryStream();
                await ApiHttp.CopyLimitedAsync(stream, bytes, IppResponse.MaxBytes + 1, deadline.Token);
                var answer = IppResponse.Parse(bytes.ToArray());
                return answer.RequestId == RequestId ? new Reply(answer, null, false, false) : new Reply(null, "print.protocol_error", false, false);
            }
            catch (IppFormatException)
            {
                return new Reply(null, "print.protocol_error", false, false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new Reply(null, "print.timeout", true, NoJob: !connected);
            }
            catch (Exception ex) when (ex is HttpRequestException or SocketException or AuthenticationException or BlockedAddressException or IOException or UriFormatException)
            {
                ct.ThrowIfCancellationRequested();
                var code = _certificateProblem ?? CodeFor(ex);
                return new Reply(null, code, code is "print.unreachable" or "print.timeout", NoJob: !connected);
            }
        }

        private static Reply ForHttpStatus(int status) => status switch
        {
            401 or 403 => new Reply(null, "print.unauthorized", false, NoJob: true),
            404 or (>= 300 and < 400) => new Reply(null, "print.path_not_found", false, NoJob: true),
            408 => new Reply(null, "print.timeout", true, NoJob: false),
            >= 400 and < 500 => new Reply(null, "print.rejected", false, NoJob: true),
            >= 500 => new Reply(null, "print.printer_error", true, NoJob: false),
            _ => new Reply(null, "print.protocol_error", false, NoJob: false),
        };

        private static string CodeFor(Exception ex)
        {
            for (var e = ex; e is not null; e = e.InnerException)
            {
                switch (e)
                {
                    case BlockedAddressException:
                        return "print.blocked_address";
                    case AuthenticationException:
                    case HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }:
                        return "print.tls_failed";
                    case TimeoutException:
                        return "print.timeout";
                }
            }

            return "print.unreachable";
        }

        private bool Accept(X509Certificate? certificate)
        {
            if (certificate is null)
            {
                return false;
            }

            using var presented = new X509Certificate2(certificate);
            PresentedThumbprint = FtpsCertificates.Thumbprint(presented);
            var pinned = _settings.PinnedThumbprint.Length > 0;
            if (_showTrust || !pinned)
            {
                Trusted = FtpsCertificates.IsTrustedBySystem(presented, _settings.Host);
            }

            _certificateProblem = pinned
                ? string.Equals(PresentedThumbprint, _settings.PinnedThumbprint, StringComparison.Ordinal) ? null : "print.certificate_mismatch"
                : Trusted == true ? null : "print.certificate_untrusted";
            return _certificateProblem is null;
        }

        /// <summary>Resolves the host and connects only to allowed addresses, checked here so a name that resolves to a blocked one is refused.</summary>
        private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
        {
            var addresses = (await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct)).Where(_allowed).ToArray();
            if (addresses.Length == 0)
            {
                throw new BlockedAddressException();
            }

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }

    /// <summary>The request body. It is asked for only once a connection stands, which is how a failure is known to have come before anything left.</summary>
    private sealed class BodyContent : HttpContent
    {
        private readonly byte[] _body;
        private readonly Action _sending;

        public BodyContent(byte[] body, Action sending)
        {
            _body = body;
            _sending = sending;
            Headers.ContentType = new MediaTypeHeaderValue("application/ipp");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            _sending();
            await stream.WriteAsync(_body, cancellationToken);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _body.Length;
            return true;
        }
    }
}
