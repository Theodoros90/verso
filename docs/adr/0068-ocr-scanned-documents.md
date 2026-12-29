# ADR 0068: OCR for scanned PDFs and images in Extract fields and Classify document (Tesseract in the Worker)

- Status: **accepted 2026-12-24 with the proposed defaults for every open question** (owner: "proceed with the proposed defaults and build it"); implemented 2026-12-24; **accepted by the owner 2026-12-29**. What the implementation changed or added: [Implementation notes](#implementation-notes-2026-12-24). TIFF uploads added the same day: [Addendum 1](#addendum-1-2026-12-24-tiff-uploads).
- **Extended by [ADR 0090](0090-read-handwriting-with-a-vision-model.md) (2026-12-28):** Extract fields can also send scanned pages as pictures to a vision model, to read handwriting. OCR then finds which way up a page is and which values only the model read.
- Requested by the product owner on 2026-12-24 ("the app can do: OCR, extract data from scanned documents and images?", then "yes, write the ADR for Tesseract OCR"), after three options were compared: a local OCR engine (this ADR), a vision model on the bank's model server, and Windows' built-in OCR.
- Builds on [ADR 0027](0027-extract-fields-step.md) (Extract fields, which put scans and images out of scope: "no OCR in this version"), [ADR 0028](0028-classify-document-step.md) (Classify document, same reader), [ADR 0066](0066-pdf-form-fields.md) (form fields) and [ADR 0067](0067-pdf-tables-layout-and-list-fields.md) (page text from word positions, list fields).

## Context

Extract fields and Classify document read only text that is already in the file: a PDF's text layer and form fields, or a text file. Much of what a bank receives is scanned: signed forms, letters, ID copies, invoices photographed or scanned at a branch. Today such a PDF ends `extract.no_text` ("Scanned documents are not supported"), and a PNG or JPG ends `extract.unsupported_type`, although File upload already accepts PNG and JPG.

Optical character recognition (OCR) turns a page image into text. Doing it with a local engine, instead of a vision model, keeps the guarantees of ADR 0027: the model still receives text only, Verso's `not_in_document` check still compares against that text, the 30,000-character limit and the single chat-completions POST are unchanged, and nothing leaves the bank's network. Tesseract is the established open-source OCR engine (Apache-2.0), runs on CPU and needs no internet.

## Decision

### 1. Package

- **TesseractOCR 5.5.11** (NuGet, Apache-2.0, maintained by Kees van Spelde, based on Charles Weld's Tesseract wrapper; last updated 2026-12-20). Targets netstandard2.0 / 2.1. It bundles native **Tesseract 5.5.5** and **Leptonica 1.87.0** for win-x64 (and other platforms Verso doesn't use).
  - It depends on **Microsoft.Extensions.Logging.Abstractions ≥ 11.0.1**, **Microsoft.Extensions.ObjectPool ≥ 11.0.1** and **System.Reflection.Emit ≥ 4.7.0**. Verso pins the Microsoft.Extensions packages at **10.0.14**, so taking this package lifts those two to 11.x in the Worker. Mixing 10.x and 11.x Microsoft.Extensions packages must be checked when the package is added (see question 2 and implementation note 1).
  - Its native DLLs are built with Visual Studio 2026 and need the **Microsoft Visual C++ redistributable, x64, the Visual Studio 2026 build the package's page links (its minimum version isn't stated)** on every Worker server. This goes into the offline bundle and the runbook.
  - The optional add-ons are **not** used: TesseractOCR.CheckBoxes (AGPL-3.0) and the ImageMagick / Ghostscript PDF path (Ghostscript is AGPL). A test checks that neither package is referenced.
- Rejected: **Tesseract 5.2.0** (Charles Weld, Apache-2.0), last released 2022-11-30 and no longer updated, with an older native Tesseract. A native parser of untrusted images needs a maintained build.
- **Language data**: `traineddata` files from the official `tesseract-ocr/tessdata_best` repository (Apache-2.0, LSTM models). They are **not** taken from NuGet language packages. They come with the offline bundle, each pinned by SHA-256, into a folder the administrator names (`Ocr:TessdataPath`), together with `osd.traineddata` for page orientation (point 5). The languages are set per Worker (`Ocr:Languages`, such as `eng` or `eng+ell`; default `eng`), see question 3.

### 2. Where it lives

- New Worker-only project **`Verso.Ocr`** → `Verso.Rendering` + TesseractOCR. Its contract **`IOcrReader`** sits in `Verso.Rendering`, next to `IPdfTextReader`, and returns words with their boxes and confidence, never a `Tesseract` type.
- Only `Verso.Worker` references `Verso.Ocr`. The API never runs OCR. A purity test checks that `Verso.Rendering`, `Verso.Application` and `Verso.Api` don't reference TesseractOCR.
- CLAUDE.md is amended when this is built: stack (TesseractOCR, the VC++ runtime, tessdata), the architecture line (`Verso.Ocr` → Rendering + TesseractOCR, Worker only) and the AI paragraph (scans and images are read through OCR).

### 3. What is read

`AiExtractService.ReadText`, which both steps share:

- **PNG and JPG** (File upload, and Email inbox attachments of those types) are read through OCR as one page instead of `extract.unsupported_type`.
- **PDF**: each page **with** a text layer keeps its text as today (ADR 0067). Each page **without** text whose largest image covers at least half the page is read through OCR. That image is taken from the PDF with PdfPig, which is already approved: JPEG (`DCTDecode`) as stored; Flate, LZW and CCITT fax images through PdfPig's decoding and PNG conversion. A page whose image is **JBIG2** or JPEG 2000, or that PdfPig can't decode, is skipped with the issue `ocr_page_unsupported`. Verso doesn't draw pages to images (no Chromium, no Ghostscript), so vector-only pages without text are not read.
- Form fields (ADR 0066) still come first.
- At most **20 pages are read through OCR** per document (`Ocr:MaxPages`, at most the 50-page limit of ADR 0027). Further pages are left out and the step goes to `needs-review` (`truncated`), as for a document cut at 30,000 characters.
- Folder input, the SFTP / FTPS folder inputs and other steps are unchanged. OCR is used only by these two AI steps.

### 4. Turning words into text

Tesseract returns words with their boxes, baselines and font heights. They go through **the same layout writer as PDF words (`PdfLayoutText`, ADR 0067)**, so a scanned table lines up in columns and list fields work on scans as on digital PDFs. Each page's text is followed by a blank line, as today.

### 5. Image handling and limits

- **Before decoding**, Verso reads the image's width and height from its header. Images over **10,000 pixels on a side or 40 megapixels** are refused (`ocr_image_too_large`, a page issue; for a PNG or JPG upload the data's fault, see point 7). This guards against images built to exhaust memory.
- **Orientation**: Tesseract's orientation detection (`osd`) runs first. A page detected at 90°, 180° or 270° with confidence is turned before OCR. Otherwise it is read as it is.
- No other image cleanup (deskew, despeckle, contrast) beyond Tesseract's own binarisation in this version.
- **Time**: one deadline per document, `Ocr:TimeoutSeconds` (default **120**, at most 300), checked between pages. Tesseract's own per-page timeout is set to the time left. Together with the model call, the step stays inside the 5-minute run limit.
- **Load**: at most `Ocr:MaxConcurrent` documents at once per Worker (default **1**). One engine per language set is kept in a pool and reused, not shared between threads.

### 6. Confidence and review

The model never sees the paper, only what OCR read. A misread value (an `8` read as `B`) is copied by the model and **passes the `not_in_document` check**, because the check compares against the OCR text. So:

- A new step setting **`ocrReview`** ("When the document was scanned"): **`always`** (the default: any document with an OCR page leaves by `needs-review`, issue `ocr_used`, even when every value passes) or **`low-confidence`** (only when a page's mean confidence is below `Ocr:MinConfidence`, default **0.80**, issue `ocr_low_confidence`). Steps saved before keep their behaviour for digital documents. For a scan they get `always`.
- **Classify document**: an OCR page under `Ocr:MinConfidence` makes the step answer `unsure` without asking the model (`ocr_low_confidence`). Otherwise it classifies as today.
- Human review (ADR 0029) already shows the uploaded file or attachment, images included, next to the values, so the reviewer compares against the original.

### 7. Results, errors and retries

- The step result adds `ocr: { pages, skipped, meanConfidence, languages, durationMs }`: counts and numbers only, never text.
- `extract.no_text` now means no text layer, no filled-in form field **and** no text from OCR.
- New codes:
  - `ocr.not_configured`: the tessdata folder or a language is missing. The run is **Failed**, final, and the message tells the administrator which file is missing. The Worker also logs it at startup.
  - `ocr.timeout`: **Failed**, final. The same document takes the same work.
  - `ocr.failed`: an error reported by Tesseract or Leptonica. **Failed**, final.
  - For a PNG / JPG upload, an image too large or not decodable is the **data's fault**: port `failed`, Rejected `data.extract_invalid`, as `extract.unsupported_type` was.
- **A crash in native code** (an access violation in Leptonica on a malformed image) can't be caught in .NET and stops the Worker process. The Windows service restarts it, and the step found Running is tried again under the engine's usual three attempts, so the run ends Failed rather than looping. This is the main cost of running OCR in-process (question 4). Implementation must show this with a test that kills the step mid-run.

### 8. Privacy and audit

OCR text is document content, handled exactly like page text: never logged, stored, audited or put in events. `IOcrReader` results print counts only in `ToString`. The publish audit of `aiExtractions` / `aiClassifications` adds `ocrReview`. The step's configuration is the only thing audited.

### 9. Designer and docs

- Extract fields gets the `ocrReview` dropdown, and its `source` help text drops "not scanned". Classify document's help text changes.
- `docs/setup.md` and `docs/runbook.md` get: the VC++ runtime, the tessdata folder and its SHA-256 list, `Ocr:*` settings, and how to add a language.
- No endpoint, migration or OpenAPI change.

### 10. Tests

All tests use synthetic documents only:

- PNG / JPG pages of synthetic invoices, rendered once by the test tooling from Verso's own templates and committed under `tests/fixtures/ocr`.
- Scanned-style PDFs that wrap those images (PDFsharp in tests), including a rotated page, a CCITT fax page if one can be produced, a JBIG2 page (skipped) and a mixed PDF (text page + scanned page).
- Unit tests for the size guard, the page selection, `ocrReview`, low confidence and the codes. A real-Tesseract test with `eng` from `tessdata_best`, which `tools/ci.ps1` fetches by pinned SHA-256.
- No real customer scan is used.

## Consequences

- Scanned PDFs and photos can be read by Extract fields and Classify document, offline, without sending images to a model.
- **Accuracy depends on the scan.** 300 DPI black-and-white office scans read well. Phone photos, low resolution, stamps over text, handwriting and coloured backgrounds read poorly. **Handwriting is not supported.** The default `ocrReview: always` keeps a person between the scan and the data.
- **Native code parses untrusted files** inside the Worker. Mitigations: a maintained build, the size guard before decoding, the Worker's least-privilege service identity and the attempt limit. The remaining risk is a Worker restart caused by a hostile image.
- **CPU cost**: with `tessdata_best`, a page takes roughly one to several seconds on a server core. 20 pages plus the model call can approach the run limit on a busy or small server.
- **New runtime prerequisites** on Worker servers: the VC++ redistributable and the tessdata folder. A missing one makes scanned documents fail `ocr.not_configured`. Digital documents are unaffected.
- **Not built**: drawing vector-only pages, JBIG2 and JPEG 2000 images, TIFF uploads, image cleanup, handwriting, OCR for any other step, a vision model.

## Open questions for the owner

1. **Approve TesseractOCR 5.5.11** (Apache-2.0) for the Worker, with Tesseract 5.5.5 / Leptonica 1.87.0 native code, the VC++ redistributable on Worker servers, and the `tessdata_best` data files (Apache-2.0)?
2. **Approve its dependencies**: Microsoft.Extensions.Logging.Abstractions and Microsoft.Extensions.ObjectPool **11.0.1** (Verso is on 10.0.14), and System.Reflection.Emit 4.7.0. *Proposed: yes, if the full CI passes with them. If not, stop and report before pinning anything else.*
3. **Languages**: which languages do the bank's documents use? *Proposed: `eng` by default, plus `ell` (Greek) or others the bank names, set per Worker. No per-step setting in this version.* And `tessdata_best` (more accurate, slower) or `tessdata_fast`? *Proposed: best.*
4. **In-process or a helper process?** *Proposed: in-process for this version*: it is simpler, there is no third process, and the attempt limit bounds a crash. A helper process (the Worker starts a small OCR program per document) would keep a Leptonica crash away from the Worker, but it adds a process, its installation and its own failure modes.
5. **`ocrReview` default `always`?** *Proposed: yes*, because the grounding check can't catch an OCR misread.
6. **TIFF uploads** (multi-page TIFF is what many scanners save): add the type to File upload and email attachments in the same change, or later? *Proposed: later, its own small addendum.*

## Unverified

Nothing is verified yet: not the package with .NET 10 and the 11.x Microsoft.Extensions packages, not the VC++ runtime on the bank's Windows Server build, not CCITT decoding by PdfPig 0.1.16, not the speed figures, and not accuracy on real bank scans. The package facts above (version, licence, bundled native versions, dependencies, VC++ requirement) come from the NuGet and GitHub pages read on 2026-12-24 and must be checked again when the package is added.

## Implementation notes (2026-12-24)

The open questions were decided with the proposed defaults: TesseractOCR 5.5.11 and its dependencies approved, `eng` by default with `ell` available (`tessdata_best`), in-process, `ocrReview` default `always`, TIFF later. Differences from the text above, and details it left open:

1. **Dependencies.** The package also brings **Microsoft.Extensions.DependencyInjection.Abstractions 11.0.1** (not listed on its NuGet page). The Worker thus runs three Microsoft.Extensions packages at 11.0.1 (Logging.Abstractions, DependencyInjection.Abstractions, ObjectPool) with the rest at 10.0.14. Checked by a full build, the test suites, and a start of the Worker in Development (DI validated on build) against a database that doesn't exist. The API doesn't reference the package (`TheApi_DoesNotReference_OrResolve_Ocr`), so it stays on 10.0.14 throughout.
2. **Orientation.** `osd.traineddata` from `tessdata_best` only works with Tesseract's **legacy** engine, so each slot has two engines: recognition (LSTM, the configured languages) and orientation (legacy, `osd`). When orientation detection reports a turn, the page is read both as it is and turned upright, and the reading with the higher mean confidence is kept (detection is unreliable on sparse pages). The cost is a second recognition, only for pages detected as turned.
3. **Time limit.** Tesseract can't be stopped in the middle of a page through this package. The document deadline is checked **between pages** only, so one slow page can run past it.
4. **`MaxConcurrent` counts pages**, not documents: each page takes one slot (one pair of engines).
5. **Pages beyond `MaxPages`** add the issue `ocr_pages_left_out` (with the count) rather than `truncated`, which keeps its meaning of "cut at 30,000 characters". `ocr.timeout` and `ocr.failed` are **final**, as proposed. A page that is a picture OCR can't read is skipped with `ocr_page_unsupported` / `ocr_image_too_large`, as proposed. An unreadable PNG / JPG upload is `extract.image_unreadable` / `extract.image_too_large` (port `failed`).
6. **Layout writer moved.** `PdfLayoutText`'s algorithm became `Verso.Rendering.LayoutText`, working on neutral `LayoutWord`s (y grows downwards). The PDF reader adapts PdfPig words to it, and OCR words go through it unchanged. The ADR 0067 tests still pass.
7. **Contracts.** `IPdfTextReader` gained an overload `Read(pdf, maxPages, maxImagePages)` (a default interface method, so other readers are unaffected). It returns `PageTexts`, `ImagePages` and `ImagePagesLeftOut`. Without OCR the Worker asks for no pictures, so digital documents read exactly as before. `IAiExtract.ReadText` became `ReadTextAsync`. `DocumentText.Ocr` carries the counts.
8. **Language data install.** `tools/ocr/install-tessdata.ps1` downloads from `tessdata_best` at commit `e12c65a915945e4c28e237a9b52bc4a8f39a0cec`, or copies from an offline bundle (`-Source`). It checks each file against a pinned SHA-256 (`eng`, `ell`, `osd`) and refuses unpinned languages. `tools/ci.ps1` runs it first. `tools/ocr/tessdata/` is git-ignored. Development points `Ocr:TessdataPath` at it (a relative path is resolved under the Worker's content root).
9. **Run page.** Extract fields and Classify document results show "Scanned document: N pages read through OCR, confidence X%" (plus the lowest page, skipped pages and pages left out). Nothing is shown for a digital document.
10. **Tests.** Unit tests run the real engine on synthetic pictures (`tests/fixtures/ocr`: upright PNG, a quarter-turned PNG, JPEG) and on hand-built PDFs (JPEG, Flate, JBIG2 and oversized pictures, a small picture, a text page). They cover image headers, layout, review issues and the package guard. API tests use a fake reader for the service (page order, skipped pages, low confidence, set-up failures, deadline, images) and the engine (review by default, review only when unsure, `ocr.not_configured` fails without a model call, Classify `unsure` without a model call), plus the Worker wiring and the API purity check. A crash in native code (ADR §7) is shown by a test that stops the Worker while the document is read and leaves the step Running, as a killed process does: the next Worker reads it again (attempt 2), and after three interruptions the run ends Failed `step.attempts_exhausted` without reading or asking the model again. A package guard checks that only `Verso.Ocr` references TesseractOCR and that no Ghostscript, ImageMagick, PDFium or SkiaSharp package is referenced anywhere.
11. **Human review shows a scanned image as a picture.** The review dialog showed the run's document in a frame, where a browser shows a picture at its full size, so a large scan didn't fit. A PNG or JPG is now shown as a picture scaled to fit; PDFs and text stay in the frame. The document endpoint is unchanged.
12. **Classify document has no `ocrReview`.** Classify always answers `unsure` without the model on a low-confidence scan (§6), so the `aiClassifications` publish audit adds nothing. Only `aiExtractions` adds `ocrReview`.
13. **Not verified:** CCITT fax pictures (none could be produced for the tests), PDFs from real scanners, speed on a server, and accuracy on real bank documents.

## Addendum 1 (2026-12-24): TIFF uploads

Requested by the product owner the same day ("add TIFF uploads for OCR"), which question 6 had left for later. Many scanners and fax gateways save a multi-page TIFF.

**Decision**

- **New upload type `TIFF`** for File upload (ADR 0023) and, through the same rules, Email inbox attachments (ADR 0024): file name `.tif` or `.tiff` (stored as `.tif`, content type `image/tiff`), leading bytes `II*\0` or `MM\0*`. BigTIFF (`II+\0`) is refused (`upload.content_mismatch`). The upload dialog lists it as TIFF and its file picker takes both endings.
- **Read through OCR page by page** by Extract fields and Classify document. Before decoding, Verso reads every page's width and height from the TIFF's page directories (`ImageHeader.TiffPages`: classic TIFF, either byte order, at most 1,000 pages counted, a directory outside the file or seen twice ends the list). Each page is then decoded alone by the Leptonica already bundled with TesseractOCR (`Image.LoadTiffFromMemory`, with libtiff inside). **No new package.**
- Same limits as scanned PDF pages: at most `Ocr:MaxPages` pages (the rest add `ocr_pages_left_out`), one deadline per document checked between pages, each page within 10,000 pixels a side and 40 MP. A page too large or that can't be decoded is skipped (`ocr_image_too_large` / `ocr_page_unsupported`). When **no** page could be read, the file is the data's fault, as for a PNG or JPG: `extract.image_too_large` or `extract.image_unreadable` (port `failed`). `ocrReview`, low confidence, the `ocr` result and the run page note work exactly as for other scans.
- **Human review**: browsers can't show TIFF, so the review dialog offers the scan as a download ("Download the scan") instead of showing it. The document endpoint is unchanged apart from listing `image/tiff` among its content types (the OpenAPI snapshot doesn't record these, so it is unchanged).
- Folder input, the SFTP / FTPS inputs and every other step are unchanged.

**Verified**: a CCITT Group 4 (fax-style) single-page TIFF and a two-page LZW TIFF, made from the synthetic invoice with Windows' GDI+ encoder (`tests/fixtures/ocr`), are read by the real engine (G4 at 0.95 mean confidence). **Not verified**: JPEG-, Deflate- or PackBits-compressed TIFFs (GDI+ can't write them), TIFFs from real scanners or fax servers, and pages with thumbnails or sub-images (each top-level directory counts as a page, as Leptonica counts them).
