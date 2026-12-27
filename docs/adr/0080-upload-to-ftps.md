# ADR 0080: Upload to FTPS: deliver the run's document to an FTPS server

- Status: **accepted** (2026-12-27: the owner approved sending files over FTPS and the defaults of open questions 2 to 4) and **implemented the same day; implementation accepted by the owner 2026-12-27**. Details are under [Implementation notes](#implementation-notes).
- Requested by the product owner on 2026-12-27, after asking whether the app supports remote file delivery over FTP / FTPS. Claude answered that Verso can receive files over FTPS but not send them, and the owner asked for this ADR.
- Extends ADR 0064 (FTPS connections). Follows ADR 0040 (Upload to SFTP).
- New package: none (FluentFTP 55.1.0 is already approved, Worker only). Migration: `FtpsConnectionAllowUploads` (adds one column). No new endpoints; three existing FTPS models get one more field, so the OpenAPI snapshot and the generated types change.

## Context

Verso delivers documents over SFTP (ADR 0040), to folders (ADR 0059), by email and by API. A partner that accepts files only over FTPS can't be served. ADR 0064 built FTPS connections for reading and left uploading for later.

Most of the work is already decided:

- ADR 0064 settles how Verso connects: TLS only, the certificate checked before the login is sent, and passive data connections to the same address only.
- ADR 0040 settles how a file is delivered: a temporary name, a size check, a rename, and never a second delivery by itself.

One thing differs. **Renaming over SFTP never replaces an existing file. Over FTP, it depends on the server:** some replace the file silently and others refuse. FTP also has no command that means "rename only if the name is free". Section 4 deals with this.

## Decision

### 1. A switch on the FTPS connection

FTPS connections get **"Allow workflows to upload"** (`allowUploads`):

- It is off by default, and off for every existing connection.
- Only an administrator can change it, after a confirmation. The change is audited as `FtpsConnectionUploadsChanged` (`{ key, allowUploads }`).
- It is separate from "Allow workflows to read files". A connection can allow either, both or neither.

`allowUploads` is added to the save request and to `FtpsConnection`. When it is left out of an update, the saved value stays. `ftps-connection-options` gets `allowsUploads`, so the designer can warn about a connection that doesn't allow uploads.

**Test connection does not change.** It signs in and counts entries, and writes nothing. It therefore doesn't prove that the login may write.

### 2. The step

A new step `upload-ftps` ("Upload to FTPS"), in the Output group, with the ports `success` and `failed`:

| Setting | Rule |
|---|---|
| `connection` | An FTPS connection, picked from a dropdown. Required |
| `folder` | The remote folder, starting with `/`, with the rules of Upload to SFTP. It must exist; Verso never creates folders |
| `fileName` | A template such as `INV-{{invoice.number}}.pdf`, with the rules of Upload to SFTP. Empty means the document's own name |
| `ifExists` | `fail` (default) or `overwrite` |

- It uploads **the run's current document**, whatever its type, after checking its SHA-256. After Protect PDF, that is the locked copy.
- There is no simulated mode, as for the FTPS folder input. In a designer test run the step is simulated and nothing is sent.
- One step sends one file. Several files go as a ZIP from Assemble document pack.

### 3. Checks before anything is sent

The Worker checks in this order:

1. The connection exists and is active (`ftps.connection_unavailable`).
2. Uploads are allowed (`ftps.uploads_not_allowed`).
3. The host is allowed by `FtpsConnections:AllowedServers` (`ftps.server_not_allowed`).
4. The password can be decrypted (`ftps.secret_unreadable`).

It then connects under the rules of ADR 0064, unchanged: TLS 1.2 or 1.3 on the control and data connections, never plain FTP, passive mode to the same address only, and blocked addresses refused. The certificate must match the pinned thumbprint or, when none is pinned, be trusted by Windows and name the host.

### 4. How the file is written

1. **List the folder.** This shows that the folder exists and whether the final name is taken. Names are compared ignoring upper and lower case, because many FTP servers run on Windows. If the name is taken and `ifExists` is `fail`, the step stops with `ftps.file_exists` and nothing is written.
2. **Write the file** in binary mode as `.verso-<32 hex>.part` in the same folder. The name comes from the run, step and item, so a retry reuses it.
3. **Check its size on the server.** A different size is `ftps.size_mismatch`. If the server gives no size by any means, the step stops with `ftps.size_unavailable`: Verso doesn't report a delivery it can't check.
4. **Rename it to the final name:**
   - **`fail`:** check once more that the name is free, then rename.
   - **`overwrite`:** rename straight over the old file. If the server refuses because the file exists, move the old file aside as `.verso-<32 hex>.old`, rename the new one into place, then delete the old one. If the new file can't be put in place, the old one is moved back.

When the step stops at a known point, it tries to delete its `.part` file. A receiver that ignores names starting with `.verso-` never sees a half-written file.

**What can't be guaranteed.** With `fail`, another program could create the same file between the last check and the rename. On a server that replaces silently, that file would be lost. The gap is very short, and the runbook will ask that nobody else writes the same names to the folder. File names that hold a unique value, such as the invoice number, avoid the problem.

### 5. Retries: never twice

| When it fails | What happens |
|---|---|
| Before the final rename is sent, from a network fault, a timeout, a wrong size or a temporary server error | Retried like other technical failures. Nothing is under the final name yet |
| The server clearly refuses the rename | The run fails with `ftps.write_failed`, not retried |
| After the rename is sent, with no clear answer | The run fails with `ftps.outcome_unknown`, never retried. The message says to check the folder first, including for a `.verso-….old` file |
| A setup fault: switch off, certificate, login, permission, folder missing | The run fails, not retried |

An answer that only says the server is closing the connection (421) is not a clear refusal, so after the rename it counts as unknown.

The step joins `NodeCatalog.ChangesOutsideWorld`, so the rules of ADR 0020 apply as they do for Upload to SFTP: a step found Running is not run again, a finished upload is not repeated on resume, and a For each checks that its list is unchanged (`loop.items_changed`).

The `failed` port is only for faults in the data: a file name the data can't make, or `ftps.file_exists`. When it is not connected, the run ends Rejected with `data.ftps_invalid`.

### 6. Codes added

| Code | Meaning |
|---|---|
| `ftps.uploads_not_allowed` | The switch is off |
| `ftps.no_document` | No step before this one made a document |
| `ftps.file_exists` | The name is taken and the step may not overwrite |
| `ftps.data_connection_refused` | Signed in, but the server refused the connection for the file. The usual causes are a firewall that blocks the passive ports, or a server that requires TLS session reuse |
| `ftps.size_mismatch`, `ftps.size_unavailable` | The size is wrong, or the server doesn't give one |
| `ftps.write_failed` | The server refused to write or rename the file |
| `ftps.outcome_unknown` | The file may or may not be in place |

The messages are Verso's own wording. The server's text can name paths and users, so it is never shown or logged.

### 7. What is kept and audited

- **Step result:** `{ connection, folder, fileName, sizeBytes, replaced, durationMs }`.
- **Audit per upload:** `FtpsFileUploaded`, with the execution, step, item, connection key, folder, file name, size and whether a file was replaced.
- **Publish audit:** `ftpsUploads`, with the connection key, folder, file-name template and `ifExists`.
- **Never kept or logged:** the password, the file's content and the server's messages.

### 8. Code, migration and grants

- `IFtpsClient` gets `UploadAsync`, implemented in `Verso.Ftp`. A new `FtpsUploadService` in Application makes the checks of section 3 and is its only caller.
- The file-name, folder and temporary-name rules are the existing ones in `UploadSftpStep`.
- FluentFTP's automatic reconnect stays off, so the library can't resend a rename on its own.
- The migration adds `AllowUploads` (default off) to `connections.FtpsConnections`. The grants don't change: the Worker still can't change a connection.

## Example

```
Generate PDF → Upload to FTPS (partner-ftps, /inbox, INV-{{invoice.number}}.pdf) → Archive
```

If the partner waits for a trigger file, add **Generate text** and a second **Upload to FTPS** after the first one. The trigger file is then sent only once the PDF is in place. Archive the PDF on its own branch in that case, because the run's current document is now the trigger file.

## Alternatives considered

- **Add FTPS to the Upload to SFTP step.** One step fewer in the palette, but the step's name, codes and audit all say SFTP, and it still has a simulated mode. The two inputs are already separate steps. Rejected.
- **Write straight to the final name.** This would work with logins that can't rename, but the partner could pick up half a file. Rejected.
- **Delete the old file, then rename.** Upload to SFTP does this on servers without an atomic replace. If the rename then fails, the partner has neither file. Moving the old file aside costs one more command and avoids that.
- **Allow plain FTP.** It sends the login and the documents unencrypted. Rejected, as in ADR 0064.
- **Folder output and the bank's own transfer tool.** This works today with no change, but Verso then can't tell whether the partner received the file. It remains the fallback.

## Consequences

- Documents can leave the bank through one more channel. The partner's login is the real limit, so it should reach only its own drop folder.
- The login must be able to **list, write and rename** in the folder, and to delete there for clean-up and overwriting. A write-only drop box won't work.
- A partner that changes its certificate stops uploads until an administrator pins the new thumbprint, or until Windows trusts the new certificate.
- Verso sends no host name during the TLS handshake (no SNI, ADR 0064). A server that chooses its certificate by name needs its thumbprint pinned.
- Some servers accept a file only when the data connection reuses the control connection's TLS session. ADR 0064 expects this to work on Windows, but it has never been tried.
- After a lost connection, a `.part` or `.old` file can be left in the partner's folder.

## Tests

- **Step and engine, with a fake client:** each check and its order, the file-name rules, both ports, known and unknown outcomes, a step found Running, resume, For each, test runs and the audit entries.
- **Upload sequence, against a small scripted FTPS server in the test project:** a server that replaces silently and one that refuses, the old file moved back, a wrong or missing size, a connection dropped before and after the rename, a 421 answer, a refused data connection, and names that differ only in case.
- **Connection:** the switch, its audit, a value left out of an update, and the least-privilege grants.
- **Frontend:** the switch with its confirmation, and the connection dropdown.
- **By hand, still open:** one upload, one overwrite and one refused overwrite on a real FTPS server.

Documents to update with the build: `docs/api.md`, `docs/runbook.md` (section B8g3), an addendum in ADR 0064, the OpenAPI snapshot and generated types, and `CLAUDE.md` (its list of approved integrations).

## Open questions for the owner

Answered 2026-12-27: yes to question 1, and the defaults for the others.

1. **May Verso send files over FTPS?** This is the approval the build needs. There is no default.
2. **Is there a real FTPS server to test with,** the partner's test server or one the bank sets up? Default: build with the scripted server and list the real check as open.
3. **Must a certificate thumbprint be pinned before uploads are allowed?** That is stricter, but uploads stop each time the partner renews its certificate. Default: no, a certificate trusted by Windows is enough, as for reading.
4. **Should Write metadata file also write to FTPS?** Default: not in this change. Generate XML, JSON, CSV or text followed by Upload to FTPS covers most cases.

## Implementation notes

- **The folder is checked with CWD before it is listed,** because some servers answer a listing of a missing folder with an empty one.
- **If a folder already has the final name,** the step fails with `ftps.write_failed`, also with `overwrite`.
- **`replaced`** is true when a file with the name, ignoring case, was there before. On a server that tells upper and lower case apart, a name that differs only in case is counted as replaced although both files exist.
- **Once the renames start,** a Worker shutdown doesn't interrupt them. They have their own time limit: the connection's timeout plus 10 seconds.
- **The upload tests run the real FluentFTP client** over TLS against the scripted server. They cover TLS 1.2 with explicit TLS only.

**Not tried:** a real FTPS server, implicit TLS or TLS 1.3 for an upload, a server that requires TLS session reuse, and a firewall in between.
