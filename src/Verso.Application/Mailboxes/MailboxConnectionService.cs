using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Mail;
using Verso.Domain.Audit;
using Verso.Domain.Connections;

namespace Verso.Application.Mailboxes;

/// <summary>
/// Mailbox connection use cases (ADR 0024): create, update, deactivate and activate. Every change is audited with changed field names,
/// never a value and never the secret, which is encrypted before it reaches the database and never returned.
/// </summary>
public sealed class MailboxConnectionService(IVersoDbContext db, ICurrentUser user, TimeProvider clock, ISecretProtector secrets)
{
    public const string EntityType = "MailboxConnection";
    private const int MaxSecretLength = 4096; // a Google service-account key is about 2.5 KB

    public static class Actions
    {
        public const string Created = "MailboxConnectionCreated";
        public const string Updated = "MailboxConnectionUpdated";
        public const string SecretChanged = "MailboxConnectionSecretChanged";
        public const string ReadingChanged = "MailboxConnectionReadingChanged";
        public const string Deactivated = "MailboxConnectionDeactivated";
        public const string Activated = "MailboxConnectionActivated";
    }

    public async Task<IReadOnlyList<MailboxConnectionDto>> ListAsync(bool includeInactive, CancellationToken ct)
    {
        var query = db.MailboxConnections.AsNoTracking();
        if (!includeInactive)
        {
            query = query.Where(c => c.IsActive);
        }

        return (await query.OrderBy(c => c.Key).ToListAsync(ct)).Select(ToDto).ToList();
    }

    /// <summary>What a workflow author needs to pick a connection in an Email inbox step: active connections, by name. Never the address, the server or the login.</summary>
    public async Task<IReadOnlyList<MailboxConnectionOptionDto>> ListOptionsAsync(CancellationToken ct) =>
        await db.MailboxConnections.AsNoTracking().Where(c => c.IsActive).OrderBy(c => c.Name)
            .Select(c => new MailboxConnectionOptionDto(c.Key, c.Name, c.Provider, c.AllowReading)).ToListAsync(ct);

    public async Task<Result<MailboxConnectionDto>> CreateAsync(SaveMailboxConnectionRequest request, CancellationToken ct)
    {
        var errors = Validate(request, null, out var f);
        if (errors is not null)
        {
            return AppError.Validation(errors);
        }

        var key = request.Key!.Trim();
        if (await db.MailboxConnections.AnyAsync(c => c.Key == key, ct))
        {
            return KeyTaken(key);
        }

        var now = clock.GetUtcNow();
        var connection = MailboxConnection.Create(key, f!.Provider, f.Name, f.Address, f.Server, f.Port, f.Security, f.UserName, f.TenantId, f.ClientId, f.Timeout, user.Id, now);
        var hasSecret = !string.IsNullOrEmpty(request.Secret);
        if (hasSecret)
        {
            connection.SetSecret(secrets.Protect(request.Secret!, MailboxConnectionContexts.For(key)), user.Id, now);
        }

        var allowReading = request.AllowReading == true;
        if (allowReading)
        {
            connection.SetAllowReading(true, user.Id, now);
        }

        db.MailboxConnections.Add(connection);
        Audit(Actions.Created, connection.Id, now, new { key, provider = f.Provider, name = f.Name, hasSecret });
        if (allowReading)
        {
            Audit(Actions.ReadingChanged, connection.Id, now, new { key, allowReading });
        }

        if (hasSecret)
        {
            Audit(Actions.SecretChanged, connection.Id, now, new { key, action = "set" });
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            if (await db.MailboxConnections.AnyAsync(c => c.Key == key, CancellationToken.None))
            {
                return KeyTaken(key);
            }

            throw;
        }

        return ToDto(connection);
    }

    public async Task<Result<MailboxConnectionDto>> UpdateAsync(Guid id, SaveMailboxConnectionRequest request, CancellationToken ct)
    {
        if (await db.MailboxConnections.SingleOrDefaultAsync(c => c.Id == id, ct) is not { } connection)
        {
            return NotFound(id);
        }

        var errors = Validate(request, connection.Provider, out var f);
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
        Note("address", connection.Address != f.Address);
        Note("server", connection.Server != f.Server);
        Note("port", connection.Port != f.Port);
        Note("security", connection.Security != f.Security);
        Note("userName", connection.UserName != f.UserName);
        Note("tenantId", connection.TenantId != f.TenantId);
        Note("clientId", connection.ClientId != f.ClientId);
        Note("timeout", connection.TimeoutSeconds != f.Timeout);
        var readingChanged = request.AllowReading is { } wanted && wanted != connection.AllowReading;
        if (changed.Count > 0)
        {
            connection.Update(f.Name, f.Address, f.Server, f.Port, f.Security, f.UserName, f.TenantId, f.ClientId, f.Timeout, user.Id, now);
            Audit(Actions.Updated, id, now, new { key = connection.Key, changed });
        }

        if (readingChanged)
        {
            connection.SetAllowReading(request.AllowReading!.Value, user.Id, now);
            Audit(Actions.ReadingChanged, id, now, new { key = connection.Key, allowReading = connection.AllowReading });
        }

        if (request.ClearSecret == true && connection.SecretProtected is not null)
        {
            connection.SetSecret(null, user.Id, now);
            Audit(Actions.SecretChanged, id, now, new { key = connection.Key, action = "cleared" });
        }
        else if (!string.IsNullOrEmpty(request.Secret))
        {
            connection.SetSecret(secrets.Protect(request.Secret, MailboxConnectionContexts.For(connection.Key)), user.Id, now);
            Audit(Actions.SecretChanged, id, now, new { key = connection.Key, action = "set" });
        }

        await db.SaveChangesAsync(ct);
        return ToDto(connection);
    }

    public Task<Result<MailboxConnectionDto>> DeactivateAsync(Guid id, CancellationToken ct) => SetActiveAsync(id, false, ct);

    public Task<Result<MailboxConnectionDto>> ActivateAsync(Guid id, CancellationToken ct) => SetActiveAsync(id, true, ct);

    private async Task<Result<MailboxConnectionDto>> SetActiveAsync(Guid id, bool active, CancellationToken ct)
    {
        if (await db.MailboxConnections.SingleOrDefaultAsync(c => c.Id == id, ct) is not { } connection)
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

    private sealed record Fields(string Provider, string Name, string Address, string Server, int Port, string Security, string UserName, string TenantId, string ClientId, int Timeout);

    /// <param name="existingProvider">The provider of the connection being updated, or null when creating (the request names it).</param>
    private Dictionary<string, string[]>? Validate(SaveMailboxConnectionRequest r, string? existingProvider, out Fields? fields)
    {
        var creating = existingProvider is null;
        var provider = existingProvider ?? (r.Provider ?? "").Trim();
        fields = null;
        var errors = new Dictionary<string, string[]>();
        void Fail(string field, string message) => errors[field] = [message];

        if (!MailboxProviders.IsValid(provider))
        {
            Fail("provider", $"The mailbox type must be one of: {string.Join(", ", MailboxProviders.All)}.");
        }

        if (creating && !MailboxProviders.IsValidKey(r.Key?.Trim()))
        {
            Fail("key", "A key of 2–64 characters is required: lower-case letters, digits and hyphens.");
        }

        var name = (r.Name ?? "").Trim();
        if (name.Length is 0 or > 100)
        {
            Fail("name", "A name of 1–100 characters is required.");
        }

        var address = (r.Address ?? "").Trim();
        if (!MailboxProviders.IsValidAddress(address))
        {
            Fail("address", "Enter the mailbox address, such as accounts@example.com (no display name).");
        }

        var usesServer = MailboxProviders.UsesServer(provider);
        string server = "", security = MailboxProviders.Tls, userName = "", tenantId = "", clientId = "";
        var port = 0;
        if (usesServer)
        {
            server = (r.Server ?? "").Trim();
            if (!MailboxProviders.IsValidServer(server))
            {
                Fail("server", "Enter a host name such as imap.example.com (the port is its own field).");
            }

            port = r.Port ?? 0;
            if (port is < 0 or > 65535)
            {
                Fail("port", "The port must be 1–65535 (empty or 0 uses the default).");
            }

            security = string.IsNullOrWhiteSpace(r.Security) ? MailboxProviders.Tls : r.Security.Trim();
            if (security is not (MailboxProviders.Tls or MailboxProviders.StartTls))
            {
                Fail("security", "The connection must be encrypted: 'tls' or 'starttls'. Plain text is not allowed.");
            }

            userName = (r.UserName ?? "").Trim();
            if (userName.Length is 0 or > 254 || userName.Any(char.IsControl))
            {
                Fail("userName", "A login of 1–254 characters is required.");
            }
        }

        if (provider == MailboxProviders.Microsoft365)
        {
            tenantId = (r.TenantId ?? "").Trim();
            clientId = (r.ClientId ?? "").Trim();
            if (!MailboxProviders.IsValidGuid(tenantId))
            {
                Fail("tenantId", "Enter the directory (tenant) id, a GUID.");
            }

            if (!MailboxProviders.IsValidGuid(clientId))
            {
                Fail("clientId", "Enter the application (client) id, a GUID.");
            }
        }

        var timeout = r.TimeoutSeconds ?? 20;
        if (timeout is < 1 or > 120)
        {
            Fail("timeoutSeconds", "The timeout must be 1–120 seconds.");
        }

        if (!string.IsNullOrEmpty(r.Secret))
        {
            if (r.Secret.Length > MaxSecretLength || (provider != MailboxProviders.Gmail && r.Secret.Any(char.IsControl)))
            {
                Fail("secret", $"The secret can be at most {MaxSecretLength} characters{(provider == MailboxProviders.Gmail ? "" : " and has no control characters")}.");
            }
            else if (provider == MailboxProviders.Gmail && !LooksLikeServiceAccountKey(r.Secret))
            {
                Fail("secret", "For Gmail paste the service-account key file as JSON (it has client_email and private_key).");
            }
            else if (!secrets.IsConfigured)
            {
                Fail("secret", "A secret can't be stored yet: the administrator must set Secrets:MasterKey for the API and the Worker (see the runbook).");
            }
        }

        if (errors.Count > 0)
        {
            return errors;
        }

        fields = new Fields(provider, name, address, server, port, security, userName, tenantId, clientId, timeout);
        return null;
    }

    private static bool LooksLikeServiceAccountKey(string secret)
    {
        try
        {
            using var doc = JsonDocument.Parse(secret);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("client_email", out var email) && email.ValueKind == JsonValueKind.String
                && doc.RootElement.TryGetProperty("private_key", out var key) && key.ValueKind == JsonValueKind.String;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static MailboxConnectionDto ToDto(MailboxConnection c) => new(
        c.Id, c.Key, c.Provider, c.Name, c.Address, c.Server, c.Port, c.Security, c.UserName, c.TenantId, c.ClientId, c.TimeoutSeconds, c.IsActive,
        c.SecretProtected is not null, c.AllowReading, c.UpdatedAt, c.UpdatedBy);

    private void Audit(string action, Guid id, DateTimeOffset now, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(
            action, EntityType, id.ToString(), user.Id, user.Name, now,
            JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));

    private static AppError NotFound(Guid id) => AppError.NotFound("mailbox_connection.not_found", $"Mailbox connection {id} was not found.");

    private static AppError KeyTaken(string key) => AppError.Conflict("mailbox_connection.key_taken", $"A mailbox connection with the key '{key}' already exists.");
}

/// <summary>API side of "Test connection" (ADR 0024): records the request (audited) and queues the Worker. The API never opens a mailbox itself.</summary>
public sealed class MailboxConnectionTests(IVersoDbContext db, ICurrentUser user, TimeProvider clock, IMailboxConnectionTestJobs jobs)
{
    public const string EntityType = "MailboxConnectionTest";
    public const string RequestedAction = "MailboxConnectionTestRequested";
    public static readonly TimeSpan RetentionPeriod = TimeSpan.FromHours(24);

    public async Task<Result<MailboxConnectionTestDto>> RequestAsync(Guid connectionId, CancellationToken ct)
    {
        if (await db.MailboxConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Id == connectionId, ct) is not { } connection)
        {
            return AppError.NotFound("mailbox_connection.not_found", $"Mailbox connection {connectionId} was not found.");
        }

        if (!connection.IsActive)
        {
            return AppError.Conflict("mailbox_connection.inactive", "This connection is switched off. Turn it on to test it.");
        }

        var now = clock.GetUtcNow();
        var test = MailboxConnectionTest.Create(connection.Id, connection.Key, user.Id, now);
        db.MailboxConnectionTests.Add(test);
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
            test.Fail("mailbox.test_not_queued", "The test could not be queued. Is the job storage reachable?", now);
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        return ToDto(test);
    }

    public async Task<Result<MailboxConnectionTestDto>> GetAsync(Guid testId, CancellationToken ct) =>
        await db.MailboxConnectionTests.AsNoTracking().SingleOrDefaultAsync(t => t.Id == testId, ct) is { } test
            ? ToDto(test)
            : AppError.NotFound("mailbox_connection_test.not_found", $"Mailbox connection test {testId} was not found (tests are kept for 24 hours).");

    internal static MailboxConnectionTestDto ToDto(MailboxConnectionTest t) =>
        new(t.Id, t.ConnectionKey, t.Status.ToString(), t.Code, t.Message, t.FolderCount, t.RequestedAt, t.CompletedAt);
}

/// <summary>
/// Worker side: reads the saved connection, decrypts the secret in memory and asks the provider's reader to sign in and list the folders.
/// A mailbox that can't be opened is a failed test, not an error of the job. The result never contains the address, the server, the login or the secret.
/// </summary>
public sealed class MailboxConnectionTestRunner(IVersoDbContext db, ISecretProtector secrets, MailboxReaders readers, MailboxConnectionOptions options, TimeProvider clock)
{
    public async Task RunAsync(Guid testId, CancellationToken ct)
    {
        if (await db.MailboxConnectionTests.SingleOrDefaultAsync(t => t.Id == testId, ct) is not { IsFinished: false } test)
        {
            return; // gone (cleaned up) or already run
        }

        test.Start();
        await db.SaveChangesAsync(ct);

        try
        {
            var connection = await db.MailboxConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Id == test.ConnectionId, ct);
            if (connection is null || !connection.IsActive)
            {
                test.Fail("mailbox.connection_unavailable", "The connection no longer exists or is switched off.", clock.GetUtcNow());
            }
            else if (MailboxProviders.UsesServer(connection.Provider) && options.AllowedServers.Length > 0
                && !options.AllowedServers.Contains(connection.Server, StringComparer.OrdinalIgnoreCase))
            {
                test.Fail("mailbox.server_not_allowed", "The administrator has not allowed the Worker to connect to this server (MailboxConnections:AllowedServers).", clock.GetUtcNow());
            }
            else
            {
                var secret = "";
                if (connection.SecretProtected is not null)
                {
                    secret = secrets.Unprotect(connection.SecretProtected, MailboxConnectionContexts.For(connection.Key)) ?? "";
                    if (secret.Length == 0)
                    {
                        test.Fail("mailbox.secret_unreadable", "The stored secret can't be read: the Worker's Secrets:MasterKey is missing or differs from the API's. Set it, or type the secret again.", clock.GetUtcNow());
                        await db.SaveChangesAsync(CancellationToken.None);
                        return;
                    }
                }

                var result = await readers.ProbeAsync(
                    new MailboxSettings(connection.Provider, connection.Address, connection.Server, connection.Port, connection.Security, connection.UserName,
                        connection.TenantId, connection.ClientId, secret, TimeSpan.FromSeconds(connection.TimeoutSeconds)), ct);
                if (result.Ok)
                {
                    test.Succeed(result.FolderCount, clock.GetUtcNow());
                }
                else
                {
                    test.Fail(result.Code ?? "mailbox.test_failed", result.Message ?? "The test failed.", clock.GetUtcNow());
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            test.Fail("mailbox.test_failed", "The test could not be run.", clock.GetUtcNow());
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>Deletes tests older than 24 hours.</summary>
    public Task<int> CleanupAsync(CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow() - MailboxConnectionTests.RetentionPeriod;
        return db.MailboxConnectionTests.Where(t => t.RequestedAt < cutoff).ExecuteDeleteAsync(ct);
    }
}
