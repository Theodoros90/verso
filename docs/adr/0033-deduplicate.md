# ADR 0033: Deduplicate detects duplicates for real

- Status: accepted (implemented 2026-12-05, awaiting acceptance).
- Requested by the product owner on 2026-12-05 ("make Deduplicate real too"), who chose that a key counts as seen from the moment the step passes and is released if that run ends Rejected or Failed. No external integration: the keys live in Verso's own database. No new package, no endpoint change; one migration (`DedupKeys`, adds a table).
- Design: docs/superpowers/specs/2026-12-05-deduplicate-design.md. CLAUDE.md is amended in the same change (the simulated-steps list).

## Context

Deduplicate has been a simulated step since 2026-11-13: it takes the path chosen in "Preview outcome" and compares nothing. A workflow that receives the same invoice twice (a resent email, a file dropped again, a retried API call) should send the second one down the Duplicate path.

## Decision

1. **Mode.** A new setting `mode` ("Check"): `simulated` (the default) or `real` ("For real"). A step without `mode` (every workflow saved before this change, all published versions) is simulated and behaves exactly as before. "Preview outcome" is shown and required only while simulated.
2. **What is remembered.** Only a SHA-256 fingerprint (lower-case hex) of the key value's canonical text, never the value: a string exactly, case and spaces kept (`s:` + value); a number by its JSON text (`n:` + text); `b:true` / `b:false`. The text `"1"` and the number `1` are different keys. Keys are kept per workflow and key field path (`ingestion.DedupKeys`, unique index on workflow, key path, fingerprint and batch run).
3. **Scope.** *Across runs*: one key per workflow and key path, remembered for the retention (1, 7, 30 or 90 days). *Current batch*: the key belongs to one run (its For each loop's items compare with each other), kept at most 1 day and released when the run is over. The validator warns (`dedup.batch_outside_loop`) when a real Current batch step is not inside a For each loop.
4. **Claim.** One conditional `INSERT … WHERE NOT EXISTS (… WITH (UPDLOCK, HOLDLOCK))`, the unique index being the last word, so two runs with the same key at the same moment can't both pass. An expired row is removed first and counts as free, but only once its run is over: a run still going (waiting days for an approval, say) keeps its key past the expiry. The claim is written as SQL, so it never touches or saves the engine's tracked changes. **Unique** when the row is inserted, or when it already belongs to the same run, step and loop item (a retried or resumed run is never its own duplicate). **Duplicate** otherwise.
5. **Outputs.** `unique`, `duplicate` (optional: an unconnected one ends the path, the run Succeeded) and a new optional `failed`: the key is missing, null, a list or a group (`dedup.key_missing`, `dedup.key_invalid`); nothing is claimed. Unconnected, `failed` ends the run **Rejected `data.dedup_key_invalid`**, also inside a For each loop or a Parallel branches path; connected, the run continues down it.
6. **Release.** When a job of a workflow with a real Deduplicate step ends (also when it ends with an exception, and whether or not this job reached the step), the engine re-reads the run's status: Rejected or Failed gives all its keys back (corrected data can be submitted again); Succeeded gives back its Current batch keys. A Worker service (`DedupRetentionService`) removes, once an hour, expired keys of finished runs, keys of Rejected or Failed runs and Current batch keys of finished runs, catching up if a release failed.
7. **Resume.** A resumed run (after an Approval, a retry or a restart) claims a `unique` step's key again: still its own, it continues; taken by another run meanwhile (the key was given back when the run failed), the run fails **`dedup.restore`**, not retryable, and a person decides.
8. **Result and audit.** The step result is `{ mode: "real", scope, outcome }` (plus `issues` on `failed`); never the value or its fingerprint. `WorkflowPublished` carries `deduplications: [ { nodeId, key, scope, retention } ]` for real steps (the key field path, not a value).
9. **Grants.** The table is in the `ingestion` schema, not `executions` (which denies DELETE): the Worker has SELECT / INSERT / UPDATE through the schema and DELETE on the table; the API only reads the schema.

## Consequences

- **Exact match only**: `INV-1`, `inv-1` and ` INV-1` are three keys. Normalise the key first (Transform data) if that matters.
- Two real Deduplicate steps on the same key field in one run: the second sees the first's claim as a duplicate.
- A For each list that changes between a run and its resume may attribute claims to other items.
- A Failed run gives its keys back; until an operator retries it, another run with the same key passes as unique, and the retry then fails `dedup.restore`.
- Keys are fingerprints, but a fingerprint of a short or guessable value (an invoice number) can be matched by someone who can read the table and guess values: the table is only readable by Verso's own logins.
