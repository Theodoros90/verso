using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Mail;
using Verso.Domain.Audit;
using Verso.Domain.Connections;

namespace Verso.Application.AzureBlob;

/// <summary>
/// Azure Blob connection use cases (ADR 0098): create, update, deactivate and activate. Every change is audited with changed field names, never a value
/// or the client secret, which is encrypted before it reaches the database and never returned.
/// </summary>
public sealed class AzureBlobConnectionService(IVersoDbContext db, ICurrentUser user, TimeProvider clock, ISecretProtector secrets)
{
    public const string EntityType = "AzureBlobConnection";

    public static class Actions
    {
        public const string Created = "AzureBlobConnectionCreated";
        public const string Updated = "AzureBlobConnectionUpdated";
        public const string SecretChanged = "AzureBlobConnectionSecretChanged";
        public const string ReadingChanged = "AzureBlobConnectionReadingChanged";
        public const string Deactivated = "AzureBlobConnectionDeactivated";
        public const string Activated = "AzureBlobConnectionActivated";
    }

    public async Task<IReadOnlyList<AzureBlobConnectionDto>> ListAsync(bool includeInactive, CancellationToken ct)
    {
        var query = db.AzureBlobConnections.AsNoTracking();
        if (!includeInactive)
        {
            query = query.Where(c => c.IsActive);
        }

        return (await query.OrderBy(c => c.Key).ToListAsync(ct)).Select(ToDto).ToList();
    }

    /// <summary>What a workflow author needs to pick a connection and one of its containers: active connections, by name.</summary>
    public async Task<IReadOnlyList<AzureBlobConnectionOptionDto>> ListOptionsAsync(CancellationToken ct) =>
        (await db.AzureBlobConnections.AsNoTracking().Where(c => c.IsActive).OrderBy(c => c.Name).ToListAsync(ct))
            .Select(c => new AzureBlobConnectionOptionDto(c.Key, c.Name, c.AllowReading, c.ContainerList)).ToList();

    public async Task<Result<AzureBlobConnectionDto>> CreateAsync(SaveAzureBlobConnectionRequest request, CancellationToken ct)
    {
        var errors = Validate(request, creating: true, out var f);
        if (errors is not null)
        {
            return AppError.Validation(errors);
        }

        var key = request.Key!.Trim();
        if (await db.AzureBlobConnections.AnyAsync(c => c.Key == key, ct))
        {
            return KeyTaken(key);
        }

        var now = clock.GetUtcNow();
        var connection = AzureBlobConnection.Create(key, f!.Name, f.TenantId, f.ClientId, f.Account, f.Containers, f.Timeout, user.Id, now);
        var hasClientSecret = !string.IsNullOrEmpty(request.ClientSecret);
        db.AzureBlobConnections.Add(connection);
        Audit(Actions.Created, connection.Id, now, new { key, name = f.Name, account = f.Account, containers = f.Containers, hasClientSecret });
        if (hasClientSecret)
        {
            connection.SetSecret(secrets.Protect(request.ClientSecret!, AzureBlobConnectionContexts.ClientSecret(key)), user.Id, now);
            Audit(Actions.SecretChanged, connection.Id, now, new { key, clientSecret = "set" });
        }

        if (request.AllowReading == true)
        {
            connection.SetAllowReading(true, user.Id, now);
            Audit(Actions.ReadingChanged, connection.Id, now, new { key, allowReading = true });
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            if (await db.AzureBlobConnections.AnyAsync(c => c.Key == key, CancellationToken.None))
            {
                return KeyTaken(key);
            }

            throw;
        }

        return ToDto(connection);
    }

    public async Task<Result<AzureBlobConnectionDto>> UpdateAsync(Guid id, SaveAzureBlobConnectionRequest request, CancellationToken ct)
    {
        if (await db.AzureBlobConnections.SingleOrDefaultAsync(c => c.Id == id, ct) is not { } connection)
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

        var scopeChanged = connection.Account != f!.Account || !connection.ContainerList.SequenceEqual(f.Containers, StringComparer.Ordinal);
        Note("name", connection.Name != f.Name);
        Note("tenantId", connection.TenantId != f.TenantId);
        Note("clientId", connection.ClientId != f.ClientId);
        Note("account", connection.Account != f.Account);
        Note("containers", !connection.ContainerList.SequenceEqual(f.Containers, StringComparer.Ordinal));
        Note("timeout", connection.TimeoutSeconds != f.Timeout);
        if (changed.Count > 0)
        {
            connection.Update(f.Name, f.TenantId, f.ClientId, f.Account, f.Containers, f.Timeout, user.Id, now);

            // The account and the list of containers limit what workflows can read, so a change to them is recorded in full.
            Audit(Actions.Updated, id, now, scopeChanged ? new { key = connection.Key, changed, account = f.Account, containers = f.Containers } : new { key = connection.Key, changed });
        }

        if (request.AllowReading is { } reading && reading != connection.AllowReading)
        {
            connection.SetAllowReading(reading, user.Id, now);
            Audit(Actions.ReadingChanged, id, now, new { key = connection.Key, allowReading = reading });
        }

        if (request.ClearClientSecret == true && connection.SecretProtected is not null)
        {
            connection.SetSecret(null, user.Id, now);
            Audit(Actions.SecretChanged, id, now, new { key = connection.Key, clientSecret = "cleared" });
        }
        else if (!string.IsNullOrEmpty(request.ClientSecret))
        {
            connection.SetSecret(secrets.Protect(request.ClientSecret, AzureBlobConnectionContexts.ClientSecret(connection.Key)), user.Id, now);
            Audit(Actions.SecretChanged, id, now, new { key = connection.Key, clientSecret = "set" });
        }

        await db.SaveChangesAsync(ct);
        return ToDto(connection);
    }

    public Task<Result<AzureBlobConnectionDto>> DeactivateAsync(Guid id, CancellationToken ct) => SetActiveAsync(id, false, ct);

    public Task<Result<AzureBlobConnectionDto>> ActivateAsync(Guid id, CancellationToken ct) => SetActiveAsync(id, true, ct);

    private async Task<Result<AzureBlobConnectionDto>> SetActiveAsync(Guid id, bool active, CancellationToken ct)
    {
        if (await db.AzureBlobConnections.SingleOrDefaultAsync(c => c.Id == id, ct) is not { } connection)
        {
            return NotFound(id);
        }

        if (connection.IsActive != active) // repeating the same change writes nothing
        {
            var now = clock.GetUtcNow();
            connection.SetActive(active, user.Id, now);
            Audit(active ? Actions.Activated : Actions.Deactivated, id, now, new { key = connection.Key });
            await db.SaveChangesAsync(ct);
        }

        return ToDto(connection);
    }

    private sealed record Fields(string Name, string TenantId, string ClientId, string Account, IReadOnlyList<string> Containers, int Timeout);

    private Dictionary<string, string[]>? Validate(SaveAzureBlobConnectionRequest r, bool creating, out Fields? fields)
    {
        fields = null;
        var errors = new Dictionary<string, string[]>();
        void Fail(string field, string message) => errors[field] = [message];

        if (creating && !AzureBlobRules.IsValidKey(r.Key?.Trim()))
        {
            Fail("key", "A key of 2–64 characters is required: lower-case letters, digits and hyphens.");
        }

        var name = (r.Name ?? "").Trim();
        if (name.Length is 0 or > 100)
        {
            Fail("name", "A name of 1–100 characters is required.");
        }

        var tenantId = (r.TenantId ?? "").Trim();
        if (!AzureBlobRules.IsValidId(tenantId))
        {
            Fail("tenantId", "Enter the directory (tenant) id, a GUID.");
        }

        var clientId = (r.ClientId ?? "").Trim();
        if (!AzureBlobRules.IsValidId(clientId))
        {
            Fail("clientId", "Enter the application (client) id, a GUID.");
        }

        var account = (r.Account ?? "").Trim().ToLowerInvariant();
        if (!AzureBlobRules.IsValidAccount(account))
        {
            Fail("account", "Enter the storage account's name only, such as bankdocuments: 3–24 lower-case letters and digits, not an address.");
        }

        var given = (r.Containers ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        var containers = new List<string>();
        for (var i = 0; i < given.Count; i++)
        {
            var container = given[i].Trim();
            if (!AzureBlobRules.IsValidContainer(container))
            {
                Fail("containers", $"Container {i + 1} must be a container's name such as loan-documents: 3–63 lower-case letters, digits and single hyphens, no folder or address.");
                break;
            }

            if (!containers.Contains(container, StringComparer.Ordinal))
            {
                containers.Add(container);
            }
        }

        if (given.Count == 0)
        {
            Fail("containers", "Enter at least one container. Workflows can read only the containers listed here.");
        }
        else if (containers.Count > AzureBlobRules.MaxContainers)
        {
            Fail("containers", $"At most {AzureBlobRules.MaxContainers} containers.");
        }

        var timeout = r.TimeoutSeconds ?? 30;
        if (timeout is < 1 or > 120)
        {
            Fail("timeoutSeconds", "The timeout must be 1–120 seconds.");
        }

        if (!string.IsNullOrEmpty(r.ClientSecret))
        {
            if (r.ClientSecret.Length > AzureBlobRules.MaxSecretLength || r.ClientSecret.Any(char.IsControl))
            {
                Fail("clientSecret", $"The client secret can be at most {AzureBlobRules.MaxSecretLength} characters and has no control characters.");
            }
            else if (!secrets.IsConfigured)
            {
                Fail("clientSecret", "A client secret can't be stored yet: the administrator must set Secrets:MasterKey for the API and the Worker (see the runbook).");
            }
        }

        if (errors.Count > 0)
        {
            return errors;
        }

        fields = new Fields(name, tenantId.ToLowerInvariant(), clientId.ToLowerInvariant(), account, containers, timeout);
        return null;
    }

    internal static AzureBlobConnectionDto ToDto(AzureBlobConnection c) => new(
        c.Id, c.Key, c.Name, c.TenantId, c.ClientId, c.Account, c.ContainerList, c.TimeoutSeconds, c.IsActive, c.SecretProtected is not null, c.AllowReading, c.UpdatedAt, c.UpdatedBy);

    private void Audit(string action, Guid id, DateTimeOffset now, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(
            action, EntityType, id.ToString(), user.Id, user.Name, now,
            JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));

    private static AppError NotFound(Guid id) => AppError.NotFound("azure_blob_connection.not_found", $"Azure Blob connection {id} was not found.");

    private static AppError KeyTaken(string key) => AppError.Conflict("azure_blob_connection.key_taken", $"An Azure Blob connection with the key '{key}' already exists.");
}

/// <summary>API side of "Test connection" (ADR 0098): records the request (audited) and queues the Worker. The API never calls Microsoft itself.</summary>
public sealed class AzureBlobConnectionTests(IVersoDbContext db, ICurrentUser user, TimeProvider clock, IAzureBlobConnectionTestJobs jobs)
{
    public const string EntityType = "AzureBlobConnectionTest";
    public const string RequestedAction = "AzureBlobConnectionTestRequested";
    public static readonly TimeSpan RetentionPeriod = TimeSpan.FromHours(24);

    public async Task<Result<AzureBlobConnectionTestDto>> RequestAsync(Guid connectionId, CancellationToken ct)
    {
        if (await db.AzureBlobConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Id == connectionId, ct) is not { } connection)
        {
            return AppError.NotFound("azure_blob_connection.not_found", $"Azure Blob connection {connectionId} was not found.");
        }

        if (!connection.IsActive)
        {
            return AppError.Conflict("azure_blob_connection.inactive", "This connection is switched off. Turn it on to test it.");
        }

        var now = clock.GetUtcNow();
        var test = AzureBlobConnectionTest.Create(connection.Id, connection.Key, user.Id, now);
        db.AzureBlobConnectionTests.Add(test);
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
            test.Fail("azureblob.test_not_queued", AzureBlobMessages.For("azureblob.test_not_queued"), null, now);
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        return ToDto(test);
    }

    public async Task<Result<AzureBlobConnectionTestDto>> GetAsync(Guid testId, CancellationToken ct) =>
        await db.AzureBlobConnectionTests.AsNoTracking().SingleOrDefaultAsync(t => t.Id == testId, ct) is { } test
            ? ToDto(test)
            : AppError.NotFound("azure_blob_connection_test.not_found", $"Azure Blob connection test {testId} was not found (tests are kept for 24 hours).");

    internal static AzureBlobConnectionTestDto ToDto(AzureBlobConnectionTest t) =>
        new(t.Id, t.ConnectionKey, t.Status.ToString(), t.Code, t.Message,
            t.ContainerResults is null ? [] : JsonSerializer.Deserialize<List<AzureBlobContainerResultDto>>(t.ContainerResults) ?? [], t.RequestedAt, t.CompletedAt);
}

/// <summary>
/// Worker side of Test connection: signs in and asks each allowed container for a listing of one entry. No file is read. Works
/// whether or not workflows may read, so an administrator can test first. A container that can't be read is a failed test, not an error of the job.
/// </summary>
public sealed class AzureBlobConnectionTestRunner(IVersoDbContext db, ISecretProtector secrets, IAzureBlobClient client, TimeProvider clock)
{
    public async Task RunAsync(Guid testId, CancellationToken ct)
    {
        if (await db.AzureBlobConnectionTests.SingleOrDefaultAsync(t => t.Id == testId, ct) is not { IsFinished: false } test)
        {
            return; // gone (cleaned up) or already run
        }

        test.Start();
        await db.SaveChangesAsync(ct);

        try
        {
            var connection = await db.AzureBlobConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Id == test.ConnectionId, ct);
            var settings = AzureBlobConnectionChecks.Settings(connection, secrets, container: null);
            await using var session = await client.OpenAsync(settings, ct);
            var results = new List<AzureBlobContainerResultDto>();
            foreach (var container in connection!.ContainerList)
            {
                try
                {
                    await session.ProbeContainerAsync(container, ct);
                    results.Add(new(container, true, null, null));
                }
                catch (AzureBlobException ex)
                {
                    results.Add(new(container, false, ex.Code, AzureBlobMessages.For(ex.Code)));
                    if (ex.RetryAfter is not null)
                    {
                        break; // Microsoft asked for a pause: ask nothing more
                    }
                }
            }

            var json = JsonSerializer.Serialize(results);
            if (results.All(r => r.Ok))
            {
                test.Succeed(json, clock.GetUtcNow());
            }
            else
            {
                test.Fail("azureblob.containers_failed", AzureBlobMessages.For("azureblob.containers_failed"), json, clock.GetUtcNow());
            }
        }
        catch (AzureBlobException ex)
        {
            test.Fail(ex.Code, AzureBlobMessages.For(ex.Code), null, clock.GetUtcNow());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            test.Fail("azureblob.test_failed", AzureBlobMessages.For("azureblob.test_failed"), null, clock.GetUtcNow());
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>Deletes tests older than 24 hours.</summary>
    public Task<int> CleanupAsync(CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow() - AzureBlobConnectionTests.RetentionPeriod;
        return db.AzureBlobConnectionTests.Where(t => t.RequestedAt < cutoff).ExecuteDeleteAsync(ct);
    }
}

/// <summary>The checks before any request (ADR 0098, point 1), in order; the client secret is decrypted last, and only when everything else passed.</summary>
internal static class AzureBlobConnectionChecks
{
    /// <param name="container">The container a workflow wants to read, which also needs the reading switch; null for Test connection.</param>
    public static AzureBlobSettings Settings(AzureBlobConnection? connection, ISecretProtector secrets, string? container)
    {
        if (connection is null || !connection.IsActive)
        {
            throw new AzureBlobException("azureblob.connection_unavailable");
        }

        if (container is not null && !connection.AllowReading)
        {
            throw new AzureBlobException("azureblob.reading_not_allowed");
        }

        if (container is not null && !connection.ContainerList.Contains(container, StringComparer.Ordinal))
        {
            throw new AzureBlobException("azureblob.container_not_allowed");
        }

        var secret = connection.SecretProtected is null ? null : secrets.Unprotect(connection.SecretProtected, AzureBlobConnectionContexts.ClientSecret(connection.Key));
        return string.IsNullOrEmpty(secret)
            ? throw new AzureBlobException("azureblob.secret_unreadable")
            : new AzureBlobSettings(connection.TenantId, connection.ClientId, connection.Account, secret, TimeSpan.FromSeconds(Math.Clamp(connection.TimeoutSeconds, 1, 120)));
    }
}
