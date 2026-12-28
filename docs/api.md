# Verso API

Endpoints that exist today. Planned contracts are in [plan §5](plan/2026-11-09-verso-mvp-plan.md#5-api-contracts).

- The machine-readable contract is [openapi/v1.json](openapi/v1.json), also served live at `/openapi/v1.json`. A test fails when the API and that file drift apart. After an intended change, regenerate it with `$env:VERSO_UPDATE_OPENAPI = "1"; dotnet test --filter OpenApiDocument`, review the diff, and update this page in the same change.
- **Sign-in is required** for everything except `GET /api/health` and `GET /api/auth/config`: `Authorization: Bearer <token>`. See [Sign-in and roles](#sign-in-and-roles).

## Conventions

| Topic | Rule |
|---|---|
| Base path | `/api/v1` (health: `/api/health`) |
| Format | JSON, camelCase. Timestamps are ISO 8601 with offset (UTC). Ids are GUIDs. |
| Errors | RFC 9457 `application/problem+json` with a stable `code` and a `traceId`. Validation errors (400) add `errors: { "<json path>": ["message"] }`. |
| Concurrency | Reads of a template version return an `ETag` header. Changing the draft (`PUT …/draft`, `POST …/draft/publish`) requires `If-Match: <that ETag>`. Missing or `*` → 428; stale → 412. |
| Paging | `?page=1&pageSize=25` (max 100) → `{ items, page, pageSize, total }` |
| Correlation | Send `X-Correlation-Id` (1–64 of `A–Z a–z 0–9 . _ : -`) to tie a request to your own logs; otherwise one is generated. It comes back in the response header, appears in every log line of the request, and a submission stores it on the execution (the Worker logs it too). |
| Limits | Request bodies up to 2 MB (`Limits:MaxRequestBodyBytes`; submissions 1.1 MB) → 413. The one exception is the file upload route, whose own limit is `Limits:MaxUploadBytes` + 1 MB ([File upload](#file-upload)). Submissions per user and minute: 120 (`Limits:SubmissionsPerMinute`); uploads per user and minute: 30 (`Limits:UploadsPerMinute`) → 429 with `Retry-After`. |

### Error codes

| HTTP | `code` | When |
|---|---|---|
| 400 | `validation` | Field errors; see `errors` |
| 404 | `template.not_found` | Unknown template id |
| 404 | `template.version_not_found` | Version id doesn't belong to the template |
| 404 | `category.not_found` | Unknown document category id |
| 409 | `category.name_taken` | Create or rename to a name another category already has (case-insensitive) |
| 409 | `template.key_taken` | Create with a key that already exists |
| 409 | `template.no_pdf_preview` | PDF preview of an email template (ADR 0079): use the HTML preview |
| 409 | `protect.password_with_document` | Submission of a run whose email template, in the version just resolved, holds the password of the PDF it is sent with (ADR 0079); nothing starts |
| 409 | `template.no_draft` | Reading, saving or publishing a draft when there is none (e.g. right after publishing). Published versions are immutable. Start a new draft first. |
| 409 | `template.draft_exists` | Starting a draft when one already exists |
| 412 | `precondition.failed` | `If-Match` doesn't match the current draft: someone else changed it, or you used an old ETag |
| 428 | `precondition.required` | `If-Match` missing (or `*`) |
| 404 | `preview.not_found` | Unknown PDF preview id (or deleted after 24 hours) |
| 409 | `preview.not_ready` | PDF content requested while the preview is still queued or rendering |
| 409 | `preview.failed` | PDF content requested for a preview that failed; read its `error` |
| 401 | `unauthenticated` | No token, or a token that is invalid, expired or for another audience |
| 403 | `forbidden` | Signed in, but your roles don't allow this ([matrix](#roles)) |
| 413 | `request_too_large` | Request body over the limit |
| 429 | `rate_limited` | Too many submissions or uploads in a minute; see `Retry-After` |
| 404 | `document.not_found` | Unknown document id, or a document that isn't archived yet |
| 409 | `document.not_archived` | Content requested for a document that is generated but not archived yet |
| 409 | `document.content_missing` | The archived file is missing from storage |
| 409 | `document.integrity_failed` | The archived file doesn't match its recorded SHA-256; it is not served |
| 409 | `return.not_ready` / `return.run_failed` | Returned document asked for while the run goes on, or after it was rejected or failed (ADR 0086) |
| 404 | `return.no_document` | The finished run didn't pass a Return document step |
| 410 | `return.expired` | More than `Limits:ReturnedDocumentHours` (24) hours after the run ended |
| 400 | `execution.idempotency_key_required` | Submission without an `Idempotency-Key` header |
| 404 | `execution.not_found` | Unknown execution id |
| 409 | `execution.idempotency_conflict` | `Idempotency-Key` already used for this workflow with **different** data; `executionId` names the original |
| 409 | `workflow.not_published` | Submission to a workflow with no published version |
| 409 | `workflow.inactive` | Submission to a workflow that is deactivated |
| 409 | `workflow.delete_active` / `workflow.delete_has_runs` / `workflow.delete_has_records` | Delete of a workflow that is still active, has runs (test runs included), or received input (ADR 0057) |
| 409 | `template.delete_in_workflow` / `template.delete_has_runs` | Delete of a template a workflow names (draft or published), or that a run or document used (ADR 0058) |
| 409 | `execution.not_retryable` | Retry of an execution that isn't `Failed` (Rejected runs need corrected data, not a retry) |
| 409 | `upload.not_available` | Upload to a workflow that is inactive, unpublished, or doesn't start with a File upload step for signed-in staff |
| 413 | `upload.too_large` | Uploaded file larger than the step's largest file, or upload body over `Limits:MaxUploadBytes` + 1 MB |
| 400 | `upload.empty` / `upload.type_not_allowed` / `upload.content_mismatch` | Uploaded file is empty, has an extension the step doesn't accept, or its leading bytes don't match its extension |
| 404 | `form.link_invalid` | Customer form link unknown, malformed, used, expired, or its workflow no longer starts with a customer form; also every public form path while `PublicForms:Enabled` is false (ADR 0071) |
| 400 | `form.challenge_failed` / `form.answers_invalid` | Customer form sent without a valid proof of work, or with answers the form refuses (`errors` keyed `answers.<path>`; the link stays usable) |
| 429 | `form.daily_cap` | The form's workflow has had `PublicForms:DailyCapPerWorkflow` customer answers today (UTC) |
| 404 | `folder_access_test.not_found` | Unknown access test id (or deleted after 24 hours) |
| 404 | `configuration.item_not_found` | Export of a template or workflow id that doesn't exist |

## Sign-in and roles

| Mode (`Auth:Mode`) | Where | Token |
|---|---|---|
| `Entra` (default) | everywhere | An Entra ID access token for the Verso API registration (audience = its client id or `api://<client id>`), obtained by the SPA with MSAL (auth code + PKCE). Startup fails if `Auth:Entra:TenantId` or `Auth:Entra:ApiClientId` is missing. |
| `Development` | Development and Testing environments only (startup refuses it elsewhere) | `dev:<user id>` for one of the synthetic users listed by `GET /api/auth/config`: `dev.viewer`, `dev.operator`, `dev.template-author`, `dev.workflow-author`, `dev.auditor`, `dev.admin`, `dev.no-access` |

Browsers can't send headers on WebSockets, so the SignalR hub also accepts the token as `?access_token=`. No other endpoint does, because URLs end up in logs.

**Roles** come from the token's `roles` claim (Entra app roles `Verso.Viewer`, `Verso.Operator`, …) or from security groups mapped in `Auth:RoleMap` (`"<group object id or role value>": "Operator"`). A signed-in user without a Verso role can only call `/me`.

### `GET /api/auth/config` (anonymous)

`{ "mode": "Entra", "entra": { "authority": "https://login.microsoftonline.com/<tenant>", "clientId": "<spa client id>", "scope": "api://<api client id>/access_as_user" }, "devUsers": null }`. In Development, `entra` is null and `devUsers` lists `{ id, name, roles, token }`.

### `GET /api/v1/me`

`{ "id": "<oid>", "name": "…", "roles": ["Operator"], "permissions": { "read": true, "templateAuthoring": false, "workflowAuthoring": false, "operate": true, "readPayload": false, "readAudit": false, "administer": false } }`. The SPA uses it to hide what the user can't do; the API enforces it.

### Roles

Every endpoint names a policy; one with no policy would still require a Verso role (secure by default). `RoleMatrixTests` calls every endpoint as every role and fails when a new endpoint is missing from the matrix.

| Area | Viewer | Operator | Template author | Workflow author | Auditor | Admin |
|---|:-:|:-:|:-:|:-:|:-:|:-:|
| Read templates, workflows, node types, executions, events, documents; download; SignalR | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ |
| Create and edit templates, previews (HTML/PDF), publish templates |  |  | ✓ |  |  | ✓ |
| Create and edit workflows, validate, publish workflows |  |  |  | ✓ |  | ✓ |
| Submit executions, retry failed ones |  | ✓ |  |  |  | ✓ |
| Collect the document a run returns (`/executions/{id}/document`, ADR 0086): only the identity that submitted the run |  | ✓ |  |  |  | ✓ |
| Upload a file to a workflow, read its upload settings (`/workflows/{key}/uploads`, `/workflows/{key}/upload-settings`) |  | ✓ |  |  |  | ✓ |
| Stage a file for a form's file field (`POST /workflows/{key}/form-files`, ADR 0070) |  | ✓ |  |  |  | ✓ |
| Open and answer a customer form by its personal link (`/public/forms/{token}`, ADR 0071) | anyone, no sign-in | | | | | |
| Send an event to waiting runs (`POST /events`, ADR 0036) |  | ✓ |  |  |  | ✓ |
| Read submitted payloads (`/executions/{id}/input`) |  |  |  |  | ✓ | ✓ |
| Audit trail (`/audit`, `/audit/actions`) |  |  |  |  | ✓ | ✓ |
| Approved folder locations, a workflow's folder activity (`/folder-locations`, `/workflows/{id}/folder-input`) | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ |
| Folder "Test access" (`/folder-access-tests`) |  |  |  | ✓ |  | ✓ |
| Export a configuration package (`/configuration/export`) | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ |
| Import a configuration package (`/configuration/import`) |  |  |  |  |  | ✓ |
| Read the format settings (`GET /format-settings`, ADR 0049) | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ |
| Change the format settings (`PUT /format-settings`) |  |  |  |  |  | ✓ |
| Change format sets (`/format-sets`, ADR 0053) |  |  |  |  |  | ✓ |

## Health

### `GET /api/health`

Anonymous. 200 when `Healthy` or `Degraded` (migrations pending), 503 when `Unhealthy` (database unreachable). Never includes connection details or exception text.

```json
{ "status": "Healthy", "totalDurationMs": 14.2,
  "checks": [ { "name": "database", "status": "Healthy", "description": "Connected; schema is up to date.",
                "durationMs": 13.8, "data": { "appliedMigrations": 2, "pendingMigrations": 0 } } ] }
```

## Templates

Lifecycle: **create** (starts with an empty draft) → **save draft** (any number of times) → **publish** (draft becomes version N, frozen) → **start draft** (copy of the latest published version) → save → publish (N+1) …

A template has at most one draft at a time. Version numbers start at 1 and are assigned on publish.

| Method | Path | Success | Purpose |
|---|---|---|---|
| GET | `/api/v1/templates` | 200 page of `TemplateSummary` | List, ordered by key. `?categoryId=<guid>` keeps one category, `?categoryId=none` the templates without one; `?kind=document` or `?kind=email` keeps one kind; anything else is 400 `validation` (`categoryId`, `kind`) |
| POST | `/api/v1/templates` | 201 `Template`, `Location` | Create with an empty draft; optional `categoryId` |
| PUT | `/api/v1/templates/{id}/category` | 200 `Template` | Assign `{ "categoryId": "..." }` or clear (`null`) the category; see [Document categories](#document-categories) |
| GET | `/api/v1/templates/{id}` | 200 `Template` | Metadata |
| DELETE | `/api/v1/templates/{id}` | 204 | Administrators only (ADR 0058): delete for good a template **no workflow names** (draft or published) and **no run or document used**. Its versions and PDF previews go, and its key becomes free. Audited (`TemplateDeleted`, with the key, name and published versions' content hashes). 409 `template.delete_in_workflow` / `template.delete_has_runs` |
| GET | `/api/v1/templates/{id}/versions` | 200 `TemplateVersionSummary[]` | History: draft first, then published newest first |
| GET | `/api/v1/templates/{id}/versions/{versionId}` | 200 `TemplateVersion` + `ETag` | One version with full content |
| GET | `/api/v1/templates/{id}/draft` | 200 `TemplateVersion` + `ETag` | The current draft |
| POST | `/api/v1/templates/{id}/draft` | 201 `TemplateVersion` + `ETag` | Start a new draft from the latest published version |
| PUT | `/api/v1/templates/{id}/draft` | 200 `TemplateVersion` + new `ETag` | Replace the draft content (`If-Match`) |
| POST | `/api/v1/templates/{id}/draft/publish` | 200 `TemplateVersion` (published) | Freeze the draft as the next version (`If-Match`) |
| POST | `/api/v1/templates/{id}/draft/preview/html` | 200 `HtmlPreview` | Render the draft to HTML with sample or supplied data |
| POST | `/api/v1/templates/{id}/draft/preview/pdf` | 202 `PdfPreview`, `Location` | Queue a PDF rendering of the draft (Worker, Chromium); see [PDF previews](#pdf-previews) |

### Create: `POST /api/v1/templates`

```json
{ "key": "INV-STD", "name": "Commercial invoice", "description": "Optional", "documentType": "Invoice", "categoryId": null }
```

- `key`: 2–32 characters, `A–Z`, `0–9`, `-`, starting with a letter. Unique; never changes.
- `name`: 1–200 characters. `description`: up to 1000.
- `documentType`: optional, defaults to `Invoice` (the only value in the MVP).
- `kind`: optional, `document` (default) or `email` ([ADR 0079](adr/0079-email-templates.md)); never changes. An email template starts with a short example message and synthetic sample data.
- `categoryId`: optional; an active [document category](#document-categories). Unknown or deactivated is 400 `validation` (`categoryId`).

Response `Template`:

```json
{ "id": "…", "key": "INV-STD", "name": "Commercial invoice", "description": null, "documentType": "Invoice", "kind": "document",
  "createdAt": "2026-11-09T08:49:25.9+00:00", "createdBy": "dev.user",
  "latestPublishedVersion": null, "draftVersionId": "…", "categoryId": null, "categoryName": null }
```

### Save draft: `PUT /api/v1/templates/{id}/draft`

Headers: `If-Match: "AAAAAAAAB9I="` (the ETag from your last read or save). The body replaces the whole draft, and all four parts are required (for an email template leave `pageSettings` out or `null`):

```json
{
  "pageSettings": { "size": "A4", "orientation": "portrait", "marginsMm": { "top": 18, "right": 16, "bottom": 18, "left": 16 } },
  "layout": { "layoutSchemaVersion": 1 },
  "dataSchema": { "type": "object" },
  "sampleData": { "invoice": { "number": "INV-2026-003901" } }
}
```

| Field | Rule (M2) |
|---|---|
| `pageSettings.size` | `A4` only |
| `pageSettings.orientation` | `portrait` or `landscape` |
| `pageSettings.marginsMm.*` | 0–50 |
| `layout` | A valid [layout model v1](layout-model.md) document; at most 1,000,000 characters. Structural errors come back per field, e.g. `layout.body.blocks[0].props.src`. Unresolved data bindings are not save errors; they show up as preview issues. An email template takes an [email layout](layout-model.md#email-templates-adr-0079) instead (`emailSchemaVersion`); a layout of the other kind is refused. |
| `dataSchema` | JSON object (intended: a JSON Schema for the template's data); at most 256,000 characters |
| `sampleData` | JSON object, **synthetic data only**; at most 256,000 characters |

Response `TemplateVersion` (also returned by the GET, start-draft and publish endpoints):

```json
{ "versionId": "…", "templateId": "…", "versionNumber": null, "status": "Draft",
  "pageSettings": { "size": "A4", "orientation": "portrait", "marginsMm": { "top": 18.00, "right": 16.00, "bottom": 18.00, "left": 16.00 } },
  "layout": { "layoutSchemaVersion": 1 }, "dataSchema": { "type": "object" }, "sampleData": { "invoice": { "number": "INV-2026-003901" } },
  "contentHash": null, "createdAt": "…", "createdBy": "dev.user", "updatedAt": "…", "updatedBy": "dev.user",
  "publishedAt": null, "publishedBy": null }
```

### Publish: `POST /api/v1/templates/{id}/draft/publish`

Headers: `If-Match` with the draft's current ETag. No body. Returns the now-published version with `versionNumber` and `contentHash`.

`contentHash` is the SHA-256 (hex) of the canonical JSON of `{ pageSettings, layout, dataSchema }`: properties sorted, no whitespace, margins without trailing zeros. Sample data isn't included, because it doesn't affect generated documents.

### Preview: `POST /api/v1/templates/{id}/draft/preview/html`

Renders the current draft in **preview mode**. The body is optional:

```json
{ "data": { "invoice": { "number": "INV-X" } } }
```

Without `data` (or without a body), the draft's `sampleData` is used. `data` must be a JSON object of at most 1,000,000 characters, **synthetic data only**. No `If-Match` is needed; nothing is changed or audited.

```json
{ "html": "<!doctype html>…",
  "issues": [ { "severity": "error", "code": "binding.missing", "message": "No value for 'customer.name'.",
                "elementId": "billto", "path": "customer.name" } ] }
```

- `html` is a self-contained document (inline CSS, embedded images, a CSP that blocks scripts and network access) showing one continuous A4 sheet. Unresolved values appear as dashed `{{path}}` placeholders. Display it in a sandboxed `<iframe srcdoc>`. Real page breaks are visible in the PDF preview (below).
- `issues`: codes and meanings are in [layout-model.md](layout-model.md#issue-codes). An empty list means every binding resolved.
- Errors: 400 `validation` (bad `data`), 404 `template.not_found`, 409 `template.no_draft`, 409 `template.layout_invalid` (only for drafts saved before layout validation existed; re-save to fix).

### Summaries

`TemplateSummary`: `{ id, key, name, documentType, latestPublishedVersion, hasDraft, updatedAt, categoryId, categoryName }`

`TemplateVersionSummary`: `{ versionId, versionNumber, status, contentHash, updatedAt, updatedBy, publishedAt, publishedBy }`

## PDF previews

A PDF rendering of a template draft, produced by the Worker with Chromium (the API never runs a browser). It is the real output: paginated, with the header and footer repeated on every page and the fonts embedded. Preview mode applies: unresolved values print as `{{path}}` placeholders and are listed in `issues`.

| Method | Path | Success | Purpose |
|---|---|---|---|
| POST | `/api/v1/templates/{id}/draft/preview/pdf` | 202 `PdfPreview`, `Location: /api/v1/previews/{previewId}` | Queue a rendering |
| GET | `/api/v1/previews/{previewId}` | 200 `PdfPreview` | Status, issues, error (the source of truth) |
| GET | `/api/v1/previews/{previewId}/content` | 200 `application/pdf` | The PDF, once `Succeeded` |

### Queue: `POST /api/v1/templates/{id}/draft/preview/pdf`

Same optional body and validation as the HTML preview: `{ "data": { … } }` (synthetic data, a JSON object of at most 1,000,000 characters); without it, the draft's sample data is used. The draft's page settings, layout and the data are **copied when you call this**, so later draft edits don't change a queued preview. No `If-Match`; nothing is audited.

Errors: 400 `validation`, 404 `template.not_found`, 409 `template.no_draft`, 409 `template.layout_invalid`, 409 `template.no_pdf_preview` (an email template).

`PdfPreview`:

```json
{ "previewId": "…", "templateId": "…", "status": "Succeeded",
  "issues": [ { "severity": "error", "code": "binding.missing", "message": "No value for 'customer.name'.", "elementId": "billto", "path": "customer.name" } ],
  "error": null, "sizeBytes": 21290, "createdAt": "…", "completedAt": "…" }
```

- `status`: `Queued` → `Running` → `Succeeded` | `Failed`. A technical failure (Chromium crash, timeout) is retried, 3 attempts in total; while a retry is pending the status is `Queued` again and `error` describes the last attempt. After the third, `Failed`.
- `sizeBytes`: PDF size once `Succeeded`, otherwise `null`.

### Content: `GET /api/v1/previews/{previewId}/content`

`200 application/pdf` with `Content-Disposition: inline`, `Cache-Control: no-store` and `X-Content-Type-Options: nosniff`. Errors: 404 `preview.not_found`, 409 `preview.not_ready`, 409 `preview.failed`.

Previews are temporary: the Worker deletes them 24 hours after they were requested.

## Configuration

The gear in the top bar opens the Configuration drawer: Connections, Global variables and **Export / import**. The server's part is moving **templates and workflows** between environments as a package; connections and global variables are frontend-only and travel in the same file, handled by the SPA. Design and rules: [ADR 0010](adr/0010-configuration-packages.md).

| Method | Path | Success | Purpose |
|---|---|---|---|
| POST | `/api/v1/configuration/export` | 200 `ConfigurationPackage` | The selected templates and workflows. Any Verso role. Audited (`ConfigurationExported`) |
| POST | `/api/v1/configuration/import?dryRun=false` | 200 `ConfigurationImportResult` | Apply a package in one transaction; `dryRun=true` reports what it would do and changes nothing. **Admin only** |

### Export

```json
{ "templateIds": ["…"], "workflowIds": ["…"], "environment": "Test" }
```

All three are optional; `environment` is `Development`, `Test` or `Production` (a label; 400 `validation` otherwise); at most 200 ids of each kind. An unknown id is 404 `configuration.item_not_found`. The response is:

```json
{ "product": "Verso configuration package", "schemaVersion": 1, "environment": "Test", "exportedAt": "…",
  "templates": [ { "key": "INV-STD", "name": "Commercial invoice", "description": null, "documentType": "Invoice", "published": true,
                   "pageSettings": { … }, "layout": { … }, "dataSchema": { … }, "sampleData": { … } } ],
  "workflows": [ { "key": "invoice-standard", "name": "Invoice standard", "description": null,
                   "definition": { "nodes": [ { "id": "pdf", "type": "generate-pdf", "config": { "templateKey": "INV-STD", … } } ], "edges": [ … ] } } ] }
```

A template carries its latest published version (`published: true`) or, when nothing is published, its draft (`published: false`). A workflow carries its latest published version or its draft. In workflow definitions `config.templateId` is replaced by `config.templateKey`, because template ids differ between environments. A template item also carries `kind`; a package without it holds document templates.

### Import

Body: `{ "package": { …the export… }, "includeWorkflows": true }` (`includeWorkflows` defaults to true; the `connections` and `variables` sections of the SPA's file are ignored here). The whole package is validated first, with the same rules as creating and saving templates and workflows (400 `validation`, errors keyed like `package.templates[0].layout…` or `package.workflows[1].key`; a foreign file, an unsupported `schemaVersion`, duplicate keys and more than 200 items of a kind are also refused), and nothing is applied unless everything is valid.

```json
{ "dryRun": false,
  "items": [ { "kind": "template", "key": "INV-STD", "name": "Commercial invoice", "outcome": "created", "message": "Published as version 1." } ],
  "warnings": [ "Workflow 'x' uses template 'Y', which does not exist here. Choose a template in that step." ] }
```

| `outcome` | Template | Workflow |
|---|---|---|
| `created` | New key: created, and published as version 1 when the package carried a published version, else a draft | New key: created as a **draft** |
| `updated` | Changed content: published as the next version (or saved as a draft) | Saved into a new draft of the existing workflow |
| `unchanged` | Same content hash as its latest published version | Same graph as its latest published version |
| `skipped` | The existing item has an unpublished draft: never overwritten | The same |

Workflows are never published by an import, are matched and remapped by key (`templateKey` → the local template's id; an unknown key is a warning and the step is left without a template), and existing names and descriptions are not changed. Nothing is deleted. Every created or changed item is audited with its usual action and `viaImport: true`, plus one `ConfigurationImported` entry.

## Real-time notifications (SignalR)

Hub: `/hubs/executions` (plan §5.5). Needs sign-in with any Verso role; browsers pass the token as `?access_token=` (the SignalR client's `accessTokenFactory` does this).

| Direction | Message | Payload |
|---|---|---|
| Client → server | `SubscribePreview(previewId)` / `UnsubscribePreview(previewId)` | — |
| Client → server | `SubscribeExecution(executionId)` / `UnsubscribeExecution(executionId)` | — |
| Client → server | `SubscribeWorkflow(workflowId)` / `UnsubscribeWorkflow(workflowId)` | — |
| Client → server | `SubscribeExecutions()` / `UnsubscribeExecutions()` | every execution update (the history list); an addition to the plan |
| Server → client | `PreviewReady` | `{ "previewId": "…", "status": "Succeeded" \| "Failed" }` |
| Server → client | `ExecutionUpdated` | `{ "executionId": "…", "status": "Running", "eventId": 36, "type": "StepStarted" }`, to the execution, workflow and all-executions groups |
| Server → client | `StepUpdated` | `{ "executionId": "…", "nodeId": "pdf", "status": "Running" \| "Succeeded" \| "Failed", "outputPort": "success" \| null, "eventId": 36 }`, to the execution group only |

Notifications are hints, not the source of truth: after one arrives, read the REST API. Subscribe first, then read once, because the work may have finished before you subscribed. `status` in `ExecutionUpdated` is the execution's status when the notification was sent, which can be newer than `eventId` when several events were relayed together. A client in more than one group (for example an execution and all executions) may receive the same notification twice, so handle them idempotently.

**Previews:** the API relays finished previews from the database about every 500 ms (the Worker and the API share only the database), so a notification arrives within about a second. **Executions:** the relay polls `ExecutionEvent` rows about every 500 ms, starting from the latest event when the API starts. Event ids are database identity values and concurrent runs can commit out of order, so each poll also re-reads the last 100 ids and skips those already sent; an event that becomes visible late is still delivered. Group memberships don't survive a reconnect: after SignalR reconnects, subscribe again and catch up with `GET /api/v1/executions/{id}/events?after={lastEventId}`. Clients should also poll slowly (the designer polls every 3 s, the run view every 3 s while a run is unfinished) in case WebSockets are blocked.

## Document categories

An optional, flat label on templates (for example Invoices, Statements). Categories are never deleted, only deactivated, and are not carried by export / import. See [ADR 0013](adr/0013-document-categories.md).

| Method | Path | Success | Purpose |
|---|---|---|---|
| GET | `/api/v1/document-categories` | 200 `DocumentCategory[]` | Active categories ordered by name. `?includeInactive=true` adds the deactivated ones |
| POST | `/api/v1/document-categories` | 201 `DocumentCategory`, `Location` | Create `{ name }` |
| PUT | `/api/v1/document-categories/{id}` | 200 `DocumentCategory` | Rename `{ name }` |
| POST | `/api/v1/document-categories/{id}/deactivate` | 200 `DocumentCategory` | Stop offering it for new assignments; templates that have it keep it |
| POST | `/api/v1/document-categories/{id}/activate` | 200 `DocumentCategory` | Offer it again |
| PUT | `/api/v1/templates/{id}/category` | 200 `Template` | Assign `{ "categoryId": "..." }` or clear it with `null` |

- `DocumentCategory`: `{ id, name, isActive, templateCount }`. `name`: 1 to 100 characters after trimming, unique case-insensitively.
- Reads need any role; changes need the TemplateAuthoring role (including `PUT /templates/{id}/category`).
- Errors: 400 `validation` (`name`; `categoryId` when assigning an unknown or deactivated category, or a bad `?categoryId=` filter), 404 `category.not_found` / `template.not_found`, 409 `category.name_taken`. Assigning a template's current category is allowed even if it is deactivated.
- Audited: `CategoryCreated`, `CategoryRenamed`, `CategoryDeactivated`, `CategoryActivated` (`entityType=DocumentCategory`) and `TemplateCategoryChanged` (`entityType=Template`). Repeating an action, or setting the category a template already has, changes nothing and writes no entry.
- Assigning a category doesn't touch the draft or any version: no ETag or `If-Match` is involved.

## Format settings

How the `date`, `time`, `datetime`, `money` and `number` filters write values by default. Template and workflow versions copy them when published, so a change applies only to versions published afterwards. See [ADR 0049](adr/0049-format-settings.md).

| Method | Path | Success | Purpose |
|---|---|---|---|
| GET | `/api/v1/format-settings` | 200 `FormatSettings` | The settings in force (the defaults until an administrator saves) |
| PUT | `/api/v1/format-settings` | 200 `FormatSettings` | Replace them with `{ datePattern, timePattern, dateTimePattern, decimalSeparator, thousandsSeparator, currencySymbol, currencyPosition, currencySpaced }` |

- `FormatSettings`: the eight fields plus `updatedAt` (null while the defaults apply). Defaults: `dd MMM yyyy`, `HH:mm`, `dd MMM yyyy HH:mm`, `.`, `,`, `€`, `before`, `false`.
- Patterns: tokens `dd MM MMM MMMM yy yyyy` (date), `HH hh mm ss tt` (time), both (date and time), separated by `/ - . : ,` or a space; 1–40 characters. Decimal separator `.` or `,`; thousands separator `,` `.` space `'` or empty, different from the decimal one; symbol 1–5 characters without `< > & " { }`; position `before` or `after`.
- Reads need any role; `PUT` needs the Admin role (403 otherwise). No ETag: last write wins.
- Errors: 400 `validation` naming each bad field.
- Audited: `FormatSettingsChanged` (`entityType=FormatSettings`, `entityId=1`) with `from` and `to`. Saving the same values again writes no entry.


### Format sets (ADR 0053)

Several named format sets, one of them the default. A template or workflow chooses one (or follows the default); publishing freezes the chosen set on the version.

| Method | Path | Success | Purpose |
|---|---|---|---|
| GET | `/api/v1/format-sets` | 200 `FormatSet[]` | All sets, the default first (any role) |
| POST | `/api/v1/format-sets` | 201 `FormatSet` | Create one from `{ key, name, …the eight fields }` (Admin); the first set ever made is the default |
| PUT | `/api/v1/format-sets/{key}` | 200 `FormatSet` | Change its name and fields (Admin); the key never changes |
| POST | `/api/v1/format-sets/{key}/default` | 200 `FormatSet` | Make it the default (Admin) |
| POST | `/api/v1/format-sets/{key}/deactivate` · `/activate` | 200 `FormatSet` | Admin; the default can't be deactivated (409 `format_set.is_default`) |
| PUT | `/api/v1/templates/{id}/format` · `/api/v1/workflows/{id}/format` | 200 | Body `{ formatKey }`, null = the default (authoring roles); `TemplateDto` / `WorkflowDto` carry `formatKey` |

- `FormatSet`: `key`, `name`, `isDefault`, `isActive`, the eight fields, `updatedAt`, `updatedBy`. `GET` / `PUT /api/v1/format-settings` above read and change the default set.
- Errors: 400 `validation` (`key`, `name`, the fields; `formatKey` for an unknown or deactivated set), 404 `format_set.not_found`, 409 `format_set.key_taken` / `format_set.inactive` / `format_set.is_default`.
- Audited: `FormatSetCreated`, `FormatSettingsChanged`, `FormatSetDefaultChanged`, `FormatSetDeactivated`, `FormatSetActivated` (`entityType=FormatSettings`), `TemplateFormatChanged`, `WorkflowFormatChanged`.
## Shared images

Pictures such as the company logo that templates use by key (an image element's `shared`). Publishing a template freezes the picture of each key its layout names; republishing brings a new picture to the templates still on an older one. See [ADR 0050](adr/0050-shared-images.md).

| Method | Path | Success | Purpose |
|---|---|---|---|
| GET | `/api/v1/shared-images` | 200 `SharedImageSummary[]` | Every shared image, by key, without pictures |
| GET | `/api/v1/shared-images/{key}?revision=` | 200 `SharedImage` | The current picture, or with `revision` (an id from a version's `images`) the one a published version froze |
| POST | `/api/v1/shared-images` | 201 `SharedImage` | Create `{ key, name, dataUri }` |
| PUT | `/api/v1/shared-images/{key}` | 200 `SharedImage` | `{ name, dataUri? }`: rename, and with `dataUri` a new picture (the same picture again is not a new revision) |
| POST | `/api/v1/shared-images/{key}/republish` | 200 `{ key, revision, templates: [{ templateId, key, name, versionNumber }] }` | Publish again each template whose latest published version froze an older picture of this image |

- `SharedImageSummary`: `key`, `name`, `revision` (1, 2…), `revisionId`, `contentType`, `sizeBytes`, `updatedAt`, `updatedBy`, `templates` (templates whose latest published version uses it), `outdated` (of those, the ones on an older picture). `SharedImage`: the same without the counts, plus `dataUri`.
- Key: `^[a-z][a-z0-9-]{0,47}$`, unique, never changes. Name 1–100 characters. `dataUri`: `data:image/png;base64,…` or `data:image/jpeg;base64,…`, at most 700,000 characters, whose bytes start like a PNG or JPEG.
- Reads need any role; changes and republish need the Admin role (403 otherwise).
- Errors: 400 `validation` (`key`, `name`, `dataUri`); 404 `shared_image.not_found`, `shared_image.revision_not_found`; 409 `shared_image.key_taken`, `shared_image.changed` (replaced by someone else at the same moment), `shared_image.republish_conflict`.
- Republish leaves drafts alone and keeps each version's content, content hash and formats; workflows on the latest published version get the new picture from their next run.
- Publishing a template whose layout names an unknown key: 409 `template.shared_image_unknown`. Template versions carry `images` (key → revision id; null for drafts and versions without shared images).
- Audited (`entityType=SharedImage`, `entityId` = key): `SharedImageCreated`, `SharedImageReplaced`, `SharedImageRenamed`, `SharedImageTemplatesRepublished`; never the picture, only sizes and SHA-256.

## Shared JavaScript functions

JavaScript that every Transform data "Run JavaScript" rule can call, kept as several named files that all run, in order, before each rule. A workflow version with such a rule copies them when published, so a change applies only to versions published afterwards (or published again). See [ADR 0051](adr/0051-shared-javascript-functions.md) and [ADR 0054](adr/0054-javascript-function-files.md).

| Method | Path | Success | Purpose |
|---|---|---|---|
| GET | `/api/v1/script-library` | 200 `ScriptLibrary` | The current functions and how many workflows use another revision |
| PUT | `/api/v1/script-library` | 200 `ScriptLibrary` | Replace every file: `{ files: [{ name, script }], revision }`, `revision` being the one it replaces (0 when nothing was saved); a file left out is removed |
| POST | `/api/v1/script-library/republish` | 200 `{ revision, workflows: [{ workflowId, key, name, versionNumber }] }` | Publish again every workflow whose latest published version has a Run JavaScript rule and froze another revision |

- `ScriptLibrary`: `{ files: [{ name, script }], revision, updatedAt, updatedBy, workflows, outdated }`; `revision` 0 and `files` empty until an administrator saves. `workflows`: workflows whose latest published version has a Run JavaScript rule; `outdated`: of those, the ones on another revision.
- `files`: at most 20, at most 50,000 characters together; a `name` of 1..60 characters without `'` or control characters, unique ignoring case (trimmed); a `script` may be empty. The files run in the order given, and a later one sees the earlier ones' declarations. Their syntax is not checked by the API (the parser is in the Worker only); a Test run tries them.
- Reads need any role; `PUT` and republish need the Admin role (403 otherwise).
- Errors: 400 `validation` (`files` too many or too long together, `files[i].name` missing, invalid or repeated, `revision` missing); 409 `script_library.changed` when `revision` is not the current one or someone saved at the same moment; 409 `script_library.republish_conflict` when a workflow was published at the same moment as a republish (nothing saved).
- Saving the same files again writes no revision and no audit entry. Republish leaves drafts alone and keeps each version's definition, content hash and formats.
- Audited (`entityType=ScriptLibrary`, `entityId=1`): `ScriptLibraryChanged` with `fromRevision`, `revision`, `sha256` (of the list) and the old and new files (`from`, `to`, each `[{ name, script }]`); `ScriptLibraryWorkflowsRepublished`; each republished version also gets a `WorkflowPublished` entry with `scriptLibrary { revision, sha256 }`. A normal publish with a Run JavaScript rule records `scriptLibrary { revision, files, sha256 }` (`files`: the file names).

## Database commands

A query or a stored procedure an administrator sets up once; the Run command step of any workflow uses it. Reads only. A workflow version copies the commands it uses when published. See [ADR 0052](adr/0052-shared-database-commands.md).

| Method | Path | Success | Purpose |
|---|---|---|---|
| GET | `/api/v1/database-commands` | 200 `DatabaseCommand[]` | Every command, deactivated ones included, by name |
| POST | `/api/v1/database-commands` | 201 `DatabaseCommand` | Create one |
| PUT | `/api/v1/database-commands/{key}` | 200 `DatabaseCommand` | Replace its content; `revision` is the one it replaces |
| POST | `/api/v1/database-commands/{key}/deactivate`, `/activate` | 200 `DatabaseCommand` | Stop or allow publishing workflows with it |
| POST | `/api/v1/database-commands/{key}/republish` | 200 `{ revision, workflows: [{ workflowId, key, name, versionNumber }], skipped: [{ workflowId, key, name }] }` | Publish again every workflow whose latest published version has an older copy |

- `DatabaseCommand`: `{ key, name, description, connection, kind, text, parameters, maxRows, timeoutSeconds, isActive, revision, updatedAt, updatedBy, workflows, outdated }`. `workflows`: workflows whose latest published version uses it; `outdated`: of those, the ones whose copy does something else.
- Request (create and update): `key` (create only, `^[a-z][a-z0-9-]{0,47}$`), `name` (1 to 100), `description` (≤ 500), `connection` (key of an active Database connection), `kind` (`query` or `procedure`), `text` (one `SELECT` checked by SqlGuard, or a procedure name as in `call-procedure`), `parameters` (procedure only: names, ≤ 20; a query's are the `@names` in its text), `maxRows` (1 to 100, default 1), `timeoutSeconds` (1 to 60, default 15), `revision` (update only). A procedure needs a SQL Server or MySQL / MariaDB connection with stored procedures switched on.
- Reads need any role; changes and republish need the Admin role (403 otherwise).
- Errors: 400 `validation`; 404 `database_command.not_found`; 409 `database_command.key_taken`, `database_command.changed`, `database_command.inactive` (republishing a deactivated one), `database_command.republish_conflict` (a workflow was published at the same moment; nothing saved).
- `skipped`: workflows whose step doesn't give exactly the values the command needs now; they keep their version.
- Audited (`entityType=DatabaseCommand`, `entityId` = key): `DatabaseCommandCreated`, `DatabaseCommandChanged` (old and new content), `DatabaseCommandDeactivated`, `DatabaseCommandActivated`, `DatabaseCommandWorkflowsRepublished`. Publishing a workflow records `databaseCommands` (key, revision, connection, kind, text).

## Excel templates

Workbooks designed in Excel that the Generate Excel step of any workflow fills. A workflow version keeps the file it was published with. See [ADR 0078](adr/0078-excel-templates.md).

| Method | Path | Success | Purpose |
|---|---|---|---|
| GET | `/api/v1/excel-templates` | 200 `ExcelTemplate[]` | Every template, deactivated ones included, by name |
| POST | `/api/v1/excel-templates` | 201 `ExcelTemplate` | Create `{ key, name, file }` |
| PUT | `/api/v1/excel-templates/{key}` | 200 `ExcelTemplate` | `{ name, file, revision }`: rename, and with `file` a new workbook (null keeps the current one; the same file again is not a new revision) |
| GET | `/api/v1/excel-templates/{key}/file` | 200 `.xlsx` | Download the current file |
| POST | `/api/v1/excel-templates/{key}/deactivate`, `/activate` | 200 `ExcelTemplate` | Stop or allow publishing workflows with it |
| POST | `/api/v1/excel-templates/{key}/republish` | 200 `{ revision, workflows: [{ workflowId, key, name, versionNumber }] }` | Publish again every workflow whose latest published version has an older file |

- `ExcelTemplate`: `{ key, name, isActive, revision, sizeBytes, sheets, updatedAt, updatedBy, workflows, outdated }`. `sheets`: `[{ name, hidden, hasNotes, list, placeholders }]`, what the current file holds. `workflows`: workflows whose latest published version uses it; `outdated`: of those, the ones with an older file.
- `key`: `^[a-z][a-z0-9-]{0,47}$`, never changes. `name`: 1 to 100 characters. `file`: an `.xlsx` in base64, at most 1 MB. `revision` (update): the one being changed.
- The list needs any role; everything else, the download included, needs the Admin role (403 otherwise).
- Errors: 400 `validation` (`errors.file` lists every problem found in the workbook, each naming its sheet and cell); 404 `excel_template.not_found`; 409 `excel_template.key_taken`, `excel_template.changed`, `excel_template.inactive` (republishing a deactivated one), `excel_template.republish_conflict` (a workflow was published at the same moment; nothing saved).
- Audited (`entityType=ExcelTemplate`, `entityId` = key): `ExcelTemplateCreated`, `ExcelTemplateReplaced`, `ExcelTemplateRenamed`, `ExcelTemplateDeactivated`, `ExcelTemplateActivated`, `ExcelTemplateWorkflowsRepublished`; revision, size and SHA-256, never the file. Publishing a workflow records the key, revision and SHA-256 under `excelSheets`.

## Email relays

SMTP relays the Send email step can use by key, managed in Configuration, Connections (ADR [0015](adr/0015-email-relays-in-the-app.md); ADR 0006 addendum 1). **Administrators only** (the Admin role) for every endpoint, including reading.

| Method | Path | Success | Purpose |
|---|---|---|---|
| GET | `/api/v1/email-relays` | 200 `EmailRelay[]` | Active relays ordered by key. `?includeInactive=true` adds the deactivated ones |
| POST | `/api/v1/email-relays` | 201 `EmailRelay`, `Location` | Create |
| PUT | `/api/v1/email-relays/{id}` | 200 `EmailRelay` | Update (the key never changes) |
| POST | `/api/v1/email-relays/{id}/deactivate` | 200 `EmailRelay` | The Worker stops using it: a step naming it fails with `email.relay_unknown` |
| POST | `/api/v1/email-relays/{id}/activate` | 200 `EmailRelay` | Use it again |

| POST | `/api/v1/email-relays/{id}/tests` | 202 `EmailRelayTest`, `Location` | "Test connection": the Worker sends one test message through the saved relay to `{ toAddress }` (one plain address) |
| GET | `/api/v1/email-relays/tests/{testId}` | 200 `EmailRelayTest` | Poll the result. Tests are kept for 24 hours (404 afterwards) |
| GET | `/api/v1/email-relay-options` | 200 `EmailRelayOption[]` | `{ key, name, isActive }` of every relay, for the Send email step's dropdown. **Any signed-in role**, no server or account detail |

- Request (create and update): `{ key, name, host, port, enableSsl, userName, fromAddress, fromName, timeoutSeconds, allowedRecipientDomains[], password, clearPassword }`. `key` is used on create only: lower-case letters, digits and hyphens, 2 to 64 characters, unique case-insensitively (`default` replaces the top-level `Email` settings of the Worker). Defaults: port 587, `enableSsl` true, timeout 30 s (1 to 120), `fromName` "Verso". `allowedRecipientDomains` is optional (up to 50 domains such as `example.com`).
- **The password is write-only.** `password` omitted or null keeps the stored one, a value replaces it, `clearPassword: true` removes it. No response, audit entry, log or history ever contains it; `EmailRelay` has only `hasPassword`. It is stored encrypted with AES-256-GCM; the master key is `Secrets:MasterKey` (environment variable `Secrets__MasterKey`), never in the database.
- `EmailRelay`: `{ id, key, name, host, port, enableSsl, userName, fromAddress, fromName, timeoutSeconds, allowedRecipientDomains[], isActive, hasPassword, updatedAt, updatedBy }`.
- Errors: 400 `validation` (`key`, `name`, `host`, `port`, `timeoutSeconds`, `userName`, `fromAddress`, `fromName`, `allowedRecipientDomains`, `password`; a password is refused with a message naming `Secrets:MasterKey` when no master key is set), 403 for any other role, 404 `email_relay.not_found`, 409 `email_relay.key_taken`.
- Audited (`entityType=EmailRelay`): `EmailRelayCreated`, `EmailRelayUpdated` (the names of the changed fields only), `EmailRelayPasswordChanged` (`set` or `cleared`), `EmailRelayDeactivated`, `EmailRelayActivated`. Repeating the same change writes nothing.
- `EmailRelayTest`: `{ id, relayKey, status, code, message, requestedAt, completedAt }`; `status` is `Queued`, `Running`, `Succeeded` or `Failed`. It never carries the recipient (held only until the test ends). Errors: 400 `validation` (`toAddress`), 404 `email_relay.not_found` / `email_relay_test.not_found`, 409 `email_relay.inactive`. Audited: `EmailRelayTestRequested` (`entityType=EmailRelayTest`, no address).
- Worker side: a relay in the database wins over one with the same key under `Email:Relays` in configuration; a deactivated one is treated as unknown (no fall-back). A stored password the Worker can't open (missing or different master key) fails the step with `email.password_unreadable`, not retried.

## Database connections

Database connections (SQL Server, PostgreSQL, MySQL / MariaDB, Oracle) managed in Configuration, Connections (ADR [0016](adr/0016-database-connections.md)). **Administrators only** (the Admin role) for every endpoint below, including reading; the one exception is `database-connection-options` (workflow authors and administrators). Test connection only runs `SELECT 1`. The **Query database** workflow step (ADR [0019](adr/0019-query-database-step.md)) runs one read-only `SELECT` typed by a workflow author on these connections in the Worker; the connection's login **must** be read-only: it is the real protection, SqlGuard and the rolled-back transaction are defence in depth. The **Write to database** step (ADR [0020](adr/0020-write-database-step.md)) runs one `INSERT`, `UPDATE` or `DELETE` on a connection whose `allowWrites` an administrator has turned on; its login must be limited to the tables the flows need. The **Call stored procedure** step (ADR [0039](adr/0039-call-stored-procedure-step.md)) calls one procedure by name on a SQL Server or MySQL / MariaDB connection whose `allowProcedures` an administrator has turned on (a procedure that changes data also needs `allowWrites`); its login should have EXECUTE only on the procedures the flows need. The **Database query** input (ADR [0025](adr/0025-database-query-input.md)), when it names a connection, makes the Worker run its parameter-free `SELECT` on a cron schedule and start one run per row whose key value has no run yet (run data `{ "row": { ... } }`, run key `dbrow:` + 32 hex, started by `verso.database-input`); without a connection it stays simulated. No endpoint was added for it; its dropdown uses `database-connection-options`.

| Method | Path | Success | Purpose |
|---|---|---|---|
| GET | `/api/v1/database-connections` | 200 `DatabaseConnection[]` | Active connections ordered by key. `?includeInactive=true` adds the deactivated ones |
| POST | `/api/v1/database-connections` | 201 `DatabaseConnection`, `Location` | Create |
| PUT | `/api/v1/database-connections/{id}` | 200 `DatabaseConnection` | Update (the key never changes) |
| POST | `/api/v1/database-connections/{id}/deactivate` | 200 `DatabaseConnection` | Switch off (tests are refused while off) |
| POST | `/api/v1/database-connections/{id}/activate` | 200 `DatabaseConnection` | Switch on |
| GET | `/api/v1/database-connection-options` | 200 `DatabaseConnectionOption[]` | `{ key, name, provider, allowsWrites, allowsProcedures }` of every **active** connection, ordered by name, for the database steps' dropdowns. **Workflow authors and administrators** (not administrators only, unlike the rest of this section); no server, login, database or port |
| POST | `/api/v1/database-connections/{id}/tests` | 202 `DatabaseConnectionTest`, `Location` | "Test connection": the Worker connects with the saved settings and runs `SELECT 1` |
| GET | `/api/v1/database-connections/tests/{testId}` | 200 `DatabaseConnectionTest` | Poll the result. Tests are kept for 24 hours (404 afterwards) |

- Request (create and update): `{ key, provider, name, server, port, database, userName, encrypt, trustServerCertificate, timeoutSeconds, password, clearPassword, allowWrites, allowProcedures }`. `key` and `provider` on create only (they never change): `key` is lower-case letters, digits and hyphens, 2 to 64 characters, unique case-insensitively; `provider` is `SqlServer` (the default when omitted), `PostgreSql`, `MySql` (MySQL and MariaDB) or `Oracle`. `server`: a host name or address (no spaces, `;`, `=` or quotes); **SqlServer only** may add `\INSTANCE` or `,port`. `port`: 1 to 65535, or 0 / omitted for the type's default (1433, 5432, 3306, 1521). `database`: optional (empty = the login's default); for **Oracle it is the service name and is required**. `trustServerCertificate` is refused for Oracle. Defaults: `encrypt` true, `trustServerCertificate` false, timeout 15 s (1 to 120).
- **The password is write-only.** `password` omitted or null keeps the stored one, a value replaces it, `clearPassword: true` removes it. No response, audit entry, log or history ever contains it; `DatabaseConnection` has only `hasPassword`. Stored AES-256-GCM encrypted with the master key `Secrets:MasterKey` (never in the database).
- `DatabaseConnection`: `{ id, key, provider, name, server, port, database, userName, encrypt, trustServerCertificate, timeoutSeconds, isActive, hasPassword, updatedAt, updatedBy, allowWrites, allowProcedures }`. `allowWrites` (default `false`) says whether a Write to database step may use the connection; the request field `allowWrites` is optional (omitted keeps it on update, `false` on create) and only administrators can send it (the whole section is administrators only). A Write to database step ([ADR 0020](adr/0020-write-database-step.md)) is refused with `db.writes_not_allowed` at run time when it is `false`; Query database ignores it. `allowProcedures` (default `false`) works the same way for the Call stored procedure step ([ADR 0039](adr/0039-call-stored-procedure-step.md)): refused with `db.procedures_not_allowed` at run time, before the password is decrypted, when it is `false`. The API accepts it for every type; the Worker refuses calls on PostgreSQL and Oracle connections (`procedure.provider_unsupported`).
- `DatabaseConnectionTest`: `{ id, connectionKey, status, code, message, serverVersion, requestedAt, completedAt }`; `status` is `Queued`, `Running`, `Succeeded` or `Failed`. `code` and `message` are Verso's own (`db.login_failed`, `db.unreachable`, `db.timeout`, `db.cannot_open_database`, `db.password_expired`, `db.certificate_untrusted`, `db.password_unreadable`, `db.server_not_allowed`, `db.provider_unavailable`, `db.test_failed`) and never contain the server, the login or the password.
- Errors: 400 `validation` (`key`, `provider`, `name`, `server`, `port`, `database`, `userName`, `trustServerCertificate`, `timeoutSeconds`, `password`; a password is refused with a message naming `Secrets:MasterKey` when no master key is set), 403 for any other role, 404 `database_connection.not_found` / `database_connection_test.not_found`, 409 `database_connection.key_taken` / `database_connection.inactive`.
- Audited (`entityType=DatabaseConnection`): `DatabaseConnectionCreated`, `DatabaseConnectionUpdated` (changed field names only), `DatabaseConnectionPasswordChanged` (`set` or `cleared`), `DatabaseConnectionWritesChanged` (`{ key, allowWrites }`; also on create when switched on; `allowWrites` is also listed among the changed field names of `DatabaseConnectionUpdated`), `DatabaseConnectionProceduresChanged` (`{ key, allowProcedures }`, the same rules), `DatabaseConnectionDeactivated`, `DatabaseConnectionActivated`; and `DatabaseConnectionTestRequested` (`entityType=DatabaseConnectionTest`). Repeating the same change writes nothing.

## API connections

HTTP API connections managed in Configuration, Connections (ADR [0017](adr/0017-api-connections.md)). **Administrators only** (the Admin role) for every endpoint, including reading, except `api-connection-options` (workflow authors and administrators). "Test connection" sends one GET, and the Fetch from API workflow step (node `fetch-api`, see the node table; [ADR 0021](adr/0021-fetch-api-step.md)) sends GET requests through a connection from the Worker; the Deliver via API step (node `deliver-api`, [ADR 0041](adr/0041-deliver-via-api.md)) sends one request, only through a connection with `allowSending` on (PUT, PATCH and DELETE also need `allowModifying`, [ADR 0081](adr/0081-deliver-via-api-methods-and-bodies.md)). Nothing in the API process makes a call.

| Method | Path | Success | Purpose |
|---|---|---|---|
| GET | `/api/v1/api-connections` | 200 `ApiConnection[]` | Active connections ordered by key. `?includeInactive=true` adds the deactivated ones |
| POST | `/api/v1/api-connections` | 201 `ApiConnection`, `Location` | Create |
| PUT | `/api/v1/api-connections/{id}` | 200 `ApiConnection` | Update (the key never changes) |
| POST | `/api/v1/api-connections/{id}/deactivate` | 200 `ApiConnection` | Switch off (tests are refused while off) |
| POST | `/api/v1/api-connections/{id}/activate` | 200 `ApiConnection` | Switch on |
| GET | `/api/v1/api-connection-options` | 200 `ApiConnectionOption[]` | `{ key, name, host, allowsSending, allowsModifying }` of every **active** connection, ordered by name, for the Fetch from API, Deliver via API and Call SOAP service steps' dropdowns (`host` is the lower-case host of the base address; `allowsSending` and `allowsModifying` let the designer warn). **Workflow authors and administrators** (not administrators only, unlike the rest of this section); no base path, test path, authentication, token address or secret |
| POST | `/api/v1/api-connections/{id}/tests` | 202 `ApiConnectionTest`, `Location` | "Test connection": the Worker sends one GET to `baseUrl` + `testPath` (for OAuth, a token request first) |
| GET | `/api/v1/api-connections/tests/{testId}` | 200 `ApiConnectionTest` | Poll the result. Tests are kept for 24 hours (404 afterwards) |

- Request (create and update): `{ key, name, baseUrl, testPath, authType, authName, tokenUrl, scope, timeoutSeconds, secret, clearSecret, allowSending, allowModifying }`. `allowSending` (ADR 0041): whether Deliver via API and Call SOAP service (ADR 0082) steps may POST through the connection; `allowModifying` (ADR 0081): whether they may also PUT, PATCH and DELETE (needs `allowSending` too). Both off by default and for existing connections; omitted or null on update keeps the saved value. `key` on create only: lower-case letters, digits and hyphens, 2 to 64 characters, unique case-insensitively. `baseUrl`: an **https** address with no login, query or fragment (for example `https://api.frankfurter.dev/v1`). `testPath`: starts with a single `/`, no spaces or backslashes, may carry the query (for example `/latest?base=EUR&symbols=USD,GBP`). `authType`: `None` (the default), `ApiKeyHeader`, `ApiKeyQuery`, `Bearer`, `Basic` or `OAuthClientCredentials`. `authName`: the header name (`ApiKeyHeader`), the query parameter name (`ApiKeyQuery`), the user name without a colon (`Basic`) or the client id (`OAuthClientCredentials`); ignored otherwise. `tokenUrl` (https) and `scope`: OAuth only. Timeout 15 s by default (1 to 120).
- **The secret is write-only.** `secret` (the API key, token, password or client secret) omitted or null keeps the stored one, a value replaces it, `clearSecret: true` removes it; `authType: None` drops it. No response, audit entry, log or history ever contains it; `ApiConnection` has only `hasSecret`. Stored AES-256-GCM encrypted with the master key `Secrets:MasterKey` (never in the database).
- `ApiConnection`: `{ id, key, name, baseUrl, testPath, authType, authName, tokenUrl, scope, timeoutSeconds, isActive, hasSecret, updatedAt, updatedBy, allowSending }`.
- `ApiConnectionTest`: `{ id, connectionKey, status, code, message, httpStatus, elapsedMs, contentType, responseBytes, requestedAt, completedAt }`; `status` is `Queued`, `Running`, `Succeeded` (any 2xx) or `Failed`. It never carries the response body, headers, the address or the secret. `code` and `message` are Verso's own: `api.unauthorized`, `api.not_found`, `api.rate_limited`, `api.redirect_not_followed` (redirects are not followed), `api.client_error`, `api.server_error`, `api.timeout`, `api.unreachable`, `api.certificate_untrusted`, `api.blocked_address` (loopback, link-local, unspecified or multicast addresses are never called), `api.host_not_allowed` (`ApiConnections:AllowedHosts`), `api.token_failed`, `api.secret_unreadable`, `api.connection_unavailable`, `api.test_failed`.
- Errors: 400 `validation` (`key`, `name`, `baseUrl`, `testPath`, `authType`, `authName`, `tokenUrl`, `scope`, `timeoutSeconds`, `secret`; a secret is refused with a message naming `Secrets:MasterKey` when no master key is set), 403 for any other role, 404 `api_connection.not_found` / `api_connection_test.not_found`, 409 `api_connection.key_taken` / `api_connection.inactive`.
- Audited (`entityType=ApiConnection`): `ApiConnectionCreated`, `ApiConnectionUpdated` (changed field names only), `ApiConnectionSecretChanged` (`set` or `cleared`), `ApiConnectionDeactivated`, `ApiConnectionActivated`, `ApiConnectionSendingChanged` (`{ key, allowSending }`, also on a create with sending on); and `ApiConnectionTestRequested` (`entityType=ApiConnectionTest`). Repeating the same change writes nothing.

## Webhooks

Tell other systems when a run succeeds, is rejected, fails or waits for a person. See [ADR 0083](adr/0083-event-webhooks.md). **Administrators only** for every endpoint, including reading. The Worker sends the messages; the API never calls a receiver.

| Method | Path | Success | Purpose |
|---|---|---|---|
| GET | `/api/v1/webhooks` | 200 `Webhook[]` | Every webhook, those switched off included, by name |
| POST | `/api/v1/webhooks` | 201 `{ webhook, secret }` | Create one. The signing secret is in this answer only |
| PUT | `/api/v1/webhooks/{key}` | 200 `Webhook` | Replace its settings (the key never changes) |
| POST | `/api/v1/webhooks/{key}/deactivate`, `/activate` | 200 `Webhook` | Switch it off (new events are not recorded for it) or on |
| POST | `/api/v1/webhooks/{key}/secret` | 200 `{ webhook, secret }` | New signing secret; the old one signs too for 24 hours |
| POST | `/api/v1/webhooks/{key}/secret/end-previous` | 200 `Webhook` | Stop signing with the old secret now |
| POST | `/api/v1/webhooks/{key}/test` | 200 `WebhookDelivery` | Queue a `webhook.test` message with made-up values, tried once |
| GET | `/api/v1/webhooks/{key}/deliveries?page=1&pageSize=25` | 200 page of `WebhookDelivery` | Messages, newest first, kept 30 days after they finish |
| POST | `/api/v1/webhooks/{key}/deliveries/{id}/resend` | 200 `WebhookDelivery` | Send a delivered or given-up message again, with the same id and body |

- Request (create and update): `key` (create only, `^[a-z][a-z0-9-]{0,47}$`), `name` (1 to 100), `connection` (key of an active API connection with `allowSending` on), `path` (fixed, ≤ 500 characters, no `{{ }}`, `?`, `.` or `..` segments), `events` (one or more of `run.succeeded`, `run.rejected`, `run.failed`, `run.waiting`), `workflowIds` (null = every workflow, also later ones; otherwise 1 to 50).
- `Webhook`: `{ key, name, connection, path, events, allWorkflows, workflows: [{ id, key, name }], isActive, previousSecretUntil, lastDeliveredAt, failuresInRow, problem, pending, givenUp, updatedAt, updatedBy }`. It never holds the secret.
- `WebhookDelivery`: `{ id, event, executionId, workflowKey, state, attempts, createdAt, nextAttemptAt, completedAt, httpStatus, code, problem, durationMs }`; `state` is `Pending`, `Delivered` or `GivenUp`.
- Errors: 400 `validation`; 404 `webhook.not_found`, `webhook.delivery_not_found`; 409 `webhook.key_taken`, `webhook.too_many` (20 active), `webhook.inactive`, `webhook.delivery_pending`, `webhook.no_master_key` (`Secrets:MasterKey` is not configured).
- Audited (`entityType=Webhook`, `entityId` = key): `WebhookCreated`, `WebhookChanged` (old and new values), `WebhookSecretReplaced`, `WebhookPreviousSecretEnded`, `WebhookActivated`, `WebhookDeactivated`, `WebhookTestRequested`, `WebhookDeliveryResent`, `WebhookDeliveryGivenUp`. Never the secret, a signature or a body.

### What a receiver gets

One `POST` with JSON `{ type, timestamp, data }`. `data`: `runId`, `workflow { key, version }`, `status`, `attempt`, `correlationId`, `submittedAt`, and depending on the event `completedAt`, `code`, `step { id, type }`, `dueAt`, `documents`. ADR 0083 section 3 has an example. **It never holds run data, file names or failure messages**: read the run through this API for more. Test runs send nothing.

- Check the signature (the [Standard Webhooks](https://www.standardwebhooks.com/) format): `webhook-signature` holds one or two values separated by a space, each `v1,` + base64 of HMAC-SHA256 over `{webhook-id}.{webhook-timestamp}.{raw body}`. The HMAC key is the base64-decoded part of the secret after `whsec_`. Accept the message if any value matches and the timestamp is recent.
- Answer any 2xx within 10 seconds. Anything else is repeated after 1 min, 5 min, 30 min, 2 h, 6 h, 12 h and 24 h, then given up (at the latest 72 hours after the event).
- **The same message can arrive more than once, and messages can arrive in any order.** Recognise a repeat by `webhook-id`; order events by `timestamp` and `attempt`.

## AI connections

Model servers and cloud AI providers managed in Configuration, Connections (ADR [0087](adr/0087-ai-provider-connections.md), ADR [0088](adr/0088-more-cloud-ai-providers.md)). **Administrators only** (the Admin role) for every endpoint below, including reading; the one exception is `ai-connection-options` (workflow authors and administrators). The API never calls a model; the Worker does.

| Method | Path | Answer | Notes |
|---|---|---|---|
| GET | `/api/v1/ai-connection-options` | 200 `AiConnectionOption[]` | **Workflow authors and administrators.** Active connections ordered by name: `{ key, name, provider, models, allWorkflows, workflowIds, allowsMappings }`, never the address |
| GET | `/api/v1/ai-connections` | 200 `AiConnection[]` | Active connections ordered by key. `?includeInactive=true` adds the deactivated ones |
| POST | `/api/v1/ai-connections` | 201 `AiConnection`, `Location` | Create |
| PUT | `/api/v1/ai-connections/{id}` | 200 `AiConnection` | Update (the key and the provider never change) |
| POST | `/api/v1/ai-connections/{id}/deactivate` | 200 `AiConnection` | Switch off |
| POST | `/api/v1/ai-connections/{id}/activate` | 200 `AiConnection` | Switch on |
| POST | `/api/v1/ai-connections/{id}/tests` | 202 `AiConnectionTest`, `Location` | "Test connection", body `{ model }`, one of the approved models: the Worker sends one made-up invoice. 409 `ai_connection.inactive` while switched off |
| GET | `/api/v1/ai-connections/tests/{testId}` | 200 `AiConnectionTest` | Poll the result. Tests are kept for 24 hours (404 afterwards) |

- Body: `{ key, name, provider, address, authType, tenantId, clientId, secret, clearSecret, models, processingLocation, allWorkflows, workflowIds, allowMappings, allowAssistant, requestTemplate, answerPath }`.
- `provider`: `ollama`, `vllm` or `self-hosted` (any other OpenAI-compatible server; for all three `address` is the https OpenAI-compatible root and `authType` `none`, `bearer` or `api-key`), `custom-rest` (see below), or `azure-openai` (`address` is the resource's host name, ending `.openai.azure.com` or `.services.ai.azure.com`; `authType` `api-key` or `entra`, which needs `tenantId` and `clientId`; `processingLocation` required), or one of the providers below, whose `address` is a location and not a host. For them `processingLocation` is set by the server and a typed value is ignored.

  | `provider` | `address` | `authType` | Also |
  |---|---|---|---|
  | `openai` | `eu`, `us` or `global` | `api-key` | |
  | `anthropic` | `us` or `global` | `api-key` | |
  | `google-gemini` | `eu`, `us` or `global` | `service-account` | `tenantId`: the Google Cloud project id. `secret`: the whole JSON key file; only its account address (returned as `clientId`) and private key are kept |
  | `aws-bedrock` | an AWS region, such as `eu-central-1` | `access-key` | `clientId`: the access key id (`AKIA…`). `secret`: the secret access key. With an `eu-` region, model ids of another area (such as `us.`) and ARNs are refused |
- `custom-rest`: a self-hosted endpoint with its own JSON. `address` is the whole https address, `requestTemplate` the JSON object to send (at most 20,000 characters, with the pieces `{{model}}`, `{{system}}`, `{{prompt}}`, `{{messages}}`, `{{schema}}` and `{{maxTokens}}` in its text values) and `answerPath` where the answer is in the reply, such as `response` or `choices[0].message.content`. With `authType` `api-key`, `clientId` is the name of the key's header. The other providers ignore `requestTemplate` and `answerPath` ([ADR 0087, addendum 1](adr/0087-ai-provider-connections.md#addendum-1-ollama-vllm-and-custom-rest-endpoints-2026-12-28)).
- `models`: 1 to 20 of `{ name, label, kind, largeForms }`, `kind` `standard` or `reasoning`. For Azure, `name` is the deployment name. `largeForms` (default `false`; `anthropic` and `aws-bedrock` only): the model takes more than 16 values that may be empty.
- **Permissions left out** get the provider's default on create (`ollama`, `vllm`, `self-hosted`, `custom-rest`: everything, a cloud provider: nothing) and keep the saved value on update. `workflowIds` holds at most 50. `allWorkflows: true` is refused for a cloud provider.
- **The secret is write-only.** On update omitted or null keeps the stored one, a value replaces it and `clearSecret: true` removes it. Changing `authType`, or the AWS access key id, needs a new one. `AiConnection` has only `hasSecret`.
- `ai_connection.key_taken` (409): the key is used by another AI **or API** connection.
- `AiConnectionTest`: `{ id, connectionKey, model, status, code, message, elapsedMs, requestedAt, completedAt }`; `status` is `Queued`, `Running`, `Succeeded` or `Failed`. The model's answer is never kept.
- Codes in runs, suggestions, the Assistant and tests: `ai.cloud_disabled`, `ai.provider_not_enabled` (not in the Worker's `AiConnections:CloudProviders`), `ai.use_not_allowed`, `ai.model_not_allowed`, `ai.address_not_internal`, `ai.schema_too_large`, `ai.content_filtered`, `ai.refused`.
- Audited (`entityType=AiConnection`): `AiConnectionCreated`, `AiConnectionUpdated` (changed field names, the approved models and the processing location), `AiConnectionPermissionsChanged` (the new permissions), `AiConnectionSecretChanged` (`set` or `cleared`), `AiConnectionDeactivated`, `AiConnectionActivated`; `AiConnectionTestRequested` (`entityType=AiConnectionTest`). Requests to a cloud provider: `AiCloudRequestSent` before and `AiCloudRequestAnswered` after, on the run, question, suggestion request or test they belong to. Never the address, the secret or any text.

## Mapping suggestions

Suggest mappings in the Map fields step's settings ([ADR 0031](adr/0031-suggest-mappings.md)). **Workflow authors and administrators.** The API records the request and queues the Worker, which sends one chat-completions POST to the model server's API connection (or, in Development only, to `AiExtract:DevModelUrl`). Only field **names** are stored and sent, never values. Nothing is applied: the author ticks suggestions in the dialog, they are added as rows, and saving the workflow is still the author's. The connection is an AI connection that allows Suggest mappings, or an API connection to a server inside the bank (ADR 0087).

| Method | Path | Success | Purpose |
|---|---|---|---|
| POST | `/api/v1/mapping-suggestions` | 202 `MappingSuggestion`, `Location` | Ask. Body `{ connection, model, sourceFields, targetFields }` |
| GET | `/api/v1/mapping-suggestions/{id}` | 200 `MappingSuggestion` | Poll. Only the person who asked sees a request; kept 24 hours (404 afterwards) |

- `connection`: an API connection key; `model`: the name the server knows (letters, digits and `. _ : / -`, at most 100). `sourceFields` (1 to 300) and `targetFields` (1 to 100): field paths (`customer.name`), trimmed, repeats dropped, at most 200 characters each.
- `MappingSuggestion`: `{ id, connection, model, status, code, message, suggestions: [ { from, to, transform } ], dropped, durationMs, requestedAt, completedAt }`; `status` is `Queued`, `Running`, `Succeeded` (suggestions maybe empty) or `Failed` (`code` and `message` are Verso's own, the `api.*` / `ai.*` codes of the Extract fields step, plus `ai.suggest_failed`). The model's answer is forced to a JSON schema whose values are enums of the sent names and the Map fields transforms; Verso checks it again and drops (and counts in `dropped`) any row with an unknown field or transform, or a template field already used. Never retried.
- Errors: 400 `validation` (`connection`, `model`, `sourceFields`, `targetFields`), 403 for other roles, 404 `mapping_suggestion.not_found`, 409 `mapping_suggestion.busy` (one request at a time per person; a request older than 5 minutes no longer blocks).
- Audited `MappingSuggestionRequested` (`entityType=MappingSuggestion`): connection, model and the two field counts, never the names.

## Assistant

The Assistant page ([ADR 0045](adr/0045-assistant.md)). **Every Verso role.** The API builds the workspace context the person's roles allow, records the question and queues the Worker, which sends one chat-completions POST to the API connection named by the API configuration `Assistant:Connection` with the model `Assistant:Model` (or, in Development only, to `AiExtract:DevModelUrl`). Questions and answers are kept 24 hours and only the person who asked reads them. The assistant changes nothing: it can propose actions the person applies. `Assistant:Connection` may also name an [AI connection](#ai-connections) that allows the Assistant; `provider` in the answer of `GET /api/v1/assistant` is then its provider, else null (ADR 0087).

| Method | Path | Success | Purpose |
|---|---|---|---|
| GET | `/api/v1/assistant` | 200 `Assistant` | Whether it is set up, the model, what it can see for this person, and their latest conversation of the last 24 hours |
| POST | `/api/v1/assistant/messages` | 202 `AssistantMessage`, `Location` | Ask. Body `{ conversationId?, question }` (no `conversationId` starts a new conversation) |
| GET | `/api/v1/assistant/messages/{id}` | 200 `AssistantMessage` | Poll. Only the person who asked; kept 24 hours (404 afterwards) |

- `Assistant`: `{ enabled, model, seen: { templates, workflows, runs24h, problems24h, archived30d, runData }, conversation: [AssistantMessage] }`.
- `AssistantMessage`: `{ id, conversationId, question, status, answer, actions: [ { kind, id, label } ], dropped, code, message, durationMs, askedAt, completedAt }`; `status` is `Queued`, `Running`, `Succeeded` or `Failed` (`code` and `message` are Verso's own, the `api.*` / `ai.*` codes of the Extract fields step, plus `ai.assistant_failed`). `kind` is `open-run`, `open-workflow`, `open-template` or `retry-run`; Verso keeps an action only when its id is a run, workflow or template of the context (a retry only for a run that Failed) and counts the others in `dropped`. The page applies a retry through `POST /api/v1/executions/{id}/retry`, so the person's own permission applies. The context sent to the model is never returned.
- The context: run counts of the last 24 hours per workflow and status; up to 15 Failed / Rejected runs with Verso's failure code and message and the failed step; up to 40 templates (data field paths) and 40 workflows (steps and settings); archive counts per category and metadata names of the last 30 days; for Auditors and Admins only, the input data of those runs, **masked** (personal-data keys and email / IBAN / long-number patterns). At most `Assistant:MaxContextChars` characters (default 40,000): over it, workflow step settings go first, then the oldest entries.
- Errors: 400 `validation` (`question`: 1 to 2,000 characters; `conversationId`: not one of this person's conversations of the last 24 hours), 404 `assistant.not_found`, 409 `assistant.not_set_up` / `assistant.busy` (one question at a time per person; one older than 5 minutes no longer blocks).
- Audited `AssistantQuestionAsked` (`entityType=AssistantMessage`): conversation id, connection, model, the question's and the context's sizes and whether run data was included; never the question, the context or the answer.

## SMS connections

SMS connections managed in Configuration, Connections (ADR [0018](adr/0018-sms-connections.md)). The provider is Brevo. **Administrators only** (the Admin role) for every endpoint below, including reading; the one exception is `sms-connection-options` (workflow authors and administrators). **"Test connection" sends one real SMS** to a number typed in the test. A connection can be used by the Send SMS workflow step (node `send-sms`, see the node table; ADR [0022](adr/0022-send-sms-step.md)) only when it is transactional, an administrator has switched `allowSending` on (off by default) and the number starts with one of its `allowedCountryPrefixes`.

| Method | Path | Success | Purpose |
|---|---|---|---|
| GET | `/api/v1/sms-connection-options` | 200 `SmsConnectionOption[]` | **Workflow authors and administrators.** Active connections ordered by name: `{ key, name, messageType, allowsSending }` and nothing else (no sender, prefixes, base address or secret flag) |
| GET | `/api/v1/sms-connections` | 200 `SmsConnection[]` | Active connections ordered by key. `?includeInactive=true` adds the deactivated ones |
| POST | `/api/v1/sms-connections` | 201 `SmsConnection`, `Location` | Create |
| PUT | `/api/v1/sms-connections/{id}` | 200 `SmsConnection` | Update (the key never changes) |
| POST | `/api/v1/sms-connections/{id}/deactivate` | 200 `SmsConnection` | Switch off (tests are refused while off) |
| POST | `/api/v1/sms-connections/{id}/activate` | 200 `SmsConnection` | Switch on |
| POST | `/api/v1/sms-connections/{id}/tests` | 202 `SmsConnectionTest`, `Location` | "Test connection": body `{ recipient }`; the Worker sends **one real SMS** (text `Verso test message`) to that number |
| GET | `/api/v1/sms-connections/tests/{testId}` | 200 `SmsConnectionTest` | Poll the result. Tests are kept for 24 hours (404 afterwards) |

- Request (create and update): `{ key, name, provider, baseUrl, sender, messageType, unicodeEnabled, organisationPrefix, timeoutSeconds, description, secret, allowSending, allowedCountryPrefixes }`. `key` on create only: lower-case letters, digits and hyphens, 2 to 64 characters, unique case-insensitively. `provider`: `brevo` (the default and only value). `baseUrl`: an **https** address with no login, query or fragment; default `https://api.brevo.com/v3`. `sender`: up to 11 letters and digits, or up to 15 digits. `messageType`: `transactional` (default) or `marketing`. `unicodeEnabled`: default true. `organisationPrefix`: optional, up to 100 characters. Timeout 15 s by default (1 to 120). `description`: up to 500 characters. `allowSending`: optional (omitted keeps it on update, `false` on create). `allowedCountryPrefixes`: optional text (omitted keeps it on update, empty on create): country dialling codes separated by comma, space or semicolon; a leading `+` or `00` is ignored; each is 1 to 4 digits and does not start with 0; repeats are dropped; at most 20; stored normalised as comma-joined codes in the order typed (for example `+357, 30` is stored as `357,30`; empty means **no country is allowed**: a Send SMS step through the connection is refused). Only administrators can send these fields (the whole section is administrators only).
- **The API key is write-only.** `secret` is required on create; on update omitted or null keeps the stored one and a value replaces it. No response, audit entry, log or history ever contains it; `SmsConnection` has only `hasSecret`. Stored AES-256-GCM encrypted with the master key `Secrets:MasterKey` (never in the database).
- Test request: `{ recipient }` in international format (optional `+` or `00`, then 8 to 15 digits, first 1 to 9; spaces, dots, dashes and brackets are ignored). The number is kept encrypted only until the Worker has used it, is never audited and never returned. A second test for the same connection within 30 seconds is refused.
- `SmsConnection`: `{ id, key, name, provider, baseUrl, sender, messageType, unicodeEnabled, organisationPrefix, timeoutSeconds, description, isActive, hasSecret, updatedAt, updatedBy, allowSending, allowedCountryPrefixes }`. `allowSending` (default `false`; existing connections are off) says whether a Send SMS step may use the connection; `allowedCountryPrefixes` is the normalised list described above, `""` when none.
- `SmsConnectionOption`: `{ key, name, messageType, allowsSending }`.
- `SmsConnectionTest`: `{ id, connectionKey, status, code, message, httpStatus, elapsedMs, messageId, smsCount, remainingCredits, requestedAt, completedAt }`; `status` is `Queued`, `Running`, `Succeeded` (any 2xx) or `Failed`. It never carries the phone number, the text, the provider's answer or the key. `code` and `message` are Verso's own: `sms.unauthorized`, `sms.invalid_recipient`, `sms.insufficient_credits`, `sms.rate_limited`, `sms.redirect_not_followed`, `sms.client_error`, `sms.server_error`, `sms.timeout`, `sms.unreachable`, `sms.certificate_untrusted`, `sms.blocked_address`, `sms.host_not_allowed` (`SmsConnections:AllowedHosts`), `sms.secret_unreadable`, `sms.recipient_unreadable`, `sms.connection_unavailable`, `sms.test_failed`.
- Errors: 400 `validation` (`key`, `name`, `provider`, `baseUrl`, `sender`, `messageType`, `organisationPrefix`, `description`, `timeoutSeconds`, `secret`, `allowedCountryPrefixes`, and `recipient` on a test; a key is refused with a message naming `Secrets:MasterKey` when no master key is set), 403 for any other role, 404 `sms_connection.not_found` / `sms_connection_test.not_found`, 409 `sms_connection.key_taken` / `sms_connection.inactive` / `sms_connection.test_too_soon` / `sms_connection.no_master_key`.
- Audited (`entityType=SmsConnection`): `SmsConnectionCreated`, `SmsConnectionUpdated` (changed field names only), `SmsConnectionSecretChanged` (`set`), `SmsConnectionSendingChanged` (`{ key, allowSending }`; also on create when switched on; never the prefixes; `allowSending` and `allowedCountryPrefixes` are also listed among the changed field names of `SmsConnectionUpdated`), `SmsConnectionDeactivated`, `SmsConnectionActivated`; and `SmsConnectionTestRequested` (`entityType=SmsConnectionTest`, never the number). Repeating the same change writes nothing.

## Mailbox connections

Mailbox connections managed in Configuration, Connections (ADR [0024](adr/0024-email-inbox-step.md)): Microsoft 365 (Graph), Gmail / Google Workspace, IMAP and POP3 (EWS is not supported). **Administrators only** (the Admin role) for every endpoint below, including reading; the one exception is `mailbox-connection-options` (workflow authors and administrators). An Email inbox step that names a connection makes the Worker read the mailbox (see the `email-inbox` row under Workflows); "Test connection" only lists folders.

| Method | Path | Success | Purpose |
|---|---|---|---|
| GET | `/api/v1/mailbox-connection-options` | 200 `MailboxConnectionOption[]` | **Workflow authors and administrators.** Active connections ordered by name: `{ key, name, provider, allowsReading }` and nothing else (no address, server, login or secret flag) |
| GET | `/api/v1/mailbox-connections` | 200 `MailboxConnection[]` | Active connections ordered by key. `?includeInactive=true` adds the deactivated ones |
| POST | `/api/v1/mailbox-connections` | 201 `MailboxConnection`, `Location` | Create |
| PUT | `/api/v1/mailbox-connections/{id}` | 200 `MailboxConnection` | Update (the key and the type never change) |
| POST | `/api/v1/mailbox-connections/{id}/deactivate` | 200 `MailboxConnection` | Switch off (tests are refused while off) |
| POST | `/api/v1/mailbox-connections/{id}/activate` | 200 `MailboxConnection` | Switch on |
| POST | `/api/v1/mailbox-connections/{id}/tests` | 202 `MailboxConnectionTest`, `Location` | "Test connection": the Worker signs in and **lists the folders only**; no message is read or changed |
| GET | `/api/v1/mailbox-connections/tests/{testId}` | 200 `MailboxConnectionTest` | Poll the result. Tests are kept for 24 hours (404 afterwards) |

- Request (create and update): `{ key, provider, name, address, server, port, security, userName, tenantId, clientId, timeoutSeconds, secret, clearSecret, allowReading }`. `key` and `provider` on create only. `provider` is `microsoft-365`, `gmail`, `imap` or `pop3`. `address` is the mailbox that is read (a plain address, no display name). IMAP / POP3 also need `server` (a host name; the port is its own field, 0 or empty uses 993 / 995, or 143 / 110 with STARTTLS), `security` (`tls` or `starttls`; **plain text is refused**) and `userName`. Microsoft 365 also needs `tenantId` and `clientId` (GUIDs). Fields a type does not use are stored empty.
- **The secret is write-only** (client secret, Gmail service-account key as JSON, or password). On update omitted or null keeps the stored one, a value replaces it, `clearSecret: true` removes it. No response, audit entry, log or history ever contains it; `MailboxConnection` has only `hasSecret`. Stored AES-256-GCM encrypted with `Secrets:MasterKey` (a secret is refused with a message naming it while none is set). A Gmail secret must have `client_email` and `private_key`.
- `allowReading` (default `false`) lets an Email inbox step read the mailbox; changing it is audited. Omitted or null on update keeps the saved value.
- `MailboxConnection`: `{ id, key, provider, name, address, server, port, security, userName, tenantId, clientId, timeoutSeconds, isActive, hasSecret, allowReading, updatedAt, updatedBy }`.
- `MailboxConnectionTest`: `{ id, connectionKey, status, code, message, folderCount, requestedAt, completedAt }`; `status` is `Queued`, `Running`, `Succeeded` or `Failed`. Failure codes (Verso's own wording, never the provider's text): `mailbox.login_failed`, `mailbox.access_denied`, `mailbox.not_found`, `mailbox.timeout`, `mailbox.unreachable`, `mailbox.certificate_untrusted`, `mailbox.secret_invalid`, `mailbox.secret_unreadable`, `mailbox.protocol_error`, `mailbox.server_not_allowed`, `mailbox.provider_unavailable`, `mailbox.connection_unavailable`. It never carries the address, server, login or secret.
- Errors: 400 `validation`; 404 `mailbox_connection.not_found`; 409 `mailbox_connection.key_taken` and `mailbox_connection.inactive` (testing a switched-off connection).
- Audited (`entityType=MailboxConnection`): `MailboxConnectionCreated`, `MailboxConnectionUpdated` (changed field names only), `MailboxConnectionSecretChanged` (`set` or `cleared`), `MailboxConnectionReadingChanged` (`{ key, allowReading }`), `MailboxConnectionDeactivated`, `MailboxConnectionActivated`, and `MailboxConnectionTestRequested` (`entityType=MailboxConnectionTest`). Never an address, server, login or secret.

## SFTP connections

SFTP connections managed in Configuration, Connections (ADR [0040](adr/0040-upload-to-sftp.md)). **Administrators only** (the Admin role) for every endpoint below, including reading; the one exception is `sftp-connection-options` (workflow authors and administrators). An Upload to SFTP step that names a connection makes the Worker upload the run's document (see the `upload-sftp` row under Workflows), and an SFTP folder input that names one makes the Worker read new files from it (ADR [0044](adr/0044-sftp-folder-input.md), the `sftp-folder` row); "Test connection" writes nothing.

| Method | Path | Success | Purpose |
|---|---|---|---|
| GET | `/api/v1/sftp-connection-options` | 200 `SftpConnectionOption[]` | **Workflow authors and administrators.** Active connections ordered by name: `{ key, name, allowsUploads, allowsReading }` and nothing else (no host, login, fingerprint or secret flag) |
| GET | `/api/v1/sftp-connections` | 200 `SftpConnection[]` | Active connections ordered by key. `?includeInactive=true` adds the deactivated ones |
| POST | `/api/v1/sftp-connections` | 201 `SftpConnection`, `Location` | Create |
| PUT | `/api/v1/sftp-connections/{id}` | 200 `SftpConnection` | Update (the key and the sign-in method never change) |
| POST | `/api/v1/sftp-connections/{id}/deactivate` | 200 `SftpConnection` | Switch off (tests and uploads are refused while off) |
| POST | `/api/v1/sftp-connections/{id}/activate` | 200 `SftpConnection` | Switch on |
| POST | `/api/v1/sftp-connections/{id}/tests` | 202 `SftpConnectionTest`, `Location` | "Test connection": the Worker connects, compares the host key, signs in and **counts the entries of the home folder**; nothing is written. With no fingerprint pinned it stops after reading the host key and does not sign in |
| GET | `/api/v1/sftp-connections/tests/{testId}` | 200 `SftpConnectionTest` | Poll the result. Tests are kept for 24 hours (404 afterwards) |

- Request (create and update): `{ key, name, host, port, userName, authMethod, hostKeyFingerprint, timeoutSeconds, secret, clearSecret, passphrase, clearPassphrase, allowUploads, allowReading }`. `key` and `authMethod` on create only. `host`: a host name or IPv4 address (letters, digits, `.`, `-`, `_`; no user, port, path or scheme). `port`: 0 or empty means 22. `authMethod`: `password` or `private-key`. `hostKeyFingerprint`: empty, or `SHA256:` + 43 base64 characters as `ssh-keygen -lf` prints it (surrounding spaces and trailing `=` are removed). `timeoutSeconds` 1–120, default 20.
- **The password, private key and passphrase are write-only.** `secret` is the password, or the private key in OpenSSH or PEM text (at most 16 KB); `passphrase` only for a private key. On update omitted or null keeps the stored one, a value replaces it, `clearSecret` / `clearPassphrase: true` removes it. No response, audit entry, log or history ever contains them; `SftpConnection` has only `hasSecret` and `hasPassphrase`. Stored AES-256-GCM encrypted with `Secrets:MasterKey` (refused with a message naming it while none is set).
- `allowUploads` (default `false`) lets an Upload to SFTP step use the connection; changing it is audited. Omitted or null on update keeps the saved value. A connection without a pinned fingerprint can't upload (`sftp.host_key_not_pinned`).
- `allowReading` (default `false`, ADR 0044) lets an SFTP folder input read files through the connection and move them to its processed and failed folders; changing it is audited. Omitted or null on update keeps the saved value. A connection without a pinned fingerprint is never read.
- `SftpConnection`: `{ id, key, name, host, port, userName, authMethod, hostKeyFingerprint, timeoutSeconds, isActive, hasSecret, hasPassphrase, allowUploads, allowReading, updatedAt, updatedBy }`.
- `SftpConnectionTest`: `{ id, connectionKey, status, code, message, presentedFingerprint, entryCount, requestedAt, completedAt }`; `status` is `Queued`, `Running`, `Succeeded` or `Failed`. `presentedFingerprint` is the host key the server showed (public), also on a failure once the server got that far. Failure codes (Verso's own wording, never the server's text): `sftp.host_key_not_pinned`, `sftp.host_key_mismatch`, `sftp.login_failed`, `sftp.key_invalid`, `sftp.timeout`, `sftp.unreachable`, `sftp.blocked_address`, `sftp.server_not_allowed` (`SftpConnections:AllowedServers`), `sftp.secret_unreadable`, `sftp.protocol_error`, `sftp.permission_denied`, `sftp.connection_unavailable`, `sftp.test_failed`.
- Errors: 400 `validation` (`key`, `name`, `host`, `port`, `userName`, `authMethod`, `hostKeyFingerprint`, `timeoutSeconds`, `secret`, `passphrase`); 403 for any other role; 404 `sftp_connection.not_found` / `sftp_connection_test.not_found`; 409 `sftp_connection.key_taken` and `sftp_connection.inactive`.
- Audited (`entityType=SftpConnection`): `SftpConnectionCreated`, `SftpConnectionUpdated` (changed field names only), `SftpConnectionSecretChanged` (`secret` or `passphrase`: `set` / `cleared`), `SftpConnectionUploadsChanged` (`{ key, allowUploads }`), `SftpConnectionReadingChanged` (`{ key, allowReading }`), `SftpConnectionDeactivated`, `SftpConnectionActivated`, and `SftpConnectionTestRequested` (`entityType=SftpConnectionTest`). Never a host, login, fingerprint or secret.

## FTPS connections

FTPS connections managed in Configuration, Connections (ADR [0064](adr/0064-ftps-folder-input.md)). **Administrators only** (the Admin role) for every endpoint below, including reading; the one exception is `ftps-connection-options` (workflow authors and administrators). An FTPS folder input that names a connection makes the Worker read new files from it (the `ftps-folder` row under Workflows), and an Upload to FTPS step makes it upload the run's document (ADR [0080](adr/0080-upload-to-ftps.md), the `upload-ftps` row); "Test connection" writes nothing. **FTPS only**: explicit (AUTH TLS) or implicit TLS, TLS 1.2 or 1.3, the data connections encrypted too; plain FTP is never used.

| Method | Path | Success | Purpose |
|---|---|---|---|
| GET | `/api/v1/ftps-connection-options` | 200 `FtpsConnectionOption[]` | **Workflow authors and administrators.** Active connections ordered by name: `{ key, name, allowsReading, allowsUploads }` and nothing else |
| GET | `/api/v1/ftps-connections` | 200 `FtpsConnection[]` | Active connections ordered by key. `?includeInactive=true` adds the deactivated ones |
| POST | `/api/v1/ftps-connections` | 201 `FtpsConnection`, `Location` | Create |
| PUT | `/api/v1/ftps-connections/{id}` | 200 `FtpsConnection` | Update (the key never changes) |
| POST | `/api/v1/ftps-connections/{id}/deactivate` | 200 `FtpsConnection` | Switch off (tests, reads and uploads are refused while off) |
| POST | `/api/v1/ftps-connections/{id}/activate` | 200 `FtpsConnection` | Switch on |
| POST | `/api/v1/ftps-connections/{id}/tests` | 202 `FtpsConnectionTest`, `Location` | "Test connection": the Worker connects over TLS, checks the certificate, signs in and **counts the entries of the login's working folder**; nothing is written |
| GET | `/api/v1/ftps-connections/tests/{testId}` | 200 `FtpsConnectionTest` | Poll the result. Tests are kept for 24 hours (404 afterwards) |

- Request (create and update): `{ key, name, host, port, userName, encryption, certificateThumbprint, timeoutSeconds, password, clearPassword, allowReading, allowUploads }`. `key` on create only. `host`: a host name or IP address (no user, port, path or scheme). `encryption`: `explicit` or `implicit` (anything else, `none` included, is refused). `port`: 0 or empty means 21 for explicit and 990 for implicit. `certificateThumbprint`: empty, or the SHA-256 of the server's certificate as 64 hex characters (colons, spaces and dashes are removed, stored in upper case). `timeoutSeconds` 1–120, default 20.
- **Certificate.** With a thumbprint pinned, only that certificate is accepted (a self-signed one included). Without one, the certificate must chain to a root the Worker's Windows trusts and name the host (revocation checked online; an unknown status is accepted).
- **The password is write-only.** On update omitted or null keeps the stored one, a value replaces it, `clearPassword: true` removes it. No response, audit entry, log or history ever contains it; `FtpsConnection` has only `hasPassword`. Stored AES-256-GCM encrypted with `Secrets:MasterKey`.
- `allowReading` (default `false`) lets an FTPS folder input read files through the connection and move them to its processed and failed folders; changing it is audited. Omitted or null on update keeps the saved value.
- `allowUploads` (default `false`, separate from `allowReading`) lets Upload to FTPS steps put files on the server; changing it is audited. Omitted or null on update keeps the saved value.
- `FtpsConnection`: `{ id, key, name, host, port, userName, encryption, certificateThumbprint, timeoutSeconds, isActive, hasPassword, allowReading, allowUploads, updatedAt, updatedBy }`.
- `FtpsConnectionTest`: `{ id, connectionKey, status, code, message, presentedThumbprint, certificateTrusted, entryCount, requestedAt, completedAt }`; `status` is `Queued`, `Running`, `Succeeded` or `Failed`. `presentedThumbprint` is the SHA-256 of the certificate the server showed (public) and `certificateTrusted` whether Windows trusts it for the host, also on a failure once the TLS handshake got that far. Failure codes (Verso's own wording, never the server's text): `ftps.certificate_mismatch`, `ftps.certificate_untrusted`, `ftps.tls_not_available`, `ftps.login_failed`, `ftps.timeout`, `ftps.unreachable`, `ftps.blocked_address`, `ftps.server_not_allowed` (`FtpsConnections:AllowedServers`), `ftps.secret_unreadable`, `ftps.protocol_error`, `ftps.permission_denied`, `ftps.connection_unavailable`, `ftps.test_failed`.
- Errors: 400 `validation` (`key`, `name`, `host`, `port`, `userName`, `encryption`, `certificateThumbprint`, `timeoutSeconds`, `password`); 403 for any other role; 404 `ftps_connection.not_found` / `ftps_connection_test.not_found`; 409 `ftps_connection.key_taken` and `ftps_connection.inactive`.
- Audited (`entityType=FtpsConnection`): `FtpsConnectionCreated`, `FtpsConnectionUpdated` (changed field names only), `FtpsConnectionSecretChanged` (`set` / `cleared`), `FtpsConnectionReadingChanged` (`{ key, allowReading }`), `FtpsConnectionUploadsChanged` (`{ key, allowUploads }`), `FtpsConnectionDeactivated`, `FtpsConnectionActivated`, and `FtpsConnectionTestRequested` (`entityType=FtpsConnectionTest`). Never a host, login, thumbprint or password.

## Printer connections

Network printers managed in Configuration, Connections (ADR [0084](adr/0084-print-document-ipp.md)). **Administrators only** (the Admin role) for every endpoint below, including reading; the one exception is `printer-connection-options` (workflow authors and administrators). The API never contacts a printer; the Worker does.

| Method | Path | Success | Purpose |
|---|---|---|---|
| GET | `/api/v1/printer-connection-options` | 200 `PrinterConnectionOption[]` | **Workflow authors and administrators.** Active printers ordered by name: `{ key, name, allowsPrinting, capabilities }` and nothing else |
| GET | `/api/v1/printer-connections` | 200 `PrinterConnection[]` | Active connections ordered by key. `?includeInactive=true` adds the deactivated ones |
| POST | `/api/v1/printer-connections` | 201 `PrinterConnection`, `Location` | Create |
| PUT | `/api/v1/printer-connections/{id}` | 200 `PrinterConnection` | Update (the key never changes) |
| POST | `/api/v1/printer-connections/{id}/deactivate` | 200 `PrinterConnection` | Switch off (tests and printing are refused while off) |
| POST | `/api/v1/printer-connections/{id}/activate` | 200 `PrinterConnection` | Switch on |
| POST | `/api/v1/printer-connections/{id}/tests` | 202 `PrinterConnectionTest`, `Location` | "Test connection": the Worker connects over TLS, checks the certificate and asks what the printer offers; **nothing is printed** |
| GET | `/api/v1/printer-connections/tests/{testId}` | 200 `PrinterConnectionTest` | Poll the result. Tests are kept for 24 hours (404 afterwards) |

- Body: `{ key, name, host, port, path, certificateThumbprint, authType, userName, timeoutSeconds, password, clearPassword, allowPrinting }`. `port` omitted, null or 0 is 631; `path` empty is `/ipp/print`; `authType` is `none` (default) or `basic`; `timeoutSeconds` 1 to 120 (default 20). Only IPP over TLS is possible.
- **The password is write-only.** On update omitted or null keeps the stored one, a value replaces it, `clearPassword: true` removes it, and so does `authType: none`. No response, audit entry, log or history ever contains it; `PrinterConnection` has only `hasPassword`.
- `allowPrinting` (default `false`) lets Print document steps print through the connection. Omitted or null on update keeps the saved value.
- `capabilities` is what the printer said at the last successful test, or null: `{ acceptsPdf, acceptingJobs, papers, trays, sides, colors, maxCopies }`, in the step's own words. It is cleared when the host, port or path changes.
- `PrinterConnectionTest`: `{ id, connectionKey, status, code, message, presentedThumbprint, certificateTrusted, capabilities, requestedAt, completedAt }`; `status` is `Queued`, `Running`, `Succeeded` or `Failed`, and `code` one of the `print.*` codes of the ADR.
- Errors: 400 `validation` by field; 403 for any other role; 404 `printer_connection.not_found` / `printer_connection_test.not_found`; 409 `printer_connection.key_taken` and `printer_connection.inactive`.
- Audited (`entityType=PrinterConnection`): `PrinterConnectionCreated`, `PrinterConnectionUpdated` (changed field names only), `PrinterConnectionSecretChanged` (`set` / `cleared`), `PrinterConnectionPrintingChanged` (`{ key, allowPrinting }`), `PrinterConnectionDeactivated`, `PrinterConnectionActivated`, and `PrinterConnectionTestRequested` (`entityType=PrinterConnectionTest`). Never a host, login, thumbprint or password.

## E-signature connections

DocuSign connections managed in Configuration, Connections (ADR [0042](adr/0042-request-e-signature.md)). **Administrators only** (the Admin role) for every endpoint below, including reading; the one exception is `signature-connection-options` (workflow authors and administrators). A Request e-signature step that names a connection makes the Worker send the run's document for signature (see the `request-signature` row under Workflows); "Test connection" sends nothing.

| Method | Path | Success | Purpose |
|---|---|---|---|
| GET | `/api/v1/signature-connection-options` | 200 `SignatureConnectionOption[]` | **Workflow authors and administrators.** Active connections ordered by name: `{ key, name, allowsSending }` and nothing else |
| GET | `/api/v1/signature-connections` | 200 `SignatureConnection[]` | Active connections ordered by key. `?includeInactive=true` adds the deactivated ones |
| POST | `/api/v1/signature-connections` | 201 `SignatureConnection`, `Location` | Create |
| PUT | `/api/v1/signature-connections/{id}` | 200 `SignatureConnection` | Update (the key never changes) |
| POST | `/api/v1/signature-connections/{id}/deactivate` | 200 `SignatureConnection` | Switch off (tests, new envelopes and the follow-up of sent ones are refused while off) |
| POST | `/api/v1/signature-connections/{id}/activate` | 200 `SignatureConnection` | Switch on |
| POST | `/api/v1/signature-connections/{id}/tests` | 202 `SignatureConnectionTest`, `Location` | "Test connection": the Worker signs in to DocuSign (JWT grant) and reads the account; nothing is sent |
| GET | `/api/v1/signature-connections/tests/{testId}` | 200 `SignatureConnectionTest` | Poll the result. Tests are kept for 24 hours (404 afterwards) |

- Request (create and update): `{ key, name, environment, integrationKey, userId, accountId, timeoutSeconds, privateKey, clearPrivateKey, allowSending }`. `key` on create only. `environment`: `demo` (DocuSign's developer sandbox, signing in at `account-d.docusign.com`) or `production` (`account.docusign.com`); the host is never typed. `integrationKey`, `userId`, `accountId`: GUIDs as DocuSign shows them. `timeoutSeconds` 1–120, default 30.
- **The private key is write-only**: the app's RSA private key in PEM text (at most 16 KB; parsed only in the Worker, which needs at least 2048 bits). On update omitted or null keeps the stored one, a value replaces it, `clearPrivateKey: true` removes it. No response, audit entry, log or history ever contains it; `SignatureConnection` has only `hasPrivateKey`. Stored AES-256-GCM encrypted with `Secrets:MasterKey` (refused with a message naming it while none is set).
- `allowSending` (default `false`) lets a Request e-signature step send envelopes through the connection; changing it is audited. Omitted or null on update keeps the saved value. Envelopes already sent are followed to the end with the switch off.
- `SignatureConnection`: `{ id, key, name, environment, integrationKey, userId, accountId, timeoutSeconds, isActive, hasPrivateKey, allowSending, updatedAt, updatedBy }`.
- `SignatureConnectionTest`: `{ id, connectionKey, status, code, message, accountName, requestedAt, completedAt }`; `status` is `Queued`, `Running`, `Succeeded` or `Failed`. Failure codes (Verso's own wording, never DocuSign's text): `signature.consent_required`, `signature.login_failed`, `signature.key_invalid`, `signature.account_not_found` (the user has no such account, or its address is not `https://*.docusign.net`), `signature.unauthorized`, `signature.rate_limited`, `signature.unreachable`, `signature.certificate_untrusted`, `signature.timeout`, `signature.bad_answer`, `signature.server_error`, `signature.secret_unreadable`, `signature.connection_unavailable`, `signature.test_failed`.
- Errors: 400 `validation` (`key`, `name`, `environment`, `integrationKey`, `userId`, `accountId`, `timeoutSeconds`, `privateKey`); 403 for any other role; 404 `signature_connection.not_found` / `signature_connection_test.not_found`; 409 `signature_connection.key_taken` and `signature_connection.inactive`.
- Audited (`entityType=SignatureConnection`): `SignatureConnectionCreated`, `SignatureConnectionUpdated` (changed field names only), `SignatureConnectionSecretChanged` (`set` / `cleared`), `SignatureConnectionSendingChanged` (`{ key, allowSending }`), `SignatureConnectionDeactivated`, `SignatureConnectionActivated`, and `SignatureConnectionTestRequested` (`entityType=SignatureConnectionTest`). Never an id or the key.

## Workflows

A workflow is a graph of steps: a trigger, then steps connected output → input. Its lifecycle is the same as a template's: **create** (a draft containing only an API submission trigger with default settings) → **save draft** (`If-Match`) → **publish** (version N, frozen) → **start draft** (copy of the latest published version). Every change is audited (`entityType=Workflow`).

| Method | Path | Success | Purpose |
|---|---|---|---|
| GET | `/api/v1/node-types` | 200 `NodeType[]` | Node catalog: type, category, ports, settings schema, defaults |
| GET | `/api/v1/workflows` | 200 page of `WorkflowSummary` | List of the active workflows, ordered by key. `?inactive=true` lists the deactivated ones instead |
| POST | `/api/v1/workflows` | 201 `Workflow`, `Location` | Create `{ key, name, description? }` |
| GET | `/api/v1/workflows/{id}` | 200 `Workflow` | Metadata |
| GET | `/api/v1/workflows/{id}/versions` | 200 `WorkflowVersionSummary[]` | History: draft first, then published newest first |
| GET | `/api/v1/workflows/{id}/versions/{versionId}` | 200 `WorkflowVersion` + `ETag` | One version |
| GET | `/api/v1/workflows/{id}/draft` | 200 `WorkflowVersion` + `ETag` | The draft |
| POST | `/api/v1/workflows/{id}/draft` | 201 `WorkflowVersion` + `ETag` | Start a draft from the latest published version |
| PUT | `/api/v1/workflows/{id}/draft` | 200 `WorkflowVersion` + new `ETag` | Save `{ definition }` (`If-Match`) |
| POST | `/api/v1/workflows/{id}/draft/validate` | 200 `WorkflowValidation` | Validate `{ definition }` (unsaved edits) or, without a body, the saved draft |
| POST | `/api/v1/workflows/{id}/draft/publish` | 200 `WorkflowVersion` (published) | Validate and freeze (`If-Match`) |
| POST | `/api/v1/workflows/{id}/test-runs` | 202 `Submission`, `Location` | Test run (ADR 0047): run `{ definition?, data }` in the Worker as a test, see [Test runs](#test-runs) |
| POST | `/api/v1/workflows/{id}/duplicate` | 201 `Workflow`, `Location` | Copy into a new workflow `{ key, name }`: starts as a draft with the source's current graph (its draft, else its latest published version), active; description copied, versions and runs not. 409 `workflow.key_taken`. Audited (`WorkflowDuplicated`) |
| POST | `/api/v1/workflows/{id}/deactivate` | 200 `Workflow` | Stop accepting new runs and the folder trigger's scanning, and move it to the deactivated list. Nothing is deleted; the key stays reserved; still editable |
| POST | `/api/v1/workflows/{id}/activate` | 200 `Workflow` | Accept runs again and return to the main list |
| DELETE | `/api/v1/workflows/{id}` | 204 | Administrators only (ADR 0057): delete for good a **deactivated** workflow that **never ran** (no execution, test runs included) and received no input (no folder file, upload, email attachment, deduplicate key, event wait or signature request). Its versions go, and its key becomes free. Audited (`WorkflowDeleted`, with the key, name and published versions' content hashes). 409 `workflow.delete_active` / `workflow.delete_has_runs` / `workflow.delete_has_records` |

- `key`: 2–48 characters, lower-case letters, digits and single hyphens, starting with a letter (`invoice-standard`). Unique; never changes; used in the submission URL `POST /api/v1/workflows/{key}/executions` ([Executions](#executions)).
- Errors: 404 `workflow.not_found` / `workflow.version_not_found`, 409 `workflow.key_taken` / `workflow.no_draft` / `workflow.draft_exists` / `workflow.nothing_published` / `workflow.invalid`, 412 / 428 as for templates. Submitting to a deactivated workflow is 409 `workflow.inactive` ([Executions](#executions)).
- `WorkflowSummary` also carries `manualRun`: `{ "ask": string | null, "field": string, "start": string }` when the workflow is active and its latest published version starts with a Manual trigger (one of its inputs, ADR 0055; the Run… dialog asks `ask`, or only confirms when it is null, and sends the value as text under the data path `field`, with `start`, the step's node id); null otherwise.
- `WorkflowSummary` also carries `form`: `{ "name": string, "fields": [ { "label", "path", "type", "required", "options": string[] } ], "start": string }` when the workflow is active and its latest published version starts with a Form submission step for signed-in staff whose fields can all be filled in (the Fill in form… dialog shows them and sends each answer under its `path`, with `start`, ADR 0043 / 0055); null otherwise.
- `WorkflowSummary` also carries `acceptsUpload`: true when the workflow is active and its latest published version starts with a File upload step for signed-in staff that accepts at least one type, exactly the workflows `POST …/uploads` takes ([File upload](#file-upload)).
- `WorkflowSummary` and `Workflow` carry `isActive`. Both state endpoints need the WorkflowAuthoring role, are audited (`WorkflowDeactivated`, `WorkflowActivated`) and are idempotent (repeating one changes nothing and writes no second entry). Runs already started carry on. See [ADR 0008](adr/0008-deactivate-workflows.md).

### Definition

```json
{ "nodes": [ { "id": "validate", "type": "validate", "title": "Validate invoice data", "position": { "x": 260, "y": 80 },
               "config": { "required": ["invoice.number"], "types": [ { "field": "invoice.date", "type": "date" } ] } } ],
  "edges": [ { "id": "e1", "source": "trigger", "sourcePort": "out", "target": "validate", "targetPort": "in" } ] }
```

Saving checks only the **structure** (400 `validation` with paths like `definition.nodes[0].id`): ids of 1–64 `A–Z a–z 0–9 - _`, unique; numeric positions; `config` an object; no unknown properties; at most 200 nodes and 400 edges; at most 500,000 characters. An unfinished graph can be saved; it is stored exactly as sent.

### Node types

| `type` | Category | Inputs → outputs | Settings |
|---|---|---|---|
| `api-trigger` ("API submission") | input | — → `out` | `path` (required; mock path such as `/hooks/invoices`, shown as `https://mock.verso.local/…`; nothing listens there, real runs use `POST /api/v1/workflows/{key}/executions`); `auth` (required; `none`, `api-key`, `hmac-sha256`, `oauth2`, `mtls`; descriptive only, not enforced); `expectedSchema` and `samplePayload` (optional JSON objects, ≤ 20 000 chars each; the designer checks the sample against the schema and suggests the sample's field names in later steps; real submissions are not checked against either). New workflows start with these settings filled in. |
| `erp-connector` ("ERP connector") | input | — → `out` | `system` (`dynamics-365`, `sap-s4hana`, `oracle-netsuite`), `entity` (record type, required, ≤ 100 chars), `mode` (`on-post`, `every-15-minutes`, `nightly`). **Simulated**: no ERP is connected and nothing polls it; runs are submitted to `POST /api/v1/workflows/{key}/executions` exactly as with `api-trigger`, and the step passes the submitted data on. A workflow can start with it next to other kinds of input (ADR 0055). |
| `file-upload` ("File upload") | input | — → `out` | `accept` (required: a comma-separated list of `PDF`, `XML`, `CSV`, `JSON`, `TXT`, `DAT` (ADR 0069), `PNG`, `JPG`, `TIFF`, `XLSX`, `ZIP` (ADR 0072), `7Z`, `RAR` (ADR 0072 addendum 1; archives only with the types allowed inside them, such as `ZIP, PDF`), each at most once, e.g. `PDF, XML, CSV`), `zipBadEntries` (`refuse-zip` default: one file inside the ZIP the step can't take refuses the whole ZIP; `skip`: such files are left out), `maxSize` (`1mb`, `10mb`, `25mb`; never above `Limits:MaxUploadBytes`), `who` (`staff`: signed-in operators and administrators). A signed-in operator uploads one file with `POST /api/v1/workflows/{key}/uploads` ([File upload](#file-upload)); it is checked against these settings and a run starts whose input is a reference to the file (ADR 0023). **Real**: the Worker takes the staged file into the document store; result `{ fileName, contentType, size, sha256 }`; failures `upload.missing` and `upload.expired` are final ([File upload](#file-upload)). Runs can still be submitted to `POST /api/v1/workflows/{key}/executions`. Versions published earlier with `100mb` or another `who` stay valid: the size is clamped to the ceiling, and another `who` makes the workflow refuse uploads (`upload.not_available`). |
| `sftp-folder` ("SFTP folder") | input | — → `out` | ADR [0044](adr/0044-sftp-folder-input.md). `connection` (an SFTP connection key, or empty), `host` (only without a connection: a plain host name such as `sftp.example.com`, no user name, password or URL; required then), `folder` (required, starts with `/`, no empty, `.` or `..` parts), `pattern` (optional, `*` and `?` with letters, digits, `.`, `_`, `-`, case-insensitive; empty reads every file), `poll` (`every-minute`, `every-5-minutes`, `every-15-minutes`, `hourly` or `custom`, the Folder input's choices) and `pollMs` (with `custom`, required then: 15000–86400000 milliseconds; the Worker looks for due checks every 15 seconds), `processedFolder` and `failedFolder` (required with a connection, default `/inbound/processed` and `/inbound/failed`, each different from `folder`). **With a connection** whose "Allow workflows to read files" is on and whose host key is pinned, the Worker polls the folder at the step's interval (one Worker per workflow, `ingestion.SftpWatches`), reads each matching file unchanged for `SftpInput:MinFileAge` (1 min; at most `SftpInput:MaxFilesPerPoll` 25 per poll and `SftpInput:MaxFileBytes` 10 MB) and starts ONE run per file (run key `sftp:` + 32 hex of connection, folder, name, size and time; actor `verso.sftp-folder`): a `.json` object is the data, `.xml` / `.csv` become `{ "content": "<text>" }`, `.xlsx` the CSV text of its first sheet, `.txt` / `.dat` `{ "content", "contentEncoding" }` (the text untrimmed with `utf-8`, or the bytes as base64 with `base64` when not UTF-8, ADR 0069); the file is then moved to `processedFolder`, or to `failedFolder` when it can't start a run (`SftpFileRejected` with `file.empty`, `file.unsupported_type`, `file.invalid_json`, `file.too_large`, `file.data_refused`); a name already in the target folder gets the run key's first 8 hex characters; nothing is deleted or overwritten. A failed poll keeps its code and is audited `SftpPollFailed` once per outage; `SftpFilesReceived` counts started runs; publish audit `sftpReads`. **Without a connection: simulated**, nothing connects and runs come only from `POST /api/v1/workflows/{key}/executions`. The step passes the submitted data on. **ZIP files** (ADR [0072](adr/0072-zip-input.md)): `zip` (`refuse` default, every step saved before: a `.zip` goes to the failed folder; `unpack`: each file inside starts its own run, with the data it would give alone plus `zip { name, entry, number, of }`, the ZIP moved once after every run started), `zipBadEntries` (`refuse-zip` default / `skip`), `archiveFormats` (`zip` default: only ZIP; `zip-7z-rar`: also 7z and RAR, addendum 1; `zip.format` in the run data says which); limits and `zip.*` codes as for [File upload](#file-upload); audit `ZipUnpacked`. |
| `ftps-folder` ("FTPS folder") | input | — → `out` | ADR [0064](adr/0064-ftps-folder-input.md). `connection` (an FTPS connection key, required: there is no simulated FTPS input), `folder` (required, starts with `/`, no empty, `.` or `..` parts), `pattern`, `poll`, `pollMs`, `processedFolder` and `failedFolder` as for `sftp-folder`. With a connection whose "Allow workflows to read files" is on, the Worker polls the folder at the step's interval (one Worker per workflow, `ingestion.FtpsWatches`; settings section `FtpsInput`, same names and defaults as `SftpInput`) and starts ONE run per file exactly as the SFTP folder input does (run key `ftps:` + 32 hex; actor `verso.ftps-folder`); rejected files are moved to `failedFolder` and audited `FtpsFileRejected`; `FtpsFilesReceived` counts started runs, a failed poll is audited `FtpsPollFailed` once per outage (`ftps.reading_not_allowed`, `ftps.certificate_mismatch`, `ftps.login_failed`, `ftps.folder_not_found`, `ftps.permission_denied`, `ftps.workflow_unavailable`, ...); publish audit `ftpsReads`. A run can also be submitted through `POST /api/v1/workflows/{key}/executions`. The step passes the submitted data on. **ZIP files** (ADR [0072](adr/0072-zip-input.md)): `zip` (`refuse` default, every step saved before: a `.zip` goes to the failed folder; `unpack`: each file inside starts its own run, with the data it would give alone plus `zip { name, entry, number, of }`, the ZIP moved once after every run started), `zipBadEntries` (`refuse-zip` default / `skip`), `archiveFormats` (`zip` default: only ZIP; `zip-7z-rar`: also 7z and RAR, addendum 1; `zip.format` in the run data says which); limits and `zip.*` codes as for [File upload](#file-upload); audit `ZipUnpacked`. |
| `email-inbox` ("Email inbox") | input | — → `out`, `failed` | ADR [0024](adr/0024-email-inbox-step.md). `connection` (a mailbox connection key; empty keeps the step **simulated**: runs are submitted to `POST /api/v1/workflows/{key}/executions` and the step passes the data on, and then `mailbox`, a plain address, is required instead), `folder` (required; the Gmail label; POP3 ignores it), `attachments` (default on), `accept` (attachment types, as File upload; default `PDF, XML, CSV`), `maxSize` (`1mb` / `10mb` / `25mb`), `requireAttachment` (default off), `senders` (optional addresses or `@domains`, comma-separated), `subjectContains` (optional), `afterProcessing` (`move` (default), `read`, or `delete` for POP3 only), `processedFolder` (default `Processed`, created when missing). **With a connection the Worker polls the mailbox** (`Mailbox:PollInterval`, default 1 minute, one Worker per mailbox at a time) and starts ONE run per new email that passes the filters (at most `Mailbox:MaxMessagesPerPoll`, 25), with run key `mail:` + 32 hex characters (a hash of the connection, folder and the provider's message id; never a second run for the same email) and data `{ mail: { from, to, subject, receivedAt, text }, attachments: [ { id, fileName, contentType, size, sha256 } ], rejectedAttachments: [ { name, reason } ] }` (the text is plain text, HTML converted, cut to fit the data limit; at most 10 attachments, each checked by extension, leading bytes and size, staged in the database for 24 hours, never in the data). The email is marked processed only after its run exists; a failed marking is retried at the next poll. A message that can't be read (`mail.too_large` above `Mailbox:MaxMessageBytes`, 50 MB, or `mail.unreadable`) starts no run, is audited `EmailRejected` and marked processed. The step copies the attachments into the document store and drops the staged bytes; `failed` when `requireAttachment` is on and none was accepted (unconnected: Rejected `data.mail_no_attachment`); `mail.attachment_missing` / `mail.attachment_expired` fail the run (never retried). Result: `{ attachments (count), files: [ { fileName, size } ], rejected: [ { name, reason } ] }`, never the sender, subject or text (the run view lists the files; people allowed to see the run input find the sender and subject there). In the designer, `connection` is a dropdown of `/api/v1/mailbox-connection-options` with "None (simulated)"; a mailbox whose reading is off is marked. Audit: `EmailReceived` (counts), `EmailRejected` (reason code), `MailboxPollFailed` (code, once per outage); the publish audit records `mailboxReads` (connection, folder, filters, after-processing). **ZIP, 7z and RAR attachments** (ADR [0072](adr/0072-zip-input.md) and addendum 1): with `ZIP`, `7Z` or `RAR` in `accept` (only together with the types allowed inside), an accepted ZIP is replaced, in place, by the files inside it, each checked like an attachment and counted against the attachment limit; files the step can't take are listed in `rejectedAttachments` as `zip name / file name`, a ZIP that can't be read with its `zip.*` code; audit `ZipUnpacked`. |
| `database-query` ("Database query" **input**; not the "Query database" step below) | input | — → `out` | ADR [0025](adr/0025-database-query-input.md). `connection` (a Database connection key; empty keeps the step **simulated**, and then `conn` (the name of a shared connection, ≤ 100 chars), `query` (≤ 4000 chars, must start with `SELECT`) and `params` (a JSON object as text) are required: no database is queried and runs are submitted to `POST /api/v1/workflows/{key}/executions`). With a connection: `sql` (required, one `SELECT` checked by SqlGuard, **no `@parameters`**: it runs before any run data exists), `keyColumn` (required, the column whose value identifies a row), `cron` (required, five fields; numbers, `*`, ranges, steps, lists, `JAN`–`DEC`, `SUN`–`SAT`, `?`; `L`, `W` and `#` refused; a schedule that never comes round is refused), `tz` (`Europe/Nicosia`, `UTC`, `Europe/Luxembourg`), `maxRows` (1 to 100, default 100), `timeoutSeconds` (1 to 60, default 30). **Real with a connection**: at each scheduled time (one Worker per workflow; a time missed while no Worker ran is not caught up) the Worker runs the SELECT read-only and rolled back, as the Query database step does, and starts ONE run per row whose key column holds text, a whole or decimal number, a GUID or a date (≤ 200 chars) and whose run key `dbrow:` + 32 hex characters (a hash of the connection, key column and key value) has no run yet, with data `{ row: { column: value, ... } }`, started by `verso.database-input`. Other rows are skipped (audit `DatabaseRowsSkipped`, count and reason). A failed poll (`db.*`, `sql.*`, `dbinput.key_column_missing`) is retried after `DatabaseInput:RetryInterval` (5 minutes, never after the next scheduled time) and audited `DatabasePollFailed` once per outage; `DatabaseRowsReceived` counts the runs of each poll. The query should return only rows that still need a run. The step itself passes the data on. In the designer, `connection` is the database connection dropdown with "None (simulated)"; the simulated settings show only while it is None. The publish audit records `databasePolls` (connection, sql, keyColumn, cron, tz). |
| `form-submission` ("Form submission") | input | — → `out`, `failed` | ADR [0043](adr/0043-form-submission.md), [0070](adr/0070-form-conditions-lists-files.md), [0071](adr/0071-public-customer-forms.md). `name` (required, ≤ 100 chars), `access` (`staff` = Signed-in staff; `portal-customers` = Customers (personal link), filled in through a link a Create form link step made, ADR 0071), `fields` (up to 40 rows of `{ label (≤ 100 chars), path (a data path), type (`text`, `number`, `date`, `yes-no`, `choice`, `list`, `file`), options (for `choice`: 1..20 different comma-separated values, each ≤ 100 chars), required, section, min, max, accept, maxSize, showField, showOp, showValue }`; paths unique and not inside one another within the form or within a section), `sample` (a JSON object as text, ≤ 4000 chars; required only while there are no fields). **Show when** (ADR 0070): a field with `showField` (an earlier field of the form, or of its own section) and `showOp` (`filled`, `empty`, `equals`, `not-equals`, `greater`, `greater-or-equal`, `less`, `less-or-equal`; `showValue` for the comparisons, compared as in ADR 0062) is asked only when the rule holds; an answer to a hidden field is an issue `form.answer_unexpected`, and a hidden required field is not required. **Repeating sections**: a `list` field (at most 5) is a section whose fields name it in `section`; it repeats `min`..`max` times (0..50, max ≥ 1, at most 40 rows in all) and is sent as a list of objects; issues name the item (`holders[1].name`, "item 2 of 'Holders'"). **Files** (staff forms only, `form.file_on_public` otherwise): a `file` field has `accept` (PDF, XML, CSV, JSON, TXT, PNG, JPG, TIFF; PDF when empty) and `maxSize` (`1mb` / `10mb` / `25mb`); the dialog stages the file at once with `POST /api/v1/workflows/{key}/form-files` ([Form files](#form-files)) and sends its id; at most 10 file answers; the step takes each staged file into the document store as the run's own (staging key `staging/{run}/{step}-f{n}{ext}`), and Extract fields / Classify document with source `attachment`, Assemble document pack `received` and Human review use them; a file id that isn't a form file of this workflow staged by the run's submitter, of an accepted type and size, fails the run `form.file_unavailable` (final). **Real with fields**: an Operator or Admin chooses **Fill in form…** on the workflow's card (active workflows whose latest published version starts with this step for staff: `form` in `WorkflowSummary`), fills in the form, and the run is submitted through `POST /api/v1/workflows/{key}/executions` with each answer under its path (numbers as numbers, dates `yyyy-MM-dd`, yes / no `true` / `false`, sections as lists, files as their staged id, empty and hidden answers left out). A customer form is answered on the public page ([Customer forms](#customer-forms)). The step checks the data, whoever submitted it: a required answer missing or blank (`form.answer_missing`), an answer of the wrong type (`form.answer_invalid`: text over 1,000 chars, not a number, not a real date, not true / false, not exactly one of the choices, a list outside min..max) or a hidden answer (`form.answer_unexpected`) takes `failed` (unconnected: Rejected `data.form_invalid`). Result `{ fields }` (count) plus `issues: [{ code, message, field }]` and `files` (count), messages naming the label and path, never the value. Without fields (every step saved before) the step stays **simulated**: it passes the submitted data on and never takes `failed`. |
| `request-form` ("Create form link") | process | `in` → `created`, `failed` | ADR [0071](adr/0071-public-customer-forms.md). `workflow` (required: the key of a workflow whose input is a customer form with fields), `expiresDays` (1..30, default 7), `carry` (up to 20 lines `name = data.path`: plain values copied into the form's run under `formRequest.<name>`, ≤ 4,096 characters together), `resultName` (default `formLink`). Makes one personal, one-use link and merges `{ url, expiresAt }` under the result name, for a following Send email or Send SMS (`{{formLink.url}}`). A carried value missing or not plain takes `failed` (unconnected: Rejected `data.form_link_invalid`). The run fails, final, with `form_link.target_invalid` (target inactive, unpublished, or not starting with a customer form with fields) or `form_link.not_configured` (the Worker has no https `PublicForms:BaseUrl` or no `Secrets:MasterKey`). A resumed run gets the same link (one per run, step and loop item). Test runs simulate it (`<base>/f/test-link`, no link stored). Audit `FormLinkCreated` (request id, target), publish audit `formLinks`. |
| `scheduled-trigger` ("Scheduled trigger") | input | — → `out` | `cron` (required, five fields: minute hour day-of-month month day-of-week, e.g. `0 1 * * *`; only letters, digits and `* / , ? # -`), `tz` (`Europe/Nicosia`, `UTC`, `Europe/Luxembourg`). `enabled` (boolean; absent means off), `data` (optional text, a JSON object, ≤ 4000 chars, copied into every run; the key `schedule` is reserved and the data must never hold a secret). **Real when `enabled` is on** (ADR [0026](adr/0026-scheduled-trigger.md)): the Worker (`ScheduledTriggerService`, every 15 seconds) starts ONE run at each time of the cron in the step's time zone, for an active workflow whose latest published version starts with this step; one Worker per workflow (conditional-update lock on `ingestion.ScheduleWatches`); run key `sched:` + the scheduled time in UTC as `yyyyMMddHHmm` (one time never starts a second run), started by `verso.scheduled-trigger`; run data `{ "schedule": { "scheduledFor", "cron", "tz" }, …the starting data }`, `scheduledFor` being the scheduled time, not the moment the Worker noticed it. Missed times are not caught up (a due time older than five minutes is skipped); a failed start is retried after `ScheduledTrigger:RetryInterval` (default 1 minute, at least 10 seconds) until the next time, and audited `ScheduledRunFailed` once per outage; `ScheduledRunStarted` is audited per run; the publish audit records `scheduledRuns` (cron and time zone, not the data). Switched off (and for every workflow published before ADR 0026) the step stays **simulated**: nothing fires and runs are submitted to `POST /api/v1/workflows/{key}/executions`. No endpoint of its own. |
| `folder-input` ("Folder input") | input | — → `out` | `sourcePath` (required: the folder to scan, typed as an absolute path as the **Worker's** server sees it: `D:\Invoices\in`, `\\fileserver\share\in` or `/mnt/verso/in`; at most 400 characters; no `.` or `..` parts, no wildcards), `pattern` (required, such as `*.json`; `*` and `?`, no path parts, not starting with `.`), `includeSubfolders` (boolean), `interval` (`every-minute`, `every-5-minutes`, `every-15-minutes`, `hourly`), `processedPath` and `failedPath` (required folders the files move to, typed the same way). **Real**: the Worker scans the folder and starts a run per file (JSON objects, or XML and CSV text passed to a Parse step, or an Excel workbook (`.xlsx`) as the CSV text of its first sheet, ADR 0063, or a `.txt` / `.dat` file such as a fixed-width file as `{ "content", "contentEncoding" }`, ADR 0069); see [Folder input](#folder-input). There are no credential settings: folders are reached as the Worker's service identity. Processed or failed files must not land where the trigger scans. Workflows saved when folders were chosen from approved locations keep working: they carry `sourceLocation`/`sourceSubfolder` (and the processed/failed equivalents) instead of a path, which the designer no longer shows; a typed path takes precedence. `duplicates` (`skip`, the default and every step saved before: a file whose content already ran goes to the failed folder as `file.duplicate`; `run-again`: every file starts its own run, ADR 0001 addendum 5; pair it with Overwrite in the output step). Runs can still also be submitted to `POST /api/v1/workflows/{key}/executions`. **ZIP files** (ADR [0072](adr/0072-zip-input.md)): `zip` (`refuse` default, every step saved before: a `.zip` goes to the failed folder; `unpack`: each file inside starts its own run, with the data it would give alone plus `zip { name, entry, number, of }`, the ZIP moved once after every run started), `zipBadEntries` (`refuse-zip` default / `skip`), `archiveFormats` (`zip` default: only ZIP; `zip-7z-rar`: also 7z and RAR, addendum 1; `zip.format` in the run data says which); limits and `zip.*` codes as for [File upload](#file-upload); audit `ZipUnpacked`. |
| `manual-trigger` ("Manual trigger") | input | — → `out` | `ask` (optional, ≤ 100 chars: what the person is asked to enter, e.g. `Invoice number`), `field` ("Value field", optional data path, default `input`: where the typed value goes, as text), `who` (optional, `template-leads`, `credit-control`, `workspace`: a team shown for information only). An Operator or Admin chooses **Run…** on the workflow's card (active workflows whose latest published version starts with this step: `manualRun` in `WorkflowSummary`), types the value, and the run is submitted through `POST /api/v1/workflows/{key}/executions` with the value under `field` (nested for a dotted path), or with `{}` after a confirmation when `ask` is empty. The step passes the submitted data on. |
| `parse` ("Parse JSON / XML / CSV") | process | `in` → `success`, `failed` (optional; taken when the content can't be parsed, and the run then ends **Rejected** with `data.unparseable` unless the port is connected) | `source` (required, a data path, default `content`: the field of the submitted data that holds the file's content as text), `format` (`auto`, `json`, `xml`, `csv`, `fixed`; auto looks at the first character: `{`/`[` JSON, `<` XML, otherwise CSV, and never chooses `fixed`), `encoding` (`utf-8`: the field is the text itself; `windows-1253`, `iso-8859-1`, `ibm037` (EBCDIC) or `ibm875` (EBCDIC, Greek): the field is the file's bytes as base64; with the default `source`, a top-level `contentEncoding` from a Verso input (ADR 0069) says instead whether `content` is the text (`utf-8`: its UTF-8 bytes are read in the chosen code page) or base64 (`base64`; `utf-8` chosen then fails `parse.encoding`)), `recordPath` (optional dotted names down to the record, e.g. `invoices.invoice`), `numbers` (boolean, default true: plain decimals such as `4797.28` in XML/CSV become numbers; `007` or `12,5` stay text). **Real.** On success the run's data **is replaced** by the parsed record, so later steps (Validate, Generate PDF, file name and archive patterns) read the parsed fields; the submitted payload stays as submitted in the history. `records` (`one`, the default and every step saved before: a run handles one record, a list is accepted only with exactly one entry, so a CSV then needs a single data row, otherwise `parse.not_single`; `all`, ADR 0063: the run's data becomes `{ "<listField>": [ …every record… ] }` (a single object is a list of one, each item must be an object, at most 10 000) for a For each step), `listField` (with `all`, a plain name, default `rows`). An Excel workbook reaches this step as the CSV text of its first sheet (Folder input, SFTP folder input, File upload; ADR 0063). XML: the root element's name is kept as the top-level property (use `recordPath` to step into it); child elements become properties, repeated names become an array (a single occurrence is an object, not a list), attributes become `@name`, text beside attributes `#text`, namespaces are dropped, DTDs are refused. CSV: the first row names the columns, the delimiter (`,` `;` tab `\|`) is detected, quoted fields may hold delimiters and line breaks. Limits: depth 32, 10 000 CSV rows. The step's result holds the detected `format` (with `all` also the number of `records`), or on failure `issues: [{ code, message }]` (`parse.no_content`, `parse.encoding`, `parse.invalid`, `parse.record_not_found`, `parse.not_single`, `parse.not_record`, `parse.too_deep`, `parse.too_large`, `parse.list_field`); messages give a line, row or setting and never echo content. **Fixed-width** (`format` `fixed`, ADR 0069): `layout` (required, at most 20 000 characters: one field per line `name = start-end | type`, positions from 1 counting characters after decoding, at most 4 000; types `text` (trimmed, the default), `text keep`, `number` / `number N` (digits, optional sign at either end, padding spaces, N implied decimals 0..9, blank = null), `zoned` / `zoned N` (COBOL signed zoned decimal: the last character `{` `A`..`I` positive, `}` `J`..`R` negative), `date P` (P one of `yyyyMMdd`, `ddMMyyyy`, `MMddyyyy`, `yyMMdd`, `ddMMyy`, `yyyy-MM-dd`, `dd/MM/yyyy`, `dd.MM.yyyy`; two-digit years 2000â€“2069 / 1970â€“1999; blank or zeros = null; written `yyyy-mm-dd`); optional sections `[code = name]` (exactly one record, an object) and `[code = name[]]` (a list), at most 10 sections of 100 fields), `recordTypeAt` (with sections: `start` or `start-end` of the record code), `recordLength` (optional 1..4 000: a file without line breaks cut into records of that length, `parse.record_length` otherwise), `checks` (optional, with sections: lines `trailer.count = count rows`, `trailer.total = sum rows.amount`, optionally `where field = value` on a text field). Without sections the records are a list (`records` applies as for CSV); with sections the data is one object `{ header: {â€¦}, rows: [â€¦], trailer: {â€¦} }` and `records` must be `one`. Spaces inside lines are kept, blank lines at the ends dropped, a short line read as padded with spaces. One value its type can't read fails the file `parse.fixed_value` (line or record, field and positions, never the value); also `parse.layout` (also a validation error at publish, `config.invalid` on the setting), `parse.unknown_record`, `parse.record_count`, `parse.check_failed`; at most 10 000 records per list. With sections the result adds `sections` (each section's record count). |
| `map-fields` ("Map fields") | process | `in` → `success`, `failed` (optional; taken when a value cannot be transformed, and the run then ends **Rejected** with `data.unmappable` unless the port is connected) | `rows`: a list (max 100) of `{ from, to, transform }`: `from` and `to` are dotted data paths, `transform` is `as-is`, `trim`, `uppercase`, `number` (a JSON number, or text holding a plain decimal such as `4797.28` or `12,5`; thousands separators are not guessed), `round2` (a number rounded to 2 decimals, midpoint away from zero) or `date` (reads `YYYY-MM-DD`, `dd/MM/yyyy`, `dd.MM.yyyy`, `dd-MM-yyyy`, `yyyy/MM/dd`, `yyyyMMdd` or an ISO date-time, and writes `YYYY-MM-DD`). **Real.** Sources are read from the data the step received (row order does not matter); the results are merged over that data: destination objects merge, other values are replaced, and fields no row mentions stay for later steps. A source that is not in the data is skipped. The step needs at least one row to publish; template fields without a row give a warning when the workflow is validated, not an error: the fields are those of the data model of the first template a Generate PDF step uses (its latest published version: every scalar field, and each list as one field), and nothing is checked while that template has no published version. The designer shows the same list from the template's latest version, draft included On failure the result holds `issues: [{ code: "map.transform", message, field: "rows[n]" }]` (or `map.not_record` when the data is not an object); messages name the row and transform and never echo values. |
| `transform` ("Transform data") | process | `in` → `success`, `failed` (optional; taken when a rule can't be applied, and the run then ends **Rejected** with `data.untransformable` unless the port is connected) | `rules`: a list (max 100) of `{ target, operation, a, b, text }`. `target` is a dotted data path the result is written to; `a` and `b` are operands, each a dotted data path or a plain number (`19`, `-0.5`); `text` is a pattern. `operation`: `copy` (A), `text` (builds a string from `text`, which may hold `{{field}}` and `{{field\|filter}}` tokens like file name patterns; a field with no value fails the rule), `add`, `subtract`, `multiply`, `divide` (A and B; a number may be JSON or text holding a plain decimal; decimal arithmetic), `round` (A to B decimals, 0 to 8, default 2, midpoint away from zero), `trim`, `uppercase`, `lowercase` (A; non-text values pass through unchanged), `date` (A, same formats as Map fields' `date`, written as `YYYY-MM-DD`), `default` (A, or `text` when A is missing, null or blank; a numeric `text` becomes a number) and `remove` (deletes the target; a missing target is fine). **Real**, and deliberately not the prototype's JSONata / JavaScript expression box: Verso never runs author-written code, so the prototype's free-form expression is replaced by this fixed set of rules. Rules run top to bottom and each sees what the rules above it wrote (so a total can be added up and then rounded); results are merged over the data like Map fields (destination objects merge, other values are replaced, fields no rule mentions stay). Unlike Map fields, a missing operand fails the rule (only `default` and `remove` accept a missing field). At least one rule is needed to publish, and each rule must have the settings its operation reads. On failure the result holds `issues: [{ code, message, field: "rules[n]" }]` with codes `transform.missing`, `transform.not_number`, `transform.not_date`, `transform.divide_by_zero`, `transform.decimals`, `transform.overflow`, `transform.too_long` (or `transform.not_record` when the data is not an object); messages name the rule and field path and never echo values. |
| `lookup-enrich` ("Lookup / enrich data") | process | `in` → `found`, `missing`, `failed` (`missing` and `failed` optional) | `source` (`none` = None (simulated), the default and the value of every step saved before ADR 0032; `database` = Database table; `api` = API), `key` (required, a field path such as `customer.id`), `destination` (required, a field path such as `customer.profile`), `missing` (`continue` = Continue with empty result, `fail` = Fail the run; used when `missing` isn't connected). `none`: `conn` (required, the name of a shared connection such as `Microsoft Dynamics 365`); **simulated**, nothing is looked up, the step takes `found` with `{ simulated: true, lookedUp: false, conn, key, destination }`. `database` (ADR 0032): `databaseConnection`, `table` (`name` or `schema.name`), `matchColumn`, `columns` (1..50, by commas or lines), names letters, digits and `_` only; Verso runs `SELECT <columns> FROM <table> WHERE <matchColumn> = @key` read-only (ADR 0019), at most 2 rows. `api` (ADR 0032): `apiConnection`, `path` (template as Fetch from API); one GET. One record: stored at `destination`, `found`. None: `missing` if connected, else `continue` empties `destination` and takes `found`, `fail` ends the run Rejected `data.lookup_not_found`. Key missing or not a single value, or two rows: `failed` (unconnected: Rejected `data.lookup_invalid`). Result: counts, status, `source`, `matched` and the connection key, never a value. |
| `deduplicate` ("Deduplicate") | process | `in` → `unique`, `duplicate`, `failed` (`duplicate` and `failed` optional: an unconnected `duplicate` ends the path there; an unconnected `failed` ends the run Rejected `data.dedup_key_invalid`) | `mode` (`simulated`, the default and every step saved before ADR 0033; `real`), `key` (required, a field path such as `invoice.number`), `scope` (`current-batch`: the items of one run's For each loop; `across-runs`), `retention` (`1d`, `7d`, `30d`, `90d`; applies only to `across-runs`), `preview` (`unique`, `duplicate`: the path a simulated step takes; required only while simulated). **Real** (ADR 0033): claims the SHA-256 fingerprint of the key value in `ingestion.DedupKeys` per workflow and key path; `unique` when free or already this run's for the same step and item, `duplicate` otherwise; a missing key, a list or a group takes `failed`; a run that ends Rejected or Failed gives its keys back; a resumed run whose key another run took fails `dedup.restore`; result `{ mode, scope, outcome }`, never the value. **Simulated**: nothing is compared; result `{ simulated: true, checkedAgainstStore: false, outcome, key, scope }`. |
| `merge-data` ("Merge data") | process | `in` → `success`, `failed` (optional; taken when a record has no match under "stop" or the data can't be merged, and the run then ends **Rejected** with `data.unmergeable` unless the port is connected) | `key` (dotted path of the key in the record), `lookupKey` (dotted path of the key in each lookup record), `lookup` (a JSON list of 1 to 2000 objects typed into the step, max 200 000 characters; each key once; reference data only), `source` (optional dotted path of a list in the data: each entry is matched on its own and `key` is read from the entry; empty = the data itself is the one record), `into` (optional dotted path the matched row is written under, relative to the record; empty = its top level), `overwrite` (default off: values the record already has are kept and the lookup only fills gaps; on: lookup values replace them; objects merge either way), `strategy` (`keep` = leave unmatched records as they are, `drop` = remove unmatched list entries, `stop` = fail). Keys are compared as text: strings trimmed and case-sensitive, numbers as written. A single record with no match fails under `drop` and `stop`. **Real.** The prototype's second input port is not supported: the engine runs one path with one record, so the lookup is a table inside the step. The step result holds counts only (`matched`, `unmatched`, `dropped`); failure issues name the position, never a value. Rebuilt, not stored, when a run resumes. |
| `fetch-api` ("Fetch from API") | process | `in` → `found`, `not-found` (optional), `failed` (optional) | `connection` (required, key of an API connection; see `GET /api/v1/api-connection-options`; existence is not checked at publish), `path` (required, ≤ 500 chars, starts with a single `/`, no spaces, control characters, backslash, `?` or `#`, no `.` or `..` segment even percent-encoded; `{{customer.number}}` pieces are data paths whose values are URL-encoded as one piece), `query` (lines `name = data.path`, names of 1 to 64 letters, digits and `_ . - [ ]`, no duplicates, up to 20; blank lines ignored), `resultName` (required, same rules as Query database; not `iteration`), `maxResponseKB` (1 to 256, default 64), `timeoutSeconds` (1 to 60, default 15). Validation reports `config.invalid` on `path` or `query` with Verso's own wording. At run time the Worker sends one GET (ADR 0021): a value that is missing or null is `fetch.value_missing`, and a list, a group of fields, empty text, `.` or `..` (also one made up by a static part and the value together), text with a lone surrogate, or a **resolved, percent-encoded path longer than 500 characters** (encoded values grow; the query has no total limit) is `fetch.value_invalid` (naming the data path, never the value); either takes port `failed` and nothing is sent (the run ends Rejected `data.fetch_invalid` unless the port is connected). The JSON answer is merged at the top level under `resultName` (port `found`); HTTP 404, an empty body and a JSON `null` take `not-found` (data unchanged). Other failures fail the run with an `api.*` or `fetch.*` code (retried only for `api.timeout`, `api.unreachable`, `api.server_error`, `api.rate_limited`). The step result is `{ status, durationMs, responseBytes, connection }`, never the path, a value or the answer. A step that found an answer fetches it again when a run resumes (`fetch.restore` if that fails) |
| `ai-extract` ("Extract fields") | ai | `in` → `extracted`, `needs-review` (optional), `failed` (optional) | `connection` (required, key of an API connection to the bank's OpenAI-compatible model server, base address such as `https://ai.bank.internal/v1`; see `GET /api/v1/api-connection-options`), `model` (required, 1 to 100 letters, digits and `. _ : / -`), `source` (required, `upload` needs a File upload trigger, `attachment` an Email inbox trigger; checked at save and publish, `config.invalid` on `source`), `attachment` (1 to 20, default 1; for `attachment`), `fields` (required, lines `name: type` with optional ` required`, types `text`, `number`, `date`, 1 to 30 unique names, or a list of rows `name: list(column: type [required], ...) [required]` with up to 20 text / number / date columns, at most 5 lists, ADR 0067: the result holds a list of row objects, each cell checked like a value, issues named `name[row].column`, at most 200 rows; `config.invalid` on `fields`), `resultName` (required, same rules as Query database; not `iteration`), `timeoutSeconds` (5 to 120, default 60). **Real** (ADR 0027): the Worker reads the file the trigger staged (PDF text layer up to 50 pages via PdfPig, with a fillable PDF's form field values first as `name: value` lines (ADR 0066), or TXT / CSV / XML / JSON as UTF-8; at most 30,000 characters sent), posts ONE chat-completions request to base + `/chat/completions` (temperature 0, no tools, `response_format` a JSON schema of exactly the fields) and checks every value itself (text must occur in the document, numbers and dates must parse, required fields present). Accepted values (null for the rest) are merged at the top level under `resultName`. No issue: `extracted`; any issue or a cut document: `needs-review` (the run ends Rejected `data.extract_needs_review` unless connected, normally to an Approval step). No file, a scan without text, an unreadable or unsupported file: `failed`, nothing sent (Rejected `data.extract_invalid` unless connected). Call failures use the `api.*` codes (retried only for `api.timeout`, `api.unreachable`, `api.server_error`, `api.rate_limited`) plus `ai.endpoint_not_found`, `ai.bad_answer`, `ai.answer_truncated` (final). The step result is `{ connection, model, durationMs, characters, pages, truncated, fields, issues }`: the accepted values are kept (the run view shows them to a reviewer, and a resumed run reuses them without calling the model again); the document text and the raw answer are never kept `connection` names an [AI connection](#ai-connections) that allows the workflow, and `model` one of its approved models; an API connection of the older setup still works for a server inside the bank (ADR 0087). A document blocked by the provider's content filter (`ai.content_filtered`) or a model that declines (`ai.refused`) leaves by `failed`. The result adds `provider` and `tokens { prompt, answer }`. |
| `ai-classify` ("Classify document") | ai | `in` → one output per category, `unsure`, `failed` (all optional; the catalog lists none, like Switch) | As `ai-extract` for `connection`, `model`, `source`, `attachment`, `resultName`, `timeoutSeconds`, plus `categories` (required: lines `name` or `name: description`, names a lower-case letter then lower-case letters, digits or `-`, ≤ 30 characters, unique, not `unsure` / `failed`, descriptions ≤ 200 characters, 2 to 12 categories; `config.invalid` on `categories`). **Real** (ADR 0028): the Worker reads the trigger's staged file as Extract fields does and posts ONE chat-completions request whose answer schema is an enum of the names plus `unsure`; a name on the list picks that output, anything else is `unsure`. `{ category }` is merged under `resultName`. Unconnected `unsure`: Rejected `data.classify_unsure`; unconnected `failed` (no file, scan, unreadable): Rejected `data.classify_invalid`, nothing sent; an unconnected category output ends the run there. Same retry rules and codes as `ai-extract`. Result `{ connection, model, category, durationMs, characters, pages, truncated }`; a resumed run reuses the category without calling the model `connection`, `model`, `failed` on a blocked or declined request, `provider` and `tokens` as in `ai-extract` (ADR 0087). |
| `query-database` ("Query database") | process | `in` → `found`, `not-found` (optional), `failed` (optional) | `connection` (required, key of an active Database connection; see `GET /api/v1/database-connection-options`), `sql` (required, ≤ 4000 chars, exactly one `SELECT` or `WITH ... SELECT`, checked by SqlGuard: `sql.empty`, `sql.too_long`, `sql.multiple_statements`, `sql.not_select`, `sql.select_into`, `sql.unterminated`, `sql.bad_parameter`, `sql.unsupported_syntax`), `parameters` (lines `name = data.path`, names without `@`; every `@name` in the SQL needs a line), `resultName` (required, where the result is merged into the run data; not `iteration`), `maxRows` (1 to 100, default 1), `timeoutSeconds` (1 to 60, default 15). **Real** (ADR 0019): the Worker runs the statement inside a transaction that is always rolled back (read-only where the database has one: PostgreSQL `BEGIN READ ONLY` on a `default_transaction_read_only` session, MySQL `START TRANSACTION READ ONLY`, Oracle `SET TRANSACTION READ ONLY`; SQL Server has no read-only transaction, only the rollback); the connection's login must be read-only. One row becomes an object, several an array (a top-level field with the result name is replaced), zero takes `not-found`; reading stops at the row cap. The step result keeps only `rows`, `columns`, `truncated`, `durationMs` and `connection`. The `failed` port is taken **only** for a missing or non-scalar parameter, and the run is then Rejected (`data.query_invalid`) unless the port is connected; every database or SQL failure is not a port: a retryable code (`db.timeout`, `db.unreachable`, a transient `db.query_failed`) is retried, any other `db.*` / `sql.*` code fails the run. |
| `write-database` ("Write to database") | output | `in` → `written`, `failed` (optional) | `connection` (required, key of an active Database connection that an administrator has switched writes on for; the schema marks it `x-requires-writes`), `sql` (required, ≤ 4000 chars, exactly one `INSERT`, `UPDATE` or `DELETE`; an `UPDATE` or `DELETE` needs a `WHERE`; checked by `SqlGuard.CheckWrite`, codes such as `sql.not_write`, `sql.no_where` plus the query codes), `parameters` (lines `name = data.path`, names without `@`, case-insensitive duplicates refused; every `@name` in the SQL needs a line and every line a `@name`), `maxRows` (1 to 1000, default 1: the most rows the statement may change), `timeoutSeconds` (1 to 60, default 15). No result name. Publishing does not check the connection's write switch; a connection with writes off fails at run time. The step is never retried automatically and never repeated on resume. The `failed` port is taken only for a missing or non-scalar parameter (the run is then Rejected unless the port is connected); `written` is the only success exit. **Real** (ADR 0020): the Worker runs the statement in one transaction, committed only when the rows it reports are within `maxRows` (else rolled back: `db.too_many_rows_affected`, or `db.rows_affected_unknown` when no count is reported); a connection whose `allowWrites` is off fails with `db.writes_not_allowed`. The run's data is not changed; the step result keeps only `rowsAffected`, `durationMs` and `connection`. A missing or non-scalar parameter ends the run Rejected (`data.write_invalid`). Every database or SQL failure ends the run Failed at once, never retried automatically; when the statement may have reached the database the message says "The outcome is unknown", and a step found still Running after a Worker stop or crash fails the run with `write.outcome_unknown` without sending the statement again. A person's retry (`POST /api/v1/executions/{id}/retry`) runs the write again. Inside a For each the step runs once per item; a For each whose loop contains this step records an `itemsFingerprint` (a keyed hash of its whole list, no value) in its result beside `count`, and fails the run with `loop.items_changed` (not retried) when a resumed run finds a different list, instead of matching items by position. Each committed write is audited as `DatabaseWriteExecuted`. |
| `run-command` ("Run command") | process | `in` → `found`, `not-found` (optional), `failed` (optional) | `command` (required, key of an active [database command](#database-commands); otherwise `command.unknown` or `command.inactive`), `parameters` (lines `name = data.path`, exactly the command's parameters; `config.invalid` otherwise), `resultName` (required, as Query database). **Real** (ADR 0052): runs the copy of the command frozen on the workflow version (a test run: the current one) as Query database or a Call stored procedure step that reads would. A missing value, a list or a group takes `failed` without calling the database (unconnected: Rejected `data.command_invalid`). Result `{ command, revision, kind, rows, columns, truncated, durationMs, connection }`, never a value or the SQL. A resumed run runs it again (`command.restore` if that fails). |
| `call-procedure` ("Call stored procedure") | process | `in` → `found`, `not-found` (optional), `failed` (optional) when `effect` is `reads`; `in` → `done`, `failed` (optional) when it is `changes` (the outputs follow the setting; the catalog lists the `reads` ones) | `connection` (required, key of an active Database connection; the schema marks it `x-requires-procedures`), `procedure` (required, `name` or `schema.name`: letters, digits and `_`, each part ≤ 128 characters, not starting with a digit (`procedure.bad_name`); the system schemas and names starting with `sp_` / `xp_` are refused (`procedure.system_not_allowed`)), `effect` (required, `reads` "Only reads data" or `changes` "Changes data"), `parameters` (lines `name = data.path`, as Query database; a parameter left out gets the procedure's default), `resultName` (required for `reads`, as Query database), `maxRows` (1 to 100, default 1, `reads` only), `timeoutSeconds` (1 to 60, default 15). **Real** (ADR 0039): the Worker calls the procedure by name as a stored-procedure command, never as SQL text, only on a SQL Server or MySQL / MariaDB connection whose `allowProcedures` is on (`db.procedures_not_allowed`, `procedure.provider_unsupported`). `reads`: in the always-rolled-back transaction of Query database; the first result set is merged under `resultName` (none or no rows: `not-found`); retried like a query and called again on resume (`procedure.restore`). `changes`: needs `allowWrites` too, committed, never retried automatically and never repeated (a step found Running fails `procedure.outcome_unknown`), the run's data is not changed, audited `StoredProcedureExecuted`. Output parameters and the return value are not read. `failed` only for a missing or non-scalar parameter (Rejected `data.procedure_invalid` unless connected). The step result keeps `effect`, `rows`, `columns`, `truncated`, `durationMs`, `connection` and `procedure` (`reads`) or `effect`, `durationMs`, `connection`, `procedure` (`changes`); never a value |
| `call-soap` ("Call SOAP service") | process | `in` → `done`, `fault` (optional), `failed` (optional) | ADR [0082](adr/0082-call-soap-service.md). `connection` (required, key of an active API connection whose `allowSending` is on, also for `reads`: `api.sending_not_allowed`), `path` (a path template as Fetch from API), `version` (`1.1` default / `1.2`), `action` (fixed text ≤ 500), `effect` (required, `reads` / `changes`), `body` and `header` (Generate XML templates of what goes inside the envelope, which Verso writes; also `{{verso.document.content}}` (base64), `.fileName`, `.contentType`, `.sizeBytes`, `.sha256` and `{{verso.requestId}}`; a WS-Security header is refused, `soap.security_in_template`), `values` (≤ 30 lines `name = Element.path`, `[]` at the end always gives a list; empty keeps the whole answer), `resultName` (default `soap`), `maxResponseKB` (1 to 1024, default 256), `timeoutSeconds` (1 to 60, default 30). **Real**: the Worker sends one POST. `done`: the answer is merged under `resultName`, values as text, `xsi:nil` as null. `fault`: `{ code, subcode, reason, side, detail }` is merged; unconnected, a `sender` fault ends the run Rejected `data.soap_fault` and a `receiver` fault Failed `soap.fault`. `failed`: the data can't make the request, nothing is sent (Rejected `data.soap_invalid`). `reads`: retried for timeouts, unreachable, 5xx and 429, called again on resume (`soap.restore`). `changes`: never retried or repeated (`soap.outcome_unknown`), the answer is kept in the step result, audited `SoapCallExecuted`, simulated in a test run. Publish audit `soapCalls` |
| `send-sms` ("Send SMS") | output | `in` → `sent`, `failed` (optional) | `connection` (required, key of an SMS connection; see `GET /api/v1/sms-connection-options`; the schema marks it `x-requires-sending`; existence and the sending switch are not checked at publish), `to` (required, 1 to 100 chars: a number template, at least one `{{customer.mobile}}` piece (a data path) or a fixed number of digits, `+`, spaces, dots, dashes and brackets), `text` (required, 1 to 480 chars: fixed words with `{{customer.name}}` pieces; the fixed part has no control character except a line break, no invisible format character (the zero-width joiner is allowed for emoji) and no lone surrogate). Validation reports `config.invalid` on `to` or `text` with Verso's own wording (never more than a short piece of the offending token); balanced `{{ }}` and valid data paths are required. Values are filled in as plain text (numbers in the invariant culture, `true`/`false`); at run time a missing or null value is `sms.value_missing`, a list or a group of fields `sms.value_invalid`, text that can't be read or sent (control or format character, lone surrogate, a resolved text empty or over 480 characters) `sms.text_invalid`, an empty number `sms.recipient_invalid`: each names the data path or the rule, never the value. **Real** (ADR 0022): the Worker sends ONE SMS through Brevo. The number must be an international number (optional `+` or `00`, 8 to 15 digits; else `sms.recipient_invalid`) and start with one of the connection's allowed prefixes (else `sms.country_not_allowed`; an empty list allows none). Every data issue, and those three refusals by the Worker before sending, take port `failed` with nothing sent and end the run **Rejected `data.sms_invalid`** (whatever is connected to `failed`; inside a For each the whole run). The connection must be active, transactional (`sms.marketing_not_allowed`) and have `allowSending` on (`sms.sending_not_allowed`); a text that needs Unicode on a connection with Unicode off fails with `sms.text_needs_unicode`. Every failure other than `data.sms_invalid` **fails** the run and is **never retried automatically**; when the message may have left (timeout, lost connection, HTTP 5xx, a duplicate answer, a step found Running after a Worker stop or crash: `sms.outcome_unknown`) the message says "The outcome is unknown: the message may or may not have been sent. Check the SMS provider's log before running this step again." A Succeeded send is never repeated on resume; a For each containing the step fails with `loop.items_changed` when its list changed. A person's retry sends again. The request carries the tag `verso-<first 12 hex characters of the execution id>-<iteration>` (no node id). The run's data is not changed; the step result is `{ messageId, smsParts, durationMs, connection }` (id and parts null when Brevo's answer lacks them), never the number or the text. Each accepted message is audited as `SmsSent`. |
| `if-else` ("If / else") | logic | `in` → `yes`, `no` (both optional; a path with nothing connected ends the run there, as **Succeeded**, and the designer warns) | `conditions`: a list (1 to 10) of `{ join, field, op, compare, value }`. `field` is a dotted data path (the designer suggests the fields the data has at that step: the trigger's sample payload plus what earlier Map fields, Transform and Merge data steps add or remove, not the template's whole data model). `op`: `equals`, `not-equals`, `contains`, `not-contains`, `starts-with`, `ends-with`, `greater-than`, `greater-or-equal`, `less-than`, `less-or-equal`, `is-empty`, `is-not-empty`. `compare`: `value` (default; `value` is text typed into the step) or `field` (`value` is a dotted data path whose value in the data is compared with, suggested like `field`); `value` is required except for the two `is-…empty` operators. `join` (`and` default, `or`) joins a row to the one above and is ignored on the first row; AND is applied before OR (`A or B and C` is `A or (B and C)`); there are no groups. `yesLabel`, `noLabel` (optional names shown on the card and on the connection, max 40 characters). **Real.** The run continues by `yes` when the whole expression holds and by `no` otherwise. The data is not changed. Text is trimmed and compared without regard to case; the number operators compare numbers (a JSON number, or text holding a plain decimal such as `4797.28`) and are false when either side isn't a number, so a typed value must be a number to publish; a missing, null or blank field, an empty list and an empty object are *empty*; a missing field equals nothing and is "not equal" to everything; when the field to compare with is missing, every comparison is false except `not-equals` and `not-contains`. No expressions or scripts. Never fails. The step result is `{ matched: true \| false }`, no values. Not rebuilt when a run resumes: the path taken is stored. The prototype's per-branch preview and the Switch step (more than two paths) are not part of this step. |
| `switch` ("Switch") | logic | `in` → **one output per branch** (its `id`), then `other` when that is on. The catalog lists no outputs for it: they come from the step's settings (the designer and the graph validation both read them from there). All optional; an output with nothing connected ends the run there, as **Succeeded**, and the designer warns | `field` (dotted data path, suggested like If / else), `op`: `equals`, `not-equals`, `contains`, `not-contains`, `starts-with`, `ends-with`, `greater-than`, `greater-or-equal`, `less-than`, `less-or-equal` (the two emptiness operators are not offered); `branches`: a list (max 10) of `{ id, label, compare, value }`: `id` is the output's id (`^[a-z][a-z0-9-]{0,29}$`, unique, never `other`; the designer creates it and keeps it when the branch is renamed, so its connection stays), `label` its name (required, max 40), `compare` `value` (`value` is typed text) or `field` (`value` is a dotted data path whose value in the data is compared with); `other` (boolean). **Real.** The field is compared with each branch's value in order and the run leaves by the first branch that matches; none matching leaves by `other` when it is on, otherwise nowhere (the run ends at this step as Succeeded). Comparison rules are those of If / else (text trimmed and case-insensitive, numbers for the size operators, a missing field equals nothing). At least one branch, or `other`, is needed to publish; every branch needs a name and a value. Removing a branch (or turning `other` off) in the designer also removes the connection from that output, and the server refuses a connection from an output that doesn't exist (`edge.unknown_port`). Never fails. The step result is `{ branch: "<id>" \| null }`, never the record's value. Not rebuilt when a run resumes: the path taken is stored. |
| `parallel-branches` ("Parallel branches") | logic | `in` → `branch-a`, `branch-b` (both required) | `name` (required, ≤ 100 chars). **Real** (ADR 0009): after the step both paths run, Branch A to its end and then Branch B, one after the other, each from the data and document as they were at the fork; the run Succeeds when both have ended. A step that rejects or fails in either path ends the run (the other path then doesn't run, or its remaining steps show Skipped). Result: `{ branches: 2, name }`. Saving rejects (400 `validation`): a second Parallel branches step (`parallel.multiple`), one in a workflow with a For each (`parallel.with_loop`), and a step both branches reach (`parallel.shared_step`). |
| `wait-branches` ("Wait for branches") | logic | `branch-a`, `branch-b` → `out` | `name` (optional, ≤ 100 chars). **Real** (ADR 0009): the join of a Parallel branches step. Connect the end of Branch A to the `branch-a` input and the end of Branch B to `branch-b`; when both paths have arrived the step runs. `data` ("Data after the join", ADR 0038): `merge` (new palette steps) gives the steps after the join a three-way merge of both paths' data against the data at the fork (each path's additions and changes kept, objects merged field by field, lists and scalars taken whole); a value both paths changed differently fails the run `join.data_conflict` (not retried; the message names the paths, never the values), and merged data above the run data limit fails it `join.data_too_large`. `branch-b` (and a step with no `data`, every step saved before ADR 0038) keeps the data as Branch B left it (it ran last). The document is not merged: the one a path generated continues, Branch B's when both did, the fork's when neither did. A resumed run merges again (`join.restore` if that now conflicts). A path that ends before the join stops there and the join does not run. Result: `{ branches: 2, data: "branch-b" }`, or with `merge` `{ branches, data, merged, fromA: [paths, at most 50], document: "a" | "b" | "fork" }`. Saving rejects (400 `validation`): a join with no Parallel branches step (`join.no_fork`), a second join (`join.multiple`), an unconnected input (`join.input_unconnected`), and a path on the other branch's input (`join.wrong_input`). Warnings with `merge`: both paths write the same data path (`join.same_result`), both paths generate a document (`join.two_documents`). |
| `wait-event` ("Wait for event") | logic | `in` → `received`, `timeout`, `failed` (`timeout` and `failed` optional; the designer warns when unconnected) | `mode` (`simulated`, the default and every step saved before, or `real`, new palette steps; ADR 0036), `event` (required, a name such as `signature.completed`: letters, digits, `.`, `_`, `-`), `correlation` (required, a field path such as `document.id`), `timeout` (`1h`, `24h`, `7d`, `30d`), `resultName` (real only, default `event`), `preview` (`received`, `timeout`: required only while simulated). **Real**: the key at `correlation` (text, number or true / false) parks the run (`AwaitingApproval`, step `Waiting`, result `{ mode, event, timeout, requestedAt, dueAt }`) with a wait row holding the key's SHA-256 fingerprint, never the value; `POST /api/v1/events` with the same event and key resumes it down `received` (result gains `receivedAt` and `data`; `data` goes into the run data under `resultName`), and the Worker resumes it down `timeout` once `dueAt` passes (result gains `timedOutAt`; unconnected: Rejected `event.timed_out`). A missing or non-scalar key, or text longer than the 200 characters an event may carry, takes `failed` (issue `event.key_missing` / `event.key_invalid` / `event.key_too_long`; unconnected: Rejected `data.event_key_invalid`). Events that come before the run waits are not kept. **Simulated**: the run does not pause; the step takes the path chosen in `preview` and its result is `{ simulated: true, waited: false, outcome, event, correlation }`. |
| `for-each` ("For each") | logic | `in` → `each` (required), `empty` (optional; an empty list ends the run there as **Succeeded**, and the designer warns) | `field` (required, dotted data path of a list, such as `lines`), `mode` (`each` default, `split`), `item` (name, `^[A-Za-z_][A-Za-z0-9_]{0,39}$`, default `item`), `eachLabel`, `emptyLabel` (optional names of the two paths, max 40; defaults "For each item" / "No items"). **Real.** The steps after `each` (the *loop*: everything reachable from that output) run once per item of the list. Mode `each` keeps the whole record and adds the item to it under the item name (`item.description`; a field of the record with the same name is replaced while the item runs); mode `split` makes each item its own record for the loop (an object item is the record; any other item becomes `{ "<item>": value }`). A single value that isn't a list counts as a list of one; a missing, null or blank field is an empty list; at most 200 items (more fails the step with `foreach.too_many_items`, not retryable). The data after the loop is the data before it. An item ends where its path ends (an output with nothing connected, or Archive), or where one step of the loop connects **back into the For each's input** (the designer draws it dashed and labelled "repeat"). That is the only cycle a workflow may have: the connecting step can't be a For each, If / else or Switch (`loop.back_edge_source`), a For each has one such connection (`loop.multiple_back_edges`), a For each can't be inside another's loop (`loop.nested`), and a step of the loop can't also be reached from outside it (`loop.shared_step`). There is no output for "all items done": when the last item finishes the run ends as **Succeeded**. Items run one after another; the first item that is **Rejected** (for example a document that can't be completed) or **Failed** ends the whole run, and an operator retry resumes in that item, keeping items already finished. Each item has its own step rows (`iteration` 1…n, see Executions) and its own documents. The step result is `{ count }`, plus `itemsFingerprint` when the loop contains a Write to database or Send SMS step (a resumed run then fails with `loop.items_changed` if the list changed, ADR 0020 and ADR 0022). |
| `ai-draft` ("Draft text") | ai | `in` → `drafted` (required; must connect **straight to a Human review whose `field` is the draft's `resultName`**, else the error `draft.review_required` blocks publishing), `failed` (optional) | `connection`, `model`, `timeoutSeconds` as `ai-extract`; `instructions` (required, ≤ 1,000 characters), `facts` (required: lines `name = data.path`, 1 to 20), `maxWords` (10..300, default 80), `resultName` (required; not `iteration`). **Real** (ADR 0030): only the listed facts are read from the data (plain values; a missing one, a list or a group takes `failed`, nothing sent; unconnected: Rejected `data.draft_invalid`) and sent with the instructions in ONE chat-completions POST whose answer schema is `{ text }`; Verso keeps plain text cut at the word limit (`ai.bad_answer` when empty) and merges `{ text }` under `resultName`. Result `{ connection, model, words, truncated, durationMs, facts, text }`; a resumed run reuses the draft. Same retry rules as `ai-extract` `connection`, `model`, `failed` on a blocked or declined request, `provider` and `tokens` as in `ai-extract` (ADR 0087). |
| `human-review` ("Human review") | ai | `in` → `approved` (required), `rejected` ("Declined"; optional: unconnected, a declined review ends the run **Rejected** `review.declined`) | `field` (required: the top-level field of the data to review, such as `extracted`; result-name pattern, not `iteration`), `reviewer` and `escalateAfter` (as Approval's `approver` / `escalateAfter`), `instructions` (optional, ≤ 500 characters), `attachment` (1..20, the email attachment shown for an Email inbox trigger). **Real** (ADR 0029): when the run arrives, `data[field]` must be an object of at most 50 plain values or lists of rows (ADR 0067: at most 200 objects of at most 20 plain values each, shown as a table; a corrected list has the same rows, cells checked like values, problems `values.<list>[row].<column>`, changed cells named `<list>[row].<column>`) (else Failed `review.not_reviewable`); the step waits like an Approval (execution `AwaitingApproval`) with `{ reviewer, escalateAfter, requestedAt, dueAt, field, instructions, attachment, document, values }` in its result. A person decides with `POST /api/v1/executions/{id}/reviews/{nodeId}`, correcting values; approved merges the corrected values back under `field` and the result keeps `original`, `values`, `changed` and who decided. The run's document: `GET /api/v1/executions/{id}/reviews/{nodeId}/document`. |
| `approval` ("Approval") | logic | `in` → `approved` (required), `rejected` ("Declined"; optional: with nothing connected a declined approval ends the run as **Rejected**, `approval.declined`) | `approver` (`operator` default, `workflow-author`, `template-author`, `auditor`: anyone holding that Verso role may decide, and Admin always), `escalateAfter` (`24h`, `48h` default, `5d`: after this the request shows as overdue; nothing is sent or reassigned). **Real.** The run stops at the step: the step is `Waiting`, the execution `AwaitingApproval`, and `ApprovalRequested` is recorded. A decision (`POST /api/v1/executions/{id}/approvals/{nodeId}`) leaves by `approved` or `rejected` and queues the run to continue. The step result holds `approver`, `escalateAfter`, `requestedAt`, `dueAt`, and after a decision `decision`, `decidedBy`, `decidedByName`, `decidedAt` and the `comment`. See ADR 0002. |
| `validate` | process | `in` → `valid`, `invalid` (optional) | `required`: data paths; `types`: `[{ field, type }]` with `type` one of `text`, `number`, `date`, `email`, `eu-vat`, `iban`. At least one rule. |
| `generate-pdf` | doc | `in` → `success`, `failed` (optional; taken when the data can't make a complete document) | `templateId`; `templateVersion`: `latest-published` (resolved when a run is submitted) or a published version number such as `"2"`; `fileName` pattern such as `{{invoice.number}}.pdf` |
| `generate-excel` ("Generate Excel") | doc | `in` → `success`, `failed` (optional; same as `generate-pdf`: the run ends **Rejected** with `document.data_incomplete` unless connected) | `source`: `columns` (default) or `template`; `fileName` (required). For `columns` (ADR 0065): `list` (data path), `columns` (lines `Header = path` or `Header = path \| type`), `sheetName`. For `template` (ADR 0078): `template`, the key of an active [Excel template](#excel-templates); otherwise `config.required`, `excel.template_unknown` or `excel.template_inactive`. **Real**: a template is filled from the file frozen on the workflow version (a test run: the current one). A missing or stored file that doesn't match its SHA-256 fails the run `excel.template_unavailable`. Result for a template `{ documentId, fileName, sizeBytes, sha256, template, templateRevision, rows, sheets: [{ sheet, rows }], warnings }`; issues name the sheet, cell, item and data path, never a value. |
| `generate-docx` | doc | `in` → `success`, `failed` (optional; same as `generate-pdf`: the run ends **Rejected** with `document.data_incomplete` unless connected) | `templateId`, `templateVersion` and `fileName` as for `generate-pdf` (default `{{invoice.number}}.docx`); `protect`: `allow` (default), `trackedChanges` or `readOnly` (Word's editing restriction; no password, so advisory). **Real** (ADR 0003): the Worker writes a Word file from the template layout without Chromium; the document's `contentType` is `application/vnd.openxmlformats-officedocument.wordprocessingml.document` and Archive and the download endpoint treat it like a PDF. |
| `generate-email` | doc | `in` → `success`, `failed` (optional; the run ends **Rejected** with `document.data_incomplete` unless connected) | `source`: `typed` (default, also when absent: the texts below) or `template` ([ADR 0079](adr/0079-email-templates.md): `templateId` and `templateVersion` of an email template, resolved and recorded as for Generate PDF, with that version's frozen formats and pictures; a document template is `template.wrong_kind`, and Generate PDF / DOCX refuse an email template with the same code). Typed: `layout`: `invoice` (default), `statement` or `reminder` (heading label and accent colour); `subject` (one line), `preheader`, `body` (blank line = new paragraph), `buttonLabel` and `buttonUrl` (both or neither; the link must resolve to http, https or mailto), `footer`, `fileName` (default `{{invoice.number}}.html`), `darkMode`. Every text may hold `{{path|filter}}` fields. **Real** (ADR 0004): the Worker writes one self-contained `.html` file (`contentType` `text/html`, `templateVersionId` null for typed texts); Archive treats it like a PDF and the download endpoint serves it as an attachment. Nothing is sent. |
| `combine-pdfs` | doc | `in` → `success`, `failed` (optional; fewer than two PDFs ends the run **Rejected** with `combine.not_enough_documents` unless connected) | No template. `order`: `generated` (default, in the order the PDFs were made) or `reverse`; `bookmarks` (default on: one per combined file, named after it); `fileName` (default `{{invoice.number}}-pack.pdf`). **Real** (ADR 0005): the Worker joins the PDFs the run generated earlier (same execution and, in a For each loop, the same item; Word and email files and this step's own output are ignored), each checked against its stored SHA-256, into one new PDF (`templateVersionId` null) that Archive stores. Result: `{ documentId, fileName, sizeBytes, sha256, documents, pages, warnings }`. |
| `seal-pdf` ("Seal PDF") | doc | `in` → `success` | ADR [0085](adr/0085-seal-pdf.md). `seal` (required: the key of a seal in the Worker's `Sealing:Seals`, lower-case letters, digits and hyphens), `reason` (optional fixed text of at most 100 characters, no `{{fields}}`), `fileName` (optional pattern; empty keeps the document's name). **Real**: the Worker signs a copy of the run's current PDF (≤ 25 MB) with the bank's certificate (PAdES B-B, or B-T with a timestamp server); the copy is the run's document from there on. Only workflows the administrator listed for the seal may use it. There is no `failed` output: every problem fails the run (`seal.no_document`, `seal.not_pdf`, `seal.invalid_pdf`, `seal.protected_pdf`, `seal.already_signed`, `seal.too_large`, `seal.not_configured`, `seal.workflow_not_allowed`, `seal.certificate_missing`, `seal.certificate_expired`, `seal.certificate_unsuitable`, `seal.key_unavailable`, `seal.verification_failed`; only `seal.timestamp_failed` is retried). Validation errors: `seal.protected_pdf`, `seal.already_signed`, `seal.changed_after` (Protect PDF, Combine PDFs or a combined-PDF pack after it); warning `seal.signature_after`. Simulated in test runs. Result: `{ documentId, fileName, sizeBytes, sha256, sourceDocumentId, seal, certificate, thumbprint, certificateExpires, level, timestampedAt, warnings }`. Audit: `DocumentSealed`; publish audit `pdfSeals`. |
| `send-email` | output | `in` → `sent`, `failed` (optional; a missing or invalid recipient or an empty subject ends the run **Rejected** with `email.data_incomplete` unless connected) | `to` (addresses separated by commas or semicolons, or fields such as `{{customer.email}}`; at most 10), `subjectFrom`: `step` (default, also when absent) or `html-email` (the subject of the HTML email being sent, ADR 0079; `subject` isn't needed; no HTML email as the message is `email.no_html`), `subject`, `body` (plain text; empty with an HTML email is the warning `email.no_plain_text`), `attach`: `none`, `document` (default) or `html-and-document` (ADR [0077](adr/0077-html-email-with-attachment.md): the path's latest Generate HTML email file is the message and its latest other document is attached; either one missing **Fails** the run with `email.no_html` / `email.no_document` and nothing is sent; designer issues with the same codes, and the warning `email.archive_html`). **Real** (ADR 0006): the Worker sends through the SMTP relay in its `Email` configuration (docs/runbook.md B8); with `attach: document` the run's current document is attached (up to 10 MB, SHA-256 checked), or used as the HTML body when it is a Generate HTML email file. PNG and JPEG pictures inside such a file are sent as inline parts (`cid:`), each once; the stored file keeps them. Without relay configuration the run **Fails** with `email.not_configured`; an unreachable relay is retried; a refused message or a recipient outside `Email:AllowedRecipientDomains` is not. Result: `{ recipients, attachment, htmlBody, messageId, warnings }` (no addresses or text). Delivery is at-least-once. |
| `print-queue` | output | `in` → `queued` | `queue` (key of a print queue in the Worker's `Print:Queues`, such as `cyprus-print-nightly`; lower-case letters, digits, hyphens), `envelope`: `dl-window` (default) or `c4`, `duplex` (default on). **Real** (ADR 0007): the Worker writes the run's current PDF and a `{jobId}.json` job file (queue, envelope, duplex, file name, size, SHA-256) into that queue's spool folder, which the print system picks up (docs/runbook.md B9); the folder path is configured by the administrator, never typed in a workflow. An unknown queue key **Fails** the run with `print.queue_unknown`; an unwritable folder is retried; a non-PDF document fails with `print.not_pdf`. Result: `{ jobId, queue, fileName, sizeBytes, envelope, duplex }`. `queued` means the files are in the folder, not that anything was printed. |
| `upload-sftp` ("Upload to SFTP") | output | `in` → `success`, `failed` | ADR [0040](adr/0040-upload-to-sftp.md). `connection` (an SFTP connection key, or empty), `folder` (required, starts with `/`, no empty, `.` or `..` part). **Without a connection** (the default, and every step saved before) the step is **simulated**: it needs `host` (a plain host name such as `sftp.example.com`), nothing connects to a server, it takes `success` and its result is `{ simulated: true, uploaded: false, host, folder }`. **With a connection** the Worker uploads the run's current document (the last Generate PDF / DOCX / HTML email / Combine step on the path; `sftp.no_document` otherwise) once: `fileName` (optional template such as `INV-{{invoice.number}}.pdf`, empty = the document's own name; resolved, 1–200 letters, digits, spaces, `.`, `-`, `_`, not starting with `.`, no `..`), `ifExists` (`fail` default, or `overwrite`). Written to `.verso-<32 hex>.part` in the folder, its size checked, then renamed. Result `{ connection, folder, fileName, sizeBytes, replaced, durationMs }`, audited `SftpFileUploaded`. `failed` only for a file name the data can't make (`sftp.value_missing`, `sftp.value_invalid`, `sftp.file_name_invalid`) or a file already there with `fail` (`sftp.file_exists`); unconnected: Rejected `data.sftp_invalid`. Network trouble before the rename is retried; after the rename is sent the outcome is unknown and never retried (`sftp.outcome_unknown`, also for a step found Running); configuration faults (`sftp.uploads_not_allowed`, `sftp.host_key_mismatch`, `sftp.login_failed`, `sftp.folder_not_found`, …) fail the run without retry. Publish audit `sftpUploads`. |
| `print-document` ("Print document") | output | `in` → `success`, `failed` (optional) | ADR [0084](adr/0084-print-document-ipp.md). `connection` (a printer connection key, required: there is no simulated mode; its "Allow workflows to print" must be on), `copies` 1..10 (1), `sides`: `one-sided`, `long-edge` (default), `short-edge`, `paper`: `printer-default` (default), `a4`, `a3`, `a5`, `letter`, `tray` (the printer's own name, empty = the printer chooses), `color`: `printer-default` (default), `color`, `monochrome`, `waitFor`: `accepted` (default) or `completed`, `giveUpAfterHours` 1..72 (24, only with `completed`). Sends the run's current PDF (at most 25 MB) as **one** print job over `ipps`, never repeated once it may have been sent (`print.outcome_unknown`). `completed`: the run is `AwaitingApproval` and the step `Waiting` until the printer reports the end of the job; `failed` when it was cancelled, given up, forgotten or not finished in time. **Unconnected `failed` ends the run Failed** with that code (not Rejected), and a retry prints again. Error `print.protected_pdf` when the locked copy of a Protect PDF step reaches it. Result `{ connection, jobName, printerJobId, copies, sides, paper, tray, color, sizeBytes, optionsChanged, waitFor, sentAt, dueAt, state, needsAttention?, endedAt?, code?, message? }`, never the document's name. Audited `PrintJobSent` and `PrintJobEnded`, publish audit `printDocuments` |
| `return-document` ("Return document") | output | `in` → `success` (optional) | ADR [0086](adr/0086-return-document.md). No settings. Makes the run's current document (any type, at most 25 MB) the run's answer to the system that submitted it: see [Waiting for the document](#waiting-for-the-document). Sends nothing itself, and runs for real in a test run. Design-time errors `return.in_loop` (inside a For each) and `return.multiple` (two that can run in one run); warnings `return.changed_after` (locked or sealed later) and `return.no_caller` (no API submission input). The run fails, not retried, with `return.no_document`, `return.too_large` or `return.already_set`. Result `{ documentId, fileName, sizeBytes, sha256 }`. |
| `upload-ftps` ("Upload to FTPS") | output | `in` → `success`, `failed` | ADR [0080](adr/0080-upload-to-ftps.md). `connection` (an FTPS connection key, required: there is no simulated mode; its "Allow workflows to upload" must be on), `folder`, `fileName` and `ifExists` as for `upload-sftp`. The Worker uploads the run's current document once (`ftps.no_document` without one), over TLS: written to `.verso-<32 hex>.part` in the folder, its size checked, then renamed. Names already in the folder are compared ignoring case. With `fail` the name is checked again right before the rename, because an FTP rename may replace a file; with `overwrite`, on a server that refuses to rename onto a file, the old one is moved aside as `.verso-<32 hex>.old` and deleted once the new one is in place. Result `{ connection, folder, fileName, sizeBytes, replaced, durationMs }`, audited `FtpsFileUploaded`. `failed` only for a file name the data can't make (`ftps.value_missing`, `ftps.value_invalid`, `ftps.file_name_invalid`) or a file already there with `fail` (`ftps.file_exists`); unconnected: Rejected `data.ftps_invalid`. Network trouble before the rename is retried (also `ftps.data_connection_refused`, `ftps.size_mismatch`); a rename without a clear answer is an unknown outcome and never retried (`ftps.outcome_unknown`, also for a step found Running); other faults (`ftps.uploads_not_allowed`, `ftps.certificate_mismatch`, `ftps.login_failed`, `ftps.folder_not_found`, `ftps.permission_denied`, `ftps.size_unavailable`, `ftps.write_failed`, …) fail the run without retry. Publish audit `ftpsUploads`. |
| `deliver-api` ("Deliver via API") | output | `in` → `delivered`, `failed` | ADR [0041](adr/0041-deliver-via-api.md), [0081](adr/0081-deliver-via-api-methods-and-bodies.md). `connection` (an API connection key, or empty). **Without a connection** (the default, and every step saved before) the step is **simulated**: it needs `url` (an `https://` address such as `https://api.partner.com/documents`: host, optional port and path; no user name, password, query string or fragment), nothing is sent, it takes `delivered` and its result is `{ simulated: true, sent: false, url }`. **With a connection** the Worker sends ONE request through it, only if an administrator switched "Allow workflows to send" on for it (`api.sending_not_allowed` before the secret is decrypted): `method` (`POST` default, `PUT`, `PATCH`, `DELETE`; all but POST also need "Allow workflows to replace, change and delete", `api.modifying_not_allowed`; a DELETE sends no body), `path` (required, a path template after the base address as in `fetch-api`, such as `/customers/{{customer.id}}/documents`), `body` (`document` default: the run's current document as it is, with its content type and `Content-Disposition: attachment; filename`; `data`: JSON of the run data at `dataPath`, all of it when empty; `document-and-data`: JSON `{ document: { fileName, contentType, sizeBytes, sha256, content (base64) }, data }`; `json`: the author's own JSON in `json`, a Generate JSON template that may also use `{{verso.document.content}}` (base64), `.fileName`, `.contentType`, `.sizeBytes`, `.sha256`; `form`: `multipart/form-data` with the `formFields` lines (`name = text`, ≤ 30) and the document in the part `filePart`, default `file`; `none`: no body), `dataPath` (optional), `resultName` (optional: a JSON answer is merged under it), `maxResponseKB` (1–256, default 64; a larger or non-JSON answer is not kept, the delivery still counts), `timeoutSeconds` (1–60, default 30). Every request carries `Idempotency-Key: verso-<32 hex>` from (execution, step, iteration). A document needs a document step before (`deliver.no_document`), at most 25 MB. 2xx → `delivered`, result `{ connection, method, body, status, bytesSent, responseBytes, durationMs, idempotencyKey, answerKept, answer }` (`answer` only when kept, so a resumed run puts it back), audited `ApiDeliverySent`. `failed` for a path value, `dataPath`, JSON or form value the data can't give (nothing sent) or a 400 / 404 / 409 / 410 / 413 / 415 / 422 answer (`api.rejected`); unconnected: Rejected `data.deliver_invalid`. Everything else fails the run and is **never retried automatically**: known not delivered (`api.sending_not_allowed`, `api.modifying_not_allowed`, `api.connection_unavailable`, `api.host_not_allowed`, `api.blocked_address`, `api.secret_unreadable`, `api.token_failed`, `api.certificate_untrusted`, `api.unreachable` when the connection could not be opened, `api.unauthorized`, `api.rate_limited`, `api.redirect_not_followed`, `api.client_error`) or unknown (`api.outcome_unknown`: a timeout, a connection lost mid-request, a 5xx, a surprise, a step found Running). A delivered step is not repeated on resume. Publish audit `apiDeliveries`. |
| `assemble-pack` ("Assemble document pack") | doc | `in` → `success`, `failed` (`failed` optional) | `mode` (`simulated`, the default and every step saved before ADR 0035, or `real`), `name` (required, ≤ 100 chars), `files` (simulated only and then required: one plain file name per line, no folders, at most 20), `received` (real only, default false: include the file the run started with), `format` (`zip` = ZIP package, `pdf` = Combined PDF), `filename` (required, a file name pattern such as `{{invoice.number}}-pack.zip`; it must end in `.zip` or `.pdf` to match `format`). **For real** ([ADR 0035](adr/0035-assemble-pack.md)): the documents generated earlier in the run (same loop item, not this step's own) in the order they were made, then with `received` the File upload's file or every accepted Email inbox attachment, each checked against its SHA-256; `zip` keeps every file as is (a repeated name becomes `name (2).ext`), `pdf` joins only the PDFs with one bookmark each and counts the rest as `skipped`. The pack is a new document (`application/zip` or `application/pdf`, no template) that later steps archive or send. Nothing to pack (`pack.no_documents`), more than 20 files (`pack.too_many_documents`) or more than 50 MB together (`pack.too_large`) takes `failed`; unconnected, the run ends **Rejected `pack.invalid`**. Result `{ mode: "real", documentId, fileName, sizeBytes, sha256, format, documents, received, skipped, pages }`, never content. **Simulated**: the file names are examples, nothing is assembled and no document is made; the step takes `success` and its result is `{ simulated: true, assembled: false, files, format, fileName }`. |
| `request-signature` ("Request e-signature") | output | `in` → with a connection `signed`, `not-signed`, `failed`; without one `submitted`, `failed` (`failed` and `not-signed` optional) | ADR [0042](adr/0042-request-e-signature.md). `connection` (an e-signature connection key, or empty). **With a connection** the Worker sends the run's current document (PDF or DOCX, at most 25 MB; `signature.no_document`, `signature.document_unsupported`, `signature.document_too_large` otherwise) to DocuSign once as an envelope: `recipients` (required, 1–10 lines `Name <email>` or `email` with `{{data.path}}` values; a line empty once filled in is left out), `subject` (required template, ≤ 100 characters once filled in), `message` (optional template, ≤ 1,000), `anchor` (optional text in the document where signer *n* signs, containing `{n}`, such as `/sn{n}/`), `order` (`sequential`: one after the other; `any`), `expires` (`3d`, `7d` default, `30d`). The envelope carries a hidden custom field `verso-request` = the step result's `requestKey` (`verso-` + 32 hex of run, step and item). The run then **waits** (`AwaitingApproval`, step `Waiting`); the Worker checks the envelope at most every 15 minutes (`ESignature:PollInterval`, never less) and resumes it: `completed` → `signed`, the combined signed PDF stored as the step's document (`<name>-signed.pdf`, what later steps such as Archive use); `declined` / `voided` / `deleted`, or still out a day after the expiry (`expired`) → `not-signed`; a status that can't be read is tried again, and seven days past due the run goes on down `not-signed` (`unchecked`). Result while waiting `{ connection, envelopeId, signers, order, expiresInDays, sentAt, dueAt, requestKey, documentName, documentId }`, then also `{ envelopeStatus, resolvedAt, lastError?, signedDocument? }`; never a name, an address, the subject or the message. `failed` only for signers, subject or message the data can't make (`signature.value_missing`, `signature.value_invalid`, `signature.recipient_invalid`, `signature.no_signers`, `signature.text_too_long`, `signature.subject_empty`) or an envelope DocuSign refuses as invalid (`signature.rejected` with DocuSign's `errorCode`); unconnected: Rejected `data.signature_invalid`. An unconnected `not-signed` ends the run Rejected `signature.not_signed`. Every other failure fails the run and is **never retried**: known not sent (`signature.sending_not_allowed`, `signature.connection_unavailable`, `signature.consent_required`, `signature.login_failed`, …) or `signature.outcome_unknown` (a timeout, 5xx or lost connection after the envelope request, and a step found Running): search DocuSign for the request key before retrying. Audited `SignatureRequestSent` and `SignatureRequestCompleted`; events `SignatureRequested` and `SignatureResolved`; publish audit `signatureRequests`. **Without a connection** (the default, and every step saved before) the step is **simulated**: `conn` (required, the name of a shared signing connection such as `Qualified e-signature`: no connection string or password, ≤ 100 chars), `document` (required, a plain file name such as `agreement.pdf`, no path, ≤ 200 chars), `signers` (required, up to 10 plain addresses separated by commas or semicolons: no display names), `order` (`sequential`, `any`), `expires` (`3d`, `7d`, `30d`). **Simulated**: nothing is sent to a signing provider and no credentials are stored; the step takes the `submitted` path and its result is `{ simulated: true, sent: false, document, signers, order }` (`signers` is the count, never the addresses). |
| `archive` | output | `in` → — | `folderPattern`; `retention`: `permanent`, or an amount and a unit: `90d` (days), `6m` (months), `7y` (years), 1 to 9999; `metadata`: `[{ key, value }]` (at most 20) |

`configSchema` is a JSON Schema subset (`type`, `properties`, `required`, `items`, `minItems`/`maxItems`, `minLength`/`maxLength`, `pattern`, `enum`, `format: uuid`) plus designer hints `x-widget` and `x-enumLabels`.

### Validation

```json
{ "valid": false,
  "issues": [
    { "severity": "error", "code": "template.not_published", "message": "'Commercial invoice' has no published version yet. …", "nodeId": "pdf", "edgeId": null, "port": null, "field": "templateVersion" },
    { "severity": "warning", "code": "port.unconnected", "message": "Invalid records will end the run as Rejected.", "nodeId": "validate", "edgeId": null, "port": "invalid", "field": null } ] }
```

| `code` | Severity | Meaning |
|---|---|---|
| `graph.no_trigger` / `graph.duplicate_trigger` | error | A workflow starts with one or more input steps, at most one of each type (ADR 0055) |
| `node.unknown_type` | error | Not in the node catalog |
| `edge.unknown_node` / `edge.unknown_port` | error | The connection points to a missing node or port |
| `edge.duplicate_output` | error | An output already leads somewhere; each output has one next step |
| `graph.cycle` | error | Loops (including a node connected to itself); the one loop a For each allows is not a cycle |
| `loop.back_edge_source` / `loop.multiple_back_edges` / `loop.nested` / `loop.shared_step` | error | A For each's loop breaks its rules (see the `for-each` step) |
| `node.unreachable` | error | Not reachable from the trigger |
| `port.unconnected` | error / warning | A required output isn't connected (error); an optional one (`invalid`, `failed`) is a warning |
| `config.required` / `config.invalid` / `config.unknown` | error | Settings don't match the node's schema; `field` is the settings path (e.g. `metadata[0].key`) |
| `template.not_found` / `template.not_published` | error | The referenced template doesn't exist, or the chosen version (or, for `latest-published`, any version) isn't published. Drafts can't be used in workflows. |
| `folder.path_invalid` | error | A typed folder path isn't absolute, has `.` or `..` parts, wildcards or control characters, or is over 400 characters (the Worker checks the rest where the path lives, and shows a scan error such as "Folder unavailable" or "Access denied") |
| `folder.location_unknown` / `folder.location_disabled` / `folder.location_purpose` | error | Only for workflows saved with approved locations: the location isn't approved, is currently not available on the Worker, or isn't approved for this purpose (input for the source, output for processed/failed files) |
| `folder.subfolder_invalid` | error | Only for workflows saved with approved locations: a subfolder would leave its location |
| `folder.destination_scanned` | error | Processed or failed files would land in the scanned folder (or below it, with subfolders included) and be picked up again |

`valid` is true when there are no errors. Publishing a draft with errors returns **409 `workflow.invalid`** with the same `issues` array in the problem body.

### Test runs

`POST /api/v1/workflows/{id}/test-runs` (WorkflowAuthoring role, the submissions rate limit, body at most 1,700,000 bytes) runs a definition in the Worker as a **test run** ([ADR 0047](adr/0047-designer-test-runs.md)), the Test run button of the workflow designer:

```json
{ "definition": { "nodes": [ … ], "edges": [ … ] }, "data": { "invoice": { "number": "INV-9" } } }
```

- `definition`: the graph to run, such as the designer's unsaved edits. Without it, the saved draft, else the latest published version. It must pass the same validation as publishing: with an error the answer is **409 `workflow.invalid`** with the `issues` array, and nothing runs. 400 for a definition that isn't a workflow graph.
- `data`: a JSON object, with the same limits as a submission (1,000,000 characters, 32 levels). Synthetic data only.
- `start` (optional, ADR 0055): the node id of the input step the test starts at, with the same rules as a submission's `start`. The designer sends it when the definition has several inputs ("Start from").
- The answer is a `Submission` with `workflowVersion` 0; follow the run with `GET /api/v1/executions/{id}` and its events, as for any run.
- The workflow need not be active. Every test is a new run (the idempotency key is generated, `test:` + 32 hex). Templates are pinned as for a submission (published versions only, 409 `workflow.template_unavailable`).
- The definition is copied onto the run (`TestDefinition`), so a later edit of the draft doesn't change it.
- In the Worker, every step that sends, writes, archives or waits for a person or an event is **simulated** whatever its settings: Send email, Send SMS, Write to database, Call stored procedure that changes data, Print queue, Print document, Upload to SFTP, Write metadata file, Deliver via API, Request e-signature, Archive, Approval, Human review, Wait for event, Deduplicate. Such a step takes its main output (`sent`, `written`, `done`, `queued`, `success`, `delivered`, `signed` / `submitted`, `approved`, `received`, `unique`; Archive ends the path) and its result is `{ "simulated": true, "test": true, "note": "Test run: …" }`. Everything else runs for real: validation, mapping, branching, loops, the documents (rendered and stored, never archived), and the steps that only read (Query database, Call stored procedure that reads, Fetch from API, Lookup / enrich, Extract fields, Classify document, Draft text).
- Audited as `ExecutionSubmitted` with `test: true` and the version id the definition came from. Test runs are left out of `GET /api/v1/executions` unless `includeTests=true`, out of the Overview dashboard and out of the Assistant's context. A test run's document can be downloaded like an archived one ([Documents](#documents-archive)).

## Executions

An execution is one run of a workflow's **latest published version** with one submitted payload (a designer's [test run](#test-runs) runs a definition copied onto it instead). It records the exact workflow version and template versions it used. The Worker runs it; the API only stores and reads it.

| Method | Path | Success | Purpose |
|---|---|---|---|
| POST | `/api/v1/workflows/{key}/executions` | 202 `Submission`, `Location` (new) · 200 `Submission` (replay) | Submit data |
| GET | `/api/v1/executions` | 200 page of `ExecutionSummary` | History, newest first, with filters |
| GET | `/api/v1/executions/{id}` | 200 `Execution` | Status, steps, pinned versions, documents |
| GET | `/api/v1/executions/{id}/events?after=` | 200 `ExecutionEvent[]` | Event timeline and catch-up for live views |
| GET | `/api/v1/executions/{id}/input` | 200 `ExecutionInput` | The submitted payload. **Auditor or Admin only**, audited |
| GET | `/api/v1/executions/{id}/document` | 200 file | The document the run returns (ADR 0086), for the identity that submitted it: see [Waiting for the document](#waiting-for-the-document) |
| POST | `/api/v1/executions/{id}/retry` | 202 `Execution`, `Location` | Retry a `Failed` execution from its failed step |
| POST | `/api/v1/executions/{id}/reviews/{nodeId}` | 202 `Execution`, `Location` | Decide the waiting Human review `nodeId` (ADR 0029). Body `{ "decision": "approved" | "declined", "values"?: { field: value }, "comment"?: string (max 500), "iteration"?: int }`. For `approved`, each sent value must be a field that was shown, of the shown type (number → number or null; true / false → true / false or null; text → text ≤ 1,000 characters or null; shown empty → text, number or null); fields left out keep their value; `400` with `values.<field>` errors otherwise. `403` unless the user holds the step's reviewer role or is Admin; `409 review.not_waiting`; `404 review.not_found`. Audited as `ExecutionReviewDecided` (field names only) |
| GET | `/api/v1/executions/{id}/reviews/{nodeId}/document` | 200 file | The run's document for a Human review (`?iteration=` inside a loop): the File upload trigger's file or the chosen email attachment, checked against its SHA-256, `no-store`, `nosniff`. `403` unless the user may decide the review; `404 review.not_found`, `review.no_document`, `review.document_missing`; `409 storage.integrity`. Audited as `ExecutionReviewDocumentOpened` |
| POST | `/api/v1/executions/{id}/approvals/{nodeId}` | 202 `Execution`, `Location` | Approve or decline the waiting Approval step `nodeId`. Body `{ "decision": "approved" | "declined", "comment"?: string (max 500), "iteration"?: int (the For each item; default 0) }`. `403` unless the user holds the step's approver role or is Admin; `409 approval.not_waiting` when it is not (or no longer) waiting; `404 approval.not_found` for an unknown step. Audited as `ExecutionApprovalDecided` (without the comment) |

### History: `GET /api/v1/executions`

Query (all optional): `workflow` (workflow key), `status` (`Queued`, `Running`, `Succeeded`, `Rejected`, `Failed`; case-insensitive), `from` (inclusive) and `to` (exclusive) as ISO 8601 instants on the submission time, `correlationId` (exact), `includeTests` (default false: the designer's [test runs](#test-runs) are left out), `page`, `pageSize` (max 100, default 25). Newest first. Each item and each `Execution` carries `isTest`. 400 `validation` for an unknown status or `to` not after `from`.

```json
{ "items": [ { "id": "…", "status": "Rejected", "workflowKey": "invoice-standard", "workflowVersion": 1, "correlationId": "…",
               "submittedAt": "…", "completedAt": "…", "attempt": 1, "failureCode": "data.invalid", "failureMessage": "The data failed 6 validation rule(s) …" } ],
  "page": 1, "pageSize": 25, "total": 1 }
```

### Events: `GET /api/v1/executions/{id}/events?after={eventId}`

Events of one execution with an id above `after` (default 0), oldest first, at most 500 (`limit`). Event ids increase strictly, so a client remembers the last id it saw and asks for the rest: after a reconnect, or whenever a notification arrives. Reading overlapping ranges is harmless; clients merge by id. 404 `execution.not_found`.

```json
[ { "id": 36, "executionId": "…", "nodeId": "pdf", "type": "StepStarted", "occurredAt": "…", "data": { "attempt": 1 } } ]
```

`type`: `Submitted`, `Started`, `StepStarted`, `StepSucceeded` (`data.port`), `StepFailed`, `RetryScheduled`, `Succeeded`, `Rejected`, `Failed`, `RetryRequested`, `Redispatched`. `data` is a small object (attempt, port, code); never payload values.

### Submitted data: `GET /api/v1/executions/{id}/input`

`{ "executionId": "…", "inputHash": "…", "data": { … } }`, `Cache-Control: no-store`. The payload can hold personal data, so it needs the **Auditor** or **Admin** role: otherwise **403 `forbidden`**, answered before the execution is looked up, so it doesn't reveal which ids exist. Every successful read is audited (`ExecutionInputViewed`, with the input hash, not the data).

### Submit: `POST /api/v1/workflows/{key}/executions`

```http
POST /api/v1/workflows/invoice-standard/executions
Idempotency-Key: 6f1c2f0e-0c55-4b1e-9f61-6a2b1d0d4c11
X-Correlation-Id: erp-batch-17          (optional)
Content-Type: application/json

{ "data": { "invoice": { "number": "INV-2026-003901", "date": "2026-11-02" }, "customer": { … } } }
```

```json
{ "executionId": "…", "status": "Queued", "workflowKey": "invoice-standard", "workflowVersion": 1, "correlationId": "erp-batch-17" }
```

- `Idempotency-Key` is required: 1–100 visible ASCII characters, unique per workflow. The same key with the same data returns **200** with the original execution (whatever its status now) and queues nothing. The same key with different data is **409 `execution.idempotency_conflict`**. "Same data" compares canonical JSON, so property order and whitespace don't matter.
- `data`: a JSON object, **synthetic data only**, at most 1,000,000 characters and 32 levels deep (request body cap about 1.1 MB). The payload is stored with the execution and never logged.
- `X-Correlation-Id` (optional, 1–64 of `A–Z a–z 0–9 . _ : -`) is stored and returned; without it one is generated.
- `start` (optional, [ADR 0055](adr/0055-several-inputs.md)): the node id of the input step the run starts at, for a workflow that starts in several ways (`{ "data": { … }, "start": "manual" }`). Without it: the only input, else the workflow's API submission step. 400 `execution.start_unknown` when it names no input step of the latest published version, 400 `execution.start_required` when it is missing and the workflow has several inputs but no API submission step; both messages list the input steps (`'id' (title)`). The run gets a step row for its own input only. Verso's own sources (folder input, Email inbox, Database query, SFTP folder, Scheduled trigger, File upload) start at their own input. A replay of the same key and data returns the first run whatever `start` says.
- `generate-pdf` and `generate-docx` steps (an HTML email step has no template) set to `latest-published` are pinned to the template's latest published version **now**; later publishes don't change a submitted run.
- Errors: 400 `execution.idempotency_key_required` / `validation` / `execution.start_unknown` / `execution.start_required`, 404 `workflow.not_found`, 409 `workflow.not_published` / `workflow.inactive` / `execution.idempotency_conflict`.

The execution row, its steps, the `Submitted` event and the audit entry are saved in one transaction, then the job is queued for the Worker. If queueing fails, the submission still succeeds: the Worker's dispatcher queues every execution that is still waiting after 2 minutes (checked every minute).

### Waiting for the document

A submission can be answered with the document its run makes ([ADR 0086](adr/0086-return-document.md)). The workflow needs a **Return document** step, and the caller adds `Prefer: wait=<seconds>` (RFC 7240). Without that header nothing changes.

```http
POST /api/v1/workflows/statement/executions
Idempotency-Key: 6f1c2f0e-0c55-4b1e-9f61-6a2b1d0d4c11
Prefer: wait=20
```

| In time | Answer |
|---|---|
| The run succeeds and returns a document | **200** with the file and `Verso-Result: document` |
| The run succeeds without passing a Return document step | **200** `Submission`, status `Succeeded` |
| The run is rejected | **422** problem: the run's failure `code`, and `executionId` |
| The run fails | **500** problem: the run's failure `code`, and `executionId` |
| The run waits for a person or an event | **202** `Submission`, at once |
| None of these | **202** `Submission`, `Location` |

- **Handle 202 as well as 200.** The run goes on; collect the document later, or send the same request with the same `Idempotency-Key` again: it never starts a second run.
- The wait is for the whole run to end, not only for the step. It is at most `Limits:MaxWaitSeconds` (30); a longer one is reduced, and `Preference-Applied: wait=<seconds>` says what was used. `Verso-Execution-Id` names the run.
- Without `Preference-Applied` the call didn't wait: waiting is turned off, all waiting places are taken (`Limits:MaxWaitingRequests`, 50 per API process, and `Limits:MaxWaitingRequestsPerUser`, 10), or the key belongs to a run someone else submitted. The answer is the ordinary 202 or 200.
- The file is an attachment with `Cache-Control: no-store` and `X-Content-Type-Options: nosniff`, checked against its SHA-256 first.

**Collect later:** `GET /api/v1/executions/{id}/document` gives the same file for `Limits:ReturnedDocumentHours` (24) hours after the run ended, archived or not. Only the identity that submitted the run may (Operator or Admin role); to anyone else it is 404 `execution.not_found`. Errors: 409 `return.not_ready`, 409 `return.run_failed`, 404 `return.no_document`, 410 `return.expired`, 409 `document.content_missing` / `document.integrity_failed`. Every delivery is audited (`DocumentReturned`).

### File upload

A signed-in operator uploads one file to a workflow whose latest published version starts with a File upload step, and a run starts ([ADR 0023](adr/0023-file-upload-step.md)). **Operator or Admin** (like submitting).

| Method | Path | Success | Purpose |
|---|---|---|---|
| GET | `/api/v1/workflows/{key}/upload-settings` | 200 `UploadSettings` | What the step accepts, for the upload dialog |
| POST | `/api/v1/workflows/{key}/uploads` | 202 `Submission`, `Location` (new run) · 200 `Submission` (same file again) · 201 `ZipUploadDto` (a ZIP, 7z or RAR archive, ADR 0072) | Upload one file and start a run (an archive: one run per file inside) |

- `UploadSettings`: `{ "accept": [".pdf", ".xml", ".jpg", ".jpeg"], "maxBytes": 26214400 }`: the accepted file name extensions (`.jpeg` is listed with `.jpg`) and the largest file in bytes (the step's `maxSize`, never above `Limits:MaxUploadBytes`).
- The upload body is `multipart/form-data` with **exactly one part**: a file part named `file` with a file name. No other parts or fields, no `Idempotency-Key` (the service makes the run key itself). `X-Correlation-Id` works as for submissions. The client's content type is ignored.

```http
POST /api/v1/workflows/customer-list/uploads
Content-Type: multipart/form-data; boundary=x

--x
Content-Disposition: form-data; name="file"; filename="customers.csv"
Content-Type: text/csv

id,name
1,Synthetic Customer A
--x--
```

- Checks, in order: the workflow exists (404 `workflow.not_found`) and takes uploads: active, published, its latest published version starts with a File upload step for `staff` that accepts at least one type (409 `upload.not_available`); both are answered **before the body is read**. Then the body: anything but one `file` part is 400 `validation`; a file larger than `maxBytes` is **413 `upload.too_large`**, refused as soon as `maxBytes + 1` bytes have arrived, without reading the rest (also for a chunked body that never ends); then the file rules (400 `upload.empty`, `upload.type_not_allowed`, `upload.content_mismatch`: the extension must be accepted and the leading bytes must match it). Each refused file is audited as `FileUploadRejected` with the rule only.
- The same file (same SHA-256) uploaded again to the same workflow answers **200** with the first run and starts nothing. A new file answers **202** with `Location: /api/v1/executions/{id}`. The run's input is `{ "upload": { "id", "fileName", "contentType", "size", "sha256" } }`, plus `"content"` with the text of an XML, CSV or JSON file, or the CSV of an Excel workbook's first sheet, when it fits the 1,000,000-character data limit; a TXT or DAT file (ADR 0069) gets `"content"` untrimmed with `"contentEncoding": "utf-8"`, or its bytes as base64 with `"contentEncoding": "base64"` when they are not UTF-8 (TXT and DAT may be in any code page; a NUL byte or another known kind of file is refused). Never the bytes otherwise. The file is staged in the database (`ingestion.Uploads`) and audited as `FileUploaded`.
- **The run.** The Worker's File upload step copies the staged file into the document store and drops the database copy; its step `result` is `{ "fileName", "contentType", "size", "sha256" }` (no bytes, no storage key). It takes the file only when the upload belongs to this run (the same workflow and the run key `upload:<upload id, 32 hex digits>`); otherwise the run fails **`upload.missing`**, which is also what a run submitted as JSON gets when its data has a top-level `upload` object. A run submitted as JSON without an `upload` object passes the step unchanged. An upload no run took within `Uploads:Retention` (default 24 hours) is expired by the Worker, and its run fails **`upload.expired`**; the same file can then be uploaded again. Both failures are final, never retried.
- **Size limits.** This is the only route above the global 2 MB cap: before reading, the request's own limit is raised to `Limits:MaxUploadBytes` (default 26,214,400 = 25 MB) + 1 MB for the multipart framing; a body declared or sent larger than that is 413 `upload.too_large`. The file part itself is held in memory only up to the step's `maxBytes` + 1 byte. **IIS**: request filtering's `maxAllowedContentLength` (default 30,000,000 bytes) must be at least this limit for this route; the default is enough for the default ceiling, raise it (for `/api/v1/workflows/*/uploads` only) if `Limits:MaxUploadBytes` is raised.
- **ZIP files** ([ADR 0072](adr/0072-zip-input.md)). When the step's `accept` lists `ZIP`, a `.zip` file is unpacked in memory by the API before anything is staged: every file inside is checked as if uploaded alone (the other accepted types, leading bytes, `maxSize` per file), folders are flattened, `__MACOSX` / `.DS_Store` / `Thumbs.db` / `desktop.ini` ignored, a nested ZIP refused. Each accepted file is staged as its own upload (kind `ZipEntry`) and starts its own run, whose input adds `"zip": { "name", "entry", "number", "of" }`. The answer is **201 `ZipUploadDto { executions: Submission[], created }`**, the runs in the ZIP's order; `created` is `false` when the same ZIP (same SHA-256) was uploaded to the workflow before, and the executions are then the first upload's. Refusals (400, nothing staged, nothing started): `upload.empty` (a ZIP with no files), `zip.entry_name` (`..`, a leading `/` or `\`, `:`, a control character, over 260 characters), `zip.encrypted`, `zip.unreadable` (damaged, or compressed other than stored / Deflate / Deflate64), `zip.too_many_entries` (over 100), `zip.entry_too_large` (a file over `maxSize`), `zip.too_large` (over 100 MB unpacked, or over 100 times the ZIP's size), `zip.no_entries`, `zip.entry_refused` (a file the step can't take, unless `zipBadEntries` is `skip`), each audited `FileUploadRejected` with the code. Audit: `FileUploaded` per file (with `zipSha256`, `zipNumber`) and one `ZipUnpacked` (counts, the ZIP's SHA-256 and size, no names). **7z and RAR** (addendum 1): the same, with `7Z` or `RAR` in `accept`, read with SharpCompress in the API; `zip.format` in each run is `zip`, `7z` or `rar`; also refused: `zip.multi_volume` (a RAR split into several files), and for every format `zip.timeout` (unpacking took over 30 seconds). A 7z whose start header declares a next header outside the file or over 1 MB is `zip.unreadable` before it is read.
- **Rate limit**: 30 uploads per signed-in user and minute (`Limits:UploadsPerMinute`), separate from the submissions budget → 429 `rate_limited` with `Retry-After`.

### Form files

A file field of a staff form ([ADR 0070](adr/0070-form-conditions-lists-files.md)) is uploaded as soon as the person picks the file, before the form is sent. **Operator or Admin**, upload rate limit.

| Method | Path | Success | Purpose |
|---|---|---|---|
| POST | `/api/v1/workflows/{key}/form-files?field={path}` | 201 `FormFileDto` `{ id, fileName, contentType, size, sha256 }` | Stage one file for the form's file field `path` (`section.path` inside a repeating section) |

- Same multipart body as [File upload](#file-upload) (exactly one `file` part). The workflow must be active and its latest published version must start with a staff form that has that file field (409 `upload.not_available` before the body is read); then the field's `accept` and `maxSize` (400 `upload.empty` / `upload.type_not_allowed` / `upload.content_mismatch`, 413 `upload.too_large`).
- The file is staged in `ingestion.Uploads` as a form file (no run yet, no duplicate check: the same file may be staged twice) and audited `FormFileUploaded` / `FormFileRejected`. The form then sends the `id` as the field's answer. The Form submission step takes it only for a run submitted by the person who staged it, to the same workflow; a staged file no run took is expired after `Uploads:Retention`.

### Customer forms

A customer answers a form through a personal, one-use link that a Create form link step made ([ADR 0071](adr/0071-public-customer-forms.md)). **No sign-in.** Both routes exist only while the API's `PublicForms:Enabled` is true (404 `form.link_invalid` otherwise), are rate-limited per client address (`PublicForms:PerAddressPerMinute`, 10; behind a reverse proxy the address comes from `X-Forwarded-For`, trusted only from `ForwardedHeaders:KnownProxies`), and answer with `Cache-Control: no-store`, `Referrer-Policy: no-referrer`, `X-Content-Type-Options: nosniff`.

| Method | Path | Success | Purpose |
|---|---|---|---|
| GET | `/api/v1/public/forms/{token}` | 200 `PublicFormDto` `{ name, fields, expiresAt, challenge, bits }` | The form, and a fresh proof-of-work challenge |
| POST | `/api/v1/public/forms/{token}` | 202 `{ received: true }` | Send the answers `{ answers, challenge, nonce, website }`; starts one run |

- An unknown, malformed, used or expired link, or one whose workflow no longer starts with a customer form, answers the same **404 `form.link_invalid`**.
- POST, in order: a filled-in `website` (a hidden honeypot field) answers 202 and does nothing (audit `PublicFormRefused`); `challenge` must be one Verso issued for this link within the last 30 minutes and SHA-256 of `challenge:nonce` must start with `bits` (`PublicForms:ProofOfWorkBits`, 16) zero bits, else 400 `form.challenge_failed`; at most `PublicForms:DailyCapPerWorkflow` (500) customer answers per workflow per UTC day, else 429 `form.daily_cap`; answers checked with the step's rules, else 400 `form.answers_invalid` with `errors` keyed `answers.<path>` (labels only, the link stays usable); then the run starts at the form's input with the answers plus `formRequest: { id, …carried values }`, run key `form:<request id>`, actor `verso.public-form`, and the link is used in the same save (audit `PublicFormSubmitted`, no values, no address).
- The page is the SPA route `/f/{token}`, outside sign-in.

### Lifecycle

`Queued` → `Running` → `Succeeded` | `Rejected` | `Failed`; an operator retry moves `Failed` → `Queued`. An Approval step moves `Running` → `AwaitingApproval` (no Worker holds the run) and a decision moves it back to `Queued` (ADR 0002).

| Status | Meaning | Retry? |
|---|---|---|
| `Succeeded` | The path through the workflow completed | — |
| `Rejected` | The **data** is the problem: Validate left by `invalid`, or Generate PDF left by `failed` (a value the template needs is missing), with nothing connected after it. `failureCode` `data.invalid` / `document.data_incomplete`; the step's `result.issues` lists every problem. | No: submit corrected data with a new key |
| `Failed` | A **technical** problem (storage, Chromium, timeout) persisted through 3 attempts of a step | Yes: `POST …/retry` |

Each step is tried up to **3 times** for technical errors, 5 s and then 10 s apart; while a retry is pending the execution stays `Running` and the step shows `Failed` with its `error`. A run may take at most 5 minutes. Steps that already succeeded are never repeated (a retry or a Worker restart continues at the first unfinished step), and a document is generated at most once per step.

### Execution: `GET /api/v1/executions/{id}`

```json
{ "id": "…", "status": "Rejected",
  "workflow": { "id": "…", "key": "invoice-standard", "version": 1, "versionId": "…" },
  "templateVersions": { "pdf": "…template version id…" },
  "idempotencyKey": "6f1c…", "correlationId": "…", "inputHash": "…sha-256…",
  "submittedAt": "…", "submittedBy": "dev.user", "startedAt": "…", "completedAt": "…", "attempt": 1,
  "failureCode": "data.invalid", "failureMessage": "The data failed 2 validation rule(s) in step 'Validate invoice data'.",
  "steps": [
    { "nodeId": "trigger", "type": "api-trigger", "title": "API trigger", "sequence": 1, "status": "Succeeded", "outputPort": "out", "attempt": 1, "startedAt": "…", "completedAt": "…", "durationMs": 18, "error": null, "result": null, "iteration": 0 },
    { "nodeId": "validate", "type": "validate", "title": "Validate invoice data", "sequence": 2, "status": "Succeeded", "outputPort": "invalid", "attempt": 1, "durationMs": 18, "error": null,
      "result": { "issues": [ { "path": "customer.name", "rule": "required", "message": "missing or empty" },
                              { "path": "invoice.date", "rule": "type:date", "message": "expected YYYY-MM-DD" } ] } },
    { "nodeId": "pdf", "type": "generate-pdf", "sequence": 3, "status": "Skipped", "…": "…" },
    { "nodeId": "archive", "type": "archive", "sequence": 4, "status": "Skipped", "…": "…" } ],
  "documents": [] }
```

- `steps`: one per workflow node, in run order; a step inside a For each loop has one row per item, appended as the items run. `iteration` is 0 for a step outside a loop and the item number (1, 2, …) inside one; the rows of item 1 exist from submission, later items add theirs. Step events carry `iteration` in their data when it is above 0. `status`: `Pending`, `Running`, `Waiting` (an Approval step asking for a decision), `Succeeded`, `Failed`, `Skipped` (not on the path taken). `outputPort` is the output the step left by (`null` for Archive, which ends a path). `attempt` counts tries in the current execution attempt; `error` is the last technical error.
- `result` (per type): Validate `{ issues: [{ path, rule, message }] }`; Generate PDF / Generate DOCX / Generate HTML email `{ documentId, fileName, sizeBytes, sha256, warnings }` or, on `failed`, `{ issues: [{ code, path, elementId, message }] }`; Archive `{ documentId, folderPath, retentionUntil, warnings }`. Messages describe the expectation; they never repeat submitted values.
- `attempt` (execution): 1, plus one per operator retry.
- `documents`:

```json
{ "id": "…", "nodeId": "pdf", "templateVersionId": "…", "fileName": "INV-2026-003901.pdf", "contentType": "application/pdf",
  "sizeBytes": 21284, "sha256": "…", "status": "Archived", "createdAt": "…", "iteration": 0,
  "archive": { "archivedAt": "…", "folderPath": "invoices/2026/11", "retention": "7y", "retentionUntil": "2033-11-10T07:03:43+00:00",
               "metadata": { "InvoiceNumber": "INV-2026-003901", "Customer": "Kestrel Logistics Ltd" } } }
```

- `fileName` comes from the step's pattern: only letters, digits, space and `. _ ( ) -` are kept, and it always ends in `.pdf`.
- `folderPath` is the archive node's folder pattern, resolved and sanitized (no `..`, no drive letters). It is **archive metadata**, not a file-system path: storage keys are generated by Verso (`archive/yyyy/MM/{documentId}.pdf`).
- `retentionUntil` is `archivedAt` + 7 or 10 years, or `null` for `permanent`. Nothing is deleted at expiry in the MVP.
- The archived bytes are re-read and their SHA-256 compared with `sha256` before the archive record is written.

### Retry: `POST /api/v1/executions/{id}/retry`

No body. Only for `Failed` executions: the status becomes `Queued`, `attempt` increases, the failed step gets a fresh budget of 3 attempts, and the run continues from there. Returns 202 with the execution. Errors: 404 `execution.not_found`, 409 `execution.not_retryable`.

### Events: `POST /api/v1/events`

For runs waiting in a real Wait for event step (ADR 0036). Operators and Admins (`Operate` policy; another system uses an Entra app with the Operator role); rate-limited like submissions; body at most 32 KB.

```json
{ "event": "signature.completed", "key": "DOC-1", "data": { "status": "completed" } }
```

- `event`: required, at most 100 characters, a letter then letters, digits, `.`, `_`, `-`. Matched case-sensitively (`Signature.Completed` does not resume a wait for `signature.completed`).
- `key`: required, one value (text of at most 200 characters, a number, or true / false). Matched exactly against the fingerprint of the value at each waiting step's Correlation key (`"1"` and `1` differ).
- `data`: optional JSON object of at most 16 KB, put into the run data under the step's Result name.

Every unresolved wait with that event name and key, in any workflow, is resolved down `received` and its run queued. Returns `200 { "matched": <runs resumed> }`; `0` when no run waits for it (events are never kept for later: a sender that can be early retries). A wait already resolved (by an earlier event or its timeout) is not matched again. Audit `EventReceived` (`entityType` `Event`, the event name; details: event, matched, hasData, and `failed` when some waits could not be resolved; never the key or data). Each wait is resolved and saved on its own: if the database fails on one, the runs already resumed stay resumed, queued and audited, the others stay waiting, and the request ends with a 500 so the sender retries (the retry's `matched` counts only the waits still open). Errors: 400 `validation` (`event`, `key` or `data`), 403 for readers.

## Folder input

The `folder-input` trigger reads files from folders **on the Worker's side**. The Worker scans each published workflow whose latest version starts with this trigger, starts one run per file, and moves the file to the processed or failed folder. The API never touches folders: it lists what the Worker reported, queues access tests for the Worker, and shows the scan status. Design: [ADR 0001](adr/0001-folder-input.md). Server setup: [runbook B7](runbook.md#b7-folder-input-approved-locations).

| Method | Path | Success | Purpose |
|---|---|---|---|
| GET | `/api/v1/folder-locations` | 200 `FolderLocation[]` | Approved locations: `{ key, name, input, output, enabled, problem, updatedAt }`. Never a path. |
| POST | `/api/v1/folder-access-tests` | 202 `FolderAccessTest`, `Location` | "Test access": `{ targets: [{ role, path }] }`, 1–3 targets, `role` one of `source`, `processed`, `failed`, `path` a typed absolute path (or, for approved locations, `location` and `subfolder` instead). 400 `validation` for an invalid role or path (`targets[i].path`), an unknown location or an invalid subfolder. A typed path is recorded (see below). Audited (`FolderAccessTestRequested`). |
| GET | `/api/v1/folder-access-tests/{id}` | 200 `FolderAccessTest` | `status`: `Queued`, `Running`, `Completed` or `Failed` (couldn't run; see `error`). When completed, `results[]` has `{ role, location, subfolder, ok, checks: [{ name, ok, message }] }` plus `identity` and `machine`: the account and server the Worker checked as. Deleted after 24 h. |
| GET | `/api/v1/workflows/{id}/folder-input` | 200 `FolderInputStatus` | `watch`: the last scan, `{ nodeId, lastScanAt, lastStatus, lastError, lastFilesFound }` (`lastStatus`: `Ok`, `Unavailable`, `AccessDenied`, `Misconfigured`, `Error`; null before the first scan). `files`: the 25 most recent files, `{ id, fileName, relativePath, sizeBytes, status, outcome, errorCode, errorMessage, executionId, deliveredName, deliveryError, claimedAt, completedAt }`. |

### Typed folder paths

Workflow authors type the three folders into the step, so no administrator step is needed to use a new folder. The Worker has to know the paths (the workflow definition and the ingestion records only carry keys derived from them), so a path is **recorded when a workflow is published or a path is access-tested**, with its purpose (source: input; processed and failed: output), and audited as `FolderPathRegistered` (entity type `FolderPath`, with the path and who typed it). Recorded paths are never deleted, so unfinished files can always be resolved, also after a restart or a newer workflow version. The Worker validates every path as its own service identity. When `FolderInput:AllowedRoots` is set on the server, typed paths must lie inside one of those folders; locations in the Worker's own configuration are not limited by it. Error messages and scan errors name the typed path.

### How a file is handled


1. **Handoff.** Senders write under a temporary name and rename it when complete. Names starting with `.` or `~`, or ending with `.tmp`, `.temp`, `.part`, `.partial`, `.filepart`, `.crdownload`, `.lock` or `.download`, are ignored. A file must also be unchanged for `FolderInput:SettleTime` (10 s), and on Windows not open by its writer.
2. **Claim.** One Worker claims the file (a database row with a unique claim) and moves it into `<processed folder>/.verso-inflight/` (ADR 0001 addendum 4; nothing is created in the source folder). `status` is `Claimed`.
3. **Run.** The file must be a JSON object, or an `.xml` or `.csv` file (submitted as `{ "content": "<the text>" }` for a Parse step; ADR 0001 addendum 3), an `.xlsx` workbook (its first sheet as CSV text, ADR 0063) or a `.txt` / `.dat` file (`{ "content": "<the text, untrimmed>", "contentEncoding": "utf-8" }`, or the bytes as base64 with `"base64"` when they are not UTF-8, ADR 0069), of at most 1 MB. It is submitted like `POST …/executions`. The idempotency key is derived from the data, so the same data never runs twice. The run is recorded as submitted by `verso.folder-input`, and its correlation id is the file's `id`. `status` is `Submitted`.
4. **Move.** When the run finishes (`status` `Delivering`, then `Completed`), the file goes to the processed folder if the run `Succeeded`, and to the failed folder otherwise, together with `<name>.error.json` (`code`, `message`, `executionId`). An existing file with the same name is never overwritten: the new one gets a suffix.

| `errorCode` | Meaning |
|---|---|
| `file.invalid_json` | Not a JSON object, or not a `.json`, `.xml`, `.csv`, `.xlsx`, `.txt` or `.dat` file (an empty XML or CSV file also lands here; a blank `.txt` / `.dat` file is `file.empty`) |
| `file.too_large` | Over `FolderInput:MaxFileBytes` (1 MB) |
| `file.duplicate` | The same data was already picked up; not run again |
| `file.missing` | The file was removed by someone else before Verso finished it |
| the run's `failureCode` (e.g. `data.invalid`) | The run was Rejected or Failed |
| a submission error (e.g. `workflow.template_unavailable`) | The run couldn't be started |

A Worker that stops mid-file is taken over after a 2-minute lease, and every step is safe to repeat. An unreachable destination shows as `deliveryError` and is retried on every pass.

## Documents (archive)

Archived documents only: a PDF that is generated but not yet archived isn't listed and can't be downloaded, except the document of a [test run](#test-runs) (ADR 0047), which is never archived: its `content` is served (checked and audited) like an archived one.

| Method | Path | Success | Purpose |
|---|---|---|---|
| GET | `/api/v1/documents` | 200 page of `ArchivedDocument` | Archive search, newest first |
| GET | `/api/v1/documents/{id}` | 200 `ArchivedDocument` | Metadata: hash, retention, source execution |
| GET | `/api/v1/documents/{id}/content` | 200 `application/pdf` | The PDF (verified, audited) |

**Search:** `q` (optional) matches the file name and the archive metadata **values** (invoice number, customer…; keys aren't searched), case-insensitively, as plain text: `%` and `_` are literal. `from` (inclusive) and `to` (exclusive) filter on the archive time; `categoryId=<guid>` keeps one [document category](#document-categories), `categoryId=none` the uncategorised documents (anything else is 400 `validation` (`categoryId`)); `includeSuperseded=true` also lists documents a later archived document replaced (default: left out; see ADR 0014); `page`, `pageSize` as usual. Each document carries `supersededAt` and `supersededByDocumentId` (null unless replaced); a replaced document stays readable and downloadable.

**Category:** when the Archive step runs, the category of the template the document was made from is copied onto the archive record (ADR 0013 addendum 1). A document without a template (HTML email) or from a template without a category is uncategorised (`categoryId` and `categoryName` null). Changing a template's category later doesn't move documents already archived; `categoryName` is the category's current name.

```json
{ "id": "…", "executionId": "…", "nodeId": "pdf", "templateVersionId": "…", "fileName": "INV-2026-003901.pdf", "contentType": "application/pdf",
  "sizeBytes": 21284, "sha256": "d0b3…", "status": "Archived", "createdAt": "…", "archivedAt": "…",
  "folderPath": "invoices/2026/11", "retention": "7y", "retentionUntil": "2033-11-10T10:03:12+00:00",
  "metadata": { "InvoiceNumber": "INV-2026-003901", "Customer": "Kestrel Logistics Ltd" },
  "categoryId": "…", "categoryName": "Invoices" }
```

**Content:** the API reads the archived file and checks its SHA-256 against the recorded one **before** sending anything. Headers: `Content-Disposition: attachment; filename=…`, `Cache-Control: no-store`, `X-Content-Type-Options: nosniff`. A missing file is 409 `document.content_missing`, a mismatch 409 `document.integrity_failed` (nothing is served and nothing is audited). A served download is audited as `DocumentDownloaded` (document, execution, file name, SHA-256). The API only reads the store; the Worker writes. Both must use the same `Documents:RootPath`.

**Preview:** the Archive page's Preview button (PDF documents only) reads this same `content` endpoint with the user's token and shows the bytes in a dialog from a blob URL. There is no separate preview endpoint: a preview gets the same SHA-256 check and is audited as `DocumentDownloaded`.

## Audit

Auditor and Admin only.

### `GET /api/v1/audit?entityType=&entityId=&action=&actorId=&from=&to=&newestFirst=&page=1&pageSize=50`

Append-only log, oldest first unless `newestFirst=true` (`sequence` is the authoritative order). All filters are optional and exact: `entityType` (`Template`, `Workflow`, `Execution`, `Document`), `entityId`, `action`, `actorId`; `from` (inclusive) and `to` (exclusive) as ISO 8601 instants. 400 `validation` when `to` isn't after `from`.

`GET /api/v1/audit/actions` lists the action names that occur (for filters).

```json
{ "items": [
    { "id": "…", "sequence": 1, "occurredAt": "…", "actorId": "dev.template-author", "actorName": "Tara Templates",
      "action": "TemplatePublished", "entityType": "Template", "entityId": "…",
      "details": { "versionId": "…", "versionNumber": 1, "contentHash": "2fbc01dd…" },
      "traceId": "074fa088f220678c1d90f769aa9d54cc" } ],
  "page": 1, "pageSize": 50, "total": 1 }
```

| `action` | `details` |
|---|---|
| `TemplateCreated` | `{ key, categoryId }` (`categoryId` null when created without a category) |
| `TemplateDraftSaved` | `{ versionId }` |
| `TemplateDraftCreated` | `{ versionId, fromVersion }` |
| `TemplatePublished` | `{ versionId, versionNumber, contentHash }` |
| `WorkflowCreated` | `{ key }` |
| `WorkflowDraftSaved` | `{ versionId }` |
| `WorkflowDraftCreated` | `{ versionId, fromVersion }` |
| `WorkflowPublished` | `{ versionId, versionNumber, contentHash }`, plus `databaseQueries: [{ nodeId, connection, sql }]` when the workflow has Query database steps and `databaseWrites: [{ nodeId, connection, sql }]` when it has Write to database steps (the SQL text and connection key; never parameter values or data paths), `storedProcedures: [{ nodeId, connection, procedure, effect }]` when it has Call stored procedure steps (ADR 0039; never parameter values or data paths), and `apiFetches: [{ nodeId, connection, path, queryNames }]` when it has Fetch from API steps (the path template text, including its `{{data.path}}` pieces, and the query parameter names; no data values and no query data paths), and `smsSends: [{ nodeId, connection, to, text }]` when it has Send SMS steps (the connection key and the number and text templates, placeholders and fixed words; never data values), and `aiExtractions: [{ nodeId, connection, model, source, fields }]` when it has Extract fields steps (ADR 0027: the model server's connection key, the model name, `upload` or `attachment`, and the field names; never document text or values), and `aiClassifications: [{ nodeId, connection, model, source, categories }]` when it has Classify document steps (ADR 0028: the same, with the category names), and `aiDrafts: [{ nodeId, connection, model, instructions, facts: [{ name, path }] }]` when it has Draft text steps (ADR 0030: what the model is told and which data paths it may see; never a value) |
| `ConfigurationExported` | `{ environment, templates, workflows }` (counts; entity `Configuration`) |
| `ConfigurationImported` | `{ environment, templates, workflows, skipped }` (counts of created or changed items) |
| `ExecutionSubmitted` | `{ workflowKey, workflowVersion, inputHash, correlationId }` (never the payload) |
| `ExecutionRetryRequested` | `{ attempt }` |
| `ExecutionApprovalRequested` | `{ nodeId, step, approver, iteration }` (by the Worker) |
| `ExecutionApprovalDecided` | `{ nodeId, decision, approver, iteration, hasComment }` |
| `ExecutionReviewRequested` | `{ nodeId, step, reviewer, field, iteration }` (by the Worker; never a value) |
| `ExecutionReviewDecided` | `{ nodeId, decision, reviewer, changedFields, iteration, hasComment }` (field names, never values) |
| `ExecutionReviewDocumentOpened` | `{ nodeId, fileName, iteration }` |
| `ExecutionCompleted` | `{ status, failureCode, attempt }`; actor `verso.worker`, `traceId` = the execution's correlation id |
| `ExecutionInputViewed` | `{ inputHash }` (entity `Execution`; never the data) |
| `DatabaseWriteExecuted` | `{ executionId, nodeId, iteration, connection, rowsAffected }` (entity `Execution`, by the Worker, saved with the step's success, `traceId` = the execution's correlation id): one per committed Write to database statement (per item inside a For each); never parameter values or the SQL; none for a failed write (ADR 0020) |
| `StoredProcedureExecuted` | `{ executionId, nodeId, iteration, connection, procedure }` (entity `Execution`, by the Worker, saved with the step's success, `traceId` = the execution's correlation id): one per committed Call stored procedure step that changes data (per item inside a For each); never parameter values; none for a failed call or for a procedure that only reads (ADR 0039) |
| `SmsSent` | `{ executionId, nodeId, iteration, connection, messageId, smsParts }` (entity `Execution`, by the Worker, saved with the step's success, `traceId` = the execution's correlation id): one per message Brevo accepted in a Send SMS step (per item inside a For each); never the number, the text or the tag; none for a failure (ADR 0022) |
| `DocumentDownloaded` | `{ executionId, fileName, sha256 }` (entity `Document`) |
| `DocumentReturned` | `{ documentId, fileName, sha256, direct }` (entity `Execution`, ADR 0086): the document was offered to the run's submitter; `direct` = as the answer to the submission itself. Saved before the file is sent, so it doesn't prove it arrived |

Rejected requests (validation, 401, 403, 409, 412, 428, 429) are not audited; they change nothing. `traceId` matches the `TraceId` in the API's structured logs.
