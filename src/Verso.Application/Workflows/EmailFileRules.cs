using System.Text.Json;

namespace Verso.Application.Workflows;

/// <summary>Design-time checks of a Send email step that sends an HTML email with a document attached (ADR 0077).</summary>
internal static class EmailFileRules
{
    public static bool SendsBoth(WorkflowNode node) => node.Type == NodeCatalog.SendEmail && Text(node.Config, "attach") == NodeCatalog.AttachHtmlAndDocument;

    /// <summary>Whether the step sends a document at all, alone or with an HTML email.</summary>
    public static bool SendsDocument(WorkflowNode node) => node.Type == NodeCatalog.SendEmail && Text(node.Config, "attach") is "document" or NodeCatalog.AttachHtmlAndDocument;

    public static IEnumerable<WorkflowIssueDto> Validate(ParsedDefinition definition)
    {
        var senders = definition.Nodes.Where(SendsBoth).ToList();
        if (senders.Count == 0)
        {
            yield break;
        }

        foreach (var send in senders)
        {
            var before = MakersBefore(definition, send);
            if (!before.Any(n => n.Type == NodeCatalog.GenerateEmail))
            {
                yield return new(GraphValidator.Error, "email.no_html",
                    "This email uses an HTML email as its message, but no Generate HTML email step comes before it on the path. Add one, or change 'Attach'.", NodeId: send.Id, Field: "attach");
            }

            if (!before.Any(MakesOtherDocument))
            {
                yield return new(GraphValidator.Error, "email.no_document",
                    "This email attaches a document, but no step that makes one (such as Generate PDF) comes before it on the path. Add one, or change 'Attach'.", NodeId: send.Id, Field: "attach");
            }
        }

        // Archive keeps the current document. Warn only when no Archive in the workflow keeps the attached document: archiving both on purpose is fine.
        var archives = definition.Nodes.Where(n => n.Type == NodeCatalog.Archive).ToList();
        var keeps = archives.ToDictionary(a => a.Id, a => MakersBefore(definition, a, nearest: true), StringComparer.Ordinal);
        if (keeps.Values.Any(makers => makers.Any(MakesOtherDocument)))
        {
            yield break;
        }

        foreach (var archive in archives.Where(a => keeps[a.Id].Any(n => n.Type == NodeCatalog.GenerateEmail)))
        {
            yield return new(GraphValidator.Warning, "email.archive_html",
                "This Archive comes after Generate HTML email, so it keeps the HTML message and not the document the email attaches. Put Generate HTML email before the step that makes the document, or archive the document on its own path of a Parallel branches step.", NodeId: archive.Id);
        }
    }

    /// <summary>
    /// The steps whose file can reach <paramref name="node"/>, walking back along the connections. A For each clears the run's files for each item and after
    /// the last one, so nothing made before its 'each' or 'done' output counts. With <paramref name="nearest"/> the walk stops at the first maker on each path.
    /// </summary>
    public static IReadOnlyList<WorkflowNode> MakersBefore(ParsedDefinition definition, WorkflowNode node, bool nearest = false)
    {
        var nodes = definition.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var makers = new Dictionary<string, WorkflowNode>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>([node.Id]);
        while (queue.Count > 0)
        {
            var target = queue.Dequeue();
            foreach (var edge in definition.Edges.Where(e => e.Target == target))
            {
                if (!nodes.TryGetValue(edge.Source, out var source)
                    || (source.Type == NodeCatalog.ForEach && edge.SourcePort is Executions.ForEach.Each or Executions.ForEach.Done))
                {
                    continue;
                }

                // Only the main output has the file: a step that took 'failed' made none.
                var made = (source.Type == NodeCatalog.GenerateEmail || MakesOtherDocument(source)) && NodeCatalog.Find(source.Type)?.Outputs[0].Id == edge.SourcePort;
                if (made)
                {
                    makers[source.Id] = source;
                }

                if (!(made && nearest) && seen.Add(source.Id))
                {
                    queue.Enqueue(source.Id);
                }
            }
        }

        return [.. makers.Values];
    }

    /// <summary>A step that makes a document other than an HTML email: a Generate, Combine or Protect step, a real pack, or a real signature (the signed PDF).</summary>
    private static bool MakesOtherDocument(WorkflowNode node) =>
        (NodeCatalog.ProducesDocument(node.Type) && node.Type != NodeCatalog.GenerateEmail)
        || (node.Type == NodeCatalog.AssemblePack && Executions.AssemblePackStep.Mode(node.Config) == Executions.AssemblePackStep.ModeReal)
        || (node.Type == NodeCatalog.RequestSignature && Executions.RequestSignatureStep.IsReal(node.Config));

    private static string Text(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
}
