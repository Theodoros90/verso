namespace Verso.Application.Executions;

/// <summary>The Return document step (ADR 0086): marks the run's current document as the answer to the system that submitted the run. It has no settings.</summary>
public static class ReturnDocumentStep
{
    public const string Success = "success";
    public const int MaxBytes = 25 * 1024 * 1024;
}
