# Delete never-run workflows Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** An administrator can permanently delete a deactivated workflow that has never run, and nothing else.

**Architecture:** The API login stays denied `DELETE` on the `workflows` schema (least-privilege.sql line 78). Deletion goes through one stored procedure, `workflows.DeleteNeverRunWorkflow`, created by a migration. `verso_api` gets `EXECUTE` on it and nothing more. The procedure checks eligibility and deletes in one transaction, so the database enforces the rule even if the application has a bug. The procedure works through SQL Server ownership chaining, which skips the DENY on the tables it touches. The API wraps the call and an audit entry in one transaction. Only the deactivated list of the workflow page gets a Delete action, for administrators.

**Tech Stack:** .NET 10, EF Core 10 (raw SQL in a migration), SQL Server 2022, React 19 + TypeScript, xUnit, Vitest.

**Spec:** the request "plan permanent delete for workflows that never ran" (2026-12-21). It changes the "no permanent delete" consequence of [docs/adr/0008-deactivate-workflows.md](../../adr/0008-deactivate-workflows.md), which that ADR itself allows as "a deliberate decision". New ADR: `docs/adr/0057-delete-never-run-workflows.md` (Task 4).

## Global Constraints

- Published versions stay immutable; the only way a workflow row disappears is the procedure. No `DELETE` grant on any `workflows` table, no change to the other DENY lines.
- Executions, documents, archive records and audit entries are never deleted. A workflow with any execution row, **including a designer test run (`IsTest`)**, is not deletable.
- Migrations are applied with `dotnet ef database update`, never at startup. The migration adds a procedure only, no column or table change, nothing destructive.
- Only the Administration policy may delete (`Policies.Administration`). Workflow authors can deactivate but not delete.
- Audit entry `WorkflowDeleted` in the same transaction as the delete; it holds the key, name, version counts and the published versions' content hashes, never a definition or run data.
- No new package. CLAUDE.md rules: update OpenAPI snapshot, generated types, docs/api.md, plan and ADR in the same change.

## Eligibility rule (decided here, enforced in the procedure)

A workflow can be deleted only when **all** are true:

1. It exists.
2. It is deactivated (`IsActive = 0`). This also closes the race with new submissions and with Worker input watchers.
3. `executions.Executions` has no row with its `WorkflowId`.
4. These ingestion tables have no row with its `WorkflowId`: `FolderFiles`, `Uploads`, `MailAttachments`, `DedupKeys`, `EventWaits`, `SignatureRequests`. These hold records of real input, so they count as "it did something".
5. Its input watcher rows (`FolderWatches`, `MailboxWatches`, `SftpWatches`, `DatabaseWatches`, `ScheduleWatches`) are bookkeeping, not history. The procedure deletes them together with the workflow.

Result codes returned by the procedure: `0` deleted, `1` not found, `2` still active, `3` has runs, `4` has input records.

## Review Focus

- A run is submitted between the check and the delete. The procedure takes `UPDLOCK, HOLDLOCK` on the Executions range for the workflow (the `UX_Executions_IdempotencyKey` index leads with `WorkflowId`). The workflow is deactivated, so submits also fail with 409.
- A workflow with only test runs. It must be refused (code 3), because test runs are executions.
- A workflow with a published version and a draft, and one whose input watcher rows exist. Both are deleted completely, with no orphan rows in `WorkflowVersions` or the watch tables.
- Someone calls the delete endpoint on an active workflow (409 `workflow.delete_active`). Someone with the WorkflowAuthoring role but not Admin gets 403.
- The key is free again after deletion. Creating a workflow with the same key works. Old executions can't exist, so no history is mixed up. The ADR must say that the "key stays reserved" rule now ends at deletion.

---

### Task 1: The procedure, its grant and the migration

**Files:**
- Create: `src/Verso.Infrastructure/Persistence/Migrations/<timestamp>_DeleteNeverRunWorkflows.cs` (generated with the command below, then the `Up` / `Down` filled in; the model snapshot is unchanged).
- Modify: `tools/db/least-privilege.sql` (add the grant, update the header comment's "Nothing is ever deleted" line)
- Test: `tests/Verso.Api.Tests/LeastPrivilegeTests.cs`

**Interfaces:**
- Produces: SQL procedure `workflows.DeleteNeverRunWorkflow @WorkflowId uniqueidentifier, @Result int OUTPUT`. The result codes are listed above. It runs `SET XACT_ABORT ON` and its own transaction.

- [ ] **Step 1: Write the failing tests** in `LeastPrivilegeTests` (same style as the existing tests there, running as `verso_api`):
  - `Api_cannot_delete_workflow_rows_directly`: a raw `DELETE FROM workflows.Workflows` as `verso_api` fails with a permission error (guards against someone removing the DENY).
  - `Api_can_delete_a_deactivated_never_run_workflow_through_the_procedure`: the workflow, its versions and its watcher rows are gone and `@Result = 0`.
  - `Procedure_refuses_active_workflow` (`2`), `..._with_an_execution` (`3`, using a test-run execution), `..._with_an_upload_record` (`4`). Each leaves every row in place.
  - `Worker_cannot_execute_the_procedure`: `EXECUTE` as `verso_worker` fails.
- [ ] **Step 2: Run them and see them fail**
  Run: `dotnet test tests/Verso.Api.Tests --filter LeastPrivilege -m:1`
  Expected: FAIL, procedure does not exist.
- [ ] **Step 3: Generate the migration** (`dotnet tool run dotnet-ef migrations add DeleteNeverRunWorkflows --project src/Verso.Infrastructure --startup-project src/Verso.Api --output-dir Persistence/Migrations`). It will be empty. Put the `CREATE OR ALTER PROCEDURE` text in `migrationBuilder.Sql` in `Up` and `DROP PROCEDURE` in `Down`.
  The procedure follows the eligibility rule above, in this order: read `IsActive` with `UPDLOCK, HOLDLOCK`, check executions, check the six ingestion tables, delete the five watcher tables, then `WorkflowVersions`, then `Workflows`. Rows are matched by `WorkflowId` only.
- [ ] **Step 4: Add the grant** to `tools/db/least-privilege.sql`: `GRANT EXECUTE ON OBJECT::workflows.DeleteNeverRunWorkflow TO verso_api;` with a comment (ADR 0057). Do not touch the DENY lines.
- [ ] **Step 5: Run the tests and see them pass**
  Run: `dotnet test tests/Verso.Api.Tests --filter LeastPrivilege -m:1`
  Expected: PASS. If the direct-delete test passes but the procedure test fails with a permission error, ownership chaining is broken: check that the procedure and the tables have the same owner (`dbo`).
- [ ] **Step 6: Commit** "Workflows: delete procedure for never-run workflows (ADR 0057)".

### Task 2: Service, endpoint and contract

**Files:**
- Modify: `src/Verso.Application/Workflows/WorkflowService.cs` (new `DeleteAsync`; add `Actions.Deleted = "WorkflowDeleted"` next to `Deactivated` at line 62)
- Modify: `src/Verso.Application/Abstractions.cs` or the existing persistence abstraction only if the service cannot reach the database to call the procedure (look at how `SetActiveAsync` gets its `db`; prefer `db.Database.ExecuteSqlInterpolatedAsync` inside `db.Database.BeginTransactionAsync`)
- Modify: `src/Verso.Api/Workflows/WorkflowEndpoints.cs` (new route next to `deactivate`, line 167)
- Modify: `docs/openapi/v1.json` (regenerated), `src/verso-web/src/lib/api/generated.ts` (regenerated)
- Test: `tests/Verso.Api.Tests/WorkflowApiTests.cs`

**Interfaces:**
- Produces: `Task<ServiceResult> WorkflowService.DeleteAsync(Guid id, CancellationToken ct)` (use the same result type `SetActiveAsync` returns). The endpoint is `DELETE /api/v1/workflows/{id:guid}`, named `DeleteWorkflow`, `RequireAuthorization(Policies.Administration)`, answering 204. Errors: 404 `workflow.not_found`, 409 `workflow.delete_active`, 409 `workflow.delete_has_runs`, 409 `workflow.delete_has_records`. The messages are plain English and say what to do ("Deactivate it first", "It has run, so it can only be deactivated").

- [ ] **Step 1: Write the failing tests** in `WorkflowApiTests`: `Delete_removes_a_deactivated_unrun_workflow_and_audits_it` (204, then GET answers 404, the audit trail has `WorkflowDeleted` with the key, and a new workflow can reuse the key); `Delete_refuses_active_workflow` (409 `workflow.delete_active`); `Delete_refuses_workflow_that_has_run` and `Delete_refuses_workflow_with_only_a_test_run` (409 `workflow.delete_has_runs`, the workflow and its versions still there); `Delete_is_forbidden_for_a_workflow_author` (403); `Delete_unknown_id_is_404`.
- [ ] **Step 2: Run and see them fail**
  Run: `dotnet test tests/Verso.Api.Tests --filter WorkflowApiTests -m:1`
  Expected: FAIL, route not found (404/405).
- [ ] **Step 3: Implement `DeleteAsync`.** Load the workflow (for the audit data: key, name, version counts, published content hashes), open a transaction, call the procedure with an output parameter, map codes 1–4 to the errors above, otherwise add the audit entry and `SaveChanges`, then commit. Do not call `db.Remove`. A second delete of the same id is a 404.
- [ ] **Step 4: Add the endpoint** (the same `.Produces` / `.ProducesProblem` style as `deactivate`).
- [ ] **Step 5: Update the contract.** `$env:VERSO_UPDATE_OPENAPI = "1"; dotnet test --filter OpenApiDocument`, review the `docs/openapi/v1.json` diff (only the new route and responses), then `cd src/verso-web; npm run gen:api`.
- [ ] **Step 6: Run the tests and see them pass**
  Run: `dotnet test tests/Verso.Api.Tests -m:1` then `dotnet test tests/Verso.UnitTests`
  Expected: PASS.
- [ ] **Step 7: Commit** "Workflows: DELETE endpoint for never-run workflows (ADR 0057)".

### Task 3: Delete on the workflow list

**Files:**
- Create: `src/verso-web/src/features/workflows/DeleteWorkflowDialog.tsx` (copy the structure of `DeactivateWorkflowDialog.tsx`)
- Modify: `src/verso-web/src/lib/api/workflows.ts` (new `delete(id)` next to `activate`), `src/verso-web/src/features/workflows/WorkflowListPage.tsx` (menu item and dialog)
- Test: `src/verso-web/src/features/workflows/WorkflowListPage.test.tsx`

**Interfaces:**
- Consumes: `DELETE /api/v1/workflows/{id}` from Task 2.
- Produces: `workflowsApi.delete(id: string): Promise<void>`; `DeleteWorkflowDialog({ workflow: WorkflowSummaryDto, open, onOpenChange, onDone })`.

- [ ] **Step 1: Write the failing tests.** A "Delete…" menu item appears only on a deactivated workflow and only for an administrator (not on active cards, not for authors, not for operators). The dialog warns that the drafts and published versions are removed for good and that this can't be undone, and the Delete button stays disabled until the workflow's key is typed. A 409 answer shows the server's message in the dialog and keeps the workflow in the list. Success closes the dialog, shows "“name” was deleted." and reloads the list.
- [ ] **Step 2: Run them and see them fail**
  Run (PowerShell, as Git Bash breaks vitest): `cd src/verso-web; npm test -- WorkflowListPage`
  Expected: FAIL.
- [ ] **Step 3: Implement.** Use the same `useAuth`-style role check the page already uses for `canEdit`, but for the Admin role. The menu item goes after "Activate" in the `!workflow.isActive` branch of `WorkflowMenu`.
- [ ] **Step 4: Run typecheck, tests and build**
  Run: `cd src/verso-web; npm run typecheck; npm test; npm run build`
  Expected: PASS.
- [ ] **Step 5: Commit** "Workflow list: Delete for deactivated, never-run workflows (ADR 0057)".

### Task 4: ADR, docs and the full check

**Files:**
- Create: `docs/adr/0057-delete-never-run-workflows.md` (context, decision, the eligibility rule, the procedure and why a procedure rather than a DELETE grant, consequences: the key becomes reusable after deletion, drafts are lost for good, nothing about a workflow with runs changes)
- Modify: `docs/adr/0008-deactivate-workflows.md` (point to 0057 in Consequences), `docs/api.md` (the endpoint and its errors), `docs/runbook.md` (re-run `least-privilege.sql` after upgrading, so `verso_api` gets the grant), `docs/plan/2026-11-09-verso-mvp-plan.md` §4 if it says workflows are never deleted, `CLAUDE.md` (a Post-MVP entry in the existing style, implemented, awaiting acceptance)

- [ ] **Step 1: Write the documents above.**
- [ ] **Step 2: Run everything CI runs**
  Run: `powershell -ExecutionPolicy Bypass -File tools/ci.ps1`
  Expected: build, frontend, all test projects (including browser E2E) and the vulnerable-packages check pass. Report the real result, and any failure.
- [ ] **Step 3: Commit** "Docs: ADR 0057, API and runbook for deleting never-run workflows".

## Self-review

- Spec coverage: "permanent delete" (Tasks 1–2), "workflows that never ran" (eligibility rule, enforced in SQL and tested through the API), UI (Task 3), project rules for ADR, OpenAPI and docs (Tasks 2 and 4).
- Names match across tasks: `DeleteNeverRunWorkflow`, `WorkflowDeleted`, `workflow.delete_active` / `delete_has_runs` / `delete_has_records`, `DeleteWorkflow`.
- Open choices I made without asking, easy to flip: test runs count as runs (so a workflow tried only in the designer's Test run can't be deleted); only administrators can delete; the user must deactivate first; the user types the key to confirm.
