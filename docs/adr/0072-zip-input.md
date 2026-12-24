# ADR 0072: ZIP files as input (unpacked by the input, never written to disk)

- Status: accepted (2026-12-24), implemented the same day, awaiting acceptance. Built with the defaults below on the owner's "proceed"; the deviations made while building are listed under "Implementation notes".
- Requested by the product owner on 2026-12-24. The owner asked whether the app supports ZIP: extract and process compressed files. Claude answered that it doesn't: Verso only makes ZIPs (Assemble document pack, ADR 0035), and no input accepts one. The owner then asked for this ADR. The defaults below were Claude's proposal; the owner answered "proceed" the same day, so they stand, and the open questions stay open.

## Context

Partners and internal systems often send a batch as one ZIP: a day's statement files, a set of scanned invoices, or a CSV with its control file. What Verso does today:

- **Folder input, SFTP folder input and FTPS folder input** read `.json`, `.xml`, `.csv`, `.xlsx`, `.txt` and `.dat`. Any other extension, `.zip` included, is refused (`file.unsupported_type`) and moved to the failed folder. Each file starts one run: data files arrive as the run's data (`{ content }` for text, a parsed object for JSON). These inputs never carry PDFs or images.
- **File upload** accepts PDF, XML, CSV, JSON, TXT, DAT, PNG, JPG, TIFF and XLSX, checked by extension and leading bytes (`UploadRules`) in the API. One upload starts one run, and the file is staged in `ingestion.Uploads` until the Worker copies it into the document store. Extract fields and Classify document read it as "the uploaded file".
- **Email inbox** checks each attachment against the step's accepted types (the same list), stages the accepted ones in `ingestion.MailAttachments` and lists the rest under `rejectedAttachments`. One email starts one run. Extract fields, Classify document, Human review and Assemble document pack (`received`) read "attachment number n".
- **Form submission** file fields (ADR 0070) and **public forms** (ADR 0071, no files) are left out here.
- `System.IO.Compression` (in .NET, no package) already reads ZIP containers: `ExcelWorkbook` opens `.xlsx` packages with it, with entry-count and size caps. `PackZip` writes ZIPs with it.

A ZIP is a common attack carrier:

- **"zip bombs":** tiny files that expand to gigabytes, or that claim false sizes;
- **entry names** with `../`, absolute paths or drive letters ("zip slip");
- **ZIPs inside ZIPs**, and **encrypted entries** that can't be checked.

The design has to make each of these harmless rather than rely on the sender.

## Decision

### 1. Where it is unpacked: in the input, before any run starts

A ZIP is a **container, not a document**. The input that receives it opens it, checks every entry as if that entry had arrived on its own, and then carries on with the entries exactly as it does today with single files. No workflow step unpacks anything, and no step reads a ZIP. Everything after the input (Parse, Extract fields with OCR, Classify, Human review, Assemble pack, For each) works unchanged.

- One shared reader, `Verso.Application.Ingestion.ZipPackage.Unpack(bytes, limits)`, returns the accepted entries (name, bytes, SHA-256) or one problem. It is BCL only (`System.IO.Compression.ZipArchive`), with **no new package**.
- **Entries are read into memory, never extracted to disk.** Verso never creates a file or folder from an entry name, so `../` names can't reach any path. They are refused anyway (section 3).
- **Only `.zip`.** Not `.7z` or `.rar` (they need a package), and not `.gz` / `.tar.gz` (see Open questions).

### 2. What each input does with a ZIP

Each input gets a new setting, **ZIP files** (`zip`):

- `refuse`: the default, and the behaviour of every step saved before. A ZIP is refused as today.
- `unpack`: a ZIP is unpacked as described below.

The same rule applies everywhere: an entry is accepted only if the input would accept it as a file on its own (same extensions, same leading-byte checks, same per-file size limit).

**Folder input, SFTP folder input, FTPS folder input: one run per entry.**

- Each accepted entry starts its own run, with the same data that file would give if dropped alone (`{ content }`, a JSON object, `contentEncoding` for `.txt` / `.dat`, …).
- **Run key:** the ZIP's run key, then `/` and the entry's number in the ZIP. A restart or a second poll finds the same runs, so an entry never runs twice.
- The run data adds a reserved `zip: { name, entry, number, of }`: the ZIP's file name, the entry's name without folders, its position and the count of accepted entries. The key `zip` is reserved, as `schedule` is for the Scheduled trigger.
- **Moving the ZIP:**
  - When every run has been started, the ZIP is moved to the processed folder as one file.
  - When the ZIP is refused (section 4), it is moved to the failed folder, with `FileRejected` / `SftpFileRejected` / `FtpsFileRejected` and a `zip.*` code.
  - A ZIP is never partly processed. It is checked whole before the first run starts.
- **Duplicates:** Folder input's `duplicates` setting (ADR 0001 addendum 5) applies to the ZIP as one file. With `skip`, the same ZIP content never runs twice.
- **Size:** the ZIP's own size counts against the input's file limit (Folder input `FolderInput:MaxFileBytes`, SFTP / FTPS 10 MB), and so does each entry's unpacked size.

**File upload: one run per entry.**

- New accepted type `ZIP` (`.zip`, `application/zip`, leading bytes `PK\x03\x04`; an empty ZIP's `PK\x05\x06` is refused as `upload.empty`).
- The API unpacks and checks the ZIP before staging anything. With the step's `zip: unpack`, every accepted entry becomes its own staged upload row (`Kind` `Upload`, a new `ZipNumber` column) and starts its own run. "The uploaded file" in Extract fields / Classify document is then that entry: no step change.
- The ZIP itself is not stored.
- **Response:** `POST /api/v1/workflows/{key}/uploads` answers a ZIP with **`201 { executions: [ … ] }`** (one id per entry; `200` with the same list when the same ZIP was uploaded before). A single file keeps today's answer. This is an API change: OpenAPI snapshot, generated types and the upload dialog ("Started 12 runs") change with it.
- The same ZIP to the same workflow returns the first runs, through the existing unique `(WorkflowId, Sha256)` on the ZIP's hash, kept on a new `ZipSha256` column.
- "Accepted file types" must list `ZIP` **and** the types allowed inside. `ZIP` alone is a design-time error, `upload.zip_needs_types`.

**Email inbox: the entries become the email's attachments.**

- One email still starts one run. An accepted ZIP attachment is replaced, in place, by its accepted entries. Attachment numbering follows that order: the email's first attachment, then a ZIP's entries, then the next attachment.
- Entries the step doesn't accept go to `rejectedAttachments` with the ZIP's name and the entry's name (`invoices.zip / notes.docx`), as a rejected attachment does today.
- The existing limit on attachments (`Mailbox:MaxAttachmentsPerEmail`, 10) counts entries. Entries past it are listed as `mail.too_many_attachments`, as extra attachments are today. Extract fields can name attachments 1..20.
- Accepted types must list `ZIP` and the types inside, as for File upload.

### 3. Entry rules

- **Folders inside the ZIP are flattened.** The name used is the last part of the entry's path. Two entries with the same final name are numbered (`a.pdf`, `a (2).pdf`), as Assemble document pack already does.
- **Ignored silently** (not counted, not rejected): directory entries, empty files that are directory markers, `__MACOSX/…`, `.DS_Store`, `Thumbs.db`, `desktop.ini`.
- **Refusing the whole ZIP** (`zip.entry_name`): an entry name with `..` as a segment, a leading `/` or `\`, a drive letter (`C:`), a NUL or other control character, or longer than 260 characters. These names are made to attack and have no honest use.
- **Nested ZIPs are not opened:** a `.zip` entry is treated as an unsupported type. `.xlsx` entries are read as workbooks, as today.
- **Encrypted ZIPs are refused** (`zip.encrypted`, general-purpose flag bit 0 on any entry). Verso never asks for or stores a ZIP password.
- **Compression:** stored and Deflate only. Anything else (Deflate64, BZip2, LZMA, …) is refused as `zip.unsupported_method`.
- **Bad entries.** By default, one entry of a type the input refuses, or one failing its type check, refuses the whole ZIP (`zip.entry_refused`, with the entry's number, not its content). A second setting, **Entries Verso can't take** (`zipBadEntries`), switches this:
  - `refuse-zip`: the default;
  - `skip`: those entries are left out and counted (`skippedEntries` on the input's audit event). A ZIP with nothing left is still refused (`zip.no_entries`).

  Email inbox always behaves as `skip`, because a refused attachment already doesn't stop an email's run.

### 4. Limits against zip bombs

Verso never trusts the sizes a ZIP declares. Every entry is read through a counting stream that stops at the limit.

| Limit | Value | Code when exceeded |
|---|---|---|
| ZIP file size | the input's own file limit | as today (`file.too_large`, `upload.too_large`) |
| Entries counted (after the ignored ones) | 100 (email: within its attachment limit) | `zip.too_many_entries` |
| One entry, unpacked | the input's own per-file limit | `zip.entry_too_large` |
| All entries together, unpacked | 100 MB, and at most 20 × the ZIP's size | `zip.too_large` |
| Central directory | read only through `ZipArchive`; a broken or truncated ZIP is refused | `zip.unreadable` |

The total of runs started from one ZIP is also within the input's existing per-poll limits. SFTP / FTPS start at most 25 files' runs per poll today, and a ZIP counts as one file, so a ZIP of 100 entries starts its 100 runs at once. That is deliberate (a ZIP is one delivery), and it is bounded by the 100-entry limit.

### 5. Privacy, audit and logs

- Entry contents are never logged or audited. Entry names are not logged either, as for SFTP file names today.
- New audit event `ZipUnpacked`: input type, workflow, the ZIP's SHA-256 and size, entries accepted / skipped, total unpacked bytes, runs started. A refused ZIP keeps the input's existing rejection event with the `zip.*` code.
- Publish audit: `zipInputs` lists the inputs set to `unpack`, with their bad-entry setting.

### 6. What doesn't change

- No step changes.
- No new package.
- Making ZIPs (Assemble document pack) is unchanged.
- **Migration:** one migration `ZipInput`, adding `ZipNumber` and `ZipSha256` to `ingestion.Uploads` and the equivalent on `ingestion.MailAttachments` for numbering.
- **Endpoint:** only the File upload answer for a ZIP changes (section 2).

## Consequences

- A partner can send one ZIP per batch, and every file inside goes through the same workflow as if it had been sent alone. A folder of ZIPs of scanned invoices, with File upload or Email inbox, feeds Extract fields with OCR file by file.
- A ZIP is all or nothing by default: one unexpected file stops the batch, and the ZIP goes to the failed folder for a person to look at. Authors who prefer to go on choose `skip`.
- The API now decompresses uploaded ZIPs. This is bounded by section 4 and the upload rate limit, and it is the same work it already does for `.xlsx` uploads.
- **One run per entry, not one run for the whole ZIP.** A workflow that needs all files of a delivery together (for example, a CSV and its control file) can't do that through a folder input. See Open questions.

## Alternatives considered

- **An "Unzip" workflow step.** The run would start with the ZIP and a step would turn it into a list of files for a For each. That means a new file-list concept in run data, and per-item reading for Extract fields / Classify / Human review, which today read one fixed file or attachment number. Unpacking in the input reuses everything that exists. A step can come later if one run per delivery is needed.
- **One run per ZIP for every input.** This matches Email inbox, but data files (CSV, JSON) would have to become a list that Parse doesn't read, and Extract fields could only read a fixed entry number.
- **Extracting to a temporary folder.** It is needed by no reader, it opens the "zip slip" risk, and it leaves files to clean up. Rejected.
- **7z / RAR / tar.gz support.** RAR and 7z need a package (SharpCompress, MIT) and the owner's approval. `.gz` is in .NET, but a `.tar` reader is only in .NET 7+ `System.Formats.Tar`. Both are left for later.

## Open questions for the owner

1. **Default for bad entries.** Is refusing the whole ZIP the right default, or should `skip` be the default?
2. **One run per ZIP.** Is it ever needed for folder inputs, for example a data file plus its control file? If so, a later Unzip step (Alternatives) or a `zip: one-run` mode is the next step.
3. **Limits.** Are 100 entries and 100 MB unpacked per ZIP enough?
4. **Other formats.** Are `.gz` / `.tar.gz` (no package), or `.7z` / `.rar` (SharpCompress, needs approval), sent by any partner?
5. **Password-protected ZIPs.** Some banks receive ZIPs protected with a password agreed with the partner. Supporting them means storing that password encrypted on the input step or connection, and AES-encrypted ZIPs need a package. Not proposed here.

## Verification (planned at the proposal; what was run is under "Implementation notes")

- **`ZipPackageTests`:**
  - stored and Deflate entries
  - folders flattened, duplicate names numbered, ignored junk files
  - each `zip.*` refusal: `..` names, absolute names, drive letters, control characters, an encrypted flag, an unsupported method, a nested ZIP, too many entries, an entry over the limit
  - a bomb: a 10 KB entry claiming 1 KB that expands to 200 MB, stopped at the limit without reading further
  - a truncated central directory
  - a ZIP of only junk files
- **Input tests:**
  - Folder, SFTP and FTPS inputs: one run per entry, run keys stable across a restart, the ZIP moved once, all or nothing and `skip`, `duplicates: skip` on a repeated ZIP
  - File upload: the `201 { executions }` answer, the same ZIP again returning the same runs, `upload.zip_needs_types`
  - Email inbox: entries in place of the attachment, rejected entries listed
- **An end-to-end run:** a ZIP of two synthetic invoice PDFs uploaded, with Extract fields run on each.
- Synthetic ZIPs only. They are made with .NET, PowerShell `Compress-Archive` and 7-Zip, to cover other writers.

## Implementation notes (2026-12-24)

Built as decided above, with these deviations. Each one was made while building, without asking, because the proposal didn't work as written or a simpler shape did the same job:

- **Ratio limit 100:1, not 20:1.** Ordinary PDFs and CSVs compress well past 20:1, so a 20:1 cap would refuse honest batches. The absolute 100 MB cap still applies. Both are `ZipLimits` defaults (`DefaultMaxRatio`, `DefaultMaxTotalBytes`).
- **Deflate64 is read; `zip.unsupported_method` doesn't exist.** .NET reads stored, Deflate and Deflate64 entries. Any other method (BZip2, LZMA, …) makes .NET throw while reading, and Verso answers `zip.unreadable` ("damaged, or compressed in a way Verso can't read"). A ZIP is still refused whole.
- **File upload and Email inbox have no `zip` setting.** Listing `ZIP` in "Accepted file types" is the switch. File upload gets `zipBadEntries` (`refuse-zip` default / `skip`); Email inbox always skips, as decided. Folder, SFTP and FTPS folder inputs have `zip` (`refuse` / `unpack`) and `zipBadEntries` as proposed (`x-showWhen` on `zip = unpack`).
- **`ZIP` alone in the accepted types** is refused through the existing accepted-types check of the File upload step (`config.invalid` on `accept`: "ZIP needs the types allowed inside it too, such as ZIP, PDF."), not a new code `upload.zip_needs_types`. A Form submission file field can't take a ZIP at all (`fields[i].accept`).
- **File upload answers a ZIP with `201 ZipUploadDto { executions, created }` every time.** `created` is `false` when the same ZIP had already been uploaded to the workflow; the executions are then the first upload's. The proposal's "200 with the same list" was dropped so that one status always carries one shape. A single file keeps `202` / `200` with `SubmissionDto`.
- **Upload rows:** each entry is staged as an `ingestion.Uploads` row of the new kind `ZipEntry`, with `ZipSha256` and `ZipNumber` and a filtered unique index `UX_Uploads_ZipEntries` on `(WorkflowId, ZipSha256, ZipNumber)`. Each entry also gets its own `FileUploaded` audit (with `zipSha256`, `zipNumber`). Run key `upload:` + the row id, as for a single file.
- **Migration `ZipInput` touches `ingestion.Uploads` only.** Email inbox entries are numbered by the attachments' existing `Position`, so `ingestion.MailAttachments` needs no column. No data is changed; Down drops the two columns and the index.
- **Run keys.** SFTP / FTPS: the input's prefix + 32 hex of SHA-256 of `"{ZIP run key}/{number}"` (`ZipInput.EntryKey`), not the literal `key/number`, so keys keep the existing length and shape. Folder input: `folder:` + hex of `zip:{ZIP SHA-256}:{number}` (+ the `run-again` suffix). Before submitting, Folder input checks whether entry 1's key already belongs to another picked-up file; a renamed copy of the same ZIP is then a `file.duplicate`, as the same file is today.
- **Data size** is checked for every entry before the first run starts (`file.data_refused`), so a ZIP is still all or nothing.
- **SFTP / FTPS per-poll limit:** a ZIP counts as one file against the 25 files per poll, as proposed.
- **Upload dialog:** after a ZIP it says how many runs started (or that the ZIP was already uploaded) and links to the first 10 runs, then "See all runs".

### Verification (run)

All on synthetic ZIPs made with .NET's `ZipArchive` in the tests (with hand-set encryption flags and compression methods). Nothing was tried with ZIPs from PowerShell `Compress-Archive`, 7-Zip, macOS Finder or a partner, nor against a live SFTP / FTPS server or mailbox.

- `ZipPackageTests` (unit): reading and flattening, numbered duplicate names, ignored junk, each attack name (`..`, leading `/` and `\`, `:`, control characters, over 260 characters), encrypted, unreadable (truncated, unknown method), empty, only junk, too many entries, a bomb stopped by the entry limit, by the ratio and by the absolute cap, `ZipInput.Prepare` (the `zip` field replacing a JSON file's own, refuse / skip, data size), `EntryKey`, settings default, the `ZIP` upload type.
- `FileUploadNodeTests` (ZIP alone refused), `FormSubmissionStepTests` (no ZIP in a form's file field).
- `SftpFolderInputTests`, `FtpsTests`, `FolderInputTests`: one run per entry, the ZIP moved once (a failed move retried at the next poll without new runs), refused by default and on a bad entry, `skip`, the same ZIP again a duplicate.
- `UploadApiTests`, `UploadServiceTests`: `201` with one run per entry, the same ZIP again returning the same runs with `created: false`, a refused entry starting nothing unless the step skips such files.
- `FileUploadStepTests`: each entry's run takes its own file in the engine (staging copy written, row `Taken`).
- `EmailInboxTests`: a ZIP attachment replaced in place by its entries, a refused entry listed as `pack.zip / notes.exe`, a bomb attachment listed with its `zip.*` code, the `ZipUnpacked` audit without entry names.
- `UploadFileDialog.test.tsx`: the `201` answer, new and already uploaded, with more than ten runs.
- OpenAPI snapshot regenerated (only the `201` response and `ZipUploadDto` added) and `npm run gen:api`.
- Not run: Extract fields on an entry of an uploaded ZIP end to end (the entry reaches the step exactly as an uploaded file does, which the existing Extract fields tests cover).
