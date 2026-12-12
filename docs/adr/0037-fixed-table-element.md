# ADR 0037: Fixed table element, and imported placeholders as data fields

- Status: accepted (implemented 2026-12-07, awaiting acceptance)
- Requested by the product owner on 2026-12-07. After the import fixes of ADR 0011 addendum 1, a real bank document (a security trade confirmation) still imported "jumbled". It is mostly a two-column table of labels and values, and the page body had nothing to hold one: only repeating tables, which take one row per record of a list. The owner chose to add a fixed table element. They also chose to turn the document's yellow-highlighted `[placeholders]` into data fields when importing.

## Context

Layout model v1 (plan decision D4) has a flowing body whose blocks stack top to bottom. Its only tabular element is `table`, which repeats one row per item of an array. Word documents use tables for page layout far more often than for lists: label / value pairs, an address beside a reference block, a banner across a shaded row. The import could only turn such tables into lines of text ("ISIN: [ISIN code]"), which loses the columns, the cell shading and the alignment. A person designing a template by hand had the same gap.

## Decision

1. **A new element type, `grid` ("Fixed table" in the designer), allowed in the body only.** Its props are:
   - `columns`: 1–12 items of `{ widthPct? }`, with the widths adding up to at most 100% (columns without a width share the rest);
   - `rows`: 1–200 items of `{ cells: [...] }`. A cell is `{ text, style?, fill?, span? }`. `text` follows the rules of the `text` element: `{{path}}` / `{{path|filter}}` tokens and `\n` line breaks, at most 2,000 characters. `style` overrides the table's `style` property by property. `fill` is a `#RRGGBB` background. `span` (1–12, default 1) is how many columns the cell covers, and the spans of every row must add up to the number of columns;
   - `borders`: `all` (default), `rows` (lines between rows only) or `none`;
   - `borderColor`: optional, default `#C4CDD6`;
   - `style`: optional, the cells' default text style.

   At most 1,200 cells per table. The table still counts as one element towards the 500-element limit. It is not allowed in the header and footer, which are positioned bands: text and boxes laid out side by side already serve there, and the import places header and footer tables that way (ADR 0011 addendum 1).
2. **Rendering.** The HTML and PDF output is a `<table class="v-grid">` across the content width, with the column widths, `colspan`, cell fills and borders. A row is never split across pages, but the table may break between rows. Values are HTML-encoded and missing values are reported with the existing issue codes (`binding.missing`, `binding.not_scalar`, `token.malformed`) against the table's id. The Word output is a real Word table: fixed column widths, `gridSpan` for spans, cell shading for fills and borders per `borders`, with the cell text's style. `{{page}}` and `{{pages}}` stay ordinary data paths in the body, as everywhere else in the body.
3. **Bindings.** Every token in a cell counts as a data binding of the table, like the tokens of a text element. It is checked against the data model, shown in the data tree's "mapped" ticks, and blocks publishing until mapped (unchanged rule).
4. **Designer.** "Fixed table" is in the element palette. Its properties panel edits the columns (add, remove, width), the rows (add, remove) and each cell's text, with an "Insert data field" picker. A selected cell also has bold, italic, alignment, text colour, fill and span controls. The table's typography, border mode and border colour are edited like other elements'. The canvas shows the table with its fills and borders, with tokens as binding chips or sample values.
5. **Import (amends ADR 0011 addendum 1).** A table in the body that is page layout rather than a list now becomes a fixed table instead of lines of text. It keeps:
   - its column grid and widths (DOCX `tblGrid` / `gridSpan` / `gridBefore`; RTF: every distinct `\cellx` edge of its rows is a column boundary);
   - merged cells as spans, and cell shading as fills;
   - its empty rows (space to write in, in a form);
   - each cell's text with the style of its first paragraph. Automatic-colour text on a dark fill is written white, as Word draws it.

   What a fixed table can't hold is adjusted:
   - Columns narrower than 3% (slivers Word's grid leaves) are joined with their narrower neighbour. A table with more than 12 columns has its narrowest neighbouring columns joined.
   - Cells merged down several rows are split again, with the text in the top cell.
   - A table over 200 rows or 1,200 cells becomes several fixed tables.
   - A picture in such a table is placed as an image block above the table, because a cell holds only text.

   Borders follow the file: a table whose borders draw lines (its own `tblBorders`, its table style's, or a cell's `tcBorders`; RTF `\clbrdr…` / `\trbrdr…` with a line style) gets `all`, otherwise `none`. List tables, and header and footer tables, are unchanged. The earlier rule that recoloured white text on a shaded body cell now applies only to list tables, since a fixed table keeps its shading.
6. **Placeholders become fields (import only).** Text in square brackets whose label Word shows highlighted, such as `[ISIN code]`, becomes a data field named in camelCase from its words: `{{isinCode}}`.
   - Highlighting is `w:highlight` in DOCX or `\highlightN` (N > 0) in RTF. Every letter of the label must be highlighted, possibly over several runs; the brackets themselves may be highlighted or not.
   - Words in capitals are lower-cased after their first letter (`[ACCOUNT NO]` → `{{accountNo}}`). A name that would start with a digit gets the prefix `field`. `page` and `pages` become `pageValue` / `pagesValue`, because they are page numbers in a header or footer.
   - The same placeholder anywhere in the document becomes the same field. Bracketed text that isn't highlighted stays as it is.
   - The import report names the fields made (the first eight) and says to add them to the data model before publishing.

No new package, no API change (the layout is opaque JSON to the API; the server's `LayoutParser` validates it), no migration.

## Consequences

- Form-like documents import with their columns, shading and alignment. Hand-made templates can have label / value blocks and banners without abusing a repeating table.
- Layouts with a `grid` are rejected by a server running an older build. Templates are only saved and rendered by this one application, so this matters only when rolling back.
- A cell holds text only: no images, data fields with labels, nested tables or per-word formatting. Mixed formatting inside a cell is simplified to its first style, as for paragraphs.
- Row heights follow the content. Word's exact row heights and vertical alignment are not kept.
- Placeholder detection depends on the author's highlighting. Unhighlighted placeholders, or other markers such as `<<field>>` or `«field»`, are not converted.
