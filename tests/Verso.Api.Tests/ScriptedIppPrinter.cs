using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Verso.Application.Printing;

namespace Verso.Api.Tests;

/// <summary>
/// A tiny IPP printer over HTTPS on the loopback address, with a self-signed certificate made for the test. It records every request and answers what the
/// test tells it to, so it can also behave like a broken one. Test use only: it shows what Verso sends and how it reads answers, not that a real printer agrees.
/// </summary>
internal sealed class ScriptedIppPrinter : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly X509Certificate2 _certificate;
    private readonly Task _loop;
    private int _disposed;

    public ScriptedIppPrinter()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=printer.example.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        _certificate = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null); // Windows TLS needs a key it can reach
        _listener.Start();
        _loop = AcceptAsync();
    }

    public sealed record Request(IppOperation Operation, string Head, byte[] Body);

    /// <summary>What to answer: an HTTP status with a body, or null to close the connection without an answer.</summary>
    public sealed record Reply(int HttpStatus, byte[] Body);

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public string Thumbprint => Convert.ToHexString(_certificate.GetCertHash(HashAlgorithmName.SHA256));
    public ConcurrentQueue<Request> Requests { get; } = new();
    public IEnumerable<IppOperation> Operations => Requests.Select(r => r.Operation);
    public int Connections;

    /// <summary>The printer's attributes; a test changes them to take something away.</summary>
    public Dictionary<string, object[]> Offers { get; } = new()
    {
        ["document-format-supported"] = ["application/octet-stream", "application/pdf"],
        ["printer-is-accepting-jobs"] = [true],
        ["copies-supported"] = [(1, 99)],
        ["sides-supported"] = ["one-sided", "two-sided-long-edge", "two-sided-short-edge"],
        ["media-supported"] = ["iso_a4_210x297mm", "na_letter_8.5x11in", "custom_max_330x482mm"],
        ["media-source-supported"] = ["auto", "tray-1", "tray-2"],
        ["print-color-mode-supported"] = ["auto", "color", "monochrome"],
    };

    /// <summary>Overrides the answer to one operation. The default: everything is fine, the job gets number 41.</summary>
    public Dictionary<IppOperation, Func<Reply?>> Answers { get; } = [];

    /// <summary>An IPP answer: the status, then (in one group) the attributes, whose type follows the .NET type.</summary>
    public static Reply Ipp(int status, params (string Name, object[] Values)[] attributes)
    {
        using var b = new MemoryStream();
        void Short(int v) => b.Write([(byte)(v >> 8), (byte)v]);
        void Attribute(byte tag, string name, byte[] value)
        {
            b.WriteByte(tag);
            Short(name.Length);
            b.Write(Encoding.ASCII.GetBytes(name));
            Short(value.Length);
            b.Write(value);
        }

        static byte[] Int(int v)
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(bytes, v);
            return bytes;
        }

        b.Write([1, 1]);
        Short(status);
        b.Write(Int(1));
        b.WriteByte(1);
        Attribute(0x47, "attributes-charset", "utf-8"u8.ToArray());
        Attribute(0x48, "attributes-natural-language", "en"u8.ToArray());
        Attribute(0x41, "status-message", "printer's own secret words"u8.ToArray()); // never shown by Verso
        b.WriteByte(4);
        foreach (var (name, values) in attributes)
        {
            for (var i = 0; i < values.Length; i++)
            {
                var (tag, value) = values[i] switch
                {
                    string s => ((byte)(s.Contains('/', StringComparison.Ordinal) ? 0x49 : 0x44), Encoding.ASCII.GetBytes(s)),
                    bool y => ((byte)0x22, [y ? (byte)1 : (byte)0]),
                    int n => ((byte)(name == "job-state" ? 0x23 : 0x21), Int(n)),
                    ValueTuple<int, int> r => ((byte)0x33, [.. Int(r.Item1), .. Int(r.Item2)]),
                    _ => throw new ArgumentException(name),
                };
                Attribute(tag, i == 0 ? name : "", value);
            }
        }

        b.WriteByte(3);
        return new Reply(200, b.ToArray());
    }

    public static Reply Job(int state, params string[] reasons) => Ipp(0, ("job-state", [state]), ("job-state-reasons", reasons.Length == 0 ? ["none"] : [.. reasons]));

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return; // a test switched the printer off itself
        }

        await _stop.CancelAsync();
        _listener.Stop();
        await _loop;
        _certificate.Dispose();
        _stop.Dispose();
    }

    private Reply? Answer(IppOperation operation) =>
        Answers.TryGetValue(operation, out var own) ? own() : operation switch
        {
            IppOperation.GetPrinterAttributes => Ipp(0, [.. Offers.Select(o => (o.Key, o.Value))]),
            IppOperation.PrintJob => Ipp(0, ("job-id", [41]), ("job-state", [3])),
            IppOperation.GetJobAttributes => Job(9),
            _ => Ipp(0),
        };

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                Interlocked.Increment(ref Connections);
                try
                {
                    await using var tls = new SslStream(client.GetStream());
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate, EnabledSslProtocols = SslProtocols.Tls12 }, _stop.Token);
                    while (await ServeOneAsync(tls))
                    {
                    }
                }
                catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or ObjectDisposedException)
                {
                    // the client went away
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or InvalidOperationException) // the last: the listener was stopped between two accepts
        {
            // stopped
        }
    }

    private async Task<bool> ServeOneAsync(SslStream tls)
    {
        var head = new List<byte>();
        var one = new byte[1];
        while (head.Count < 4 || !head[^4..].SequenceEqual("\r\n\r\n"u8.ToArray()))
        {
            if (await tls.ReadAsync(one, _stop.Token) == 0)
            {
                return false;
            }

            head.Add(one[0]);
        }

        var text = Encoding.ASCII.GetString([.. head]);
        var length = int.Parse(text.Split("Content-Length: ")[1].Split('\r')[0], System.Globalization.CultureInfo.InvariantCulture);
        var body = new byte[length];
        await tls.ReadExactlyAsync(body, _stop.Token);
        var operation = (IppOperation)BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(2));
        Requests.Enqueue(new Request(operation, text, body));

        if (Answer(operation) is not { } reply)
        {
            return false;
        }

        await tls.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {reply.HttpStatus} X\r\nContent-Type: application/ipp\r\nContent-Length: {reply.Body.Length}\r\nLocation: https://elsewhere.example.test/\r\n\r\n"), _stop.Token);
        await tls.WriteAsync(reply.Body, _stop.Token);
        return true;
    }
}
