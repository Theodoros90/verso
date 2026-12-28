# ADR 0086: Return document: answer a submission with the generated file

- Status: **accepted** (2026-12-27: the owner said "yes" to building it with the defaults of both open questions); implemented the same day; **accepted by the owner 2026-12-28**. **Not tried behind a real reverse proxy or with a real Entra application token.**
- Requested by the product owner on 2026-12-27: "HTTP Response: return generated documents directly?"
- New package: none. Migration: one (`ReturnDocument`). New endpoint: one; the submit endpoint gains an optional header.

## Context

A system that submits data through `POST /api/v1/workflows/{key}/executions` gets `202` and an execution id. To get the file it must poll the run (or receive a webhook, ADR 0083), then call `GET /api/v1/documents/{id}/content`. That last call serves **archived** documents only.

Two things are missing:

1. The file in the answer to the submission itself, for a caller that needs it at once, such as a portal showing a statement.
2. A way to collect a file that the workflow doesn't archive.

The API must not generate documents (only the Worker runs Chromium), and the two processes share only the database. So the API can only wait for the Worker's result.

## Decision

### 1. The step

A new step `return-document` ("Return document"), in the Output group, with one port, `success`. It has no settings.

It marks the run's current document as **the run's answer**: any type Verso generates (PDF, Word, Excel, XML, JSON, CSV, text, HTML, ZIP), at most 25 MB. It sends nothing and copies nothing.

| Rule | Where checked |
|---|---|
| One answer per run. The step can't be inside a For each loop; use a document pack for several files | Designer and publish |
| It can't be on both paths of Parallel branches. On different paths of a Switch or If it is fine | Designer and publish; the Worker also refuses a second answer (`return.already_set`) |
| No document yet, or a file over 25 MB, fails the run (`return.no_document`, `return.too_large`), not retried | Worker |
| A later step that changes the document (Protect PDF, Seal PDF) doesn't change the answer: the designer warns to put Return document after it | Designer |

Archive ends a path, so put Return document **before** Archive.

### 2. Waiting is the caller's choice

The caller adds the standard header `Prefer: wait=<seconds>` (RFC 7240):

```http
POST /api/v1/workflows/statement/executions
Idempotency-Key: 6f1c2f0e-0c55-4b1e-9f61-6a2b1d0d4c11
Prefer: wait=20
```

**Without the header, nothing changes** for existing callers. With it, the run is saved and queued as today, and the API then waits:

| What happens in time | Answer |
|---|---|
| The run succeeds and has an answer | `200` with the file |
| The run succeeds without an answer (no Return document step on its path) | `200 Submission`, status `Succeeded` |
| The run is Rejected | `422` problem with the run's failure code and `executionId` |
| The run is Failed | `500` problem with the run's failure code and `executionId` |
| The run starts waiting for a person or an event | `202 Submission` at once |
| Time runs out, or no waiting place is free | `202 Submission`, with `Location` as today |

Every answer to a call that waited has `Preference-Applied: wait=<seconds used>` and the header `Verso-Execution-Id`. `Verso-Result: document` marks an answer that is the file, because a returned JSON document would otherwise look like a `Submission`.

**The API waits for the run to end, not for the step.** A `200` then means that everything worked, including the archiving. The cost is that slow steps after Return document make the caller wait too.

A caller that disconnects doesn't stop the run. Sending the same request again with the same `Idempotency-Key` never starts a second run: it waits for the first one, or gets its result.

### 3. Collecting it later

`GET /api/v1/executions/{id}/document` returns the same file after a `202`:

- **Only the identity that submitted the run may call it**, with the Operator or Admin role. Anyone else gets `404`. Other people use the archive, as today.
- Available for 24 hours after the run ended (`Limits:ReturnedDocumentHours`), then `410 return.expired`. An archived document stays available through `/documents`.
- `409 return.not_ready` while the run isn't finished, `404 return.no_document` when a finished run has no answer.
- A Rejected or Failed run gives no file, even if the step had run (`409 return.run_failed`).

Runs that Verso's own inputs start (folder, email, schedule) have no caller. The step is harmless there, and the designer warns when no input is an API submission.

### 4. Protection

- The SHA-256 is checked before the file is sent (`409 document.integrity_failed`).
- It is sent as a download, with `Cache-Control: no-store` and `nosniff`, as archived documents are.
- Each delivery is audited as `DocumentReturned` (run, document, SHA-256, and whether it was the direct answer). The audit is saved before the bytes go out, so it proves the file was offered, not that it arrived.

### 5. Limits

| Setting | Default | Meaning |
|---|---|---|
| `Limits:MaxWaitSeconds` | 30 | Longest wait. A larger `wait` is reduced to this. `0` turns waiting off. Maximum 60 |
| `Limits:MaxWaitingRequests` | 50 | Calls waiting at once, per API process |
| `Limits:MaxWaitingRequestsPerUser` | 10 | The same, per signed-in identity |

When the places are taken, the call gets `202` instead of an error, because its run has already been accepted. The submission rate limit applies as today.

While waiting, the API reads the run's status in short queries, every 250 ms at first and then every second. It holds no database connection or transaction between reads.

### 6. Test runs

The step runs for real in a test run: it only marks a document, and nobody is waiting. The author downloads the document from the run page as today.

### 7. Where it lives

- `executions.Executions` gains `ReturnDocumentId` (null), written by the Worker.
- The waiting and reading code is in `Verso.Application/Executions`, the endpoint in `ExecutionEndpoints`.
- The OpenAPI snapshot, generated types, `docs/api.md` and the runbook change with it. The runbook says that the proxy's timeout must be longer than `MaxWaitSeconds`.

## Example

```
API submission → Validate data → Generate PDF → Return document → Archive
```

## Alternatives considered

- **Answer as soon as the step passes.** Faster, but a caller could hold a document whose run then failed, for example because archiving failed.
- **Always wait, without a header.** It would change the contract for every existing caller.
- **A separate synchronous endpoint.** It would need its own copy of the submission rules and idempotency.
- **Let any reader download unarchived documents.** Simpler, but it opens drafts and intermediate files to every role.
- **Generate the PDF in the API.** Breaks the rule that only the Worker runs Chromium.

## Consequences

- One HTTP call can return a finished document, and nothing is lost when it takes too long. Callers **must** handle `202` as well as `200`.
- Speed depends on the Worker. It runs 4 jobs at once by default (`Worker:JobWorkers`) and looks for new jobs every second, so a busy Worker means more `202` answers. This isn't suited to large batches.
- An unarchived document can now leave Verso through the API, to the submitter only. The audit entry is the only lasting record that it did.
- After 24 hours the endpoint refuses the file, but the file itself stays in the document store: Verso has no cleanup of unarchived documents yet.
- The calling system needs its own Entra app registration with the Operator app role. The role mapping reads the same `roles` claim for applications as for people, but this has **not been tried with a real application token**.
- **Not included:** waiting on File upload or customer forms, several files in one answer without a pack, and streaming progress.

## Tests

- **Waiting:** each row of the table in section 2, a reduced and a refused wait, full places, a disconnect, and the same key sent twice at once.
- **Unchanged contract:** the same requests without the header give today's answers.
- **Access:** another Operator, an Auditor, an expired document, an unfinished run, and a damaged file.
- **Engine and designer:** each rule in section 1, resume, operator retry, and a test run.
- **End to end:** a real PDF returned by one call, with the API and the Worker running.

## Implementation notes (2026-12-27)

- **A call that didn't wait says so.** When waiting is off or no place is free, the answer has no `Preference-Applied` header, as RFC 7240 means it. The first draft of this ADR had it on every answer.
- **Another user's run.** Sending someone else's idempotency key and data still says that the run exists, as before, but never waits and never gives the document.
- **The success output is optional** and gives no warning when nothing follows: a run may end at the step.
- **API stopping:** waiting calls get `202` at once.
- **Limits** live in `Limits` of the API's configuration; 60 seconds is a fixed ceiling.

## Open questions for the owner (answered 2026-12-27: the defaults)

1. **May the submitting system collect a document that was never archived?** Default: yes, only that identity, for 24 hours, audited.
2. **Is a wait of at most 30 seconds enough?** Default: yes, configurable up to 60.
