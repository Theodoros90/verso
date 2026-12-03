<#
.SYNOPSIS
  Demo for the Human review step (ADR 0029) with a local model (Ollama) on a developer machine. Publishes
    File upload -> Extract fields --extracted-----> If / else (total > 1000)
                                  --needs-review--> Human review --approved--> If / else
  into a running Verso API, uploads the synthetic invoice WITHOUT a total (tests/fixtures/extract-fields/invoice-review.pdf, written by
  load-extract-fields-demo.ps1 or committed with it), waits for the review, and then either stops (review it yourself on the run page) or, with -Total,
  approves the review with that total as a reviewer would, and shows that the corrected value reached the next step.

  The Worker must run in Development with AiExtract:DevModelUrl = http://localhost:11434/v1 (ADR 0027 addendum 1).

.PARAMETER ApiUrl  Base URL of the API (Development sign-in only: uses the synthetic users dev.admin to publish and dev.operator to review).
.PARAMETER Model   The Ollama model; default qwen2.5:1.5b.
.PARAMETER Total   When given, approve the review with this total (as dev.operator). Leave it out to review on the run page yourself.
.PARAMETER WaitSeconds How long to wait for each stage of the run; default 240.
#>
[CmdletBinding()]
param(
    [string] $ApiUrl = 'http://localhost:5122',
    [string] $Model = 'qwen2.5:1.5b',
    [Nullable[decimal]] $Total = $null,
    [int] $WaitSeconds = 240
)

$ErrorActionPreference = 'Stop'
$pdf = Join-Path $PSScriptRoot '..\..\tests\fixtures\extract-fields\invoice-review.pdf'
if (-not (Test-Path $pdf)) { throw "Missing ${pdf}: run tools/samples/load-extract-fields-demo.ps1 once to write the synthetic invoices." }

function Invoke-Verso([string] $Method, [string] $Path, $Body = $null, [string] $IfMatch = $null, [string] $User = 'dev.admin') {
    $headers = @{ Authorization = "Bearer dev:$User" }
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

# 1. The workflow.
$suffix = Get-Date -Format 'MMddHHmmss'
$key = "human-review-demo-$suffix"
$definition = @{
    nodes = @(
        @{ id = 'trigger'; type = 'file-upload'; title = 'Upload an invoice'; position = @{ x = 0; y = 120 }; config = @{ accept = 'PDF, TXT'; maxSize = '1mb'; who = 'staff' } },
        @{ id = 'extract'; type = 'ai-extract'; title = 'Read the invoice'; position = @{ x = 300; y = 120 }
           config = @{ connection = 'local-model'; model = $Model; source = 'upload'; attachment = 1; resultName = 'extracted'; timeoutSeconds = 120
                       fields = "invoiceNumber: text required`ninvoiceDate: date required`ntotal: number required" } },
        @{ id = 'review'; type = 'human-review'; title = 'Check the invoice'; position = @{ x = 300; y = 320 }
           config = @{ field = 'extracted'; reviewer = 'operator'; escalateAfter = '24h'; attachment = 1; instructions = 'Open the document and type the values the model could not read.' } },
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
$workflow = Invoke-Verso Post '/api/v1/workflows' @{ key = $key; name = "Human review demo ($suffix)"; description = 'Sample: values the model could not read are typed in by a person next to the document' }
$null = Invoke-Verso Get "/api/v1/workflows/$($workflow.id)/draft"
$null = Invoke-Verso Put "/api/v1/workflows/$($workflow.id)/draft" @{ definition = $definition } $script:etag
$published = Invoke-Verso Post "/api/v1/workflows/$($workflow.id)/draft/publish" $null $script:etag
Write-Host "Published workflow '$key' (version $($published.versionNumber))."

# 2. Upload the invoice without a total and wait for the review.
$raw = & curl.exe -s -S -X POST "$ApiUrl/api/v1/workflows/$key/uploads" -H 'Authorization: Bearer dev:dev.admin' -F "file=@$((Resolve-Path $pdf).Path);type=application/pdf"
if ($LASTEXITCODE -ne 0) { throw "Upload failed: $raw" }
$answer = $raw | ConvertFrom-Json
$id = if ($answer.executionId) { $answer.executionId } else { $answer.execution.executionId }
Write-Host "Uploaded invoice-review.pdf; run $id. Waiting for the review..."
$run = Wait-Run $id @('AwaitingApproval', 'Succeeded', 'Rejected', 'Failed')
$review = $run.steps | Where-Object { $_.nodeId -eq 'review' } | Select-Object -First 1
Write-Host "Run status: $($run.status)$(if ($run.failureCode) { " ($($run.failureCode))" })"
if ($run.status -ne 'AwaitingApproval' -or $review.status -ne 'Waiting') { Write-Host 'The run did not reach the review (the model may have found every value).'; return }
Write-Host 'Values shown to the reviewer:'
$review.result.values.PSObject.Properties | ForEach-Object { Write-Host ("  {0,-14} {1}" -f $_.Name, $(if ($null -eq $_.Value) { '(not found)' } else { $_.Value })) }

$doc = & curl.exe -s -o NUL -w '%{http_code} %{content_type}' "$ApiUrl/api/v1/executions/$id/reviews/review/document" -H 'Authorization: Bearer dev:dev.operator'
Write-Host "The reviewer's document: HTTP $doc"

if ($null -eq $Total) {
    Write-Host "Review it yourself: open the run in Verso (Jobs -> $id), open the document, type the total, Approve values. Or run again with -Total 1250."
    return
}

# 3. Approve the review with the total, as a reviewer, and follow the run to the end.
$null = Invoke-Verso Post "/api/v1/executions/$id/reviews/review" @{ decision = 'approved'; values = @{ total = $Total }; comment = 'total typed from the PDF' } -User 'dev.operator'
$run = Wait-Run $id @('Succeeded', 'Rejected', 'Failed')
$review = $run.steps | Where-Object { $_.nodeId -eq 'review' } | Select-Object -First 1
$size = $run.steps | Where-Object { $_.nodeId -eq 'size' } | Select-Object -First 1
Write-Host ''
Write-Host "Run status: $($run.status)$(if ($run.failureCode) { " ($($run.failureCode))" })"
Write-Host "Corrected fields: $(@($review.result.changed) -join ', ')"
Write-Host "Large invoice? took: $($size.outputPort) (the corrected total reached the next step)"
