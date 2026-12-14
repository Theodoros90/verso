using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Mail;
using Verso.Domain.Audit;
using Verso.Domain.Connections;

namespace Verso.Application.Signatures;

/// <summary>
/// E-signature connection use cases (ADR 0042): create, update, deactivate and activate. Every change is audited with changed field names, never a value
/// or the private key, which is encrypted before it reaches the database and never returned.
/// </summary>
public sealed class SignatureConnectionService(IVersoDbContext db, ICurrentUser user, TimeProvider clock, ISecretProtector secrets)
{
    public const string EntityType = "SignatureConnection";

    public static class Actions
    {
        public const string Created = "SignatureConnectionCreated";
        public const string Updated = "SignatureConnectionUpdated";
        public const string SecretChanged = "SignatureConnectionSecretChanged";
        public const string SendingChanged = "SignatureConnectionSendingChanged";
        public const string Deactivated = "SignatureConnectionDeactivated";
        public const string Activated = "SignatureConnectionActivated";
    }

    public async Task<IReadOnlyList<SignatureConnectionDto>> ListAsync(bool includeInactive, CancellationToken ct)
    {
        var query = db.SignatureConnections.AsNoTracking();
        if (!includeInactive)
        {
            query = query.Where(c => c.IsActive);
        }

        return (await query.OrderBy(c => c.Key).ToListAsync(ct)).Select(ToDto).ToList();
    }

    /// <summary>What a workflow author needs to pick a connection in a Request e-signature step: active connections, by name. Never the ids.</summary>
    public async Task<IReadOnlyList<SignatureConnectionOptionDto>> ListOptionsAsync(CancellationToken ct) =>
        await db.SignatureConnections.AsNoTracking().Where(c => c.IsActive).OrderBy(c => c.Name)
            .Select(c => new SignatureConnectionOptionDto(c.Key, c.Name, c.AllowSending)).ToListAsync(ct);

    public async Task<Result<SignatureConnectionDto>> CreateAsync(SaveSignatureConnectionRequest request, CancellationToken ct)
    {
        var errors = Validate(request, creating: true, out var f);
        if (errors is not null)
        {
            return AppError.Validation(errors);
        }

        var key = request.Key!.Trim();
        if (await db.SignatureConnections.AnyAsync(c => c.Key == key, ct))
        {
            return KeyTaken(key);
        }

        var now = clock.GetUtcNow();
        var connection = SignatureConnection.Create(key, f!.Name, f.Environment, f.IntegrationKey, f.UserId, f.AccountId, f.Timeout, user.Id, now);
        var hasKey = !string.IsNullOrEmpty(request.PrivateKey);
        if (hasKey)
        {
            connection.SetPrivateKey(secrets.Protect(request.PrivateKey!.Trim(), SignatureContexts.PrivateKey(key)), user.Id, now);
        }

        var allowSending = request.AllowSending == true;
        if (allowSending)
        {
            connection.SetAllowSending(true, user.Id, now);
        }

        db.SignatureConnections.Add(connection);
        Audit(Actions.Created, connection.Id, now, new { key, name = f.Name, environment = f.Environment, hasPrivateKey = hasKey });
        if (allowSending)
        {
            Audit(Actions.SendingChanged, connection.Id, now, new { key, allowSending });
        }

        if (hasKey)
        {
            Audit(Actions.SecretChanged, connection.Id, now, new { key, privateKey = "set" });
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            if (await db.SignatureConnections.AnyAsync(c => c.Key == key, CancellationToken.None))
            {
                return KeyTaken(key);
            }

            throw;
        }

        return ToDto(connection);
    }

    public async Task<Result<SignatureConnectionDto>> UpdateAsync(Guid id, SaveSignatureConnectionRequest request, CancellationToken ct)
    {
        if (await db.SignatureConnections.SingleOrDefaultAsync(c => c.Id == id, ct) is not { } connection)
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
        Note("environment", connection.Environment != f.Environment);
        Note("integrationKey", connection.IntegrationKey != f.IntegrationKey);
        Note("userId", connection.UserId != f.UserId);
        Note("accountId", connection.AccountId != f.AccountId);
        Note("timeout", connection.TimeoutSeconds != f.Timeout);
        if (changed.Count > 0)
        {
            connection.Update(f.Name, f.Environment, f.IntegrationKey, f.UserId, f.AccountId, f.Timeout, user.Id, now);
            Audit(Actions.Updated, id, now, new { key = connection.Key, changed });
        }

        if (request.AllowSending is { } wanted && wanted != connection.AllowSending)
        {
            connection.SetAllowSending(wanted, user.Id, now);
            Audit(Actions.SendingChanged, id, now, new { key = connection.Key, allowSending = wanted });
        }

        if (request.ClearPrivateKey == true && connection.PrivateKeyProtected is not null)
        {
            connection.SetPrivateKey(null, user.Id, now);
            Audit(Actions.SecretChanged, id, now, new { key = connection.Key, privateKey = "cleared" });
        }
        else if (!string.IsNullOrEmpty(request.PrivateKey))
        {
            connection.SetPrivateKey(secrets.Protect(request.PrivateKey.Trim(), SignatureContexts.PrivateKey(connection.Key)), user.Id, now);
            Audit(Actions.SecretChanged, id, now, new { key = connection.Key, privateKey = "set" });
        }

        await db.SaveChangesAsync(ct);
        return ToDto(connection);
    }

    public Task<Result<SignatureConnectionDto>> DeactivateAsync(Guid id, CancellationToken ct) => SetActiveAsync(id, false, ct);

    public Task<Result<SignatureConnectionDto>> ActivateAsync(Guid id, CancellationToken ct) => SetActiveAsync(id, true, ct);

    private async Task<Result<SignatureConnectionDto>> SetActiveAsync(Guid id, bool active, CancellationToken ct)
    {
        if (await db.SignatureConnections.SingleOrDefaultAsync(c => c.Id == id, ct) is not { } connection)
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

    private sealed record Fields(string Name, string Environment, Guid IntegrationKey, Guid UserId, Guid AccountId, int Timeout);

    private Dictionary<string, string[]>? Validate(SaveSignatureConnectionRequest r, bool creating, out Fields? fields)
    {
        fields = null;
        var errors = new Dictionary<string, string[]>();
        void Fail(string field, string message) => errors[field] = [message];

        if (creating && !SignatureRules.IsValidKey(r.Key?.Trim()))
        {
            Fail("key", "A key of 2–64 characters is required: lower-case letters, digits and hyphens.");
        }

        var name = (r.Name ?? "").Trim();
        if (name.Length is 0 or > 100)
        {
            Fail("name", "A name of 1–100 characters is required.");
        }

        var environment = (r.Environment ?? "").Trim();
        if (!SignatureRules.Environments.Contains(environment, StringComparer.Ordinal))
        {
            Fail("environment", $"The environment must be one of: {string.Join(", ", SignatureRules.Environments)}.");
        }

        Guid ReadId(string field, string? text, string what)
        {
            if (Guid.TryParse((text ?? "").Trim(), out var id) && id != Guid.Empty)
            {
                return id;
            }

            Fail(field, $"Enter the {what} as DocuSign shows it: a GUID such as 1a2b3c4d-0000-1111-2222-333344445555.");
            return Guid.Empty;
        }

        var integrationKey = ReadId("integrationKey", r.IntegrationKey, "integration key");
        var userId = ReadId("userId", r.UserId, "user id");
        var accountId = ReadId("accountId", r.AccountId, "account id");

        var timeout = r.TimeoutSeconds ?? SignatureRules.DefaultTimeoutSeconds;
        if (timeout is < 1 or > 120)
        {
            Fail("timeoutSeconds", "The timeout must be 1–120 seconds.");
        }

        if (!string.IsNullOrEmpty(r.PrivateKey))
        {
            if (r.PrivateKey.Length > SignatureRules.MaxPrivateKeyLength || !SignatureRules.LooksLikePrivateKey(r.PrivateKey))
            {
                Fail("privateKey", "Paste the app's RSA private key in PEM form (it starts with -----BEGIN and ends with PRIVATE KEY-----), at most 16 KB.");
            }
            else if (!secrets.IsConfigured)
            {
                Fail("privateKey", "A key can't be stored yet: the administrator must set Secrets:MasterKey for the API and the Worker (see the runbook).");
            }
        }

        if (errors.Count > 0)
        {
            return errors;
        }

        fields = new Fields(name, environment, integrationKey, userId, accountId, timeout);
        return null;
    }

    internal static SignatureConnectionDto ToDto(SignatureConnection c) => new(
        c.Id, c.Key, c.Name, c.Environment, c.IntegrationKey, c.UserId, c.AccountId, c.TimeoutSeconds, c.IsActive,
        c.PrivateKeyProtected is not null, c.AllowSending, c.UpdatedAt, c.UpdatedBy);

    private void Audit(string action, Guid id, DateTimeOffset now, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(
            action, EntityType, id.ToString(), user.Id, user.Name, now,
            JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));

    private static AppError NotFound(Guid id) => AppError.NotFound("signature_connection.not_found", $"E-signature connection {id} was not found.");

    private static AppError KeyTaken(string key) => AppError.Conflict("signature_connection.key_taken", $"An e-signature connection with the key '{key}' already exists.");
}

/// <summary>API side of "Test connection" (ADR 0042): records the request (audited) and queues the Worker. The API never calls DocuSign itself.</summary>
public sealed class SignatureConnectionTests(IVersoDbContext db, ICurrentUser user, TimeProvider clock, ISignatureConnectionTestJobs jobs)
{
    public const string EntityType = "SignatureConnectionTest";
    public const string RequestedAction = "SignatureConnectionTestRequested";
    public static readonly TimeSpan RetentionPeriod = TimeSpan.FromHours(24);

    public async Task<Result<SignatureConnectionTestDto>> RequestAsync(Guid connectionId, CancellationToken ct)
    {
        if (await db.SignatureConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Id == connectionId, ct) is not { } connection)
        {
            return AppError.NotFound("signature_connection.not_found", $"E-signature connection {connectionId} was not found.");
        }

        if (!connection.IsActive)
        {
            return AppError.Conflict("signature_connection.inactive", "This connection is switched off. Turn it on to test it.");
        }

        var now = clock.GetUtcNow();
        var test = SignatureConnectionTest.Create(connection.Id, connection.Key, user.Id, now);
        db.SignatureConnectionTests.Add(test);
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
            test.Fail("signature.test_not_queued", "The test could not be queued. Is the job storage reachable?", now);
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        return ToDto(test);
    }

    public async Task<Result<SignatureConnectionTestDto>> GetAsync(Guid testId, CancellationToken ct) =>
        await db.SignatureConnectionTests.AsNoTracking().SingleOrDefaultAsync(t => t.Id == testId, ct) is { } test
            ? ToDto(test)
            : AppError.NotFound("signature_connection_test.not_found", $"E-signature connection test {testId} was not found (tests are kept for 24 hours).");

    internal static SignatureConnectionTestDto ToDto(SignatureConnectionTest t) =>
        new(t.Id, t.ConnectionKey, t.Status.ToString(), t.Code, t.Message, t.AccountName, t.RequestedAt, t.CompletedAt);
}

/// <summary>
/// Worker side of Test connection: reads the saved connection, decrypts the key in memory and asks the client to sign in and read the account.
/// Nothing is sent. A connection that can't be used is a failed test, not an error of the job.
/// </summary>
public sealed class SignatureConnectionTestRunner(IVersoDbContext db, ISecretProtector secrets, IDocuSignClient client, TimeProvider clock)
{
    public async Task RunAsync(Guid testId, CancellationToken ct)
    {
        if (await db.SignatureConnectionTests.SingleOrDefaultAsync(t => t.Id == testId, ct) is not { IsFinished: false } test)
        {
            return; // gone (cleaned up) or already run
        }

        test.Start();
        await db.SaveChangesAsync(ct);

        try
        {
            var connection = await db.SignatureConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Id == test.ConnectionId, ct);
            if (connection is null || !connection.IsActive)
            {
                Fail(test, "signature.connection_unavailable");
            }
            else if (SignatureService.Settings(connection, secrets) is not { } settings)
            {
                Fail(test, "signature.secret_unreadable");
            }
            else
            {
                var result = await client.ProbeAsync(settings, ct);
                if (result.Ok)
                {
                    test.Succeed(result.AccountName, clock.GetUtcNow());
                }
                else
                {
                    test.Fail(result.Code ?? "signature.test_failed", result.Message ?? "The test failed.", clock.GetUtcNow());
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            test.Fail("signature.test_failed", "The test could not be run.", clock.GetUtcNow());
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    private void Fail(SignatureConnectionTest test, string code) => test.Fail(code, SignatureMessages.For(code), clock.GetUtcNow());

    /// <summary>Deletes tests older than 24 hours.</summary>
    public Task<int> CleanupAsync(CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow() - SignatureConnectionTests.RetentionPeriod;
        return db.SignatureConnectionTests.Where(t => t.RequestedAt < cutoff).ExecuteDeleteAsync(ct);
    }
}

/// <summary>
/// Worker side of the Request e-signature step (ADR 0042, point 3). In this order: the connection exists and is active, sending is allowed; ONLY THEN is
/// the key decrypted (in memory only) and the envelope handed to the client. Failures are results with a code, never exceptions (except cancellation).
/// Also reads an envelope's status and its signed document for <see cref="SignaturePolling"/>, which needs the connection active but not the switch:
/// envelopes already sent are followed to the end.
/// </summary>
public sealed class SignatureService(IVersoDbContext db, ISecretProtector secrets, IDocuSignClient client) : ISignatureSend
{
    public async Task<SignatureSendResult> RunAsync(string connectionKey, EnvelopeDraft draft, CancellationToken ct)
    {
        var connection = await db.SignatureConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Key == connectionKey, ct);
        if (connection is null || !connection.IsActive)
        {
            return SignatureSendResult.NotSent("signature.connection_unavailable");
        }

        if (!connection.AllowSending)
        {
            return SignatureSendResult.NotSent("signature.sending_not_allowed");
        }

        if (Settings(connection, secrets) is not { } settings)
        {
            return SignatureSendResult.NotSent("signature.secret_unreadable");
        }

        try
        {
            return await client.SendAsync(settings, draft, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return SignatureSendResult.Unknown(); // a client should not throw; if it does, the envelope may exist
        }
    }

    /// <summary>The envelope's status, or a code when the connection or DocuSign can't be used now.</summary>
    public async Task<SignatureStatusResult> StatusAsync(string connectionKey, string envelopeId, CancellationToken ct)
    {
        if (await SettingsForAsync(connectionKey, ct) is not { } found)
        {
            return SignatureStatusResult.Failure(await UnavailableCodeAsync(connectionKey, ct));
        }

        try
        {
            return await client.StatusAsync(found, envelopeId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return SignatureStatusResult.Failure("signature.bad_answer");
        }
    }

    /// <summary>The combined signed PDF, or a code.</summary>
    public async Task<SignatureDownloadResult> DownloadAsync(string connectionKey, string envelopeId, CancellationToken ct)
    {
        if (await SettingsForAsync(connectionKey, ct) is not { } found)
        {
            return SignatureDownloadResult.Failure(await UnavailableCodeAsync(connectionKey, ct));
        }

        try
        {
            return await client.DownloadAsync(found, envelopeId, SignaturePollingOptions.MaxDocumentBytes, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return SignatureDownloadResult.Failure("signature.bad_answer");
        }
    }

    private async Task<DocuSignSettings?> SettingsForAsync(string connectionKey, CancellationToken ct) =>
        await db.SignatureConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Key == connectionKey && c.IsActive, ct) is { } connection
            ? Settings(connection, secrets)
            : null;

    private async Task<string> UnavailableCodeAsync(string connectionKey, CancellationToken ct) =>
        await db.SignatureConnections.AsNoTracking().AnyAsync(c => c.Key == connectionKey && c.IsActive, ct) ? "signature.secret_unreadable" : "signature.connection_unavailable";

    /// <summary>The settings with the key decrypted in memory, or null when there is no key or it can't be read with this master key.</summary>
    internal static DocuSignSettings? Settings(SignatureConnection c, ISecretProtector secrets)
    {
        var key = c.PrivateKeyProtected is null ? null : secrets.Unprotect(c.PrivateKeyProtected, SignatureContexts.PrivateKey(c.Key));
        return string.IsNullOrEmpty(key)
            ? null
            : new DocuSignSettings(c.Environment, c.IntegrationKey, c.UserId, c.AccountId, key, TimeSpan.FromSeconds(Math.Clamp(c.TimeoutSeconds, 1, 120)));
    }
}
