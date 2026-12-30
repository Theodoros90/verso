using System.Text.Json;
using Verso.Application.Executions;
using Verso.Application.Ingestion;
using Verso.Application.Mailboxes;
using Verso.Application.Sftp;
using Verso.Application.Uploads;

namespace Verso.Application.Workflows;

/// <summary>
/// The rules between two input steps of one kind (ADR 0095): files one step moves must not land where the other reads (error
/// <c>input.destination_read</c>), two steps that read the same files share them (warning <c>input.same_source</c>: each file or email starts one run, from
/// whichever step comes first), and a workflow has one form for customers (error <c>form.several_customer_forms</c>: a personal link opens that one).
/// </summary>
internal static class InputPairRules
{
    public static IEnumerable<WorkflowIssueDto> Check(IReadOnlyList<WorkflowNode> inputs)
    {
        foreach (var group in inputs.GroupBy(n => n.Type, StringComparer.Ordinal))
        {
            var steps = group.ToList();
            for (var i = 0; i < steps.Count; i++)
            {
                for (var j = 0; j < steps.Count; j++)
                {
                    if (i == j)
                    {
                        continue;
                    }

                    if (MovesInto(steps[i], steps[j]) is { } field)
                    {
                        yield return new(GraphValidator.Error, "input.destination_read",
                            $"'{steps[j].Title}' reads this folder, so it would pick up the files moved here. Choose another folder.", NodeId: steps[i].Id, Field: field);
                    }

                    if (i > j && ReadsTheSame(steps[j], steps[i]))
                    {
                        yield return new(GraphValidator.Warning, "input.same_source",
                            $"'{steps[j].Title}' reads the same place with the same filter. Each file or email starts one run, from whichever of the two steps finds it first.", NodeId: steps[i].Id);
                    }
                }
            }
        }

        foreach (var extra in inputs
                     .Where(n => n.Type == NodeCatalog.FormSubmission && FormSubmissionStep.Access(n.Config) == FormSubmissionStep.AccessPortal && FormSubmissionStep.Fields(n.Config).Count > 0)
                     .Skip(1))
        {
            yield return new(GraphValidator.Error, "form.several_customer_forms",
                "This workflow already has a form for customers, and a personal link opens one form. Put this form in its own workflow.", NodeId: extra.Id, Field: "access");
        }
    }

    /// <summary>The setting of <paramref name="from"/> whose folder <paramref name="reader"/> reads, or null.</summary>
    private static string? MovesInto(WorkflowNode from, WorkflowNode reader)
    {
        if (from.Type == NodeCatalog.FolderInput)
        {
            if (FolderInputSettings.Parse(from.Config) is not { } a || FolderInputSettings.Parse(reader.Config) is not { } b)
            {
                return null;
            }

            foreach (var (role, destination) in new[] { ("processed", a.Processed), ("failed", a.Failed) })
            {
                if (Reads(reader, b, destination, Text(from, role + "Path")))
                {
                    return Text(from, role + "Path").Length > 0 ? role + "Path" : role + "Subfolder";
                }
            }

            return null;
        }

        if (Remote(from) is { } r && Remote(reader) is { } other && SameConnection(r, other))
        {
            return r.ProcessedFolder.Length > 0 && r.ProcessedFolder == other.Folder ? "processedFolder"
                : r.FailedFolder.Length > 0 && r.FailedFolder == other.Folder ? "failedFolder"
                : null;
        }

        return null;
    }

    private static bool ReadsTheSame(WorkflowNode first, WorkflowNode second)
    {
        if (first.Type == NodeCatalog.FolderInput)
        {
            return FolderInputSettings.Parse(first.Config) is { } a && FolderInputSettings.Parse(second.Config) is { } b && SamePattern(a.Pattern, b.Pattern)
                && (Reads(first, a, b.Source, Text(second, "sourcePath")) || Reads(second, b, a.Source, Text(first, "sourcePath")));
        }

        if (first.Type == NodeCatalog.EmailInbox)
        {
            return EmailInboxSettings.Parse(first.Config, UploadRules.DefaultCeilingBytes) is { } a && EmailInboxSettings.Parse(second.Config, UploadRules.DefaultCeilingBytes) is { } b
                && Same(a.Connection, b.Connection) && Same(a.Folder, b.Folder) && Same(a.SubjectContains, b.SubjectContains)
                && a.Senders.ToHashSet(StringComparer.Ordinal).SetEquals(b.Senders);
        }

        return Remote(first) is { } x && Remote(second) is { } y && SameConnection(x, y) && x.Folder == y.Folder && SamePattern(x.Pattern, y.Pattern);
    }

    /// <summary>Whether a Folder input finds files in <paramref name="folder"/>: two typed paths are compared as paths, two approved locations by key.</summary>
    private static bool Reads(WorkflowNode reader, FolderInputSettings settings, FolderRef folder, string typedPath)
    {
        var source = Text(reader, "sourcePath");
        return source.Length > 0 && typedPath.Length > 0
            ? FolderPaths.PathWouldRescan(source, typedPath, settings.IncludeSubfolders)
            : FolderPaths.WouldRescan(settings.Source, folder, settings.IncludeSubfolders);
    }

    private static SftpInputSettings? Remote(WorkflowNode node) =>
        node.Type is NodeCatalog.SftpFolder or NodeCatalog.FtpsFolder ? SftpInputSettings.Parse(node.Config) : null;

    private static bool SameConnection(SftpInputSettings a, SftpInputSettings b) => Same(a.Connection, b.Connection);

    /// <summary>The same pattern, or one of them takes every file.</summary>
    private static bool SamePattern(string a, string b) => Same(a, b) || a is "" or "*" or "*.*" || b is "" or "*" or "*.*";

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string Text(WorkflowNode node, string name) =>
        node.Config.ValueKind == JsonValueKind.Object && node.Config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
}
