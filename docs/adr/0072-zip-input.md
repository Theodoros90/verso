# ADR 0072: ZIP files as input (unpacked by the input, never written to disk)

- Status: accepted (2026-12-24), implemented the same day, awaiting acceptance. Built with the defaults below on the owner's "proceed"; the deviations made while building are listed under "Implementation notes". Addendum 1 (7z and RAR archives, SharpCompress) accepted and implemented 2026-12-24, awaiting acceptance.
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

## Addendum 1: 7z and RAR archives (accepted 2026-12-24, implemented the same day)

- Status: accepted (2026-12-24), implemented the same day, awaiting acceptance. The owner answered "proceed with the recommended defaults and build it": SharpCompress 0.50.12 approved, `Verso.Archives` referenced by the API and the Worker (section 4). Open questions 3 to 5 had no recommendation; how they were handled is under "Addendum 1: implementation notes".
- The owner asked the same day whether the app supports 7z and RAR files. Claude answered that it doesn't: only `.zip` is unpacked, and .NET has no 7z or RAR reader. The owner then asked for this addendum.

### Context

- A `.7z` or `.rar` file is refused today as any unknown type: `file.unsupported_type` on the folder inputs, `upload.type_not_allowed` on File upload, a rejected attachment on Email inbox.
- Reading them needs a library. The usual one for .NET is **SharpCompress** (MIT, by Adam Hathcock). It reads RAR (RAR4 and RAR5) and 7z (LZMA, LZMA2, PPMd, BZip2, BCJ, BCJ2, Deflate). Checked on 2026-12-24:
  - **Latest stable 0.50.12** (25 Nov 2026). 0.51.0 is in beta only.
  - **No dependencies** for net8.0 / net10.0.
  - Writes 7z (LZMA / LZMA2, not solid) but **never RAR**; RAR is read only.
  - **Twelve published advisories.** Eleven are fixed at or below 0.50.12. They include path traversal when extracting to a folder, infinite loops on truncated LZMA2 / BZip2 / Zip64 data, and oversized allocations from RAR5 window sizes and 7z headers.
  - **One is unfixed in 0.50.12: GHSA-7JCQ-G98G-83V5** (medium, 4.3). A 7z file's start header declares the size of its next header, and SharpCompress allocates that size before checking it against the file's length. It affects 0.50.4 onwards.
- Two properties of these formats matter here:
  - **Solid archives.** Many 7z and RAR files are "solid": their files are compressed together. Reading the n-th file means decompressing every file before it. Verso reads every file anyway (ADR 0072 section 1), so this only matters for the limits.
  - **Split archives.** A RAR can be split across several files (`.part1.rar`, `.part2.rar`, or `.rar` / `.r00`), which Verso receives one at a time.

### Decision (proposed)

#### 1. Same rules as ZIP, two more formats

Everything in ADR 0072 applies unchanged to `.7z` and `.rar`:

- unpacked by the input, in memory, never written to disk;
- each file inside checked as if it had arrived alone;
- one run per file on the folder inputs and File upload, files in place of the attachment on Email inbox;
- the same name rules, junk list, flattening, numbering of repeated names, nested archives not opened;
- the same `zipBadEntries`;
- the same limits (100 files, the input's per-file limit, 100 MB and 100:1 unpacked), counted while reading.

**What is checked on arrival:**

| Format | Extension | Leading bytes |
|---|---|---|
| 7z | `.7z` | `37 7A BC AF 27 1C` |
| RAR4 | `.rar` | `52 61 72 21 1A 07 00` |
| RAR5 | `.rar` | `52 61 72 21 1A 07 01 00` |

- Self-extracting archives (`.exe`) are not accepted.
- A nested `.7z` or `.rar` inside any archive is refused as an unsupported type, as a nested ZIP is.

**Opt-in:**

- **Folder, SFTP folder and FTPS folder inputs** get a new setting **Archive formats** (`archiveFormats`), shown when `zip` is `unpack`. It is a list of `ZIP`, `7Z` and `RAR`, and the default is `ZIP`. Every step saved before therefore keeps unpacking only ZIP, and an author adds the others on purpose.
- **File upload and Email inbox** get the accepted types `7Z` and `RAR`. As with `ZIP`, they are valid only together with the types allowed inside.
- **Form file fields** take none of them.

**Run data and codes:**

- The reserved `zip` field keeps its name for every format and adds `format` (`zip`, `7z` or `rar`). One shape means a Parse or Extract step never has to know which format the batch came in.
- The `zip.*` codes keep their names for every format.

#### 2. Extra refusals for 7z and RAR

- **Encrypted** (`zip.encrypted`): any encrypted file, or encrypted file names (RAR5 header encryption, a 7z header encoded with AES), refuses the whole archive. Verso never passes a password to SharpCompress, so it can't open such an archive by mistake.
  - Which property or exception reports encryption for each format will be confirmed while building, with a test for each.
  - Any exception SharpCompress throws for a protected archive becomes `zip.encrypted` or, if it can't be told apart, `zip.unreadable`.
- **Split RAR archives** (`zip.multi_volume`, new): a RAR marked as one volume of several, or a file that continues into a next volume, refuses the whole archive.
  - Verso never looks for or opens a companion file.
  - Partners must send one-volume archives.
- **Links:** symbolic and hard links inside a RAR are ignored like folder entries. Nothing is ever written to disk, so a link can't point anywhere.
- **Time limit** (`zip.timeout`, new): unpacking one archive must finish within **30 seconds**, checked between reads.
  - PPMd and solid archives can be slow to decompress.
  - Three of the fixed advisories were infinite loops.
  - The limit also applies to ZIP, which can't take that long within its size limits.

#### 3. Guarding against the unfixed advisory

Before any 7z file is handed to SharpCompress, Verso reads the 32-byte signature header itself. It refuses the file as `zip.unreadable` unless both of these hold:

- the next header's declared offset plus its size lie inside the file's actual length;
- the declared size is at most 1 MB.

That is exactly the check GHSA-7JCQ-G98G-83V5 says SharpCompress makes too late. With it, a 7z file can only make SharpCompress allocate memory in proportion to the file's real size, which the input's own size limit already bounds.

**Further protections:**

- The **package version is pinned** (0.50.12, or the first later stable release that fixes GHSA-7JCQ-G98G-83V5, once the owner approves it).
- `tools/ci.ps1`'s vulnerable-package check keeps reporting the advisory until it is fixed. It is recorded as a known, guarded exception in `docs/runbook.md`, not silenced.
- Verso uses **only SharpCompress's reading API** (`SevenZipArchive` / `RarArchive` from an in-memory stream). It never uses `WriteToDirectory` or any extraction-to-folder call, which is where every path-traversal advisory was.

#### 4. Where the package lives (an architecture decision)

The File upload checks and unpacks in the **API** (ADR 0072), and the folder and mailbox inputs run in the **Worker**. Today only Worker-only projects hold third-party format libraries.

**Proposed:** a new project **`Verso.Archives`** (→ Application + SharpCompress), referenced by **both** `Verso.Api` and `Verso.Worker`.

- An `IArchiveReader` in Application reads 7z and RAR. Its implementation sits in `Verso.Archives`.
- ZIP stays on `System.IO.Compression` in Application, as built.
- This is the first package the API runs on untrusted bytes. The guard in section 3, the limits and the time limit apply in both processes.

**Alternative:** the API stages a 7z / RAR upload whole, and the Worker unpacks it and starts the runs.

- The API then never runs SharpCompress.
- But the upload can no longer answer with the runs (`201 { executions }`). It would answer `202` with one "unpacking" record, and the dialog would have to wait for the runs.
- It would need a new upload state, a migration and Worker code. It is more work and a worse answer for the person uploading.
- Claude recommends the new project. The owner decides.

#### 5. What doesn't change

- **No migration:** upload rows of entries keep kind `ZipEntry` with `ZipSha256` / `ZipNumber`.
- **No endpoint change:** the `201 ZipUploadDto` covers all three formats.
- **No step changes.**
- Audit `ZipUnpacked` adds `format`, and the publish audit `zipInputs` adds `formats`.

### Consequences

- Partners who send 7z or RAR batches are handled the same way as ZIP, without asking them to change.
- **A third-party decompressor reads untrusted files in the API process.** That is a larger attack surface than ZIP through the BCL. It is mitigated by:
  - the 7z header guard;
  - the size, ratio, count and time limits;
  - reading only, never extracting to disk;
  - the pinned version.
- A future SharpCompress advisory means a package update, approved like any version change.
- **One unfixed advisory is accepted, with a guard**, until a fixed stable release exists.
- RAR files can only be **read**: Verso never makes one. Test archives have to be made with WinRAR or the `rar` command-line tool (see Open questions).

### Alternatives considered

- **7-Zip's own program (`7z.exe`) run by the Worker.** It would mean running an external program on untrusted input, with temporary files on disk ("zip slip" again) and its own updates to track. Rejected.
- **Only 7z, not RAR.** It is possible with the same package and lowers the risk a little. But RAR is the format the owner asked about.
- **Waiting for a fixed SharpCompress release.** This is possible if the owner prefers. The guard in section 3 is small and has to be tested either way.

### Open questions for the owner

1. **Approve SharpCompress 0.50.12** (MIT, no dependencies on .NET 10), knowing one unfixed medium advisory is guarded by Verso's own check? Or wait for a fixed release?
2. **`Verso.Archives` referenced by the API too** (recommended), or the Worker-only alternative with a slower upload answer?
3. **RAR test files:** may synthetic RAR fixtures be made once with WinRAR or `rar` (a licensed tool) on a developer's machine and committed under `tests/fixtures`? SharpCompress can't write RAR.
4. **Split archives:** is refusing them acceptable, or does any partner send split RARs?
5. **Licence review:** SharpCompress is MIT. Should the bank's licence review also look at its RAR decoder, which implements RAR's published decompression algorithm?

### Verification (planned at the proposal; what was run is under "Addendum 1: implementation notes")

- **Archive reader tests**, on synthetic 7z and RAR files:
  - each compression method SharpCompress lists, and solid and non-solid archives;
  - encrypted files and encrypted names refused;
  - a split RAR refused;
  - a 7z whose header declares a size beyond the file or over 1 MB refused before SharpCompress is called;
  - truncated files refused;
  - the bombs and attack names of the ZIP tests;
  - the time limit, with a slow fake reader.
- **Input tests:** the folder inputs with `archiveFormats`, File upload `7Z` / `RAR` with the `201` answer, and Email inbox, as for ZIP.
- The vulnerable-package check in CI, run and its output recorded.

### Addendum 1: implementation notes (2026-12-24)

Built as proposed, with these deviations and decisions:

- **`archiveFormats` is a choice of two values, not a list:** `zip` ("ZIP only", the default and every step saved before) or `zip-7z-rar` ("ZIP, 7z and RAR"). It is shown when `zip` is `unpack`. A list would have needed its own check; the schema's enum does it, and nobody has asked for 7z without RAR.
- **Open question 3 (RAR test files):** no RAR tool was used. `tests/fixtures/archives/RarBuilder.cs` writes small **stored** RAR 4 and RAR 5 archives byte by byte from RARLAB's published format, with flags for an encrypted file, encrypted headers, a volume and a file split across volumes. The 7z fixtures were made once with 7-Zip 22.01 (`tests/fixtures/archives/README.md`).
  - **Not verified:** compressed RAR files, solid RAR files, and any archive written by WinRAR. Reading them is SharpCompress's own code, the same calls as for a stored RAR.
- **Open question 4 (split archives):** refused, as proposed (`zip.multi_volume`). A RAR volume is refused even when its files are whole.
- **Open question 5 (licence review):** not done here. It is left to the bank's review, as for the Oracle driver.
- **The vulnerable-package check does not report GHSA-7JCQ-G98G-83V5.** `dotnet list package --vulnerable` (nuget.org's data, run 2026-12-24) lists no advisory for SharpCompress 0.50.12; the advisory was found on cve.now. The proposal said CI would keep reporting it, which is wrong. The guard (`SevenZipGuard`) is in place either way, and the advisory is recorded in `Directory.Packages.props` next to the pinned version and in `docs/runbook.md`.
- **Where the code is:**
  - `Verso.Application/Ingestion/Archives.cs` holds `ArchiveFormat`, `ArchiveFormats` (extensions, leading bytes, wording), `IArchiveReader`, `ArchivePackage` (ZIP through the BCL, the others through the reader) and `ArchiveRules`. `ArchiveRules` is the name, junk, numbering, counting and time rules, moved out of `ZipPackage` so ZIP and the new formats share them. ZIP messages are unchanged.
  - `Verso.Archives` (`SharpCompressArchiveReader`, `SevenZipGuard`) is referenced by `Verso.Api` and `Verso.Worker`, each registering it with `AddVersoArchives()`.
  - The services that unpack take the reader as an optional constructor argument. Without one, a 7z or RAR is `zip.unreadable`, never read.
- **How 7z and RAR are read:**
  - **7z, and a solid RAR,** are read in order through SharpCompress's sequential reader, so a solid block is decompressed once. A non-solid RAR is read entry by entry.
  - **Before any byte is decompressed,** a first pass over the headers checks names, split files, encryption and the file count.
  - **Junk** in a 7z or RAR is read and counted against the total before it is dropped.
  - **Links** in a RAR (`LinkTarget`, redirections) are passed over like folders.
- **Exceptions:** SharpCompress reports a protected archive with `CryptographicException` when the names are encrypted, and with `IsEncrypted` on the entries otherwise. Both are `zip.encrypted`. Any other exception it throws is `zip.unreadable`, except out-of-memory and cancellation.
- **Time limit:** `ZipLimits.MaxSeconds` (30), checked between reads for every format, ZIP included (`zip.timeout`). A value of 0 means "already over", which lets the tests reach it.
- **Shapes and wording:**
  - The run data's `zip` field gains `format` (`zip`, `7z`, `rar`) for every archive, ZIP included.
  - `ZipUnpacked` and the publish audit `zipInputs` gain `format` / `formats`.
  - Messages name the archive: "the ZIP", "the 7z archive", "the RAR archive".
  - The upload dialog says "The 7z archive was unpacked: …".
- **Unchanged:** no migration, no endpoint or OpenAPI change, and the File upload answer is the same `201 ZipUploadDto`.

#### Verification (run)

- **`ArchiveReaderTests` (unit):**
  - 7z with stored, PPMd, BZip2 and Deflate entries, and a solid LZMA2 archive;
  - encrypted files and encrypted names;
  - folders only;
  - a 7z bomb stopped by the entry limit, by the ratio and by the absolute cap;
  - junk in a solid block counted;
  - the start-header guard, with a size over 1 MB, an offset outside the file and a short file;
  - truncated and mislabelled files;
  - RAR 4 and RAR 5 read with folders flattened, junk skipped and names numbered;
  - attack names, encrypted files and headers, volumes, too many files, the size limits, a damaged RAR, a RAR of junk only;
  - the time limit for RAR, 7z and ZIP;
  - no reader;
  - formats by extension and leading bytes;
  - the `archiveFormats` setting;
  - `ZipInput.Prepare` with a RAR (the `format` field, an archive inside refused);
  - the upload rules for `7Z` and `RAR`.
- **Inputs (API tests):**
  - File upload over HTTP: a 7z and a RAR each start one run per file with `zip.format`, and an encrypted 7z gets 400 `zip.encrypted`. This proves the API's registration.
  - SFTP folder: a RAR refused when only ZIP is chosen, and a RAR and a 7z unpacked with `zip-7z-rar`.
  - Folder input: a solid 7z unpacked, and an encrypted one refused.
  - Email inbox: a 7z attachment replaced by its files when `7Z` is accepted, and a RAR rejected when it isn't.
  - Wiring: the API host resolves `SharpCompressArchiveReader`, and both hosts reference and register `Verso.Archives`.
- **Upload dialog:** a 7z named in the result, and `7Z, RAR` listed as types.
- **Not tested:** the FTPS folder input with a 7z or RAR. It runs the same code as the SFTP folder input.
