# PDF form fields and tables for Extract fields (plan, ADR 0066 to be written)

Status: part A (form fields) built 2026-12-23 as ADR 0066 (owner: "a first"); part B (tables) built the same day as ADR 0067, revised: layout-preserving text plus a list field type instead of the table detector described below (owner: "proceed"). Owner asked 2026-12-23 ("the app can PDF extract text, tables and form fields?", then "yes" to a plan).

## Today
`IPdfTextReader.Read(pdf, maxPages)` (Verso.Rendering, pure contract) -> `PdfPigTextReader` (Verso.Rendering.PdfCombine, Worker only) returns flat text via `ContentOrderTextExtractor`. `AiExtractService.ReadText` calls it for `.pdf`; the text goes to ONE chat-completions POST (Extract fields, ADR 0027; Classify, ADR 0028). Tables come out as flat lines. AcroForm values are not read. No OCR.

## Goal
1. Fillable-PDF field values (AcroForm) reach the Extract fields step.
2. Tables in the text layer reach the model as rows and columns, not jumbled lines.
No OCR, no new package, no new endpoint, no migration.

## Design

### A. Form fields (small, low risk)
- Extend the contract: `PdfText` gains `IReadOnlyList<PdfFormField> FormFields` (name, value; text, checkbox, radio, choice only; never signature or button fields; value capped at 1,000 characters, at most 200 fields).
- `PdfPigTextReader`: `document.TryGetForm(out var form)`, then `form.GetFields()`; read the value only (`GetFieldValue` style API of PdfPig 0.1.16, to be confirmed against the package: if 0.1.16 lacks it, STOP and ask, do not bump the version). No script, action or link is followed (keeps the current reader promise).
- `ReadText` appends a block after the page text: `[Form fields]` then `name: value` lines. Counts toward the existing 30,000-character cap (fields first when over the cap, since they are short and exact).
- The existing "text must occur in the document" check must treat form field values as part of the document text, otherwise correct values are refused. Test this explicitly.
- A PDF with form fields and no page text is no longer `NoText`.

### B. Tables (medium; own code, same pattern as ADR 0063 / 0065)
- PdfPig has no table extractor in 0.1.16. Write a small one in `Verso.Rendering.PdfCombine` from word positions: group words into lines by baseline, find column boundaries from consistent x-gaps across at least 3 consecutive lines, emit a block of tab-separated rows under `[Table]`. Ruled tables only if the heuristic is clean; otherwise leave the flat text (never guess a table).
- Output is the same text string, so the model request, answer schema and checks do not change. Limits: 20 tables, 200 rows, 20 columns per page-table, within the 30,000-character cap.
- Honest limitation to record in the ADR: a heuristic, not a layout engine. Merged cells, rotated text and multi-page tables are not handled.
- Optional later (not in this plan): a "list of rows" output field type for Extract fields. Needs an answer-schema change, so a separate decision.

## Tasks (TDD, each ends with a build and tests)
1. ADR 0066 (decision, limits, privacy: values are document content, never logged, `PdfText.ToString` stays redacted). Update CLAUDE.md line and docs/setup if needed.
2. Test PDFs: generate a fillable PDF and a table PDF with PDFsharp / the existing renderer in the unit-test project (synthetic data only, `tests/fixtures`).
3. Contract + `PdfPigTextReader` form fields; unit tests in `PdfPigTextReaderTests` (text field, checkbox, empty field, field-only PDF, 200-field cap, encrypted file stays `Unreadable`).
4. `AiExtractService.ReadText` appends the block; extend the value check; tests in `AiExtractServiceTests` and `ExtractFieldsExecutionTests` (fake model returns a form value, accepted; a value not in the file, refused).
5. Table detector + tests (clean 3-column table, table with a missing cell, plain paragraphs stay untouched, no false table from two-column prose).
6. Designer help text for Extract fields (what is read now); frontend tests only if the schema text changes.
7. Verify: `dotnet build Verso.slnx`, `dotnet test Verso.slnx -m:1`, `npm run typecheck; npm test; npm run build`. No OpenAPI change expected (a test confirms).

## Order and size
A first (about a third of the work, shippable alone), then B. Classify document gets both for free (shared reader).

## Open questions for the owner
- Do you want A and B together, or A first?
- For tables, is a heuristic acceptable, or do you need exact rows (then an "list of rows" output field and a model-side check, a bigger change)?
- Are your real PDFs fillable forms with typed values, or scans? Scans need OCR, which this plan does not cover.
