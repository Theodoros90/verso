using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Verso.Application.Workflows;
using Verso.Domain.Workflows;

namespace Verso.Application.Ingestion;

/// <summary>
/// One input step the Worker serves: a workflow may have several of the same kind (ADR 0095), each with its own settings and poll state.
/// <paramref name="Siblings"/>: the node ids of the workflow's other steps of this kind.
/// </summary>
internal sealed record InputStep<T>(Guid WorkflowId, string WorkflowKey, string NodeId, T Settings, IReadOnlyList<string> Siblings);

internal static class InputSteps
{
    /// <summary>
    /// The input steps of type <paramref name="nodeType"/> in the latest published version of every active workflow, in definition order.
    /// <paramref name="parse"/> gives null for a step the Worker doesn't serve (simulated or switched off); such a step is no sibling either.
    /// </summary>
    public static async Task<List<InputStep<T>>> FindAsync<T>(IVersoDbContext db, string nodeType, Func<JsonElement, T?> parse, CancellationToken ct)
        where T : class
    {
        var marker = $"\"{nodeType}\"";
        var latest = await db.WorkflowVersions.AsNoTracking()
            .Where(v => v.Status == WorkflowVersionStatus.Published
                        && v.VersionNumber == db.WorkflowVersions.Where(o => o.WorkflowId == v.WorkflowId && o.Status == WorkflowVersionStatus.Published).Max(o => o.VersionNumber)
                        && v.Definition.Contains(marker))
            .Join(db.Workflows.AsNoTracking().Where(w => w.IsActive), v => v.WorkflowId, w => w.Id, (v, w) => new { v.WorkflowId, w.Key, v.Definition })
            .ToListAsync(ct);

        var result = new List<InputStep<T>>();
        foreach (var row in latest)
        {
            var steps = (WorkflowDefinitionParser.Parse(row.Definition).Definition?.Nodes ?? [])
                .Where(n => n.Type == nodeType)
                .Select(n => (n.Id, Settings: parse(n.Config)))
                .Where(s => s.Settings is not null)
                .ToList();
            result.AddRange(steps.Select(s => new InputStep<T>(row.WorkflowId, row.Key, s.Id, s.Settings!, [.. steps.Where(o => o.Id != s.Id).Select(o => o.Id)])));
        }

        return result;
    }
}

/// <summary>
/// Run keys when a workflow has several inputs of one kind (ADR 0095). A run key is unique per workflow, so two steps can come to the same one (the row
/// "5" of two tables, the same file content in two folders). The plain key stays the first choice, so a workflow with one such step, and every run
/// started before, is unchanged; only when a run of a sibling step already has it does the step use the key with its own suffix.
/// </summary>
internal static class InputRunKeys
{
    /// <summary>The key with <c>:</c> and eight hex characters of the step's id.</summary>
    public static string ForStep(string key, string nodeId) =>
        key + ":" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(nodeId)))[..8];

    /// <summary>
    /// Those of <paramref name="keys"/> whose run started at one of <paramref name="siblings"/> (a run has a step row for no input but its own, ADR 0055).
    /// A run of a step the workflow no longer has isn't a sibling's, so replacing a step never runs its old rows or files again.
    /// </summary>
    public static async Task<HashSet<string>> TakenBySiblingsAsync(
        IVersoDbContext db, Guid workflowId, IReadOnlyList<string> keys, IReadOnlyList<string> siblings, CancellationToken ct) =>
        siblings.Count == 0 || keys.Count == 0
            ? []
            : (await db.Executions.AsNoTracking()
                .Where(e => e.WorkflowId == workflowId && keys.Contains(e.IdempotencyKey) && e.Steps.Any(s => siblings.Contains(s.NodeId)))
                .Select(e => e.IdempotencyKey)
                .ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
}
