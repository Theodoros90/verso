# ADR 0056: Protect PDF step (a password to open the run's PDF, sent in a second message)

- Status: accepted and implemented (2026-12-21). Owner request the same day: "the app can security the pdf and open it with a password? for example generate pdf send to email attached and send another email which contain the password and users can unlock?", then "need this feature so plan it". Built with the defaults below unless the owner changes them.
- New package: none (PDFsharp 6.2.4, already approved for the Worker in ADR 0005, encrypts with AES-256). New endpoint: none. Migration: none. OpenAPI snapshot: unchanged (the node catalog is data).

## Context

A bank sends statements and invoices as email attachments. Email is not a safe channel: a mistyped address, a forwarded message or a compromised mailbox exposes the document. The common answer is a PDF that asks for a password when it is opened, with the password delivered another way (a second message, an SMS, or a value only the customer knows).

Today no Verso step encrypts a PDF. Generate PDF, Combine PDFs and Assemble document pack all produce open PDFs, and Send email attaches the run's current document as it is.

## Decision

### 1. A new step, `protect-pdf`

Palette name **Protect PDF**, category *doc*. It takes the run's current document, which must be a PDF made earlier on the path. It writes an encrypted copy as a **new document** of the run, and that copy becomes the run's current document. A later Send email, Upload to SFTP, Deliver via API or Archive therefore uses the protected copy. The source document is left as it is.

Ports: `success` and `failed`. `failed` is only for a data-built password the data can't make (section 3). When `failed` is not connected, the run ends Rejected with `data.protect_invalid`.

Encryption: PDF standard security handler, revision 6, **AES-256** (PDFsharp `SecurityHandler.SetEncryptionToV5()`), with metadata encrypted.

- **User password:** needed to open the file. Its source is described in section 2.
- **Owner password:** a fresh 32-character random value for each document. It is never stored or shown, so nobody can lift the restrictions in section 4 with it.

### 2. Settings

| Setting | Rule |
|---|---|
| `password` | `generated` (the default) or `data` |
| `length` | `generated` only. 8 to 32 characters, default 12 |
| `passwordTemplate` | `data` only. A pattern such as `{{customer.birthDate}}{{customer.idLast4}}`. It must hold at least one `{{field}}`, so a fixed password typed into the step is an error (`protect.fixed_password`): it would sit in the definition and the publish audit. 1 to 200 characters |
| `resultName` | `generated` only. Where the password is put in the run data, default `protection` (giving `{{protection.password}}`). Letters, digits and `_`, starting with a letter |
| `allowPrint` | Default on |
| `allowCopy` | Copying text and images. Default off |
| `fileName` | Output file name pattern. Empty means the source document's file name. Must end in `.pdf` |

### 3. The password

**Generated.** The password is derived, not stored: HMAC-SHA256 with a key derived from `Secrets:MasterKey` (HKDF, info `verso-pdf-password-v1`) over `{executionId:N}|{nodeId}|{iteration}`. It is mapped to the 57-character alphabet `ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789` (no `0 O 1 l I`) by rejection sampling (a byte below 228 maps to byte % 57; others are skipped; more bytes come from HMAC over the same input with a counter appended).

- The same run, step and loop item always give the same password. A resumed run therefore rebuilds it without Verso ever writing it anywhere.
- It is merged into the run data as `{ password }` under `resultName`, so a later Send SMS or Send email can put `{{protection.password}}` in its text.
- Without a master key, the run fails with `protect.no_master_key` (not retryable).
- The step result keeps `keyId`: the first 16 hex characters of an HMAC of a fixed label, never the password. If the master key changes while a run waits between this step and the message, the resumed run fails with `protect.restore` instead of sending a password that doesn't open the file.

**From the data.** `passwordTemplate` is resolved against the run data, for example a date of birth plus the last four digits of an ID number. The customer already knows it, so no second message is needed. The step fails (port `failed`) in these cases:

- a field has no value (`protect.password_missing`, which names the paths, never the values);
- the result is shorter than 4 or longer than 128 characters (`protect.password_length`);
- the result holds a control character (`protect.password_invalid`).

Letters outside ASCII are allowed: AES-256 (revision 6) takes the password as UTF-8, and a password such as `Ünïcødé-Pass1` opens the file in PDFsharp and in PdfPig (tests).

Nothing is merged into the data in this mode.

**Neither password ever appears** in step results, logs, events, audit, DTOs, the run page or the publish audit. Run data is not persisted between steps, and Send email and Send SMS store neither their text nor their body, so `{{protection.password}}` is only ever in memory and in the outgoing message.

### 4. Restrictions

`allowPrint` and `allowCopy` set the PDF permission flags. These are honoured by mainstream readers but are not cryptographically enforced once the file is opened. The ADR says so, and the designer's description says so.

### 5. Faults

| Situation | Outcome |
|---|---|
| No current document | `protect.no_document`, not retryable (as `email.no_document`) |
| The current document is not a PDF | `protect.not_pdf`, not retryable |
| The PDF can't be read (damaged, or already encrypted) | `protect.invalid_pdf`, not retryable |
| The stored source is missing, or doesn't match its SHA-256 | `storage.missing` / `storage.integrity`, retryable |
| Source larger than 50 MB | `protect.too_large`, not retryable |

The step is not in `NodeCatalog.ChangesOutsideWorld`: it changes nothing outside Verso. It is idempotent: an existing document of this step, execution and iteration is reused, and the password is derived again.

### 6. Design-time checks (GraphValidator)

"After the step" below means reachable from its `success` port only: the `failed` branch still has the open original and no password.

The first two checks, and the Deliver via API and Human review cases, apply to a generated password only (a data-built one has no name in the data).

- **Error `protect.password_with_document`:** a Send email step that attaches the document and whose subject or body uses `{{<resultName>.password}}`. That puts the password and the file in the same message, which protects nothing. Also a real Deliver via API (with a connection) after the step whose body is `document-and-data` and whose data path is empty (all the data), `<resultName>` or starts with `<resultName>.`.
- **Warning `protect.password_used_elsewhere`:** any step other than Send email or Send SMS whose settings mention `<resultName>.password`, such as Write to database, Write metadata file or Transform data. The password would leave Verso through a channel the author may not mean. Also a real Deliver via API after the step whose body is `data` with such a data path, and a Human review after the step whose field is `<resultName>` or starts with `<resultName>.` (the reviewer sees the password and the review's step result keeps it).
- **Warning `protect.archive_after`:** an Archive step after a Protect PDF step. The archive would keep the protected copy, and Verso does not keep its password. To keep the open original, archive it on its own branch of a Parallel branches step (section 7). Archive has no output, so it can't stand before Protect PDF on the same path.
- **`protect.pack_after`:** a pack or combined PDF made after a Protect PDF step. An error for a real Assemble document pack with the ZIP format (the ZIP would hold the locked copy together with the open original); a warning for a real Assemble document pack with the combined PDF format, or a Combine PDFs step (it can't read the locked copy, so the run would fail there). Put Protect PDF after the pack or combine.
- **Warning `protect.password_in_file_name`:** a data-built password whose `passwordTemplate` and the step's `fileName` use the same `{{field}}` (same path, filters ignored). Anyone who sees the file name learns part of the password. The message names the path only.
- **Port message:** an unconnected `failed` port says "A password the data can't make will end the run as Rejected."

### 7. A second message is ordinary workflow

No new sending feature. A typical flow:

```
Generate PDF → Parallel branches
  Branch A: Archive (keeps the open original)
  Branch B: Protect PDF → Send email (attach: document) → Send SMS ("Password for {{invoice.number}}: {{protection.password}}") → Archive (keeps the locked copy)
```

Every path must end in an Archive, so Branch B has one too. It gives the warning `protect.archive_after`, which can be ignored here because Branch A keeps the open original.

A second **Send email** to the same address is allowed, as the owner asked. The designer's description of the step says that a different channel (SMS) protects more: anyone who can read the mailbox gets both messages.

### 8. Audit and history

- **Publish audit:** `pdfProtections`, one entry per step with `nodeId`, `password` (the mode), `length`, `passwordTemplate` (the pattern only, never a value), `allowPrint` and `allowCopy`.
- **Step result:** `{ documentId, fileName, sizeBytes, sha256, sourceDocumentId, password, encryption: "AES-256", allowPrint, allowCopy, keyId?, warnings }`.

### 9. Test runs (ADR 0047)

The step runs for real in a test run, because it changes nothing outside Verso. The protected copy can be downloaded from the test run. Sending stays simulated as it already is.

### 10. Layering

- `Verso.Rendering` gains the contract `IPdfProtector`, with `Protect(byte[] pdf, PdfProtection options)` returning `byte[]` and throwing `PdfProtectException`.
- `Verso.Rendering.PdfCombine` implements it with PDFsharp (`PdfSharpProtector`). Only the Worker registers it.
- `Verso.Application` gains `IPdfPasswords` (derive a password, key id). `Verso.Infrastructure` implements it from `Secrets:MasterKey` and registers it next to `ISecretProtector`.

## Consequences

- Recipients need the password to open the file. A data-built password depends on the bank's data being right.
- A protected copy that was archived can't be opened by staff from the Archive page, hence the warning in section 6. Opening one again would need a "show the password" feature, which is not built.
- Rotating `Secrets:MasterKey` changes generated passwords. Runs already past their message are unaffected. A run waiting between Protect PDF and its message fails with `protect.restore`.
- Permission flags (print, copy) are advisory, as for every PDF.

## Open questions (defaults apply unless the owner answers)

1. Should a staff member be able to see a generated password again (for a customer who lost the SMS)? Default: no. The password can be derived, so this could be added later behind an audited, Admin-only action.
2. Is AES-256 (Acrobat 9 / PDF 2.0 readers) acceptable, or does some recipient software need AES-128? Default: AES-256 only.

## Addendum 1 (2026-12-26): HTML email with the document attached

`protect.password_with_document` also covers Send email's `html-and-document` ([ADR 0077](0077-html-email-with-attachment.md)): the password in the step's own subject or body, or in the texts of the HTML email it sends, is an error.

## Correction (2026-12-27): where Archive goes

Sections 6 and 7, the sample and the text of the warning `protect.archive_after` used to put Archive before Protect PDF on one path. Archive ends a path, so that flow could not be built. They now archive the open original on its own branch of a Parallel branches step, and the branch that sends the locked copy ends in its own Archive. How the step works did not change.

## Addendum 2 (2026-12-27): the password in an email template

`protect.password_with_document` also reads the email template of the HTML email that is sent ([ADR 0079](0079-email-templates.md)): when the workflow is published, and again when a run is submitted, because a newer template version may have added the field. A refused submission answers 409 and starts nothing.
