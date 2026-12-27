# ADR 0059: Folder output step (the document saved as a file in a folder)

- Status: accepted and implemented (2026-12-21); implementation accepted by the owner 2026-12-27. Owner request the same day ("need a step under Output to have Folder output when generate a PDF i can have the option to flow to the folder"), approved with the design below ("do").
- New package: none. Migration: none. Endpoint change: none (the step is a catalog entry; the designer form is built from its schema). OpenAPI snapshot unchanged.

## Context

Until now a generated PDF could leave Verso by email, an SFTP upload, a print queue spool folder, an API call or the archive. Nothing simply put the document in a folder. Write metadata file (ADR 0046) already writes small files into administrator-configured local locations (`FileOutput:Locations`), with a temporary name and a rename, a sub-folder that must exist and stay inside the location, and no links below it.

## Decision

1. **Step.** `folder-output` ("Folder output", Output group), one input, outputs `saved` and `failed`.
2. **Where.** The author types a location **key** (as Print queue and Write metadata file do); the administrator maps keys to folders in the Worker's `FileOutput:Locations`. Authors never type a path. The same locations are shared with Write metadata file.
3. **Settings.** `location` (required), `folder` (optional existing sub-folder, never created, no `..`, no link or junction below the location), `fileName` (template with `{{data.path}}` pieces, letters, digits, spaces, `.`, `-`, `_`; empty = the document's own name), `ifExists` fail / overwrite.
4. **What is saved.** The run's current document (PDF, DOCX, HTML email, a combined or protected PDF), read back from storage with its SHA-256 checked first. A run with no document fails `folder.no_document` (not retried).
5. **Writing.** Through the ADR 0046 local writer unchanged: temporary dot-file named from (execution, step, iteration), size check, rename. The step is in `NodeCatalog.ChangesOutsideWorld`: trouble before the rename is retried when it is folder trouble; from the rename on any failure is `folder.outcome_unknown` and the file is never saved again automatically; a step found Running fails the run the same way; a saved step is not replayed on resume.
6. **Failed output.** Only for a file name the data can't make (`folder.value_missing`, `folder.value_invalid`, `folder.file_name_invalid`) or an existing file when not overwriting (`file.exists`). Unconnected, the run ends Rejected `data.folder_invalid`. Configuration faults (`file.location_unknown`, `file.folder_not_found`, `file.permission_denied`, `file.path_not_allowed`) fail the run.
7. **Audit and results.** Audit `FolderFileSaved` (location key, sub-folder, file name, size, SHA-256, replaced; never content or a path). The step result holds the same plus the duration. The publish audit records `folderOutputs` (node, location, sub-folder, file-name template, `ifExists`).
8. **Test runs** simulate the step (ADR 0047) and take `saved`.
9. **Designer.** Palette entry under Output with a folder icon; the form comes from the schema.

## Consequences

- The Worker's service account needs Modify on each location; no credentials are stored. A network share works only as far as that account can reach it.
- Folder output is for one file per execution of the step; a For each calls it once per item with its own temporary name.
- Not built: creating folders, per-step credentials, writing the same file to several folders (use several steps), SFTP (use Upload to SFTP).
- The design-time checks cover the key's shape, the sub-folder and the file name template; whether the location exists on the server is only known by the Worker at run time.
