# Sample: Email inbox demo (a real mailbox starts a run)

An email arrives in a mailbox. The Worker reads it, starts a run, and the run makes an "Email received" PDF (sender, subject, date, text, and the attachments kept and refused) and archives it. This exercises the Email inbox step end to end ([ADR 0024](../adr/0024-email-inbox-step.md)): connection, Test connection, polling, attachment checks, the run, and moving the email to a processed folder. **It reads a real mailbox.** Use a test mailbox and synthetic content only.

Files in [tests/fixtures/email-inbox](../../tests/fixtures/email-inbox): `layout.json` and `sample-data.json` (the template), `workflow.json` (the workflow), `invoice-demo.pdf` (a synthetic PDF to attach).

```
Email inbox (subject contains VERSO-DEMO) ─ Generate PDF "Email received" ─ Archive (folder email-inbox-demo, metadata Sender and Subject)
```

**Only unread emails whose subject contains `VERSO-DEMO` are read.** Everything else in the mailbox stays untouched and unread. A read email is moved to the folder `Verso processed`, which is created if it doesn't exist.

## Before you start

1. The migrations `MailboxConnections` and `EmailInbox` are applied to your dev database.
2. `Secrets:MasterKey` is set for both the API and the Worker. Without it the mailbox secret can't be stored.
3. The API (`Auth:Mode=Development`, default `http://localhost:5122`), the **Worker** and Chromium are running or installed. The Worker reads the mailbox, so nothing happens without it.
4. You have a test mailbox and a way to sign in to it:
   - **IMAP with an app password** is the simplest. For Gmail, turn on 2-step verification, create an app password, enable IMAP; the server is `imap.gmail.com`. Other providers have similar settings.
   - **Microsoft 365**: an app registration with the application permission `Mail.ReadWrite`, limited to the test mailbox by an application access policy; you need its tenant id, client id and a client secret. Microsoft generally no longer accepts passwords over IMAP for its mailboxes, so use this type for them.
   - **Gmail with a service account**: domain-wide delegation for the scope `https://www.googleapis.com/auth/gmail.modify` for the test user, and the key file (JSON). Only for Google Workspace accounts.

## Load it

The script asks for the password or client secret without showing it (or reads it from `VERSO_MAILBOX_SECRET`). It never takes it as a parameter, so it doesn't end up in your command history. The API stores it encrypted.

```powershell
# IMAP (for example Gmail with an app password)
powershell -ExecutionPolicy Bypass -File tools/samples/load-email-inbox-demo.ps1 -Address you@example.com -Server imap.gmail.com -WaitMinutes 5

# Microsoft 365
powershell -ExecutionPolicy Bypass -File tools/samples/load-email-inbox-demo.ps1 -Provider microsoft-365 -Address test@contoso.example -TenantId <guid> -ClientId <guid> -WaitMinutes 5

# Gmail service account
powershell -ExecutionPolicy Bypass -File tools/samples/load-email-inbox-demo.ps1 -Provider gmail -Address test@workspace.example -SecretFile C:\keys\verso-test.json -WaitMinutes 5

# Reuse a connection you created in Configuration, Connections
powershell -ExecutionPolicy Bypass -File tools/samples/load-email-inbox-demo.ps1 -Connection my-inbox -WaitMinutes 5
```

What it does:
1. Creates a mailbox connection `demo-inbox-<time>` with **Allow workflows to read this mailbox** switched on. Skipped with `-Connection`.
2. Runs Test connection and stops with the code if it fails, for example `mailbox.login_failed`.
3. Publishes the template `EMAIL-<time>` and the workflow `email-inbox-demo-<time>`.
4. With `-WaitMinutes`, waits for the first run and prints its steps.

Other options: `-Folder` (default `Inbox`; for Gmail a label), `-SubjectContains` (default `VERSO-DEMO`), `-ProcessedFolder` (default `Verso processed`), `-Server`/`-Port`/`-Security`/`-UserName` for IMAP / POP3, `-ApiUrl`.

## Test it

While the script waits, or afterwards, send an email **to the test mailbox**:
- subject: `VERSO-DEMO invoice 42`
- body: any synthetic text
- attachment: `tests/fixtures/email-inbox/invoice-demo.pdf`

Expected within about a minute (the poll runs once a minute):
- **Executions**: a run of `email-inbox-demo-<time>` with three steps Succeeded. The Email inbox step lists `Attachments: invoice-demo.pdf (…)`.
- **Archive**: `email-receipt.pdf` in folder `email-inbox-demo`, with metadata Sender and Subject. Open it with **Preview**: it shows the sender, subject, date, the text and the attachment table.
- **Mailbox**: the email is now in `Verso processed` and marked read.
- **Audit**: `EmailReceived` on the run, with counts only.

More cases to try:

| Send | Expected |
|---|---|
| The same subject again, a second email | A second run (a new email has a new id). |
| An email **without** `VERSO-DEMO` in the subject | Nothing happens; it stays unread where it is. |
| An attachment of another type (for example a `.docx`, or a `.pdf` that is really a renamed text file) | The run still starts. The step lists it under "Not kept" with `upload.type_not_allowed` or `upload.content_mismatch`, and the PDF's "Attachment refused" table shows it. |
| An HTML-only email | The text in the PDF is plain text; no HTML tags or scripts. |
| Switch reading off on the connection (Configuration, Connections) and send an email | No run. `.worker.log` shows `mailbox.reading_not_allowed`, and the audit log has one `MailboxPollFailed`. Switch reading back on and the email is picked up at the next poll. |

## When it doesn't work

- **No run**: look in `.worker.log` for "Mailbox poll for workflow email-inbox-demo-… failed: mailbox.<code>". The meaning of each code is in [docs/runbook.md](../runbook.md) section B8e.
  - `mailbox.login_failed`: wrong password, app password or secret.
  - `mailbox.access_denied`: Microsoft 365 access policy or Gmail delegation missing.
  - `mailbox.folder_not_found`: `-Folder` doesn't exist; it must be a top-level folder.
  - `mailbox.unreachable` / `mailbox.certificate_untrusted`: network or certificate.
- **The run is Rejected `document.data_incomplete`**: the email had no `Date` header, so `mail.receivedAt` is empty and the template's Received field has no value. Rare; most mail clients set it.
- **Clean up**: deactivate the workflow (Workflows, the card's menu) and switch the connection off (Configuration, Connections). Connections and workflows are never deleted.

Status: built and checked against the running dev API with a hand-submitted run (template, workflow, Generate PDF and Archive succeed with mail-shaped data; the Worker finds the workflow and refuses to read while reading is off). **It has not been run against a real mailbox yet**: this sample is how to do that.
