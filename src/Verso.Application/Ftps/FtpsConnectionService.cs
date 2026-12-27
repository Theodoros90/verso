using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Mail;
using Verso.Domain.Audit;
using Verso.Domain.Connections;

namespace Verso.Application.Ftps;

/// <summary>
/// FTPS connection use cases (ADR 0064): create, update, deactivate and activate. Every change is audited with changed field names, never a value or
/// the password, which is encrypted before it reaches the database and never returned.
/// </summary>
public sealed class FtpsConnectionService(IVersoDbContext db, ICurrentUser user, TimeProvider clock, ISecretProtector secrets)
{
    public const string EntityType = "FtpsConnection";

    public static class Actions
    {
        public const string Created = "FtpsConnectionCreated";
        public const string Updated = "FtpsConnectionUpdated";
        public const string SecretChanged = "FtpsConnectionSecretChanged";
        public const string ReadingChanged = "FtpsConnectionReadingChanged";
        public const string UploadsChanged = "FtpsConnectionUploadsChanged";
        public const string Deactivated = "FtpsConnectionDeactivated";
        public const string Activated = "FtpsConnectionActivated";
    }

    public async Task<IReadOnlyList<FtpsConnectionDto>> ListAsync(bool includeInactive, CancellationToken ct)
    {
        var query = db.FtpsConnections.AsNoTracking();
        if (!includeInactive)
        {
            query = query.Where(c => c.IsActive);
        }

        return (await query.OrderBy(c => c.Key).ToListAsync(ct)).Select(ToDto).ToList();
    }

    /// <summary>What a workflow author needs to pick a connection in an FTPS folder input or an Upload to FTPS step: active connections, by name. Never the host or the login.</summary>
    public async Task<IReadOnlyList<FtpsConnectionOptionDto>> ListOptionsAsync(CancellationToken ct) =>
        await db.FtpsConnections.AsNoTracking().Where(c => c.IsActive).OrderBy(c => c.Name)
            .Select(c => new FtpsConnectionOptionDto(c.Key, c.Name, c.AllowReading, c.AllowUploads)).ToListAsync(ct);

    public async Task<Result<FtpsConnectionDto>> CreateAsync(SaveFtpsConnectionRequest request, CancellationToken ct)
    {
        var errors = Validate(request, creating: true, out var f);
        if (errors is not null)
        {
            return AppError.Validation(errors);
        }

        var key = request.Key!.Trim();
        if (await db.FtpsConnections.AnyAsync(c => c.Key == key, ct))
        {
            return KeyTaken(key);
        }

        var now = clock.GetUtcNow();
        var connection = FtpsConnection.Create(key, f!.Name, f.Host, f.Port, f.UserName, f.Encryption, f.Thumbprint, f.Timeout, user.Id, now);
        var hasPassword = !string.IsNullOrEmpty(request.Password);
        if (hasPassword)
        {
            connection.SetPassword(secrets.Protect(request.Password!, FtpsConnectionContexts.Password(key)), user.Id, now);
        }

        var allowReading = request.AllowReading == true;
        if (allowReading)
        {
            connection.SetAllowReading(true, user.Id, now);
        }

        var allowUploads = request.AllowUploads == true;
        if (allowUploads)
        {
            connection.SetAllowUploads(true, user.Id, now);
        }

        db.FtpsConnections.Add(connection);
        Audit(Actions.Created, connection.Id, now, new { key, name = f.Name, encryption = f.Encryption, certificatePinned = f.Thumbprint.Length > 0, hasPassword });
        if (allowReading)
        {
            Audit(Actions.ReadingChanged, connection.Id, now, new { key, allowReading });
        }

        if (allowUploads)
        {
            Audit(Actions.UploadsChanged, connection.Id, now, new { key, allowUploads });
        }

        if (hasPassword)
        {
            Audit(Actions.SecretChanged, connection.Id, now, new { key, password = "set" });
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            if (await db.FtpsConnections.AnyAsync(c => c.Key == key, CancellationToken.None))
            {
                return KeyTaken(key);
            }

            throw;
        }

        return ToDto(connection);
    }

    public async Task<Result<FtpsConnectionDto>> UpdateAsync(Guid id, SaveFtpsConnectionRequest request, CancellationToken ct)
    {
        if (await db.FtpsConnections.SingleOrDefaultAsync(c => c.Id == id, ct) is not { } connection)
        {
            return NotFound(id);
        }

        var errors = Validate(request, creating: false, out var f);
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
        Note("encryption", connection.Encryption != f.Encryption);
        Note("certificateThumbprint", connection.CertificateThumbprint != f.Thumbprint);
        Note("timeout", connection.TimeoutSeconds != f.Timeout);
        if (changed.Count > 0)
        {
            connection.Update(f.Name, f.Host, f.Port, f.UserName, f.Encryption, f.Thumbprint, f.Timeout, user.Id, now);
            Audit(Actions.Updated, id, now, new { key = connection.Key, changed });
        }

        if (request.AllowReading is { } reading && reading != connection.AllowReading)
        {
            connection.SetAllowReading(reading, user.Id, now);
            Audit(Actions.ReadingChanged, id, now, new { key = connection.Key, allowReading = reading });
        }

        if (request.AllowUploads is { } uploads && uploads != connection.AllowUploads)
        {
            connection.SetAllowUploads(uploads, user.Id, now);
            Audit(Actions.UploadsChanged, id, now, new { key = connection.Key, allowUploads = uploads });
        }

        if (request.ClearPassword == true && connection.PasswordProtected is not null)
        {
            connection.SetPassword(null, user.Id, now);
            Audit(Actions.SecretChanged, id, now, new { key = connection.Key, password = "cleared" });
        }
        else if (!string.IsNullOrEmpty(request.Password))
        {
            connection.SetPassword(secrets.Protect(request.Password, FtpsConnectionContexts.Password(connection.Key)), user.Id, now);
            Audit(Actions.SecretChanged, id, now, new { key = connection.Key, password = "set" });
        }

        await db.SaveChangesAsync(ct);
        return ToDto(connection);
    }

    public Task<Result<FtpsConnectionDto>> DeactivateAsync(Guid id, CancellationToken ct) => SetActiveAsync(id, false, ct);

    public Task<Result<FtpsConnectionDto>> ActivateAsync(Guid id, CancellationToken ct) => SetActiveAsync(id, true, ct);

    private async Task<Result<FtpsConnectionDto>> SetActiveAsync(Guid id, bool active, CancellationToken ct)
    {
        if (await db.FtpsConnections.SingleOrDefaultAsync(c => c.Id == id, ct) is not { } connection)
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

    private sealed record Fields(string Name, string Host, int Port, string UserName, string Encryption, string Thumbprint, int Timeout);

    private Dictionary<string, string[]>? Validate(SaveFtpsConnectionRequest r, bool creating, out Fields? fields)
    {
        fields = null;
        var errors = new Dictionary<string, string[]>();
        void Fail(string field, string message) => errors[field] = [message];

        if (creating && !FtpsRules.IsValidKey(r.Key?.Trim()))
        {
            Fail("key", "A key of 2–64 characters is required: lower-case letters, digits and hyphens.");
        }

        var name = (r.Name ?? "").Trim();
        if (name.Length is 0 or > 100)
        {
            Fail("name", "A name of 1–100 characters is required.");
        }

        var host = (r.Host ?? "").Trim();
        if (!FtpsRules.IsValidHost(host))
        {
            Fail("host", "Enter a host name such as ftps.example.com: no user, port, path or ftp:// (the port is its own field).");
        }

        var encryption = string.IsNullOrWhiteSpace(r.Encryption) ? Domain.Connections.FtpsConnection.Explicit : r.Encryption.Trim();
        if (!FtpsRules.Encryptions.Contains(encryption, StringComparer.Ordinal))
        {
            Fail("encryption", "TLS must be explicit (AUTH TLS, usually port 21) or implicit (usually port 990). Plain FTP is not supported.");
        }

        var port = r.Port is null or 0
            ? encryption == Domain.Connections.FtpsConnection.Implicit ? FtpsRules.ImplicitPort : FtpsRules.ExplicitPort
            : r.Port.Value;
        if (port is < 1 or > 65535)
        {
            Fail("port", "The port must be 1–65535.");
        }

        var userName = (r.UserName ?? "").Trim();
        if (userName.Length is 0 or > 100 || userName.Any(char.IsControl))
        {
            Fail("userName", "A login of 1–100 characters is required.");
        }

        var thumbprint = FtpsRules.NormaliseThumbprint(r.CertificateThumbprint);
        if (thumbprint.Length > 0 && !FtpsRules.IsValidThumbprint(thumbprint))
        {
            Fail("certificateThumbprint", "Enter the certificate's SHA-256 thumbprint: 64 hex characters (colons and spaces are fine). Leave it empty to rely on the Worker's trusted certificate authorities.");
        }

        var timeout = r.TimeoutSeconds ?? 20;
        if (timeout is < 1 or > 120)
        {
            Fail("timeoutSeconds", "The timeout must be 1–120 seconds.");
        }

        if (!string.IsNullOrEmpty(r.Password))
        {
            if (r.Password.Length > FtpsRules.MaxPasswordLength || r.Password.Any(char.IsControl))
            {
                Fail("password", $"The password can be at most {FtpsRules.MaxPasswordLength} characters and has no control characters.");
            }
            else if (!secrets.IsConfigured)
            {
                Fail("password", "A password can't be stored yet: the administrator must set Secrets:MasterKey for the API and the Worker (see the runbook).");
            }
        }

        if (errors.Count > 0)
        {
            return errors;
        }

        fields = new Fields(name, host, port, userName, encryption, thumbprint, timeout);
        return null;
    }

    internal static FtpsConnectionDto ToDto(FtpsConnection c) => new(
        c.Id, c.Key, c.Name, c.Host, c.Port, c.UserName, c.Encryption, c.CertificateThumbprint, c.TimeoutSeconds, c.IsActive,
        c.PasswordProtected is not null, c.AllowReading, c.AllowUploads, c.UpdatedAt, c.UpdatedBy);

    private void Audit(string action, Guid id, DateTimeOffset now, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(
            action, EntityType, id.ToString(), user.Id, user.Name, now,
            JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));

    private static AppError NotFound(Guid id) => AppError.NotFound("ftps_connection.not_found", $"FTPS connection {id} was not found.");

    private static AppError KeyTaken(string key) => AppError.Conflict("ftps_connection.key_taken", $"An FTPS connection with the key '{key}' already exists.");
}

/// <summary>API side of "Test connection" (ADR 0064): records the request (audited) and queues the Worker. The API never connects to a server itself.</summary>
public sealed class FtpsConnectionTests(IVersoDbContext db, ICurrentUser user, TimeProvider clock, IFtpsConnectionTestJobs jobs)
{
    public const string EntityType = "FtpsConnectionTest";
    public const string RequestedAction = "FtpsConnectionTestRequested";
    public static readonly TimeSpan RetentionPeriod = TimeSpan.FromHours(24);

    public async Task<Result<FtpsConnectionTestDto>> RequestAsync(Guid connectionId, CancellationToken ct)
    {
        if (await db.FtpsConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Id == connectionId, ct) is not { } connection)
        {
            return AppError.NotFound("ftps_connection.not_found", $"FTPS connection {connectionId} was not found.");
        }

        if (!connection.IsActive)
        {
            return AppError.Conflict("ftps_connection.inactive", "This connection is switched off. Turn it on to test it.");
        }

        var now = clock.GetUtcNow();
        var test = FtpsConnectionTest.Create(connection.Id, connection.Key, user.Id, now);
        db.FtpsConnectionTests.Add(test);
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
            test.Fail("ftps.test_not_queued", "The test could not be queued. Is the job storage reachable?", null, null, now);
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        return ToDto(test);
    }

    public async Task<Result<FtpsConnectionTestDto>> GetAsync(Guid testId, CancellationToken ct) =>
        await db.FtpsConnectionTests.AsNoTracking().SingleOrDefaultAsync(t => t.Id == testId, ct) is { } test
            ? ToDto(test)
            : AppError.NotFound("ftps_connection_test.not_found", $"FTPS connection test {testId} was not found (tests are kept for 24 hours).");

    internal static FtpsConnectionTestDto ToDto(FtpsConnectionTest t) =>
        new(t.Id, t.ConnectionKey, t.Status.ToString(), t.Code, t.Message, t.PresentedThumbprint, t.CertificateTrusted, t.EntryCount, t.RequestedAt, t.CompletedAt);
}

/// <summary>
/// Worker side of Test connection: reads the saved connection, decrypts the password in memory and asks the client to connect, check the certificate,
/// sign in and count the login folder's entries. Nothing is written. A server that can't be used is a failed test, not an error of the job.
/// </summary>
public sealed class FtpsConnectionTestRunner(IVersoDbContext db, ISecretProtector secrets, IFtpsClient client, FtpsConnectionOptions options, TimeProvider clock)
{
    public async Task RunAsync(Guid testId, CancellationToken ct)
    {
        if (await db.FtpsConnectionTests.SingleOrDefaultAsync(t => t.Id == testId, ct) is not { IsFinished: false } test)
        {
            return; // gone (cleaned up) or already run
        }

        test.Start();
        await db.SaveChangesAsync(ct);

        try
        {
            var connection = await db.FtpsConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Id == test.ConnectionId, ct);
            var (settings, code) = FtpsConnectionChecks.Settings(connection, options, secrets, requireReading: false);
            if (code is not null)
            {
                test.Fail(code, FtpsMessages.For(code), null, null, clock.GetUtcNow());
            }
            else
            {
                var result = await client.ProbeAsync(settings!, ct);
                if (result.Ok)
                {
                    test.Succeed(result.EntryCount, result.PresentedThumbprint, result.CertificateTrusted, clock.GetUtcNow());
                }
                else
                {
                    test.Fail(result.Code ?? "ftps.test_failed", result.Message ?? "The test failed.", result.PresentedThumbprint, result.CertificateTrusted, clock.GetUtcNow());
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            test.Fail("ftps.test_failed", "The test could not be run.", null, null, clock.GetUtcNow());
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>Deletes tests older than 24 hours.</summary>
    public Task<int> CleanupAsync(CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow() - FtpsConnectionTests.RetentionPeriod;
        return db.FtpsConnectionTests.Where(t => t.RequestedAt < cutoff).ExecuteDeleteAsync(ct);
    }
}

/// <summary>
/// Worker side of the Upload to FTPS step (ADR 0080, point 3): the connection is active, uploads are allowed, the host is allowed, and ONLY THEN is the
/// password decrypted and the file handed to the client. Failures are results with a code, never exceptions (except cancellation).
/// </summary>
internal sealed class FtpsUploadService(IVersoDbContext db, ISecretProtector secrets, IFtpsClient client, FtpsConnectionOptions options) : IFtpsUpload
{
    public async Task<FtpsUploadResult> RunAsync(string connectionKey, Sftp.SftpUploadPlan plan, CancellationToken ct)
    {
        var connection = await db.FtpsConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Key == connectionKey, ct);
        var (settings, code) = FtpsConnectionChecks.Settings(connection, options, secrets, requireReading: false, requireUploads: true);
        if (code is not null)
        {
            return FtpsUploadResult.Known(code, retryable: false);
        }

        try
        {
            return await client.UploadAsync(settings!, plan, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A client should not throw; if it does, the rename may have been sent. Say nothing about why (its text could name paths on the server).
            return FtpsUploadResult.Unknown();
        }
    }
}

/// <summary>The checks before any connection (ADR 0064, point 3), in order; the password is decrypted last, and only when everything else passed.</summary>
internal static class FtpsConnectionChecks
{
    public static (FtpsSettings? Settings, string? Code) Settings(FtpsConnection? connection, FtpsConnectionOptions options, ISecretProtector secrets, bool requireReading, bool requireUploads = false)
    {
        if (connection is null || !connection.IsActive)
        {
            return (null, "ftps.connection_unavailable");
        }

        if (requireReading && !connection.AllowReading)
        {
            return (null, "ftps.reading_not_allowed");
        }

        if (requireUploads && !connection.AllowUploads)
        {
            return (null, "ftps.uploads_not_allowed");
        }

        if (!options.Allows(connection.Host) || !FtpsRules.IsValidHost(connection.Host))
        {
            return (null, "ftps.server_not_allowed");
        }

        if (!FtpsRules.Encryptions.Contains(connection.Encryption, StringComparer.Ordinal))
        {
            return (null, "ftps.tls_not_available"); // never plain FTP, whatever the row says
        }

        if (connection.CertificateThumbprint.Length > 0 && !FtpsRules.IsValidThumbprint(connection.CertificateThumbprint))
        {
            return (null, "ftps.certificate_mismatch"); // a stored value the save rules would refuse never matches anything
        }

        var password = connection.PasswordProtected is null ? null : secrets.Unprotect(connection.PasswordProtected, FtpsConnectionContexts.Password(connection.Key));
        if (string.IsNullOrEmpty(password))
        {
            return (null, "ftps.secret_unreadable");
        }

        return (new FtpsSettings(connection.Host, connection.Port, connection.UserName, password, connection.Encryption, connection.CertificateThumbprint,
            TimeSpan.FromSeconds(Math.Clamp(connection.TimeoutSeconds, 1, 120))), null);
    }
}
