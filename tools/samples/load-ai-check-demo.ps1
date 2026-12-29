<#
.SYNOPSIS
  Demo for the Check data with AI step (ADR 0091) with a local model (Ollama) on a developer machine. Publishes
    API submission -> Check data with AI --issues--> Human review --approved--> If / else (corrected?)
  into a running Verso API, submits a synthetic invoice with three planted errors (two for the exact rules, one for the model) and shows what was found.
  With -Approve it then corrects the due date as a reviewer and shows that the corrected value reached the next step.

  The Worker must run in Development with AiExtract:DevModelUrl = http://localhost:11434/v1 (ADR 0027 addendum 1).

.PARAMETER ApiUrl  Base URL of the API (Development sign-in only: dev.admin publishes and submits, dev.operator reviews).
.PARAMETER Model   The Ollama model; default qwen2.5:3b (qwen2.5:1.5b is too small: it didn't finish in time).
.PARAMETER Good    Submit an invoice without errors, to see whether the model raises a false alarm.
.PARAMETER Approve Correct and approve the invoice. Leave it out to review it yourself on the run page.
.PARAMETER WaitSeconds How long to wait for each stage of the run; default 240.
#>
[CmdletBinding()]
param(
    [string] $ApiUrl = 'http://localhost:5122',
    [string] $Model = 'qwen2.5:3b',
    [switch] $Good,
    [switch] $Approve,
    [int] $WaitSeconds = 240
)

$ErrorActionPreference = 'Stop'

function Invoke-Verso([string] $Method, [string] $Path, $Body = $null, [string] $IfMatch = $null, [string] $User = 'dev.admin', [hashtable] $Extra = @{}) {
    $headers = @{ Authorization = "Bearer dev:$User" } + $Extra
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

function Wait-Run([string] $Id, [string[]] $Until) {
    $deadline = (Get-Date).AddSeconds($WaitSeconds)
    do { Start-Sleep -Seconds 3; $run = Invoke-Verso Get "/api/v1/executions/$Id" } while ($run.status -notin $Until -and (Get-Date) -lt $deadline)
    return $run
}

# 1. The workflow: problems go straight to a Human review of the checked invoice (the validator requires that).
$suffix = Get-Date -Format 'MMddHHmmss'
$key = "ai-check-demo-$suffix"
$definition = @{
    nodes = @(
        @{ id = 'trigger'; type = 'api-trigger'; title = 'Invoice'; position = @{ x = 0; y = 120 }; config = @{ path = '/hooks/invoices'; auth = 'none' } },
        @{ id = 'check'; type = 'ai-check'; title = 'Check the invoice'; position = @{ x = 300; y = 120 }
           config = @{
               connection = 'local-model'  # not used while the Worker's AiExtract:DevModelUrl is set (Development)
               model = $Model; data = @('invoice', 'lines', 'totals'); resultName = 'check'; timeoutSeconds = 120
               lookMissing = $true; lookInconsistent = $true; lookImplausible = $true
               rules = "required invoice.number`ninvoice.dueDate >= invoice.date`ntotals.net = sum lines.amount within 0.01`ntotals.gross = totals.net + totals.vat within 0.01"
               instructions = 'An invoice for electricity. Purchase order numbers are optional.'
           } },
        @{ id = 'passed'; type = 'if-else'; title = 'Nothing found?'; position = @{ x = 600; y = 0 }
           config = @{ conditions = @(@{ join = 'and'; field = 'check.outcome'; op = 'equals'; compare = 'value'; value = 'clean' }); yesLabel = 'Clean'; noLabel = 'Not clean' } },
        @{ id = 'review'; type = 'human-review'; title = 'Decide about the problems'; position = @{ x = 600; y = 240 }
           config = @{ field = 'invoice'; reviewer = 'operator'; escalateAfter = '24h'; attachment = 1; instructions = 'Correct the invoice, or decline it.' } },
        @{ id = 'corrected'; type = 'if-else'; title = 'Due date corrected?'; position = @{ x = 900; y = 240 }
           config = @{ conditions = @(@{ join = 'and'; field = 'invoice.dueDate'; op = 'equals'; compare = 'value'; value = '2026-12-02' }); yesLabel = 'Corrected'; noLabel = 'Not corrected' } }
    )
    edges = @(
        @{ id = 'e1'; source = 'trigger'; sourcePort = 'out'; target = 'check'; targetPort = 'in' },
        @{ id = 'e2'; source = 'check'; sourcePort = 'clean'; target = 'passed'; targetPort = 'in' },
        @{ id = 'e3'; source = 'check'; sourcePort = 'issues'; target = 'review'; targetPort = 'in' },
        @{ id = 'e4'; source = 'review'; sourcePort = 'approved'; target = 'corrected'; targetPort = 'in' }
    )
}
$workflow = Invoke-Verso Post '/api/v1/workflows' @{ key = $key; name = "AI check demo ($suffix)"; description = 'Sample: exact rules and a local model look for problems in an invoice; a person decides about them' }
$null = Invoke-Verso Get "/api/v1/workflows/$($workflow.id)/draft"
$null = Invoke-Verso Put "/api/v1/workflows/$($workflow.id)/draft" @{ definition = $definition } $script:etag
$published = Invoke-Verso Post "/api/v1/workflows/$($workflow.id)/draft/publish" $null $script:etag
Write-Host "Published workflow '$key' (version $($published.versionNumber))."

# 2. Submit a synthetic invoice (invented customer and amounts).
$data = @{
    customer = @{ name = 'Kestrel Logistics Ltd'; iban = 'CY00 0000 0000 0000 0000 0000 0000' }
    invoice = @{ number = 'INV-2026-003901'; date = '2026-11-02'; dueDate = $(if ($Good) { '2026-12-02' } else { '2026-10-02' }); currency = 'EUR' }
    lines = @(
        @{ description = 'Electricity supply, October 2026'; qty = 18450; unit = $(if ($Good) { 'kWh' } else { 'months' }); amount = 4031.33 },
        @{ description = 'Meter rental'; qty = 1; unit = 'month'; amount = 12.5 })
    totals = @{ net = $(if ($Good) { 4043.83 } else { 4034.83 }); vat = 768.33; gross = $(if ($Good) { 4812.16 } else { 4803.16 }) }
}
$submitted = Invoke-Verso Post "/api/v1/workflows/$key/executions" @{ data = $data } -Extra @{ 'Idempotency-Key' = [guid]::NewGuid().ToString() }
$id = $submitted.executionId
Write-Host "Submitted; run $id. Waiting for the check..."
$run = Wait-Run $id @('AwaitingApproval', 'Succeeded', 'Rejected', 'Failed')
Write-Host "Run status: $($run.status)$(if ($run.failureCode) { " ($($run.failureCode))" })"
if ($run.status -in 'Queued', 'Running') { Write-Host "Not finished after $WaitSeconds s: the model is slow, or its request timed out and is tried again. Open the run in Verso."; return }
$check = $run.steps | Where-Object { $_.nodeId -eq 'check' } | Select-Object -First 1
Write-Host "Step took: $($check.outputPort), $($check.result.durationMs) ms, $($check.result.count) problem(s), sent: $(@($check.result.paths) -join ', ')"
foreach ($f in @($check.result.findings)) { if ($f) { Write-Host "  [$($f.source)] $($f.kind) at $($f.field)$(if (-not $f.fieldKnown) { ' (no such field)' }): $($f.explanation)" } }
foreach ($issue in @($check.result.issues)) { if ($issue) { Write-Host "  $($issue.code): $($issue.message)" } }
if ($run.status -ne 'AwaitingApproval') { return }

if (-not $Approve) {
    Write-Host "Review it yourself: open the run in Verso (Jobs -> $id), correct the values, Approve values. Or run again with -Approve."
    return
}

# 3. Correct the due date as a reviewer, and follow the run to the end.
$null = Invoke-Verso Post "/api/v1/executions/$id/reviews/review" @{ decision = 'approved'; values = @{ dueDate = '2026-12-02' } } -User 'dev.operator'
$run = Wait-Run $id @('Succeeded', 'Rejected', 'Failed')
$corrected = $run.steps | Where-Object { $_.nodeId -eq 'corrected' } | Select-Object -First 1
Write-Host "Run status: $($run.status)$(if ($run.failureCode) { " ($($run.failureCode))" })"
Write-Host "Due date corrected? took: $($corrected.outputPort)"
