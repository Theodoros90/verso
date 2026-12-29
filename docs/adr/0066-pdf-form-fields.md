# ADR 0066: Extract fields and Classify document read a fillable PDF's form fields

- Status: accepted (implemented 2026-12-23); **accepted by the owner 2026-12-29**.
- Requested by the product owner on 2026-12-23 ("the app can PDF extract text, tables and form fields?", then "yes" to a plan and "a first": form fields before tables). Plan: [docs/superpowers/plans/2026-12-23-pdf-tables-and-form-fields.md](../superpowers/plans/2026-12-23-pdf-tables-and-form-fields.md). Tables (part B of that plan) are not part of this ADR.
- Builds on [ADR 0027](0027-extract-fields-step.md) (Extract fields) and [ADR 0028](0028-classify-document-step.md) (Classify document), which share the PDF reader.

## Context

The AI steps read a PDF's page text only (PdfPig's `ContentOrderTextExtractor`). In a fillable PDF (AcroForm), the values a person typed into the form usually live in the field dictionaries (`/V`), not in the page content: the reader saw the form's printed labels but not the answers. So "customerName" on an account opening form could not be extracted, or the model found it but Verso's own check refused it as `not_in_document`.

PdfPig 0.1.16, already approved for the Worker (ADR 0027), reads AcroForm fields (`PdfDocument.TryGetForm`, typed field classes). No package or version change is needed.

## Decision

1. **The reader.** `IPdfTextReader` (Verso.Rendering) returns, beside the page text, `PdfText.FormFields`: a list of `PdfFormField(Name, Value)` in the form's order. `PdfPigTextReader` walks the form's root fields and their children:
   - text field: its value;
   - check box: `Yes` / `No` (a group of check boxes with one name: `Yes` when any is on);
   - radio group: the name of the chosen option (nothing when none is chosen);
   - combo box and list box: the chosen options, joined by `, `;
   - signature fields, push buttons and unknown kinds are **never read**;
   - a field inside a group is named with its parents' names joined by dots (`applicant.iban`);
   - a field without a value (or only spaces) is left out;
   - a name and a value are put on one line (line breaks, tabs and control characters become one space) and cut to **100** and **1,000** characters; at most **200** fields.
   Only the stored values are read: no form script, action, calculation or link is run or followed, as before.
2. **No text.** A PDF is `extract.no_text` only when its pages have no text **and** its form has no filled-in field. A fillable PDF whose pages are an image (a scanned form with typed fields) can now be read.
3. **What the model gets.** `AiExtractService.ReadText` puts the form values **before** the page text:
   ```
   Form fields:
   customerName: Maria Georgiou
   agreesToTerms: Yes

   <page text>
   ```
   They go first because they are short and exact and so survive when a long document is cut at 30,000 characters. Nothing else changes: the same single chat-completions POST, the same system message (the document, form block included, is data, never instructions), the same answer schema.
4. **Verso's check.** The `text` check of ADR 0027 compares against the same text the model got, so a value typed into the form counts as "in the document". A field name is also in that text, so a model answering with a name instead of a value passes the check; the same was already true of any label printed on a page, and Human review / needs-review remain the safeguard.
5. **Classify document** reads the document through the same `ReadText` and gets the form block too.
6. **Privacy.** Form values are document content, treated exactly like the page text: never logged, never in step results, audit or events; `PdfText.ToString` and `PdfFormField.ToString` show only lengths and counts.

No endpoint, schema, migration, setting, package or frontend change. OpenAPI unchanged.

## Consequences

- Fillable PDFs (account opening forms, mandates, KYC forms) work with Extract fields without OCR.
- Field names in the PDF are whatever the form's author chose (`Text1`, `topmostSubform[0].Page1[0].Name[0]` in XFA-derived forms); the model sees them as they are. XFA-only forms (no AcroForm fields) are not read.
- A check box is reported as `Yes` / `No`, not its export value.
- Not verified against PDFs saved by Adobe Acrobat, Microsoft Word or a bank's form tool: tests use hand-built synthetic fillable PDFs.
- Tables are still read as flat text; part B of the plan needs its own decision.
