using System.Text.Json;
using Verso.Domain.Templates;
using Verso.Rendering.Binding;

namespace Verso.Application.Workflows;

/// <summary>A problem in a workflow graph, attached to a node (and port or setting) where possible.</summary>
public sealed record WorkflowIssueDto(string Severity, string Code, string Message, string? NodeId = null, string? EdgeId = null, string? Port = null, string? Field = null);

public sealed record WorkflowValidationDto(bool Valid, IReadOnlyList<WorkflowIssueDto> Issues);

/// <summary>What the validator needs to know about a referenced template. Fields: its data model (latest published version), for the Map fields check.</summary>
/// <param name="Layouts">Published version number → layout JSON, only for email templates of a workflow with a generated PDF password (ADR 0079).</param>
public sealed record TemplateRef(
    Guid Id, string Name, IReadOnlySet<int> PublishedVersions, IReadOnlyList<string>? Fields = null, TemplateKind Kind = TemplateKind.Document,
    IReadOnlyDictionary<int, string>? Layouts = null)
{
    /// <summary>The layout of the version a step asks for as it is now (latest-published: the newest), or null when it isn't loaded.</summary>
    public string? LayoutOf(string requested) =>
        Layouts is null || Layouts.Count == 0 ? null
        : requested == NodeCatalog.LatestPublished ? Layouts[Layouts.Keys.Max()]
        : int.TryParse(requested, System.Globalization.CultureInfo.InvariantCulture, out var number) ? Layouts.GetValueOrDefault(number) : null;
}

/// <summary>What the validator needs to know about an approved folder location.</summary>
public sealed record FolderLocationRef(string Key, string Name, bool Input, bool Output, bool Enabled);

/// <summary>
/// Server-side graph validation (plan §5.4, M6): one or more inputs; known node types and ports; one edge per
/// output port; no cycles; every node reachable from an input; required ports connected; settings valid
/// against the node's schema; referenced template versions exist and are published. Errors block publishing;
/// warnings (e.g. an unconnected optional 'invalid' port) don't.
/// </summary>
public static class GraphValidator
{
    public const string Error = "error";
    public const string Warning = "warning";

    public static WorkflowValidationDto Validate(
        ParsedDefinition definition, IReadOnlyDictionary<Guid, TemplateRef> templates, IReadOnlyDictionary<string, FolderLocationRef>? locations = null,
        IReadOnlyDictionary<string, DatabaseCommandRef>? commands = null, IReadOnlyDictionary<string, bool>? excelTemplates = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(templates);
        locations ??= new Dictionary<string, FolderLocationRef>();
        var issues = new List<WorkflowIssueDto>();
        var nodes = definition.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var types = new Dictionary<string, NodeTypeDto>(StringComparer.Ordinal);

        foreach (var node in definition.Nodes)
        {
            if (NodeCatalog.Find(node.Type) is { } type)
            {
                types[node.Id] = type;
            }
            else
            {
                issues.Add(new(Error, "node.unknown_type", $"Unknown node type '{node.Type}'.", NodeId: node.Id));
            }
        }

        commands ??= new Dictionary<string, DatabaseCommandRef>();
        issues.AddRange(definition.Nodes.Where(n => n.Type == NodeCatalog.RunCommand).SelectMany(n => CommandRules(n, commands)));
        issues.AddRange(definition.Nodes.Where(n => n.Type == NodeCatalog.GenerateExcel).SelectMany(n => ExcelTemplateRules(n, excelTemplates ?? new Dictionary<string, bool>())));

        // Inputs: one or more (ADR 0055), also several of one type (ADR 0095).
        var triggers = definition.Nodes.Where(n => types.TryGetValue(n.Id, out var t) && t.Category == "input").ToList();
        if (triggers.Count == 0)
        {
            issues.Add(new(Error, "graph.no_trigger", "Add a trigger: every workflow starts with one."));
        }

        issues.AddRange(InputPairRules.Check(triggers));

        // Edges
        var outgoing = new Dictionary<string, List<WorkflowEdge>>(StringComparer.Ordinal);
        var usedOutputs = new HashSet<(string, string)>();
        var connectedInputs = new HashSet<(string, string)>();
        foreach (var edge in definition.Edges)
        {
            if (!nodes.ContainsKey(edge.Source) || !nodes.ContainsKey(edge.Target))
            {
                issues.Add(new(Error, "edge.unknown_node", "This connection points to a node that doesn't exist.", EdgeId: edge.Id));
                continue;
            }

            if (edge.Source == edge.Target)
            {
                issues.Add(new(Error, "graph.cycle", "A node can't connect to itself.", NodeId: edge.Source, EdgeId: edge.Id));
                continue;
            }

            if (types.TryGetValue(edge.Source, out var sourceType) && NodeCatalog.OutputsOf(sourceType, nodes[edge.Source].Config).All(p => p.Id != edge.SourcePort))
            {
                issues.Add(new(Error, "edge.unknown_port", $"'{nodes[edge.Source].Title}' has no output '{edge.SourcePort}'.", NodeId: edge.Source, EdgeId: edge.Id, Port: edge.SourcePort));
                continue;
            }

            if (types.TryGetValue(edge.Target, out var targetType) && targetType.Inputs.All(p => p.Id != edge.TargetPort))
            {
                issues.Add(new(Error, "edge.unknown_port", $"'{nodes[edge.Target].Title}' has no input '{edge.TargetPort}'.", NodeId: edge.Target, EdgeId: edge.Id, Port: edge.TargetPort));
                continue;
            }

            if (!usedOutputs.Add((edge.Source, edge.SourcePort)))
            {
                issues.Add(new(Error, "edge.duplicate_output", $"Output '{edge.SourcePort}' already has a connection; each output leads to one next step.", NodeId: edge.Source, EdgeId: edge.Id, Port: edge.SourcePort));
                continue;
            }

            connectedInputs.Add((edge.Target, edge.TargetPort));
            if (!outgoing.TryGetValue(edge.Source, out var list))
            {
                outgoing[edge.Source] = list = [];
            }

            list.Add(edge);
        }

        // Loops: a For each may be returned to by one step of its own loop. Those connections are not cycles; everything else that loops is.
        var loops = LoopAnalysis.Find(definition);
        var loopEdges = loops.SelectMany(l => l.BackEdgeCandidates).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var list in outgoing.Values)
        {
            list.RemoveAll(e => loopEdges.Contains(e.Id));
        }

        foreach (var loop in loops)
        {
            var forEachTitle = loop.ForEach.Title;
            foreach (var wholeRunPack in definition.Nodes.Where(n => loop.Body.Contains(n.Id) && n.Type == NodeCatalog.AssemblePack
                && Executions.AssemblePackStep.Mode(n.Config) == Executions.AssemblePackStep.ModeReal && Executions.AssemblePackStep.WholeRun(n.Config)))
            {
                issues.Add(new(Warning, "pack.run_scope_in_loop",
                    $"This pack is inside the loop of '{forEachTitle}' but gathers every document of the run, so each item would pack everything made so far. Connect it to the '{Executions.ForEach.DefaultDoneLabel}' output of the For each instead.", NodeId: wholeRunPack.Id));
            }

            foreach (var edge in loop.BackEdgeCandidates)
            {
                if (!LoopAnalysis.CanLoopBack(nodes[edge.Source]))
                {
                    issues.Add(new(Error, "loop.back_edge_source", $"'{nodes[edge.Source].Title}' can't connect back into '{forEachTitle}': only a plain step can end an item (not a For each, If / else or Switch). Connect the last plain step of the loop instead, or leave the path unconnected.", NodeId: edge.Source, EdgeId: edge.Id));
                }
                else if (edge.Id != loop.BackEdge?.Id)
                {
                    issues.Add(new(Error, "loop.multiple_back_edges", $"'{forEachTitle}' already has a step connected back into it; a loop has one.", NodeId: edge.Source, EdgeId: edge.Id));
                }
            }

            foreach (var inner in loops.Where(o => o != loop && loop.Body.Contains(o.ForEach.Id)))
            {
                issues.Add(new(Error, "loop.nested", $"'{inner.ForEach.Title}' is inside the loop of '{forEachTitle}'; a For each can't be inside another For each.", NodeId: inner.ForEach.Id));
            }
        }

        // A step must be inside one loop or outside all of them: reaching it from both would run it with and without an item.
        if (loops.Count > 0 && triggers.Count > 0)
        {
            var allEdges = definition.Edges.ToList();
            foreach (var loop in loops)
            {
                var outsideEdges = allEdges.Where(e => !loopEdges.Contains(e.Id) && !(e.Source == loop.ForEach.Id && e.SourcePort == Executions.ForEach.Each)).ToList();
                var outside = triggers.SelectMany(t => LoopAnalysis.Reach(t.Id, outsideEdges, _ => false, includeStart: true)).ToHashSet(StringComparer.Ordinal); // from any input
                foreach (var shared in loop.Body.Where(outside.Contains))
                {
                    issues.Add(new(Error, "loop.shared_step", $"'{nodes[shared].Title}' can be reached both inside and outside the loop of '{loop.ForEach.Title}'; keep the loop's steps separate from the rest of the workflow.", NodeId: shared));
                }
            }
        }

        // Parallel branches (ADR 0009): one per workflow, not together with a For each, and the two paths never rejoin.
        var forks = definition.Nodes.Where(n => n.Type == NodeCatalog.ParallelBranches).ToList();
        foreach (var extra in forks.Skip(1))
        {
            issues.Add(new(Error, "parallel.multiple", "A workflow can have one Parallel branches step.", NodeId: extra.Id));
        }

        if (forks.Count > 0 && loops.Count > 0)
        {
            foreach (var fork in forks)
            {
                issues.Add(new(Error, "parallel.with_loop", "Parallel branches can't be used in a workflow that has a For each.", NodeId: fork.Id));
            }
        }

        // Wait for branches (ADR 0009): the one place the two paths may meet. One join, and only after a Parallel branches step.
        var joins = definition.Nodes.Where(n => n.Type == NodeCatalog.WaitBranches).ToList();
        foreach (var join in joins.Skip(1))
        {
            issues.Add(new(Error, "join.multiple", "A workflow can have one Wait for branches step.", NodeId: join.Id));
        }

        if (forks.Count == 0)
        {
            foreach (var join in joins)
            {
                issues.Add(new(Error, "join.no_fork", "Wait for branches joins the two paths of a Parallel branches step; add one before it.", NodeId: join.Id));
            }
        }

        foreach (var fork in forks.Take(1))
        {
            var known = definition.Edges.Where(e => nodes.ContainsKey(e.Source) && nodes.ContainsKey(e.Target)).ToList();
            var join = joins.FirstOrDefault();
            HashSet<string> Path(string port) =>
                known.FirstOrDefault(e => e.Source == fork.Id && e.SourcePort == port) is { } start
                    ? LoopAnalysis.Reach(start.Target, known, id => id == join?.Id, includeStart: true) // a path stops at the join
                    : [];
            var a = Path(Executions.Fanout.A);
            var b = Path(Executions.Fanout.B);
            foreach (var shared in b.Where(id => a.Contains(id) && id != join?.Id))
            {
                issues.Add(new(Error, "parallel.shared_step", $"'{nodes[shared].Title}' can be reached from both branches; each branch must end on its own or meet at a Wait for branches step.", NodeId: shared));
            }

            if (join is not null)
            {
                foreach (var port in Executions.Fanout.Paths)
                {
                    var into = known.Where(e => e.Target == join.Id && e.TargetPort == port).ToList();
                    if (into.Count == 0)
                    {
                        issues.Add(new(Error, "join.input_unconnected", $"Connect the end of {(port == Executions.Fanout.A ? "Branch A" : "Branch B")} to the '{(port == Executions.Fanout.A ? "Branch A" : "Branch B")}' input.", NodeId: join.Id, Port: port));
                    }

                    var own = port == Executions.Fanout.A ? a : b;
                    foreach (var edge in into.Where(e => !own.Contains(e.Source)))
                    {
                        issues.Add(new(Error, "join.wrong_input", $"'{nodes[edge.Source].Title}' isn't on {(port == Executions.Fanout.A ? "Branch A" : "Branch B")}; connect each path to its own input.", NodeId: join.Id, EdgeId: edge.Id, Port: port));
                    }
                }

                issues.AddRange(JoinWarnings(join, [.. a.Where(id => id != join.Id).Select(id => nodes[id])], [.. b.Where(id => id != join.Id).Select(id => nodes[id])]));
            }
        }

        // Cycles (depth-first search, three colours)
        var state = new Dictionary<string, int>(StringComparer.Ordinal);
        var reportedCycle = false;
        foreach (var node in definition.Nodes)
        {
            if (!reportedCycle && Visit(node.Id))
            {
                reportedCycle = true;
            }
        }

        bool Visit(string id)
        {
            state[id] = 1;
            foreach (var edge in outgoing.GetValueOrDefault(id) ?? [])
            {
                var s = state.GetValueOrDefault(edge.Target);
                if (s == 1)
                {
                    issues.Add(new(Error, "graph.cycle", "This connection creates a loop; workflows run in one direction.", NodeId: edge.Target, EdgeId: edge.Id));
                    return true;
                }

                if (s == 0 && Visit(edge.Target))
                {
                    return true;
                }
            }

            state[id] = 2;
            return false;
        }

        // Reachability from the inputs (any of them, ADR 0055)
        if (triggers.Count > 0)
        {
            var reached = triggers.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            var queue = new Queue<string>(reached);
            while (queue.Count > 0)
            {
                foreach (var edge in outgoing.GetValueOrDefault(queue.Dequeue()) ?? [])
                {
                    if (reached.Add(edge.Target))
                    {
                        queue.Enqueue(edge.Target);
                    }
                }
            }

            foreach (var node in definition.Nodes.Where(n => !reached.Contains(n.Id)))
            {
                issues.Add(new(Error, "node.unreachable", triggers.Count == 1
                    ? "Not connected to the trigger: this step would never run."
                    : "Not connected to any of the inputs: this step would never run.", NodeId: node.Id));
            }
        }

        // Ports and settings per node
        foreach (var node in definition.Nodes)
        {
            if (!types.TryGetValue(node.Id, out var type))
            {
                continue;
            }

            var realWait = type.Type == NodeCatalog.WaitEvent && Executions.WaitEventStep.Mode(node.Config) == Executions.WaitEventStep.ModeReal;
            foreach (var port in NodeCatalog.OutputsOf(type, node.Config).Where(p => !usedOutputs.Contains((node.Id, p.Id))))
            {
                if (type.Type == NodeCatalog.WaitEvent && port.Id == Executions.WaitEventStep.Failed && !realWait)
                {
                    continue; // a simulated wait never takes Failed (ADR 0036)
                }

                if (type.Type == NodeCatalog.FormSubmission && port.Id == Executions.FormSubmissionStep.Failed && Executions.FormSubmissionStep.Fields(node.Config).Count == 0)
                {
                    continue; // a step without a form checks nothing, so it never takes Failed (ADR 0043)
                }

                if (type.Type == NodeCatalog.ReturnDocument)
                {
                    continue; // the run may end here: the document is returned whether or not a step follows (ADR 0086)
                }

                if (type.Type == NodeCatalog.ForEach && port.Id == Executions.ForEach.Done)
                {
                    continue; // nothing to run after the last item is the normal case (ADR 0061)
                }

                if (type.Type == NodeCatalog.RedactData && port.Id == Executions.RedactDataStep.NeedsReview)
                {
                    if (Executions.RedactDataStep.UsesModel(node.Config))
                    {
                        issues.Add(new(Error, "port.unconnected", $"Connect '{port.Label}' to a Human review step: the model named something Verso can't find.", NodeId: node.Id, Port: port.Id));
                    }

                    continue; // the exact rules alone never take it (ADR 0094)
                }

                issues.Add(port.Required
                    ? new(Error, "port.unconnected", $"Connect '{port.Label}' to the next step.", NodeId: node.Id, Port: port.Id)
                    : new(Warning, "port.unconnected", realWait ? UnconnectedRealWait(port) : UnconnectedOptional(type, port), NodeId: node.Id, Port: port.Id));
            }

            foreach (var e in ConfigSchemaValidator.Validate(type.ConfigSchema, node.Config))
            {
                issues.Add(new(Error, e.Code, e.Message, NodeId: node.Id, Field: e.Field));
            }

            issues.AddRange(NodeRules(node, type, templates, MappingTarget(definition, templates)));
            if (type.Type == NodeCatalog.Deduplicate && DedupBatchOutsideLoop(node, loops) is { } batchWarning)
            {
                issues.Add(batchWarning);
            }

            if (type.Type == NodeCatalog.FolderInput)
            {
                issues.AddRange(FolderRules(node, locations));
            }

            if (type.Type is NodeCatalog.AiExtract or NodeCatalog.AiClassify or NodeCatalog.AiPrompt && ExtractSourceProblem(definition, node) is { } sourceProblem)
            {
                issues.Add(new(Error, "config.invalid", sourceProblem, NodeId: node.Id, Field: "source"));
            }

            if (type.Type is NodeCatalog.AiExtract or NodeCatalog.AiClassify or NodeCatalog.AiPrompt && FetchedSourceProblem(definition, node) is { } fileProblem)
            {
                issues.Add(new(Error, "config.invalid", fileProblem.Message, NodeId: node.Id, Field: fileProblem.Field));
            }

            if (type.Type == NodeCatalog.AiExtract && PictureReviewProblem(definition, node) is { } pictureProblem)
            {
                issues.Add(new(Error, "extract.review_required", pictureProblem, NodeId: node.Id, Port: "needs-review"));
            }

            if (type.Type == NodeCatalog.AiPrompt)
            {
                issues.AddRange(AiPromptRules(definition, node, loops));
            }

            if (type.Type == NodeCatalog.AiCheck)
            {
                issues.AddRange(AiCheckRules(definition, node, loops));
            }

            if (type.Type == NodeCatalog.RedactData)
            {
                issues.AddRange(RedactRules(definition, node, loops));
            }

            if (type.Type == NodeCatalog.AiDraft && DraftReviewProblem(definition, node) is { } reviewProblem)
            {
                issues.Add(new(Error, "draft.review_required", reviewProblem, NodeId: node.Id, Port: Executions.DraftTextStep.Drafted));
            }

            if (type.Type == NodeCatalog.ProtectPdf)
            {
                issues.AddRange(ProtectPdfRules(definition, node, templates));
            }

            if (type.Type == NodeCatalog.SealPdf)
            {
                issues.AddRange(SealPdfRules(definition, node));
            }
        }

        issues.AddRange(EmailFileRules.Validate(definition));
        issues.AddRange(ReturnDocumentRules(definition, loops));

        return new WorkflowValidationDto(issues.All(i => i.Severity != Error), issues);
    }

    /// <summary>
    /// Protect PDF (ADR 0056), graph level. Only a generated password has a name to look for in other steps: a Send email that attaches the document and
    /// carries the password is an error, any other step but Send SMS and Send email that mentions it is a warning. After the step's 'Success' (its 'failed'
    /// branch still has the open original): a real Deliver via API whose data holds the password (an error when it also sends the document, a warning
    /// otherwise), a Human review of the password (warning), an Archive that keeps the protected copy (warning), and a pack or combined PDF made from the
    /// locked copy (protect.pack_after: an error for a ZIP, which would also carry the open original, a warning for a PDF, which can't read it).
    /// A data password that shares a field with the file name is a warning.
    /// </summary>
    private static IEnumerable<WorkflowIssueDto> ProtectPdfRules(ParsedDefinition definition, WorkflowNode node, IReadOnlyDictionary<Guid, TemplateRef> templates)
    {
        // An email template's texts count like the step's own (ADR 0079).
        string? LayoutOf(WorkflowNode email) => Guid.TryParse(Setting(email.Config, "templateId"), out var id) && templates.TryGetValue(id, out var used) ? used.LayoutOf(Setting(email.Config, "templateVersion")) : null;
        var known = definition.Edges.Where(e => definition.Nodes.Any(n => n.Id == e.Source) && definition.Nodes.Any(n => n.Id == e.Target)).ToList();
        var fromSuccess = known.Where(e => e.Source != node.Id || e.SourcePort == Executions.ProtectPdfStep.Success).ToList();
        var after = LoopAnalysis.Reach(node.Id, fromSuccess, _ => false);

        if (Executions.ProtectPdfStep.Mode(node.Config) == Executions.ProtectPdfStep.Generated)
        {
            var resultName = Executions.ProtectPdfStep.ResultName(node.Config);
            var needle = resultName + ".password";
            bool HoldsPassword(string path) => path.Length == 0 || path == resultName || path.StartsWith(resultName + ".", StringComparison.Ordinal);
            const string elsewhere = "This step uses the generated PDF password. It would leave Verso through a channel you may not mean: only a Send SMS or a second Send email should carry it.";

            foreach (var other in definition.Nodes.Where(n => n.Id != node.Id))
            {
                if (other.Type == NodeCatalog.SendEmail)
                {
                    // The HTML email sent with the document (ADR 0077) is part of the same message: its texts count too.
                    var inMessage = Setting(other.Config, "subject").Contains(needle, StringComparison.Ordinal) || Setting(other.Config, "body").Contains(needle, StringComparison.Ordinal)
                        || EmailFileRules.MessageHolds(definition, other, needle, LayoutOf);
                    if (EmailFileRules.SendsDocument(other) && inMessage)
                    {
                        yield return new(Error, "protect.password_with_document",
                            "This email attaches the protected document and also carries its password, so the lock protects nothing. Send the password in a Send SMS or a second email without the attachment.", NodeId: other.Id);
                    }

                    continue;
                }

                if (other.Type == NodeCatalog.DeliverApi && after.Contains(other.Id) && Executions.DeliverApiStep.IsReal(other.Config)
                    && Executions.DeliverApiStep.SendsData(Executions.DeliverApiStep.Body(other.Config)) && HoldsPassword(Executions.DeliverApiStep.Text(other.Config, "dataPath")))
                {
                    yield return Executions.DeliverApiStep.Body(other.Config) == Executions.DeliverApiStep.BodyDocumentAndData
                        ? new(Error, "protect.password_with_document",
                            $"This delivery sends the protected document together with data that holds its password ('{needle}'), so the lock protects nothing. Send only the document, or choose a data path without '{resultName}'.", NodeId: other.Id)
                        : new(Warning, "protect.password_used_elsewhere",
                            $"This delivery sends data that holds the generated PDF password ('{needle}'). Choose a data path without '{resultName}' unless the API is meant to get it.", NodeId: other.Id);
                    continue;
                }

                // The author's own JSON or form fields (ADR 0081) next to the document itself.
                if (other.Type == NodeCatalog.DeliverApi && after.Contains(other.Id) && Executions.DeliverApiStep.IsReal(other.Config)
                    && Executions.DeliverApiStep.BodyPaths(other.Config).Any(p => p.Length > 0 && HoldsPassword(p)))
                {
                    yield return Executions.DeliverApiStep.SendsDocument(other.Config)
                        ? new(Error, "protect.password_with_document",
                            $"This delivery sends the protected document together with its password ('{needle}'), so the lock protects nothing. Remove '{resultName}' from what it sends.", NodeId: other.Id)
                        : new(Warning, "protect.password_used_elsewhere", elsewhere, NodeId: other.Id);
                    continue;
                }

                // A SOAP request that holds the document itself and its password (ADR 0082); one without the document falls through to the warning below.
                if (other.Type == NodeCatalog.CallSoap && after.Contains(other.Id) && Executions.CallSoapStep.SendsDocument(other.Config)
                    && (Setting(other.Config, "body") + Setting(other.Config, "header")).Contains(needle, StringComparison.Ordinal))
                {
                    yield return new(Error, "protect.password_with_document",
                        $"This SOAP request sends the protected document together with its password ('{needle}'), so the lock protects nothing. Remove the password from the request.", NodeId: other.Id);
                    continue;
                }

                if (other.Type == NodeCatalog.HumanReviewStep && after.Contains(other.Id) && Setting(other.Config, "field") is { Length: > 0 } field && HoldsPassword(field))
                {
                    yield return new(Warning, "protect.password_used_elsewhere",
                        $"This review shows the generated PDF password ('{needle}') to the reviewer and keeps it in its step result. Review another field.", NodeId: other.Id);
                    continue;
                }

                // A prompt may name the whole group that holds the password (ADR 0089).
                if (other.Type == NodeCatalog.AiPrompt && Executions.AiPromptStep.ParsePrompt(Setting(other.Config, "prompt")).Paths.Any(HoldsPassword))
                {
                    yield return new(Warning, "protect.password_used_elsewhere",
                        $"This prompt sends the generated PDF password ('{needle}') to the AI model. Remove '{resultName}' from the prompt.", NodeId: other.Id, Field: "prompt");
                    continue;
                }

                if (other.Type == NodeCatalog.AiCheck && Executions.AiCheckStep.Paths(other.Config).Any(HoldsPassword))
                {
                    yield return new(Warning, "protect.password_used_elsewhere",
                        $"This check sends the generated PDF password ('{needle}') to the AI model. Remove '{resultName}' from the data to check.", NodeId: other.Id, Field: "data");
                    continue;
                }

                if (other.Type == NodeCatalog.RedactData && after.Contains(other.Id)
                    && Executions.RedactDataStep.ParseValues(Setting(other.Config, "values")).Items.Any(i => HoldsPassword(i.Path)))
                {
                    yield return new(Warning, "protect.password_used_elsewhere",
                        $"This step copies the generated PDF password ('{needle}'), and no rule hides it. Remove '{resultName}' from the values to mask.", NodeId: other.Id, Field: "values");
                    continue;
                }

                if (other.Type != NodeCatalog.SendSms && EmailFileRules.StepHolds(other, needle, LayoutOf))
                {
                    yield return new(Warning, "protect.password_used_elsewhere", elsewhere, NodeId: other.Id);
                }
            }
        }
        else if (SharedField(Executions.ProtectPdfStep.Text(node.Config, "passwordTemplate"), Executions.ProtectPdfStep.Text(node.Config, "fileName")) is { } shared)
        {
            yield return new(Warning, "protect.password_in_file_name",
                $"The file name uses '{shared}', which is also part of the password, so anyone who sees the file name learns part of it. Build the file name from other fields.", NodeId: node.Id, Field: "fileName");
        }

        foreach (var archive in definition.Nodes.Where(n => n.Type == NodeCatalog.Archive && after.Contains(n.Id)))
        {
            yield return new(Warning, "protect.archive_after",
                "This Archive comes after Protect PDF, so it keeps the protected copy and Verso does not keep its password. To keep the open original, put a Parallel branches step after the PDF is made: Archive on one branch, Protect PDF on the other. If the original is already archived that way, you can ignore this.", NodeId: archive.Id);
        }

        // The locked copy is what the next Print document gets, unless a step in between makes another document (ADR 0084). After a Wait for branches it
        // depends on both paths which document goes on, so the run decides there (print.protected_pdf).
        var types = definition.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var locked = LoopAnalysis.Reach(node.Id, fromSuccess, id => id != node.Id && (types[id].Type == NodeCatalog.WaitBranches || EmailFileRules.MakesDocument(types[id])));
        foreach (var print in definition.Nodes.Where(n => n.Type == NodeCatalog.PrintDocument && locked.Contains(n.Id)))
        {
            yield return new(Error, "print.protected_pdf",
                "This Print document comes after Protect PDF, so it would get the locked copy, which a printer can't open. Put it before Protect PDF.", NodeId: print.Id);
        }

        foreach (var pack in definition.Nodes.Where(n => after.Contains(n.Id)))
        {
            var realPack = pack.Type == NodeCatalog.AssemblePack && Executions.AssemblePackStep.Mode(pack.Config) == Executions.AssemblePackStep.ModeReal;
            if (realPack && Setting(pack.Config, "format") != "pdf")
            {
                yield return new(Error, "protect.pack_after",
                    "This ZIP pack comes after Protect PDF, so it would hold the locked copy together with the open original. Put Protect PDF after the pack.", NodeId: pack.Id);
            }
            else if (realPack || pack.Type == NodeCatalog.CombinePdfs)
            {
                yield return new(Warning, "protect.pack_after",
                    "This step comes after Protect PDF and can't read the locked copy, so the run would fail here. Put Protect PDF after the pack or combine.", NodeId: pack.Id);
            }
        }
    }

    /// <summary>
    /// Return document (ADR 0086), graph level: a run has one answer, so the step can't be repeated by a loop, follow another one or sit on both parallel paths.
    /// Warnings: a later step locks or seals the document (the caller would get it as it was before), or no input is one a calling system submits to.
    /// </summary>
    private static IEnumerable<WorkflowIssueDto> ReturnDocumentRules(ParsedDefinition definition, IReadOnlyList<LoopInfo> loops)
    {
        var returns = definition.Nodes.Where(n => n.Type == NodeCatalog.ReturnDocument).ToList();
        if (returns.Count == 0)
        {
            yield break;
        }

        var nodes = definition.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var known = definition.Edges.Where(e => nodes.ContainsKey(e.Source) && nodes.ContainsKey(e.Target)).ToList();
        HashSet<string> From(string id, string port) => LoopAnalysis.Reach(id, known.Where(e => e.Source != id || e.SourcePort == port).ToList(), _ => false);
        var branches = definition.Nodes.Where(n => n.Type == NodeCatalog.ParallelBranches)
            .Select(f => (A: From(f.Id, Executions.Fanout.A), B: From(f.Id, Executions.Fanout.B))).ToList();
        var hasCaller = definition.Nodes.Any(n => n.Type == NodeCatalog.ApiTrigger || (n.Type == NodeCatalog.ErpConnector && Ingestion.ErpInputSettings.Parse(n.Config) is null));

        foreach (var node in returns)
        {
            if (loops.FirstOrDefault(l => l.Body.Contains(node.Id)) is { } loop)
            {
                yield return new(Error, "return.in_loop", $"A run returns one document, and this step is inside the loop of '{loop.ForEach.Title}'. Connect it to the '{Executions.ForEach.DefaultDoneLabel}' output, after a document pack of the whole run.", NodeId: node.Id);
            }

            if (returns.FirstOrDefault(o => o.Id != node.Id && (LoopAnalysis.Reach(o.Id, known, _ => false).Contains(node.Id)
                || branches.Any(b => (b.A.Contains(o.Id) && b.B.Contains(node.Id)) || (b.B.Contains(o.Id) && b.A.Contains(node.Id))))) is { } other)
            {
                yield return new(Error, "return.multiple", $"'{other.Title}' can run in the same run as this step, and a run returns one document. Keep one of them, or put the files in a document pack.", NodeId: node.Id);
            }

            if (!hasCaller)
            {
                yield return new(Warning, "return.no_caller", "This workflow has no API submission input. Verso starts its runs itself or a person does, so usually no system is there to get the document.", NodeId: node.Id);
            }

            foreach (var later in LoopAnalysis.Reach(node.Id, known, id => id != node.Id && EmailFileRules.MakesDocument(nodes[id])).Select(id => nodes[id])
                .Where(n => n.Type is NodeCatalog.ProtectPdf or NodeCatalog.SealPdf))
            {
                yield return new(Warning, "return.changed_after", $"'{later.Title}' comes later, so the document is returned as it was before that step. Put Return document after it to return the {(later.Type == NodeCatalog.SealPdf ? "sealed" : "locked")} copy.", NodeId: node.Id);
            }
        }
    }

    /// <summary>
    /// Seal PDF (ADR 0085), graph level: changing a sealed PDF breaks its seal, and sealing a signed one breaks that signature. Followed until a step makes
    /// another document; after a Wait for branches it depends on both paths which document goes on, so the run decides there (seal.already_signed).
    /// </summary>
    private static IEnumerable<WorkflowIssueDto> SealPdfRules(ParsedDefinition definition, WorkflowNode node)
    {
        var types = definition.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var known = definition.Edges.Where(e => types.ContainsKey(e.Source) && types.ContainsKey(e.Target)).ToList();
        HashSet<string> GetsDocumentOf(WorkflowNode from, string? port) => [.. LoopAnalysis.Reach(
            from.Id, known.Where(e => e.Source != from.Id || port is null || e.SourcePort == port).ToList(),
            id => id != from.Id && (types[id].Type == NodeCatalog.WaitBranches || EmailFileRules.MakesDocument(types[id])))];

        foreach (var other in definition.Nodes.Where(n => n.Id != node.Id))
        {
            if (other.Type == NodeCatalog.ProtectPdf && GetsDocumentOf(other, Executions.ProtectPdfStep.Success).Contains(node.Id))
            {
                yield return new(Error, "seal.protected_pdf", "This Seal PDF comes after Protect PDF, so it would get the locked copy, which can't be sealed. A document can't be both locked and sealed.", NodeId: node.Id);
            }
            else if ((other.Type == NodeCatalog.SealPdf && GetsDocumentOf(other, null).Contains(node.Id))
                || (other.Type == NodeCatalog.RequestSignature && Executions.RequestSignatureStep.IsReal(other.Config) && GetsDocumentOf(other, Executions.RequestSignatureStep.SignedPort).Contains(node.Id)))
            {
                yield return new(Error, "seal.already_signed", $"This Seal PDF would get the document '{other.Title}' signed, and sealing it would break that signature. Seal another document.", NodeId: node.Id);
            }
        }

        var sealedCopy = GetsDocumentOf(node, null);
        var after = LoopAnalysis.Reach(node.Id, known, _ => false);
        foreach (var other in definition.Nodes.Where(n => n.Id != node.Id))
        {
            if (other.Type == NodeCatalog.ProtectPdf && sealedCopy.Contains(other.Id))
            {
                yield return new(Error, "seal.changed_after", "This Protect PDF would lock the sealed copy, which breaks its seal. A document can't be both locked and sealed.", NodeId: other.Id);
            }
            else if (other.Type == NodeCatalog.RequestSignature && Executions.RequestSignatureStep.IsReal(other.Config) && sealedCopy.Contains(other.Id))
            {
                yield return new(Warning, "seal.signature_after", "This sends the sealed copy for signature. Whether the signed document that comes back still has the bank's seal has not been checked.", NodeId: other.Id);
            }
            else if (after.Contains(other.Id) && (other.Type == NodeCatalog.CombinePdfs
                || (other.Type == NodeCatalog.AssemblePack && Executions.AssemblePackStep.Mode(other.Config) == Executions.AssemblePackStep.ModeReal && Setting(other.Config, "format") == "pdf")))
            {
                // These take every PDF of the run, not only the path's current one.
                yield return new(Error, "seal.changed_after", "This step comes after Seal PDF and joins the sealed copy into a new PDF without its seal. Combine first and seal last.", NodeId: other.Id);
            }
        }
    }

    /// <summary>The first <c>{{field}}</c> path both templates use, or null.</summary>
    private static string? SharedField(string passwordTemplate, string fileName)
    {
        var inPassword = Executions.ProtectPdfStep.FieldPaths(passwordTemplate);
        return Executions.ProtectPdfStep.FieldPaths(fileName).FirstOrDefault(inPassword.Contains);
    }

    /// <summary>The template a Map fields step prepares data for: the first one a Generate PDF step uses (the designer shows the same one).</summary>
    private static TemplateRef? MappingTarget(ParsedDefinition definition, IReadOnlyDictionary<Guid, TemplateRef> templates) =>
        definition.Nodes
            .Where(n => NodeCatalog.UsesTemplate(n) && n.Config.TryGetProperty("templateId", out var t) && t.ValueKind == JsonValueKind.String)
            .Select(n => Guid.TryParse(n.Config.GetProperty("templateId").GetString(), out var g) && templates.TryGetValue(g, out var template) ? template : null)
            .FirstOrDefault(t => t is not null);

    /// <summary>
    /// Extract fields (ADR 0027) reads the file the run's input staged: the uploaded file needs a File upload input, an email attachment an Email inbox
    /// input. With several inputs (ADR 0055) every input that leads to the step must give it. Null when they do, or when there is no input yet (reported
    /// elsewhere) or the source is invalid (the schema reports it).
    /// </summary>
    private static string? ExtractSourceProblem(ParsedDefinition definition, WorkflowNode node)
    {
        var known = definition.Edges.Where(e => definition.Nodes.Any(n => n.Id == e.Source) && definition.Nodes.Any(n => n.Id == e.Target)).ToList();
        var inputs = definition.Nodes.Where(n => NodeCatalog.Find(n.Type)?.Category == "input").ToList();
        var leading = inputs.Where(t => LoopAnalysis.Reach(t.Id, known, _ => false, includeStart: true).Contains(node.Id)).ToList();
        if (leading.Count == 0)
        {
            leading = inputs; // not connected yet (reported as unreachable): judge by the workflow's inputs
        }

        if (leading.Count == 0)
        {
            return null;
        }

        var (needed, name) = Setting(node.Config, "source") switch
        {
            Executions.ExtractFieldsStep.SourceUpload => (NodeCatalog.FileUpload, "File upload (or SharePoint folder, Azure Blob Storage or Amazon S3)"),
            Executions.ExtractFieldsStep.SourceAttachment => (NodeCatalog.EmailInbox, "Email inbox (or Form submission with a file field)"),
            _ => ("", ""),
        };
        // ADR 0070: a form with a file field gives received files too, read by the same number as email attachments.
        // ADR 0097, ADR 0098, ADR 0099: a file read from SharePoint, Azure Blob Storage or Amazon S3 is the run's uploaded file.
        bool Gives(WorkflowNode input) => input.Type == needed
            || (needed == NodeCatalog.FileUpload && NodeCatalog.GivesUploadedFile(input.Type))
            || (needed == NodeCatalog.EmailInbox && input.Type == NodeCatalog.FormSubmission
                && Executions.FormSubmissionStep.Fields(input.Config).Any(f => f.Type == Executions.FormSubmissionStep.File));
        if (needed.Length == 0 || leading.All(Gives))
        {
            return null;
        }

        var other = leading.Where(t => !Gives(t)).Select(t => $"'{t.Title}'");
        var what = needed == NodeCatalog.FileUpload ? "The uploaded file" : "An email attachment or form file";
        var instead = needed == NodeCatalog.FileUpload ? "Choose an email attachment" : "Choose the uploaded file";
        return inputs.Count == 1
            ? $"{what} needs a workflow that starts with a{(needed == NodeCatalog.EmailInbox ? "n" : "")} {name} step. {instead}, or change the trigger."
            : $"{what} comes only from a{(needed == NodeCatalog.EmailInbox ? "n" : "")} {name} input, but runs from {string.Join(", ", other)} also reach this step. Give each input its own path, or {instead.ToLowerInvariant()}.";
    }

    /// <summary>
    /// An AI step that reads a file fetched during the run (ADR 0097, ADR 0098, ADR 0099) names the result of a step of that kind whose 'Found' output leads to it. Null
    /// when it does, or when it reads something else.
    /// </summary>
    private static (string Field, string Message)? FetchedSourceProblem(ParsedDefinition definition, WorkflowNode node)
    {
        if (Executions.ExtractFieldsStep.FetchedBy(Setting(node.Config, "source")) is not { } by)
        {
            return null;
        }

        var name = Setting(node.Config, by.Setting);
        if (name.Length == 0)
        {
            return (by.Setting, $"Enter the result name of the {by.StepName} step whose file this step reads.");
        }

        var known = definition.Edges.Where(e => definition.Nodes.Any(n => n.Id == e.Source) && definition.Nodes.Any(n => n.Id == e.Target)).ToList();
        return definition.Nodes.Any(n => n.Type == by.NodeType && Setting(n.Config, "resultName") == name
                && LoopAnalysis.Reach(n.Id, known.Where(e => e.Source != n.Id || e.SourcePort == Executions.FetchFileStep.Found).ToList(), _ => false).Contains(node.Id))
            ? null
            : (by.Setting, $"No {by.StepName} step with the result name '{name}' leads to this step through its 'Found' output.");
    }

    /// <summary>
    /// Draft text (ADR 0030): generated text must be read by a person before anything uses it, so its 'Drafted' output must lead straight to a Human review
    /// whose field is the draft's result name. Null when it does, or when 'Drafted' is not connected yet (reported as an unconnected required output).
    /// </summary>
    private static string? DraftReviewProblem(ParsedDefinition definition, WorkflowNode node)
    {
        var edge = definition.Edges.FirstOrDefault(e => e.Source == node.Id && e.SourcePort == Executions.DraftTextStep.Drafted);
        if (edge is null)
        {
            return null;
        }

        var target = definition.Nodes.FirstOrDefault(n => n.Id == edge.Target);
        var resultName = Setting(node.Config, "resultName");
        if (target?.Type != NodeCatalog.HumanReviewStep)
        {
            return "A draft must be read by a person before it is used: connect 'Drafted' straight to a Human review step.";
        }

        return Setting(target.Config, "field") == resultName
            ? null
            : $"The Human review after this step must review the draft: set its 'Values to review' to '{resultName}'.";
    }

    /// <summary>
    /// Extract fields that also reads handwriting (ADR 0090): Verso can't check what a model read from a picture, so 'Needs review', where every such document
    /// goes, must lead straight to a Human review of the values. Null when it does or when the step reads printed text only.
    /// </summary>
    private static string? PictureReviewProblem(ParsedDefinition definition, WorkflowNode node)
    {
        if (Setting(node.Config, "reading") != Executions.ExtractFieldsStep.ReadingPictures)
        {
            return null;
        }

        var edge = definition.Edges.FirstOrDefault(e => e.Source == node.Id && e.SourcePort == "needs-review");
        var target = edge is null ? null : definition.Nodes.FirstOrDefault(n => n.Id == edge.Target);
        var resultName = Setting(node.Config, "resultName");
        if (target?.Type != NodeCatalog.HumanReviewStep)
        {
            return "A person must check what was read from handwriting: connect 'Needs review' straight to a Human review step.";
        }

        return Setting(target.Config, "field") == resultName
            ? null
            : $"The Human review after 'Needs review' must review these values: set its 'Values to review' to '{resultName}'.";
    }

    /// <summary>
    /// Run AI prompt (ADR 0089): Verso can't tell whether an answer is true, so both outputs that carry one must lead straight to a Human review of it. Only an
    /// answer made of fixed choices may go on without a person, and the author is told so.
    /// </summary>
    private static IEnumerable<WorkflowIssueDto> AiPromptRules(ParsedDefinition definition, WorkflowNode node, IReadOnlyList<LoopInfo> loops)
    {
        if (loops.Any(l => l.Body.Contains(node.Id)))
        {
            yield return new(Warning, "prompt.in_loop", "This step sends one request to the model for every item of the loop. A long list takes time and, with a cloud provider, costs money.", NodeId: node.Id);
        }

        if (Setting(node.Config, "review") == Executions.AiPromptStep.ReviewNotNeeded)
        {
            var (fields, problem) = Executions.AiPromptStep.ParseAnswer(Setting(node.Config, "answer"));
            if (problem is not null)
            {
                yield break; // reported on the answer itself
            }

            yield return Executions.AiPromptStep.OnlyChoices(fields)
                ? new(Warning, "prompt.not_reviewed", "Nobody checks this answer, and the model can be wrong. Don't let it decide about a customer on its own.", NodeId: node.Id, Field: "review")
                : new(Error, "prompt.review_text", "Only an answer made of yes-no and choice fields can go on without a review. Choose 'A person always reviews it', or remove the other fields.", NodeId: node.Id, Field: "review");
            yield break;
        }

        var resultName = Setting(node.Config, "resultName");
        foreach (var (port, label) in new[] { (Executions.AiPromptStep.Answered, "Answered"), (Executions.AiPromptStep.NeedsReview, "Needs review") })
        {
            if (definition.Edges.FirstOrDefault(e => e.Source == node.Id && e.SourcePort == port) is not { } edge)
            {
                continue;
            }

            var target = definition.Nodes.FirstOrDefault(n => n.Id == edge.Target);
            if (target?.Type != NodeCatalog.HumanReviewStep)
            {
                yield return new(Error, "prompt.review_required", $"A person must read the answer before it is used: connect '{label}' straight to a Human review step.", NodeId: node.Id, Port: port);
            }
            else if (Setting(target.Config, "field") != resultName)
            {
                yield return new(Error, "prompt.review_required", $"The Human review after '{label}' must review the answer: set its 'Values to review' to '{resultName}'.", NodeId: node.Id, Port: port);
            }
        }
    }

    /// <summary>
    /// Check data with AI (ADR 0091): the model may be wrong, so 'issues' must lead straight to a Human review, of a group the step checked (to correct it) or
    /// of the step's own outcome (to decide only).
    /// </summary>
    private static IEnumerable<WorkflowIssueDto> AiCheckRules(ParsedDefinition definition, WorkflowNode node, IReadOnlyList<LoopInfo> loops)
    {
        if (loops.Any(l => l.Body.Contains(node.Id)))
        {
            yield return new(Warning, "check.in_loop", "This step sends one request to the model for every item of the loop. A long list takes time and, with a cloud provider, costs money.", NodeId: node.Id);
        }

        if (string.IsNullOrWhiteSpace(Setting(node.Config, "rules")))
        {
            yield return new(Warning, "check.no_rules", "Only the AI model checks this data, and it can miss problems. Add exact rules for what must always be true.", NodeId: node.Id, Field: "rules");
        }

        if (definition.Edges.FirstOrDefault(e => e.Source == node.Id && e.SourcePort == Executions.AiCheckStep.Issues) is not { } edge)
        {
            yield break; // reported as an output that must be connected
        }

        var target = definition.Nodes.FirstOrDefault(n => n.Id == edge.Target);
        var resultName = Setting(node.Config, "resultName");
        var groups = Executions.AiCheckStep.Paths(node.Config).Select(p => p.Split('.')[0]).Distinct(StringComparer.Ordinal).ToList();
        if (target?.Type != NodeCatalog.HumanReviewStep)
        {
            yield return new(Error, "check.review_required", "A person must decide about the problems: connect 'Problems found' straight to a Human review step.", NodeId: node.Id, Port: Executions.AiCheckStep.Issues);
        }
        else if (Setting(target.Config, "field") is var field && field != resultName && !groups.Contains(field))
        {
            yield return new(Error, "check.review_required",
                $"The Human review after 'Problems found' must show data this step checked: set its 'Values to review' to {string.Join(", ", groups.Select(g => $"'{g}'"))}, or to '{resultName}' to decide without correcting.",
                NodeId: node.Id, Port: Executions.AiCheckStep.Issues);
        }
    }

    /// <summary>
    /// Redact data (ADR 0094). Software can't tell that a model missed a name, so its copy goes straight to a Human review: always, or only from 'Needs review'
    /// when the author chose that. Later AI steps that still use the original values, or the run's document, are warned about.
    /// </summary>
    private static IEnumerable<WorkflowIssueDto> RedactRules(ParsedDefinition definition, WorkflowNode node, IReadOnlyList<LoopInfo> loops)
    {
        var resultName = Setting(node.Config, "resultName");
        if (Executions.RedactDataStep.UsesModel(node.Config))
        {
            if (loops.Any(l => l.Body.Contains(node.Id)))
            {
                yield return new(Warning, "redact.in_loop", "This step sends one request to the model for every item of the loop. A long list takes time.", NodeId: node.Id);
            }

            var always = Setting(node.Config, "review") != Executions.RedactDataStep.ReviewWhenUnsure;
            if (!always)
            {
                yield return new(Warning, "redact.not_reviewed", "Nobody will see a name the model missed. Choose this only where the copy stays with people who may see the original.", NodeId: node.Id, Field: "review");
            }

            foreach (var (port, label) in new[] { (Executions.RedactDataStep.Done, "Masked"), (Executions.RedactDataStep.NeedsReview, "Needs review") })
            {
                if ((port == Executions.RedactDataStep.Done && !always) || definition.Edges.FirstOrDefault(e => e.Source == node.Id && e.SourcePort == port) is not { } edge)
                {
                    continue;
                }

                var target = definition.Nodes.FirstOrDefault(n => n.Id == edge.Target);
                if (target?.Type != NodeCatalog.HumanReviewStep)
                {
                    yield return new(Error, "redact.review_required", $"A person must check the masked copy: connect '{label}' straight to a Human review step.", NodeId: node.Id, Port: port);
                }
                else if (Setting(target.Config, "field") != resultName)
                {
                    yield return new(Error, "redact.review_required", $"The Human review after '{label}' must review the masked copy: set its 'Values to review' to '{resultName}'.", NodeId: node.Id, Port: port);
                }
            }
        }

        var originals = Executions.RedactDataStep.ParseValues(Setting(node.Config, "values")).Items.Select(i => i.Path).Concat(Executions.RedactDataStep.Known(node.Config)).ToList();
        var masked = definition.Edges.Where(e => definition.Nodes.Any(n => n.Id == e.Source) && definition.Nodes.Any(n => n.Id == e.Target))
            .Where(e => e.Source != node.Id || e.SourcePort != Executions.RedactDataStep.Failed).ToList();
        var after = LoopAnalysis.Reach(node.Id, masked, _ => false);
        foreach (var other in definition.Nodes.Where(n => n.Id != node.Id && after.Contains(n.Id)))
        {
            IEnumerable<string> used = other.Type switch
            {
                NodeCatalog.AiPrompt => Executions.AiPromptStep.ParsePrompt(Setting(other.Config, "prompt")).Paths,
                NodeCatalog.AiCheck => Executions.AiCheckStep.Paths(other.Config),
                NodeCatalog.AiDraft => Executions.DraftTextStep.ParseFacts(Setting(other.Config, "facts")).Items.Select(f => f.Path),
                _ => [],
            };
            if (used.FirstOrDefault(u => originals.Any(o => Overlaps(u, o))) is { } original)
            {
                yield return new(Warning, "redact.original_used", $"This step sends '{original}' to an AI model as it is, not the copy masked by '{node.Title}'. Use {resultName} instead.", NodeId: other.Id);
            }
            else if (other.Type is NodeCatalog.AiExtract or NodeCatalog.AiClassify || (other.Type == NodeCatalog.AiPrompt && Setting(other.Config, "source") is not ("" or Executions.AiPromptStep.SourceNone)))
            {
                yield return new(Warning, "redact.original_used", $"This step sends the run's document to an AI model as it is: '{node.Title}' masks values, not documents.", NodeId: other.Id);
            }
        }
    }

    /// <summary>A real Wait for event (ADR 0036): a timeout or an unusable key ends the run as Rejected when its output is not connected.</summary>
    private static string UnconnectedRealWait(PortDto port) => port.Id == Executions.WaitEventStep.Failed
        ? "A missing key, a list or a group will end the run as Rejected."
        : "A wait that times out ends the run here as Rejected.";

    private static string UnconnectedOptional(NodeTypeDto type, PortDto port) => (type.Type, port.Id) switch
    {
        (NodeCatalog.AiExtract, "needs-review") => "A document whose values are missing or doubtful will end the run as Rejected. Connect it to an Approval step so a person checks them.",
        (NodeCatalog.AiClassify, "unsure") => "A document the model can't sort will end the run as Rejected. Connect it to an Approval step or another path.",
        (NodeCatalog.AiClassify, "failed") => "A document that can't be read (no file, a scan without text, an unsupported type) will end the run as Rejected.",
        (NodeCatalog.AiClassify, _) => $"Documents sorted as '{port.Label}' end the run here.",
        (NodeCatalog.AiExtract, "failed") => "A document that can't be read (no file, a scan without text, an unsupported type) will end the run as Rejected.",
        (NodeCatalog.Validate, "invalid") => "Invalid records will end the run as Rejected.",
        (NodeCatalog.ParseContent, "failed") => "Content that can't be parsed will end the run as Rejected.",
        (NodeCatalog.MapFields, "failed") => "A value that can't be transformed will end the run as Rejected.",
        (NodeCatalog.TransformData, "failed") => "A rule that can't be applied will end the run as Rejected.",
        (NodeCatalog.MergeData, "failed") => "A record that can't be merged will end the run as Rejected.",
        (NodeCatalog.ApprovalStep, "rejected") => "A declined approval will end the run as Rejected.",
        (NodeCatalog.HumanReviewStep, "rejected") => "A declined review will end the run as Rejected.",
        (NodeCatalog.AiDraft, "failed") => "Data that can't give a fact (a missing value, a list or a group) will end the run as Rejected.",
        (NodeCatalog.AiPrompt, "needs-review") => "An incomplete or doubtful answer will end the run as Rejected. Connect it to a Human review so a person completes it.",
        (NodeCatalog.AiPrompt, "failed") => "A value the data doesn't have, or a document that can't be used, will end the run as Rejected.",
        (NodeCatalog.AiCheck, "failed") => "Data that can't be checked (no value at all, or too long) will end the run as Rejected.",
        (NodeCatalog.RedactData, "failed") => "A value the data doesn't have, or text that can't be masked, will end the run as Rejected.",
        (NodeCatalog.ForEach, "empty") => "An empty list ends the run here: nothing is repeated.",
        (NodeCatalog.Deduplicate, "duplicate") => "Duplicate records end the run here.",
        (NodeCatalog.Deduplicate, "failed") => "A missing key, a list or a group will end the run as Rejected.",
        (NodeCatalog.WaitEvent, "timeout") => "A wait that times out ends the run here.",
        (NodeCatalog.IfElse, "yes") => "Records that meet the condition end the run here.",
        (NodeCatalog.IfElse, "no") => "Records that don't meet the condition end the run here.",
        (NodeCatalog.GeneratePdf or NodeCatalog.GenerateDocx or NodeCatalog.GenerateEmail, "failed") => "Data that can't make a complete document will end the run as Rejected.",
        (NodeCatalog.GenerateXml, "failed") => "A value the data doesn't have, or a file the schema refuses, will end the run as Rejected.",
        (NodeCatalog.GenerateJson, "failed") => "A value the data doesn't have, or a file the schema refuses, will end the run as Rejected.",
        (NodeCatalog.GenerateCsv, "failed") => "A list the data doesn't have, or a value that doesn't fit its column, will end the run as Rejected.",
        (NodeCatalog.GenerateText, "failed") => "A value the data doesn't have, or one that doesn't fit its width, will end the run as Rejected.",
        (NodeCatalog.GenerateExcel, "failed") => "A list the data doesn't have, or a value that doesn't fit its column, will end the run as Rejected.",
        (NodeCatalog.AppendExcel, "failed") => "A file name or a list the data can't make, or a value that doesn't fit its column, will end the run as Rejected.",
        (NodeCatalog.SendEmail, "failed") => "Data that can't make a complete email will end the run as Rejected.",
        (NodeCatalog.QueryDatabase, "failed") => "Data that can't make a valid query (for example a missing value for a parameter) will end the run as Rejected.",
        (NodeCatalog.WriteDatabase, "failed") => "Data that can't make a valid statement (for example a missing value for a parameter) will end the run as Rejected.",
        (NodeCatalog.FetchApi, "failed") => "Data that can't make a valid request (for example a missing value for the path or a query parameter) will end the run as Rejected.",
        (NodeCatalog.FormSubmission, "failed") => "A submission that doesn't answer the form (a required answer missing, an answer of the wrong type) will end the run as Rejected.",
        (NodeCatalog.CreateFormLink, "failed") => "A carried value the data doesn't have will end the run as Rejected.",
        (NodeCatalog.EmailInbox, "failed") => "An email without an accepted attachment (when one is required) will end its run as Rejected.",
        (NodeCatalog.SendSms, "failed") => "Data that can't make a valid message (a missing value, an invalid number or a country that isn't allowed) will end the run as Rejected.",
        (NodeCatalog.GetSharePointFile or NodeCatalog.GetAzureBlobFile or NodeCatalog.GetS3File, "failed") => "A path the data can't make, or a file of the wrong type or size, will end the run as Rejected.",
        (NodeCatalog.GetSharePointFile or NodeCatalog.GetAzureBlobFile or NodeCatalog.GetS3File, "not-found") => "When there is no file at the path, the run ends here.",
        (NodeCatalog.FetchApi, "not-found") => "A request that finds nothing (HTTP 404, an empty answer or a JSON null) ends the run here.",
        (NodeCatalog.QueryDatabase, "not-found") => "A query that finds no row ends the run here.",
        (NodeCatalog.RunCommand, "failed") => "Data that can't run the command (for example a missing value for a parameter) will end the run as Rejected.",
        (NodeCatalog.RunCommand, "not-found") => "A command that finds no row ends the run here.",
        (NodeCatalog.CallProcedure, "failed") => "Data that can't make the call (for example a missing value for a parameter) will end the run as Rejected.",
        (NodeCatalog.CallProcedure, "not-found") => "A procedure that returns no row ends the run here.",
        (NodeCatalog.CombinePdfs, "failed") => "A run with fewer than two PDFs to combine ends here as Rejected.",
        (NodeCatalog.ProtectPdf, "failed") => "A password the data can't make will end the run as Rejected.",
        (NodeCatalog.UploadSftp or NodeCatalog.UploadFtps, "failed") => "A file name the data can't make, or a file already in the folder (when not overwriting), will end the run as Rejected.",
        (NodeCatalog.FolderOutput, "failed") => "A file name the data can't make, or a file already in the folder (when not overwriting), will end the run as Rejected.",
        (NodeCatalog.PrintDocument, "failed") => "A print job that is cancelled, given up by the printer or not finished in time will end the run as Failed.",
        (NodeCatalog.WriteMetadata, "failed") => "A value the data can't give, or a file already in the folder (when not overwriting), will end the run as Rejected.",
        (NodeCatalog.DeliverApi, "failed") => "Data that can't make the request (a missing path value or data path), or a delivery the API refuses as invalid, will end the run as Rejected.",
        (NodeCatalog.CallSoap, "failed") => "Data that can't make the request (for example a missing value) will end the run as Rejected.",
        (NodeCatalog.CallSoap, "fault") => "A SOAP fault will end the run: as Rejected when the service blames the request, as Failed when the fault is on its own side.",
        (NodeCatalog.RequestSignature, "failed") => "Data that can't make the envelope (a missing signer, an address that isn't one), or an envelope DocuSign refuses as invalid, will end the run as Rejected.",
        (NodeCatalog.RequestSignature, "not-signed") => "A document that is declined, voided or not signed in time will end the run as Rejected.",
        (NodeCatalog.AssemblePack, "failed") => "A run with nothing to pack, more than 20 files or more than 50 MB ends here as Rejected.",
        _ => $"'{port.Label}' isn't connected; the run ends there.",
    };

    private static string Setting(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";

    private static bool IsJsonObject(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Rules a schema can't express.</summary>
    private static IEnumerable<WorkflowIssueDto> NodeRules(WorkflowNode node, NodeTypeDto type, IReadOnlyDictionary<Guid, TemplateRef> templates, TemplateRef? mappingTarget)
    {
        var c = node.Config;
        switch (type.Type)
        {
            case NodeCatalog.ApiTrigger:
                foreach (var (field, label) in new[] { ("expectedSchema", "The expected JSON schema"), ("samplePayload", "The sample payload") })
                {
                    if (c.TryGetProperty(field, out var text) && text.ValueKind == JsonValueKind.String
                        && text.GetString()!.Trim().Length > 0 && !IsJsonObject(text.GetString()!))
                    {
                        yield return new(Error, "config.invalid", $"{label} must be a JSON object.", NodeId: node.Id, Field: field);
                    }
                }

                break;

            case NodeCatalog.FormSubmission when c.TryGetProperty("fields", out var formRows) && formRows.ValueKind == JsonValueKind.Array && formRows.GetArrayLength() > 0:
                // A form (ADR 0043, 0070, 0071): every field one the dialog or the customer page can show and the step can check (no files on a customer form).
                foreach (var (field, message) in Executions.FormSubmissionStep.Problems(c))
                {
                    yield return new(Error, "config.invalid", message, NodeId: node.Id, Field: field);
                }

                break;

            case NodeCatalog.CreateFormLink:
                // ADR 0071: the carried values are name = data.path lines; the target workflow is checked when the link is made (it may be published later).
                if (Forms.CreateFormLinkStep.ParseCarry(Setting(c, "carry") ?? "").Problem is { } carryProblem)
                {
                    yield return new(Error, "config.invalid", carryProblem, NodeId: node.Id, Field: "carry");
                }

                break;

            case NodeCatalog.FormSubmission:
                // No fields: the step as saved before ADR 0043, which needs its sample submission.
                if (Setting(c, "sample") is not { Length: > 0 } sample)
                {
                    yield return new(Error, "config.invalid", "Add the form's fields, or a sample submission.", NodeId: node.Id, Field: "fields");
                }
                else if (!IsJsonObject(sample))
                {
                    yield return new(Error, "config.invalid", "The sample submission must be a JSON object.", NodeId: node.Id, Field: "sample");
                }

                break;

            case NodeCatalog.ScheduledTrigger when Ingestion.ScheduledTriggerSettings.Parse(c) is { } scheduled:
                // Switched on (ADR 0026): the schedule must be one the Worker can evaluate, and the starting data a JSON object. A step that is off stays as before.
                if (Ingestion.CronSchedule.Parse(scheduled.Cron) is { Problem: { } scheduleProblem })
                {
                    yield return new(Error, "config.invalid", scheduleProblem, NodeId: node.Id, Field: "cron");
                }
                else if (Ingestion.CronSchedule.Zone(scheduled.TimeZone) is { } scheduleZone
                         && Ingestion.CronSchedule.Parse(scheduled.Cron).Schedule!.Next(DateTimeOffset.UtcNow, scheduleZone) is null)
                {
                    yield return new(Error, "config.invalid", "This schedule never comes round (for example 31 February).", NodeId: node.Id, Field: "cron");
                }

                if (Ingestion.ScheduledTriggerSettings.ParseData(scheduled.Data).Problem is { } dataProblem)
                {
                    yield return new(Error, "config.invalid", dataProblem, NodeId: node.Id, Field: "data");
                }

                break;

            case NodeCatalog.ErpConnector when Ingestion.ErpInputSettings.Parse(c) is { } erp:
                foreach (var issue in ErpInputRules(node, erp))
                {
                    yield return issue;
                }

                break;

            case NodeCatalog.ErpConnector:
                // Simulated (no connection, ADR 0096): the descriptive settings it always needed.
                foreach (var (field, label) in new[] { ("entity", "Record type"), ("mode", "Start a run") })
                {
                    if (!c.TryGetProperty(field, out var described) || described.ValueKind != JsonValueKind.String || described.GetString()!.Trim().Length == 0)
                    {
                        yield return new(Error, "config.required", $"{label} is required for a simulated step.", NodeId: node.Id, Field: field);
                    }
                }

                break;

            case NodeCatalog.DatabaseQuery when Ingestion.DatabaseInputSettings.Parse(c) is not null:
                foreach (var issue in DatabaseInputRules(node))
                {
                    yield return issue;
                }

                break;

            case NodeCatalog.DatabaseQuery:
                // Simulated (no connection, ADR 0025): the descriptive settings it always needed.
                foreach (var (field, label) in new[] { ("conn", "Connection name"), ("query", "Read-only query"), ("params", "Parameters (JSON)") })
                {
                    if (!c.TryGetProperty(field, out var simulated) || simulated.ValueKind != JsonValueKind.String || simulated.GetString()!.Trim().Length == 0)
                    {
                        yield return new(Error, "config.required", field == "conn"
                            ? "Choose a database connection, or name the shared connection of a simulated step."
                            : $"{label} is required for a simulated step.", NodeId: node.Id, Field: field == "conn" ? "connection" : field);
                    }
                }

                if (c.TryGetProperty("query", out var query) && query.ValueKind == JsonValueKind.String
                    && query.GetString()!.Trim().Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(query.GetString()!, @"^\s*SELECT\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                {
                    yield return new(Error, "config.invalid", "The query must start with SELECT. Only read-only queries are allowed.", NodeId: node.Id, Field: "query");
                }

                if (c.TryGetProperty("params", out var args) && args.ValueKind == JsonValueKind.String
                    && args.GetString()!.Trim().Length > 0 && !IsJsonObject(args.GetString()!))
                {
                    yield return new(Error, "config.invalid", "The parameters must be a JSON object.", NodeId: node.Id, Field: "params");
                }

                break;

            case NodeCatalog.Validate:
                var rules = Count(c, "required") + Count(c, "types");
                if (rules == 0)
                {
                    yield return new(Error, "config.required", "Add at least one rule (a required field or a type check).", NodeId: node.Id);
                }

                break;

            case NodeCatalog.ParseContent when Setting(c, "format") == Executions.RecordParser.Fixed:
                // ADR 0069: the layout, record code position, record length and checks, read by the same code as at run time.
                foreach (var problem in Executions.RecordParser.CheckFixedLayout(c))
                {
                    yield return new(Error, "config.invalid", problem.Message, NodeId: node.Id, Field: problem.Field);
                }

                break;

            case NodeCatalog.ParseContent when Setting(c, "format") == Executions.RecordParser.Edi:
                // ADR 0100: the message type, versions and layout, read by the same code as at run time.
                foreach (var problem in Executions.RecordParser.CheckEdiLayout(c))
                {
                    yield return new(Error, "config.invalid", problem.Message, NodeId: node.Id, Field: problem.Field);
                }

                break;

            case NodeCatalog.MapFields:
                if (Count(c, "rows") == 0)
                {
                    yield return new(Error, "config.required", "Add at least one mapping.", NodeId: node.Id);
                    break;
                }

                if (mappingTarget?.Fields is { Count: > 0 } fields && Executions.FieldMapper.Unmapped(c, fields) is { Count: > 0 } unmapped)
                {
                    yield return new(Warning, "map.unmapped",
                        $"No mapping for {string.Join(", ", unmapped)}, which '{mappingTarget.Name}' uses. That's fine if the data already has these fields under that name.", NodeId: node.Id);
                }

                break;

            case NodeCatalog.TransformData:
                if (Count(c, "rules") == 0)
                {
                    yield return new(Error, "config.required", "Add at least one rule.", NodeId: node.Id);
                    break;
                }

                var ruleNumber = 0;
                foreach (var rule in c.GetProperty("rules").EnumerateArray())
                {
                    ruleNumber++;
                    if (Executions.DataTransformer.Incomplete(Setting(rule, "operation"), Setting(rule, "target"), Setting(rule, "a"), Setting(rule, "b"), Setting(rule, "text"), Setting(rule, "script")) is { } problem)
                    {
                        yield return new(Error, "config.invalid", $"Rule {ruleNumber}: {problem}", NodeId: node.Id, Field: $"rules[{ruleNumber - 1}]");
                    }
                }

                break;

            case NodeCatalog.MergeData:
                foreach (var problem in Executions.DataMerger.Incomplete(c))
                {
                    yield return new(Error, "config.invalid", problem, NodeId: node.Id);
                }

                break;

            case NodeCatalog.IfElse:
                foreach (var (field, problem) in Executions.IfElse.Incomplete(c))
                {
                    yield return new(Error, "config.invalid", problem, NodeId: node.Id, Field: field);
                }

                break;

            case NodeCatalog.SwitchRoute:
                foreach (var (field, problem) in Executions.Switch.Incomplete(c))
                {
                    yield return new(Error, "config.invalid", problem, NodeId: node.Id, Field: field);
                }

                break;

            case NodeCatalog.SendEmail:
                if (Setting(c, "subjectFrom") != NodeCatalog.SubjectFromHtmlEmail && string.IsNullOrWhiteSpace(Setting(c, "subject")))
                {
                    yield return new(Error, "config.required", "Subject is required.", NodeId: node.Id, Field: "subject");
                }

                var recipients = c.TryGetProperty("to", out var toElement) && toElement.ValueKind == JsonValueKind.String ? toElement.GetString()!.Trim() : "";
                if (recipients.Length > 0 && !recipients.Contains("{{", StringComparison.Ordinal) && Executions.EmailAddresses.Parse(recipients).Problem is { } toProblem)
                {
                    yield return new(Error, "config.invalid", toProblem, NodeId: node.Id, Field: "to");
                }

                break;

            case NodeCatalog.QueryDatabase:
                // Shape of the connection key, the resultName and the ranges are checked by the schema; whether the connection exists is not checked here (like an email relay).
                var sqlText = c.TryGetProperty("sql", out var sqlElement) && sqlElement.ValueKind == JsonValueKind.String ? sqlElement.GetString()! : "";
                if (c.TryGetProperty("resultName", out var resultElement) && resultElement.ValueKind == JsonValueKind.String && resultElement.GetString() == "iteration")
                {
                    yield return new(Error, "config.invalid", "'iteration' is reserved for For each loops; choose another result name.", NodeId: node.Id, Field: "resultName");
                }

                if (sqlText.Trim().Length == 0)
                {
                    break; // blank or whitespace-only: the schema check reports "is required" (it trims), so don't report it twice
                }

                var sqlCheck = Executions.SqlGuard.Check(sqlText);
                foreach (var issue in SqlStatementRules(node, sqlCheck.Ok, sqlCheck.Message, sqlCheck.Parameters, "query"))
                {
                    yield return issue;
                }

                break;

            case NodeCatalog.FileUpload:
                var uploadAccept = c.TryGetProperty("accept", out var acceptElement) && acceptElement.ValueKind == JsonValueKind.String ? acceptElement.GetString()! : "";
                if (uploadAccept.Trim().Length > 0 && Uploads.UploadRules.ValidateAccept(uploadAccept) is { } acceptProblem)
                {
                    yield return new(Error, "config.invalid", acceptProblem, NodeId: node.Id, Field: "accept"); // a blank list is reported once, by the schema check (it trims)
                }

                break;

            case NodeCatalog.SharePointFolder:
                // ADR 0097. The schema reports what is missing; whether the connection exists and lists the site is checked by the Worker.
                foreach (var (field, message) in SharePoint.SharePointInputSettings.Parse(c).Problems())
                {
                    yield return new(Error, "config.invalid", message, NodeId: node.Id, Field: field);
                }

                if (RemotePollProblem(node, SharePoint.SharePointInputSettings.MinCustomPollMs) is { } sharePointPoll)
                {
                    yield return sharePointPoll;
                }

                break;

            case NodeCatalog.AzureBlobFolder:
                // ADR 0098. The schema reports what is missing; whether the connection exists and lists the container is checked by the Worker.
                foreach (var (field, message) in AzureBlob.AzureBlobInputSettings.Parse(c).Problems())
                {
                    yield return new(Error, "config.invalid", message, NodeId: node.Id, Field: field);
                }

                if (RemotePollProblem(node, AzureBlob.AzureBlobInputSettings.MinCustomPollMs) is { } azureBlobPoll)
                {
                    yield return azureBlobPoll;
                }

                break;

            case NodeCatalog.S3Folder:
                // ADR 0099. The schema reports what is missing; whether the connection exists and lists the bucket is checked by the Worker.
                foreach (var (field, message) in S3.S3InputSettings.Parse(c).Problems())
                {
                    yield return new(Error, "config.invalid", message, NodeId: node.Id, Field: field);
                }

                if (RemotePollProblem(node, S3.S3InputSettings.MinCustomPollMs) is { } s3Poll)
                {
                    yield return s3Poll;
                }

                break;

            case NodeCatalog.SharePointList:
                // ADR 0097, stage 3. The schema reports what is missing; the connection, site, list and columns are checked by the Worker.
                var listInput = SharePoint.SharePointListSettings.Parse(c);
                foreach (var (field, message) in listInput.Problems())
                {
                    yield return new(Error, "config.invalid", message, NodeId: node.Id, Field: field);
                }

                if (listInput.Cron.Length > 0 && CronProblem(node, listInput.Cron, listInput.TimeZone) is { } listSchedule)
                {
                    yield return listSchedule;
                }

                break;

            case NodeCatalog.EmailInbox:
                var mailAccept = c.TryGetProperty("accept", out var mailAcceptElement) && mailAcceptElement.ValueKind == JsonValueKind.String ? mailAcceptElement.GetString()! : "";
                if (mailAccept.Trim().Length > 0 && Uploads.UploadRules.ValidateAccept(mailAccept) is { } mailAcceptProblem)
                {
                    yield return new(Error, "config.invalid", mailAcceptProblem, NodeId: node.Id, Field: "accept");
                }

                // A simulated step (no connection) needs the mailbox address it describes; a real one takes the address from the connection.
                var hasConnection = c.TryGetProperty("connection", out var mailConnection) && mailConnection.ValueKind == JsonValueKind.String && mailConnection.GetString()!.Trim().Length > 0;
                var hasMailbox = c.TryGetProperty("mailbox", out var mailboxElement) && mailboxElement.ValueKind == JsonValueKind.String && mailboxElement.GetString()!.Trim().Length > 0;
                if (!hasConnection && !hasMailbox)
                {
                    yield return new(Error, "config.invalid", "Choose a mailbox connection, or type the mailbox address of a simulated step.", NodeId: node.Id, Field: "connection");
                }

                break;

            case NodeCatalog.AiDraft:
                // Connection key, model, lengths and limits are checked by the schema; the review after it by DraftReviewProblem.
                if (c.TryGetProperty("resultName", out var draftResult) && draftResult.ValueKind == JsonValueKind.String && draftResult.GetString() == "iteration")
                {
                    yield return new(Error, "config.invalid", "'iteration' is reserved for For each loops; choose another result name.", NodeId: node.Id, Field: "resultName");
                }

                var factsText = c.TryGetProperty("facts", out var factsElement) && factsElement.ValueKind == JsonValueKind.String ? factsElement.GetString()! : "";
                if (factsText.Trim().Length > 0 && Executions.DraftTextStep.ParseFacts(factsText).Problem is { } factsProblem)
                {
                    yield return new(Error, "config.invalid", factsProblem, NodeId: node.Id, Field: "facts"); // blank: reported once, by the schema check
                }

                break;

            case NodeCatalog.AiCheck:
                // Connection key, model, the paths' form and limits are checked by the schema; the review by AiCheckRules.
                var checkedPaths = Executions.AiCheckStep.Paths(c);
                if (Setting(c, "resultName") is var checkName && (checkName == "iteration" || checkedPaths.Any(p => p.Split('.')[0] == checkName)))
                {
                    yield return new(Error, "config.invalid", checkName == "iteration"
                        ? "'iteration' is reserved for For each loops; choose another result name."
                        : $"'{checkName}' is part of the data to check, which the outcome would replace. Choose another result name.", NodeId: node.Id, Field: "resultName");
                }

                if (Setting(c, "rules") is { Length: <= Executions.DataRules.MaxLength } rulesText && Executions.DataRules.Parse(rulesText).Problem is { } rulesProblem)
                {
                    yield return new(Error, "config.invalid", rulesProblem, NodeId: node.Id, Field: "rules");
                }

                if (Executions.AiCheckStep.Kinds(c).Count == 0)
                {
                    yield return new(Error, "config.invalid", "Choose at least one thing the AI looks for. For exact rules alone, use Validate data.", NodeId: node.Id, Field: "lookMissing");
                }

                break;

            case NodeCatalog.RedactData:
                // The paths' form and limits are checked by the schema; the review by RedactRules.
                var redactName = Setting(c, "resultName");
                var (redactValues, valuesProblem) = Executions.RedactDataStep.ParseValues(Setting(c, "values"));
                var redactKnown = Executions.RedactDataStep.Known(c);
                if (Setting(c, "values").Trim().Length > 0 && valuesProblem is not null)
                {
                    yield return new(Error, "config.invalid", valuesProblem, NodeId: node.Id, Field: "values"); // blank: reported once, by the schema check
                }

                if (redactName == "iteration" || redactValues.Select(v => v.Path).Concat(redactKnown).Any(p => p.Split('.')[0] == redactName))
                {
                    yield return new(Error, "config.invalid", redactName == "iteration"
                        ? "'iteration' is reserved for For each loops; choose another result name."
                        : $"'{redactName}' holds original values, which the copy would replace. Choose another result name.", NodeId: node.Id, Field: "resultName");
                }

                var (redactPatterns, patternsProblem) = Executions.RedactDataStep.ParsePatterns(Setting(c, "patterns"));
                if (patternsProblem is not null)
                {
                    yield return new(Error, "config.invalid", patternsProblem, NodeId: node.Id, Field: "patterns");
                }

                if (Executions.RedactDataStep.UsesModel(c))
                {
                    foreach (var (field, message) in new[] { ("connection", "Choose the model server that looks for names."), ("model", "Choose the model that looks for names.") })
                    {
                        if (Setting(c, field).Length == 0)
                        {
                            yield return new(Error, "config.required", message, NodeId: node.Id, Field: field);
                        }
                    }
                }
                else if (patternsProblem is null && redactPatterns.Count == 0 && redactKnown.Count == 0 && Executions.RedactDataStep.Finds(c).Count == 0)
                {
                    yield return new(Error, "config.invalid", "This step hides nothing. Switch on at least one rule, or name a known value.", NodeId: node.Id, Field: "findIban");
                }

                break;

            case NodeCatalog.AiPrompt:
                // Connection key, model, source and limits are checked by the schema; the trigger by ExtractSourceProblem; the review by AiPromptRules.
                if (Setting(c, "resultName") == "iteration")
                {
                    yield return new(Error, "config.invalid", "'iteration' is reserved for For each loops; choose another result name.", NodeId: node.Id, Field: "resultName");
                }

                // Blank or too long: reported once, by the schema check.
                if (Setting(c, "prompt") is var promptText && promptText.Trim().Length > 0 && promptText.Length <= Executions.AiPromptStep.MaxPromptLength)
                {
                    var (promptPaths, promptProblem) = Executions.AiPromptStep.ParsePrompt(promptText);
                    if (promptProblem is null && promptPaths.Count == 0 && Setting(c, "source") is "" or Executions.AiPromptStep.SourceNone)
                    {
                        promptProblem = "The model gets no data from this prompt. Name a field, such as {{customer.name}}, or choose a document.";
                    }

                    if (promptProblem is not null)
                    {
                        yield return new(Error, "config.invalid", promptProblem, NodeId: node.Id, Field: "prompt");
                    }
                }

                if (Setting(c, "answer") is var answerText && answerText.Trim().Length > 0 && answerText.Length <= Executions.ExtractFieldsStep.MaxFieldsText
                    && Executions.AiPromptStep.ParseAnswer(answerText).Problem is { } answerProblem)
                {
                    yield return new(Error, "config.invalid", answerProblem, NodeId: node.Id, Field: "answer");
                }

                break;

            case NodeCatalog.HumanReviewStep:
                // The field pattern, the reviewer and the escalation are checked by the schema; whether the data holds plain values there is checked when the run arrives.
                if (c.TryGetProperty("field", out var reviewField) && reviewField.ValueKind == JsonValueKind.String && reviewField.GetString() == "iteration")
                {
                    yield return new(Error, "config.invalid", "'iteration' is the For each loop's item number, not values to review; choose the field to review.", NodeId: node.Id, Field: "field");
                }

                break;

            case NodeCatalog.AiClassify:
                // Connection key, model, source and limits are checked by the schema; the trigger by ExtractSourceProblem; the outputs come from the categories.
                if (c.TryGetProperty("resultName", out var classifyResult) && classifyResult.ValueKind == JsonValueKind.String && classifyResult.GetString() == "iteration")
                {
                    yield return new(Error, "config.invalid", "'iteration' is reserved for For each loops; choose another result name.", NodeId: node.Id, Field: "resultName");
                }

                var categoryText = c.TryGetProperty("categories", out var categoriesElement) && categoriesElement.ValueKind == JsonValueKind.String ? categoriesElement.GetString()! : "";
                if (categoryText.Trim().Length > 0 && categoryText.Length <= Executions.ClassifyDocumentStep.MaxCategoriesText
                    && Executions.ClassifyDocumentStep.ParseCategories(categoryText).Problem is { } categoriesProblem)
                {
                    yield return new(Error, "config.invalid", categoriesProblem, NodeId: node.Id, Field: "categories"); // blank or too long: reported once, by the schema check
                }

                break;

            case NodeCatalog.AiExtract:
                // Connection key, model, source and limits are checked by the schema; whether the connection exists is not checked here; the trigger by ExtractSourceProblem.
                if (c.TryGetProperty("resultName", out var extractResult) && extractResult.ValueKind == JsonValueKind.String && extractResult.GetString() == "iteration")
                {
                    yield return new(Error, "config.invalid", "'iteration' is reserved for For each loops; choose another result name.", NodeId: node.Id, Field: "resultName");
                }

                var extractFields = c.TryGetProperty("fields", out var extractFieldsElement) && extractFieldsElement.ValueKind == JsonValueKind.String ? extractFieldsElement.GetString()! : "";
                if (extractFields.Trim().Length > 0 && extractFields.Length <= Executions.ExtractFieldsStep.MaxFieldsText
                    && Executions.ExtractFieldsStep.ParseFields(extractFields).Problem is { } fieldsProblem)
                {
                    yield return new(Error, "config.invalid", fieldsProblem, NodeId: node.Id, Field: "fields"); // blank or too long: reported once, by the schema check
                }

                break;

            case NodeCatalog.WaitEvent:
                // ADR 0036: only a simulated step (also one saved before, without a mode) takes the path in Preview outcome.
                if (Executions.WaitEventStep.Mode(c) == Executions.WaitEventStep.ModeSimulated
                    && !(c.TryGetProperty("preview", out var waitPreview) && waitPreview.ValueKind == JsonValueKind.String && waitPreview.GetString()!.Length > 0))
                {
                    yield return new(Error, "config.invalid", "Choose the path a simulated wait takes, or set Wait to For real.", NodeId: node.Id, Field: "preview");
                }

                break;

            case NodeCatalog.Deduplicate:
                // ADR 0033: only a simulated step (also one saved before, without a mode) takes the path in Preview outcome.
                if (Executions.DeduplicateStep.Mode(c) == Executions.DeduplicateStep.ModeSimulated
                    && !(c.TryGetProperty("preview", out var dedupPreview) && dedupPreview.ValueKind == JsonValueKind.String && dedupPreview.GetString()!.Length > 0))
                {
                    yield return new(Error, "config.invalid", "Choose the path a simulated check takes, or set Check to For real.", NodeId: node.Id, Field: "preview");
                }

                break;

            case NodeCatalog.LookupEnrich:
                foreach (var issue in LookupRules(node, c))
                {
                    yield return issue;
                }

                break;

            case NodeCatalog.FetchApi:
                // Connection key shape, resultName pattern and the limits are checked by the schema; whether the connection exists is not checked here.
                if (c.TryGetProperty("resultName", out var fetchResult) && fetchResult.ValueKind == JsonValueKind.String && fetchResult.GetString() == "iteration")
                {
                    yield return new(Error, "config.invalid", "'iteration' is reserved for For each loops; choose another result name.", NodeId: node.Id, Field: "resultName");
                }

                var fetchPath = c.TryGetProperty("path", out var fetchPathElement) && fetchPathElement.ValueKind == JsonValueKind.String ? fetchPathElement.GetString()! : "";
                if (fetchPath.Trim().Length > 0 && Executions.ApiPathTemplate.Validate(fetchPath) is { } pathProblem)
                {
                    yield return new(Error, "config.invalid", pathProblem, NodeId: node.Id, Field: "path"); // a blank path is reported once, by the schema check (it trims)
                }

                var fetchQuery = c.TryGetProperty("query", out var fetchQueryElement) && fetchQueryElement.ValueKind == JsonValueKind.String ? fetchQueryElement.GetString() : null;
                if (Executions.ApiFetchStep.ParseQuery(fetchQuery).Problem is { } queryProblem)
                {
                    yield return new(Error, "config.invalid", queryProblem, NodeId: node.Id, Field: "query");
                }

                break;

            case NodeCatalog.GetSharePointFile or NodeCatalog.GetAzureBlobFile or NodeCatalog.GetS3File:
                // ADR 0097, ADR 0098, ADR 0099. Whether the connection exists, allows reading and lists the site, container or bucket is checked by the Worker.
                if (Setting(c, "resultName") == "iteration")
                {
                    yield return new(Error, "config.invalid", "'iteration' is reserved for For each loops; choose another result name.", NodeId: node.Id, Field: "resultName");
                }

                foreach (var (field, message) in node.Type switch
                {
                    NodeCatalog.GetAzureBlobFile => AzureBlob.AzureBlobFileSettings.Parse(c).Problems(),
                    NodeCatalog.GetS3File => S3.S3FileSettings.Parse(c).Problems(),
                    _ => SharePoint.SharePointFileSettings.Parse(c).Problems(),
                })
                {
                    yield return new(Error, "config.invalid", message, NodeId: node.Id, Field: field);
                }

                break;

            case NodeCatalog.CallSoap:
                // ADR 0082. Required settings, lengths and patterns are checked by the schema; whether the connection exists (or allows sending) is not checked here.
                foreach (var (soapField, soapCode, soapMessage) in Executions.CallSoapStep.Check(c))
                {
                    yield return new(Error, soapCode, soapMessage, NodeId: node.Id, Field: soapField);
                }

                break;

            case NodeCatalog.SftpFolder:
                // ADR 0044. A simulated step (no connection) needs the host it describes; a real one takes the host from the connection and needs the
                // folders files move to. Whether the connection exists (or allows reading) is not checked here.
                if (Sftp.SftpInputSettings.Parse(c) is not { } sftpInput)
                {
                    if (Setting(c, "host").Length == 0)
                    {
                        yield return new(Error, "config.invalid", "Choose an SFTP connection, or type the host of a simulated step.", NodeId: node.Id, Field: "connection");
                    }

                    break;
                }

                foreach (var (field, message) in sftpInput.Problems())
                {
                    yield return new(Error, "config.invalid", message, NodeId: node.Id, Field: field);
                }

                if (RemotePollProblem(node) is { } sftpPoll)
                {
                    yield return sftpPoll;
                }

                break;

            case NodeCatalog.FtpsFolder:
                // ADR 0064: the rules of a connected SFTP folder input. The schema requires the connection; whether it exists is not checked here.
                if (Sftp.SftpInputSettings.Parse(c) is { } ftpsInput)
                {
                    foreach (var (field, message) in ftpsInput.Problems())
                    {
                        yield return new(Error, "config.invalid", message, NodeId: node.Id, Field: field);
                    }
                }

                if (RemotePollProblem(node) is { } ftpsPoll)
                {
                    yield return ftpsPoll;
                }

                break;

            case NodeCatalog.UploadSftp:
                // ADR 0040. Connection key shape, the folder pattern and the lengths are checked by the schema; whether the connection exists (or allows
                // uploads) is not checked here. A simulated step (no connection) needs the host it describes; a real one takes the host from the connection.
                if (!Executions.UploadSftpStep.IsReal(c))
                {
                    if (Executions.UploadSftpStep.Text(c, "host").Length == 0)
                    {
                        yield return new(Error, "config.invalid", "Choose an SFTP connection, or type the host of a simulated step.", NodeId: node.Id, Field: "connection");
                    }

                    break;
                }

                var sftpFolder = Executions.UploadSftpStep.Text(c, "folder");
                if (sftpFolder.Length > 0 && !Executions.UploadSftpStep.IsValidFolder(sftpFolder))
                {
                    yield return new(Error, "config.invalid", "The folder starts with / and has no empty, '.' or '..' part, such as /in/invoices.", NodeId: node.Id, Field: "folder");
                }

                if (Executions.UploadSftpStep.ValidateFileNameTemplate(Executions.UploadSftpStep.Text(c, "fileName")) is { } fileNameProblem)
                {
                    yield return new(Error, "config.invalid", fileNameProblem, NodeId: node.Id, Field: "fileName");
                }

                break;

            case NodeCatalog.UploadFtps:
                // ADR 0080. The schema requires the connection; whether it exists (or allows uploads) is not checked here.
                var ftpsUploadFolder = Executions.UploadSftpStep.Text(c, "folder");
                if (ftpsUploadFolder.Length > 0 && !Executions.UploadSftpStep.IsValidFolder(ftpsUploadFolder))
                {
                    yield return new(Error, "config.invalid", "The folder starts with / and has no empty, '.' or '..' part, such as /in/invoices.", NodeId: node.Id, Field: "folder");
                }

                if (Executions.UploadSftpStep.ValidateFileNameTemplate(Executions.UploadSftpStep.Text(c, "fileName")) is { } ftpsNameProblem)
                {
                    yield return new(Error, "config.invalid", ftpsNameProblem, NodeId: node.Id, Field: "fileName");
                }

                break;

            case NodeCatalog.SealPdf:
                if (Executions.SealPdfStep.ValidateReason(Executions.SealPdfStep.Reason(c)) is { } reasonProblem)
                {
                    yield return new(Error, "config.invalid", reasonProblem, NodeId: node.Id, Field: "reason");
                }

                break;

            case NodeCatalog.FolderOutput:
                // ADR 0059. The lengths and the key shape are checked by the schema; whether the location exists on the server is not checked here.
                if (!Executions.PrintQueues.IsValidKey(Executions.FolderOutputStep.Location(c)))
                {
                    yield return new(Error, "config.invalid", "Type the key of a folder location (lower-case letters, digits and hyphens), as the administrator configured it.", NodeId: node.Id, Field: "location");
                }

                if (!Executions.MetadataFileStep.IsValidSubFolder(Executions.FolderOutputStep.SubFolder(c)))
                {
                    yield return new(Error, "config.invalid", "The sub-folder is made of plain folder names such as invoices/2026: no '..', no name starting with '.' or '~'.", NodeId: node.Id, Field: "folder");
                }

                if (Executions.FolderOutputStep.ValidateFileNameTemplate(Executions.FolderOutputStep.Text(c, "fileName")) is { } folderNameProblem)
                {
                    yield return new(Error, "config.invalid", folderNameProblem, NodeId: node.Id, Field: "fileName");
                }

                break;

            case NodeCatalog.GenerateExcel:
                // ADR 0065. The shapes and lengths are checked by the schema.
                foreach (var (field, message) in Executions.GenerateExcelStep.Check(c))
                {
                    yield return new(Error, "config.invalid", message, NodeId: node.Id, Field: field);
                }

                break;

            case NodeCatalog.GenerateXml:
                // ADR 0073. The template and the optional schema are checked here; the issue codes are the ADR's.
                foreach (var (field, code, message) in Executions.GenerateXmlStep.Check(c))
                {
                    yield return new(Error, code, message, NodeId: node.Id, Field: field);
                }

                break;

            case NodeCatalog.GenerateText:
                // ADR 0076. The template (blocks, pieces, filters) and the combination of settings; the issue codes are the ADR's.
                foreach (var (field, code, message) in Executions.GenerateTextStep.Check(c))
                {
                    yield return new(Error, code, message, NodeId: node.Id, Field: field);
                }

                break;

            case NodeCatalog.GenerateCsv:
                // ADR 0075. The shapes and lengths are checked by the schema; the list, the columns and the combination of settings here.
                foreach (var (field, message) in Executions.GenerateCsvStep.Check(c))
                {
                    yield return new(Error, "config.invalid", message, NodeId: node.Id, Field: field);
                }

                break;

            case NodeCatalog.GenerateJson:
                // ADR 0074. The template (or data path) and the optional schema are checked here; the issue codes are the ADR's.
                foreach (var (field, code, message) in Executions.GenerateJsonStep.Check(c))
                {
                    yield return new(Error, code, message, NodeId: node.Id, Field: field);
                }

                break;

            case NodeCatalog.AppendExcel:
                foreach (var (field, message) in Executions.AppendExcelStep.Check(c))
                {
                    yield return new(Error, "config.invalid", message, NodeId: node.Id, Field: field);
                }

                break;

            case NodeCatalog.ProtectPdf:
                // ADR 0056. The shapes are checked by the schema; a data password must be built from at least one field.
                if (Executions.ProtectPdfStep.Mode(c) == Executions.ProtectPdfStep.FromData
                    && Executions.ProtectPdfStep.ValidateTemplate(Executions.ProtectPdfStep.Text(c, "passwordTemplate")) is { } passwordProblem)
                {
                    yield return new(Error, "protect.fixed_password", passwordProblem, NodeId: node.Id, Field: "passwordTemplate");
                }

                break;

            case NodeCatalog.WriteMetadata:
                // ADR 0046. The target, the lengths and the key shapes are checked by the schema; whether the connection or the location exists is not checked here.
                if (!Executions.MetadataFileStep.IsSftp(c) && !Executions.MetadataFileStep.IsFolder(c))
                {
                    yield return new(Error, "config.invalid", "Choose where to write the file: an SFTP server or a local folder.", NodeId: node.Id, Field: "target");
                    break;
                }

                if (Executions.MetadataFileStep.IsSftp(c))
                {
                    if (Executions.MetadataFileStep.Text(c, "connection").Length == 0)
                    {
                        yield return new(Error, "config.invalid", "Choose an SFTP connection.", NodeId: node.Id, Field: "connection");
                    }

                    if (!Executions.UploadSftpStep.IsValidFolder(Executions.MetadataFileStep.Text(c, "folder")))
                    {
                        yield return new(Error, "config.invalid", "The folder starts with / and has no empty, '.' or '..' part, such as /in/invoices.", NodeId: node.Id, Field: "folder");
                    }
                }
                else
                {
                    if (!Executions.PrintQueues.IsValidKey(Executions.MetadataFileStep.Text(c, "location")))
                    {
                        yield return new(Error, "config.invalid", "Type the key of a local location (lower-case letters, digits and hyphens), as the administrator configured it.", NodeId: node.Id, Field: "location");
                    }

                    if (!Executions.MetadataFileStep.IsValidSubFolder(Executions.MetadataFileStep.Text(c, "folder").Trim('/')))
                    {
                        yield return new(Error, "config.invalid", "The sub-folder is made of plain folder names such as invoices/2026: no '..', no name starting with '.' or '~'.", NodeId: node.Id, Field: "folder");
                    }
                }

                // Addendum 1: the file name's ending and the template follow the format; only the chosen format's template is checked.
                var metadataFormat = Executions.MetadataFileStep.Format(c);
                if (Executions.MetadataFileStep.ValidateFileNameTemplate(Executions.MetadataFileStep.Text(c, "fileName"), metadataFormat) is { } metadataNameProblem)
                {
                    yield return new(Error, "config.invalid", metadataNameProblem, NodeId: node.Id, Field: "fileName");
                }

                if (Executions.MetadataFileStep.ValidateTemplate(metadataFormat, Executions.MetadataFileStep.Template(c), Executions.MetadataFileStep.Separator(c)) is { } templateProblem)
                {
                    yield return new(Error, templateProblem.Code, templateProblem.Message, NodeId: node.Id, Field: Executions.MetadataFileStep.Formats.ContainsKey(metadataFormat) ? metadataFormat : "format");
                }

                break;

            case NodeCatalog.DeliverApi:
                // ADR 0041. Connection key shape, the result name pattern and the limits are checked by the schema; whether the connection exists (or allows
                // sending) is not checked here. A simulated step (no connection) needs the address it describes; a real one needs a path.
                if (!Executions.DeliverApiStep.IsReal(c))
                {
                    if (Executions.DeliverApiStep.Text(c, "url").Length == 0)
                    {
                        yield return new(Error, "config.invalid", "Choose an API connection, or type the endpoint URL of a simulated step.", NodeId: node.Id, Field: "connection");
                    }

                    break;
                }

                var deliverPath = Executions.DeliverApiStep.Text(c, "path");
                if (deliverPath.Length == 0)
                {
                    yield return new(Error, "config.invalid", "Type the path after the connection's base address, such as /documents.", NodeId: node.Id, Field: "path");
                }
                else if (Executions.ApiPathTemplate.Validate(deliverPath) is { } deliverPathProblem)
                {
                    yield return new(Error, "config.invalid", deliverPathProblem, NodeId: node.Id, Field: "path");
                }

                var deliverDataPath = Executions.DeliverApiStep.Text(c, "dataPath");
                if (deliverDataPath.Length > 0 && Executions.DeliverApiStep.SendsData(Executions.DeliverApiStep.Body(c)) && !Verso.Rendering.Binding.DataPath.IsValid(deliverDataPath))
                {
                    yield return new(Error, "config.invalid", "The data path isn't valid (such as invoice or invoice.lines).", NodeId: node.Id, Field: "dataPath");
                }

                if (Executions.DeliverApiStep.Body(c) == Executions.DeliverApiStep.BodyJson
                    && Executions.JsonDocumentTemplate.Parse(Executions.DeliverApiStep.Text(c, "json"), allowDocument: true).Problem is { } deliverJsonProblem)
                {
                    yield return new(Error, deliverJsonProblem.Code, deliverJsonProblem.Message, NodeId: node.Id, Field: "json");
                }

                if (Executions.DeliverApiStep.Body(c) == Executions.DeliverApiStep.BodyForm
                    && Executions.DeliverApiStep.ParseForm(Executions.DeliverApiStep.Text(c, "formFields")).Problem is { } deliverFormProblem)
                {
                    yield return new(Error, "config.invalid", deliverFormProblem, NodeId: node.Id, Field: "formFields");
                }

                if (Executions.DeliverApiStep.Text(c, "resultName") == "iteration")
                {
                    yield return new(Error, "config.invalid", "'iteration' is reserved for For each loops; choose another result name.", NodeId: node.Id, Field: "resultName");
                }

                break;

            case NodeCatalog.SendSms:
                // Connection key shape and the lengths are checked by the schema; whether the connection exists (or allows sending) is not checked here.
                var smsTo = c.TryGetProperty("to", out var smsToElement) && smsToElement.ValueKind == JsonValueKind.String ? smsToElement.GetString()! : "";
                if (smsTo.Trim().Length > 0 && smsTo.Length <= Executions.SmsTemplates.MaxToLength && Executions.SmsTemplates.ValidateTo(smsTo) is { } toProblem2)
                {
                    yield return new(Error, "config.invalid", toProblem2, NodeId: node.Id, Field: "to"); // a blank or too long number is reported once, by the schema check (it trims and checks the length)
                }

                var smsText = c.TryGetProperty("text", out var smsTextElement) && smsTextElement.ValueKind == JsonValueKind.String ? smsTextElement.GetString()! : "";
                if (smsText.Trim().Length > 0 && smsText.Length <= Verso.Application.Connections.SmsRules.MaxTextLength && Executions.SmsTemplates.ValidateText(smsText) is { } textProblem)
                {
                    yield return new(Error, "config.invalid", textProblem, NodeId: node.Id, Field: "text");
                }

                break;

            case NodeCatalog.WriteDatabase:
                var writeSql = c.TryGetProperty("sql", out var writeSqlElement) && writeSqlElement.ValueKind == JsonValueKind.String ? writeSqlElement.GetString()! : "";
                if (writeSql.Trim().Length == 0)
                {
                    break; // reported once by the schema check (it trims)
                }

                var writeCheck = Executions.SqlGuard.CheckWrite(writeSql);
                foreach (var issue in SqlStatementRules(node, writeCheck.Ok, writeCheck.Message, writeCheck.Parameters, "statement"))
                {
                    yield return issue;
                }

                break;

            case NodeCatalog.CallProcedure:
                // ADR 0039: the name (also checked again by the Worker before any connection), the result name of a procedure that reads, and the parameter lines.
                // Whether the connection exists, allows procedures or is a supported database is checked when the step runs (like the other database steps).
                var procedureName = c.TryGetProperty("procedure", out var procedureElement) && procedureElement.ValueKind == JsonValueKind.String ? procedureElement.GetString()! : "";
                if (procedureName.Trim().Length > 0 && Executions.StoredProcedureStep.CheckName(procedureName) is { } badName)
                {
                    yield return new(Error, "config.invalid", badName.Message, NodeId: node.Id, Field: "procedure");
                }

                if (!Executions.StoredProcedureStep.ChangesData(c))
                {
                    var procedureResult = c.TryGetProperty("resultName", out var procedureResultElement) && procedureResultElement.ValueKind == JsonValueKind.String ? procedureResultElement.GetString()!.Trim() : "";
                    if (procedureResult.Length == 0)
                    {
                        yield return new(Error, "config.invalid", "Name the field the procedure's result is stored in.", NodeId: node.Id, Field: "resultName");
                    }
                    else if (procedureResult == "iteration")
                    {
                        yield return new(Error, "config.invalid", "'iteration' is reserved for For each loops; choose another result name.", NodeId: node.Id, Field: "resultName");
                    }
                }

                var (_, procedureParameterProblem) = Executions.DatabaseQueryStep.ParseParameters(
                    c.TryGetProperty("parameters", out var procedureParameters) && procedureParameters.ValueKind == JsonValueKind.String ? procedureParameters.GetString() : "");
                if (procedureParameterProblem is not null)
                {
                    yield return new(Error, "config.invalid", procedureParameterProblem, NodeId: node.Id, Field: "parameters");
                }

                break;

            case NodeCatalog.AssemblePack:
                // ADR 0035: the example file list belongs to a simulated step (also one saved before, without a mode); a real one packs the run's documents.
                var packSimulated = Executions.AssemblePackStep.Mode(c) == Executions.AssemblePackStep.ModeSimulated;
                var packFiles = (packSimulated && c.TryGetProperty("files", out var filesElement) && filesElement.ValueKind == JsonValueKind.String ? filesElement.GetString()! : "")
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (packSimulated && packFiles.Length == 0)
                {
                    yield return new(Error, "config.invalid", "List the example files of a simulated pack, or set Assemble to For real.", NodeId: node.Id, Field: "files");
                }
                else if (packFiles.Length > NodeCatalog.MaxPackFiles)
                {
                    yield return new(Error, "config.invalid", $"A pack lists at most {NodeCatalog.MaxPackFiles} files.", NodeId: node.Id, Field: "files");
                }
                else if (packFiles.FirstOrDefault(f => !NodeCatalog.IsPlainFileName(f)) is { } badFile)
                {
                    yield return new(Error, "config.invalid", $"'{badFile}' isn't a plain file name; list one file name per line, with no folders.", NodeId: node.Id, Field: "files");
                }

                var packFormat = c.TryGetProperty("format", out var formatElement) && formatElement.ValueKind == JsonValueKind.String ? formatElement.GetString()! : "";
                var packName = c.TryGetProperty("filename", out var nameElement) && nameElement.ValueKind == JsonValueKind.String ? nameElement.GetString()!.Trim() : "";
                if (packName.Length > 0 && NodeCatalog.PackFormats.ContainsKey(packFormat) && !packName.EndsWith("." + packFormat, StringComparison.OrdinalIgnoreCase))
                {
                    yield return new(Error, "config.invalid", $"The output file name must end in .{packFormat}.", NodeId: node.Id, Field: "filename");
                }

                break;

            case NodeCatalog.RequestSignature:
                if (!Executions.RequestSignatureStep.IsReal(c))
                {
                    // Simulated (every step saved before ADR 0042): its own settings are required, as they were.
                    foreach (var (field, label) in new[] { ("conn", "the signing provider"), ("document", "the document reference"), ("signers", "the signer emails") })
                    {
                        if (Executions.RequestSignatureStep.Text(c, field).Trim().Length == 0)
                        {
                            yield return new(Error, "config.invalid", $"Enter {label}, or pick an e-signature connection.", NodeId: node.Id, Field: field);
                        }
                    }

                    var signers = Executions.RequestSignatureStep.Text(c, "signers").Trim();
                    if (signers.Length > 0 && Executions.EmailAddresses.Parse(signers).Problem is { } signersProblem)
                    {
                        yield return new(Error, "config.invalid", signersProblem, NodeId: node.Id, Field: "signers");
                    }

                    break;
                }

                if (Executions.RequestSignatureStep.ValidateRecipients(Executions.RequestSignatureStep.Text(c, "recipients")) is { } recipientsProblem)
                {
                    yield return new(Error, "config.invalid", recipientsProblem, NodeId: node.Id, Field: "recipients");
                }

                if (Executions.RequestSignatureStep.ValidateText(Executions.RequestSignatureStep.Text(c, "subject"), "subject", Executions.RequestSignatureStep.MaxSubjectTemplateLength, required: true) is { } subjectProblem)
                {
                    yield return new(Error, "config.invalid", subjectProblem, NodeId: node.Id, Field: "subject");
                }

                if (Executions.RequestSignatureStep.ValidateText(Executions.RequestSignatureStep.Text(c, "message"), "message", Executions.RequestSignatureStep.MaxMessageLength, required: false) is { } messageProblem)
                {
                    yield return new(Error, "config.invalid", messageProblem, NodeId: node.Id, Field: "message");
                }

                if (Executions.RequestSignatureStep.ValidateAnchor(Executions.RequestSignatureStep.Text(c, "anchor").Trim()) is { } anchorProblem)
                {
                    yield return new(Error, "config.invalid", anchorProblem, NodeId: node.Id, Field: "anchor");
                }

                break;

            case NodeCatalog.GenerateEmail:
                foreach (var (field, message) in Executions.GenerateEmailStep.Missing(c))
                {
                    yield return new(Error, "config.required", message, NodeId: node.Id, Field: field);
                }

                if (Executions.GenerateEmailStep.FromTemplate(c))
                {
                    foreach (var issue in TemplateChoice(node, templates, TemplateKind.Email))
                    {
                        yield return issue;
                    }

                    break;
                }

                string EmailText(string name) => c.TryGetProperty(name, out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()!.Trim() : "";
                var buttonLabel = EmailText("buttonLabel");
                var buttonUrl = EmailText("buttonUrl");
                if ((buttonLabel.Length == 0) != (buttonUrl.Length == 0))
                {
                    yield return new(Error, "config.invalid", "Set both the button label and the button link, or leave both empty.", NodeId: node.Id, Field: buttonLabel.Length == 0 ? "buttonLabel" : "buttonUrl");
                }
                else if (buttonUrl.Length > 0 && !buttonUrl.Contains("{{", StringComparison.Ordinal)
                         && !(Uri.TryCreate(buttonUrl, UriKind.Absolute, out var link) && link.Scheme is "http" or "https" or "mailto"))
                {
                    yield return new(Error, "config.invalid", "The button link must be a full http, https or mailto address.", NodeId: node.Id, Field: "buttonUrl");
                }

                break;

            case NodeCatalog.GeneratePdf:
            case NodeCatalog.GenerateDocx:
                foreach (var issue in TemplateChoice(node, templates, TemplateKind.Document))
                {
                    yield return issue;
                }

                break;
        }
    }

    /// <summary>The template and version a step names: they exist, are published and are of the kind the step renders (ADR 0079). The shapes are checked by the schema.</summary>
    private static IEnumerable<WorkflowIssueDto> TemplateChoice(WorkflowNode node, IReadOnlyDictionary<Guid, TemplateRef> templates, TemplateKind kind)
    {
        if (!Guid.TryParse(Setting(node.Config, "templateId"), out var templateId))
        {
            yield break; // reported as missing or invalid
        }

        if (!templates.TryGetValue(templateId, out var template))
        {
            yield return new(Error, "template.not_found", "The selected template no longer exists.", NodeId: node.Id, Field: "templateId");
            yield break;
        }

        if (template.Kind != kind)
        {
            yield return new(Error, "template.wrong_kind", kind == TemplateKind.Email
                ? $"'{template.Name}' is a document template. Choose an email template."
                : $"'{template.Name}' is an email template. Choose a document template, or use Generate HTML email.", NodeId: node.Id, Field: "templateId");
            yield break;
        }

        var version = Setting(node.Config, "templateVersion");
        if (version == NodeCatalog.LatestPublished)
        {
            if (template.PublishedVersions.Count == 0)
            {
                yield return new(Error, "template.not_published",
                    $"'{template.Name}' has no published version yet. Publish the template first; drafts can't be used in workflows.",
                    NodeId: node.Id, Field: "templateVersion");
            }
        }
        else if (int.TryParse(version, out var number) && !template.PublishedVersions.Contains(number))
        {
            yield return new(Error, "template.not_published", $"'{template.Name}' has no published version {number}.", NodeId: node.Id, Field: "templateVersion");
        }
    }

    /// <summary>The SQL-text, parameter and placeholder rules shared by Query database and Write to database; only the guard result and the noun differ.</summary>
    /// <summary>
    /// A Database query input with a connection (ADR 0025): one SELECT without parameters, a key column, a schedule this Worker can evaluate.
    /// The connection key shape and the ranges are checked by the schema; whether the connection exists is not checked here (like the Query database step).
    /// </summary>
    /// <summary>An SFTP or FTPS folder input set to a custom check interval needs its milliseconds, as the Folder input does.</summary>
    private static WorkflowIssueDto? RemotePollProblem(WorkflowNode node, int minimum = Sftp.SftpInputSettings.MinCustomPollMs) =>
        node.Config.ValueKind == JsonValueKind.Object
        && node.Config.TryGetProperty("poll", out var poll) && poll.ValueKind == JsonValueKind.String && poll.GetString() == Ingestion.FolderPaths.CustomInterval
        && !(node.Config.TryGetProperty("pollMs", out var ms) && ms.ValueKind == JsonValueKind.Number)
            ? new(Error, "config.required", $"Type the check interval in milliseconds ({minimum} to {Ingestion.FolderPaths.MaxCustomIntervalMs}).", NodeId: node.Id, Field: "pollMs")
            : null;

    private static IEnumerable<WorkflowIssueDto> DatabaseInputRules(WorkflowNode node)
    {
        var settings = Ingestion.DatabaseInputSettings.Parse(node.Config)!;
        if (settings.Sql.Length == 0)
        {
            yield return new(Error, "config.required", "Type the SELECT the Worker runs on the schedule.", NodeId: node.Id, Field: "sql");
        }
        else
        {
            var check = Executions.SqlGuard.Check(settings.Sql);
            if (!check.Ok)
            {
                yield return new(Error, "config.invalid", check.Message ?? "The query isn't allowed.", NodeId: node.Id, Field: "sql");
            }
            else if (check.Parameters.Count > 0)
            {
                yield return new(Error, "config.invalid",
                    $"This query runs on a schedule, before any run data exists, so it can't use @parameters (found @{check.Parameters[0]}).", NodeId: node.Id, Field: "sql");
            }
        }

        if (settings.KeyColumn.Length == 0)
        {
            yield return new(Error, "config.required", "Name the key column: the column whose value identifies a row, such as id.", NodeId: node.Id, Field: "keyColumn");
        }

        if (CronProblem(node, settings.Cron, settings.TimeZone) is { } schedule)
        {
            yield return schedule;
        }
    }

    /// <summary>An input's schedule: required, one the Worker can evaluate, and one that comes round.</summary>
    private static WorkflowIssueDto? CronProblem(WorkflowNode node, string cron, string timeZone)
    {
        if (cron.Length == 0)
        {
            return new(Error, "config.required", "Enter a cron schedule, such as */15 * * * * for every 15 minutes.", NodeId: node.Id, Field: "cron");
        }

        var parsed = Ingestion.CronSchedule.Parse(cron);
        return parsed.Problem is { } problem ? new(Error, "config.invalid", problem, NodeId: node.Id, Field: "cron")
            : Ingestion.CronSchedule.Zone(timeZone) is { } zone && parsed.Schedule!.Next(DateTimeOffset.UtcNow, zone) is null
                ? new(Error, "config.invalid", "This schedule never comes round (for example 31 February).", NodeId: node.Id, Field: "cron")
                : null;
    }

    /// <summary>
    /// An ERP connector with a connection (ADR 0096): a path the Worker may ask for, a filter and query lines without run data, key fields and a schedule.
    /// Whether the connection exists and allows reading is not checked here (as for the other steps with a connection).
    /// </summary>
    private static IEnumerable<WorkflowIssueDto> ErpInputRules(WorkflowNode node, Ingestion.ErpInputSettings settings)
    {
        if (settings.Path.Length == 0)
        {
            yield return new(Error, "config.required", "Enter the path of the records, starting with /.", NodeId: node.Id, Field: "path");
        }
        else if (settings.Path.Contains("{{", StringComparison.Ordinal))
        {
            yield return new(Error, "config.invalid", "The request is made before any run data exists, so the path can't use {{ }}.", NodeId: node.Id, Field: "path");
        }
        else if (Executions.ApiPathTemplate.Validate(settings.Path) is { } pathProblem)
        {
            yield return new(Error, "config.invalid", pathProblem, NodeId: node.Id, Field: "path");
        }

        var netSuite = settings.System == Ingestion.ErpInputSettings.NetSuite;
        var other = settings.System == Ingestion.ErpInputSettings.Other;
        if (!other && Ingestion.ErpRequestText.Problem(settings.Filter) is { } filterProblem)
        {
            yield return new(Error, "config.invalid", filterProblem, NodeId: node.Id, Field: "filter");
        }

        if (Ingestion.ErpRequestText.ParseQuery(settings.Query, settings.System).Problem is { } queryProblem)
        {
            yield return new(Error, "config.invalid", queryProblem, NodeId: node.Id, Field: "query");
        }

        if (other && settings.ListPath.Length > 0 && !DataPath.IsValid(settings.ListPath))
        {
            yield return new(Error, "config.invalid", "This isn't a valid path (such as data.invoices).", NodeId: node.Id, Field: "listPath");
        }

        if (!netSuite && settings.Keys.Count == 0)
        {
            yield return new(Error, "config.required", "Name the key field: the field that identifies a record, such as id.", NodeId: node.Id, Field: "keyFields");
        }
        else if (Ingestion.ErpRequestText.KeyFieldsProblem(settings.Keys) is { } keyProblem)
        {
            yield return new(Error, "config.invalid", keyProblem, NodeId: node.Id, Field: "keyFields");
        }

        if (CronProblem(node, settings.Cron, settings.TimeZone) is { } schedule)
        {
            yield return schedule;
        }
    }

    /// <summary>
    /// Deduplicate (ADR 0033): a real Current batch check compares the items of one run's For each loop; outside a loop a run has one item, so it
    /// never finds a duplicate. A warning, not an error: the workflow still runs.
    /// </summary>
    /// <summary>
    /// Wait for branches with 'Both paths' data' (ADR 0038): warns when both paths write the same data path (a different value there fails the run when the
    /// paths merge), and when both paths generate a document (only Branch B's continues after the join). Warnings, as two paths may write the same value.
    /// </summary>
    private static IEnumerable<WorkflowIssueDto> JoinWarnings(WorkflowNode join, IReadOnlyList<WorkflowNode> a, IReadOnlyList<WorkflowNode> b)
    {
        if (Executions.BranchMerge.Mode(join.Config) != Executions.BranchMerge.Merge)
        {
            yield break;
        }

        var writesA = a.SelectMany(Writes).Distinct(StringComparer.Ordinal).ToList();
        var shared = b.SelectMany(Writes).Distinct(StringComparer.Ordinal)
            .Where(pb => writesA.Any(pa => Overlaps(pa, pb)))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
        if (shared.Count > 0)
        {
            yield return new(Warning, "join.same_result",
                $"Both paths write {string.Join(", ", shared.Take(5).Select(p => $"'{p}'"))}{(shared.Count > 5 ? $" and {shared.Count - 5} more" : "")}. " +
                "If they write different values the run fails at this join; give the steps on the two paths different result names.",
                NodeId: join.Id);
        }

        static bool Document(WorkflowNode n) => NodeCatalog.ProducesDocument(n.Type) || EmailFileRules.FetchesPdf(n);
        if (a.Any(Document) && b.Any(Document))
        {
            yield return new(Warning, "join.two_documents",
                "Both paths generate a document. Only Branch B's document continues after the join; archive or send Branch A's on its own path.",
                NodeId: join.Id);
        }
    }

    /// <summary>The data paths a step writes (its result name, destination or target fields); empty for steps that don't change the data or are simulated.</summary>
    private static IEnumerable<string> Writes(WorkflowNode node)
    {
        var c = node.Config;
        if (c.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        IEnumerable<string> Rows(string list, string field) =>
            c.TryGetProperty(list, out var rows) && rows.ValueKind == JsonValueKind.Array
                ? rows.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.Object).Select(r => Setting(r, field))
                : [];

        var paths = node.Type switch
        {
            NodeCatalog.QueryDatabase or NodeCatalog.RunCommand or NodeCatalog.FetchApi or NodeCatalog.GetSharePointFile or NodeCatalog.GetAzureBlobFile or NodeCatalog.GetS3File or NodeCatalog.CallSoap or NodeCatalog.AiExtract or NodeCatalog.AiClassify or NodeCatalog.AiDraft or NodeCatalog.AiPrompt or NodeCatalog.AiCheck or NodeCatalog.RedactData => [Setting(c, "resultName")],
            NodeCatalog.WaitEvent when Executions.WaitEventStep.Mode(c) == Executions.WaitEventStep.ModeReal =>
                [Setting(c, "resultName") is { Length: > 0 } r ? r : Executions.WaitEventStep.DefaultResultName],
            NodeCatalog.LookupEnrich when Executions.LookupEnrichStep.Source(c) != Executions.LookupEnrichStep.SourceNone => [Setting(c, "destination")],
            NodeCatalog.DeliverApi when Executions.DeliverApiStep.IsReal(c) => [Setting(c, "resultName")],
            NodeCatalog.MapFields => Rows("rows", "to"),
            NodeCatalog.TransformData => Rows("rules", "target"),
            NodeCatalog.MergeData => [Setting(c, "into")],
            _ => Enumerable.Empty<string>(),
        };
        return paths.Where(p => p.Length > 0);
    }

    /// <summary>The same path, or one inside the other ('customer' and 'customer.name').</summary>
    private static bool Overlaps(string x, string y) =>
        x == y || x.StartsWith(y + ".", StringComparison.Ordinal) || y.StartsWith(x + ".", StringComparison.Ordinal);

    private static WorkflowIssueDto? DedupBatchOutsideLoop(WorkflowNode node, IReadOnlyList<LoopInfo> loops)
    {
        var c = node.Config;
        var batch = c.ValueKind == JsonValueKind.Object && c.TryGetProperty("scope", out var scope) && scope.ValueKind == JsonValueKind.String
            && scope.GetString() == Executions.DeduplicateStep.ScopeBatch;
        return Executions.DeduplicateStep.Mode(c) == Executions.DeduplicateStep.ModeReal && batch && !loops.Any(l => l.Body.Contains(node.Id))
            ? new(Warning, "dedup.batch_outside_loop",
                "This step isn't inside a For each loop, so Current batch never finds a duplicate. Put it in the loop, or choose Across runs.",
                NodeId: node.Id, Field: "scope")
            : null;
    }

    /// <summary>
    /// Lookup / enrich (ADR 0032): the settings the chosen source needs. The schema only checks shapes, because each source's settings are optional for
    /// the others. A step without a source (saved before ADR 0032) is simulated and needs its connection name, as before.
    /// </summary>
    private static IEnumerable<WorkflowIssueDto> LookupRules(WorkflowNode node, JsonElement c)
    {
        string Text(string name) => c.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
        WorkflowIssueDto Issue(string field, string message) => new(Error, "config.invalid", message, NodeId: node.Id, Field: field);

        switch (Executions.LookupEnrichStep.Source(c))
        {
            case Executions.LookupEnrichStep.SourceDatabase:
                if (Text("databaseConnection").Length == 0)
                {
                    yield return Issue("databaseConnection", "Choose the database connection to look the record up in.");
                }

                var table = Text("table");
                if (table.Length == 0)
                {
                    yield return Issue("table", "Type the table or view to look the record up in.");
                }
                else if (Executions.LookupEnrichStep.ValidateTable(table) is { } tableProblem)
                {
                    yield return Issue("table", tableProblem);
                }

                var matchColumn = Text("matchColumn");
                if (matchColumn.Length == 0)
                {
                    yield return Issue("matchColumn", "Type the column that must equal the lookup key.");
                }
                else if (Executions.LookupEnrichStep.ValidateColumn(matchColumn) is { } columnProblem)
                {
                    yield return Issue("matchColumn", columnProblem);
                }

                if (Executions.LookupEnrichStep.ParseColumns(Text("columns")).Problem is { } columnsProblem)
                {
                    yield return Issue("columns", columnsProblem);
                }

                break;

            case Executions.LookupEnrichStep.SourceApi:
                if (Text("apiConnection").Length == 0)
                {
                    yield return Issue("apiConnection", "Choose the API connection to look the record up through.");
                }

                var path = Text("path");
                if (path.Length == 0)
                {
                    yield return Issue("path", "Type the path to read, such as /customers/{{customer.id}}.");
                }
                else if (Executions.ApiPathTemplate.Validate(path) is { } pathProblem)
                {
                    yield return Issue("path", pathProblem);
                }

                break;

            case Executions.LookupEnrichStep.SourceSharePoint:
                foreach (var (field, message) in SharePoint.SharePointLookupSettings.Parse(c).Problems())
                {
                    yield return Issue(field, message);
                }

                break;

            default:
                if (Text("conn").Length == 0)
                {
                    yield return Issue("conn", "Type the name of the connection this simulated step describes, or choose where to look the record up.");
                }

                break;
        }
    }

    private static IEnumerable<WorkflowIssueDto> SqlStatementRules(WorkflowNode node, bool ok, string? guardMessage, IReadOnlyList<string> placeholders, string noun)
    {
        if (!ok)
        {
            yield return new(Error, "config.invalid", guardMessage ?? $"The {noun} isn't allowed.", NodeId: node.Id, Field: "sql");
            yield break;
        }

        var (mappings, mappingProblem) = Executions.DatabaseQueryStep.ParseParameters(
            node.Config.TryGetProperty("parameters", out var parametersElement) && parametersElement.ValueKind == JsonValueKind.String ? parametersElement.GetString() : "");
        if (mappingProblem is not null)
        {
            yield return new(Error, "config.invalid", mappingProblem, NodeId: node.Id, Field: "parameters");
            yield break;
        }

        foreach (var placeholder in placeholders.Where(p => !mappings.Any(m => m.Name == p)))
        {
            yield return new(Error, "config.invalid", $"The {noun} uses @{placeholder} but no parameter line maps it. Add '{placeholder} = data.path'.", NodeId: node.Id, Field: "parameters");
        }

        foreach (var (mappedName, _) in mappings.Where(m => !placeholders.Contains(m.Name)))
        {
            yield return new(Error, "config.invalid", $"Parameter '{mappedName}' isn't used: the {noun} has no @{mappedName}.", NodeId: node.Id, Field: "parameters");
        }
    }

    /// <summary>Generate Excel from a template (ADR 0078): one is chosen, exists and is active.</summary>
    private static IEnumerable<WorkflowIssueDto> ExcelTemplateRules(WorkflowNode node, IReadOnlyDictionary<string, bool> templates)
    {
        if (!Executions.GenerateExcelStep.FromTemplate(node.Config))
        {
            yield break;
        }

        var key = Executions.GenerateExcelStep.Template(node.Config);
        if (key.Length == 0)
        {
            yield return new(Error, "config.required", "Choose an Excel template.", NodeId: node.Id, Field: "template");
        }
        else if (!templates.TryGetValue(key, out var active))
        {
            yield return new(Error, "excel.template_unknown", $"There is no Excel template '{key}'. An administrator can add it in Configuration, Excel templates.", NodeId: node.Id, Field: "template");
        }
        else if (!active)
        {
            yield return new(Error, "excel.template_inactive", $"The Excel template '{key}' is deactivated. Choose another one.", NodeId: node.Id, Field: "template");
        }
    }

    /// <summary>Run command (ADR 0052): the shared command exists and is active, the step gives exactly the values it needs, and the result name is free.</summary>
    private static IEnumerable<WorkflowIssueDto> CommandRules(WorkflowNode node, IReadOnlyDictionary<string, DatabaseCommandRef> commands)
    {
        if (node.Config.ValueKind == JsonValueKind.Object && Setting(node.Config, "resultName") == "iteration")
        {
            yield return new(Error, "config.invalid", "'iteration' is reserved for For each loops; choose another result name.", NodeId: node.Id, Field: "resultName");
        }

        var key = Executions.RunCommandStep.Command(node.Config);
        if (key.Length == 0)
        {
            yield break; // the schema check reports that it is required
        }

        if (!commands.TryGetValue(key, out var command))
        {
            yield return new(Error, "command.unknown", $"There is no database command '{key}'. An administrator can add it in Configuration, Database commands.", NodeId: node.Id, Field: "command");
            yield break;
        }

        if (!command.IsActive)
        {
            yield return new(Error, "command.inactive", $"The database command '{key}' is deactivated. Choose another one.", NodeId: node.Id, Field: "command");
        }

        if (Executions.RunCommandStep.ParameterProblem(node.Config, command.Parameters) is { } problem)
        {
            yield return new(Error, "config.invalid", problem, NodeId: node.Id, Field: "parameters");
        }
    }

    /// <summary>
    /// Folder input: each of the three folders is a typed absolute path (shape checked here; the Worker validates it
    /// where it lives) or, in workflows saved before paths could be typed, an approved location with a subfolder that
    /// stays inside it. Processed and failed files must not land where the trigger scans (they would be picked up again).
    /// </summary>
    private static IEnumerable<WorkflowIssueDto> FolderRules(WorkflowNode node, IReadOnlyDictionary<string, FolderLocationRef> locations)
    {
        var c = node.Config;
        string Text(string name) => c.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";

        foreach (var (role, input, label, title) in new[]
                 {
                     ("source", true, "source", "Source folder"), ("processed", false, "processed files", "Processed files"), ("failed", false, "failed files", "Failed files"),
                 })
        {
            var path = Text(role + "Path");
            var key = Text(role + "Location");
            if (path.Length > 0)
            {
                if (Ingestion.FolderPaths.AbsolutePathProblem(path) is { } pathProblem)
                {
                    yield return new(Error, "folder.path_invalid", pathProblem, NodeId: node.Id, Field: role + "Path");
                }

                continue;
            }

            if (key.Length == 0)
            {
                yield return new(Error, "config.required", $"{title} is required: type the folder's path.", NodeId: node.Id, Field: role + "Path");
                continue;
            }

            // A workflow saved when folders were chosen from approved locations.
            if (!locations.TryGetValue(key, out var location))
            {
                yield return new(Error, "folder.location_unknown", $"'{key}' isn't an approved location. Type the folder's path instead.", NodeId: node.Id, Field: role + "Location");
            }
            else if (!location.Enabled)
            {
                yield return new(Error, "folder.location_disabled", $"'{location.Name}' is currently not available on the Worker. Type a path instead, or ask an administrator.", NodeId: node.Id, Field: role + "Location");
            }
            else if (input ? !location.Input : !location.Output)
            {
                yield return new(Error, "folder.location_purpose", $"'{location.Name}' isn't approved for {label}.", NodeId: node.Id, Field: role + "Location");
            }

            if (Ingestion.FolderPaths.SubfolderProblem(Ingestion.FolderPaths.NormalizeSubfolder(Text(role + "Subfolder"))) is { } problem)
            {
                yield return new(Error, "folder.subfolder_invalid", problem, NodeId: node.Id, Field: role + "Subfolder");
            }
        }

        if (Text("interval") == Ingestion.FolderPaths.CustomInterval && !(c.TryGetProperty("intervalMs", out var ms) && ms.ValueKind == JsonValueKind.Number))
        {
            yield return new(Error, "folder.interval_required",
                $"Type the scan interval in milliseconds ({Ingestion.FolderPaths.MinCustomIntervalMs} to {Ingestion.FolderPaths.MaxCustomIntervalMs}).", NodeId: node.Id, Field: "intervalMs");
        }

        var include = c.TryGetProperty("includeSubfolders", out var inc) && inc.ValueKind == JsonValueKind.True;
        const string Again = "Files moved here would be picked up again. Choose a folder outside the scanned folder";
        if (Ingestion.FolderInputSettings.Parse(c) is { } settings)
        {
            foreach (var (role, destination) in new[] { ("processed", settings.Processed), ("failed", settings.Failed) })
            {
                var typed = Text("sourcePath").Length > 0 && Text(role + "Path").Length > 0;
                var loops = typed
                    ? Ingestion.FolderPaths.PathWouldRescan(Text("sourcePath"), Text(role + "Path"), include)
                    : Ingestion.FolderPaths.WouldRescan(settings.Source, destination, include);
                if (loops)
                {
                    yield return new(Error, "folder.destination_scanned", Again + (include ? " (subfolders are included)." : "."),
                        NodeId: node.Id, Field: Text(role + "Path").Length > 0 ? role + "Path" : role + "Subfolder");
                }
            }
        }
    }

    private static int Count(JsonElement config, string name) =>
        config.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? a.GetArrayLength() : 0;
}
