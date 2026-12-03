<#
.SYNOPSIS
  Demo for the Classify document step (ADR 0028) with a local model (Ollama) on a developer machine. Checks Ollama and the model, writes synthetic documents
  (tests/fixtures/classify-document), and publishes
    File upload -> Classify document --invoice---> Extract fields -> If / else
                                     --statement-> If / else (ends the run)
                                     --other-----> (the run ends there)
                                     --unsure----> Approval -> approved -> If / else
                                     --failed----> (the run ends Rejected)
  into a running Verso API. With -Upload it also uploads one document and shows where it was sorted.

  The Worker must run in Development with AiExtract:DevModelUrl = http://localhost:11434/v1 (ADR 0027 addendum 1), as for the Extract fields demo.

.PARAMETER ApiUrl     Base URL of the API (Development sign-in only: uses the synthetic user dev.admin).
.PARAMETER OllamaUrl  Ollama's address; default http://localhost:11434.
.PARAMETER Model      The Ollama model; default qwen2.5:1.5b ("ollama pull qwen2.5:1.5b" first).
.PARAMETER Upload     After publishing, upload one document and wait for its run: invoice, statement or letter (a document that is neither). Empty: only publish.
.PARAMETER WaitSeconds How long to wait for the uploaded file's run; default 240.
#>
[CmdletBinding()]
param(
    [string] $ApiUrl = 'http://localhost:5122',
    [string] $OllamaUrl = 'http://localhost:11434',
    [string] $Model = 'qwen2.5:1.5b',
    [ValidateSet('', 'invoice', 'statement', 'letter')] [string] $Upload = '',
    [int] $WaitSeconds = 240
)

$ErrorActionPreference = 'Stop'
$fixtures = Join-Path $PSScriptRoot '..\..\tests\fixtures\classify-document'
New-Item -ItemType Directory -Force $fixtures | Out-Null
$fixtures = (Resolve-Path $fixtures).Path

function Invoke-Verso([string] $Method, [string] $Path, $Body = $null, [string] $IfMatch = $null) {
    $headers = @{ Authorization = 'Bearer dev:dev.admin' }
    if ($IfMatch) { $headers['If-Match'] = $IfMatch }
    $request = @{ Method = $Method; Uri = "$ApiUrl$Path"; Headers = $headers; ContentType = 'application/json'; UseBasicParsing = $true }
    if ($null -ne $Body) { $request.Body = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 50 -Compress)) }
    try { $response = Invoke-WebRequest @request }
    catch {
        $detail = if ($_.Exception.Response) { (New-Object IO.StreamReader $_.Exception.Response.GetResponseStream()).ReadToEnd() } else { $_.Exception.Message }
        throw "$Method $Path failed: $detail"
    }
    $script:etag = [string]($response.Headers['ETag'] | Select-Object -First 1)
    if ($response.Content) { return ($response.Content | ConvertFrom-Json) }
}

# A minimal, valid PDF: one page, one Helvetica text line per entry.
function New-SimplePdf([string] $Path, [string[]] $Lines) {
    $ops = New-Object Text.StringBuilder
    [void]$ops.Append("BT /F1 11 Tf 14 TL 60 780 Td ")
    foreach ($line in $Lines) { [void]$ops.Append("($($line.Replace('\', '\\').Replace('(', '\(').Replace(')', '\)'))) Tj T* ") }
    [void]$ops.Append('ET')
    $content = $ops.ToString()
    $objects = @(
        '<< /Type /Catalog /Pages 2 0 R >>',
        '<< /Type /Pages /Kids [4 0 R] /Count 1 >>',
        '<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>',
        '<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 3 0 R >> >> /Contents 5 0 R >>',
        "<< /Length $($content.Length) >>`nstream`n$content`nendstream"
    )
    $pdf = New-Object Text.StringBuilder
    [void]$pdf.Append("%PDF-1.4`n")
    $offsets = @()
    for ($i = 0; $i -lt $objects.Count; $i++) {
        $offsets += [Text.Encoding]::ASCII.GetByteCount($pdf.ToString())
        [void]$pdf.Append("$($i + 1) 0 obj`n$($objects[$i])`nendobj`n")
    }
    $xref = [Text.Encoding]::ASCII.GetByteCount($pdf.ToString())
    [void]$pdf.Append("xref`n0 $($objects.Count + 1)`n0000000000 65535 f `n")
    foreach ($o in $offsets) { [void]$pdf.Append(('{0:D10} 00000 n ' -f $o) + "`n") }
    [void]$pdf.Append("trailer`n<< /Size $($objects.Count + 1) /Root 1 0 R >>`nstartxref`n$xref`n%%EOF`n")
    [IO.File]::WriteAllBytes($Path, [Text.Encoding]::ASCII.GetBytes($pdf.ToString()))
}

# 1. Ollama: running, the model pulled, and loaded.
try { $tags = Invoke-RestMethod -Uri "$OllamaUrl/api/tags" -TimeoutSec 5 }
catch { throw "Ollama does not answer at $OllamaUrl. Install it (https://ollama.com/download), start it, and run: ollama pull $Model" }
if (-not (@($tags.models | ForEach-Object { $_.name }) | Where-Object { $_ -eq $Model -or $_ -eq "${Model}:latest" })) { throw "Ollama does not have the model '$Model'. Run: ollama pull $Model" }
Write-Host "Warming up $Model in Ollama..."
$null = Invoke-RestMethod -Method Post -Uri "$OllamaUrl/api/generate" -ContentType 'application/json' -TimeoutSec 300 `
    -Body (@{ model = $Model; prompt = 'Reply with OK.'; stream = $false; keep_alive = '30m' } | ConvertTo-Json)

# 2. Synthetic documents (invented companies, people and amounts; never real documents).
New-SimplePdf (Join-Path $fixtures 'invoice.pdf') @('Synthetic Supplier Ltd', '1 Example Street, 0000 Nowhere', '', 'INVOICE',
    'Invoice number: INV-2026-0042', 'Invoice date: 2026-11-30', 'Customer: Kestrel Logistics Ltd', '',
    'Consulting, November 2026        1,000.00', 'VAT 25%                             250.00', 'Total due (EUR)                 1,250.00', 'Please pay within 30 days.')
New-SimplePdf (Join-Path $fixtures 'statement.pdf') @('Example Bank plc', '', 'ACCOUNT STATEMENT', 'Account holder: Kestrel Logistics Ltd',
    'Account: CY00 0000 0000 0000 0000 0000 0000', 'Period: 1 November 2026 - 30 November 2026', '',
    'Opening balance                 10,000.00', '03 Nov  Card payment             -120.40', '15 Nov  Incoming transfer       2,500.00',
    '28 Nov  Standing order           -800.00', 'Closing balance                 11,579.60')
New-SimplePdf (Join-Path $fixtures 'letter.pdf') @('Kestrel Logistics Ltd', '', 'Dear team,', '',
    'Thank you for the pleasant meeting last week.', 'We look forward to working together next year.', '', 'Kind regards,', 'A. Synthetic')
Write-Host "Synthetic documents written to $fixtures (invoice.pdf, statement.pdf, letter.pdf)."

# 3. The workflow.
$suffix = Get-Date -Format 'MMddHHmmss'
$key = "classify-document-demo-$suffix"
$end = { param($id, $title, $x, $y, $field) @{ id = $id; type = 'if-else'; title = $title; position = @{ x = $x; y = $y }
    config = @{ conditions = @(@{ join = 'and'; field = $field; op = 'is-not-empty'; compare = 'value'; value = '' }); yesLabel = 'Done'; noLabel = 'Empty' } } }
$definition = @{
    nodes = @(
        @{ id = 'trigger'; type = 'file-upload'; title = 'Upload a document'; position = @{ x = 0; y = 160 }; config = @{ accept = 'PDF, TXT'; maxSize = '1mb'; who = 'staff' } },
        @{ id = 'classify'; type = 'ai-classify'; title = 'What kind of document?'; position = @{ x = 280; y = 160 }
           config = @{
               connection = 'local-model'  # not used while the Worker's AiExtract:DevModelUrl is set (Development)
               model = $Model; source = 'upload'; attachment = 1; resultName = 'classification'; timeoutSeconds = 120
               categories = "invoice: a supplier invoice asking for payment, with an invoice number and a total due`nstatement: a bank account statement listing transactions and balances`nother: anything else, such as a letter"
           } },
        @{ id = 'extract'; type = 'ai-extract'; title = 'Read the invoice'; position = @{ x = 580; y = 0 }
           config = @{ connection = 'local-model'; model = $Model; source = 'upload'; attachment = 1; resultName = 'extracted'; timeoutSeconds = 120
                       fields = "invoiceNumber: text required`ninvoiceDate: date required`ntotal: number required" } },
        (& $end 'invoice-done' 'Invoice read' 880 0 'extracted.invoiceNumber'),
        (& $end 'statement-done' 'Statement filed' 580 160 'classification.category'),
        @{ id = 'review'; type = 'approval'; title = 'Sort it by hand'; position = @{ x = 580; y = 320 }; config = @{ approver = 'operator'; escalateAfter = '24h' } },
        (& $end 'reviewed' 'Sorted by a person' 880 320 'classification.category')
    )
    edges = @(
        @{ id = 'e1'; source = 'trigger'; sourcePort = 'out'; target = 'classify'; targetPort = 'in' },
        @{ id = 'e2'; source = 'classify'; sourcePort = 'invoice'; target = 'extract'; targetPort = 'in' },
        @{ id = 'e3'; source = 'extract'; sourcePort = 'extracted'; target = 'invoice-done'; targetPort = 'in' },
        @{ id = 'e4'; source = 'classify'; sourcePort = 'statement'; target = 'statement-done'; targetPort = 'in' },
        @{ id = 'e5'; source = 'classify'; sourcePort = 'unsure'; target = 'review'; targetPort = 'in' },
        @{ id = 'e6'; source = 'review'; sourcePort = 'approved'; target = 'reviewed'; targetPort = 'in' }
    )
}
$workflow = Invoke-Verso Post '/api/v1/workflows' @{ key = $key; name = "Classify document demo ($suffix)"; description = 'Sample: a local model sorts an uploaded document; invoices are then read by Extract fields' }
$null = Invoke-Verso Get "/api/v1/workflows/$($workflow.id)/draft"
$null = Invoke-Verso Put "/api/v1/workflows/$($workflow.id)/draft" @{ definition = $definition } $script:etag
$published = Invoke-Verso Post "/api/v1/workflows/$($workflow.id)/draft/publish" $null $script:etag
Write-Host "Published workflow '$key' (version $($published.versionNumber))."

if (-not $Upload) {
    Write-Host "Next: in Verso open Workflows, choose 'Upload file...' on 'Classify document demo ($suffix)' and upload a file from $fixtures, or run again with -Upload invoice | statement | letter."
    return
}

# 4. Upload one document and follow its run.
$file = Join-Path $fixtures "$Upload.pdf"
$raw = & curl.exe -s -S -X POST "$ApiUrl/api/v1/workflows/$key/uploads" -H 'Authorization: Bearer dev:dev.admin' -F "file=@$file;type=application/pdf"
if ($LASTEXITCODE -ne 0) { throw "Upload failed: $raw" }
$answer = $raw | ConvertFrom-Json
$executionId = if ($answer.executionId) { $answer.executionId } elseif ($answer.execution.executionId) { $answer.execution.executionId } else { throw "Unexpected upload answer: $raw" }
Write-Host "Uploaded $(Split-Path $file -Leaf); run $executionId. Waiting for it (up to $WaitSeconds s)..."
$deadline = (Get-Date).AddSeconds($WaitSeconds)
do { Start-Sleep -Seconds 3; $run = Invoke-Verso Get "/api/v1/executions/$executionId" } while ($run.status -in @('Queued', 'Running') -and (Get-Date) -lt $deadline)

Write-Host ''
Write-Host "Run status: $($run.status)$(if ($run.failureCode) { " ($($run.failureCode))" })"
$classify = $run.steps | Where-Object { $_.nodeId -eq 'classify' } | Select-Object -First 1
if ($classify) { Write-Host "Sorted as: $($classify.outputPort)$(if ($classify.error) { " - $($classify.error)" })" }
$extract = $run.steps | Where-Object { $_.nodeId -eq 'extract' } | Select-Object -First 1
if ($extract -and $extract.result.fields) {
    Write-Host 'Invoice values Verso kept:'
    $extract.result.fields.PSObject.Properties | ForEach-Object { Write-Host ("  {0,-14} {1}" -f $_.Name, $(if ($null -eq $_.Value) { '(not found)' } else { $_.Value })) }
}
Write-Host "Open the run in Verso: Jobs -> $executionId"
