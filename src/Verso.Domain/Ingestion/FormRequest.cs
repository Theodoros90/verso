namespace Verso.Domain.Ingestion;

/// <summary>Open (the link works) → Used (the customer sent the form) or Expired (past its time).</summary>
public enum FormRequestStatus
{
    Open,
    Used,
    Expired,
}

/// <summary>
/// A personal one-use link to a customer form (ADR 0071), made by a Create form link step. Only the SHA-256 of the link's token is kept; the token is
/// derived from the id and a key, so the Worker can make the same link again. The carried values go into the form's run and are emptied once the link
/// is used or expired; the row stays as the trace.
/// </summary>
public sealed class FormRequest
{
    public const int MaxNodeIdLength = 64;
    public const int MaxWorkflowKeyLength = 100;
    public const int MaxCarriedLength = 4096;

    private FormRequest() { } // EF Core

    public Guid Id { get; private set; }

    /// <summary>The workflow whose customer form the link opens.</summary>
    public Guid WorkflowId { get; private set; }

    public string WorkflowKey { get; private set; } = "";

    /// <summary>SHA-256 of the token, lowercase hex.</summary>
    public string TokenHash { get; private set; } = "";

    /// <summary>The values carried into the form's run, a JSON object; empty ("{}") once used or expired.</summary>
    public string Carried { get; private set; } = "{}";

    public Guid SourceExecutionId { get; private set; }
    public string SourceNodeId { get; private set; } = "";
    public int SourceIteration { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public FormRequestStatus Status { get; private set; }
    public DateTimeOffset? UsedAt { get; private set; }

    /// <summary>The run the customer's answers started.</summary>
    public Guid? ExecutionId { get; private set; }

    /// <summary>Concurrency token: two answers sent at once, only one uses the link.</summary>
    public byte[] RowVersion { get; private set; } = [];

    public static FormRequest Create(Guid id, Guid workflowId, string workflowKey, string tokenHash, string carried,
        Guid sourceExecutionId, string sourceNodeId, int sourceIteration, DateTimeOffset now, DateTimeOffset expiresAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceNodeId);
        ArgumentNullException.ThrowIfNull(carried);
        if (carried.Length > MaxCarriedLength)
        {
            throw new ArgumentException($"Carried values are longer than {MaxCarriedLength} characters.", nameof(carried));
        }

        return new FormRequest
        {
            Id = id,
            WorkflowId = workflowId,
            WorkflowKey = workflowKey,
            TokenHash = tokenHash,
            Carried = carried,
            SourceExecutionId = sourceExecutionId,
            SourceNodeId = sourceNodeId,
            SourceIteration = sourceIteration,
            CreatedAt = now,
            ExpiresAt = expiresAt,
            Status = FormRequestStatus.Open,
        };
    }

    public bool IsUsable(DateTimeOffset now) => Status == FormRequestStatus.Open && now < ExpiresAt;

    /// <summary>The customer sent the form; the run it started is recorded with <see cref="AttachExecution"/>.</summary>
    public void Use(DateTimeOffset now)
    {
        if (!IsUsable(now))
        {
            throw new DomainRuleException("form_request.state", $"Form link {Id} is {Status} and can't be used.");
        }

        Status = FormRequestStatus.Used;
        UsedAt = now;
        Carried = "{}";
    }

    public void AttachExecution(Guid executionId) => ExecutionId = executionId;

    /// <summary>Past its time and never used: the carried values are emptied, the row stays.</summary>
    public void Expire()
    {
        if (Status == FormRequestStatus.Open)
        {
            Status = FormRequestStatus.Expired;
            Carried = "{}";
        }
    }
}
