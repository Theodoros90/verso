# ADR 0095: Several inputs of the same kind in one workflow

- Status: implemented and accepted by the owner (2026-12-30).
- Requested by the product owner on 2026-12-30 ("for Input need to be able to add multiple, for example Folder Input"). Built without further questions; the design calls below are mine and open to correction.
- Supersedes points 1 and 7 of [ADR 0055](0055-several-inputs.md) (each kind of input once) and builds what its "Not built" left out. Everything else in ADR 0055 stands.
- New package: none. Migration: `InputStepWatches`. Contract change: `WorkflowSummary` (point 6).

## Context

ADR 0055 let a workflow start in several ways, but with each kind of input once, because the Worker kept its poll state per workflow. A workflow that reads two folders still had to be copied.

## Decision

1. **Any number of inputs of each kind**, for every kind, within the limit of 200 steps. `graph.duplicate_trigger` no longer exists. Each step has its own settings, schedule and status.
2. **Poll state per step.** `FolderWatches`, `SftpWatches`, `FtpsWatches`, `MailboxWatches`, `DatabaseWatches` and `ScheduleWatches` are keyed by (workflow, step). One failing folder doesn't stop the others.
3. **What counts as the same item.** A run key is unique per workflow, so two steps can come to the same key.

   | Input | Two steps of one workflow |
   |---|---|
   | Folder input | The same file content in two folders runs once **per step**. The same content twice for one step is still `file.duplicate` (unless the step says run again). |
   | Database query | The same key value in two queries runs once per step. |
   | Scheduled trigger | Two schedules due in the same minute both run. |
   | File upload | The same file runs once per upload step (`Uploads.StartNodeId`). |
   | SFTP, FTPS, Email inbox | One physical file or email starts **one** run, from whichever step finds it first; that step moves or marks it. |

   The key used until now stays the first choice. Only when a run that started at *another input step the workflow still has* already took it does the step add `:` and eight hex characters of its own id (Scheduled trigger: whenever there is another enabled schedule). So a workflow with one input of a kind keeps its keys, and replacing a step never runs its old files or rows again.
4. **Rules between two steps of one kind**, checked in the designer and when publishing:
   - `input.destination_read` (error): one step moves its files into a folder the other reads (Folder, SFTP and FTPS inputs);
   - `input.same_source` (warning): both read the same place with the same filter;
   - `form.several_customer_forms` (error): a personal link (ADR 0071) opens one form, so a workflow has at most one form for customers. Any number of staff forms is fine.

   Two approved locations are compared by their keys, a typed path with a typed path; a typed path and a location that point to the same folder are not recognised.
5. **Who says which step.** The Worker's inputs name their own step. For callers of the API:
   - submit and test run: `start` as in ADR 0055; without it the only input, else the **only** API submission step, else 400 `execution.start_required`. The first of two API submissions is never taken silently;
   - `upload-settings`, `uploads` and `form-files` take an optional `?start=`, needed only when the workflow has several such steps (400 `execution.start_required`; an unknown one is 409 `upload.not_available`);
   - `folder-input` takes an optional `?node=`.
6. **`WorkflowSummary` lists the ways to start by hand.** `acceptsUpload`, `manualRun` and `form` are replaced by the lists `uploads` `[{ title, start }]`, `manualRuns` `[{ ask, field, start, title }]` and `forms` `[{ name, fields, start }]`, empty when there are none. The Verso web app is the only consumer known; another reader of these three fields must change with it.
7. **Designer and workflow list.** The palette always offers every input, and an input step can be duplicated. A second one from the palette is numbered ("Folder input 2"), because people choose between them by title. The card's menu has one entry per step and names it when there are several of a kind ("Run: By customer…"). The Test run panel's Start from is unchanged.

## Migration

`InputStepWatches` adds the step to the five watch tables that lacked it (`FolderWatches` had it) and to `Uploads`, and fills it in: a watch gets the step of its type in the workflow's latest published version, an upload the step its run started at. Schedules and polls go on where they were.

Apply it before the new API and Worker start, with the old ones stopped: the old Worker can't write the new rows. No new grants. Rolling back keeps one poll state row per workflow, and stops if one file was uploaded to two steps of a workflow.

## Consequences

- Workflows published before this change behave as before.
- An external system that submits without `start` gets `execution.start_required` once a workflow gains a second API submission step.
- Two inputs that read one SFTP folder or mailbox with overlapping filters share its files; which step starts the run is not defined. The warning covers equal filters only.
