using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Mail;
using Verso.Domain.Audit;
using Verso.Domain.Connections;

namespace Verso.Application.SharePoint;

/// <summary>
/// SharePoint connection use cases (ADR 0097): create, update, deactivate and activate. Every change is audited with changed field names, never a value
/// or the client secret, which is encrypted before it reaches the database and never returned.
/// </summary>
public sealed class SharePointConnectionService(IVersoDbContext db, ICurrentUser user, TimeProvider clock, ISecretProtector secrets)
{
    public const string EntityType = "SharePointConnection";

    public static class Actions
    {
        public const string Created = "SharePointConnectionCreated";
        public const string Updated = "SharePointConnectionUpdated";
        public const string SecretChanged = "SharePointConnectionSecretChanged";
        public const string ReadingChanged = "SharePointConnectionReadingChanged";
        public const string Deactivated = "SharePointConnectionDeactivated";
        public const string Activated = "SharePointConnectionActivated";
    }

    public async Task<IReadOnlyList<SharePointConnectionDto>> ListAsync(bool includeInactive, CancellationToken ct)
    {
        var query = db.SharePointConnections.AsNoTracking();
        if (!includeInactive)
        {
            query = query.Where(c => c.IsActive);
        }

        return (await query.OrderBy(c => c.Key).ToListAsync(ct)).Select(ToDto).ToList();
    }

    /// <summary>What a workflow author needs to pick a connection and one of its sites: active connections, by name.</summary>
    public async Task<IReadOnlyList<SharePointConnectionOptionDto>> ListOptionsAsync(CancellationToken ct) =>
        (await db.SharePointConnections.AsNoTracking().Where(c => c.IsActive).OrderBy(c => c.Name).ToListAsync(ct))
            .Select(c => new SharePointConnectionOptionDto(c.Key, c.Name, c.AllowReading, c.SiteList)).ToList();

    public async Task<Result<SharePointConnectionDto>> CreateAsync(SaveSharePointConnectionRequest request, CancellationToken ct)
    {
        var errors = Validate(request, creating: true, out var f);
        if (errors is not null)
        {
            return AppError.Validation(errors);
        }

        var key = request.Key!.Trim();
        if (await db.SharePointConnections.AnyAsync(c => c.Key == key, ct))
        {
            return KeyTaken(key);
        }

        var now = clock.GetUtcNow();
        var connection = SharePointConnection.Create(key, f!.Name, f.TenantId, f.ClientId, f.Sites, f.Timeout, user.Id, now);
        var hasClientSecret = !string.IsNullOrEmpty(request.ClientSecret);
        db.SharePointConnections.Add(connection);
        Audit(Actions.Created, connection.Id, now, new { key, name = f.Name, sites = f.Sites, hasClientSecret });
        if (hasClientSecret)
        {
            connection.SetSecret(secrets.Protect(request.ClientSecret!, SharePointConnectionContexts.ClientSecret(key)), user.Id, now);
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
            if (await db.SharePointConnections.AnyAsync(c => c.Key == key, CancellationToken.None))
            {
                return KeyTaken(key);
            }

            throw;
        }

        return ToDto(connection);
    }

    public async Task<Result<SharePointConnectionDto>> UpdateAsync(Guid id, SaveSharePointConnectionRequest request, CancellationToken ct)
    {
        if (await db.SharePointConnections.SingleOrDefaultAsync(c => c.Id == id, ct) is not { } connection)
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

        var sitesChanged = !connection.SiteList.SequenceEqual(f!.Sites, StringComparer.Ordinal);
        Note("name", connection.Name != f.Name);
        Note("tenantId", connection.TenantId != f.TenantId);
        Note("clientId", connection.ClientId != f.ClientId);
        Note("sites", sitesChanged);
        Note("timeout", connection.TimeoutSeconds != f.Timeout);
        if (changed.Count > 0)
        {
            connection.Update(f.Name, f.TenantId, f.ClientId, f.Sites, f.Timeout, user.Id, now);

            // The list of sites limits what workflows can read, so a change to it is recorded in full.
            Audit(Actions.Updated, id, now, sitesChanged ? new { key = connection.Key, changed, sites = f.Sites } : new { key = connection.Key, changed });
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
            connection.SetSecret(secrets.Protect(request.ClientSecret, SharePointConnectionContexts.ClientSecret(connection.Key)), user.Id, now);
            Audit(Actions.SecretChanged, id, now, new { key = connection.Key, clientSecret = "set" });
        }

        await db.SaveChangesAsync(ct);
        return ToDto(connection);
    }

    public Task<Result<SharePointConnectionDto>> DeactivateAsync(Guid id, CancellationToken ct) => SetActiveAsync(id, false, ct);

    public Task<Result<SharePointConnectionDto>> ActivateAsync(Guid id, CancellationToken ct) => SetActiveAsync(id, true, ct);

    private async Task<Result<SharePointConnectionDto>> SetActiveAsync(Guid id, bool active, CancellationToken ct)
    {
        if (await db.SharePointConnections.SingleOrDefaultAsync(c => c.Id == id, ct) is not { } connection)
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

    private sealed record Fields(string Name, string TenantId, string ClientId, IReadOnlyList<string> Sites, int Timeout);

    private Dictionary<string, string[]>? Validate(SaveSharePointConnectionRequest r, bool creating, out Fields? fields)
    {
        fields = null;
        var errors = new Dictionary<string, string[]>();
        void Fail(string field, string message) => errors[field] = [message];

        if (creating && !SharePointRules.IsValidKey(r.Key?.Trim()))
        {
            Fail("key", "A key of 2–64 characters is required: lower-case letters, digits and hyphens.");
        }

        var name = (r.Name ?? "").Trim();
        if (name.Length is 0 or > 100)
        {
            Fail("name", "A name of 1–100 characters is required.");
        }

        var tenantId = (r.TenantId ?? "").Trim();
        if (!SharePointRules.IsValidId(tenantId))
        {
            Fail("tenantId", "Enter the directory (tenant) id, a GUID.");
        }

        var clientId = (r.ClientId ?? "").Trim();
        if (!SharePointRules.IsValidId(clientId))
        {
            Fail("clientId", "Enter the application (client) id, a GUID.");
        }

        var given = (r.Sites ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        var sites = new List<string>();
        for (var i = 0; i < given.Count; i++)
        {
            if (SharePointRules.NormaliseSite(given[i]) is not { } site)
            {
                Fail("sites", $"Site {i + 1} must be an address such as https://bank.sharepoint.com/sites/Loans: SharePoint Online only, no library, folder or page, and not OneDrive.");
                break;
            }

            if (!sites.Contains(site, StringComparer.OrdinalIgnoreCase))
            {
                sites.Add(site);
            }
        }

        if (given.Count == 0)
        {
            Fail("sites", "Enter at least one site. Workflows can read only the sites listed here.");
        }
        else if (sites.Count > SharePointRules.MaxSites)
        {
            Fail("sites", $"At most {SharePointRules.MaxSites} sites.");
        }

        var timeout = r.TimeoutSeconds ?? 30;
        if (timeout is < 1 or > 120)
        {
            Fail("timeoutSeconds", "The timeout must be 1–120 seconds.");
        }

        if (!string.IsNullOrEmpty(r.ClientSecret))
        {
            if (r.ClientSecret.Length > SharePointRules.MaxSecretLength || r.ClientSecret.Any(char.IsControl))
            {
                Fail("clientSecret", $"The client secret can be at most {SharePointRules.MaxSecretLength} characters and has no control characters.");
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

        fields = new Fields(name, tenantId.ToLowerInvariant(), clientId.ToLowerInvariant(), sites, timeout);
        return null;
    }

    internal static SharePointConnectionDto ToDto(SharePointConnection c) => new(
        c.Id, c.Key, c.Name, c.TenantId, c.ClientId, c.SiteList, c.TimeoutSeconds, c.IsActive, c.SecretProtected is not null, c.AllowReading, c.UpdatedAt, c.UpdatedBy);

    private void Audit(string action, Guid id, DateTimeOffset now, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(
            action, EntityType, id.ToString(), user.Id, user.Name, now,
            JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));

    private static AppError NotFound(Guid id) => AppError.NotFound("sharepoint_connection.not_found", $"SharePoint connection {id} was not found.");

    private static AppError KeyTaken(string key) => AppError.Conflict("sharepoint_connection.key_taken", $"A SharePoint connection with the key '{key}' already exists.");
}

/// <summary>API side of "Test connection" (ADR 0097): records the request (audited) and queues the Worker. The API never calls Microsoft itself.</summary>
public sealed class SharePointConnectionTests(IVersoDbContext db, ICurrentUser user, TimeProvider clock, ISharePointConnectionTestJobs jobs)
{
    public const string EntityType = "SharePointConnectionTest";
    public const string RequestedAction = "SharePointConnectionTestRequested";
    public static readonly TimeSpan RetentionPeriod = TimeSpan.FromHours(24);

    public async Task<Result<SharePointConnectionTestDto>> RequestAsync(Guid connectionId, CancellationToken ct)
    {
        if (await db.SharePointConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Id == connectionId, ct) is not { } connection)
        {
            return AppError.NotFound("sharepoint_connection.not_found", $"SharePoint connection {connectionId} was not found.");
        }

        if (!connection.IsActive)
        {
            return AppError.Conflict("sharepoint_connection.inactive", "This connection is switched off. Turn it on to test it.");
        }

        var now = clock.GetUtcNow();
        var test = SharePointConnectionTest.Create(connection.Id, connection.Key, user.Id, now);
        db.SharePointConnectionTests.Add(test);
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
            test.Fail("sharepoint.test_not_queued", SharePointMessages.For("sharepoint.test_not_queued"), null, now);
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        return ToDto(test);
    }

    public async Task<Result<SharePointConnectionTestDto>> GetAsync(Guid testId, CancellationToken ct) =>
        await db.SharePointConnectionTests.AsNoTracking().SingleOrDefaultAsync(t => t.Id == testId, ct) is { } test
            ? ToDto(test)
            : AppError.NotFound("sharepoint_connection_test.not_found", $"SharePoint connection test {testId} was not found (tests are kept for 24 hours).");

    internal static SharePointConnectionTestDto ToDto(SharePointConnectionTest t) =>
        new(t.Id, t.ConnectionKey, t.Status.ToString(), t.Code, t.Message,
            t.SiteResults is null ? [] : JsonSerializer.Deserialize<List<SharePointSiteResultDto>>(t.SiteResults) ?? [], t.RequestedAt, t.CompletedAt);
}

/// <summary>
/// Worker side of Test connection: signs in and, for each allowed site, reads its name and counts its libraries and lists. No file or item is read. Works
/// whether or not workflows may read, so an administrator can test first. A site that can't be read is a failed test, not an error of the job.
/// </summary>
public sealed class SharePointConnectionTestRunner(IVersoDbContext db, ISecretProtector secrets, ISharePointClient client, TimeProvider clock)
{
    public async Task RunAsync(Guid testId, CancellationToken ct)
    {
        if (await db.SharePointConnectionTests.SingleOrDefaultAsync(t => t.Id == testId, ct) is not { IsFinished: false } test)
        {
            return; // gone (cleaned up) or already run
        }

        test.Start();
        await db.SaveChangesAsync(ct);

        try
        {
            var connection = await db.SharePointConnections.AsNoTracking().SingleOrDefaultAsync(c => c.Id == test.ConnectionId, ct);
            var settings = SharePointConnectionChecks.Settings(connection, secrets, site: null);
            await using var session = await client.OpenAsync(settings, ct);
            var results = new List<SharePointSiteResultDto>();
            foreach (var site in connection!.SiteList)
            {
                try
                {
                    var (name, libraries, lists) = await session.DescribeSiteAsync(site, ct);
                    results.Add(new(site, true, null, null, name.Length > 200 ? name[..200] : name, libraries, lists));
                }
                catch (SharePointException ex)
                {
                    results.Add(new(site, false, ex.Code, SharePointMessages.For(ex.Code), null, null, null));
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
                test.Fail("sharepoint.sites_failed", SharePointMessages.For("sharepoint.sites_failed"), json, clock.GetUtcNow());
            }
        }
        catch (SharePointException ex)
        {
            test.Fail(ex.Code, SharePointMessages.For(ex.Code), null, clock.GetUtcNow());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            test.Fail("sharepoint.test_failed", SharePointMessages.For("sharepoint.test_failed"), null, clock.GetUtcNow());
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>Deletes tests older than 24 hours.</summary>
    public Task<int> CleanupAsync(CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow() - SharePointConnectionTests.RetentionPeriod;
        return db.SharePointConnectionTests.Where(t => t.RequestedAt < cutoff).ExecuteDeleteAsync(ct);
    }
}

/// <summary>The checks before any request (ADR 0097, point 1), in order; the client secret is decrypted last, and only when everything else passed.</summary>
internal static class SharePointConnectionChecks
{
    /// <param name="site">The site a workflow wants to read, which also needs the reading switch; null for Test connection.</param>
    public static SharePointSettings Settings(SharePointConnection? connection, ISecretProtector secrets, string? site)
    {
        if (connection is null || !connection.IsActive)
        {
            throw new SharePointException("sharepoint.connection_unavailable");
        }

        if (site is not null && !connection.AllowReading)
        {
            throw new SharePointException("sharepoint.reading_not_allowed");
        }

        if (site is not null && !connection.SiteList.Contains(site, StringComparer.OrdinalIgnoreCase))
        {
            throw new SharePointException("sharepoint.site_not_allowed");
        }

        var secret = connection.SecretProtected is null ? null : secrets.Unprotect(connection.SecretProtected, SharePointConnectionContexts.ClientSecret(connection.Key));
        return string.IsNullOrEmpty(secret)
            ? throw new SharePointException("sharepoint.secret_unreadable")
            : new SharePointSettings(connection.TenantId, connection.ClientId, secret, TimeSpan.FromSeconds(Math.Clamp(connection.TimeoutSeconds, 1, 120)));
    }
}
