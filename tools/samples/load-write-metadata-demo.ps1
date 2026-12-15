<#
.SYNOPSIS
  Demo for the "Write metadata file" step (ADR 0046). Publishes an invoice template and a workflow (API submission -> Generate PDF ->
  Write metadata file -> Archive) into a running Verso API, submits the synthetic invoice and shows the run and the XML file the
  Worker wrote. See docs/samples/write-metadata-demo.md.

.PARAMETER ApiUrl    Base URL of the API (Development sign-in only: uses the synthetic users dev.admin and dev.operator).
.PARAMETER Location  The key of the local location the step writes to; it must exist in the Worker's FileOutput:Locations.
.PARAMETER Folder    The folder behind that location. Created here if missing (Verso never creates it), and used to show the file.
.PARAMETER NoSubmit  Only publish the template and workflow; do not submit.
#>
[CmdletBinding()]
param(
    [string] $ApiUrl = 'http://localhost:5122',
    [string] $Location = 'demo-metadata',
    [string] $Folder = (Join-Path ([IO.Path]::GetTempPath()) 'verso-metadata-demo'),
    [switch] $NoSubmit
)

$ErrorActionPreference = 'Stop'
$fixtures = Join-Path $PSScriptRoot '..\..\tests\fixtures\invoice' | Resolve-Path

function Invoke-Verso([string] $Method, [string] $Path, $Body = $null, [string] $IfMatch = $null, [string] $User = 'dev.admin', [hashtable] $Extra = @{}) {
    $headers = @{ Authorization = "Bearer dev:$User" } + $Extra
    if ($IfMatch) { $headers['If-Match'] = $IfMatch }
    $request = @{ Method = $Method; Uri = "$ApiUrl$Path"; Headers = $headers; ContentType = 'application/json'; UseBasicParsing = $true }
    # UTF-8 bytes: Windows PowerShell 5.1 would send a string body as Latin-1, and the layout has non-ASCII text.
    if ($null -ne $Body) { $request.Body = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 50 -Compress)) }
    try { $response = Invoke-WebRequest @request }
    catch {
        $detail = if ($_.Exception.Response) { (New-Object IO.StreamReader $_.Exception.Response.GetResponseStream()).ReadToEnd() } else { $_.Exception.Message }
        throw "$Method $Path failed: $detail"
    }
    $script:etag = [string]($response.Headers['ETag'] | Select-Object -First 1)
    if ($response.Content) { return ($response.Content | ConvertFrom-Json) }
}

# The folder behind the location: Verso never creates it, so make it here.
New-Item -ItemType Directory -Force -Path $Folder | Out-Null
$config = @{ FileOutput = @{ Locations = @{ $Location = @{ Name = 'Demo metadata folder'; Path = $Folder } } } } | ConvertTo-Json -Depth 5
Write-Host "The Worker needs this setting (src/Verso.Worker/appsettings.Development.json), then a restart:`n$config`n"

$suffix = Get-Date -Format 'MMddHHmmss'

# 1. A template with a published version.
$template = Invoke-Verso Post '/api/v1/templates' @{ key = "DEMO-META-$suffix"; name = 'Demo invoice (metadata)' }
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

# 2. API submission -> Generate PDF -> Write metadata file -> Archive.
$xml = @'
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
'@
$definition = @{
    nodes = @(
        @{ id = 'trigger'; type = 'api-trigger'; title = 'API submission'; position = @{ x = 0; y = 80 }
           config = @{ path = '/hooks/demo-metadata'; auth = 'none' } },
        @{ id = 'pdf'; type = 'generate-pdf'; title = 'Invoice PDF'; position = @{ x = 260; y = 80 }
           config = @{ templateId = $template.id; templateVersion = 'latest-published'; fileName = '{{invoice.number}}.pdf' } },
        @{ id = 'meta'; type = 'write-metadata'; title = 'Write metadata file'; position = @{ x = 520; y = 80 }
           config = @{ target = 'folder'; connection = ''; location = $Location; folder = ''; fileName = '{{invoice.number}}.xml'; ifExists = 'overwrite'; xml = $xml } },
        @{ id = 'archive'; type = 'archive'; title = 'Archive'; position = @{ x = 780; y = 80 }
           config = @{ folderPattern = 'demo/{{customer.name}}'; retention = '7y'
                       metadata = @(@{ key = 'Invoice'; value = '{{invoice.number}}' }, @{ key = 'Customer'; value = '{{customer.name}}' }) } }
    )
    edges = @(
        @{ id = 'e1'; source = 'trigger'; sourcePort = 'out'; target = 'pdf'; targetPort = 'in' },
        @{ id = 'e2'; source = 'pdf'; sourcePort = 'success'; target = 'meta'; targetPort = 'in' },
        @{ id = 'e3'; source = 'meta'; sourcePort = 'written'; target = 'archive'; targetPort = 'in' }
    )
}
$key = "write-metadata-demo-$suffix"
$workflow = Invoke-Verso Post '/api/v1/workflows' @{ key = $key; name = 'Write metadata file demo'; description = 'Demo: an invoice PDF is made and an XML control file is written to a local folder' }
$null = Invoke-Verso Get "/api/v1/workflows/$($workflow.id)/draft"
$null = Invoke-Verso Put "/api/v1/workflows/$($workflow.id)/draft" @{ definition = $definition } $script:etag
$published = Invoke-Verso Post "/api/v1/workflows/$($workflow.id)/draft/publish" $null $script:etag
Write-Host "Published workflow '$key' (version $($published.versionNumber)); template $($template.id)."

if ($NoSubmit) { return }

# 3. Submit the synthetic invoice (an Operator), then wait for the Worker.
$data = Get-Content -Raw -Encoding UTF8 (Join-Path $fixtures 'sample.json') | ConvertFrom-Json
$data.PSObject.Properties.Remove('_comment')
$run = Invoke-Verso Post "/api/v1/workflows/$key/executions" @{ data = $data } -User 'dev.operator' -Extra @{ 'Idempotency-Key' = [guid]::NewGuid().ToString() }
Write-Host "Submitted sample.json; execution $($run.executionId)."

$status = $null
for ($i = 0; $i -lt 30; $i++) {
    Start-Sleep 1
    $status = Invoke-Verso Get "/api/v1/executions/$($run.executionId)" -User 'dev.operator'
    if ($status.status -in 'Succeeded', 'Rejected', 'Failed') { break }
}
Write-Host "Status: $($status.status)"
$status | ConvertTo-Json -Depth 6

$written = Join-Path $Folder 'INV-2026-003901.xml'
if (Test-Path $written) { Write-Host "`n$written`n"; Get-Content -Raw -Encoding UTF8 $written }
else { Write-Host "`nNo file at $written. If the run failed with file.location_unknown, add the setting above to the Worker and restart it." }
