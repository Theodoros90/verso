# ADR 0035: Assemble document pack makes a real ZIP or combined PDF

- Status: accepted (implemented 2026-12-06, awaiting acceptance).
- Requested by the product owner on 2026-12-06 ("make the other simulated steps real too"; build order: Manual trigger, then this). No external integration, no new package (ZIP: the BCL's `System.IO.Compression`; combined PDF: the ADR 0005 combiner, PDFsharp 6.2.4), no migration, no endpoint change.
- Design: docs/superpowers/specs/2026-12-06-assemble-pack-design.md.

## Context

Since 2026-11-14 the step lists example file names and makes nothing. Combine PDFs (ADR 0005) already joins the run's PDFs, but a workflow can't bundle a Word document, an HTML email or the file the customer uploaded with them.

## Decision

1. **Mode.** A new setting `mode` ("Assemble"): `simulated` (the default) or `real`. A step without it (every step saved before, all published versions) stays simulated and behaves as before. The example **Files** list is shown and required only while simulated. New steps from the palette start as `real`.
2. **Sources (real).** The documents this run generated earlier (same execution and, in a For each loop, same item; never this step's own), in the order they were made, the rule Combine PDFs uses. With **Include the run's received file** (`received`, off by default), the file the run started with follows them: the File upload's file (ADR 0023), or every accepted Email inbox attachment in order (ADR 0024). Each part is read back and checked against its recorded SHA-256: missing bytes are retryable `pack.source_missing`, a mismatch retryable `storage.integrity`.
3. **Formats.** `zip`: every part as is, one flat entry under its file name (any path in a name is dropped; a repeated name, ignoring case, becomes `name (2).ext`). `pdf`: the PDF parts only, one bookmark each, through the existing combiner; other parts are skipped and counted. A part the combiner can't read fails the step without retry (`pack.invalid_pdf`).
4. **Limits are data problems.** Nothing to pack (`pack.no_documents`), more than 20 parts (`pack.too_many_documents`) or more than 50 MB together (`pack.too_large`) take the `failed` output, which, unconnected, ends the run **Rejected `pack.invalid`**.
5. **Output.** A new document of the execution with no template, `application/zip` (new content type, extension `.zip`, also for its archive key) or `application/pdf`, named by **Output file name**, which now takes fields (sanitised like every document name; its extension must still match the format). It becomes the path's current document: Archive stores it, Send email attaches it, Print queue refuses a ZIP as it refuses any non-PDF, the Archive page offers Preview only for PDFs. Idempotent per (execution, step, item); a resumed run takes the pack it already made. A simulated step makes no document and, on resume, leaves the earlier document in place.
6. **Result.** `{ mode: "real", documentId, fileName, sizeBytes, sha256, format, documents, received, skipped, pages }` (pages for a PDF pack). Never file content.

## Consequences

- No packs across the items of a For each loop, no folders inside the ZIP, no encryption, no order setting (Combine PDFs keeps its reverse order).
- A ZIP can hold any received file type the upload or mailbox accepted; it is stored and downloaded, never opened by Verso.
- The pack and its sources are all documents of the execution; only what Archive stores is archived.
- "Earlier in this run" is the execution and loop item, not the path: like Combine PDFs, a pack also takes documents made on the other path of Parallel branches, a branch abandoned before a resume, and earlier packs or combined PDFs together with their sources.
- Received files are read before the count and size checks; their size is bounded by the upload (25 MB) and mailbox (50 MB) limits.

## Addendum 1 (2026-12-14): with the steps made real since

Built in PR #15 on 2026-12-06 and not merged then; brought onto the current work on 2026-12-14 after the owner asked to "fix Assemble document pack". No change to the decision. Notes on the steps that became real in between:

- **Request e-signature** (ADR 0042) sends only a PDF or a Word document: after a ZIP pack the run fails signature.document_unsupported (not retried). Use the Combined PDF format before it. A signed PDF the follow-up stores is a document of the run, so a pack after the signature takes it too.
- **Upload to SFTP** (ADR 0040) and **Deliver via API** (ADR 0041, body document) send a ZIP pack as it is, with pplication/zip.
- **Wait for branches** (ADR 0038) keeps one path's document; a pack made on a path is that path's document.
