# Sample: a designed email with the invoice attached

An invoice is submitted as JSON. Verso builds an HTML message and a PDF, and sends both in **one email** ([ADR 0077](../adr/0077-html-email-with-attachment.md)). Synthetic data only (`tests/fixtures/invoice`).

## The flow

**API submission** → **Generate HTML email** → **Generate PDF** → **Send email** → **Archive**.

| Step | Setting |
|---|---|
| Generate HTML email | Layout *Invoice*, body `Dear {{customer.name}}, your invoice {{invoice.number}} is attached.` |
| Generate PDF | A published invoice template, file name `{{invoice.number}}.pdf` |
| Send email | To `{{customer.email}}`, subject `Invoice {{invoice.number}}`, Attach: *HTML email as the message, with the document attached* |
| Archive | Folder and retention as usual |

How it behaves:

- The **subject** comes from Send email, unless its **Subject from** is *The HTML email* ([ADR 0079](../adr/0079-email-templates.md)).
- Send email's **Message** is the plain text shown by mail programs that don't display HTML. Fill it in.
- The two Generate steps can be in either order. In this order Archive keeps the **PDF**, because it is the last file made. The other way round it keeps the HTML, and the designer warns with `email.archive_html`.
- Several files go as one attachment: add Combine PDFs or Assemble document pack before Send email.

## With a password on the PDF

**API submission** → **Generate HTML email** → **Generate PDF** → **Parallel branches**:

- Branch A: **Archive** (keeps the open original)
- Branch B: **Protect PDF** → **Send email** → **Send SMS** with `{{protection.password}}` → **Archive** (keeps the locked copy)

The locked copy is attached. The designer warns with `protect.archive_after` about the Archive on Branch B; you can ignore that here, because Branch A keeps the original. The password in the HTML message or in the email itself blocks publishing (`protect.password_with_document`).

## Try it

Build the flow in the designer and use **Test run**: both files are really made and can be downloaded, and the email is simulated. To see the message itself, publish the workflow and send it through a test relay to a synthetic address such as `ana.demo@example.com`.
