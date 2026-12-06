# Wait for event: a run waits for another system's event (design)

Date: 2026-12-06. Part of the owner's request the same day to make the remaining simulated steps real (order: Manual trigger,
Assemble document pack, then this). No new package or integration: events come in through Verso's own API. One migration (adds a
table), one new endpoint.

## Intent

The step promises "waits for an event from another system, matched by a key in the data", but takes the path chosen in Preview outcome.
A workflow should be able to stop after, say, sending a document out, and continue when the other system reports back (a signature
completed, a payment received), or go down Timed out when nothing comes in time. The coming DocuSign step will use the same mechanism.

## Decisions (Claude's calls, under the owner's "make them real" request)

- **Mode.** New setting `mode` ("Wait"): `simulated` (the default, every step saved before) or `real` (new palette steps). Preview
  outcome is shown and required only while simulated.
- **Waiting.** A real step reads the **key** at its Correlation key field (text, number or true/false). Missing, null, a list or a group:
  new optional output `failed` (unconnected: Rejected `data.event_key_invalid`). Otherwise the run parks as an Approval does (step
  `Waiting`, execution `AwaitingApproval`, no lock held; precedent: Human review, ADR 0029), and a row in `ingestion.EventWaits` records
  the workflow, run, step, loop item, event name, the **SHA-256 fingerprint of the key** (never the value, the Deduplicate canonical
  form) and the due time (Maximum wait).
- **Events come in through the API.** `POST /api/v1/events` with `{ event, key, data? }`, for Operators and Admins (the existing
  `Operate` policy, as for submitting runs; another system uses an Entra app with the Operator role). Every unresolved wait with that
  event name and key fingerprint, in any workflow, is resolved: the step leaves by `received` with `{ event, receivedAt, data }` (`data`:
  an optional JSON object of at most 16 KB, kept in the step result like Human review's values) and the run is queued. Answer
  `200 { matched }`. Audit `EventReceived` (event name and match count; never the key or data). No match: `matched: 0`, nothing stored.
- **Received data in the run.** The run data gets `data` under the step's new **Result name** (default `event`), also when the run
  resumes later (it is put back from the step result).
- **Timeout.** A Worker service (`EventTimeoutService`, every 30 seconds) resolves waits whose due time has passed: the step leaves by
  `timeout`. Unconnected, a timeout ends the run **Rejected `event.timed_out`** (a run that never heard back has not succeeded). The
  same service removes resolved rows after 7 days.
- **Races.** An event and a timeout (or two events) for the same wait: the execution's concurrency check lets one win; the other changes
  nothing.
- **Run page.** The waiting step shows the event name and due time; afterwards when it was received or timed out.

## Approaches

- **Inbound API endpoint plus a wait table (chosen).** Uses Verso's existing authentication and roles; the table makes "which runs wait
  for this event and key" an indexed lookup, and holds only fingerprints.
- A webhook URL with a shared secret per step: a new authentication scheme to secure and rotate, for no gain over the existing roles.
- Polling the other system from the step: needs a connection and a query per system; that is what Fetch from API already does.

## Limitations

- An event that arrives before the run reaches the step is not kept (no buffering); a sender should retry until `matched` > 0 if it can
  be early.
- The run list still shows the status as "Awaiting approval".
- Events match by exact key (as Deduplicate: `"1"` and `1` differ).

## Tasks

1. `EventWait` entity, configuration, migration `EventWaits`, grants (API: insert-free, select and update; Worker: insert, update,
   delete), least-privilege test rows.
2. Catalog (`mode`, `resultName`, `failed` port, preview only simulated) and validator; unit tests.
3. Engine: park (`RequestEventAsync`), `failed` for a bad key, restore of received data, Rejected mappings; API execution tests.
4. `EventService` (receive and time out), endpoint `POST /api/v1/events`, Worker `EventTimeoutService`; tests; OpenAPI snapshot,
   generated types.
5. Run page panel, ADR 0036, docs/api.md, CLAUDE.md.
