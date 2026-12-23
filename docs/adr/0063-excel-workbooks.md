# ADR 0063: Excel workbooks as input, and Parse to a list of rows

- Status: accepted (implemented 2026-12-23, awaiting acceptance)
- Requested by the product owner on 2026-12-23. The owner asked whether the app can take data from an Excel file and then generate documents, send email and SMS, and insert into a database. Claude answered that `.xlsx` wasn't read (CSV was) and offered to add it. The owner replied "proceed".

## Context

Bank staff keep lists of customers, accounts and amounts in Excel. Verso read JSON, XML and CSV only (Folder input ADR 0001 addendum 3, File upload ADR 0023, SFTP folder input ADR 0044). An author had to ask people to "Save as CSV" first.

While answering, Claude also found that the Parse step ran one record per run: a CSV with two or more data rows ended `parse.not_single`, so a sheet of customers could not drive a For each loop at all.

The owner's standing instruction is to add no package without approval. An `.xlsx` file is a ZIP package of XML parts (Office Open XML, ECMA-376), which the BCL reads (`System.IO.Compression`, `XmlReader`). The Open XML SDK is approved, but only for `Verso.Rendering.Docx` in the Worker, and the File upload check runs in the API.

## Decision

1. **A workbook becomes CSV text where the file arrives.** `Verso.Application.Ingestion.ExcelWorkbook.ToCsv` reads the **first visible sheet** and writes it as CSV (comma, CR LF, quoted where needed). The run's data is then `{ "content": "<csv>" }`, exactly as for a CSV file, and the existing Parse step reads it unchanged (auto-detect finds CSV).
   - **Folder input**: a `.xlsx` file is read like this. One that can't be read goes to the failed folder with the reason's code.
   - **SFTP folder input**: the same, with the reason as `SftpFileRejected`.
   - **File upload**: a new accepted type `XLSX`. The API checks the file by reading it, so a file Verso can't read is refused at upload (`upload.workbook_unreadable`, `upload.workbook_protected`, `upload.workbook_empty`, `upload.workbook_too_large`, 400). The run gets `upload` plus `content` (the CSV) when it fits the data limit, as for a CSV file.
   - **Email inbox** accepts `XLSX` as an attachment type too (it shares the type list), but its runs carry attachment references only, as for CSV attachments. Reading an attachment's rows is not built.
2. **What a cell becomes.**
   - Text as it is. Rich text runs are joined, and phonetic hints are left out.
   - Numbers in plain invariant notation with at most 15 significant digits, as Excel shows them (`0.1 + 0.2` reads `0.3`). Percent and currency formats are not applied: `15%` reads `0.15`.
   - A number in a date or time format: `yyyy-mm-dd`, `yyyy-mm-ddTHH:mm:ss`, or `HH:mm:ss` for a time alone. Both the 1900 and 1904 date systems are handled, and so is Excel's non-existent 29 February 1900.
   - `TRUE` / `FALSE`. An error cell as its code (`#N/A`).
   - A formula cell as the value Excel saved. Nothing is calculated.
   - Empty rows are left out. Every row gets as many fields as the widest row, and missing cells are empty fields.
3. **Limits and safety.**
   - Header plus 10,000 rows (the Parse step's CSV limit), 256 columns and 10,000 package parts.
   - A sheet or the shared strings are capped at 64 MB unpacked, and the other parts at 8 MB. Sizes are counted while reading, not trusted from the ZIP directory, so a small file that unpacks into a huge one is refused.
   - DTDs are refused, and no external target is followed.
   - The older `.xls` format and password-protected workbooks (both compound files) are refused as `workbook.protected` with "Save it as an Excel workbook (.xlsx) without a password".
   - Messages never echo a cell's value.
   - No macros are run. No package is added.
4. **Parse gets `records`.**
   - `one` is the default and covers every step saved before: unchanged.
   - `all` writes every record as a list under `listField` (a plain name, default `rows`): `{ "rows": [ {…}, {…} ] }`. A single object is a list of one, each item must be an object (`parse.not_record` names its position), and there are at most 10,000 items. `parse.list_field` covers a bad name.
   - New palette steps get `records: "one"` and `listField: "rows"`, and the designer shows List field only for `all` (`x-showWhen`). The step's result adds `records` (the count).
   - A sheet of customers then runs as: input → Parse (every record) → For each `rows` → Generate document / Send email / Send SMS / Write to database per row.
5. **Only the first visible sheet.** Choosing a sheet by name would need a setting on three input steps and is not built.
6. **No migration, no endpoint change, no package.** The OpenAPI snapshot is unchanged: the upload types are strings.

## Verification

- `tests/Verso.UnitTests/Ingestion/ExcelWorkbookTests.cs` covers the following:
  - shared, inline and rich strings, numbers, booleans and formulas
  - date and time formats (built-in, custom, quoted text that isn't a date, elapsed time, 1904)
  - hidden sheets, quoting
  - refusals: not a workbook, `.xls` / protected, empty, DTD, too many columns or rows
  - messages that never echo a value
  - a workbook parsed end to end to a list of rows
- `RecordParserTests` covers `records: all`, a list of one, the record path, a bad list field, and the unchanged default.
- `UploadRulesTests` covers the XLSX type checks.
- `UploadServicePayloadTests` covers the run data of an uploaded workbook.
- `FolderInputTests` covers a workbook dropped in a folder and an unreadable one.
- Most test workbooks are built by hand as Excel lays them out. One is written by the Open XML SDK (already approved; used in the tests only), as a second producer. No file saved by Excel itself, LibreOffice or Google Sheets was tried.
