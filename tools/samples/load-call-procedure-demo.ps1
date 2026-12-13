<#
.SYNOPSIS
  Demo for the Call stored procedure step (ADR 0039). Creates a throwaway sample database with two stored procedures and a login that may only
  execute them, a Database connection to it with procedures and writes switched on, a template and a workflow
  (API submission -> Call stored procedure "Get account summary" -> Generate PDF -> Call stored procedure "Record the letter" -> Archive),
  then submits one account number and shows the run and the row the second procedure wrote. See docs/samples/call-procedure-demo.md.

.PARAMETER ApiUrl     Base URL of the API (Development sign-in only: uses the synthetic users dev.admin and dev.operator).
.PARAMETER Server     SQL Server instance for the sample database, reached by the Worker with a SQL login (mixed-mode authentication).
                      The connection form does not accept (localdb)\...: use a real instance such as localhost or localhost\SQLEXPRESS.
.PARAMETER Database   Name of the sample database (created if missing; only its sample objects are changed).
.PARAMETER AccountNo  The account number to submit: ACC-1001, ACC-1002 or ACC-1003 exist; any other takes the "Not found" output.
.PARAMETER NoSubmit   Only set up the database, connection, template and workflow; do not submit.

  Needs: you are allowed to create a database and a login on -Server (Windows sign-in); the API and Worker run this branch's build with the
  DatabaseConnectionAllowProcedures migration applied; a master key (Secrets:MasterKey) is set, or the API refuses to store the password.
  Synthetic data only. The login's password is generated here, sent once to the API (stored encrypted) and never printed.
#>
[CmdletBinding()]
param(
    [string] $ApiUrl = 'http://localhost:5122',
    [string] $Server = 'localhost',
    [string] $Database = 'VersoSample_Bank',
    [string] $AccountNo = 'ACC-1001',
    [switch] $NoSubmit
)

$ErrorActionPreference = 'Stop'
$fixtures = Join-Path $PSScriptRoot '..\..\tests\fixtures\call-procedure' | Resolve-Path
$login = 'verso_sp_demo'
$connectionKey = 'sample-bank'
if ($Database -notmatch '^[A-Za-z0-9_]{1,100}$') { throw 'Use letters, digits and _ only for -Database.' }

function Invoke-Verso([string] $Method, [string] $Path, $Body = $null, [string] $IfMatch = $null, [string] $User = 'dev.admin', [hashtable] $Extra = @{}) {
    $headers = @{ Authorization = "Bearer dev:$User" } + $Extra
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

function Invoke-Sql([string] $Sql, [string] $Catalog = 'master') {
    $connection = New-Object System.Data.SqlClient.SqlConnection "Server=$Server;Database=$Catalog;Integrated Security=True;TrustServerCertificate=True;Connect Timeout=10"
    $connection.Open()
    try {
        $command = $connection.CreateCommand()
        $command.CommandText = $Sql
        $table = New-Object System.Data.DataTable
        $table.Load($command.ExecuteReader())
        return , $table
    }
    finally { $connection.Dispose() }
}

# 1. The sample database: accounts, a letter log, two procedures, and a login that may execute only those two.
$mode = Invoke-Sql "SELECT CAST(SERVERPROPERTY('IsIntegratedSecurityOnly') AS int) AS winOnly"
if ($mode.Rows[0].winOnly -eq 1) { throw "$Server accepts Windows sign-in only. The Worker connects with a SQL login: switch the instance to mixed mode, or use another -Server." }

$null = Invoke-Sql "IF DB_ID(N'$Database') IS NULL CREATE DATABASE [$Database];"
$null = Invoke-Sql "IF SCHEMA_ID(N'bank') IS NULL EXEC(N'CREATE SCHEMA bank AUTHORIZATION dbo');" $Database
$null = Invoke-Sql @'
IF OBJECT_ID(N'bank.accounts') IS NULL
BEGIN
    CREATE TABLE bank.accounts (
        account_no   nvarchar(20)  NOT NULL PRIMARY KEY,
        holder_name  nvarchar(200) NOT NULL,
        account_type nvarchar(50)  NOT NULL,
        balance      decimal(18,2) NOT NULL,
        currency     char(3)       NOT NULL,
        opened_on    date          NOT NULL,
        branch       nvarchar(100) NOT NULL,
        status       nvarchar(20)  NOT NULL);
    INSERT bank.accounts VALUES
        (N'ACC-1001', N'Maria Example',        N'Current account', 12480.50, 'EUR', '2019-03-14', N'Nicosia Central (synthetic)', N'active'),
        (N'ACC-1002', N'Example Trading Ltd',  N'Business account', 98310.00, 'EUR', '2021-07-01', N'Limassol Marina (synthetic)', N'active'),
        (N'ACC-1003', N'Andreas Sample',       N'Savings account',    250.75, 'EUR', '2015-11-30', N'Larnaca Port (synthetic)',    N'dormant');
END;
IF OBJECT_ID(N'bank.letter_log') IS NULL
    CREATE TABLE bank.letter_log (
        account_no  nvarchar(20)  NOT NULL,
        letter_type nvarchar(100) NOT NULL,
        sent_at     datetime2     NOT NULL CONSTRAINT DF_letter_log_sent_at DEFAULT SYSUTCDATETIME(),
        CONSTRAINT PK_letter_log PRIMARY KEY (account_no, letter_type));
'@ $Database
$null = Invoke-Sql @'
CREATE OR ALTER PROCEDURE bank.GetAccountSummary @accountNo nvarchar(20)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT holder_name, account_type, balance, currency, opened_on, branch, status
    FROM bank.accounts
    WHERE account_no = @accountNo;
END
'@ $Database
$null = Invoke-Sql @'
CREATE OR ALTER PROCEDURE bank.RecordLetterSent @accountNo nvarchar(20), @letterType nvarchar(100)
AS
BEGIN
    SET NOCOUNT ON;
    -- Idempotent: a person's retry after an unknown outcome adds nothing if the row is already there.
    INSERT bank.letter_log (account_no, letter_type)
    SELECT @accountNo, @letterType
    WHERE NOT EXISTS (SELECT 1 FROM bank.letter_log WHERE account_no = @accountNo AND letter_type = @letterType);
END
'@ $Database

# A fresh password on every run (only hex digits after a fixed prefix, so nothing needs escaping).
$password = 'Vs!' + [guid]::NewGuid().ToString('N') + 'x9'
$null = Invoke-Sql "IF SUSER_ID(N'$login') IS NULL CREATE LOGIN [$login] WITH PASSWORD = N'$password', CHECK_POLICY = OFF, DEFAULT_DATABASE = [$Database]; ELSE ALTER LOGIN [$login] WITH PASSWORD = N'$password';"
$null = Invoke-Sql @"
IF USER_ID(N'$login') IS NULL CREATE USER [$login] FOR LOGIN [$login];
GRANT EXECUTE ON bank.GetAccountSummary TO [$login];
GRANT EXECUTE ON bank.RecordLetterSent TO [$login];
"@ $Database
Write-Host "Sample database '$Database' on $Server is ready; login '$login' may execute bank.GetAccountSummary and bank.RecordLetterSent, nothing else."

# 2. The Database connection, with stored procedures (and, for RecordLetterSent, writes) switched on.
$connectionBody = @{
    key = $connectionKey; provider = 'SqlServer'; name = 'Sample bank (procedures demo)'; server = $Server; port = 0; database = $Database; userName = $login
    encrypt = $true; trustServerCertificate = $true; timeoutSeconds = 15; password = $password; clearPassword = $false
    allowWrites = $true; allowProcedures = $true
}
$existing = @(Invoke-Verso Get '/api/v1/database-connections?includeInactive=true') | ForEach-Object { $_ } | Where-Object { $_.key -eq $connectionKey } | Select-Object -First 1
if ($existing) {
    $connectionBody.Remove('key'); $connectionBody.Remove('provider')
    $null = Invoke-Verso Put "/api/v1/database-connections/$($existing.id)" $connectionBody
    if (-not $existing.isActive) { $null = Invoke-Verso Post "/api/v1/database-connections/$($existing.id)/activate" }
    Write-Host "Updated Database connection '$connectionKey' (new password, procedures and writes on)."
}
else {
    $null = Invoke-Verso Post '/api/v1/database-connections' $connectionBody
    Write-Host "Created Database connection '$connectionKey' (procedures and writes on)."
}
$password = $null

# 3. The "Account summary" template.
$suffix = Get-Date -Format 'MMddHHmmss'
$template = Invoke-Verso Post '/api/v1/templates' @{ key = "ACCSUM-$suffix"; name = 'Account summary (procedure demo)' }
$null = Invoke-Verso Get "/api/v1/templates/$($template.id)/draft"
$templateBody = @{
    pageSettings = @{ size = 'A4'; orientation = 'portrait'; marginsMm = @{ top = 18; right = 16; bottom = 18; left = 16 } }
    layout       = (Get-Content -Raw -Encoding UTF8 (Join-Path $fixtures 'layout.json') | ConvertFrom-Json)
    dataSchema   = @{ type = 'object' }
    sampleData   = (Get-Content -Raw -Encoding UTF8 (Join-Path $fixtures 'sample-data.json') | ConvertFrom-Json)
}
$null = Invoke-Verso Put "/api/v1/templates/$($template.id)/draft" $templateBody $script:etag
$null = Invoke-Verso Post "/api/v1/templates/$($template.id)/draft/publish" $null $script:etag

# 4. The workflow. "Get account summary" only reads (rolled back, its row merged under "summary"); "Record the letter" changes data
#    (committed, never retried or repeated) and runs before Archive, so a letter is only logged for a PDF that was made.
$definition = @{
    nodes = @(
        @{ id = 'trigger'; type = 'api-trigger'; title = 'Account number submitted'; position = @{ x = 0; y = 120 }
           config = @{ path = '/hooks/account-summary'; auth = 'none' } },
        @{ id = 'summary'; type = 'call-procedure'; title = 'Get account summary'; position = @{ x = 280; y = 120 }
           config = @{ connection = $connectionKey; procedure = 'bank.GetAccountSummary'; effect = 'reads'; parameters = 'accountNo = account.number'
                       resultName = 'summary'; maxRows = 1; timeoutSeconds = 15 } },
        @{ id = 'pdf'; type = 'generate-pdf'; title = 'Account summary PDF'; position = @{ x = 560; y = 120 }
           config = @{ templateId = $template.id; templateVersion = 'latest-published'; fileName = '{{account.number}}-summary.pdf' } },
        @{ id = 'record'; type = 'call-procedure'; title = 'Record the letter'; position = @{ x = 840; y = 120 }
           config = @{ connection = $connectionKey; procedure = 'bank.RecordLetterSent'; effect = 'changes'
                       parameters = "accountNo = account.number`nletterType = letter.type"; timeoutSeconds = 15 } },
        @{ id = 'archive'; type = 'archive'; title = 'Archive'; position = @{ x = 1120; y = 120 }
           config = @{ folderPattern = 'account-summaries/{{account.number}}'; retention = '7y'
                       metadata = @(@{ key = 'Account'; value = '{{account.number}}' }, @{ key = 'Letter'; value = '{{letter.type}}' }) } }
    )
    edges = @(
        @{ id = 'e1'; source = 'trigger'; sourcePort = 'out'; target = 'summary'; targetPort = 'in' },
        @{ id = 'e2'; source = 'summary'; sourcePort = 'found'; target = 'pdf'; targetPort = 'in' },
        @{ id = 'e3'; source = 'pdf'; sourcePort = 'success'; target = 'record'; targetPort = 'in' },
        @{ id = 'e4'; source = 'record'; sourcePort = 'done'; target = 'archive'; targetPort = 'in' }
    )
}
$key = "call-procedure-demo-$suffix"
$workflow = Invoke-Verso Post '/api/v1/workflows' @{ key = $key; name = "Call stored procedure demo ($suffix)"; description = 'Sample: reads an account summary through a stored procedure, makes a PDF, records the letter through a second procedure' }
$null = Invoke-Verso Get "/api/v1/workflows/$($workflow.id)/draft"
$null = Invoke-Verso Put "/api/v1/workflows/$($workflow.id)/draft" @{ definition = $definition } $script:etag
$published = Invoke-Verso Post "/api/v1/workflows/$($workflow.id)/draft/publish" $null $script:etag
Write-Host "Published workflow '$key' (version $($published.versionNumber)); template $($template.id)."

if ($NoSubmit) { return }

# 5. Submit an account number (an Operator), wait for the Worker, show the steps and the letter log.
$data = @{ account = @{ number = $AccountNo }; letter = @{ type = 'Year-end summary 2026' } }
$run = Invoke-Verso Post "/api/v1/workflows/$key/executions" @{ data = $data } -User 'dev.operator' -Extra @{ 'Idempotency-Key' = [guid]::NewGuid().ToString() }
Write-Host "Submitted account $AccountNo; execution $($run.executionId)."

$status = $null
for ($i = 0; $i -lt 60; $i++) {
    Start-Sleep 1
    $status = Invoke-Verso Get "/api/v1/executions/$($run.executionId)" -User 'dev.operator'
    if ($status.status -in 'Succeeded', 'Rejected', 'Failed') { break }
}
Write-Host "Status: $($status.status) $($status.failureCode) $($status.failureMessage)"
$status.steps | Select-Object title, status, outputPort, error | Format-Table -AutoSize
$log = Invoke-Sql "SELECT account_no, letter_type, sent_at FROM bank.letter_log WHERE account_no = N'$($AccountNo.Replace("'", "''"))' ORDER BY sent_at" $Database
Write-Host "bank.letter_log rows for ${AccountNo}:"
$log | Format-Table -AutoSize
