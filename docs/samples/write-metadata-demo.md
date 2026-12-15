# Sample: Write metadata file demo

An invoice is submitted as JSON, Verso makes a PDF, writes an **XML control file** next to it and archives the PDF. It shows the **Write metadata file** step ([ADR 0046](../adr/0046-write-metadata-file.md)) working end to end, to a **local folder**. Synthetic data only (`tests/fixtures/invoice`).

## What it builds

- A template `DEMO-META-<time>`, published, from `tests/fixtures/invoice/layout.json`.
- A workflow `write-metadata-demo-<time>`, published: **API submission** → **Generate PDF** (`{{invoice.number}}.pdf`) → **Write metadata file** (local location `demo-metadata`, file `{{invoice.number}}.xml`, overwrite) → **Archive**.
- The step's XML template (every `{{ }}` piece is filled from the run data and XML-encoded; `verso.*` values are filled in by Verso):

  ```xml
  <?xml version="1.0" encoding="UTF-8"?>
  <document>
    <id>{{invoice.number}}</id>
    <type>INVOICE</type>
    <issued>{{invoice.date}}</issued>
    <due>{{invoice.dueDate}}</due>
    <customer vat="{{customer.vatNumber}}">{{customer.name}}</customer>
    <amount currency="{{invoice.currency}}">{{totals.gross}}</amount>
    <file name="{{verso.document.fileName}}" bytes="{{verso.document.sizeBytes}}" sha256="{{verso.document.sha256}}"/>
    <source workflow="{{verso.workflow}}" run="{{verso.executionId}}" at="{{verso.startedAt}}"/>
  </document>
  ```

## Run it

The Worker must know the location. Add this to `src/Verso.Worker/appsettings.Development.json` (the script prints the exact JSON for the folder it uses) and **restart the Worker**:

```json
"FileOutput": { "Locations": { "demo-metadata": { "Name": "Demo metadata folder", "Path": "C:\\Users\\<you>\\AppData\\Local\\Temp\\verso-metadata-demo" } } }
```

With the API and the Worker running (Development sign-in, Chromium installed, see docs/setup.md):

```powershell
powershell -ExecutionPolicy Bypass -File tools/samples/load-write-metadata-demo.ps1
```

Expected: `Status: Succeeded`, four steps `Succeeded`, and the XML printed at the end, for the sample invoice `INV-2026-003901.xml` with `<id>INV-2026-003901</id>`, `<customer vat="CY99887766K">Kestrel Logistics Ltd</customer>` and `<amount currency="EUR">5516.69</amount>`. The step's result in **Executions** shows the folder, file name, size and SHA-256, never the XML. Without the Worker setting the run **fails** with `file.location_unknown` (nothing is written); an unwritable folder fails with `file.permission_denied`.

Options: `-Location` and `-Folder` choose another key and folder (the script creates the folder; Verso never does); `-NoSubmit` only publishes; `-ApiUrl` points at another API. Each run creates a new template and workflow with a time suffix; deactivate the workflow from the workflow list if it is in the way. Running it again overwrites the same XML file (the step says `overwrite`); with the default `fail` the second run would be **Rejected** (`file.exists`).

## To an SFTP server instead

In the designer, set the step's **Write to** to *SFTP server*, pick an SFTP connection that has **Allow workflows to upload** on, and type the remote folder (it must exist). Nothing else changes.
