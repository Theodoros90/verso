using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Connections;
using Verso.Application.Mail;
using Verso.Domain.Audit;
using Verso.Domain.Connections;

namespace Verso.Application.S3;

/// <summary>
/// Amazon S3 connection use cases (ADR 0099): create, update, deactivate and activate. Every change is audited with changed field names, never a value
/// or the secret access key, which is encrypted before it reaches the database and never returned.
/// </summary>
public sealed class S3ConnectionService(IVersoDbContext db, ICurrentUser user, TimeProvider clock, ISecretProtector secrets)
{
    public const string EntityType = "S3Connection";

    public static class Actions
    {
        public const string Created = "S3ConnectionCreated";
        public const string Updated = "S3ConnectionUpdated";
        public const string SecretChanged = "S3ConnectionSecretChanged";
        public const string ReadingChanged = "S3ConnectionReadingChanged";
        public const string Deactivated = "S3ConnectionDeactivated";
        public const string Activated = "S3ConnectionActivated";
    }

    public async Task<IReadOnlyList<S3ConnectionDto>> ListAsync(bool includeInactive, CancellationToken ct)
    {
        var query = db.S3Connections.AsNoTracking();
        if (!includeInactive)
        {
            query = query.Where(c => c.IsActive);
        }

        return (await query.OrderBy(c => c.Key).ToListAsync(ct)).Select(ToDto).ToList();
    }

    /// <summary>What a workflow author needs to pick a connection and one of its buckets: active connections, by name.</summary>
    public async Task<IReadOnlyList<S3ConnectionOptionDto>> ListOptionsAsync(CancellationToken ct) =>
        (await db.S3Connections.AsNoTracking().Where(c => c.IsActive).OrderBy(c => c.Name).ToListAsync(ct))
            .Select(c => new S3ConnectionOptionDto(c.Key, c.Name, c.AllowReading, c.BucketList)).ToList();

    public async Task<Result<S3ConnectionDto>> CreateAsync(SaveS3ConnectionRequest request, CancellationToken ct)
    {
        var errors = Validate(request, creating: true, out var f);
        if (errors is not null)
        {
            return AppError.Validation(errors);
        }

        var key = request.Key!.Trim();
        if (await db.S3Connections.AnyAsync(c => c.Key == key, ct))
        {
            return KeyTaken(key);
        }

        var now = clock.GetUtcNow();
        var connection = S3Connection.Create(key, f!.Name, f.AccessKeyId, f.Region, f.Buckets, f.Timeout, user.Id, now);
        var hasSecretAccessKey = !string.IsNullOrEmpty(request.SecretAccessKey);
        db.S3Connections.Add(connection);
        Audit(Actions.Created, connection.Id, now, new { key, name = f.Name, region = f.Region, buckets = f.Buckets, hasSecretAccessKey });
        if (hasSecretAccessKey)
        {
            connection.SetSecret(secrets.Protect(request.SecretAccessKey!, S3ConnectionContexts.SecretAccessKey(key)), user.Id, now);
            Audit(Actions.SecretChanged, connection.Id, now, new { key, secretAccessKey = "set" });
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
            if (await db.S3Connections.AnyAsync(c => c.Key == key, CancellationToken.None))
            {
                return KeyTaken(key);
            }

            throw;
        }

        return ToDto(connection);
    }

    public async Task<Result<S3ConnectionDto>> UpdateAsync(Guid id, SaveS3ConnectionRequest request, CancellationToken ct)
    {
        if (await db.S3Connections.SingleOrDefaultAsync(c => c.Id == id, ct) is not { } connection)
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

        var scopeChanged = connection.Region != f!.Region || !connection.BucketList.SequenceEqual(f.Buckets, StringComparer.Ordinal);
        Note("name", connection.Name != f.Name);
        Note("accessKeyId", connection.AccessKeyId != f.AccessKeyId);
        Note("region", connection.Region != f.Region);
        Note("buckets", !connection.BucketList.SequenceEqual(f.Buckets, StringComparer.Ordinal));
        Note("timeout", connection.TimeoutSeconds != f.Timeout);
        if (changed.Count > 0)
        {
            connection.Update(f.Name, f.AccessKeyId, f.Region, f.Buckets, f.Timeout, user.Id, now);

            // The region and the list of buckets limit what workflows can read, so a change to them is recorded in full.
            Audit(Actions.Updated, id, now, scopeChanged ? new { key = connection.Key, changed, region = f.Region, buckets = f.Buckets } : new { key = connection.Key, changed });
        }

        if (request.AllowReading is { } reading && reading != connection.AllowReading)
        {
            connection.SetAllowReading(reading, user.Id, now);
            Audit(Actions.ReadingChanged, id, now, new { key = connection.Key, allowReading = reading });
        }

        if (request.ClearSecretAccessKey == true && connection.SecretProtected is not null)
        {
            connection.SetSecret(null, user.Id, now);
            Audit(Actions.SecretChanged, id, now, new { key = connection.Key, secretAccessKey = "cleared" });
        }
        else if (!string.IsNullOrEmpty(request.SecretAccessKey))
        {
            connection.SetSecret(secrets.Protect(request.SecretAccessKey, S3ConnectionContexts.SecretAccessKey(connection.Key)), user.Id, now);
            Audit(Actions.SecretChanged, id, now, new { key = connection.Key, secretAccessKey = "set" });
        }

        await db.SaveChangesAsync(ct);
        return ToDto(connection);
    }

    public Task<Result<S3ConnectionDto>> DeactivateAsync(Guid id, CancellationToken ct) => SetActiveAsync(id, false, ct);

    public Task<Result<S3ConnectionDto>> ActivateAsync(Guid id, CancellationToken ct) => SetActiveAsync(id, true, ct);

    private async Task<Result<S3ConnectionDto>> SetActiveAsync(Guid id, bool active, CancellationToken ct)
    {
        if (await db.S3Connections.SingleOrDefaultAsync(c => c.Id == id, ct) is not { } connection)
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

    private sealed record Fields(string Name, string AccessKeyId, string Region, IReadOnlyList<string> Buckets, int Timeout);

    private Dictionary<string, string[]>? Validate(SaveS3ConnectionRequest r, bool creating, out Fields? fields)
    {
        fields = null;
        var errors = new Dictionary<string, string[]>();
        void Fail(string field, string message) => errors[field] = [message];

        if (creating && !S3Rules.IsValidKey(r.Key?.Trim()))
        {
            Fail("key", "A key of 2–64 characters is required: lower-case letters, digits and hyphens.");
        }

        var name = (r.Name ?? "").Trim();
        if (name.Length is 0 or > 100)
        {
            Fail("name", "A name of 1–100 characters is required.");
        }

        var accessKeyId = (r.AccessKeyId ?? "").Trim();
        if (!AiProviders.IsAwsAccessKeyId(accessKeyId))
        {
            Fail("accessKeyId", "Enter the id of a long-term access key: it starts with AKIA. Temporary keys (ASIA…) can't be used.");
        }

        var region = (r.Region ?? "").Trim().ToLowerInvariant();
        if (!AiProviders.IsAwsRegion(region))
        {
            Fail("region", "Enter the region of the buckets, such as eu-central-1.");
        }

        var given = (r.Buckets ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        var buckets = new List<string>();
        for (var i = 0; i < given.Count; i++)
        {
            var bucket = given[i].Trim();
            if (!S3Rules.IsValidBucket(bucket))
            {
                Fail("buckets", $"Bucket {i + 1} must be a bucket's name such as bank-loan-documents: 3–63 lower-case letters, digits and hyphens, no folder or address. Buckets with a dot in their name can't be read.");
                break;
            }

            if (!buckets.Contains(bucket, StringComparer.Ordinal))
            {
                buckets.Add(bucket);
            }
        }

        if (given.Count == 0)
        {
            Fail("buckets", "Enter at least one bucket. Workflows can read only the buckets listed here.");
        }
        else if (buckets.Count > S3Rules.MaxBuckets)
        {
            Fail("buckets", $"At most {S3Rules.MaxBuckets} buckets.");
        }

        var timeout = r.TimeoutSeconds ?? 30;
        if (timeout is < 1 or > 120)
        {
            Fail("timeoutSeconds", "The timeout must be 1–120 seconds.");
        }

        if (!string.IsNullOrEmpty(r.SecretAccessKey))
        {
            if (r.SecretAccessKey.Length > S3Rules.MaxSecretLength || r.SecretAccessKey.Any(char.IsControl))
            {
                Fail("secretAccessKey", $"The secret access key can be at most {S3Rules.MaxSecretLength} characters and has no control characters.");
            }
            else if (!secrets.IsConfigured)
            {
                Fail("secretAccessKey", "A secret access key can't be stored yet: the administrator must set Secrets:MasterKey for the API and the Worker (see the runbook).");
            }
        }

        if (errors.Count > 0)
        {
            return errors;
        }

        fields = new Fields(name, accessKeyId, region, buckets, timeout);
        return null;
    }

    internal static S3ConnectionDto ToDto(S3Connection c) => new(
        c.Id, c.Key, c.Name, c.AccessKeyId, c.Region, c.BucketList, c.TimeoutSeconds, c.IsActive, c.SecretProtected is not null, c.AllowReading, c.UpdatedAt, c.UpdatedBy);

    private void Audit(string action, Guid id, DateTimeOffset now, object details) =>
        db.AuditEntries.Add(AuditEntry.Record(
            action, EntityType, id.ToString(), user.Id, user.Name, now,
            JsonSerializer.Serialize(details), Activity.Current?.TraceId.ToHexString()));

    private static AppError NotFound(Guid id) => AppError.NotFound("s3_connection.not_found", $"Amazon S3 connection {id} was not found.");

    private static AppError KeyTaken(string key) => AppError.Conflict("s3_connection.key_taken", $"An Amazon S3 connection with the key '{key}' already exists.");
}

/// <summary>API side of "Test connection" (ADR 0099): records the request (audited) and queues the Worker. The API never calls AWS itself.</summary>
public sealed class S3ConnectionTests(IVersoDbContext db, ICurrentUser user, TimeProvider clock, IS3ConnectionTestJobs jobs)
{
    public const string EntityType = "S3ConnectionTest";
    public const string RequestedAction = "S3ConnectionTestRequested";
    public static readonly TimeSpan RetentionPeriod = TimeSpan.FromHours(24);

    public async Task<Result<S3ConnectionTestDto>> RequestAsync(Guid connectionId, CancellationToken ct)
    {
        if (await db.S3Connections.AsNoTracking().SingleOrDefaultAsync(c => c.Id == connectionId, ct) is not { } connection)
        {
            return AppError.NotFound("s3_connection.not_found", $"Amazon S3 connection {connectionId} was not found.");
        }

        if (!connection.IsActive)
        {
            return AppError.Conflict("s3_connection.inactive", "This connection is switched off. Turn it on to test it.");
        }

        var now = clock.GetUtcNow();
        var test = S3ConnectionTest.Create(connection.Id, connection.Key, user.Id, now);
        db.S3ConnectionTests.Add(test);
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
            test.Fail("s3.test_not_queued", S3Messages.For("s3.test_not_queued"), null, now);
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        return ToDto(test);
    }

    public async Task<Result<S3ConnectionTestDto>> GetAsync(Guid testId, CancellationToken ct) =>
        await db.S3ConnectionTests.AsNoTracking().SingleOrDefaultAsync(t => t.Id == testId, ct) is { } test
            ? ToDto(test)
            : AppError.NotFound("s3_connection_test.not_found", $"Amazon S3 connection test {testId} was not found (tests are kept for 24 hours).");

    internal static S3ConnectionTestDto ToDto(S3ConnectionTest t) =>
        new(t.Id, t.ConnectionKey, t.Status.ToString(), t.Code, t.Message,
            t.BucketResults is null ? [] : JsonSerializer.Deserialize<List<S3BucketResultDto>>(t.BucketResults) ?? [], t.RequestedAt, t.CompletedAt);
}

/// <summary>
/// Worker side of Test connection: asks each allowed bucket for a listing of one entry. No file is read. Works
/// whether or not workflows may read, so an administrator can test first. A bucket that can't be read is a failed test, not an error of the job.
/// </summary>
public sealed class S3ConnectionTestRunner(IVersoDbContext db, ISecretProtector secrets, IS3Client client, TimeProvider clock)
{
    public async Task RunAsync(Guid testId, CancellationToken ct)
    {
        if (await db.S3ConnectionTests.SingleOrDefaultAsync(t => t.Id == testId, ct) is not { IsFinished: false } test)
        {
            return; // gone (cleaned up) or already run
        }

        test.Start();
        await db.SaveChangesAsync(ct);

        try
        {
            var connection = await db.S3Connections.AsNoTracking().SingleOrDefaultAsync(c => c.Id == test.ConnectionId, ct);
            var settings = S3ConnectionChecks.Settings(connection, secrets, bucket: null);
            var results = new List<S3BucketResultDto>();
            foreach (var bucket in connection!.BucketList)
            {
                try
                {
                    await client.ProbeBucketAsync(settings, bucket, ct);
                    results.Add(new(bucket, true, null, null));
                }
                catch (S3Exception ex) when (ex.RetryAfter is null && ex.Code is not ("s3.login_failed" or "s3.clock_wrong")) // those are the same for every bucket
                {
                    results.Add(new(bucket, false, ex.Code, S3Messages.For(ex.Code)));
                }
            }

            var json = JsonSerializer.Serialize(results);
            if (results.All(r => r.Ok))
            {
                test.Succeed(json, clock.GetUtcNow());
            }
            else
            {
                test.Fail("s3.buckets_failed", S3Messages.For("s3.buckets_failed"), json, clock.GetUtcNow());
            }
        }
        catch (S3Exception ex)
        {
            test.Fail(ex.Code, S3Messages.For(ex.Code), null, clock.GetUtcNow());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            test.Fail("s3.test_failed", S3Messages.For("s3.test_failed"), null, clock.GetUtcNow());
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>Deletes tests older than 24 hours.</summary>
    public Task<int> CleanupAsync(CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow() - S3ConnectionTests.RetentionPeriod;
        return db.S3ConnectionTests.Where(t => t.RequestedAt < cutoff).ExecuteDeleteAsync(ct);
    }
}

/// <summary>The checks before any request (ADR 0099, point 1), in order; the secret access key is decrypted last, and only when everything else passed.</summary>
internal static class S3ConnectionChecks
{
    /// <param name="bucket">The bucket a workflow wants to read, which also needs the reading switch; null for Test connection.</param>
    public static S3Settings Settings(S3Connection? connection, ISecretProtector secrets, string? bucket)
    {
        if (connection is null || !connection.IsActive)
        {
            throw new S3Exception("s3.connection_unavailable");
        }

        if (bucket is not null && !connection.AllowReading)
        {
            throw new S3Exception("s3.reading_not_allowed");
        }

        if (bucket is not null && !connection.BucketList.Contains(bucket, StringComparer.Ordinal))
        {
            throw new S3Exception("s3.bucket_not_allowed");
        }

        var secret = connection.SecretProtected is null ? null : secrets.Unprotect(connection.SecretProtected, S3ConnectionContexts.SecretAccessKey(connection.Key));
        return string.IsNullOrEmpty(secret)
            ? throw new S3Exception("s3.secret_unreadable")
            : new S3Settings(connection.AccessKeyId, secret, connection.Region, TimeSpan.FromSeconds(Math.Clamp(connection.TimeoutSeconds, 1, 120)));
    }
}
