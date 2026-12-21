# ADR 0057: Delete a workflow that never ran

- Status: accepted and implemented (2026-12-21), awaiting acceptance. Owner question the same day ("why i can not delete workflows?"), then "plan permanent delete for workflows that never ran" and "proceed with the best approach". Built with the defaults below.
- New package: none. Migration: `DeleteNeverRunWorkflows` (adds one stored procedure, no table or column change). New endpoint: `DELETE /api/v1/workflows/{id}`. OpenAPI snapshot updated (the generated frontend types do not change: the route adds no schema).
- Changes a consequence of [ADR 0008](0008-deactivate-workflows.md), which said there was no permanent delete and that one for never-run workflows "could be added later as a deliberate decision".

## Context

Since ADR 0008, a workflow can only be deactivated. Demo workflows, mistakes and abandoned drafts stay in the deactivated list for good, and their keys stay reserved. Deleting a workflow is unsafe when anything refers to it: executions, documents, archive records and audit entries point at a workflow and its versions, and published versions are immutable. A workflow that never ran has no such history: nothing but its own versions, its audit entries and, for some inputs, the Worker's watcher bookkeeping refers to it.

The database protects the history: `tools/db/least-privilege.sql` denies DELETE on the `workflows` schema to both application logins. That denial should stay, so that no bug in the API can delete a workflow with runs.

## Decision

1. **Who and when.** An administrator (Administration policy) can delete a workflow that is **deactivated** and has **never run**. Workflow authors can still only deactivate.
2. **What "never ran" means.** No row in `executions.Executions` for the workflow, **test runs included** (a test run is an execution, and executions are never deleted). And no input record in `ingestion.FolderFiles`, `Uploads`, `MailAttachments`, `DedupKeys`, `EventWaits` or `SignatureRequests`: a file, upload or email received for the workflow counts as activity even when it never became a run.
3. **How.** One stored procedure, `workflows.DeleteNeverRunWorkflow @WorkflowId, @Result OUTPUT`, created by the migration. It checks and deletes in one transaction, holding update and range locks (`UPDLOCK, HOLDLOCK`) on the workflow row and on the rows it checks. A run that commits first makes the delete refuse. Because the workflow must be deactivated, ordinary submissions already answer 409 `workflow.inactive`. One known gap remains: a designer **test run** is allowed on a deactivated workflow, and one started in the same few milliseconds as the delete can still be saved after the procedure committed, leaving a test run that points at a workflow that no longer exists (hidden from the run history unless test runs are asked for, and it would show under the key if that key is reused). There is no cross-schema foreign key to stop it; the window is accepted. The procedure deletes the input watcher rows (`FolderWatches`, `MailboxWatches`, `SftpWatches`, `DatabaseWatches`, `ScheduleWatches`: the Worker's polling bookkeeping, not history), then the versions, then the workflow. Result: 0 deleted, 1 not found, 2 still active, 3 has runs, 4 has input records.
4. **Permissions.** `verso_api` gets `EXECUTE` on that one procedure. Every DENY stays, including `DENY DELETE ON SCHEMA::workflows`. SQL Server ownership chaining lets the procedure delete because the procedure and the tables have the same owner. A direct `DELETE` by the API login is still refused, and the Worker cannot run the procedure. `LeastPrivilegeTests` checks all of this. A DELETE grant was rejected because it would let any API bug delete history; the procedure puts the rule in the database.
5. **API.** `DELETE /api/v1/workflows/{id}` answers 204. Errors: 404 `workflow.not_found`, 409 `workflow.delete_active`, `workflow.delete_has_runs`, `workflow.delete_has_records`. The API calls the procedure and writes the audit entry `WorkflowDeleted` (`entityType=Workflow`) in the same transaction. The entry holds the key, name, published version numbers with their content hashes, and the number of drafts, never a definition.
6. **UI.** In the deactivated list, an administrator's "⋯" menu has *Delete…*. The dialog says that the versions are removed for good, that only a workflow that never ran (not even a test run) can be deleted, and that the key becomes free. Delete stays disabled until the workflow's key is typed. A refusal shows the API's message, and the workflow stays.

## Consequences

- The key of a deleted workflow can be used again. ADR 0008's "the key stays reserved" now holds only until a deletion. No execution ever used the old workflow, so a new workflow with the same key mixes no history.
- A deleted draft is gone. Only the audit entry remains, with the content hashes of the published versions.
- The audit entries of the deleted workflow (created, drafts saved, published, deactivated, deleted) stay, with its id as their entity id.
- A workflow with any run, including only a designer test run, can still only be deactivated.
- Every schema and the procedure must keep one owner (dbo, the default when the deploy identity runs the migrations), or ownership chaining breaks and the procedure is refused. After upgrading, run `tools/db/least-privilege.sql` again so that `verso_api` gets the new grant. Until then, deleting answers 500.
- Templates have their own delete rule, [ADR 0058](0058-delete-unused-templates.md), built the same way.
- Typed folder paths (`ingestion.TypedFolderPaths`) are keyed by path, not by workflow, and stay.
