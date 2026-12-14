# ADR 0040: SFTP connections and a real Upload to SFTP step

- Status: accepted and implemented (2026-12-13); awaiting acceptance.
- Requested by the product owner on 2026-12-13 ("fix Upload to SFTP"). The integration, the package and the connection type were approved on 2026-12-06, together with the other simulated steps: "SSH.NET package approved (MIT, Worker only, pinned); SFTP connection type with host-key pinning, then Upload to SFTP, then the SFTP folder input." The build order put SFTP after Deliver via API; the owner asked for it first.
- New package: SSH.NET **2026.0.1** (MIT, published 2026-11-14), Worker only. Its dependencies are BouncyCastle.Cryptography (already present through MailKit) and Microsoft.Extensions.Logging.Abstractions. One migration.
- Not in this ADR: the SFTP folder **input** (reading files from a partner's server). It stays simulated and needs its own ADR (built 2026-12-14 in [ADR 0044](0044-sftp-folder-input.md)).

## Context

The Upload to SFTP step has been simulated since 2026-11-12. It takes a host and a folder, uploads nothing, and its result says `simulated: true, uploaded: false`. A run ending in it shows Succeeded although nothing reached the partner, and print houses and partner banks still take files over SFTP.

The other real integrations show the shape this needs (ADR 0016, 0017, 0018, 0024):

- an administrator creates the connection in Configuration, Connections;
- the secret is write-only and encrypted with `Secrets__MasterKey`;
- Test connection makes the Worker do the least it can;
- a per-connection switch, off by default, lets workflows use it;
- the package lives in a Worker-only project, so the API never loads it.

SFTP adds one risk the others don't have: **the server's identity**. SSH has no certificate authority. A client that accepts whatever host key it is shown would hand the password, and the bank's documents, to anyone who can redirect the connection. The owner therefore asked for host-key pinning.

## Decision

### 1. SFTP connections

A new connection type, stored in `connections.SftpConnections`:

| Setting | Rule |
|---|---|
| `key` | As for the other connections (`^[a-z0-9][a-z0-9-]{1,63}$`), never changes |
| `name` | 1–100 characters |
| `host` | A host name or address (letters, digits, `.`, `-`, `_`), no user, no port, no path |
| `port` | 1–65535, default 22 |
| `userName` | 1–100 characters, no control characters |
| `authMethod` | `password` or `private-key`, never changes after creation |
| secret | The password, or the private key (OpenSSH or PEM text, at most 16 KB). Write-only, AES-256-GCM with the master key, context `sftp-connection:<key>` |
| passphrase | Private key only, optional, write-only, encrypted the same way (its own column) |
| `hostKeyFingerprint` | `SHA256:` + 43 base64 characters, as `ssh-keygen -lf` prints it. Empty is allowed when saving, but such a connection can't upload |
| `timeoutSeconds` | 1–120, default 20 |
| `allowUploads` | "Allow workflows to upload to this server". Off by default; only an administrator changes it, after a confirmation; audited `SftpConnectionUploadsChanged` |

Connections are deactivated, never deleted. Audit: `SftpConnectionCreated`, `…Updated` (changed field names only), `…SecretChanged`, `…UploadsChanged`, `…Deactivated`, `…Activated`.

Endpoints, following the mailbox connections:

- `/api/v1/sftp-connections` (list, create, update, deactivate, activate, tests), administrators only;
- `/api/v1/sftp-connection-options` (key, name, whether uploads are allowed), for workflow authors.

### 2. Host-key pinning

- The Worker compares the server's host key with the pinned SHA-256 fingerprint **before it signs in**. On a mismatch it disconnects (`sftp.host_key_mismatch`), and neither the password nor the key is sent.
- **Test connection** connects, checks the host key, signs in and lists the root folder's entries (counted only, no names kept). Nothing is written.
- **When no fingerprint is pinned**, the test stops after reading the host key. It fails with `sftp.host_key_not_pinned` and shows the fingerprint the server presented, so the administrator can compare it with the one the partner gave them and pin it. The dialog's "Use this fingerprint" button only fills in the field; the administrator still saves.
- **On a mismatch** the test shows both fingerprints. The dialog warns that a changed key can mean someone is intercepting the connection, and that the new key must be confirmed with the partner first.
- Fingerprints are public information: they are kept in test results and shown. No other data from the server is kept.

### 3. Where the Worker may connect

- The host is resolved once. Link-local (169.254.0.0/16, fe80::/10), unspecified and multicast addresses are refused (`sftp.blocked_address`), and the connection goes to the resolved address, so a second lookup can't change it.
- Loopback is **allowed**, unlike API connections. An SFTP connection carries no data from the run into the address, an administrator types the host, and a local test server is a reasonable setup.
- The optional `SftpConnections:AllowedServers` (Worker setting) limits the hosts further: `sftp.server_not_allowed`.

### 4. The step

New settings of `upload-sftp`, all optional so that steps saved before keep working:

- `connection`: an SFTP connection, picked from a dropdown. **"None (simulated)"**, the empty value, keeps the old behaviour, so every step saved before stays simulated. The old `host` setting is shown only then (`x-showWhen` `filled: false`).
- `folder` (unchanged pattern): the remote folder, starting with `/`. A `..` segment is refused at design time. The folder must exist: Verso never creates folders (`sftp.folder_not_found`).
- `fileName`: a template such as `INV-{{invoice.number}}.pdf`. Empty means the document's own file name. Once resolved, it must be 1–200 characters of letters, digits, space, `.`, `-` and `_`, must not start with `.`, and must not contain `..`.
- `ifExists`: `fail` (the default) or `overwrite`.

The step uploads **the run's current document** (the last Generate PDF, DOCX, HTML email or Combine step on the path), read back from the store with its SHA-256 checked, as Print queue does. Without one it fails `sftp.no_document`, not retried.

Ports are `success` and `failed`. `failed` covers only faults in the data. An unconnected `failed` ends the run Rejected with `data.sftp_invalid`:

- a field in the file-name template that has no value, or a resolved name that breaks the rule above (nothing is sent);
- the target file already exists and `ifExists` is `fail` (`sftp.file_exists`). The temporary file is removed.

### 5. How the file is written

1. Connect, check the host key, sign in, check the folder exists.
2. Write the bytes to `<folder>/.verso-<32 hex>.part`. The hex is derived from (execution, step, iteration) as for print jobs, so a retry overwrites its own temporary file. Then check its size on the server.
3. Rename it to the final name:
   - `overwrite`: use `posix-rename@openssh.com` when the server offers it (it replaces atomically); otherwise delete the old file and rename.
   - `fail`: check that the target is absent, then rename (plain SFTP rename never overwrites).

A partner who reads the folder never sees a half-written file under the final name, as long as it ignores dot-files and `.part` files (the runbook asks partners to).

### 6. Retries: never twice

- **Until the rename is sent**, failures are retried like any other technical failure: unreachable, timeout, a dropped connection, a server error while writing. Nothing has appeared under the final name yet.
- **Once the rename is sent**, any failure leaves the outcome unknown. It is never retried: `sftp.outcome_unknown`, with a message telling the operator to check the folder before retrying.
- The step joins `NodeCatalog.ChangesOutsideWorld`, so the ADR 0020 rules apply as they are:
  - a step found Running fails the run with `sftp.outcome_unknown`;
  - a succeeded upload is not repeated on resume;
  - a For each containing one is fingerprinted (`loop.items_changed`);
  - shutdown and the run's time limit are treated as for writes.
- Configuration faults are not retried and fail the run Failed: `sftp.connection_unavailable`, `sftp.uploads_not_allowed`, `sftp.host_key_not_pinned`, `sftp.host_key_mismatch`, `sftp.server_not_allowed`, `sftp.blocked_address`, `sftp.secret_unreadable`, `sftp.login_failed`, `sftp.permission_denied`, `sftp.folder_not_found`.

### 7. Checks in the Worker, in order

All of these run before the secret is decrypted, except the last:

1. the connection exists and is active;
2. uploads are allowed;
3. a fingerprint is pinned;
4. `AllowedServers`;
5. then decrypt the secret, resolve the host, connect, compare the host key, and sign in.

The SSH.NET calls are behind `ISftpClient` in the new Worker-only project `Verso.Sftp`. `SftpUploadService` in Application does the checks and is the only caller.

### 8. What is kept, logged and audited

- The step result holds `{ connection, folder, fileName, sizeBytes, replaced, durationMs }`.
- Each upload is audited as `SftpFileUploaded`, with the execution, step, iteration, connection key, folder, file name and size.
- The publish audit records `sftpUploads`: the connection key, folder, file-name template and `ifExists` of each real step.
- Never kept or logged: the secret, the passphrase, the server's messages (Verso uses its own wording per code) and the file's bytes.

### 9. Migration and grants

- Migration `SftpConnections` adds `connections.SftpConnections` and `connections.SftpConnectionTests`.
- Grants follow the mailbox connections: the Worker reads connections and runs tests, the API creates and changes connections and requests tests, and nobody deletes a connection.

## Consequences

- Upload to SFTP becomes a real outward integration. The login is the real protection: give it write access to the partner's drop folder only (a chroot on the server). The step can't reach outside what the login can.
- A partner that rotates its host key breaks uploads until an administrator pins the new fingerprint. This is intended.
- Tests use a fake client for the engine, the service's checks, Test connection and the least-privilege grants; the SSH.NET client itself is tested only up to the network (blocked addresses, a name that does not resolve, an unreadable key, a closed port, a server that does not speak SSH). **Nothing was verified against a live SFTP server**: none was available on the development machine (no OpenSSH server, Docker or WSL distribution).
- `overwrite` on a server without `posix-rename@openssh.com` deletes the old file before renaming. If the rename then fails, the old file is gone and the new one is not in place; the run fails `sftp.write_failed` (not retried) and the temporary file is removed. OpenSSH servers offer the extension.
- The host rule has no `:`, so an IPv6 address can't be typed as the host; a host name that resolves to IPv6 works (IPv4 is preferred when both exist).
- The SFTP folder input stays simulated.
