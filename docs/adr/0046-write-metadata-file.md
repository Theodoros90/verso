# ADR 0046: Write metadata file step (an XML file of the author's design, to SFTP or a local folder)

- Status: accepted and implemented (2026-12-14); awaiting acceptance. Addendum 1 (2026-12-21): JSON, CSV and plain-text files, implemented; awaiting acceptance. The owner accepted the proposal on 2026-12-14 ("accept it and build it") without answering the open questions, so the ADR's own defaults stand: UTF-8 only, authors type the location key (no list in the designer), no repeating elements, the publish audit as the only review, no sample XML yet.
- Requested by the product owner on 2026-12-14: "can the app save into a folder metadata, in a specific XML file?", then "SFTP and local folder, write the ADR first".
- New package: none. New endpoint: none. One new Worker setting section. No migration is needed unless the owner asks for a list of local locations in the designer (open question 3).
- Needs the owner's approval because it is a new outward write path: Verso would put **run data** (the values the author chooses) into a file that another system reads.

## Context

Today Verso can put a document into a folder, but not a description of it in a format the receiver chooses:

- **Print queue** (ADR 0007) writes `{jobId}.pdf` and a fixed `{jobId}.json` into a configured spool folder. The JSON has fixed fields and carries no customer data.
- **Upload to SFTP** (ADR 0040) uploads the run's document only.
- **Archive** keeps metadata (name and value rows) in Verso's own database, not in a folder.

Banks that hand documents to a document-management system, a print house or a partner usually have to send a **control file** next to each document: the document's number, customer reference, document type, hash and so on, in an XML layout the receiver defined. Authors cannot produce that file today.

## Decision

### 1. A new step, `write-metadata`

Palette name **Write metadata file**, category *output*. It writes ONE XML file per execution of the step (per loop item inside a For each) and never touches the run's document. To send a document and its control file, the author puts Upload to SFTP (or Print queue) first and this step after it, so a receiver that polls the folder sees the document before the control file.

Ports: `written` and `failed`. `failed` covers only faults in the data (section 5). An unconnected `failed` ends the run Rejected with `data.metadata_invalid`.

### 2. Settings

| Setting | Rule |
|---|---|
| `target` | `sftp` or `folder`. No default: a step saved without it can't be published |
| `connection` | `sftp` only. An SFTP connection from the existing dropdown (`/api/v1/sftp-connection-options`) |
| `location` | `folder` only. A **location key** (letters, digits, hyphens, 2 to 64 characters) from the Worker's `FileOutput:Locations`, see section 4 |
| `folder` | `sftp`: the remote folder, starting with `/`, as in ADR 0040. `folder`: an optional sub-folder below the location, `/`-separated names of letters, digits, `-`, `_`, `.` and spaces, never `..` or a name starting with `.` or `~`. Empty means the location's own folder. Never created: it must exist |
| `fileName` | A template (same `{{path}}` pieces as the file-name template of Upload to SFTP), for example `{{invoice.number}}.xml`. Empty means the current document's file name with its extension replaced by `.xml`. The resolved name must be 1 to 200 characters of letters, digits, space, `.`, `-`, `_`, end in `.xml`, not start with `.` and not contain `..` |
| `ifExists` | `fail` (the default) or `overwrite` |
| `xml` | The XML template, section 3 |

A step with no `target` is not simulated: unlike the older steps, this one is new, so there is no "simulated" mode.

### 3. The XML template

The author types the whole XML document, root element included, in a multi-line field (at most 32 KB), for example:

```xml
<?xml version="1.0" encoding="UTF-8"?>
<document>
  <id>{{invoice.number}}</id>
  <customer ref="{{customer.id}}">{{customer.name}}</customer>
  <type>INVOICE</type>
  <file name="{{verso.document.fileName}}" bytes="{{verso.document.sizeBytes}}" sha256="{{verso.document.sha256}}"/>
  <created>{{verso.startedAt}}</created>
</document>
```

Rules:

1. **Pieces are allowed only in text and in attribute values.** Verso replaces each `{{path}}` with the value's text, **XML-encoded** (`& < > " '`), so a value can never add or close an element, an attribute or a comment. A piece in an element or attribute **name**, a comment, a CDATA section or a processing instruction is a design-time error (`metadata.token_not_allowed`).
2. **The template must be well-formed XML** once every piece is replaced by sample text. It is checked at design time (`metadata.xml_invalid`, with the line and position) and again in the Worker. It is parsed with DTDs prohibited and no resolver, so no entity or external reference can be used (`metadata.dtd_not_allowed`).
3. **Values.** A piece takes a scalar of the run data: text, number, yes/no (as `true` / `false`) or a date as it is in the data. Numbers are written with an invariant culture (`.` as the decimal separator, no thousands separator). A missing value, an object or a list is a data fault (`failed`, nothing written): Verso never writes an empty element in place of a missing value, because the receiver could take it for "no value". An author who wants an empty element for an optional field puts the field in a Map fields step first.
4. **Characters XML 1.0 does not allow** (control characters other than tab, line feed and carriage return) in a value are a data fault, not silently removed.
5. **Reserved values** under `verso.` are filled by Verso and shadow a data field of the same path: `verso.document.fileName`, `verso.document.sizeBytes`, `verso.document.sha256`, `verso.document.contentType` (of the run's current document; without a document the step fails `metadata.no_document`, not retried), `verso.executionId`, `verso.workflow` (key), `verso.workflowVersion`, `verso.startedAt` (the run's start, UTC, ISO 8601, so a retry writes the same text). The editor lists them.
6. **Encoding.** The file is UTF-8 without a byte-order mark. The declaration in the template, if there is one, must say `UTF-8` (`metadata.encoding_not_supported`); without one Verso adds nothing. Other encodings are not offered (open question 2).
7. **Size.** The finished file may be at most 256 KB (`failed`, `data.metadata_invalid`, nothing written).
8. **No repeating elements.** The file has a fixed shape: lists in the run data can't produce a variable number of elements. A For each around the step writes one file per item; a single file listing every item is not supported (open question 4).

### 4. Where the file goes

**SFTP.** The step reuses the Upload to SFTP machinery of ADR 0040 unchanged: the same connection, the same host-key pinning, the same checks in the same order (connection active, **"Allow workflows to upload" on**, pinned fingerprint, `AllowedServers`, then decrypt the secret), the same temporary `.verso-<32 hex>.part` file, size check and rename (`posix-rename@openssh.com` for `overwrite`). The connection's existing switch covers this step; no second switch. The upload service takes the finished bytes, as `SftpUploadPlan` already does, so no change to `Verso.Sftp` and no new SSH.NET call.

**Local folder.** Authors never type a path (the rule of ADR 0007). The Worker's configuration names the allowed locations:

```json
"FileOutput": {
  "Locations": {
    "dms-inbox": { "Path": "\\\\fileserver\\dms\\verso-in", "Name": "Document management inbox" }
  }
}
```

- A location is a key, a folder and a display name. An unknown key fails the run `file.location_unknown` (not retried); the message names the key, never the path.
- Separate from `FolderInput:Locations` (which Verso **reads**) and from `Print:Queues`, so granting a service account Modify on a folder to write control files never also lets a workflow read it as input.
- The Worker writes `<folder>/<sub-folder>/.verso-<32 hex>.part`, checks its size, then renames it to the final name (`File.Move`; `fail` uses the no-overwrite form, so an existing file is detected by the file system and not by a separate check that could race; `overwrite` replaces). The 32 hex is derived from (execution, step, iteration), as for print jobs and SFTP.
- **No escape.** The sub-folder is resolved to a full path and must lie inside the location's folder; a symbolic link or junction anywhere below the location is refused (`file.path_not_allowed`). The folder must already exist (`file.folder_not_found`, not retried).
- The Worker writes as its own service account, which needs Modify on each location. Nothing is stored in Verso.

### 5. Failures, retries, never twice

- `failed` port (a fault in the data): a piece with no scalar value, an XML-invalid character, a resolved file name that breaks the rule, a finished file over 256 KB, or the file already existing with `ifExists` `fail` (`file.exists`, the temporary file removed).
- **Until the rename is sent**, a failure (unreachable, timeout, folder temporarily unavailable) is retried like any technical failure. Nothing is under the final name yet.
- **Once the rename is sent**, any failure leaves the outcome unknown and is **never retried**: `metadata.outcome_unknown`, with a message telling the operator to look in the folder before retrying. The receiver may already have taken the file, so rewriting it is not harmless even with `overwrite`.
- The step joins `NodeCatalog.ChangesOutsideWorld`, so the ADR 0020 rules apply as they are: a step found Running fails the run `metadata.outcome_unknown`, a succeeded write is not repeated on resume, a For each containing one is fingerprinted (`loop.items_changed`), and shutdown and the run time limit are treated as for writes.
- Configuration faults fail the run (Failed, not retried): the SFTP codes of ADR 0040 (`sftp.connection_unavailable`, `sftp.uploads_not_allowed`, `sftp.host_key_not_pinned`, `sftp.host_key_mismatch`, …) and, for folders, `file.location_unknown`, `file.path_not_allowed`, `file.folder_not_found`, `file.permission_denied`.

### 6. What is kept, logged and audited

- **The file contains run data by design.** That is the point of the step, and the author chooses exactly which fields. It makes the step sensitive: whoever can edit a workflow can send run data to a folder or SFTP server an administrator has already opened to workflows. The protections are the existing ones, no new one: the connection's upload switch and pinned host key, the configured locations, and the publish audit below.
- The step result holds `{ target, connection or location, folder, fileName, sizeBytes, sha256, replaced, durationMs }`. **Never** the XML or any value in it.
- Each write is audited as `MetadataFileWritten` (execution, step, iteration, target key, folder, file name, size, SHA-256), never the content. The file name can contain a data value the author put in it (as for ADR 0040).
- The publish audit records `metadataFiles`: for each step the target, connection or location key, folder, file-name template, `ifExists` and the **XML template text** (the structure and the field paths, no values), so a reviewer can see what a workflow would send.
- Logs hold codes and sizes only.
- Personal data masking (`PersonalDataMasker`) is not applied to the file: the receiver needs the real values. The designer shows a notice next to the XML field saying so.

### 7. Layering

- `MetadataXml` (builds and validates the XML: parse, token rules, encoding) in `Verso.Application/Executions`; no dependency beyond `System.Xml`. The designer's validator (`NodeCatalog` rules) calls the same checks.
- `WriteMetadataStep` in `Verso.Application/Executions` does the template, the data and the dispatch.
- SFTP: `ISftpUpload` as it is.
- Local: `IMetadataFolderWriter` in `Verso.Application/Executions`, `LocalMetadataFolderWriter` in `Verso.Infrastructure/Ingestion` (next to `LocalFolderAccess`), registered by the Worker only. `FileOutputOptions` for the locations.
- Designer: palette entry, settings form (target switches the connection and location fields with `x-showWhen`), a monospaced XML field with the reserved values listed. OpenAPI snapshot and generated types change only if the step catalog is part of the snapshot (it is for settings schemas); otherwise no API change.
- No new project or package.

### 8. Tests

- `MetadataXml`: encoding of `& < > " '`, a value that tries to close an element or add an attribute, pieces refused in names / comments / CDATA, DTD refused, an invalid character, a missing value, a list, number and date rendering with a non-English culture, the size limit, the encoding declaration.
- The step with fakes: SFTP and folder paths, `ifExists` both ways, a failure before the rename (retried), after it (`metadata.outcome_unknown`, never repeated), a step found Running, a resume, a For each (`loop.items_changed`).
- `LocalMetadataFolderWriter` on a temporary folder: part file then rename, `fail` versus `overwrite`, a sub-folder with `..`, an absolute path, a junction out of the location (created in the test), a missing folder, no leftover `.part` file after a failure.
- The checks of ADR 0040 apply to this step too (`uploads_not_allowed` before the secret is decrypted).
- Not verifiable here: SFTP against a live server (none was available for ADR 0040) and a network share (UNC path) with real permissions.

## Consequences

- Verso becomes able to hand a document to a receiver together with its control file, in the receiver's own XML layout, with no code change per receiver.
- The two files are **not written atomically together**: a failure between the document and this step leaves a document without a control file. The run then fails (or takes `failed`), so it is visible, but a receiver that polls the folder and acts on the document alone would see it first. The runbook should tell receivers to act only when the control file appears. Writing the control file first and the document last is possible by putting this step first, but then the file's `verso.document.*` values are not yet known: the document must exist before this step.
- A wrong key or path shows up on the first run, as for print queues: the Worker's configuration is not visible to the API, so the designer can't offer a list of locations (open question 3).
- An XML layout that needs repeated elements, namespaces with generated prefixes, a schema check, XSLT or another encoding can't be made with this step.
- Authors with edit rights can now copy run data into files on the opened servers and locations. The upload switch and the pinned host key stay the protection, and this ADR does not add a second approval for the XML template (open question 5).

## Open questions for the owner

1. **Accept the shape?** One new step that only writes the XML file, placed after the document step, rather than an option on Upload to SFTP and Print queue.
2. **Other encodings?** UTF-8 only, or also `ISO-8859-1` / `windows-1253` for older receivers? (Needs the receiver's list.)
3. **A list of local locations in the designer?** Without it authors type the key. With it, the Worker's locations would be saved into the database by an administrator (a small migration and an administrator screen) instead of read from `appsettings`.
4. **Repeating elements?** Is a variable list of lines in the file (for example one `<line>` per invoice line) needed? If so it needs a small loop syntax in the template and its own limits.
5. **A second approval for the XML template?** Or is the publish audit enough? Publishing a workflow that sends run data to a partner could, for example, require an Auditor to have seen the template.
6. **Do you have a sample XML?** The reserved values and the file-name rules were chosen without one. A real layout may need other values (a document type code, a page count, a barcode).

## Implementation notes (2026-12-14)

- Built as decided; no new package, no migration, no endpoint. The step is `write-metadata` (`MetadataFileStep` in `Verso.Application/Executions`); the local writer is `LocalMetadataFolderWriter` in `Verso.Infrastructure/Ingestion`, registered in the Worker by `AddVersoFileOutput` (section `FileOutput`).
- Design-time errors use the ADR's codes as issue codes (`metadata.xml_invalid`, `metadata.token_not_allowed`, `metadata.dtd_not_allowed`, `metadata.encoding_not_supported`, `metadata.reserved_unknown`); the other settings keep `config.invalid`.
- The engine takes `IMetadataFolderWriter` as a new constructor argument (after `ISftpUpload`); the Worker must register it, which `AddVersoFileOutput` does.
- A local rename that fails because the file exists is told apart from any other failure by checking, after the failed `File.Move`, that the target exists and the temporary file is still there; every other rename failure is an unknown outcome.
- Tested with fake SFTP and folder writers for the engine, and on a real temporary folder (including a junction out of the location) for the local writer. **Not verified against a live SFTP server or a network share.**

## Addendum 1 (2026-12-21): JSON, CSV and plain-text files

Requested by the product owner on 2026-12-21 ("in Write metadata file can save any type or only XML?", then "plan and build the new feature"). Built on the owner's standing instruction to make the design calls and record them here; no new package, no migration, no endpoint, no new target. The receivers and the protections of sections 4 to 6 are unchanged: only what is inside the file changes.

### A new setting, `format`

| Value | Label | Template field | File name must end in | Empty file name gives |
|---|---|---|---|---|
| `xml` (the default, and every step saved before, which has no `format`) | XML | `xml` (unchanged) | `.xml` | the document's name with `.xml` |
| `json` | JSON | `json` | `.json` | `.json` |
| `csv` | CSV | `csv`, plus `separator` `,` (default) / `;` / `tab` | `.csv` | `.csv` |
| `text` | Plain text | `text` | `.txt`, `.ctl`, `.dat`, `.ok`, `.done` or `.trg` | `.txt` |

Each format has its own template field shown only for that format (`x-showWhen`), so switching format never loses what was typed for another; only the chosen format's field is checked, published and used. `xml` is no longer `required` in the schema (it is checked by the validator when the format is XML). Every file is UTF-8 without a byte-order mark; the template limit (32 KB), the file limit (256 KB), the reserved `verso.` values, "a missing or null value stops the step" and the `failed` port are the same for every format.

### The rules per format (the same idea as XML: a value can never change the file's structure)

- **JSON.** The template must be a JSON object or list (no comments, no trailing commas). A piece **inside a string** (`"ref": "INV-{{invoice.number}}"`) takes a plain value (text, number, true/false), escaped for a JSON string (`"`, `\` and control characters). A piece **standing as a whole value** (`"amount": {{invoice.total}}`) is written as JSON: text as a string, numbers and true/false as they are in the data, and a group of fields or a list as its JSON, so a whole record (`"customer": {{customer}}`) can be copied in; the reserved `verso.document.sizeBytes` and `verso.workflowVersion` are numbers, the other reserved values strings. A piece in a property **name** is refused (`metadata.token_not_allowed`), as is anything else that isn't valid JSON once pieces are filled (`metadata.json_invalid`). The finished file is parsed again before it is written.
- **CSV** (RFC 4180). The template is the rows as typed: usually a header row and one row of fields (a For each around the step still writes one file per item; no repeated rows from a list, as for XML). A piece is either a **whole field** (`{{invoice.number}},{{customer.name}}`), written quoted when the value holds the separator, a quote or a line break, or sits **inside a quoted field** (`"INV {{invoice.number}}"`), where a quote in the value is doubled. A piece mixed with other text in an unquoted field is refused (`metadata.token_not_allowed`, "put the field in quotes"); a broken quote is `metadata.csv_invalid`. Plain values only (`metadata.value_invalid` for a group or a list). Rows end in CR LF, also the last one. Values are written exactly as they are: a value starting with `=`, `+`, `-` or `@` is **not** altered, so a person who opens such a file in a spreadsheet program could see it taken as a formula (the receiver is meant to be a system; the designer's description says so).
- **Plain text.** The text exactly as typed, with each piece replaced by its plain value as it is. A value with a line break or a control character other than tab is refused (`metadata.character_invalid`), so a value can never add a line to a line-based control file. The template may be **empty**: a zero-byte trigger file (such as `{{invoice.number}}.ok`), which some receivers poll for.

### What else changes

- Step result and `MetadataFileWritten` audit add `format`. The publish audit `metadataFiles` records `format`, `separator` (CSV) and the chosen format's template as `template` (it held the XML as `xml` before; older entries keep that name).
- Design-time codes: `metadata.json_invalid`, `metadata.csv_invalid`, `metadata.text_invalid` (a broken `{{ }}` piece in plain text), `metadata.format_invalid` and the existing `metadata.xml_invalid`, `metadata.token_not_allowed`, `metadata.reserved_unknown`; `config.invalid` for a file name with the wrong extension.
- The designer gets the format dropdown, one monospaced box per format and the separator dropdown; nothing else in the frontend changes (the form is built from the step's schema).

### Not done

- Other encodings, a byte-order mark, LF-only CSV, or a CSV separator other than the three: none was asked for; each is a small setting if a receiver needs it.
- Repeating rows or elements from a list (open question 4 above still stands for every format).
- Pretty-printing or reformatting JSON: the file keeps the author's layout.
