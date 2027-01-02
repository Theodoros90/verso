# Verso runbook

How to set up, deploy, run and recover Verso. Part A gets a developer from a clean Windows machine to a passing CI run; part B installs it on servers; part C is day-to-day operation. All data is synthetic in the MVP; nothing here connects to bank systems.

Reference: [setup.md](setup.md) has more detail per step, [api.md](api.md) the API contract, and the [plan](plan/2026-11-09-verso-mvp-plan.md) the design.

---

## Part A. Developer machine

### A1. Install

| Tool | Version | Check |
|---|---|---|
| .NET SDK | 10.0.x | `dotnet --list-sdks` |
| Node.js | 22 LTS, **22.22 or later** | `node --version` |
| SQL Server LocalDB | ships with Visual Studio or SQL Server Express (or any local SQL Server) | `sqllocaldb info MSSQLLocalDB` |
| Git | any | `git --version` |

### A2. Get the code and build

```powershell
git clone <repository url> verso; cd verso
dotnet tool restore
dotnet build Verso.slnx
powershell -ExecutionPolicy Bypass -File src/Verso.Worker/bin/Debug/net10.0/playwright.ps1 install --only-shell chromium   # Chromium for PDFs and E2E, once
cd src/verso-web; npm ci; cd ../..
```

### A3. Database

```powershell
dotnet tool run dotnet-ef database update --project src/Verso.Infrastructure --startup-project src/Verso.Api
```

This creates `Verso_Dev` on `(localdb)\MSSQLLocalDB` (connection string in `src/Verso.Api/appsettings.Development.json`, Windows authentication, no secret). Migrations run only by this command, never at startup.

### A4. Run

Three terminals:

```powershell
dotnet run --project src/Verso.Api        # http://localhost:5122
dotnet run --project src/Verso.Worker     # background jobs, Chromium
cd src/verso-web; npm run dev             # http://localhost:5180
```

Open http://localhost:5180. **Development sign-in** lists synthetic users, one per role (plus one without access): pick **Alex Admin** to do everything, or a role to see what it allows. This sign-in exists only when the API runs in the Development environment; anywhere else the API refuses to start with it.

### A5. The MVP in five minutes

1. Template designer → **New template** → Data model → **Import** `tests/fixtures/invoice/sample.json` → click fields to add them → **Save draft** → **Publish**.
2. Workflow designer → **New workflow** (key `invoice-standard`) → add Validate data, Generate PDF, Archive from the palette → connect each step's output to the next step's input → in Generate PDF choose the template → **Save draft** → **Publish**.
3. Submit synthetic data (an Operator or Admin token; in Development the token is `dev:<user id>`):

   ```powershell
   $body = @{ data = (Get-Content tests/fixtures/invoice/sample.json -Raw | ConvertFrom-Json) } | ConvertTo-Json -Depth 20
   Invoke-RestMethod -Method Post http://localhost:5122/api/v1/workflows/invoice-standard/executions `
     -Headers @{ Authorization = "Bearer dev:dev.operator"; "Idempotency-Key" = [guid]::NewGuid().ToString() } `
     -ContentType application/json -Body $body
   ```

4. **Executions** shows the run live; open it to download the PDF. Submit `tests/fixtures/invoice/broken.json` to see a Rejected run with its failed rules. **Archive** searches documents; **Audit trail** shows who did what.

### A6. Verify everything (what CI runs)

```powershell
powershell -ExecutionPolicy Bypass -File tools/ci.ps1            # add -NoInstall to keep node_modules (e.g. while `npm run dev` runs)
```

About 5 minutes. It builds, runs the frontend checks, the backend unit, API, PDF and browser E2E tests (the 7 MVP steps against real API and Worker processes), and checks packages for known vulnerabilities. It ends with `CI passed.` Test databases are named `Verso_Test_*`, and each is dropped when its tests finish.

---

## Part B. Servers (Windows Server)

Verso is two processes sharing one SQL Server database: **Verso.Api** (IIS) and **Verso.Worker** (Windows service), plus the SPA as static files. They never call each other.

### B1. Prerequisites

- **SQL Server 2022**, one database (for example `Verso`), with backups (C3).
- **API host:** IIS with the **ASP.NET Core 10 Hosting Bundle**. To serve the SPA from the same site, also URL Rewrite and Application Request Routing, with WebSockets enabled (the live updates use them).
- **Worker host:** the .NET 10 runtime, and Chromium from the offline bundle (B5). For OCR of scanned documents (B8k): the Visual C++ redistributable (Visual Studio 2026 build, x64) and the OCR language data from the offline bundle. The API and Worker may share a server.
- **Document folder** (`Documents:RootPath`): a local or network folder. The Worker's account writes to it, the API's account only reads it, and nobody else has access.
- Two service accounts (for example gMSAs): one for the API app pool, one for the Worker service.

### B2. Database

1. Create the database, then apply the migrations as the deploy identity (a DBA account, not the applications). Either run the command below from a build machine with network access, or generate an idempotent script with `dotnet tool run dotnet-ef migrations script --idempotent --project src/Verso.Infrastructure --startup-project src/Verso.Api -o verso.sql` and hand it to the DBA:

   ```powershell
   $env:ConnectionStrings__Verso = "Server=<sql>;Database=Verso;Integrated Security=True;TrustServerCertificate=False"
   dotnet tool run dotnet-ef database update --project src/Verso.Infrastructure --startup-project src/Verso.Api
   ```

2. Run [`tools/db/least-privilege.sql`](../tools/db/least-privilege.sql) (idempotent; again after every upgrade), then map the accounts:

   ```sql
   CREATE USER [CORP\svc-verso-api]    FOR LOGIN [CORP\svc-verso-api];    ALTER ROLE verso_api    ADD MEMBER [CORP\svc-verso-api];
   CREATE USER [CORP\svc-verso-worker] FOR LOGIN [CORP\svc-verso-worker]; ALTER ROLE verso_worker ADD MEMBER [CORP\svc-verso-worker];
   ```

   The roles grant only what each process needs. Audit entries and archive records are insert/select only, nothing in templates, workflows, executions or documents can be deleted, and neither role can change the schema. A test runs the whole flow under these roles and checks the refusals. There are two exceptions: the API may run the procedures `workflows.DeleteNeverRunWorkflow`, which deletes a deactivated workflow that never ran ([ADR 0057](adr/0057-delete-never-run-workflows.md)), and `templates.DeleteUnusedTemplate`, which deletes a template no workflow names and no run or document used ([ADR 0058](adr/0058-delete-unused-templates.md)). They work through ownership chaining, so the deploy identity must leave every schema and the procedures owned by `dbo`.

### B3. Entra ID (by the bank's identity team)

1. **API app registration:** expose an API with the scope `access_as_user` (the Application ID URI defaults to `api://<api client id>`). Define the app roles `Verso.Viewer`, `Verso.Operator`, `Verso.TemplateAuthor`, `Verso.WorkflowAuthor`, `Verso.Auditor` and `Verso.Admin`.
2. **SPA app registration:** platform "Single-page application", redirect URI = the SPA's URL (for example `https://verso.bank.example/`). Add an API permission to the API's `access_as_user` and grant admin consent.
3. Under Enterprise applications → Verso API → Users and groups, **assign security groups to the app roles**. App roles avoid the group-overage problem; raw group claims also work through `Auth:RoleMap` (B4).

What each role may do is in [api.md](api.md#roles) (the endpoint × role matrix, tested automatically).

### B4. Configure and install the API (IIS)

Publish with `dotnet publish src/Verso.Api -c Release -o <folder>`, create an IIS site and app pool (No Managed Code, identity `svc-verso-api`), and set the configuration with environment variables on the app pool or an `appsettings.Production.json` next to the dll. Never commit it with secrets.

| Setting | Value |
|---|---|
| `ConnectionStrings__Verso` | `Server=<sql>;Database=Verso;Integrated Security=True;Encrypt=True` (Windows authentication, no password) |
| `Auth__Mode` | `Entra` (the default; `Development` is refused outside Development) |
| `Auth__Entra__TenantId` / `Auth__Entra__ApiClientId` | the tenant id and the **API** registration's client id (startup fails without them) |
| `Auth__Entra__SpaClientId` / `Auth__Entra__Scope` | the **SPA** registration's client id; `api://<api client id>/access_as_user` |
| `Auth__RoleMap__<group object id>` | optional, for example `Operator`, when groups (not app roles) carry the roles |
| `Documents__RootPath` | the document folder (read-only for this account) |
| `Cors__AllowedOrigins__0` | only if the SPA is served from another origin |
| `Limits__SubmissionsPerMinute` | per-user submission limit (default 120); `Limits__MaxRequestBodyBytes` (default 2 MB) |
| `Limits__MaxWaitSeconds` / `Limits__MaxWaitingRequests` / `Limits__MaxWaitingRequestsPerUser` / `Limits__ReturnedDocumentHours` | answering a submission with its document (defaults 30, 50, 10, 24); see B9d |
| `Limits__MaxUploadBytes` / `Limits__UploadsPerMinute` | largest uploaded file (default 26214400 = 25 MB) and per-user upload limit (default 30); see B10 |

The API never runs Chromium, and the OpenAPI document isn't served outside Development and Testing.

**SPA:** run `npm ci; npm run build` in `src/verso-web` and copy `dist/` to the site's root. Rewrite `/api/*` and `/hubs/*` to the API (ARR reverse proxy, WebSockets on), and send every other unknown path to `index.html` (client-side routes). Alternatively, host the SPA on its own origin and set `Cors__AllowedOrigins`.

### B5. Chromium (offline bundle) and the Worker service

1. On a machine with internet access, build the same Worker version and download Chromium into a dedicated folder ([setup.md](setup.md#2-chromium-pdf-printing-worker-only)):

   ```powershell
   $env:PLAYWRIGHT_BROWSERS_PATH = "C:\verso-browsers"
   powershell -ExecutionPolicy Bypass -File src/Verso.Worker/bin/Release/net10.0/playwright.ps1 install --only-shell chromium
   Compress-Archive C:\verso-browsers\* verso-chromium-1248.zip
   ```

2. On the server, extract it to, for example, `D:\Verso\browsers`, and give the Worker's account read access.
3. Publish (`dotnet publish src/Verso.Worker -c Release -o D:\Verso\worker`), put the configuration in `D:\Verso\worker\appsettings.Production.json` (or service environment variables): `ConnectionStrings:Verso`, `Documents:RootPath` (write access), and the machine environment variable `PLAYWRIGHT_BROWSERS_PATH=D:\Verso\browsers`. Then create the service:

   ```powershell
   sc.exe create "Verso Worker" binPath= "D:\Verso\worker\Verso.Worker.exe" obj= "CORP\svc-verso-worker$" start= delayed-auto
   sc.exe failure "Verso Worker" reset= 86400 actions= restart/60000/restart/60000/restart/300000
   sc.exe start "Verso Worker"
   ```

   As a service it logs to the console sinks and to the Windows Event Log (source "Verso.Worker", warnings and errors). At start it logs `Chromium 156.0.8078.4 started for PDF printing`. Several Workers may run against one database; Hangfire and the execution locks share the work.

### B6. Smoke test after a deployment

1. `GET /api/health` returns `Healthy` with `pendingMigrations: 0`.
2. Sign in as a test user with Verso.Admin: the top bar shows **API healthy**.
3. Submit `tests/fixtures/invoice/sample.json` to a published test workflow: **Succeeded** within seconds, and the download matches its SHA-256 (the API checks it).
4. The Audit trail shows the submission and the download.

### B7. Folder input

The `folder-input` step ([ADR 0001](adr/0001-folder-input.md)) makes the **Worker** read files from folders and move them afterwards. **Workflow authors type the folder paths in the step** (source, processed, failed), as the Worker's server sees them. There is no approval step: the safety lies in what the Worker's own account can reach, in the audit trail (each new path is recorded with who typed it, `FolderPathRegistered`), and optionally in `AllowedRoots` (step 2). Named locations (step 4) are optional; they remain for older workflows.

1. **Create the folders** on a local disk or a file server, for example `\\fileserver\verso\ap-inbound` (where senders drop files) and `\\fileserver\verso\ap-results` (processed and failed files). Never use a drive or share root.
2. **Grant the Worker's service account** (for example the gMSA `CORP\svc-verso-worker$`) **Modify** on source folders: Verso moves each file out of the source folder while it works on it (into a hidden `.verso-inflight` folder inside the **processed** folder), so read-only isn't enough. Grant **Modify** on output folders too: it creates subfolders and files. On a share, grant both share and NTFS permissions. The API's account needs no access. No passwords are stored anywhere in Verso: the Worker uses its own identity. On **Linux**, mount the share with the OS (for example in `/etc/fstab`, with a root-only credentials file) and type the mount path, for example `/mnt/verso/ap-inbound`. Typed paths work for any folder that account can reach, so grant it only the folders Verso should use.
3. **Recommended: limit where typed paths may point.** Set `FolderInput:AllowedRoots` on every Worker, for example:

   ```json
   "FolderInput": {
     "AllowedRoots": [ "\\\\fileserver\\verso", "D:\\Verso" ]
   }
   ```

   Typed paths must then lie inside one of those folders; anything else is reported as a scan error ("isn't inside a folder this server allows…"). Locations in the Worker's own configuration (step 4) are not limited by it. Without `AllowedRoots`, any folder the Worker's account can reach can be typed.
4. **Optional: named locations in the Worker's configuration** (`appsettings.Production.json` or service environment variables). Keys are 2–64 lower-case letters, digits and `-`. Older workflows that chose an approved location keep using them, and they can be selected by `location` in access tests:

   ```json
   "FolderInput": {
     "Locations": {
       "ap-inbound": { "Name": "AP inbound (file server)", "Path": "\\\\fileserver\\verso\\ap-inbound", "Input": true },
       "ap-results": { "Name": "AP results (file server)", "Path": "\\\\fileserver\\verso\\ap-results", "Output": true }
     }
   }
   ```

   Optional: `PollInterval` (default `00:00:15`), `SettleTime` (`00:00:10`), `MaxFileBytes` (1048576). **Every Worker must have the same configuration**, because a file may be handled by any Worker. Restart the Worker after changing it.
5. **In the workflow designer**, type the three paths on the Folder input step and press **Test access**. The Worker checks each folder as its own account and shows the account it used. Publishing records the typed paths so the Worker can resolve them (also after restarts and newer workflow versions); each new path is audited.
6. **Tell senders the handoff rule:** write the file under a temporary name (for example `inv-1.json.tmp`) and rename it when complete. Leave `.verso-inflight` alone.

### B8. Send email

The `send-email` step ([ADR 0006](adr/0006-send-email.md)) makes the **Worker** send mail through the bank's SMTP relay. Only the Worker needs this; the API never sends mail. Without it, a workflow can still be designed and published, but a run reaching a Send email step fails with `email.not_configured`.

1. **Ask the mail team for a relay** that accepts the Worker server (by IP or by an authenticated account), supports TLS on the port (usually 587), and allows the `From` address.
2. **Configure the Worker** (`appsettings.Production.json` or service environment variables):

   ```json
   "Email": {
     "Host": "smtp.bank.example",
     "Port": 587,
     "EnableSsl": true,
     "UserName": "svc-verso-mail",
     "From": "no-reply@bank.example",
     "FromName": "Verso",
     "AllowedRecipientDomains": [ "bank.example" ]
   }
   ```

   Set the password only as the environment variable `Email__Password` on the service (never in a file in the repository). Leave `UserName` empty for a relay that trusts the server's IP.
3. **Recommended: set `AllowedRecipientDomains`.** When it is not empty, a message with any recipient outside those domains is refused (`email.recipient_not_allowed`). Start with internal domains and test with a mail catcher outside production.
4. **Every Worker needs the same settings**, because any Worker may run a step. Restart the Worker after changing them.
5. **Check:** run a workflow with a Send email step to an internal address and look for the message; the step result in the execution history shows the message id (not the address).
6. **Limits:** delivery is at-least-once (a duplicate is possible after a Worker stop or relay timeout); bounces are not tracked; attachments up to 10 MB. With **HTML email as the message, with the document attached** ([ADR 0077](adr/0077-html-email-with-attachment.md)) check one message in the bank's own mail program before going live: Verso's tests stop at the SMTP message.
   - **Email templates** ([ADR 0079](adr/0079-email-templates.md)): apply the migration `TemplateKind` first (one new column; every existing template becomes a document template). Template authors design the message under Templates, New template, Kind **Email**; a workflow uses it in Generate HTML email, **An email template**, and Send email can take its subject from it (**Subject from**, **The HTML email**). With the version *latest published*, publishing the template changes the emails of every workflow that uses it from their next run on; name a version number in a workflow that must not change.
   - **Before customers get a designed email,** send one with a logo, a table and a button through the bank's relay to Outlook for Windows, Outlook on the web, Gmail and a phone, in light and dark mode. Mail programs show the same HTML differently, and Verso's tests don't cover that.
   - An HTML email sent by another system (from a folder, SFTP or an API) has its pictures inside the file, where many mail programs don't show them. Only Send email turns them into inline parts.
7. **More than one relay** ([ADR 0006 addendum 1](adr/0006-send-email.md)). The settings above are the relay named `default`, used by every Send email step that names none, so existing workflows keep working. To add others, give each a key (lower-case letters, digits and hyphens) under `Email:Relays`, with the same fields as above:

   ```json
   "Email": {
     "Host": "smtp.bank.example", "From": "no-reply@bank.example",
     "Relays": {
       "statements": { "Host": "smtp-statements.bank.example", "UserName": "svc-verso-stmt", "From": "statements@bank.example", "AllowedRecipientDomains": [ "customers.example" ] },
       "internal":   { "Host": "smtp.bank.example", "From": "verso-internal@bank.example", "AllowedRecipientDomains": [ "bank.example" ] }
     }
   }
   ```

   - Each relay has its own `AllowedRecipientDomains`, sender and credentials. Passwords only as environment variables: `Email__Relays__statements__Password`.
   - Workflow authors type the key in the step's **Email relay** setting (empty means `default`). A key that is not configured ends the run **Failed** with `email.relay_unknown`; a relay without `Host` or `From` fails with `email.not_configured`. Neither is retried.
   - **Keys must match on every server and Worker**, and across test and production, because the workflow stores the key, not the host. Restart the Worker after adding a relay.
   - The step result in the execution history shows the relay key.

8. **Relays managed in the app, and the master key** ([ADR 0015](adr/0015-email-relays-in-the-app.md)). An administrator can add relays and type their passwords in **Configuration, Connections, Email relays**; the API stores them in `mail.EmailRelays` and the password encrypted. This needs a **master key** that is **not** in the database:
   1. Make a key once: `[Convert]::ToBase64String([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(32))` (PowerShell).
   2. Set it as the environment variable `Secrets__MasterKey` (or in the bank's secret store) for the **API and every Worker**: the same value everywhere. Restart them.
   3. Keep a sealed copy. **If the key is lost, the stored passwords can't be read and must be typed again.** Changing it has the same effect. Never put it in the repository, a ticket or a chat.
   - Without a master key the API refuses to save a password ("Secrets:MasterKey"), but a relay without a password still works. A Worker with a missing or different key fails the step with `email.password_unreadable` (not retried).
   - Apply the migration first: `dotnet tool run dotnet-ef database update --project src/Verso.Infrastructure --startup-project src/Verso.Api` (creates `mail.EmailRelays`); on a locked-down database also run `tools/db/least-privilege.sql` again (the API can write the `mail` schema, the Worker only read it; nothing can delete a relay).
   - **Test connection:** in Configure, type a synthetic address and press Test connection: the Worker sends one short message through the saved settings and the dialog shows `Succeeded` or the error code. It needs the Worker running (otherwise "The Worker has not run the test yet"). Workflow authors choose the connection in the Send email step from a dropdown.
   - **Protect PDF** ([ADR 0056](adr/0056-protect-pdf.md)): the passwords it generates are derived from `Secrets:MasterKey` (nothing is stored), so the key must be set and identical on the API and every Worker; without it the step fails with `protect.no_master_key`. Rotating the key does not touch documents already sent, but a run waiting between a Protect PDF step and the message that carries its password fails with `protect.restore` when it resumes (otherwise it would send a password that no longer opens the file).
   - A relay in the app wins over one with the same key under `Email:Relays`; configuration-only setups keep working unchanged. Deactivating a relay in the app makes steps that name it fail with `email.relay_unknown`.
   - Gmail needs an *app password* (2-step verification on); Microsoft 365 often requires OAuth, which Verso does not support. Use synthetic recipients while testing.

### B8b. Database connections (SQL Server, PostgreSQL, MySQL / MariaDB, Oracle; test only)

An administrator can add a database connection in **Configuration, Connections, New connection, authentication Database login** (choose the **Database type**: SQL Server, PostgreSQL, MySQL / MariaDB or Oracle; see [ADR 0016 addendum 1](adr/0016-database-connections.md)) ([ADR 0016](adr/0016-database-connections.md)). It is stored in `connections.DatabaseConnections` with the password encrypted. It needs the **same master key as email relays** (`Secrets__MasterKey` on the API and every Worker, see B8 item 8). **Test connection** only connects and runs `SELECT 1`; the **Query database** step ([ADR 0019](adr/0019-query-database-step.md)) also uses it to run a `SELECT` a workflow author typed (see C2 for failures and the resume behaviour).

1. **Use a read-only login** (SELECT only on what workflows read; the login is the real protection for Query database steps, see [setup.md section 7](setup.md)). **SQL Server behind an Availability Group listener:** Verso connects with `ApplicationIntent=ReadOnly`, so with read-only routing a query may be answered by a readable secondary that lags behind the primary (stale data); point the connection at the primary or a listener without read-only routing if that matters. For first tests, use a non-production server. The connection is real: the Worker server must be able to reach the host and port (firewall).
2. **Apply the migration** (`dotnet tool run dotnet-ef database update --project src/Verso.Infrastructure --startup-project src/Verso.Api`, creates the `connections` schema) and, on a locked-down database, run `tools/db/least-privilege.sql` again.
3. **Recommended in production:** set `DatabaseConnections:AllowedServers` in the Worker's configuration, for example `"DatabaseConnections": { "AllowedServers": [ "sql.bank.example" ] }`. The Worker then connects only to those hosts (the name before an instance or port); anything else fails with `db.server_not_allowed`.
4. **Encryption:** leave "Encrypt the connection" on. If the test fails with `db.certificate_untrusted`, install the server's certificate authority on the Worker server; "Trust the server certificate" is for non-production servers only.
5. **Check:** Configure, Test connection. The dialog shows the server version, or one of Verso's error codes (`db.login_failed`, `db.unreachable`, `db.timeout`, `db.cannot_open_database`, `db.password_expired`, `db.password_unreadable`). The Worker must be running.
6. A connection can be switched off but not deleted. Rotate the password by typing a new one in Configure.
7. **Drivers.** PostgreSQL (Npgsql), MySQL / MariaDB (MySqlConnector) and Oracle (Oracle.ManagedDataAccess.Core) ship in the **Worker** only (project `Verso.Databases`); the API loads none. The Oracle driver is under the Oracle Free Use Terms (not open source): get the bank's licence review before deploying it.
8. **Ports and defaults:** leave Port empty for the default (SQL Server 1433, PostgreSQL 5432, MySQL / MariaDB 3306, Oracle 1521). Only SQL Server accepts `\INSTANCE` or `,port` in the server name. **Oracle** needs the **service name** (for example `ORCLPDB1`) and checks the server certificate against the Worker's certificate store or wallet when "Encrypt" is on (TCPS); it has no trust-anything switch.
9. **Try each type** with Test connection against a non-production server before relying on it: these probes are tested without a live server.
10. **Writes (Write to database step, [ADR 0020](adr/0020-write-database-step.md)).** A connection runs INSERT / UPDATE / DELETE only when an administrator turns on **Allow workflows to change data** on it (off by default; the change is audited as `DatabaseConnectionWritesChanged`). Turn it on only for a connection whose login can write just the tables the flows need ([setup.md section 8](setup.md)), one connection per purpose. Applying the `DatabaseConnectionAllowWrites` migration adds the column with writes off for every existing connection. See C2 for failed writes.

### B8c. API connections (HTTP; Test connection, the Fetch from API and Deliver via API steps)

An administrator can add a web API in **Configuration, Connections, New connection, authentication HTTP API** ([ADR 0017](adr/0017-api-connections.md)): base address, a test request path, and how the API is secured (none, API key in a header or in the address, bearer token, basic login, or OAuth client credentials). It is stored in `connections.ApiConnections` with the secret encrypted, under the **same master key** as email relays and database connections (`Secrets__MasterKey` on the API and every Worker, see B8 item 8). **Test connection** sends **one GET**, and the **Fetch from API** step ([ADR 0021](adr/0021-fetch-api-step.md)) uses it to read JSON with GET requests from workflows (see C2 for failures and [setup.md section 9](setup.md)). Anyone who can edit a workflow may use any active connection: give each its own read-only or least-privilege key.

1. **Egress.** The Worker server must be able to reach the host over **https** (firewall, proxy; the system proxy is used when configured). Only https addresses are accepted, redirects are not followed, and the Worker does not connect directly to loopback, link-local (including `169.254.169.254`), unspecified or multicast addresses. **With a system proxy that check applies to the proxy, not to the target** (the proxy resolves the target name): the proxy / egress must itself block internal and cloud-metadata targets, or the Worker service should run without a system proxy for these calls. Whether the shared handler should ignore the system proxy is an open owner question (ADR 0021, Consequences).
2. **Apply the migration** (`dotnet tool run dotnet-ef database update --project src/Verso.Infrastructure --startup-project src/Verso.Api`, adds the API tables to the `connections` schema) and, on a locked-down database, run `tools/db/least-privilege.sql` again.
3. **Recommended in production:** set `ApiConnections:AllowedHosts` in the Worker's configuration, for example `"ApiConnections": { "AllowedHosts": [ "api.frankfurter.dev", "api.bank.example" ] }`. The Worker then calls only those hosts (for OAuth, both the API host and the token host); anything else fails with `api.host_not_allowed` before any request.
4. **Certificates:** if the test fails with `api.certificate_untrusted`, install the API's certificate authority on the Worker server. There is no "trust anything" switch for API connections.
5. **Check:** Configure, Test connection. The dialog shows the HTTP status, the time, the content type and the size, or one of Verso's error codes (`api.unauthorized`, `api.not_found`, `api.unreachable`, `api.timeout`, `api.token_failed`, ...). The response body is never kept or shown. The Worker must be running.
6. **Keys in the address** ("API key in the address") travel in the URL, which the remote server and proxies may log: use a header where the API allows it. A connection can be switched off but not deleted; rotate a secret by typing a new one in Configure.
7. **Delivering from workflows (Deliver via API, [ADR 0041](adr/0041-deliver-via-api.md)).** A Deliver via API step with a connection sends **one request** (the run's document, its data as JSON, both, JSON the author typed, or a form upload) to the connection's host, only when an administrator has switched **Allow workflows to send** on for that connection (off by default and for every existing connection; apply the migration `ApiConnectionAllowSending` first). Switch it on only after Test connection worked, and give the connection a login the partner limits to the delivery endpoint: the login is the protection, the switch and `ApiConnections:AllowedHosts` are defence in depth. To stop all deliveries through a connection at once, switch sending off (steps then fail with `api.sending_not_allowed`) or deactivate the connection (`api.connection_unavailable`); either way nothing is sent and the secret is not read. A delivery is **never retried automatically**. When a run fails with `api.outcome_unknown` (a timeout, a lost connection, an HTTP 5xx, or the Worker stopped mid-step) the partner may have received it: check with the receiving system, by the step's idempotency key (`verso-` + 32 hex, in the step result and the `ApiDeliverySent` audit entry of a delivered step; the same key is sent again by an operator retry), before retrying the run. Every other failure means nothing was delivered. **PUT, PATCH and DELETE** ([ADR 0081](adr/0081-deliver-via-api-methods-and-bodies.md)) also need **Allow workflows to replace, change and delete** on the connection (off by default and for every existing connection; apply the migration `ApiConnectionAllowModifying` before starting this version of the API and Worker). Without it such a step fails with `api.modifying_not_allowed` and nothing is sent. Switch it on only for a partner login that may touch nothing but what the workflows own: Verso can't undo a replace or a delete.
8. **Calling SOAP services from workflows (Call SOAP service, [ADR 0082](adr/0082-call-soap-service.md)).** The step sends one SOAP request through an API connection, and needs **Allow workflows to send** even when the author marked it as only reading, because Verso can't tell from a SOAP request what the operation does. **A connection that already has the switch on for deliveries also allows SOAP calls**: give its login only the operations the workflows need. `soap.outcome_unknown` means the service may have carried out the change: look it up there by the request id (`verso-` + 32 hex, sent as `Idempotency-Key`, and in the message if the author put `{{verso.requestId}}` in it) before retrying the run. `soap.fault` means the service answered with an error of its own; for a step that changes data, check with the service before retrying. `soap.version_mismatch`, `soap.header_not_understood` and `soap.encoding_not_supported` are mistakes in the step's settings, for the workflow's author. WS-Security, client certificates, Windows sign-in and plain http are not supported.

### B8c2. Webhooks (tell other systems about runs)

A webhook posts a signed message to another system when a run succeeds, is rejected, fails or waits for a person ([ADR 0083](adr/0083-event-webhooks.md); message and signature: [api.md, Webhooks](api.md#webhooks)). Administrators keep them in **Configuration, Webhooks**. The message has the run's id, workflow, status and codes, never its data.

1. **Apply the migration** `Webhooks` (`dotnet tool run dotnet-ef database update --project src/Verso.Infrastructure --startup-project src/Verso.Api`) **before starting the new Worker**, and on a locked-down database run `tools/db/least-privilege.sql` again. The Worker records webhook messages in the save that ends a run, so without the table or its grants runs can't finish.
2. **Connection.** Add the receiver as an API connection (B8c) and switch **Allow workflows to send** on. B8c's rules apply: https only, no redirects, `ApiConnections:AllowedHosts`. A connection that already has the switch on for deliveries can also be used by webhooks.
3. **Create the webhook** and give the signing secret to the receiver's team over a safe channel. It is shown once. The receiver must check the signature, accept the same message twice, and answer 2xx within 10 seconds.
4. **Check:** Send test, then Deliveries. The Worker must be running.
5. **Replace the secret** with Replace secret: both secrets sign for 24 hours. If the old one leaked, choose End it now. If `Secrets__MasterKey` was lost or changed, every webhook needs a new secret.
6. **Failing or given up.** A failing webhook never affects a run. Verso tries a message 8 times over about 45 hours, then gives up and audits `WebhookDeliveryGivenUp`. Fix the receiver or the connection, then use Send again in Deliveries (kept 30 days). After 10 failures in a row only one message a minute is tried.
7. **To stop everything** to one receiver, switch the webhook off. Messages already waiting are kept, and go out if it is switched on again within 72 hours of their event.
8. **Correlation ids leave Verso** in these messages. Systems that submit runs must not put personal data in `X-Correlation-Id`.

### B8d. SMS connections (Brevo; Test connection and the Send SMS step)

An administrator can add an SMS connection in **Configuration, Connections, New connection, authentication SMS (Brevo)** ([ADR 0018](adr/0018-sms-connections.md)): sender, type (transactional or marketing), Unicode, organisation prefix, base address and the Brevo API key. It is stored in `connections.SmsConnections` with the key encrypted, under the **same master key** as the other connections (`Secrets__MasterKey` on the API and every Worker, see B8 item 8). **Test connection** sends **one real SMS** to a number you type, which uses one credit. The **Send SMS** workflow step ([ADR 0022](adr/0022-send-sms-step.md)) sends real SMS to numbers from a run's data, only through a **transactional** connection on which an administrator has switched **Allow workflows to send SMS** on, and only to numbers starting with one of the connection's **allowed country prefixes** (empty = no country). Setup: [setup.md section 10](setup.md); failures: C2.

1. **Egress.** The Worker server must reach `api.brevo.com` over **https** (firewall, proxy). Only https addresses are accepted, redirects are not followed, and the Worker never connects to loopback, link-local, unspecified or multicast addresses.
2. **Apply the migrations** (`dotnet tool run dotnet-ef database update --project src/Verso.Infrastructure --startup-project src/Verso.Api`: adds the SMS tables to the `connections` schema, and `SmsConnectionSending` adds the sending switch and the allowed prefixes; existing connections stay off) and, on a locked-down database, run `tools/db/least-privilege.sql` again.
3. **Recommended in production:** set `SmsConnections:AllowedHosts` in the Worker's configuration, for example `"SmsConnections": { "AllowedHosts": [ "api.brevo.com" ] }`. Anything else fails with `sms.host_not_allowed` before any request.
4. **Sender and country rules.** Some countries restrict or pre-register alphanumeric senders, and marketing SMS needs the recipient's consent and opt-out wording. Check Brevo's rules for the destination before relying on a sender.
5. **Check:** Configure, Test connection, type your own number in international format (for example `+357 99 000000`). The dialog shows the HTTP status, the time, the SMS parts, the credits left and Brevo's message id, or one of Verso's error codes (`sms.unauthorized`, `sms.invalid_recipient`, `sms.insufficient_credits`, ...). The number and the text are never kept. The Worker must be running. A connection can be tested once every 30 seconds.
6. **The API key.** Never put it in the repository, a ticket or a chat. If it was exposed, rotate it in Brevo and type the new one in Configure. A connection can be switched off but not deleted.
7. **Sending from workflows.** Switch **Allow workflows to send SMS** on only after Test connection worked, and type the allowed country prefixes (for example `357`). To stop all workflow SMS at once through a connection, switch sending off (steps then fail with `sms.sending_not_allowed`) or deactivate the connection (`sms.connection_unavailable`): either way nothing is sent and the key is not read.

### B8e. Mailbox connections and the Email inbox step

An administrator can add a mailbox connection in **Configuration, Connections, New connection, authentication Mailbox (Email inbox)** ([ADR 0024](adr/0024-email-inbox-step.md)): Microsoft 365 (Graph), Gmail / Google Workspace, IMAP or POP3. Test connection signs in and lists the folders only; an Email inbox step with the connection reads new emails (item 7). **Nothing is verified against a live Microsoft 365, Gmail, IMAP or POP3 server** until a test mailbox is available.

1. **Create a dedicated login per mailbox, limited to that mailbox** (this is the real protection, not Verso). Microsoft 365: an app registration with the application permission `Mail.ReadWrite`, limited to the mailbox by an **application access policy** (Exchange Online `New-ApplicationAccessPolicy`). Gmail: a service account with domain-wide delegation for the scope `https://www.googleapis.com/auth/gmail.modify` for that one user. IMAP / POP3: a dedicated account.
2. **Egress.** The Worker server must reach `login.microsoftonline.com` and `graph.microsoft.com`, or `oauth2.googleapis.com` and `gmail.googleapis.com` (https), or the IMAP / POP3 server on its TLS port (993 / 995, or 143 / 110 with STARTTLS). Plain text is never used and a certificate error is never ignored: install the server's certificate authority on the Worker server if the test fails with `mailbox.certificate_untrusted`.
3. **Apply the migration** (`dotnet tool run dotnet-ef database update --project src/Verso.Infrastructure --startup-project src/Verso.Api`: adds `connections.MailboxConnections` and `connections.MailboxConnectionTests`) and re-run `tools/db/least-privilege.sql` on a locked-down server. `Secrets:MasterKey` must be set for the API and the Worker (section B8).
4. **Recommended in production:** set `MailboxConnections:AllowedServers` in the Worker's configuration for IMAP / POP3 hosts, for example `"MailboxConnections": { "AllowedServers": [ "imap.bank.example" ] }`. Anything else fails with `mailbox.server_not_allowed` before any connection. Microsoft 365 and Gmail use fixed hosts.
5. **Check:** Configure, Test connection. The dialog shows the number of folders, or one of Verso's codes (`mailbox.login_failed`; `mailbox.access_denied` for a missing access policy or delegation; `mailbox.not_found`; `mailbox.unreachable`; `mailbox.timeout`; `mailbox.certificate_untrusted`; `mailbox.secret_invalid` for a Gmail key that is not the JSON key file; `mailbox.secret_unreadable` when the master key differs).
6. **The secret.** Never put it in the repository, a ticket or a chat. If it was exposed, rotate it at the provider and type the new one in Configure. A connection can be switched off but not deleted.

7. **Reading from workflows (stage 2).** Apply the migration `EmailInbox` (adds `ingestion.MailAttachments` and `ingestion.MailboxWatches`; the existing grants on the `ingestion` schema cover them). Switch **Allow workflows to read this mailbox** on only after Test connection worked. An Email inbox step with this connection's key then makes the Worker read the step's folder once a minute and start one run per new email; the email is marked read or moved to the processed folder only after its run exists. Worker settings (section `Mailbox`, all optional): `PollInterval` (default `00:01:00`, never below 30 seconds), `MaxMessagesPerPoll` (25), `MaxAttachmentsPerEmail` (10), `MaxMessageBytes` (52428800), `Retention` (staged attachments, default `1.00:00:00`). To stop all reading at once, switch the connection off or switch reading off.
8. **When a mailbox can't be read**, the poll fails with one of the codes above (or `mailbox.reading_not_allowed`, `mailbox.folder_not_found`, `mailbox.setting_invalid` for "delete" on a non-POP3 mailbox, `mailbox.workflow_unavailable`); it is logged by workflow key and code, audited `MailboxPollFailed` once per outage (filter the audit log by that action), and retried at every poll. No email is lost: it stays unread until a poll succeeds. An email that can't be read (`mail.too_large`, `mail.unreadable`) is audited `EmailRejected` and marked processed without a run: look for it in the processed folder. Emails that do not pass the step's sender / subject filters stay unread.
9. **A run failed with `mail.attachment_expired`** (its staged attachments were kept longer than `Mailbox:Retention` without the run taking them, for example while the Worker was stopped): send (forward) the email to the mailbox again. A new message has a new id and starts a new run; moving the old one back may keep its id (Gmail always does), and then it is only marked processed again.

### B8f. The Database query input (a scheduled SELECT starts runs)

A workflow that starts with a **Database query** input that names a Database connection ([ADR 0025](adr/0025-database-query-input.md)) makes the Worker run the step's SELECT at the times of its cron schedule, and start **one run per row whose key value has no run yet** (`{ "row": { ... } }`). Without a connection the step stays simulated. Only SQL Server can be verified against a live server (LocalDB); the poll logic is tested with a fake query service.

1. **Apply the migration** `DatabaseInput` (adds `ingestion.DatabaseWatches`; the existing grants on the `ingestion` schema cover it).
2. **The connection's login must be read-only**, limited to the tables the flows need (as for the Query database step, [ADR 0019](adr/0019-query-database-step.md); setup.md says how per provider). The SELECT runs in a transaction that is always rolled back, but the login is the protection.
3. **The query must return only rows that still need a run**, such as `WHERE status = 'NEW'`, with a Write to database step later in the flow that marks the row done. A row whose run exists is skipped, but more than *Most rows* already-handled rows would hide new ones: `ingestion.DatabaseWatches.LastTruncated = 1` shows that the last poll hit the limit.
4. **Worker settings** (section `DatabaseInput`, both optional): `RetryInterval` (after a failed poll; default `00:05:00`, never below one minute, never later than the next scheduled time) and `Lease` (how long one Worker holds a poll; default `00:05:00`).
5. **Missed times are not caught up.** A Worker that was stopped over a scheduled time runs at the next one.
6. **When a poll fails** (`db.unreachable`, `db.timeout`, `db.login_failed`, `db.server_not_allowed`, `db.password_unreadable`, `db.query_failed`, `db.result_too_large`, `sql.*`, `dbinput.key_column_missing` when the key column is not in the result), it is logged by workflow key and code, audited `DatabasePollFailed` once per outage, and retried. `ingestion.DatabaseWatches.LastCode` holds the last code. Rows whose key is null or not text, a number, a GUID or a date are skipped and audited `DatabaseRowsSkipped` (count and reason only). Each poll that started runs is audited `DatabaseRowsReceived` (count only); the runs are started by `verso.database-input`.
7. **To stop it**, deactivate the workflow, switch the connection off, or publish a version whose step has no connection.

### B8f2. The ERP connector (new ERP records start runs)

A workflow that starts with an **ERP connector** that names an API connection ([ADR 0096](adr/0096-erp-connector.md)) makes the Worker ask Dynamics 365, SAP S/4HANA, Oracle NetSuite or another system for records at the times of its cron schedule, and start **one run per new record**. It only sends GET requests. **Nothing is verified against a live ERP**: try each system in its test environment first. Example settings: [samples/erp-connector-demo.md](samples/erp-connector-demo.md).

1. **Apply the migration** `ErpConnector` with the API and every Worker stopped, then start the new versions together. The existing grants on the `ingestion` and `connections` schemas cover it.
2. **Ask the ERP's administrator for a login that can only read** the record types the workflows need. That login is the protection.
3. **Add the API connection** (B8c), with the ERP's host, and the token host if it differs, in `ApiConnections:AllowedHosts` when that list is used. Press Test connection.
4. **For NetSuite**, create an RSA key of 3072 or 4096 bits and a certificate (at most two years), upload the certificate in NetSuite (OAuth 2.0 Client Credentials Setup), and choose *OAuth 2.0 with a certificate*: client id, the certificate id NetSuite shows, token URL `https://<account>.suitetalk.api.netsuite.com/services/rest/auth/oauth2/v1/token`, scope `rest_webservices` and the private key in PEM form. Delete the key file afterwards. **Renew before the certificate ends**: polls then fail with `api.token_failed`.
5. **Switch on Allow workflows to read records on a schedule** for the connection. It is off by default; until then polls fail with `api.reading_not_allowed` and nothing is sent.
6. **The filter must return records that may still need a run**, for example those of the last 7 days. Records with a run are skipped, but at most 200 are read at a time (1,000 ids from NetSuite). `ingestion.ErpWatches.LastTruncated = 1` means the last poll left some for later; if it stays 1, narrow the filter.
7. **Worker settings** (section `ErpInput`, both optional): `RetryInterval` (default `00:05:00`, at least one minute) and `Lease` (how long one Worker holds a poll; default `00:10:00`, at least five minutes). Missed times are not caught up.
8. **When a poll fails** it is logged by workflow key and code, audited `ErpPollFailed` once per outage, and retried. `ingestion.ErpWatches.LastCode` holds the last code: `erpinput.path_not_found` (HTTP 404: check the path), `erpinput.list_not_found` (the answer has no list where the system keeps it: check the system and "Where the list is"), `erpinput.key_fields_missing` (no record has the key fields: check their names), `erpinput.workflow_unavailable`, `erpinput.run_not_started`, `erpinput.poll_failed` (see the Worker's log), or an `api.*` code (C2).
9. **To stop it**, switch reading off on the connection, or deactivate the workflow.

### B8g. SFTP connections and the Upload to SFTP step

An administrator can add an SFTP connection in **Configuration, Connections, New connection, authentication SFTP (SSH)** ([ADR 0040](adr/0040-upload-to-sftp.md)). An Upload to SFTP step with the connection puts the run's document in a folder on the server. **Nothing is verified against a live SFTP server** until a test server is available.

1. **Ask the partner for a dedicated login limited (chrooted) to the drop folder** (this is the real protection, not Verso), with password or key authentication, and for the server's **host key fingerprint** in SHA-256 form (`ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub` on the server prints `256 SHA256:… (ED25519)`). Ask the partner to **ignore files whose names start with `.`** or end with `.part`: Verso writes the file under `.verso-<32 hex>.part` first and renames it when complete.
2. **Egress.** The Worker server must reach the SFTP server on its port (22 by default).
3. **Apply the migration** `SftpConnections` (adds `connections.SftpConnections` and `connections.SftpConnectionTests`) and re-run `tools/db/least-privilege.sql` on a locked-down server. `Secrets:MasterKey` must be set for the API and the Worker (section B8).
4. **Recommended in production:** set `SftpConnections:AllowedServers` in the Worker's configuration, for example `"SftpConnections": { "AllowedServers": [ "sftp.partner.example" ] }`. Anything else fails with `sftp.server_not_allowed` before any connection. Link-local, multicast and unspecified addresses are always refused (`sftp.blocked_address`).
5. **Pin the host key.** Type the fingerprint the partner gave you. If you leave it empty, Test connection reads the key the server presents, shows it, and stops before signing in: compare it with the partner's **before** pressing "Use this fingerprint" and saving. A connection without a pinned key can't upload.
6. **Check:** Configure, Test connection. The dialog shows that the key matches and the number of entries in the home folder, or one of Verso's codes (`sftp.host_key_mismatch`, `sftp.login_failed`, `sftp.key_invalid` for an unreadable key or a wrong passphrase, `sftp.unreachable`, `sftp.timeout`, `sftp.secret_unreadable` when the master key differs). Nothing is written.
7. **A changed host key** (`sftp.host_key_mismatch`) stops every upload through the connection. Confirm the new key with the partner by another channel before pinning it: a changed key can mean the connection is being intercepted.
8. **Uploading from workflows.** Switch **Allow workflows to upload** on only after Test connection worked. To stop all uploads at once, switch it off (`sftp.uploads_not_allowed`) or deactivate the connection (`sftp.connection_unavailable`): either way nothing is sent and the secret is not read. The folder must exist; Verso never creates folders.
9. **A run failed with `sftp.outcome_unknown`**: the Worker had sent the rename (or stopped in the middle of the step), so the file may or may not be in the folder. Look in the folder (with the partner if needed) before retrying the run: a retry uploads again. Every other failure before the rename leaves nothing under the final name; a left-over `.verso-….part` file is overwritten by the retry.
10. **The secret.** Never put it in the repository, a ticket or a chat. If it was exposed, ask the partner to change it and type the new one in Configure. A connection can be switched off but not deleted.

### B8g2. The SFTP folder input

An SFTP folder input with an SFTP connection reads a partner's files and starts one run per file ([ADR 0044](adr/0044-sftp-folder-input.md)). It uses the connections of B8g. **Nothing is verified against a live SFTP server.**

1. **Apply the migration** `SftpFolderInput` (adds `connections.SftpConnections.AllowReading` and `ingestion.SftpWatches`) before starting a Worker with this version: without it every poll pass fails. Re-run `tools/db/least-privilege.sql` on a locked-down server (no new grant; the schema grants cover the table).
2. **Ask the partner** for a login that can read the drop folder and rename into the processed and failed folders, and **create both folders** (`/inbound/processed` and `/inbound/failed` by default): Verso never creates folders. Senders should write under a temporary name (a `.` prefix, which Verso ignores) and rename when complete; files written under their final name are read only once they have not changed for `SftpInput:MinFileAge`.
3. **Switch "Allow workflows to read files" on** in the connection's Configure dialog, only after Test connection worked. Switching it off (`sftp.reading_not_allowed`) or deactivating the connection stops every poll before anything connects.
4. **Settings** (Worker, section `SftpInput`, all optional): `MaxFilesPerPoll` (25), `MaxListedPerPoll` (1000), `MaxFileBytes` (10485760), `MinFileAge` (`00:01:00`), `Lease` (`00:05:00`).
5. **What happens to a file.** `.json` (an object) is the run's data; `.xml` and `.csv` become `{ "content": "..." }` for a Parse step, `.xlsx` the CSV text of its first sheet, and `.txt` / `.dat` / `.edi` (such as a fixed-width file, ADR 0069, or an EDIFACT file, ADR 0100) `{ "content", "contentEncoding" }`, untrimmed text or, when not UTF-8, its bytes as base64 for the Parse step's Encoding; the file is then moved to the processed folder. Anything else (another type, empty, invalid JSON, too large, over the run data limit) is moved to the failed folder and audited `SftpFileRejected` with the reason. A name already present in the target folder gets 8 characters of the run key before its extension. Nothing is deleted: clean the folders on the partner's side.
6. **A failing poll** keeps its code (`sftp.host_key_mismatch`, `sftp.login_failed`, `sftp.folder_not_found`, `sftp.permission_denied`, `sftp.workflow_unavailable`, ...) and is audited `SftpPollFailed` once per outage; it is tried again at the step's next interval. A file that started a run but could not be moved is moved at the next poll, never run twice.

### B8g3. FTPS connections, the FTPS folder input and Upload to FTPS

An administrator can add an FTPS connection in **Configuration, Connections, New connection, authentication FTPS (FTP over TLS)**, and an FTPS folder input with it reads a partner's files and starts one run per file ([ADR 0064](adr/0064-ftps-folder-input.md)). Only FTPS (explicit AUTH TLS or implicit TLS, TLS 1.2+); plain FTP is never used. **Nothing is verified against a live FTPS server.**

1. **Apply the migration** `FtpsFolderInput` (adds `connections.FtpsConnections`, `connections.FtpsConnectionTests` and `ingestion.FtpsWatches`, and updates the procedure `workflows.DeleteNeverRunWorkflow` to remove an FTPS watch row) and re-run `tools/db/least-privilege.sql` on a locked-down server (it adds the same grants and denies as for SFTP connections). `Secrets:MasterKey` must be set for the API and the Worker (section B8).
2. **Ask the partner** for a dedicated login limited to the drop folder that can read it and rename into the processed and failed folders, **create both folders** (Verso never creates folders), and ask whether the server uses explicit or implicit TLS and for the **SHA-256 thumbprint of its certificate**. Senders should write under a temporary name (a `.` prefix, which Verso ignores) and rename when complete.
3. **Egress.** The Worker server must reach the server on its control port (21 or 990) **and on its passive data ports**: Verso always uses passive mode and opens the data connections to the same address as the control connection, whatever address the server announces.
4. **Recommended in production:** set `FtpsConnections:AllowedServers` in the Worker's configuration, for example `"FtpsConnections": { "AllowedServers": [ "ftps.partner.example" ] }`. Anything else fails with `ftps.server_not_allowed` before any connection. Link-local, multicast and unspecified addresses are always refused (`ftps.blocked_address`).
5. **The certificate.** Pin the thumbprint the partner gave you: then only that certificate is accepted, self-signed included. Left empty, the certificate must be trusted by the Worker's Windows and name the host. Test connection shows the thumbprint the server presented and whether Windows trusts it: compare it with the partner's **before** pressing "Use this thumbprint". A changed certificate (`ftps.certificate_mismatch`) stops every read through the connection; confirm it with the partner by another channel before pinning the new one.
6. **Check:** Configure, Test connection. It shows that the certificate was accepted and the number of entries in the login's folder, or one of Verso's codes (`ftps.certificate_untrusted`, `ftps.tls_not_available` when the server doesn't offer TLS the way the connection says, `ftps.login_failed`, `ftps.unreachable`, `ftps.timeout`, `ftps.secret_unreadable` when the master key differs). Nothing is written.
7. **Switch "Allow workflows to read files" on** only after Test connection worked. Switching it off (`ftps.reading_not_allowed`) or deactivating the connection stops every poll before anything connects.
8. **Settings** (Worker, section `FtpsInput`, all optional): `MaxFilesPerPoll` (25), `MaxListedPerPoll` (1000), `MaxFileBytes` (10485760), `MinFileAge` (`00:01:00`), `Lease` (`00:05:00`).
9. **What happens to a file** is as in B8g2 item 5, with `FtpsFileRejected`. Change times are asked for in UTC (MLSD or MDTM); a server that offers neither may make the one-minute settle check early or late by its time-zone offset, and a file with no time at all is read at the next poll.
10. **A failing poll** keeps its code and is audited `FtpsPollFailed` once per outage; it is tried again at the step's next interval. A file that started a run but could not be moved is moved at the next poll, never run twice.

**Upload to FTPS** ([ADR 0080](adr/0080-upload-to-ftps.md)) sends a run's document through the same connections. **Tested only against a scripted server on the same computer, not a real FTPS server.**

1. **Apply the migration** `FtpsConnectionAllowUploads` (one column; no change to the grants).
2. **Ask the partner** for a login limited to its drop folder that can **list, write, rename and delete** there. A write-only drop box won't work. The folder must exist. The partner's software should ignore names starting with `.verso-` (`.part` is a file being written, `.old` a previous version moved aside), and nobody else should write the same names to the folder: some FTP servers replace a file silently when another is renamed to its name.
3. **Test connection writes nothing,** so it doesn't prove that the login may write. Make one upload to the partner's test folder before going live.
4. **Switch "Allow workflows to upload" on** (off by default, separate from reading, audited). Off, runs fail with `ftps.uploads_not_allowed` before anything connects.
5. **`ftps.data_connection_refused`:** Verso signed in but the connection for the file was refused. Check that the passive ports are open; some servers also require TLS session reuse.
6. **`ftps.outcome_unknown`:** the rename was sent but not clearly answered. The run is never retried automatically. Look in the partner's folder: if the file is there with the right size, it was delivered. If only a `.verso-….old` file is there, it is the previous version: rename it back, or retry the run, which puts the new file in place. Then remove leftover `.verso-` files.

### B8g4. SharePoint connections, files and lists

An administrator can add a SharePoint connection in **Configuration, Connections, New connection, authentication SharePoint Online**, and a SharePoint folder input with it starts one run per new file in a library folder ([ADR 0097](adr/0097-sharepoint-files-and-lists.md)). Verso only reads. **Nothing is verified against a real SharePoint tenant: try it in a test tenant with synthetic files first.**

1. **Stop the API and every Worker, then apply the migration** `SharePointConnections` (adds `connections.SharePointConnections`, `connections.SharePointConnectionTests`, `ingestion.SharePointWatches` and `ingestion.SharePointItems`, and updates the procedure `workflows.DeleteNeverRunWorkflow`). Re-run `tools/db/least-privilege.sql` on a locked-down server. `Secrets:MasterKey` must be set for the API and the Worker (section B8).
2. **In Microsoft Entra ID**, register an application for Verso with the Microsoft Graph *application* permission `Sites.Selected`, and give it admin consent. Then grant it the `read` role on each site Verso should read. This grant is the real protection. With `Sites.Read.All` the application could read every site, and only Verso's own site list would limit it.
3. **Create a client secret** and note when it expires: Verso can't know. An expired one stops every check with `sharepoint.login_failed`.
4. **Egress.** The Worker server must reach `login.microsoftonline.com`, `graph.microsoft.com` and the tenant's `*.sharepoint.com` host over https.
5. **Check:** Configure, Test connection. It signs in and shows the number of libraries and lists of each site, or why a site can't be read. No file is read.
6. **Switch "Allow workflows to read" on** only after Test connection worked. Switching it off (`sharepoint.reading_not_allowed`), removing a site from the list (`sharepoint.site_not_allowed`) or deactivating the connection stops the checks before anything connects.
7. **Files stay in SharePoint.** Verso remembers them in `ingestion.SharePointItems`. **Never empty that table:** files Verso has already handled would be treated as new, or left out as "already there".
8. **The first check** leaves the files it finds alone unless the step says otherwise. After publishing, wait for one check (up to the step's interval) before adding a test file.
9. **A refused file** is audited `SharePointFileRejected` with the reason and starts no run. Put a corrected version in its place: it is looked at again after 10 minutes without changes.
10. **A failing check** keeps its code and is audited `SharePointPollFailed` once per outage. When SharePoint asks Verso to wait, the next check waits at least that long.
11. **Settings** (Worker, section `SharePointInput`, both optional): `MaxFilesPerPoll` (25) and `Lease` (`00:10:00`). A folder with more than 5,000 files and folders is refused (`sharepoint.folder_too_large`).
12. **Get SharePoint file** (a step during a run) uses the same connections and switch, and needs nothing more: no migration, no setting. Each fetched file is copied into the document store. A run that fails with `sharepoint.library_not_found` or `sharepoint.site_not_found` has a mistake in the step or a missing grant; a missing file isn't a failure, it takes "Not found".
13. **SharePoint list** (an input) and **Lookup / enrich data** with the source SharePoint list use the same connections and switch. The input needs the migration `SharePointListInput`.
    - **Column names** are SharePoint's internal ones. To find one, open the list's settings and choose the column: the name is at the end of the page address, after `Field=`.
    - **Large lists:** filter and match on a column with an index. `sharepoint.query_refused` usually means a column without one, or a value of the wrong type. More than 5,000 matching items is `sharepoint.list_too_large`: narrow the filter.
    - **Changing the filter** makes the items it matches at the next check "already there", so they start no runs unless the step runs existing items.
    - **A refused item** is audited `SharePointItemRejected` (it has too much data for a run) and isn't tried again. Choose fewer columns for later items.

### B8g5. Azure Blob connections, the Azure Blob Storage input and Get Azure Blob file

An administrator can add an Azure Blob connection in **Configuration, Connections, New connection, authentication Azure Blob Storage**, and an Azure Blob Storage input with it starts one run per new file in a folder of a container ([ADR 0098](adr/0098-azure-blob-storage.md)). Verso only reads. **Nothing is verified against a real storage account: try it in a test account with synthetic files first.** The ADR lists the points to check there.

1. **Stop the API and every Worker, then apply the migration** `AzureBlobConnections` (adds `connections.AzureBlobConnections`, `connections.AzureBlobConnectionTests`, `ingestion.AzureBlobWatches` and `ingestion.AzureBlobItems`, and updates the procedure `workflows.DeleteNeverRunWorkflow`). Re-run `tools/db/least-privilege.sql` on a locked-down server. `Secrets:MasterKey` must be set for the API and the Worker (section B8).
2. **In Microsoft Entra ID**, register an application for Verso. In the storage account, give it the role **Storage Blob Data Reader on each container** Verso should read, not on the whole account. This role is the real protection: Verso's own container list is only a second check. Account keys and SAS are not supported.
3. **Create a client secret** and note when it expires: Verso can't know. An expired one stops every check with `azureblob.login_failed`.
4. **Egress.** The Worker server must reach `login.microsoftonline.com` and `<account>.blob.core.windows.net` over https. If the storage account has a firewall, let the Worker's address in, or use a private endpoint that the Worker can resolve.
5. **Check:** Configure, Test connection. It signs in and asks each container for one entry. No file is read. `azureblob.access_denied` means a missing role (a new one can take some minutes to work) or the account's firewall.
6. **Switch "Allow workflows to read" on** only after Test connection worked. Switching it off (`azureblob.reading_not_allowed`), removing a container from the list (`azureblob.container_not_allowed`) or deactivating the connection stops the checks before anything connects.
7. **Files stay in Azure.** Verso remembers them in `ingestion.AzureBlobItems`. **Never empty that table:** files Verso has already handled would be treated as new, or left out as "already there".
8. **The first check** leaves the files it finds alone unless the step says otherwise. After publishing, wait for one check (up to the step's interval) before adding a test file.
9. **Nothing starts?** Azure doesn't say when a folder doesn't exist: it looks empty. Check the folder's name, capitals included. A sender that writes to the same name every time needs "run again" for changed files.
10. **A refused file** is audited `AzureBlobFileRejected` with the reason and starts no run. A corrected version under the same name is looked at again. An archived file is tried again once someone has brought it back online.
11. **`azureblob.access_denied` or `azureblob.file_unreadable` while other files run** means Azure refuses single files, for example one encrypted with a key of its own. Verso keeps trying them, after the files it hasn't tried yet. A failing check keeps its code and is audited `AzureBlobPollFailed` once per outage. When Azure asks Verso to wait, the next check waits at least that long.
12. **Settings** (Worker, section `AzureBlobInput`, both optional): `MaxFilesPerPoll` (25) and `Lease` (`00:10:00`). A folder with more than 20,000 entries is refused (`azureblob.folder_too_large`): let an Azure lifecycle rule remove old files.
13. **Malware:** Verso doesn't scan the files and doesn't read Microsoft Defender's result.
14. **Get Azure Blob file** (a step during a run) uses the same connections and switch, and needs nothing more: no migration, no setting. Each fetched file is copied into the document store. A run that fails with `azureblob.container_not_found` or `azureblob.access_denied` has a mistake in the settings or a missing role; a missing file isn't a failure, it takes "Not found". Check the capitals in the path when a file that exists isn't found.

### B8g6. Amazon S3 connections, the Amazon S3 input and Get S3 file

An administrator can add an Amazon S3 connection in **Configuration, Connections, New connection, authentication Amazon S3**, and an Amazon S3 input with it starts one run per new file in a folder of a bucket ([ADR 0099](adr/0099-amazon-s3.md)). Verso only reads. **Nothing is verified against real AWS: try it in a test account with synthetic files first.** The ADR lists the points to check there.

1. **Stop the API and every Worker, then apply the migration** `S3Connections` (adds `connections.S3Connections`, `connections.S3ConnectionTests`, `ingestion.S3Watches` and `ingestion.S3Items`, and updates the procedure `workflows.DeleteNeverRunWorkflow`). Re-run `tools/db/least-privilege.sql` on a locked-down server. `Secrets:MasterKey` must be set for the API and the Worker (section B8).
2. **In AWS, create an IAM user only for this**, not the one used for Bedrock, with this policy for each bucket. It is the real protection: Verso's own bucket list is only a second check.

   ```json
   { "Version": "2012-10-17", "Statement": [
     { "Effect": "Allow", "Action": "s3:ListBucket", "Resource": "arn:aws:s3:::<bucket>" },
     { "Effect": "Allow", "Action": "s3:GetObject", "Resource": "arn:aws:s3:::<bucket>/*" } ] }
   ```

   Files encrypted with the bank's own KMS key also need permission on that key (AWS names `kms:Decrypt` and `kms:GenerateDataKey`).
3. **Create an access key** (`AKIA…`) for that user. It never expires by itself: plan to replace it regularly. A user can have two keys, so create the new one, save it in Verso, run Test connection, then delete the old one.
4. **Egress.** The Worker server must reach `<bucket>.s3.<region>.amazonaws.com` over https for every bucket. Its clock must be right, or AWS refuses every request (`s3.clock_wrong`).
5. **Check:** Configure, Test connection. It asks each bucket for one entry. No file is read, so it can't show a missing `s3:GetObject`. `s3.wrong_region` means the bucket is in another region: make a second connection for it.
6. **Switch "Allow workflows to read" on** only after Test connection worked. Switching it off (`s3.reading_not_allowed`), removing a bucket from the list (`s3.bucket_not_allowed`) or deactivating the connection stops the checks before anything connects.
7. **Files stay in S3.** Verso remembers them in `ingestion.S3Items`. **Never empty that table:** files Verso has already handled would be treated as new, or left out as "already there".
8. **The first check** leaves the files it finds alone unless the step says otherwise. After publishing, wait for one check (up to the step's interval) before adding a test file.
9. **Nothing starts?** AWS doesn't say when a folder doesn't exist: it looks empty. Check the folder's name, capitals included. A sender that writes to the same name every time needs "Start another run" for replaced files.
10. **A refused file** is audited `S3FileRejected` with the reason and starts no run. A corrected version under the same name is looked at again. An archived file is tried again once someone has restored it.
11. **`s3.access_denied` while other files run** means AWS refuses single files: a bucket policy, a KMS key, or a malware rule (point 14). Verso keeps trying them, after the files it hasn't tried yet.
12. **A failing check** keeps its code and is audited `S3PollFailed` once per outage. When AWS asks Verso to wait, the next check waits at least that long.
13. **Settings** (Worker, section `S3Input`, both optional): `MaxFilesPerPoll` (25) and `Lease` (`00:10:00`). A folder with more than 20,000 entries is refused (`s3.folder_too_large`): let an S3 lifecycle rule remove old files. AWS charges for every listing and download.
14. **Malware:** Verso doesn't scan the files. With GuardDuty Malware Protection for S3, a bucket policy can refuse downloads until a file is tagged `NO_THREATS_FOUND`; Verso then waits for it by itself. Infected files stay "access denied" until someone removes them.
15. **Get S3 file** (a step during a run) uses the same connections and switch, and needs nothing more: no migration, no setting. Each fetched file is copied into the document store. A missing file takes "Not found"; check the capitals in the path when a file that exists isn't found. A run that fails with `s3.bucket_not_found` or `s3.access_denied` has a mistake in the settings or the IAM policy, or AWS refuses that one file (point 11): retry the run once it is allowed.

### B8h. E-signature connections (DocuSign) and the Request e-signature step

An administrator can add a DocuSign connection in **Configuration, Connections, New connection, authentication E-signature (DocuSign)** ([ADR 0042](adr/0042-request-e-signature.md)). A Request e-signature step with the connection sends the run's document to the signers named in its data and waits until they sign. **Nothing is verified against DocuSign** until the bank has a developer account to test with: start with the sandbox (`demo`).

1. **In DocuSign (Admin, Apps and Keys):** add an app (integration key), generate an **RSA key pair** for it and keep the private key, and note the **API user id** of the user the app sends as and the **API account id**. Use a dedicated DocuSign user for Verso; envelopes are sent in its name.
2. **Grant consent once** (the JWT grant needs it): open `https://account-d.docusign.com/oauth/auth?response_type=code&scope=signature%20impersonation&client_id=<integration key>&redirect_uri=<a redirect URI registered on the app>` (production: `account.docusign.com`), sign in as that user and accept. Until then Test connection fails with `signature.consent_required`.
3. **Egress.** The Worker server must reach `account-d.docusign.com` / `account.docusign.com` and the account's `*.docusign.net` API host on 443. The API server needs nothing: only the Worker talks to DocuSign.
4. **Apply the migration** `SignatureRequests` (adds `connections.SignatureConnections`, `connections.SignatureConnectionTests` and `ingestion.SignatureRequests`) and re-run `tools/db/least-privilege.sql` on a locked-down server. `Secrets:MasterKey` must be set for the API and the Worker (section B8).
5. **Create the connection:** environment, the three ids, the private key (PEM). **Check:** Configure, Test connection: the dialog shows the account's name, or one of Verso's codes (`signature.login_failed`, `signature.key_invalid`, `signature.account_not_found`, `signature.unreachable`, `signature.secret_unreadable` when the master key differs). Nothing is sent.
6. **Sending from workflows.** Switch **Allow workflows to send for signature** on only after Test connection worked. To stop new envelopes at once, switch it off (`signature.sending_not_allowed`): envelopes already sent are still followed. Deactivating the connection also stops the follow-up: waiting runs stay waiting (their requests record `signature.connection_unavailable`) until it is on again, and seven days after their due time they go on as not signed.
7. **The follow-up.** The Worker asks DocuSign for each waiting envelope's status at most every 15 minutes (`ESignature:PollInterval` in the Worker's configuration; a shorter value is raised to 15 minutes, DocuSign's rule). A run waits up to the step's expiry plus a day. Signed: the signed PDF becomes the run's document. No webhook (DocuSign Connect) is used: nothing calls into Verso.
8. **A run failed with `signature.outcome_unknown`**: the Worker had sent the envelope request (or stopped in the middle of the step), so an envelope may exist. In DocuSign, search the envelopes for the custom field `verso-request` with the `requestKey` from the failure message before retrying the run: a retry sends a new envelope.
9. **The private key.** Never put it in the repository, a ticket or a chat. If it was exposed, remove the key pair from the app in DocuSign, generate a new one and paste it in Configure. A connection can be switched off but not deleted.

### B8i. Write metadata file (an XML, JSON, CSV or text file next to the document)

The `write-metadata` step ([ADR 0046](adr/0046-write-metadata-file.md)) writes **one file of the author's own design** (a control or metadata file) to an SFTP server or a local folder. Its **File format** is XML (the default, and every step saved before addendum 1), JSON, CSV (separator `,`, `;` or tab, rows ending CR LF) or plain text (`.txt`, `.ctl`, `.dat`, `.ok`, `.done`, `.trg`; an empty text makes a zero-byte trigger file). Every file is UTF-8 without a byte-order mark. CSV values are written as they are: tell anyone who opens such files in a spreadsheet program that a value starting with `=`, `+`, `-` or `@` may be read as a formula. It never writes the document: put it **after** the Upload to SFTP or Print queue step, so a receiver that polls the folder sees the document first. The file holds the run data the author put in it (nothing is masked): treat it as you treat the document.

- **To an SFTP server** it uses an SFTP connection ([B8g](#b8g-sftp-connections-and-the-upload-to-sftp-step)): the same pinned host key, and the same **Allow workflows to upload** switch. Nothing else to set up.
- **To a local folder** the author types only a **location key**; the folder behind it is yours to set, as for print queues:
  1. Create the folder (never a drive or share root) and give the Worker's service account **Modify** on it. Folders below it are never created by Verso: authors may name an existing sub-folder (`invoices/2026`), and a link or junction inside the location is refused.
  2. Configure the Worker (`appsettings.Production.json` or service environment variables). Keys are 2 to 64 lower-case letters, digits and `-`; tell workflow authors the keys. Every Worker needs the same locations. Restart the Worker after changing them:

     ```json
     "FileOutput": {
       "Locations": {
         "dms-inbox": { "Name": "Document management inbox", "Path": "\\\\fileserver\\dms\\verso-in" }
       }
     }
     ```
- **The receiver's side.** Files are written under a dot-name ending in `.part` and renamed when complete: ignore dot-files and `.part` files. Act on a document only once its metadata file has appeared: the two files are not written together, so a failure between them leaves a document without its metadata file (the run fails and shows it).
- **A run failed with `metadata.outcome_unknown`**: the Worker had started the rename (or stopped in the middle of the step), so the file may be in place. Look in the folder before retrying the run: a retry writes again, and the receiver may already have taken the first file.
- Other codes: `file.location_unknown` (the key isn't in `FileOutput:Locations`), `file.folder_not_found`, `file.permission_denied`, `file.path_not_allowed`, `file.exists` (the file is already there and the step says not to overwrite: the run ends Rejected unless the Failed output is connected).
- **Check:** run a workflow with the step and open the file; the step result shows the target, folder, file name, format, size and SHA-256, never the content. The publish audit records each step's target, format and template (structure and field paths, no values; entries from before addendum 1 hold the XML as `xml`, later ones as `template`).

### B8j. Excel workbooks: Generate Excel and Add rows to Excel

[ADR 0065](adr/0065-excel-output.md). **Generate Excel** makes a new `.xlsx` from a list in the run's data and needs nothing set up: it is a document like a PDF, so Folder output, Upload to SFTP, Send email and Archive take it. **Add rows to Excel** adds rows to a workbook in a **local location**, the same `FileOutput:Locations` as Folder output and Write metadata file ([B8i](#b8i-write-metadata-file-an-xml-json-csv-or-text-file-next-to-the-document)): create the folder, give the Worker's service account **Modify** on it, list it in the Worker's configuration, restart the Worker. Authors type only the key.

- **Close the workbook in Excel before a run.** A file someone has open can't be replaced: the step retries, then the run fails with `file.in_use`. Run it again once the file is closed.
- **Two people, one file.** The Worker replaces the file only if it is still exactly the one it read; if someone saved a change meanwhile the step reads it again (`file.changed`), so no one's rows are lost.
- **What is kept and what isn't.** Other sheets, styles, widths and merged cells are kept. A table (Format as Table) is not stretched to the new rows, and formulas recalculate when the file is next opened. Rows go from column A in the order of the step's column lines, below the last row of the first visible sheet.
- **A run failed with `excel.outcome_unknown`**: the Worker had started the rename (or stopped in the middle of the step), so the rows may be in the file. Open the workbook and check before retrying the run: a retry adds the rows again.
- **Other failures:** `workbook.unreadable` / `workbook.protected` (not an `.xlsx`, or an old `.xls` or a password-protected file), `workbook.too_large` (the file is over 25 MB, its sheet over 16 MB, or it would pass 100,000 rows), `excel.file_missing` (the step is set to fail when the file isn't there), and the location codes of B8i. A run ends **Rejected** `data.excel_invalid` (or `document.data_incomplete` for Generate Excel) when the data can't make the file name or the rows: the step result lists the item, the column and the data path, never a value.
- **Text is never a formula.** A value such as `=1+1` is written as that text.
- **Check:** run a workflow with the step and open the workbook. The step result shows the file name, rows added, whether it was created, size and SHA-256; the audit has `ExcelRowsAdded`; the publish audit records each step's list, columns and file name template under `excelSheets`.

#### Excel templates

[ADR 0078](adr/0078-excel-templates.md), worked example in [samples/excel-template-statement.md](samples/excel-template-statement.md). Generate Excel can fill a workbook designed in Excel. Administrators keep them in Configuration, **Excel templates**; nothing is set up on the server.

- **Before the first use**, apply the migration `ExcelTemplates` and run `tools/db/least-privilege.sql` again.
- **Totals are blank in Protected View**, which is how Excel opens emailed and downloaded files. They appear after **Enable Editing**. For a figure that must always show, use a placeholder such as `{{total}}`, with the figure calculated in the workflow.
- **An upload is refused:** the form lists each problem with its sheet and cell. The usual ones are something below the repeating row (move totals above it), `=SUM(C6:C6)` over that row (use Format as Table and `=SUM(Lines[Amount])`), a pivot table, or a file over 1 MB (compress its pictures).
- **Check hidden sheets and notes** in the tab before use: everyone who gets a file made from the template can read them.
- **A new file doesn't reach published workflows by itself.** Use **Publish … with the current** in the tab, after a test run.
- **Another environment** needs its own copy: Export / import carries only the template's key. Download the file and add it there under the same key.
- **A run failed with `excel.template_unavailable`**: the stored file is missing or isn't the one the workflow was published with, which only a change made directly in the database can cause. Upload the workbook again and publish the workflow.

### B8k. OCR of scanned documents (Extract fields and Classify document)

[ADR 0068](adr/0068-ocr-scanned-documents.md). The Worker reads scanned PDF pages and PNG / JPG / TIFF uploads or attachments (every page of a TIFF, addendum 1) through Tesseract (TesseractOCR 5.5.11: native Tesseract 5.5.5 and Leptonica 1.87.0, inside the Worker's own folder). Digital PDFs and text files are read as before; nothing else uses OCR.

- **Prerequisites on the Worker host:** the **Visual C++ redistributable, x64** (Visual Studio 2026 build, `vc_redist.x64.exe` from `https://aka.ms/vs/18/release/`), installed from the offline bundle; and a folder with the **language data** (`tessdata_best`, Apache-2.0): `osd.traineddata` (orientation, always) and one file per language, such as `eng.traineddata` and `ell.traineddata`. On a machine with internet access run `tools/ocr/install-tessdata.ps1 -Destination <bundle>\tessdata -Languages eng,ell` and put the folder in the offline bundle; on the server run the same script with `-Source <bundle>\tessdata -Destination D:\Verso\tessdata`: every file is checked against its pinned SHA-256 and a mismatch is refused. The Worker's service account needs **Read** on the folder only.
- **Configuration** (Worker, section `Ocr`): `TessdataPath` (the folder; empty = OCR off), `Languages` (Tesseract codes joined by `+`, default `eng`, such as `eng+ell`), `MaxPages` (pages read through OCR per document, default 20, at most 50), `TimeoutSeconds` (one deadline per document, default 120, at most 300, checked between pages), `MaxConcurrent` (pages read at once by this Worker, default 1; each takes a CPU core and keeps its own engines in memory), `MinConfidence` (default 0.8: a page below it is "low confidence"). Restart the Worker after a change.
- **Check:** at startup the Worker logs a warning `OCR is not set up: ...` naming the missing setting or file when OCR can't run; no warning means it can. Then upload a scanned PDF to a workflow with Extract fields: the step result shows `ocr` (pages, confidence, skipped, left out) and by default the run goes to Needs review with the issue `ocr_used`.
- **Failures:** `ocr.not_configured` (the folder or a language file is missing: install them, restart, retry the run), `ocr.timeout` (the pages took longer than `TimeoutSeconds`: send fewer pages or raise the limit), `ocr.failed` (Tesseract reported an error: keep the file for the developers). These fail the run and are not retried automatically. A page that is a JBIG2 or JPEG 2000 picture, or over 10,000 pixels a side / 40 megapixels, is skipped with an issue (`ocr_page_unsupported` / `ocr_image_too_large`); such an image uploaded on its own ends the run **Rejected** `data.extract_invalid` (`extract.image_unreadable` / `extract.image_too_large`).
- **A Worker that restarts while reading a scan:** OCR runs native code on files from outside. A malformed picture that crashes it stops the Worker process; the Windows service restarts it and the run is tried again, at most three times, then ends Failed. If that happens, keep the file and report it.
- **Accuracy:** 300 DPI office scans read well; phone photos, low resolution, stamps over text and handwriting read poorly. For handwriting use a vision model: see "Handwriting" in B8k2. Leave Extract fields' "When the document was scanned" on **Always send it to review** unless tests on the bank's own documents show otherwise.
- **Temporary files:** while a JPEG is decoded it is briefly in the temporary folder of the Worker's service account (`lp.*.tmp`), and removed when it is closed. Only that account should be able to read the folder. PNG and TIFF stay in memory.

### B8k2. AI connections (local and self-hosted AI, and cloud providers)

An administrator adds one in **Configuration, Connections, New connection, authentication AI provider** ([ADR 0087](adr/0087-ai-provider-connections.md), [ADR 0088](adr/0088-more-cloud-ai-providers.md)). **Not tried with any real cloud provider; of model servers only Ollama was tried, with Test connection**: do item 6 before relying on it.

1. **Before the upgrade:** look for workflows, and `Assistant:Connection`, that reach a model server with a **public** address. They stop with `ai.address_not_internal` until its network is listed (item 3).
2. **Apply the migrations** `AiConnections` (adds `connections.AiConnections` and `connections.AiConnectionTests`) `MoreAiProviders` (widens two columns; no data changes) `CustomRestAi` (adds two empty columns) and `AiConnectionPrompts` (adds one column: off for cloud connections, on for the bank's own servers) and run `tools/db/least-privilege.sql` again **before** starting the new Worker.
3. **Worker settings:**

   ```json
   "AiConnections": {
     "CloudEnabled": false,
     "CloudProviders": [ "azure-openai" ],
     "InternalNetworks": [ "203.0.113.0/24" ]
   }
   ```

   `CloudEnabled` is the main switch for cloud providers and is off by default. `CloudProviders` lists the ones the bank has approved: `azure-openai`, `openai`, `anthropic`, `google-gemini`, `aws-bedrock`. Without a list, or with an empty one, only Azure OpenAI is approved. `InternalNetworks` lists the bank's own networks that use public addresses; leave it empty otherwise. The Worker doesn't start with a value it can't read.
4. **Every cloud provider** needs the bank's own approval first (outsourcing, data protection, how long the provider keeps data). The Worker needs outbound https to its host. Set a spending limit at the provider; Verso has none.

   | Provider | Host | Before you create the connection |
   |---|---|---|
   | OpenAI | `eu.api.openai.com`, `us.api.openai.com` or `api.openai.com` | For Europe, OpenAI must approve the account, and the OpenAI project must be created for that region |
   | Anthropic | `api.anthropic.com` | No processing in the EU. For Claude in the EU use AWS Bedrock |
   | Google Gemini | `aiplatform.eu.rep.googleapis.com`, `aiplatform.us.rep.googleapis.com` or `aiplatform.googleapis.com`, and `oauth2.googleapis.com` | A project with Vertex AI switched on, and a service account that may only call models (role Vertex AI User), with a JSON key |
   | AWS Bedrock | `bedrock-runtime.<region>.amazonaws.com` | An IAM user with only the policy below, and an access key |

   For Bedrock, list only the approved models. An `eu.` id needs both its inference profile and the model in every region the profile uses:

   ```json
   { "Version": "2012-10-17", "Statement": [ { "Effect": "Allow", "Action": "bedrock:InvokeModel", "Resource": [
     "arn:aws:bedrock:eu-central-1:<account id>:inference-profile/eu.<model id>",
     "arn:aws:bedrock:eu-*::foundation-model/<model id>" ] } ] }
   ```

   **Azure OpenAI:** use a Data Zone or Standard deployment: a Global one may process data in any region. The Worker needs outbound https to the resource and, for a Microsoft Entra application, to `login.microsoftonline.com`.
5. **What may use it:** a cloud connection allows nothing until an administrator chooses workflows, Suggest mappings or the Assistant. Documents are **not** masked. Every request is in the audit twice: `AiCloudRequestSent` before it leaves, `AiCloudRequestAnswered` with the outcome.
   **Suggest mappings** sends field names only, but since [ADR 0092](adr/0092-suggest-mappings-for-other-steps.md) also database parameter names, column headers and partner form field names. A cloud connection that already allows it covers these too; switch it off if those names shouldn't leave the bank.
   **Run AI prompt** ([ADR 0089](adr/0089-run-ai-prompt-step.md)) needs a permission of its own, "Allow Run AI prompt in those workflows", also on connections that already allow the workflow: a prompt can send any field its author names. The publish audit lists each prompt and its fields under `aiPrompts`. Runs that end Rejected `data.prompt_invalid` or `data.prompt_needs_review` list the reasons in the step's issues.
   **Check data with AI** ([ADR 0091](adr/0091-check-data-with-ai-step.md)) also needs its own permission, "Allow Check data with AI in those workflows": the step usually sends whole records. It only points out problems, and a person decides about each one in a Human review. "No problems found" doesn't prove that the data is right, so don't make it the only control: use its exact rules or Validate data for sums, dates and account numbers. Before using it for real, try it on at least 100 made-up records, half of them with a planted error, and count what it misses and its false alarms. The publish audit lists the checked paths, rules and notes under `aiChecks`. Apply the migration `AiConnectionChecks` before the new API and Worker start.
   **Redact data** ([ADR 0094](adr/0094-redact-data-step.md)) hides personal details in a copy of the values a workflow passes on. Its exact rules need no model. With "Also ask an AI model", it sends the values, still holding names, to a model server **inside the bank**: a cloud connection is refused (`redact.cloud_not_allowed`) whatever it allows. There is no switch of its own; the connection must allow the workflow. **Masked is not anonymous**: a model misses names, more of them in Greek, and nothing in the run shows it. Tell reviewers to read the whole copy, not to click it through. The originals stay in the run's data, and a step that sends all of the data sends them too. Before using it for real, mask at least 100 made-up texts, half in Greek, with the model you plan to use, and count what it missed. The publish audit lists the masked paths and rules under `redactions`. No migration and no setting is needed.
   **Write with AI** ([ADR 0093](adr/0093-write-with-ai-in-the-template-designer.md)) lets template authors ask for the wording of a letter or email. It has its own switch, "Allow Write with AI", which is off for cloud connections. Field names and the author's description are sent, never sample data, but Verso can't tell whether an author types customer details into the description: tell authors not to. The text goes to every customer who gets the template, so someone should read it carefully before it is published. Test the model first, above all in Greek: a small local model wrote unusable Greek. Apply the migration `TemplateTextRequests` and the grants in `tools/db/least-privilege.sql` before the new API and Worker start.
   **Handwriting** ([ADR 0090](adr/0090-read-handwriting-with-a-vision-model.md)): Extract fields with "Scanned pages" set to **Printed and handwritten** sends pictures of up to five scanned pages. It needs OCR set up (B8k), a vision model ticked "Reads pictures", and "Allow page pictures in those workflows", which is off for cloud providers, also on connections that already allow the workflow. A picture shows everything on the page, with signatures and photos. The model can misread handwriting in a way that looks right, so every such document waits for a Human review: tell reviewers to compare names, amounts and account numbers with the document. Before using it for real, test it with at least 30 made-up handwritten forms in each language. Several pictures are slow on a server without a GPU: give the step up to 120 seconds.
   **Local and self-hosted AI** (Ollama, vLLM, a custom OpenAI-compatible API, a custom REST AI endpoint): the server needs https with a certificate Windows trusts on the Worker, and a private address or a network listed in item 3. Ollama has no https of its own, so put a reverse proxy in front of it. `localhost` is refused. For a custom REST endpoint, write the JSON it takes and where the answer is in the reply; the form starts with an example in the form of Ollama's own `/api/generate`. The reply must be JSON in one piece, so switch streaming off.
6. **Test connection** sends one made-up invoice to the model you choose. Test every approved model, then run each workflow on synthetic documents. At Anthropic and AWS the first request of a step with a new field list can take about 90 seconds: give the step a time limit of 120 seconds.
7. **When runs fail:**
   - `ai.cloud_disabled`, `ai.provider_not_enabled`, `ai.use_not_allowed`, `ai.model_not_allowed`, `ai.pictures_not_supported`: a setting above. Fix it, then retry the run.
   - `ai.address_not_internal`: the server's address is outside the bank's networks (item 3), or a cloud provider's address was used without a connection of that provider.
   - `ai.bad_answer` on a custom REST endpoint: the answer path is wrong, or the answer was cut off or isn't the JSON object Verso asked for.
   - `ai.schema_too_large`: the step asks for too many fields. Most Claude and Bedrock models take 16, counting each list and its columns. Ask for fewer, or tick "Accepts large forms" for a model whose documentation allows more.
   - `api.token_failed` (Google): the service account or its key was disabled or deleted, or the server's clock is wrong. `api.unauthorized` (AWS): the access key, the policy, model access in that region, or the server's clock.
   - `ai.content_filtered`, `ai.refused`: the provider blocked the text or the model declined. The step takes `failed`; connect it to a person's review. Retrying normally gives the same answer.
   - `ai.answer_truncated` on a reasoning model: check that its kind is Reasoning.

### B8l. Generate XML (an XML document of the author's design)

[ADR 0073](adr/0073-generate-xml.md). The `generate-xml` step needs nothing set up: it fills the author's XML template from the run's data and the file becomes the run's document (`application/xml`), so Folder output, Upload to SFTP, Send email, Deliver via API and Archive take it. Print queue, Request e-signature, Protect PDF and Combine PDFs don't (PDF or Word only).

- **What the template can do.** Fields such as `{{invoice.number}}` in text and attribute values (encoded for XML), `v:each="list"` to repeat an element per item, `v:if="field"` to leave an element out when the field is empty (declare `xmlns:v="urn:verso:xml-template"`; Verso removes it from the file). Totals and formats (two decimals, dates) come from an earlier Transform data step: Verso writes values as they are in the data.
- **A run ended Rejected `document.data_incomplete`** at this step: the step result lists the issues with the data path, the element path and the template line, never a value. `xml.value_missing` (a field the data doesn't have; use `v:if` for an optional element), `xml.value_not_scalar` (a group or a list in a field; repeat it with `v:each`), `xml.list_invalid`, `xml.character_invalid`, `xml.too_many_items` (over 100,000 repeated elements), `xml.too_large` (over 25 MB), `xml.schema_invalid` (the file doesn't match the step's XSD at the element named).
- **Schema.** An optional XSD pasted into the step (one self-contained file, at most 200,000 characters, no `xs:include` / `xs:import` of another file; nothing is ever fetched). It is compiled at publish. Checking a file stops after 60 seconds (`xml.schema_timeout`, the run fails): a schema whose patterns are very slow is the cause.
- **Check:** run a workflow with the step and download the document from the run page or the Archive. The step result shows the file name, size, SHA-256, the number of repeated elements and whether the schema was checked; the publish audit records each step's template and the schema's SHA-256 and size under `xmlDocuments`.

### B8m. Generate JSON (a JSON document of the author's design, or the run's data as it is)

[ADR 0074](adr/0074-generate-json.md). The `generate-json` step needs nothing set up. It writes a JSON file that becomes the run's document (`application/json`), so Folder output, Upload to SFTP, Send email, Deliver via API (`document` body) and Archive take it. Print queue, Request e-signature, Protect PDF and Combine PDFs don't.

- **Two modes.** *A template of my own*: fields such as `"amount": {{p.amount}}` (written as JSON: text quoted, numbers exactly as in the data, groups and lists as their JSON, null as null) or `"ref": "INV-{{p.ref}}"` (written as text). Inside `[ ]`, `{ "v:each": "payments", "v:as": "p", "v:item": … }` repeats the item for each element of the list; `{ "v:if": "field", "v:value": … }` leaves a property or element out when the field is empty. *The data as it is*: the run's data at a path (all of it when empty), with Verso's own field names. Totals and formats come from an earlier Transform data step.
- **A run ended Rejected `document.data_incomplete`** at this step: the step result lists the issues with the data path and the JSON path of the output (such as `$.lines[2].amount`), never a value. `json.value_missing`, `json.value_not_scalar` (a group or a list inside quotes: write it as a whole value), `json.list_invalid`, `json.character_invalid` (an unpaired surrogate), `json.too_many_items` (over 100,000 repeated items), `json.too_large` (over 25 MB), `json.too_deep` (over 64 levels), `json.schema_invalid` (with the keyword and the schema path that failed).
- **Schema.** An optional JSON Schema pasted into the step (at most 200,000 characters). Verso checks a fixed subset of JSON Schema 2020-12 with its own code: `type`, `enum`, `const`, `properties`, `required`, `additionalProperties`, `items`, `minItems`, `maxItems`, `uniqueItems`, `minLength`, `maxLength`, `pattern`, `minimum`, `maximum`, `exclusiveMinimum`, `exclusiveMaximum`, `multipleOf`, `format` (`date`, `date-time`, `uuid`; others ignored), `allOf`, `anyOf`, `oneOf`, `not`, `$ref` to `#/$defs/…`. Any other keyword (such as `if` / `then`, `patternProperties`) is refused when the workflow is published, so a receiver's schema that uses one must be simplified. `$ref` never reaches another file or address. `pattern` runs as a .NET regular expression (close to, but not exactly, the ECMAScript dialect JSON Schema names), each match limited to 1 second; the whole check stops after 60 seconds (`json.schema_timeout`, the run fails).
- **Check:** run a workflow with the step and download the document from the run page or the Archive. The step result shows the file name, size, SHA-256, the mode, the number of repeated items and whether the schema was checked; the publish audit records each step's mode, template or data path, and the schema's SHA-256 and size under `jsonDocuments`.

### B8n. Generate CSV (a CSV file with one row per item of a list)

[ADR 0075](adr/0075-generate-csv.md). The `generate-csv` step needs nothing set up. It writes one row per item of a list, with the same column lines as Generate Excel (`Amount = amount | number`), and the file becomes the run's document (`text/csv`), so Folder output, Upload to SFTP, Send email, Deliver via API and Archive take it. Print queue, Request e-signature, Protect PDF and Combine PDFs don't.

- **The form of the file** is the receiver's: header row on or off, separator (comma, semicolon, tab, pipe), decimal mark (a comma needs another separator), date form for date columns, quoting (only when needed, as RFC 4180, or every field), CR LF or LF line ends, and encoding (UTF-8, UTF-8 with a byte-order mark, which Excel needs to show Greek, Windows-1253, ISO-8859-1). Numbers keep their own digits from the data; a missing or null value is an empty field.
- **Formulas.** Excel runs a field that starts with `=`, `+`, `-` or `@` as a formula when a person opens the file, and such a value can come from a customer. *Keep* (the default) writes the data exactly, for files a system reads: don't open those in a spreadsheet. *Neutralise* puts `'` before such text (never before a number), for files people open.
- **A run ended Rejected `document.data_incomplete`** at this step: the step result lists the issues with the row number, the column header and the data path, never a value. `csv.list_missing`, `csv.list_invalid`, `csv.row_invalid` (an item that isn't an object), `csv.value_invalid` (doesn't fit its column type), `csv.value_not_scalar` (a group or a list), `csv.character_invalid` (a control character, or a character the chosen encoding can't hold: choose UTF-8, nothing is ever replaced), `csv.too_many_rows` (over 100,000), `csv.too_large` (over 25 MB).
- **Check:** run a workflow with the step and download the document from the run page or the Archive. The step result shows the file name, size, SHA-256, rows, columns and encoding; the publish audit records each step's list, columns, separator, decimal mark, encoding and formulas setting under `csvFiles`.

### B8o. Generate text (a plain text file from a template: reports, print files, fixed-width records)

[ADR 0076](adr/0076-generate-text.md). The `generate-text` step needs nothing set up. The author types the file as it should look, with `{{path | filter}}` pieces; lines between `{{#each list as p}}` and `{{/each}}` repeat per item, lines between `{{#if path}}` and `{{/if}}` (optional `{{else}}`) are written only when the value is filled; block lines stand alone and are never written. The file becomes the run's document (`text/plain`, `.txt`, `.dat` or `.prn`), so Folder output, Upload to SFTP, Send email, Deliver via API, Archive and a ZIP pack take it. Print queue, Request e-signature, Protect PDF and Combine PDFs don't.

- **Fixed-width files.** `left:N` / `right:N` / `center:N` pad with spaces, `zeros:N` pads a number with zeros (sign first), `implied:N` writes N implied decimals without a point, `decimals:N` exactly N decimals, `date:yyyymmdd` (and six other fixed forms), `count` and `sum:field` for trailer totals. **Nothing is rounded**: a value with more decimals than allowed is refused; round it in a Transform data step first. Numbers are never cut; text is cut to its width only when "A value longer than its width" is set to cut. A record length makes every line exactly that long, and is required with no line ends (mainframe files). The Parse step's `fixed` layout (ADR 0069) reads such a file back.
- **Encodings:** UTF-8 (with or without a byte-order mark), Windows-1253, ISO-8859-1, and EBCDIC IBM037 / IBM875. A character the encoding can't hold is refused, never replaced.
- **A run ended Rejected `document.data_incomplete`** at this step: the step result lists the issues with the template line, the item numbers and the data path, never a value. `text.value_missing`, `text.value_not_scalar`, `text.value_invalid` (a filter that doesn't suit the value, or would have to round), `text.value_too_long`, `text.list_invalid`, `text.character_invalid` (a line break or control character in a value, or a character the encoding can't hold), `text.record_length`, `text.too_many_items` (over 100,000), `text.too_large` (over 25 MB).
- **Check:** run a workflow with the step and download the document from the run page or the Archive. The step result shows the file name, size, SHA-256, lines, items and encoding; the publish audit records each step's template, line ends, record length, encoding and file name under `textFiles`.

### B9. Print queue

The `print-queue` step ([ADR 0007](adr/0007-print-queue.md)) makes the **Worker** write a PDF and a small job file into a spool folder that the print system (or the print house's import job) picks up. Workflow authors type only a queue **key**; the folder behind it is yours to set. Without a matching queue, a run reaching the step fails with `print.queue_unknown`.

1. **Create one folder per queue** on a local disk or file server, for example `\\fileserver\verso\print\cyprus-print-nightly`. Never use a drive or share root.
2. **Grant the Worker's service account** (for example the gMSA `CORP\svc-verso-worker$`) **Modify** on it (it creates and renames files there). No passwords are stored in Verso.
3. **Configure the Worker** (`appsettings.Production.json` or service environment variables). Keys are 2 to 64 lower-case letters, digits and `-`; tell workflow authors the keys:

   ```json
   "Print": {
     "Queues": {
       "cyprus-print-nightly": { "Name": "Cyprus Print Services, nightly", "Path": "\\\\fileserver\\verso\\print\\cyprus-print-nightly" },
       "limassol-inhouse":     { "Name": "In-house printer, Limassol",     "Path": "D:\\Verso\\print\\limassol" }
     }
   }
   ```

   Every Worker needs the same queues, because any Worker may run a step. Restart the Worker after changing them.
4. **The print system's side.** For each job it finds `{jobId}.json` (written last, so the PDF is already complete). The JSON names the PDF (`file`) and says how to print it (`envelope`: `dl-window` or `c4`, `duplex`, `fileName`, `sha256`). It should delete both files after taking the job. Ignore files ending in `.tmp`.
5. **Check:** run a workflow with a Print queue step and look in the folder for the two files; the step result in the execution history shows the job id.
6. **Limits:** `queued` means the files are in the folder, nothing comes back from the print system; PDFs only; one copy.

### B9b. Printers and the Print document step

An administrator can add a printer in **Configuration, Connections, New connection, authentication Printer (IPP)**, and a Print document step with it prints the run's PDF straight on that printer ([ADR 0084](adr/0084-print-document-ipp.md)). **Tested only against a scripted printer on the same computer, not a real one**: do the checks in item 9 before relying on it.

1. **Apply the migration** `PrinterConnections` (adds `connections.PrinterConnections`, `connections.PrinterConnectionTests` and `ingestion.PrintJobs`) and run `tools/db/least-privilege.sql` again **before** starting the new Worker.
2. **What the printer must offer:** IPP over TLS (`ipps`, TLS 1.2 or 1.3) and PDF. Verso never prints without encryption and doesn't convert the document. A print server that accepts PDF over `ipps`, such as CUPS, can stand in front of other printers. Whether a Windows print server accepts PDF this way has not been tried.
3. **Firewall:** the Worker needs to reach the printer on its port, usually 631. Loopback and link-local addresses are always refused.
4. **Recommended in production:** set `PrinterConnections:AllowedServers` in the Worker's configuration, for example `"PrinterConnections": { "AllowedServers": [ "printer1.bank.example" ] }`. Anything else fails with `print.server_not_allowed` before anything connects.
5. **The certificate.** Most printers have a self-signed one. Run Test connection, compare the thumbprint it shows with the one on the printer's own admin page, then pin it. A printer that renews its certificate stops with `print.certificate_mismatch` until the new thumbprint is confirmed and pinned.
6. **Test connection prints nothing.** It shows whether the printer accepts PDF and which paper, trays, sides and colours it offers, and fills in the tray list in the designer. Run it again after a tray is added.
7. **Switch "Allow workflows to print" on** (off by default, audited). Off, runs fail with `print.not_allowed` before anything connects. Jobs already sent are still followed. Choose printers in a controlled area: Verso has no release by PIN or badge.
8. **Failures:**
   - `print.outcome_unknown`: the job was sent but not clearly answered, so it may have been printed. It is never sent again automatically. Look for the job name from the message (`verso-` and 32 characters) in the printer's job list or log, and retry the run only if it wasn't printed.
   - `print.job_cancelled`, `print.job_aborted`, `print.not_finished`, `print.result_unknown`: how a job the run waited for ended. **Retrying prints again**, so check the printer first. After `print.not_finished` the job may still be in the printer: Verso doesn't cancel it.
   - `print.option_not_supported`: the printer doesn't offer one of the step's settings; compare them with Test connection.
   - "The printer has stopped and needs attention" on a waiting run: paper, a jam or a pause. The run goes on by itself once the printer does.
9. **Check on each new printer model:** Test connection, one double-sided job, one job with the tray empty, and one job cancelled at the printer, all with "The step is done when" set to finished. If finished jobs end as `print.result_unknown`, the printer forgets them too quickly: use "The printer accepts the job" for it.

### B9c. Seals and the Seal PDF step

A Seal PDF step signs the run's PDF with a certificate of the bank ([ADR 0085](adr/0085-seal-pdf.md)). **Tested only with synthetic certificates, not with a real one, a hardware module, a real timestamp server or Adobe Reader**: do the check in item 6 before relying on it. No migration and no new grants.

1. **Get a certificate** from the bank's certificate team: for digital signatures, with an RSA key of at least 3072 bits or an ECDSA P-256 / P-384 key. For recipients outside the bank to see it as trusted, it must come from an issuer their PDF reader trusts. Whether a seal is *qualified* depends on the certificate, the device that holds its key and the provider: ask legal.
2. **Install it on every Worker server** in `Local Computer\Personal`, with the private key marked **not exportable** or held on the hardware module. Install its intermediate certificates too: Verso downloads nothing. Give the Worker's service account **Read** on the private key (certlm.msc, All Tasks, Manage Private Keys). The key must work without a PIN window.
3. **Set up the seal** in the Worker's configuration and restart the Worker:

   ```json
   "Sealing": { "Seals": { "bank": { "Thumbprint": "<SHA-256, 64 hex characters>", "TimestampUrl": "", "Workflows": [ "invoices" ] } } }
   ```

   - The thumbprint is the certificate's **SHA-256**, not the SHA-1 that Windows shows: `(Get-Item Cert:\LocalMachine\My\<sha1>).GetCertHashString('SHA256')`.
   - `Workflows` holds workflow **keys**; an empty list allows none. List only workflows that already exist, and take a key out when its workflow is deleted: the key becomes free and someone else could use it.
   - `StoreLocation` may be `CurrentUser` for the service account's own store.
4. **Timestamps** are off until `TimestampUrl` names an RFC 3161 server the bank approved. It gets a hash of the signature, never the document. Its issuer must be trusted by Windows on the Worker for timestamping. When it doesn't answer, the step is retried and then the run fails; Verso never seals without the timestamp instead.
5. **Watch the Worker's log at start-up**: it names a seal that can't be used, and one whose certificate ends within 60 days. To renew, install the new certificate and change the thumbprint. Documents sealed before stay as they are.
6. **Check:** seal a synthetic document, open it in Adobe Acrobat Reader and look at the signature panel. Then check it with the European Commission's DSS validator, with synthetic data only.
7. **Limits:** a sealed PDF can't be locked with a password or combined, and a document a customer signed can't be sealed. Checking a seal many years later needs long-term data (PAdES B-LT) that Verso doesn't add.

### B9d. Return document: answering a submission with its file

A system can submit data and get the generated document in the same call ([ADR 0086](adr/0086-return-document.md); the contract is in [api.md](api.md#waiting-for-the-document)). **Not tried behind a real reverse proxy or with a real Entra application token**: do the check in item 4 before relying on it.

1. **Database first:** apply the migration `ReturnDocument` (one empty column on `executions.Executions`) before the new API and Worker start. No new grants.
2. **The calling system** needs its own Entra app registration with the **Operator** app role assigned to the *application* (client credentials). Give each system its own: only the identity that submitted a run can collect its document.
3. **Time limits:** every proxy in front of the API (ARR, a load balancer, the caller's own client) must wait longer than `Limits:MaxWaitSeconds` (30, at most 60). A proxy that gives up first shows its own error; the run goes on and the same request can be sent again.
4. **Check:** submit synthetic data with `Prefer: wait=20` through the proxy, as the calling system. Expect 200, `Verso-Result: document` and the PDF.
5. **Many 202 answers** mean runs take longer than the wait, or all waiting places are taken (then the answer has no `Preference-Applied` header). Look at the run times in history, then at `Worker:JobWorkers`. It isn't meant for large batches.
6. **What leaves Verso:** a document the workflow doesn't archive can be collected by its submitter for `Limits:ReturnedDocumentHours` (24). The audit entry `DocumentReturned` is the lasting record. After that the API refuses it, but the file stays in `Documents:RootPath/staging`: Verso doesn't clean up unarchived documents yet.

### B10. File upload

The `file-upload` step ([ADR 0023](adr/0023-file-upload-step.md)) lets a signed-in **Operator or Admin** upload one file from the workflow list (the card's menu, **Upload file…**) to a published, active workflow that starts with a File upload step. The **API** checks the file (type by extension **and** leading bytes, size, empty file) and keeps the bytes in the database (`ingestion.Uploads`, `varbinary(max)`); it never writes the document folder. The **Worker** copies the file into the document store when the run starts and drops the database copy. Types: PDF, XML, CSV, JSON, TXT, PNG, JPG, TIFF (`.tif` or `.tiff`, read page by page through OCR by Extract fields and Classify document, [ADR 0068](adr/0068-ocr-scanned-documents.md) addendum 1), XLSX (an Excel workbook is checked by reading it, and the run gets its first sheet as CSV text, [ADR 0063](adr/0063-excel-workbooks.md)). There is **no portal** (staff only) and **no malware scanning** (owner decision): a harmful file whose type, size and leading bytes check out passes through to later steps and recipients.

1. **Apply the migration** (`dotnet tool run dotnet-ef database update --project src/Verso.Infrastructure --startup-project src/Verso.Api`: `FileUploads` creates `ingestion.Uploads`, nothing else changes) and, on a locked-down database, run `tools/db/least-privilege.sql` again (the API may insert, update and delete upload rows; the Worker may update and delete them). Without it every upload fails with HTTP 500.
2. **IIS request limits for the upload route.** The API raises its own request limit for `POST /api/v1/workflows/{key}/uploads` only, to `Limits:MaxUploadBytes` + 1 MB (27,262,976 bytes with the default), in code, per request; the ASP.NET Core module (in-process) honours it, and every other route keeps the 2 MB cap (`Limits:MaxRequestBodyBytes`). IIS **request filtering** checks first: its `maxAllowedContentLength` (default **30,000,000** bytes) is above 27,262,976, so nothing needs changing with the default ceiling. If you raise `Limits:MaxUploadBytes`, raise `maxAllowedContentLength` for that route only (a `<location path="api/v1/workflows">` element with `<security><requestFiltering><requestLimits maxAllowedContentLength="…" /></requestFiltering></security>` in the site's `web.config`, or the same in IIS Manager, Request Filtering, Edit Feature Settings), to at least the new ceiling + 1 MB. A body above it is refused by IIS with 404.13 before Verso sees it. **Not verified on a production IIS**: try one upload at the ceiling after deploying. The ARR reverse proxy for `/api/*` must allow the same size.
3. **Settings** (API: `appsettings.Production.json` or app pool environment variables; Worker: its configuration):

   | Setting | Where | Default | Meaning |
   |---|---|---|---|
   | `Limits:MaxUploadBytes` | API | `26214400` (25 MB) | The largest file the server takes, whatever the step says. |
   | `Limits:UploadsPerMinute` | API | `30` | Uploads per signed-in user and minute, separate from submissions (429 with `Retry-After`). |
   | `Uploads:Retention` | every Worker (same value) | `1.00:00:00` (24 hours) | How long an upload no run has taken is kept (the API does not use it). Write days as `d.hh:mm:ss`: `24:00:00` means **24 days**. A value outside 1 minute to 7 days stops the process at start with an error naming the setting. |

   Raising `Limits:MaxUploadBytes` above 25 MB has no effect for new workflow versions: the largest choice in the step's "Largest file" is 25 MB, and a step's limit is never above that choice.

4. **Database size and memory.** Each waiting upload is a row of up to 25 MB; the bytes are dropped once the run takes the file. Backups and the transaction log grow with upload volume. **API memory per upload in progress:** about 2 × the file size while it is read (pooled chunks, then one array), so about 50 MB for a 25 MB file; the type checks add almost nothing (they read the bytes in place). A text file (XML, CSV, TXT, JSON) of at most 3,000,000 bytes is also decoded for the run's `content`, which adds up to about 4 × its size (measured: 12.2 MB for a 3 MB CSV); a larger text file is never decoded. So the peak is about 2 × the file size, or about 6 × for a text file of up to 3 MB (about 18 MB). **Residual risk:** the only limit on parallel uploads is 30 uploads per minute **per user** (`Limits:UploadsPerMinute`); there is **no global concurrency limit**, so N people uploading 25 MB files at the same moment need about N × 50 MB of API memory. Watch the API's memory if many people upload large files at once.
5. **Retention.** Every Worker runs a pass every hour: a Staged upload older than `Uploads:Retention` is set **Expired** and its bytes dropped when its run exists (that run then fails `upload.expired`), and deleted when no run exists. Taken and Expired rows keep their metadata (name, size, SHA-256, who, when), so the duplicate rule still works. The audit keeps `FileUploaded` (who, workflow, name, size, SHA-256) and `FileUploadRejected` (who, workflow, the rule).
   **The copy in the document store is not cleaned up.** When a run takes the file, the Worker writes it to `Documents:RootPath/staging/<execution id>/<step id>.<ext>`; nothing deletes that copy yet (the staging cleanup after an Archive step only removes generated documents), so it stays until a cleanup is decided (open question 5 of ADR 0023). These files **are the uploaded data**: give the `staging` folder the same access protection and backup treatment as the archived documents, and delete old ones only by hand and only after their runs have finished.
6. **Finding a stuck or expired upload.** Start from the run in Executions: a run that fails `upload.expired` waited longer than the retention (usually no Worker was running) and a run that fails `upload.missing` points at a file that is not its own (see C2). In the database, `SELECT Id, WorkflowId, ExecutionId, FileName, Size, Sha256, Status, UploadedBy, CreatedAt FROM ingestion.Uploads WHERE ExecutionId = '<run id>'` (or by `WorkflowId` and `CreatedAt`; the run's key is `upload:<Id without dashes>`) shows the row: `Staged` (waiting for its run), `Taken` (the Worker has it, bytes dropped) or `Expired`. Many `Staged` rows mean the Worker is not running or not picking runs up (C2, "Runs stay Queued"). Never read or copy the `Content` column outside a test system: it is the uploaded file.

### B10b. Archives: ZIP, 7z and RAR files as input

The Folder input, SFTP folder input, FTPS folder input, File upload and Email inbox can unpack archives ([ADR 0072](adr/0072-zip-input.md)). Each file inside is checked as if it had arrived alone and, except for Email inbox, starts its own run. Archives are read in memory and never written to disk.

**Formats:**
- ZIP is read by .NET itself.
- 7z and RAR (addendum 1) are read by **SharpCompress 0.50.12** in `Verso.Archives`. Unlike the other format libraries, which only the Worker loads, `Verso.Archives` is loaded by **the API too**, because File upload unpacks in the API.

**Turned on per step:**
- Folder, SFTP and FTPS inputs: "ZIP files" set to unpack, and "Archive formats" set to "ZIP, 7z and RAR" for 7z / RAR.
- File upload and Email inbox: `ZIP`, `7Z` or `RAR` in the accepted types, listed together with the types allowed inside.

There is no server setting.

1. **Limits:** up to 100 files per archive, each within the step's own file limit, and up to 100 MB (and 100 × the archive's size) unpacked in total, counted while reading. Unpacking one archive must finish within 30 seconds (`zip.timeout`). API memory for an uploaded archive is about the archive plus everything unpacked from it (at most 100 MB) while it is checked.
2. **Refused:**
   - password-protected archives and archives with encrypted names (`zip.encrypted`; Verso never asks for or keeps a password);
   - RAR archives split into several files (`zip.multi_volume`);
   - names with `..`, a root or a drive (`zip.entry_name`);
   - archives inside archives;
   - damaged files (`zip.unreadable`).

   A refused archive goes to the input's failed folder, or the upload is answered 400, with the code in the audit (`FileRejected`, `SftpFileRejected`, `FtpsFileRejected`, `FileUploadRejected`). A successful one is audited `ZipUnpacked`: counts, format and the archive's SHA-256, never names.
3. **Known advisory, guarded.** SharpCompress 0.50.12 has one unfixed advisory, **GHSA-7JCQ-G98G-83V5**: a 7z file can make it reserve the memory its header declares before the size is checked.
   - **The guard:** Verso checks every 7z file's start header itself before the library sees it (`SevenZipGuard`: the next header must lie inside the file and be at most 1 MB).
   - **CI won't warn you:** on 2026-12-24 `dotnet list package --vulnerable` did not report this advisory (it was found on cve.now), so the check in `tools/ci.ps1` passes.
   - **To act:** when SharpCompress publishes a stable release that fixes it, update the pin in `Directory.Packages.props` (with the owner's approval, like any version change) and keep the guard.
4. **Not tried:** compressed or solid RAR files and archives made by WinRAR (tests use hand-built stored RAR files), and 7z files from tools other than 7-Zip 22.01.

### B11. Forms: files on staff forms, and customer forms through personal links

**Files on staff forms** ([ADR 0070](adr/0070-form-conditions-lists-files.md)) use the File upload staging (B10): the same `Limits:MaxUploadBytes`, `Limits:UploadsPerMinute` and `Uploads:Retention`, and the same IIS request filtering limit, now also for `POST /api/v1/workflows/*/form-files`. A file staged for a form that was never sent is expired by the hourly pass. Apply the migration `FormFileUploads` (it adds `Kind` and `Position` to `ingestion.Uploads` and creates `ingestion.FormRequests`) and run `tools/db/least-privilege.sql` again (the API gets UPDATE on `ingestion.FormRequests`).

**Customer forms** ([ADR 0071](adr/0071-public-customer-forms.md)) are the only part of Verso a person outside the bank reaches. Keep them off until every step below is done.

1. **Reverse proxy.** Publish to the internet **only** these paths of the Verso site, and nothing else (no `/api/*`, no `/hubs/*`, no other SPA route):
   - `/f/*` (the form page: the SPA's `index.html`),
   - `/assets/*` (the SPA's scripts, styles and fonts),
   - `/api/v1/public/*` (the two form endpoints).

   The proxy must pass the client's address in `X-Forwarded-For`. Without it, every customer shares the proxy's address and one rate-limit budget.
2. **API settings:**

   | Setting | Default | Meaning |
   |---|---|---|
   | `PublicForms:Enabled` | `false` | The public endpoints answer 404 while false. |
   | `PublicForms:PerAddressPerMinute` | `10` | Requests per client address and minute (429 with `Retry-After`). |
   | `PublicForms:ProofOfWorkBits` | `16` | Work the browser does before each send (about a second on a phone; each extra bit doubles it). |
   | `PublicForms:DailyCapPerWorkflow` | `500` | Customer answers per workflow per UTC day (429 `form.daily_cap`). |
   | `ForwardedHeaders:KnownProxies` | empty | IP addresses of the reverse proxies whose `X-Forwarded-For` is trusted. Empty: the header is ignored. |
   | `Secrets:MasterKey` | (required) | Already set for connections; the API uses it to check challenges. |

3. **Worker settings:** `PublicForms:BaseUrl`, the https address customers open (for example `https://forms.example-bank.test`), and the same `Secrets:MasterKey` as the API. Without either, a Create form link step fails the run `form_link.not_configured`. **Changing the master key invalidates every open link** (the token is derived from it).
4. **Check** after deploying, from outside the bank: open a link made by a test workflow, send it, open it again (it must say the link is no longer valid), and confirm `https://<public host>/api/v1/workflows` and `/` other than `/f/*` are not reachable.
5. **Tracing a customer answer.** The audit has `FormLinkCreated` (request id, target workflow) on the run that made the link and `PublicFormSubmitted` (request id) on the customer's run; `ingestion.FormRequests` keeps every link with its status (`Open`, `Used`, `Expired`), the run that made it and the run it started. Carried values are emptied once a link is used or expires. Neither the token, the answers nor the customer's address is logged or audited.

---

## Part C. Operations

### C1. Logs and correlation

Both processes write JSON log lines (timestamp, level, category, message, scopes). Every API request has a **correlation id**: the caller's `X-Correlation-Id` when well-formed, otherwise a new one, returned in the response header. A submission stores it on the execution, and every Worker log line for that run carries `CorrelationId` and `ExecutionId`, so one id follows a run through both processes. Request logs hold method, path, status and duration only. **No payload values are ever logged.** Tests check that on every submission path, and the E2E suite checks the real processes' output.

### C2. Failures

| Symptom | What to do |
|---|---|
| Run **Rejected** | The data is wrong (the run view lists each failed rule). The sender corrects it and submits again with a new Idempotency-Key. Not retryable. |
| Run **Failed** | A technical error persisted through 3 attempts (storage, Chromium, timeout); read the failed step's error. Fix the cause, then retry from the run view or `POST /api/v1/executions/{id}/retry` (Operator/Admin). |
| Run **Failed** with a `db.*` or `sql.*` code at a Query database step | A non-retryable code is not retried automatically: an author problem (`sql.*`, `db.bad_column`, `db.result_too_large`, a permission or column error) or a connection problem (`db.login_failed`, `db.server_not_allowed`, `db.password_unreadable`). Fix the step or connection, publish, then retry the run. Retryable codes (`db.timeout`, `db.unreachable`) are retried like other technical errors. Missing or non-scalar parameter data ends the run **Rejected** (`data.query_invalid`). |
| A run resumed after an approval or a Worker restart shows different database data | By design: rows are not stored, so the Query database step **runs its SELECT again** on resume (an object may become an array, or a result may vanish). If that re-query fails the run ends **Failed**; retry it from the run view. |
| Run **Failed** at a Write to database step with code `write.outcome_unknown`, or any failed Write to database step whose message says "The outcome is unknown" | The statement may or may not have changed data (the Worker stopped or crashed while it ran, or a timeout, a lost connection or a failed commit came after it was sent). **Check the target table first**, by the business key the statement writes (for example the customer number in the audit row), and look at what the run's data says it should have written. If the change is there, do **not** retry: fix the run's later steps by hand or leave it. If it is not there, or the SQL is idempotent (`INSERT ... WHERE NOT EXISTS`, setting a value), retry. **Retry (the run view's Retry button or `POST /api/v1/executions/{id}/retry`, Operator or Admin) runs the write again**, by your decision: Verso never repeats a write by itself, and never retries it automatically. A Worker that is lost or stopped while a write is in progress leaves the step Running; the next time the run is picked up it is failed with `write.outcome_unknown` without sending the statement again. This is also reported after a stop that came before the statement was sent (Verso cannot tell). A Succeeded write is not run again when a run resumes after an approval or a restart; inside a For each the run resumes only over an unchanged list (otherwise `loop.items_changed`, below). |
| Run **Failed** at a Write to database step with `db.writes_not_allowed` | The connection's "Allow workflows to change data" is off. Nothing was sent and the password was not read. Ask an administrator to switch it on in Configuration, Connections (only for a connection whose login can write just the tables the flow needs, [setup.md section 8](setup.md)), then retry. |
| Run **Failed** with `db.too_many_rows_affected` | The statement would have changed more rows than the step's "Most rows to change". It was rolled back, nothing changed. Fix the statement's WHERE (or raise the limit if intended), publish, retry. Rows changed by cascades or by triggers with `SET NOCOUNT ON` are not counted. |
| Run **Failed** with `db.rows_affected_unknown` | The server did not report a row count for the statement, so the cap cannot be checked and the statement was rolled back. This needs the session itself to report no count, typically `SET NOCOUNT ON` made the default for every session on the server (the `user options` server setting); a trigger's own `SET NOCOUNT ON` only hides the trigger's counts, not the statement's. Ask the database administrator to change that default, then retry. |
| Run **Failed** at a For each step with `loop.items_changed` | The loop contains a Write to database step, and the list it repeats over was not the same when the run resumed (after an automatic retry of a later step, an approval or a Worker restart) as when it started: typically a Query database step before the loop read again and found fewer rows (the writes already marked some as done), other rows, or the same rows in another order (a SELECT without ORDER BY). Matching the items by position again could skip an item or write one twice, so nothing in the loop ran. Writes already made for earlier items stay in the database. **Check the target table** for what was written, then **submit the data again** if the remaining items still need processing: a new run writes every item again, so prefer idempotent SQL. A Retry of this run compares the list again and fails the same way unless the data is back as it was. |
| Run **Failed** with an `api.*` code at a Fetch from API step | The Worker called the API through the connection and the call failed; the code says why (rows below). Verso's messages never carry the address, a value or the API's text. **Retried automatically** (three attempts): `api.timeout`, `api.unreachable`, `api.server_error` (HTTP 5xx), `api.rate_limited` (429). **Not retried:** everything else; fix the cause, then retry the run from the run view or `POST /api/v1/executions/{id}/retry`. |
| `api.unauthorized` | The API refused the credentials (HTTP 401 or 403). Check the connection's key or login in Configuration (type a new secret, press Test connection), that the key may read that path, and that it has not expired. Then retry. |
| `api.rate_limited` | The API answered HTTP 429 and the retries ran out. Wait, lower how often the flow runs (or ask the API owner for a higher limit), then retry. |
| `api.server_error` | The API answered HTTP 5xx three times. Check the API's status, then retry. |
| `api.timeout` / `api.unreachable` | The answer did not arrive within the step's time limit (the limit covers the token request, the call and the reading of the answer), or the Worker could not connect. Check the Worker server's egress to the host (firewall, proxy, DNS) and raise the step's time limit if the API is slow; then retry. |
| `api.not_json` / `api.response_too_large` | The answer is not JSON (a missing content type and `text/json` are refused too; XML and text are not supported) or is larger than the step's "Largest answer" (1 to 256 KB). Check the path and the API's answer; raise the limit or ask the API for less; publish the workflow again, then retry. |
| `api.host_not_allowed` | The connection's host (or its OAuth token host) is not in `ApiConnections:AllowedHosts` on the Worker. Add it ([setup.md section 9](setup.md)), restart the Worker, retry. Nothing was sent and the secret was not read. |
| `api.bad_request` | The path, a query value or a stored address is not valid (for example a stored address the save rules would refuse, or a query parameter named like the connection's own API key). Fix the step or the connection, publish, retry. |
| `api.token_failed` | The OAuth token endpoint refused or did not answer. An HTTP error or an unusable answer from the token endpoint is not retried (an unreachable or stalled token endpoint gives the retryable `api.unreachable` / `api.timeout`): check the client id, secret and token address in the connection, press Test connection, then retry. |
| `api.client_error`, `api.connection_unavailable`, `api.secret_unreadable`, `api.certificate_untrusted`, `api.blocked_address`, `api.redirect_not_followed` | Other 4xx answer (check the path and values); the connection is unknown or switched off; the secret cannot be decrypted (the master key `Secrets__MasterKey` differs: type the secret again); the API's certificate authority is not trusted by the Worker server; the host resolves to a blocked address; the API redirected (redirects are never followed: use the final address as the connection's base address). Fix, then retry. |
| Run **Rejected** with `data.fetch_invalid` (Fetch from API) | The data could not make a valid request: a value for the path or a query line is missing or null, is a list or a group of fields, or the path piece is empty, `.` or `..` or has an incomplete Unicode character, or the **resolved, percent-encoded path would be longer than 500 characters** (each non-ASCII character takes 6 to 12 characters once encoded; shorten the value or the template). **Nothing was sent.** The step's issues name the data paths, never the values. Fix the input and submit it again with a new Idempotency-Key (not retryable). |
| Run **Failed** with `fetch.restore` | A run resumed after an approval, a retry or a Worker restart fetches the answer again (it is never stored); the second fetch failed, found nothing, or could not be merged. The API's answer may have changed meanwhile. The step stays Succeeded; fix the cause (the message names the failure), then retry the run: it resumes at that step. |
| Run **Failed** with `fetch.answer_unsupported` / `fetch.answer_too_deep` | The API's answer holds an incomplete Unicode character, or is nested too deeply to be added to the run's data. The same answer fails again: ask the API for less (a narrower path or query), or a flatter answer. |
| Run **Failed** with `fetch.data_not_object`, `fetch.bad_path` or `fetch.bad_query` | The run's data is not an object (a result can only be merged into an object), or the step's path or query setting is invalid (a workflow definition changed outside Verso). Fix the data or the step, publish, retry. |
| Run **Failed** at a Send SMS step with `sms.outcome_unknown`, or any failed Send SMS step whose message says "The outcome is unknown" | The SMS **may or may not have been sent**: the Worker stopped or crashed during the send (`sms.outcome_unknown`; also reported after a stop that came just before the request, Verso cannot tell), or after the request left there was a timeout (`sms.timeout`, or `execution.timeout` "while the message was being sent"), a lost connection (`sms.connection_lost`), an HTTP 5xx (`sms.server_error`), an answer Verso doesn't understand (`sms.unexpected_answer`), a 400 that says the request is a duplicate (`sms.duplicate_request`), or an unexpected failure (`sms.unreachable` with this wording). **Before anything else, look the message up in Brevo's log** (Transactional, SMS, logs) by its **tag** `verso-<first 12 hex characters of the execution id, without dashes>-<iteration>` (iteration `0` outside a For each, `1`, `2`, ... for the items inside one; two Send SMS steps of the same run and item share the tag, compare the time). If it was sent, **do not retry**: a retry sends it again (the customer gets two messages); finish the run's remaining work by hand or leave it. If it is not in the log, retry (the run view's Retry button or `POST /api/v1/executions/{id}/retry`, Operator or Admin): the step sends once more, by your decision. Verso never resends by itself and never retries a Send SMS step automatically; a Succeeded send is not repeated when a run resumes. |
| Run **Failed** at a Send SMS step with a known `sms.*` code (nothing was sent) | `sms.sending_not_allowed`: the connection's "Allow workflows to send SMS" is off; an administrator switches it on (Configuration, Connections), then retry. `sms.marketing_not_allowed`: the connection is of type marketing; use a transactional connection, publish, retry. `sms.connection_unavailable`: the connection is unknown or switched off. `sms.host_not_allowed`: its host is not in `SmsConnections:AllowedHosts` on the Worker. `sms.bad_request`: its stored base address is not a valid https address. `sms.secret_unreadable`: the API key can't be decrypted (the master key differs; type the key again). `sms.text_needs_unicode`: the text has a character outside the GSM 7-bit set and the connection has Unicode off; switch Unicode on, or change the template, then retry. `sms.tag_invalid`: an internal check (report it). `sms.unauthorized` (401 / 403: check the key in Brevo), `sms.insufficient_credits` (top up the Brevo account), `sms.rate_limited` (429: wait), `sms.invalid_recipient` (Brevo itself refused the number: check the customer's number in the data), `sms.client_error` (another 4xx; Brevo may also refuse the tag this way, see ADR 0022), `sms.redirect_not_followed`, `sms.unreachable` with "could not be reached" (DNS, firewall or proxy: the connection was never opened), `sms.certificate_untrusted`, `sms.blocked_address`: fix the cause, then retry. **None of these is retried automatically**, and nothing was sent. |
| Run **Rejected** with `data.sms_invalid` (Send SMS) | The data could not make a valid message, nothing was sent for this step: a value for the number or the text is missing or null (`sms.value_missing`), is a list, a group of fields or a number too large to write (`sms.value_invalid`), the text holds a control or invisible character or is empty or longer than 480 characters once filled in (`sms.text_invalid`), the number is not an international number of 8 to 15 digits (`sms.recipient_invalid`), or its country is not among the connection's allowed prefixes (`sms.country_not_allowed`, also when the list is empty). The issues name the data path or the rule, never the number or the text. Fix the data (or ask an administrator to allow the country) and submit again with a new Idempotency-Key (not retryable). **Inside a For each the whole run is rejected**: messages already sent for earlier items stay sent, so a new submission of the same list **sends them again**; remove the items already handled first. |
| Run **Failed** at a For each with `loop.items_changed` and a Send SMS step in the loop | As for a Write to database step (the `loop.items_changed` row above): the list was not the same when the run resumed, so nothing in the loop ran and no message was sent twice. Messages already sent for earlier items stay sent. **Check Brevo's log** (by the tag, above) for what was sent, then submit the data again with only the remaining items: a new run sends every item again. |
| Run **Failed** at a File upload step with `upload.expired` | The uploaded file waited longer than `Uploads:Retention` (default 24 hours) before a Worker took it, usually because no Worker was running; the retention pass dropped its bytes. Not retryable: start the Worker, then **upload the file again** (the same file is accepted again as a new run). How to look at the row: B10 item 6. |
| Run **Failed** at a File upload step with `upload.missing` | The run's data names an upload that is not this run's own file: typically a run submitted as JSON (`POST …/executions`) whose data has a top-level `upload` object, or an upload of another workflow. Nothing was taken. Upload the file through the workflow's **Upload file…** action instead, or remove the `upload` object from submitted data. |
| An upload is refused (400 / 409 / 413) | The dialog shows the reason: a type the step does not accept or content that does not match its extension (`upload.type_not_allowed`, `upload.content_mismatch`), an empty file (`upload.empty`), a file above the step's limit (`upload.too_large`), or a workflow that does not take uploads (`upload.not_available`: inactive, unpublished, or not starting with File upload for staff). Each refusal is audited as `FileUploadRejected` with the rule. A 404.13 page from IIS means the body is above `maxAllowedContentLength` (B10 item 2). |
| Runs stay **Queued** | No Worker is running or it can't reach the database. Queued runs start once a Worker is up; lost jobs are re-queued within about 3 minutes. |
| Download returns 409 `document.integrity_failed` | The archived file no longer matches its recorded SHA-256. Nothing is served. Restore the file from backup (C3) and investigate. |
| API won't start: "Auth:Entra:TenantId … not configured" | Configure Entra (B4). |
| 401 for everyone | Wrong tenant or client id, or the token's audience isn't the API registration. |
| 403 for a user | The user lacks the Verso role (B3). |
| Folder input: workflow shows **Access denied** or **Folder unavailable** | The Worker's account lacks Modify on the folder, or the share is unreachable from the Worker's server. Fix it, then press **Test access**. Files wait; nothing is lost. |
| Files pile up in the processed folder's `.verso-inflight` | Their runs are still Queued or Running (see C2 above), or the destination is unreachable (the workflow's recent files show "Not moved yet"). They are moved once that is fixed. |
| A file landed in the failed folder | Read `<name>.error.json` next to it. `file.duplicate`: the same data already ran. A Failed run can be retried from the run view, but its file stays in the failed folder. |

### C3. Backup and restore

- **What to back up:** the SQL database (templates, workflows, executions, audit, archive records and Hangfire jobs) and the document folder (`archive\yyyy\MM\*.pdf`). Neither is useful without the other.
- **Database:** full backups plus transaction log backups (recovery model FULL), at the bank's usual RPO.
- **Documents:** back up the folder at least as often as the database, and **after** the database backup. A document is written to the folder before its archive record is committed, so a folder backup taken after a database backup contains every document that backup references.
- **Restore:** restore the database first, then the folder to its configured path. Afterwards, every archive record's file must exist and match its SHA-256 (the API checks this on each download). Files without a record (a run that crashed before committing) are harmless.
- Archive records and audit entries are write-once in the database (B2). True WORM storage depends on the production storage target, which is still open (plan D6).

### C4. Retention

Each archive record keeps `retentionUntil` (7 or 10 years from archiving, or permanent, set per workflow). The MVP records it only: **nothing is deleted at expiry.** Disposal is a later, separate decision.

### C5. Upgrades

1. Back up (C3).
2. Stop the Worker service. Queued runs wait; running ones resume after the restart, without duplicate documents.
3. Apply migrations as the deploy identity (B2), then re-run `tools/db/least-privilege.sql`.
4. Deploy the API, the SPA and the Worker. A new Playwright version needs a new Chromium bundle (B5).
5. Start the Worker and run the smoke test (B6).

**`InputStepWatches`** ([ADR 0095](adr/0095-several-inputs-of-one-kind.md)): stop the API too before applying it, and deploy the API, the SPA and the Worker together. The versions before it can't write the poll state and uploads as this migration keys them, and the workflow list changed its contract. No new grants. Schedules and polls continue where they were.

**`ErpConnector`** ([ADR 0096](adr/0096-erp-connector.md)): stop the API and every Worker before applying it. No new grants.

**`SharePointConnections`** ([ADR 0097](adr/0097-sharepoint-files-and-lists.md)): stop the API and every Worker before applying it, then re-run `tools/db/least-privilege.sql` (new tables).

**`SharePointListInput`** ([ADR 0097](adr/0097-sharepoint-files-and-lists.md)): two empty columns on `ingestion.SharePointWatches`. Stop the API and every Worker before applying it. No new grants.

**`AzureBlobConnections`** ([ADR 0098](adr/0098-azure-blob-storage.md)): stop the API and every Worker before applying it, then re-run `tools/db/least-privilege.sql` (new tables).

**`S3Connections`** ([ADR 0099](adr/0099-amazon-s3.md)): stop the API and every Worker before applying it, then re-run `tools/db/least-privilege.sql` (new tables).
