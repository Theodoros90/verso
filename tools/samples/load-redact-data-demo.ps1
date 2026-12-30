<#
.SYNOPSIS
  Demo for the Redact data step (ADR 0094). Publishes
    API submission -> Redact data --done / needs-review--> Human review --approved--> If / else (does the copy have text?)
  into a running Verso API, submits a synthetic complaint and shows the masked copy a reviewer sees.
  With -RulesOnly no model is used: the exact rules mask the text and the run ends without a review.

  With a model, the Worker must run in Development with AiExtract:DevModelUrl = http://localhost:11434/v1 (ADR 0027 addendum 1).

.PARAMETER ApiUrl    Base URL of the API (Development sign-in only: dev.admin publishes and submits, dev.operator reviews).
.PARAMETER Model     The Ollama model; default qwen2.5:3b.
.PARAMETER RulesOnly Use the exact rules alone.
.PARAMETER Approve   Approve the copy as it is. Leave it out to review it yourself on the run page.
.PARAMETER WaitSeconds How long to wait for each stage of the run; default 240.
#>
[CmdletBinding()]
param(
    [string] $ApiUrl = 'http://localhost:5122',
    [string] $Model = 'qwen2.5:3b',
    [switch] $RulesOnly,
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

# 1. The workflow. With a model, both outputs go straight to a Human review of the copy (the validator requires that).
$suffix = Get-Date -Format 'MMddHHmmss'
$key = "redact-data-demo-$suffix"
$nodes = @(
    @{ id = 'trigger'; type = 'api-trigger'; title = 'Complaint'; position = @{ x = 0; y = 120 }; config = @{ path = '/hooks/complaints'; auth = 'none' } },
    @{ id = 'redact'; type = 'redact-data'; title = 'Mask the complaint'; position = @{ x = 300; y = 120 }
       config = @{
           values = 'text = complaint.text'; known = @('customer.name', 'customer.address'); patterns = 'customer number = C-######'
           findIban = $true; findCard = $true; findEmail = $true; findNumbers = $true
           useModel = (-not $RulesOnly); connection = 'local-model'  # not used while the Worker's AiExtract:DevModelUrl is set (Development)
           model = $Model; instructions = 'Leave the names of our branches.'; review = 'always'; style = 'last-4'; resultName = 'redacted'; timeoutSeconds = 120
       } },
    @{ id = 'ready'; type = 'if-else'; title = 'Copy ready?'; position = @{ x = 900; y = 120 }
       config = @{ conditions = @(@{ join = 'and'; field = 'redacted.text'; op = 'is-not-empty'; compare = 'value'; value = '' }); yesLabel = 'Ready'; noLabel = 'Empty' } }
)
$edges = @(@{ id = 'e1'; source = 'trigger'; sourcePort = 'out'; target = 'redact'; targetPort = 'in' })
if ($RulesOnly) {
    $edges += @{ id = 'e2'; source = 'redact'; sourcePort = 'done'; target = 'ready'; targetPort = 'in' }
}
else {
    $nodes += @{ id = 'review'; type = 'human-review'; title = 'Check the masked copy'; position = @{ x = 600; y = 120 }
        config = @{ field = 'redacted'; reviewer = 'operator'; escalateAfter = '24h'; attachment = 1; instructions = 'Hide every name, address or number that is still readable.' } }
    $edges += @{ id = 'e2'; source = 'redact'; sourcePort = 'done'; target = 'review'; targetPort = 'in' }
    $edges += @{ id = 'e3'; source = 'redact'; sourcePort = 'needs-review'; target = 'review'; targetPort = 'in' }
    $edges += @{ id = 'e4'; source = 'review'; sourcePort = 'approved'; target = 'ready'; targetPort = 'in' }
}
$workflow = Invoke-Verso Post '/api/v1/workflows' @{ key = $key; name = "Redact data demo ($suffix)"; description = 'Sample: a complaint is masked before it is used further' }
$null = Invoke-Verso Get "/api/v1/workflows/$($workflow.id)/draft"
$null = Invoke-Verso Put "/api/v1/workflows/$($workflow.id)/draft" @{ definition = @{ nodes = $nodes; edges = $edges } } $script:etag
$published = Invoke-Verso Post "/api/v1/workflows/$($workflow.id)/draft/publish" $null $script:etag
Write-Host "Published workflow '$key' (version $($published.versionNumber))."

# 2. Submit a synthetic complaint (invented people, address and account).
$data = @{
    customer = @{ name = 'Maria Georgiou'; address = @{ street = '12 Harbour Street'; city = 'Limassol' } }
    complaint = @{ text = 'I am Maria Georgiou, customer C-204518, of 12 Harbour Street, Limassol. On 2 November my brother Petros Ioannou paid 250 EUR from CY17 0020 0128 0000 0012 0052 7600 at your Larnaca branch. Please call Petros on +357 99 123456 or write to maria.g@example.com.' }
}
$submitted = Invoke-Verso Post "/api/v1/workflows/$key/executions" @{ data = $data } -Extra @{ 'Idempotency-Key' = [guid]::NewGuid().ToString() }
$id = $submitted.executionId
Write-Host "Submitted; run $id. Waiting for the masked copy..."
$run = Wait-Run $id @('AwaitingApproval', 'Succeeded', 'Rejected', 'Failed')
Write-Host "Run status: $($run.status)$(if ($run.failureCode) { " ($($run.failureCode))" })"
$redact = $run.steps | Where-Object { $_.nodeId -eq 'redact' } | Select-Object -First 1
Write-Host "Step took: $($redact.outputPort). Hidden: $((@($redact.result.hidden) | Where-Object { $_ } | ForEach-Object { "$($_.kind) ($($_.count))" }) -join ', ')"
foreach ($issue in @($redact.result.issues)) { if ($issue) { Write-Host "  $($issue.code): $($issue.message)" } }
if ($run.status -ne 'AwaitingApproval') { return }

$review = $run.steps | Where-Object { $_.nodeId -eq 'review' } | Select-Object -First 1
Write-Host "The reviewer sees: $($review.result.values.text)"
if (-not $Approve) {
    Write-Host "Review it yourself: open the run in Verso (Jobs -> $id), hide what was missed, Approve values."
    return
}

# 3. Approve the copy as a reviewer, and follow the run to the end.
$null = Invoke-Verso Post "/api/v1/executions/$id/reviews/review" @{ decision = 'approved' } -User 'dev.operator'
$run = Wait-Run $id @('Succeeded', 'Rejected', 'Failed')
Write-Host "Run status: $($run.status)$(if ($run.failureCode) { " ($($run.failureCode))" })"
