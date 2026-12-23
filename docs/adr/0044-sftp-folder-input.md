# ADR 0044: A real SFTP folder input

- Status: accepted and implemented (2026-12-14); awaiting acceptance.
- Requested by the product owner on 2026-12-14 ("proceed", the next item of the 2026-12-06 approvals). The integration was approved on 2026-12-06: "SSH.NET package approved (MIT, Worker only, pinned); SFTP connection type with host-key pinning, then Upload to SFTP, then the SFTP folder input." ADR 0040 built the first two and left this one simulated.
- No new package (SSH.NET 2026.0.1 from ADR 0040). One migration. No new endpoint; two fields added to existing DTOs.

## Context

The SFTP folder input has been simulated since 2026-11-13. It takes a host, a folder, a pattern and a poll interval, connects to nothing, and runs only start when someone posts data to the submit endpoint. Partner banks and print houses still drop their files on SFTP servers, and the bank has to fetch them.

Everything needed already exists:

- the SFTP connections of ADR 0040, with host-key pinning, the write-only encrypted secret and the Worker-only `Verso.Sftp` project;
- the shape of a polled input, from the Email inbox (ADR 0024) and the Database query input (ADR 0025): a watch row per workflow taken with a conditional update, a run key that makes a second run impossible, a failure audited once per outage;
- the Folder input's rules for files (ADR 0001, addendum 3): a JSON object is the run's data; XML and CSV become `{ "content": "<text>" }` for a Parse step.

## Decision

### 1. A second switch on SFTP connections

SFTP connections get **"Allow workflows to read files"** (`allowReading`), off by default and for every existing connection, separate from "Allow workflows to upload". Reading pulls a partner's files into the bank and then moves them on the partner's server, so an administrator decides it per connection. Changing it asks for confirmation in the dialog and is audited `SftpConnectionReadingChanged` (`{ key, allowReading }`). The card shows "Reading on". `sftp-connection-options` adds `allowsReading`.

### 2. The step

An SFTP folder input with a `connection` (dropdown; "None (simulated: nothing is read)" keeps every step saved before simulated, with its `host`) is real:

- `folder` (required): the folder to read, starting with `/`.
- `pattern`: a file pattern such as `*.xml` (`*` and `?`, letters, digits, `.`, `_`, `-`, at most 100 characters, case-insensitive). Empty reads every file.
- `poll` ("Check for files"): every minute, every 5 minutes (default) or hourly. (Changed 2026-12-23 on the owner's request "should be like folder input": the Folder input's choices, every minute, every 5 minutes, every 15 minutes, hourly or custom with `pollMs` in milliseconds, at least 15,000 because the polling service looks for due checks every 15 seconds and each check signs in to the partner's server, at most a day; a custom choice without milliseconds is the error `config.required` on `pollMs`. Steps saved before keep their value.)
- `processedFolder` (default `/inbound/processed`) and `failedFolder` (default `/inbound/failed`), shown only with a connection: where a file goes after it started a run, or when it can't. Both are required, must differ from the read folder, and must exist: Verso never creates folders.

Folders are checked at design time (`/`-rooted, safe characters, no `.` or `..` parts). The host moves from the schema's required fields to the graph rules: a step without a connection still needs one.

### 3. The poll

The Worker's `SftpPollingService` (every 15 seconds) looks at every active workflow whose latest published version starts with such a step. When the step's interval has passed and no other Worker holds it (`ingestion.SftpWatches`, one conditional update with a lease of `SftpInput:Lease`, 5 minutes), it:

1. checks the connection, in order, before any network traffic: active (`sftp.connection_unavailable`), reading switched on (`sftp.reading_not_allowed`), host key pinned (`sftp.host_key_not_pinned`), host allowed (`sftp.server_not_allowed`), secret readable (`sftp.secret_unreadable`, decrypted last);
2. signs in, the host key compared before the login is sent (ADR 0040);
3. lists the folder: regular files only, never names starting with `.` (a `.part` file being written by Verso's own uploads or another sender), at most `SftpInput:MaxListedPerPoll` (1,000). It keeps the files that match the pattern and **were not changed in the last `SftpInput:MinFileAge` (1 minute)**, oldest first;
4. for each new file, at most `SftpInput:MaxFilesPerPoll` (25) per poll, reads it (at most `SftpInput:MaxFileBytes`, 10 MB; the size is checked before the download and again after it), starts ONE run, then moves the file to the processed folder.

The run is started through the submit path with the actor `verso.sftp-folder` ("SFTP folder"), as the other inputs do. The step itself passes the submitted data on.

### 4. Never a second run

The run key is `sftp:` + 32 hex of a SHA-256 of the connection key, folder, file name, size and change time. It names nothing. A file whose run already exists is not read again, only moved again: this covers a move that failed after the run started. Two Workers racing on one file: the second insert fails on the run key and that Worker leaves the file alone.

A file the same partner drops again later with a new size or time is a new file and starts a new run. Deduplicating content is the Deduplicate step's job (ADR 0033).

### 5. Files that can't start a run

`file.empty`, `file.unsupported_type` (not `.json`, `.xml` or `.csv`), `file.invalid_json` (not a JSON object), `file.too_large`, and `file.data_refused` (over the run data limit or depth) are audited `SftpFileRejected` (`{ workflowKey, connection, reason }`) and the file is moved to the failed folder. Nothing about its content is recorded.

### 6. Moving

A move renames the file into the target folder. When the target already has a file of that name, the moved file gets the run key's first 8 hex characters before its extension (`invoice-1a2b3c4d.xml`); nothing is ever overwritten. A failed move is logged (code only) and tried again at the next poll. A rejected file whose move failed is rejected (and audited) again at the next poll until it can be moved.

### 7. Failures

A poll that can't connect, sign in or list (`sftp.unreachable`, `sftp.timeout`, `sftp.login_failed`, `sftp.host_key_mismatch`, `sftp.permission_denied`, `sftp.folder_not_found`, `sftp.read_failed`, …), or whose workflow is no longer startable (`sftp.workflow_unavailable`), records the code on the watch and is tried at the next interval. `SftpPollFailed` (`{ workflowKey, connection, code }`) is audited once per outage; the next successful poll ends it. A poll that started runs is audited `SftpFilesReceived` (`{ workflowKey, connection, started }`, counts only).

### 8. What is kept, logged and audited

File contents, names and the server's answers never go to logs or audit; only codes, counts and keys do. The file's data is the run's input, kept like any other submission. Publishing a workflow records `sftpReads` (node id, connection, folder, pattern, processed and failed folders) in the publish audit.

### 9. Migration and grants

`SftpFolderInput`: the column `connections.SftpConnections.AllowReading` (bit, default 0) and the table `ingestion.SftpWatches`. Additive only. The existing schema-level grants of `tools/db/least-privilege.sql` cover the new table (the Worker selects, inserts and updates watches, never deletes them); no grant change.

## Consequences

- A partner's files start runs without anyone posting them. Every workflow saved before keeps its simulated step until an author picks a connection, and nothing is read until an administrator switches reading on.
- The partner's login needs to read the folder and rename into the processed and failed folders. A chrooted login limited to those folders is the real protection, as in ADR 0040.
- Files are moved, never deleted. Cleaning the processed and failed folders is the partner's or the bank's job.
- The one-minute settle time is the only guard against reading a file still being written by a sender that writes under its final name. Senders that write to a temporary name and rename are safe.
- Only fake-client tests and the SSH.NET code up to the network; nothing is verified against a live SFTP server, as for ADR 0040.
