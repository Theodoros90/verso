# ADR 0069: Fixed-width files in the Parse step

- Status: accepted (implemented 2026-12-24, awaiting acceptance)
- Requested by the product owner on 2026-12-24. The owner asked whether the app supports fixed-width files, to process legacy and banking data files. Claude answered that it doesn't: Parse reads JSON, XML and CSV only, and Folder, SFTP and FTPS folder inputs refuse `.txt` / `.dat`. The owner then asked for this ADR, and replied "proceed" to the proposed defaults. The open questions below were left open.
- One deviation from the proposal, made while building: section 6 originally added the file's bytes as a second field, `contentBase64`, next to `content`. A marker `contentEncoding` replaced it, so the file is never carried twice. Today's TXT upload accepted only UTF-8, and the folder inputs didn't read `.txt` at all, so nothing existing depended on the old shape.

## Context

Core banking, card and clearing systems still exchange flat files where each field sits at fixed character positions. Examples are statement extracts, standing-order files, direct-debit batches and mainframe reports. Such a file usually has a header record, many detail records and a trailer record that carries a record count and a control total. The record type is told apart by a code at a fixed position. Amounts are often digits only, with implied decimals (`000001234` means 12.34), and sometimes carry the sign on the last digit (COBOL zoned decimal: `00012D` = +124, `00012M` = −124). Older files may be in a single-byte code page such as Windows-1253 or EBCDIC. Mainframe files may have no line breaks at all: every record is then exactly N characters long.

What Verso does today:

- **Parse** (`RecordParser`) reads JSON, XML and CSV. Auto-detect falls back to CSV, so a fixed-width file parsed as CSV becomes one column per line, or fails.
- **Folder input, SFTP folder input and FTPS folder input** read `.json`, `.xml`, `.csv` and `.xlsx`. Every other extension is refused (`file.unsupported_type`).
- **File upload** accepts `TXT`, and the run gets `content` with the text. That text is decoded as UTF-8, so bytes in another code page become replacement characters. It is also trimmed, which removes the leading spaces that a fixed-width first line may need.
- Parse already has an **Encoding** setting (UTF-8, Windows-1253, ISO-8859-1). For anything but UTF-8 it expects the field to hold the file's bytes as base64. None of Verso's own inputs sends that.
- The only workaround is a Transform data **Run JavaScript** rule (ADR 0048) that cuts lines with `substring`. That gives authors no layout to check, no record types, no control totals and no implied decimals, and the file's code page is already lost before the script runs.

The owner's standing instruction is to add no package without approval. .NET has everything this needs (`CodePagesEncodingProvider` includes the EBCDIC code pages).

## Decision

### 1. A new Parse format, `fixed` ("Fixed-width")

- `RecordParser.Formats` gains `fixed`. **Auto-detect never chooses it**: a fixed-width file can't be recognised reliably, so the author picks it.
- New settings, shown only for `fixed` (`x-showWhen`):
  - `layout` (multiline, at most 20,000 characters): the record layout, written as described in section 2.
  - `recordTypeAt` (optional, `start-end`): where the record-type code sits, for a layout with sections (section 2).
  - `recordLength` (optional, 1..4,000): set it for a file without line breaks, where every record is exactly this many characters long. When it is empty, a record is a line (CR LF, LF or CR).
  - `checks` (multiline, optional): the control totals, described in section 4.
- `encoding` gains **IBM037 (EBCDIC, US / international)** and **IBM875 (EBCDIC, Greek)** next to UTF-8, Windows-1253 and ISO-8859-1, for every format.
- Positions count **characters after decoding**. In single-byte code pages that is the same as bytes. In UTF-8 a Greek letter is one position, not two. Files whose producer counts UTF-8 bytes are not supported (see Open questions).

### 2. The layout

One line per field: `name = start-end | type`. Positions are 1-based and inclusive. `name = start` is a one-character field. Blank lines and lines starting with `#` are ignored.

```
# no record types: every line has this shape
account  = 1-14
name     = 15-49
amount   = 50-62 | number 2
currency = 63-65
dueDate  = 66-73 | date yyyyMMdd
```

**Record types.** The layout can also be split into sections, one per record type. The setting `recordTypeAt` (`start-end`, such as `1-1` or `1-2`) gives the position of the code. Each section starts with a heading:

- `[code = name]`: exactly one record with this code. It is written as an object under `name`.
- `[code = name[]]`: any number of records with this code, written as a list under `name`.

```
[H = header]
fileDate = 2-9   | date yyyyMMdd
bank     = 10-13
[D = rows[]]
account  = 2-15
amount   = 16-28 | number 2
sign     = 29
[T = trailer]
count    = 2-9   | number
total    = 10-24 | number 2
```

The example gives `{ "header": {…}, "rows": [ {…}, … ], "trailer": {…} }`. A For each on `rows` then makes one document, SMS or database row per detail record.

Rules for the layout:

- Names are plain (`^[A-Za-z_][A-Za-z0-9_]{0,63}$`) and unique within a section. Section names are unique too.
- Fields may overlap (as COBOL REDEFINES do) and need not cover the whole line. Positions can't go past 4,000.
- At most 10 sections and 100 fields per section.
- With sections, a code may appear in only one heading, and every code is as long as `recordTypeAt`.
- Without sections, the result is a list of records. The existing `records` setting applies as for CSV: `one` needs exactly one record, and `all` writes them under `listField`. With sections, the result is always one object, so `records: all` together with sections is a layout error.
- A bad layout gives `parse.layout` with the layout line number. It is checked when the workflow is published (the graph validator calls the same layout parser) and again when the step runs.

### 3. Field types

- **`text`** (the default): spaces at both ends removed. `text keep` keeps them as they are.
- **`number`**: digits with an optional `+` or `-` at the start or end, an optional decimal point, and padding spaces. Leading zeros are allowed. An all-blank field becomes `null`. `number N` (0..9) means N implied decimals: `000001234` with `number 2` reads 12.34. An explicit decimal point inside a field that has implied decimals is an error. The value is a JSON number, exact up to 28 significant digits (`decimal`).
- **`zoned N`**: COBOL signed zoned decimal. Digits, with the last character carrying the sign: `{`, `A`..`I` are +0..+9, `}`, `J`..`R` are −0..−9, and a plain digit is positive. N gives the implied decimals, as for `number`. With an EBCDIC encoding these characters are what the code page gives after decoding, so the same rule applies.
- **`date P`**, with P from a fixed list: `yyyyMMdd`, `ddMMyyyy`, `MMddyyyy`, `yyMMdd`, `ddMMyy`, `yyyy-MM-dd`, `dd/MM/yyyy`, `dd.MM.yyyy`. The result is `yyyy-mm-dd`, which Verso's date filters read. Two-digit years mean 2000–2069 or 1970–1999. All blanks or all zeros become `null`. An impossible date is an error.
- **Not supported:** packed decimal (COMP-3), binary (COMP), and any other binary field. These need byte-level reading of the undecoded file. See Open questions.

A value its type can't read fails the whole file: `parse.fixed_value`, "Line 12, field 'amount' (positions 16–28) isn't a number". The message never contains the value. Banking files are all or nothing, so Verso doesn't skip bad rows.

### 4. Lines and records

- Before reading, only a byte-order mark, an end-of-file mark (`0x1A`) and blank lines at the start and end are removed. Spaces inside lines are kept. For `fixed`, Parse no longer trims the whole text.
- A line shorter than a field's end is read as if padded with spaces. Many tools strip trailing spaces, and a field that is then blank becomes empty text or `null`. Characters past the last field are ignored.
- With `recordLength`, line breaks are not record separators. The text length must be a multiple of the record length (`parse.record_length`). A single trailing line break is tolerated.
- With sections:
  - a line whose code matches no heading fails as `parse.unknown_record` (line number only);
  - a single-record section that is missing or repeated fails as `parse.record_count` ("The file must have one 'trailer' record (code T); it has 2").
  - The order of records is not enforced. A file with its trailer first is still read.
- Each list holds at most 10,000 records, the same limit as CSV (`parse.too_large`). The whole file must still fit within the run data limit, as every input's content does today.

### 5. Control totals (`checks`)

One check per line, comparing a single value with a list:

- `trailer.count = count rows`: the number of records in the list.
- `trailer.total = sum rows.amount`: the exact decimal sum of a numeric field. `null` counts as 0.
- `trailer.total = sum rows.amount where sign = C`: only records whose text field equals the given text. Use this to total credits and debits separately.

Paths name a single-record section's field on the left and a list section's field on the right. A check that names an unknown section or field, or a non-numeric field, is a `parse.layout` error at publish. A check that doesn't hold fails the file with `parse.check_failed`, "The count of 'rows' doesn't match 'trailer.count'". The message gives no values, because a control total is customer data in aggregate.

A failure is handled as every Parse issue is today: the step's `failed` port, or a Rejected run when that port is unconnected.

### 6. Inputs read `.txt` and `.dat` files

- **Folder input, SFTP folder input and FTPS folder input** read `.txt` and `.dat` files. **File upload** gets a new accepted type `DAT` (`.dat`, `text/plain`).
- **Upload check for `TXT` and `DAT`.** A flat file has no signature, and it may be in a legacy code page, so these two types no longer need to be UTF-8. They are refused (`upload.content_mismatch`, as before) only when they hold a NUL byte or start like another known kind of file: PDF, PNG, JPG, TIFF, a ZIP (such as `.xlsx`), or a compound file (such as `.xls`).
- **Run data** (`Verso.Application.Ingestion.FlatTextFile`), for `.txt` / `.dat` files only. The text is passed on untrimmed: only a UTF-8 byte-order mark is removed.
  - **Valid UTF-8:** `{ "content": "<text>", "contentEncoding": "utf-8" }`.
  - **Anything else:** `{ "content": "<the bytes as base64>", "contentEncoding": "base64" }`.
  - File upload also adds `upload`, as today.
  - A file holding only spaces, tabs, line breaks or end-of-file marks is `file.empty`.
- **How Parse reads the marker.** It applies only when the step's source is the default `content` and the data has `contentEncoding`:
  - `base64`: the bytes are read in the chosen Encoding. UTF-8 chosen fails with `parse.encoding`, "The file isn't UTF-8 text; choose its code page in Encoding".
  - `utf-8` with a single-byte code page chosen: the text's UTF-8 bytes (the file's exact bytes) are read in that code page. An ASCII-only file therefore reads the same whichever code page the author chose.
  - Without the marker, Parse works as before: UTF-8 means text, anything else means base64.
- **Size.** The base64 is a third longer than the file and counts towards the run data limit. When it doesn't fit, the run is refused as any oversized data is today. For File upload, the run gets the reference only.
- **Email inbox** accepts `DAT` as an attachment type (it shares the type list). Its runs carry references only, as for CSV attachments.
- `.txt` and `.dat` files are passed on as text whatever their layout. Parse decides how to read them, as it does for `.csv`.

### 7. What does not change

No migration, no endpoint change and no package. The OpenAPI snapshot is unchanged: upload types and step settings are strings. Messages never echo a field's value. With sections, the Parse result adds `sections` (each section's record count) and still holds no content. The designer form is schema-driven: the four new settings appear only for Fixed-width, the Layout and Control totals boxes describe the syntax, and there is no new editor. No frontend code changed. The step keeps its title "Parse JSON / XML / CSV"; its description mentions fixed-width.

## Consequences

- A bank's flat files can drive the same workflows as CSV and Excel. Example: SFTP folder input → Parse (Fixed-width, with checks) → For each `rows` → Generate PDF / Send email / Write to database. A file whose totals don't add up is Rejected before any document is made.
- Authors must type the layout from the file's specification. Verso cannot guess it.
- One bad value rejects the whole file. A partner who wants bad rows skipped must fix the file. This is deliberate.
- A non-UTF-8 `.txt` / `.dat` file travels as base64, so the largest such file is about three quarters of the run data limit (about 750 KB of the 1,000,000 characters). Folder input's own default file limit, 1 MB, is lower than that anyway.
- A `.txt` upload in a legacy code page, refused until now, is accepted.

## Alternatives considered

- **Run JavaScript only (no change):** no code page, no layout check, no control totals, and every author writes their own slicing. Rejected.
- **A separate "Parse fixed-width" step:** it would duplicate Parse's encoding, record and list handling. A new format on the existing step keeps one place for that.
- **A JSON layout editor (a table of fields) instead of text lines:** clearer for some authors, but it needs a new frontend widget. Text lines follow the pattern of Generate Excel's columns and Run command's parameters. A table editor can come later on the same stored format.
- **A COBOL copybook import:** it would read layouts directly from the mainframe's definitions. That is useful, but it means a copybook parser (PIC clauses, OCCURS, REDEFINES), which is a bigger job. See Open questions.

## Open questions for the owner

1. Are packed-decimal (COMP-3) or binary fields needed? They need byte-level reading of the file. That fits the design, with a `packed N` type read from the undecoded bytes, but it doesn't work in UTF-8.
2. Are there files whose producer counts positions in UTF-8 bytes rather than characters?
3. Is 10,000 detail records per file enough? Clearing and direct-debit batches can be larger, and raising the limit touches the run data limit too.
4. Should a COBOL copybook import be planned later?
5. Should a run make one document per detail record (For each, as above), or should the file itself start one run per record, as the Database query input does per row? Not proposed here.

## Verification

- `tests/Verso.UnitTests/Executions/RecordParserFixedWidthTests.cs` (60 tests) covers:
  - layout parsing and its problems, each naming its line and setting: positions, types, date patterns, implied decimals, duplicate names and codes, headings, empty sections, fields before a heading, code length, record type position with and without sections, record length
  - check problems
  - `text` / `text keep`; `number` with leading and trailing signs, implied decimals, explicit points and blanks; `zoned` with each kind of sign character; every date pattern, with two-digit years on both sides of the pivot, zeros, blanks and an impossible date
  - leading and trailing spaces kept, short lines padded, blank lines at the ends dropped
  - `recordLength` with a trailing line break, and a length that doesn't divide
  - unknown codes, a missing single record, the trailer first
  - `records: one` / `all`
  - checks that hold and that fail, with `where`
  - the 10,000-record limit
  - Windows-1253 from the input's base64, UTF-8 refused for base64, an ASCII text file read as Windows-1253, IBM037 and IBM875
  - messages that never contain a value
  - the sample file `tests/fixtures/uploads/standing-orders.dat` with the layout of [docs/samples/fixed-width-standing-orders.md](../samples/fixed-width-standing-orders.md)
  - Auto-detect never choosing fixed-width
- `tests/Verso.UnitTests/Workflows/ParseFixedWidthNodeTests.cs` covers the defaults, which are valid; a missing or bad layout as a `config.invalid` error on the setting with its line; and no layout check for other formats.
- `UploadRulesTests` covers `TXT` / `DAT` in Windows-1253 accepted, and NUL, PDF, ZIP and TIFF content refused.
- `tests/Verso.Api.Tests/FlatTextFileInputTests.cs` covers SFTP / FTPS `DataOf` (untrimmed UTF-8 text with a BOM removed, a code-page file as base64, a blank file `file.empty`) and the File upload payload for `TXT` / `DAT`, including over the data limit.
- `FolderInputTests` covers a `.txt` and a `.DAT` file dropped in a folder (untrimmed text, base64) and a blank one.
- `ExecutionParseTests` runs two real runs through the engine. A Windows-1253 header / detail / trailer file sent as base64 is parsed into sections, its count and total checks hold, and Validate passes on the parsed dates and numbers. The same file with a wrong total ends Rejected `data.unparseable` / `parse.check_failed`, with no value in the run. The planned For each run to one document per row was not written: For each over a parsed list is already covered by ADR 0063's tests.
- Only synthetic files were tested. No real bank, card-scheme or mainframe file was tried, and no file arriving through a live SFTP or FTPS server.
