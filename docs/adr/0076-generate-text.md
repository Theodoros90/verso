# ADR 0076: Generate text step (a plain text file from a template, with repeated lines and fixed-width fields)

- Status: accepted (2026-12-24). The owner answered "proceed with best approach": the defaults below stand (`decimals` and `implied` never round, the new filters in this step only, no zoned decimal output, Write metadata file unchanged). Built the same day; see the implementation notes at the end. Open questions 2 to 8 stay open.
- Requested by the product owner on 2026-12-24. The owner asked whether the app supports plain text (TXT) output. Claude answered that it does only in part:
  - Write metadata file (ADR 0046 addendum 1) writes a plain text file, but with fixed lines only. It is UTF-8 only, at most 256 KB, and goes straight to SFTP or a folder, never as the run's document.
  - Draft text (ADR 0030) writes a short text into the run's data, not a file.
  - Generate CSV (ADR 0075) writes text, but always as CSV.
  The owner then asked for this ADR.
- New package: none. Migration: none. Endpoint change: none (the document download lists `text/plain` among its content types, outside the OpenAPI snapshot, as for the other Generate steps). OpenAPI snapshot unchanged.

## Context

Plain text files are still how many systems and people take a run's output:

- **Reports and statements as `.txt`** for archives, mainframe-style print and people who read them in any editor.
- **Print-house and mailing files.** Each letter's lines are separated by a code line.
- **Legacy and mainframe imports in fixed width.** A header record, one detail record per item and a trailer with a count and a total. Amounts are padded with zeros and carry implied decimals. The encoding is a single-byte code page, sometimes EBCDIC with no line breaks. ADR 0069 made Verso **read** such files. ADR 0075 left **writing** them as its open question 8.
- **SMS and letter batches, trigger files with content, simple exports** that are not CSV.

All of them need the same three things:
1. Lines repeated for each item of a list.
2. Values placed at a fixed width, padded or aligned.
3. The receiver's line ends and encoding.

Write metadata file has none of these, and its file is not a document of the run.

## Decision

### 1. A new step, `generate-text`

Palette name **Generate text**, Document group, ports `success` / `failed`, like the other Generate steps. It fills the author's template from the run's data and stores the file as the run's **current document** (a new `Document.TextContentType` = `text/plain`).

- **These steps take it:** Folder output, Upload to SFTP, Send email (as an attachment), Deliver via API (`document` body), Archive (stored, Download only), and Assemble document pack `zip`. Write metadata file's `verso.document.*` values describe it.
- **These steps refuse or skip it, through their existing content-type checks:** Print queue, Request e-signature, Protect PDF, Combine PDFs, and Assemble document pack `pdf`.

Inside a For each it makes one file per item. On "After all items" (ADR 0061) it makes one file for the whole run. It runs for real in test runs. Write metadata file is **not changed**.

### 2. Settings

| Setting | Rule |
|---|---|
| `text` | The template (section 3), at most 64 KB |
| `lineEnd` | `crlf` (the default), `lf`, or `none` (records written one after another, for mainframe files; needs `recordLength`) |
| `recordLength` | Optional, 1..4,000. Every line of the finished file must be exactly this many characters (`text.record_length` otherwise). With `none` it is required |
| `encoding` | `utf-8` (the default), `utf-8-bom`, `windows-1253`, `iso-8859-1`, `ibm037`, `ibm875` (the code pages of ADR 0069). A character the encoding can't hold is a data fault, never replaced |
| `overflow` | `refuse` (the default): a value longer than its width is a data fault. `cut`: text cut to its width. **Numbers are never cut** |
| `fileName` | A file-name pattern ending `.txt` (the default), `.dat` or `.prn`. Empty gives `document.txt` |

### 3. The template

The author types the file as it should look. Three kinds of content:

- **Literal text,** written as typed. Line ends in the template are replaced by the chosen `lineEnd`, and a final line end is written after the last line, except with `none`.
- **Pieces,** `{{path}}` or `{{path | filter | filter}}`, anywhere in a line.
- **Block lines,** each **alone on its line** (spaces around it allowed). The block line itself is never written:

```
H{{batch.id | left:10}}{{batch.date | date:yyyymmdd}}
{{#each payments as p}}
D{{verso.position | zeros:6}}{{p.reference | left:16}}{{p.amount | implied:2 | zeros:12}}{{p.currency}}
{{#if p.remittance}}
R{{p.remittance | left:35}}
{{/if}}
{{/each}}
T{{payments | count | zeros:6}}{{payments | sum:amount | implied:2 | zeros:15}}
```

- **`{{#each path as name}}` … `{{/each}}`** repeats the lines between them once per item of the list at `path`. `as name` is optional (default `item`, letters and digits, not `verso`, not a name already used by an outer block). `{{verso.position}}` is the item's 1-based number in the innermost `each`. An empty list writes nothing. A missing path or a value that isn't a list is a data fault (`text.list_invalid`). Blocks nest **3 deep**.
- **`{{#if path}}` … `{{else}}` … `{{/if}}`** writes the first part when the value at `path` is present and not null, empty text or an empty list, otherwise the `{{else}}` part (optional). Only "filled" is tested, as in the XML and JSON steps.
- There are at most **20** blocks per template. An unclosed, stray or crossed block is a design-time error (`text.block_invalid`), with its line.

**Why line blocks here and not in XML or JSON.** ADR 0073 and 0074 refused text block markers because a block could cut through the document's structure. Plain text has no structure beyond lines, and a block always repeats whole lines, so that risk doesn't exist.

**Values can't add lines.** A value holding a line break (CR or LF), or another control character except tab, is a data fault (`text.character_invalid`). So every line of the file comes from a line of the template.

### 4. Filters

A piece's filters are applied left to right. A value that doesn't suit a filter is a data fault (`text.value_invalid`), naming the filter, never the value.

**Formatting for people.** These are the existing filters of the template designer and Build text (`Verso.Rendering.Binding.Filters`), in the workflow version's **format set** (ADR 0049 / 0053), frozen at publish as for file names and email text: `date`, `time`, `datetime`, `money`, `number`, `upper`, `lower`, `year`, `month`, `day`.

**Fixed forms for machines.** These are new; all are invariant and none follows the format set:

| Filter | Does |
|---|---|
| `date:FORM` | A `yyyy-mm-dd` value written as `yyyymmdd`, `yyyy-mm-dd`, `dd/mm/yyyy`, `mm/dd/yyyy`, `dd.mm.yyyy`, `ddmmyy` or `yymmdd` |
| `decimals:N` | A number written with exactly N decimals (0..9), zeros added. A value with more decimals is a fault: **never rounded** (open question 2) |
| `implied:N` | A number written with N implied decimals and no point (`12.5` with 2 → `1250`). More decimals than N is a fault. A negative number keeps its `-` |
| `left:N` / `right:N` / `center:N` | Padded with spaces to N characters (1..4,000), text to the left, right or middle |
| `zeros:N` | A number padded on the left with zeros to N characters. A `-` sign goes first (`-00012`) |
| `count` | The number of items of a list |
| `sum:field` | The sum of `field` over the items of a list, computed exactly in `decimal` (no rounding). An item without a number there is a fault |

- **Widths** count characters (Unicode code points), as ADR 0069 reads positions. A value longer than its width is a fault, or cut when `overflow` is `cut` and the value is text (`left`, `right`, `center`). `zeros` and the number filters never cut.
- `count` and `sum` take a list and give a number, so a trailer can carry the control totals that ADR 0069 checks on the input side. Other aggregates (minimum, maximum, average) are open question 3.

### 5. Building the file

- The template is parsed at design time and at publish (`TextDocumentTemplate` in `Verso.Application/Executions`): blocks, pieces, data paths, filters and their arguments, and reserved names. The same code runs in the designer's validator and in the Worker.
- The file is built line by line in a size-capped buffer, checked against `recordLength`, then encoded once with an exception fallback, so a file is complete or not stored. With `utf-8-bom` a single byte-order mark is written.
- **Limits:** at most **100,000** repeated items in all (`text.too_many_items`) and a file of at most **25 MB** (`text.too_large`).
- Reserved values: `verso.executionId`, `verso.workflow`, `verso.workflowVersion`, `verso.startedAt` and `verso.position` (inside `each`), as in the XML and JSON steps. `verso.document.*` is refused, because the step makes the document.

### 6. Failures

- The `failed` output is only for what the **data** can't make: `text.value_missing`, `text.value_not_scalar`, `text.value_invalid` (a filter that doesn't suit the value), `text.value_too_long` (longer than its width with `refuse`, or a number that doesn't fit), `text.list_invalid`, `text.character_invalid`, `text.record_length`, `text.too_many_items`, `text.too_large`.
  - Unconnected, the run ends Rejected with `document.data_incomplete`.
  - At most 20 issues, then `text.more_issues`.
  - Messages name the template line, the item number in each enclosing block and the data path, **never a value**.
- Storage failures are technical and retried. The step changes nothing outside Verso (not in `NodeCatalog.ChangesOutsideWorld`), and the same data gives the same bytes.
- **Design-time errors:** `text.template_invalid`, `text.block_invalid`, `text.filter_unknown`, `text.filter_invalid` (a missing or bad argument, such as `left:0` or `date:yyyy`), `text.reserved_unknown`, and `config.invalid` for `lineEnd` `none` without `recordLength`.

### 7. What is kept, logged and audited

- The document holds run data by design. It follows the existing retention, access and `DocumentDownloaded` rules.
- The step result holds `{ documentId, fileName, sizeBytes, sha256, lines, items, encoding, warnings }`, never a value. Logs hold codes, counts and sizes only.
- The publish audit adds `textFiles`: for each step, the template text, the line end, the record length and the encoding.

### 8. Designer

- A palette entry under Document (Generate text).
- The schema-driven form: the template box (monospaced), line ends, record length, encoding, overflow and file name.
- The help under the template lists the block lines, the filters and the reserved values. A column ruler over the template box is open question 5.
- A Test run shows the made document through the existing download.

### 9. Layering

- `TextDocumentTemplate` (parse, check, write) in `Verso.Application/Executions`, using the existing `Filters` for the people formats and `CodePagesEncodingProvider` for the code pages, as ADR 0069 and 0075 do.
- `GenerateTextAsync` in the engine, storing through `IDocumentStore`.
- No new project or package, no migration, no endpoint change.

### 10. Tests

- `GenerateTextTests`:
  - Blocks: `each` with and without `as`, nested 3 deep and the 4th refused, empty lists, `if` / `else`, blocks never written, unclosed, stray and crossed blocks.
  - Pieces and filter chains: every new filter with its edge cases (`decimals` and `implied` refusing extra decimals, `zeros` with a sign, widths in code points, `overflow` both ways, numbers never cut), `count` and `sum` with exact decimals, the format-set filters with a format set.
  - Values with line breaks refused, every line end, `recordLength` checked.
  - Each encoding, with a character it can't hold, and EBCDIC bytes checked against `IBM037`.
  - The limits.
  - In every case, no message repeats a value.
- A **round trip:** a fixed-width file written by Generate text is read back by the Parse step's `fixed` layout (ADR 0069), with its `count` and `sum` checks passing.
- `GenerateTextExecutionTests`: a real run through Folder output and Archive, the `failed` port and Rejected when unconnected, a run made again giving the same bytes once, a test run, the publish audit.
- Not verifiable here: acceptance of a file by a real mainframe, print house or legacy loader.

## Alternatives considered

- **Repeated lines in Write metadata file's plain text.** That file is still not a document of the run, and it is capped at 256 KB. A trigger file and a data file are different jobs.
- **A fixed-width layout setting (the mirror of ADR 0069's `layout`)** instead of a template. It is tidier for a pure fixed-width file. But it can't write the reports, letters and mixed files above, and the template with `left` / `right` / `zeros` / `implied` covers fixed width too. A layout-driven writer can come later if authors find the template hard for wide records (open question 4).
- **Liquid, Handlebars or Scriban.** Each is a template language with its own engine and package, logic and loops well beyond lines, and it falls under the rule against scripting engines. The block lines here are the minimum: whole lines, a list and "filled".
- **The template designer's layout.** It lays out pages for PDF, Word and HTML, not character positions in a text file.

## Consequences

- Verso can produce plain text documents, from a readable report to a mainframe fixed-width file with a header, details and a control trailer. Every output step handles them, and Verso can read such a file back (ADR 0069).
- Authors write `count` and `sum` in the file, so a trailer's totals come from the same data as its detail lines.
- `decimals` and `implied` never round. Data with more decimals than the file allows is refused, and rounding is done on purpose in an earlier Transform data step.
- Files of up to 25 MB are built in memory in the Worker, one at a time per step execution.

## Open questions for the owner

1. **Accept the shape?** A Generate text step with whole-line `each` / `if` blocks and fixed-width filters, with Write metadata file unchanged.
2. **Rounding in `decimals`?** Today a value with more decimals than allowed is refused. Should `decimals:N` round, and if so how (half away from zero, or half to even, the banker's rounding)?
3. **More aggregates?** `min`, `max`, `avg` over a list; `count` with a condition (`count:status=paid`).
4. **A fixed-width layout mode?** The mirror of ADR 0069's `name = start-end | type` lines, with record types, as an alternative to the template for wide records.
5. **A column ruler** in the designer's template box, showing positions for fixed-width lines.
6. **Zoned decimal output** (`zoned:N`, COBOL signed zoned, the mirror of ADR 0069) and packed decimal for mainframe receivers.
7. **The same filters for Generate XML, Generate JSON and Generate CSV?** `decimals`, `implied`, `date:FORM`, `count` and `sum` would answer ADR 0073's open question 2 and ADR 0074's open question 3 for all steps at once.
8. **Do you have a target file?** A real receiver's layout (a print house, a mainframe import) would confirm the defaults above.

## Implementation notes (2026-12-24)

Built as decided, with no package, no migration and no endpoint change. The OpenAPI snapshot is unchanged (checked by its test): `text/plain` was added to the document download's extra content types and to the browser's download `Accept` header. The step is `generate-text` (`GenerateTextStep` and `TextDocumentTemplate` in `Verso.Application/Executions/GenerateTextStep.cs`; `GenerateTextAsync` in the engine; a `FileText` icon in the designer; placed between Generate CSV and Generate JSON in the palette). Deviations and details:

- **Lines are checked one by one** against `recordLength` and the encoding (an encoder with an exception fallback), then the whole text is encoded once. So an issue names the template line and the item, never a value. UTF-8 holds every character.
- **A template literal the encoding can't hold is found at design time** (`config.invalid` on `text`, naming the line), not only when a run reaches it.
- **A final line end in the template ends the last line; it doesn't add an empty one.** With `none`, no line end is written at all.
- **Numbers keep their own digits.** A JSON number is written as the data has it. `decimals`, `implied` and `sum` work in `decimal`, so no binary rounding happens; `implied` of a negative number keeps its `-`, and `zeros:N` puts the `-` first and counts it in N.
- **`verso.workflowVersion` counts as a number** (so `zeros` takes it); the other reserved values are text.
- **`{{#if}}` on a list** is filled when the list has items. On a number or `false` it is filled (only "present" is tested, as in the XML and JSON steps).
- **Issues** carry `code`, `message`, `field` (the data path, or `text` for a line), `line` (the template line) and `items` (the item numbers of the enclosing `each` blocks, outermost first). At most 20, then `text.more_issues`.
- **Tests.** `GenerateTextTests` (blocks, every filter and its edge cases, overflow both ways, line ends and record length, UTF-8 with a byte-order mark, Windows-1253, ISO-8859-1 refusing Greek, IBM037 bytes checked, IBM875 Greek, the item limit, the issue limit, design-time checks, no values in messages, and a round trip: a header / details / trailer file read back by the Parse step's `fixed` layout with its `count` and `sum` checks) and `GenerateTextExecutionTests` (6 engine tests: a real fixed-width run in ISO-8859-1 through Folder output and Archive, a value too long rejecting the run without echoing it, a run made again, the publish audit, refused settings, a test run). The 25 MB limit is not tested with a real 25 MB file. Not tried: a real mainframe, print house or legacy loader.
