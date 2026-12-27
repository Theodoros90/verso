# ADR 0082: Call SOAP service step

- Status: implemented (2026-12-27); **implementation accepted by the owner 2026-12-27**. The owner approved real SOAP calls from workflows and building the step with this ADR's defaults on 2026-12-27.
- Requested by the product owner on 2026-12-27, after the question "does the app support SOAP API: enterprise system integration?" (it doesn't).
- New package: none (`HttpClient` and System.Xml). Migration: none. New endpoint: none.

## Context

Many core-banking, document-management and government systems offer their functions only as SOAP services. Verso can't call one:

- **Deliver via API** (ADR 0041, 0081) can POST a file made by Generate XML (ADR 0073), but as `application/xml`, without a `SOAPAction` header. It keeps only JSON answers, and treats every 5xx answer as an unknown outcome. A SOAP 1.1 service reports its errors, business errors included, as a *fault* with HTTP 500, so the author would never see the reason.
- **Fetch from API** (ADR 0021) sends GET and reads JSON only.

What is needed largely exists: API connections with their guards (ADR 0017), the XML template engine (ADR 0073), and the Parse step's XML-to-data rules. The new part is the SOAP envelope, the answer and the fault.

## Decision

### 1. The step

A new step `call-soap`, "Call SOAP service" (category `process`), sends **one SOAP request per attempt**, in the Worker only. It has no simulated mode.

| Setting | Rule |
|---|---|
| `connection` | An active API connection, required. |
| `path` | The service's path after the base address, such as `/CustomerService.svc`. A path template as in Fetch from API. |
| `version` | `1.1` (default) or `1.2`. |
| `action` | The SOAP action from the service's documentation: fixed text, ≤ 500 characters, no `{{ }}` pieces, quotes or control characters. May be empty. |
| `effect` | `reads` ("Only reads data") or `changes` ("Changes data"). Required, with no default. |
| `body` | The XML that goes inside `soap:Body`: one element, ≤ 64 KB. |
| `header` | Optional XML that goes inside `soap:Header` (≤ 16 KB), for services that want a session, tenant or addressing header. |
| `values` | Optional lines that choose what to keep from the answer (section 4). |
| `resultName` | Where the answer goes in the run data. Default `soap`. |
| `maxResponseKB` | 1..1024, default 256: the size of the raw answer. |
| `timeoutSeconds` | 1..60, default 30: one deadline for the token, the request and the answer. |

Outputs: `done`, `fault` and `failed`. Connecting `fault` and `failed` is optional.

### 2. The request

**Verso writes the envelope; the author writes only what goes inside it.** `body` and `header` are Generate XML templates with the same `{{path}}` pieces, `v:each`, `v:if`, limits and refusals (such as DTDs). Values go through `XmlWriter`, so a value can't add or close an element.

Two kinds of piece are added for this step:

- `{{verso.document.content}}` (base64), `.fileName`, `.contentType`, `.sizeBytes` and `.sha256`, as in ADR 0081, so a document can be stored in a system that takes it over SOAP. The finished request is at most 25 MB, about 18 MB of document.
- `{{verso.requestId}}`: `verso-<32 hex>` derived from execution, step and iteration, the same on every attempt. It is for services that take a message id, and is also sent as `Idempotency-Key`.

HTTP headers:

| | SOAP 1.1 | SOAP 1.2 |
|---|---|---|
| `Content-Type` | `text/xml; charset=utf-8` | `application/soap+xml; charset=utf-8; action="…"` (no `action` when empty) |
| Action header | `SOAPAction: "…"` (sent even when empty) | none |

**No password in the template.** A WS-Security header (the `wsse` namespace) typed in `header` or `body` is refused at design time with `soap.security_in_template`. Workflow definitions are readable, exported and audited, so a password there would not be secret. Sign-in comes from the connection only.

### 3. The connection and its switch

The step uses API connections with all their rules: https only, TLS 1.2 / 1.3, no redirects, blocked addresses, `ApiConnections:AllowedHosts`, the host fixed by the connection, and the secret decrypted last.

**Every SOAP call needs "Allow workflows to send" (`allowSending`), including one marked `reads`.** Otherwise it fails with `api.sending_not_allowed` before the secret is decrypted. Every SOAP call is a POST, and Verso can't tell from it whether the operation reads or changes. `reads` is only the author's claim. If it were enough to skip the switch, an author could change data on a connection the administrator never opened for sending. Stored procedures follow the same principle (ADR 0039).

`allowModifying` (ADR 0081) is not needed, because it covers the methods PUT, PATCH and DELETE. The switch's help text will say that a SOAP operation can do whatever the connection's login is allowed to do. As elsewhere, **that login is the real protection**.

### 4. The answer

The answer must be a SOAP envelope of either version. It is read with DTDs refused and no resolver, at most 32 levels deep. The element inside `soap:Body` becomes data by the Parse step's XML rules: names without namespaces, attributes as `@name`, repeated elements as a list. There are two differences:

- An element with `xsi:nil="true"` becomes `null`.
- Values always stay text, so an account number or a long amount is never altered.

Without `values`, the whole body element is kept under `resultName`. With `values`, only the chosen parts are:

```
name     = GetCustomerResponse.customer.fullName
accounts = GetCustomerResponse.customer.accounts.account[]
```

`[]` at the end always gives a list: empty for no element, one item for one. Without it, a customer with one account would give an object where a customer with two gives a list, and For each would fail on the first. A path without `[]` that isn't in the answer gives `null`.

At most 30 lines. The data kept is at most 256 KB.

### 5. Outcomes

**`done`**: an HTTP 2xx answer holding an envelope without a fault. For `changes`, an empty 2xx answer also counts, since one-way operations send none; nothing is merged then.

**`fault`**: the service answered with a SOAP fault, whatever the HTTP status. `{ code, subcode, reason, side, detail }` is merged under `resultName`, so the next steps can decide on it. `side` is `sender` (`Client` / `Sender`) or `receiver` (`Server` / `Receiver`). `reason` is cut at 1,000 characters, and `detail` is left out above 16 KB. If `fault` is not connected:

- `sender` ends the run Rejected `data.soap_fault`: the request itself was refused.
- `receiver` ends the run Failed `soap.fault`, not retried automatically. An operator may retry it.

A fault does not prove that nothing changed. Many services report business errors as `Server`, so treating those as an unknown outcome would hide the common case. For a `changes` call the message therefore asks the operator to check with the service before retrying.

`VersionMismatch`, `MustUnderstand` and `DataEncodingUnknown` are mistakes in the step's settings, not business answers. They fail the run (`soap.version_mismatch`, `soap.header_not_understood`, `soap.encoding_not_supported`) and never take `fault`.

**`failed`**: the data can't make the request (a missing or unusable value). Nothing is sent. Unconnected: Rejected `data.soap_invalid`.

**Everything else fails the run.** What happens next depends on `effect`:

| | `reads` | `changes` |
|---|---|---|
| Timeout, connection lost, 5xx without a fault | Retried as Fetch from API does | `soap.outcome_unknown`, never retried |
| Service could not be reached (nothing left Verso) | Retried | Known not sent; never retried automatically |
| 429 | Retried | Known not done; never retried automatically |
| 401, 403, 3xx, other 4xx without a fault | Fails with the `api.…` code | The same |
| 2xx that is not a readable envelope, too large or cut off | `soap.answer_invalid`, `soap.answer_too_large` | `soap.outcome_unknown` |
| Run resumed after the step finished | Called again; `soap.restore` if that fails | Not called again; the kept answer is used |

The 2xx row is stricter than Deliver via API, where any 2xx counts as delivered. A SOAP answer that can't be read may hold a fault, so Verso can't claim success.

A `changes` call joins `NodeCatalog.ChangesOutsideWorld`, so the ADR 0020 rules apply: a step found Running fails `soap.outcome_unknown`, and a For each around it is fingerprinted. For that reason its answer is kept in the step result, as in Deliver via API. A fault is kept there for both effects, so a resumed run takes the same path without a second call.

In a **test run** (ADR 0047) a `reads` call is really sent and a `changes` call is simulated, as for stored procedures.

### 6. Audit, logs and results

- Publish audit `soapCalls`: node, connection, path template, version, action, effect, the body and header templates, and the value lines. Never values.
- `SoapCallExecuted` for each `changes` call that ends in `done` or `fault`: execution, step, iteration, connection, action, HTTP status, fault code, bytes sent, request id.
- The step result holds the HTTP status, sizes, duration, connection, request id and fault code, plus the kept answer or fault of section 5. The request is never stored. The answer and the fault's reason and detail are the service's text and may hold customer data, so they never go to logs, events or audit.
- The fault code is shown on the run page, limited to 100 letters, digits and `. : _ -`.
- The password rules of ADR 0056 (`protect.password_with_document`, `protect.password_used_elsewhere`) also read `body` and `header`.

### 7. Where it lives

- `CallSoapStep` (Application): settings, envelope and design-time checks, reusing `XmlDocumentTemplate`. The element-to-data code of `RecordParser` is shared, not copied.
- `SoapCallService` (Application): the checks before a call, in the order of ADR 0041.
- `HttpSoapSender` (Infrastructure): uses the `ApiHttp` guards and reads the answer of a 4xx or 5xx too, to find a fault.
- The last two are registered in the Worker only. The API never calls a service.

### 8. Tests

- Unit: envelope and headers for both versions, encoding of values, refused templates, the answer rules (`[]`, nil, namespaces), and faults of both versions.
- Sender, with fake handlers: every row of the table in section 5.
- Engine: ports, retry, resume, For each, test runs, and `changes` never sent twice.
- No SOAP service is called in the tests, not even a loopback one: the sender's guards refuse plain http and loopback addresses. What is sent and read is checked with fake handlers. That is Verso's own reading of the standard, **not a check against a real service**.

### 9. Details settled while building

- A service's own SOAP 1.1 fault code (not `Client`, `Server` or another code of the standard) counts as `receiver`.
- When a `changes` answer is a readable envelope without a fault but is too large or too deep to keep, the call did succeed: the step still ends `done`, nothing is merged, and the result says `answerKept: false`.
- An empty 2xx answer to a `reads` call is `soap.answer_invalid`.
- In `values`, an element whose name contains a dot can't be addressed, and a path can't pass through an element that repeats (keep the list with `[]` and use For each).

## Not included

- **WSDL import.** The author copies the request from the service's documentation or a tool such as SoapUI. Test connection can fetch the WSDL address to check access.
- **WS-Security, client certificates (mutual TLS), Windows sign-in (NTLM / Kerberos).** See question 1.
- Attachments (MTOM, SwA). An answer sent that way is not a readable envelope.
- RPC-encoded services with `href` / `id` references: the references are not followed.
- Services on plain `http`. API connections are https only, and this step doesn't change that.
- An XSD check of the request. The service checks it and answers with a fault.
- Verso as a SOAP *server*. Other systems start runs through the REST API or the file, mail and database inputs.

## Alternatives considered

- **More options on Deliver via API** (content type, custom headers, XML answers). The author would have to write envelopes and recognise faults by hand. The step also treats every request as a change, so a lookup would never be retried.
- **A client generated from the WSDL** (`dotnet-svcutil`, System.ServiceModel). It needs packages and a build per service, so authors couldn't add a service themselves.
- **A separate SOAP connection type.** It would repeat the API connection's address, sign-in, guards and screens. It becomes worth it only if WS-Security signing is needed.

## Consequences

- Workflows can read from and write to SOAP systems without a middle layer, within the rights of the connection's login.
- An administrator who already turned on "Allow workflows to send" for a connection also allows SOAP calls through it.
- The author must know the service's request format. Verso checks that the XML is well-formed, not that the service will accept it.
- A service that needs WS-Security or a client certificate can't be called with this version.

## Open questions for the owner

Built with the defaults on 2026-12-27: no WS-Security or client certificate, and one switch (question 3). Questions 1 and 2 stay open.

1. **How does the target service sign callers in?** This is the one that can change the first version. API key, basic, bearer and OAuth client credentials work as designed. If it needs:
   - *a WS-Security user name and password*: a new sign-in type on API connections, with Verso writing the header. Small, no package. Other steps would have to refuse such a connection.
   - *a client certificate*: a certificate on the connection, with its private key encrypted and its expiry shown. Larger, and it would need a migration.
   - *signed or encrypted messages*: its own ADR.
2. **Is there a real service to try?** A WSDL or one sample request and answer (synthetic data) would confirm the limits and the answer rules. Without one, the step ships unverified against a real system.
3. **One switch or two?** Proposed: reuse "Allow workflows to send". A separate "Allow SOAP calls" switch would let an administrator allow one without the other, at the cost of a migration.
