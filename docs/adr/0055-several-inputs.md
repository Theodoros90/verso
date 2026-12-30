# ADR 0055: Several input steps in one workflow

- Status: accepted and implemented (2026-12-20); awaiting acceptance.
- Requested by the product owner on 2026-12-20 ("can we have multible inputs in one flow?", then "proceed"). Built without further questions; the design calls below are mine and open to correction.
- Points 1 and 7 ("one of each kind") are superseded by [ADR 0095](0095-several-inputs-of-one-kind.md) (2026-12-30): a workflow may have several inputs of the same kind.
- Changes the rule "exactly one trigger" of plan §5.4 (M6). New package: none. Migration: none. Endpoint changes: optional `start` on the submit and test-run bodies; `start` on `WorkflowSummary.manualRun` and `WorkflowSummary.form`.

## Context

Until now a workflow had exactly one input step (`graph.multiple_triggers`). A team that receives the same kind of document by email and from a folder had to keep two copies of the same workflow and change both on every edit.

## Decision

1. **Several inputs, one of each kind.** A workflow has one or more input steps, at most one of each type (a second Email inbox is the error `graph.duplicate_trigger`). One of each kind keeps every per-workflow state of the inputs as it is (`FolderScans`, `MailboxWatches`, `DatabaseWatches`, `SftpWatches`, `ScheduleWatches`, keyed by workflow) and keeps the workflow card's Run…, Fill in form… and Upload file… actions unambiguous. Two inboxes (or two folders) remain two workflows.
2. **Every step reachable from some input.** `node.unreachable` now means "not reachable from any input". Paths from different inputs may meet at any step (a step may have several incoming connections, as before); usually each input is followed by its own Map fields or Transform data step that gives the shared steps the same data shape. The loop check (`loop.shared_step`) looks at what any input reaches.
3. **A run starts at one input, and only that input's row is created.** A run gets step rows for every node except the inputs it did not start from, so the run page shows the one input that started it. The Worker finds the start as the run's one input step row (runs submitted before this change have one input, so they are unchanged). No new column.
4. **Who says which input.** `ExecutionService.SubmitAsync` resolves the start step:
   - each Worker source and the upload endpoint names its own input type (Folder input, Email inbox, Database query, SFTP folder, Scheduled trigger, File upload);
   - the submit API takes an optional `start` (the node id of an input step of the latest published version; otherwise 400 `execution.start_unknown`);
   - without either: the only input, else the API submission step when there is one, else 400 `execution.start_required` naming the input steps.
   The Run… and Fill in form… dialogs send the `start` the workflow list gives them (`manualRun.start`, `form.start`). The idempotency replay is unchanged: the same key with the same data returns the first run, whichever input it started from.
5. **Steps that read the run's file.** Extract fields and Classify document read the file the run's start staged; the design-time check (`config.invalid` on `source`) now asks that every input reaching the step can give that file (a File upload for the uploaded file, an Email inbox for an attachment). At run time a run whose start gave no file takes `failed`, as before. Human review offers the run's document when the run started from a File upload or Email inbox.
6. **Test runs.** `POST /api/v1/workflows/{id}/test-runs` takes an optional `start` with the same rules (without it: the only input, else the API submission step, else 400 `execution.start_required`). The designer's Test run panel shows a "Start from" choice when the definition has several inputs.
7. **Designer.** The palette greys out only an input type the workflow already has ("This workflow already starts with an Email inbox; each kind of input once.").

## Consequences

- A workflow published before this change is unchanged; nothing is migrated.
- An external system that submits without `start` to a workflow that later gains a second input keeps working when the workflow has an API submission step; otherwise it gets `execution.start_required` and must send `start`.
- Not built here, built by [ADR 0095](0095-several-inputs-of-one-kind.md): two inputs of the same type in one workflow (it would need the input states keyed by step, and a choice of step on the card actions).
