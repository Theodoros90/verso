<#
.SYNOPSIS
  Demo for the Scheduled trigger (ADR 0026). Publishes a template and a workflow (Scheduled trigger -> Generate PDF "Scheduled report" -> Archive)
  into a running Verso API. The Worker then starts one run at each scheduled time. See docs/samples/scheduled-trigger-demo.md.

.PARAMETER ApiUrl       Base URL of the API (Development sign-in only: uses the synthetic user dev.admin).
.PARAMETER Cron         Five-field cron; default */2 * * * * (every two minutes).
.PARAMETER TimeZone     Time zone of the cron; default Europe/Nicosia.
.PARAMETER ReportType   Starting data copied into every run as reportType; default daily-heartbeat.
.PARAMETER WaitMinutes  After publishing, wait this long for the first run and show it (0 = don't wait); default 3.

  To stop the demo afterwards, deactivate the workflow on the Workflows page (the schedule stops with it).
#>
[CmdletBinding()]
param(
    [string] $ApiUrl = 'http://localhost:5122',
    [string] $Cron = '*/2 * * * *',
    [string] $TimeZone = 'Europe/Nicosia',
    [string] $ReportType = 'daily-heartbeat',
    [int] $WaitMinutes = 3
)

$ErrorActionPreference = 'Stop'
$fixtures = Join-Path $PSScriptRoot '..\..\tests\fixtures\scheduled-trigger' | Resolve-Path

function Invoke-Verso([string] $Method, [string] $Path, $Body = $null, [string] $IfMatch = $null) {
    $headers = @{ Authorization = 'Bearer dev:dev.admin' }
    if ($IfMatch) { $headers['If-Match'] = $IfMatch }
    $request = @{ Method = $Method; Uri = "$ApiUrl$Path"; Headers = $headers; ContentType = 'application/json'; UseBasicParsing = $true }
    # UTF-8 bytes: Windows PowerShell 5.1 would send a string body as Latin-1.
    if ($null -ne $Body) { $request.Body = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 50 -Compress)) }
    try { $response = Invoke-WebRequest @request }
    catch {
        $detail = if ($_.Exception.Response) { (New-Object IO.StreamReader $_.Exception.Response.GetResponseStream()).ReadToEnd() } else { $_.Exception.Message }
        throw "$Method $Path failed: $detail"
    }
    $script:etag = [string]($response.Headers['ETag'] | Select-Object -First 1)
    if ($response.Content) { return ($response.Content | ConvertFrom-Json) }
}

$suffix = Get-Date -Format 'MMddHHmmss'

# 1. The "Scheduled report" template.
$template = Invoke-Verso Post '/api/v1/templates' @{ key = "SCHED-$suffix"; name = 'Scheduled report (demo)' }
$null = Invoke-Verso Get "/api/v1/templates/$($template.id)/draft"
$templateBody = @{
    pageSettings = @{ size = 'A4'; orientation = 'portrait'; marginsMm = @{ top = 18; right = 16; bottom = 18; left = 16 } }
    layout       = (Get-Content -Raw -Encoding UTF8 (Join-Path $fixtures 'layout.json') | ConvertFrom-Json)
    dataSchema   = @{ type = 'object' }
    sampleData   = (Get-Content -Raw -Encoding UTF8 (Join-Path $fixtures 'sample-data.json') | ConvertFrom-Json)
}
$null = Invoke-Verso Put "/api/v1/templates/$($template.id)/draft" $templateBody $script:etag
$null = Invoke-Verso Post "/api/v1/templates/$($template.id)/draft/publish" $null $script:etag

# 2. The workflow: Scheduled trigger (switched on, with fixed starting data) -> Generate PDF -> Archive.
$text = (Get-Content -Raw -Encoding UTF8 (Join-Path $fixtures 'workflow.json')).
    Replace('__CRON__', $Cron).Replace('__TZ__', $TimeZone).Replace('__TEMPLATE_ID__', $template.id)
$definition = $text | ConvertFrom-Json
$definition.PSObject.Properties.Remove('_comment')
$trigger = $definition.nodes | Where-Object { $_.id -eq 'trigger' }
$trigger.config.data = (@{ reportType = $ReportType; branch = 'Nicosia HQ (synthetic)' } | ConvertTo-Json -Compress)

$key = "scheduled-demo-$suffix"
$workflow = Invoke-Verso Post '/api/v1/workflows' @{ key = $key; name = "Scheduled trigger demo ($suffix)"; description = 'Sample: the Worker starts a run at each scheduled time and archives a Scheduled report PDF' }
$null = Invoke-Verso Get "/api/v1/workflows/$($workflow.id)/draft"
$null = Invoke-Verso Put "/api/v1/workflows/$($workflow.id)/draft" @{ definition = $definition } $script:etag
$published = Invoke-Verso Post "/api/v1/workflows/$($workflow.id)/draft/publish" $null $script:etag
Write-Host "Published workflow '$key' (version $($published.versionNumber)) with schedule '$Cron' ($TimeZone)."
Write-Host 'The Worker picks it up within 15 seconds and starts a run at each scheduled time (missed times are not caught up).'
Write-Host "To stop it, deactivate '$key' on the Workflows page."

if ($WaitMinutes -le 0) { return }

# 3. Wait for the first run of this workflow.
Write-Host "Waiting up to $WaitMinutes minute(s) for the first scheduled run..."
$deadline = (Get-Date).AddMinutes($WaitMinutes)
$run = $null
while ((Get-Date) -lt $deadline) {
    $page = Invoke-Verso Get "/api/v1/executions?workflow=$key&pageSize=5"
    $run = @($page.items) | Select-Object -First 1
    if ($run -and $run.status -in 'Succeeded', 'Rejected', 'Failed') { break }
    Start-Sleep 5
}
if (-not $run) { Write-Host "No run within $WaitMinutes minute(s). Check the Worker log for ScheduledTriggerService and docs/samples/scheduled-trigger-demo.md."; return }
$detail = Invoke-Verso Get "/api/v1/executions/$($run.id)"
Write-Host "Run $($run.id): $($run.status), started by $($detail.submittedBy), run key $($detail.idempotencyKey)"
$data = Invoke-Verso Get "/api/v1/executions/$($run.id)/input"
Write-Host "Run data: $($data.data | ConvertTo-Json -Depth 10 -Compress)"
$detail.steps | Select-Object title, status, outputPort, error | Format-Table -AutoSize
