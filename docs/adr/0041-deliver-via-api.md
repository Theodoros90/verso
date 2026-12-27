# ADR 0041: A real Deliver via API step (one POST through an API connection)

- Status: accepted and implemented (2026-12-13); awaiting acceptance.
- Requested by the product owner on 2026-12-13 ("fix Deliver via API"). Approved on 2026-12-06 with the other simulated steps: "Deliver via API: real POSTs approved, only through API connections with an admin switch 'Allow workflows to send' (off by default), never retried automatically."
- No new package (`HttpClient`, as Fetch from API). One migration.
- Extended on 2026-12-27 by [ADR 0081](0081-deliver-via-api-methods-and-bodies.md): PUT, PATCH and DELETE behind a second switch, form uploads, JSON of the author's own, and no body.

## Context

Deliver via API has been simulated since 2026-11-13. It takes an https address, sends nothing, and its result says `simulated: true, sent: false`. Fetch from API (ADR 0021) already reaches the bank's partner APIs through API connections (ADR 0017): https only, no redirects, blocked addresses refused, the host fixed by the connection, the secret decrypted only in the Worker. Those guards stay. What is new is that a POST **changes something on the other side**, and may not be safe to repeat.

## Decision

### 1. The connection switch

API connections get **Allow workflows to send** (`allowSending`, off by default for new and existing connections, set by an administrator after a confirmation, audited `ApiConnectionSendingChanged`). Fetch from API, Lookup / enrich and the AI steps do not need it: they only read (GET) or ask a model. Deliver via API is refused with `api.sending_not_allowed` before the secret is decrypted. `api-connection-options` gains `allowsSending` so the designer can warn.

### 2. The step

New settings of `deliver-api`, all optional so steps saved before keep working:

| Setting | Rule |
|---|---|
| `connection` | An API connection key, picked from a dropdown. **Empty ("None (simulated)") keeps the old behaviour**, and the old `url` setting is shown only then. Every step saved before stays simulated. |
| `path` | A path template after the connection's base address, as Fetch from API: `/documents` or `/customers/{{customer.id}}/documents`, values URL-encoded piece by piece, no `.` / `..` segment, no `?`. |
| `body` | `document` (default): the run's current document as the request body, with its own content type and a `Content-Disposition: attachment; filename=…` header. `data`: a JSON body, the run data at `dataPath` (the whole data when empty). `document-and-data`: a JSON body `{ "document": { fileName, contentType, sizeBytes, sha256, content (base64) }, "data": … }`. |
| `dataPath` | Optional data path for `data` / `document-and-data`. A path missing from the data is a data fault. |
| `resultName` | Optional. When set, a JSON answer of the API is merged into the run data under it (for example the id the partner gave the document). |
| `maxResponseKB` | 1–256, default 64. A larger answer is not kept (the delivery still counts as done). |
| `timeoutSeconds` | 1–60, default 30. |

Only POST. The document is the last Generate PDF / DOCX / HTML email / Combine PDFs step's, read back from the store with its SHA-256 checked; without one, a body that needs it fails `deliver.no_document`. At most 25 MB of document.

Every request carries `Idempotency-Key: verso-<32 hex>`, derived from (execution, step, iteration), the same on every attempt of that step. An API that honours the header can recognise a repeat that an operator starts after an unknown outcome.

### 3. Outcomes

- **2xx: `delivered`.** The result keeps the HTTP status, the bytes sent and received, the duration, the connection key, the idempotency key and `answerKept`; never the path or the body. The answer appears only when `resultName` is set and it was JSON within the limit: it is merged into the data and also kept in the result as `answer`, because a delivered step is never called again and a resumed run puts the answer back from there (as Wait for event does with its event data, ADR 0036). An answer that can't be kept (not JSON, too large, too deep) never fails the step: the delivery has happened. Audited `ApiDeliverySent`.
- **`failed` (data faults; unconnected: the run ends Rejected `data.deliver_invalid`):** a path value or the `dataPath` missing or unusable (nothing sent); the API refused the request as invalid: 400, 404, 409, 410, 413, 415 or 422 (`api.rejected`, with the status). The API said no, so nothing was delivered.
- **Everything else fails the run, never retried automatically** (the owner's decision), split by what is known:
  - *Known not delivered* (the request did not leave, or the API refused it for reasons that are not the data's): `api.sending_not_allowed`, `api.connection_unavailable`, `api.host_not_allowed`, `api.blocked_address`, `api.secret_unreadable`, `api.token_failed`, `api.certificate_untrusted`, `api.unreachable` when the connection could not be opened, `api.unauthorized` (401 / 403), `api.rate_limited` (429), `api.redirect_not_followed` (3xx), other 4xx `api.client_error`. An operator may retry the run once the cause is fixed.
  - *Outcome unknown* (the request may have been received): a timeout, a connection lost after the request started, a 5xx answer, or anything unexpected: `api.outcome_unknown`. The message tells the operator to check with the receiving system (by the idempotency key) before retrying.
- The step joins `NodeCatalog.ChangesOutsideWorld` (when it has a connection), so the ADR 0020 rules apply: a step found Running fails `api.outcome_unknown`; a delivered step is not repeated on resume; a For each containing one is fingerprinted; shutdown and the run time limit are unknown outcomes.

### 4. Checks in the Worker, in order

Path valid → connection exists and is active → its stored addresses are valid and its hosts allowed (`ApiConnections:AllowedHosts`, as Fetch from API) → `allowSending` → only then the secret is decrypted → the sender builds the address on the connection's host (re-checked) and sends.

### 5. Audit and logs

- Publish audit `apiDeliveries`: node, connection key, path template, body kind, data path, result name.
- `ApiDeliverySent` per delivered request: execution, step, iteration, connection, HTTP status, bytes sent, idempotency key. Never the path values, the body or the answer.
- The connection change: `ApiConnectionSendingChanged` `{ key, allowSending }`.

### 6. Migration

`ApiConnectionAllowSending` adds `connections.ApiConnections.AllowSending` (bit, default 0). No new grant: the API already updates the table and the Worker only reads it.

### 7. Where it lives

`ApiDeliveryService` (Application, Worker side: the checks of section 4) and `HttpApiDeliverySender` (Infrastructure, `HttpClient` through the shared `ApiHttp` guards), registered by `AddVersoApiConnections` in the Worker only; the API host cannot resolve either. A failure before any byte could leave (the name did not resolve, the address is blocked, the TCP or TLS connection could not be opened, the token request failed) is "not delivered"; any other transport failure is "outcome unknown".

## Consequences

- A delivery is real: a document or data leaves the bank to the system the connection names. The connection's login at the partner is the protection (limit it to the delivery endpoint); the switch and the host allow-list are defence in depth.
- An unknown outcome needs a person: Verso never repeats a POST on its own. APIs that honour `Idempotency-Key` make a manual retry safe.
- Only fake-handler tests; **nothing was verified against a live partner API**.
