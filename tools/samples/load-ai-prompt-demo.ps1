<#
.SYNOPSIS
  Demo for the Run AI prompt step (ADR 0089) with a local model (Ollama) on a developer machine. Publishes
    API submission -> Run AI prompt --answered / needs-review--> Human review --approved--> If / else (urgent?)
  into a running Verso API, submits a synthetic complaint, waits until the answer is waiting for a person, and shows it. With -Approve it then approves the
  answer with the urgency set to high, and shows that the reviewed value reached the next step.

  The Worker must run in Development with AiExtract:DevModelUrl = http://localhost:11434/v1 (ADR 0027 addendum 1).

.PARAMETER ApiUrl  Base URL of the API (Development sign-in only: dev.admin publishes and submits, dev.operator reviews).
.PARAMETER Model   The Ollama model; default qwen2.5:1.5b.
.PARAMETER Approve Approve the answer. Leave it out to review it yourself on the run page.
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

# 1. The workflow: both outputs with an answer go straight to a Human review of it (the validator requires that).
$suffix = Get-Date -Format 'MMddHHmmss'
$key = "ai-prompt-demo-$suffix"
$definition = @{
    nodes = @(
        @{ id = 'trigger'; type = 'api-trigger'; title = 'Complaint'; position = @{ x = 0; y = 120 }; config = @{ path = '/hooks/complaints'; auth = 'none' } },
        @{ id = 'ask'; type = 'ai-prompt'; title = 'Summarise and rate'; position = @{ x = 300; y = 120 }
           config = @{
               connection = 'local-model'  # not used while the Worker's AiExtract:DevModelUrl is set (Development)
               model = $Model; source = 'none'; attachment = 1; review = 'always'; resultName = 'answer'; timeoutSeconds = 120
               prompt = "Summarise the complaint {{message}} from {{customer.name}} in one sentence. Rate how urgent it is. Say whether it is about a fee. Add up nothing; the fees are listed in {{fees}}."
               answer = "summary: text required`nurgency: choice(low, medium, high) required`naboutFee: yes-no required"
           } },
        @{ id = 'review'; type = 'human-review'; title = 'Check the answer'; position = @{ x = 600; y = 120 }
           config = @{ field = 'answer'; reviewer = 'operator'; escalateAfter = '24h'; attachment = 1; instructions = 'Compare the answer with the complaint, then approve or correct it.' } },
        @{ id = 'urgent'; type = 'if-else'; title = 'Urgent?'; position = @{ x = 900; y = 120 }
           config = @{ conditions = @(@{ join = 'and'; field = 'answer.urgency'; op = 'equals'; compare = 'value'; value = 'high' }); yesLabel = 'Urgent'; noLabel = 'Not urgent' } }
    )
    edges = @(
        @{ id = 'e1'; source = 'trigger'; sourcePort = 'out'; target = 'ask'; targetPort = 'in' },
        @{ id = 'e2'; source = 'ask'; sourcePort = 'answered'; target = 'review'; targetPort = 'in' },
        @{ id = 'e3'; source = 'ask'; sourcePort = 'needs-review'; target = 'review'; targetPort = 'in' },
        @{ id = 'e4'; source = 'review'; sourcePort = 'approved'; target = 'urgent'; targetPort = 'in' }
    )
}
$workflow = Invoke-Verso Post '/api/v1/workflows' @{ key = $key; name = "AI prompt demo ($suffix)"; description = 'Sample: a local model summarises and rates a complaint; a person reviews the answer before it is used' }
$null = Invoke-Verso Get "/api/v1/workflows/$($workflow.id)/draft"
$null = Invoke-Verso Put "/api/v1/workflows/$($workflow.id)/draft" @{ definition = $definition } $script:etag
$published = Invoke-Verso Post "/api/v1/workflows/$($workflow.id)/draft/publish" $null $script:etag
Write-Host "Published workflow '$key' (version $($published.versionNumber))."

# 2. Submit a synthetic complaint (invented customer and amounts) and wait for the review.
$data = @{
    customer = @{ name = 'Kestrel Logistics Ltd'; iban = 'CY00 0000 0000 0000 0000 0000 0000' }
    message = 'You charged us the transfer fee twice this week. We cannot pay our drivers until it is returned. Please fix this today.'
    fees = @(@{ name = 'Transfer fee'; amount = 15.00 }, @{ name = 'Transfer fee'; amount = 15.00 })
}
$submitted = Invoke-Verso Post "/api/v1/workflows/$key/executions" @{ data = $data } -Extra @{ 'Idempotency-Key' = [guid]::NewGuid().ToString() }
$id = $submitted.executionId
Write-Host "Submitted; run $id. Waiting for the answer..."
$run = Wait-Run $id @('AwaitingApproval', 'Succeeded', 'Rejected', 'Failed')
Write-Host "Run status: $($run.status)$(if ($run.failureCode) { " ($($run.failureCode))" })"
$ask = $run.steps | Where-Object { $_.nodeId -eq 'ask' } | Select-Object -First 1
Write-Host "Step took: $($ask.outputPort), $($ask.result.durationMs) ms, sent: $(@($ask.result.paths) -join ', ')"
if ($ask.result.fields) { Write-Host ($ask.result.fields | ConvertTo-Json) }
foreach ($issue in @($ask.result.issues)) { if ($issue) { Write-Host "  $($issue.code): $($issue.message)" } }
if ($run.status -ne 'AwaitingApproval') { return }

if (-not $Approve) {
    Write-Host "Review it yourself: open the run in Verso (Jobs -> $id), correct the values if needed, Approve values. Or run again with -Approve."
    return
}

# 3. Approve with the urgency set to high, as a reviewer, and follow the run to the end.
$null = Invoke-Verso Post "/api/v1/executions/$id/reviews/review" @{ decision = 'approved'; values = @{ urgency = 'high' } } -User 'dev.operator'
$run = Wait-Run $id @('Succeeded', 'Rejected', 'Failed')
$urgent = $run.steps | Where-Object { $_.nodeId -eq 'urgent' } | Select-Object -First 1
Write-Host "Run status: $($run.status)$(if ($run.failureCode) { " ($($run.failureCode))" })"
Write-Host "Urgent? took: $($urgent.outputPort) (the reviewed value reached the next step)"
