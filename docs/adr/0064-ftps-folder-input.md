# ADR 0064: FTPS connections and an FTPS folder input

- Status: accepted and implemented (2026-12-23); awaiting acceptance.
- Extended by [ADR 0080](0080-upload-to-ftps.md) (2026-12-27): an "Allow workflows to upload" switch and an Upload to FTPS step.
- Requested by the product owner on 2026-12-23 ("from FTP / FTPS: retrieve files from remote servers?", then "proceed"). Owner decisions the same day: FluentFTP 55.1.0 approved (MIT, no dependencies, pinned, Worker only, in a new project `Verso.Ftp`); **FTPS only**, plain FTP is never used; **folder input only** in this change (uploading to an FTPS server may follow later).
- One new package (FluentFTP). One migration (which also lets the ADR 0057 delete procedure remove an FTPS watch row). New endpoints `/api/v1/ftps-connections` and `/api/v1/ftps-connection-options`.

## Context

Verso reads files from local and network folders (ADR 0001) and from SFTP servers (ADR 0044). Some partners only offer FTP over TLS (FTPS). SSH.NET does not speak FTP, and plain FTP sends the login and the files unencrypted, which a bank can't accept.

The SFTP folder input already settles how a polled remote folder works: a watch row per workflow taken with a conditional update, a run key that makes a second run impossible, files moved to a processed or failed folder, a failure audited once per outage. This ADR applies the same rules to FTPS. Only the connection differs: TLS with a server certificate instead of SSH with a host key.

## Decision

### 1. FTPS connections

Administrators add an FTPS connection in Configuration, Connections, authentication "FTPS (FTP over TLS)". It is stored in `connections.FtpsConnections`, deactivated and never deleted:

- `key` (`^[a-z0-9][a-z0-9-]{1,63}$`), `name`, `host` (a name or address, no user, port or path), `port` (default 21, or 990 for implicit TLS), `userName`;
- `encryption`: `explicit` (AUTH TLS on the normal port, the default) or `implicit` (TLS from the first byte). There is no "none" and no fallback: a server that refuses TLS is `ftps.tls_not_available`;
- `password`: write-only, AES-256-GCM encrypted with `Secrets__MasterKey` (context `ftps-connection:<key>`), never returned;
- `certificateThumbprint` (optional): the SHA-256 of the server's certificate, 64 hex characters (colons and spaces are accepted and removed);
- `timeoutSeconds` 1..120 (default 20);
- **"Allow workflows to read files"** (`allowReading`), off by default. Changing it asks for confirmation and is audited `FtpsConnectionReadingChanged` (`{ key, allowReading }`).

Every change is audited with field names, never values: `FtpsConnectionCreated`, `FtpsConnectionUpdated`, `FtpsConnectionSecretChanged`, `FtpsConnectionDeactivated`, `FtpsConnectionActivated`. `GET /api/v1/ftps-connection-options` gives workflow authors the key, name and `allowsReading` of active connections, never the host or the login.

### 2. How the Worker talks FTPS

Only the Worker connects, through `Verso.Ftp` (FluentFTP):

- **TLS 1.2 or 1.3 only.** The data channel is always encrypted (PROT P), and Verso never sends CCC to drop encryption after signing in.
- **The server's certificate is checked before the login is sent.** With a pinned thumbprint, the certificate must have exactly that thumbprint (self-signed allowed), on the control and every data connection. Without one, the certificate must chain to a root the Worker's Windows trusts and name the connection's host; revocation is checked online, and an unknown revocation status (no access to the list) is accepted. A refused certificate is `ftps.certificate_mismatch` (pinned) or `ftps.certificate_untrusted` (not pinned), and nothing else is sent.
- **The host is resolved once.** Link-local, multicast and unspecified addresses are refused (`ftps.blocked_address`), as for SFTP (ADR 0040); loopback is allowed. The connection goes to that address and the certificate is checked against the typed host name. Optional `FtpsConnections:AllowedServers` limits the hosts.
- **Passive mode only, to the same address.** Data connections use EPSV, or PASV with the address the server gives ignored (FluentFTP's `PASVEX`). A server can't steer a data connection to another machine. Active mode is never used.
- No client certificates, proxies or FluentFTP logging (its log could name paths and users).

**Test connection** makes the Worker connect, check the certificate, sign in and count the entries of the login's folder. Nothing is written or moved. The result shows the thumbprint of the certificate the server presented (public), so an administrator can compare it with the one the partner gave and pin it. Tests are kept 24 hours (`connections.FtpsConnectionTests`).

### 3. The FTPS folder input

A new input step `ftps-folder` ("FTPS folder") has the settings of the SFTP folder input with a connection (ADR 0044, point 2): `connection` (required), `folder`, `pattern`, `poll`, `processedFolder`, `failedFolder`, under the same rules. It has no simulated mode: it is a new step and always names a connection.

The Worker's `FtpsPollingService` (every 15 seconds) polls it exactly as ADR 0044, points 3 to 8, describe, with these names:

- watch rows in `ingestion.FtpsWatches`, options section `FtpsInput` (`MaxFilesPerPoll` 25, `MaxListedPerPoll` 1,000, `MaxFileBytes` 10 MB, `MinFileAge` 1 minute, `Lease` 5 minutes);
- checks before any traffic, in order: active (`ftps.connection_unavailable`), reading switched on (`ftps.reading_not_allowed`), host allowed (`ftps.server_not_allowed`), password readable (`ftps.secret_unreadable`, decrypted last);
- run key `ftps:` + 32 hex of a SHA-256 of the connection, folder, file name, size and change time; actor `verso.ftps-folder` ("FTPS folder");
- `.json` object as the data, `.xml` / `.csv` as `{ content }`, `.xlsx` as the CSV text of its first sheet (ADR 0063); rejections `file.empty`, `file.unsupported_type`, `file.invalid_json`, `file.too_large`, `file.data_refused`, `workbook.*`;
- audit `FtpsFilesReceived` (counts), `FtpsFileRejected` (reason), `FtpsPollFailed` (once per outage); publish audit `ftpsReads` (node id, connection, folder, pattern, processed and failed folders).

File contents, names and the server's answers never go to logs or audit.

### 4. Change times

The minimum file age and the run key need a file's change time. Verso asks for times in UTC: MLSD where the server has it, otherwise MDTM for each listed file (both are UTC by RFC 3659). A server with neither gives the time of its LIST answer, often in its own time zone; such a server makes the one-minute settle check early or late by its offset. Senders that write under a temporary name and rename are safe either way. A file whose time the server doesn't give at all counts as changed at 1970-01-01 UTC: it is read at the next poll (no settle wait), and its run key still holds its name and size, so it is never run twice while it stays in the folder.

### 5. Moving files

A move is RNFR / RNTO into the target folder. Some FTP servers let a rename replace an existing file, so Verso first checks whether the target name exists and, if so, uses the run key's first 8 hex characters before the extension, as ADR 0044 does. A file another process creates under that name between the check and the rename could be replaced; the processed and failed folders should be written by Verso only.

### 6. Migration and grants

`FtpsFolderInput`: the tables `connections.FtpsConnections`, `connections.FtpsConnectionTests` and `ingestion.FtpsWatches`, and the procedure `workflows.DeleteNeverRunWorkflow` (ADR 0057) now also deletes the workflow's `FtpsWatches` row. Additive only. `tools/db/least-privilege.sql` gets the same grants and denies as SFTP connections: the Worker updates and deletes tests but never inserts them or changes a connection, the API never deletes tests, nobody deletes a connection. The schema-level grants cover the watch table.

## Consequences

- Partners on FTPS can drop files that start runs, and the bank's login, data and files are always encrypted. A partner offering only plain FTP can't be used.
- The partner's login needs to list and read the folder and rename into the processed and failed folders. A login limited to those folders is the real protection, as for SFTP.
- The certificate is checked against the typed host name, but the TLS connection is opened to the resolved address, so no host name is sent in TLS (no SNI). A server that picks its certificate by SNI shows its default one, which then fails the check: pin its thumbprint or use a host that answers without SNI.
- Some FTPS servers require the data connection to resume the control connection's TLS session. Windows (the supported host) resumes sessions, so these work there; this has not been tried against such a server.
- Only fake-client tests; nothing is verified against a live FTPS server.
