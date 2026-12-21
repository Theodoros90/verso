# ADR 0058: Delete a template nothing used

- Status: accepted and implemented (2026-12-21), awaiting acceptance. Owner request the same day, after ADR 0057: "should be able to delete the templates as well". Built on the pattern of ADR 0057 with the defaults below.
- New package: none. Migration: `DeleteUnusedTemplates` (adds one stored procedure, no table or column change). New endpoint: `DELETE /api/v1/templates/{id}`. OpenAPI snapshot updated (the generated frontend types do not change).

## Context

Templates could only be created, edited and published, so test and abandoned templates piled up. Deleting one is unsafe when anything depends on it: a workflow's generate-document step names a template by id, a run pins a template version, and every document remembers the version it came from. Published versions are immutable. `tools/db/least-privilege.sql` denies DELETE on `templates.Templates` and `templates.TemplateVersions` to both application logins, and that denial should stay.

## Decision

1. **Who.** An administrator (Administration policy) can delete a template. Template authors can create and edit but not delete, as with workflows in ADR 0057. There is no deactivate step for templates, so a template can be deleted straight from the list.
2. **When.** Only when nothing used or names it:
   - **No workflow version names it.** The id appears in no definition in `workflows.WorkflowVersions`, **drafts included** and whether the workflow is active or not. A workflow that still names a template must be edited first.
   - **No run or document used it.** No document belongs to any of its versions, no run pinned one of its versions (`ResolvedTemplateVersions`), and no test run's copy of a definition names it (`TestDefinition`).
3. **How.** One stored procedure, `templates.DeleteUnusedTemplate @TemplateId, @Result OUTPUT`, created by the migration. It checks and deletes in one transaction: the template's PDF previews (short-lived rows with a foreign key to its versions), its versions, then the template. Result: 0 deleted, 1 not found, 2 a workflow names it, 3 a run or document used it.
4. **Permissions.** `verso_api` gets `EXECUTE` on that one procedure; every DENY stays. Ownership chaining lets the procedure delete. The Worker can't run it. `LeastPrivilegeTests` checks it, as for ADR 0057.
5. **API.** `DELETE /api/v1/templates/{id}` answers 204. Errors: 404 `template.not_found`, 409 `template.delete_in_workflow`, 409 `template.delete_has_runs`. The API calls the procedure and writes the audit entry `TemplateDeleted` (`entityType=Template`) in the same transaction, holding the key, name, published version numbers with their content hashes and the number of drafts, never a layout. The call and the transaction are shared with ADR 0057's.
6. **UI.** On the template list, an administrator's cards have a "⋯" menu with *Delete…*. The dialog is the same "type the key to confirm" dialog as for workflows, now one shared component. A refusal shows the API's message and the template stays.

## Consequences

- The key of a deleted template can be used again.
- The check for workflows reads the definition **text** for the template's id, so it finds a template named anywhere in a definition, and it can find a false match only if the id's text appears elsewhere, which refuses a delete that could have been allowed, never the reverse.
- A workflow saved in the same moment as the delete can name the template just before it goes. The workflow validator then reports the template as missing when it is published or run. The window is milliseconds and needs two people; the same kind of race exists for other changes.
- A deleted draft is gone. Only the audit entry remains.
- Deleting a template that was exported and imported elsewhere does not touch the other system.
- After upgrading, run `tools/db/least-privilege.sql` again so `verso_api` gets the new grant; until then, deleting a template answers 500. All schemas and the procedure must keep one owner (dbo).
