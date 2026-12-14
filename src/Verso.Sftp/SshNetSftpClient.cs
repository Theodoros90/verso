using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;
using Verso.Application.Sftp;
using Verso.Domain.Connections;
using IVersoSftpClient = Verso.Application.Sftp.ISftpClient;

namespace Verso.Sftp;

public static class SftpClientRegistration
{
    /// <summary>Worker only: the SSH.NET client of ADR 0040. The checks around it (<c>AddVersoSftpConnections</c>) are registered by Infrastructure. The API never calls this.</summary>
    public static IServiceCollection AddVersoSftpClient(this IServiceCollection services)
    {
        services.AddSingleton<IVersoSftpClient, SshNetSftpClient>();
        return services;
    }
}

/// <summary>
/// SFTP through SSH.NET (MIT). The host is resolved ONCE and the connection goes to that address (blocked addresses refused); the host key is compared
/// with the pinned fingerprint in <c>HostKeyReceived</c>, which SSH.NET raises before it authenticates, so a wrong server never sees the password or the
/// key. Messages are Verso's own (<see cref="SftpMessages"/>): the server's text can name paths and users.
/// </summary>
internal sealed class SshNetSftpClient(Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null) : IVersoSftpClient
{
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> resolve = resolve ?? ((host, ct) => Dns.GetHostAddressesAsync(host, ct));

    public async Task<SftpProbeResult> ProbeAsync(SftpSettings settings, CancellationToken ct)
    {
        var presented = new FingerprintBox();
        try
        {
            var opened = await OpenAsync(settings, presented, ct);
            if (opened.Error is { } error)
            {
                return SftpProbeResult.Failure(error.Code, presented.Value);
            }

            using var client = opened.Client!;
            var count = 0;
            await foreach (var _ in client.ListDirectoryAsync(".", ct))
            {
                if (++count >= 10_000)
                {
                    break;
                }
            }

            client.Disconnect();
            return SftpProbeResult.Success(count, presented.Value);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return SftpProbeResult.Failure(CodeFor(ex, settings, presented).Code, presented.Value);
        }
    }

    public async Task<SftpUploadResult> UploadAsync(SftpSettings settings, SftpUploadPlan plan, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        if (string.IsNullOrEmpty(settings.PinnedFingerprint))
        {
            return SftpUploadResult.Known("sftp.host_key_not_pinned", retryable: false); // the service checks first; never upload to an unpinned server
        }

        var folder = SftpPaths.Folder(plan.Folder);
        var final = SftpPaths.Join(folder, plan.FileName);
        var temp = SftpPaths.Join(folder, plan.TempName);
        var renameSent = false;
        var presented = new FingerprintBox();
        SftpClient? client = null;
        try
        {
            var opened = await OpenAsync(settings, presented, ct);
            if (opened.Error is { } error)
            {
                return SftpUploadResult.Known(error.Code, error.Retryable, clock.ElapsedMilliseconds);
            }

            client = opened.Client!;

            // The folder must exist and be a folder: Verso never creates folders.
            var attributes = await client.GetAttributesAsync(folder, ct);
            if (!attributes.IsDirectory)
            {
                return SftpUploadResult.Known("sftp.folder_not_found", retryable: false, clock.ElapsedMilliseconds);
            }

            var existed = await client.ExistsAsync(final, ct);
            if (existed && !plan.Overwrite)
            {
                return SftpUploadResult.Known("sftp.file_exists", retryable: false, clock.ElapsedMilliseconds);
            }

            // 1. The bytes under a temporary name (a retry of the same step overwrites its own temporary file), then their size checked on the server.
            using (var content = new MemoryStream(plan.Content, writable: false))
            {
                await client.UploadFileAsync(content, temp, true, null, ct);
            }

            if ((await client.GetAttributesAsync(temp, ct)).Size != plan.Content.LongLength)
            {
                await TryDeleteAsync(client, temp);
                return SftpUploadResult.Known("sftp.size_mismatch", retryable: true, clock.ElapsedMilliseconds);
            }

            // 2. The rename. From the moment it is sent, a failure the server did not answer leaves the outcome unknown (ADR 0040, point 6).
            if (plan.Overwrite && existed)
            {
                try
                {
                    renameSent = true;
                    client.RenameFile(temp, final, true); // posix-rename@openssh.com replaces in one step
                }
                catch (NotSupportedException)
                {
                    // Thrown by SSH.NET before anything is sent when the server lacks the extension: delete the old file, then rename.
                    await client.DeleteFileAsync(final, ct);
                    await client.RenameFileAsync(temp, final, ct);
                }
            }
            else
            {
                renameSent = true;
                await client.RenameFileAsync(temp, final, ct); // plain SFTP rename never overwrites
            }

            client.Disconnect();
            return SftpUploadResult.Success(existed, clock.ElapsedMilliseconds);
        }
        catch (SftpPathNotFoundException) when (!renameSent)
        {
            return SftpUploadResult.Known("sftp.folder_not_found", retryable: false, clock.ElapsedMilliseconds);
        }
        catch (SftpException) when (renameSent && client is { IsConnected: true })
        {
            // The server answered the rename with a failure status: it did not happen. A file that appeared meanwhile is the "exists" case.
            var exists = await ExistsQuietlyAsync(client, final);
            await TryDeleteAsync(client, temp);
            return exists && !plan.Overwrite
                ? SftpUploadResult.Known("sftp.file_exists", retryable: false, clock.ElapsedMilliseconds)
                : SftpUploadResult.Known("sftp.write_failed", retryable: false, clock.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (renameSent)
            {
                return SftpUploadResult.Unknown(clock.ElapsedMilliseconds);
            }

            if (client is { IsConnected: true })
            {
                await TryDeleteAsync(client, temp);
            }

            var (code, retryable) = CodeFor(ex, settings, presented);
            return SftpUploadResult.Known(code, retryable, clock.ElapsedMilliseconds);
        }
        finally
        {
            client?.Dispose();
        }
    }

    public async Task<ISftpFolderSession> OpenFolderAsync(SftpSettings settings, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(settings.PinnedFingerprint))
        {
            throw new SftpInputException("sftp.host_key_not_pinned"); // the poll checks first; never sign in to an unpinned server
        }

        var presented = new FingerprintBox();
        OpenResult opened;
        try
        {
            opened = await OpenAsync(settings, presented, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw new SftpInputException(CodeFor(ex, settings, presented).Code);
        }

        return opened.Error is { } error ? throw new SftpInputException(error.Code) : new FolderSession(opened.Client!);
    }

    /// <summary>One signed-in client for an SFTP folder poll. Failures become <see cref="SftpInputException"/> with Verso's codes, never the server's text.</summary>
    private sealed class FolderSession(SftpClient client) : ISftpFolderSession
    {
        public async Task<IReadOnlyList<SftpRemoteFile>> ListAsync(string folder, int max, CancellationToken ct)
        {
            var files = new List<SftpRemoteFile>();
            try
            {
                await foreach (var entry in client.ListDirectoryAsync(SftpPaths.Folder(folder), ct))
                {
                    if (entry.IsRegularFile && !entry.Name.StartsWith('.') && !entry.Name.Contains('/', StringComparison.Ordinal))
                    {
                        files.Add(new SftpRemoteFile(entry.Name, entry.Length, new DateTimeOffset(entry.LastWriteTimeUtc, TimeSpan.Zero)));
                        if (files.Count >= max)
                        {
                            break;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                throw Fail(ex);
            }

            return files;
        }

        public async Task<byte[]?> ReadAsync(string folder, string name, long maxBytes, CancellationToken ct)
        {
            var path = SftpPaths.Join(SftpPaths.Folder(folder), name);
            try
            {
                if ((await client.GetAttributesAsync(path, ct)).Size > maxBytes)
                {
                    return null;
                }

                using var output = new MemoryStream();
                await client.DownloadFileAsync(path, output, ct);
                return output.Length > maxBytes ? null : output.ToArray();
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                throw Fail(ex);
            }
        }

        public async Task MoveAsync(string folder, string name, string toFolder, string otherName, CancellationToken ct)
        {
            var from = SftpPaths.Join(SftpPaths.Folder(folder), name);
            var target = SftpPaths.Join(SftpPaths.Folder(toFolder), name);
            try
            {
                if (await client.ExistsAsync(target, ct))
                {
                    target = SftpPaths.Join(SftpPaths.Folder(toFolder), otherName);
                }

                await client.RenameFileAsync(from, target, ct); // plain SFTP rename never overwrites
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                throw Fail(ex);
            }
        }

        public ValueTask DisposeAsync()
        {
            try
            {
                if (client.IsConnected)
                {
                    client.Disconnect();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // the session is over either way
            }

            client.Dispose();
            return ValueTask.CompletedTask;
        }

        private static SftpInputException Fail(Exception ex)
        {
            for (var e = ex; e is not null; e = e.InnerException)
            {
                switch (e)
                {
                    case SftpPermissionDeniedException:
                        return new SftpInputException("sftp.permission_denied");
                    case SftpPathNotFoundException:
                        return new SftpInputException("sftp.folder_not_found");
                    case SshOperationTimeoutException or TimeoutException:
                        return new SftpInputException("sftp.timeout");
                    case SocketException or SshConnectionException or IOException:
                        return new SftpInputException("sftp.unreachable");
                    case SftpException:
                        return new SftpInputException("sftp.read_failed");
                }
            }

            return new SftpInputException("sftp.read_failed");
        }
    }

    private sealed class FingerprintBox
    {
        public string? Value { get; set; }
    }

    private sealed record OpenResult(SftpClient? Client, (string Code, bool Retryable)? Error);

    /// <summary>Resolves, refuses blocked addresses, reads the private key, connects (host key compared before authentication) and signs in.</summary>
    private async Task<OpenResult> OpenAsync(SftpSettings settings, FingerprintBox presented, CancellationToken ct)
    {
        IPAddress[] addresses;
        try
        {
            addresses = IPAddress.TryParse(settings.Host, out var literal) ? [literal] : await resolve(settings.Host, ct);
        }
        catch (SocketException)
        {
            return new OpenResult(null, ("sftp.unreachable", true));
        }

        if (addresses.Length == 0)
        {
            return new OpenResult(null, ("sftp.unreachable", true));
        }

        if (addresses.Any(SftpAddresses.IsBlocked))
        {
            return new OpenResult(null, ("sftp.blocked_address", false));
        }

        var address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses[0];
        AuthenticationMethod method;
        if (string.IsNullOrEmpty(settings.PinnedFingerprint))
        {
            // Test connection without a pinned key: stop after reading the host key. The method below is never used (CanTrust is false).
            method = new NoneAuthenticationMethod(settings.UserName);
        }
        else if (settings.AuthMethod == SftpConnection.PrivateKey)
        {
            try
            {
                using var keyStream = new MemoryStream(Encoding.UTF8.GetBytes(settings.Secret));
                var key = string.IsNullOrEmpty(settings.Passphrase) ? new PrivateKeyFile(keyStream) : new PrivateKeyFile(keyStream, settings.Passphrase);
                method = new PrivateKeyAuthenticationMethod(settings.UserName, key);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new OpenResult(null, ("sftp.key_invalid", false));
            }
        }
        else
        {
            method = new PasswordAuthenticationMethod(settings.UserName, settings.Secret);
        }

        var info = new ConnectionInfo(address.ToString(), settings.Port, settings.UserName, method) { Timeout = settings.Timeout };
        var client = new SftpClient(info) { OperationTimeout = settings.Timeout < TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : settings.Timeout };
        var pinned = SftpRules.NormaliseFingerprint(settings.PinnedFingerprint);
        client.HostKeyReceived += (_, e) =>
        {
            presented.Value = "SHA256:" + e.FingerPrintSHA256;
            e.CanTrust = pinned.Length > 0 && string.Equals(presented.Value, pinned, StringComparison.Ordinal);
        };

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(settings.Timeout + TimeSpan.FromSeconds(5));
        try
        {
            await client.ConnectAsync(deadline.Token);
            return new OpenResult(client, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            client.Dispose();
            return new OpenResult(null, CodeFor(ex, settings, presented));
        }
    }

    /// <summary>Verso's code for a failure, and whether trying again can help (network trouble yes, configuration no).</summary>
    private static (string Code, bool Retryable) CodeFor(Exception ex, SftpSettings settings, FingerprintBox presented)
    {
        // The host key was refused in HostKeyReceived: SSH.NET then fails the key exchange (the reason it gives varies), so decide from what was shown.
        var pinned = SftpRules.NormaliseFingerprint(settings.PinnedFingerprint);
        if (ex is SshConnectionException && presented.Value is not null && !string.Equals(presented.Value, pinned, StringComparison.Ordinal))
        {
            return (pinned.Length == 0 ? "sftp.host_key_not_pinned" : "sftp.host_key_mismatch", false);
        }

        for (var e = ex; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case SshConnectionException { DisconnectReason: DisconnectReason.HostKeyNotVerifiable }:
                    return (pinned.Length == 0 ? "sftp.host_key_not_pinned" : "sftp.host_key_mismatch", false);
                case SshAuthenticationException:
                    return ("sftp.login_failed", false);
                case SftpPermissionDeniedException:
                    return ("sftp.permission_denied", false);
                case SftpPathNotFoundException:
                    return ("sftp.folder_not_found", false);
                case SshOperationTimeoutException:
                case TimeoutException:
                case OperationCanceledException:
                    return ("sftp.timeout", true);
                case SocketException:
                case SshConnectionException:
                case IOException:
                    return ("sftp.unreachable", true);
                case SftpException:
                    return ("sftp.write_failed", true);
                case SshException:
                    return ("sftp.protocol_error", true);
            }
        }

        return ("sftp.unreachable", true);
    }

    private static async Task TryDeleteAsync(SftpClient client, string path)
    {
        try
        {
            if (client.IsConnected)
            {
                await client.DeleteFileAsync(path, CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Best effort: a left-over .part file is ignored by the partner and overwritten by a retry.
        }
    }

    private static async Task<bool> ExistsQuietlyAsync(SftpClient client, string path)
    {
        try
        {
            return await client.ExistsAsync(path, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }
}

/// <summary>Remote paths: always <c>/</c>, no trailing slash except the root.</summary>
internal static class SftpPaths
{
    public static string Folder(string folder)
    {
        var trimmed = folder.Trim();
        return trimmed.Length > 1 ? trimmed.TrimEnd('/') : "/";
    }

    public static string Join(string folder, string name) => folder == "/" ? "/" + name : folder + "/" + name;
}
