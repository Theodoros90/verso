# OCR fixtures (ADR 0068)

Synthetic invoice pictures for the OCR tests (`tests/Verso.UnitTests/Ocr`). Made up, not real data: "Synthetic Supplier Ltd", invoice INV-2026-0042,
two lines and a total of EUR 3100.00, drawn with Arial at 300 DPI on 1600 x 1000 pixels.

- `invoice.png`: upright.
- `invoice-rotated.png`: the same page turned a quarter-turn clockwise (orientation detection must turn it back).
- `invoice.jpg`: the same page as a JPEG (what a scanner stores in a PDF as DCTDecode).
