namespace Verso.Domain.Connections;

/// <summary>
/// An Amazon S3 connection created in Configuration, Connections (ADR 0099): an access key of an IAM user, the region, and the buckets workflows may
/// choose from. Deactivated, never deleted. The secret access key is never held in clear: <see cref="SecretProtected"/> is the encrypted text. Verso only
/// reads from Amazon S3. Field rules are enforced by the service.
/// </summary>
public sealed class S3Connection
{
    private S3Connection() { } // EF Core

    public Guid Id { get; private set; }
    public string Key { get; private set; } = "";
    public string Name { get; private set; } = "";
    /// <summary>The access key's id; not a secret.</summary>
    public string AccessKeyId { get; private set; } = "";
    /// <summary>The AWS region of every listed bucket; Verso builds the address from it.</summary>
    public string Region { get; private set; } = "";
    /// <summary>The names of the allowed buckets, one per line.</summary>
    public string Buckets { get; private set; } = "";
    public int TimeoutSeconds { get; private set; }
    /// <summary>Whether Amazon S3 inputs may read through this connection. Off by default; only an administrator changes it.</summary>
    public bool AllowReading { get; private set; }
    public bool IsActive { get; private set; }
    public string? SecretProtected { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public string CreatedBy { get; private set; } = "";
    public DateTimeOffset UpdatedAt { get; private set; }
    public string UpdatedBy { get; private set; } = "";

    public IReadOnlyList<string> BucketList => Buckets.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    public static S3Connection Create(string key, string name, string accessKeyId, string region, IEnumerable<string> buckets, int timeoutSeconds, string actor, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        Key = key,
        Name = name.Trim(),
        AccessKeyId = accessKeyId,
        Region = region,
        Buckets = string.Join('\n', buckets),
        TimeoutSeconds = timeoutSeconds,
        IsActive = true,
        CreatedAt = now,
        CreatedBy = actor,
        UpdatedAt = now,
        UpdatedBy = actor,
    };

    public void Update(string name, string accessKeyId, string region, IEnumerable<string> buckets, int timeoutSeconds, string actor, DateTimeOffset now)
    {
        Name = name.Trim();
        AccessKeyId = accessKeyId;
        Region = region;
        Buckets = string.Join('\n', buckets);
        TimeoutSeconds = timeoutSeconds;
        Touch(actor, now);
    }

    /// <summary>Stores the encrypted secret access key, or removes it with null.</summary>
    public void SetSecret(string? protectedSecret, string actor, DateTimeOffset now)
    {
        SecretProtected = protectedSecret;
        Touch(actor, now);
    }

    public void SetAllowReading(bool allow, string actor, DateTimeOffset now)
    {
        AllowReading = allow;
        Touch(actor, now);
    }

    public void SetActive(bool active, string actor, DateTimeOffset now)
    {
        IsActive = active;
        Touch(actor, now);
    }

    private void Touch(string actor, DateTimeOffset now)
    {
        UpdatedAt = now;
        UpdatedBy = actor;
    }
}

public enum S3ConnectionTestStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
}

/// <summary>
/// A request to test a saved Amazon S3 connection. The Worker asks each allowed bucket for a listing of one entry:
/// no file is read. Rows are deleted after 24 hours.
/// </summary>
public sealed class S3ConnectionTest
{
    public const int MaxMessageLength = 500;

    private S3ConnectionTest() { } // EF Core

    public Guid Id { get; private set; }
    public Guid ConnectionId { get; private set; }
    public string ConnectionKey { get; private set; } = "";
    public S3ConnectionTestStatus Status { get; private set; }
    public string? Code { get; private set; }
    public string? Message { get; private set; }
    /// <summary>What was found at each bucket, as JSON; null when nothing could be asked.</summary>
    public string? BucketResults { get; private set; }
    public string RequestedBy { get; private set; } = "";
    public DateTimeOffset RequestedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }

    public bool IsFinished => Status is S3ConnectionTestStatus.Succeeded or S3ConnectionTestStatus.Failed;

    public static S3ConnectionTest Create(Guid connectionId, string connectionKey, string actor, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        ConnectionId = connectionId,
        ConnectionKey = connectionKey,
        Status = S3ConnectionTestStatus.Queued,
        RequestedBy = actor,
        RequestedAt = now,
    };

    public void Start() => Status = S3ConnectionTestStatus.Running;

    public void Succeed(string bucketResults, DateTimeOffset now)
    {
        Status = S3ConnectionTestStatus.Succeeded;
        BucketResults = bucketResults;
        CompletedAt = now;
    }

    public void Fail(string code, string message, string? bucketResults, DateTimeOffset now)
    {
        Status = S3ConnectionTestStatus.Failed;
        Code = code.Length > 64 ? code[..64] : code;
        Message = message.Length > MaxMessageLength ? message[..MaxMessageLength] : message;
        BucketResults = bucketResults;
        CompletedAt = now;
    }
}
