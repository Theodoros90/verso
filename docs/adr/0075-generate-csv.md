# ADR 0075: Generate CSV step (a CSV file with one row per item of a list, stored as the run's document)

- Status: accepted (2026-12-24) and implemented the same day; implementation accepted by the owner 2026-12-26. The owner answered "proceed with best approach", so the defaults below stand: open question 1 `keep`, 2 per step, 3 quoted. The other open questions stay open. The deviations made while building are under "Implementation notes".
- Requested by the product owner on 2026-12-24. The owner asked whether the app supports CSV as a tabular data export. Claude answered that it does only in part:
  - Write metadata file (ADR 0046 addendum 1) writes CSV, but its rows are fixed: it can't write one row per item of a list.
  - That file goes straight to SFTP or a folder and is never the run's document, and it is capped at 256 KB.
  - Generate Excel (ADR 0065) makes one row per item and stores the file as the run's document, but as `.xlsx`.
  The owner then asked for this ADR.
- New package: none (the file is written with `StringBuilder` and `System.Text.Encoding`; the code pages are those ADR 0069 already reads). Migration: none. Endpoint change: none (the document download lists `text/csv` among its content types, outside the OpenAPI snapshot, as ADR 0073 did for XML). OpenAPI snapshot unchanged.

## Context

CSV is the format most systems take for a table: core-banking and card-system batch loads, data-warehouse and reporting drops, partner files on SFTP, and files that staff open in Excel. A run can already gather such a list: Query database, Run command, Fetch from API, Parse with `records: all` (ADR 0063), Transform data and For each.

Generate Excel already turns a list into a table that is the run's document, with `Header = path | type` column lines. Receivers that want CSV need the same thing written as text, plus the choices every CSV receiver makes differently:
- the separator
- the decimal mark
- the date form
- the encoding and byte-order mark
- the line ends
- the quoting

## Decision (proposed)

### 1. A new step, `generate-csv`

Palette name **Generate CSV**, Document group, ports `success` / `failed`, like Generate Excel. It writes one CSV file from the list at `list` and stores it as the run's **current document** (a new `Document.CsvContentType` = `text/csv`, extension `.csv`).

- **These steps take it:** Folder output, Upload to SFTP, Send email (as an attachment), Deliver via API (`document` body, sent as `text/csv; charset=` the chosen encoding), Archive (stored, Download only), and Assemble document pack `zip`. Write metadata file's `verso.document.*` values describe it, so a control file can follow it.
- **These steps refuse or skip it, through their existing content-type checks:** Print queue, Request e-signature, Protect PDF, Combine PDFs, and Assemble document pack `pdf` (counted as skipped).

Inside a For each it makes one file per item. On For each's "After all items" output (ADR 0061) it makes one file for the whole run. It runs for real in test runs (the document is stored, never archived).

Write metadata file and Generate Excel are **not changed**. Generate Excel's column parser is shared (section 3), so an author who knows one step knows the other.

### 2. Settings

| Setting | Rule |
|---|---|
| `list` | The data path of the list. Each item is an object |
| `columns` | One `Header = path` per line, as in Generate Excel (section 3) |
| `header` | `true` (the default): the first row holds the headers. `false`: data rows only |
| `separator` | `,` (the default), `;`, tab or `\|` |
| `decimal` | `.` (the default) or `,`. A `,` decimal with a `,` separator is a design-time error |
| `dateFormat` | `yyyy-mm-dd` (the default), `dd/mm/yyyy`, `mm/dd/yyyy`, `dd.mm.yyyy`, `yyyymmdd` |
| `quote` | `needed` (the default, RFC 4180: a field holding the separator, a quote or a line break is quoted, quotes doubled) or `all` (every field quoted) |
| `lineEnd` | `crlf` (the default, RFC 4180) or `lf` |
| `encoding` | `utf-8` (the default), `utf-8-bom` (what Excel needs to show Greek letters), `windows-1253` (Greek), `iso-8859-1` |
| `formulas` | `keep` (the default) or `neutralise` (section 4) |
| `fileName` | A file-name pattern, as for the other Generate steps, always ending `.csv`. Empty gives `document.csv` |

### 3. Columns and values

The `columns` setting is read by **Generate Excel's parser** (`ExcelRows.ParseColumns`): `Header = path`, with an optional `| text`, `| number`, `| date` or `| auto` (the default). There are up to 50 columns, headers are 1 to 255 characters and unique ignoring capitals, and paths are relative to each item.

What a field becomes follows ADR 0065 section 3, written as text:

- **Text** is written as it is. A JSON **number** is written with its own digits from the data (`150.50` stays `150.50`), with `,` in place of `.` when `decimal` is `,`. `true` / `false` are written as `true` / `false`.
- A **missing or null** value is an empty field, not a failure (as in Generate Excel).
- `| text` writes a number or boolean as its text, with no decimal change. `| number` reads a string as an invariant number (`12.5`, never `1,234.50`) and writes it as a number. `| date` reads `yyyy-mm-dd`, optionally followed by `THH:mm[:ss]`, and writes it in `dateFormat`, followed by ` HH:mm` or ` HH:mm:ss` when the value had a time. No time-zone shift.
- These are **data faults**: a group or a list (`csv.value_not_scalar`), a value that doesn't fit its type (`csv.value_invalid`), a NUL or another control character except tab, CR and LF (`csv.character_invalid`), and a character the chosen encoding can't hold (`csv.character_invalid`). A character is never replaced with `?`.
- Line breaks inside a value are allowed and quoted, as RFC 4180 says (open question 3).
- Header text follows the same quoting rules.

### 4. Formulas

A CSV file has no cell types. Excel and other spreadsheets run a field that starts with `=`, `+`, `-` or `@` as a formula when a person opens the file. A value from outside (a customer name, a payment reference) can be made to do that ("CSV injection").

- `keep` (the default) writes every value exactly as it is. The file is for a system, and changing a value would change the data. The runbook says not to open such a file in a spreadsheet, or to use `neutralise`.
- `neutralise` puts a `'` before any **text** field that starts with `=`, `+`, `-`, `@`, a tab or a CR (the OWASP advice). Numbers and dates written from number and date values are never changed, so `-12.50` stays a negative number. Use it when the file goes to people.

The default is open question 1.

### 5. Writing the file

- The file is built in a size-capped buffer and encoded once at the end, so a file is either complete or not stored. There is at most one byte-order mark, only for `utf-8-bom`.
- **Limits:** at most **100,000 rows** (`csv.too_many_rows`, as Generate Excel), and a file of at most **25 MB** (`csv.too_large`, the Deliver via API body limit).
- The same data gives the same bytes, so a resumed or retried run that finds the step's document keeps it (the "one document per (execution, step, iteration)" rule).

### 6. Failures

- The `failed` output is only for what the **data** can't make: `csv.list_missing`, `csv.list_invalid` (not a list), `csv.row_invalid` (an item that isn't an object), `csv.value_invalid`, `csv.value_not_scalar`, `csv.character_invalid`, `csv.too_many_rows`, `csv.too_large`.
  - Unconnected, the run ends Rejected with `document.data_incomplete`, as for the other Generate steps.
  - At most 20 issues, then `csv.more_issues`.
  - Messages name the row number, the column header and the data path, **never a value**.
- Storage failures are technical and retried. The step changes nothing outside Verso, so it does not join `NodeCatalog.ChangesOutsideWorld`.
- **Design-time errors** are `config.invalid` on the field, as for Generate Excel: the list path, the column lines, a `,` decimal with a `,` separator, an unknown separator, date form, encoding or quote setting.

### 7. What is kept, logged and audited

- The document holds run data by design, like a workbook. It follows the existing retention, access and `DocumentDownloaded` rules.
- The step result holds `{ documentId, fileName, sizeBytes, sha256, rows, columns, encoding, warnings }`, never a value. Logs hold codes, counts and sizes only.
- The publish audit adds `csvFiles`: for each step, the list path, the column lines, the separator, the decimal mark, the encoding and the `formulas` setting, so a reviewer can see which data paths a workflow exports and whether formulas are neutralised.

### 8. Designer

- A palette entry under Document (Generate CSV).
- The form is built from the schema: list, columns (monospaced, with the same help as Generate Excel), header row, separator, decimal mark, date form, quoting, line ends, encoding, formulas and file name.
- A Test run shows the made document through the existing download.

### 9. Layering

- `CsvWriter` and `GenerateCsvStep` in `Verso.Application/Executions`, sharing `ExcelRows.ParseColumns` and its value reading with Generate Excel. `GenerateCsvAsync` in the engine, storing through `IDocumentStore`.
- Code page 1253 comes from `CodePagesEncodingProvider.Instance`, as the Parse step reads it for ADR 0069 (part of .NET, no registration needed). The encoder is made with an exception fallback, so a character it can't hold is found, never replaced.
- No new project or package, no migration (`Document.ContentType` is free text), no endpoint change.

### 10. Tests

- `GenerateCsvTests`:
  - Quoting: the separator, a quote, a line break, `quote: all`.
  - Every separator, `decimal: ,`, every date form and a date with a time.
  - Numbers keeping their digits under a non-English culture.
  - Null or missing values giving an empty field, each column type, groups and lists refused.
  - `neutralise` on text but never on numbers.
  - Each encoding with a character it can't hold, the byte-order mark only for `utf-8-bom`, `lf` and `crlf`.
  - The row and size limits, and the 20-issue cap.
  - The design-time checks.
  - In every case, no message repeats a value.
- `GenerateCsvExecutionTests`: a real run through Folder output and Archive, inside a For each and on "After all items", the `failed` port and Rejected when unconnected, a run made again giving the same bytes once, a test run, the publish audit.
- Not verifiable here: acceptance of a file by a real loader, and how a given Excel version opens it. A file made with `utf-8-bom` and `;` is tried by reading it back, not by opening it in Excel.

## Alternatives considered

- **A CSV option in Generate Excel** (`format: xlsx / csv`). It would share every setting, but half of each format's settings would mean nothing to the other (sheet name against separator, encoding and quoting). A separate step with the shared parser keeps both forms short, as Generate XML and Generate JSON did.
- **Repeated rows in Write metadata file's CSV.** That file is still not a document of the run and is capped at 256 KB. Its template model (rows typed with pieces) also suits a fixed control file, not a list.
- **Date and number forms from the format set (ADR 0049 / 0053)** instead of step settings. A format set is made for documents people read (`1,234.50`, `24 Dec 2026`), while a CSV receiver needs one machine form per file. A step setting keeps a receiver's file stable when the format set changes. This is open question 2.

## Consequences

- Verso can produce a receiver's CSV file from any list in the run, as a document that every output step handles.
- Generate CSV and Generate Excel share the column lines, so a list can be sent as both with the same mapping.
- `keep` writes values exactly, and a file opened in a spreadsheet can then run a formula. The author chooses `neutralise` for files that go to people.
- Files of up to 25 MB are built in memory in the Worker, one at a time per step execution.

## Open questions for the owner

1. **Formulas default?** `keep` (data exactly as it is, for systems) or `neutralise` (safe to open in Excel, but a text value starting with `-` or `+` gets a `'`)?
2. **Date and number forms per step, or from the format set?** The proposal is per step.
3. **Line breaks inside a value:** quoted (RFC 4180, the proposal) or refused, for loaders that read one line per record?
4. **More encodings?** EBCDIC (IBM037 / IBM875, which ADR 0069 reads) for mainframe receivers, or other Windows code pages.
5. **Other endings?** `.txt` or `.dat` for receivers that want them, as Write metadata file's plain text allows.
6. **A trailer or totals row?** Some batch formats end with a count and a sum. Today an earlier Transform data step could add an item for it, but only with the same columns.
7. **Add rows to a CSV file in a folder**, as Add rows to Excel does for workbooks?
8. **Fixed-width output?** The sibling of ADR 0069 (fixed-width input) for legacy receivers that don't take CSV.
9. **Do you have a target file?** A real receiver's layout would confirm the defaults above.

## Implementation notes (2026-12-24)

Built as decided, with no package, no migration and no endpoint change. The OpenAPI snapshot is unchanged (checked by its test): `text/csv` was added to the document download's extra content types and to the browser's download `Accept` header. The step is `generate-csv` (`GenerateCsvStep`, `CsvOptions` and `CsvWriter` in `Verso.Application/Executions/GenerateCsvStep.cs`; `GenerateCsvAsync` in the engine; a `Table` icon in the designer). Deviations from the text above:

- **Only the column parser is shared with Generate Excel**, not its value reading: `ExcelRows.Build` turns numbers into `double`, which would lose digits (`150.50`, long integers). The CSV writer reads values itself, by the same rules.
- **`| number` from text** accepts the invariant form only (`-1234.5`, `1e3`), checked by a pattern and by parsing, and writes the text as it was given (trimmed), with the decimal mark changed. `| text` writes a JSON number's own digits with no decimal change.
- **`true` / `false` are written in lower case in every column type that takes them** (Generate Excel writes `TRUE` / `FALSE` for `| text`).
- **Deliver via API sends the document as `text/csv`**, without a `charset` parameter: the document's content type is sent as it is stored, and adding the encoding there would change Deliver via API. A receiver that needs the charset is told it out of band (open question).
- **The file ends with a line end after the last row.** An empty list gives the header row only, or a zero-byte file without a header.
- **A character the encoding can't hold is found per field** (an encoder with an exception fallback), so the issue names the row and column. UTF-8 holds every character; unpaired surrogates and control characters other than tab, CR and LF are refused for every encoding.
- **Issues** carry `code`, `message`, `field` (the data path), `row` and `column` (the header). At most 20, then `csv.more_issues`.
- **Tests.** `GenerateCsvTests` (29 unit tests: quoting, separators, decimal mark under a Greek culture, date forms with times, empty values, booleans, `neutralise`, the byte-order mark, Windows-1253 and a character ISO-8859-1 can't hold, data faults without values, row, size and issue limits, design-time checks, defaults) and `GenerateCsvExecutionTests` (6 engine tests: a real run through Folder output and Archive with `;`, `,` decimals and a byte-order mark, a value that doesn't fit, a run made again, the publish audit, refused settings, a test run). Not tried: opening a file in Excel itself, or a real receiver's loader.
