<#
.SYNOPSIS
  Demo for the Extract fields step (ADR 0027) with a local model (Ollama) on a developer machine. Checks that Ollama runs and has the model, warms the model
  up, writes three synthetic invoices (tests/fixtures/extract-fields), and publishes the workflow
    File upload -> Extract fields -> extracted -> If / else (total > 1000)
                                  -> needs-review -> Approval -> approved -> If / else
                                  -> failed (the run ends Rejected)
  into a running Verso API. With -Upload it also uploads one of the invoices and shows what the step extracted. See docs/samples/extract-fields-demo.md.

  The Worker must run in Development with AiExtract:DevModelUrl = http://localhost:11434/v1 (src/Verso.Worker/appsettings.Development.json; ADR 0027
  addendum 1): the step then sends its request to Ollama on this machine instead of an API connection.

.PARAMETER ApiUrl     Base URL of the API (Development sign-in only: uses the synthetic user dev.admin).
.PARAMETER OllamaUrl  Ollama's address; default http://localhost:11434.
.PARAMETER Model      The Ollama model; default qwen2.5:1.5b (about 1 GB, loads in ~1.5 GB of free memory; run "ollama pull qwen2.5:1.5b" first). qwen2.5:3b or 7b read better but need 2.5 / 5 GB of free memory.
.PARAMETER Upload     After publishing, upload one invoice and wait for its run: clean (everything found), review (no total: goes to the Approval) or scan
                      (a PDF without text: the step leaves by Failed). Empty: only publish; upload from the workflow list (Upload file... on the card).
.PARAMETER WaitSeconds How long to wait for the uploaded file's run; default 180 (a CPU model can take a minute).
#>
[CmdletBinding()]
param(
    [string] $ApiUrl = 'http://localhost:5122',
    [string] $OllamaUrl = 'http://localhost:11434',
    [string] $Model = 'qwen2.5:1.5b',
    [ValidateSet('', 'clean', 'review', 'scan')] [string] $Upload = '',
    [int] $WaitSeconds = 180
)

$ErrorActionPreference = 'Stop'
$fixtures = Join-Path $PSScriptRoot '..\..\tests\fixtures\extract-fields'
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

# A minimal, valid PDF: one page, one Helvetica text line per entry (an empty list gives a page without text, like a scan).
function New-SimplePdf([string] $Path, [string[]] $Lines) {
    $ops = New-Object Text.StringBuilder
    if ($Lines.Count -gt 0) {
        [void]$ops.Append("BT /F1 11 Tf 14 TL 60 780 Td ")
        foreach ($line in $Lines) {
            $escaped = $line.Replace('\', '\\').Replace('(', '\(').Replace(')', '\)')
            [void]$ops.Append("($escaped) Tj T* ")
        }
        [void]$ops.Append('ET')
    }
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

# 1. Ollama: running, the model pulled, and loaded (the first load can take longer than a step's time limit).
try { $tags = Invoke-RestMethod -Uri "$OllamaUrl/api/tags" -TimeoutSec 5 }
catch { throw "Ollama does not answer at $OllamaUrl. Install it (https://ollama.com/download), start it, and run: ollama pull $Model" }
$names = @($tags.models | ForEach-Object { $_.name })
if (-not ($names | Where-Object { $_ -eq $Model -or $_ -eq "${Model}:latest" })) {
    throw "Ollama does not have the model '$Model'. Run: ollama pull $Model   (models present: $($names -join ', '))"
}
Write-Host "Warming up $Model in Ollama (the first load can take a minute)..."
$null = Invoke-RestMethod -Method Post -Uri "$OllamaUrl/api/generate" -ContentType 'application/json' -TimeoutSec 300 `
    -Body (@{ model = $Model; prompt = 'Reply with OK.'; stream = $false; keep_alive = '30m' } | ConvertTo-Json)
Write-Host "Ollama is ready with $Model."

# 2. Synthetic invoices (invented supplier, customer and amounts; never real documents).
$header = @('Synthetic Supplier Ltd', '1 Example Street, 0000 Nowhere', '', 'INVOICE')
New-SimplePdf (Join-Path $fixtures 'invoice-clean.pdf') ($header + @(
    'Invoice number: INV-2026-0042', 'Invoice date: 2026-11-30', 'Customer: Kestrel Logistics Ltd', '',
    'Consulting, November 2026        1,000.00', 'VAT 25%                             250.00', 'Total due (EUR)                 1,250.00'))
New-SimplePdf (Join-Path $fixtures 'invoice-review.pdf') ($header + @(
    'Invoice number: INV-2026-0043', 'Invoice date: 2026-11-30', 'Customer: Kestrel Logistics Ltd', '',
    'Consulting, November 2026', 'Amount: see the attached statement'))
New-SimplePdf (Join-Path $fixtures 'invoice-scan.pdf') @()
Write-Host "Synthetic invoices written to $fixtures (invoice-clean.pdf, invoice-review.pdf, invoice-scan.pdf)."

# 3. The workflow.
$suffix = Get-Date -Format 'MMddHHmmss'
$key = "extract-fields-demo-$suffix"
$definition = @{
    nodes = @(
        @{ id = 'trigger'; type = 'file-upload'; title = 'Upload an invoice'; position = @{ x = 0; y = 120 }
           config = @{ accept = 'PDF, TXT'; maxSize = '1mb'; who = 'staff' } },
        @{ id = 'extract'; type = 'ai-extract'; title = 'Extract invoice fields'; position = @{ x = 300; y = 120 }
           config = @{
               connection = 'local-model'  # not used while the Worker's AiExtract:DevModelUrl is set (Development)
               model = $Model; source = 'upload'; attachment = 1
               fields = "invoiceNumber: text required`ninvoiceDate: date required`ncustomer: text`ntotal: number required"
               resultName = 'extracted'; timeoutSeconds = 120
           } },
        @{ id = 'review'; type = 'approval'; title = 'Check the extracted values'; position = @{ x = 300; y = 320 }
           config = @{ approver = 'operator'; escalateAfter = '24h' } },
        @{ id = 'size'; type = 'if-else'; title = 'Large invoice?'; position = @{ x = 620; y = 120 }
           config = @{ conditions = @(@{ join = 'and'; field = 'extracted.total'; op = 'greater-than'; compare = 'value'; value = '1000' }); yesLabel = 'Over 1,000'; noLabel = 'Up to 1,000' } }
    )
    edges = @(
        @{ id = 'e1'; source = 'trigger'; sourcePort = 'out'; target = 'extract'; targetPort = 'in' },
        @{ id = 'e2'; source = 'extract'; sourcePort = 'extracted'; target = 'size'; targetPort = 'in' },
        @{ id = 'e3'; source = 'extract'; sourcePort = 'needs-review'; target = 'review'; targetPort = 'in' },
        @{ id = 'e4'; source = 'review'; sourcePort = 'approved'; target = 'size'; targetPort = 'in' }
    )
}
$workflow = Invoke-Verso Post '/api/v1/workflows' @{ key = $key; name = "Extract fields demo ($suffix)"; description = 'Sample: a local model reads an uploaded invoice; doubtful values wait for a person' }
$null = Invoke-Verso Get "/api/v1/workflows/$($workflow.id)/draft"
$null = Invoke-Verso Put "/api/v1/workflows/$($workflow.id)/draft" @{ definition = $definition } $script:etag
$published = Invoke-Verso Post "/api/v1/workflows/$($workflow.id)/draft/publish" $null $script:etag
Write-Host "Published workflow '$key' (version $($published.versionNumber))."

if (-not $Upload) {
    Write-Host ''
    Write-Host "Next: in Verso open Workflows, choose 'Upload file...' on the card 'Extract fields demo ($suffix)' and upload a file from $fixtures."
    Write-Host "Or run again with -Upload clean | review | scan."
    return
}

# 4. Upload one invoice (curl.exe: multipart without extra modules) and follow its run.
$file = Join-Path $fixtures "invoice-$Upload.pdf"
$raw = & curl.exe -s -S -X POST "$ApiUrl/api/v1/workflows/$key/uploads" -H 'Authorization: Bearer dev:dev.admin' -F "file=@$file;type=application/pdf"
if ($LASTEXITCODE -ne 0) { throw "Upload failed: $raw" }
$answer = $raw | ConvertFrom-Json
$executionId = if ($answer.execution.executionId) { $answer.execution.executionId } elseif ($answer.executionId) { $answer.executionId } else { throw "Unexpected upload answer: $raw" }
Write-Host "Uploaded $(Split-Path $file -Leaf); run $executionId. Waiting for it (up to $WaitSeconds s)..."

$deadline = (Get-Date).AddSeconds($WaitSeconds)
do {
    Start-Sleep -Seconds 3
    $run = Invoke-Verso Get "/api/v1/executions/$executionId"
} while ($run.status -in @('Queued', 'Running') -and (Get-Date) -lt $deadline)

$step = $run.steps | Where-Object { $_.nodeId -eq 'extract' } | Select-Object -First 1
Write-Host ''
Write-Host "Run status: $($run.status)$(if ($run.failureCode) { " ($($run.failureCode))" })"
if ($step) {
    Write-Host "Extract fields left by: $($step.outputPort)$(if ($step.error) { " - $($step.error)" })"
    if ($step.result.fields) {
        Write-Host 'Values Verso kept:'
        $step.result.fields.PSObject.Properties | ForEach-Object { Write-Host ("  {0,-14} {1}" -f $_.Name, $(if ($null -eq $_.Value) { '(not found)' } else { $_.Value })) }
    }
    foreach ($issue in @($step.result.issues)) { if ($issue) { Write-Host "  issue: $($issue.code) - $($issue.message)" } }
}
if ($run.status -eq 'AwaitingApproval') { Write-Host "The run waits for a person: open it in Verso (Jobs) and approve or decline the values." }
Write-Host "Open the run in Verso: Jobs -> $executionId"
