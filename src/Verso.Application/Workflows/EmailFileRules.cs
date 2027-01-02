using System.Text.Json;

namespace Verso.Application.Workflows;

/// <summary>Design-time checks of a Send email step that sends an HTML email with a document attached (ADR 0077).</summary>
internal static class EmailFileRules
{
    public static bool SendsBoth(WorkflowNode node) => node.Type == NodeCatalog.SendEmail && Text(node.Config, "attach") == NodeCatalog.AttachHtmlAndDocument;

    /// <summary>Whether the step sends a document at all, alone or with an HTML email.</summary>
    public static bool SendsDocument(WorkflowNode node) => node.Type == NodeCatalog.SendEmail && Text(node.Config, "attach") is "document" or NodeCatalog.AttachHtmlAndDocument;

    /// <summary>Whether the step takes the subject of the HTML email it sends (ADR 0079).</summary>
    public static bool SubjectFromEmail(JsonElement config) => Text(config, "subjectFrom") == NodeCatalog.SubjectFromHtmlEmail;

    /// <summary>Whether a step's settings, or the email template it renders, use the field path <paramref name="needle"/>.</summary>
    /// <param name="layoutOf">The layout of the template version a Generate HTML email step uses, when known.</param>
    public static bool StepHolds(WorkflowNode node, string needle, Func<WorkflowNode, string?> layoutOf) =>
        node.Type == NodeCatalog.GenerateEmail && Executions.GenerateEmailStep.FromTemplate(node.Config)
            ? Text(node.Config, "fileName").Contains(needle, StringComparison.Ordinal) || layoutOf(node)?.Contains(needle, StringComparison.Ordinal) == true
            : node.Config.GetRawText().Contains(needle, StringComparison.Ordinal);

    /// <summary>Whether an HTML email sent together with a document (ADR 0077) uses the field path <paramref name="needle"/>.</summary>
    public static bool MessageHolds(ParsedDefinition definition, WorkflowNode send, string needle, Func<WorkflowNode, string?> layoutOf) =>
        SendsBoth(send) && MakersBefore(definition, send).Any(n => n.Type == NodeCatalog.GenerateEmail && StepHolds(n, needle, layoutOf));

    /// <summary>
    /// The first Send email step that would send a generated PDF password in its HTML message next to the document (ADR 0056), with the template versions a run
    /// was just pinned to: one published after the workflow may have added the field.
    /// </summary>
    public static WorkflowNode? SendsPasswordWithDocument(ParsedDefinition definition, Func<WorkflowNode, string?> layoutOf)
    {
        var needles = definition.Nodes
            .Where(n => n.Type == NodeCatalog.ProtectPdf && Executions.ProtectPdfStep.Mode(n.Config) == Executions.ProtectPdfStep.Generated)
            .Select(n => Executions.ProtectPdfStep.ResultName(n.Config) + ".password").ToList();
        return definition.Nodes.FirstOrDefault(n => needles.Any(needle => MessageHolds(definition, n, needle, layoutOf)));
    }

    public static IEnumerable<WorkflowIssueDto> Validate(ParsedDefinition definition)
    {
        foreach (var send in definition.Nodes.Where(n => n.Type == NodeCatalog.SendEmail))
        {
            // What the step sends as its message: any earlier HTML email with 'both', the nearest document otherwise.
            var html = SendsBoth(send)
                ? MakersBefore(definition, send).Any(n => n.Type == NodeCatalog.GenerateEmail)
                : SendsDocument(send) && MakersBefore(definition, send, nearest: true).Any(n => n.Type == NodeCatalog.GenerateEmail);
            if (!html && !SendsBoth(send) && SubjectFromEmail(send.Config)) // 'both' without an HTML email is reported below
            {
                yield return new(GraphValidator.Error, "email.no_html",
                    "This email takes its subject from the HTML email, but it doesn't send one. Put a Generate HTML email step before it and attach the generated document, or type the subject here.", NodeId: send.Id, Field: "subjectFrom");
            }

            if (html && string.IsNullOrWhiteSpace(Text(send.Config, "body")))
            {
                yield return new(GraphValidator.Warning, "email.no_plain_text",
                    "The message has no plain-text version. Type a short one in 'Message' for mail programs that don't show HTML.", NodeId: send.Id, Field: "body");
            }
        }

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

    /// <summary>
    /// A step after which the path has another current document. Not a step that fetches a file (ADR 0097, ADR 0098): only a PDF it finds becomes the document, so the
    /// earlier one may still be there.
    /// </summary>
    internal static bool MakesDocument(WorkflowNode node) => node.Type == NodeCatalog.GenerateEmail || (MakesOtherDocument(node) && !FetchesPdf(node));

    /// <summary>A step that fetches a file and may find a PDF, which becomes the run's document.</summary>
    internal static bool FetchesPdf(WorkflowNode node) => node.Type switch
    {
        NodeCatalog.GetSharePointFile => SharePoint.SharePointFileSettings.Parse(node.Config).MayBePdf,
        NodeCatalog.GetAzureBlobFile => AzureBlob.AzureBlobFileSettings.Parse(node.Config).MayBePdf,
        NodeCatalog.GetS3File => S3.S3FileSettings.Parse(node.Config).MayBePdf,
        _ => false,
    };

    /// <summary>A step that makes a document other than an HTML email: a Generate, Combine or Protect step, a real pack, a real signature (the signed PDF), or a fetched PDF.</summary>
    private static bool MakesOtherDocument(WorkflowNode node) =>
        FetchesPdf(node)
        || (NodeCatalog.ProducesDocument(node.Type) && node.Type != NodeCatalog.GenerateEmail)
        || (node.Type == NodeCatalog.AssemblePack && Executions.AssemblePackStep.Mode(node.Config) == Executions.AssemblePackStep.ModeReal)
        || (node.Type == NodeCatalog.RequestSignature && Executions.RequestSignatureStep.IsReal(node.Config));

    private static string Text(JsonElement config, string name) =>
        config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
}
