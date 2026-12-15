using System.Text.Json;

namespace Verso.Application.Executions;

// Request and response shapes of the executions API (docs/api.md#executions).

/// <summary>Body of a submission: <c>{ "data": { … } }</c>, synthetic data only.</summary>
public sealed record SubmitExecutionRequest(JsonElement? Data);

/// <summary>Body of a test run (ADR 0047): the definition to test (unsaved edits; without one, the saved draft or the latest published version) and the data.</summary>
public sealed record StartTestRunRequest(JsonElement? Definition, JsonElement? Data);

/// <summary>Body of an approval decision: <c>approved</c> or <c>declined</c>, an optional comment, and the loop item (0 outside a For each).</summary>
public sealed record DecideApprovalRequest(string? Decision, string? Comment, int? Iteration);

/// <summary>A Human review decision (ADR 0029): <c>approved</c> with the corrected values (fields left out keep the value shown) or <c>declined</c>.</summary>
public sealed record DecideReviewRequest(string? Decision, JsonElement? Values, string? Comment, int? Iteration);

/// <summary>Response of a submission (202 for a new run, 200 for an idempotent replay).</summary>
public sealed record SubmissionDto(Guid ExecutionId, string Status, string WorkflowKey, int WorkflowVersion, string CorrelationId);

/// <summary>A submission result: the run, and whether this request created it.</summary>
public sealed record Submission(SubmissionDto Execution, bool Created);

public sealed record ExecutionWorkflowDto(Guid Id, string Key, int Version, Guid VersionId);

public sealed record ExecutionStepDto(
    string NodeId, string Type, string Title, int Sequence, string Status, string? OutputPort, int Attempt,
    DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt, long? DurationMs, string? Error, JsonElement? Result, int Iteration);

public sealed record ArchiveDto(
    DateTimeOffset ArchivedAt, string FolderPath, string Retention, DateTimeOffset? RetentionUntil, IReadOnlyDictionary<string, string> Metadata);

public sealed record ExecutionDocumentDto(
    Guid Id, string NodeId, Guid? TemplateVersionId, string FileName, string ContentType, long SizeBytes, string Sha256,
    string Status, DateTimeOffset CreatedAt, ArchiveDto? Archive, int Iteration);

public sealed record ExecutionDto(
    Guid Id,
    string Status,
    ExecutionWorkflowDto Workflow,
    IReadOnlyDictionary<string, Guid> TemplateVersions,
    string IdempotencyKey,
    string CorrelationId,
    string InputHash,
    DateTimeOffset SubmittedAt,
    string SubmittedBy,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    int Attempt,
    string? FailureCode,
    string? FailureMessage,
    IReadOnlyList<ExecutionStepDto> Steps,
    IReadOnlyList<ExecutionDocumentDto> Documents,
    bool IsTest = false);

/// <summary>The submitted payload of an execution (restricted: Auditor/Admin).</summary>
public sealed record ExecutionInputDto(Guid ExecutionId, string InputHash, JsonElement Data);

/// <summary>Queues execution jobs. Implemented with Hangfire in Infrastructure; the Worker runs them.</summary>
public interface IExecutionJobs
{
    void Enqueue(Guid executionId);

    void Schedule(Guid executionId, TimeSpan delay);
}
