# ADR 0060: Barcode and QR code element

- Status: accepted (implemented 2026-12-21, awaiting acceptance)
- Requested by the product owner on 2026-12-21 ("in Template should be able to create barcodes, linear codes etc."). The design (formats, no package, SVG and PNG drawing, refuse a bad value) was proposed in the conversation and approved the same day with "yes, build it".

## Context

Bank documents carry machine-readable codes: an invoice number as a linear barcode for the mail room, a QR code with a payment reference, an EAN-13 on a product sheet. The layout model had no element that could draw one. The renderer (`Verso.Rendering`) may not have dependencies, and Chromium prints PDFs with JavaScript off and the network blocked, so a JavaScript barcode library cannot be used either.

## Decision

1. **A new element type `barcode`**, allowed in the header, body and footer. Props: `format`, `value`, `showText`?, `color`?, `level`? (QR only), `widthMm`? / `heightMm`? (body only).
2. **Formats:** `code128` (printable ASCII; digit runs switch to subset C), `qr` (byte mode, UTF-8, versions 1–40, error-correction `l` / `m` / `q` / `h`, default `m`, the mask chosen by the standard's penalty rules), `ean13` (12 digits and the check digit is added, or 13 digits and it is verified), `code39` (capital letters, digits and `- . space $ / + %`), `itf` (Interleaved 2 of 5, an even number of digits). Data Matrix and PDF417 are not built.
3. **No package.** The encoders are written for Verso in `Verso.Rendering/Barcodes` and draw the symbol themselves: an inline SVG for the HTML preview and the PDF (vector, sharp at any print size; inline SVG needs no relaxation of the Content-Security-Policy), and a PNG for Word. The PNG writer needs zlib, which the dependency-free renderer may not reference (`RendererPurityTests`), so it lives in `Verso.Rendering.Docx` (Worker only); the resolver hands the writer the symbol (`BarcodeBlock`).
4. **The value** is text with `{{path}}` / `{{path|filter}}` tokens, resolved like a text element's (the data's filters apply). Maximum 500 characters; each format has its own limits (Code 128: 80, Code 39 and ITF: 40, QR: what fits version 40 at the chosen level).
5. **A value the format can't carry is an error, never a different code.** Letters in an EAN-13, a lower-case letter in Code 39, an odd number of digits in ITF, a wrong EAN check digit, non-ASCII text in Code 128: the render reports `barcode.invalid_value` (a message naming the rule, never the value) and draws an empty dashed frame (Word: the element is left out), so the execution engine rejects the document as it does for a missing value (`binding.missing`, `binding.not_scalar`, `token.malformed` apply to the tokens as everywhere). Lower-case letters are refused rather than upper-cased, so the code never differs from the data.
6. **Size.** In a header or footer the code fills the element's box. In the body it is `widthMm` × `heightMm` (5–200), default 60 × 15 mm for a linear code and 28 × 28 mm for a QR code. A linear code stretches its bars to the height; a QR code stays square inside the box. The quiet zone (10 modules linear, 11 for EAN-13, 4 for QR) is added around the symbol, inside the box, on a white background, so a code placed on a coloured box still scans.
7. **Text under the code** (`showText`): the value as encoded (EAN-13 with its check digit), 7 pt monospace. On by default for linear codes, off for QR codes (which often hold a link a reader should not have to see). Word gets the text as a small paragraph under the picture.
8. **Colour** is a validated `#RRGGBB` (default black). The designer warns nothing about contrast; scanners need dark bars on a light background and the background is always white.
9. **Designer.** The palette has "Barcode / QR code". The canvas shows a sketch (a made-up bar pattern or a QR icon) and the value with its fields filled in from the sample data; the real code is drawn only by the server preview, the PDF preview and the document, because the encoders are .NET. The properties panel has the type, value (with an "Insert data field" picker), error correction, the text switch, colour and the body size. Tokens in the value are checked against the data model like a text element's.
10. **No migration, no endpoint change, no package, no change to the OpenAPI snapshot** (the layout is JSON). Existing templates are unaffected. Published versions are immutable as before; the element only exists in layouts that use it.

## Verification

- Unit tests: symbology tables (every Code 128 pattern is 11 modules and distinct, Code 39 patterns have three wide elements, ITF two), the check digits, the QR format and version information against the standard's values, the Reed-Solomon codewords against zero syndromes, finder patterns, parser errors, HTML and Word output, no value in messages.
- An independent decode check (not part of the suite): the symbols were written as PNG files (`VERSO_DUMP_BARCODES=<folder>`, test `DumpForExternalDecoding`) and read back with the ZXing JavaScript library, a throwaway install outside the repository. 19 of 19 decoded to the original text: Code 128 (text, all-digit, odd digit runs, mixed), Code 39, EAN-13 (12 and 13 digits), ITF, and QR at all four levels, with non-ASCII text and long values (multiple blocks). ZXing's ITF reader accepts only 6, 8, 10, 12 or 14 digits, so a 4-digit ITF was not read by it; a 6-digit one was.
- The same check on the real screen rendering: Chromium's screenshot of the HTML preview (the SVG stretched into its box, a header QR code and three body codes) was read by ZXing: both QR codes, the Code 128 and the EAN-13 decoded (`BarcodePdfTests.DumpPreviewScreenshot`).
- Chromium: a PDF with a header QR code and three body codes prints on one page (`BarcodePdfTests`).

## Limitations

- Code 128 uses subsets B and C only (no control characters, which subset A would carry). Code 39 has no check character and no "full ASCII" mode. QR has byte mode only (numeric and alphanumeric modes would make some codes smaller) and no structured append, Kanji or ECI.
- A scanner was not tried against a printed page. Print at 300 dpi or better, keep the bars at least 0.25 mm wide for linear codes (a 60 mm Code 128 of 15 characters is about 0.35 mm per module) and QR modules at least 0.4 mm.
- The designer canvas shows a sketch, not the real code.
