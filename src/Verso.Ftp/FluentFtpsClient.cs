using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using FluentFTP;
using FluentFTP.Exceptions;
using Microsoft.Extensions.DependencyInjection;
using Verso.Application.Ftps;
using Verso.Application.Sftp;
using Verso.Domain.Connections;

namespace Verso.Ftp;

public static class FtpsClientRegistration
{
    /// <summary>Worker only: the FluentFTP client of ADR 0064. The checks around it (<c>AddVersoFtpsConnections</c>) are registered by Infrastructure. The API never calls this.</summary>
    public static IServiceCollection AddVersoFtpsClient(this IServiceCollection services)
    {
        services.AddSingleton<IFtpsClient, FluentFtpsClient>();
        return services;
    }
}

/// <summary>
/// FTPS through FluentFTP (MIT), ADR 0064. The host is resolved ONCE and the connection goes to that address (blocked addresses refused). TLS 1.2 or 1.3
/// on the control and every data connection, never plain FTP and never CCC; passive data connections always to the control connection's address (EPSV,
/// or PASV with the server's address ignored). The certificate is checked in <c>ValidateCertificate</c>, during the TLS handshake and so before the login
/// is sent. Messages are Verso's own (<see cref="FtpsMessages"/>): the server's text can name paths and users.
/// </summary>
internal sealed class FluentFtpsClient(Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null) : IFtpsClient
{
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> resolve = resolve ?? ((host, ct) => Dns.GetHostAddressesAsync(host, ct));

    public async Task<FtpsProbeResult> ProbeAsync(FtpsSettings settings, CancellationToken ct)
    {
        var seen = new CertificateBox(reportTrust: true);
        try
        {
            var (client, error) = await OpenAsync(settings, seen, ct);
            if (error is not null)
            {
                return FtpsProbeResult.Failure(error, seen.Thumbprint, seen.Trusted);
            }

            await using (client!)
            {
                var count = 0;
                foreach (var _ in await client!.GetListing(ct))
                {
                    if (++count >= 10_000)
                    {
                        break;
                    }
                }

                await client.Disconnect(ct);
                return FtpsProbeResult.Success(count, seen.Thumbprint, seen.Trusted);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return FtpsProbeResult.Failure(CodeFor(ex, seen), seen.Thumbprint, seen.Trusted);
        }
    }

    public async Task<ISftpFolderSession> OpenFolderAsync(FtpsSettings settings, CancellationToken ct)
    {
        var seen = new CertificateBox(reportTrust: false);
        AsyncFtpClient? client;
        string? error;
        try
        {
            (client, error) = await OpenAsync(settings, seen, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw new SftpInputException(CodeFor(ex, seen));
        }

        return error is not null ? throw new SftpInputException(error) : new FolderSession(client!);
    }

    public async Task<FtpsUploadResult> UploadAsync(FtpsSettings settings, SftpUploadPlan plan, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var seen = new CertificateBox(reportTrust: false);
        var (client, error) = await OpenAsync(settings, seen, ct);
        if (error is not null)
        {
            return FtpsUploadResult.Known(error, error is "ftps.unreachable" or "ftps.timeout" or "ftps.protocol_error", clock.ElapsedMilliseconds);
        }

        await using (client!)
        {
            var result = await WriteAsync(client!, settings, plan, seen, ct);
            await QuietlyAsync(async () =>
            {
                using var deadline = Finishing(settings);
                await client!.Disconnect(deadline.Token);
            });
            return result with { DurationMs = clock.ElapsedMilliseconds };
        }
    }

    private static async Task<FtpsUploadResult> WriteAsync(AsyncFtpClient client, FtpsSettings settings, SftpUploadPlan plan, CertificateBox seen, CancellationToken ct)
    {
        var folder = FtpPaths.Folder(plan.Folder);
        var final = FtpPaths.Join(folder, plan.FileName);
        var temp = FtpPaths.Join(folder, plan.TempName);
        FtpListItem? existing;
        try
        {
            // CWD says whether the folder exists: some servers answer a listing of a missing folder with an empty one.
            try
            {
                await client.SetWorkingDirectory(folder, ct);
            }
            catch (FtpCommandException ex) when (ex.CompletionCode == "550")
            {
                return FtpsUploadResult.Known("ftps.folder_not_found", retryable: false);
            }

            // Names are compared ignoring case: on a Windows server INV-1.pdf and inv-1.PDF are the same file.
            var taken = (await client.GetListing(folder, ct)).Where(i => string.Equals(i.Name, plan.FileName, StringComparison.OrdinalIgnoreCase)).ToList();
            existing = taken.FirstOrDefault(i => i.Name == plan.FileName) ?? taken.FirstOrDefault();
            if (existing is not null && !plan.Overwrite)
            {
                return FtpsUploadResult.Known("ftps.file_exists", retryable: false);
            }

            if (existing is { Type: not FtpObjectType.File })
            {
                return FtpsUploadResult.Known("ftps.write_failed", retryable: false); // a folder (or link) has this name: never replaced
            }

            // The bytes under a temporary name (STOR replaces the step's own temporary file on a retry), then their size as the server sees it.
            using (var content = new MemoryStream(plan.Content, writable: false))
            {
                if (await client.UploadStream(content, temp, FtpRemoteExists.NoCheck, createRemoteDir: false, progress: null, token: ct) != FtpStatus.Success)
                {
                    await DeleteQuietlyAsync(client, settings, temp);
                    return FtpsUploadResult.Known("ftps.write_failed", retryable: true);
                }
            }

            var size = await client.GetFileSize(temp, -1, ct);
            if (size < 0)
            {
                size = (await client.GetListing(folder, ct)).FirstOrDefault(i => i.Name == plan.TempName)?.Size ?? -1;
            }

            if (size != plan.Content.LongLength)
            {
                await DeleteQuietlyAsync(client, settings, temp);
                return size < 0 ? FtpsUploadResult.Known("ftps.size_unavailable", retryable: false) : FtpsUploadResult.Known("ftps.size_mismatch", retryable: true);
            }

            // An FTP rename may silently replace a file, so without "overwrite" the name is checked once more right before it.
            if (!plan.Overwrite && await client.FileExists(final, ct))
            {
                await DeleteQuietlyAsync(client, settings, temp);
                return FtpsUploadResult.Known("ftps.file_exists", retryable: false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            await DeleteQuietlyAsync(client, settings, temp);
            var (code, retryable) = WriteFailure(ex, seen);
            return FtpsUploadResult.Known(code, retryable);
        }

        ct.ThrowIfCancellationRequested();
        return await PutInPlaceAsync(client, settings, existing, temp, final, plan.TempName, folder);
    }

    /// <summary>
    /// The renames (ADR 0080, points 4 and 5). Not stopped by a shutdown half-way (bounded by its own deadline). A rename the server clearly refused did not
    /// happen; one without a clear answer leaves the outcome unknown.
    /// </summary>
    private static async Task<FtpsUploadResult> PutInPlaceAsync(AsyncFtpClient client, FtpsSettings settings, FtpListItem? existing, string temp, string final, string tempName, string folder)
    {
        using var deadline = Finishing(settings);
        switch (await RenameAsync(client, temp, final, deadline.Token))
        {
            case Renamed.Yes:
                return FtpsUploadResult.Success(existing is not null, 0);
            case Renamed.Unknown:
                return FtpsUploadResult.Unknown();
        }

        if (existing is null)
        {
            await DeleteQuietlyAsync(client, settings, temp);
            return FtpsUploadResult.Known("ftps.write_failed", retryable: false);
        }

        // Overwrite on a server that refuses to rename onto a file: the old one is moved aside, never deleted first.
        var old = FtpPaths.Join(folder, existing.Name);
        var aside = FtpPaths.Join(folder, Path.ChangeExtension(tempName, ".old"));
        await DeleteQuietlyAsync(client, settings, aside); // left by an earlier attempt of this step; the current file is still in place
        switch (await RenameAsync(client, old, aside, deadline.Token))
        {
            case Renamed.Unknown:
                return FtpsUploadResult.Unknown();
            case Renamed.Refused:
                await DeleteQuietlyAsync(client, settings, temp);
                return FtpsUploadResult.Known("ftps.write_failed", retryable: false);
        }

        switch (await RenameAsync(client, temp, final, deadline.Token))
        {
            case Renamed.Yes:
                await DeleteQuietlyAsync(client, settings, aside);
                return FtpsUploadResult.Success(replaced: true, 0);
            case Renamed.Unknown:
                return FtpsUploadResult.Unknown();
        }

        if (await RenameAsync(client, aside, old, deadline.Token) != Renamed.Yes)
        {
            return FtpsUploadResult.Unknown(); // the old file is still under its .old name: a person has to look
        }

        await DeleteQuietlyAsync(client, settings, temp);
        return FtpsUploadResult.Known("ftps.write_failed", retryable: false);
    }

    private enum Renamed
    {
        Yes,
        Refused,
        Unknown,
    }

    private static async Task<Renamed> RenameAsync(AsyncFtpClient client, string from, string to, CancellationToken ct)
    {
        try
        {
            await client.Rename(from, to, ct);
            return Renamed.Yes;
        }
        catch (FtpCommandException ex) when (ex.CompletionCode is { Length: 3 } code && code[0] is '4' or '5' && ex.CompletionCode != "421")
        {
            return Renamed.Refused; // 421 (closing the connection) and an empty answer say nothing about the rename
        }
        catch (Exception)
        {
            return Renamed.Unknown;
        }
    }

    private static CancellationTokenSource Finishing(FtpsSettings settings) => new(settings.Timeout + TimeSpan.FromSeconds(10));

    private static async Task QuietlyAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception)
        {
            // cleaning up after the outcome is already known
        }
    }

    private static Task DeleteQuietlyAsync(AsyncFtpClient client, FtpsSettings settings, string path) => QuietlyAsync(async () =>
    {
        if (client.IsConnected)
        {
            using var deadline = Finishing(settings);
            await client.DeleteFile(path, deadline.Token);
        }
    });

    /// <summary>Verso's code for a failure after signing in and before the rename, and whether trying again can help.</summary>
    private static (string Code, bool Retryable) WriteFailure(Exception ex, CertificateBox seen)
    {
        if (seen.Refused is not null)
        {
            return (seen.Refused, false);
        }

        for (var e = ex; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case FtpCommandException { CompletionCode: "425" }:
                    return ("ftps.data_connection_refused", true);
                case FtpCommandException { CompletionCode: "522" }:
                case AuthenticationException:
                    return ("ftps.data_connection_refused", false);
                case FtpCommandException { CompletionCode: "530" or "532" or "550" or "553" }:
                    return ("ftps.permission_denied", false);
                case FtpCommandException { CompletionCode: "421" or "426" }:
                    return ("ftps.unreachable", true);
                case FtpCommandException c:
                    return ("ftps.write_failed", c.CompletionCode is not { Length: > 0 } code || code[0] != '5');
                case TimeoutException:
                case OperationCanceledException:
                    return ("ftps.timeout", true);
                case SocketException { SocketErrorCode: SocketError.ConnectionRefused or SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.TimedOut }:
                    return ("ftps.data_connection_refused", true); // signed in already: only the data connection is opened now
                case SocketException:
                case IOException:
                    return ("ftps.unreachable", true);
            }
        }

        return ("ftps.write_failed", true);
    }

    /// <summary>One signed-in client for an FTPS folder poll. Failures become <see cref="SftpInputException"/> with Verso's codes, never the server's text.</summary>
    private sealed class FolderSession(AsyncFtpClient client) : ISftpFolderSession
    {
        public async Task<IReadOnlyList<SftpRemoteFile>> ListAsync(string folder, int max, CancellationToken ct)
        {
            var files = new List<SftpRemoteFile>();
            try
            {
                // MLSD where the server has it; otherwise LIST, with MDTM asked for each entry (both UTC, RFC 3659).
                foreach (var item in await client.GetListing(FtpPaths.Folder(folder), FtpListOption.Modify | FtpListOption.Size, ct))
                {
                    if (item.Type == FtpObjectType.File && !item.Name.StartsWith('.') && !item.Name.Contains('/', StringComparison.Ordinal) && item.Name.Length > 0)
                    {
                        files.Add(new SftpRemoteFile(item.Name, Math.Max(0, item.Size), ToUtc(item.Modified)));
                        if (files.Count >= max)
                        {
                            break;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                throw Fail(ex, missing: "ftps.folder_not_found");
            }

            return files;
        }

        public async Task<byte[]?> ReadAsync(string folder, string name, long maxBytes, CancellationToken ct)
        {
            var path = FtpPaths.Join(FtpPaths.Folder(folder), name);
            try
            {
                if (await client.GetFileSize(path, -1, ct) > maxBytes)
                {
                    return null;
                }

                using var output = new CappedStream(maxBytes);
                if (!await client.DownloadStream(output, path, 0, null, ct))
                {
                    throw new SftpInputException("ftps.read_failed");
                }

                return output.ToArray();
            }
            catch (CappedStream.TooLargeException)
            {
                return null; // the file grew past the limit while it was read
            }
            catch (Exception ex) when (ex is not SftpInputException && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
            {
                if (ex.InnerException is CappedStream.TooLargeException)
                {
                    return null;
                }

                throw Fail(ex, missing: "ftps.read_failed");
            }
        }

        public async Task MoveAsync(string folder, string name, string toFolder, string otherName, CancellationToken ct)
        {
            var from = FtpPaths.Join(FtpPaths.Folder(folder), name);
            var target = FtpPaths.Join(FtpPaths.Folder(toFolder), name);
            try
            {
                // Some servers let a rename replace a file: never rename onto a name that is taken (ADR 0064, point 5).
                if (await client.FileExists(target, ct))
                {
                    target = FtpPaths.Join(FtpPaths.Folder(toFolder), otherName);
                    if (await client.FileExists(target, ct))
                    {
                        throw new SftpInputException("ftps.read_failed");
                    }
                }

                await client.Rename(from, target, ct);
            }
            catch (Exception ex) when (ex is not SftpInputException && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
            {
                throw Fail(ex, missing: "ftps.folder_not_found");
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (client.IsConnected)
                {
                    await client.Disconnect(CancellationToken.None);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // the session is over either way
            }

            await client.DisposeAsync();
        }

        private static SftpInputException Fail(Exception ex, string missing)
        {
            for (var e = ex; e is not null; e = e.InnerException)
            {
                switch (e)
                {
                    case FtpCommandException { CompletionCode: "550" }:
                        return new SftpInputException(missing);
                    case FtpCommandException { CompletionCode: "530" or "532" or "553" }:
                        return new SftpInputException("ftps.permission_denied");
                    case TimeoutException:
                        return new SftpInputException("ftps.timeout");
                    case SocketException or IOException:
                        return new SftpInputException("ftps.unreachable");
                    case FtpCommandException:
                        return new SftpInputException("ftps.read_failed");
                }
            }

            return new SftpInputException("ftps.read_failed");
        }

        private static DateTimeOffset ToUtc(DateTime modified) =>
            modified == DateTime.MinValue ? DateTimeOffset.UnixEpoch : new DateTimeOffset(DateTime.SpecifyKind(modified, DateTimeKind.Utc));
    }

    /// <summary>What the server's certificate looked like and whether it was refused (filled in during the handshake).</summary>
    private sealed class CertificateBox(bool reportTrust)
    {
        public bool ReportTrust { get; } = reportTrust;
        public string? Thumbprint { get; set; }
        public bool? Trusted { get; set; }
        public string? Refused { get; set; }
        public string? Accepted { get; set; }
    }

    /// <summary>Resolves, refuses blocked addresses, connects over TLS (certificate checked during the handshake) and signs in.</summary>
    private async Task<(AsyncFtpClient? Client, string? Error)> OpenAsync(FtpsSettings settings, CertificateBox seen, CancellationToken ct)
    {
        if (settings.Encryption is not (FtpsConnection.Explicit or FtpsConnection.Implicit))
        {
            return (null, "ftps.tls_not_available"); // never plain FTP
        }

        IPAddress[] addresses;
        try
        {
            addresses = IPAddress.TryParse(settings.Host, out var literal) ? [literal] : await resolve(settings.Host, ct);
        }
        catch (SocketException)
        {
            return (null, "ftps.unreachable");
        }

        if (addresses.Length == 0)
        {
            return (null, "ftps.unreachable");
        }

        if (addresses.Any(SftpAddresses.IsBlocked))
        {
            return (null, "ftps.blocked_address");
        }

        var address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses[0];
        var client = new AsyncFtpClient(address.ToString(), settings.UserName, settings.Password, settings.Port, Config(settings, address));
        client.ValidateCertificate += (_, e) => e.Accept = Accept(e.Certificate, settings, seen);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(settings.Timeout + TimeSpan.FromSeconds(10));
        try
        {
            await client.Connect(deadline.Token);
            return (client, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            await client.DisposeAsync();
            return (null, CodeFor(ex, seen));
        }
    }

    internal static FtpConfig Config(FtpsSettings settings, IPAddress address)
    {
        var timeout = (int)Math.Clamp(settings.Timeout.TotalMilliseconds, 1_000, 120_000);
        return new FtpConfig
        {
            EncryptionMode = settings.Encryption == FtpsConnection.Implicit ? FtpEncryptionMode.Implicit : FtpEncryptionMode.Explicit,
            DataConnectionEncryption = true, // PROT P: files are encrypted too
            EncryptAuthenticationOnly = false, // never CCC
            SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            ValidateAnyCertificate = false,
            ValidateCertificateRevocation = false, // checked by FtpsCertificates.IsTrustedBySystem, which accepts an unknown status
            // Passive only, and always to the control connection's address: a server can't steer a data connection elsewhere.
            DataConnectionType = address.AddressFamily == AddressFamily.InterNetworkV6 ? FtpDataConnectionType.EPSV : FtpDataConnectionType.PASVEX,
            ConnectTimeout = timeout,
            ReadTimeout = timeout,
            DataConnectionConnectTimeout = timeout,
            DataConnectionReadTimeout = timeout,
            SelfConnectMode = FtpSelfConnectMode.Never,
            RetryAttempts = 1,
            TimeConversion = FtpDate.UTC,
            ServerTimeZone = TimeZoneInfo.Utc,
            ClientTimeZone = TimeZoneInfo.Utc,
            LogToConsole = false,
            LogHost = false,
            LogUserName = false,
            LogPassword = false,
        };
    }

    /// <summary>
    /// The certificate check (control and data connections). The first certificate is checked in full; a data connection showing the same certificate is
    /// accepted, any other is checked again.
    /// </summary>
    private static bool Accept(X509Certificate? presented, FtpsSettings settings, CertificateBox seen)
    {
        if (presented is null)
        {
            seen.Refused ??= settings.PinnedThumbprint.Length > 0 ? "ftps.certificate_mismatch" : "ftps.certificate_untrusted";
            return false;
        }

        using var certificate = X509CertificateLoader.LoadCertificate(presented.GetRawCertData());
        var thumbprint = FtpsCertificates.Thumbprint(certificate);
        seen.Thumbprint ??= thumbprint;
        if (seen.Accepted == thumbprint)
        {
            return true;
        }

        bool? trusted = null;
        bool Trusted(X509Certificate2 c, string host) => trusted ??= FtpsCertificates.IsTrustedBySystem(c, host);
        if (seen.ReportTrust && seen.Trusted is null)
        {
            seen.Trusted = Trusted(certificate, settings.Host);
        }

        var refused = FtpsCertificates.Check(certificate, settings.Host, settings.PinnedThumbprint, Trusted);
        if (refused is not null)
        {
            seen.Refused ??= refused;
            return false;
        }

        seen.Accepted ??= thumbprint;
        return true;
    }

    /// <summary>Verso's code for a failure. A refused certificate wins: the handshake then fails in ways that vary.</summary>
    private static string CodeFor(Exception ex, CertificateBox seen)
    {
        if (seen.Refused is not null)
        {
            return seen.Refused;
        }

        for (var e = ex; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case FtpInvalidCertificateException:
                    return "ftps.certificate_untrusted";
                case FtpSecurityNotAvailableException:
                case AuthenticationException:
                    return "ftps.tls_not_available";
                case FtpAuthenticationException:
                    return "ftps.login_failed";
                case FtpCommandException { CompletionCode: "530" }:
                    return "ftps.login_failed";
                case FtpCommandException { CompletionCode: "550" }:
                    return "ftps.folder_not_found";
                case TimeoutException:
                case OperationCanceledException:
                    return "ftps.timeout";
                case SocketException:
                case IOException:
                    return "ftps.unreachable";
                case FtpException:
                    return "ftps.protocol_error";
            }
        }

        return "ftps.unreachable";
    }
}

/// <summary>Remote paths: always <c>/</c>, no trailing slash except the root.</summary>
internal static class FtpPaths
{
    public static string Folder(string folder)
    {
        var trimmed = folder.Trim();
        return trimmed.Length > 1 ? trimmed.TrimEnd('/') : "/";
    }

    public static string Join(string folder, string name) => folder == "/" ? "/" + name : folder + "/" + name;
}

/// <summary>A memory stream that refuses to grow past a limit (a file that grew while it was read).</summary>
internal sealed class CappedStream(long max) : MemoryStream
{
    internal sealed class TooLargeException : IOException;

    public override void Write(byte[] buffer, int offset, int count)
    {
        Guard(count);
        base.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Guard(buffer.Length);
        base.Write(buffer);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        Guard(count);
        return base.WriteAsync(buffer, offset, count, cancellationToken);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Guard(buffer.Length);
        return base.WriteAsync(buffer, cancellationToken);
    }

    public override void WriteByte(byte value)
    {
        Guard(1);
        base.WriteByte(value);
    }

    private void Guard(int count)
    {
        if (Length + count > max)
        {
            throw new TooLargeException();
        }
    }
}
