<#
.SYNOPSIS
  Demo for the Email inbox step (ADR 0024). Creates a mailbox connection (or reuses one), runs Test connection, then publishes a template and a
  workflow (Email inbox -> Generate PDF "Email received" -> Archive) into a running Verso API. See docs/samples/email-inbox-demo.md.
  Only unread emails whose subject contains -SubjectContains (default VERSO-DEMO) are read, so the rest of the mailbox is left alone.

.PARAMETER ApiUrl          Base URL of the API (Development sign-in only: uses the synthetic user dev.admin).
.PARAMETER Connection      Key of an existing mailbox connection to reuse. When given, no connection is created and no secret is asked for.
.PARAMETER Provider        imap (default), pop3, microsoft-365 or gmail, for a new connection.
.PARAMETER Address         The mailbox that is read, for a new connection.
.PARAMETER Server          IMAP / POP3 host, for example imap.gmail.com or outlook.office365.com.
.PARAMETER Port            IMAP / POP3 port; 0 uses the default (993 / 995).
.PARAMETER Security        tls (default) or starttls.
.PARAMETER UserName        IMAP / POP3 login; defaults to -Address.
.PARAMETER TenantId        Microsoft 365 directory (tenant) id.
.PARAMETER ClientId        Microsoft 365 application (client) id.
.PARAMETER SecretFile      Gmail: path to the service-account key file (JSON).
.PARAMETER Folder          Folder (Gmail: label) to read; default Inbox.
.PARAMETER SubjectContains Only emails whose subject contains this are read; default VERSO-DEMO.
.PARAMETER ProcessedFolder Where read emails are moved; default "Verso processed" (created when missing).
.PARAMETER WaitMinutes     After publishing, wait this long for a run of the workflow and show it (0 = don't wait); default 0.

  The password or client secret is never a parameter (it would land in your command history): it is read from the environment variable
  VERSO_MAILBOX_SECRET, or asked for without echo. It is sent once to the API, which stores it encrypted, and is not written anywhere else.
#>
[CmdletBinding()]
param(
    [string] $ApiUrl = 'http://localhost:5122',
    [string] $Connection,
    [ValidateSet('imap', 'pop3', 'microsoft-365', 'gmail')] [string] $Provider = 'imap',
    [string] $Address,
    [string] $Server,
    [int] $Port = 0,
    [ValidateSet('tls', 'starttls')] [string] $Security = 'tls',
    [string] $UserName,
    [string] $TenantId,
    [string] $ClientId,
    [string] $SecretFile,
    [string] $Folder = 'Inbox',
    [string] $SubjectContains = 'VERSO-DEMO',
    [string] $ProcessedFolder = 'Verso processed',
    [int] $WaitMinutes = 0
)

$ErrorActionPreference = 'Stop'
$fixtures = Join-Path $PSScriptRoot '..\..\tests\fixtures\email-inbox' | Resolve-Path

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

# 1. The mailbox connection: reuse one, or create one with reading switched on, then test it.
if (-not $Connection) {
    if (-not $Address) { throw 'Give -Address (the mailbox to read), or -Connection with the key of an existing mailbox connection.' }
    if ($Provider -eq 'gmail') {
        if (-not $SecretFile) { throw 'Gmail needs -SecretFile, the path to the service-account key (JSON).' }
        $secret = Get-Content -Raw -Encoding UTF8 $SecretFile
    }
    elseif ($env:VERSO_MAILBOX_SECRET) {
        $secret = $env:VERSO_MAILBOX_SECRET
    }
    else {
        $secure = Read-Host -AsSecureString ($(if ($Provider -eq 'microsoft-365') { 'Client secret' } else { "Password (app password) for $Address" }))
        $secret = [Runtime.InteropServices.Marshal]::PtrToStringBSTR([Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure))
    }

    $Connection = "demo-inbox-$suffix"
    $body = @{
        key = $Connection; provider = $Provider; name = "Demo inbox ($suffix)"; address = $Address; server = $Server; port = $Port; security = $Security
        userName = $(if ($UserName) { $UserName } else { $Address }); tenantId = $TenantId; clientId = $ClientId; timeoutSeconds = 30
        secret = $secret; allowReading = $true
    }
    $created = Invoke-Verso Post '/api/v1/mailbox-connections' $body
    $secret = $null; $body = $null
    Write-Host "Created mailbox connection '$Connection' ($Provider, reading switched on)."

    $test = Invoke-Verso Post "/api/v1/mailbox-connections/$($created.id)/tests"
    for ($i = 0; $i -lt 60 -and $test.status -in 'Queued', 'Running'; $i++) {
        Start-Sleep 1
        $test = Invoke-Verso Get "/api/v1/mailbox-connections/tests/$($test.id)"
    }
    if ($test.status -ne 'Succeeded') {
        throw "Test connection did not succeed: $($test.status) $($test.code) $($test.message). Fix the connection in Configuration, Connections (Configure), then run this script again with -Connection $Connection."
    }
    Write-Host "Test connection: signed in, $($test.folderCount) folder(s)."
}
else {
    $option = @(Invoke-Verso Get '/api/v1/mailbox-connection-options') | Where-Object { $_.key -eq $Connection }
    if (-not $option) { throw "No active mailbox connection with the key '$Connection'." }
    if (-not $option.allowsReading) { Write-Warning "Reading is switched off for '$Connection': switch it on in Configuration, Connections, or the Worker will not read the mailbox." }
}

# 2. The "Email received" template.
$template = Invoke-Verso Post '/api/v1/templates' @{ key = "EMAIL-$suffix"; name = 'Email received (demo)' }
$null = Invoke-Verso Get "/api/v1/templates/$($template.id)/draft"
$templateBody = @{
    pageSettings = @{ size = 'A4'; orientation = 'portrait'; marginsMm = @{ top = 18; right = 16; bottom = 18; left = 16 } }
    layout       = (Get-Content -Raw -Encoding UTF8 (Join-Path $fixtures 'layout.json') | ConvertFrom-Json)
    dataSchema   = @{ type = 'object' }
    sampleData   = (Get-Content -Raw -Encoding UTF8 (Join-Path $fixtures 'sample-data.json') | ConvertFrom-Json)
}
$null = Invoke-Verso Put "/api/v1/templates/$($template.id)/draft" $templateBody $script:etag
$null = Invoke-Verso Post "/api/v1/templates/$($template.id)/draft/publish" $null $script:etag

# 3. The workflow: Email inbox -> Generate PDF -> Archive.
$text = (Get-Content -Raw -Encoding UTF8 (Join-Path $fixtures 'workflow.json')).
    Replace('__CONNECTION__', $Connection).Replace('__SUBJECT__', $SubjectContains).Replace('__FOLDER__', $Folder).
    Replace('__PROCESSED__', $ProcessedFolder).Replace('__TEMPLATE_ID__', $template.id)
$definition = $text | ConvertFrom-Json
$definition.PSObject.Properties.Remove('_comment')
$key = "email-inbox-demo-$suffix"
$workflow = Invoke-Verso Post '/api/v1/workflows' @{ key = $key; name = "Email inbox demo ($suffix)"; description = 'Sample: each new email whose subject contains the demo word becomes an archived Email received PDF' }
$null = Invoke-Verso Get "/api/v1/workflows/$($workflow.id)/draft"
$null = Invoke-Verso Put "/api/v1/workflows/$($workflow.id)/draft" @{ definition = $definition } $script:etag
$published = Invoke-Verso Post "/api/v1/workflows/$($workflow.id)/draft/publish" $null $script:etag
Write-Host "Published workflow '$key' (version $($published.versionNumber)) reading folder '$Folder' of connection '$Connection'."
Write-Host ''
Write-Host "Next: send an email to the mailbox with '$SubjectContains' in the subject and attach tests\fixtures\email-inbox\invoice-demo.pdf."
Write-Host "Within about a minute the Worker starts a run; the email is moved to '$ProcessedFolder'."

if ($WaitMinutes -le 0) { return }

# 4. Optionally wait for the first run of this workflow.
$deadline = (Get-Date).AddMinutes($WaitMinutes)
$run = $null
while ((Get-Date) -lt $deadline) {
    $page = Invoke-Verso Get "/api/v1/executions?workflow=$key&pageSize=5"
    $run = @($page.items) | Select-Object -First 1
    if ($run -and $run.status -in 'Succeeded', 'Rejected', 'Failed') { break }
    Start-Sleep 5
}
if (-not $run) { Write-Host "No run within $WaitMinutes minute(s). Check .worker.log for a 'mailbox.' code and docs/samples/email-inbox-demo.md."; return }
Write-Host "Run $($run.id): $($run.status)"
(Invoke-Verso Get "/api/v1/executions/$($run.id)").steps | Select-Object title, status, outputPort, error | Format-Table -AutoSize
