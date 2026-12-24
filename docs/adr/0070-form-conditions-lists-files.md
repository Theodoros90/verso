# ADR 0070: Form fields shown on a condition, repeating sections and file fields

- Status: accepted (implemented 2026-12-24, awaiting acceptance).
- Requested by the product owner on 2026-12-24 (question "is the app support? Manual Input — Retrieve data from configurable forms", then "yes proceed" choosing all four extensions: conditional fields, repeating sections, file fields and a public customer form; the public form is ADR 0071).
- Extends ADR 0043 (Form submission for signed-in staff). Reuses the File upload checks and database staging of ADR 0023 and the comparison rules of ADR 0062. No external integration, no new package. One migration (`FormFileUploads`), one new endpoint, one API contract change (`FormRunFieldDto`).

## Context

The Form submission step of ADR 0043 is a flat list of up to 20 questions. Bank forms often:
- ask a question only after an earlier answer ("Reason" only when "Urgent" is yes),
- repeat a group of questions (several account holders, several beneficiaries),
- need a file (a scanned ID, a signed mandate).

## Decision

### 1. Show when (conditional fields)

Every field may have a condition on **one earlier field**: `showField` (that field's data path), `showOp` and `showValue`.
- `showOp`: `filled`, `empty`, `equals`, `not-equals`, `greater`, `less` (the ADR 0062 operators; no groups: one rule per field).
- A yes / no answer compares as `true` / `false`.
- The comparison is ADR 0062's `ShowConditions` (numbers as numbers, `yyyy-mm-dd` as dates, other text ignoring capitals), so the dialog's mirror and the step agree.
- A field inside a repeating section may name an earlier field of the same section (compared within the same item) or a field outside any section.
- The validator refuses (`config.invalid` on `fields[i].showField`):
  - a field that isn't earlier in the list,
  - a repeating section or a file field as the condition,
  - a field of another section,
  - a missing value for a comparison.
- **A hidden field is not asked.** It isn't required, and an answer to it is an issue (`form.answer_unexpected`), so the data always matches what the person saw. The dialog leaves hidden answers out.

### 2. Repeating sections

- A new field type `list` ("Repeating section") with `min` (0..50) and `max` (1..50, at least `min`).
- A field whose `section` names a list field's path belongs to that section. Its `path` is inside each item.
- The answer is a list of objects: `holders: [{ name, share }, …]`.
- Limits:
  - at most 5 sections,
  - no section inside a section,
  - a section must come before its fields,
  - a `required` section needs at least one item (as `min` 1).
- Issues name the item: `holders[1].name`, message "'Name' (item 2 of 'Account holders') is required…".
- The form may now have **40 field rows** (was 20), sections and their fields included.

### 3. File fields (staff only)

A new field type `file` with:
- `accept`: the File upload types (PDF, XML, CSV, JSON, TXT, PNG, JPG, TIFF, XLSX, DAT); empty means PDF,
- `maxSize`: 1 / 10 / 25 MB, never above `Limits:MaxUploadBytes`.

Lifecycle of a file:
- **Uploading.** The dialog uploads each chosen file **before sending** through a new endpoint, `POST /api/v1/workflows/{key}/form-files?field={path}`:
  - Operate policy, upload rate limit, multipart with one `file` part;
  - `field` is the field's path, `section.path` for a field in a section.
  - It checks the latest published form's field: extension AND leading bytes and size, exactly as ADR 0023.
  - It stages the bytes in `ingestion.Uploads` with the new `Kind` = `FormFile`. No run is started.
  - It answers `201 { id, fileName, contentType, size, sha256 }` and audits `FormFileUploaded` (no content).
- **The answer.** The answer to a file field is that object.
- **The step takes the file.** The step checks it like any answer (`form.answer_invalid`: not an object with a known upload id). The file must be:
  - a `FormFile` of this workflow,
  - staged by the same person who submitted the run,
  - not taken by another run.

  The step copies each file into the store at `staging/{run}/{step}-f{n}{ext}` (n = 1, 2, … in form order, item by item), records its position, marks the row Taken, and replaces the answer with the stored row's name, type, size and SHA-256.
- **Failures.** A file whose bytes have expired, or one taken by another run, fails the run `form.file_unavailable` (not retried; the person sends the form again).
- **Later steps see the files** as the run's received files:
  - Extract fields / Classify document: "Email attachment" source becomes "Received file (attachment or form file)", the n-th one;
  - Assemble document pack: `received`;
  - Human review: the first form file is the document shown.
- **Limits.** At most **10 files** per submission.
- **Clean-up.** Form files no run takes expire after `Uploads:Retention` (24 h) like uploads. The unique index on (workflow, SHA-256) applies to `Run` uploads only: the same file may be attached to many forms.
- **Public forms.** File fields are refused on a public form (ADR 0071: `form.file_on_public`).

### 4. API

- `FormRunFieldDto` gains `section`, `min`, `max`, `showField`, `showOp`, `showValue`, `accept` (extensions with the dot) and `maxBytes`.
- `FormFileDto` is new.
- OpenAPI snapshot and generated types updated.

### 5. Steps saved before

A field without these settings behaves exactly as before (ADR 0043). A data path still can't sit inside another, except a section's own fields under it.

## Consequences

- Staff forms cover most branch-office intake without JSON or a separate File upload workflow.
- The step stays the single place that decides whether data answers the form: an API caller must leave hidden fields out and must attach files through the endpoint first.
- Not built:
  - condition groups (one rule per field),
  - sections inside sections,
  - pages or steps in a form,
  - default answers,
  - computed fields,
  - files on public forms.
- No malware scanning of form files (as ADR 0023).
