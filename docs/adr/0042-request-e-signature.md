# ADR 0042: A real Request e-signature step (DocuSign, through a signature connection)

- Status: accepted and implemented (2026-12-13); awaiting acceptance.
- Requested by the product owner on 2026-12-13 ("fix Request e-signature"). Approved on 2026-12-06 with the other simulated steps: "Request e-signature: DocuSign (eSignature REST API, OAuth)."
- No new package: the OAuth JWT is signed with `System.Security.Cryptography` (RS256) and the calls use `HttpClient`, as Fetch from API does. One migration.

## Context

Request e-signature has been simulated since 2026-11-14: it names a "signing provider", a document reference and signer addresses, sends nothing and always takes `submitted`. A real signature is different from the other output steps in two ways: it **waits** (people sign hours or days later), and the signed file is a **new document** the rest of the run should use (to archive it, email it, upload it).

Verso already has the pieces: connections with a write-only encrypted secret and an administrator's switch (ADR 0015 onwards), a run that parks and is resumed from outside (Approval, ADR 0002; Wait for event, ADR 0036), and the rules for a step that changes the outside world and must never be repeated by itself (ADR 0020).

## Decision

### 1. Signature connections (DocuSign)

Administrators add a connection in Configuration, Connections, authentication **"E-signature (DocuSign)"**, stored in `connections.SignatureConnections`:

| Field | Rule |
|---|---|
| `key`, `name` | As the other connections. |
| `environment` | `demo` (DocuSign's developer sandbox, sign-in host `account-d.docusign.com`) or `production` (`account.docusign.com`). The sign-in host is fixed by this choice, never typed. |
| `integrationKey` | The DocuSign app's integration key (a GUID). |
| `userId` | The GUID of the DocuSign user Verso acts as (JWT grant, "impersonation"). |
| `accountId` | The GUID of the DocuSign account envelopes are sent from. |
| `privateKey` | The app's RSA private key (PEM). Write-only, encrypted with `Secrets:MasterKey` (AES-256-GCM, as ADR 0015), never returned. |
| `timeoutSeconds` | 1–120, default 30. |
| `allowSending` | **"Allow workflows to send for signature"**: off by default, set by an administrator after a confirmation, audited `SignatureConnectionSendingChanged`. |

Authentication is DocuSign's **JWT grant**: the Worker signs a short JWT (RS256: `iss` integration key, `sub` user id, `aud` the sign-in host, one hour, scope `signature impersonation`) and exchanges it at `https://<sign-in host>/oauth/token` for an access token. The token is kept in memory only, until five minutes before it expires. `GET /oauth/userinfo` gives the account's `base_uri`; Verso uses it only when it is `https://` on a host ending in `.docusign.net`. Every request uses the shared guarded handler (ADR 0017: no redirects, no cookies, TLS 1.2 / 1.3, blocked addresses refused).

DocuSign requires the user to grant the app consent once. Without it the token request answers `consent_required`, shown as `signature.consent_required` with instructions in the runbook; Verso does not run the consent page itself.

**Test connection** makes the Worker get a token and read `userinfo`, and checks that the account is there and its address acceptable. Nothing is sent. The result names the account (its name only).

Endpoints: `/api/v1/signature-connections` (administrators: list, create, update, deactivate, activate, test) and `/api/v1/signature-connection-options` (workflow authors: key, name, `allowsSending`).

### 2. The step

New settings of `request-signature`, optional so steps saved before keep working:

| Setting | Rule |
|---|---|
| `connection` | A signature connection key, picked from a dropdown. **Empty ("None (simulated)") keeps the old behaviour**: the old settings `conn`, `document`, `signers` are shown only then, and the step takes `submitted`. Every step saved before stays simulated. |
| `recipients` | One signer per line, as `Name <email>` or `email`, with values from the data: `{{customer.name}} <{{customer.email}}>`. A line that is empty once the values are filled in is left out (an optional second signer). 1–10 signers. |
| `order` | `sequential`: each signer gets the envelope after the one before signed (routing order 1, 2, 3…). `any`: everyone at once. |
| `expires` | 3, 7 or 30 days: DocuSign's own expiry of the envelope (`notification.expirations`). |
| `subject` | The email subject DocuSign sends, with values: `Please sign {{invoice.number}}`. At most 100 characters once filled in. |
| `message` | Optional text of that email, with values. At most 1,000 characters. |
| `anchor` | Optional text in the document that marks where signer *n* signs, with `{n}` for the number, such as `/sn{n}/`. Empty: no fields are placed and signers place their signature themselves. A document without the text is refused by DocuSign (the `failed` output). |

The document is the run's current one (the last Generate PDF / DOCX or Combine PDFs step), read back with its SHA-256 checked: a PDF or a Word file of at most 25 MB (DocuSign's own limit). Without one, or with an HTML email, the run fails `signature.no_document` (the author's mistake).

Outputs: a real step leaves by **`signed`**, **`not-signed`** or **`failed`**; the simulated one keeps `submitted` / `failed`. Like Call stored procedure (ADR 0039), the outputs come from the settings, so choosing a connection removes the connections of `submitted`.

### 3. Sending (once, never repeated)

The Worker, in this order: settings valid → document present → the recipients, subject and message built from the data (a missing value or a line that is not an address: `failed`, nothing sent) → connection exists and is active → `allowSending` (`signature.sending_not_allowed`, before the key is decrypted) → the key decrypted → token → ONE `POST /restapi/v2.1/accounts/{accountId}/envelopes` with status `sent`, the document in base64, the signers, the email, the expiry, and a hidden envelope custom field `verso-request` = `verso-<32 hex>` derived from (execution, step, iteration).

The step joins `NodeCatalog.ChangesOutsideWorld` (when it has a connection): it is never retried automatically, a step found Running fails `signature.outcome_unknown`, the run's time limit and shutdown are unknown outcomes, a For each containing it is fingerprinted (ADR 0020). DocuSign has no idempotency key for creating envelopes, so the custom field is how an operator finds an envelope after an unknown outcome (DocuSign's envelope search by custom field).

- **201**: the envelope exists. The step **waits** (the run becomes `AwaitingApproval`, the step `Waiting`) with a row in `ingestion.SignatureRequests` (run, step, item, connection key, envelope id, sent, due, next check). Audited `SignatureRequestSent` (envelope id, connection, number of signers).
- **400** (DocuSign refused the envelope as invalid, such as a bad address or a missing anchor): `failed` with `signature.rejected` and DocuSign's error code (a constant such as `INVALID_EMAIL_ADDRESS_FOR_RECIPIENT`; never its message). Nothing was created.
- Known not sent, the run fails: `signature.connection_unavailable`, `signature.sending_not_allowed`, `signature.secret_unreadable`, `signature.key_invalid`, `signature.consent_required`, `signature.login_failed`, `signature.account_not_found`, `signature.unauthorized` (401 / 403), `signature.rate_limited` (429), `signature.unreachable`, `signature.certificate_untrusted`.
- Outcome unknown, the run fails: a timeout, a connection lost after the request started, a 5xx: `signature.outcome_unknown`, whose message tells the operator to look the envelope up by its `verso-request` value in DocuSign before running the step again.

`failed` unconnected ends the run Rejected `data.signature_invalid`.

### 4. Waiting for the signers

The Worker's `SignaturePollingService` looks at the open requests every minute and checks each envelope **at most once per `ESignature:PollInterval`** (default and minimum 15 minutes: DocuSign's polling rule), with `GET …/envelopes/{id}`:

- `completed`: the Worker downloads the combined signed PDF (`GET …/envelopes/{id}/documents/combined`, at most 25 MB), stores it as this step's document (`<original name>-signed.pdf`, SHA-256 recorded) and the run continues down **`signed`**. Later steps (Archive, Send email, Upload to SFTP, Deliver via API) get the signed PDF as the run's current document. Audited `SignatureRequestCompleted`.
- `declined` or `voided` (DocuSign voids an envelope when it expires): **`not-signed`**, with the status in the result.
- Still out when Verso's due time passes (the expiry plus one day): **`not-signed`** with status `expired`. Verso does not void the envelope.
- A check that fails (DocuSign down, the connection switched off, the key unreadable) is tried again at the next interval. When checks have failed for seven days after the due time, the run continues down **`not-signed`** with status `unchecked`, and the run page says to look the envelope up in DocuSign.

`not-signed` unconnected ends the run Rejected `signature.not_signed`. Two resolutions at once are settled by the execution's concurrency check, as for events. Resolved rows are removed after seven days. Only the polling service changes requests; switching "Allow workflows to send" off does not stop checking envelopes already sent.

### 5. What Verso keeps

The names and addresses of the signers, the subject and the message go to DocuSign (that is the step's purpose) but are **never stored in Verso**: not in step results, events, logs or audit. The step result holds the connection key, the envelope id, the number of signers, the order, the due time, the request key and, at the end, the envelope status and the signed document's id, name, size and hash. The run page shows the same.

### 6. Audit

- Publish audit `signatureRequests`: node, connection key, recipient templates (the `{{…}}` text, never values), order, expiry, anchor.
- `SignatureRequestSent`, `SignatureRequestCompleted` (envelope id, status, document id); connection changes as for the other connection types (`SignatureConnectionCreated`, `Updated`, `SecretChanged`, `SendingChanged`, `Deactivated`, `Activated`, `TestRequested`).

### 7. Migration and grants

`SignatureRequests` creates `connections.SignatureConnections`, `connections.SignatureConnectionTests` and `ingestion.SignatureRequests`. Grants (tools/db/least-privilege.sql): the API reads and writes the connection tables as for SFTP; the Worker reads connections, updates tests, and selects, inserts, updates and deletes signature requests.

### 8. Where it lives

`SignatureConnectionService`, `SignatureConnectionTests` and the Worker-side `SignatureService` (the checks of section 3) in Application (`Signatures` folder); `HttpDocuSignClient` (JWT, token cache, the four calls) in Infrastructure, registered by `AddVersoSignatureConnections` in the Worker only. The engine reaches DocuSign only through `ISignatureSend`; the polling only through `SignaturePolling`.

## Consequences

- A document and the signers' names and addresses leave the bank to DocuSign. The DocuSign account (which users, which brands, its retention) is the bank's to govern; the switch is defence in depth.
- A run can wait for days. Its document is kept as any other; the envelope's own copy stays with DocuSign.
- An unknown outcome needs a person: Verso never sends a second envelope by itself.
- Only fake-handler tests; **nothing was verified against DocuSign's demo or production environment**. The JWT format and the API paths follow DocuSign's published documentation.
- Not built: DocuSign Connect (webhooks: the Worker polls instead, which needs no inbound route into the bank), embedded signing, more than one document per envelope, signer authentication (access codes, SMS), voiding from Verso, other providers.
