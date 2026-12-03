<#
.SYNOPSIS
  Demo for the Draft text step (ADR 0030) with a local model (Ollama) on a developer machine. Publishes
    API submission -> Draft text --drafted--> Human review (of the draft) --approved--> If / else (signed?)
  into a running Verso API, submits synthetic invoice data, waits until the draft is waiting for a person, and shows it. With -Approve it then approves the
  draft as a reviewer would, adding a sign-off, and shows that the person's text reached the next step.

  The Worker must run in Development with AiExtract:DevModelUrl = http://localhost:11434/v1 (ADR 0027 addendum 1).

.PARAMETER ApiUrl  Base URL of the API (Development sign-in only: dev.admin publishes and submits, dev.operator reviews).
.PARAMETER Model   The Ollama model; default qwen2.5:1.5b.
.PARAMETER Approve Approve the draft with " Kind regards, Accounts" added. Leave it out to review it yourself on the run page.
.PARAMETER WaitSeconds How long to wait for each stage of the run; default 240.
#>
[CmdletBinding()]
param(
    [string] $ApiUrl = 'http://localhost:5122',
    [string] $Model = 'qwen2.5:1.5b',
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

# 1. The workflow: the draft goes straight to a Human review of it (the validator requires that).
$suffix = Get-Date -Format 'MMddHHmmss'
$key = "draft-text-demo-$suffix"
$definition = @{
    nodes = @(
        @{ id = 'trigger'; type = 'api-trigger'; title = 'Invoice data'; position = @{ x = 0; y = 120 }; config = @{ path = '/hooks/cover-notes'; auth = 'none' } },
        @{ id = 'draft'; type = 'ai-draft'; title = 'Draft the cover note'; position = @{ x = 300; y = 120 }
           config = @{
               connection = 'local-model'  # not used while the Worker's AiExtract:DevModelUrl is set (Development)
               model = $Model; maxWords = 60; resultName = 'note'; timeoutSeconds = 120
               instructions = 'A polite two-sentence email to the customer saying their invoice is attached, with its number, the amount and the due date.'
               facts = "customer = customer.name`ninvoice = invoice.number`namount = invoice.total`ncurrency = invoice.currency`ndue = invoice.dueDate"
           } },
        @{ id = 'review'; type = 'human-review'; title = 'Read the cover note'; position = @{ x = 600; y = 120 }
           config = @{ field = 'note'; reviewer = 'operator'; escalateAfter = '24h'; attachment = 1; instructions = 'Check the note says nothing the facts do not support, then approve or fix it.' } },
        @{ id = 'signed'; type = 'if-else'; title = 'Signed?'; position = @{ x = 900; y = 120 }
           config = @{ conditions = @(@{ join = 'and'; field = 'note.text'; op = 'contains'; compare = 'value'; value = 'Kind regards' }); yesLabel = 'Signed'; noLabel = 'Not signed' } }
    )
    edges = @(
        @{ id = 'e1'; source = 'trigger'; sourcePort = 'out'; target = 'draft'; targetPort = 'in' },
        @{ id = 'e2'; source = 'draft'; sourcePort = 'drafted'; target = 'review'; targetPort = 'in' },
        @{ id = 'e3'; source = 'review'; sourcePort = 'approved'; target = 'signed'; targetPort = 'in' }
    )
}
$workflow = Invoke-Verso Post '/api/v1/workflows' @{ key = $key; name = "Draft text demo ($suffix)"; description = 'Sample: a local model drafts a cover note from chosen facts; a person reviews it before it is used' }
$null = Invoke-Verso Get "/api/v1/workflows/$($workflow.id)/draft"
$null = Invoke-Verso Put "/api/v1/workflows/$($workflow.id)/draft" @{ definition = $definition } $script:etag
$published = Invoke-Verso Post "/api/v1/workflows/$($workflow.id)/draft/publish" $null $script:etag
Write-Host "Published workflow '$key' (version $($published.versionNumber))."

# 2. Submit synthetic invoice data (invented customer and amounts) and wait for the review.
$data = @{ customer = @{ name = 'Kestrel Logistics Ltd'; iban = 'CY00 0000 0000 0000 0000 0000 0000' }; invoice = @{ number = 'INV-2026-0042'; total = 1250.00; currency = 'EUR'; dueDate = '2026-12-30' } }
$submitted = Invoke-Verso Post "/api/v1/workflows/$key/executions" @{ data = $data } -Extra @{ 'Idempotency-Key' = [guid]::NewGuid().ToString() }
$id = $submitted.executionId
Write-Host "Submitted; run $id. Waiting for the draft..."
$run = Wait-Run $id @('AwaitingApproval', 'Succeeded', 'Rejected', 'Failed')
Write-Host "Run status: $($run.status)$(if ($run.failureCode) { " ($($run.failureCode))" })"
$draftStep = $run.steps | Where-Object { $_.nodeId -eq 'draft' } | Select-Object -First 1
if ($draftStep.result.text) {
    Write-Host "Draft ($($draftStep.result.words) words, from facts: $(@($draftStep.result.facts) -join ', ')):"
    Write-Host "  $($draftStep.result.text)"
}
if ($run.status -ne 'AwaitingApproval') { return }

if (-not $Approve) {
    Write-Host "Review it yourself: open the run in Verso (Jobs -> $id), edit the note if needed, Approve values. Or run again with -Approve."
    return
}

# 3. Approve the draft with a sign-off, as a reviewer, and follow the run to the end.
$text = "$($draftStep.result.text) Kind regards, Accounts"
$null = Invoke-Verso Post "/api/v1/executions/$id/reviews/review" @{ decision = 'approved'; values = @{ text = $text } } -User 'dev.operator'
$run = Wait-Run $id @('Succeeded', 'Rejected', 'Failed')
$review = $run.steps | Where-Object { $_.nodeId -eq 'review' } | Select-Object -First 1
$signed = $run.steps | Where-Object { $_.nodeId -eq 'signed' } | Select-Object -First 1
Write-Host ''
Write-Host "Run status: $($run.status)$(if ($run.failureCode) { " ($($run.failureCode))" })"
Write-Host "Corrected fields: $(@($review.result.changed) -join ', ')"
Write-Host "Signed? took: $($signed.outputPort) (the reviewer's text reached the next step)"
