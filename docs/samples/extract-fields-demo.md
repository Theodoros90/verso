# Sample: read an invoice's number, date and total from an uploaded PDF (Extract fields step)

A supplier invoice arrives as a PDF. An operator uploads it from the workflow list; a model on the bank's own model server reads the invoice number, date and total; Verso checks the values; anything doubtful waits for a person. Synthetic data only: make the PDF yourself (the text below printed to PDF from any editor), never use a real invoice. This sample is a recipe to build in the designer; there is no loader script. Uses the Extract fields step ([ADR 0027](../adr/0027-extract-fields-step.md)), the File upload step ([ADR 0023](../adr/0023-file-upload-step.md)), an API connection ([ADR 0017](../adr/0017-api-connections.md)) and an Approval step ([ADR 0002](../adr/0002-approval-step.md)).

## Quick start on a developer machine (Ollama, about 10 minutes)

1. Install Ollama from https://ollama.com/download (Windows installer; it starts a local server on `http://localhost:11434`, no internet needed after the model download).
2. Pull a small instruct model once: `ollama pull qwen2.5:1.5b` (about 1 GB; it loads in about 1.5 GB of free memory). `qwen2.5:3b` or `qwen2.5:7b` read better but need about 2.5 / 5 GB free; pass `-Model qwen2.5:3b` to the script. If `ollama pull` keeps timing out, the network may be failing on IPv6: download over IPv4 instead (any machine with `curl -4` and the registry at `https://registry.ollama.ai`).
3. Run the Worker in Development: `src/Verso.Worker/appsettings.Development.json` already sets `AiExtract:DevModelUrl` to `http://localhost:11434/v1` ([ADR 0027 addendum 1](../adr/0027-extract-fields-step.md)), so the step talks to Ollama directly; no API connection is needed. The Worker logs a warning saying so when it starts. Restart it after changing the setting.
4. With the API and Worker running: `powershell -ExecutionPolicy Bypass -File tools/samples/load-extract-fields-demo.ps1 -Upload clean`
   - it checks Ollama and the model and warms the model up,
   - writes three synthetic invoices to `tests/fixtures/extract-fields` (`invoice-clean.pdf`, `invoice-review.pdf` without a total, `invoice-scan.pdf` without text),
   - publishes the workflow `Upload an invoice → Extract invoice fields → Large invoice?` (Needs review → an Approval),
   - uploads the chosen invoice and prints what the step kept.
5. Try `-Upload review` (the run waits for an Approval; approve it under Jobs) and `-Upload scan` (Failed, Rejected `data.extract_invalid`). Without `-Upload` it only publishes; then upload from the workflow list (**Upload file…**).

The rest of this page is the setup for a shared, non-development environment.

## The model server (once, on a non-production machine)

Any OpenAI-compatible server works if it supports `response_format` with a JSON schema: vLLM, llama.cpp's `llama-server`, or Ollama. It must:

- run on **another host** than the Worker (the Worker never connects to loopback addresses),
- answer over **https** with a certificate the Worker's machine trusts (put a reverse proxy with the bank's internal certificate in front of it if the server itself speaks plain http),
- have an instruction model loaded, for example a 7B to 14B instruct model. Copy the model files in offline; the server needs no internet.

Check it from the Worker's machine: `GET https://<host>/v1/models` should list the model.

## The connection (once, by an administrator)

1. Configuration (the gear), Connections, **New connection**, authentication **HTTP API**.
2. Base address `https://<host>/v1`, authentication **None** (or **Bearer** if the server wants a key), test path `/models`.
3. Press **Test connection** (the Worker must be running).
4. In production set `ApiConnections:AllowedHosts` in the Worker's configuration to include the model server's host ([setup.md, section 9](../setup.md)).

## The document (synthetic)

```
Synthetic Supplier Ltd
1 Example Street, 0000 Nowhere

INVOICE
Invoice number: INV-2026-0042
Invoice date: 2026-11-30
Customer: Kestrel Logistics Ltd

Description                     Amount
Consulting, November 2026      1,000.00
VAT 25%                          250.00
Total due (EUR)                1,250.00
```

## The workflow

```
File upload ─ Extract fields ── extracted ──────────────────── If / else (total > 0) ─ …
                             ├─ needs-review ─ Approval ─ approved ─┘
                             └─ failed ─ (the run ends Rejected: no text, scan, wrong type)
```

| Step | Setting | Value |
|---|---|---|
| File upload | Accepted file types | `PDF` |
| Extract fields | Model server | the connection above |
| | Model | the model name the server lists, such as `qwen2.5:7b-instruct` |
| | Document | The uploaded file |
| | Fields | `invoiceNumber: text required`<br>`invoiceDate: date required`<br>`total: number required` |
| | Result name | `extracted` |
| Approval | Approver | Operator |

Publish, then on the workflow list choose **Upload file…** on the card and upload the PDF.

## What happens

1. The Worker reads the PDF's text, and, for a fillable PDF, the values typed into its form fields, which go first as `name: value` lines (ADR 0066). No OCR: a scanned PDF without filled-in form fields fails with "no text to read".
2. It sends the text and the three field names to the model, once, and asks for exactly those fields as JSON.
3. Verso checks the answer: `INV-2026-0042` must appear in the text (it does), `2026-11-30` must be a date, `1250` a number. All pass, so the run leaves by **Extracted** and the data now holds:

```json
{ "extracted": { "invoiceNumber": "INV-2026-0042", "invoiceDate": "2026-11-30", "total": 1250 } }
```

4. If the model had written `INV-2026-0024`, or left the total empty, the run would leave by **Needs review**: the Approval waits, and the run page shows the values Verso kept and why the others were refused. Approve, and the run continues with exactly those values (the model is not asked again).

Later steps use `{{extracted.invoiceNumber}}`, `{{extracted.total}}` and so on, like any other data.

## Try the checks

- Change the PDF's invoice number line to `Invoice no. INV-2026-0042` and run again: still extracted (the value is the same).
- Ask for `vatNumber: text required` too: the invoice has none, so the run goes to review with "'vatNumber' is required but was not found".
- Upload a scanned image saved as PDF: the step leaves by **Failed** (`extract.no_text`).
