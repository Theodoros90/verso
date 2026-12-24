# OCR fixtures (ADR 0068)

Synthetic invoice pictures for the OCR tests (`tests/Verso.UnitTests/Ocr`). Made up, not real data: "Synthetic Supplier Ltd", invoice INV-2026-0042,
two lines and a total of EUR 3100.00, drawn with Arial at 300 DPI on 1600 x 1000 pixels.

- `invoice.png`: upright.
- `invoice-rotated.png`: the same page turned a quarter-turn clockwise (orientation detection must turn it back).
- `invoice.jpg`: the same page as a JPEG (what a scanner stores in a PDF as DCTDecode).
- `invoice-g4.tif`: the same page as a black-and-white TIFF with CCITT Group 4 compression, as a fax or office scanner saves it (ADR 0068 addendum 1).
- `invoice-2pages.tif`: a two-page LZW-compressed TIFF, page 1 upright and page 2 the quarter-turned page.

Both TIFFs were made from `invoice.png` and `invoice-rotated.png` with Windows PowerShell's System.Drawing (GDI+ TIFF encoder); nothing else went in.
