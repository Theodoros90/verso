# ADR 0079: Email templates: design an HTML email once, publish it and use it in any workflow

- Status: **accepted** (2026-12-27, the owner said yes to building it with the defaults below); implemented the same day; implementation accepted by the owner 2026-12-27. See [Implementation notes](#implementation-notes-2026-12-27).
- Requested by the product owner on 2026-12-27, after asking whether the app supports HTML for web documents and email templates. Claude answered that an email's text is typed into each workflow and has no logo, images or rows, and the owner asked for this ADR.
- Extends ADR 0004 (Generate HTML email) and changes its decision 1, "no new template kind". Uses ADR 0049 / 0053 (formats), ADR 0050 (shared images) and ADR 0062 (Show when). Affects ADR 0006 and ADR 0077 (Send email) and ADR 0056 (Protect PDF).
- New package: none. Migration: `TemplateKind` (one column with a default). No new endpoint; some template requests and answers gain fields, so the OpenAPI snapshot and generated types change.

## Context

Generate HTML email holds the whole message in the step: subject, body text, one button and a footer, in one of three fixed looks. This has four problems:

- **Nothing is shared.** Ten workflows with the same message hold ten copies, and a new wording means editing and publishing ten workflows.
- **No branding.** There is no logo, no bank colours and no font choice.
- **No rows.** An invoice's lines or a list of payments can't be shown.
- **The wrong person edits it.** The text belongs to a template author, but only a workflow author can change it.

Document templates already solve all four for PDF and Word. They have drafts and immutable published versions, sample data, a designer, shared images, formats, categories, and export and import. An email can't use their layout, though: it is measured in millimetres on A4 pages, and mail programs need a narrow single column of tables with inline styles.

## Decision

### 1. A second kind of template, in the same module

A template gets a **kind**: `document` (every template today) or `email`. It is chosen when the template is created and never changes.

An email template is an ordinary template in every other way. Keys, drafts, versions, publishing, categories, formats, shared images with republish, deletion, roles and audit work as they do now, with the same code. Only the layout, the renderer and the designer's canvas differ.

`Template.Kind` is a new column with the default `document`. Page settings are kept at their defaults for an email and are not shown. The content hash of existing templates doesn't change.

### 2. The email layout

The layout JSON of an email template has its own root and is checked as strictly as the page layout (an unknown property is an error):

```json
{
  "emailSchemaVersion": 1,
  "subject": "Invoice {{invoice.number}}",
  "previewText": "Due {{invoice.dueDate | date}}",
  "theme": { "accent": "#1A3442", "background": "#F2F4F6", "font": "sans", "language": "en", "darkMode": true },
  "blocks": [ ]
}
```

The blocks stand one under the other in a column 600 px wide, which narrows on a phone:

| Block | Notes |
|---|---|
| `text`, `field`, `divider` | As in the body of a document template |
| `table` | One row per item of a list, at most 200 rows |
| `grid` | Fixed table, for label and value pairs or a totals box |
| `image` | A shared image or its own picture, plus `widthPx` (16 to 536, required), `align` and an optional `link`. `alt` is required, because many mail programs hide pictures at first |
| `button` | **New.** `label`, `link`, optional `color` and `align`. Several are allowed |

Every block can have `showWhen`. An email has at most 100 blocks.

Barcodes, signatures, boxes, page numbers and header or footer bands are not available. There is no raw HTML block.

### 3. Rendering

A new pure renderer in `Verso.Rendering/Email` turns the layout and the data into one HTML file. It follows ADR 0004's rules: tables and inline styles, no scripts, nothing loaded from the internet, and every value HTML-encoded once.

- **Problems in the data** use the document renderer's codes (`binding.missing`, `table.not_array` and so on). An error takes `failed`, as today.
- **More than 200 rows** takes `failed` (`email.too_many_rows`). Rows are never cut silently; a long list belongs in the attached PDF.
- **Dark mode** changes only the colours the author left at the theme's defaults.

**Links.** A button or image link must be `http`, `https` or `mailto`. It is either:

- a typed address with fields in it, such as `https://bank.example/pay?ref={{invoice.number}}`. Each value is URL-encoded, and a field in the server name is refused when the draft is saved, so data can't send a customer to another site; or
- one field alone, such as `{{formLink.url}}` (ADR 0071), used as it is and checked when the step runs.

### 4. Using it in a workflow

Generate HTML email gets a `source` setting:

| Value | Label | Meaning |
|---|---|---|
| `typed` | Text typed in this step | As today. The default, and what every saved step uses |
| `template` | An email template | **New.** `templateId` and `templateVersion`, as in Generate PDF |

`fileName` and the two ports stay the same. The result is still the run's current document, so Archive, Folder output, SFTP and ZIP packs work as they do now.

The version works as for Generate PDF: `latest-published` is resolved when a run is submitted, the run records the exact version, and that version's frozen formats and pictures are used. **A newly published version therefore reaches workflows that use the latest one at their next run**, without publishing them again.

Generate PDF and Generate DOCX list only document templates, and Generate HTML email only email templates. A mismatch is the error `template.wrong_kind`, which also covers imported workflows.

### 5. The subject comes from the template

Today the author types a subject in Generate HTML email and another in Send email, and only the second is sent. With a template that would defeat its purpose.

Send email gets `subjectFrom`: `step` (the default, as today) or `html-email` ("From the HTML email"). The second takes the subject of the HTML email being sent. It is read from the `<title>` that Verso wrote in the stored file, after the SHA-256 check, so no customer data is added to the run's history. Without an HTML email as the message, `email.no_html` fails the run and is also a designer error.

`subject` is then hidden and not required. It works for emails with typed text too.

**The plain-text version** is still Send email's Message setting. The designer warns when it is empty and the message is an HTML email (`email.no_plain_text`).

### 6. Pictures in the sent message

Pictures inside an HTML file as `data:` addresses are blocked or ignored by widely used mail programs, including Gmail and Outlook for Windows. Linking to a picture on a web server would need a public server and would show when a customer opens the message.

- **The stored file** keeps its pictures inside it, so an archived email can be opened years later without anything else.
- **Send email** moves each picture into the message as an inline part (`cid:`) when it sends, once per picture even if it is used twice. `System.Net.Mail` supports this without a package.

Only PNG and JPEG pictures in Verso's own HTML email files are moved. An email without pictures is sent exactly as today. If the file is sent by another system, through a folder or an API, that system has to do the same.

### 7. The designer

The template list shows the kind and can be filtered by it, and New template asks for it. An email template opens in the same designer with these differences:

- the canvas is one 600 px column, with no pages, bands or millimetres;
- subject, preview text and theme are in the side panel;
- the palette offers only the blocks in section 2;
- the preview has **Desktop** and **Phone** widths instead of HTML and PDF. The PDF preview endpoint answers 409 `template.no_pdf_preview`;
- importing a Word or RTF file is not offered.

A new email template starts with a heading, a greeting, a button and a footer, using synthetic sample data. Existing typed emails are not converted.

### 8. Protected PDFs

ADR 0056 and ADR 0077 stop the password from travelling with the locked file by searching the step's own texts. With a template, the password field could be in the template instead:

- **When the workflow is published,** the check also reads the template version that would be used now.
- **When a run is submitted,** it reads the version that was just resolved, because a newer one may have added the field. The submission is refused with 409 `protect.password_with_document`, and nothing starts.

### 9. API, limits and other places

- `POST /api/v1/templates` accepts `kind` (default `document`). Template answers include it, and `GET /api/v1/templates?kind=email` filters.
- Saving a draft checks the layout for the template's kind. For an email, `pageSettings` is left out.
- Export and import carry `kind`. A package without it holds document templates.
- `TemplateCreated` records the kind. No new audit action.
- The least-privilege script doesn't change.
- The Assistant's context also names the kind. It already lists a template's data fields from the data schema, which works for both kinds.

| Limit | Value | When exceeded |
|---|---|---|
| Pictures in one email | 1 MB together | `email.images_too_large`, port `failed` |
| HTML without its pictures | 100 KB | Warning in the preview and the step result. Gmail cuts long messages at about this size |
| Pictures and attachment together | 10 MB, the limit of ADR 0006 | `email.attachment_too_large`, as today |

## Example

An email template `EML-INVOICE` has the bank's logo (shared image), `Dear {{customer.name}},`, a table over `invoice.lines`, a text shown only when `invoice.daysOverdue` is greater than 0, and a **Pay now** button.

```
Generate HTML email (template EML-INVOICE, latest) → Generate PDF → Send email (HTML email with the document attached, subject from the HTML email) → Archive
```

Ten workflows can use it. When marketing changes the wording, one publish updates all ten at their next run.

## Alternatives considered

- **A separate email template module,** with its own tables, endpoints and designer. Cleaner on paper, but it copies versions, publishing, formats, shared images, categories, export and deletion. Rejected.
- **Use document templates for emails as they are.** Positioned headers and millimetre widths don't survive in mail programs, and authors would get broken messages from templates that look right on screen. Rejected.
- **Upload an HTML file made elsewhere,** such as by a marketing agency. Attractive, but the project rule is no raw template HTML, and Verso would have to clean unknown markup. It needs its own ADR if it is wanted.
- **MJML or another email library.** MJML needs Node.js at run time, and none of these is approved. The blocks above are few enough to write by hand. Not proposed.
- **Blocks inside the workflow step.** Adds a logo and rows but shares nothing. Rejected.

## Consequences

- Template authors own the wording and look of emails, with the versions and audit that documents have.
- One publish can change the emails of many workflows at once. A workflow that must not change can name a version number.
- The template code has to branch on the kind wherever it reads a layout: draft validation, preview, image freezing and the run.
- Mail programs differ, and no automatic test shows how a message really looks. Real mailboxes must be checked by hand.
- There is still one message language per template. A second language is a second template and an If / else.

## Tests

- **Layout and renderer:** each block, unknown properties, encoding of hostile values, Show when, missing data, 200 and 201 rows, dark mode, golden files.
- **Links:** encoded values, a field in the server name refused, `javascript:` refused, one field alone.
- **Templates:** create, save, publish, republish after a new logo, delete, export and import for both kinds; packages without `kind`; content hashes of existing templates unchanged.
- **Runs:** pinned and latest versions, frozen formats and pictures, wrong kind, typed steps unchanged, test runs.
- **Send email:** the message as a relay receives it, with inline pictures, attachment and plain text; the same picture used twice; the subject from the HTML email; a message without pictures unchanged.
- **Password:** the check at publish, and at submission after a newer template version adds the field.
- **Frontend and one browser test:** create, design, preview and publish an email template.
- **By hand, before acceptance:** one message sent through a real relay to Outlook for Windows, Outlook on the web, Gmail and a phone.

Documents to update with the build: `docs/api.md`, `docs/layout-model.md`, `docs/runbook.md`, addenda in ADR 0004, 0006 and 0056, a sample under `docs/samples/`, and `CLAUDE.md`.

## Open questions for the owner

1. **Who edits email templates?** Default: the same people who edit document templates.
2. **Can a real relay and a few test mailboxes be made available?** Without them the look in Outlook and Gmail stays unproven. Default: build with a test relay and list the real check as open.
3. **A "Send me a test" button in the designer?** It would send a real email from a template, so it needs your approval. Default: not included.
4. **QR codes in emails,** for example for payments? They would have to be sent as pictures. Default: not in the first version.

## Implementation notes (2026-12-27)

The four open questions were built with their defaults.

- **The starter has no logo place.** A picture needs a file or a shared image to be a valid layout, so the author adds the logo.
- **`widthPx` is required,** so the picture has the same width in every mail program.
- **In the designer** a new block that isn't the first starts 4 mm below the one above it.
- **The designer's checks** mirror the server's for links, pictures and buttons; the server decides.

**Not tried:** a real relay, Outlook, Gmail or a phone. The inline pictures were checked in the message a test SMTP server on the same computer received. The check by hand under Tests is still open.
