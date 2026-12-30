# ADR 0093: Write with AI in the template designer

- Status: **accepted** (2026-12-29: the owner said "yes, build stage 1 with the defaults"). **Stage 1 is implemented** the same day and **accepted by the owner on 2026-12-30**; stage 2 (rewrite and translate) is not built. See [Implementation notes](#implementation-notes).
- Requested by the product owner on 2026-12-29: "is the app support AI Content Generation: Generate letters, reports and emails?", then "yes, write the ADR for Write with AI".
- Uses the AI connections of ADR 0087 and ADR 0088, and the request pattern of ADR 0031 (the API records, the Worker calls the model, the author decides).
- New package: none. Migration: one table and one column. New endpoints: three.

## Context

Verso can already put AI text into a letter or email, but only while a workflow runs. Draft text (ADR 0030) and Run AI prompt (ADR 0089) write a new text **for each customer**, and a person reviews each one.

Most bank letters don't need that. Every customer gets the same wording, with their own name, amount and date filled in. The slow part is writing that wording once, in the template designer, where AI doesn't help today.

| | Draft text, Run AI prompt | Write with AI (this ADR) |
|---|---|---|
| When | In every run | Once, while the template is designed |
| The model sees | Customer data the author chose | Field names, never values from the data |
| The result | A different text per customer | One wording for everyone |
| Checked by | A reviewer, in each run | The author, before publishing |

This has its own risk: **a mistake in a template reaches every customer who gets the document**, not just one.

## Decision

### 1. What the author does

A **Write with AI** button in the designer of document and email templates, for drafts only:

1. The author describes the text, for example "A polite second reminder that an invoice is overdue. Ask them to call us if they have already paid."
2. The author chooses the language (English or Greek), the tone (neutral, friendly or firm) and the length (short, medium or long).
3. The author ticks the fields the text may use, and picks an AI connection and model.
4. The dialog shows the suggested text, with the fields highlighted and any problems listed (section 5).
5. The author edits it in the dialog, then chooses **Insert**.

Nothing is saved until the author saves the draft. One Undo removes everything that was inserted. The template is published as usual, by a person.

### 2. What the model may write

The model returns **plain text only**, as a list of headings and paragraphs, and for an email also a subject and preview text. Verso turns these into ordinary elements:

| Part | Becomes |
|---|---|
| Heading | A text element in bold |
| Paragraph | A text element |
| Subject, preview text | The email's own settings, only if the author ticks them |

- **New elements go after the selected body element**, or at the end of the body.
- **The model never writes layout JSON, HTML, tables, Show when rules, links or buttons.** Where a table is needed, the author adds it.
- **At most 20 parts and 800 words.** A longer answer is refused, not cut, because a letter that stops halfway can look finished.

This writes the words of a letter. It doesn't design the page.

### 3. Rewriting text that is already there

For a selected text element, the same button offers **Plain language**, **Shorter**, **Translate to Greek** and **Translate to English**. The prototype (v14) has "Rewrite in plain language" in the same place.

- The dialog shows the old and new text side by side. The old text is replaced only when the author chooses **Replace**.
- **The fields must be the same before and after**, with the same formats. If one is missing, added or changed, the dialog says which.
- Style, position and Show when don't change.
- It works on one element at a time, also in a header or footer. Fixed table cells aren't included.

This **sends the element's wording** to the model, not only field names. See question 1.

### 4. What is sent

| Sent | Not sent |
|---|---|
| The author's description and choices | The sample data, or any value from it |
| The names and types of the ticked fields | The rest of the template |
| For a rewrite: that one element's text | The template's name and key |

- **The dialog says "Don't type customer details here"** and lists what will be sent. Verso can't detect a customer's name typed into a description or into fixed wording.
- Field names, the description and the wording are marked as data. The system message tells the model to use only the listed fields, and to invent no amounts, dates, names, laws, fees or contact details.
- **Fields inside lists aren't offered**, because a text element can't show them.

### 5. Verso's checks

The model can't be forced to write a field correctly inside a sentence, so Verso checks the answer:

| Found | What happens |
|---|---|
| A field that wasn't ticked, or an unknown format | Marked in red. **Insert is blocked** until the author fixes or removes it |
| A placeholder such as `[Your Name]` | Marked in red. **Insert is blocked** |
| A number, date, percentage, web address, email address or phone number that the author didn't type | Marked in yellow: "Check this, AI may have made it up" |
| A ticked field that isn't used | Listed as a note |
| HTML or Markdown | Kept as plain characters and marked in yellow |

**Verso can't tell whether the text is true, legal or suitable.** "We will close your account" passes every check. The author is responsible for that, and the dialog says so.

**Missing data still stops a document.** If the text uses `{{customer.title}}` and a customer has none, that document fails with `binding.missing`, as with any field. The author ticks only fields that are always filled, or adds a Show when rule. The dialog reminds them.

### 6. Permission and roles

- **Template authors and administrators** can use it, as with every other change to a template.
- **A new switch on the AI connection, "Allow Write with AI".** It is off for every cloud connection, and on for the bank's own servers. An API connection of the older setup works as it does for the other AI features.
- Template authors can't read `/api/v1/ai-connection-options` today, because it is for workflow authors. They get their own short list: only the connections that allow this, with name and models.
- The button is hidden when no connection allows it.

### 7. Storage and audit

- The request and the answer are kept for 24 hours, readable only by the author who asked, then deleted.
- `TemplateTextRequested` records who asked, the template, the kind (write or which rewrite), the connection, the model, and the number of fields and characters. **It never holds the description or the text.**
- A cloud request is also audited before it is sent, as for every AI feature (ADR 0087).
- One request at a time per person. It is never retried automatically.

### 8. API and code

- `POST /api/v1/template-text-requests` with the template id, `kind` (`write`, `plain`, `shorter`, `translate`), `language`, `tone`, `length`, `description`, `fields` and, for a rewrite, `text`. It answers 202.
- `GET /api/v1/template-text-requests/{id}` for the result, as Suggest mappings does.
- `GET /api/v1/template-text-options` for the connections a template author may pick.
- Limits: description 1,000 characters, 100 fields, text to rewrite 5,000 characters, one model call of at most 90 seconds.
- The Worker calls `AiModelClient` with the new use `write-template-text`, so every provider works without new provider code.
- The checks of section 5 run in the designer, where the text is edited, and use the token reader it already has. The API's draft validation stays as it is.
- Migration `TemplateTextRequests`: the table `templates.TextRequests`, and `AllowTemplateText` on `connections.AiConnections`. The least-privilege grants follow `MappingSuggestions`.

### 9. Build order

| Stage | Contents |
|---|---|
| 1 | Write new text, for documents and emails (sections 1 and 2) |
| 2 | Rewrite, shorten and translate one element (section 3) |

## Example

Description: "Second reminder that an invoice is overdue. Ask them to call if they have paid." Ticked fields: `customer.name`, `invoice.number`, `invoice.total` and `invoice.dueDate`. A possible answer:

> Dear {{customer.name}},
>
> Our records show that invoice {{invoice.number}} for {{invoice.total | money}}, due on {{invoice.dueDate | date}}, is still unpaid.
>
> Please pay within **7 days**. If you have already paid, please call us.

"7 days" is marked in yellow, because the author never mentioned it. The author changes it to the bank's real term, then inserts the three paragraphs.

## Alternatives considered

- **Let the model make the whole template,** with layout, tables and rules. It is more impressive in a demo, but a wrong rule or table is hard to notice, and the result wouldn't follow the bank's design.
- **Use the Assistant page (ADR 0045).** Template text is on its list of later work, but its context holds workspace data that this doesn't need, and the author would have to copy the text across.
- **Write the text in each run with Draft text.** Right when the text must differ per customer. For fixed wording it means a review for every letter, and it sends customer data to the model.
- **Send the sample data for better text.** Sample data is often copied from a real case.
- **Send the whole template on a rewrite,** for a consistent tone. It sends more than the task needs.
- **Copy text from an AI tool outside Verso.** This is what authors may do today, without the bank's approved models, checks or audit.

## Consequences

- Authors get a first version of a letter or email quickly, in English or Greek.
- **One missed mistake reaches many customers.** The checks catch wrong fields and some invented facts, not wrong promises. Verso has no second person who approves a template before it is published, so today the same author can write, insert and publish. See question 2.
- **Translations need someone who reads both languages.** Verso checks only that the fields are the same.
- Small local models may write weak Greek. The quality check below decides which model is good enough.
- A published version doesn't show that AI helped to write it. The audit shows only that the author asked for text on that template.
- **Not included:** whole layouts, tables, pictures, Show when suggestions, Greek and English versions kept in step, a chat with follow-up questions, shared prompts, a bank style guide, and Word or RTF import.

## Tests

- **Privacy:** no sample value, template name or other element's text appears in the request, the logs or the audit.
- **Checks:** unknown fields, wrong formats, placeholders in square brackets, invented numbers, dates and addresses, HTML, and text that looks like instructions to the model.
- **Rewrite:** a missing, added or changed field is reported. Style and Show when stay the same.
- **Insert:** documents and emails, the position, one Undo, and the limits on elements and characters. The result passes the existing draft validation.
- **Access:** roles, the new switch, one request at a time, and only the author sees a request. Published versions have no button.
- **Email:** the subject and preview text change only when ticked, and stay on one line.

**Quality check, before real use:** at least 20 made-up letters and emails, half in Greek, read by someone from the bank who writes customer letters. Report how many were usable with small edits, how many held an invented fact, and how many of those facts Verso marked.

Documents to update with the build: `docs/api.md`, `docs/runbook.md`, the OpenAPI snapshot and generated types, `CLAUDE.md`, ADR 0045 (a note pointing here) and a sample in `docs/samples`.

## Implementation notes

Stage 1: writing new text for documents and emails. Where the build differs from the text above, or fills a gap in it:

- **Only AI connections can be used,** not API connections of the older setup. Those have no permission an administrator could give or refuse, and the list would show partner systems to template authors. In Development too, an AI connection must exist, even when the Worker sends everything to a local model.
- **The request has no `kind` or `text` yet.** Both come with stage 2. The audit entry already says `write`.
- **A single brace, a run of underscores and `XXXX`** also count as broken fields or placeholders and block Insert.
- **Numbers written as words** ("ten days", "δέκα ημέρες") are marked in yellow too, from a fixed list of English and Greek words. Months, weekdays, and names of people or laws aren't recognised.
- **What the author typed isn't marked,** wherever it is used. If the author typed "7 days" and the text says "7%", only the reader can notice.
- **An email's subject and preview text** start ticked only when the email has none.
- **New paragraphs get 4 mm of space above,** so they don't touch.
- The table `templates.TextRequests` has no link to the template that could stop an unused template from being deleted (ADR 0058).

### First try with a real model (2026-12-29)

The request of the build, sent once in English and once in Greek from a script to a local Ollama with `qwen2.5:3b` (not through Verso's API and Worker), for a second payment reminder with four fields:

| Language | Time | Result |
|---|---|---|
| English | 35 s | A short, plain reminder. It wrote `[customer.name]` instead of a field, which Verso blocks, used one of the four fields, and signed as "The Bank Team" |
| Greek | 71 s | **Unusable:** wrong words and sentences without meaning. Verso's checks don't catch this |

**This model is too small for Greek letters.** One try each is an impression, not a measurement; the quality check with 20 letters and emails is still open.

## Open questions for the owner (answered 2026-12-29: the defaults, stage 1 first)

1. **May the wording of a template element be sent to the model for a rewrite or translation?** It is the bank's own text, normally without customer data, but Verso can't check that. With a cloud connection it leaves the bank. Default: yes, under the new switch, which is off for cloud connections.
2. **Is the author's own check enough before AI text is published?** Default: yes, as for text the author types. The alternative is a second person who approves a template before it is published. That would be useful for all templates, not only AI text, so it needs its own ADR.
3. **Which stages should be built?** Default: stage 1 first, then stage 2 after you have tried it.
