# ADR 0081: Deliver via API: PUT, PATCH and DELETE, form uploads and JSON of the author's own

- Status: implemented (2026-12-27); **implementation accepted by the owner 2026-12-27**.
- Requested by the product owner on 2026-12-27, after the question "does the app support REST API: send documents or data to external systems?" listed what the step could not do ("ok do for those"). Extends [ADR 0041](0041-deliver-via-api.md); everything there that isn't named here is unchanged.
- No new package. One migration, `ApiConnectionAllowModifying`.

## Context

Deliver via API sent one POST with the document, the data as it is, or a fixed JSON of both. Three things partner APIs commonly ask for were missing: other methods, a `multipart/form-data` upload, and a JSON body in the partner's own shape that also holds the document.

## Decision

### 1. Methods, and a second switch

The step gets `method`: `POST` (default, and every step saved before), `PUT`, `PATCH` or `DELETE`.

An administrator who switched "Allow workflows to send" on was told that steps can *post*. Replacing and deleting what a partner holds is more than that, so it has its own switch on the connection: **Allow workflows to replace, change and delete** (`allowModifying`). It is off by default and for every existing connection, is turned on after a confirmation, and is audited `ApiConnectionModifyingChanged`. It is needed on top of `allowSending`. Without it a PUT, PATCH or DELETE fails with `api.modifying_not_allowed` before the secret is decrypted. `api-connection-options` gains `allowsModifying`, so the designer can warn.

A `DELETE` never sends a body: servers treat one differently, and some refuse it.

### 2. Bodies

`body` gets three more choices:

| Value | What is sent |
|---|---|
| `json` | The author's own JSON (`json`, ≤ 64 KB), as `application/json`. It is the template of Generate JSON (ADR 0074): the same pieces, `v:each` and `v:if`, always written through the JSON writer. Only here the pieces `{{verso.document.content}}` (base64), `.fileName`, `.contentType`, `.sizeBytes` and `.sha256` are allowed too; the document is needed only when one is used. |
| `form` | `multipart/form-data`: the `formFields` lines (`name = text with {{path}}`, ≤ 30, names may repeat), then the document in the part named `filePart` (default `file`) with its file name and content type. |
| `none` | No body, such as a POST that only triggers something. |

The form's boundary is the idempotency key, so an operator's retry sends the same bytes. Field names are limited to letters, digits and `_ . - [ ]`; quotes and line breaks in the file name are percent-encoded, as browsers do. A value can't add a part or a header.

A value the data doesn't have takes `failed` with nothing sent (`json.…`, `deliver.value_missing`, `deliver.value_invalid`). The finished body is at most 25 MB; base64 makes a document a third larger, so about 18 MB of document fits in JSON.

### 3. Unchanged

One request per step execution, never retried automatically, the same outcomes and codes (a DELETE of something already gone answers 404 and takes `failed`), the idempotency key, the host fixed by the connection, simulated in test runs.

### 4. Password rule

`protect.password_with_document` and `protect.password_used_elsewhere` (ADR 0056) also read the author's JSON and form fields.

### 5. Audit

`ApiDeliverySent` and the step result add `method`. The publish audit `apiDeliveries` adds `method`, `json`, `formFields` and `filePart` (templates, never values).

### 6. Designer

A setting whose choice is hidden is now hidden with it (`x-showWhen` follows the chain). The character counter of Send SMS is tied to the SMS connection field, so it doesn't appear on this step's text boxes.

## Limits

- PATCH sends `application/json`. The types `application/merge-patch+json` and `application/json-patch+json`, which some APIs insist on, can't be chosen.
- One file per form upload; no custom headers; no query string.
- Tested with fake handlers and ASP.NET Core's own form reader. **Nothing was tried against a live partner API.**
