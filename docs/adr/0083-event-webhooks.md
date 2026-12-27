# ADR 0083: Event webhooks

- Status: **implemented** (2026-12-27), awaiting acceptance. The owner approved sending these notifications, repeating them automatically and building the ADR with its defaults the same day.
- Requested by the product owner on 2026-12-27, after the question "Webhook: notify external systems?".
- New package: none (`HttpClient` and System.Security.Cryptography). Migration: one. New endpoints: yes, for administrators.

## Context

A workflow can already call another system with **Deliver via API** (ADR 0041, 0081). That doesn't cover "tell our monitoring system whenever a run fails":

- The author must add the step to every workflow.
- A run that fails or is rejected before the step sends nothing, and those are the runs others most need to hear about.
- The step is never repeated automatically, because it may change something. If the receiver is down for a minute, the run itself fails.
- Requests aren't signed, so a receiver can't check that the body is unchanged.

Other systems can poll `GET /api/v1/executions`, but they need a Verso role and learn of a change late.

## Decision

### 1. A webhook

An administrator keeps webhooks in the Configuration drawer, in a new **Webhooks** tab:

| Field | Rule |
|---|---|
| `key`, `name` | As for connections. The key never changes. |
| `connection` | An active API connection (ADR 0017) with "Allow workflows to send" on. It fixes the host and the sign-in. |
| `path` | A fixed path after the base address, ≤ 500 characters. No `{{ }}` pieces, `?`, `.` or `..` segments. |
| `events` | One or more of the events in section 2. |
| `workflows` | All workflows (default) or up to 50 chosen ones, stored by id. A new workflow that reuses a deleted one's key is therefore not included by accident. |

At most 20 active webhooks. They are switched off, never deleted. Export / import doesn't carry them.

Webhooks reuse API connections, so the existing guards apply unchanged: https only, no redirects, blocked addresses, `ApiConnections:AllowedHosts`, and secrets decrypted only when sending. The switch's help text will add that webhooks use it too.

### 2. The events

| Event | When |
|---|---|
| `run.succeeded` | The run ended Succeeded. |
| `run.rejected` | The run ended Rejected: its data was refused, or a person declined it. |
| `run.failed` | The run ended Failed. If an operator retries it, another event follows with a higher `attempt`. |
| `run.waiting` | An Approval or Human review step started waiting for a person. Waiting for an event or a signature doesn't count. |

Automatic retries of a step send nothing: the run hasn't ended. Test runs (ADR 0047) never send events.

### 3. The message

One `POST` with `Content-Type: application/json`:

```json
{
  "type": "run.failed",
  "timestamp": "2026-12-27T15:04:05Z",
  "data": {
    "runId": "0198…",
    "workflow": { "key": "invoice-standard", "version": 4 },
    "status": "Failed",
    "attempt": 1,
    "correlationId": "erp-batch-17",
    "submittedAt": "2026-12-27T15:04:01Z",
    "completedAt": "2026-12-27T15:04:05Z",
    "code": "api.unreachable",
    "step": { "id": "n4", "type": "deliver-api" },
    "documents": []
  }
}
```

- `code` is there for rejected and failed runs. `step` is there when one step caused the event.
- `documents` lists the run's documents on `run.succeeded`: id, content type and size, up to 50, plus the total count.
- `run.waiting` has `step` and `dueAt`, and no `completedAt`.

**The message never holds run data.** File names and failure messages are left out too: a file name can be built from customer data, and a failure message repeats titles typed by the author. A receiver that needs more reads the run through the REST API with its own role. `correlationId` is included so the submitting system can match the run. It is the caller's own text, so callers must not put personal data in it.

### 4. The signature

Every request is signed in the format of the public *Standard Webhooks* specification, so receivers can use its existing libraries:

| Header | Value |
|---|---|
| `webhook-id` | The delivery's id, the same on every attempt. |
| `webhook-timestamp` | Unix seconds of this attempt. |
| `webhook-signature` | `v1,` + base64 of HMAC-SHA256 over `{id}.{timestamp}.{body}`. |

Verso generates the secret (`whsec_` + 32 random bytes in base64) and shows it **once**, when the webhook is created or its secret is replaced. It is stored encrypted with `Secrets:MasterKey`, as connection secrets are.

After a replacement, requests carry two signatures for 24 hours, from the new and the old secret, so the receiver can change over without losing messages. An administrator can end the old one at once if it leaked.

The signature is in addition to the connection's sign-in, which may be "none".

### 5. No event is lost

The engine adds one `WebhookDeliveries` row per matching webhook **in the same database save that ends the run**, next to the `ExecutionEvent` it already writes. If the save is refused because another Worker took the run over, the deliveries vanish with it. A run that ended always has its deliveries, even if the Worker stops a moment later.

Reading the `ExecutionEvents` table afterwards was rejected. Its ids can become visible out of order (the SignalR relay works around this with a look-back), which is acceptable for screen updates but not here.

**A webhook never affects a run.** Nothing is sent while the run executes, and a delivery that fails changes nothing on it.

### 6. Sending and repeating

A new Worker service, `WebhookDeliveryService`, looks for due deliveries every 5 seconds. The Worker locks the **webhook** for a minute with a conditional update, as the input pollers do, so two Workers never send for the same webhook at once. Up to 4 webhooks are served at once, each one message at a time, so a slow receiver doesn't hold up the others.

- **Delivered** means any 2xx answer within 10 seconds. The answer's body is never read or kept.
- **Everything else is repeated**, 4xx included, since a wrong path or an expired key is usually fixed on one side: after 1 min, 5 min, 30 min, 2 h, 6 h, 12 h and 24 h. That is 8 attempts over about 45 hours.
- A delivery is **given up** after the last attempt, or 72 hours after its event.
- After 10 failures in a row a webhook slows to one attempt a minute until one succeeds, so a dead receiver isn't flooded.

**Receivers must accept repeats and any order.** When an answer is lost, the message is sent again. The receiver recognises it by `webhook-id`, and orders events by `timestamp` and `attempt`. This is safe to repeat because it reports a fact and asks for no change. It is therefore an exception to the "never retried automatically" rule of Deliver via API, which stays as it is.

Switching a webhook off stops new deliveries from being recorded. Those already waiting are kept, and go out if it is switched on again within their 72 hours.

### 7. What the administrator sees

- The list shows each webhook's events, its last success, and a warning while it is failing or when deliveries were given up.
- **Send test** queues a `webhook.test` message with synthetic values. It is tried once.
- **Deliveries** shows the last 30 days: event, run, state, attempts, HTTP status or error code, duration. **Send again** repeats a delivered or given-up message with the same `webhook-id` and body.

Delivery rows are removed 30 days after they finish.

### 8. Endpoints, audit and logs

All endpoints need the Administration policy:

- `GET` / `POST /api/v1/webhooks`, `PUT /api/v1/webhooks/{key}`
- `POST …/{key}/activate`, `/deactivate`, `/secret` (replace), `/secret/end-previous`, `/test`
- `GET …/{key}/deliveries`, `POST …/{key}/deliveries/{id}/resend`

Audit: `WebhookCreated`, `WebhookChanged` (old and new values), `WebhookSecretReplaced`, `WebhookPreviousSecretEnded`, `WebhookActivated` / `WebhookDeactivated`, `WebhookTestRequested`, `WebhookDeliveryResent`, and `WebhookDeliveryGivenUp`. Successful deliveries are kept in the delivery list only: one audit row for each would add one or more to every run. The secret, signature and body never go to logs or audit.

### 9. Storage

Migration `Webhooks` adds two tables to the `connections` schema:

- `Webhooks`: the settings, the encrypted secret and previous secret, the failure count and the lock.
- `WebhookDeliveries`: webhook, event, run id, the exact body (so every attempt sends the same bytes), state, attempts, next attempt and last status.

There is no foreign key to the executions schema. Grants: the API reads and writes `Webhooks`, and reads, inserts (test) and updates (resend) `WebhookDeliveries`. The Worker reads `Webhooks` and updates its failure state, and has full use of `WebhookDeliveries`. The API never calls a receiver.

### 10. Tests

- Unit: the message for each event, the signature against the specification's published example, the repeat schedule, the refused paths.
- Engine: a delivery for each way a run ends, none for test runs or automatic step retries, none after a lost lock, a second event after an operator's retry.
- Sender, with fake handlers: 2xx, 3xx, 4xx, 5xx, timeout, repeats, giving up, slowing down, two Workers at once, both signatures after a replacement.
- API: administrators only, the secret shown once, least-privilege grants.
- Message check: a run with known data values never has them in the body.

Nothing will be tried against a real receiver unless the owner names one.

## Not included

- **Other events**, such as a published workflow, an archived document, or each finished step.
- **A message of the author's own design, or run data in it.** Deliver via API does that.
- **Webhooks set up by workflow authors.** Sending outside the bank stays an administrator's decision.
- **Email or chat alerts.** A chat tool that expects its own message format can't read these messages.
- **Incoming webhooks.** Other systems use `POST …/executions` and `POST /api/v1/events` (ADR 0036) with a role.
- Client certificates, custom headers, batching.

## Alternatives considered

- **An "on failure" path in the workflow designer**, leading to Deliver via API. It is useful for its own sake, but has to be added to every workflow, and can't run when the engine itself gives up on the run.
- **One Hangfire job per delivery.** The job is queued outside the save that ends the run, so a stop between the two loses the event. Verso would still need the table to repair that and to show the history.
- **A separate address and sign-in per webhook.** It repeats the API connection's fields, guards and screens.
- **Verso's own signature format.** Every receiver would have to write its own check.

## Consequences

- Other systems hear of every finished run, failed ones included, without a change to any workflow.
- Workflow keys, step types, failure codes and correlation ids leave Verso for the receivers an administrator chooses.
- An administrator who already turned on "Allow workflows to send" for a connection can also use it for webhooks.
- Each finished run costs one small extra query, and one row per matching webhook.
- If `Secrets:MasterKey` is lost or changed, the signing secrets must be replaced, as with connection secrets.

## Questions for the owner

Answered on 2026-12-27: 1 yes, 2 yes, 3 yes. Question 4 is open: no receiver was named, so nothing has been tried against a real one.

1. **May Verso send these notifications?** This is a new kind of outgoing call, so it needs explicit approval, and a line in CLAUDE.md's list of approved integrations.
2. **May they be repeated automatically?** Proposed: yes, as in section 6. Without it, a receiver that is down for a minute misses the event, and an administrator has to choose "Send again".
3. **Are the four events enough?** Proposed: yes to start. More can be added later without changing existing webhooks.
4. **Is there a receiver to try it with?** Its requirements (sign-in, signature, message format) could change section 3 or 4. Without one, it ships unverified against a real system.
