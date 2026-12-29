# ADR 0067: Tables in documents: layout-preserving PDF text, and list fields in Extract fields

- Status: accepted (implemented 2026-12-23); **accepted by the owner 2026-12-29**.
- Requested by the product owner on 2026-12-23: after [ADR 0066](0066-pdf-form-fields.md) (form fields), "what is best approach?" for tables; recommended (1) keep the page's column layout in the text the model reads and (2) a `list` field type in Extract fields, instead of a table detector; the owner answered "proceed". Plan: [docs/superpowers/plans/2026-12-23-pdf-tables-and-form-fields.md](../superpowers/plans/2026-12-23-pdf-tables-and-form-fields.md) (part B, revised).
- Builds on [ADR 0027](0027-extract-fields-step.md) (Extract fields), [ADR 0028](0028-classify-document-step.md) (Classify document, same reader) and [ADR 0029](0029-human-review-step.md) (Human review).

## Context

The PDF reader joined each page's words in content order, so a table's columns ran together ("Account fee 1 12.50 12.50 Wire transfer 3 8.00 24.00") and the model had to guess which number belonged where. Extract fields could only return single values, so a statement's or invoice's lines could not become data that a For each, Generate Excel or Add rows to Excel step can use. A table detector (finding ruled or aligned regions and cutting them into cells) was considered and rejected: it is fragile with merged cells, missing rules and tables split across pages, it can invent a table out of two-column prose, and the model still reads its output.

## Decision

### 1. Layout-preserving page text

`PdfPigTextReader` writes each page from its words' positions (PdfPig's `GetWords`, no new package) instead of `ContentOrderTextExtractor`:
- words are grouped into lines by their baseline (within 0.4 of the page's median font size), lines top to bottom, words left to right;
- a word is placed at the column its left edge falls on, counted in the page's median character width from the leftmost word; words closer than 1.5 character widths are joined by one space, wider gaps are padded to the word's column (at least two spaces), so table columns line up;
- a blank line where the gap between two baselines is more than 2.2 font sizes (table rows are often about twice the font size apart); trailing spaces dropped; a line is at most 300 columns wide (beyond that words are joined by one space).

Consequences: tables read as aligned columns; two-column prose reads across both columns line by line (both columns' text is still there); more spaces count against the 30,000-character limit. Verso's `not_in_document` check collapses runs of white space, so it is unaffected.

### 2. List fields in Extract fields

A field line may declare a list of rows with up to 20 columns, each `name: text | number | date` with an optional `required` (the cell must be filled in every row); `required` after the parenthesis means the list must have at least one row:

```
lines: list(description: text required, quantity: number, amount: number required) required
```

- At most **5** list fields per step, 1..**20** columns each, column names as field names and unique within the list; checked at save, publish and run time (`extract.bad_fields`). Columns cannot be lists.
- The system message describes each list ("one object per row of the table, in the document's order; an empty list when there are none"); the answer schema gives a list as `array | null` of objects with exactly its columns (`additionalProperties: false`, every column `string|null` or `number|null`). With a list the request's `max_tokens` is **8,192** (2,048 otherwise).
- Verso checks every cell as it checks a single value (text must occur in the document, numbers, dates). A cell that fails is null with an issue named `lines[2].amount` (row index from 0) whose message gives the row number from 1; a required cell that is empty is `missing`; a row that is not an object is `not_a_row` (all its cells null). At most **20** issues per list, then one `more_issues` issue with the count. Not a list: `not_a_list`; more than **200** rows: `too_many_rows` (the list is null). Any issue sends the run down `needs-review`, as before.
- The accepted list is merged into the data under the result name like any other field (`extracted.lines` is a list of objects), so a For each or the Excel steps can use it.

### 3. Human review of lists

A Human review now also shows a list of rows under its field: a list of at most **200** objects whose values are plain (at most 20 per row) counts as one of the 50 values and is shown as a table whose cells the reviewer corrects with the same type rules. Rows cannot be added or removed; a corrected list must have the same number of rows (`values.<field>` problem otherwise) and only shown cells can be sent (`values.<field>[i].<column>`). Changed cells are named `lines[2].amount` in `changed` and in the audit (names only, never values). Anything else (nested lists, groups) is still `review.not_reviewable`.

### 4. Run page

The Extract fields result shows a list as a small table (at most 50 rows shown, then "and N more rows").

No endpoint, schema, migration, setting or package change; OpenAPI unchanged (step results and review values are free-form JSON).

## Consequences

- Tables in text PDFs reach the model as aligned columns, and their rows can become data. Small local models get less reliable with long tables: the cell checks and Human review are the safeguard, and 200 rows is the cap.
- The layout heuristic is not a layout engine: rotated text, overlapping text and multi-page tables are not handled specially (a table split across pages comes back as rows from each page in order, which is usually what a list wants).
- Not verified against PDFs produced by real bank systems or against a live model; tests use hand-built synthetic PDFs and fake models.
