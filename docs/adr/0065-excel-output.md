# ADR 0065: Excel as output: Generate Excel and Add rows to Excel

- Status: accepted and implemented (2026-12-23), awaiting acceptance.
- Requested by the product owner on 2026-12-23. The owner asked whether the app can retrieve data and insert it into Excel, or create a new Excel file with data. Claude answered that Excel could be read (ADR 0063) but not written, and described two steps: one that makes a new workbook and one that adds rows to an existing one. The owner replied that both should be handled and that no sample was needed.
- New package: none. Migration: none. Endpoint change: none (the steps are catalog entries and the designer form is built from their schema). OpenAPI snapshot unchanged.

## Context

A run can already fetch lists (Query database, Fetch from API, Run command, Parse to a list of rows), but its output was PDF, Word, HTML email, a ZIP pack, or a small metadata file (ADR 0046). Staff who work in Excel had nothing to receive rows. A CSV from Write metadata file opens in Excel, but it has no types, no header style and no sheet, and it can't be added to an existing ledger.

ADR 0063 already reads `.xlsx` with the BCL only. Writing needs no package for the same reason: an `.xlsx` is a ZIP of XML parts.

## Decision

### 1. Two steps

- **Generate Excel** (`generate-excel`, Document group, ports `success` / `failed`) makes a new workbook from a list in the run's data and stores it as the run's current document. Folder output, Upload to SFTP, Send email, Deliver via API and Archive take it like any other document. (Print queue takes PDFs only and Request e-signature PDF or Word only, so they refuse it.) It runs for real in test runs (the document is stored, never archived), like the other document steps.
- **Add rows to Excel** (`append-excel`, Output group, ports `saved` / `failed`) adds rows below the last row of an existing workbook in a local location the administrator configured (`FileOutput:Locations`, shared with Folder output and Write metadata file), or creates the workbook when it isn't there. It does not use or produce the run's document. It is simulated in test runs (ADR 0047).

### 2. Settings

Both steps share:

- `list`: the data path of the list. Each item must be an object.
- `columns`: one `Header = path` per line, the path being relative to each item. An optional type after `|`: `text`, `number`, `date` or `auto` (the default). Up to 50 columns, headers 1 to 255 characters and unique ignoring capitals.
- `sheetName`: up to 31 characters, none of `[ ] : * ? / \`, not starting or ending with an apostrophe. Empty uses `Data`. For Add rows to Excel it names the sheet of a file that is created; an existing file's first visible sheet is used.

Generate Excel adds `fileName` (a pattern, as the other Generate steps). Add rows to Excel adds `location`, `folder` (an existing sub-folder, as Folder output), `fileName` (a template that must end in `.xlsx`, with `{{data.path}}` pieces) and `ifMissing` `create` (the default) / `fail`.

### 3. What a cell becomes

- A JSON string is a text cell. A JSON number is a number cell. `true` / `false` is a Yes/No (boolean) cell. A missing or null value is an empty cell, not a failure.
- A column type changes that: `text` writes a number or boolean as its text; `number` reads a string as an invariant number (`12.5`, never `1,234.50`); `date` reads `yyyy-mm-dd`, optionally followed by `THH:mm[:ss]`, and writes an Excel date (or date and time) with a date cell format.
- A group or a list in a cell is an error, as is a value that doesn't fit its type, a text longer than a cell holds (32,767 characters) or a date Excel can't show (before 1900-03-01).
- **Text is never a formula.** Every text cell is written as an inline string, so a value such as `=1+1`, `+SUM(A1)` or `@A1` opens as that text. No formula, macro, external link or hyperlink is ever written.
- Characters XML can't carry (most control characters, lone surrogates) are dropped from text.

### 4. The new workbook

One sheet, a bold header row (frozen), one column width (22), the rows below it. At most 100,000 rows per sheet written by Verso, and at most 100,000 rows after an append.

### 5. Adding rows to an existing workbook

- The file is read whole (at most 25 MB; the sheet part at most 16 MB, because the sheet is loaded to be rewritten). DTDs are refused and sizes are counted while reading, as in ADR 0063.
- Rows go below the last row of the **first visible sheet**, from **column A**, in the order of the column lines. The file's own headers are not matched, so the order of `columns` must follow the file. A sheet with no values first gets the header row.
- Everything else is kept as it was: other sheets, styles, shared strings, column widths, merged cells, defined names. Dates need two cell formats, which are appended to the styles (a format points at cell style 0 only when the stylesheet has one).
- **Not handled:** a table (Format as Table) is not stretched to the new rows; no formula is calculated, so formulas in the file recalculate when someone opens it; the older `.xls` and password-protected workbooks are refused (`workbook.protected`).
- An empty list leaves an existing file untouched (`changed: false`). A missing file with `ifMissing: create` still gets a header-only workbook.

### 6. Writing safely

The file is rewritten through the ADR 0046 local writer, extended with two things (neither visible to Write metadata file or Folder output):

- **Read:** `ReadAsync` reads a file under the same location, sub-folder and link rules as writing (no `..`, no link or junction below the location, the folder must exist), size-limited, null when there is no file.
- **Replace only what was read:** `MetadataFileWrite.ExpectedSha256`. Just before the rename the writer opens the file exclusively and compares its SHA-256 with the one of the bytes the step read. If it changed or vanished the writer throws a retryable `file.changed`; if another program holds it (Excel keeps a workbook open) it throws a retryable `file.in_use`. In both cases nothing has changed and the temporary file is removed, so the step reads the file again. When the workbook was missing, the writer is told not to overwrite, so a file that appeared meanwhile is never overwritten (`file.changed`, retried).

### 7. Failure handling

Add rows to Excel joins `NodeCatalog.ChangesOutsideWorld`: it is never retried after the rename was sent and never repeated automatically.

- Trouble before the rename that may pass is retried (`file.unavailable` on reading, `file.changed`, `file.in_use`).
- From the rename on any failure is `excel.outcome_unknown`, and so is a step found Running. The message tells the operator to open the file and check before retrying.
- The `failed` output is only for what the **data** can't make: a file name (`excel.value_missing`, `excel.value_invalid`, `excel.file_name_invalid`), a missing or non-list `list` (`excel.list_missing`, `excel.list_invalid`), an item that isn't an object (`excel.row_invalid`), a value that doesn't fit its column (`excel.value_invalid`, `excel.value_not_scalar`, `excel.value_too_long`) or too many rows (`excel.too_many_rows`). Unconnected, the run ends Rejected: `document.data_incomplete` for Generate Excel and `data.excel_invalid` for Add rows to Excel.
- Everything about the **file** fails the run Failed, so an operator fixes the file and retries: `excel.file_missing` (when set to fail), `workbook.unreadable`, `workbook.protected`, `workbook.too_large`, `workbook.empty`, `workbook.unsupported`, and the configuration faults of the writer (`file.location_unknown`, `file.folder_not_found`, `file.permission_denied`, `file.path_not_allowed`, `file.too_large`).
- Messages name the item, the column header and the data path, never a value.

### 8. Audit and results

- Audit `ExcelRowsAdded` per successful Add rows to Excel (location key, sub-folder, file name, rows added, created, size, SHA-256; never a cell or a path).
- Publish audit `excelSheets` records each step's list, columns text, file name template, location and `ifMissing` (settings only).
- Step results hold counts, names, size and SHA-256 (`rows`, `columns` for Generate Excel; `rowsAdded`, `created`, `changed` for Add rows to Excel).

### 9. Designer

Two palette entries (Document: Generate Excel, Output: Add rows to Excel) with spreadsheet icons. The forms come from the schemas. The design-time checks cover the list path, the columns, the sheet name and, for Add rows to Excel, the location key, the sub-folder and the `.xlsx` file name.

## Addendum 1: Excel templates (2026-12-27)

Generate Excel can also fill a workbook designed in Excel, with its own layout, formats, totals, charts and sheets: a new `source` setting, `columns` (the default and every step saved before) or `template`. See [ADR 0078](0078-excel-templates.md). Add rows to Excel is unchanged.

## Consequences

- The Worker's service account needs Modify on each location, and reaches a network share only as far as that account can. No credentials are stored.
- Document downloads and the Archive handle the workbook as an opaque file (`application/vnd.openxmlformats-officedocument.spreadsheetml.sheet`, extension `.xlsx`). The Archive preview shows PDFs only, so a workbook has Download only.
- Print queue and Request e-signature refuse a workbook (PDF only, and PDF or Word).
- A file open in Excel can't be updated: the step retries, then fails the run with `file.in_use`.
- Not built: choosing a sheet or a start cell, matching columns by the file's headers, stretching a table, formulas, number formats, per-column widths, charts, writing to SFTP or a share through an SFTP connection (use Generate Excel, then Upload to SFTP, for a new file), several sheets.

## Verification

- `ExcelWorkbookWriterTests` (unit): a new workbook read back with Verso's reader and validated by the Open XML SDK's schema validator; typed values; text that looks like a formula; characters XML can't carry; dates; sheet names; appending to a Verso workbook and to a workbook written by the Open XML SDK (shared strings, another sheet, a stylesheet with no cell styles, which the validator caught); the dimension; refusals for `.xls` / protected, a non-workbook, a DTD and a row-count limit; messages that never repeat a value.
- `ExcelRowsTests` (unit): the columns setting, every issue code, issues that never echo a value, the file name template.
- `ExcelExecutionTests` (engine, fake folder): both steps in real runs, create and add, an empty list, file missing, not a workbook, data faults, retry before the rename, unknown outcome, a step found Running, a test run.
- `LocalMetadataFolderWriterTests` (real temporary folder): read, rules, too large, open elsewhere; replace what was read, changed meanwhile, removed meanwhile, open in another program.
- No workbook saved by Excel itself, LibreOffice or Google Sheets was tried, and nothing was tried on a network share. The Open XML SDK's validator is the independent check.
