using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Verso.Application.Connections;
using Verso.Application.Documents;
using Verso.Application.Templates;
using Verso.Application.Workflows;
using Verso.Domain.Audit;
using Verso.Domain.Documents;
using Verso.Domain.Executions;
using Verso.Domain.Ingestion;
using Verso.Rendering;
using Verso.Rendering.Binding;
using Verso.Rendering.Docx;
using Verso.Rendering.Email;
using Verso.Rendering.Html;
using Verso.Rendering.Layout;
using ExcelWorkbookWriter = Verso.Application.Ingestion.ExcelWorkbookWriter;

namespace Verso.Application.Executions;

/// <summary>
/// A step failure with a stable code. <see cref="Retryable"/> false: retrying can't help (e.g. a broken graph). <see cref="RetryAfter"/>: the least time to
/// wait before a retry, when the other side asked for one.
/// </summary>
public sealed class StepException(string code, string message, bool retryable, TimeSpan? retryAfter = null) : Exception(message)
{
    public string Code { get; } = code;
    public bool Retryable { get; } = retryable;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>
/// Runs an execution in the Worker (plan §6.2 steps 2–7). Walks the pinned workflow version from the trigger,
/// persisting each step before and after it runs, and follows the edge of the port the step chose. Steps that
/// already succeeded are not run again (their results are reused), so a re-delivered or retried job resumes at
/// the first unfinished step. Technical failures are retried by rescheduling the job (engine-owned retries;
/// Hangfire's own retry is off for this job); data problems end the run as Rejected.
/// </summary>
public sealed partial class ExecutionEngine(
    IVersoDbContext db, IPdfPrinter printer, IDocxWriter docx, IPdfCombiner combiner, IPdfProtector protector, IPdfPasswords passwords, Sealing.IPdfSeals seals, IEmailSender email, IPrintSpooler spooler, IDatabaseQuery query, IDatabaseWrite write, IApiFetch apiFetch, IApiDelivery apiDelivery, ISoapCall soap, IAiExtract aiExtract, ISmsSend sms, Sftp.ISftpUpload sftp, Ftps.IFtpsUpload ftps, IMetadataFolderWriter metadataFolder, Signatures.ISignatureSend signatures, Printing.IPrintDocuments printing, SharePoint.ISharePointFileFetch sharePoint, SharePoint.ISharePointLookup sharePointLookup, AzureBlob.IAzureBlobFileFetch azureBlob, S3.IS3FileFetch s3, IScriptRunner scripts, IDedupKeys dedup, IDocumentStore store, IExecutionJobs jobs, TimeProvider clock, ILogger<ExecutionEngine> logger, Forms.FormLinkSettings? formLinks = null)
{
    /// <summary>Attempts per step (plan §6.3), within one execution attempt.</summary>
    public const int MaxStepAttempts = 3;

    public const string ActorId = "verso.worker";
    public const string ActorName = "Verso Worker";

    /// <summary>How long a run may take (plan §6.3, assumption: 5 min). Exceeding it is a technical failure.</summary>
    public static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(5);

    /// <summary>The run's lock; renewed at every step, so it only runs out when a Worker died mid-run.</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(6);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The longest wait another system can ask for.</summary>
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromHours(24);

    /// <summary>Exponential backoff before attempt <paramref name="nextAttempt"/>: 5 s, then 10 s.</summary>
    public static TimeSpan RetryDelay(int nextAttempt) => TimeSpan.FromSeconds(5 * Math.Pow(2, Math.Max(0, nextAttempt - 2)));

    /// <summary>Set when the run's published workflow has a real Deduplicate step, so its keys are released when the run is over.</summary>
    private bool _usesDedup;

    /// <summary>The event recorded last and not saved yet; <see cref="SaveAsync"/> turns it into webhook messages when it is one webhooks send.</summary>
    private ExecutionEvent? _lastEvent;

    public async Task RunAsync(Guid executionId, CancellationToken ct)
    {
        try
        {
            await WalkAsync(executionId, ct);
        }
        finally
        {
            if (_usesDedup)
            {
                await ReleaseDedupKeysAsync(executionId); // re-reads the status; never throws (logs instead)
            }
        }
    }

    /// <summary>
    /// ADR 0033: a run that is over gives keys back. Rejected or Failed: all its keys, so corrected data can be submitted again (an operator retry of a
    /// Failed run claims them again on resume). Succeeded: its Current batch keys (they only count inside the run). The status is read again from the
    /// database, as the walk may have stopped without finishing (a retry scheduled, an approval, a lost lock). A failure here is logged: the Worker's
    /// hourly clean-up removes the same keys.
    /// </summary>
    private async Task ReleaseDedupKeysAsync(Guid executionId)
    {
        try
        {
            var status = await db.Executions.AsNoTracking().Where(e => e.Id == executionId).Select(e => e.Status).SingleAsync(CancellationToken.None);
            if (status is ExecutionStatus.Rejected or ExecutionStatus.Failed or ExecutionStatus.Succeeded)
            {
                await dedup.ReleaseAsync(executionId, batchOnly: status == ExecutionStatus.Succeeded, CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogDedupReleaseFailed(logger, executionId, ex);
        }
    }

    private async Task WalkAsync(Guid executionId, CancellationToken ct)
    {
        var execution = await db.Executions.Include(e => e.Steps).SingleOrDefaultAsync(e => e.Id == executionId, ct);
        if (execution is null)
        {
            return; // a job without a row does nothing
        }

        // Every log line of this run carries the execution and the correlation id it was submitted with (plan §7, M9).
        // Logs never contain payload values: only ids, step names, codes and sanitized messages.
        using var scope = logger.BeginScope(new Dictionary<string, object>
        {
            ["ExecutionId"] = execution.Id,
            ["CorrelationId"] = execution.CorrelationId,
            ["WorkflowKey"] = execution.WorkflowKey,
        });

        var wasQueued = execution.Status == ExecutionStatus.Queued;
        var now = clock.GetUtcNow();
        if (!execution.TryClaim(now, Lease))
        {
            return; // finished, or another run holds the lock (a duplicate delivery)
        }

        if (wasQueued)
        {
            Event(execution, ExecutionEventTypes.Started, now, data: new { attempt = execution.Attempt });
        }

        LogRunStarted(logger, execution.Id, execution.Attempt);

        if (!await SaveAsync(execution, ct))
        {
            return;
        }

        // A test run (ADR 0047) runs the definition copied onto it when it was started; every other run its pinned published version.
        // ADR 0049: a published version writes text with the format settings frozen on it; a test run with the settings in force now.
        // ADR 0051: likewise its JavaScript rules call the shared functions frozen on it; a test run's the current ones.
        string definition;
        FormatOptions formats;
        IReadOnlyList<ScriptFile>? library;
        IReadOnlyDictionary<string, Workflows.FrozenCommand> commands; // ADR 0052: likewise the shared database commands
        IReadOnlyDictionary<string, Workflows.FrozenExcelTemplate> excelTemplates; // ADR 0078: and the files of the Excel templates
        if (execution.TestDefinition is { } testDefinition)
        {
            definition = testDefinition;
            var workflowFormatKey = await db.Workflows.AsNoTracking().Where(w => w.Id == execution.WorkflowId).Select(w => w.FormatKey).SingleOrDefaultAsync(ct);
            formats = await Configuration.FormatSettingsService.ResolveAsync(db, workflowFormatKey, ct); // the format its workflow chose, as it is now (ADR 0053)
            library = (await Workflows.ScriptLibraryFreezer.CurrentAsync(db, ct))?.Files;
            var tested = WorkflowDefinitionParser.Parse(definition).Definition; // an invalid definition is reported just below
            commands = tested is null ? new Dictionary<string, Workflows.FrozenCommand>() : await Workflows.DatabaseCommandFreezer.CurrentAsync(db, tested, ct);
            excelTemplates = tested is null ? new Dictionary<string, Workflows.FrozenExcelTemplate>() : await Workflows.ExcelTemplateFreezer.CurrentAsync(db, tested, ct);
        }
        else
        {
            var version = await db.WorkflowVersions.AsNoTracking().Where(v => v.Id == execution.WorkflowVersionId).Select(v => new { v.Definition, v.Formats, v.Scripts, v.Commands, v.ExcelTemplates }).SingleAsync(ct);
            definition = version.Definition;
            formats = FormatOptions.OrDefault(version.Formats);
            library = Workflows.ScriptLibraryFreezer.Read(version.Scripts)?.Files;
            commands = Workflows.DatabaseCommandFreezer.Read(version.Commands);
            excelTemplates = Workflows.ExcelTemplateFreezer.Read(version.ExcelTemplates);
        }

        var plan = ExecutionPlan.Create(WorkflowDefinitionParser.Parse(definition).Definition
            ?? throw new InvalidOperationException($"The workflow definition of execution {execution.Id} is invalid."));
        // ADR 0033: decided by the workflow, not by what this job reached, so a run that ends before its Deduplicate step is restored still gives its keys back.
        // A test run claims no key (its Deduplicate steps are simulated), so it has none to give back.
        _usesDedup = !execution.IsTest && plan.Ordered.Any(n => n.Type == NodeCatalog.Deduplicate && DeduplicateStep.Mode(n.Config) == DeduplicateStep.ModeReal);
        using var input = JsonDocument.Parse(execution.InputPayload);
        var run = new Run(execution, plan, plan.StartOf(execution.Steps.Select(s => s.NodeId)), input.RootElement,
            JsonSerializer.Deserialize<Dictionary<string, Guid>>(execution.ResolvedTemplateVersions) ?? [], formats, library, commands) { ExcelTemplates = excelTemplates };

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RunTimeout);

        var node = run.Start;
        while (true)
        {
            var step = await StepAsync(run, node, timeout.Token, ct);
            if (step is null)
            {
                return; // retry scheduled, execution failed, or the lock was lost
            }

            var port = step.Port;
            if (node.Type == NodeCatalog.ForEach && port == ForEach.Each)
            {
                // The loop runs the steps after 'each' once per item; when the last item is done the run is over,
                // unless the 'done' output is connected (ADR 0061): its steps then run once, on the data from before the loop.
                if (!await RunLoopAsync(run, node, step.Step, timeout.Token, ct))
                {
                    return;
                }

                if (run.Plan.Next(node.Id, ForEach.Done) is { } afterAll)
                {
                    node = afterAll;
                    continue;
                }

                await FinishAsync(run, node, step, ct);
                return;
            }

            if (node.Type == NodeCatalog.ParallelBranches)
            {
                // Both paths run, A then B; the run is over when the second one ends (ADR 0009).
                if (!await RunBranchesAsync(run, node, timeout.Token, ct))
                {
                    return;
                }

                await FinishAsync(run, node, step, ct);
                return;
            }

            var next = port is null ? null : plan.Next(node.Id, port);
            if (next is null)
            {
                await FinishAsync(run, node, step, ct);
                return;
            }

            node = next;
        }
    }

    /// <summary>
    /// Runs the steps after a For each's <c>each</c> output once per item. An item ends where its path ends or returns to the For each.
    /// The first item that is rejected or fails ends the whole run (and no later item runs). False when the run ended or stopped.
    /// Items already done are found again by their step rows and skipped over, so a retried or redelivered run resumes in the right item.
    /// <para>
    /// Step rows are matched to items by position, and the list is rebuilt from the data on every resume (a Query database step before the loop reads again).
    /// When the loop contains a step that changes the outside world (<see cref="NodeCatalog.ChangesOutsideWorld"/>: Write to database, Send SMS), a list that changed would skip an item whose position already has a succeeded write, or write an item
    /// again at a later position. So before any item runs, the list is compared with the fingerprint the first pass recorded; on any difference (count, order or
    /// content) the run fails with <c>loop.items_changed</c> and nothing in the loop runs. A recorded result without a fingerprint can't be verified and fails the
    /// same way (only a run started before this check existed could have one, and write steps are newer than the check).
    /// </para>
    /// </summary>
    private async Task<bool> RunLoopAsync(Run run, Workflows.WorkflowNode forEach, ExecutionStep loopStep, CancellationToken timeoutToken, CancellationToken shutdown)
    {
        var items = ForEach.Items(forEach.Config, run.Data);
        if (LoopChangesOutsideWorld(run.Plan, forEach.Id) && RecordedFingerprint(loopStep) != ForEach.Fingerprint(run.Execution.Id, forEach.Id, items))
        {
            var before = RecordedCount(loopStep) is { } c ? c.ToString(System.Globalization.CultureInfo.InvariantCulture) : "an unknown number of";
            var changed = $"The list of step '{forEach.Title}' is not the same as when the run started ({before} item(s) then, {items.Count} now, or the same number in another order or with other content)";
            await FailRestoreAsync(run, forEach, loopStep, new StepException(
                "loop.items_changed",
                LoopContains(run.Plan, forEach.Id, NodeCatalog.WriteDatabase) || LoopContains(run.Plan, forEach.Id, NodeCatalog.CallProcedure)
                    ? changed + $", and the loop contains a {(LoopContains(run.Plan, forEach.Id, NodeCatalog.WriteDatabase) ? "Write to database" : "Call stored procedure")} step. " +
                      "The run can't continue: matching the list again could skip an item or write one twice. Writes already made for earlier items are kept and were not repeated; no later item ran. " +
                      "Check the database, then submit the data again if needed (a new run writes every item again)."
                    : LoopContains(run.Plan, forEach.Id, NodeCatalog.CallSoap)
                    ? changed + ", and the loop contains a Call SOAP service step that changes data. " +
                      "The run can't continue: matching the list again could skip an item or call the service twice for one. Calls already made for earlier items were not repeated; no later item ran. " +
                      "Check with the service, then submit the data again if needed (a new run calls it for every item again)."
                    : changed + ", and the loop contains a Send SMS step. " +
                      "The run can't continue: matching the list again could skip an item or send one twice. Messages already sent for earlier items were not sent again; no later item ran. " +
                      "Check the SMS provider's log, then submit the data again if needed (a new run sends every item again).",
                retryable: false));
            return false;
        }

        var baseData = run.Data;
        var first = run.Plan.Next(forEach.Id, ForEach.Each)
            ?? throw new StepException("foreach.not_connected", $"Step '{forEach.Title}' has no steps connected to repeat.", retryable: false);
        for (var i = 1; i <= items.Count; i++)
        {
            run.Iteration = i;
            run.Files = PathFiles.None;
            run.Data = ForEach.IterationData(forEach.Config, baseData, items[i - 1]);
            var current = first;
            while (true)
            {
                var step = await StepAsync(run, current, timeoutToken, shutdown);
                if (step is null)
                {
                    return false;
                }

                var next = step.Port is null ? null : run.Plan.Next(current.Id, step.Port);
                // A declined approval, a Lookup / enrich miss or failure, a Deduplicate failure or a print job that ended badly with a path connected continues down it; every other rejecting output ends the run.
                if (Rejects(current, step.Port) && (current.Type is not (NodeCatalog.ApprovalStep or NodeCatalog.LookupEnrich or NodeCatalog.Deduplicate or NodeCatalog.WaitEvent or NodeCatalog.RequestSignature or NodeCatalog.PrintDocument) || next is null))
                {
                    await FinishAsync(run, current, step, shutdown);
                    return false;
                }

                if (next is null || next.Id == forEach.Id)
                {
                    break; // this item is done
                }

                current = next;
            }
        }

        run.Iteration = 0;
        run.Files = PathFiles.None;
        run.Data = baseData;
        return true;
    }

    /// <summary>
    /// Runs the two paths of a Parallel branches step one after the other (ADR 0009), each from the data and document as they were at the fork.
    /// A path ends where its steps end. The first step that is rejected or fails ends the whole run (the other path doesn't run if it hadn't yet).
    /// Steps already done are found again by their rows and skipped over, so a retried or redelivered run resumes in the right path. False when the run ended or stopped.
    /// </summary>
    private async Task<bool> RunBranchesAsync(Run run, Workflows.WorkflowNode fork, CancellationToken timeoutToken, CancellationToken shutdown)
    {
        var baseData = run.Data;
        var baseFiles = run.Files;

        // Walks a path from its first step. Stops before a Wait for branches step when asked (the path has arrived at the join).
        // Ok false: the run ended or stopped.
        async Task<(bool Ok, Workflows.WorkflowNode? Join)> WalkAsync(Workflows.WorkflowNode? first, bool stopAtJoin)
        {
            var current = first;
            while (current is not null)
            {
                if (stopAtJoin && current.Type == NodeCatalog.WaitBranches)
                {
                    return (true, current);
                }

                var step = await StepAsync(run, current, timeoutToken, shutdown);
                if (step is null)
                {
                    return (false, null);
                }

                var next = step.Port is null ? null : run.Plan.Next(current.Id, step.Port);
                // A declined approval, a Lookup / enrich miss or failure or a Deduplicate failure with a path connected continues down it; every other rejecting output ends the run.
                if (Rejects(current, step.Port) && (current.Type is not (NodeCatalog.ApprovalStep or NodeCatalog.LookupEnrich or NodeCatalog.Deduplicate or NodeCatalog.WaitEvent or NodeCatalog.RequestSignature or NodeCatalog.PrintDocument) || next is null))
                {
                    await FinishAsync(run, current, step, shutdown);
                    return (false, null);
                }

                current = next;
            }

            return (true, null);
        }

        Workflows.WorkflowNode? join = null;
        var arrived = new List<(JsonElement Data, PathFiles Files)>();
        foreach (var path in Fanout.Paths)
        {
            run.Data = baseData;
            run.Files = baseFiles;
            var (ok, reached) = await WalkAsync(run.Plan.Next(fork.Id, path), stopAtJoin: true);
            if (!ok)
            {
                return false;
            }

            if (reached is not null)
            {
                join = reached;
                arrived.Add((run.Data, run.Files));
            }
        }

        if (join is not null && arrived.Count == Fanout.Paths.Count)
        {
            // Both paths arrived. With 'Branch B's data only' the join and what follows it run from the state the second path left (it ran last, ADR 0009);
            // with 'Both paths' data' from the merge of both (ADR 0038). The merge is done again on every resume: each path's state is rebuilt from its step rows.
            run.Join = JoinBranches(join, baseData, baseFiles.Current, (arrived[0].Data, arrived[0].Files.Current), (arrived[1].Data, arrived[1].Files.Current));
            if (run.Join.Data is { } merged)
            {
                run.Data = merged;
            }

            run.Files = run.Join.Mode == BranchMerge.Merge ? PathFiles.Join(baseFiles, arrived[0].Files, arrived[1].Files) : arrived[1].Files;
            return (await WalkAsync(join, stopAtJoin: false)).Ok;
        }

        run.Data = baseData;
        run.Files = baseFiles;
        return true;
    }

    /// <summary>The row of this node for the current item, and either its saved result (already succeeded) or the result of running it. Null: the run stopped.</summary>
    private async Task<StepResult?> StepAsync(Run run, Workflows.WorkflowNode node, CancellationToken timeoutToken, CancellationToken shutdown)
    {
        var known = run.Execution.Steps.Count;
        var step = run.Execution.StepFor(new PlannedStep(node.Id, node.Type, node.Title, run.Iteration), clock.GetUtcNow());
        if (run.Execution.Steps.Count > known)
        {
            db.ExecutionSteps.Add(step); // a row for a later item: its id is already set, so EF must be told it is new
        }

        if (step.Status == StepStatus.Succeeded)
        {
            try
            {
                await RestoreAsync(run, node, step, shutdown);
            }
            catch (StepException ex) when (node.Type is NodeCatalog.QueryDatabase or NodeCatalog.RunCommand or NodeCatalog.CallProcedure or NodeCatalog.FetchApi or NodeCatalog.GetSharePointFile or NodeCatalog.GetAzureBlobFile or NodeCatalog.GetS3File or NodeCatalog.LookupEnrich or NodeCatalog.Deduplicate or NodeCatalog.AiExtract or NodeCatalog.AiClassify or NodeCatalog.AiPrompt or NodeCatalog.AiCheck or NodeCatalog.RedactData or NodeCatalog.WaitBranches or NodeCatalog.DeliverApi or NodeCatalog.CallSoap or NodeCatalog.RequestSignature or NodeCatalog.ProtectPdf)
            {
                // A query read again (or an API fetched again) on resume can fail for reasons outside the run (the database is down, the row is gone). The step stays Succeeded
                // (it did succeed); the run fails technically, so an operator retry resumes here and reads again.
                await FailRestoreAsync(run, node, step, ex);
                return null;
            }

            return new StepResult(step.OutputPort, step);
        }

        if (TestRunStep.Simulates(run.Execution.IsTest, node.Type, node.Config))
        {
            // A test run (ADR 0047): the step sends, writes or waits for nothing, so it runs as an ordinary step (and may safely run again on resume).
            var simulated = await RunStepAsync(run, node, step, timeoutToken, shutdown);
            return simulated is null ? null : new StepResult(simulated.Port, step);
        }

        if (NodeCatalog.ChangesOutsideWorld(node.Type, node.Config) && step.Status == StepStatus.Running)
        {
            // A write (or an SMS) that an earlier run started and never recorded as finished (the Worker crashed, or stopped mid-step: see the shutdown catch in
            // RunStepAsync). It may or may not have happened, so the engine never sends it again: the run fails and a person decides (an operator retry runs it).
            await FailUnfinishedAsync(run, node, step);
            return null;
        }

        if (node.Type == NodeCatalog.ApprovalStep)
        {
            await RequestApprovalAsync(run, node, step, shutdown);
            return null; // the run stops until a person decides (the decision queues it again)
        }

        if (node.Type == NodeCatalog.WaitEvent && WaitEventStep.Mode(node.Config) == WaitEventStep.ModeReal)
        {
            if (step.Status == StepStatus.Waiting)
            {
                return null; // already waiting (a re-delivered job); the event or the timeout queues the run again
            }

            if (DataPath.TryResolve(run.Data, QuerySetting(node, "correlation").Trim(), out var keyValue) && WaitEventStep.KeyHash(keyValue) is { } keyHash)
            {
                await RequestEventAsync(run, node, step, keyHash, shutdown);
                return null; // the run stops until the event arrives or the wait times out (ADR 0036)
            }

            // An unusable key: the step runs as an ordinary step and takes 'failed' (see WaitEventKeyInvalid).
        }

        if (node.Type is NodeCatalog.RequestSignature or NodeCatalog.PrintDocument && step.Status == StepStatus.Waiting)
        {
            return null; // the envelope or print job was sent and the step waits (a re-delivered job); SignaturePolling (ADR 0042) or PrintJobPolling (ADR 0084) queues the run again
        }

        if (node.Type == NodeCatalog.HumanReviewStep)
        {
            try
            {
                await RequestReviewAsync(run, node, step, shutdown);
            }
            catch (StepException ex)
            {
                await FailRestoreAsync(run, node, step, ex); // nothing to review: the run fails with the step's code (an author's mistake, not retryable)
            }

            return null; // the run stops until a person reviews (the decision queues it again)
        }

        var outcome = await RunStepAsync(run, node, step, timeoutToken, shutdown);
        return outcome is null ? null : new StepResult(outcome.Port, step);
    }

    /// <summary>
    /// Parks the run at an Approval step: the step waits, the execution becomes AwaitingApproval and releases its lock.
    /// Nothing about the data is stored; the request holds who may decide and when it becomes overdue.
    /// </summary>
    private async Task RequestApprovalAsync(Run run, Workflows.WorkflowNode node, ExecutionStep step, CancellationToken shutdown)
    {
        var execution = run.Execution;
        if (step.Status == StepStatus.Waiting)
        {
            return; // already asked (a re-delivered job); nothing to do
        }

        var now = clock.GetUtcNow();
        var (approver, escalation) = Approval.Settings(node.Config);
        var dueAt = Approval.Escalations.TryGetValue(escalation, out var e) ? now + e.After : (DateTimeOffset?)null;
        step.Start(now);
        step.Wait(JsonSerializer.Serialize(new { approver, escalateAfter = escalation, requestedAt = now, dueAt }, Json));
        execution.AwaitApproval();
        Event(execution, ExecutionEventTypes.StepStarted, now, node.Id, Data(step, ("attempt", step.Attempt)));
        Event(execution, ExecutionEventTypes.ApprovalRequested, now, node.Id, Data(step, ("approver", approver), ("dueAt", dueAt)));
        db.AuditEntries.Add(AuditEntry.Record(
            ExecutionService.Actions.ApprovalRequested, ExecutionService.EntityType, execution.Id.ToString(), ActorId, ActorName, now,
            JsonSerializer.Serialize(new { nodeId = node.Id, step = node.Title, approver, iteration = run.Iteration }), execution.CorrelationId));
        await SaveAsync(execution, shutdown);
    }

    /// <summary>
    /// The values under <paramref name="field"/> that only the model read, from a picture (ADR 0090): as named by the Extract fields step that leads straight to
    /// this review. Null when no such step ran for this item.
    /// </summary>
    private static JsonArray? FromPicture(Run run, Workflows.WorkflowNode review, string field)
    {
        return FromStepBefore(run, review, n => n.Type == NodeCatalog.AiExtract && QuerySetting(n, "resultName") == field, "fromPicture");
    }

    /// <summary>The latest step of this type that fetched a file under this result name (ADR 0097, ADR 0098), for this item or before the loop; null when none did.</summary>
    private static ExecutionStep? FetchedFile(Run run, string nodeType, string resultName, int before = int.MaxValue) =>
        LatestStep(run, n => n.Type == nodeType && QuerySetting(n, "resultName").Trim() == resultName,
            s => s.OutputPort == FetchFileStep.Found && s.Sequence < before);

    /// <summary>The step that fetched the file the values under <paramref name="field"/> were read from; null when they came from something else.</summary>
    private static ExecutionStep? ReviewedFetchedFile(Run run, string field)
    {
        var reader = LatestStep(run, n => n.Type is NodeCatalog.AiExtract or NodeCatalog.AiClassify or NodeCatalog.AiPrompt && QuerySetting(n, "resultName") == field, _ => true);
        if (reader is null)
        {
            return null;
        }

        var node = run.Plan.Node(reader.NodeId);
        return ExtractFieldsStep.FetchedBy(QuerySetting(node, "source")) is { } by
            ? FetchedFile(run, by.NodeType, QuerySetting(node, by.Setting), reader.Sequence)
            : null;
    }

    private static ExecutionStep? LatestStep(Run run, Func<Workflows.WorkflowNode, bool> isNode, Func<ExecutionStep, bool> isStep)
    {
        var nodes = run.Plan.Ordered.Where(isNode).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        return run.Execution.Steps
            .Where(s => nodes.Contains(s.NodeId) && s.Status == StepStatus.Succeeded && (s.Iteration == run.Iteration || s.Iteration == 0) && isStep(s))
            .MaxBy(s => s.Sequence);
    }

    /// <summary>A list from the result of the step that leads straight to a review, for this item. Null when no such step ran.</summary>
    private static JsonArray? FromStepBefore(Run run, Workflows.WorkflowNode review, Func<Workflows.WorkflowNode, bool> isSource, string property)
    {
        var sources = run.Plan.Definition.Edges.Where(e => e.Target == review.Id).Select(e => run.Plan.Node(e.Source))
            .Where(isSource).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var step = run.Execution.Steps.FirstOrDefault(s => sources.Contains(s.NodeId) && s.Status == StepStatus.Succeeded && (s.Iteration == run.Iteration || s.Iteration == 0));
        if (step?.Result is null)
        {
            return null;
        }

        try
        {
            return (JsonNode.Parse(step.Result) as JsonObject)?[property]?.DeepClone() as JsonArray;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Parks the run at a Human review (ADR 0029), as an Approval does, with the values to review in the waiting request: the values under the step's field
    /// (plain values only), the reviewer role, the due time, the instructions, and whether the run has a document to show (a File upload or Email inbox
    /// trigger). Nothing to review is a <see cref="StepException"/> (<c>review.not_reviewable</c>). The audit records the field, never a value.
    /// </summary>
    private async Task RequestReviewAsync(Run run, Workflows.WorkflowNode node, ExecutionStep step, CancellationToken shutdown)
    {
        var execution = run.Execution;
        if (step.Status == StepStatus.Waiting)
        {
            return; // already asked (a re-delivered job); nothing to do
        }

        var field = QuerySetting(node, "field");
        var (values, problem) = HumanReview.Reviewable(run.Data, field);
        if (values is null)
        {
            throw new StepException("review.not_reviewable", problem!, retryable: false);
        }

        var now = clock.GetUtcNow();
        var config = node.Config;
        string Text(string name, string fallback) =>
            config.ValueKind == JsonValueKind.Object && config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : fallback;
        var reviewer = Text("reviewer", Approval.DefaultApprover);
        var escalation = Text("escalateAfter", Approval.DefaultEscalation);
        var instructions = Text("instructions", "").Trim();
        var dueAt = Approval.Escalations.TryGetValue(escalation, out var e) ? now + e.After : (DateTimeOffset?)null;
        var fetchedFile = ReviewedFetchedFile(run, field);
        var document = fetchedFile is not null || NodeCatalog.GivesUploadedFile(run.Start.Type) || run.Start.Type == NodeCatalog.EmailInbox
            || (run.Start.Type == NodeCatalog.FormSubmission && FormSubmissionStep.Fields(run.Start.Config).Any(f => f.Type == FormSubmissionStep.File));
        var request = new JsonObject
        {
            ["reviewer"] = reviewer, ["escalateAfter"] = escalation, ["requestedAt"] = now, ["dueAt"] = dueAt, ["field"] = field,
            ["instructions"] = instructions.Length > HumanReview.MaxInstructionsLength ? instructions[..HumanReview.MaxInstructionsLength] : instructions,
            ["attachment"] = Math.Clamp(QueryNumber(node, "attachment", 1), 1, ExtractFieldsStep.MaxAttachment), ["document"] = document, ["values"] = values,
        };
        if (fetchedFile is not null)
        {
            // ADR 0097, ADR 0098: the values were read from this file, so the reviewer sees it and not the file the run started with.
            request[FetchedStoredFile.ReviewKey] = new JsonObject { ["nodeId"] = fetchedFile.NodeId, ["iteration"] = fetchedFile.Iteration };
        }

        if (FromPicture(run, node, field) is { Count: > 0 } fromPicture)
        {
            request["fromPicture"] = fromPicture; // names only, so the review can mark them (ADR 0090)
        }

        if (FromStepBefore(run, node, n => n.Type == NodeCatalog.AiCheck, "findings") is { Count: > 0 } findings)
        {
            request["findings"] = findings; // shown above the values, and marked at their fields (ADR 0091)
        }

        if (run.Plan.Definition.Edges.Any(e => e.Target == node.Id && run.Plan.Node(e.Source).Type == NodeCatalog.RedactData))
        {
            request["maxTextLength"] = RedactDataStep.MaxReviewTextLength; // a masked letter is longer than an ordinary value (ADR 0094)
        }

        step.Start(now);
        step.Wait(request.ToJsonString());
        execution.AwaitApproval();
        Event(execution, ExecutionEventTypes.StepStarted, now, node.Id, Data(step, ("attempt", step.Attempt)));
        Event(execution, ExecutionEventTypes.ApprovalRequested, now, node.Id, Data(step, ("approver", reviewer), ("dueAt", dueAt), ("kind", "review")));
        db.AuditEntries.Add(AuditEntry.Record(
            ExecutionService.Actions.ReviewRequested, ExecutionService.EntityType, execution.Id.ToString(), ActorId, ActorName, now,
            JsonSerializer.Serialize(new { nodeId = node.Id, step = node.Title, reviewer, field, iteration = run.Iteration }), execution.CorrelationId));
        await SaveAsync(execution, shutdown);
    }

    /// <summary>
    /// Parks the run at a real Wait for event (ADR 0036), as an Approval does: the step waits, the execution becomes AwaitingApproval and releases its lock,
    /// and a wait row records the event name, the fingerprint of the key (never the value) and the due time. An arriving event or the timeout queues the run.
    /// </summary>
    private async Task RequestEventAsync(Run run, Workflows.WorkflowNode node, ExecutionStep step, string keyHash, CancellationToken shutdown)
    {
        var execution = run.Execution;
        var now = clock.GetUtcNow();
        var eventName = QuerySetting(node, "event").Trim();
        var timeout = QuerySetting(node, "timeout");
        var dueAt = now + WaitEventStep.MaxWait(timeout);
        step.Start(now);
        step.Wait(JsonSerializer.Serialize(new { mode = WaitEventStep.ModeReal, @event = eventName, timeout, requestedAt = now, dueAt }, Json));
        execution.AwaitApproval();
        db.EventWaits.Add(EventWait.Create(execution.WorkflowId, execution.Id, node.Id, run.Iteration, eventName, keyHash, now, dueAt));
        Event(execution, ExecutionEventTypes.StepStarted, now, node.Id, Data(step, ("attempt", step.Attempt)));
        Event(execution, ExecutionEventTypes.EventAwaited, now, node.Id, Data(step, ("event", eventName), ("dueAt", dueAt)));
        await SaveAsync(execution, shutdown);
    }

    /// <summary>
    /// A real Wait for event whose key is missing, null, a list, a group or text longer than an event may carry: 'failed', nothing awaited
    /// (unconnected: Rejected data.event_key_invalid).
    /// </summary>
    private static Outcome WaitEventKeyInvalid(Run run, Workflows.WorkflowNode node)
    {
        var path = QuerySetting(node, "correlation").Trim();
        var (code, message) = !DataPath.TryResolve(run.Data, path, out var value) || value.ValueKind == JsonValueKind.Null
            ? ("event.key_missing", $"The correlation key '{path}' is missing or null in the data.")
            : WaitEventStep.IsTooLong(value)
                ? ("event.key_too_long", $"The correlation key '{path}' is longer than {WaitEventStep.MaxKeyLength} characters; an event can't carry it, so the run could never be matched.")
                : ("event.key_invalid", $"The correlation key '{path}' holds {(value.ValueKind == JsonValueKind.Array ? "a list" : "a group of fields")}; only text, a number or true/false can be matched.");
        return new Outcome(WaitEventStep.Failed, new { mode = WaitEventStep.ModeReal, issues = new[] { new { code, message, field = path } } });
    }

    /// <summary>
    /// A Form submission step (ADR 0043). With fields, the submitted data must answer the form: every required answer present, every answer of its
    /// type; otherwise 'failed' (unconnected: Rejected data.form_invalid). The result holds the count of fields and the issues, never a value.
    /// Without fields (a step saved before ADR 0043) the data passes on as before.
    /// </summary>
    private async Task<Outcome> FormSubmissionAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var fields = FormSubmissionStep.Fields(node.Config);
        if (fields.Count == 0)
        {
            return new Outcome("out", null);
        }

        var issues = FormSubmissionStep.Check(run.Data, fields).ToList();
        var answers = issues.Count == 0 ? FormSubmissionStep.FileAnswers(run.Data, fields) : [];

        // ADR 0070: each file answer must name a form file of this workflow, staged by the person who sent the form, of a type and size its field takes,
        // and not taken by another run. Checked for every file before any is taken, so a data fault changes nothing.
        var execution = run.Execution;
        var uploads = new List<(FormFileAnswer Answer, Domain.Ingestion.Upload Upload)>();
        foreach (var answer in answers)
        {
            var upload = await db.Uploads.SingleOrDefaultAsync(u => u.Id == answer.UploadId, ct);
            var maxBytes = Uploads.UploadRules.MaxBytes(answer.Field.MaxSize, Uploads.UploadRules.DefaultCeilingBytes);
            if (upload is null || upload.Kind != Domain.Ingestion.UploadKind.FormFile || upload.WorkflowId != execution.WorkflowId
                || upload.UploadedBy != execution.SubmittedBy
                || !FormSubmissionStep.FileTypes(answer.Field).Any(t => t.Extension == upload.Extension) || upload.Size > maxBytes
                || uploads.Any(u => u.Upload.Id == upload.Id))
            {
                issues.Add(("form.answer_invalid", $"'{answer.Field.Label}' ({answer.Path}) must be a file uploaded for this form.", answer.Path));
                continue;
            }

            if (upload.ExecutionId is { } other && other != execution.Id)
            {
                throw FormFileUnavailable(node, answer);
            }

            uploads.Add((answer, upload));
        }

        if (issues.Count > 0)
        {
            return new Outcome(FormSubmissionStep.Failed, new { fields = fields.Count, issues = issues.Select(i => new { code = i.Code, message = i.Message, field = i.Field }) });
        }

        if (uploads.Count == 0)
        {
            return new Outcome("out", new { fields = fields.Count });
        }

        var root = JsonNode.Parse(run.Data.GetRawText())!;
        var position = 0;
        foreach (var (answer, upload) in uploads)
        {
            position++;
            if (upload.Status == Domain.Ingestion.UploadStatus.Expired)
            {
                throw FormFileUnavailable(node, answer);
            }

            var key = DocumentKeys.Staging(execution.Id, FormFileNode(node.Id, position), 0, upload.Extension);
            var stored = await store.ReadAsync(key, ct);
            if (stored is null || DocumentKeys.Sha256Hex(stored) != upload.Sha256)
            {
                if (upload.Content is not { } content)
                {
                    throw FormFileUnavailable(node, answer);
                }

                await store.WriteAsync(key, content, ct);
            }

            upload.TakeForForm(execution.Id, position); // saved with the step's success
            SetAt(root, answer.Path, new JsonObject
            {
                ["id"] = upload.Id.ToString(),
                ["fileName"] = upload.FileName,
                ["contentType"] = upload.ContentType,
                ["size"] = upload.Size,
                ["sha256"] = upload.Sha256,
            });
        }

        run.Data = JsonSerializer.Deserialize<JsonElement>(root.ToJsonString());
        return new Outcome("out", new { fields = fields.Count, files = uploads.Count });
    }

    /// <summary>
    /// Create form link (ADR 0071): one personal, one-use link for one customer to a workflow's customer form, kept in Verso's own database (only the token's
    /// hash), with the carried values for the form's run. The link (<c>{ url, expiresAt }</c>) is merged under the result name. A carried value the data can't
    /// give takes 'failed' (nothing is created). A resumed run finds the same link. A test run makes none: its URL ends in <c>test-link</c>.
    /// </summary>
    private async Task<Outcome> CreateFormLinkAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var (items, problem) = Forms.CreateFormLinkStep.ParseCarry(QuerySetting(node, "carry"));
        if (problem is not null)
        {
            throw new StepException("form_link.config", $"Step '{node.Title}': {problem}", retryable: false);
        }

        var (values, issues) = Forms.CreateFormLinkStep.ResolveCarry(items, run.Data);
        if (issues.Count == 0 && values.ToJsonString().Length > FormRequest.MaxCarriedLength)
        {
            issues.Add(("form_link.values_too_long", $"The carried values are longer than {FormRequest.MaxCarriedLength:N0} characters together.", ""));
        }

        if (issues.Count > 0)
        {
            return new Outcome(Forms.CreateFormLinkStep.Failed, new { issues = issues.Select(i => new { code = i.Code, message = i.Message, field = i.Field }) });
        }

        var resultName = Forms.CreateFormLinkStep.ResultName(node.Config);
        var workflowKey = QuerySetting(node, "workflow").Trim();
        var now = clock.GetUtcNow();
        var execution = run.Execution;
        if (execution.IsTest)
        {
            // ADR 0047: a test run makes no link anyone could open.
            var testUrl = Forms.FormLinks.Url(formLinks?.BaseUrl ?? "", Forms.FormLinks.TestToken) ?? "https://forms.example" + Forms.FormLinks.PagePath + Forms.FormLinks.TestToken;
            var testExpires = now.AddDays(Forms.CreateFormLinkStep.ExpiresDays(node.Config));
            run.Data = WithResult(run.Data, resultName, new JsonObject { ["url"] = testUrl, ["expiresAt"] = testExpires }, "form_link.data_not_object");
            return new Outcome(Forms.CreateFormLinkStep.Created, new { simulated = true, test = true, note = "Test run: no link was made.", workflow = workflowKey });
        }

        if (formLinks is null || !formLinks.Keys.IsConfigured || Forms.FormLinks.Url(formLinks.BaseUrl, "x") is null)
        {
            throw new StepException("form_link.not_configured",
                $"Step '{node.Title}' can't make a link: the Worker needs PublicForms:BaseUrl (an https address) and Secrets:MasterKey. Ask an administrator.", retryable: false);
        }

        var link = await db.FormRequests.SingleOrDefaultAsync(r => r.SourceExecutionId == execution.Id && r.SourceNodeId == node.Id && r.SourceIteration == run.Iteration, ct);
        if (link is null)
        {
            var target = await db.Workflows.AsNoTracking().Include(w => w.Versions).SingleOrDefaultAsync(w => w.Key == workflowKey, ct);
            if (target is null || !target.IsActive || target.LatestPublished is not { } version
                || FormRunStep.ReadCustomer(version.Definition) is null)
            {
                throw new StepException("form_link.target_invalid",
                    $"Step '{node.Title}' can't make a link: workflow '{workflowKey}' must be active and its latest published version must start with a Form submission step for customers that has fields.", retryable: false);
            }

            var id = Guid.CreateVersion7(now);
            link = FormRequest.Create(id, target.Id, target.Key, Forms.FormLinks.Hash(formLinks.Keys.Token(id)), values.ToJsonString(),
                execution.Id, node.Id, run.Iteration, now, now.AddDays(Forms.CreateFormLinkStep.ExpiresDays(node.Config)));
            db.FormRequests.Add(link); // saved with the step's success
            db.AuditEntries.Add(AuditEntry.Record(Forms.CreateFormLinkStep.FormLinkCreatedAction, ExecutionService.EntityType, execution.Id.ToString(), ActorId, ActorName, now,
                JsonSerializer.Serialize(new { requestId = id, workflowKey = target.Key, expiresAt = link.ExpiresAt }), execution.CorrelationId));
        }

        var url = Forms.FormLinks.Url(formLinks.BaseUrl, formLinks.Keys.Token(link.Id))!;
        run.Data = WithResult(run.Data, resultName, new JsonObject { ["url"] = url, ["expiresAt"] = link.ExpiresAt }, "form_link.data_not_object");
        return new Outcome(Forms.CreateFormLinkStep.Created, new { requestId = link.Id, workflow = link.WorkflowKey, expiresAt = link.ExpiresAt });
    }

    /// <summary>The staging name of a form's n-th file (ADR 0070): <c>{node}-f{n}</c>.</summary>
    internal static string FormFileNode(string nodeId, int position) => $"{nodeId}-f{position}";

    private static StepException FormFileUnavailable(Workflows.WorkflowNode node, FormFileAnswer answer) =>
        new("form.file_unavailable", $"Step '{node.Title}' can't take the file of '{answer.Field.Label}' ({answer.Path}): it is no longer available or another run took it. Send the form again.", retryable: false);

    /// <summary>Replaces the value at a path such as <c>holders[1].idScan</c> that <see cref="FormSubmissionStep.FileAnswers"/> found.</summary>
    private static void SetAt(JsonNode root, string path, JsonNode value)
    {
        var parts = path.Split('.');
        var current = root;
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var bracket = part.IndexOf('[', StringComparison.Ordinal);
            var name = bracket < 0 ? part : part[..bracket];
            var last = i == parts.Length - 1;
            if (bracket < 0)
            {
                if (last)
                {
                    current[name] = value;
                    return;
                }

                current = current[name]!;
            }
            else
            {
                var index = int.Parse(part[(bracket + 1)..^1], System.Globalization.CultureInfo.InvariantCulture);
                var list = current[name]!.AsArray();
                if (last)
                {
                    list[index] = value;
                    return;
                }

                current = list[index]!;
            }
        }
    }

    private sealed record StepResult(string? Port, ExecutionStep Step);

    /// <summary>Event data: the given values, plus the loop item when the step runs inside a For each.</summary>
    private static Dictionary<string, object?> Data(ExecutionStep step, params (string Key, object? Value)[] values)
    {
        var data = new Dictionary<string, object?>();
        foreach (var (key, value) in values)
        {
            data[key] = value;
        }

        if (step.Iteration > 0)
        {
            data["iteration"] = step.Iteration;
        }

        return data;
    }

    /// <summary>Whether a path ending at this step by this output ends the run as Rejected (see <see cref="FinishAsync"/>).</summary>
    private static bool Rejects(Workflows.WorkflowNode node, string? port) => RealWaitRejects(node, port) || (node.Type, port) is
        (NodeCatalog.Validate, "invalid") or (NodeCatalog.ParseContent, "failed") or (NodeCatalog.MapFields, "failed")
        or (NodeCatalog.TransformData, "failed") or (NodeCatalog.MergeData, "failed") or (NodeCatalog.GeneratePdf or NodeCatalog.GenerateDocx or NodeCatalog.GenerateEmail or NodeCatalog.CombinePdfs or NodeCatalog.SendEmail, "failed")
        or (NodeCatalog.QueryDatabase, "failed") or (NodeCatalog.RunCommand, RunCommandStep.Failed) or (NodeCatalog.WriteDatabase, "failed") or (NodeCatalog.CallProcedure, StoredProcedureStep.Failed) or (NodeCatalog.FetchApi, "failed") or (NodeCatalog.GetSharePointFile or NodeCatalog.GetAzureBlobFile or NodeCatalog.GetS3File, FetchFileStep.Failed) or (NodeCatalog.SendSms, "failed") or (NodeCatalog.EmailInbox, "failed")
        or (NodeCatalog.UploadSftp or NodeCatalog.UploadFtps, UploadSftpStep.Failed)
        or (NodeCatalog.WriteMetadata, MetadataFileStep.Failed)
        or (NodeCatalog.FolderOutput, FolderOutputStep.Failed)
        or (NodeCatalog.GenerateExcel, GenerateExcelStep.Failed)
        or (NodeCatalog.GenerateXml, GenerateXmlStep.Failed)
        or (NodeCatalog.GenerateJson, GenerateJsonStep.Failed)
        or (NodeCatalog.GenerateCsv, GenerateCsvStep.Failed)
        or (NodeCatalog.GenerateText, GenerateTextStep.Failed)
        or (NodeCatalog.AppendExcel, AppendExcelStep.Failed)
        or (NodeCatalog.DeliverApi, DeliverApiStep.Failed)
        or (NodeCatalog.CallSoap, CallSoapStep.Failed or CallSoapStep.Fault)
        or (NodeCatalog.RequestSignature, RequestSignatureStep.Failed or RequestSignatureStep.NotSigned)
        or (NodeCatalog.PrintDocument, PrintDocumentStep.Failed) // ends the run as Failed, not Rejected (FinishAsync)
        or (NodeCatalog.AiExtract, "failed" or "needs-review")
        or (NodeCatalog.AiClassify, ClassifyDocumentStep.Failed or ClassifyDocumentStep.Unsure)
        or (NodeCatalog.AiDraft, DraftTextStep.Failed)
        or (NodeCatalog.AiPrompt, AiPromptStep.Failed or AiPromptStep.NeedsReview)
        or (NodeCatalog.AiCheck, AiCheckStep.Failed)
        or (NodeCatalog.RedactData, RedactDataStep.Failed or RedactDataStep.NeedsReview)
        or (NodeCatalog.LookupEnrich, "failed" or "missing")
        or (NodeCatalog.Deduplicate, "failed")
        or (NodeCatalog.AssemblePack, "failed")
        or (NodeCatalog.ProtectPdf, ProtectPdfStep.Failed)
        or (NodeCatalog.ApprovalStep, Approval.Rejected)
        or (NodeCatalog.HumanReviewStep, HumanReview.Rejected);

    /// <summary>A real Wait for event (ADR 0036): an unusable key or a timeout ends the run as Rejected when its output is not connected; a simulated one never does.</summary>
    private static bool RealWaitRejects(Workflows.WorkflowNode node, string? port) =>
        node.Type == NodeCatalog.WaitEvent && port is WaitEventStep.Failed or WaitEventStep.TimedOut && WaitEventStep.Mode(node.Config) == WaitEventStep.ModeReal;

    /// <param name="Wait">
    /// Set by a step that sent something and now waits for the outside world (a real Request e-signature, ADR 0042): instead of succeeding, the step waits
    /// with <see cref="Result"/> as its request, the run is parked and this row is saved with it.
    /// </param>
    /// <param name="PrintWait">The same for a print job whose end the run waits for (ADR 0084).</param>
    private sealed record Outcome(string? Port, object? Result, Func<Task>? AfterSave = null, SignatureRequest? Wait = null, PrintJobWait? PrintWait = null);

    /// <summary>State of one run: the execution, its plan and data, and the document produced so far.</summary>
    private sealed class Run(Execution execution, ExecutionPlan plan, Workflows.WorkflowNode start, JsonElement data, IReadOnlyDictionary<string, Guid> templates, FormatOptions formats, IReadOnlyList<ScriptFile>? library, IReadOnlyDictionary<string, Workflows.FrozenCommand> commands)
    {
        public Execution Execution { get; } = execution;
        public ExecutionPlan Plan { get; } = plan;
        /// <summary>The input step the run started at (ADR 0055): the one its submission chose, of possibly several.</summary>
        public Workflows.WorkflowNode Start { get; } = start;
        /// <summary>How the run writes dates, times, numbers and money in text it builds (file names, email text, archive folders and metadata; ADR 0049).</summary>
        public FormatOptions Formats { get; } = formats;
        /// <summary>The shared JavaScript functions its Run JavaScript rules can call (ADR 0051); null for none.</summary>
        public IReadOnlyList<ScriptFile>? Library { get; } = library;
        /// <summary>The shared database commands its Run command steps use, by key (ADR 0052).</summary>
        public IReadOnlyDictionary<string, Workflows.FrozenCommand> Commands { get; } = commands;
        /// <summary>Which file of each Excel template its Generate Excel steps fill, by key (ADR 0078).</summary>
        public required IReadOnlyDictionary<string, Workflows.FrozenExcelTemplate> ExcelTemplates { get; init; }
        /// <summary>The submitted data; a Parse step replaces it with the parsed record.</summary>
        public JsonElement Data { get; set; } = data;
        public IReadOnlyDictionary<string, Guid> Templates { get; } = templates;
        /// <summary>The path's current document. Setting it also records it as the path's latest HTML email or latest other document (<see cref="Files"/>).</summary>
        public Document? Document { get => Files.Current; set => Files = Files.With(value); }
        /// <summary>The current document with the latest HTML email and the latest other document (ADR 0077).</summary>
        public PathFiles Files { get; set; } = PathFiles.None;
        /// <summary>0 outside a For each loop; inside one, the 1-based item being run.</summary>
        public int Iteration { get; set; }
        /// <summary>What Wait for branches found when both paths arrived (ADR 0038); null before that.</summary>
        public JoinState? Join { get; set; }
    }

    /// <summary>
    /// The outcome of joining the two paths. <see cref="Data"/>: the merged data, or null when the steps after the join keep Branch B's data (the
    /// 'Branch B's data only' setting, or a merge that failed: <see cref="Failure"/> says why and the join step fails with it).
    /// <see cref="Document"/>: whose document continues, <c>a</c>, <c>b</c> or <c>fork</c>.
    /// </summary>
    private sealed record JoinState(string Mode, JsonElement? Data, IReadOnlyList<string> FromA, string Document, StepException? Failure);

    private static JoinState JoinBranches(Workflows.WorkflowNode join, JsonElement baseData, Document? baseDocument, (JsonElement Data, Document? Document) a, (JsonElement Data, Document? Document) b)
    {
        var mode = BranchMerge.Mode(join.Config);
        if (mode != BranchMerge.Merge)
        {
            return new JoinState(mode, null, [], "b", null);
        }

        // The document is not merged: the path that made one carries it on; when both did, Branch B's (it ran last).
        var document = b.Document?.Id != baseDocument?.Id ? "b" : a.Document?.Id != baseDocument?.Id ? "a" : "fork";
        var result = BranchMerge.Run(baseData, a.Data, b.Data);
        if (result.Data is not { } merged)
        {
            var listed = string.Join(", ", result.Conflicts.Take(BranchMerge.MaxListedConflicts));
            var more = result.Conflicts.Count > BranchMerge.MaxListedConflicts ? $" and {result.Conflicts.Count - BranchMerge.MaxListedConflicts} more" : "";
            return new JoinState(mode, null, result.FromA, document, new StepException(
                "join.data_conflict",
                $"Both paths changed the same value(s) differently, so step '{join.Title}' can't merge them: {listed}{more}. " +
                "Give the steps on the two paths different result names, or set 'Data after the join' to 'Branch B's data only'.",
                retryable: false));
        }

        if (merged.GetRawText().Length > ExecutionService.MaxDataChars)
        {
            return new JoinState(mode, null, result.FromA, document, new StepException(
                "join.data_too_large",
                $"The merged data of both paths is larger than {ExecutionService.MaxDataChars:N0} characters, the most a run's data may hold.",
                retryable: false));
        }

        return new JoinState(mode, merged, result.FromA, document, null);
    }

    /// <summary>The Wait for branches step: fails when the merge failed; otherwise records what was joined (paths only, never values).</summary>
    private static Outcome Join(Run run, Workflows.WorkflowNode node)
    {
        var state = run.Join ?? throw new StepException("join.not_reached", $"Step '{node.Title}' ran before both paths arrived.", retryable: false);
        if (state.Failure is not null)
        {
            throw state.Failure;
        }

        return state.Mode == BranchMerge.Merge
            ? new Outcome("out", new
            {
                branches = Fanout.Paths.Count,
                data = state.Mode,
                merged = state.FromA.Count,
                fromA = state.FromA.Take(BranchMerge.MaxListedFromA).ToArray(),
                document = state.Document,
            })
            : new Outcome("out", new { branches = Fanout.Paths.Count, data = state.Mode });
    }

    private async Task<Outcome?> RunStepAsync(Run run, Workflows.WorkflowNode node, ExecutionStep step, CancellationToken timeoutToken, CancellationToken shutdown)
    {
        var execution = run.Execution;
        var now = clock.GetUtcNow();
        if (step.Attempt >= MaxStepAttempts)
        {
            // Only after Worker crashes mid-step (a crash still counts as an attempt).
            execution.Fail("step.attempts_exhausted", $"Step '{node.Title}' was interrupted {step.Attempt} times.", now);
            Event(execution, ExecutionEventTypes.Failed, now, node.Id, Data(step, ("code", execution.FailureCode)));
            Completed(execution, now);
            await SaveAsync(execution, CancellationToken.None);
            return null;
        }

        step.Start(now);
        execution.RenewLock(now, Lease);
        Event(execution, ExecutionEventTypes.StepStarted, now, node.Id, Data(step, ("attempt", step.Attempt)));
        if (!await SaveAsync(execution, shutdown))
        {
            return null;
        }

        try
        {
            var outcome = await ExecuteNodeAsync(run, node, timeoutToken);
            now = clock.GetUtcNow();
            if (outcome.Wait is not null || outcome.PrintWait is not null)
            {
                // Sent, and now waiting for the outside world (ADR 0042, 0084): parked like an Approval, the request row saved in the same transaction. A save
                // that fails here leaves the step Running, so the next run fails it with an unknown outcome and never sends a second time.
                step.Wait(JsonSerializer.Serialize(outcome.Result, Json));
                execution.AwaitApproval();
                if (outcome.Wait is { } wait)
                {
                    db.SignatureRequests.Add(wait);
                    Event(execution, ExecutionEventTypes.SignatureRequested, now, node.Id, Data(step, ("dueAt", wait.DueAt)));
                }

                if (outcome.PrintWait is { } printWait)
                {
                    db.PrintJobWaits.Add(printWait);
                    Event(execution, ExecutionEventTypes.PrintRequested, now, node.Id, Data(step, ("dueAt", printWait.DueAt)));
                }

                await SaveAsync(execution, CancellationToken.None);
                return null; // the run stops until the envelope or print job comes to an end (SignaturePolling or PrintJobPolling queues it again)
            }

            step.Succeed(outcome.Port, outcome.Result is null ? null : JsonSerializer.Serialize(outcome.Result, Json), now);
            execution.RenewLock(now, Lease);
            Event(execution, ExecutionEventTypes.StepSucceeded, now, node.Id, Data(step, ("port", outcome.Port)));
            if (!await SaveAsync(execution, CancellationToken.None))
            {
                return null;
            }

            if (outcome.AfterSave is not null)
            {
                await outcome.AfterSave();
            }

            return outcome;
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            // The Worker is stopping. Leave the run resumable: Hangfire re-queues the job and the next run
            // continues here (or the dispatcher re-queues it if that doesn't happen).
            // A step that changes the outside world (Write to database, Send SMS) stays Running: its statement or message may already have left, so the next run
            // must not send it again (StepAsync fails the run with write.outcome_unknown / sms.outcome_unknown when it finds the step Running).
            if (step.Status == StepStatus.Running && (!NodeCatalog.ChangesOutsideWorld(node.Type, node.Config) || TestRunStep.Simulates(execution.IsTest, node.Type, node.Config)))
            {
                step.Interrupt();
            }

            execution.ReleaseLock();
            await SaveAsync(execution, CancellationToken.None);
            throw;
        }
#pragma warning disable CA1031 // every other failure of a step is recorded on it; nothing escapes unrecorded
        catch (Exception ex)
#pragma warning restore CA1031
        {
            now = clock.GetUtcNow();
            var (code, message, retryable) = Describe(ex, node.Type, timeoutToken, node.Config);
            step.Fail(message, now);
            LogStepFailed(logger, node.Id, execution.Id, step.Attempt, code);
            Event(execution, ExecutionEventTypes.StepFailed, now, node.Id, Data(step, ("attempt", step.Attempt), ("code", code)));
            if (retryable && step.Attempt < MaxStepAttempts)
            {
                var delay = RetryDelay(step.Attempt + 1);
                if ((ex as StepException)?.RetryAfter is { } asked && asked > delay)
                {
                    delay = asked < MaxRetryAfter ? asked : MaxRetryAfter;
                }

                execution.ScheduleRetry(now + delay);
                Event(execution, ExecutionEventTypes.RetryScheduled, now, node.Id, Data(step, ("attempt", step.Attempt + 1), ("dueAt", now + delay)));
                if (await SaveAsync(execution, CancellationToken.None))
                {
                    ScheduleRetry(execution.Id, delay);
                }

                return null;
            }

            execution.Fail(code, $"Step '{node.Title}' failed after {step.Attempt} attempt(s): {message}", now);
            Event(execution, ExecutionEventTypes.Failed, now, node.Id, Data(step, ("code", code)));
            Completed(execution, now);
            await SaveAsync(execution, CancellationToken.None);
            return null;
        }
    }

    private Task<Outcome> ExecuteNodeAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct) =>
        TestRunStep.Simulates(run.Execution.IsTest, node.Type, node.Config)
            ? Task.FromResult(new Outcome(TestRunStep.Port(node.Type, node.Config), TestRunStep.Result(node.Type)))
            : ExecuteRealNodeAsync(run, node, ct);

    private Task<Outcome> ExecuteRealNodeAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct) => node.Type switch
    {
        // The payload arrived with the submission (for folder-input, the Worker read the file and submitted it).
        NodeCatalog.ApiTrigger or NodeCatalog.ErpConnector or NodeCatalog.SftpFolder or NodeCatalog.FtpsFolder or NodeCatalog.SharePointList or NodeCatalog.DatabaseQuery or NodeCatalog.ScheduledTrigger
            or NodeCatalog.ManualTrigger or NodeCatalog.FolderInput => Task.FromResult(new Outcome("out", null)),
        NodeCatalog.FormSubmission => FormSubmissionAsync(run, node, ct),
        NodeCatalog.CreateFormLink => CreateFormLinkAsync(run, node, ct),
        NodeCatalog.FileUpload or NodeCatalog.SharePointFolder or NodeCatalog.AzureBlobFolder or NodeCatalog.S3Folder => FileUploadAsync(run, node, ct),
        NodeCatalog.EmailInbox => EmailInboxAsync(run, node, ct),
        NodeCatalog.LookupEnrich => LookupEnrichAsync(run, node, ct),
        NodeCatalog.Deduplicate => DeduplicateAsync(run, node, ct),
        NodeCatalog.WaitBranches => Task.FromResult(Join(run, node)),
        NodeCatalog.WaitEvent => Task.FromResult(WaitEventStep.Mode(node.Config) == WaitEventStep.ModeReal ? WaitEventKeyInvalid(run, node) : WaitEvent(node)),
        NodeCatalog.ParseContent =>Task.FromResult(Parse(run, node)),
        NodeCatalog.MapFields => Task.FromResult(Map(run, node)),
        NodeCatalog.TransformData => Task.FromResult(Transform(run, node, scripts)),
        NodeCatalog.MergeData => Task.FromResult(Merge(run, node)),
        NodeCatalog.IfElse => Task.FromResult(Branch(run, node)),
        NodeCatalog.SwitchRoute => Task.FromResult(Route(run, node)),
        NodeCatalog.ForEach => Task.FromResult(Repeat(run, node)),
        NodeCatalog.ParallelBranches => Task.FromResult(new Outcome(Fanout.A, new { branches = Fanout.Paths.Count, name = node.Config.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : "" })),
        NodeCatalog.Validate => Task.FromResult(Validate(run, node)),
        NodeCatalog.GeneratePdf or NodeCatalog.GenerateDocx => GenerateDocumentAsync(run, node, ct),
        NodeCatalog.GenerateEmail => GenerateEmailAsync(run, node, ct),
        NodeCatalog.GenerateExcel => GenerateExcelAsync(run, node, ct),
        NodeCatalog.GenerateXml => GenerateXmlAsync(run, node, ct),
        NodeCatalog.GenerateJson => GenerateJsonAsync(run, node, ct),
        NodeCatalog.GenerateCsv => GenerateCsvAsync(run, node, ct),
        NodeCatalog.GenerateText => GenerateTextAsync(run, node, ct),
        NodeCatalog.AppendExcel => AppendExcelAsync(run, node, ct),
        NodeCatalog.CombinePdfs => CombinePdfsAsync(run, node, ct),
        NodeCatalog.ProtectPdf => ProtectPdfAsync(run, node, ct),
        NodeCatalog.SealPdf => SealPdfAsync(run, node, ct),
        NodeCatalog.ReturnDocument => Task.FromResult(ReturnDocument(run)),
        NodeCatalog.SendEmail => SendEmailAsync(run, node, ct),
        NodeCatalog.QueryDatabase => QueryDatabaseAsync(run, node, ct),
        NodeCatalog.WriteDatabase => WriteDatabaseAsync(run, node, ct),
        NodeCatalog.CallProcedure => CallProcedureAsync(run, node, ct),
        NodeCatalog.RunCommand => RunCommandAsync(run, node, ct),
        NodeCatalog.SendSms => SendSmsAsync(run, node, ct),
        NodeCatalog.FetchApi => FetchApiAsync(run, node, ct),
        NodeCatalog.GetSharePointFile => GetSharePointFileAsync(run, node, ct),
        NodeCatalog.GetAzureBlobFile => GetAzureBlobFileAsync(run, node, ct),
        NodeCatalog.GetS3File => GetS3FileAsync(run, node, ct),
        NodeCatalog.CallSoap => CallSoapAsync(run, node, ct),
        NodeCatalog.AiExtract => ExtractFieldsAsync(run, node, ct),
        NodeCatalog.AiClassify => ClassifyDocumentAsync(run, node, ct),
        NodeCatalog.AiDraft => DraftTextAsync(run, node, ct),
        NodeCatalog.AiPrompt => RunPromptAsync(run, node, ct),
        NodeCatalog.AiCheck => CheckDataAsync(run, node, ct),
        NodeCatalog.RedactData => RedactDataAsync(run, node, ct),
        NodeCatalog.PrintQueue => PrintQueueAsync(run, node, ct),
        NodeCatalog.UploadSftp => UploadSftpStep.IsReal(node.Config) ? UploadSftpAsync(run, node, ct) : Task.FromResult(UploadSftp(node)),
        NodeCatalog.WriteMetadata => WriteMetadataAsync(run, node, ct),
        NodeCatalog.UploadFtps => UploadFtpsAsync(run, node, ct),
        NodeCatalog.PrintDocument => PrintDocumentAsync(run, node, ct),
        NodeCatalog.FolderOutput => FolderOutputAsync(run, node, ct),
        NodeCatalog.DeliverApi => DeliverApiStep.IsReal(node.Config) ? DeliverApiAsync(run, node, ct) : Task.FromResult(DeliverApi(node)),
        NodeCatalog.RequestSignature => RequestSignatureStep.IsReal(node.Config) ? RequestSignatureAsync(run, node, ct) : Task.FromResult(RequestSignature(node)),
        NodeCatalog.AssemblePack => AssemblePackStep.Mode(node.Config) == AssemblePackStep.ModeReal ? AssemblePackAsync(run, node, ct) : Task.FromResult(AssemblePack(node)),
        NodeCatalog.Archive => ArchiveAsync(run, node, ct),
        _ => throw new StepException("node.unsupported", $"Node type '{node.Type}' can't run in this version of Verso.", retryable: false),
    };

    /// <summary>
    /// File upload (ADR 0023): takes the file the run was started with. The run's input holds only a reference
    /// (<c>{ "upload": { "id", ... } }</c>); the bytes wait in <c>ingestion.Uploads</c>. They are copied to this step's staging key
    /// (the row's canonical extension, never a name or path from the payload), then the row is marked Taken and its bytes dropped in
    /// the same save that records the step as succeeded. A re-run finds the copy already in the store and does not write it again.
    /// The row must belong to this run (its workflow and its run key <c>upload:&lt;id&gt;</c>); when its link to the run was lost
    /// it is repaired here. A run without an <c>upload</c> object (submitted as JSON) passes through as before.
    /// Failures are final: <c>upload.missing</c> (no such upload for this run) and <c>upload.expired</c> (its bytes are gone).
    /// The result holds the name, type, size and hash: never the bytes or the storage key.
    /// </summary>
    private async Task<Outcome> FileUploadAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        if (run.Data.ValueKind != JsonValueKind.Object || !run.Data.TryGetProperty("upload", out var reference) || reference.ValueKind != JsonValueKind.Object)
        {
            return new Outcome("out", null);
        }

        var execution = run.Execution;
        if (!reference.TryGetProperty("id", out var idValue) || idValue.ValueKind != JsonValueKind.String || !Guid.TryParse(idValue.GetString(), out var uploadId))
        {
            throw UploadMissing(node);
        }

        var upload = await db.Uploads.SingleOrDefaultAsync(u => u.Id == uploadId, ct);
        if (upload is null || upload.WorkflowId != execution.WorkflowId
            || execution.IdempotencyKey != Uploads.UploadService.KeyPrefix + upload.Id.ToString("N")
            || (upload.ExecutionId is { } linked && linked != execution.Id)
            || !Uploads.UploadRules.Types.Values.Any(t => t.Extension == upload.Extension))
        {
            throw UploadMissing(node);
        }

        if (upload.Status == Domain.Ingestion.UploadStatus.Expired)
        {
            throw UploadExpired(node);
        }

        var key = DocumentKeys.Staging(execution.Id, node.Id, run.Iteration, upload.Extension);
        var stored = await store.ReadAsync(key, ct);
        if (stored is null || DocumentKeys.Sha256Hex(stored) != upload.Sha256)
        {
            if (upload.Content is not { } content)
            {
                throw UploadExpired(node);
            }

            await store.WriteAsync(key, content, ct);
        }

        if (upload.ExecutionId is null)
        {
            upload.AttachExecution(execution.Id); // the upload's own link save failed; the run key proved it is this run's file
        }

        upload.MarkTaken(); // saved with the step's success
        return new Outcome("out", new { fileName = upload.FileName, contentType = upload.ContentType, size = upload.Size, sha256 = upload.Sha256 });
    }

    private static StepException UploadMissing(Workflows.WorkflowNode node) =>
        new("upload.missing", $"Step '{node.Title}' found no uploaded file for this run. Upload the file again.", retryable: false);

    private static StepException UploadExpired(Workflows.WorkflowNode node) =>
        new("upload.expired", $"Step '{node.Title}' can't take the uploaded file: it was kept too long without being used and has been removed. Upload the file again.", retryable: false);

    /// <summary>
    /// Email inbox (ADR 0024): takes the attachments the mailbox poll staged for this run. The run's input holds references only
    /// (<c>attachments: [ { id, ... } ]</c>); each row must belong to this run (its workflow and its run key, which is the run's own key) and is
    /// copied to a staging key of this step (the row's canonical extension and position, never a name from the email), then marked Taken in the
    /// same save that records the step. A re-run finds the copy already in the store. A run without a <c>mail</c> object (submitted as JSON while
    /// the step is simulated) passes through as before. When the step requires an attachment and none was accepted, the port is 'failed' (the run
    /// ends Rejected <c>data.mail_no_attachment</c> unless handled). Failures of the bytes are final: <c>mail.attachment_missing</c>,
    /// <c>mail.attachment_expired</c>. The result holds counts and names: never the sender, subject, text or bytes.
    /// </summary>
    private async Task<Outcome> EmailInboxAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        if (run.Data.ValueKind != JsonValueKind.Object || !run.Data.TryGetProperty("mail", out var mail) || mail.ValueKind != JsonValueKind.Object)
        {
            return new Outcome("out", null);
        }

        var execution = run.Execution;
        var references = run.Data.TryGetProperty("attachments", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToList() : [];
        // The rejected attachments' names (already sanitised by the poll) and reason codes, for the run view; never content.
        var rejected = run.Data.TryGetProperty("rejectedAttachments", out var rej) && rej.ValueKind == JsonValueKind.Array
            ? rej.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.Object).Take(50)
                .Select(r => new { name = Text(r, "name"), reason = Text(r, "reason") }).ToList()
            : [];
        var files = new List<object>();
        var names = new List<string>();
        foreach (var reference in references)
        {
            if (reference.ValueKind != JsonValueKind.Object || !reference.TryGetProperty("id", out var idValue) || idValue.ValueKind != JsonValueKind.String
                || !Guid.TryParse(idValue.GetString(), out var id))
            {
                throw AttachmentMissing(node);
            }

            var row = await db.MailAttachments.SingleOrDefaultAsync(a => a.Id == id, ct);
            if (row is null || row.WorkflowId != execution.WorkflowId || row.RunKey != execution.IdempotencyKey
                || (row.ExecutionId is { } linked && linked != execution.Id)
                || !Uploads.UploadRules.Types.Values.Any(t => t.Extension == row.Extension))
            {
                throw AttachmentMissing(node);
            }

            if (row.Status == Domain.Ingestion.UploadStatus.Expired)
            {
                throw new StepException("mail.attachment_expired", $"Step '{node.Title}' can't take the email's attachments: they were kept too long without being used and have been removed.", retryable: false);
            }

            var key = DocumentKeys.Staging(execution.Id, $"{node.Id}-a{row.Position}", run.Iteration, row.Extension);
            var stored = await store.ReadAsync(key, ct);
            if (stored is null || DocumentKeys.Sha256Hex(stored) != row.Sha256)
            {
                if (row.Content is not { } content)
                {
                    throw new StepException("mail.attachment_expired", $"Step '{node.Title}' can't take the email's attachments: they have been removed.", retryable: false);
                }

                await store.WriteAsync(key, content, ct);
            }

            row.AttachExecution(execution.Id);
            row.MarkTaken(); // saved with the step's success
            names.Add(row.FileName);
            files.Add(new { fileName = row.FileName, size = row.Size });
        }

        var config = node.Config;
        if (names.Count == 0 && config.ValueKind == JsonValueKind.Object && config.TryGetProperty("requireAttachment", out var required) && required.ValueKind == JsonValueKind.True)
        {
            return new Outcome("failed", new { issues = new[] { new { code = "data.mail_no_attachment", message = "The email has no accepted attachment." } }, rejected });
        }

        return new Outcome("out", new { attachments = names.Count, files, rejected });

        static string Text(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() is { Length: > 200 } s ? s[..200] : v.GetString() ?? "") : "";
    }

    private static StepException AttachmentMissing(Workflows.WorkflowNode node) =>
        new("mail.attachment_missing", $"Step '{node.Title}' found no staged attachment for this run.", retryable: false);

    /// <summary>Unparseable content is a data problem (port 'failed', the run ends Rejected unless the workflow handles it). The result holds no content.</summary>
    private static Outcome Parse(Run run, Workflows.WorkflowNode node)
    {
        var result = RecordParser.Parse(node.Config, run.Data);
        if (result.Data is not { } parsed)
        {
            return new Outcome("failed", new { issues = new[] { new { code = result.Issue!.Code, message = result.Issue.Message } } });
        }

        run.Data = parsed;
        if (result.Edi is { } edi)
        {
            // ADR 0100: what the file held, and the segments no layout line read, by tag.
            return new Outcome("success", new { format = result.Format, standard = edi.Standard, messages = edi.Messages, segments = edi.Segments, unread = edi.Unread });
        }

        return result.Records is { } records
            ? new Outcome("success", new { format = result.Format, records })
            : result.Sections is { } sections
                ? new Outcome("success", new { format = result.Format, sections }) // ADR 0069: each section's record count
                : new Outcome("success", new { format = result.Format });
    }

    /// <summary>A row that can't be applied is a data problem (port 'failed', the run ends Rejected unless the workflow handles it). The result holds no values.</summary>
    private static Outcome Map(Run run, Workflows.WorkflowNode node)
    {
        var result = FieldMapper.Apply(node.Config, run.Data);
        if (result.Data is not { } mapped)
        {
            return new Outcome("failed", new { issues = result.Issues.Select(i => new { code = i.Code, message = i.Message, field = i.Field }) });
        }

        run.Data = mapped;
        return new Outcome("success", null);
    }

    /// <summary>A rule that can't be applied is a data problem (port 'failed', the run ends Rejected unless the workflow handles it). The result holds no values.</summary>
    private static Outcome Transform(Run run, Workflows.WorkflowNode node, IScriptRunner scripts)
    {
        var result = DataTransformer.Apply(node.Config, run.Data, scripts, run.Formats, run.Library);
        if (result.Data is not { } transformed)
        {
            return new Outcome("failed", new { issues = result.Issues.Select(i => new { code = i.Code, message = i.Message, field = i.Field }) });
        }

        run.Data = transformed;
        return new Outcome("success", null);
    }

    /// <summary>A record that can't be merged (or has no match, under the 'stop' strategy) is a data problem: port 'failed', the run ends Rejected unless the workflow handles it. The result holds counts, no values.</summary>
    private static Outcome Merge(Run run, Workflows.WorkflowNode node)
    {
        var result = DataMerger.Apply(node.Config, run.Data);
        if (result.Data is not { } merged)
        {
            return new Outcome("failed", new { issues = result.Issues.Select(i => new { code = i.Code, message = i.Message, field = i.Field }) });
        }

        run.Data = merged;
        return new Outcome("success", new { matched = result.Matched, unmatched = result.Unmatched, dropped = result.Dropped });
    }

    /// <summary>Takes the 'yes' or the 'no' path. Nothing can fail here and the data is unchanged, so a resumed run has nothing to rebuild. The result says which way it went, never why (no values).</summary>
    private static Outcome Branch(Run run, Workflows.WorkflowNode node)
    {
        var yes = IfElse.Evaluate(node.Config, run.Data);
        return new Outcome(yes ? IfElse.Yes : IfElse.No, new { matched = yes });
    }

    /// <summary>Leaves by the first matching branch's output, by 'other', or (no match and no 'other') nowhere: the run ends there as Succeeded. Nothing can fail and the data is unchanged. The result holds the branch id (a name chosen by the author), never the record's value.</summary>
    private static Outcome Route(Run run, Workflows.WorkflowNode node)
    {
        var port = Switch.Pick(node.Config, run.Data);
        return new Outcome(port, new { branch = port });
    }

    /// <summary>
    /// Counts the list: <c>each</c> when there are items (the engine then runs the loop), <c>empty</c> when there are none. The data is
    /// unchanged, so a resumed run has nothing to rebuild. The result holds the count, never the items; when the loop contains a Write to database or Send SMS step it also
    /// holds the list's <see cref="ForEach.Fingerprint"/> (a keyed hash, no value), which <see cref="RunLoopAsync"/> compares on resume.
    /// </summary>
    private static Outcome Repeat(Run run, Workflows.WorkflowNode node)
    {
        var items = ForEach.Items(node.Config, run.Data);
        var count = items.Count;
        if (count > ForEach.MaxItems)
        {
            throw new StepException("foreach.too_many_items", $"The list has {count} items; at most {ForEach.MaxItems} are allowed in a For each.", retryable: false);
        }

        var port = count == 0 ? ForEach.Empty : ForEach.Each;
        return LoopChangesOutsideWorld(run.Plan, node.Id)
            ? new Outcome(port, new { count, itemsFingerprint = ForEach.Fingerprint(run.Execution.Id, node.Id, items) })
            : new Outcome(port, new { count });
    }

    /// <summary>
    /// Whether the loop of this For each contains, anywhere in its body (behind a branch too), a step that changes the outside world
    /// (<see cref="NodeCatalog.ChangesOutsideWorld"/>: Write to database, Send SMS).
    /// </summary>
    private static bool LoopChangesOutsideWorld(ExecutionPlan plan, string forEachId) =>
        plan.Loops.FirstOrDefault(l => l.ForEach.Id == forEachId) is { } loop
        && loop.Body.Any(id => NodeCatalog.ChangesOutsideWorld(plan.Node(id).Type, plan.Node(id).Config));

    /// <summary>Whether the loop of this For each contains a step of <paramref name="type"/> anywhere in its body.</summary>
    private static bool LoopContains(ExecutionPlan plan, string forEachId, string type) =>
        plan.Loops.FirstOrDefault(l => l.ForEach.Id == forEachId) is { } loop
        && loop.Body.Any(id => plan.Node(id).Type == type);

    /// <summary>The fingerprint the first pass recorded in the For each step's result; null when there is none.</summary>
    private static string? RecordedFingerprint(ExecutionStep step)
    {
        if (step.Result is null)
        {
            return null;
        }

        using var result = JsonDocument.Parse(step.Result);
        return result.RootElement.ValueKind == JsonValueKind.Object
               && result.RootElement.TryGetProperty("itemsFingerprint", out var f) && f.ValueKind == JsonValueKind.String
            ? f.GetString()
            : null;
    }

    private static int? RecordedCount(ExecutionStep step)
    {
        if (step.Result is null)
        {
            return null;
        }

        using var result = JsonDocument.Parse(step.Result);
        return result.RootElement.ValueKind == JsonValueKind.Object
               && result.RootElement.TryGetProperty("count", out var c) && c.TryGetInt32(out var n)
            ? n
            : null;
    }

    private static Outcome Validate(Run run, Workflows.WorkflowNode node)
    {
        var issues = ValidationRules.Check(node.Config, run.Data);
        return new Outcome(issues.Count == 0 ? "valid" : "invalid", new { issues });
    }

    /// <summary>Generate PDF (Chromium prints the renderer's parts) or Generate DOCX (the resolved layout written as Word). Same pinning, issues, storage and idempotency.</summary>
    private async Task<Outcome> GenerateDocumentAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var execution = run.Execution;
        var isDocx = node.Type == NodeCatalog.GenerateDocx;

        // Idempotent: a document from an earlier, interrupted attempt of this step is reused.
        if (await FindDocumentAsync(execution.Id, node.Id, run.Iteration, ct) is { } existing)
        {
            run.Document = existing;
            return new Outcome("success", DocumentResult(existing, []));
        }

        if (!run.Templates.TryGetValue(node.Id, out var templateVersionId))
        {
            throw new StepException("template.not_resolved", "No template version was pinned for this step at submission.", retryable: false);
        }

        var version = await db.TemplateVersions.AsNoTracking().SingleAsync(v => v.Id == templateVersionId, ct);
        var templateName = await db.Templates.AsNoTracking().Where(t => t.Id == version.TemplateId).Select(t => t.Name).SingleAsync(ct);
        var (layout, _) = LayoutParser.Parse(version.Content.Layout);
        if (layout is null)
        {
            throw new StepException("template.layout_invalid", "The pinned template version has an invalid layout.", retryable: false);
        }

        // Shared images are the pictures frozen on the version when it was published (ADR 0050), whatever was uploaded since.
        layout = await SharedImageFreezer.BindFrozenAsync(db, layout, version.Images, ct);

        var page = TemplatePreview.ToPageSetup(version.Content.PageSettings);
        ResolvedDocument? resolved = null;
        RenderResult? rendered = null;
        // The document is written with the formats frozen on its template version (ADR 0049); versions published before have none and keep English / EUR.
        var formats = FormatOptions.OrDefault(version.Formats);
        if (isDocx)
        {
            resolved = DocumentResolver.Resolve(layout, page, run.Data, templateName, formats);
        }
        else
        {
            rendered = HtmlRenderer.Render(layout, page, run.Data, RenderMode.Final, templateName, formats);
        }

        var issues = resolved?.Issues ?? rendered!.Issues;
        var errors = issues.Where(i => i.Severity == IssueSeverity.Error).ToList();
        if (errors.Count > 0)
        {
            // The data can't make a complete document (e.g. a bound value is missing): a data problem, not technical.
            return new Outcome("failed", new { issues = errors.Select(i => new { i.Code, i.Path, i.ElementId, i.Message }) });
        }

        byte[] content;
        if (isDocx)
        {
            var protect = node.Config.TryGetProperty("protect", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : "allow";
            content = docx.Write(resolved!, protect switch
            {
                "readOnly" => DocxProtection.ReadOnly,
                "trackedChanges" => DocxProtection.TrackedChangesOnly,
                _ => DocxProtection.AllowEdits,
            });
        }
        else
        {
            content = (await printer.PrintAsync(rendered!.Print, ct)).Content;
        }

        var extension = isDocx ? DocumentNames.Docx : DocumentNames.Pdf;
        var key = DocumentKeys.Staging(execution.Id, node.Id, run.Iteration, extension);
        await store.WriteAsync(key, content, ct);

        var pattern = PatternText.Resolve(node.Config.GetProperty("fileName").GetString()!, run.Data, run.Formats);
        var document = Document.Generate(
            execution.Id, node.Id, templateVersionId, DocumentNames.FileName(pattern.Text, extension), content.LongLength,
            DocumentKeys.Sha256Hex(content), store.Provider, key, clock.GetUtcNow(), iteration: run.Iteration,
            contentType: isDocx ? Document.DocxContentType : Document.PdfContentType);
        db.Documents.Add(document);
        run.Document = document;
        var warnings = issues.Where(i => i.Severity == IssueSeverity.Warning).Select(i => new { i.Code, i.Path });
        return new Outcome("success", DocumentResult(document, [.. pattern.Missing.Select(p => $"fileName: no value for '{p}'")], warnings));
    }

    /// <summary>
    /// Generate HTML email: the step's own text and the run's data become one HTML file. The renderer also builds a plain-text
    /// alternative, which is not stored (the step result is history and must not carry customer data); a future Send step rebuilds it.
    /// No template version is involved. Nothing is sent. Same idempotency, storage and rejection as the other document steps.
    /// </summary>
    private async Task<Outcome> GenerateEmailAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var execution = run.Execution;
        if (await FindDocumentAsync(execution.Id, node.Id, run.Iteration, ct) is { } existing)
        {
            run.Document = existing;
            return new Outcome("success", DocumentResult(existing, []));
        }

        string Text(string name) => node.Config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        Guid? templateVersionId = null;
        string html;
        IReadOnlyList<RenderIssue> found;
        if (GenerateEmailStep.FromTemplate(node.Config))
        {
            (templateVersionId, html, found) = await RenderEmailTemplateAsync(run, node, ct);
        }
        else
        {
            var layout = Text("layout") switch
            {
                "statement" => EmailLayout.Statement,
                "reminder" => EmailLayout.Reminder,
                _ => EmailLayout.Invoice,
            };
            var dark = node.Config.TryGetProperty("darkMode", out var d) && d.ValueKind == JsonValueKind.True;
            var email = EmailRenderer.Render(
                new EmailSpec(layout, Text("subject"), Text("preheader"), Text("body"), Text("buttonLabel"), Text("buttonUrl"), Text("footer"), dark), run.Data, run.Formats);
            (html, found) = (email.Html, email.Issues);
        }

        var errors = found.Where(i => i.Severity == IssueSeverity.Error).ToList();
        if (errors.Count > 0)
        {
            return new Outcome("failed", new { issues = errors.Select(i => new { i.Code, i.Path, i.ElementId, i.Message }) });
        }

        var content = System.Text.Encoding.UTF8.GetBytes(html);
        var key = DocumentKeys.Staging(execution.Id, node.Id, run.Iteration, DocumentNames.Html);
        await store.WriteAsync(key, content, ct);

        var pattern = PatternText.Resolve(Text("fileName"), run.Data, run.Formats);
        var document = Document.Generate(
            execution.Id, node.Id, templateVersionId, DocumentNames.FileName(pattern.Text, DocumentNames.Html), content.LongLength,
            DocumentKeys.Sha256Hex(content), store.Provider, key, clock.GetUtcNow(), iteration: run.Iteration, contentType: Document.HtmlContentType);
        db.Documents.Add(document);
        run.Document = document;
        return new Outcome("success", new
        {
            documentId = document.Id, fileName = document.FileName, sizeBytes = document.SizeBytes, sha256 = document.Sha256,
            warnings = pattern.Missing.Select(p => $"fileName: no value for '{p}'")
                .Concat(found.Where(i => i.Severity == IssueSeverity.Warning).Select(i => i.Path is null ? i.Code : $"{i.Code}: {i.Path}")),
        });
    }

    /// <summary>The message from the email template version pinned at submission (ADR 0079), with the formats and pictures frozen on it, as for Generate PDF.</summary>
    private async Task<(Guid VersionId, string Html, IReadOnlyList<RenderIssue> Issues)> RenderEmailTemplateAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        if (!run.Templates.TryGetValue(node.Id, out var versionId))
        {
            throw new StepException("template.not_resolved", "No template version was pinned for this step at submission.", retryable: false);
        }

        var version = await db.TemplateVersions.AsNoTracking().SingleAsync(v => v.Id == versionId, ct);
        if (LayoutParser.ParseEmail(version.Content.Layout).Design is not { } design)
        {
            throw new StepException("template.layout_invalid", "The pinned template version has an invalid layout.", retryable: false);
        }

        design = design with { Layout = await SharedImageFreezer.BindFrozenAsync(db, design.Layout, version.Images, ct) };
        var email = EmailTemplateRenderer.Render(design, run.Data, RenderMode.Final, FormatOptions.OrDefault(version.Formats));
        return (versionId, email.Html, email.Issues);
    }

    /// <summary>
    /// Combine PDFs: joins the PDFs this run generated earlier (same execution and, in a For each loop, same item; not this step's own)
    /// into one new PDF. Each part is read back from storage and checked against its recorded SHA-256 first. Fewer than two PDFs is a
    /// workflow problem found while running: port 'failed', the run ends Rejected unless the workflow handles it. No template is involved.
    /// </summary>
    private async Task<Outcome> CombinePdfsAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var execution = run.Execution;
        if (await FindDocumentAsync(execution.Id, node.Id, run.Iteration, ct) is { } existing)
        {
            run.Document = existing;
            return new Outcome("success", DocumentResult(existing, []));
        }

        var sources = await db.Documents
            .Where(d => d.ExecutionId == execution.Id && d.Iteration == run.Iteration && d.NodeId != node.Id && d.ContentType == Document.PdfContentType)
            .OrderBy(d => d.CreatedAt).ThenBy(d => d.Id)
            .ToListAsync(ct);
        if (sources.Count < 2)
        {
            return new Outcome("failed", new { issues = new[] { new { code = "combine.not_enough_documents", message = $"Found {sources.Count} PDF(s) generated earlier in this run; at least two are needed." } } });
        }

        if (node.Config.TryGetProperty("order", out var order) && order.ValueKind == JsonValueKind.String && order.GetString() == "reverse")
        {
            sources.Reverse();
        }

        var parts = new List<PdfPart>(sources.Count);
        foreach (var source in sources)
        {
            var bytes = await store.ReadAsync(source.StorageKey, ct)
                ?? throw new StepException("combine.source_missing", $"The stored file of '{source.FileName}' is missing.", retryable: true);
            if (DocumentKeys.Sha256Hex(bytes) != source.Sha256)
            {
                throw new StepException("storage.integrity", $"The stored file of '{source.FileName}' doesn't match its recorded SHA-256.", retryable: true);
            }

            parts.Add(new PdfPart(source.FileName, bytes));
        }

        var bookmarks = !node.Config.TryGetProperty("bookmarks", out var b) || b.ValueKind != JsonValueKind.False;
        CombinedPdf combined;
        try
        {
            combined = combiner.Combine(parts, bookmarks);
        }
        catch (PdfCombineException ex)
        {
            throw new StepException("combine.invalid_pdf", ex.Message, retryable: false);
        }

        var key = DocumentKeys.Staging(execution.Id, node.Id, run.Iteration, DocumentNames.Pdf);
        await store.WriteAsync(key, combined.Content, ct);

        var pattern = PatternText.Resolve(node.Config.GetProperty("fileName").GetString()!, run.Data, run.Formats);
        var document = Document.Generate(
            execution.Id, node.Id, templateVersionId: null, DocumentNames.FileName(pattern.Text, DocumentNames.Pdf), combined.Content.LongLength,
            DocumentKeys.Sha256Hex(combined.Content), store.Provider, key, clock.GetUtcNow(), iteration: run.Iteration, contentType: Document.PdfContentType);
        db.Documents.Add(document);
        run.Document = document;
        return new Outcome("success", new
        {
            documentId = document.Id, fileName = document.FileName, sizeBytes = document.SizeBytes, sha256 = document.Sha256,
            documents = sources.Count, pages = combined.PageCount,
            warnings = pattern.Missing.Select(p => $"fileName: no value for '{p}'"),
        });
    }

    /// <summary>
    /// Return document (ADR 0086): the run's current document becomes its answer, saved with the step's success. Nothing is sent: the API hands the file to the
    /// run's submitter once the run has succeeded. Also real in a test run, where nobody waits.
    /// </summary>
    private static Outcome ReturnDocument(Run run)
    {
        var document = run.Document
            ?? throw new StepException("return.no_document", "There is no generated document to return: put a step that makes one before Return document on this path.", retryable: false);
        if (document.SizeBytes > ReturnDocumentStep.MaxBytes)
        {
            throw new StepException("return.too_large", $"'{document.FileName}' is larger than {ReturnDocumentStep.MaxBytes / (1024 * 1024)} MB.", retryable: false);
        }

        if (!run.Execution.TryReturn(document.Id))
        {
            throw new StepException("return.already_set", "The run already returns another document; it can return one. Put several files in a document pack.", retryable: false);
        }

        return new Outcome(ReturnDocumentStep.Success, new { documentId = document.Id, fileName = document.FileName, sizeBytes = document.SizeBytes, sha256 = document.Sha256 });
    }

    /// <summary>
    /// Seal PDF (ADR 0085): signs a copy of the run's current PDF with a certificate the administrator set up; the copy becomes the run's document. Nothing in
    /// the data can make it fail, so every problem fails the run, and there is never an unsealed document instead. An existing one of this step and item is reused.
    /// </summary>
    private async Task<Outcome> SealPdfAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var execution = run.Execution;
        if (await FindDocumentAsync(execution.Id, node.Id, run.Iteration, ct) is { } existing)
        {
            run.Document = existing;
            return new Outcome(SealPdfStep.Success, DocumentResult(existing, []));
        }

        var source = run.Document
            ?? throw new StepException("seal.no_document", "There is no generated document to seal: put a Generate PDF step before Seal PDF on this path.", retryable: false);
        if (source.ContentType != Document.PdfContentType)
        {
            throw new StepException("seal.not_pdf", $"'{source.FileName}' is not a PDF; Seal PDF can only seal a PDF.", retryable: false);
        }

        if (run.Plan.Ordered.Any(n => n.Id == source.NodeId && n.Type == NodeCatalog.ProtectPdf))
        {
            throw new StepException("seal.protected_pdf", "The document is locked with a password, so it can't be sealed.", retryable: false);
        }

        if (source.SizeBytes > SealPdfStep.MaxBytes)
        {
            throw new StepException("seal.too_large", $"'{source.FileName}' is larger than {SealPdfStep.MaxBytes / (1024 * 1024)} MB.", retryable: false);
        }

        var bytes = await store.ReadAsync(source.StorageKey, ct)
            ?? throw new StepException("storage.missing", "The generated document is missing from storage.", retryable: true);
        if (DocumentKeys.Sha256Hex(bytes) != source.Sha256)
        {
            throw new StepException("storage.integrity", "The stored document doesn't match its recorded SHA-256.", retryable: true);
        }

        var seal = SealPdfStep.Seal(node.Config);
        Sealing.PdfSealResult result;
        try
        {
            result = await seals.SealAsync(new Sealing.PdfSealRequest(bytes, seal, execution.WorkflowKey, SealPdfStep.Reason(node.Config)), ct);
        }
        catch (Sealing.PdfSealException ex)
        {
            throw new StepException(ex.Code, ex.Message, ex.Retryable);
        }

        var key = DocumentKeys.Staging(execution.Id, node.Id, run.Iteration, DocumentNames.Pdf);
        await store.WriteAsync(key, result.Pdf, ct);

        var template = SealPdfStep.FileName(node.Config);
        var pattern = PatternText.Resolve(template, run.Data, run.Formats);
        var fileName = template.Length == 0 || pattern.Text.Trim().Length == 0 ? source.FileName : DocumentNames.FileName(pattern.Text, DocumentNames.Pdf);
        var document = Document.Generate(
            execution.Id, node.Id, templateVersionId: null, fileName, result.Pdf.LongLength,
            DocumentKeys.Sha256Hex(result.Pdf), store.Provider, key, clock.GetUtcNow(), iteration: run.Iteration, contentType: Document.PdfContentType);
        db.Documents.Add(document);
        run.Document = document;

        // Saved with the document and the step's success (the same SaveChanges in RunStepAsync).
        db.AuditEntries.Add(AuditEntry.Record(
            ExecutionService.Actions.DocumentSealed, ExecutionService.EntityType, execution.Id.ToString(), ActorId, ActorName, clock.GetUtcNow(),
            JsonSerializer.Serialize(new
            {
                executionId = execution.Id, nodeId = node.Id, iteration = run.Iteration, documentId = document.Id, sourceDocumentId = source.Id,
                seal, thumbprint = result.Thumbprint, level = result.Level, timestampedAt = result.TimestampedAt, sha256 = document.Sha256,
            }),
            execution.CorrelationId));
        return new Outcome(SealPdfStep.Success, new
        {
            documentId = document.Id, fileName = document.FileName, sizeBytes = document.SizeBytes, sha256 = document.Sha256, sourceDocumentId = source.Id,
            seal, certificate = result.CertificateName, thumbprint = result.Thumbprint, certificateExpires = result.CertificateExpires,
            level = result.Level, timestampedAt = result.TimestampedAt,
            warnings = pattern.Missing.Select(p => $"fileName: no value for '{p}'").ToList(),
        });
    }

    /// <summary>
    /// Protect PDF (ADR 0056): writes an AES-256 encrypted copy of the run's current PDF as a new document, which becomes the run's document; the source is
    /// left as it is. The password is generated (derived from the master key, the execution, the step and the loop item, so a resumed run rebuilds it; merged
    /// into the data as <c>{ password }</c> under the result name) or built from the run data (nothing merged; a value the data can't give takes 'failed').
    /// No password ever goes into the step result, a message, a log line or an event. An existing document of this step and item is reused.
    /// </summary>
    private async Task<Outcome> ProtectPdfAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var execution = run.Execution;
        var config = node.Config;
        var mode = ProtectPdfStep.Mode(config);
        var allowPrint = ProtectPdfStep.AllowPrint(config);
        var allowCopy = ProtectPdfStep.AllowCopy(config);
        var source = run.Document;

        object Result(Document document, Guid? sourceId, IEnumerable<string> warnings) => new
        {
            documentId = document.Id, fileName = document.FileName, sizeBytes = document.SizeBytes, sha256 = document.Sha256,
            sourceDocumentId = sourceId, password = mode, encryption = "AES-256", allowPrint, allowCopy,
            keyId = mode == ProtectPdfStep.Generated ? passwords.KeyId : null,
            warnings,
        };

        if (await FindDocumentAsync(execution.Id, node.Id, run.Iteration, ct) is { } existing)
        {
            // Already protected (a re-delivered or retried job): the same document, and the same password derived again.
            if (mode == ProtectPdfStep.Generated)
            {
                MergeGeneratedPassword(run, node);
            }

            run.Document = existing;
            return new Outcome(ProtectPdfStep.Success, Result(existing, source?.Id, []));
        }

        if (source is null)
        {
            throw new StepException("protect.no_document", "There is no generated document to protect: put a Generate PDF step before Protect PDF on this path.", retryable: false);
        }

        if (source.ContentType != Document.PdfContentType)
        {
            throw new StepException("protect.not_pdf", $"'{source.FileName}' is not a PDF; Protect PDF can only lock a PDF.", retryable: false);
        }

        if (run.Plan.Ordered.Any(n => n.Id == source.NodeId && n.Type == NodeCatalog.SealPdf))
        {
            // The designer reports this too, except after a Wait for branches, where only the run knows which document goes on (ADR 0085).
            throw new StepException("seal.changed_after", "The document is sealed, and locking it would break its seal. A document can't be both locked and sealed.", retryable: false);
        }

        if (source.SizeBytes > ProtectPdfStep.MaxBytes)
        {
            throw new StepException("protect.too_large", $"'{source.FileName}' is larger than {ProtectPdfStep.MaxBytes / (1024 * 1024)} MB.", retryable: false);
        }

        string password;
        if (mode == ProtectPdfStep.FromData)
        {
            var (built, code, message) = ProtectPdfStep.ResolveDataPassword(config, run.Data, run.Formats);
            if (built is null)
            {
                return new Outcome(ProtectPdfStep.Failed, new { issues = new[] { new { code, message } } });
            }

            password = built;
        }
        else
        {
            password = DerivePassword(run, node);
        }

        var bytes = await store.ReadAsync(source.StorageKey, ct)
            ?? throw new StepException("storage.missing", "The generated document is missing from storage.", retryable: true);
        if (DocumentKeys.Sha256Hex(bytes) != source.Sha256)
        {
            throw new StepException("storage.integrity", "The stored document doesn't match its recorded SHA-256.", retryable: true);
        }

        byte[] protectedBytes;
        try
        {
            protectedBytes = protector.Protect(bytes, new PdfProtection(password, allowPrint, allowCopy));
        }
        catch (PdfProtectException)
        {
            // The protector's message never holds the password; a fixed one is used here all the same.
            throw new StepException("protect.invalid_pdf", $"'{source.FileName}' can't be read as a PDF, or it is already protected.", retryable: false);
        }

        var key = DocumentKeys.Staging(execution.Id, node.Id, run.Iteration, DocumentNames.Pdf);
        await store.WriteAsync(key, protectedBytes, ct);

        var template = ProtectPdfStep.Text(config, "fileName");
        var pattern = PatternText.Resolve(template, run.Data, run.Formats);
        var fileName = template.Length == 0 || pattern.Text.Trim().Length == 0 ? source.FileName : DocumentNames.FileName(pattern.Text, DocumentNames.Pdf);
        var document = Document.Generate(
            execution.Id, node.Id, templateVersionId: null, fileName, protectedBytes.LongLength,
            DocumentKeys.Sha256Hex(protectedBytes), store.Provider, key, clock.GetUtcNow(), iteration: run.Iteration, contentType: Document.PdfContentType);
        db.Documents.Add(document);
        run.Document = document;

        if (mode == ProtectPdfStep.Generated)
        {
            run.Data = WithResult(run.Data, ProtectPdfStep.ResultName(config), new JsonObject { ["password"] = password }, "protect.data_not_object");
        }

        return new Outcome(ProtectPdfStep.Success, Result(document, source.Id, pattern.Missing.Select(p => $"fileName: no value for '{p}'").ToList()));
    }

    /// <summary>The generated password of this run, step and loop item (ADR 0056); never written anywhere.</summary>
    private string DerivePassword(Run run, Workflows.WorkflowNode node)
    {
        if (!passwords.IsConfigured)
        {
            throw new StepException("protect.no_master_key", "Verso has no master key (Secrets:MasterKey), so it can't make a password: ask an administrator to set one.", retryable: false);
        }

        return passwords.Derive(run.Execution.Id, node.Id, run.Iteration, ProtectPdfStep.Length(node.Config));
    }

    /// <summary>Puts the generated password back into the data under the step's result name, as the step did when it ran.</summary>
    private void MergeGeneratedPassword(Run run, Workflows.WorkflowNode node) =>
        run.Data = WithResult(run.Data, ProtectPdfStep.ResultName(node.Config), new JsonObject { ["password"] = DerivePassword(run, node) }, "protect.data_not_object");

    /// <summary>
    /// A resumed run after a Protect PDF step that locked the document: the locked copy is the run's document again and a generated password is derived
    /// again, but only with the master key it was made with (the step result's <c>keyId</c>): with another key the password would not open the file.
    /// </summary>
    private async Task RestoreProtectPdfAsync(Run run, Workflows.WorkflowNode node, ExecutionStep step, CancellationToken ct)
    {
        run.Document = await FindDocumentAsync(run.Execution.Id, node.Id, run.Iteration, ct)
            ?? throw new StepException("protect.restore", $"Step '{node.Title}' locked the document before, but the locked document can't be found.", retryable: false);
        if (ProtectPdfStep.Mode(node.Config) != ProtectPdfStep.Generated)
        {
            return;
        }

        string? keyId;
        using (var saved = JsonDocument.Parse(step.Result ?? "{}"))
        {
            keyId = saved.RootElement.TryGetProperty("keyId", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
        }

        if (!passwords.IsConfigured || keyId != passwords.KeyId)
        {
            throw new StepException("protect.restore", $"Step '{node.Title}' locked the document before, but the master key has changed since, so its password can't be given again.", retryable: false);
        }

        MergeGeneratedPassword(run, node);
    }

    /// <summary>
    /// Assemble document pack for real (ADR 0035): the documents this run generated earlier (same execution and loop item, not this step's own), in the
    /// order they were made, then, with 'received', the file the run started with (the File upload's file or every accepted Email inbox attachment), each
    /// read back and checked against its recorded SHA-256. ZIP: every part as is. Combined PDF: the PDF parts only, joined by the ADR 0005 combiner, the
    /// rest counted as skipped. Nothing to pack, too many parts or too many bytes is the data's fault: port 'failed' (Rejected pack.invalid when not
    /// connected). The result holds counts and the new document's name, never content.
    /// </summary>
    private async Task<Outcome> AssemblePackAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var execution = run.Execution;
        var zip = QuerySetting(node, "format") != "pdf";
        var includeReceived = node.Config.TryGetProperty("received", out var r) && r.ValueKind == JsonValueKind.True;
        if (await FindDocumentAsync(execution.Id, node.Id, run.Iteration, ct) is { } existing)
        {
            run.Document = existing;
            return new Outcome("success", new { mode = AssemblePackStep.ModeReal, documentId = existing.Id, fileName = existing.FileName, sizeBytes = existing.SizeBytes, sha256 = existing.Sha256, format = zip ? "zip" : "pdf" });
        }

        // ADR 0061: 'run' gathers the documents of every item (a pack after a For each's 'done' output); otherwise only this item's.
        var wholeRun = AssemblePackStep.WholeRun(node.Config);
        var maxParts = wholeRun ? AssemblePackStep.MaxPartsRun : AssemblePackStep.MaxParts;
        var generated = await db.Documents
            .Where(d => d.ExecutionId == execution.Id && (wholeRun || d.Iteration == run.Iteration) && d.NodeId != node.Id)
            .OrderBy(d => d.CreatedAt).ThenBy(d => d.Id)
            .ToListAsync(ct);
        var received = includeReceived ? await ReceivedFilesAsync(run, ct) : [];

        var all = generated.Count + received.Count;
        var chosenGenerated = zip ? generated : generated.Where(d => d.ContentType == Document.PdfContentType).ToList();
        var chosenReceived = zip ? received : received.Where(f => f.Extension == DocumentNames.Pdf).ToList();
        var count = chosenGenerated.Count + chosenReceived.Count;
        Outcome Failed(string code, string message) => new("failed", new { mode = AssemblePackStep.ModeReal, issues = new[] { new { code, message } } });
        if (count == 0)
        {
            return Failed("pack.no_documents", zip
                ? "There is no document to pack: no document was generated earlier on this path and no received file was included."
                : "There is no PDF to pack: no PDF was generated earlier on this path and no received PDF was included.");
        }

        if (count > maxParts)
        {
            return Failed("pack.too_many_documents", $"Found {count} files to pack; a pack holds at most {maxParts}.");
        }

        if (chosenGenerated.Sum(d => d.SizeBytes) + chosenReceived.Sum(f => (long)f.Content.Length) > AssemblePackStep.MaxBytes)
        {
            return Failed("pack.too_large", $"The files to pack are larger than {AssemblePackStep.MaxBytes / (1024 * 1024)} MB together.");
        }

        var parts = new List<PackPart>(count);
        foreach (var source in chosenGenerated)
        {
            var bytes = await store.ReadAsync(source.StorageKey, ct)
                ?? throw new StepException("pack.source_missing", $"The stored file of '{source.FileName}' is missing.", retryable: true);
            if (DocumentKeys.Sha256Hex(bytes) != source.Sha256)
            {
                throw new StepException("storage.integrity", $"The stored file of '{source.FileName}' doesn't match its recorded SHA-256.", retryable: true);
            }

            parts.Add(new PackPart(source.FileName, bytes));
        }

        parts.AddRange(chosenReceived.Select(f => new PackPart(f.FileName, f.Content)));

        byte[] content;
        int? pages = null;
        if (zip)
        {
            content = PackZip.Build(parts, clock.GetUtcNow());
        }
        else
        {
            try
            {
                var combined = combiner.Combine([.. parts.Select(p => new PdfPart(p.FileName, p.Content))], bookmarks: true);
                (content, pages) = (combined.Content, combined.PageCount);
            }
            catch (PdfCombineException ex)
            {
                throw new StepException("pack.invalid_pdf", ex.Message, retryable: false);
            }
        }

        var extension = zip ? DocumentNames.Zip : DocumentNames.Pdf;
        var key = DocumentKeys.Staging(execution.Id, node.Id, run.Iteration, extension);
        await store.WriteAsync(key, content, ct);

        var pattern = PatternText.Resolve(QuerySetting(node, "filename"), run.Data, run.Formats);
        var document = Document.Generate(
            execution.Id, node.Id, templateVersionId: null, DocumentNames.FileName(pattern.Text, extension), content.LongLength,
            DocumentKeys.Sha256Hex(content), store.Provider, key, clock.GetUtcNow(), iteration: run.Iteration,
            contentType: zip ? Document.ZipContentType : Document.PdfContentType);
        db.Documents.Add(document);
        run.Document = document;
        return new Outcome("success", new
        {
            mode = AssemblePackStep.ModeReal, documentId = document.Id, fileName = document.FileName, sizeBytes = document.SizeBytes, sha256 = document.Sha256,
            format = zip ? "zip" : "pdf", documents = count, received = chosenReceived.Count, skipped = all - count, pages,
            warnings = pattern.Missing.Select(p => $"filename: no value for '{p}'"),
        });
    }

    private sealed record ReceivedFile(string FileName, string Extension, byte[] Content);

    /// <summary>
    /// The file the run started with, read back from where its trigger staged it and checked against the staged row's SHA-256: the File upload's file, or
    /// every accepted Email inbox attachment in order. Another trigger (or a run whose reference doesn't match the staged row) has none.
    /// </summary>
    private async Task<List<ReceivedFile>> ReceivedFilesAsync(Run run, CancellationToken ct)
    {
        var execution = run.Execution;
        var trigger = run.Start;
        var staged = new List<(string Key, string Sha256, string Extension, string FileName)>();
        if (NodeCatalog.GivesUploadedFile(trigger.Type) && run.Data.TryGetProperty("upload", out var reference) && reference.ValueKind == JsonValueKind.Object
            && reference.TryGetProperty("id", out var uploadId) && uploadId.ValueKind == JsonValueKind.String && Guid.TryParse(uploadId.GetString(), out var id))
        {
            var upload = await db.Uploads.AsNoTracking().SingleOrDefaultAsync(u => u.Id == id, ct);
            if (upload is not null && upload.WorkflowId == execution.WorkflowId && execution.IdempotencyKey == Uploads.UploadService.KeyPrefix + upload.Id.ToString("N"))
            {
                staged.Add((DocumentKeys.Staging(execution.Id, trigger.Id, 0, upload.Extension), upload.Sha256, upload.Extension, upload.FileName));
            }
        }
        else if (trigger.Type == NodeCatalog.EmailInbox)
        {
            var rows = await db.MailAttachments.AsNoTracking()
                .Where(a => a.WorkflowId == execution.WorkflowId && a.RunKey == execution.IdempotencyKey)
                .OrderBy(a => a.Position).ToListAsync(ct);
            staged.AddRange(rows.Select(a => (DocumentKeys.Staging(execution.Id, $"{trigger.Id}-a{a.Position}", 0, a.Extension), a.Sha256, a.Extension, a.FileName)));
        }
        else if (trigger.Type == NodeCatalog.FormSubmission)
        {
            // ADR 0070: every file the run's form took, in form order.
            var rows = await db.Uploads.AsNoTracking()
                .Where(u => u.ExecutionId == execution.Id && u.Kind == UploadKind.FormFile && u.Position != null)
                .OrderBy(u => u.Position).ToListAsync(ct);
            staged.AddRange(rows.Select(u => (DocumentKeys.Staging(execution.Id, FormFileNode(trigger.Id, u.Position!.Value), 0, u.Extension), u.Sha256, u.Extension, u.FileName)));
        }

        var files = new List<ReceivedFile>(staged.Count);
        foreach (var (key, sha256, extension, fileName) in staged)
        {
            var bytes = await store.ReadAsync(key, ct)
                ?? throw new StepException("pack.source_missing", $"The stored copy of the received file '{fileName}' is missing.", retryable: true);
            if (DocumentKeys.Sha256Hex(bytes) != sha256)
            {
                throw new StepException("storage.integrity", $"The stored copy of the received file '{fileName}' doesn't match its recorded SHA-256.", retryable: true);
            }

            files.Add(new ReceivedFile(fileName, extension, bytes));
        }

        return files;
    }

    /// <summary>Largest file attached to an email (relays commonly refuse more).</summary>
    public const int MaxEmailAttachmentBytes = 10 * 1024 * 1024;

    /// <summary>
    /// Send email (ADR 0006): sends the step's text to the recipients through the SMTP relay, optionally with the run's current
    /// document (an HTML email file becomes the HTML body; any other file is attached), or with the path's latest HTML email as the body and its latest
    /// other document attached (ADR 0077). A recipient or text the data can't fill is
    /// a data problem (port 'failed', the run ends Rejected unless handled). A relay that is down or refuses is a technical failure
    /// (retried when it may pass). The result holds counts and the attachment's file name, never an address or the text.
    /// Delivery is at-least-once: if the Worker stops after the relay accepted the mail but before the step is saved, a retry sends it again.
    /// </summary>
    private async Task<Outcome> SendEmailAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        string Text(string name) => node.Config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        var issues = new List<object>();

        var to = PatternText.Resolve(Text("to"), run.Data, run.Formats);
        var (recipients, problem) = EmailAddresses.Parse(to.Text);
        if (problem is not null || recipients.Count == 0)
        {
            issues.Add(new { code = "email.recipient_invalid", message = problem ?? "There is no recipient: the 'To' setting resolved to nothing." });
        }

        // The subject is the step's own, or the one of the HTML email it sends (ADR 0079), known once that file is read below.
        var fromEmail = Workflows.EmailFileRules.SubjectFromEmail(node.Config);
        var subject = PatternText.Resolve(fromEmail ? "" : Text("subject"), run.Data, run.Formats);
        var subjectLine = EmailAddresses.OneLine(subject.Text);
        if (!fromEmail && subjectLine.Length == 0)
        {
            issues.Add(new { code = "email.subject_empty", message = "The subject resolved to nothing." });
        }

        var body = PatternText.Resolve(Text("body"), run.Data, run.Formats);
        if (issues.Count > 0)
        {
            return new Outcome("failed", new { issues });
        }

        var warnings = subject.Missing.Select(p => $"subject: no value for '{p}'").Concat(body.Missing.Select(p => $"body: no value for '{p}'")).ToList();
        var attachments = new List<EmailAttachment>();
        string? html = null;
        string? attached = null;
        async Task<byte[]> ReadAsync(Document document)
        {
            var bytes = await store.ReadAsync(document.StorageKey, ct)
                ?? throw new StepException("storage.missing", "The generated document is missing from storage.", retryable: true);
            return DocumentKeys.Sha256Hex(bytes) == document.Sha256
                ? bytes
                : throw new StepException("storage.integrity", "The stored document doesn't match its recorded SHA-256.", retryable: true);
        }

        var attach = Text("attach");
        if (attach is "document" or NodeCatalog.AttachHtmlAndDocument)
        {
            var both = attach == NodeCatalog.AttachHtmlAndDocument;
            var message = both
                ? run.Files.Html ?? throw new StepException("email.no_html", "There is no HTML email to use as the message: put a Generate HTML email step before Send email on this path, or change 'Attach'.", retryable: false)
                : null;
            var document = (both ? run.Files.File : run.Document)
                ?? throw new StepException("email.no_document", "There is no generated document to attach: put a Generate step before Send email on this path, or set 'Attach' to nothing.", retryable: false);
            if (document.SizeBytes > MaxEmailAttachmentBytes)
            {
                throw new StepException("email.attachment_too_large", $"'{document.FileName}' is larger than {MaxEmailAttachmentBytes / (1024 * 1024)} MB.", retryable: false);
            }

            if (message is not null)
            {
                html = System.Text.Encoding.UTF8.GetString(await ReadAsync(message));
            }

            var bytes = await ReadAsync(document);
            if (document.ContentType == Document.HtmlContentType)
            {
                html = System.Text.Encoding.UTF8.GetString(bytes);
            }
            else
            {
                attachments.Add(new EmailAttachment(document.FileName, document.ContentType, bytes));
            }

            attached = document.FileName;
        }

        if (fromEmail)
        {
            subjectLine = html is null
                ? throw new StepException("email.no_html", "The subject comes from the HTML email, but this step doesn't send one: put a Generate HTML email step before it on this path, or type the subject in Send email.", retryable: false)
                : EmailAddresses.OneLine(GenerateEmailStep.SubjectOf(html) ?? "");
            if (subjectLine.Length == 0)
            {
                throw new StepException("email.subject_empty", "The HTML email has no subject.", retryable: false);
            }
        }

        // Mail programs don't show pictures held inside the HTML: they travel as inline parts of the message.
        IReadOnlyList<EmailPicture> pictures = [];
        if (html is not null)
        {
            (html, pictures) = GenerateEmailStep.InlinePictures(html);
            if (pictures.Sum(p => (long)p.Content.Length) + attachments.Sum(a => (long)a.Content.Length) > MaxEmailAttachmentBytes)
            {
                throw new StepException("email.attachment_too_large", $"The pictures and the attachment are larger than {MaxEmailAttachmentBytes / (1024 * 1024)} MB together.", retryable: false);
            }
        }

        var relay = EmailRelays.Resolve(Text("relay"));
        if (!EmailRelays.IsValidKey(relay))
        {
            throw new StepException("email.relay_unknown", "The 'Email connection' setting is not a valid relay key (lower-case letters, digits and hyphens).", retryable: false);
        }

        string messageId;
        try
        {
            messageId = await email.SendAsync(new EmailMessage(recipients, subjectLine, body.Text, html, attachments, relay, pictures), ct);
        }
        catch (EmailSendException ex)
        {
            throw new StepException(ex.Code, ex.Message, ex.Retryable);
        }

        return new Outcome("sent", new { relay, recipients = recipients.Count, attachment = attached, htmlBody = html is not null, messageId, warnings });
    }

    /// <summary>
    /// Query database (ADR 0019): runs the step's one SELECT on the named Database connection, its @parameters bound from the run data, and merges what it
    /// read into the data under the result name (one row an object, several rows a list; an existing field of that name is replaced). A parameter whose path
    /// has no value, or holds an object or a list, is the data's fault: port 'failed' (the run ends Rejected unless handled) and the database is not called.
    /// A failure of the query itself is technical (the author's SQL, the connection or the database): retried when it may pass, otherwise the run fails.
    /// Zero rows leave by 'not-found' with the data unchanged. The result holds counts, column names and the connection key; never a value, never the SQL.
    /// </summary>
    private async Task<Outcome> QueryDatabaseAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var (bound, issues) = QueryParameters(node, run.Data);
        if (issues.Count > 0)
        {
            return new Outcome("failed", new { issues });
        }

        var connection = QuerySetting(node, "connection");
        var read = await RunQueryAsync(node, connection, bound, ct);
        if (read.Rows.Count == 0)
        {
            return new Outcome("not-found", QueryResult(read, connection));
        }

        run.Data = WithQueryResult(node, run.Data, read);
        return new Outcome("found", QueryResult(read, connection));
    }

    /// <summary>
    /// Run command (ADR 0052): runs the shared database command the step names (the copy frozen on the workflow version; a test run the current one) with
    /// values from the run data, through the same read-only query service as Query database and a Call stored procedure step that reads, with the same rules
    /// for values, failures and retries. The result holds counts, the command's key and revision and the connection key; never a value, never the SQL.
    /// </summary>
    private async Task<Outcome> RunCommandAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var (bound, issues) = QueryParameters(node, run.Data);
        if (issues.Count > 0)
        {
            return new Outcome(RunCommandStep.Failed, new { issues });
        }

        var command = CommandOf(run, node);
        var read = await RunQueryAsync(CommandQuery(command, bound), ct);
        var result = new
        {
            command = RunCommandStep.Command(node.Config), revision = command.Revision, kind = command.Kind, rows = read.Rows.Count, columns = read.Columns,
            truncated = read.Truncated, durationMs = read.DurationMs, connection = command.Connection,
        };
        if (read.Rows.Count == 0)
        {
            return new Outcome(RunCommandStep.NotFound, result);
        }

        run.Data = WithQueryResult(node, run.Data, read);
        return new Outcome(RunCommandStep.Found, result);
    }

    private static Workflows.FrozenCommand CommandOf(Run run, Workflows.WorkflowNode node) =>
        run.Commands.TryGetValue(RunCommandStep.Command(node.Config), out var command)
            ? command
            : throw new StepException("command.missing", $"Step '{node.Title}' names a database command this workflow version does not have.", retryable: false);

    private static DatabaseQueryRequest CommandQuery(Workflows.FrozenCommand command, IReadOnlyDictionary<string, object?> bound) =>
        new(command.Connection, command.Text, bound, command.MaxRows, TimeSpan.FromSeconds(command.TimeoutSeconds), Procedure: command.Kind == RunCommandStep.Procedure);

    private static string QuerySetting(Workflows.WorkflowNode node, string name) =>
        node.Config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    private static int QueryNumber(Workflows.WorkflowNode node, string name, int fallback) =>
        node.Config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : fallback;

    /// <summary>The step result: counts and names only (the API returns step results to every reader of the execution).</summary>
    private static object QueryResult(DatabaseQueryResult read, string connection) =>
        new { rows = read.Rows.Count, columns = read.Columns, truncated = read.Truncated, durationMs = read.DurationMs, connection };

    /// <summary>
    /// The values for the step's parameters, read from <paramref name="data"/> with the same dotted paths as every other step. Only text, numbers and
    /// true/false can be bound. Issues name the parameter and its path, never a value.
    /// </summary>
    private static (Dictionary<string, object?> Bound, List<object> Issues) QueryParameters(Workflows.WorkflowNode node, JsonElement data)
    {
        var bound = new Dictionary<string, object?>(StringComparer.Ordinal);
        var issues = new List<object>();
        var (mappings, problem) = DatabaseQueryStep.ParseParameters(QuerySetting(node, "parameters"));
        if (problem is not null)
        {
            // Checked when the workflow was published, so only a definition changed outside Verso gets here: the author's mistake, not the data's.
            throw new StepException("sql.bad_parameter", problem, retryable: false);
        }

        foreach (var (name, path) in mappings)
        {
            if (!DataPath.TryResolve(data, path, out var value))
            {
                issues.Add(new { code = "query.parameter_missing", message = $"Parameter '{name}' has no value: '{path}' is missing or null in the data (an empty text is a value).", field = path });
                continue;
            }

            var scalar = Scalar(value);
            if (scalar is null)
            {
                issues.Add(new { code = "query.parameter_invalid", message = $"Parameter '{name}': '{path}' holds {(value.ValueKind == JsonValueKind.Array ? "a list" : "a group of fields")}; only text, a number or true/false can be passed.", field = path });
                continue;
            }

            bound[name] = scalar;
        }

        return (bound, issues);
    }

    /// <summary>A value that can be passed as a database parameter: text, a number or true/false; null for anything else (a list, a group of fields, null).</summary>
    private static object? Scalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when value.TryGetInt64(out var whole) => whole,
        JsonValueKind.Number when value.TryGetDecimal(out var exact) => exact,
        JsonValueKind.Number => value.GetDouble(),
        _ => null,
    };

    /// <summary>Runs the step's query. A failure becomes a technical <see cref="StepException"/> with Verso's own message (never the driver's text or a value).</summary>
    private Task<DatabaseQueryResult> RunQueryAsync(Workflows.WorkflowNode node, string connection, IReadOnlyDictionary<string, object?> bound, CancellationToken ct) =>
        RunQueryAsync(new DatabaseQueryRequest(connection, QuerySetting(node, "sql"), bound,
            QueryNumber(node, "maxRows", 1), TimeSpan.FromSeconds(QueryNumber(node, "timeoutSeconds", 15))), ct);

    /// <summary>Runs <paramref name="request"/> (Query database and Lookup / enrich), mapping failures as above.</summary>
    private async Task<DatabaseQueryResult> RunQueryAsync(DatabaseQueryRequest request, CancellationToken ct)
    {
        DatabaseQueryResult read;
        try
        {
            read = await query.RunAsync(request, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The service reports failures as results; anything else is unexpected and its text could name the server or the login, so it is not kept.
            throw new StepException("db.query_failed", DatabaseQueryMessages.For("db.query_failed"), retryable: false); // final, as in DatabaseQueryService: an unknown failure is not retried blindly
        }

        if (!read.Ok)
        {
            throw new StepException(read.Code!, read.Message ?? DatabaseQueryMessages.For(read.Code!), read.Retryable);
        }

        return read;
    }

    /// <summary>The data with the rows stored under the result name at the top level: one row an object, several a list. A field of that name is replaced.</summary>
    private static JsonElement WithQueryResult(Workflows.WorkflowNode node, JsonElement data, DatabaseQueryResult read)
    {
        EnsureRecord(data, "query.data_not_object");
        JsonNode? rows;
        try
        {
            rows = read.Rows.Count == 1
                ? JsonSerializer.SerializeToNode(read.Rows[0], Json)
                : JsonSerializer.SerializeToNode(read.Rows, Json);
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException or ArgumentException)
        {
            throw new StepException("query.value_unsupported", "A column has a type that can't be added to the data. Convert it in the query, for example with CAST(... AS varchar).", retryable: false);
        }

        return WithResult(data, QuerySetting(node, "resultName"), rows, "query.data_not_object");
    }

    /// <summary>A step result can only be added to a record: data whose root is not a JSON object fails the step (not retryable) with <paramref name="code"/>.</summary>
    private static void EnsureRecord(JsonElement data, string code)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            throw new StepException(code, "The run's data isn't a record (a JSON object), so the result can't be added to it.", retryable: false);
        }
    }

    /// <summary>
    /// The data with <paramref name="value"/> stored under <paramref name="resultName"/> at the top level (a field of that name is replaced). Shared by Query
    /// database and Fetch from API so both merge identically. The same rebuild as the Map, Transform and Merge steps: parse to a mutable tree, change it, and
    /// read it back as an element that owns its memory.
    /// </summary>
    private static JsonElement WithResult(JsonElement data, string resultName, JsonNode? value, string notRecordCode)
    {
        EnsureRecord(data, notRecordCode);
        var root = (JsonObject)JsonNode.Parse(data.GetRawText())!;
        root[resultName] = value;
        return JsonSerializer.Deserialize<JsonElement>(root.ToJsonString());
    }

    /// <summary>
    /// Fetch from API: sends one GET to the named API connection, its path and query values filled from the run data, and merges the JSON answer into the data
    /// under the result name at the top level, exactly as Query database merges its rows (a field of that name is replaced). A value the data can't give
    /// (missing or null, a list or a group, text that can't be sent, a path piece that would be empty, . or ..) is the data's fault: port 'failed' (the run ends
    /// Rejected unless handled) and the API is not called. A failure of the call is technical: retried when it may pass (timeouts, unreachable, 5xx, 429),
    /// otherwise the run fails. HTTP 404, an empty answer or a JSON null leave by 'not-found' with the data unchanged. The result holds the HTTP status, the
    /// duration, the answer's size and the connection key; never the path, a query value, the answer or a secret.
    /// </summary>
    private async Task<Outcome> FetchApiAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var (request, issues) = FetchRequest(node, run.Data);
        if (request is null)
        {
            return new Outcome("failed", new { issues });
        }

        var fetched = await RunFetchAsync(request, ct);
        if (!HasAnswer(fetched))
        {
            return new Outcome("not-found", FetchResult(fetched, request.ConnectionKey));
        }

        run.Data = WithFetchResult(node, run.Data, fetched);
        return new Outcome("found", FetchResult(fetched, request.ConnectionKey));
    }

    /// <summary>
    /// Get SharePoint file (ADR 0097, stage 2): fetches the file at the step's path, keeps it in the document store under this step's staging key and adds
    /// <c>{ name, size, contentType, modifiedAt }</c>, with the text of a text file, to the data under the result name. A PDF becomes the run's current
    /// document. A path the data can't make and a file of the wrong type or size take 'failed'; no file at the path takes 'not-found'. Every other problem is
    /// technical: retried when it may pass, and not before the time SharePoint asked for. The audit holds the size and SHA-256, never the name or path.
    /// </summary>
    private async Task<Outcome> GetSharePointFileAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var settings = SharePoint.SharePointFileSettings.Parse(node.Config);
        if (settings.Problems().Select(p => p.Message).FirstOrDefault() is { } problem)
        {
            throw new StepException("sharepoint.bad_settings", problem, retryable: false); // checked at publish: only a definition changed outside Verso gets here
        }

        EnsureRecord(run.Data, "sharepoint.data_not_object");
        var (path, issues) = SharePoint.SharePointPathTemplate.Resolve(settings.Path, run.Data);
        if (path is null)
        {
            return new Outcome(FetchFileStep.Failed, new { connection = settings.Connection, issues });
        }

        FileFetchResult fetched;
        try
        {
            fetched = await sharePoint.RunAsync(new SharePoint.SharePointFileRequest(
                settings.Connection, settings.Site, settings.Library, path, settings.Types, Uploads.UploadRules.MaxBytes(settings.MaxSize, Uploads.UploadRules.DefaultCeilingBytes)), ct);
        }
        catch (SharePoint.SharePointException ex)
        {
            throw SharePointFailed(ex);
        }

        return await KeepFetchedFileAsync(run, node, fetched, settings.Connection, settings.ResultName, ExecutionService.Actions.SharePointFileFetched, ct);
    }

    /// <summary>
    /// Get Azure Blob file (ADR 0098, stage 2): as Get SharePoint file, from a container of Azure Blob Storage. An archived file and one that isn't a block
    /// blob take 'failed' too.
    /// </summary>
    private Task<Outcome> GetAzureBlobFileAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var settings = AzureBlob.AzureBlobFileSettings.Parse(node.Config);
        return GetCloudFileAsync(run, node, settings.Problems(), AzureBlob.AzureBlobFileSettings.PathTemplate, settings.Path, settings.Connection, settings.ResultName,
            path => azureBlob.RunAsync(new AzureBlob.AzureBlobFileRequest(
                settings.Connection, settings.Container, path, settings.Types, Uploads.UploadRules.MaxBytes(settings.MaxSize, Uploads.UploadRules.DefaultCeilingBytes)), ct),
            AzureBlob.AzureBlobMessages.For, ExecutionService.Actions.AzureBlobFileFetched, ct);
    }

    /// <summary>Get S3 file (ADR 0099, stage 2): as Get SharePoint file, from a bucket of Amazon S3. An archived file takes 'failed' too.</summary>
    private Task<Outcome> GetS3FileAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var settings = S3.S3FileSettings.Parse(node.Config);
        return GetCloudFileAsync(run, node, settings.Problems(), S3.S3FileSettings.PathTemplate, settings.Path, settings.Connection, settings.ResultName,
            path => s3.RunAsync(new S3.S3FileRequest(
                settings.Connection, settings.Bucket, path, settings.Types, Uploads.UploadRules.MaxBytes(settings.MaxSize, Uploads.UploadRules.DefaultCeilingBytes)), ct),
            S3.S3Messages.For, ExecutionService.Actions.S3FileFetched, ct);
    }

    /// <summary>What Get Azure Blob file and Get S3 file share. A file replaced or damaged while it was read is asked for again.</summary>
    private async Task<Outcome> GetCloudFileAsync(
        Run run, Workflows.WorkflowNode node, IEnumerable<(string Field, string Message)> problems, FilePathTemplate template, string pathText, string connection, string resultName,
        Func<string, Task<FileFetchResult>> fetch, Func<string, string> message, string auditAction, CancellationToken ct)
    {
        var prefix = template.CodePrefix;
        if (problems.Select(p => p.Message).FirstOrDefault() is { } problem)
        {
            throw new StepException(prefix + ".bad_settings", problem, retryable: false); // checked at publish: only a definition changed outside Verso gets here
        }

        EnsureRecord(run.Data, prefix + ".data_not_object");
        var (path, issues) = template.Resolve(pathText, run.Data);
        if (path is null)
        {
            return new Outcome(FetchFileStep.Failed, new { connection, issues });
        }

        FileFetchResult fetched;
        try
        {
            fetched = await fetch(path);
        }
        catch (CloudFiles.CloudStorageException ex)
        {
            throw new StepException(ex.Code, message(ex.Code),
                retryable: ex.Code[(ex.Code.IndexOf('.', StringComparison.Ordinal) + 1)..] is "throttled" or "timeout" or "unreachable" or "unavailable" or "file_changed" or "content_mismatch",
                ex.RetryAfter);
        }

        return await KeepFetchedFileAsync(run, node, fetched, connection, resultName, auditAction, ct);
    }

    /// <summary>What a fetch gave, as the step's outcome: a file is stored, put in the data and, when it is a PDF, made the run's document.</summary>
    private async Task<Outcome> KeepFetchedFileAsync(
        Run run, Workflows.WorkflowNode node, FileFetchResult fetched, string connection, string resultName, string auditAction, CancellationToken ct)
    {
        if (fetched.Refused is { } refused)
        {
            return new Outcome(FetchFileStep.Failed, new { connection, issues = new[] { new { code = refused.Code, message = refused.Message } } });
        }

        if (fetched.File is not { } file)
        {
            return new Outcome(FetchFileStep.NotFound, new { connection });
        }

        var execution = run.Execution;
        var key = DocumentKeys.Staging(execution.Id, node.Id, run.Iteration, file.Type.Extension);
        await store.WriteAsync(key, file.Content, ct);
        var stored = new FetchedStoredFile(node.Id, run.Iteration, file.Name, file.Type.Extension, file.Type.ContentType, file.Content.LongLength,
            DocumentKeys.Sha256Hex(file.Content), FetchFileStep.Time(file.Modified));
        run.Data = WithFetchedFile(run.Data, resultName, stored, Uploads.UploadService.ContentFields(file.Content, file.Type));
        if (stored.ContentType == Document.PdfContentType)
        {
            var document = Document.Generate(
                execution.Id, node.Id, templateVersionId: null, Uploads.UploadService.StoredName(file.Name, file.Type.Extension), stored.Size,
                stored.Sha256, store.Provider, key, clock.GetUtcNow(), iteration: run.Iteration, contentType: Document.PdfContentType);
            db.Documents.Add(document);
            run.Document = document;
        }

        // Saved with the step's success (the same SaveChanges in RunStepAsync).
        db.AuditEntries.Add(AuditEntry.Record(
            auditAction, ExecutionService.EntityType, execution.Id.ToString(), ActorId, ActorName, clock.GetUtcNow(),
            JsonSerializer.Serialize(new { executionId = execution.Id, nodeId = node.Id, iteration = run.Iteration, connection, size = stored.Size, sha256 = stored.Sha256 }),
            execution.CorrelationId));
        return new Outcome(FetchFileStep.Found, stored.Result(connection));
    }

    /// <summary>The fetched file in the data under the result name; its text is left out when the data would grow over the limit.</summary>
    private static JsonElement WithFetchedFile(JsonElement data, string resultName, FetchedStoredFile file, JsonObject? content)
    {
        var value = FetchFileStep.Reference(file.FileName, file.Size, file.ContentType, file.ModifiedAt);
        if (content is not null)
        {
            var full = (JsonObject)value.DeepClone();
            foreach (var (name, text) in content)
            {
                full[name] = text?.DeepClone();
            }

            var withText = WithResult(data, resultName, full, "fetch.data_not_object");
            if (JsonSerializer.Serialize(withText, Uploads.UploadService.PayloadJson).Length <= ExecutionService.MaxDataChars) // measured as for an uploaded file
            {
                return withText;
            }
        }

        return WithResult(data, resultName, value, "fetch.data_not_object");
    }

    /// <summary>A connection or service problem: retried when it may pass, and not before the time SharePoint asked for.</summary>
    private static StepException SharePointFailed(SharePoint.SharePointException ex) => new(ex.Code, SharePoint.SharePointMessages.For(ex.Code),
        retryable: ex.Code is "sharepoint.throttled" or "sharepoint.timeout" or "sharepoint.unreachable" or "sharepoint.unavailable", ex.RetryAfter);

    /// <summary>On resume the stored copy is used; the storage is not asked again.</summary>
    private async Task RestoreFetchedFileAsync(Run run, Workflows.WorkflowNode node, ExecutionStep step, CancellationToken ct)
    {
        var file = FetchedStoredFile.Read(step) ?? throw Lost();
        var type = Uploads.UploadRules.Types.Values.FirstOrDefault(t => t.Extension == file.Extension) ?? throw Lost();
        JsonObject? content = null;
        if (type.IsText || type.Extension == Ingestion.ExcelWorkbook.Extension)
        {
            var bytes = await store.ReadAsync(file.Key(run.Execution.Id), ct) ?? throw Lost();
            if (DocumentKeys.Sha256Hex(bytes) != file.Sha256)
            {
                throw Lost();
            }

            content = Uploads.UploadService.ContentFields(bytes, type);
        }

        run.Data = WithFetchedFile(run.Data, QuerySetting(node, "resultName").Trim(), file, content);
        if (file.ContentType == Document.PdfContentType)
        {
            run.Document = await FindDocumentAsync(run.Execution.Id, node.Id, run.Iteration, ct) ?? throw Lost();
        }

        StepException Lost() => new(FetchFileStep.CodePrefix(node.Type) + ".restore", $"Step '{node.Title}' fetched its file before, but the stored copy can't be used any more.", retryable: false);
    }

    /// <summary>The step result: the HTTP status, counts and the connection key only (the API returns step results to every reader of the execution).</summary>
    private static object FetchResult(ApiFetchResult fetched, string connection) =>
        new { status = fetched.HttpStatus, durationMs = fetched.DurationMs, responseBytes = fetched.ResponseBytes, connection };

    /// <summary>A JSON null answer counts as no answer: merging it would only blank the field (a 404, an empty answer and null all mean "nothing found").</summary>
    private static bool HasAnswer(ApiFetchResult fetched) => fetched.Found && fetched.Body!.Value.ValueKind != JsonValueKind.Null;

    /// <summary>
    /// The request for the step, its path and query values filled from <paramref name="data"/> (<see cref="ApiPathTemplate.Resolve"/> and
    /// <see cref="ApiFetchStep.ResolveQuery"/>). Null with the issues (path ones first) when the data can't give a value; issues name paths, never a value.
    /// </summary>
    private static (ApiFetchRequest? Request, List<object> Issues) FetchRequest(Workflows.WorkflowNode node, JsonElement data)
    {
        // Both are checked when the workflow was published, so only a definition changed outside Verso gets here: the author's mistake, not the data's.
        var template = QuerySetting(node, "path");
        if (ApiPathTemplate.Validate(template) is { } pathProblem)
        {
            throw new StepException("fetch.bad_path", pathProblem, retryable: false);
        }

        var (lines, queryProblem) = ApiFetchStep.ParseQuery(QuerySetting(node, "query"));
        if (queryProblem is not null)
        {
            throw new StepException("fetch.bad_query", queryProblem, retryable: false);
        }

        var (path, pathIssues) = ApiPathTemplate.Resolve(template, data);
        var (pairs, queryIssues) = ApiFetchStep.ResolveQuery(lines, data);
        var issues = pathIssues.Concat(queryIssues).ToList();
        if (issues.Count > 0 || path is null)
        {
            return (null, issues);
        }

        // The service clamps the limits again (1 KB..256 KB, 1..60 s); clamped here too so the request says what will happen.
        var maxBytes = Math.Clamp(QueryNumber(node, "maxResponseKB", 64), 1, 256) * 1024;
        var timeout = TimeSpan.FromSeconds(Math.Clamp(QueryNumber(node, "timeoutSeconds", 15), 1, 60));
        return (new ApiFetchRequest(QuerySetting(node, "connection"), path, pairs, maxBytes, timeout), issues);
    }

    /// <summary>
    /// Sends the request. A failure becomes a <see cref="StepException"/> with the service's code, Verso's own message and its retryability (only timeouts,
    /// unreachable, 5xx and 429 are retryable). An exception escaping the service itself (it reports failures as results, and already maps a sender's surprise
    /// to a retryable api.unreachable) is unexpected and its text could carry the address or a secret: it is not kept, and the failure is final, as for the
    /// database steps (an unknown failure is not retried blindly). A cancellation is left to RunStepAsync.
    /// </summary>
    private async Task<ApiFetchResult> RunFetchAsync(ApiFetchRequest request, CancellationToken ct)
    {
        ApiFetchResult fetched;
        try
        {
            fetched = await apiFetch.RunAsync(request, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new StepException("api.unreachable", ApiFetchMessages.For("api.unreachable"), retryable: false);
        }

        if (!fetched.Ok)
        {
            throw new StepException(fetched.Code!, fetched.Message ?? ApiFetchMessages.For(fetched.Code!), fetched.Retryable);
        }

        return fetched;
    }

    /// <summary>The data with the answer merged under the result name (see <see cref="WithResult"/>). An answer nested so deep that one more level can't be kept fails the step.</summary>
    private static JsonElement WithFetchResult(Workflows.WorkflowNode node, JsonElement data, ApiFetchResult fetched)
    {
        EnsureRecord(data, "fetch.data_not_object");
        try
        {
            return WithResult(data, QuerySetting(node, "resultName"), JsonNode.Parse(fetched.Body!.Value.GetRawText()), "fetch.data_not_object");
        }
        catch (JsonException)
        {
            // The sender accepts answers up to 64 levels deep; under the result name the data would be one level deeper than JSON readers accept.
            throw new StepException("fetch.answer_too_deep", "The API's answer is nested too deeply to be added to the data. Ask the API for less, or a flatter answer.", retryable: false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            // JSON allows a "\uD800" escape (a lone surrogate) and the sender accepts it, but it is not text .NET can read back: the answer can't be kept. Final
            // (the same answer would fail again); the exception's text is not kept.
            throw new StepException("fetch.answer_unsupported", "The API's answer contains text that can't be added to the data (an incomplete Unicode character).", retryable: false);
        }
    }

    /// <summary>
    /// Extract fields (ADR 0027): reads the file the trigger staged (the uploaded file or the n-th accepted email attachment), turns it into text (PDF text layer,
    /// or a text file), asks the model on the step's API connection for the declared fields, and checks every value itself (text must occur in the document,
    /// numbers and dates must parse). The accepted values (null for the rest) are merged into the data under the result name. No issue: 'extracted'; a missing
    /// or doubtful value, or a document cut to the size limit: 'needs-review' (the run ends Rejected unless handled). No file, a scan without text, an
    /// unsupported or unreadable file: 'failed' (the data's fault; nothing is sent). A failure of the call is technical: retried when it may pass.
    /// The result holds the accepted values and the issues (they come from the run's own file and the approver needs them); never the text or the raw answer.
    /// </summary>
    private async Task<Outcome> ExtractFieldsAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var (fields, problem) = ExtractFieldsStep.ParseFields(QuerySetting(node, "fields"));
        if (problem is not null)
        {
            throw new StepException("extract.bad_fields", problem, retryable: false); // checked at publish: only a definition changed outside Verso gets here
        }

        EnsureRecord(run.Data, "extract.data_not_object");
        var source = await ExtractSourceAsync(run, node, ct);
        if (source.Issue is { } missing)
        {
            return new Outcome("failed", new { issues = new[] { missing } });
        }

        var withPictures = QuerySetting(node, "reading") == ExtractFieldsStep.ReadingPictures; // ADR 0090
        var document = await ReadDocumentAsync(source, ct, withPictures);
        if (document.Problem is { } unreadable)
        {
            return new Outcome("failed", new { issues = new[] { new ExtractIssue(null, unreadable, ExtractTextMessage(unreadable)) } });
        }

        var connection = QuerySetting(node, "connection");
        var model = QuerySetting(node, "model");
        var timeout = TimeSpan.FromSeconds(Math.Clamp(QueryNumber(node, "timeoutSeconds", ExtractFieldsStep.DefaultTimeoutSeconds), ExtractFieldsStep.MinTimeoutSeconds, ExtractFieldsStep.MaxTimeoutSeconds));
        AiExtractResult answered;
        try
        {
            answered = await aiExtract.RunAsync(new AiExtractRequest(connection, model, fields, document.Text!, timeout) { Pictures = document.Pictures, Use = Use(AiUse.ExtractFields, run, node) }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new StepException("api.unreachable", AiExtractMessages.For("api.unreachable"), retryable: false); // unexpected; its text is not kept
        }

        if (answered.Declined)
        {
            return new Outcome("failed", DeclinedResult(connection, model, answered));
        }

        if (!answered.Ok)
        {
            throw new StepException(answered.Code!, answered.Message ?? AiExtractMessages.For(answered.Code!), answered.Retryable);
        }

        JsonObject values;
        List<ExtractIssue> issues;
        List<string>? fromPicture = null;
        if (document.Pictures.Count > 0)
        {
            (values, issues, fromPicture) = ExtractFieldsStep.CheckPictures(fields, answered.Answer!.Value, document.OwnText ?? "");
        }
        else
        {
            (values, issues) = ExtractFieldsStep.Check(fields, answered.Answer!.Value, document.Text!);
        }

        if (document.Truncated)
        {
            issues.Add(new ExtractIssue(null, "truncated", ExtractFieldsStep.MessageFor(null, "truncated")));
        }

        issues.AddRange(withPictures
            ? ExtractFieldsStep.PictureIssues(document.Ocr, document.Pictures.Count, document.PicturesLeftOut)
            : ExtractFieldsStep.OcrIssues(document.Ocr, QuerySetting(node, "ocrReview")));

        run.Data = WithResult(run.Data, QuerySetting(node, "resultName"), values.DeepClone(), "extract.data_not_object");
        return new Outcome(issues.Count == 0 ? "extracted" : "needs-review", new
        {
            connection, provider = answered.Provider, model, durationMs = answered.DurationMs, tokens = TokensOf(answered), characters = document.Characters, pages = document.Pages, truncated = document.Truncated,
            ocr = OcrResult(document.Ocr), pictures = withPictures ? new { sent = document.Pictures.Count, leftOut = document.PicturesLeftOut } : null, fromPicture, fields = values, issues,
        });
    }

    /// <summary>
    /// Classify document (ADR 0028): reads the file the trigger staged, exactly as Extract fields does, asks the model on the step's API connection for one of the
    /// author's categories, and leaves by that category's output; by 'unsure' when the model can't tell or names something not on the list (the run ends
    /// Rejected unless handled). No file, a scan without text, an unsupported or unreadable file: 'failed' (nothing is sent). The chosen category is merged
    /// into the data as { category } under the result name and kept in the step result; never the text or the raw answer.
    /// </summary>
    private async Task<Outcome> ClassifyDocumentAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var (categories, problem) = ClassifyDocumentStep.ParseCategories(QuerySetting(node, "categories"));
        if (problem is not null)
        {
            throw new StepException("classify.bad_categories", problem, retryable: false); // checked at publish: only a definition changed outside Verso gets here
        }

        EnsureRecord(run.Data, "classify.data_not_object");
        var source = await ExtractSourceAsync(run, node, ct);
        if (source.Issue is { } missing)
        {
            return new Outcome(ClassifyDocumentStep.Failed, new { issues = new[] { missing } });
        }

        var document = await ReadDocumentAsync(source, ct);
        if (document.Problem is { } unreadable)
        {
            return new Outcome(ClassifyDocumentStep.Failed, new { issues = new[] { new ExtractIssue(null, unreadable, ExtractTextMessage(unreadable)) } });
        }

        if (document.Ocr is { LowConfidence: true })
        {
            // ADR 0068: a scan OCR read poorly is not classified on a guess; the model is not asked.
            run.Data = WithResult(run.Data, QuerySetting(node, "resultName"), new JsonObject { ["category"] = ClassifyDocumentStep.Unsure }, "classify.data_not_object");
            return new Outcome(ClassifyDocumentStep.Unsure, new
            {
                category = ClassifyDocumentStep.Unsure, pages = document.Pages, ocr = OcrResult(document.Ocr),
                issues = new[] { new ExtractIssue(null, "ocr_low_confidence", ExtractFieldsStep.MessageFor(null, "ocr_low_confidence")) },
            });
        }

        var connection = QuerySetting(node, "connection");
        var model = QuerySetting(node, "model");
        var timeout = TimeSpan.FromSeconds(Math.Clamp(QueryNumber(node, "timeoutSeconds", ExtractFieldsStep.DefaultTimeoutSeconds), ExtractFieldsStep.MinTimeoutSeconds, ExtractFieldsStep.MaxTimeoutSeconds));
        AiExtractResult answered;
        try
        {
            answered = await aiExtract.ClassifyAsync(new AiClassifyRequest(connection, model, categories, document.Text!, timeout) { Use = Use(AiUse.ClassifyDocument, run, node) }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new StepException("api.unreachable", AiExtractMessages.For("api.unreachable"), retryable: false); // unexpected; its text is not kept
        }

        if (answered.Declined)
        {
            return new Outcome(ClassifyDocumentStep.Failed, DeclinedResult(connection, model, answered));
        }

        if (!answered.Ok)
        {
            throw new StepException(answered.Code!, answered.Message ?? AiExtractMessages.For(answered.Code!), answered.Retryable);
        }

        var category = ClassifyDocumentStep.Read(categories, answered.Answer!.Value);
        run.Data = WithResult(run.Data, QuerySetting(node, "resultName"), new JsonObject { ["category"] = category }, "classify.data_not_object");
        return new Outcome(category, new
        {
            connection, provider = answered.Provider, model, category, durationMs = answered.DurationMs, tokens = TokensOf(answered), characters = document.Characters, pages = document.Pages, truncated = document.Truncated,
            ocr = OcrResult(document.Ocr),
        });
    }

    /// <summary>
    /// Draft text (ADR 0030): reads the step's facts from the run data (only those, never the rest), asks the model on the step's API connection for a short plain
    /// text following the author's instructions, and keeps Verso's version of it (plain text, at most the word limit). The draft is merged as { text } under
    /// the result name and kept in the step result (a person reviews it next: the 'drafted' output always leads to a Human review). A fact the data can't give
    /// is the data's fault: 'failed', nothing is sent. Call failures are those of the other AI steps.
    /// </summary>
    private async Task<Outcome> DraftTextAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var (items, problem) = DraftTextStep.ParseFacts(QuerySetting(node, "facts"));
        if (problem is not null)
        {
            throw new StepException("draft.bad_facts", problem, retryable: false); // checked at publish: only a definition changed outside Verso gets here
        }

        EnsureRecord(run.Data, "draft.data_not_object");
        var (facts, issues) = DraftTextStep.ResolveFacts(items, run.Data);
        if (issues.Count > 0)
        {
            return new Outcome(DraftTextStep.Failed, new { issues });
        }

        var connection = QuerySetting(node, "connection");
        var model = QuerySetting(node, "model");
        var maxWords = Math.Clamp(QueryNumber(node, "maxWords", DraftTextStep.DefaultWords), DraftTextStep.MinWords, DraftTextStep.MaxWords);
        var timeout = TimeSpan.FromSeconds(Math.Clamp(QueryNumber(node, "timeoutSeconds", ExtractFieldsStep.DefaultTimeoutSeconds), ExtractFieldsStep.MinTimeoutSeconds, ExtractFieldsStep.MaxTimeoutSeconds));
        AiExtractResult answered;
        try
        {
            answered = await aiExtract.DraftAsync(new AiDraftRequest(connection, model, QuerySetting(node, "instructions"), facts, maxWords, timeout) { Use = Use(AiUse.DraftText, run, node) }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new StepException("api.unreachable", AiExtractMessages.For("api.unreachable"), retryable: false); // unexpected; its text is not kept
        }

        if (answered.Declined)
        {
            return new Outcome(DraftTextStep.Failed, DeclinedResult(connection, model, answered));
        }

        if (!answered.Ok)
        {
            throw new StepException(answered.Code!, answered.Message ?? AiExtractMessages.For(answered.Code!), answered.Retryable);
        }

        var (text, words, truncated) = DraftTextStep.Read(answered.Answer!.Value, maxWords);
        if (text is null)
        {
            throw new StepException("ai.bad_answer", AiExtractMessages.For("ai.bad_answer"), retryable: false);
        }

        run.Data = WithResult(run.Data, QuerySetting(node, "resultName"), new JsonObject { ["text"] = text }, "draft.data_not_object");
        return new Outcome(DraftTextStep.Drafted, new { connection, provider = answered.Provider, model, words, truncated, durationMs = answered.DurationMs, tokens = TokensOf(answered), facts = facts.Select(f => f.Label), text });
    }

    /// <summary>
    /// Run AI prompt (ADR 0089): sends the author's prompt with the values it names (only those) and maybe the run's document, and checks the answer's types,
    /// choices and required fields. The answer is merged under the result name. No issue: 'answered'; a missing or refused value, a cut text or document, or a
    /// scanned document: 'needs-review' (the run ends Rejected unless handled). A value the data doesn't have, too much data or an unusable document: 'failed',
    /// nothing is sent. The result holds the paths and the answer; never the values sent, the document's text or the raw answer.
    /// </summary>
    private async Task<Outcome> RunPromptAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var prompt = QuerySetting(node, "prompt");
        var (paths, promptProblem) = AiPromptStep.ParsePrompt(prompt);
        var (fields, answerProblem) = AiPromptStep.ParseAnswer(QuerySetting(node, "answer"));
        if ((promptProblem ?? answerProblem) is { } problem)
        {
            throw new StepException("prompt.bad_settings", problem, retryable: false); // checked at publish: only a definition changed outside Verso gets here
        }

        EnsureRecord(run.Data, "prompt.data_not_object");
        var (values, unusable) = AiPromptStep.Resolve(paths, run.Data);
        if (unusable.Count > 0)
        {
            return new Outcome(AiPromptStep.Failed, new { issues = unusable });
        }

        DocumentText? document = null;
        if (QuerySetting(node, "source") is ExtractFieldsStep.SourceUpload or ExtractFieldsStep.SourceAttachment or ExtractFieldsStep.SourceSharePoint or ExtractFieldsStep.SourceAzureBlob or ExtractFieldsStep.SourceS3)
        {
            var source = await ExtractSourceAsync(run, node, ct);
            if (source.Issue is { } missing)
            {
                return new Outcome(AiPromptStep.Failed, new { issues = new[] { missing } });
            }

            document = await ReadDocumentAsync(source, ct);
            if (document.Problem is { } unreadable)
            {
                return new Outcome(AiPromptStep.Failed, new { issues = new[] { new ExtractIssue(null, unreadable, ExtractTextMessage(unreadable)) } });
            }
        }

        var connection = QuerySetting(node, "connection");
        var model = QuerySetting(node, "model");
        var timeout = TimeSpan.FromSeconds(Math.Clamp(QueryNumber(node, "timeoutSeconds", ExtractFieldsStep.DefaultTimeoutSeconds), ExtractFieldsStep.MinTimeoutSeconds, ExtractFieldsStep.MaxTimeoutSeconds));
        AiExtractResult answered;
        try
        {
            answered = await aiExtract.PromptAsync(new AiPromptRequest(connection, model, prompt, fields, values, document?.Text, timeout) { Use = Use(AiUse.RunPrompt, run, node) }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new StepException("api.unreachable", AiExtractMessages.For("api.unreachable"), retryable: false); // unexpected; its text is not kept
        }

        if (answered.Declined)
        {
            return new Outcome(AiPromptStep.Failed, DeclinedResult(connection, model, answered));
        }

        if (!answered.Ok)
        {
            throw new StepException(answered.Code!, answered.Message ?? AiExtractMessages.For(answered.Code!), answered.Retryable);
        }

        var (answer, issues) = AiPromptStep.Check(fields, answered.Answer!.Value);
        if (document is { Truncated: true })
        {
            issues.Add(new ExtractIssue(null, "truncated", ExtractFieldsStep.MessageFor(null, "truncated")));
        }

        issues.AddRange(ExtractFieldsStep.OcrIssues(document?.Ocr, ExtractFieldsStep.OcrReviewAlways));
        run.Data = WithResult(run.Data, QuerySetting(node, "resultName"), answer.DeepClone(), "prompt.data_not_object");
        return new Outcome(issues.Count == 0 ? AiPromptStep.Answered : AiPromptStep.NeedsReview, new
        {
            connection, provider = answered.Provider, model, durationMs = answered.DurationMs, tokens = TokensOf(answered), paths,
            characters = document?.Characters, pages = document?.Pages, truncated = document?.Truncated ?? false, ocr = OcrResult(document?.Ocr), fields = answer, issues,
        });
    }

    /// <summary>
    /// Check data with AI (ADR 0091): Verso checks the author's exact rules, then the model looks at the data at the chosen paths. Any finding: 'issues', which
    /// leads to a Human review; none, from a complete answer: 'clean'. No data, too much data or a refusal: 'failed'. The data is never changed; only
    /// { outcome, count } is merged under the result name, so no later step can use the model's wording. The findings are kept in the step result.
    /// </summary>
    private async Task<Outcome> CheckDataAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var paths = AiCheckStep.Paths(node.Config);
        var kinds = AiCheckStep.Kinds(node.Config);
        var (rules, rulesProblem) = DataRules.Parse(QuerySetting(node, "rules"));
        if ((AiCheckStep.PathsProblem(paths) ?? rulesProblem ?? (kinds.Count == 0 ? "The model has nothing to look for." : null)) is { } problem)
        {
            throw new StepException("check.bad_settings", problem, retryable: false); // checked at publish: only a definition changed outside Verso gets here
        }

        EnsureRecord(run.Data, "check.data_not_object");
        var findings = DataRules.Check(rules, run.Data);
        var (values, unusable) = AiCheckStep.Resolve(paths, run.Data);
        if (unusable.Count > 0)
        {
            return new Outcome(AiCheckStep.Failed, new { rules = rules.Count, findings, issues = unusable });
        }

        var connection = QuerySetting(node, "connection");
        var model = QuerySetting(node, "model");
        var timeout = TimeSpan.FromSeconds(Math.Clamp(QueryNumber(node, "timeoutSeconds", ExtractFieldsStep.DefaultTimeoutSeconds), ExtractFieldsStep.MinTimeoutSeconds, ExtractFieldsStep.MaxTimeoutSeconds));
        AiExtractResult answered;
        try
        {
            answered = await aiExtract.CheckAsync(new AiCheckRequest(connection, model, QuerySetting(node, "instructions"), kinds, values, findings, timeout) { Use = Use(AiUse.CheckData, run, node) }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new StepException("api.unreachable", AiExtractMessages.For("api.unreachable"), retryable: false); // unexpected; its text is not kept
        }

        if (answered.Declined)
        {
            return new Outcome(AiCheckStep.Failed, DeclinedResult(connection, model, answered));
        }

        if (!answered.Ok)
        {
            throw new StepException(answered.Code!, answered.Message ?? AiExtractMessages.For(answered.Code!), answered.Retryable);
        }

        var (suggested, total) = AiCheckStep.Read(answered.Answer!.Value, paths, run.Data);
        if (suggested is null)
        {
            throw new StepException("ai.bad_answer", AiExtractMessages.For("ai.bad_answer"), retryable: false); // never taken as "nothing found"
        }

        var count = findings.Count + total;
        findings = [.. findings, .. suggested]; // a new list: the request keeps the one it was given
        var outcome = count == 0 ? AiCheckStep.Clean : AiCheckStep.Issues;
        run.Data = WithResult(run.Data, QuerySetting(node, "resultName"), CheckSummary(outcome, count), "check.data_not_object");
        var issues = total > suggested.Count
            ? new[] { new ExtractIssue(null, "check.more_findings", $"The model gave {total} findings; the first {suggested.Count} are kept.") }
            : [];
        return new Outcome(outcome, new
        {
            connection, provider = answered.Provider, model, durationMs = answered.DurationMs, tokens = TokensOf(answered), paths, rules = rules.Count, count, findings, issues,
        });
    }

    private static JsonObject CheckSummary(string outcome, int count) => new() { ["outcome"] = outcome, ["count"] = count };

    /// <summary>
    /// Redact data (ADR 0094): a masked copy of the values the author names. The exact rules hide what they know; with a model, a server inside the bank points
    /// at the names and addresses left, and Verso hides them. A named text Verso can't find: 'needs-review'. A missing value, too much text or a refusal:
    /// 'failed'. A model that doesn't answer completely fails the run: a copy with only the rules applied never goes on. What was hidden is never kept.
    /// </summary>
    private async Task<Outcome> RedactDataAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var (items, valuesProblem) = RedactDataStep.ParseValues(QuerySetting(node, "values"));
        var (patterns, patternsProblem) = RedactDataStep.ParsePatterns(QuerySetting(node, "patterns"));
        if ((valuesProblem ?? patternsProblem) is { } problem)
        {
            throw new StepException("redact.bad_settings", problem, retryable: false); // checked at publish: only a definition changed outside Verso gets here
        }

        EnsureRecord(run.Data, "redact.data_not_object");
        var paths = items.Select(i => i.Path).ToList();
        var (copy, unusable) = RedactDataStep.Create(items, run.Data, QuerySetting(node, "style"));
        if (copy is null)
        {
            return new Outcome(RedactDataStep.Failed, new { paths, issues = unusable });
        }

        var (known, unused) = RedactDataStep.ResolveKnown(RedactDataStep.Known(node.Config), run.Data);
        copy.ApplyRules(RedactDataStep.Finds(node.Config), known, patterns);
        var resultName = QuerySetting(node, "resultName");
        if (!RedactDataStep.UsesModel(node.Config))
        {
            var byRules = copy.ToJson();
            run.Data = WithResult(run.Data, resultName, byRules.DeepClone(), "redact.data_not_object");
            return new Outcome(RedactDataStep.Done, new { paths, hidden = copy.Counts, unused, issues = Array.Empty<ExtractIssue>(), masked = byRules });
        }

        var (values, tooLong) = RedactDataStep.ForModel(copy);
        if (tooLong is not null)
        {
            return new Outcome(RedactDataStep.Failed, new { paths, issues = new[] { tooLong } });
        }

        var connection = QuerySetting(node, "connection");
        var model = QuerySetting(node, "model");
        var timeout = TimeSpan.FromSeconds(Math.Clamp(QueryNumber(node, "timeoutSeconds", ExtractFieldsStep.DefaultTimeoutSeconds), ExtractFieldsStep.MinTimeoutSeconds, ExtractFieldsStep.MaxTimeoutSeconds));
        AiExtractResult answered;
        try
        {
            answered = await aiExtract.RedactAsync(new AiRedactRequest(connection, model, QuerySetting(node, "instructions"), values, timeout) { Use = Use(AiUse.RedactData, run, node) }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new StepException("api.unreachable", AiExtractMessages.For("api.unreachable"), retryable: false); // unexpected; its text is not kept
        }

        if (answered.Declined)
        {
            return new Outcome(RedactDataStep.Failed, DeclinedResult(connection, model, answered));
        }

        if (!answered.Ok)
        {
            throw new StepException(answered.Code!, answered.Message ?? AiExtractMessages.For(answered.Code!), answered.Retryable);
        }

        var findings = RedactDataStep.Read(answered.Answer!.Value)
            ?? throw new StepException("ai.bad_answer", AiExtractMessages.For("ai.bad_answer"), retryable: false); // never taken as "nothing found"
        if (findings.Count > RedactDataStep.MaxFindings)
        {
            var tooMany = new ExtractIssue(null, "redact.too_many", $"The model named {findings.Count} texts; at most {RedactDataStep.MaxFindings}. Mask fewer values in one step.");
            return new Outcome(RedactDataStep.Failed, new { connection, provider = answered.Provider, model, durationMs = answered.DurationMs, tokens = TokensOf(answered), paths, issues = new[] { tooMany } });
        }

        var notFound = copy.ApplyFindings(findings);
        var masked = copy.ToJson();
        run.Data = WithResult(run.Data, resultName, masked.DeepClone(), "redact.data_not_object");
        var issues = notFound == 0 ? [] : new[] { new ExtractIssue(null, "redact.not_found", $"The model named {notFound} text(s) that Verso can't find in the values, so they are not hidden. A person must check the copy.") };
        return new Outcome(notFound == 0 ? RedactDataStep.Done : RedactDataStep.NeedsReview, new
        {
            connection, provider = answered.Provider, model, durationMs = answered.DurationMs, tokens = TokensOf(answered), paths, hidden = copy.Counts, unused, notFound, issues, masked,
        });
    }

    /// <summary>Who asks the model, for the AI connection's permissions and the audit of requests that leave the bank (ADR 0087).</summary>
    private static AiUse Use(string feature, Run run, Workflows.WorkflowNode node) =>
        new(feature, ExecutionService.EntityType, run.Execution.Id.ToString(), run.Execution.WorkflowId, node.Id, run.Iteration);

    /// <summary>The provider's content filter blocked the text or the model declined (ADR 0087): the step's 'failed' output, so a person can take over.</summary>
    private static object DeclinedResult(string connection, string model, AiExtractResult answered) => new
    {
        connection, provider = answered.Provider, model, durationMs = answered.DurationMs, tokens = TokensOf(answered),
        issues = new[] { new ExtractIssue(null, answered.Code!, answered.Message ?? AiExtractMessages.For(answered.Code!)) },
    };

    private static object? TokensOf(AiExtractResult answered) =>
        answered.PromptTokens is null && answered.AnswerTokens is null ? null : new { prompt = answered.PromptTokens, answer = answered.AnswerTokens };

    /// <summary>
    /// The document's text (ADR 0027), its scanned pages and images read through OCR (ADR 0068). An <c>ocr.*</c> problem is technical (OCR not set up, out
    /// of time, failing): the run fails, not retried (the same document takes the same work). Any other problem is returned for the step's 'failed' port.
    /// </summary>
    private async Task<DocumentText> ReadDocumentAsync(ExtractSource source, CancellationToken ct, bool withPictures = false)
    {
        DocumentText document;
        try
        {
            document = withPictures
                ? await aiExtract.ReadWithPicturesAsync(source.Content!, source.Extension!, ct)
                : await aiExtract.ReadTextAsync(source.Content!, source.Extension!, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new StepException("ocr.failed", OcrMessage("ocr.failed"), retryable: false); // unexpected; its text could quote the document: not kept
        }

        if (document.Problem is { } problem && problem.StartsWith("ocr.", StringComparison.Ordinal))
        {
            throw new StepException(problem, OcrMessage(problem), retryable: false);
        }

        return document;
    }

    private static string OcrMessage(string code) => code switch
    {
        "ocr.not_configured" => "The document is scanned (or an image) and OCR is not set up on the Worker: an administrator must install the language data (Ocr:TessdataPath).",
        "ocr.timeout" => "Reading the scanned pages took longer than the OCR time limit (Ocr:TimeoutSeconds). Send fewer pages, or ask an administrator to raise the limit.",
        _ => "OCR failed while reading the scanned document.",
    };

    /// <summary>What OCR did, for the step result (ADR 0068): counts and numbers, never text; null for a digital document.</summary>
    private static object? OcrResult(OcrSummary? ocr) => ocr is null ? null : new
    {
        pages = ocr.Pages, skipped = ocr.Skipped.Count, leftOut = ocr.LeftOut, meanConfidence = ocr.MeanConfidence, lowestConfidence = ocr.LowestConfidence,
        languages = ocr.Languages, durationMs = ocr.DurationMs,
    };

    private static string ExtractTextMessage(string code) => code switch
    {
        "extract.no_text" => "The document has no text to read, and OCR found none on its scanned pages.",
        "extract.unsupported_type" => "The document's type can't be read: use a PDF, a PNG, JPG or TIFF image, or a TXT, CSV, XML or JSON file.",
        "extract.image_unreadable" => "The image can't be read: it is damaged or not a PNG, JPEG or TIFF picture.",
        "extract.image_too_large" => $"The image is too large to read (more than {Rendering.ImageHeader.MaxSide} pixels on a side or {Rendering.ImageHeader.MaxPixels / 1_000_000} megapixels).",
        _ => "The document can't be read (it is damaged, encrypted, or not valid text).",
    };

    /// <summary>The values a Succeeded Extract fields step accepted, from its result (see <see cref="ExtractFieldsAsync"/>); null when the result has none.</summary>
    private static JsonNode? StoredExtraction(ExecutionStep step)
    {
        if (step.Result is null)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(step.Result) is JsonObject result && result["fields"] is JsonObject fields ? fields.DeepClone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record ExtractSource(byte[]? Content, string? Extension, ExtractIssue? Issue);

    /// <summary>
    /// The bytes the trigger staged for this run (File upload: its staging key; Email inbox: the attachment's staging key), checked against the staged row's
    /// SHA-256. A run without the file the step names is the data's fault (an issue). Missing or changed bytes are technical (retried, like Combine PDFs).
    /// </summary>
    private async Task<ExtractSource> ExtractSourceAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var execution = run.Execution;
        var trigger = run.Start;
        string key, sha256, extension;
        if (ExtractFieldsStep.FetchedBy(QuerySetting(node, "source")) is { } by)
        {
            // ADR 0097, ADR 0098: the file a step fetched and stored earlier in this run.
            var name = QuerySetting(node, by.Setting);
            if (FetchedFile(run, by.NodeType, name) is not { } fetched || FetchedStoredFile.Read(fetched) is not { } file)
            {
                return NoSource($"No {by.StepName} step with the result name '{name}' has fetched a file.");
            }

            (key, sha256, extension) = (file.Key(execution.Id), file.Sha256, file.Extension);
        }
        else if (QuerySetting(node, "source") == ExtractFieldsStep.SourceAttachment && trigger.Type == NodeCatalog.FormSubmission)
        {
            // ADR 0070: the n-th file the run's form took, in form order.
            var position = Math.Clamp(QueryNumber(node, "attachment", 1), 1, ExtractFieldsStep.MaxAttachment);
            var file = await db.Uploads.AsNoTracking()
                .SingleOrDefaultAsync(u => u.ExecutionId == execution.Id && u.Kind == UploadKind.FormFile && u.Position == position, ct);
            if (file is null)
            {
                return NoSource($"The form has no file number {position}.");
            }

            (key, sha256, extension) = (DocumentKeys.Staging(execution.Id, FormFileNode(trigger.Id, position), 0, file.Extension), file.Sha256, file.Extension);
        }
        else if (QuerySetting(node, "source") == ExtractFieldsStep.SourceAttachment)
        {
            var position = Math.Clamp(QueryNumber(node, "attachment", 1), 1, ExtractFieldsStep.MaxAttachment);
            var references = trigger.Type == NodeCatalog.EmailInbox && run.Data.TryGetProperty("attachments", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().ToList()
                : [];
            if (references.Count < position || references[position - 1] is not { ValueKind: JsonValueKind.Object } reference
                || !reference.TryGetProperty("id", out var idValue) || idValue.ValueKind != JsonValueKind.String || !Guid.TryParse(idValue.GetString(), out var id))
            {
                return NoSource($"The email has no accepted attachment number {position}.");
            }

            var row = await db.MailAttachments.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct);
            if (row is null || row.WorkflowId != execution.WorkflowId || row.RunKey != execution.IdempotencyKey)
            {
                return NoSource($"The email's attachment number {position} was not found for this run.");
            }

            (key, sha256, extension) = (DocumentKeys.Staging(execution.Id, $"{trigger.Id}-a{row.Position}", 0, row.Extension), row.Sha256, row.Extension);
        }
        else
        {
            if (!NodeCatalog.GivesUploadedFile(trigger.Type) || !run.Data.TryGetProperty("upload", out var reference) || reference.ValueKind != JsonValueKind.Object
                || !reference.TryGetProperty("id", out var idValue) || idValue.ValueKind != JsonValueKind.String || !Guid.TryParse(idValue.GetString(), out var id))
            {
                return NoSource("The run has no uploaded file.");
            }

            var upload = await db.Uploads.AsNoTracking().SingleOrDefaultAsync(u => u.Id == id, ct);
            if (upload is null || upload.WorkflowId != execution.WorkflowId || execution.IdempotencyKey != Uploads.UploadService.KeyPrefix + upload.Id.ToString("N"))
            {
                return NoSource("The run's uploaded file was not found.");
            }

            (key, sha256, extension) = (DocumentKeys.Staging(execution.Id, trigger.Id, 0, upload.Extension), upload.Sha256, upload.Extension);
        }

        var content = await store.ReadAsync(key, ct)
            ?? throw new StepException("extract.source_missing", $"Step '{node.Title}' can't find the stored copy of the run's file.", retryable: true);
        if (DocumentKeys.Sha256Hex(content) != sha256)
        {
            throw new StepException("storage.integrity", $"Step '{node.Title}' found that the stored copy of the run's file doesn't match its recorded SHA-256.", retryable: true);
        }

        return new ExtractSource(content, extension, null);

        static ExtractSource NoSource(string message) => new(null, null, new ExtractIssue(null, "extract.no_source", message));
    }

    /// <summary>
    /// Write to database: runs the step's one INSERT, UPDATE or DELETE on the named Database connection (writes must be switched on for it), its @parameters bound
    /// from the run data with the same rules as Query database. A parameter whose path has no value, or holds an object or a list, is the data's fault: port 'failed'
    /// (the run ends Rejected unless handled) and the database is not called. Every failure of the write itself ends the run Failed and is never retried
    /// automatically: the statement may have reached the database, so only a person decides to run it again (the message says when the outcome is unknown).
    /// The run's data is not changed. The result holds the row count, the duration and the connection key; never a value, never the SQL.
    /// </summary>
    private async Task<Outcome> WriteDatabaseAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var (bound, issues) = QueryParameters(node, run.Data);
        if (issues.Count > 0)
        {
            return new Outcome("failed", new { issues });
        }

        var connection = QuerySetting(node, "connection");
        var request = new DatabaseWriteRequest(connection, QuerySetting(node, "sql"), bound,
            QueryNumber(node, "maxRows", 1), TimeSpan.FromSeconds(QueryNumber(node, "timeoutSeconds", 15)));
        DatabaseWriteResult written;
        try
        {
            written = await write.RunAsync(request, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The service reports failures as results; anything else is unexpected, may have happened after the statement was sent, and its text could name
            // the server or the login, so it is not kept. A cancellation is left to RunStepAsync (shutdown: the step stays Running; otherwise a final failure).
            throw new StepException("db.query_failed", DatabaseQueryMessages.OutcomeUnknown, retryable: false);
        }

        if (!written.Ok)
        {
            // Never retryable, whatever the code: the message already carries the outcome-unknown warning when the statement may have run.
            throw new StepException(written.Code!, written.Message ?? (written.OutcomeUnknown ? DatabaseQueryMessages.OutcomeUnknown : DatabaseQueryMessages.ForWrite(written.Code!)), retryable: false);
        }

        // Audited when the write is known to have happened; the entry is saved with the step's success (the same SaveChanges in RunStepAsync). Counts and keys only.
        var execution = run.Execution;
        db.AuditEntries.Add(AuditEntry.Record(
            ExecutionService.Actions.DatabaseWriteExecuted, ExecutionService.EntityType, execution.Id.ToString(), ActorId, ActorName, clock.GetUtcNow(),
            JsonSerializer.Serialize(new { executionId = execution.Id, nodeId = node.Id, iteration = run.Iteration, connection, rowsAffected = written.RowsAffected }),
            execution.CorrelationId));
        return new Outcome("written", new { rowsAffected = written.RowsAffected, durationMs = written.DurationMs, connection });
    }

    /// <summary>
    /// Call stored procedure (ADR 0039): calls one procedure by name on the named Database connection (procedures must be switched on for it), its parameters
    /// bound from the run data with the same rules as Query database. A parameter whose path has no value, or holds an object or a list, is the data's fault:
    /// port 'failed' (the run ends Rejected unless handled) and the database is not called.
    /// <list type="bullet">
    /// <item>Only reads: like Query database. Always rolled back; the first result is merged under the result name (none: 'not-found'); retried like a query,
    /// called again on resume.</item>
    /// <item>Changes data: like Write to database. Writes must be switched on too; committed; every failure ends the run Failed and is never retried
    /// automatically; the run's data is not changed; audited as StoredProcedureExecuted.</item>
    /// </list>
    /// The result holds counts, the connection key and the procedure's name; never a value.
    /// </summary>
    private async Task<Outcome> CallProcedureAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var (bound, issues) = QueryParameters(node, run.Data);
        if (issues.Count > 0)
        {
            return new Outcome(StoredProcedureStep.Failed, new { issues });
        }

        var connection = QuerySetting(node, "connection");
        var procedure = QuerySetting(node, "procedure").Trim();
        if (!StoredProcedureStep.ChangesData(node.Config))
        {
            var read = await RunQueryAsync(ProcedureQuery(node, bound), ct);
            var result = new { effect = StoredProcedureStep.Reads, rows = read.Rows.Count, columns = read.Columns, truncated = read.Truncated, durationMs = read.DurationMs, connection, procedure };
            if (read.Rows.Count == 0)
            {
                return new Outcome(StoredProcedureStep.NotFound, result);
            }

            run.Data = WithQueryResult(node, run.Data, read);
            return new Outcome(StoredProcedureStep.Found, result);
        }

        var request = new DatabaseWriteRequest(connection, procedure, bound, 1, TimeSpan.FromSeconds(QueryNumber(node, "timeoutSeconds", 15)), Procedure: true);
        DatabaseWriteResult called;
        try
        {
            called = await write.RunAsync(request, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // As for Write to database: unexpected, may have happened after the call was sent, and its text is not kept. A cancellation is left to RunStepAsync.
            throw new StepException("db.query_failed", DatabaseQueryMessages.OutcomeUnknown, retryable: false);
        }

        if (!called.Ok)
        {
            // Never retryable, whatever the code: the message already carries the outcome-unknown warning when the procedure may have run.
            throw new StepException(called.Code!, called.Message ?? (called.OutcomeUnknown ? DatabaseQueryMessages.OutcomeUnknown : DatabaseQueryMessages.ForProcedure(called.Code!)), retryable: false);
        }

        var execution = run.Execution;
        db.AuditEntries.Add(AuditEntry.Record(
            ExecutionService.Actions.StoredProcedureExecuted, ExecutionService.EntityType, execution.Id.ToString(), ActorId, ActorName, clock.GetUtcNow(),
            JsonSerializer.Serialize(new { executionId = execution.Id, nodeId = node.Id, iteration = run.Iteration, connection, procedure }),
            execution.CorrelationId));
        return new Outcome(StoredProcedureStep.Done, new { effect = StoredProcedureStep.Changes, durationMs = called.DurationMs, connection, procedure });
    }

    /// <summary>The read request of a Call stored procedure step that only reads: its name instead of SQL, as a stored-procedure command.</summary>
    private static DatabaseQueryRequest ProcedureQuery(Workflows.WorkflowNode node, IReadOnlyDictionary<string, object?> bound) =>
        new(QuerySetting(node, "connection"), QuerySetting(node, "procedure").Trim(), bound,
            QueryNumber(node, "maxRows", 1), TimeSpan.FromSeconds(QueryNumber(node, "timeoutSeconds", 15)), Procedure: true);

    /// <summary>
    /// Send SMS: sends ONE message through the named SMS connection (sending must be switched on for it), to a number and with a text built from the run data.
    /// A value that is missing or unusable, a number that isn't a valid international number, or (reported by the service) a number in a country the connection
    /// may not send to or a text that can't be sent is the data's fault: port 'failed' (the run ends Rejected unless handled) and, when the engine finds it, the
    /// service is not called. Every other failure ends the run Failed and is never retried automatically: the message may have left, so only a person decides to
    /// send it again (the message says when the outcome is unknown). The run's data is not changed. The result and the audit entry hold the provider's message
    /// id, the parts, the duration and the connection key; NEVER the number, the text or the tag (nothing here logs them either).
    /// </summary>
    private async Task<Outcome> SendSmsAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var connection = QuerySetting(node, "connection");
        var (to, toIssues) = SmsTemplates.Resolve(QuerySetting(node, "to"), run.Data, isText: false);
        var (text, textIssues) = SmsTemplates.Resolve(QuerySetting(node, "text"), run.Data, isText: true);
        var issues = new List<object>(toIssues);
        var digits = "";
        if (toIssues.Count == 0 && !SmsRules.TryNormaliseRecipient(to, out digits))
        {
            issues.Add(SmsIssue("sms.recipient_invalid"));
        }

        issues.AddRange(textIssues);
        if (issues.Count > 0)
        {
            return new Outcome("failed", new { issues });
        }

        var execution = run.Execution;
        var request = new SmsSendRequest(connection, digits, text!, $"verso-{execution.Id.ToString("N")[..12]}-{run.Iteration}");
        SmsSendResult sent;
        try
        {
            sent = await sms.RunAsync(request, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The service reports failures as results; anything else is unexpected, may have happened after the request left, and its text could hold the
            // number or the text, so it is not kept. A cancellation is left to RunStepAsync: on shutdown the step stays Running (StepAsync then fails the run
            // sms.outcome_unknown), otherwise Describe makes it a final unknown failure (execution.timeout or sms.unreachable).
            throw new StepException("sms.unreachable", SmsSendMessages.OutcomeUnknown, retryable: false);
        }

        if (!sent.Ok)
        {
            if (!sent.OutcomeUnknown && sent.Code is "sms.recipient_invalid" or "sms.country_not_allowed" or "sms.text_invalid")
            {
                // The service refused the data before sending (nothing left): a data issue, the run ends Rejected. The issue names the rule, never the value.
                return new Outcome("failed", new { issues = new[] { SmsIssue(sent.Code) } });
            }

            // Never retryable, whatever the code: the service's message already carries the outcome-unknown warning when the message may have left.
            throw new StepException(sent.Code!, sent.Message ?? (sent.OutcomeUnknown ? SmsSendMessages.OutcomeUnknown : SmsSendMessages.For(sent.Code!)), retryable: false);
        }

        // Audited when the message is known to have been accepted; the entry is saved with the step's success (the same SaveChanges in RunStepAsync). No number,
        // no text, no tag.
        db.AuditEntries.Add(AuditEntry.Record(
            ExecutionService.Actions.SmsSent, ExecutionService.EntityType, execution.Id.ToString(), ActorId, ActorName, clock.GetUtcNow(),
            JsonSerializer.Serialize(new { executionId = execution.Id, nodeId = node.Id, iteration = run.Iteration, connection, messageId = sent.MessageId, smsParts = sent.SmsParts }),
            execution.CorrelationId));
        return new Outcome("sent", new { messageId = sent.MessageId, smsParts = sent.SmsParts, durationMs = sent.DurationMs, connection });
    }

    /// <summary>A data issue of the Send SMS step for a rule on the whole number or text: the rule and the field, never the value.</summary>
    private static SmsDataIssue SmsIssue(string code) => code switch
    {
        "sms.country_not_allowed" => new(code, "The recipient's number is in a country this SMS connection may not send to.", "to"),
        "sms.text_invalid" => new(code, "The message can't be sent (it is empty, too long or has a character that can't be sent).", "text"),
        _ => new(code, "The recipient's number isn't a valid international number (8 to 15 digits, starting with the country code).", "to"),
    };

    /// <summary>One data issue of the Send SMS step, serialised as <c>{ code, message, field }</c> like every other issue.</summary>
    private sealed record SmsDataIssue(string Code, string Message, string Field);

    /// <summary>
    /// A step that changes the outside world (<see cref="NodeCatalog.ChangesOutsideWorld"/>) found Running: an earlier run started it and never recorded how it
    /// ended. It is not run again; it is recorded failed with the outcome-unknown warning and the run fails (not retried), with the same events as any other final
    /// failure. An operator retry runs it again. Write to database: <c>write.outcome_unknown</c>; Send SMS: <c>sms.outcome_unknown</c>.
    /// </summary>
    private async Task FailUnfinishedAsync(Run run, Workflows.WorkflowNode node, ExecutionStep step)
    {
        var (code, stepError, runMessage) = node.Type switch
        {
            NodeCatalog.SendSms => ("sms.outcome_unknown", SmsSendMessages.OutcomeUnknown,
                $"Step '{node.Title}' was started but never recorded as finished (the Worker stopped or crashed): the message may or may not have been sent. Check the SMS provider's log before retrying."),
            NodeCatalog.UploadSftp => ("sftp.outcome_unknown", Sftp.SftpMessages.OutcomeUnknown,
                $"Step '{node.Title}' was started but never recorded as finished (the Worker stopped or crashed): the file may or may not be in the SFTP folder. Check the folder before retrying."),
            NodeCatalog.UploadFtps => ("ftps.outcome_unknown", Ftps.FtpsMessages.OutcomeUnknown,
                $"Step '{node.Title}' was started but never recorded as finished (the Worker stopped or crashed): the file may or may not be in the FTPS folder. Check the folder before retrying."),
            NodeCatalog.PrintDocument => ("print.outcome_unknown", Printing.PrintMessages.OutcomeUnknown,
                $"Step '{node.Title}' was started but never recorded as finished (the Worker stopped or crashed): the document may or may not have been printed. Check the printer for the job {PrintDocumentStep.JobName(run.Execution.Id, node.Id, run.Iteration)} before retrying."),
            NodeCatalog.WriteMetadata => ("metadata.outcome_unknown", MetadataMessages.OutcomeUnknown,
                $"Step '{node.Title}' was started but never recorded as finished (the Worker stopped or crashed): the metadata file may or may not be in the folder. Check the folder before retrying."),
            NodeCatalog.FolderOutput => ("folder.outcome_unknown", FolderOutputMessages.OutcomeUnknown,
                $"Step '{node.Title}' was started but never recorded as finished (the Worker stopped or crashed): the file may or may not be in the folder. Check the folder before retrying."),
            NodeCatalog.AppendExcel => ("excel.outcome_unknown", ExcelMessages.OutcomeUnknown,
                $"Step '{node.Title}' was started but never recorded as finished (the Worker stopped or crashed): the rows may or may not be in the workbook. Open the file and check before retrying."),
            NodeCatalog.DeliverApi => ("api.outcome_unknown", ApiDeliveryMessages.OutcomeUnknown,
                $"Step '{node.Title}' was started but never recorded as finished (the Worker stopped or crashed): the delivery may or may not have reached the API. Check with the receiving system before retrying."),
            NodeCatalog.CallSoap => ("soap.outcome_unknown", SoapMessages.OutcomeUnknown,
                $"Step '{node.Title}' was started but never recorded as finished (the Worker stopped or crashed): the service may or may not have changed data. Check with the service (request id {CallSoapStep.RequestIdFor(run.Execution.Id, node.Id, run.Iteration)}) before retrying."),
            NodeCatalog.RequestSignature => ("signature.outcome_unknown", Signatures.SignatureMessages.OutcomeUnknown,
                $"Step '{node.Title}' was started but never recorded as finished (the Worker stopped or crashed): the envelope may or may not have been sent. Search DocuSign for the custom field verso-request = {RequestSignatureStep.RequestKey(run.Execution.Id, node.Id, run.Iteration)} before retrying."),
            NodeCatalog.CallProcedure => ("procedure.outcome_unknown", DatabaseQueryMessages.OutcomeUnknown,
                $"Step '{node.Title}' was started but never recorded as finished (the Worker stopped or crashed): the procedure may or may not have changed data. Check the database before retrying."),
            _ => ("write.outcome_unknown", DatabaseQueryMessages.OutcomeUnknown,
                $"Step '{node.Title}' was started but never recorded as finished (the Worker stopped or crashed): the statement may or may not have changed data. Check the database before retrying."),
        };
        var execution = run.Execution;
        var now = clock.GetUtcNow();
        step.Fail(stepError, now);
        LogStepFailed(logger, node.Id, execution.Id, step.Attempt, code);
        Event(execution, ExecutionEventTypes.StepFailed, now, node.Id, Data(step, ("attempt", step.Attempt), ("code", code)));
        execution.Fail(code, runMessage, now);
        Event(execution, ExecutionEventTypes.Failed, now, node.Id, Data(step, ("code", code)));
        Completed(execution, now);
        await SaveAsync(execution, CancellationToken.None);
    }

    /// <summary>
    /// Upload to SFTP with a connection (ADR 0040): puts the run's current document in the step's folder under the file name built from the run data, through
    /// the named SFTP connection (uploads allowed, host key pinned). A file name that can't be built, or a file already there when the step says not to
    /// overwrite, is the data's fault: port 'failed' (the run ends Rejected unless handled), nothing left on the server. Failures before the rename are retried
    /// when they are network trouble; from the rename on, any failure is an unknown outcome and never retried. The result and the audit entry hold the
    /// connection, folder, file name and size; never the content.
    /// </summary>
    private async Task<Outcome> UploadSftpAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var connection = UploadSftpStep.Connection(node.Config);
        var folder = UploadSftpStep.Text(node.Config, "folder");
        if (!UploadSftpStep.IsValidFolder(folder))
        {
            throw new StepException("sftp.folder_invalid", $"Step '{node.Title}' has no valid folder (it starts with / and has no '..').", retryable: false);
        }

        var document = run.Document
            ?? throw new StepException("sftp.no_document", "There is no generated document to upload: put a Generate PDF, Generate DOCX, Generate HTML email or Combine PDFs step before Upload to SFTP on this path.", retryable: false);
        var (fileName, issues) = UploadSftpStep.ResolveFileName(UploadSftpStep.Text(node.Config, "fileName"), run.Data, document.FileName);
        if (issues.Count > 0)
        {
            return new Outcome(UploadSftpStep.Failed, new { issues });
        }

        var bytes = await store.ReadAsync(document.StorageKey, ct)
            ?? throw new StepException("storage.missing", "The generated document is missing from storage.", retryable: true);
        if (DocumentKeys.Sha256Hex(bytes) != document.Sha256)
        {
            throw new StepException("storage.integrity", "The stored document doesn't match its recorded SHA-256.", retryable: true);
        }

        var plan = new Sftp.SftpUploadPlan(folder, fileName!, UploadSftpStep.TempName(run.Execution.Id, node.Id, run.Iteration), bytes, UploadSftpStep.Overwrite(node.Config));
        Sftp.SftpUploadResult result;
        try
        {
            result = await sftp.RunAsync(connection, plan, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The service reports failures as results; anything else is unexpected and may have come after the rename was sent.
            throw new StepException("sftp.outcome_unknown", Sftp.SftpMessages.OutcomeUnknown, retryable: false);
        }

        if (!result.Ok)
        {
            if (!result.OutcomeUnknown && result.Code == "sftp.file_exists")
            {
                // Nothing replaced and nothing left behind: a data issue (the name the run built is taken), the run ends Rejected unless handled.
                return new Outcome(UploadSftpStep.Failed, new { issues = new[] { new { code = result.Code, message = result.Message, field = "fileName" } } });
            }

            throw new StepException(result.Code!, result.Message ?? Sftp.SftpMessages.For(result.Code!), retryable: result.Retryable && !result.OutcomeUnknown);
        }

        // Audited when the file is known to be in place; saved with the step's success (the same SaveChanges in RunStepAsync).
        db.AuditEntries.Add(AuditEntry.Record(
            ExecutionService.Actions.SftpFileUploaded, ExecutionService.EntityType, run.Execution.Id.ToString(), ActorId, ActorName, clock.GetUtcNow(),
            JsonSerializer.Serialize(new { executionId = run.Execution.Id, nodeId = node.Id, iteration = run.Iteration, connection, folder, fileName, sizeBytes = bytes.Length, replaced = result.Replaced }),
            run.Execution.CorrelationId));
        return new Outcome(UploadSftpStep.Success, new { connection, folder, fileName, sizeBytes = bytes.Length, replaced = result.Replaced, durationMs = result.DurationMs });
    }

    /// <summary>
    /// Upload to FTPS (ADR 0080): <see cref="UploadSftpAsync"/> for an FTPS connection, with the same rules: 'failed' only for a file name the data can't make or
    /// a file already there, network trouble before the rename retried, an unknown outcome after it never retried, the content never recorded.
    /// </summary>
    private async Task<Outcome> UploadFtpsAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var connection = UploadSftpStep.Connection(node.Config);
        var folder = UploadSftpStep.Text(node.Config, "folder");
        if (!UploadSftpStep.IsValidFolder(folder))
        {
            throw new StepException("ftps.folder_invalid", $"Step '{node.Title}' has no valid folder (it starts with / and has no '..').", retryable: false);
        }

        var document = run.Document
            ?? throw new StepException("ftps.no_document", "There is no generated document to upload: put a Generate PDF, Generate DOCX, Generate HTML email or Combine PDFs step before Upload to FTPS on this path.", retryable: false);
        var (fileName, issues) = UploadSftpStep.ResolveFileName(UploadSftpStep.Text(node.Config, "fileName"), run.Data, document.FileName, "ftps");
        if (issues.Count > 0)
        {
            return new Outcome(UploadSftpStep.Failed, new { issues });
        }

        var bytes = await store.ReadAsync(document.StorageKey, ct)
            ?? throw new StepException("storage.missing", "The generated document is missing from storage.", retryable: true);
        if (DocumentKeys.Sha256Hex(bytes) != document.Sha256)
        {
            throw new StepException("storage.integrity", "The stored document doesn't match its recorded SHA-256.", retryable: true);
        }

        var plan = new Sftp.SftpUploadPlan(folder, fileName!, UploadSftpStep.TempName(run.Execution.Id, node.Id, run.Iteration), bytes, UploadSftpStep.Overwrite(node.Config));
        Ftps.FtpsUploadResult result;
        try
        {
            result = await ftps.RunAsync(connection, plan, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The service reports failures as results; anything else is unexpected and may have come after the rename was sent.
            throw new StepException("ftps.outcome_unknown", Ftps.FtpsMessages.OutcomeUnknown, retryable: false);
        }

        if (!result.Ok)
        {
            if (!result.OutcomeUnknown && result.Code == "ftps.file_exists")
            {
                // Nothing replaced and nothing left behind: a data issue (the name the run built is taken), the run ends Rejected unless handled.
                return new Outcome(UploadSftpStep.Failed, new { issues = new[] { new { code = result.Code, message = result.Message, field = "fileName" } } });
            }

            throw new StepException(result.Code!, result.Message ?? Ftps.FtpsMessages.For(result.Code!), retryable: result.Retryable && !result.OutcomeUnknown);
        }

        // Audited when the file is known to be in place; saved with the step's success (the same SaveChanges in RunStepAsync).
        db.AuditEntries.Add(AuditEntry.Record(
            ExecutionService.Actions.FtpsFileUploaded, ExecutionService.EntityType, run.Execution.Id.ToString(), ActorId, ActorName, clock.GetUtcNow(),
            JsonSerializer.Serialize(new { executionId = run.Execution.Id, nodeId = node.Id, iteration = run.Iteration, connection, folder, fileName, sizeBytes = bytes.Length, replaced = result.Replaced }),
            run.Execution.CorrelationId));
        return new Outcome(UploadSftpStep.Success, new { connection, folder, fileName, sizeBytes = bytes.Length, replaced = result.Replaced, durationMs = result.DurationMs });
    }

    /// <summary>
    /// Print document (ADR 0084): sends the run's current PDF to a printer as ONE job. Problems before the job is sent are retried when they are network
    /// trouble or a busy printer; once it is sent, anything but a clear answer is an unknown outcome and never retried. With 'completed' the step then waits
    /// (<see cref="Outcome.PrintWait"/>) until the printer says how the job ended. The result and the audit hold the connection, the job and its options;
    /// never the document's name or content.
    /// </summary>
    private async Task<Outcome> PrintDocumentAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var config = node.Config;
        var connection = PrintDocumentStep.Connection(config);
        var document = run.Document
            ?? throw new StepException("print.no_document", "There is no generated document to print: put a Generate PDF step before Print document on this path.", retryable: false);
        if (document.ContentType != Document.PdfContentType)
        {
            throw new StepException("print.not_pdf", "The current document isn't a PDF; only PDFs can be printed.", retryable: false);
        }

        if (run.Plan.Ordered.Any(n => n.Id == document.NodeId && n.Type == NodeCatalog.ProtectPdf))
        {
            throw new StepException("print.protected_pdf", "The document is locked with a password, which the printer doesn't have. Put Print document before Protect PDF.", retryable: false);
        }

        if (document.SizeBytes > PrintDocumentStep.MaxDocumentBytes)
        {
            throw new StepException("print.too_large", "The document is larger than 25 MB, the most Verso sends to a printer.", retryable: false);
        }

        var bytes = await store.ReadAsync(document.StorageKey, ct)
            ?? throw new StepException("storage.missing", "The generated document is missing from storage.", retryable: true);
        if (DocumentKeys.Sha256Hex(bytes) != document.Sha256)
        {
            throw new StepException("storage.integrity", "The stored document doesn't match its recorded SHA-256.", retryable: true);
        }

        var execution = run.Execution;
        var plan = new Printing.PrintPlan(
            PrintDocumentStep.JobName(execution.Id, node.Id, run.Iteration), bytes, PrintDocumentStep.Copies(config), PrintDocumentStep.Side(config),
            PrintDocumentStep.Paper(config), PrintDocumentStep.Tray(config), PrintDocumentStep.Color(config));
        Printing.PrintResult sent;
        try
        {
            sent = await printing.RunAsync(connection, plan, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sent = Printing.PrintResult.Unknown(); // the client reports failures as results; anything else may have come after the job was sent
        }

        if (!sent.Ok)
        {
            throw new StepException(
                sent.Code!, sent.OutcomeUnknown ? $"{Printing.PrintMessages.OutcomeUnknown} Job name: {plan.JobName}." : Printing.PrintMessages.For(sent.Code!), sent.Retryable && !sent.OutcomeUnknown);
        }

        var now = clock.GetUtcNow();
        db.AuditEntries.Add(AuditEntry.Record(
            ExecutionService.Actions.PrintJobSent, ExecutionService.EntityType, execution.Id.ToString(), ActorId, ActorName, now,
            JsonSerializer.Serialize(new { executionId = execution.Id, nodeId = node.Id, iteration = run.Iteration, connection, jobName = plan.JobName, printerJobId = sent.JobId, copies = plan.Copies, sizeBytes = bytes.Length }),
            execution.CorrelationId));
        var waits = PrintDocumentStep.WaitFor(config) == PrintDocumentStep.WaitCompleted;
        DateTimeOffset? dueAt = waits ? now.AddHours(PrintDocumentStep.GiveUpAfterHours(config)) : null;
        var result = new
        {
            connection, jobName = plan.JobName, printerJobId = sent.JobId, copies = plan.Copies, sides = plan.Sides, paper = plan.Paper, tray = plan.Tray, color = plan.Color,
            sizeBytes = bytes.Length, optionsChanged = sent.Changed, waitFor = PrintDocumentStep.WaitFor(config), sentAt = now, dueAt, state = "accepted",
        };
        if (!waits)
        {
            return new Outcome(PrintDocumentStep.Success, result);
        }

        if (sent.JobId is not { } jobId)
        {
            throw new StepException("print.result_unknown", "The printer took the job but gave it no number, so Verso can't follow it. Check the printer before retrying: a retry prints again.", retryable: false);
        }

        return new Outcome(null, result, PrintWait: PrintJobWait.Create(execution.Id, node.Id, run.Iteration, connection, jobId, now, dueAt!.Value, now + Printing.PrintJobPolling.FirstCheck));
    }

    /// <summary>
    /// Write metadata file (ADR 0046): fills the author's XML, JSON, CSV or plain-text template (addendum 1) from the run data (every value encoded for the
    /// format) and puts the file in place, through an SFTP
    /// connection (the Upload to SFTP machinery of ADR 0040: uploads allowed, host key pinned) or a configured local location. A value or file name the data
    /// can't make, or a file already there when the step says not to overwrite, is the data's fault: port 'failed' (the run ends Rejected unless handled),
    /// nothing left behind. Failures before the rename are retried when they are network or folder trouble; from the rename on, any failure is an unknown
    /// outcome and never retried. The result and the audit entry hold the target, folder, file name, format, size and SHA-256; never the file's content or a value in it.
    /// </summary>
    private async Task<Outcome> WriteMetadataAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var sftpTarget = MetadataFileStep.IsSftp(node.Config);
        if (!sftpTarget && !MetadataFileStep.IsFolder(node.Config))
        {
            throw new StepException("metadata.target_invalid", $"Step '{node.Title}' doesn't say where to write (an SFTP server or a local folder).", retryable: false);
        }

        var format = MetadataFileStep.Format(node.Config);
        var template = MetadataFileStep.Template(node.Config);
        var separator = MetadataFileStep.Separator(node.Config);
        if (MetadataFileStep.ValidateTemplate(format, template, separator) is { } broken)
        {
            throw new StepException(broken.Code, $"The file template of step '{node.Title}' can't be used: {broken.Message}", retryable: false);
        }

        var folder = MetadataFileStep.Text(node.Config, "folder");
        string target;
        if (sftpTarget)
        {
            target = UploadSftpStep.Connection(node.Config);
            if (target.Length == 0 || !UploadSftpStep.IsValidFolder(folder))
            {
                throw new StepException("metadata.target_invalid", $"Step '{node.Title}' needs an SFTP connection and a folder that starts with / and has no '..'.", retryable: false);
            }
        }
        else
        {
            target = MetadataFileStep.Text(node.Config, "location");
            folder = folder.Trim('/');
            if (!PrintQueues.IsValidKey(target) || !MetadataFileStep.IsValidSubFolder(folder))
            {
                throw new StepException("metadata.target_invalid", $"Step '{node.Title}' needs a local location key and a sub-folder of plain folder names.", retryable: false);
            }
        }

        var execution = run.Execution;
        var reserved = MetadataFileStep.ReservedValues(
            execution.Id, execution.WorkflowKey, execution.WorkflowVersionNumber, execution.StartedAt ?? clock.GetUtcNow(),
            run.Document is { } d ? (d.FileName, d.SizeBytes, d.Sha256, d.ContentType) : null);
        var (bytes, issues) = MetadataFileStep.Render(format, template, separator, run.Data, reserved);
        if (bytes is null)
        {
            return new Outcome(MetadataFileStep.Failed, new { issues });
        }

        var (fileName, nameIssues) = MetadataFileStep.ResolveFileName(MetadataFileStep.Text(node.Config, "fileName"), run.Data, run.Document?.FileName, format);
        if (fileName is null)
        {
            return new Outcome(MetadataFileStep.Failed, new { issues = nameIssues });
        }

        var tempName = UploadSftpStep.TempName(execution.Id, node.Id, run.Iteration);
        var overwrite = MetadataFileStep.Overwrite(node.Config);
        bool replaced;
        long durationMs = 0;
        try
        {
            if (sftpTarget)
            {
                var result = await sftp.RunAsync(target, new Sftp.SftpUploadPlan(folder, fileName, tempName, bytes, overwrite), ct);
                if (!result.Ok)
                {
                    if (result.OutcomeUnknown)
                    {
                        throw new StepException("metadata.outcome_unknown", MetadataMessages.OutcomeUnknown, retryable: false);
                    }

                    if (result.Code == "sftp.file_exists")
                    {
                        return new Outcome(MetadataFileStep.Failed, new { issues = new[] { new { code = "file.exists", message = "A file with this name is already in the folder.", field = "fileName" } } });
                    }

                    throw new StepException(result.Code!, result.Message ?? Sftp.SftpMessages.For(result.Code!), retryable: result.Retryable);
                }

                replaced = result.Replaced;
                durationMs = result.DurationMs;
            }
            else
            {
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                replaced = await metadataFolder.WriteAsync(new MetadataFileWrite(target, folder, fileName, tempName, bytes, overwrite), ct);
                durationMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
        }
        catch (MetadataFileException ex)
        {
            if (ex.Code == "file.exists")
            {
                return new Outcome(MetadataFileStep.Failed, new { issues = new[] { new { code = ex.Code, message = ex.Message, field = "fileName" } } });
            }

            throw ex.OutcomeUnknown
                ? new StepException("metadata.outcome_unknown", MetadataMessages.OutcomeUnknown, retryable: false)
                : new StepException(ex.Code, ex.Message, ex.Retryable);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or StepException))
        {
            // The services report failures as results or MetadataFileExceptions; anything else is unexpected and may have come after the rename was sent.
            throw new StepException("metadata.outcome_unknown", MetadataMessages.OutcomeUnknown, retryable: false);
        }

        var sha256 = DocumentKeys.Sha256Hex(bytes);
        var where = sftpTarget ? "sftp" : "folder";
        // Audited when the file is known to be in place; saved with the step's success (the same SaveChanges in RunStepAsync).
        db.AuditEntries.Add(AuditEntry.Record(
            ExecutionService.Actions.MetadataFileWritten, ExecutionService.EntityType, execution.Id.ToString(), ActorId, ActorName, clock.GetUtcNow(),
            JsonSerializer.Serialize(new { executionId = execution.Id, nodeId = node.Id, iteration = run.Iteration, target = where, key = target, folder, fileName, format, sizeBytes = bytes.Length, sha256, replaced }),
            execution.CorrelationId));
        return new Outcome(MetadataFileStep.Written, new { target = where, key = target, folder, fileName, format, sizeBytes = bytes.Length, sha256, replaced, durationMs });
    }

    /// <summary>
    /// Folder output (ADR 0059): saves the run's current document as one file in a local location the administrator configured, under the file name built
    /// from the run data. The document is read back from storage and its SHA-256 checked first. A file name the data can't make, or a file already there when
    /// the step says not to overwrite, is the data's fault: port 'failed' (the run ends Rejected unless handled), nothing left behind. Failures before the
    /// rename are retried when they are folder trouble; from the rename on, any failure is an unknown outcome and never retried. The result and the audit
    /// entry hold the location key, sub-folder, file name, size and SHA-256; never the content or a path.
    /// </summary>
    private async Task<Outcome> FolderOutputAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var location = FolderOutputStep.Location(node.Config);
        var folder = FolderOutputStep.SubFolder(node.Config);
        if (!PrintQueues.IsValidKey(location) || !MetadataFileStep.IsValidSubFolder(folder))
        {
            throw new StepException("folder.target_invalid", $"Step '{node.Title}' needs a location key and a sub-folder of plain folder names.", retryable: false);
        }

        var document = run.Document
            ?? throw new StepException("folder.no_document", "There is no generated document to save: put a Generate PDF, Generate DOCX, Generate HTML email or Combine PDFs step before Folder output on this path.", retryable: false);
        var (fileName, issues) = FolderOutputStep.ResolveFileName(FolderOutputStep.Text(node.Config, "fileName"), run.Data, document.FileName);
        if (fileName is null)
        {
            return new Outcome(FolderOutputStep.Failed, new { issues });
        }

        var bytes = await store.ReadAsync(document.StorageKey, ct)
            ?? throw new StepException("storage.missing", "The generated document is missing from storage.", retryable: true);
        if (DocumentKeys.Sha256Hex(bytes) != document.Sha256)
        {
            throw new StepException("storage.integrity", "The stored document doesn't match its recorded SHA-256.", retryable: true);
        }

        var execution = run.Execution;
        var overwrite = FolderOutputStep.Overwrite(node.Config);
        bool replaced;
        long durationMs;
        try
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            replaced = await metadataFolder.WriteAsync(new MetadataFileWrite(location, folder, fileName, UploadSftpStep.TempName(execution.Id, node.Id, run.Iteration), bytes, overwrite), ct);
            durationMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }
        catch (MetadataFileException ex)
        {
            if (ex.Code == "file.exists")
            {
                return new Outcome(FolderOutputStep.Failed, new { issues = new[] { new { code = ex.Code, message = ex.Message, field = "fileName" } } });
            }

            throw ex.OutcomeUnknown
                ? new StepException("folder.outcome_unknown", FolderOutputMessages.OutcomeUnknown, retryable: false)
                : new StepException(ex.Code, ex.Message, ex.Retryable);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or StepException))
        {
            // The writer reports failures as MetadataFileExceptions; anything else is unexpected and may have come after the rename was sent.
            throw new StepException("folder.outcome_unknown", FolderOutputMessages.OutcomeUnknown, retryable: false);
        }

        // Audited when the file is known to be in place; saved with the step's success (the same SaveChanges in RunStepAsync).
        db.AuditEntries.Add(AuditEntry.Record(
            ExecutionService.Actions.FolderFileSaved, ExecutionService.EntityType, execution.Id.ToString(), ActorId, ActorName, clock.GetUtcNow(),
            JsonSerializer.Serialize(new { executionId = execution.Id, nodeId = node.Id, iteration = run.Iteration, key = location, folder, fileName, sizeBytes = bytes.Length, sha256 = document.Sha256, replaced }),
            execution.CorrelationId));
        return new Outcome(FolderOutputStep.Saved, new { key = location, folder, fileName, sizeBytes = bytes.Length, sha256 = document.Sha256, replaced, durationMs });
    }

    /// <summary>
    /// Generate Excel (ADR 0065): the list at the step's data path becomes the rows of a new workbook, which is stored like any generated document. A list
    /// the data doesn't have, an item that isn't an object or a value that doesn't fit its column is the data's fault: port 'failed' (the run ends Rejected
    /// unless handled). The result holds counts and the file's name, never a cell value.
    /// </summary>
    private async Task<Outcome> GenerateExcelAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var execution = run.Execution;
        if (await FindDocumentAsync(execution.Id, node.Id, run.Iteration, ct) is { } existing)
        {
            run.Document = existing;
            return new Outcome(GenerateExcelStep.Success, DocumentResult(existing, []));
        }

        if (GenerateExcelStep.FromTemplate(node.Config))
        {
            return await FillExcelTemplateAsync(run, node, ct);
        }

        var (columns, columnsProblem) = ExcelRows.ParseColumns(GenerateExcelStep.Columns(node.Config));
        var sheetName = GenerateExcelStep.SheetName(node.Config);
        if (columnsProblem is not null || ExcelWorkbookWriter.ValidateSheetName(sheetName) is not null)
        {
            // Checked when the workflow is published: only a definition changed outside Verso gets here.
            throw new StepException("excel.bad_settings", $"Step '{node.Title}' has columns or a sheet name that can't be used.", retryable: false);
        }

        var (rows, issues) = ExcelRows.Build(run.Data, GenerateExcelStep.List(node.Config), columns);
        if (rows is null)
        {
            return new Outcome(GenerateExcelStep.Failed, new { issues });
        }

        var (document, warnings) = await StoreWorkbookAsync(run, node, ExcelWorkbookWriter.Create(sheetName, [.. columns.Select(c => c.Header)], rows), ct);
        return new Outcome(GenerateExcelStep.Success, new
        {
            documentId = document.Id, document.FileName, document.SizeBytes, document.Sha256, rows = rows.Count, columns = columns.Count, warnings,
        });
    }

    /// <summary>
    /// Generate Excel from a template (ADR 0078): the file frozen on the workflow version (the current one in a test run) with the run's data in its cells. Data
    /// that can't fill it takes 'failed' with issues that name the sheet, cell and item. A file that is gone, changed or no longer accepted fails the run.
    /// </summary>
    private async Task<Outcome> FillExcelTemplateAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var key = GenerateExcelStep.Template(node.Config);
        var content = run.ExcelTemplates.TryGetValue(key, out var frozen)
            ? await db.ExcelTemplateRevisions.AsNoTracking().Where(r => r.Id == frozen.Id).Select(r => r.Content).SingleOrDefaultAsync(ct)
            : null;
        if (content is null || DocumentKeys.Sha256Hex(content) != frozen!.Sha256)
        {
            throw new StepException("excel.template_unavailable", $"The Excel template '{key}' of step '{node.Title}' is missing or not the file it was published with.", retryable: false);
        }

        var filled = Ingestion.ExcelTemplate.Fill(content, run.Data, run.Formats, ct)
            ?? throw new StepException("excel.template_unavailable", $"The Excel template '{key}' of step '{node.Title}' can't be used. An administrator can upload it again to see why.", retryable: false);
        if (filled.Content is null)
        {
            return new Outcome(GenerateExcelStep.Failed, new { issues = filled.Issues });
        }

        var (document, warnings) = await StoreWorkbookAsync(run, node, filled.Content, ct);
        return new Outcome(GenerateExcelStep.Success, new
        {
            documentId = document.Id, document.FileName, document.SizeBytes, document.Sha256, template = key, templateRevision = frozen.Revision,
            rows = filled.Rows.Sum(r => r.Rows), sheets = filled.Rows.Select(r => new { sheet = r.Sheet, rows = r.Rows }), warnings,
        });
    }

    /// <summary>Stores a workbook as the run's current document, named from the step's file name pattern.</summary>
    private async Task<(Document Document, IEnumerable<string> Warnings)> StoreWorkbookAsync(Run run, Workflows.WorkflowNode node, byte[] content, CancellationToken ct)
    {
        var key = DocumentKeys.Staging(run.Execution.Id, node.Id, run.Iteration, DocumentNames.Xlsx);
        await store.WriteAsync(key, content, ct);

        var pattern = PatternText.Resolve(GenerateExcelStep.Text(node.Config, "fileName"), run.Data, run.Formats);
        var document = Document.Generate(
            run.Execution.Id, node.Id, templateVersionId: null, DocumentNames.FileName(pattern.Text, DocumentNames.Xlsx), content.LongLength,
            DocumentKeys.Sha256Hex(content), store.Provider, key, clock.GetUtcNow(), iteration: run.Iteration, contentType: Document.XlsxContentType);
        db.Documents.Add(document);
        run.Document = document;
        return (document, pattern.Missing.Select(p => $"fileName: no value for '{p}'"));
    }

    /// <summary>
    /// Generate XML (ADR 0073): the step's XML template filled from the run's data (elements repeated with <c>v:each</c>, left out with <c>v:if</c>), checked
    /// against the step's XSD when it has one, and stored like any generated document. A value the data doesn't have or a file the schema refuses is the
    /// data's fault: port 'failed' (the run ends Rejected unless handled). The result holds counts and the file's name, never a value.
    /// </summary>
    private async Task<Outcome> GenerateXmlAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var execution = run.Execution;
        if (await FindDocumentAsync(execution.Id, node.Id, run.Iteration, ct) is { } existing)
        {
            run.Document = existing;
            return new Outcome(GenerateXmlStep.Success, DocumentResult(existing, []));
        }

        // Both are checked when the workflow is published: only a definition changed outside Verso gets past them here.
        var (template, problem) = XmlDocumentTemplate.Parse(GenerateXmlStep.Template(node.Config));
        if (template is null)
        {
            throw new StepException("xml.bad_settings", $"Step '{node.Title}' has an XML template that can't be used ({problem!.Code}).", retryable: false);
        }

        System.Xml.Schema.XmlSchemaSet? schema = null;
        if (GenerateXmlStep.Schema(node.Config).Trim().Length > 0)
        {
            (schema, var schemaProblem) = XmlSchemaCheck.Compile(GenerateXmlStep.Schema(node.Config));
            if (schema is null)
            {
                throw new StepException("xml.bad_settings", $"Step '{node.Title}' has a schema that can't be used ({schemaProblem!.Code}).", retryable: false);
            }
        }

        var reserved = MetadataFileStep.ReservedValues(execution.Id, execution.WorkflowKey, execution.WorkflowVersionNumber, execution.StartedAt ?? clock.GetUtcNow(), null);
        var rendered = template.Render(run.Data, reserved, GenerateXmlStep.Indent(node.Config), ct);
        if (rendered.Bytes is not { } content)
        {
            return new Outcome(GenerateXmlStep.Failed, new { issues = rendered.Issues });
        }

        if (schema is not null && XmlSchemaCheck.Validate(schema, content, ct) is { Count: > 0 } schemaIssues)
        {
            return new Outcome(GenerateXmlStep.Failed, new { issues = schemaIssues });
        }

        var key = DocumentKeys.Staging(execution.Id, node.Id, run.Iteration, DocumentNames.Xml);
        await store.WriteAsync(key, content, ct);

        var pattern = PatternText.Resolve(GenerateXmlStep.Text(node.Config, "fileName") is { Length: > 0 } name ? name : GenerateXmlStep.DefaultFileName, run.Data, run.Formats);
        var document = Document.Generate(
            execution.Id, node.Id, templateVersionId: null, DocumentNames.FileName(pattern.Text, DocumentNames.Xml), content.LongLength,
            DocumentKeys.Sha256Hex(content), store.Provider, key, clock.GetUtcNow(), iteration: run.Iteration, contentType: Document.XmlContentType);
        db.Documents.Add(document);
        run.Document = document;
        return new Outcome(GenerateXmlStep.Success, new
        {
            documentId = document.Id, document.FileName, document.SizeBytes, document.Sha256, elements = rendered.Repeated, schemaChecked = schema is not null,
            warnings = pattern.Missing.Select(p => $"fileName: no value for '{p}'"),
        });
    }

    /// <summary>
    /// Generate JSON (ADR 0074): the step's JSON template filled from the run's data (items repeated with <c>v:each</c>, values left out with <c>v:if</c>), or
    /// the data at a path as it is, checked against the step's JSON Schema when it has one, and stored like any generated document. A value the data doesn't
    /// have or a file the schema refuses is the data's fault: port 'failed' (the run ends Rejected unless handled). The result holds counts and the file's
    /// name, never a value.
    /// </summary>
    private async Task<Outcome> GenerateJsonAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var execution = run.Execution;
        if (await FindDocumentAsync(execution.Id, node.Id, run.Iteration, ct) is { } existing)
        {
            run.Document = existing;
            return new Outcome(GenerateJsonStep.Success, DocumentResult(existing, []));
        }

        // Both are checked when the workflow is published: only a definition changed outside Verso gets past them here.
        var mode = GenerateJsonStep.Mode(node.Config);
        JsonDocumentTemplate? template = null;
        if (mode == GenerateJsonStep.ModeTemplate)
        {
            (template, var problem) = JsonDocumentTemplate.Parse(GenerateJsonStep.Template(node.Config));
            if (template is null)
            {
                throw new StepException("json.bad_settings", $"Step '{node.Title}' has a JSON template that can't be used ({problem!.Code}).", retryable: false);
            }
        }
        else if (GenerateJsonStep.DataPathOf(node.Config) is { Length: > 0 } dataPath && !Verso.Rendering.Binding.DataPath.IsValid(dataPath))
        {
            throw new StepException("json.bad_settings", $"Step '{node.Title}' has a data path that can't be used (json.data_path_invalid).", retryable: false);
        }

        JsonSchemaCheck.Compiled? schema = null;
        if (GenerateJsonStep.Schema(node.Config).Trim().Length > 0)
        {
            (schema, var schemaProblem) = JsonSchemaCheck.Compile(GenerateJsonStep.Schema(node.Config));
            if (schema is null)
            {
                throw new StepException("json.bad_settings", $"Step '{node.Title}' has a schema that can't be used ({schemaProblem!.Code}).", retryable: false);
            }
        }

        var indent = GenerateJsonStep.Indent(node.Config);
        JsonDocumentTemplate.Rendered rendered;
        if (template is not null)
        {
            var reserved = MetadataFileStep.ReservedValues(execution.Id, execution.WorkflowKey, execution.WorkflowVersionNumber, execution.StartedAt ?? clock.GetUtcNow(), null);
            rendered = template.Render(run.Data, reserved, indent, ct);
        }
        else
        {
            rendered = JsonDocumentTemplate.RenderData(run.Data, GenerateJsonStep.DataPathOf(node.Config), indent, ct);
        }

        if (rendered.Bytes is not { } content)
        {
            return new Outcome(GenerateJsonStep.Failed, new { issues = rendered.Issues });
        }

        if (schema is not null && JsonSchemaCheck.Validate(schema, content, ct) is { Count: > 0 } schemaIssues)
        {
            return new Outcome(GenerateJsonStep.Failed, new { issues = schemaIssues });
        }

        var key = DocumentKeys.Staging(execution.Id, node.Id, run.Iteration, DocumentNames.Json);
        await store.WriteAsync(key, content, ct);

        var pattern = PatternText.Resolve(GenerateJsonStep.Text(node.Config, "fileName") is { Length: > 0 } name ? name : GenerateJsonStep.DefaultFileName, run.Data, run.Formats);
        var document = Document.Generate(
            execution.Id, node.Id, templateVersionId: null, DocumentNames.FileName(pattern.Text, DocumentNames.Json), content.LongLength,
            DocumentKeys.Sha256Hex(content), store.Provider, key, clock.GetUtcNow(), iteration: run.Iteration, contentType: Document.JsonContentType);
        db.Documents.Add(document);
        run.Document = document;
        return new Outcome(GenerateJsonStep.Success, new
        {
            documentId = document.Id, document.FileName, document.SizeBytes, document.Sha256, mode, items = rendered.Repeated, schemaChecked = schema is not null,
            warnings = pattern.Missing.Select(p => $"fileName: no value for '{p}'"),
        });
    }

    /// <summary>
    /// Generate CSV (ADR 0075): one row per item of the step's list, the columns from its <c>Header = path | type</c> lines, written in the separator,
    /// decimal mark, date form, quoting, line ends and encoding the step names, and stored like any generated document. A list the data doesn't have or a
    /// value that doesn't fit its column is the data's fault: port 'failed' (the run ends Rejected unless handled). The result holds counts and the file's
    /// name, never a value.
    /// </summary>
    private async Task<Outcome> GenerateCsvAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var execution = run.Execution;
        if (await FindDocumentAsync(execution.Id, node.Id, run.Iteration, ct) is { } existing)
        {
            run.Document = existing;
            return new Outcome(GenerateCsvStep.Success, DocumentResult(existing, []));
        }

        // Both are checked when the workflow is published: only a definition changed outside Verso gets past them here.
        var (columns, columnProblem) = ExcelRows.ParseColumns(GenerateCsvStep.Columns(node.Config));
        var (options, _, _) = GenerateCsvStep.Options(node.Config);
        if (columnProblem is not null || options is null)
        {
            throw new StepException("csv.bad_settings", $"Step '{node.Title}' has settings that can't be used.", retryable: false);
        }

        var rendered = CsvWriter.Write(run.Data, GenerateCsvStep.List(node.Config), columns, options, ct);
        if (rendered.Bytes is not { } content)
        {
            return new Outcome(GenerateCsvStep.Failed, new { issues = rendered.Issues });
        }

        var key = DocumentKeys.Staging(execution.Id, node.Id, run.Iteration, DocumentNames.Csv);
        await store.WriteAsync(key, content, ct);

        var pattern = PatternText.Resolve(GenerateCsvStep.Text(node.Config, "fileName") is { Length: > 0 } name ? name : GenerateCsvStep.DefaultFileName, run.Data, run.Formats);
        var document = Document.Generate(
            execution.Id, node.Id, templateVersionId: null, DocumentNames.FileName(pattern.Text, DocumentNames.Csv), content.LongLength,
            DocumentKeys.Sha256Hex(content), store.Provider, key, clock.GetUtcNow(), iteration: run.Iteration, contentType: Document.CsvContentType);
        db.Documents.Add(document);
        run.Document = document;
        return new Outcome(GenerateCsvStep.Success, new
        {
            documentId = document.Id, document.FileName, document.SizeBytes, document.Sha256, rows = rendered.Rows, columns = columns.Count,
            encoding = options.Encoding, warnings = pattern.Missing.Select(p => $"fileName: no value for '{p}'"),
        });
    }

    /// <summary>
    /// Generate text (ADR 0076): the step's text template filled from the run's data (lines repeated with <c>each</c> blocks, left out with <c>if</c>
    /// blocks, values padded with the fixed-width filters), in the line ends and encoding the step names, and stored like any generated document. A value
    /// the data doesn't have or one that doesn't fit its width is the data's fault: port 'failed' (the run ends Rejected unless handled). The result holds
    /// counts and the file's name, never a value.
    /// </summary>
    private async Task<Outcome> GenerateTextAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var execution = run.Execution;
        if (await FindDocumentAsync(execution.Id, node.Id, run.Iteration, ct) is { } existing)
        {
            run.Document = existing;
            return new Outcome(GenerateTextStep.Success, DocumentResult(existing, []));
        }

        // Checked when the workflow is published: only a definition changed outside Verso gets past these here.
        var (template, problem) = TextDocumentTemplate.Parse(GenerateTextStep.Template(node.Config));
        var encodingKey = GenerateTextStep.EncodingKey(node.Config);
        var encoding = GenerateTextStep.EncodingFor(encodingKey);
        var lineEndKey = GenerateTextStep.LineEndKey(node.Config);
        var recordLength = GenerateTextStep.RecordLength(node.Config);
        if (template is null || encoding is null || !GenerateTextStep.LineEnds.ContainsKey(lineEndKey) || recordLength == 0
            || (lineEndKey == GenerateTextStep.LineEndNone && recordLength is null))
        {
            throw new StepException("text.bad_settings", $"Step '{node.Title}' has settings that can't be used{(problem is null ? "" : $" ({problem.Code})")}.", retryable: false);
        }

        var options = new TextDocumentTemplate.Options(
            lineEndKey switch { GenerateTextStep.LineEndCrlf => "\r\n", GenerateTextStep.LineEndLf => "\n", _ => "" },
            recordLength, encoding, encodingKey == GenerateTextStep.EncodingUtf8Bom, GenerateTextStep.Cut(node.Config), run.Formats);
        var reserved = MetadataFileStep.ReservedValues(execution.Id, execution.WorkflowKey, execution.WorkflowVersionNumber, execution.StartedAt ?? clock.GetUtcNow(), null);
        var rendered = template.Render(run.Data, reserved, options, ct);
        if (rendered.Bytes is not { } content)
        {
            return new Outcome(GenerateTextStep.Failed, new { issues = rendered.Issues });
        }

        var key = DocumentKeys.Staging(execution.Id, node.Id, run.Iteration, DocumentNames.Txt);
        await store.WriteAsync(key, content, ct);

        var pattern = PatternText.Resolve(GenerateTextStep.Text(node.Config, "fileName") is { Length: > 0 } name ? name : GenerateTextStep.DefaultFileName, run.Data, run.Formats);
        var document = Document.Generate(
            execution.Id, node.Id, templateVersionId: null, DocumentNames.FileName(pattern.Text, GenerateTextStep.ExtensionOf(pattern.Text)), content.LongLength,
            DocumentKeys.Sha256Hex(content), store.Provider, key, clock.GetUtcNow(), iteration: run.Iteration, contentType: Document.TextContentType);
        db.Documents.Add(document);
        run.Document = document;
        return new Outcome(GenerateTextStep.Success, new
        {
            documentId = document.Id, document.FileName, document.SizeBytes, document.Sha256, lines = rendered.Lines, items = rendered.Repeated,
            encoding = encodingKey, warnings = pattern.Missing.Select(p => $"fileName: no value for '{p}'"),
        });
    }

    /// <summary>
    /// Add rows to Excel (ADR 0065): reads the workbook from a configured location, adds the list's rows below the first sheet's last row (or builds a new
    /// workbook when the file isn't there and the step says to create it) and puts it back under a temporary name, then renames it over the old one after
    /// checking that the file is still the one that was read. Data the step can't turn into rows is port 'failed'. Trouble before the rename is retried when
    /// it may pass (the file is open in Excel, was changed meanwhile); from the rename on any failure is an unknown outcome and never retried. A workbook
    /// Verso can't read or write fails the run (an operator fixes the file and retries). The result and the audit entry hold the file's name, counts, size
    /// and SHA-256, never a cell value.
    /// </summary>
    private async Task<Outcome> AppendExcelAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var config = node.Config;
        var location = AppendExcelStep.Location(config);
        var folder = AppendExcelStep.SubFolder(config);
        var (columns, columnsProblem) = ExcelRows.ParseColumns(GenerateExcelStep.Columns(config));
        var sheetName = GenerateExcelStep.SheetName(config);
        if (!PrintQueues.IsValidKey(location) || !MetadataFileStep.IsValidSubFolder(folder) || columnsProblem is not null || ExcelWorkbookWriter.ValidateSheetName(sheetName) is not null)
        {
            // Checked when the workflow is published: only a definition changed outside Verso gets here.
            throw new StepException("excel.bad_settings", $"Step '{node.Title}' needs a location key, a sub-folder of plain folder names, columns and a sheet name that can be used.", retryable: false);
        }

        var (fileName, nameIssues) = AppendExcelStep.ResolveFileName(AppendExcelStep.Text(config, "fileName"), run.Data);
        if (fileName is null)
        {
            return new Outcome(AppendExcelStep.Failed, new { issues = nameIssues });
        }

        var (rows, issues) = ExcelRows.Build(run.Data, GenerateExcelStep.List(config), columns);
        if (rows is null)
        {
            return new Outcome(AppendExcelStep.Failed, new { issues });
        }

        var headers = columns.Select(c => c.Header).ToList();
        var execution = run.Execution;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        byte[]? before;
        try
        {
            before = await metadataFolder.ReadAsync(location, folder, fileName, AppendExcelStep.MaxFileBytes, ct);
        }
        catch (MetadataFileException ex)
        {
            throw new StepException(ex.Code, ex.Message, ex.Retryable);
        }

        var created = before is null;
        byte[] content;
        if (before is null)
        {
            if (!AppendExcelStep.CreateWhenMissing(config))
            {
                throw new StepException("excel.file_missing", "The workbook isn't in the folder, and the step is set to fail when it is missing. Put the file there, then retry the run.", retryable: false);
            }

            content = ExcelWorkbookWriter.Create(sheetName, headers, rows);
        }
        else if (rows.Count == 0)
        {
            return new Outcome(AppendExcelStep.Saved, new { key = location, folder, fileName, rowsAdded = 0, created = false, changed = false });
        }
        else
        {
            var (updated, problem) = ExcelWorkbookWriter.AppendRows(before, headers, rows);
            if (updated is null)
            {
                throw new StepException(problem!.Code, problem.Message, retryable: false);
            }

            content = updated;
        }

        if (content.LongLength > AppendExcelStep.MaxFileBytes)
        {
            throw new StepException("workbook.too_large", $"The workbook would be larger than {AppendExcelStep.MaxFileBytes / (1024 * 1024)} MB.", retryable: false);
        }

        try
        {
            await metadataFolder.WriteAsync(
                new MetadataFileWrite(location, folder, fileName, UploadSftpStep.TempName(execution.Id, node.Id, run.Iteration), content, Overwrite: !created,
                    ExpectedSha256: before is null ? null : DocumentKeys.Sha256Hex(before)), ct);
        }
        catch (MetadataFileException ex)
        {
            if (ex.Code == "file.exists")
            {
                throw new StepException("file.changed", "The workbook appeared in the folder while the step ran. Nothing was changed; the step reads it again.", retryable: true);
            }

            throw ex.OutcomeUnknown
                ? new StepException("excel.outcome_unknown", ExcelMessages.OutcomeUnknown, retryable: false)
                : new StepException(ex.Code, ex.Message, ex.Retryable);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or StepException))
        {
            // The writer reports failures as MetadataFileExceptions; anything else is unexpected and may have come after the rename was sent.
            throw new StepException("excel.outcome_unknown", ExcelMessages.OutcomeUnknown, retryable: false);
        }

        var durationMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var sha256 = DocumentKeys.Sha256Hex(content);
        // Audited when the file is known to be in place; saved with the step's success (the same SaveChanges in RunStepAsync).
        db.AuditEntries.Add(AuditEntry.Record(
            ExecutionService.Actions.ExcelRowsAdded, ExecutionService.EntityType, execution.Id.ToString(), ActorId, ActorName, clock.GetUtcNow(),
            JsonSerializer.Serialize(new { executionId = execution.Id, nodeId = node.Id, iteration = run.Iteration, key = location, folder, fileName, rowsAdded = rows.Count, created, sizeBytes = content.Length, sha256 }),
            execution.CorrelationId));
        return new Outcome(AppendExcelStep.Saved, new { key = location, folder, fileName, rowsAdded = rows.Count, created, changed = true, sizeBytes = content.Length, sha256, durationMs });
    }

    /// <summary>Upload to SFTP without a connection is simulated: nothing connects to a server. The step succeeds and its result says that nothing was uploaded.</summary>
    private static Outcome UploadSftp(Workflows.WorkflowNode node)
    {
        string Text(string name) => node.Config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        return new Outcome("success", new { simulated = true, uploaded = false, host = Text("host"), folder = Text("folder") });
    }

    /// <summary>Assemble document pack is simulated: nothing is assembled and no file is made. The step takes the 'success' path; its result holds counts and names from the step's settings, no document content.</summary>
    private static Outcome AssemblePack(Workflows.WorkflowNode node)
    {
        string Text(string name) => node.Config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        var files = Text("files").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
        return new Outcome("success", new { simulated = true, assembled = false, files, format = Text("format"), fileName = Text("filename") });
    }

    /// <summary>Request e-signature is simulated: nothing is sent to a signing provider. The step takes the 'submitted' path; its result holds no addresses, only how many signers there would be.</summary>
    private static Outcome RequestSignature(Workflows.WorkflowNode node)
    {
        string Text(string name) => node.Config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        return new Outcome("submitted", new { simulated = true, sent = false, document = Text("document"), signers = EmailAddresses.Parse(Text("signers")).Addresses.Count, order = Text("order") });
    }

    /// <summary>
    /// Request e-signature with a connection (ADR 0042): the run's current document goes to DocuSign as ONE envelope to the signers built from the run data,
    /// and the step then waits (<see cref="Outcome.Wait"/>) until the Worker's follow-up finds the envelope completed, declined, voided or past due. A signer,
    /// subject or message the data can't make, or an envelope DocuSign refuses as invalid, is the data's fault: port 'failed' (the run ends Rejected unless
    /// handled), nothing sent. Every other failure fails the run and is never retried: known not sent, or outcome unknown (the request key in the hidden custom
    /// field finds the envelope). The result and the audit hold the connection, the envelope id, the number of signers and the request key; never a name,
    /// an address, the subject or the message.
    /// </summary>
    private async Task<Outcome> RequestSignatureAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var config = node.Config;
        var connection = RequestSignatureStep.Connection(config);
        var anchor = RequestSignatureStep.Text(config, "anchor").Trim();
        if (RequestSignatureStep.ValidateAnchor(anchor) is { } anchorProblem)
        {
            throw new StepException("signature.bad_settings", anchorProblem, retryable: false); // checked at publish: only a definition changed outside Verso
        }

        var document = run.Document
            ?? throw new StepException("signature.no_document", "There is no generated document to sign: put a Generate PDF, Generate DOCX or Combine PDFs step before Request e-signature on this path.", retryable: false);
        if (document.ContentType is not (Domain.Documents.Document.PdfContentType or Domain.Documents.Document.DocxContentType))
        {
            throw new StepException("signature.document_unsupported", "Only a PDF or a Word document can be sent for signature, not an HTML email.", retryable: false);
        }

        if (document.SizeBytes > RequestSignatureStep.MaxDocumentBytes)
        {
            throw new StepException("signature.document_too_large", "The document is larger than 25 MB, the most DocuSign accepts.", retryable: false);
        }

        var (signers, signerIssues) = RequestSignatureStep.Recipients(RequestSignatureStep.Text(config, "recipients"), run.Data);
        var (subject, subjectIssues) = RequestSignatureStep.Build(RequestSignatureStep.Text(config, "subject"), run.Data, "subject", RequestSignatureStep.MaxSubjectLength, singleLine: true);
        var (message, messageIssues) = RequestSignatureStep.Build(RequestSignatureStep.Text(config, "message"), run.Data, "message", RequestSignatureStep.MaxMessageLength, singleLine: false);
        var issues = signerIssues.Concat(subjectIssues).Concat(messageIssues).ToList();
        if (issues.Count == 0 && string.IsNullOrWhiteSpace(subject))
        {
            issues.Add(new { code = "signature.subject_empty", message = "The subject is empty once the values are filled in.", field = "subject" });
        }

        if (issues.Count > 0)
        {
            return new Outcome(RequestSignatureStep.Failed, new { issues });
        }

        // Read last, once the data is known to make an envelope: nothing has been sent yet, so a missing file can be retried.
        var bytes = await store.ReadAsync(document.StorageKey, ct)
            ?? throw new StepException("storage.missing", "The generated document is missing from storage.", retryable: true);
        if (DocumentKeys.Sha256Hex(bytes) != document.Sha256)
        {
            throw new StepException("storage.integrity", "The stored document doesn't match its recorded SHA-256.", retryable: true);
        }

        var sequential = RequestSignatureStep.Order(config) == RequestSignatureStep.OrderSequential;
        var execution = run.Execution;
        var requestKey = RequestSignatureStep.RequestKey(execution.Id, node.Id, run.Iteration);
        var expireDays = RequestSignatureStep.ExpireDays(config);
        var draft = new Signatures.EnvelopeDraft(
            subject!, message is { Length: > 0 } ? message : null, document.FileName, document.ContentType == Domain.Documents.Document.DocxContentType ? "docx" : "pdf", bytes,
            [.. signers.Select((s, i) => new Signatures.EnvelopeSigner(s.Name, s.Email, sequential ? i + 1 : 1))], expireDays, anchor.Length > 0 ? anchor : null, requestKey);

        Signatures.SignatureSendResult sent;
        try
        {
            sent = await signatures.RunAsync(connection, draft, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new StepException("signature.outcome_unknown", Signatures.SignatureMessages.OutcomeUnknown + $" Request key: {requestKey}.", retryable: false);
        }

        if (!sent.Ok)
        {
            if (sent.Rejected)
            {
                // DocuSign said no: nothing created, and the same envelope would be refused again. The data's fault, the run ends Rejected unless handled.
                return new Outcome(RequestSignatureStep.Failed, new
                {
                    issues = new[] { new { code = sent.Code, message = sent.Message, field = "recipients", errorCode = sent.ErrorCode } },
                    connection, status = sent.HttpStatus, requestKey,
                });
            }

            var text = sent.OutcomeUnknown ? $"{sent.Message} Request key: {requestKey}." : $"{sent.Message}{(sent.HttpStatus is { } s ? $" (HTTP {s})" : "")}";
            throw new StepException(sent.Code!, text, retryable: false); // never retried automatically (ADR 0042)
        }

        var now = clock.GetUtcNow();
        var dueAt = RequestSignatureStep.DueAt(now, config);
        db.AuditEntries.Add(AuditEntry.Record(
            ExecutionService.Actions.SignatureRequestSent, ExecutionService.EntityType, execution.Id.ToString(), ActorId, ActorName, now,
            JsonSerializer.Serialize(new { executionId = execution.Id, nodeId = node.Id, iteration = run.Iteration, connection, envelopeId = sent.EnvelopeId, signers = signers.Count, requestKey }),
            execution.CorrelationId));
        var wait = SignatureRequest.Create(execution.WorkflowId, execution.Id, node.Id, run.Iteration, connection, sent.EnvelopeId!, now, dueAt,
            now + Signatures.SignaturePollingOptions.FirstCheck);
        return new Outcome(null, new
        {
            connection, envelopeId = sent.EnvelopeId, signers = signers.Count, order = RequestSignatureStep.Order(config), expiresInDays = expireDays,
            sentAt = now, dueAt, requestKey, documentName = document.FileName, documentId = document.Id,
        }, Wait: wait);
    }

    /// <summary>Wait for event is simulated: nothing is awaited. The step takes the path chosen in 'preview' ('received' unless set to 'timeout').</summary>
    private static Outcome WaitEvent(Workflows.WorkflowNode node)
    {
        string Text(string name) => node.Config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        var timedOut = Text("preview") == "timeout";
        return new Outcome(timedOut ? "timeout" : "received", new { simulated = true, waited = false, outcome = timedOut ? "timeout" : "received", @event = Text("event"), correlation = Text("correlation") });
    }

    /// <summary>
    /// Deduplicate (ADR 0033). For real: the SHA-256 fingerprint of the value at the 'key' path is claimed in the key store, per workflow and key path
    /// (Current batch: per run, so only the items of its For each loop compare). Free, or already this run's for the same step and item (a retried or
    /// resumed run): 'unique'. Held by another run, step or item: 'duplicate'. A key that is missing or not a single value: 'failed', nothing claimed
    /// (unconnected: Rejected data.dedup_key_invalid). The result holds the scope and outcome, never the value. Without mode 'real' (every step saved
    /// before ADR 0033) the step stays simulated.
    /// </summary>
    private async Task<Outcome> DeduplicateAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        if (DeduplicateStep.Mode(node.Config) != DeduplicateStep.ModeReal)
        {
            return Deduplicate(node);
        }

        var scope = QuerySetting(node, "scope");
        var (claim, issue) = DedupClaimFor(run, node);
        if (claim is null)
        {
            return new Outcome("failed", new { mode = DeduplicateStep.ModeReal, scope, outcome = "failed", issues = new List<object> { issue! } });
        }

        var outcome = await dedup.ClaimAsync(claim, ct) ? "unique" : "duplicate";
        return new Outcome(outcome, new { mode = DeduplicateStep.ModeReal, scope, outcome });
    }

    /// <summary>The claim of a real Deduplicate step for the current item, or the issue that makes its key unusable (code, message and the key path).</summary>
    private (DedupClaim? Claim, object? Issue) DedupClaimFor(Run run, Workflows.WorkflowNode node)
    {
        var keyPath = QuerySetting(node, "key").Trim();
        if (!DataPath.TryResolve(run.Data, keyPath, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return (null, new { code = "dedup.key_missing", message = $"The business key '{keyPath}' is missing or null in the data.", field = keyPath });
        }

        if (DeduplicateStep.Canonical(value) is not { } canonical)
        {
            return (null, new
            {
                code = "dedup.key_invalid",
                message = $"The business key '{keyPath}' holds {(value.ValueKind == JsonValueKind.Array ? "a list" : "a group of fields")}; only text, a number or true/false can be compared.",
                field = keyPath,
            });
        }

        var now = clock.GetUtcNow();
        var batch = QuerySetting(node, "scope") == DeduplicateStep.ScopeBatch;
        return (new DedupClaim(run.Execution.WorkflowId, keyPath, DeduplicateStep.Hash(canonical), batch ? run.Execution.Id : null, run.Execution.Id,
            node.Id, run.Iteration, now, now + (batch ? DeduplicateStep.BatchExpiry : DeduplicateStep.Retention(QuerySetting(node, "retention")))), null);
    }

    /// <summary>Deduplicate is simulated: nothing is stored or compared. The step takes the path chosen in 'preview' ('unique' unless set to 'duplicate').</summary>
    private static Outcome Deduplicate(Workflows.WorkflowNode node)
    {
        string Text(string name) => node.Config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        var duplicate = Text("preview") == "duplicate";
        return new Outcome(duplicate ? "duplicate" : "unique", new { simulated = true, checkedAgainstStore = false, outcome = duplicate ? "duplicate" : "unique", key = Text("key"), scope = Text("scope") });
    }

    /// <summary>
    /// Lookup / enrich (ADR 0032). With a source, looks one record up by the key at the 'key' path: in a database table with the SELECT Verso writes
    /// (<see cref="LookupEnrichStep.BuildSql"/>, the key as @key, at most 2 rows so a key that isn't unique is seen), through an API connection with one
    /// GET, or in a SharePoint list (ADR 0097). One record: stored at the result field, port 'found'. None: port 'missing' when it is connected; otherwise 'If no match' decides: continue with
    /// the result field empty ('found'), or 'missing' (the run ends Rejected data.lookup_not_found). A key that is missing or not a single value, two rows,
    /// or a path the data can't fill: port 'failed', nothing sent for the key (unconnected: Rejected data.lookup_invalid). Connection, SQL and HTTP failures
    /// fail or retry the run as Query database and Fetch from API do. The result holds counts, status and the connection key, never a value. Without a
    /// source (every step saved before ADR 0032) the step stays simulated.
    /// </summary>
    private async Task<Outcome> LookupEnrichAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        if (LookupEnrichStep.Source(node.Config) == LookupEnrichStep.SourceNone)
        {
            return LookupEnrich(node);
        }

        var read = await LookupReadAsync(run, node, ct);
        if (read.Invalid)
        {
            return new Outcome("failed", read.Result);
        }

        var destination = QuerySetting(node, "destination");
        if (read.Matched)
        {
            run.Data = LookupEnrichStep.WithValue(run.Data, destination, read.Record);
            return new Outcome("found", read.Result);
        }

        if (run.Plan.Next(node.Id, "missing") is null && QuerySetting(node, "missing") == "continue")
        {
            run.Data = LookupEnrichStep.WithValue(run.Data, destination, null);
            return new Outcome("found", read.Result);
        }

        return new Outcome("missing", read.Result);
    }

    /// <summary>What a lookup read: <see cref="Invalid"/> (the data can't make the lookup; <see cref="Result"/> holds the issues), or matched with the record, or no match.</summary>
    private sealed record LookupRead(bool Invalid, bool Matched, JsonNode? Record, object Result);

    private static LookupRead LookupInvalid(string code, string message, string? field = null) =>
        new(true, false, null, new { issues = new List<object> { new { code, message, field } } });

    /// <summary>Does the lookup of a step with a source (database, api or sharepoint); used by the step and by a resumed run.</summary>
    private async Task<LookupRead> LookupReadAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var source = LookupEnrichStep.Source(node.Config);
        var keyPath = QuerySetting(node, "key");
        if (!DataPath.TryResolve(run.Data, keyPath, out var keyValue))
        {
            return LookupInvalid("lookup.key_missing", $"The lookup key '{keyPath}' is missing or null in the data.", keyPath);
        }

        var key = Scalar(keyValue);
        if (key is null)
        {
            return LookupInvalid("lookup.key_invalid", $"The lookup key '{keyPath}' holds {(keyValue.ValueKind == JsonValueKind.Array ? "a list" : "a group of fields")}; only text, a number or true/false can be looked up.", keyPath);
        }

        if (source == LookupEnrichStep.SourceDatabase)
        {
            // All checked when the workflow was published, so only a definition changed outside Verso gets here: the author's mistake, not the data's.
            var table = QuerySetting(node, "table").Trim(); // trimmed as the publish check trims it
            var matchColumn = QuerySetting(node, "matchColumn").Trim();
            var (columns, columnsProblem) = LookupEnrichStep.ParseColumns(QuerySetting(node, "columns"));
            if ((LookupEnrichStep.ValidateTable(table) ?? LookupEnrichStep.ValidateColumn(matchColumn) ?? columnsProblem) is { } problem)
            {
                throw new StepException("lookup.bad_settings", problem, retryable: false);
            }

            var connection = QuerySetting(node, "databaseConnection");
            var read = await RunQueryAsync(new DatabaseQueryRequest(connection, LookupEnrichStep.BuildSql(table, matchColumn, columns),
                new Dictionary<string, object?>(StringComparer.Ordinal) { ["key"] = key }, 2, TimeSpan.FromSeconds(15)), ct);
            if (read.Rows.Count > 1)
            {
                return new LookupRead(true, false, null, new
                {
                    issues = new List<object> { new { code = "lookup.not_unique", message = "More than one row has this key, so Verso can't tell which record to use.", field = keyPath } },
                    source, rows = read.Rows.Count, connection,
                });
            }

            var result = new { source, matched = read.Rows.Count == 1, rows = read.Rows.Count, columns = read.Columns, durationMs = read.DurationMs, connection };
            if (read.Rows.Count == 0)
            {
                return new LookupRead(false, false, null, result);
            }

            JsonNode? record;
            try
            {
                record = JsonSerializer.SerializeToNode(read.Rows[0], Json);
            }
            catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException or ArgumentException)
            {
                throw new StepException("lookup.value_unsupported", "A column has a type that can't be added to the data. Bring back another column or use Query database with a CAST.", retryable: false);
            }

            return new LookupRead(false, true, record, result);
        }

        if (source == LookupEnrichStep.SourceSharePoint)
        {
            return await LookupInSharePointAsync(node, keyPath, ApiFetchStep.ScalarText(keyValue), ct);
        }

        var template = QuerySetting(node, "path").Trim(); // trimmed as the publish check trims it
        if (ApiPathTemplate.Validate(template) is { } pathProblem)
        {
            throw new StepException("lookup.bad_settings", pathProblem, retryable: false);
        }

        var (path, pathIssues) = ApiPathTemplate.Resolve(template, run.Data);
        if (pathIssues.Count > 0 || path is null)
        {
            return new LookupRead(true, false, null, new { issues = pathIssues });
        }

        var apiConnection = QuerySetting(node, "apiConnection");
        var fetched = await RunFetchAsync(new ApiFetchRequest(apiConnection, path, [], 64 * 1024, TimeSpan.FromSeconds(15)), ct);
        var matched = HasAnswer(fetched);
        return new LookupRead(false, matched, matched ? JsonNode.Parse(fetched.Body!.Value.GetRawText()) : null,
            new { source, matched, status = fetched.HttpStatus, durationMs = fetched.DurationMs, responseBytes = fetched.ResponseBytes, connection = apiConnection });
    }

    /// <summary>The SharePoint source of a lookup (ADR 0097): the item whose match column equals the key; the key itself never reaches a result or message.</summary>
    private async Task<LookupRead> LookupInSharePointAsync(Workflows.WorkflowNode node, string keyPath, string? key, CancellationToken ct)
    {
        var settings = SharePoint.SharePointLookupSettings.Parse(node.Config);
        if (settings.Problems().Select(p => p.Message).FirstOrDefault() is { } problem)
        {
            throw new StepException("lookup.bad_settings", problem, retryable: false); // checked at publish: only a definition changed outside Verso gets here
        }

        if (key is null || SharePoint.SharePointListRules.Literal(settings.ColumnType, key) is null)
        {
            return LookupInvalid("lookup.key_invalid", settings.Number
                ? $"The lookup key '{keyPath}' isn't a number, and the match column holds numbers."
                : $"The lookup key '{keyPath}' is empty, longer than {SharePoint.SharePointListRules.MaxValueLength} characters or has characters that can't be searched for.", keyPath);
        }

        SharePoint.SharePointLookupResult found;
        try
        {
            found = await sharePointLookup.FindAsync(new SharePoint.SharePointLookupRequest(
                settings.Connection, settings.Site, settings.List, settings.MatchColumn, settings.Number, key, settings.ColumnList), ct);
        }
        catch (SharePoint.SharePointException ex)
        {
            throw SharePointFailed(ex);
        }

        var result = new { source = LookupEnrichStep.SourceSharePoint, matched = found.Matches == 1, items = found.Matches, connection = settings.Connection };
        return found.Matches > 1
            ? new LookupRead(true, false, null, new
            {
                issues = new List<object> { new { code = "lookup.not_unique", message = "More than one list item has this key, so Verso can't tell which record to use.", field = keyPath } },
                result.source, result.items, result.connection,
            })
            : new LookupRead(false, found.Matches == 1, found.Record, result);
    }

    /// <summary>Lookup / enrich without a source is simulated: nothing is looked up and the run's data is not changed. The step takes the 'found' path and its result says that nothing was looked up.</summary>
    private static Outcome LookupEnrich(Workflows.WorkflowNode node)
    {
        string Text(string name) => node.Config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        return new Outcome("found", new { simulated = true, lookedUp = false, conn = Text("conn"), key = Text("key"), destination = Text("destination") });
    }

    /// <summary>
    /// Call SOAP service (ADR 0082): one request with the author's XML filled from the run's data. 'done': an answer without a fault, merged under the result name
    /// (whole, or the chosen values). 'fault': the service's own error, merged there too; when nothing handles it, one on the service's side fails the step (an
    /// operator may retry it) and one that blames the request rejects the run. 'failed': the data can't make the request, nothing sent. A call that only reads
    /// is retried like Fetch from API; one that changes data never is, its answer is kept in the result for a resumed run and it is audited. The result holds
    /// no part of the request; the answer and the fault's text never reach a log, event or audit entry.
    /// </summary>
    private async Task<Outcome> CallSoapAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var (request, values, issues) = await PrepareSoapAsync(run, node, ct);
        if (request is null)
        {
            return new Outcome(CallSoapStep.Failed, new { issues });
        }

        var result = await RunSoapAsync(request, ct);
        if (request.Changes)
        {
            db.AuditEntries.Add(AuditEntry.Record(
                ExecutionService.Actions.SoapCallExecuted, ExecutionService.EntityType, run.Execution.Id.ToString(), ActorId, ActorName, clock.GetUtcNow(),
                JsonSerializer.Serialize(new
                {
                    executionId = run.Execution.Id, nodeId = node.Id, iteration = run.Iteration, connection = request.ConnectionKey, action = request.Action,
                    status = result.HttpStatus, faultCode = result.Fault?.Code, bytesSent = result.BytesSent, requestId = request.RequestId,
                }),
                run.Execution.CorrelationId));
        }

        var resultName = CallSoapStep.Text(node.Config, "resultName");
        object Summary(string? faultCode, bool answerKept, JsonNode? answer, JsonNode? fault) => new
        {
            connection = request.ConnectionKey, effect = request.Changes ? CallSoapStep.Changes : CallSoapStep.Reads, status = result.HttpStatus,
            bytesSent = result.BytesSent, responseBytes = result.ResponseBytes, durationMs = result.DurationMs, requestId = request.RequestId,
            faultCode, answerKept, answer, fault,
        };

        if (result.Fault is { } fault)
        {
            if (fault.SettingsProblem is { } problem)
            {
                throw new StepException(problem, SoapMessages.For(problem), retryable: false);
            }

            if (fault.Side == SoapFault.Receiver && run.Plan.Next(node.Id, CallSoapStep.Fault) is null)
            {
                throw new StepException("soap.fault", SoapMessages.ReceiverFault(fault.Code, request.Changes), retryable: false);
            }

            run.Data = WithResult(run.Data, resultName, fault.ToData(), "soap.data_not_object");
            return new Outcome(CallSoapStep.Fault, Summary(fault.Code, false, null, fault.ToData()));
        }

        if (!request.Changes)
        {
            run.Data = WithResult(run.Data, resultName, KeepSoap(result, values), "soap.data_not_object");
            return new Outcome(CallSoapStep.Done, Summary(null, false, null, null)); // the answer isn't stored: a resumed run reads it again
        }

        // The call has happened: an answer that can't be kept never fails the step.
        var kept = result.Answer is null ? null : CallSoapStep.Keep(result.Answer.Content, values).Kept;
        if (kept is not null)
        {
            run.Data = WithResult(run.Data, resultName, kept.DeepClone(), "soap.data_not_object");
        }

        return new Outcome(CallSoapStep.Done, Summary(null, kept is not null, kept, null));
    }

    /// <summary>What a reading call keeps of its answer; an answer that can't be kept fails the step.</summary>
    private static JsonObject KeepSoap(SoapCallResult result, IReadOnlyList<CallSoapStep.KeptValue> values)
    {
        var (kept, problem) = CallSoapStep.Keep(result.Answer?.Content, values);
        return kept ?? throw new StepException(problem!, SoapMessages.For(problem!), retryable: false);
    }

    /// <summary>Puts back the answer or fault a finished call kept in its result.</summary>
    private static void RestoreSoap(Run run, Workflows.WorkflowNode node, ExecutionStep step)
    {
        if (step.Result is null || JsonNode.Parse(step.Result) is not JsonObject saved)
        {
            return;
        }

        var kept = step.OutputPort == CallSoapStep.Fault ? saved["fault"] : saved["answerKept"]?.GetValue<bool>() == true ? saved["answer"] : null;
        if (kept is not null)
        {
            run.Data = WithResult(run.Data, CallSoapStep.Text(node.Config, "resultName"), kept.DeepClone(), "soap.data_not_object");
        }
    }

    /// <summary>The request for the step, or the issues when the data can't make it (nothing is sent). Issues name paths and lines, never a value.</summary>
    private async Task<(SoapCallRequest? Request, IReadOnlyList<CallSoapStep.KeptValue> Values, IReadOnlyList<object> Issues)> PrepareSoapAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        // Checked when the workflow was published, so only a definition changed outside Verso gets here: the author's mistake, not the data's.
        var config = node.Config;
        if (CallSoapStep.Check(config).Select(p => p.Code).FirstOrDefault() is { } broken)
        {
            throw new StepException("soap.bad_settings", $"Step '{node.Title}' has settings that can't be used ({broken}).", retryable: false);
        }

        var body = CallSoapStep.ParseBody(config).Template
            ?? throw new StepException("soap.bad_settings", $"Step '{node.Title}' has no SOAP body.", retryable: false);
        var header = CallSoapStep.ParseHeader(config).Template;
        var values = CallSoapStep.ParseValues(CallSoapStep.Text(config, "values")).Items;
        EnsureRecord(run.Data, "soap.data_not_object"); // before anything is sent: the answer must be able to go somewhere

        Document? document = null;
        string? content = null;
        if (CallSoapStep.NeedsDocument(config))
        {
            document = run.Document
                ?? throw new StepException("soap.no_document", "The request uses the generated document, but there is none: put a step that makes one before Call SOAP service on this path.", retryable: false);
            if (CallSoapStep.SendsDocument(config))
            {
                if ((document.SizeBytes + 2) / 3 * 4 > ApiDeliveryService.MaxBodyBytes)
                {
                    throw new StepException("api.body_too_large", SoapMessages.For("api.body_too_large"), retryable: false);
                }

                var bytes = await store.ReadAsync(document.StorageKey, ct)
                    ?? throw new StepException("storage.missing", "The generated document is missing from storage.", retryable: true); // nothing sent yet
                if (DocumentKeys.Sha256Hex(bytes) != document.Sha256)
                {
                    throw new StepException("storage.integrity", "The stored document doesn't match its recorded SHA-256.", retryable: true);
                }

                content = Convert.ToBase64String(bytes);
            }
        }

        var requestId = CallSoapStep.RequestIdFor(run.Execution.Id, node.Id, run.Iteration);
        var reserved = MetadataFileStep.ReservedValues(
            run.Execution.Id, run.Execution.WorkflowKey, run.Execution.WorkflowVersionNumber, run.Execution.StartedAt ?? clock.GetUtcNow(),
            document is null ? null : (document.FileName, document.SizeBytes, document.Sha256, document.ContentType));
        reserved[CallSoapStep.RequestId] = requestId;
        if (content is not null)
        {
            reserved[JsonDocumentTemplate.DocumentContent] = content;
        }

        var (path, issues) = ApiPathTemplate.Resolve(CallSoapStep.Text(config, "path"), run.Data);
        var head = header?.Render(run.Data, reserved, indent: false, fragment: true, ct);
        var filled = body.Render(run.Data, reserved, indent: false, fragment: true, ct);
        List<object> all = [.. issues, .. head?.Issues ?? [], .. filled.Issues];
        if (all.Count > 0 || path is null)
        {
            return (null, values, all);
        }

        var version = CallSoapStep.Version(config);
        return (new SoapCallRequest(
            CallSoapStep.Text(config, "connection"), path, version, CallSoapStep.Text(config, "action"), SoapEnvelope.Write(version, head?.Bytes ?? [], filled.Bytes!),
            CallSoapStep.ChangesData(config), requestId,
            Math.Clamp(DeliverApiStep.Number(config, "maxResponseKB", CallSoapStep.DefaultMaxResponseKB), 1, 1024) * 1024,
            TimeSpan.FromSeconds(Math.Clamp(DeliverApiStep.Number(config, "timeoutSeconds", CallSoapStep.DefaultTimeoutSeconds), 1, 60))), values, all);
    }

    /// <summary>Calls the service. A failure becomes a <see cref="StepException"/> with Verso's own message; a fault is an answer and is returned.</summary>
    private async Task<SoapCallResult> RunSoapAsync(SoapCallRequest request, CancellationToken ct)
    {
        SoapCallResult result;
        try
        {
            result = await soap.RunAsync(request, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = SoapCallService.ForEffect(SoapCallResult.Doubtful("api.unreachable"), request.Changes) with { Retryable = false }; // the service reports failures as results
        }

        return result.Code is { } code ? throw new StepException(code, SoapMessages.For(code), result.Retryable) : result;
    }

    /// <summary>
    /// Deliver via API with a connection (ADR 0041, ADR 0081): one POST, PUT, PATCH or DELETE with the run's document, its data as JSON, both, the author's own JSON, a form upload or no body, to the connection's host at the path built from
    /// the run data, with an idempotency key derived from (execution, step, iteration). A path value or data path the data can't give, or an API that refuses
    /// the request as invalid (400, 404, 409, 410, 413, 415, 422), is the data's fault: port 'failed' (the run ends Rejected unless handled). Every other
    /// failure fails the run and is never retried: known not delivered, or outcome unknown. The result and the audit entry hold the connection, the status, the
    /// sizes and the idempotency key; never the path, the body or the answer (merged into the data only when a result name is set).
    /// </summary>
    private async Task<Outcome> DeliverApiAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var config = node.Config;
        var connection = DeliverApiStep.Connection(config);
        var method = DeliverApiStep.Method(config);
        var body = DeliverApiStep.Body(config);
        var resultName = DeliverApiStep.Text(config, "resultName");
        var dataPath = DeliverApiStep.Text(config, "dataPath");

        // Checked when the workflow was published, so only a definition changed outside Verso gets here: the author's mistake, not the data's.
        var template = DeliverApiStep.Text(config, "path");
        if (ApiPathTemplate.Validate(template) is { } pathProblem)
        {
            throw new StepException("deliver.bad_path", pathProblem, retryable: false);
        }

        if (DeliverApiStep.SendsData(body) && dataPath.Length > 0 && !Verso.Rendering.Binding.DataPath.IsValid(dataPath))
        {
            throw new StepException("deliver.bad_data_path", $"Step '{node.Title}' has a data path that isn't valid.", retryable: false);
        }

        JsonDocumentTemplate? jsonBody = null;
        if (body == DeliverApiStep.BodyJson)
        {
            (jsonBody, var jsonProblem) = JsonDocumentTemplate.Parse(DeliverApiStep.Text(config, "json"), allowDocument: true);
            if (jsonBody is null)
            {
                throw new StepException("deliver.bad_json", $"Step '{node.Title}' has a JSON body that can't be used ({jsonProblem!.Code}).", retryable: false);
            }
        }

        var (formItems, formProblem) = body == DeliverApiStep.BodyForm ? DeliverApiStep.ParseForm(DeliverApiStep.Text(config, "formFields")) : ([], null);
        if (formProblem is not null)
        {
            throw new StepException("deliver.bad_form", $"Step '{node.Title}' has form fields that can't be used.", retryable: false);
        }

        if (resultName.Length > 0)
        {
            EnsureRecord(run.Data, "deliver.data_not_object"); // before anything is sent: the answer must be able to go somewhere
        }

        var (path, issues) = ApiPathTemplate.Resolve(template, run.Data);
        var allIssues = issues.ToList();
        JsonElement? payload = null;
        if (DeliverApiStep.SendsData(body))
        {
            if (dataPath.Length == 0)
            {
                payload = run.Data;
            }
            else if (Verso.Rendering.Binding.DataPath.TryResolve(run.Data, dataPath, out var part) && part.ValueKind != JsonValueKind.Null)
            {
                payload = part;
            }
            else
            {
                allIssues.Add(new { code = "deliver.data_missing", message = $"The data to send, '{(dataPath.Length > 40 ? dataPath[..40] + "…" : dataPath)}', is missing or null in the data.", field = dataPath });
            }
        }

        if (allIssues.Count > 0 || path is null)
        {
            return new Outcome(DeliverApiStep.Failed, new { issues = allIssues });
        }

        Document? document = null;
        byte[]? bytes = null;
        if (DeliverApiStep.NeedsDocument(config))
        {
            document = run.Document
                ?? throw new StepException("deliver.no_document", "There is no generated document to deliver: put a Generate PDF, Generate DOCX, Generate HTML email or Combine PDFs step before Deliver via API on this path, or send data only.", retryable: false);
            if (document.SizeBytes > ApiDeliveryService.MaxBodyBytes)
            {
                throw new StepException("api.body_too_large", ApiDeliveryMessages.For("api.body_too_large"), retryable: false);
            }

            bytes = await store.ReadAsync(document.StorageKey, ct)
                ?? throw new StepException("storage.missing", "The generated document is missing from storage.", retryable: true); // nothing sent yet
            if (DocumentKeys.Sha256Hex(bytes) != document.Sha256)
            {
                throw new StepException("storage.integrity", "The stored document doesn't match its recorded SHA-256.", retryable: true);
            }
        }

        var idempotencyKey = DeliverApiStep.IdempotencyKey(run.Execution.Id, node.Id, run.Iteration);
        (byte[] Body, string ContentType) composed = ([], "");
        if (body is DeliverApiStep.BodyJson or DeliverApiStep.BodyForm)
        {
            var reserved = MetadataFileStep.ReservedValues(
                run.Execution.Id, run.Execution.WorkflowKey, run.Execution.WorkflowVersionNumber, run.Execution.StartedAt ?? clock.GetUtcNow(),
                document is null ? null : (document.FileName, document.SizeBytes, document.Sha256, document.ContentType));
            IReadOnlyList<object> bodyIssues;
            if (jsonBody is not null)
            {
                if (DeliverApiStep.SendsDocument(config))
                {
                    if ((bytes!.LongLength + 2) / 3 * 4 > ApiDeliveryService.MaxBodyBytes)
                    {
                        throw new StepException("api.body_too_large", ApiDeliveryMessages.For("api.body_too_large"), retryable: false); // base64 is a third larger
                    }

                    reserved[JsonDocumentTemplate.DocumentContent] = Convert.ToBase64String(bytes);
                }

                var rendered = jsonBody.Render(run.Data, reserved, indent: false, ct);
                bodyIssues = rendered.Issues;
                composed = (rendered.Bytes ?? [], "application/json");
            }
            else
            {
                (var fields, bodyIssues) = DeliverApiStep.ResolveForm(formItems, run.Data, reserved);
                composed = DeliverApiStep.Multipart(fields, DeliverApiStep.FilePart(config), document!.FileName, document.ContentType, bytes!, idempotencyKey);
            }

            if (bodyIssues.Count > 0)
            {
                return new Outcome(DeliverApiStep.Failed, new { issues = bodyIssues }); // nothing sent
            }
        }

        var (content, contentType, fileName) = body switch
        {
            DeliverApiStep.BodyJson or DeliverApiStep.BodyForm or DeliverApiStep.BodyNone => (composed.Body, composed.ContentType, null),
            DeliverApiStep.BodyData => (System.Text.Encoding.UTF8.GetBytes(payload!.Value.GetRawText()), "application/json", (string?)null),
            DeliverApiStep.BodyDocumentAndData => (DocumentAndData(document!, bytes!, payload!.Value), "application/json", null),
            _ => (bytes!, document!.ContentType, document.FileName),
        };
        if (content.Length > ApiDeliveryService.MaxBodyBytes)
        {
            throw new StepException("api.body_too_large", ApiDeliveryMessages.For("api.body_too_large"), retryable: false);
        }

        var request = new ApiDeliveryRequest(
            connection, path, content, contentType, fileName, idempotencyKey,
            Math.Clamp(DeliverApiStep.Number(config, "maxResponseKB", DeliverApiStep.DefaultMaxResponseKB), 1, 256) * 1024,
            TimeSpan.FromSeconds(Math.Clamp(DeliverApiStep.Number(config, "timeoutSeconds", DeliverApiStep.DefaultTimeoutSeconds), 1, 60)), method);

        ApiDeliveryResult result;
        try
        {
            result = await apiDelivery.RunAsync(request, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new StepException("api.outcome_unknown", ApiDeliveryMessages.OutcomeUnknown, retryable: false); // the service reports failures as results
        }

        if (!result.Ok)
        {
            if (result.Rejected)
            {
                // The API said no: nothing delivered, and the same request would be refused again. The data's fault, the run ends Rejected unless handled.
                return new Outcome(DeliverApiStep.Failed, new
                {
                    issues = new[] { new { code = result.Code, message = result.Message, field = "path", status = result.HttpStatus } },
                    connection, status = result.HttpStatus, idempotencyKey,
                });
            }

            var message = result.OutcomeUnknown ? result.Message! : $"{result.Message}{(result.HttpStatus is { } s ? $" (HTTP {s})" : "")}";
            throw new StepException(result.Code!, message, retryable: false); // never retried automatically (ADR 0041)
        }

        // Merged only when wanted and possible; the delivery has happened either way, so an answer that can't be kept never fails the step. A kept answer is
        // also in the step result, because a delivered step is never called again: a resumed run puts it back from there (RestoreAsync).
        var answerKept = false;
        JsonNode? kept = null;
        if (resultName.Length > 0 && result.Body is { ValueKind: not JsonValueKind.Null } answer)
        {
            try
            {
                kept = JsonNode.Parse(answer.GetRawText());
                run.Data = WithResult(run.Data, resultName, kept?.DeepClone(), "deliver.data_not_object");
                answerKept = true;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
            {
                answerKept = false;
                kept = null;
            }
        }

        db.AuditEntries.Add(AuditEntry.Record(
            ExecutionService.Actions.ApiDeliverySent, ExecutionService.EntityType, run.Execution.Id.ToString(), ActorId, ActorName, clock.GetUtcNow(),
            JsonSerializer.Serialize(new { executionId = run.Execution.Id, nodeId = node.Id, iteration = run.Iteration, connection, method, status = result.HttpStatus, bytesSent = result.BytesSent, idempotencyKey }),
            run.Execution.CorrelationId));
        return new Outcome(DeliverApiStep.Delivered, new
        {
            connection, method, body, status = result.HttpStatus, bytesSent = result.BytesSent, responseBytes = result.ResponseBytes, durationMs = result.DurationMs,
            idempotencyKey, answerKept, answer = kept,
        });
    }

    /// <summary>The JSON body of 'document-and-data': <c>{ document: { fileName, contentType, sizeBytes, sha256, content (base64) }, data }</c>.</summary>
    private static byte[] DocumentAndData(Document document, byte[] bytes, JsonElement data)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("document");
            writer.WriteString("fileName", document.FileName);
            writer.WriteString("contentType", document.ContentType);
            writer.WriteNumber("sizeBytes", bytes.Length);
            writer.WriteString("sha256", document.Sha256);
            writer.WriteBase64String("content", bytes);
            writer.WriteEndObject();
            writer.WritePropertyName("data");
            data.WriteTo(writer);
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    /// <summary>Deliver via API without a connection is simulated: nothing is sent. The step takes the 'delivered' path and its result says that nothing was delivered.</summary>
    private static Outcome DeliverApi(Workflows.WorkflowNode node)
    {
        var url = node.Config.TryGetProperty("url", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        return new Outcome("delivered", new { simulated = true, sent = false, url });
    }

    /// <summary>
    /// Print queue (ADR 0007): writes the run's current PDF and a job file into the spool folder of the named queue. The job id is derived
    /// from (execution, step, iteration), so a retry rewrites the same files rather than queueing a second job. The PDF is read back
    /// from storage and its SHA-256 checked first. Only PDFs can be printed. The result holds the job id and queue key, no content.
    /// </summary>
    private async Task<Outcome> PrintQueueAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        string Text(string name) => node.Config.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        var queue = Text("queue");
        if (!PrintQueues.IsValidKey(queue))
        {
            throw new StepException("print.queue_invalid", $"Step '{node.Title}' has no valid print queue key.", retryable: false);
        }

        var document = run.Document
            ?? throw new StepException("print.no_document", "There is no generated document to print: put a Generate PDF step before Print queue on this path.", retryable: false);
        if (document.ContentType != Document.PdfContentType)
        {
            throw new StepException("print.not_pdf", $"'{document.FileName}' isn't a PDF; only PDFs can be printed.", retryable: false);
        }

        var bytes = await store.ReadAsync(document.StorageKey, ct)
            ?? throw new StepException("storage.missing", "The generated document is missing from storage.", retryable: true);
        if (DocumentKeys.Sha256Hex(bytes) != document.Sha256)
        {
            throw new StepException("storage.integrity", "The stored document doesn't match its recorded SHA-256.", retryable: true);
        }

        var envelope = PrintQueues.Envelopes.ContainsKey(Text("envelope")) ? Text("envelope") : PrintQueues.DefaultEnvelope;
        var duplex = !node.Config.TryGetProperty("duplex", out var d) || d.ValueKind != JsonValueKind.False;
        var jobId = DocumentKeys.Sha256Hex(System.Text.Encoding.UTF8.GetBytes($"{run.Execution.Id:N}/{node.Id}/{run.Iteration}"))[..32];
        try
        {
            await spooler.SpoolAsync(new PrintJob(jobId, queue, document.FileName, bytes, document.Sha256, envelope, duplex, clock.GetUtcNow()), ct);
        }
        catch (PrintSpoolException ex)
        {
            throw new StepException(ex.Code, ex.Message, ex.Retryable);
        }

        return new Outcome("queued", new { jobId, queue, fileName = document.FileName, sizeBytes = document.SizeBytes, envelope, duplex });
    }

    private async Task<Outcome> ArchiveAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)
    {
        var document = run.Document
            ?? throw new StepException("archive.no_document", "There is no generated document to archive: put a Generate PDF, Generate DOCX or Generate HTML email step before Archive on this path.", retryable: false);

        if (document.Status == DocumentStatus.Archived)
        {
            var existing = await db.ArchiveRecords.AsNoTracking().SingleAsync(a => a.DocumentId == document.Id, ct);
            return new Outcome(null, new { documentId = document.Id, existing.FolderPath, existing.RetentionUntil });
        }

        var warnings = new List<string>();
        var folder = PatternText.Resolve(node.Config.GetProperty("folderPattern").GetString()!, run.Data, run.Formats);
        warnings.AddRange(folder.Missing.Select(p => $"folderPattern: no value for '{p}'"));
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        var matched = new List<KeyValuePair<string, string>>();
        var matchIncomplete = false;
        foreach (var pair in node.Config.GetProperty("metadata").EnumerateArray())
        {
            var key = pair.GetProperty("key").GetString()!;
            var value = PatternText.Resolve(pair.GetProperty("value").GetString()!, run.Data, run.Formats);
            warnings.AddRange(value.Missing.Select(p => $"metadata {key}: no value for '{p}'"));
            metadata[key] = value.Text.Length > 300 ? value.Text[..300] : value.Text;
            if (pair.TryGetProperty("match", out var match) && match.ValueKind == JsonValueKind.True)
            {
                // A match value that is missing or blank must not replace anything: an empty AccountID would match every other empty one.
                if (value.Missing.Count > 0 || string.IsNullOrWhiteSpace(value.Text))
                {
                    matchIncomplete = true;
                    warnings.Add($"metadata {key}: no value to match on, so nothing was replaced");
                }
                else
                {
                    // The match key is built with the default formats, not the version's (ADR 0049): a version published after a format
                    // change must still match the documents archived before it. Versions without frozen formats get the same text as before.
                    var canonical = PatternText.Resolve(pair.GetProperty("value").GetString()!, run.Data).Text;
                    matched.Add(new KeyValuePair<string, string>(key, canonical.Length > 300 ? canonical[..300] : canonical));
                }
            }
        }

        var matchKey = matchIncomplete ? null : ArchiveMatch.Key(run.Execution.WorkflowId, matched);

        // Commit: staging → archive location, verifying the hash on the way in and after writing.
        var content = await store.ReadAsync(document.StorageKey, ct)
            ?? throw new StepException("storage.missing", "The generated document is missing from storage.", retryable: true);
        if (DocumentKeys.Sha256Hex(content) != document.Sha256)
        {
            throw new StepException("storage.integrity", "The stored document doesn't match its recorded SHA-256.", retryable: true);
        }

        var archiveKey = DocumentKeys.Archive(document.Id, document.CreatedAt, DocumentNames.ExtensionFor(document.ContentType));
        await store.WriteAsync(archiveKey, content, ct);
        var written = await store.ReadAsync(archiveKey, ct);
        if (written is null || DocumentKeys.Sha256Hex(written) != document.Sha256)
        {
            throw new StepException("storage.integrity", "The archived copy doesn't match the document's SHA-256.", retryable: true);
        }

        var now = clock.GetUtcNow();
        var retention = node.Config.GetProperty("retention").GetString()!;
        var retentionUntil = RetentionPeriod.Until(retention, now);
        var folderPath = DocumentNames.FolderPath(folder.Text);
        var searchText = string.Join('\n', metadata.Values.Prepend(document.FileName));
        // The template's category at the moment of archiving; a document without a template (HTML email) is uncategorised.
        var categoryId = document.TemplateVersionId is { } versionId
            ? await (from v in db.TemplateVersions.AsNoTracking()
                     join t in db.Templates.AsNoTracking() on v.TemplateId equals t.Id
                     where v.Id == versionId
                     select t.CategoryId).FirstOrDefaultAsync(ct)
            : null;
        var record = ArchiveRecord.Create(document.Id, retention, retentionUntil, folderPath, JsonSerializer.Serialize(metadata), searchText, now, categoryId, matchKey);
        var stagingKey = document.StorageKey;
        document.MarkArchived(archiveKey, now);
        db.ArchiveRecords.Add(record);

        // Replace (ADR 0014): older records of this workflow with the same match values are superseded, never deleted; the file stays, the audit trail says who replaced what.
        var supersededIds = new List<Guid>();
        if (matchKey is not null)
        {
            var older = await db.ArchiveRecords.Where(a => a.MatchKey == matchKey && a.SupersededAt == null && a.DocumentId != document.Id).ToListAsync(ct);
            foreach (var old in older)
            {
                old.Supersede(document.Id, now);
                supersededIds.Add(old.DocumentId);
                db.AuditEntries.Add(AuditEntry.Record(
                    DocumentService.SupersededAction, DocumentService.EntityType, old.DocumentId.ToString(), ActorId, ActorName, now,
                    JsonSerializer.Serialize(new { supersededBy = document.Id, executionId = run.Execution.Id }), run.Execution.CorrelationId));
            }
        }

        return new Outcome(null, new { documentId = document.Id, folderPath, retentionUntil, replacedDocumentIds = supersededIds, warnings },
            AfterSave: () => DeleteStagingAsync(stagingKey));
    }

    /// <summary>Re-establishes what a step that already succeeded produced (the parsed data or the document, for later steps).</summary>
    private async Task RestoreAsync(Run run, Workflows.WorkflowNode node, ExecutionStep step, CancellationToken ct)
    {
        if (TestRunStep.Simulates(run.Execution.IsTest, node.Type, node.Config))
        {
            return; // a step a test run simulated (ADR 0047) made nothing to put back: its recorded output is followed
        }

        if (NodeCatalog.ChangesOutsideWorld(node.Type, node.Config))
        {
            // A Write to database or Send SMS step that succeeded is only replayed (its recorded port is followed): it changed nothing in the run's data, and
            // running it again would repeat the write or send the message twice. Its record stays as it was; nothing is called on resume
            // (WriteDatabaseExecutionTests, SendSmsExecutionTests). A Deliver via API step that kept the API's answer (ADR 0041) puts it back from its result.
            if (node.Type == NodeCatalog.DeliverApi && step.OutputPort == DeliverApiStep.Delivered && step.Result is not null
                && JsonNode.Parse(step.Result) is JsonObject saved && saved["answerKept"]?.GetValue<bool>() == true)
            {
                run.Data = WithResult(run.Data, DeliverApiStep.Text(node.Config, "resultName"), saved["answer"]?.DeepClone(), "deliver.data_not_object");
            }

            if (node.Type == NodeCatalog.CallSoap)
            {
                RestoreSoap(run, node, step); // its kept answer or fault (ADR 0082)
            }

            // A signed envelope (ADR 0042): the signed PDF the Worker stored is the run's document from here on.
            if (node.Type == NodeCatalog.RequestSignature && step.OutputPort == RequestSignatureStep.SignedPort)
            {
                run.Document = await FindDocumentAsync(run.Execution.Id, node.Id, run.Iteration, ct)
                    ?? throw new StepException("signature.restore", $"Step '{node.Title}' was signed, but the signed document can't be found.", retryable: false);
            }

            return;
        }

        if (node.Type == NodeCatalog.FormSubmission && step.OutputPort == "out")
        {
            // ADR 0070: the file answers are rewritten with what was stored; taking them again finds them taken by this run and changes nothing else.
            await FormSubmissionAsync(run, node, ct);
        }
        else if (node.Type == NodeCatalog.CreateFormLink && step.OutputPort == Forms.CreateFormLinkStep.Created)
        {
            // ADR 0071: the link is found again (one per run, step and item) and its address made again from the key; nothing new is created.
            await CreateFormLinkAsync(run, node, ct);
        }
        else if (node.Type == NodeCatalog.ProtectPdf)
        {
            // ADR 0056: a step that took 'failed' made nothing and leaves the source document in place. A locked document is the run's document from here
            // on, and its generated password is derived again (it is never stored), but only with the master key it was made with.
            if (step.OutputPort == ProtectPdfStep.Success)
            {
                await RestoreProtectPdfAsync(run, node, step, ct);
            }
        }
        else if (NodeCatalog.FetchesFile(node.Type))
        {
            if (step.OutputPort == FetchFileStep.Found)
            {
                await RestoreFetchedFileAsync(run, node, step, ct);
            }
        }
        else if (NodeCatalog.ProducesDocument(node.Type))
        {
            run.Document = await FindDocumentAsync(run.Execution.Id, node.Id, run.Iteration, ct);
        }
        else if (node.Type == NodeCatalog.WaitBranches)
        {
            // The merge was done again before this step (RunBranchesAsync), from the paths' rebuilt states. A step on a path that reads again on resume
            // (Query database, Fetch from API, Lookup / enrich) may now bring values that conflict: the run can't continue as it was (ADR 0038).
            if (run.Join?.Failure is { } failure)
            {
                throw new StepException("join.restore", $"Step '{node.Title}' merged both paths before, but merging them again failed: {failure.Message}", retryable: false);
            }
        }
        else if (node.Type == NodeCatalog.WaitEvent && step.OutputPort == WaitEventStep.Received && WaitEventStep.Mode(node.Config) == WaitEventStep.ModeReal)
        {
            // The event's data lives only in the step result (ADR 0036): it is put back under the result name on every resume.
            var received = step.Result is null ? null : JsonNode.Parse(step.Result)?["data"];
            var name = QuerySetting(node, "resultName").Trim() is { Length: > 0 } n ? n : WaitEventStep.DefaultResultName;
            run.Data = WithResult(run.Data, name, received?.DeepClone() ?? new JsonObject(), "event.data_not_object");
        }
        else if (node.Type == NodeCatalog.AssemblePack && await FindDocumentAsync(run.Execution.Id, node.Id, run.Iteration, ct) is { } pack)
        {
            // A real pack (ADR 0035) is the path's document from here on; a simulated one made none and leaves the earlier document in place.
            run.Document = pack;
        }
        else if (node.Type == NodeCatalog.MapFields && step.OutputPort == "success")
        {
            // Mapping is deterministic, like parsing: the data is rebuilt rather than stored again.
            run.Data = FieldMapper.Apply(node.Config, run.Data).Data
                ?? throw new StepException("map.restore", $"Step '{node.Title}' succeeded before but its mapping can't be applied again.", retryable: false);
        }
        else if (node.Type == NodeCatalog.TransformData && step.OutputPort == "success")
        {
            // Transforming is deterministic, like mapping: the data is rebuilt rather than stored again.
            run.Data = DataTransformer.Apply(node.Config, run.Data, scripts, run.Formats, run.Library).Data
                ?? throw new StepException("transform.restore", $"Step '{node.Title}' succeeded before but its rules can't be applied again.", retryable: false);
        }
        else if (node.Type == NodeCatalog.MergeData && step.OutputPort == "success")
        {
            // Merging is deterministic, like transforming: the data is rebuilt rather than stored again.
            run.Data = DataMerger.Apply(node.Config, run.Data).Data
                ?? throw new StepException("merge.restore", $"Step '{node.Title}' succeeded before but its merge can't be applied again.", retryable: false);
        }
        else if (node.Type == NodeCatalog.ParseContent && step.OutputPort == "success")
        {
            // Parsing is deterministic, so the data is rebuilt rather than stored a second time.
            run.Data = RecordParser.Parse(node.Config, run.Data).Data
                ?? throw new StepException("parse.restore", $"Step '{node.Title}' succeeded before but its content can't be parsed again.", retryable: false);
        }
        else if (node.Type == NodeCatalog.QueryDatabase && step.OutputPort == "found")
        {
            // Rows are never stored (they may hold customer data, and step results are history every reader sees), so a resumed run (after an Approval,
            // a retry or a Worker restart) reads them again. A query is NOT deterministic: the database may have changed meanwhile, so the data the later
            // steps see can differ from what the first pass saw (ADR 0019). If the row is gone or the query fails now, the run can't continue as it was.
            // 'not-found' and 'failed' left the data unchanged: nothing to rebuild.
            var (bound, issues) = QueryParameters(node, run.Data);
            if (issues.Count > 0)
            {
                throw new StepException("query.restore", $"Step '{node.Title}' found a row before, but its parameters can't be filled again.", retryable: false);
            }

            DatabaseQueryResult read;
            try
            {
                read = await RunQueryAsync(node, QuerySetting(node, "connection"), bound, ct);
            }
            catch (StepException ex)
            {
                throw new StepException("query.restore", $"Step '{node.Title}' found a row before, but reading it again failed: {ex.Message}", ex.Retryable);
            }

            if (read.Rows.Count == 0)
            {
                throw new StepException("query.restore", $"Step '{node.Title}' found a row before, but reading it again found none: the database changed while the run waited.", retryable: false);
            }

            run.Data = WithQueryResult(node, run.Data, read);
        }
        else if (node.Type == NodeCatalog.RunCommand && step.OutputPort == RunCommandStep.Found)
        {
            // Its rows are never stored either, so a resumed run runs the command again (ADR 0052), as Query database does above.
            var (bound, issues) = QueryParameters(node, run.Data);
            if (issues.Count > 0)
            {
                throw new StepException("command.restore", $"Step '{node.Title}' found a row before, but its values can't be filled again.", retryable: false);
            }

            DatabaseQueryResult read;
            try
            {
                read = await RunQueryAsync(CommandQuery(CommandOf(run, node), bound), ct);
            }
            catch (StepException ex)
            {
                throw new StepException("command.restore", $"Step '{node.Title}' found a row before, but running its command again failed: {ex.Message}", ex.Retryable);
            }

            if (read.Rows.Count == 0)
            {
                throw new StepException("command.restore", $"Step '{node.Title}' found a row before, but running its command again found none: the database changed while the run waited.", retryable: false);
            }

            run.Data = WithQueryResult(node, run.Data, read);
        }
        else if (node.Type == NodeCatalog.CallProcedure && step.OutputPort == StoredProcedureStep.Found)
        {
            // A procedure that only reads: its rows are never stored (as for Query database, ADR 0019 point 9), so a resumed run calls it again (ADR 0039).
            // One that changes data never gets here (returned above: it is only replayed). 'not-found' and 'failed' left the data unchanged.
            var (bound, issues) = QueryParameters(node, run.Data);
            if (issues.Count > 0)
            {
                throw new StepException("procedure.restore", $"Step '{node.Title}' found a row before, but its parameters can't be filled again.", retryable: false);
            }

            DatabaseQueryResult read;
            try
            {
                read = await RunQueryAsync(ProcedureQuery(node, bound), ct);
            }
            catch (StepException ex)
            {
                throw new StepException("procedure.restore", $"Step '{node.Title}' found a row before, but calling it again failed: {ex.Message}", ex.Retryable);
            }

            if (read.Rows.Count == 0)
            {
                throw new StepException("procedure.restore", $"Step '{node.Title}' found a row before, but calling it again found none: the database changed while the run waited.", retryable: false);
            }

            run.Data = WithQueryResult(node, run.Data, read);
        }
        else if (node.Type == NodeCatalog.LookupEnrich && step.OutputPort == "found" && LookupEnrichStep.Source(node.Config) != LookupEnrichStep.SourceNone)
        {
            // The record is never stored (step results are history every reader sees), so a resumed run looks it up again, as Query database and Fetch from
            // API do (ADR 0032). A step that matched nothing and continued only emptied its result field: that is done again without a lookup. If the record
            // is gone or the lookup fails now, the run can't continue as it was: lookup.restore, retryable as the failure was.
            var destination = QuerySetting(node, "destination");
            bool matchedBefore;
            using (var before = JsonDocument.Parse(step.Result ?? "{}"))
            {
                matchedBefore = before.RootElement.TryGetProperty("matched", out var m) && m.ValueKind == JsonValueKind.True;
            }

            if (!matchedBefore)
            {
                run.Data = LookupEnrichStep.WithValue(run.Data, destination, null);
            }
            else
            {
                LookupRead read;
                try
                {
                    read = await LookupReadAsync(run, node, ct);
                }
                catch (StepException ex)
                {
                    throw new StepException("lookup.restore", $"Step '{node.Title}' found a record before, but looking it up again failed: {ex.Message}", ex.Retryable);
                }

                if (read.Invalid || !read.Matched)
                {
                    throw new StepException("lookup.restore", $"Step '{node.Title}' found a record before, but looking it up again found {(read.Invalid ? "a problem with its key" : "none")}: the data or the source changed while the run waited.", retryable: false);
                }

                run.Data = LookupEnrichStep.WithValue(run.Data, destination, read.Record);
            }
        }
        else if (node.Type == NodeCatalog.Deduplicate && step.OutputPort == "unique" && DeduplicateStep.Mode(node.Config) == DeduplicateStep.ModeReal)
        {
            // ADR 0033: a resumed run claims its key again. Still its own (it waited for an approval, or a retry): unique, as before. Given back when the
            // run failed and taken by another run before this retry: the run can't continue as unique, dedup.restore (a person decides).
            var (claim, _) = DedupClaimFor(run, node);
            if (claim is null || !await dedup.ClaimAsync(claim, ct))
            {
                throw new StepException("dedup.restore", $"Step '{node.Title}' found the business key unique before, but another run has taken it since: the run can't continue as unique.", retryable: false);
            }
        }
        else if (node.Type == NodeCatalog.CallSoap && step.OutputPort == CallSoapStep.Fault)
        {
            RestoreSoap(run, node, step); // the run took the fault's path: it stays there, without a second call
        }
        else if (node.Type == NodeCatalog.CallSoap && step.OutputPort == CallSoapStep.Done)
        {
            // A call that only reads: its answer is never stored, so a resumed run calls the service again (ADR 0082), as Fetch from API does below.
            var prepared = await PrepareSoapAsync(run, node, ct);
            if (prepared.Request is null)
            {
                throw new StepException("soap.restore", $"Step '{node.Title}' was answered before, but its request can't be made again.", retryable: false);
            }

            try
            {
                var called = await RunSoapAsync(prepared.Request, ct);
                if (called.Fault is { } fault)
                {
                    throw new StepException("soap.restore", $"the service answered with a SOAP fault ({fault.Code}).", retryable: false);
                }

                run.Data = WithResult(run.Data, CallSoapStep.Text(node.Config, "resultName"), KeepSoap(called, prepared.Values), "soap.data_not_object");
            }
            catch (StepException ex)
            {
                throw new StepException("soap.restore", $"Step '{node.Title}' was answered before, but calling the service again failed: {ex.Message}", ex.Retryable);
            }
        }
        else if (node.Type == NodeCatalog.FetchApi && step.OutputPort == "found")
        {
            // The answer is never stored (it is third-party data that may hold customer data, and step results are history every reader sees), so a resumed
            // run (after an Approval, a retry or a Worker restart) fetches it again with the same path and query. An API is NOT deterministic: its answer may
            // have changed meanwhile, so the later steps can see other data than the first pass did. If the answer is gone or the call fails now, the run can't
            // continue as it was: fetch.restore, retryable as the failure was (an operator retry resumes here). 'not-found' and 'failed' left the data unchanged.
            var (request, issues) = FetchRequest(node, run.Data);
            if (request is null || issues.Count > 0)
            {
                throw new StepException("fetch.restore", $"Step '{node.Title}' found an answer before, but its path or query values can't be filled again.", retryable: false);
            }

            ApiFetchResult fetched;
            try
            {
                fetched = await RunFetchAsync(request, ct);
            }
            catch (StepException ex)
            {
                throw new StepException("fetch.restore", $"Step '{node.Title}' found an answer before, but fetching it again failed: {ex.Message}", ex.Retryable);
            }

            if (!HasAnswer(fetched))
            {
                throw new StepException("fetch.restore", $"Step '{node.Title}' found an answer before, but fetching it again found none: the API changed while the run waited.", retryable: false);
            }

            try
            {
                run.Data = WithFetchResult(node, run.Data, fetched);
            }
            catch (StepException ex)
            {
                throw new StepException("fetch.restore", $"Step '{node.Title}' found an answer before, but the new answer can't be added to the data: {ex.Message}", retryable: false);
            }
        }
        else if (node.Type == NodeCatalog.AiDraft && step.OutputPort == DraftTextStep.Drafted)
        {
            // The model is never asked twice (ADR 0030): the draft is in the step's result; a resumed run (after the Human review, a retry, a restart) merges it
            // again, and the Human review then merges the person's version over it.
            var text = step.Result is null ? null : JsonNode.Parse(step.Result)?["text"]?.GetValue<string>();
            run.Data = WithResult(run.Data, QuerySetting(node, "resultName"), new JsonObject
            {
                ["text"] = text ?? throw new StepException("draft.restore", $"Step '{node.Title}' drafted a text before, but it can't be found in its result.", retryable: false),
            }, "draft.data_not_object");
        }
        else if (node.Type == NodeCatalog.HumanReviewStep && step.OutputPort == HumanReview.Approved)
        {
            // The values the reviewer approved (corrected or not) are in the step's result: later steps get exactly those (ADR 0029).
            var values = step.Result is null ? null : JsonNode.Parse(step.Result)?["values"]?.DeepClone();
            run.Data = WithResult(run.Data, QuerySetting(node, "field"), values as JsonObject
                ?? throw new StepException("review.restore", $"Step '{node.Title}' was approved, but its values can't be found in its result.", retryable: false),
                "review.data_not_object");
        }
        else if (node.Type == NodeCatalog.AiClassify && step.OutputPort is { } chosen && chosen != ClassifyDocumentStep.Failed)
        {
            // The model is never asked twice (ADR 0028): the chosen category is the step's output, kept in its result; a resumed run merges it again.
            run.Data = WithResult(run.Data, QuerySetting(node, "resultName"), new JsonObject { ["category"] = chosen }, "classify.data_not_object");
        }
        else if (node.Type == NodeCatalog.AiExtract && step.OutputPort is "extracted" or "needs-review")
        {
            // The model is never asked twice (ADR 0027): the values Verso accepted are in the step's result, so a resumed run (after the Approval on 'Needs
            // review', a retry or a Worker restart) merges exactly what the approver saw.
            run.Data = WithResult(run.Data, QuerySetting(node, "resultName"), StoredExtraction(step)
                ?? throw new StepException("extract.restore", $"Step '{node.Title}' extracted values before, but they can't be found in its result.", retryable: false),
                "extract.data_not_object");
        }
        else if (node.Type == NodeCatalog.AiPrompt && step.OutputPort is AiPromptStep.Answered or AiPromptStep.NeedsReview)
        {
            // The model is never asked twice (ADR 0089): the checked answer is in the step's result; a Human review then merges the person's version over it.
            run.Data = WithResult(run.Data, QuerySetting(node, "resultName"), StoredExtraction(step)
                ?? throw new StepException("prompt.restore", $"Step '{node.Title}' got an answer before, but it can't be found in its result.", retryable: false),
                "prompt.data_not_object");
        }
        else if (node.Type == NodeCatalog.AiCheck && step.OutputPort is AiCheckStep.Clean or AiCheckStep.Issues)
        {
            // The model is never asked twice (ADR 0091): the outcome and the number of findings are in the step's result.
            var count = step.Result is null ? null : JsonNode.Parse(step.Result)?["count"]?.GetValue<int>();
            run.Data = WithResult(run.Data, QuerySetting(node, "resultName"), CheckSummary(step.OutputPort, count
                ?? throw new StepException("check.restore", $"Step '{node.Title}' checked the data before, but its result can't be found.", retryable: false)),
                "check.data_not_object");
        }
        else if (node.Type == NodeCatalog.RedactData && step.OutputPort is RedactDataStep.Done or RedactDataStep.NeedsReview)
        {
            // The same copy again, never masked anew (ADR 0094): the values may have been read again since, and the model is never asked twice.
            var masked = step.Result is null ? null : (JsonNode.Parse(step.Result) as JsonObject)?[RedactDataStep.MaskedProperty]?.DeepClone();
            run.Data = WithResult(run.Data, QuerySetting(node, "resultName"), masked
                ?? throw new StepException("redact.restore", $"Step '{node.Title}' masked the values before, but its copy can't be found.", retryable: false),
                "redact.data_not_object");
        }

    }

    /// <summary>A step that succeeded before can't be re-established on resume: the run fails (an operator retry resumes here). Only the code is logged.</summary>
    private async Task FailRestoreAsync(Run run, Workflows.WorkflowNode node, ExecutionStep step, StepException ex)
    {
        var execution = run.Execution;
        var now = clock.GetUtcNow();
        LogStepFailed(logger, node.Id, execution.Id, step.Attempt, ex.Code);
        execution.Fail(ex.Code, ex.Message, now);
        Event(execution, ExecutionEventTypes.Failed, now, node.Id, Data(step, ("code", ex.Code), ("retryable", ex.Retryable)));
        Completed(execution, now);
        await SaveAsync(execution, CancellationToken.None);
    }

    private async Task FinishAsync(Run run, Workflows.WorkflowNode last, StepResult finished, CancellationToken ct)
    {
        var execution = run.Execution;
        var step = finished.Step;
        var now = clock.GetUtcNow();
        switch (last.Type, finished.Port)
        {
            case (NodeCatalog.Validate, "invalid"):
                using (var result = JsonDocument.Parse(step.Result ?? "{}"))
                {
                    var count = result.RootElement.TryGetProperty("issues", out var issues) ? issues.GetArrayLength() : 0;
                    execution.Reject("data.invalid", $"The data failed {count} validation rule(s) in step '{last.Title}'.", now);
                }

                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.ParseContent, "failed"):
                execution.Reject("data.unparseable", $"The content couldn't be parsed in step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.MapFields, "failed"):
                execution.Reject("data.unmappable", $"The data couldn't be mapped in step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.TransformData, "failed"):
                execution.Reject("data.untransformable", $"The data couldn't be transformed in step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.MergeData, "failed"):
                execution.Reject("data.unmergeable", $"The data couldn't be merged in step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.HumanReviewStep, HumanReview.Rejected):
                execution.Reject("review.declined", $"The review in step '{last.Title}' was declined.", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.ApprovalStep, Approval.Rejected):
                execution.Reject("approval.declined", $"The approval in step '{last.Title}' was declined.", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.AppendExcel, AppendExcelStep.Failed):
                execution.Reject("data.excel_invalid", $"The data can't be added to the workbook in step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.GeneratePdf or NodeCatalog.GenerateDocx or NodeCatalog.GenerateEmail or NodeCatalog.GenerateExcel or NodeCatalog.GenerateXml or NodeCatalog.GenerateJson or NodeCatalog.GenerateCsv or NodeCatalog.GenerateText, "failed"):
                execution.Reject("document.data_incomplete", $"The data can't produce a complete document in step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.SendEmail, "failed"):
                execution.Reject("email.data_incomplete", $"The data can't produce a complete email in step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.QueryDatabase, "failed"):
                execution.Reject("data.query_invalid", $"The data can't make a valid query in step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.RunCommand, RunCommandStep.Failed):
                execution.Reject("data.command_invalid", $"The data can't run the database command in step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.WriteDatabase, "failed"):
                execution.Reject("data.write_invalid", $"The data can't make a valid statement in step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.CallProcedure, StoredProcedureStep.Failed):
                execution.Reject("data.procedure_invalid", $"The data can't make the call in step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.SendSms, "failed"):
                execution.Reject("data.sms_invalid", $"The data can't make a valid message in step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.WriteMetadata, MetadataFileStep.Failed):
                execution.Reject("data.metadata_invalid", $"The data can't make the metadata file in step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.FolderOutput, FolderOutputStep.Failed):
                execution.Reject("data.folder_invalid", $"The file can't be saved in step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.UploadFtps, UploadSftpStep.Failed):
                execution.Reject("data.ftps_invalid", $"The file can't be uploaded in step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.UploadSftp, UploadSftpStep.Failed):
                execution.Reject("data.sftp_invalid", $"The file can't be uploaded in step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.DeliverApi, DeliverApiStep.Failed):
                execution.Reject("data.deliver_invalid", $"The delivery in step '{last.Title}' could not be made from the data or was refused by the API as invalid (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.CallSoap, CallSoapStep.Failed):
                execution.Reject("data.soap_invalid", $"The data can't make the SOAP request in step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.CallSoap, CallSoapStep.Fault):
                // Only a fault that blames the request gets here: one on the service's side already failed the step (CallSoapAsync).
                execution.Reject("data.soap_fault", $"The service refused the request of step '{last.Title}' with a SOAP fault (see its result).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.RequestSignature, RequestSignatureStep.Failed):
                execution.Reject("data.signature_invalid", $"The envelope in step '{last.Title}' could not be made from the data or was refused by DocuSign as invalid (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.RequestSignature, RequestSignatureStep.NotSigned):
                execution.Reject("signature.not_signed", $"The document in step '{last.Title}' was not signed (declined, voided or expired; see its result).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.PrintDocument, PrintDocumentStep.Failed):
                // Not the data's fault, so Failed: the step counts as failed too, and an operator retry prints again.
                using (var result = JsonDocument.Parse(step.Result ?? "{}"))
                {
                    var code = result.RootElement.TryGetProperty("code", out var c) ? c.GetString()! : "print.result_unknown";
                    step.FailOutcome(Printing.PrintMessages.For(code));
                    execution.Fail(code, $"Step '{last.Title}': {Printing.PrintMessages.For(code)} Check the printer first: retrying prints the document again.", now);
                }

                Event(execution, ExecutionEventTypes.Failed, now, last.Id, Data(step, ("code", execution.FailureCode)));
                break;
            case (NodeCatalog.FormSubmission, FormSubmissionStep.Failed):
                execution.Reject("data.form_invalid", $"The submitted data doesn't answer the form of step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.CreateFormLink, Forms.CreateFormLinkStep.Failed):
                execution.Reject("data.form_link_invalid", $"Step '{last.Title}' can't make the form link: a value it carries is missing or not a plain value (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.EmailInbox, "failed"):
                execution.Reject("data.mail_no_attachment", $"The email has no accepted attachment, which step '{last.Title}' requires.", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.LookupEnrich, "failed"):
                execution.Reject("data.lookup_invalid", $"The data can't make a valid lookup in step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.WaitEvent, WaitEventStep.Failed) when RealWaitRejects(last, finished.Port):
                execution.Reject("data.event_key_invalid", $"The data has no usable correlation key for step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.WaitEvent, WaitEventStep.TimedOut) when RealWaitRejects(last, finished.Port):
                execution.Reject("event.timed_out", $"Step '{last.Title}' waited for its event until the maximum wait passed.", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.Deduplicate, "failed"):
                execution.Reject("data.dedup_key_invalid", $"The data has no usable business key for step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.LookupEnrich, "missing"):
                execution.Reject("data.lookup_not_found", $"No record was found in step '{last.Title}'.", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.FetchApi, "failed"):
                execution.Reject("data.fetch_invalid", $"The data can't make a valid request in step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.GetSharePointFile or NodeCatalog.GetAzureBlobFile or NodeCatalog.GetS3File, FetchFileStep.Failed):
                execution.Reject($"data.{FetchFileStep.CodePrefix(last.Type)}_invalid", $"Step '{last.Title}' can't use the path or the file (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.AiExtract, "failed"):
                execution.Reject("data.extract_invalid", $"The document can't be used in step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.AiExtract, "needs-review"):
                // Never a success: values a person has not checked must not flow on (ADR 0027). Connect 'Needs review' to an Approval step.
                execution.Reject("data.extract_needs_review", $"Some values extracted in step '{last.Title}' are missing or doubtful and need a person's review (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.AiDraft, DraftTextStep.Failed):
                execution.Reject("data.draft_invalid", $"The data can't give the facts step '{last.Title}' needs (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.AiPrompt, AiPromptStep.Failed):
                execution.Reject("data.prompt_invalid", $"The data or the document can't be used in step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.AiCheck, AiCheckStep.Failed):
                execution.Reject("data.check_invalid", $"The data can't be checked in step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.RedactData, RedactDataStep.Failed):
                execution.Reject("data.redact_invalid", $"The values can't be masked in step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.RedactData, RedactDataStep.NeedsReview):
                // Never a success: something personal is still in the copy (ADR 0094). Publishing requires a Human review here.
                execution.Reject("data.redact_needs_review", $"The copy made by step '{last.Title}' may still hold personal details and needs a person's review.", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.AiPrompt, AiPromptStep.NeedsReview):
                // Never a success: an incomplete answer nobody checked must not flow on (ADR 0089).
                execution.Reject("data.prompt_needs_review", $"The answer of step '{last.Title}' is incomplete or doubtful and needs a person's review (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.AiClassify, ClassifyDocumentStep.Failed):
                execution.Reject("data.classify_invalid", $"The document can't be used in step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.AiClassify, ClassifyDocumentStep.Unsure):
                // Never a success: a document nobody could sort must not flow on unnoticed (ADR 0028). Connect 'Unsure' to an Approval or another path.
                execution.Reject("data.classify_unsure", $"Step '{last.Title}' could not tell which category the document belongs to.", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.AssemblePack, "failed"):
                execution.Reject(AssemblePackStep.RejectedCode, $"Step '{last.Title}' can't make its document pack (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.ProtectPdf, ProtectPdfStep.Failed):
                execution.Reject("data.protect_invalid", $"The data can't make the password of step '{last.Title}' (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            case (NodeCatalog.CombinePdfs, "failed"):
                execution.Reject("combine.not_enough_documents", $"Step '{last.Title}' found fewer than two PDFs to combine (see its issues).", now);
                Event(execution, ExecutionEventTypes.Rejected, now, last.Id, new { code = execution.FailureCode });
                break;
            default:
                execution.Succeed(now);
                Event(execution, ExecutionEventTypes.Succeeded, now);
                break;
        }

        Completed(execution, now);
        await SaveAsync(execution, ct);
    }

    private Task<Document?> FindDocumentAsync(Guid executionId, string nodeId, int iteration, CancellationToken ct) =>
        db.Documents.SingleOrDefaultAsync(d => d.ExecutionId == executionId && d.NodeId == nodeId && d.Iteration == iteration, ct);

    private static object DocumentResult(Document d, IReadOnlyList<string> warnings, object? renderWarnings = null) =>
        new { documentId = d.Id, d.FileName, d.SizeBytes, d.Sha256, warnings, renderWarnings };

    /// <summary>
    /// Code, sanitized message and retryability of a step failure. Messages never contain payload values. Internal (not private) so tests can reach the run's
    /// time-limit branch, which no engine test can trigger (the 5-minute limit has no seam).
    /// </summary>
    internal static (string Code, string Message, bool Retryable) Describe(Exception ex, string nodeType, CancellationToken timeoutToken, JsonElement config = default)
    {
        if (ex is StepException step)
        {
            return (step.Code, step.Message, step.Retryable);
        }

        if (NodeCatalog.ChangesOutsideWorld(nodeType, config))
        {
            // A step that changes the outside world is never retried automatically: a cancellation that is not the Worker stopping (the run's time limit) or any
            // other surprise may have come after the statement reached the database or the message reached the SMS provider.
            var (unknown, surpriseCode, during) = nodeType switch
            {
                NodeCatalog.SendSms => (SmsSendMessages.OutcomeUnknown, "sms.unreachable", "the message was being sent"),
                NodeCatalog.UploadSftp => (Sftp.SftpMessages.OutcomeUnknown, "sftp.outcome_unknown", "the file was being uploaded"),
                NodeCatalog.UploadFtps => (Ftps.FtpsMessages.OutcomeUnknown, "ftps.outcome_unknown", "the file was being uploaded"),
                NodeCatalog.PrintDocument => (Printing.PrintMessages.OutcomeUnknown, "print.outcome_unknown", "the document was being sent to the printer"),
                NodeCatalog.WriteMetadata => (MetadataMessages.OutcomeUnknown, "metadata.outcome_unknown", "the metadata file was being written"),
                NodeCatalog.FolderOutput => (FolderOutputMessages.OutcomeUnknown, "folder.outcome_unknown", "the file was being saved"),
                NodeCatalog.AppendExcel => (ExcelMessages.OutcomeUnknown, "excel.outcome_unknown", "the workbook was being updated"),
                NodeCatalog.DeliverApi => (ApiDeliveryMessages.OutcomeUnknown, "api.outcome_unknown", "the delivery was being sent"),
                NodeCatalog.CallSoap => (SoapMessages.OutcomeUnknown, "soap.outcome_unknown", "the service was being called"),
                NodeCatalog.RequestSignature => (Signatures.SignatureMessages.OutcomeUnknown, "signature.outcome_unknown", "the envelope was being sent"),
                _ => (DatabaseQueryMessages.OutcomeUnknown, "db.query_failed", "the statement was running"),
            };
            return ex is OperationCanceledException && timeoutToken.IsCancellationRequested
                ? ("execution.timeout", $"The run exceeded its time limit of {RunTimeout.TotalMinutes:0} minutes while {during}. {unknown}", false)
                : (surpriseCode, unknown, false);
        }

        if (ex is OperationCanceledException && timeoutToken.IsCancellationRequested)
        {
            return ("execution.timeout", $"The run exceeded its time limit of {RunTimeout.TotalMinutes:0} minutes.", true);
        }

        var message = $"{ex.GetType().Name}: {ex.Message}";
        return ("step.technical_error", message.Length > ExecutionStep.MaxErrorLength ? message[..ExecutionStep.MaxErrorLength] : message, true);
    }

    private void Event(Execution execution, string type, DateTimeOffset now, string? nodeId = null, object? data = null) =>
        _lastEvent = db.ExecutionEvents.Add(ExecutionEvent.Record(execution.Id, type, now, nodeId, data is null ? null : JsonSerializer.Serialize(data, Json))).Entity;

    private void Completed(Execution execution, DateTimeOffset now)
    {
        LogRunFinished(logger, execution.Id, execution.Status, execution.FailureCode);
        db.AuditEntries.Add(AuditEntry.Record(
            ExecutionService.Actions.Completed, ExecutionService.EntityType, execution.Id.ToString(), ActorId, ActorName, now,
            JsonSerializer.Serialize(new { status = execution.Status.ToString(), failureCode = execution.FailureCode, attempt = execution.Attempt }),
            execution.CorrelationId));
    }

    /// <summary>False when another run took over this execution (its lock had expired); this run then stops.</summary>
    private async Task<bool> SaveAsync(Execution execution, CancellationToken ct)
    {
        // A run that ends or starts waiting for a person: its webhook messages are part of this same save, so none is lost and none is sent for a lost lock (ADR 0083).
        if (_lastEvent is { } ev)
        {
            _lastEvent = null;
            await Webhooks.WebhookOutbox.AddAsync(db, execution, ev, ct);
        }

        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            LogLostLock(logger, execution.Id);
            return false;
        }
    }

    private void ScheduleRetry(Guid executionId, TimeSpan delay)
    {
        try
        {
            jobs.Schedule(executionId, delay);
        }
#pragma warning disable CA1031 // the dispatcher re-queues the execution once the retry is overdue
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogScheduleFailed(logger, executionId, ex);
        }
    }

    private async Task DeleteStagingAsync(string key)
    {
        try
        {
            await store.DeleteAsync(key, CancellationToken.None);
        }
#pragma warning disable CA1031 // a leftover staging copy is harmless; the archived copy is the record
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogStagingCleanupFailed(logger, key, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Execution {ExecutionId} running (attempt {Attempt})")]
    private static partial void LogRunStarted(ILogger logger, Guid executionId, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The Deduplicate keys of execution {ExecutionId} could not be released; the hourly clean-up removes them")]
    private static partial void LogDedupReleaseFailed(ILogger logger, Guid executionId, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Execution {ExecutionId} finished: {Status} {FailureCode}")]
    private static partial void LogRunFinished(ILogger logger, Guid executionId, ExecutionStatus status, string? failureCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Step {NodeId} of execution {ExecutionId} failed (attempt {Attempt}): {Code}")]
    private static partial void LogStepFailed(ILogger logger, string nodeId, Guid executionId, int attempt, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Execution {ExecutionId} was taken over by another run; this run stops")]
    private static partial void LogLostLock(ILogger logger, Guid executionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Scheduling the retry of execution {ExecutionId} failed; the dispatcher will queue it")]
    private static partial void LogScheduleFailed(ILogger logger, Guid executionId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Deleting staging copy {StorageKey} failed")]
    private static partial void LogStagingCleanupFailed(ILogger logger, string storageKey, Exception exception);
}

/// <summary>
/// Finds executions whose job went missing and queues them again (the "sweeper" of the transactional outbox).
/// Candidates: Queued or Running, not locked by a live run, and last dispatched more than <see cref="Grace"/> ago
/// (scheduled retries count as dispatched at their due time). A duplicate job is harmless: the lock lets one run.
/// </summary>
public sealed class ExecutionDispatcher(IVersoDbContext db, IExecutionJobs jobs, TimeProvider clock)
{
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(2);
    public const int BatchSize = 100;

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var cutoff = now - Grace;
        var stalled = await db.Executions
            .Where(e => (e.Status == ExecutionStatus.Queued || e.Status == ExecutionStatus.Running)
                        && e.DispatchedAt < cutoff
                        && (e.LockedUntil == null || e.LockedUntil < now))
            .OrderBy(e => e.DispatchedAt)
            .Take(BatchSize)
            .ToListAsync(ct);
        if (stalled.Count == 0)
        {
            return 0;
        }

        foreach (var execution in stalled)
        {
            execution.MarkDispatched(now);
            db.ExecutionEvents.Add(ExecutionEvent.Record(execution.Id, ExecutionEventTypes.Redispatched, now));
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return 0; // a run claimed one of them meanwhile; the next sweep looks again
        }

        foreach (var execution in stalled)
        {
            jobs.Enqueue(execution.Id);
        }

        return stalled.Count;
    }
}
