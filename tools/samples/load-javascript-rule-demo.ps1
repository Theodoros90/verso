<#
.SYNOPSIS
  Demo for the Transform data "Run JavaScript" rule (ADR 0048) in the designer's Test run (ADR 0047). Publishes an invoice template and a
  workflow (API submission -> Transform data with two JavaScript rules -> Generate PDF -> Archive) into a running Verso API, then runs it
  three times as TEST runs through POST /api/v1/workflows/{id}/test-runs: a large invoice, a small one, and one whose data breaks the
  script. Archive is simulated in a test run; the PDF is made for real and downloaded. The workflow is left published, so you can open
  it in the designer and press Test run yourself.

.PARAMETER ApiUrl  Base URL of the API (Development sign-in only: uses the synthetic user dev.admin).
.PARAMETER OutDir  Where the generated test PDFs are saved.
#>
[CmdletBinding()]
param(
    [string] $ApiUrl = 'http://localhost:5122',
    [string] $OutDir = (Join-Path ([IO.Path]::GetTempPath()) 'verso-js-demo')
)

$ErrorActionPreference = 'Stop'
$fixtures = Join-Path $PSScriptRoot '..\..\tests\fixtures\invoice' | Resolve-Path

function Invoke-Verso([string] $Method, [string] $Path, $Body = $null, [string] $IfMatch = $null, [switch] $Raw, [string] $OutFile) {
    $headers = @{ Authorization = 'Bearer dev:dev.admin' }
    if ($IfMatch) { $headers['If-Match'] = $IfMatch }
    $request = @{ Method = $Method; Uri = "$ApiUrl$Path"; Headers = $headers; ContentType = 'application/json'; UseBasicParsing = $true }
    if ($OutFile) { $request.OutFile = $OutFile }
    # UTF-8 bytes: Windows PowerShell 5.1 would send a string body as Latin-1, and the layout has non-ASCII text.
    if ($null -ne $Body) { $request.Body = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 50 -Compress)) }
    try { $response = Invoke-WebRequest @request }
    catch {
        $detail = if ($_.Exception.Response) { (New-Object IO.StreamReader $_.Exception.Response.GetResponseStream()).ReadToEnd() } else { $_.Exception.Message }
        throw "$Method $Path failed: $detail"
    }
    if ($OutFile) { return }
    $script:etag = [string]($response.Headers['ETag'] | Select-Object -First 1)
    if ($response.Content) { return ($response.Content | ConvertFrom-Json) }
}

$suffix = Get-Date -Format 'MMddHHmmss'

# 1. A template with a published version (the standard synthetic invoice; it prints invoice.number and payment.terms).
$template = Invoke-Verso Post '/api/v1/templates' @{ key = "DEMO-JS-$suffix"; name = 'Demo invoice (JavaScript rule)' }
$null = Invoke-Verso Get "/api/v1/templates/$($template.id)/draft"
$sample = Get-Content -Raw -Encoding UTF8 (Join-Path $fixtures 'sample.json') | ConvertFrom-Json
$sample.PSObject.Properties.Remove('_comment')
$body = @{
    pageSettings = @{ size = 'A4'; orientation = 'portrait'; marginsMm = @{ top = 18; right = 16; bottom = 18; left = 16 } }
    layout       = (Get-Content -Raw -Encoding UTF8 (Join-Path $fixtures 'layout.json') | ConvertFrom-Json)
    dataSchema   = @{ type = 'object' }
    sampleData   = $sample
}
$null = Invoke-Verso Put "/api/v1/templates/$($template.id)/draft" $body $script:etag
$null = Invoke-Verso Post "/api/v1/templates/$($template.id)/draft/publish" $null $script:etag

# 2. API submission -> Transform data (two JavaScript rules) -> Generate PDF -> Archive.
$bandScript = @'
// A size band from the gross total, then the invoice number with the band in it.
const gross = data.totals.gross;
const band = gross >= 5000 ? 'LARGE' : gross >= 1000 ? 'MEDIUM' : 'SMALL';
return 'INV-' + band + '-' + data.invoice.number.split('-').pop();
'@
$termsScript = @'
// This rule runs after the one above, so it sees the new invoice number: the band decides the days to pay.
const days = { LARGE: 60, MEDIUM: 30, SMALL: 14 }[data.invoice.number.split('-')[1]];
return 'Payment due within ' + days + ' days. Late payments may incur interest.';
'@
$definition = @{
    nodes = @(
        @{ id = 'trigger'; type = 'api-trigger'; title = 'API submission'; position = @{ x = 0; y = 80 }
           config = @{ path = '/hooks/demo-js'; auth = 'none' } },
        @{ id = 'logic'; type = 'transform'; title = 'Band and terms (JavaScript)'; position = @{ x = 260; y = 80 }
           config = @{ rules = @(
               @{ target = 'invoice.number'; operation = 'script'; script = $bandScript },
               @{ target = 'payment.terms'; operation = 'script'; script = $termsScript }) } },
        @{ id = 'pdf'; type = 'generate-pdf'; title = 'Invoice PDF'; position = @{ x = 520; y = 80 }
           config = @{ templateId = $template.id; templateVersion = 'latest-published'; fileName = '{{invoice.number}}.pdf' } },
        @{ id = 'archive'; type = 'archive'; title = 'Archive'; position = @{ x = 780; y = 80 }
           config = @{ folderPattern = 'demo-js/{{customer.name}}'; retention = '7y'
                       metadata = @(@{ key = 'Invoice'; value = '{{invoice.number}}' }) } }
    )
    edges = @(
        @{ id = 'e1'; source = 'trigger'; sourcePort = 'out'; target = 'logic'; targetPort = 'in' },
        @{ id = 'e2'; source = 'logic'; sourcePort = 'success'; target = 'pdf'; targetPort = 'in' },
        @{ id = 'e3'; source = 'pdf'; sourcePort = 'success'; target = 'archive'; targetPort = 'in' }
    )
}
$key = "javascript-rule-demo-$suffix"
$workflow = Invoke-Verso Post '/api/v1/workflows' @{ key = $key; name = 'JavaScript rule demo'; description = 'Demo: Transform data runs JavaScript to pick the invoice number band and the payment terms' }
$null = Invoke-Verso Get "/api/v1/workflows/$($workflow.id)/draft"
$null = Invoke-Verso Put "/api/v1/workflows/$($workflow.id)/draft" @{ definition = $definition } $script:etag
$published = Invoke-Verso Post "/api/v1/workflows/$($workflow.id)/draft/publish" $null $script:etag
Write-Host "Published workflow '$key' (version $($published.versionNumber)); template $($template.id).`n"

# 3. Three TEST runs of the definition: nothing is archived or sent; the PDF is made for real.
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

function New-Invoice([double] $Gross) {
    $d = Get-Content -Raw -Encoding UTF8 (Join-Path $fixtures 'sample.json') | ConvertFrom-Json
    $d.PSObject.Properties.Remove('_comment')
    $d.totals.gross = $Gross
    return $d
}

function Invoke-TestRun([string] $Label, $Data) {
    $submitted = Invoke-Verso Post "/api/v1/workflows/$($workflow.id)/test-runs" @{ definition = $definition; data = $Data }
    $run = $null
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Milliseconds 700
        $run = Invoke-Verso Get "/api/v1/executions/$($submitted.executionId)"
        if ($run.status -in 'Succeeded', 'Rejected', 'Failed') { break }
    }
    Write-Host "== $Label ==" -ForegroundColor Cyan
    Write-Host "Status: $($run.status)   isTest: $($run.isTest)   failure: $($run.failureCode)"
    foreach ($s in $run.steps) { Write-Host ("  {0,-30} {1,-10} -> {2}" -f $s.title, $s.status, $s.outputPort) }
    $issues = ($run.steps | Where-Object { $_.type -eq 'transform' }).result.issues
    foreach ($i in $issues) { Write-Host "  issue: $($i.code): $($i.message)" -ForegroundColor Yellow }
    $archive = $run.steps | Where-Object { $_.type -eq 'archive' }
    if ($archive) { Write-Host "  archive result: $($archive.result | ConvertTo-Json -Compress)" }
    foreach ($doc in $run.documents) {
        $file = Join-Path $OutDir $doc.fileName
        Invoke-Verso Get "/api/v1/documents/$($doc.id)/content" -OutFile $file
        Write-Host "  document: $($doc.fileName) -> $file"
    }
    Write-Host ''
}

Invoke-TestRun 'Large invoice (gross 5516.69, the sample)' (New-Invoice 5516.69)
Invoke-TestRun 'Small invoice (gross 120)' (New-Invoice 120)

# A record without totals: the script reads data.totals.gross and throws a TypeError.
$broken = New-Invoice 1
$broken.PSObject.Properties.Remove('totals')
Invoke-TestRun 'Broken data (no totals)' $broken
