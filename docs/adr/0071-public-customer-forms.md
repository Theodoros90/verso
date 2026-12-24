# ADR 0071: Customer forms through personal one-use links

- Status: accepted (implemented 2026-12-24, awaiting acceptance).
- Requested by the product owner on 2026-12-24. This reverses the 2026-12-06 decision "Form submission: signed-in Operators/Admins only, no public form". The owner chose, the same day:
  - personal one-use links only (no open link),
  - built-in abuse protection only (no CAPTCHA service),
  - the same API with separate public paths that the bank's reverse proxy publishes,
  - no file fields on public forms.
- Extends ADR 0043 and ADR 0070. No new package, no outside service. One migration (`FormFileUploads`, shared with ADR 0070: it adds `ingestion.FormRequests` and the form-file columns of `ingestion.Uploads`), new anonymous endpoints, a new workflow step.

## Context

A bank often needs an answer from one known customer: confirm details, choose an option, give missing data. Until now only signed-in staff could fill in a Verso form. A form open to the whole internet would let anyone send data into a workflow. A link made for one customer, usable once and only for a few days, limits who can submit to the person the bank chose.

## Decision

### 1. A form for customers

- The Form submission step's access `portal-customers` is now labelled "Customers (personal link)" and is valid.
- Such a form:
  - is never offered as Fill in form… to staff;
  - can't have file fields (`form.file_on_public`, error);
  - can't use `formRequest` as the first segment of a data path (`config.invalid`): that name is reserved.
- `form.portal_not_supported` is gone.

### 2. Create form link step (`request-form`, Process group)

This step, in **another** workflow (or the same one), makes one link for one customer.

Settings:
- `workflow`: the key of the workflow whose input is the customer form.
- `expiresDays`: 1..30, default 7.
- `carry`: up to 20 lines `name = data.path`. Plain values copied from this run into the form's run under `formRequest.<name>`, for example the customer id.
- `resultName`: default `formLink`.

Behaviour:
- It merges `{ url, expiresAt }` under the result name, so a following Send email or Send SMS step sends `{{formLink.url}}`.
- Ports `created` / `failed`. `failed` covers a carried value that is missing or not plain; unconnected it ends Rejected `data.form_link_invalid`.
- It fails the run, not retried, when:
  - the target workflow isn't active, has no published version, or doesn't start with a customer form with fields: `form_link.target_invalid`;
  - the Worker has no `PublicForms:BaseUrl` (https) or no `Secrets:MasterKey`: `form_link.not_configured`.
- The link is a row in Verso's own database, so the step changes nothing outside. A resumed run finds the same row (unique per run, step and loop item) and the same URL.
- In a test run (ADR 0047) the step is simulated: no row, the URL is `<base>/f/test-link`.
- Publish audit `formLinks` (target key, carried paths); audit `FormLinkCreated` (request id, target key; never the token or a carried value).

### 3. The link

- The URL is `{PublicForms:BaseUrl}/f/{token}`.
- The token is 43 base64url characters: HMAC-SHA256 of the request id with a key derived (HKDF, label `verso-form-link-v1`) from `Secrets:MasterKey`.
- Only its SHA-256 is stored (`ingestion.FormRequests.TokenHash`, unique). The Worker can rebuild the URL. The API finds the request by the hash and never needs the key for the link.
- A row holds:
  - the target workflow,
  - the carried values (JSON, ≤ 4 KB, emptied when used or expired),
  - the source run, step and item,
  - `CreatedAt`, `ExpiresAt`,
  - `Status` `Open` / `Used` / `Expired`, `UsedAt`, and the run it started.
- The Worker's hourly pass marks rows past `ExpiresAt` Expired and empties their carried values. Rows are kept as the trace.

### 4. Public endpoints (no sign-in)

- `GET /api/v1/public/forms/{token}` → `{ name, fields, expiresAt, challenge, bits }`.
- `POST /api/v1/public/forms/{token}` with `{ answers, challenge, nonce, website }` → `202 { received: true }`.

Both endpoints:
- exist only while the API's `PublicForms:Enabled` is true (404 otherwise);
- are rate-limited per client address (`PublicForms:PerAddressPerMinute`, 10), behind the bank's reverse proxy;
- send `Cache-Control: no-store` and `Referrer-Policy: no-referrer`.

An unknown, used or expired link, and a target that no longer has a customer form, all answer the same **404 `form.link_invalid`**, so a link can't be probed.

The POST, in order:
1. **Honeypot.** If the hidden `website` field is filled in, the answer is 202 and nothing is done (audit `PublicFormRefused` `honeypot`).
2. **Proof of work.** `challenge` is `{issued}.{random}.{tag}`: the tag is an HMAC (key derived from `Secrets:MasterKey`, label `verso-form-challenge-v1`) of the time, the random part and the token hash. The challenge must be at most 30 minutes old. SHA-256 of `challenge:nonce` must start with `PublicForms:ProofOfWorkBits` (16) zero bits. Otherwise 400 `form.challenge_failed`. The browser finds the nonce in a second or two; a bot pays the same for every attempt.
3. **Daily cap.** At most `PublicForms:DailyCapPerWorkflow` (500) links used per target workflow per UTC day, otherwise 429 `form.daily_cap`.
4. **Answers.** The answers are checked against the form with the step's own rules (ADR 0043 / 0070). Problems answer 400 with `answers.<path>` messages (labels, never values), and the link stays usable.
5. **Run.** The run starts with the answers plus `formRequest: { id, …carried }`, run key `form:` + the request id, actor `verso.public-form`, at the form's input. The link is marked Used in the same save. Two posts at once: the second finds the link used (404).
6. **Audit.** `PublicFormSubmitted` (request id, workflow key, field count; no values, no address).

### 5. The page

- The SPA's `/f/:token` renders outside sign-in: no Entra ID, no navigation, the bank's look.
- It shows the form (conditions and repeating sections as in the staff dialog), solves the challenge in the browser (Web Crypto) when Send is pressed, and then says "Thank you".
- An invalid link says only that the link is no longer valid.
- `index.html` gets `<meta name="referrer" content="no-referrer">`.

### 6. Running it

The runbook covers:
- the reverse proxy must publish only `/f/*`, `/assets/*` and `/api/v1/public/*`, and pass the client address through `X-Forwarded-For` (`ForwardedHeaders:KnownProxies`);
- `PublicForms:Enabled` stays false until that is done;
- `PublicForms:BaseUrl` is set in the Worker.

## Consequences

- A bank workflow can ask one customer for data and carry on with the answer, without a portal or customer accounts.
- Whoever holds the link can answer once. A forwarded email or SMS gives that power to someone else, as with any link. The carried values are never shown on the page.
- No CAPTCHA: a determined attacker with many addresses can still send answers, but only through valid, unused links.
- Not built:
  - open links,
  - files on public forms,
  - saving a half-filled form,
  - reminders,
  - customer sign-in,
  - showing carried or earlier data on the page,
  - links for staff forms.
