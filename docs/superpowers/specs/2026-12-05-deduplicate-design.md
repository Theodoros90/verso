# Deduplicate: real duplicate detection (design)

Date: 2026-12-05. Approved by the owner the same day. Becomes ADR 0033.

## Intent

The Deduplicate step is simulated: it takes the path chosen in "Preview outcome" and compares nothing. The owner wants it
real, so that a record whose business key (such as an invoice number) was already processed takes the Duplicate path.

## Decisions

- **Owner (2026-12-05):** a key counts as seen **from the moment the step passes**, and is **released if that run ends
  Rejected or Failed**, so fixed data can be resubmitted; two runs arriving together can't both pass; a retried run never
  counts as its own duplicate.
- **Claude's calls (approved with the design):** a new `mode` setting, `simulated` (default, every existing step) or `real`;
  only a SHA-256 fingerprint of the value is stored, never the value; memory is shared per workflow and key field name;
  "Current batch" means the items of one run's For each loop; a missing or non-single-value key ends the run Rejected
  `data.dedup_key_invalid`; hourly clean-up in the Worker.

## Approaches

- **A key table in Verso's own database with a unique index (chosen).** The only way two simultaneous runs can't both pass,
  and it survives restarts.
- Keys in memory: lost on restart, not shared between Worker instances.
- Searching earlier runs' step results: no atomic claim, and the results would have to hold the key.

## Design

- Table `ingestion.DedupKeys` (Id, WorkflowId, KeyPath, KeyHash (SHA-256 hex of the value's canonical text), BatchExecutionId
  (null for Across runs), ExecutionId, NodeId, Iteration, ClaimedAt, ExpiresAt). Unique index (WorkflowId, KeyPath, KeyHash,
  BatchExecutionId). Schema `ingestion`, not `executions`: the Worker must delete rows and `executions` denies DELETE.
  Migration `DedupKeys`; grants: Worker SELECT/INSERT/UPDATE (schema) + DELETE on the table; the API needs nothing.
- Value canonical text: a string exactly (case and spaces kept), a number by its JSON text, true/false. Anything else, or
  missing: port `failed` (new optional output), unconnected: Rejected `data.dedup_key_invalid`.
- Claim (Infrastructure, one conditional INSERT ... WHERE NOT EXISTS with UPDLOCK, HOLDLOCK; the unique index is the last
  word; an expired row is removed first): Unique when inserted or when the row is this run's own (same execution, step and
  loop item); Duplicate otherwise.
- Across runs: expires after the retention (1/7/30/90 days). Current batch: BatchExecutionId = the run; expires after 1 day.
- Release when a run finishes (single place after `RunAsync`'s walk, status re-read): Rejected or Failed: all its rows;
  Succeeded: its batch rows. The hourly clean-up also removes expired rows, rows of Rejected/Failed runs and batch rows of
  finished runs (catch-up if a release failed).
- Resume: a Succeeded `unique` step claims again; Duplicate now (another run took the released key) fails `dedup.restore`.
- Step result: `{ scope, outcome }` (+ `mode`); never the key. Publish audit `deduplications`: nodeId, key path, scope,
  retention (real steps only).
- Designer: "Check" dropdown (Simulated / For real); Preview outcome only when simulated. Validator: warning when a real
  Current batch step is not inside a For each loop.

## Limitations

- Exact match only: `INV-1` and `inv-1` are different keys.
- Two Deduplicate steps on the same key field in one run: the second sees the first's claim as a duplicate.
- A For each list that changes between a run and its resume may attribute claims to other items.
