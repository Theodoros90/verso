# ADR 0036: Wait for event pauses a run until another system reports back

- Status: accepted (implemented 2026-12-06, awaiting acceptance).
- Requested by the product owner on 2026-12-06 ("make the other simulated steps real too"; build order Manual trigger, Assemble document pack, then this). No external integration, no new package: events come in through Verso's own API. One migration (`EventWaits`), one new endpoint (`POST /api/v1/events`).
- Design: docs/superpowers/specs/2026-12-06-wait-event-design.md.

## Context

The Wait for event step promised "waits for an event from another system, matched by a key in the data", but took the path chosen in Preview outcome and never paused. A workflow should be able to stop after, say, sending a document out, and continue when another system reports back (a signature completed, a payment received), or go down Timed out when nothing comes in time. The coming DocuSign step needs the same mechanism.

## Decision

1. **Mode.** A new setting `mode` ("Wait"): `simulated` (the default, and every step saved before) or `real` (new palette steps). Preview outcome is shown and required only while simulated.
2. **Waiting.** A real step reads the key at its Correlation key path (text, number or true / false). A missing, null, list or group key, or text longer than 200 characters (the most an event may carry, so such a run could never be matched; issue `event.key_too_long`), takes the new optional `failed` output (unconnected: Rejected `data.event_key_invalid`). Otherwise the run parks like an Approval (step `Waiting`, execution `AwaitingApproval`, no lock held), and a row in `ingestion.EventWaits` records the workflow, run, step, loop item, event name, the **SHA-256 fingerprint of the key** (the Deduplicate canonical form, ADR 0033; never the value) and the due time (Maximum wait: 1 h, 24 h, 7 d, 30 d). A redelivered job adds no second wait (unique run, step and item).
3. **Events come in through the API.** `POST /api/v1/events` with `{ event, key, data? }`, for Operators and Admins (the `Operate` policy, as for submitting runs; another system uses an Entra app with the Operator role), rate-limited like submissions. Every unresolved wait with that event name and key fingerprint, in any workflow, is resolved: the step leaves by `received` with `{ receivedAt, data }` added to its result (`data`: an optional JSON object of at most 16 KB) and the run is queued. Answer `200 { matched }`. Audit `EventReceived` with the event name, the match count and whether data came, never the key or the data.
4. **Received data in the run.** The run data gets `data` under the step's new **Result name** (default `event`), also when the run resumes later (it is put back from the step result).
5. **Timeout.** The Worker's `EventTimeoutService` (every 30 seconds, at most 100 waits a pass) resolves waits past their due time: the step leaves by `timeout`. Unconnected, a timeout ends the run **Rejected `event.timed_out`**: a run that never heard back has not succeeded. Once an hour it removes waits resolved more than 7 days ago.
6. **Races.** An event and the timeout (or two events) for the same wait are settled by the execution's concurrency check: one wins, the other changes nothing.
7. **Grants.** The API selects and updates `ingestion.EventWaits` (never inserts or deletes); the Worker inserts, updates and deletes.
8. **Run page.** A waiting step names the event and its due time; afterwards it says when the event came or that the wait timed out. There is no button: the event comes from the system that sends it.

## Consequences

- An event that arrives before the run reaches the step is not kept (no buffering); a sender that can be early should retry until `matched` is above 0.
- The run list still shows such a run as "Awaiting approval".
- Keys match exactly, as for Deduplicate: `"1"` and `1` differ. Event names match exactly too: the column is case-sensitive (`Latin1_General_100_CS_AS`, migration `EventWaitNameCollation`), so `Signature.Completed` does not resume a wait for `signature.completed`.
- Each wait an event resolves is saved on its own. If the database fails partway, the runs already resumed stay resumed, queued and audited (`failed` in the audit details counts the others), the remaining waits stay open, and the request ends with a 500 so the sender retries.
- A sender holding the Operator role can resume any run waiting for an event name and key it knows; event names and keys are not secrets, so the role is the protection.
