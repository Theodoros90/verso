# ADR 0047: Test runs from the workflow designer (the draft runs in the Worker, with outside-world steps simulated)

- Status: accepted and implemented (2026-12-15); awaiting acceptance.
- Requested by the product owner on 2026-12-15: "build the test run, see the design from the source" (the Test run button and bottom panel of the v14 prototype). The same day the owner chose a **Worker dry run** over the other two options offered: a dry run that also simulates the steps that only read, or a browser-only preview.
- New package: none. New endpoint: `POST /api/v1/workflows/{id}/test-runs`. Changed endpoints: `GET /api/v1/executions` gains `includeTests`; `ExecutionSummary` and `Execution` gain `isTest`; `GET /api/v1/documents/{id}/content` also serves a test run's document. Migration `TestRuns`.
- Deviation from a CLAUDE.md architecture rule, approved by the owner's choice: "Executions run against published versions only". A test run runs a definition that need not be published. It is marked as a test, it keeps a frozen copy of what it ran, and it can't change anything outside Verso.

## Context

The prototype's workflow designer has a **Test run** button and a bottom panel with three tabs: *Test run* (the test input on the left, the step timeline on the right, the outcome, and the cards on the canvas marked Running, Succeeded or Failed), *Validation* and *Run history*. The prototype simulates the run in the browser. Plan §1 keeps the "test run with step timeline" but explicitly not "client-side simulation as the source of truth": a browser copy of the engine would drift from the real one (validation rules, mapping, branching, loops, templates).

Until now, the only way to see a workflow run was to publish it and submit data, which runs every real integration: emails go out, SMS are sent, rows are written, files are uploaded and documents are archived.

## Decision

### 1. A test run is an execution marked as a test

`Execution` gains `IsTest` (false for every existing run) and `TestDefinition` (the definition's JSON, null for real runs). `Execution.SubmitTest` creates one with version number 0 and `WorkflowVersionId` set to the draft (or, without a draft, the latest published version) it came from. The engine runs `TestDefinition` when it is set, and the run's pinned published version otherwise. Everything else is the ordinary machinery: the same states, steps, events, SignalR notifications, retries, documents and run page.

### 2. `POST /api/v1/workflows/{id}/test-runs`

Body `{ definition?, data }`. WorkflowAuthoring role (the people who can edit the draft), the submissions rate limit, at most 1,700,000 bytes.

- `definition`: the designer sends what is on screen, including unsaved edits. Without it the saved draft is used, else the latest published version.
- The definition must pass **the same validation as publishing** (`GraphValidator`). With an error the answer is 409 `workflow.invalid` with the issues, and nothing runs. So a test never runs anything that couldn't be published, including SQL that `SqlGuard` refuses.
- `data`: an object, with the same limits as a submission.
- Templates are pinned as for a submission: published template versions only.
- Every test is a new run: the idempotency key is generated (`test:` + 32 hex) and never replayed. The workflow need not be active.
- Audited as `ExecutionSubmitted` with `test: true` and the version id.

### 3. What a test run simulates

In a test run, `TestRunStep.Simulates` makes the engine skip these steps whatever their settings: every step that **sends, writes outside the run, archives, or waits for a person or an event**:

| Step | Simulated output |
|---|---|
| Send email, Send SMS | `sent` |
| Write to database | `written` |
| Call stored procedure, effect "changes data" | `done` |
| Print queue | `queued` |
| Upload to SFTP | `success` |
| Write metadata file | `written` |
| Deliver via API | `delivered` |
| Request e-signature | `signed` (with a connection) / `submitted` |
| Archive | none (the path ends) |
| Approval, Human review | `approved` (Human review: no change to the values) |
| Wait for event | `received` (no event data) |
| Deduplicate | `unique` (no key is claimed, so a test never blocks a real run) |

The step takes its main output, the first in the catalog. Its result is `{ simulated: true, test: true, note }`, where `note` is a fixed sentence such as "Test run: the email was not sent." It holds no setting and no value. A simulated step changes nothing, so the engine's never-repeat rules for steps that change the outside world (ADR 0020) don't apply to it: on resume it is replayed, and a shutdown mid-step interrupts it like an ordinary step.

Everything else **runs for real**: parsing, validation, mapping, transforming, merging, branching, loops, parallel branches, the documents (PDF, DOCX, HTML email, combined PDFs, packs: rendered and stored, never archived), and the steps that **only read**: Query database, Call stored procedure with effect "reads" (in its always rolled-back transaction), Fetch from API, Lookup / enrich, Extract fields, Classify document and Draft text. The owner chose this so a test shows what the real data sources return. The read steps keep all their own protections (ADR 0019, 0021, 0027, 0032, 0039).

### 4. Where test runs show up

- Left out of `GET /api/v1/executions` unless `includeTests=true`. So they are out of the Runs page and the Overview dashboard, which read that list.
- Left out of the Assistant's context (ADR 0045): its counts and its failed runs.
- Shown in the designer's *Run history* tab (`includeTests=true`, type "Test", version "Draft") and on the run page, marked "Test run: nothing was sent, written or archived".
- A test run's document is never archived, yet it is what the author wants to check. So `GET /api/v1/documents/{id}/content` serves a document whose run is a test like an archived one: the SHA-256 is checked and the download audited as `DocumentDownloaded`. It still isn't listed in the Archive.

### 5. The designer

The toolbar gets **Test run** next to Save draft. It is disabled on a published version (start a draft), without a trigger, while there are errors (the reason is in the tooltip) and while the draft is being checked.

Below the canvas, a collapsible panel (prototype: 300 px, 41 px collapsed) has three tabs:

- **Test run**: on the left, the test input as editable JSON. By default it is the API trigger's sample payload, else the template's sample data, else `{}`; "Use …" puts the default back. On the right, the live step timeline (`useExecutionLive`: the REST API is the source of truth, SignalR and a 3-second poll only make it read again). Each step shows its icon, title, loop item, message (left by which output, the simulated note, or the error) and duration. Then the outcome: Test passed (steps run and simulated, the documents with Download, a link to the run), rejected or failed with the message.
- **Validation**: the server's issues with *Show step*.
- **Run history**: the last 15 runs and test runs of the workflow.

The summary at the right of the tabs reads "Running test" or "Last test passed in 700 ms". Node cards show the step's run state (Running, Succeeded, Failed, Waiting) in place of "Configured" while the test is shown. Their border follows it as in the prototype: cyan while running, green once succeeded, red with a ring when failed. The connections the run took are coloured as in the prototype: green once the next step has run, cyan and moving into the step running now (or about to start), red into a step that failed; the other outputs stay grey (both outputs of Parallel branches count as taken). There is no key on the canvas (the owner asked for it to be removed). Each state has the prototype's icon (dashed circle for Incomplete, which replaces the label Needs attention, check, a turning loader for Running, circle-check, circle-x; a warning triangle for Check and an hourglass for Waiting) on the cards; Configured is grey, as in the prototype, so it is not mistaken for Succeeded. A test usually ends in under a second, before the designer has read it once, so the designer plays the recorded run back: the steps that ran, in the order they started, each shown Running for about two thirds of a second and then as it ended, the panel's timeline and the connections following; nothing is shown that the run did not record. The existing Issues list in the left column stays.

## Consequences

- An author sees the real engine's behaviour on a draft, with real documents, without sending, writing or archiving anything, and without publishing.
- Test runs share the execution tables. They are runs in every technical sense: the dispatcher, retries, events and the Worker's capacity apply to them.
- A test whose steps read from real systems reads them for real. A Fetch from API or Query database step against a partner's system makes the same calls a real run would. This is the owner's choice; the option that also simulated reads was declined.

## Limitations and open questions

1. Simulated steps don't check that their own settings and the data fit together. For example, a Send email step whose `to` template finds no address still takes `sent` in a test, where a real run would take `failed`. Rendering those templates in test mode could come later.
2. Approval and Human review always take "approved"; Wait for event always "received"; Deduplicate always "unique". A test of the other path needs a branch the author can force: not built.
3. Test runs and their documents are kept like other runs. There is no separate retention, and staging copies of their documents are never cleaned up (as for runs that failed before Archive).
4. A File upload or Email inbox trigger runs with JSON test data, so a test can't stand in for an uploaded file or an email attachment (Extract fields and Classify document have no document to read in a test).
5. No E2E browser test of the panel yet; covered by component tests and API tests with the engine.
