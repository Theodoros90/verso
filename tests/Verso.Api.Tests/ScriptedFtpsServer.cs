using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Verso.Api.Tests;

/// <summary>
/// A tiny FTPS server on the loopback address (explicit TLS, passive mode, a self-signed certificate made for the test) with one folder, <c>/in</c>, kept in
/// memory. Its switches make it behave like the servers ADR 0080 has to cope with. Test use only.
/// </summary>
internal sealed class ScriptedFtpsServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly X509Certificate2 _certificate;
    private readonly Task _loop;
    private int _renames;

    public ScriptedFtpsServer(StringComparer? names = null)
    {
        Files = new ConcurrentDictionary<string, byte[]>(names ?? StringComparer.Ordinal);
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=ftps.example.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        _certificate = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null); // Windows TLS needs a key it can reach
        _listener.Start();
        _loop = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public string Thumbprint => Convert.ToHexString(_certificate.GetCertHash(HashAlgorithmName.SHA256));
    public ConcurrentDictionary<string, byte[]> Files { get; }
    public ConcurrentQueue<string> Commands { get; } = new();

    /// <summary>A rename onto an existing name is answered 553 instead of replacing the file.</summary>
    public bool RefusesToReplace { get; set; }

    /// <summary>What to do at the n-th RNTO (1-based) instead of renaming: a reply line, <c>"drop"</c> (close without renaming) or <c>"rename+drop"</c>.</summary>
    public Func<int, string?> OnRename { get; set; } = _ => null;

    /// <summary>What SIZE answers for a file of this size; null: SIZE is not supported and listings hide dot-files.</summary>
    public Func<long, long?> Size { get; set; } = s => s;

    public bool RefusesDataConnections { get; set; }

    /// <summary>The connection is closed instead of taking the file.</summary>
    public bool DropsOnStore { get; set; }

    /// <summary>Runs after a file was stored, such as another program creating a file.</summary>
    public Action? Stored { get; set; }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _loop;
        _certificate.Dispose();
        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                try
                {
                    await ServeAsync(client);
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

    private async Task<SslStream> SecureAsync(TcpClient client)
    {
        var tls = new SslStream(client.GetStream());
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate, EnabledSslProtocols = SslProtocols.Tls12 }, _stop.Token);
        return tls;
    }

    private static async Task<string?> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        var line = new List<byte>();
        var one = new byte[1];
        while (await stream.ReadAsync(one, ct) == 1)
        {
            if (one[0] == '\n')
            {
                return Encoding.UTF8.GetString([.. line]).TrimEnd('\r');
            }

            line.Add(one[0]);
        }

        return null;
    }

    private async Task ServeAsync(TcpClient client)
    {
        Stream control = client.GetStream();
        TcpListener? passive = null;
        var from = "";
        Task Reply(string text) => control.WriteAsync(Encoding.UTF8.GetBytes(text + "\r\n"), _stop.Token).AsTask();
        async Task Data(Func<SslStream, Task> use)
        {
            using var data = await passive!.AcceptTcpClientAsync(_stop.Token);
            await using var tls = await SecureAsync(data);
            await use(tls);
        }

        static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];
        try
        {
            await Reply("220 ready");
            while (await ReadLineAsync(control, _stop.Token) is { } line)
            {
                var command = line.Split(' ', 2)[0].ToUpperInvariant();
                var argument = line.Contains(' ', StringComparison.Ordinal) ? line.Split(' ', 2)[1] : "";
                Commands.Enqueue(command == "PASS" ? "PASS" : line);
                switch (command)
                {
                    case "AUTH":
                        await Reply("234 go ahead");
                        control = await SecureAsync(client);
                        break;
                    case "USER":
                        await Reply("331 password");
                        break;
                    case "PASS":
                        await Reply("230 signed in");
                        break;
                    case "FEAT":
                        await Reply("211-Features\r\n UTF8\r\n MLSD\r\n" + (Size(0) is null ? "" : " SIZE\r\n") + "211 End");
                        break;
                    case "SYST":
                        await Reply("215 UNIX Type: L8");
                        break;
                    case "PWD":
                        await Reply("257 \"/\" is current");
                        break;
                    case "CWD":
                        await Reply(argument.TrimEnd('/') is "" or "/in" ? "250 ok" : "550 no such folder /secret/server/path");
                        break;
                    case "PBSZ" or "PROT" or "TYPE" or "OPTS" or "NOOP":
                        await Reply("200 ok");
                        break;
                    case "PASV":
                        passive?.Stop();
                        passive = new TcpListener(IPAddress.Loopback, 0);
                        passive.Start();
                        var port = ((IPEndPoint)passive.LocalEndpoint).Port;
                        await Reply($"227 Entering Passive Mode (10,9,8,7,{port / 256},{port % 256})"); // another address: the client must ignore it
                        break;
                    case "MLSD" or "LIST":
                        await Reply("150 listing");
                        await Data(async tls =>
                        {
                            foreach (var file in Files.Where(f => Size(0) is not null || !f.Key.StartsWith('.')))
                            {
                                await tls.WriteAsync(Encoding.UTF8.GetBytes($"type=file;size={file.Value.Length};modify=20261227100000; {file.Key}\r\n"), _stop.Token);
                            }
                        });
                        await Reply("226 done");
                        break;
                    case "STOR" when RefusesDataConnections:
                        await Reply("425 can't open data connection");
                        break;
                    case "STOR" when DropsOnStore:
                        return;
                    case "STOR":
                        await Reply("150 send it");
                        using (var content = new MemoryStream())
                        {
                            await Data(tls => tls.CopyToAsync(content, _stop.Token));
                            Files[Name(argument)] = content.ToArray();
                        }

                        Stored?.Invoke();
                        await Reply("226 stored");
                        break;
                    case "SIZE":
                        await Reply(Size(0) is null ? "502 not supported" : Files.TryGetValue(Name(argument), out var sized) ? $"213 {Size(sized.Length)}" : "550 File not found");
                        break;
                    case "MDTM":
                        await Reply(Files.ContainsKey(Name(argument)) ? "213 20261227100000" : "550 File not found");
                        break;
                    case "DELE":
                        await Reply(Files.TryRemove(Name(argument), out _) ? "250 deleted" : "550 File not found");
                        break;
                    case "RNFR":
                        from = Name(argument);
                        await Reply(Files.ContainsKey(from) ? "350 and then" : "550 File not found");
                        break;
                    case "RNTO":
                        var scripted = OnRename(++_renames);
                        if (scripted is "drop")
                        {
                            return;
                        }

                        if (scripted is not null and not "rename+drop")
                        {
                            await Reply(scripted);
                            break;
                        }

                        if (RefusesToReplace && Files.ContainsKey(Name(argument)))
                        {
                            await Reply("553 file exists");
                            break;
                        }

                        Files.TryRemove(from, out var moved);
                        Files[Name(argument)] = moved!;
                        if (scripted is "rename+drop")
                        {
                            return;
                        }

                        await Reply("250 renamed");
                        break;
                    case "QUIT":
                        await Reply("221 bye");
                        return;
                    default:
                        await Reply("502 not supported");
                        break;
                }
            }
        }
        finally
        {
            passive?.Stop();
        }
    }
}
