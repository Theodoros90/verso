# Assemble document pack: real ZIP or combined PDF (design)

Date: 2026-12-06. Part of the owner's request the same day to make the remaining simulated steps real (order: Manual trigger, then this).
No new package (ZIP: the built-in `System.IO.Compression`; combined PDF: the existing ADR 0005 combiner), no migration, no endpoint change.

## Intent

The step promises "puts an ordered list of documents into one ZIP package or combined PDF", but it lists example file names and makes
nothing. A workflow should be able to bundle what the run produced (and what it received) into one file that Archive stores, Send email
attaches, and the archive lists, for example an agreement, its terms and the customer's uploaded evidence in one ZIP.

## Decisions (Claude's calls, under the owner's "make them real" request)

- **Mode.** New setting `mode` ("Assemble"): `simulated` (the default, so every step saved before stays as it was) or `real`
  ("For real"). The example **Files** list is shown and required only while simulated.
- **What goes in (real).** The documents this run generated earlier (same execution and, in a For each loop, same item; never this
  step's own), in the order they were made, the same rule as Combine PDFs. With the new switch **Include the run's received file**
  (`received`, off by default), the file the run started with goes in after them: the File upload's file, or every accepted Email inbox
  attachment in order. Each part is read back and checked against its recorded SHA-256 (mismatch: retryable `storage.integrity`).
- **ZIP** (`format: zip`): every part as is, under its file name (a repeated name becomes `name (2).ext`). **Combined PDF**
  (`format: pdf`): only the PDF parts, joined with one bookmark each through the ADR 0005 combiner; other parts are skipped and counted.
- **Limits (data problems, port `failed`).** No part at all (for a PDF pack: no PDF part): `pack.no_documents`. More than 20 parts
  (`pack.too_many_documents`) or more than 50 MB together (`pack.too_large`). Unconnected, `failed` ends the run **Rejected
  `pack.invalid`**.
- **Output.** A new document of the execution (`application/zip` or `application/pdf`, no template), named by the step's **Output
  file name**, which now takes fields such as `{{invoice.number}}-pack.zip` (sanitised like other names; the extension must still match
  the format). It becomes the path's current document, so Archive stores it (archive key `.zip`), Send email attaches it, Print queue
  refuses a ZIP as for any non-PDF. Idempotent per (execution, step, item) like the other document steps.
- **Result.** `{ mode: "real", documentId, fileName, sizeBytes, sha256, format, documents, received, skipped }` (`pages` for a PDF
  pack). Never file content.

## Approaches

- **Run's documents plus optional received file (chosen).** Same source rule as Combine PDFs, so authors already know it; covers the
  "agreement + evidence" pack.
- Authors list exact file names: names come from patterns resolved at run time, so the author can't know them in advance.
- Authors pick source steps by id: needs a new designer widget for little gain while the engine follows one path.

## Limitations

- No packs across the items of a For each loop, no folders inside the ZIP, no ZIP encryption, no order setting.
- Archive preview stays PDF-only: a ZIP is downloaded.

## Tasks

1. `PackZip.Build(parts)` (Application/Executions, unique entry names) with unit tests; `Document.ZipContentType`, `DocumentNames.Zip`,
   `ExtensionFor`.
2. Catalog (`mode`, `received`, `files` shown and required only while simulated, `filename` takes fields) and validator; unit tests.
3. Engine `AssemblePackAsync` (real path, failed-port Rejected `pack.invalid`); API execution tests (ZIP of PDF + DOCX, PDF pack skips
   DOCX, received upload file, no documents Rejected, idempotent replay, simulated unchanged).
4. ADR 0035, docs/api.md, CLAUDE.md, catalog summary comment.
