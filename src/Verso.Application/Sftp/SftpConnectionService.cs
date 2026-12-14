using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Mail;
using Verso.Domain.Audit;
using Verso.Domain.Connections;

namespace Verso.Application.Sftp;

/// <summary>
/// SFTP connection use cases (ADR 0040): create, update, deactivate and activate. Every change is audited with changed field names, never a value,
/// the password, the key or the passphrase, which are encrypted before they reach the database and never returned.
/// </summary>
public sealed class SftpConnectionService(IVersoDbContext db, ICurrentUser user, TimeProvider clock, ISecretProtector secrets)
{
    public const string EntityType = "SftpConnection";

    public static class Actions
    {
        public const string Created = "SftpConnectionCreated";
        public const string Updated = "SftpConnectionUpdated";
        public const string SecretChanged = "SftpConnectionSecretChanged";
        public const string UploadsChanged = "SftpConnectionUploadsChanged";
        public const string ReadingChanged = "SftpConnectionReadingChanged";
        public const string Deactivated = "SftpConnectionDeactivated";
        public const string Activated = "SftpConnectionActivated";
    }

    public async Task<IReadOnlyList<SftpConnectionDto>> ListAsync(bool includeInactive, CancellationToken ct)
    {
        var query = db.SftpConnections.AsNoTracking();
        if (!includeInactive)
        {
            query = query.Where(c => c.IsActive);
        }

        return (await query.OrderBy(c => c.Key).ToListAsync(ct)).Select(ToDto).ToList();
    }

    /// <summary>What a workflow author needs to pick a connection in an Upload to SFTP step: active connections, by name. Never the host or the login.</summary>
    public async Task<IReadOnlyList<SftpConnectionOptionDto>> ListOptionsAsync(CancellationToken ct) =>
        await db.SftpConnections.AsNoTracking().Where(c => c.IsActive).OrderBy(c => c.Name)
            .Select(c => new SftpConnectionOptionDto(c.Key, c.Name, c.AllowUploads, c.AllowReading)).ToListAsync(ct);

    public async Task<Result<SftpConnectionDto>> CreateAsync(SaveSftpConnectionRequest request, CancellationToken ct)
    {
        var errors = Validate(request, null, out var f);
        if (errors is not null)
        {
            return AppError.Validation(errors);
        }

        var key = request.Key!.Trim();
        if (await db.SftpConnections.AnyAsync(c => c.Key == key, ct))
        {
            return KeyTaken(key);
        }

        var now = clock.GetUtcNow();
        var connection = SftpConnection.Create(key, f!.Name, f.Host, f.Port, f.UserName, f.AuthMethod, f.Fingerprint, f.Timeout, user.Id, now);
        var hasSecret = !string.IsNullOrEmpty(request.Secret);
        if (hasSecret)
        {
            connection.SetSecret(secrets.Protect(request.Secret!, SftpConnectionContexts.Secret(key)), user.Id, now);
        }

        var hasPassphrase = f.AuthMethod == SftpConnection.PrivateKey && !string.IsNullOrEmpty(request.Passphrase);
        if (hasPassphrase)
        {
            connection.SetPassphrase(secrets.Protect(request.Passphrase!, SftpConnectionContexts.Passphrase(key)), user.Id, now);
        }

        var allowUploads = request.AllowUploads == true;
        if (allowUploads)
        {
            connection.SetAllowUploads(true, user.Id, now);
        }

        var allowReading = request.AllowReading == true;
        if (allowReading)
        {
            connection.SetAllowReading(true, user.Id, now);
        }

        db.SftpConnections.Add(connection);
        Audit(Actions.Created, connection.Id, now, new { key, name = f.Name, authMethod = f.AuthMethod, hostKeyPinned = f.Fingerprint.Length > 0, hasSecret });
        if (allowUploads)
        {
            Audit(Actions.UploadsChanged, connection.Id, now, new { key, allowUploads });
        }

        if (allowReading)
        {
            Audit(Actions.ReadingChanged, connection.Id, now, new { key, allowReading });
        }

        if (hasSecret)
        {
            Audit(Actions.SecretChanged, connection.Id, now, new { key, secret = "set" });
        }

        if (hasPassphrase)
        {
            Audit(Actions.SecretChanged, connection.Id, now, new { key, passphrase = "set" });
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            if (await db.SftpConnections.AnyAsync(c => c.Key == key, CancellationToken.None))
            {
                return KeyTaken(key);
            }

            throw;
        }

        return ToDto(connection);
    }

    public async Task<Result<SftpConnectionDto>> UpdateAsync(Guid id, SaveSftpConnectionRequest request, CancellationToken ct)
    {
        if (await db.SftpConnections.SingleOrDefaultAsync(c => c.Id == id, ct) is not { } connection)
        {
            return NotFound(id);
        }

        var errors = Validate(request, connection.AuthMethod, out var f);
        if (errors is not null)
        {
            return AppError.Validation(errors);
        }

        var now = clock.GetUtcNow();
        var changed = new List<string>();
        void Note(string name, bool differs)
        {
            if (differs)
            {
                changed.Add(name);
            }
        }

        Note("name", connection.Name != f!.Name);
        Note("host", connection.Host != f.Host);
        Note("port", connection.Port != f.Port);
        Note("userName", connection.UserName != f.UserName);
        Note("hostKeyFingerprint", connection.HostKeyFingerprint != f.Fingerprint);
        Note("timeout", connection.TimeoutSeconds != f.Timeout);
        if (changed.Count > 0)
        {
            connection.Update(f.Name, f.Host, f.Port, f.UserName, f.Fingerprint, f.Timeout, user.Id, now);
            Audit(Actions.Updated, id, now, new { key = connection.Key, changed });
        }

        if (request.AllowUploads is { } wanted && wanted != connection.AllowUploads)
        {
            connection.SetAllowUploads(wanted, user.Id, now);
            Audit(Actions.UploadsChanged, id, now, new { key = connection.Key, allowUploads = wanted });
        }

        if (request.AllowReading is { } reading && reading != connection.AllowReading)
        {
            connection.SetAllowReading(reading, user.Id, now);
            Audit(Actions.ReadingChanged, id, now, new { key = connection.Key, allowReading = reading });
        }

        if (request.ClearSecret == true && connection.SecretProtected is not null)
        {
            connection.SetSecret(null, user.Id, now);
            Audit(Actions.SecretChanged, id, now, new { key = connection.Key, secret = "cleared" });
        }
        else if (!string.IsNullOrEmpty(request.Secret))
        {
            connection.SetSecret(secrets.Protect(request.Secret, SftpConnectionContexts.Secret(connection.Key)), user.Id, now);
            Audit(Actions.SecretChanged, id, now, new { key = connection.Key, secret = "set" });
        }

        if (connection.AuthMethod == SftpConnection.PrivateKey)
        {
            if (request.ClearPassphrase == true && connection.PassphraseProtected is not null)
            {
                connection.SetPassphrase(null, user.Id, now);
                Audit(Actions.SecretChanged, id, now, new { key = connection.Key, passphrase = "cleared" });
            }
            else if (!string.IsNullOrEmpty(request.Passphrase))
            {
                connection.SetPassphrase(secrets.Protect(request.Passphrase, SftpConnectionContexts.Passphrase(connection.Key)), user.Id, now);
                Audit(Actions.SecretChanged, id, now, new { key = connection.Key, passphrase = "set" });
            }
        }

        await db.SaveChangesAsync(ct);
        return ToDto(connection);
    }

    public Task<Result<SftpConnectionDto>> DeactivateAsync(Guid id, CancellationToken ct) => SetActiveAsync(id, false, ct);

    public Task<Result<SftpConnectionDto>> ActivateAsync(Guid id, CancellationToken ct) => SetActiveAsync(id, true, ct);

    private async Task<Result<SftpConnectionDto>> SetActiveAsync(Guid id, bool active, CancellationToken ct)
    {
        if (await db.SftpConnections.SingleOrDefaultAsync(c => c.Id == id, ct) is not { } connection)
        {
            return NotFound(id);
        }

        if (connection.IsActive != active) // repeating the same change writes nothing
        {
            var now = clock.GetUtcNow();
            if (active)
            {
                connection.Activate(user.Id, now);
            }
            else
            {
                connection.Deactivate(user.Id, now);
            }

            Audit(active ? Actions.Activated : Actions.Deactivated, id, now, new { key = connection.Key });
            await db.SaveChangesAsync(ct);
        }

        return ToDto(connection);
    }

    private sealed record Fields(string Name, string Host, int Port, string UserName, string AuthMethod, string Fingerprint, int Timeout);

    /// <param name="existingAuthMethod">The method of the connection being updated, or null when creating (the request names it).</param>
    private Dictionary<string, string[]>? Validate(SaveSftpConnectionRequest r, string? existingAuthMethod, out Fields? fields)
    {
        var creating = existingAuthMethod is null;
        var authMethod = existingAuthMethod ?? (r.AuthMethod ?? "").Trim();
        fields = null;
        var errors = new Dictionary<string, string[]>();
        void Fail(string field, string message) => errors[field] = [message];

        if (!SftpRules.AuthMethods.Contains(authMethod, StringComparer.Ordinal))
        {
            Fail("authMethod", $"The sign-in method must be one of: {string.Join(", ", SftpRules.AuthMethods)}.");
        }

        if (creating && !SftpRules.IsValidKey(r.Key?.Trim()))
        {
            Fail("key", "A key of 2–64 characters is required: lower-case letters, digits and hyphens.");
        }

        var name = (r.Name ?? "").Trim();
        if (name.Length is 0 or > 100)
        {
            Fail("name", "A name of 1–100 characters is required.");
        }

        var host = (r.Host ?? "").Trim();
        if (!SftpRules.IsValidHost(host))
        {
            Fail("host", "Enter a host name such as sftp.example.com: no user, port or path (the port is its own field).");
        }

        var port = r.Port is null or 0 ? SftpRules.DefaultPort : r.Port.Value;
        if (port is < 1 or > 65535)
        {
            Fail("port", "The port must be 1–65535.");
        }

        var userName = (r.UserName ?? "").Trim();
        if (userName.Length is 0 or > 100 || userName.Any(char.IsControl))
        {
            Fail("userName", "A login of 1–100 characters is required.");
        }

        var fingerprint = SftpRules.NormaliseFingerprint(r.HostKeyFingerprint);
        if (fingerprint.Length > 0 && !SftpRules.IsValidFingerprint(fingerprint))
        {
            Fail("hostKeyFingerprint", "Enter the fingerprint as ssh-keygen -lf prints it: SHA256: followed by 43 characters. Leave it empty to read it with Test connection.");
        }

        var timeout = r.TimeoutSeconds ?? 20;
        if (timeout is < 1 or > 120)
        {
            Fail("timeoutSeconds", "The timeout must be 1–120 seconds.");
        }

        var storing = !string.IsNullOrEmpty(r.Secret) || (authMethod == SftpConnection.PrivateKey && !string.IsNullOrEmpty(r.Passphrase));
        if (!string.IsNullOrEmpty(r.Secret))
        {
            if (authMethod == SftpConnection.PrivateKey)
            {
                if (r.Secret.Length > SftpRules.MaxSecretLength || !SftpRules.LooksLikePrivateKey(r.Secret))
                {
                    Fail("secret", "Paste the private key in OpenSSH or PEM form (it starts with -----BEGIN and ends with PRIVATE KEY-----), at most 16 KB.");
                }
            }
            else if (r.Secret.Length > 1024 || r.Secret.Any(char.IsControl))
            {
                Fail("secret", "The password can be at most 1024 characters and has no control characters.");
            }
        }

        if (authMethod == SftpConnection.PrivateKey && !string.IsNullOrEmpty(r.Passphrase) && (r.Passphrase.Length > SftpRules.MaxPassphraseLength || r.Passphrase.Any(char.IsControl)))
        {
            Fail("passphrase", $"The passphrase can be at most {SftpRules.MaxPassphraseLength} characters and has no control characters.");
        }

        if (storing && !errors.ContainsKey("secret") && !secrets.IsConfigured)
        {
            Fail("secret", "A secret can't be stored yet: the administrator must set Secrets:MasterKey for the API and the Worker (see the runbook).");
        }

        if (errors.Count > 0)
        {
            return errors;
        }

        fields = new Fields(name, host, port, userName, authMethod, fingerprint, timeout);
        return null;
    }

    internal static SftpConnectionDto ToDto(SftpConnection c) => new(
        c.Id, c.Key, c.Name, c.Host, c.Port, c.UserName, c.AuthMethod, c.HostKeyFingerprint, c.TimeoutSeconds, c.IsActive,
        c.SecretProtected is not null, c.PassphraseProtected is not null, c.AllowUploads, c.AllowReading, c.UpdatedAt, c.UpdatedBy);

    private void Audit(string action, Guid id, DateTimeOffset now, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(
            action, EntityType, id.ToString(), user.Id, user.Name, now,
            JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));

    private static AppError NotFound(Guid id) => AppError.NotFound("sftp_connection.not_found", $"SFTP connection {id} was not found.");

    private static AppError KeyTaken(string key) => AppError.Conflict("sftp_connection.key_taken", $"An SFTP connection with the key '{key}' already exists.");
}

/// <summary>API side of "Test connection" (ADR 0040): records the request (audited) and queues the Worker. The API never connects to a server itself.</summary>
public sealed class SftpConnectionTests(IVersoDbContext db, ICurrentUser user, TimeProvider clock, ISftpConnectionTestJobs jobs)
{
    public const string EntityType = "SftpConnectionTest";
    public const string RequestedAction = "SftpConnectionTestRequested";
    public static readonly TimeSpan RetentionPeriod = TimeSpan.FromHours(24);

    public async Task<Result<SftpConnectionTestDto>> RequestAsync(Guid connectionId, CancellationToken ct)
    {
        if (await db.SftpConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Id == connectionId, ct) is not { } connection)
        {
            return AppError.NotFound("sftp_connection.not_found", $"SFTP connection {connectionId} was not found.");
        }

        if (!connection.IsActive)
        {
            return AppError.Conflict("sftp_connection.inactive", "This connection is switched off. Turn it on to test it.");
        }

        var now = clock.GetUtcNow();
        var test = SftpConnectionTest.Create(connection.Id, connection.Key, user.Id, now);
        db.SftpConnectionTests.Add(test);
        db.AuditEntries.Add(AuditEntry.Record(
            RequestedAction, EntityType, test.Id.ToString(), user.Id, user.Name, now,
            JsonSerializer.Serialize(new { connection = connection.Key }), Activity.Current?.TraceId.ToHexString()));
        await db.SaveChangesAsync(ct);

        try
        {
            jobs.Enqueue(test.Id);
        }
        catch
        {
            test.Fail("sftp.test_not_queued", "The test could not be queued. Is the job storage reachable?", null, now);
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        return ToDto(test);
    }

    public async Task<Result<SftpConnectionTestDto>> GetAsync(Guid testId, CancellationToken ct) =>
        await db.SftpConnectionTests.AsNoTracking().SingleOrDefaultAsync(t => t.Id == testId, ct) is { } test
            ? ToDto(test)
            : AppError.NotFound("sftp_connection_test.not_found", $"SFTP connection test {testId} was not found (tests are kept for 24 hours).");

    internal static SftpConnectionTestDto ToDto(SftpConnectionTest t) =>
        new(t.Id, t.ConnectionKey, t.Status.ToString(), t.Code, t.Message, t.PresentedFingerprint, t.EntryCount, t.RequestedAt, t.CompletedAt);
}

/// <summary>
/// Worker side of Test connection: reads the saved connection, decrypts the secret in memory and asks the client to connect, check the host key, sign in
/// and count the root folder's entries. Nothing is written. A server that can't be used is a failed test, not an error of the job.
/// </summary>
public sealed class SftpConnectionTestRunner(IVersoDbContext db, ISecretProtector secrets, ISftpClient client, SftpConnectionOptions options, TimeProvider clock)
{
    public async Task RunAsync(Guid testId, CancellationToken ct)
    {
        if (await db.SftpConnectionTests.SingleOrDefaultAsync(t => t.Id == testId, ct) is not { IsFinished: false } test)
        {
            return; // gone (cleaned up) or already run
        }

        test.Start();
        await db.SaveChangesAsync(ct);

        try
        {
            var connection = await db.SftpConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Id == test.ConnectionId, ct);
            if (connection is null || !connection.IsActive)
            {
                Fail(test, "sftp.connection_unavailable");
            }
            else if (!options.Allows(connection.Host))
            {
                Fail(test, "sftp.server_not_allowed");
            }
            else if (!SftpRules.IsValidHost(connection.Host))
            {
                Fail(test, "sftp.server_not_allowed");
            }
            else if (!SftpRules.IsValidFingerprint(connection.HostKeyFingerprint) && connection.HostKeyFingerprint.Length > 0)
            {
                Fail(test, "sftp.host_key_not_pinned");
            }
            else if (connection.HostKeyFingerprint.Length > 0 && SftpUploadService.Decrypt(connection, secrets) is null)
            {
                Fail(test, "sftp.secret_unreadable");
            }
            else
            {
                // No fingerprint pinned: the client reads the host key and stops before signing in, so no secret is decrypted or needed.
                var credentials = connection.HostKeyFingerprint.Length > 0 ? SftpUploadService.Decrypt(connection, secrets)!.Value : ("", null);
                var result = await client.ProbeAsync(SftpUploadService.Settings(connection, credentials), ct);
                if (result.Ok)
                {
                    test.Succeed(result.EntryCount, result.PresentedFingerprint, clock.GetUtcNow());
                }
                else
                {
                    test.Fail(result.Code ?? "sftp.test_failed", result.Message ?? "The test failed.", result.PresentedFingerprint, clock.GetUtcNow());
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            test.Fail("sftp.test_failed", "The test could not be run.", null, clock.GetUtcNow());
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    private void Fail(SftpConnectionTest test, string code) => test.Fail(code, SftpMessages.For(code), null, clock.GetUtcNow());

    /// <summary>Deletes tests older than 24 hours.</summary>
    public Task<int> CleanupAsync(CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow() - SftpConnectionTests.RetentionPeriod;
        return db.SftpConnectionTests.Where(t => t.RequestedAt < cutoff).ExecuteDeleteAsync(ct);
    }
}

/// <summary>
/// Worker side of the Upload to SFTP step (ADR 0040, point 7). In this order: the connection exists and is active, uploads are allowed, a host key is
/// pinned, the host is allowed (<c>SftpConnections:AllowedServers</c>); ONLY THEN is the secret decrypted (in memory only) and the file handed to the
/// client, which compares the host key before signing in. Failures are results with a code, never exceptions (except cancellation).
/// </summary>
internal sealed class SftpUploadService(IVersoDbContext db, ISecretProtector secrets, ISftpClient client, SftpConnectionOptions options) : ISftpUpload
{
    public async Task<SftpUploadResult> RunAsync(string connectionKey, SftpUploadPlan plan, CancellationToken ct)
    {
        var connection = await db.SftpConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Key == connectionKey, ct);
        if (connection is null || !connection.IsActive)
        {
            return SftpUploadResult.Known("sftp.connection_unavailable", retryable: false);
        }

        if (!connection.AllowUploads)
        {
            return SftpUploadResult.Known("sftp.uploads_not_allowed", retryable: false);
        }

        // Never connect to an unpinned server for an upload; a stored value the save rules would refuse counts as none.
        if (!SftpRules.IsValidFingerprint(connection.HostKeyFingerprint))
        {
            return SftpUploadResult.Known("sftp.host_key_not_pinned", retryable: false);
        }

        if (!options.Allows(connection.Host) || !SftpRules.IsValidHost(connection.Host))
        {
            return SftpUploadResult.Known("sftp.server_not_allowed", retryable: false);
        }

        if (Decrypt(connection, secrets) is not { } credentials)
        {
            return SftpUploadResult.Known("sftp.secret_unreadable", retryable: false);
        }

        try
        {
            return await client.UploadAsync(Settings(connection, credentials), plan, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A client should not throw; if it does, the rename may have been sent. Say nothing about why (its text could name paths on the server).
            return SftpUploadResult.Unknown();
        }
    }

    /// <summary>The password or key (and passphrase) in memory, or null when there is none or it can't be read with this master key.</summary>
    internal static (string Secret, string? Passphrase)? Decrypt(SftpConnection connection, ISecretProtector secrets)
    {
        var secret = connection.SecretProtected is null ? null : secrets.Unprotect(connection.SecretProtected, SftpConnectionContexts.Secret(connection.Key));
        if (string.IsNullOrEmpty(secret))
        {
            return null;
        }

        string? passphrase = null;
        if (connection.AuthMethod == SftpConnection.PrivateKey && connection.PassphraseProtected is not null)
        {
            passphrase = secrets.Unprotect(connection.PassphraseProtected, SftpConnectionContexts.Passphrase(connection.Key));
            if (string.IsNullOrEmpty(passphrase))
            {
                return null;
            }
        }

        return (secret, passphrase);
    }

    internal static SftpSettings Settings(SftpConnection c, (string Secret, string? Passphrase) credentials) =>
        new(c.Host, c.Port, c.UserName, c.AuthMethod, credentials.Secret, credentials.Passphrase, c.HostKeyFingerprint, TimeSpan.FromSeconds(Math.Clamp(c.TimeoutSeconds, 1, 120)));
}
