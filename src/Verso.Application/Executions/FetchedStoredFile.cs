using System.Text.Json;
using Verso.Application.Documents;
using Verso.Domain.Executions;

namespace Verso.Application.Executions;

/// <summary>
/// The file a Get SharePoint file, Get Azure Blob file or Get S3 file step stored (ADR 0097, ADR 0098, ADR 0099), as its step result keeps it: enough to find the copy again for a resumed run, an AI step or a
/// Human review. Never a storage key or the path that was asked for.
/// </summary>
internal sealed record FetchedStoredFile(string NodeId, int Iteration, string FileName, string Extension, string ContentType, long Size, string Sha256, string ModifiedAt)
{
    /// <summary>Where a waiting review names the step whose file it shows, whichever storage it came from (the name is older than ADR 0098, and saved reviews use it).</summary>
    public const string ReviewKey = "sharePointFile";

    public string Key(Guid executionId) => DocumentKeys.Staging(executionId, NodeId, Iteration, Extension);

    public object Result(string connection) =>
        new { fileName = FileName, extension = Extension, contentType = ContentType, size = Size, sha256 = Sha256, modifiedAt = ModifiedAt, connection };

    /// <summary>The file from the step's result; null when the step kept none.</summary>
    public static FetchedStoredFile? Read(ExecutionStep step)
    {
        if (step.Result is null)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(step.Result);
            var r = document.RootElement;
            string Text(string name) => r.GetProperty(name).GetString() ?? throw new JsonException();
            return new(step.NodeId, step.Iteration, Text("fileName"), Text("extension"), Text("contentType"), r.GetProperty("size").GetInt64(), Text("sha256"), Text("modifiedAt"));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}
