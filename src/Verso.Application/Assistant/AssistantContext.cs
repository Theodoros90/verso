using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

using Verso.Domain.Executions;
using Verso.Domain.Templates;

namespace Verso.Application.Assistant;

/// <summary>What the "What I can see" panel counts for the person asking.</summary>
public sealed record AssistantSeenDto(int Templates, int Workflows, int Runs24h, int Problems24h, int Archived30d, bool RunData);

/// <summary>The context built for one question: the JSON sent to the model, and the counts shown to the person.</summary>
public sealed record AssistantContextResult(string Json, AssistantSeenDto Seen);

/// <summary>
/// Builds the workspace context of a question for the person asking (ADR 0045, point 4): run failures and counts, template and workflow structure and
/// archive metadata for every role, and masked run data only for those who may read payloads. Built in the API, which knows the person's roles.
/// </summary>
public sealed class AssistantContextBuilder(IVersoDbContext db, ICurrentUser user, TimeProvider clock, AssistantOptions options)
{
    public const int MaxProblems = 15;
    public const int MaxTemplates = 40;
    public const int MaxWorkflows = 40;
    public const int MaxFieldsPerTemplate = 60;
    public const int MaxSettingsChars = 600;
    public const int MaxRunDataChars = 2000;
    public const int DefaultMaxContextChars = 40_000;

    public async Task<AssistantContextResult> BuildAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var since = now.AddHours(-24);
        var runData = user.CanReadPayloads();

        // ----- Runs of the last 24 hours -----
        var counts = await db.Executions.AsNoTracking()
            .Where(e => e.SubmittedAt >= since && !e.IsTest) // test runs (ADR 0047) are not the workspace's runs
            .GroupBy(e => new { e.WorkflowKey, e.Status })
            .Select(g => new { g.Key.WorkflowKey, g.Key.Status, Count = g.Count() })
            .ToListAsync(ct);

        var problems = await db.Executions.AsNoTracking()
            .Where(e => e.SubmittedAt >= since && !e.IsTest && (e.Status == ExecutionStatus.Failed || e.Status == ExecutionStatus.Rejected))
            .OrderByDescending(e => e.SubmittedAt)
            .Take(MaxProblems)
            .Select(e => new
            {
                e.Id, e.WorkflowKey, e.WorkflowVersionNumber, e.Status, e.Attempt, e.SubmittedAt, e.FailureCode, e.FailureMessage,
                InputPayload = runData ? e.InputPayload : null,
            })
            .ToListAsync(ct);
        var problemIds = problems.Select(p => p.Id).ToList();
        var failedSteps = (await db.ExecutionSteps.AsNoTracking()
                .Where(s => problemIds.Contains(s.ExecutionId) && s.Status == StepStatus.Failed)
                .Select(s => new { s.ExecutionId, s.Sequence, s.NodeType, s.Title, s.Error })
                .ToListAsync(ct))
            .GroupBy(s => s.ExecutionId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.Sequence).First());

        var workflowNames = await db.Workflows.AsNoTracking().ToDictionaryAsync(w => w.Key, w => w.Name, StringComparer.OrdinalIgnoreCase, ct);

        var problemList = new JsonArray();
        foreach (var p in problems)
        {
            var item = new JsonObject
            {
                ["id"] = p.Id.ToString(),
                ["workflow"] = p.WorkflowKey,
                ["workflowName"] = workflowNames.GetValueOrDefault(p.WorkflowKey),
                ["version"] = p.WorkflowVersionNumber,
                ["status"] = p.Status.ToString(),
                ["attempt"] = p.Attempt,
                ["submittedAt"] = p.SubmittedAt.ToString("O"),
                ["failureCode"] = p.FailureCode,
                ["failureMessage"] = p.FailureMessage,
            };
            if (failedSteps.TryGetValue(p.Id, out var step))
            {
                item["failedStep"] = new JsonObject { ["type"] = step.NodeType, ["title"] = step.Title, ["error"] = Cut(step.Error, 1000) };
            }

            if (runData && p.InputPayload is { Length: > 0 } payload)
            {
                item["data"] = MaskedData(payload);
            }

            problemList.Add(item);
        }

        // ----- Templates and workflows, most recently changed first -----
        var templateVersions = await db.TemplateVersions.AsNoTracking().Select(v => new { v.Id, v.TemplateId, v.UpdatedAt }).ToListAsync(ct);
        var latestTemplateVersionIds = templateVersions.GroupBy(v => v.TemplateId)
            .Select(g => g.OrderByDescending(v => v.UpdatedAt).First())
            .OrderByDescending(v => v.UpdatedAt)
            .Take(MaxTemplates)
            .Select(v => v.Id)
            .ToList();
        var latestTemplates = await db.TemplateVersions.AsNoTracking().Where(v => latestTemplateVersionIds.Contains(v.Id)).ToListAsync(ct);
        var templates = await db.Templates.AsNoTracking().ToDictionaryAsync(t => t.Id, ct);
        var categories = await db.DocumentCategories.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.Name, ct);

        var templateList = new JsonArray();
        foreach (var v in latestTemplates.OrderByDescending(v => v.UpdatedAt))
        {
            if (!templates.TryGetValue(v.TemplateId, out var t))
            {
                continue;
            }

            templateList.Add(new JsonObject
            {
                ["id"] = t.Id.ToString(),
                ["key"] = t.Key,
                ["name"] = t.Name,
                ["documentType"] = t.DocumentType.ToString(),
                ["kind"] = Templates.TemplateKinds.Name(t.Kind),
                ["category"] = t.CategoryId is { } c ? categories.GetValueOrDefault(c) : null,
                ["latestVersion"] = v.VersionNumber,
                ["latestStatus"] = v.Status.ToString(),
                ["fields"] = new JsonArray([.. SchemaPaths(v.Content.DataSchema).Take(MaxFieldsPerTemplate).Select(f => (JsonNode)f)]),
            });
        }

        var workflowVersions = await db.WorkflowVersions.AsNoTracking().Select(v => new { v.Id, v.WorkflowId, v.UpdatedAt }).ToListAsync(ct);
        var latestWorkflowVersionIds = workflowVersions.GroupBy(v => v.WorkflowId)
            .Select(g => g.OrderByDescending(v => v.UpdatedAt).First())
            .OrderByDescending(v => v.UpdatedAt)
            .Take(MaxWorkflows)
            .Select(v => v.Id)
            .ToList();
        var latestWorkflows = await db.WorkflowVersions.AsNoTracking().Where(v => latestWorkflowVersionIds.Contains(v.Id)).ToListAsync(ct);
        var workflows = await db.Workflows.AsNoTracking().ToDictionaryAsync(w => w.Id, ct);

        var workflowList = new JsonArray();
        foreach (var v in latestWorkflows.OrderByDescending(v => v.UpdatedAt))
        {
            if (!workflows.TryGetValue(v.WorkflowId, out var w))
            {
                continue;
            }

            workflowList.Add(new JsonObject
            {
                ["id"] = w.Id.ToString(),
                ["key"] = w.Key,
                ["name"] = w.Name,
                ["active"] = w.IsActive,
                ["latestVersion"] = v.VersionNumber,
                ["latestStatus"] = v.Status.ToString(),
                ["steps"] = Steps(v.Definition),
            });
        }

        // ----- Archive metadata of the last 30 days (never values, never content) -----
        var archiveSince = now.AddDays(-30);
        var archived = await db.ArchiveRecords.AsNoTracking()
            .Where(a => a.ArchivedAt >= archiveSince)
            .GroupBy(a => a.CategoryId)
            .Select(g => new { CategoryId = g.Key, Count = g.Count() })
            .ToListAsync(ct);
        var metadata = await db.ArchiveRecords.AsNoTracking()
            .Where(a => a.ArchivedAt >= archiveSince)
            .OrderByDescending(a => a.ArchivedAt)
            .Take(200)
            .Select(a => a.Metadata)
            .ToListAsync(ct);

        var context = new JsonObject
        {
            ["now"] = now.ToString("O"),
            ["runDataIncluded"] = runData,
            ["runsLast24Hours"] = new JsonArray([.. counts.OrderByDescending(c => c.Count).ThenBy(c => c.WorkflowKey, StringComparer.Ordinal).ThenBy(c => c.Status)
                .Select(c => (JsonNode)new JsonObject { ["workflow"] = c.WorkflowKey, ["status"] = c.Status.ToString(), ["count"] = c.Count })]),
            ["failedOrRejectedRuns"] = problemList,
            ["templates"] = templateList,
            ["workflows"] = workflowList,
            ["archiveLast30Days"] = new JsonObject
            {
                ["perCategory"] = new JsonArray([.. archived.OrderByDescending(a => a.Count)
                    .Select(a => (JsonNode)new JsonObject { ["category"] = a.CategoryId is { } c ? categories.GetValueOrDefault(c, "(unknown)") : "(uncategorised)", ["count"] = a.Count })]),
                ["metadataNames"] = new JsonArray([.. MetadataNames(metadata).Select(n => (JsonNode)n)]),
            },
        };

        var json = Fit(context, options.ContextLimit);
        var seen = new AssistantSeenDto(
            templates.Count, workflows.Count, counts.Sum(c => c.Count),
            counts.Where(c => c.Status is ExecutionStatus.Failed or ExecutionStatus.Rejected).Sum(c => c.Count),
            archived.Sum(a => a.Count), runData);
        return new AssistantContextResult(json, seen);
    }

    /// <summary>The counts alone, for the page's side panel (no context built).</summary>
    public async Task<AssistantSeenDto> SeenAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var since = now.AddHours(-24);
        var archiveSince = now.AddDays(-30);
        var runs = await db.Executions.AsNoTracking().CountAsync(e => e.SubmittedAt >= since && !e.IsTest, ct);
        var problems = await db.Executions.AsNoTracking()
            .CountAsync(e => e.SubmittedAt >= since && !e.IsTest && (e.Status == ExecutionStatus.Failed || e.Status == ExecutionStatus.Rejected), ct);
        return new AssistantSeenDto(
            await db.Templates.AsNoTracking().CountAsync(ct),
            await db.Workflows.AsNoTracking().CountAsync(ct),
            runs,
            problems,
            await db.ArchiveRecords.AsNoTracking().CountAsync(a => a.ArchivedAt >= archiveSince, ct),
            user.CanReadPayloads());
    }

    /// <summary>The masked run data as JSON text, cut at <see cref="MaxRunDataChars"/>.</summary>
    internal static string MaskedData(string payload)
    {
        string text;
        try
        {
            text = PersonalDataMasker.MaskNode(JsonNode.Parse(payload))?.ToJsonString(AssistantJson.Options) ?? "null";
        }
        catch (JsonException)
        {
            text = PersonalDataMasker.MaskText(payload);
        }

        return Cut(text, MaxRunDataChars)!;
    }

    /// <summary>The dotted field paths of a template's JSON data schema; array items are marked <c>[]</c>.</summary>
    internal static IEnumerable<string> SchemaPaths(string dataSchema)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(dataSchema);
        }
        catch (JsonException)
        {
            yield break;
        }

        var stack = new Stack<(JsonNode? Node, string Prefix, int Depth)>();
        stack.Push((root, "", 0));
        var results = new List<string>();
        while (stack.Count > 0 && results.Count < MaxFieldsPerTemplate)
        {
            var (node, prefix, depth) = stack.Pop();
            if (node is not JsonObject schema || depth > 8)
            {
                continue;
            }

            if (schema["items"] is JsonObject items)
            {
                stack.Push((items, prefix + "[]", depth + 1));
                continue;
            }

            if (schema["properties"] is not JsonObject properties)
            {
                if (prefix.Length > 0)
                {
                    results.Add(prefix);
                }

                continue;
            }

            foreach (var (name, child) in properties.Reverse())
            {
                stack.Push((child, prefix.Length == 0 ? name : $"{prefix}.{name}", depth + 1));
            }
        }

        foreach (var r in results)
        {
            yield return r;
        }
    }

    private static JsonArray Steps(string definition)
    {
        var steps = new JsonArray();
        try
        {
            if (JsonNode.Parse(definition)?["nodes"] is not JsonArray nodes)
            {
                return steps;
            }

            foreach (var node in nodes.OfType<JsonObject>())
            {
                steps.Add(new JsonObject
                {
                    ["id"] = node["id"]?.DeepClone(),
                    ["type"] = node["type"]?.DeepClone(),
                    ["title"] = node["title"]?.DeepClone(),
                    ["settings"] = Cut(node["config"]?.ToJsonString(AssistantJson.Options), MaxSettingsChars),
                });
            }
        }
        catch (JsonException)
        {
            // an unreadable definition adds no steps
        }

        return steps;
    }

    private static IEnumerable<string> MetadataNames(IEnumerable<string> metadata)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var m in metadata)
        {
            try
            {
                if (JsonNode.Parse(m) is JsonObject obj)
                {
                    foreach (var (k, _) in obj)
                    {
                        names.Add(k);
                    }
                }
            }
            catch (JsonException)
            {
                // skip unreadable metadata
            }
        }

        return names.Take(100);
    }

    /// <summary>
    /// Serialises the context within <paramref name="max"/> characters (<c>Assistant:MaxContextChars</c>, set to what the model's window holds): first the
    /// step settings of the least recently changed workflows are left out, then, while still too long, the last entry of the longest list is dropped.
    /// The run counts per workflow are one of those lists (largest count first), so a workspace with very many workflows can't push the failed runs out.
    /// </summary>
    internal static string Fit(JsonObject context, int max)
    {
        var json = context.ToJsonString(AssistantJson.Options);
        var workflows = (JsonArray)context["workflows"]!;
        for (var i = workflows.Count - 1; i >= 0 && json.Length > max; i--)
        {
            foreach (var step in (workflows[i]?["steps"] as JsonArray ?? []).OfType<JsonObject>())
            {
                step.Remove("settings");
            }

            json = context.ToJsonString(AssistantJson.Options);
        }

        var lists = new[] { workflows, (JsonArray)context["templates"]!, (JsonArray)context["failedOrRejectedRuns"]!, context["runsLast24Hours"] as JsonArray ?? [] };
        while (json.Length > max && lists.Any(l => l.Count > 0))
        {
            var longest = lists.Where(l => l.Count > 0).MaxBy(l => l.ToJsonString(AssistantJson.Options).Length)!;
            longest.RemoveAt(longest.Count - 1);
            json = context.ToJsonString(AssistantJson.Options);
        }

        return json;
    }

    private static string? Cut(string? text, int max) => text is null || text.Length <= max ? text : text[..max] + "…";
}
