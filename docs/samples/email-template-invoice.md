# Sample: a designed invoice email used by several workflows

A template author designs the message once. Every workflow that uses it gets the new wording when the template is published again ([ADR 0079](../adr/0079-email-templates.md)). Synthetic data only (`tests/fixtures/invoice`).

## 1. Design the message

Templates → **New template** → Kind **Email**, key `EML-INVOICE`. The example message opens in the designer. Import `tests/fixtures/invoice/sample.json` as the data, then:

| Part | Setting |
|---|---|
| Subject | `Invoice {{invoice.number}}` |
| Image (first block) | The shared image `logo`, width 160, alternative text `Example Bank` |
| Text | `Dear {{customer.name}}, your invoice is attached.` |
| Repeating table | Pick the list of lines in the data, then its columns |
| Button | `Pay now`, link `https://pay.example.com/{{invoice.number}}` |

Open **Preview**, look at Desktop and Phone, then **Publish**. The subject and theme show at the side while no block is selected.

## 2. Use it in a workflow

**API submission** → **Generate HTML email** → **Generate PDF** → **Send email** → **Archive**.

| Step | Setting |
|---|---|
| Generate HTML email | Make the email from: *An email template*, `EML-INVOICE`, latest published version |
| Generate PDF | A published invoice template |
| Send email | To `{{customer.email}}`, Subject from: *The HTML email*, Attach: *HTML email as the message, with the document attached* |
| Archive | Folder and retention as usual |

Fill in Send email's **Message** too: it is the plain text for mail programs that don't show HTML.

## 3. Change the wording

Start a new draft of `EML-INVOICE`, edit it and publish. The next run of each workflow that uses the latest version sends the new wording; runs already submitted keep the version they started with. A workflow that must not change names a version number.

## Good to know

- A button's address is typed up to the server name. Data can only fill in what comes after it, or be the whole address when the field stands alone, as in `{{formLink.url}}`.
- A table shows at most 200 rows. A longer list takes the `failed` output; put it in the PDF.
- **Test run** makes the real HTML file but simulates the sending.
