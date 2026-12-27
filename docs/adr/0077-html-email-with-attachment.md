# ADR 0077: Send an HTML email with the document attached, in one message

- Status: accepted (2026-12-26) and implemented the same day; implementation accepted by the owner 2026-12-27. The owner answered "yes" to building it with the defaults below; the open questions stay open. See the implementation notes at the end.
- Requested by the product owner on 2026-12-26, after asking whether the app supports HTML for web documents and email templates. Claude answered that a branded HTML email and its PDF can't go in one message, and the owner asked for this ADR.
- Extends ADR 0006 (Send email), decision 5, and ADR 0004 (Generate HTML email). Affects the checks of ADR 0056 (Protect PDF) and the join of ADR 0009 / ADR 0038.
- New package: none. Migration: none. Endpoint change: none. OpenAPI snapshot: unchanged (the node catalog is data).

## Context

The usual way to send an invoice or a statement is one email: a branded HTML message with the PDF attached. Verso can make both files but can't send them together.

- A run has **one current document** on its path. Each step that makes a document replaces it.
- Send email has `attach` = `none` or `document`. With `document`, an HTML email file becomes the message body and any other file is attached. It is always one or the other.
- After Generate PDF then Generate HTML email, the current document is the HTML. The PDF still exists, but Send email no longer sees it.

Authors therefore choose between a plain-text message with the PDF and a branded message without it. Sending two emails is the only workaround.

The sending code is not the obstacle: `EmailMessage` already carries an HTML body and a list of attachments, and `SmtpEmailSender` already writes both. What is missing is a way for the step to find both files.

## Decision

### 1. A third choice in Send email

`attach` gets one more value:

| Value | Label | Meaning |
|---|---|---|
| `none` | Nothing | As today |
| `document` | The generated document | As today: the current document is attached, or becomes the body when it is an HTML email |
| `html-and-document` | HTML email as the message, with the document attached | **New.** The path's latest HTML email is the body, and the path's latest other document is attached |

The default stays `document`. Existing drafts and published versions behave exactly as before.

`body` stays the plain-text alternative for mail programs that don't show HTML. The step's `subject` is the one sent; the subject typed in Generate HTML email is not used, as today.

### 2. Which files are taken

The run keeps two more references next to its current document:

- the **latest HTML email** made on the path (`text/html`);
- the **latest other document** made on the path (PDF, Word, Excel, ZIP, CSV and so on).

A step that makes a document updates the current document, as today, and the one reference its content type belongs to. Nothing else changes: every other step still uses the current document.

This gives the results an author expects:

- **The order doesn't matter.** Generate PDF then Generate HTML email, or the reverse, gives the same message.
- **Protected and combined files replace their sources.** After Generate PDF, Protect PDF and Generate HTML email, the locked copy is attached, not the open original. Combine PDFs and Assemble document pack work the same way.
- **Several files** go as one attachment through Assemble document pack or Combine PDFs.

Protect PDF works on the current document, so Generate HTML email can't stand **between** Generate PDF and Protect PDF. In that place it fails with `protect.not_pdf`, as today.

**For each.** Both references are cleared with the current document at the start of each item and after the loop. An email can never carry another item's file.

**Parallel branches.** Each path starts from the references as they were at the fork. Wait for branches then applies its document rule to each reference separately:

- With **both paths' data**, the path that made a file gives it, and Branch B's is used when both did. A PDF made on one path and an HTML email made on the other can therefore be sent together after the join.
- With **Branch B's data only**, both references are Branch B's, as for the current document. A file made only on Branch A is not found after the join.

The current document, the step's result and the warning `join.two_documents` don't change.

**Resume.** The references are rebuilt from the step rows, like the current document. Only a step that really made a document changes one, so a step that took `failed` leaves both as they were.

### 3. Checks and faults when the step runs

Each file is read back and checked against its recorded SHA-256 before anything is sent.

| Situation | Outcome |
|---|---|
| No HTML email on the path | `email.no_html` (new), run Failed, not retried |
| No other document on the path | `email.no_document`, run Failed, not retried |
| The attached document is larger than 10 MB | `email.attachment_too_large`, run Failed, not retried |
| A stored file is missing or doesn't match its SHA-256 | `storage.missing` / `storage.integrity`, retried |

An incomplete message is never sent: if either file is missing, there is no fallback to the other. Recipient, subject, relay and retry rules are those of ADR 0006, including at-least-once delivery.

### 4. Checks in the designer

- **Error `email.no_html`:** the step uses `html-and-document` and no Generate HTML email step can come before it.
- **Error `email.no_document`:** the step uses `html-and-document` and no step that makes another document can come before it.
- **Warning `email.archive_html`:** an Archive step comes after Generate HTML email with no later document step between them, in a workflow whose Send email uses `html-and-document` and where no other Archive keeps a document. Archive takes the current document, so it would keep the HTML and not the PDF. The message says to put Generate HTML email before the step that makes the document, or to archive the document on its own path of a Parallel branches step.
- **Error `protect.password_with_document`** (ADR 0056) must cover the new choice. It is raised when a Send email with `html-and-document` has the generated password in its own subject or body, **or** follows a Generate HTML email step whose texts use it. Without this, the password could travel in the HTML body next to the locked file. Today that case gives only a warning.

### 5. History and audit

The step result keeps its fields: `attachment` is the attached file's name and `htmlBody` is true. It never holds an address or any text. For `document`, the result is unchanged.

The publish audit doesn't change. Test runs still simulate the step.

### 6. Typical flow

```
Generate HTML email → Generate PDF → Send email (HTML email as the message, with the document attached) → Archive
```

Archive then keeps the PDF, because it is the last file made.

With a password, the open original is archived on its own path (Archive ends a path, so nothing can follow it):

```
Generate HTML email → Generate PDF → Parallel branches
  Branch A: Archive
  Branch B: Protect PDF → Send email (HTML email as the message, with the document attached) → Send SMS (the password) → Archive (keeps the locked copy)
```

## Alternatives considered

- **Choose the steps by name in Send email** ("body from step X, attach step Y and Z"). It is the most flexible and allows several attachments. It needs a new designer control, and saved step references that break when a step is deleted, duplicated or imported. It can also attach the open original by mistake after Protect PDF. It can be added later if several separate attachments are needed.
- **Change what `document` does,** so that it attaches the PDF whenever an HTML email follows it. No new choice is needed, but published workflows would start sending files they don't send today. Rejected.
- **Attach every document of the run.** Simple, but it would send the open original next to the locked copy, and drafts the author didn't mean to send. Rejected.
- **Write the HTML message inside Send email.** This duplicates Generate HTML email and its checks. Rejected.

## Consequences

- Authors get the normal invoice email with one new choice and no new step.
- The run's state is slightly larger (two references, in memory only).
- One attachment per email. Several files need a ZIP or a combined PDF.
- The HTML email itself doesn't change: three fixed looks, no logo or images, and no templates of its own.
- How the message looks in a given mail program can only be confirmed with a real relay and mailbox.

## Tests

- **Engine:** both orders of the two steps; the protected copy attached and the original not; a pack attached; each missing file; the 10 MB limit; a damaged file; For each items kept apart; one file from each parallel path; a resume before Send email; `none` and `document` unchanged.
- **Sender:** the message as written, with plain text and HTML as alternatives and the attachment beside them.
- **Validator:** each rule in section 4, including the password in the HTML email's text.
- **Test run:** the step stays simulated.

Documents updated with the build: `docs/api.md` (the `send-email` row), `docs/runbook.md` (B8), addenda in ADR 0006 and ADR 0056 pointing here, a sample under `docs/samples/`, and `CLAUDE.md`.

## Open questions for the owner

1. **Several separate attachments.** Is one attachment enough for now? Default: yes.
2. **Archiving the HTML message.** Should Verso be able to archive the message together with the PDF as proof of what was sent? Default: no; an author can archive each one on its own path of a Parallel branches step.
3. **Size limit.** Does the bank's relay accept 10 MB attachments? Default: keep the limit of ADR 0006.

Reusable email templates with a logo, and HTML output from page templates, are separate features and need their own ADRs.

## Implementation notes

- `PathFiles` (`Verso.Application/Executions`) holds the current document and the two references. `EmailFileRules` (`Verso.Application/Workflows`) holds the designer checks. No new project.
- The checks follow the engine: a file made before a For each doesn't count inside it or after it, nor does one from a step's `failed` output, a simulated pack or a simulated signature.
- **Changed while building:** the proposal put Archive before Generate HTML email. Archive has no output, so that flow can't be built. Section 6 and the warning `email.archive_html` now give two that can. ADR 0056 and its sample showed the same impossible order (Archive, then Protect PDF); they were corrected on 2026-12-27.
- The message was checked as a relay receives it, with a small SMTP server inside the test. No real relay, mailbox or mail program was tried.
