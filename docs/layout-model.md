# Template layout model v1

The layout is the `layout` JSON of a template version. It's parsed and validated by `Verso.Rendering.Layout.LayoutParser` (strict: unknown properties are errors) and rendered by `Verso.Rendering.Html.HtmlRenderer`. A complete example is [tests/fixtures/invoice/layout.json](../tests/fixtures/invoice/layout.json).

## Structure (plan decision D4)

```json
{
  "layoutSchemaVersion": 1,
  "header": { "heightMm": 62, "elements": [ /* positioned elements */ ] },
  "body":   { "blocks":   [ /* flow blocks */ ] },
  "footer": { "heightMm": 10, "elements": [ /* positioned elements */ ] }
}
```

- **header / footer:** fixed-height bands (0–150 mm), printed on **every page** unless `showOn` says otherwise (below). Elements are absolutely positioned inside the band, in mm, relative to the page margins: `{ "id", "type", "xMm", "yMm", "widthMm", "heightMm", "props" }`. Content outside the band is clipped.
- **body:** blocks stack top to bottom across the content width and flow onto further pages: `{ "id", "type", "spaceBeforeMm"?, "props" }`. A repeating table breaks between rows and repeats its column headings on each page.
- **`showOn`** (header and footer, optional): `all` (default), `first`, `last`, `not-first` or `not-last`, written in lower case with hyphens. The PDF prints the band only on those pages and keeps its space empty on the others; a one-page document counts as both first and last. In Word, `first` and `not-first` use "different first page", `last` writes the band at the end of the document, and `not-last` stays on every page with the warning `band.page_rule_unsupported`. The designer and the HTML preview show the band once. See [ADR 0012](adr/0012-header-footer-page-rules.md).
- `header`, `body` and `footer` are optional; `{ "layoutSchemaVersion": 1 }` is a valid (empty) layout.
- Element `id`s: 1–64 characters `A–Z a–z 0–9 - _`, unique in the layout. At most 500 elements.
- Page size and margins come from the version's `pageSettings`, not the layout.

## Element types

| `type` | Allowed in | `props` |
|---|---|---|
| `text` | header, body, footer | `text` (may contain `{{path}}` / `{{path\|filter}}`; `\n` = line break), `style`? |
| `field` | header, body, footer | `binding` (data path), `filter`?, `label`?, `style`? |
| `table` | body | `binding` (path to an array), `columns`: `[{ header, binding (relative to the row), filter?, align?, widthPct? }]` (≥ 1; widths ≤ 100% total), `emptyText`?, `style`? |
| `divider` | header, body, footer | `thicknessPt`? (0.25–6, default 0.75), `color`? |
| `box` | header, footer | `borderColor`?, `fill`?, `radiusMm`? (0–20) |
| `image` | header, body, footer | Either `src`: `data:image/png;base64,…` or `data:image/jpeg;base64,…` only (≤ ~500 KB; external URLs and SVG are rejected), or `shared`: the key of a shared image (`^[a-z][a-z0-9-]{0,47}$`, ADR 0050; at most 20 different keys per layout), never both. `alt`?, `fit`? (`contain` \| `cover`). A shared image's picture is filled in before rendering (frozen on a published version, current for a draft); without one it renders as an empty frame with the error `image.shared_missing` |
| `grid` (Fixed table, ADR 0037) | body | `columns`: `[{ widthPct? }]` (1..12; widths ≤ 100% total), `rows`: `[{ cells: [{ text, style?, fill?, span? }] }]` (1..200 rows; each row's spans add up to the column count; cell text ≤ 2,000 characters with `{{path}}` / `{{path\|filter}}` tokens; at most 1,200 cells), `borders`? (`all` (default) / `rows` / `none`), `borderColor`? (default `#C4CDD6`), `style`? (the default for every cell; a cell's `style` overrides it property by property) |
| `barcode` (ADR 0060) | header, body, footer | `format`: `code128` \| `qr` \| `ean13` \| `code39` \| `itf`; `value`: text with `{{path}}` / `{{path\|filter}}` tokens (≤ 500 characters); `showText`? (default: yes, but no for `qr`); `color`? (default `#000000`); `level`? (`l` \| `m` \| `q` \| `h`, QR only, default `m`); `widthMm`? / `heightMm`? (5–200, used in the body: default 60 × 15 mm, QR 28 × 28 mm; in a header or footer the code fills the element's box). Drawn as an inline SVG (a PNG in Word) with a white quiet zone around it. A value the format can't carry (letters in an EAN-13, an odd number of digits in `itf`, lower-case in `code39`, non-ASCII text in `code128`) is the error `barcode.invalid_value`, never a different code |
| `signature` | header, body, footer | `label`? (default "Authorised signatory") |

`style` (all optional): `fontSizePt` (5–48, default 10), `bold`, `italic`, `align` (`left` \| `center` \| `right`), `color`, `font` (`sans` \| `serif` \| `mono`).

Colors are always `#RRGGBB`. Enum values are lower case.

## Show when (any element, ADR 0062)

Every header, footer and body element may have `showWhen` next to its `id` and `type`. The element appears only when the rule holds for the data. When it doesn't, the element is left out: a body block loses its `spaceBeforeMm` too, a header or footer element leaves its box empty, Word gets no paragraph, table or picture, and the element's own values are not read, so they report nothing. Without `showWhen` an element always appears.

```json
{ "id": "overdue", "type": "text", "props": { "text": "Please pay {{invoice.number}} now." },
  "showWhen": { "match": "all", "rules": [
    { "path": "invoice.daysOverdue", "op": "greater", "value": "14" },
    { "match": "any", "rules": [
      { "path": "invoice.paidAmount", "op": "less", "field": "invoice.total" },
      { "path": "customer.type", "op": "equals", "value": "retail" } ] } ] } }
```

- **A rule** is `{ path, op, value? | field? }`. `op` is `filled` or `empty` (no `value` and no `field`), or one of `equals`, `not-equals`, `greater`, `greater-or-equal`, `less` and `less-or-equal`. A comparison takes exactly one of `value` (a string of 1–200 characters) or `field` (another data path, whose value is compared).
- **A group** is `{ match: all | any, rules: [...] }`: 1–20 rules or groups. Groups nest up to 3 levels, and a `showWhen` has at most 30 rules in all. Rules are read in order, and reading stops once the group is decided, so a later rule's missing field isn't reported.
- **Comparison.** Numbers compare as numbers (`"21"` and `21.0` are equal, and 21 < 100). `yyyy-mm-dd` dates, optionally with a time, compare as dates. Other text compares ignoring capitals and surrounding spaces, and `true` / `false` compare as text. `greater` / `less` on anything else don't hold.
- **`filled`** means present, not `null`, not blank text and not an empty list or group. `0` and `false` count as filled. `empty` is the opposite.
- **Missing values.** A missing or non-single value in a comparison equals nothing, so only `not-equals` holds, and the render gives a warning (never an error).
- **Never an expression.** For logic the rules can't express, compute a field in the workflow (Transform data, Run JavaScript, ADR 0048) and check that field here.

## Page numbers (header and footer)

In the **text** of a header or footer element, `{{page}}` is the number of the page it is printed on and `{{pages}}` is how many pages the document has, so `Page {{page}} of {{pages}}` counts correctly on every page. Both tokens are reserved only there, and only without a filter: in the body, or as `{{page|upper}}`, they are ordinary data paths. The designer shows them as 1 and N; the sheet preview shows page 1 of 1; the PDF fills in the real numbers (also when a [`showOn`](adr/0012-header-footer-page-rules.md) rule prints the band on some pages only, because numbering follows the whole document); a Word file gets live PAGE and NUMPAGES fields. Importing a Word or RTF document turns its page-number fields in the header and footer into these tokens.

## Bindings and filters

A data path is dotted property names: `invoice.number`, `customer.address`. No indexing, functions or expressions. Table column bindings are relative to the row (`description`, `amount`).

| Filter | Input | Output |
|---|---|---|
| `money` | number or numeric string | `€1,234.50`, `-€12.00` (2 decimals, half away from zero) |
| `number` | number or numeric string | `18,450`, `0.2185` |
| `date` | `YYYY-MM-DD` or ISO 8601 date-time | `02 Nov 2026` (the date as written; no time-zone shift) |
| `time` | ISO 8601 date-time or `HH:mm[:ss]` | `14:05` (the clock as written; no time-zone shift) |
| `datetime` | ISO 8601 date-time or `YYYY-MM-DD` (midnight) | `02 Nov 2026 14:05` |
| `year` / `month` / `day` | same as `date` | `2026` / `11` / `02` |
| `upper` / `lower` | any single value | case-converted text |

The examples are the defaults. An administrator sets the date, time and date-and-time patterns, the separators and the currency symbol in Configuration, Formats ([ADR 0049](adr/0049-format-settings.md)); each template version keeps the settings in force when it was published (versions published before keep the defaults). Formatting never depends on the server's culture. Per-template locales are an open decision (plan §10).

## Rendering

`HtmlRenderer.Render(layout, page, data, mode, title)` returns:

- `Html`: a self-contained preview document, one continuous sheet (header, body, footer), for screens. Page breaks are only visible in the PDF.
- `Print`: the same content split for Chromium: `BodyHtml` (flows across pages), `HeaderTemplate` / `FooterTemplate` (Chromium repeats them in the top/bottom margin of every page), paper size, and top/bottom margins (page margin + band height). The PDF step (M5) passes these to `Page.printToPDF` with `displayHeaderFooter`. Verified with Chromium in M3: a 60-line invoice paginated over 3 pages with the full header, footer and table headings on each.
- `Issues`: problems found while rendering.

Modes: **Preview** shows unresolved values as a dashed `{{path}}` placeholder. **Final** renders them empty. Both report the issue, so the execution engine can reject an incomplete document.

PDF (Verso.Rendering.Pdf, Worker only): Chromium prints the `Print` parts with JavaScript disabled, offline, and every request aborted. Fonts: the HTML names Schibsted Grotesk, Source Serif 4 and IBM Plex Mono, with system fallbacks. The PDF step inlines those fonts (static 400/600 weights, normal and italic; latin subset, including €) as `data:` URIs, so PDFs embed real subset fonts. Static rather than variable fonts, because Chromium turns variable fonts into Type 3 outlines. The screen preview keeps the system fallbacks. Bold (`"bold": true`) is weight 600.

Safety: every text and data value is HTML-encoded (data that looks like `{{…}}` is printed literally, never re-evaluated). CSS values only come from validated numbers, enums and colors. Documents carry a Content-Security-Policy (`default-src 'none'`), so no scripts and no network requests. The renderer has no file, network, database, ASP.NET or Playwright dependencies (checked by `RendererPurityTests`).

## Issue codes

| Code | Severity | Meaning |
|---|---|---|
| `binding.missing` | error | No value at the path (missing, or JSON `null`) |
| `binding.not_scalar` | error | The path points at an object or array where a single value is needed |
| `barcode.invalid_value` | error | A barcode's value can't be encoded in its format (the message names the rule, never the value) |
| `table.not_array` | error | A table's binding isn't a list |
| `token.malformed` | error | Text contains `{{…}}` that isn't a valid binding (bad path or unknown filter) |
| `condition.missing` | warning | A `showWhen` rule compares a value (or other field) that isn't in the data; the rule doesn't hold (`not-equals`: it does) |
| `condition.not_scalar` | warning | A `showWhen` rule compares a list or group; the rule doesn't hold (`not-equals`: it does) |
| `condition.not_comparable` | warning | A `showWhen` `greater` / `less` rule meets values that aren't both numbers or both dates; the rule doesn't hold |
| `filter.invalid_input` | warning | The filter can't format the value (e.g. `money` of `"abc"`); the raw value is shown |
| `band.page_rule_unsupported` | warning | Word output only: a header or footer set to `not-last` can't be left off the last page, so it stays on every page |

An empty list is not an issue: the table shows `emptyText` (if set) or no rows.

## Not in v1

Page numbers in the body (they exist in headers and footers only), fonts in the screen preview (they're embedded only in PDFs), side-by-side columns in the body, and per-template locale/currency.

## Email templates (ADR 0079)

A template of the kind `email` has a layout of its own, parsed as strictly by `LayoutParser` and rendered by `Verso.Rendering.Email.EmailTemplateRenderer`:

```json
{
  "emailSchemaVersion": 1,
  "subject": "Invoice {{invoice.number}}",
  "previewText": "Your invoice is ready",
  "theme": { "accent": "#1A3442", "background": "#F2F4F6", "font": "sans", "language": "en", "darkMode": true },
  "blocks": [ { "id": "pay", "type": "button", "spaceBeforeMm": 6, "props": { "label": "Pay now", "link": "https://pay.example.com/{{invoice.number}}" } } ]
}
```

- `subject` (required) and `previewText`: one line, at most 200 characters, with `{{tokens}}`. `theme` and each of its values are optional.
- At most 100 `blocks`, one under the other in a column 600 px wide that narrows on a phone. Block types: `text`, `field`, `table`, `grid`, `divider`, `image`, `button`. `spaceBeforeMm` and `showWhen` work as in the body of a document.
- `image`: `src` or `shared`, plus `alt` (required), `widthPx` (required, 16–536), optional `align` and `link`. No `fit`.
- `button`: `label` (at most 80 characters), `link`, optional `color` and `align`.
- A `link` (at most 500 characters) is a typed `http`, `https` or `mailto` address whose fields come after the server name and are URL-encoded, or one field alone, checked when the email is made.

Issue codes besides the ones above:

| Code | Severity | Meaning |
|---|---|---|
| `email.subject_empty` | error | The subject has no text for this data |
| `email.url_invalid` | error | A link isn't an http, https or mailto address for this data |
| `email.too_many_rows` | error | A repeating table's list has more than 200 items |
| `email.images_too_large` | error | The pictures are larger than 1 MB together |
| `email.html_large` | warning | The message is longer than about 100 KB without its pictures; Gmail cuts such messages |

## Word (DOCX) output

The Generate DOCX step (ADR 0003) uses the same layout and bindings. `Verso.Rendering.Docx.DocumentResolver` applies the data (same rules and the same issue codes as `HtmlRenderer` in Final mode) and `Verso.Rendering.Docx` (Worker only) writes the result with the Open XML SDK. Mapping: `text`/`field` → paragraphs (size, bold, italic, colour, alignment; fonts Arial / Times New Roman / Courier New); `table` → a Word table whose heading row repeats on each page; `grid` → a Word table with the same column widths, merged cells (grid span), cell shading and borders, rows kept whole; `divider` → a bordered paragraph; `image` → an inline picture (header/footer: the element's size; body: its own size up to the content width); `signature` → a line with the label under it; `box` → omitted; an element whose `showWhen` doesn't hold → nothing. Header and footer elements become paragraphs in reading order (Word can't position them absolutely). Page size, orientation and margins come from the page settings.
