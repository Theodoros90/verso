# ADR 0084: Print document: send the run's PDF straight to a printer over IPP

- Status: **accepted** (2026-12-27: the owner approved sending documents to printers over IPP and the defaults of open questions 2 to 4); implemented 2026-12-27, awaiting acceptance. **Not tried on a real printer.**
- Requested by the product owner on 2026-12-27, after asking whether the app supports direct document printing.
- Adds to ADR 0007 (Print queue), which stays as it is. Follows ADR 0064 (certificate check), ADR 0020 (never twice) and ADR 0042 (waiting for an outside result).
- New package: none. Migration: one. New endpoints: yes, for printer connections.

## Context

The Print queue step writes a PDF and a job file to a folder, and another system prints them. Without such a system nothing gets printed, and Verso never learns whether anything was.

IPP (Internet Printing Protocol, RFC 8010 and RFC 8011) is the standard way to print over a network. It runs over HTTP, so the Worker can use it without a printer driver. It can say what a printer supports, submit a job with its options, and report how that job is going.

Two facts shape this decision:

- **The printer must accept PDF.** IPP carries the document but doesn't convert it, and support for PDF varies by printer.
- **Paper can't be taken back.** A letter printed twice may be posted twice.

## Decision

### 1. Printer connections

An administrator adds printers in Configuration, Connections, with a new type **Printer (IPP)**:

| Field | Rule |
|---|---|
| `key`, `name` | As for other connections |
| `host`, `port`, `path` | Port 631 and path `/ipp/print` by default. The path may name a queue on a print server |
| `thumbprint` | Optional SHA-256 thumbprint of the printer's certificate |
| `authType` | `none` or `basic`. The password is write-only and encrypted with `Secrets__MasterKey` |
| `allowPrinting` | "Allow workflows to print". Off by default; each change is confirmed and audited |

- **TLS only** (`ipps`, TLS 1.2 or 1.3). A pinned thumbprint decides alone; without one, the certificate must be trusted by Windows and name the host. Many printers have a self-signed certificate, so pinning will be common.
- **The existing address rules apply:** loopback, link-local, multicast and unspecified addresses are refused when connecting, and redirects are not followed. `PrinterConnections:AllowedServers` can limit the hosts further.
- Connections are deactivated, never deleted. Export / import doesn't carry them.

**Test connection prints nothing.** It asks the printer for its attributes and shows whether it accepts PDF and is taking jobs, and which paper sizes, trays, double-sided modes and colour modes it offers. It also shows the presented thumbprint, with "Use this thumbprint". The options are saved with the connection so the designer can list them.

### 2. The step

A new step `print-document` ("Print document"), in the Output group, with the ports `success` and `failed`:

| Setting | Rule |
|---|---|
| `connection` | A printer connection, from a dropdown. Required |
| `copies` | 1 to 10, default 1 |
| `sides` | `one-sided`, `long-edge` (default) or `short-edge` |
| `paper` | `printer-default` (default), `a4`, `a3`, `a5` or `letter` |
| `tray` | Empty (the printer chooses) or one of the printer's trays |
| `color` | `printer-default` (default), `color` or `monochrome` |
| `waitFor` | `accepted` (default) or `completed` |
| `giveUpAfterHours` | 1 to 72, default 24. Only with `completed` |

- It prints **the run's current document**, which must be a PDF of at most 25 MB, after checking its SHA-256.
- **A PDF locked by Protect PDF can't be printed**, because the printer doesn't have the password. The designer reports an error when the locked copy reaches this step, and the Worker refuses it too. Print before locking.
- There is no simulated mode. In a designer test run the step is simulated and nothing is printed.

### 3. Sending the job

The Worker checks in this order, and stops at the first problem:

1. The connection is active, printing is allowed and the host is allowed. Only then is the password decrypted.
2. The document is a PDF, not locked and within the size limit.
3. The printer accepts PDF, is taking jobs and supports the chosen options (`Get-Printer-Attributes`).
4. The printer agrees to the job without receiving the document (`Validate-Job`).

It then sends **one** `Print-Job` request with the PDF. The request says the options must be followed exactly, so a printer without double-sided printing refuses the job instead of quietly ignoring the setting. If the printer still reports that it changed something, the step result and the run page say so.

The job's name is `verso-` and 32 hex characters, made from the run, step and item. The document's file name is not sent, because it can hold customer data and printers show job names on their display.

### 4. Accepted or completed

- **`accepted`:** the step succeeds when the printer has taken the job. Paper may still run out afterwards.
- **`completed`:** the run waits, as for an e-signature, without holding a Worker. A new `PrintJobPollingService` asks the printer about each open job once a minute.

| What the printer says | Result |
|---|---|
| Completed | `success` |
| Cancelled or aborted | `failed`, `print.job_cancelled` or `print.job_aborted` |
| Stopped, for example out of paper | Keeps waiting; the run page says the printer needs attention |
| It no longer knows the job | `failed`, `print.result_unknown`. Some printers forget finished jobs quickly |
| Not finished, or not reachable, by the time limit | `failed`, `print.not_finished`. Verso does not cancel the job |

When `failed` is not connected, the run ends **Failed** with that code, because the data was not at fault. An operator who retries it prints again, so the message says to check the printer first.

"Completed" is the printer's own word. It doesn't prove that every page came out well or that anyone collected them.

### 5. Retries: never twice

| When it fails | What happens |
|---|---|
| Before `Print-Job` is sent: network fault, timeout, printer busy or not taking jobs | Retried like other technical failures |
| The printer answers `Print-Job` with "busy" or "not accepting jobs" | Retried: the printer refused, so there is no job |
| The printer clearly refuses for another reason | The run fails, not retried |
| `Print-Job` was sent and no clear answer came back, or the printer reports an internal error | The run fails with `print.outcome_unknown`, never retried. The message gives the job name to look for |
| A setup fault: switch off, certificate, sign-in, PDF or an option not supported | The run fails, not retried |

The step joins `NodeCatalog.ChangesOutsideWorld`, so it isn't run again when found Running, isn't repeated on resume, and a For each checks that its list is unchanged.

### 6. Codes added

| Code | Meaning |
|---|---|
| `print.connection_unavailable`, `print.not_allowed`, `print.server_not_allowed`, `print.blocked_address`, `print.secret_unreadable` | The connection can't be used |
| `print.unreachable`, `print.timeout`, `print.certificate_untrusted`, `print.certificate_mismatch`, `print.unauthorized` | Connecting or signing in failed |
| `print.pdf_not_supported`, `print.option_not_supported`, `print.not_accepting`, `print.rejected` | The printer can't or won't take the job |
| `print.protected_pdf`, `print.too_large` | The document can't be printed |
| `print.outcome_unknown` | The job may or may not have been printed |
| `print.job_cancelled`, `print.job_aborted`, `print.result_unknown`, `print.not_finished` | How a job that was waited for ended |

`print.no_document` and `print.not_pdf` already exist and are reused. Messages are Verso's own wording; text sent by the printer is never shown or logged.

### 7. What is kept and audited

- **Step result:** connection key, job name, the printer's job number, options, size, `waitFor` and the final state.
- **Audit:** `PrintJobSent` per accepted job, `PrintJobEnded` when it was waited for, changes to a connection and its switch, and `printDocuments` in the publish audit.
- **Never kept or logged:** the password, the document's content and the printer's messages.

### 8. Code, migration and grants

- **IPP messages are written and read by Verso's own code.** Only four operations are needed: `Get-Printer-Attributes`, `Validate-Job`, `Print-Job` and `Get-Job-Attributes`. Printer answers are untrusted input, so the reader has fixed limits on size, count and nesting.
- `PrinterConnectionService` and `PrintDocumentService` go in Application, and the `HttpClient` part in Infrastructure, registered in the Worker only. The API never contacts a printer.
- **Migration `PrinterConnections`:** `connections.PrinterConnections`, `connections.PrinterConnectionTests` and `ingestion.PrintJobs` (open jobs only; finished rows are removed after 7 days).
- **Endpoints:** `/api/v1/printer-connections` for administrators, and `/api/v1/printer-connection-options` for the designer.
- **Grants** follow the other connections: the Worker reads a connection but can't change it, except the one column that keeps what the printer offers (see Implementation notes).

## Example

```
Generate PDF → Print document (branch-printer, 1 copy, long-edge, completed) → Archive
```

## Alternatives considered

- **Windows printing through a driver.** It would reach every printer Windows knows. But each page would first have to be turned into a picture or drawn by a PDF library, and every Worker server would need the drivers. It is the fallback if the bank's printers don't accept PDF.
- **Raw printing on port 9100.** Simple and widely supported, but it has no encryption, sign-in or job status.
- **An IPP package from NuGet.** Less code to write, but one more dependency to approve and follow for four operations. Worth another look if more of IPP is needed.
- **Extending the Print queue step.** Its queues live in the Worker's configuration, its job is a pair of files, and `queued` means something else. Mixing the two would make both harder to understand.
- **Finding printers on the network automatically.** An administrator should decide where documents can be printed.

## Consequences

- Verso can print without another system, and can wait for the printer's report that a job finished.
- **Printed pages lie in the tray for anyone to take.** The bank should use printers in controlled areas. Release by PIN or badge is not part of this change.
- Printers that don't accept PDF, or offer IPP only without TLS, can't be used directly. A print server that accepts PDF over `ipps`, such as CUPS, can stand in front of them. Whether a Windows print server can do this is not known and must be tried.
- The Worker servers need network access to the printers, usually on port 631.
- A printer that renews its self-signed certificate stops printing until the new thumbprint is pinned.
- Envelopes stay with the Print queue step: IPP printers print, they don't fill and post envelopes.
- **Not included:** PIN release, stapling, page ranges, a printer or number of copies taken from the run's data, printing Word or Excel files, and cancelling a job from Verso.

## Tests

- **IPP messages:** byte-for-byte examples of each request, and damaged, oversized and cut-off answers.
- **Sending, against a scripted `ipps` printer in the test project:** each check and its order, options refused, busy, a connection lost before and after `Print-Job`, and pinned and untrusted certificates.
- **Engine:** both `waitFor` choices, every final state, a step found Running, resume, For each, test runs and the audit entries.
- **Connections and frontend:** the switch, the password never returned, grants, the dropdowns and the error for a locked PDF.
- **By hand, on a real printer:** Test connection, one double-sided job, one job that runs out of paper, and one cancelled at the printer.

Documents to update with the build: `docs/api.md`, `docs/runbook.md`, the OpenAPI snapshot and generated types, and `CLAUDE.md` (its list of approved integrations).

## Implementation notes (2026-12-27)

- **What the printer offers is saved by the Worker**, which therefore has UPDATE on that one column (`Capabilities`) of `connections.PrinterConnections` and on nothing else there.
- **A failed job can be retried.** When `failed` isn't connected, the step itself is marked failed with the run, so an operator's retry sends a new job. The open-job index is unique only among open jobs, for the same reason.
- **An answer of the printer's own error to `Print-Job`** (IPP 0x0500 and similar, a request timeout, HTTP 5xx) counts as an unknown outcome: a job may exist. "Busy" and "not accepting jobs" are clear refusals and are retried.
- **More codes than listed above:** `print.tls_failed` (no TLS 1.2 / 1.3 on the port), `print.path_not_found` (nothing at the path, or a redirect), `print.protocol_error` (an answer that isn't IPP) and `print.printer_error` (the printer's own error before the job was sent, retried).
- **A job with `completed` but no job number** from the printer fails with `print.result_unknown`: it can't be followed.
- **The first look at a waited-for job comes after 10 seconds**, then once a minute. A job on hold counts as "needs attention" too.
- **After a Wait for branches** the designer doesn't report `print.protected_pdf`, because which document goes on depends on both paths. The Worker still refuses a locked one.
- The connection's field is called `certificateThumbprint`, as for FTPS.

## Open questions for the owner (answered 2026-12-27: 1 yes, 2 to 4 the defaults)

1. **May Verso send documents to printers over IPP?** This is the approval the build needs. There is no default.
2. **Which printers or print server will be used, and do they accept PDF over `ipps`?** Default: build against the scripted printer and list the real check as open. If the answer is no, the Windows driver option should be looked at before anything is built.
3. **Should IPP without encryption be allowed for older printers inside the bank?** Default: no. Documents and passwords would cross the network readable.
4. **Is waiting for `completed` needed in the first version?** Default: yes. Leaving it out removes the polling service and one table.
