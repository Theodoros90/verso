# Deduplicate: real duplicate detection Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A Deduplicate step with `mode = real` claims its business key in `ingestion.DedupKeys` and takes Unique or Duplicate; keys of Rejected / Failed runs are released.

**Architecture:** Pure helper `DeduplicateStep` (settings, canonical text, SHA-256) in `Verso.Application/Executions`; abstraction `IDedupKeys` in Application, implemented by `DedupKeyStore` in Infrastructure with one conditional SQL INSERT (does not touch the engine's change tracker). The engine's `deduplicate` handler claims; `RunAsync` releases after a finished run; a Worker `BackgroundService` cleans up hourly.

**Tech Stack:** .NET 10, EF Core 10 (SQL Server), xUnit + LocalDB.

**Spec:** docs/superpowers/specs/2026-12-05-deduplicate-design.md

## Global Constraints

- No package, no endpoint change. One migration `DedupKeys` (adds a table, drops nothing).
- `mode` absent or `simulated` ⇒ today's behaviour exactly (preview decides, result `{ simulated = true, checkedAgainstStore = false, outcome, key, scope }`).
- Never store, log, audit or put in a step result the key's value; only its SHA-256 hex (lower case, 64 chars).
- Canonical text: string → `"s:" + value` (exact); number → `"n:" + raw JSON text`; true/false → `"b:true"` / `"b:false"`.
- Across runs expiry = retention (`1d`,`7d`,`30d`,`90d`); current batch expiry = 1 day; `BatchExecutionId` = the run for current batch, null for across runs.
- Codes: port `failed` + Rejected `data.dedup_key_invalid`; resume conflict `dedup.restore` (not retryable).

## Review Focus

- Two runs with the same key at the same moment: exactly one Unique (Task 1 store test with two parallel claims).
- A retried / resumed run whose key is still its own: Unique, not Duplicate (Task 1, Task 3).
- A Rejected run's key: free for the next run immediately (Task 3).
- An expired row not yet cleaned up: counts as free (Task 1).
- Old steps without `mode`: still simulated, still validate (Tasks 2, 3).

---

### Task 1: Key fingerprint, table and store

**Files:**
- Create: `src/Verso.Application/Executions/DeduplicateStep.cs`, `src/Verso.Application/Executions/IDedupKeys.cs`, `src/Verso.Domain/Ingestion/DedupKey.cs`, `src/Verso.Infrastructure/Ingestion/DedupKeyStore.cs`, migration `DedupKeys`
- Modify: `src/Verso.Application/Abstractions.cs` (DbSet), `src/Verso.Infrastructure/Persistence/VersoDbContext.cs`, `.../Configurations/IngestionConfigurations.cs`, `src/Verso.Infrastructure/DependencyInjection.cs` (register `IDedupKeys`), `tools/db/least-privilege.sql` (`GRANT DELETE ON OBJECT::ingestion.DedupKeys TO verso_worker`)
- Test: `tests/Verso.UnitTests/Executions/DeduplicateStepTests.cs`, `tests/Verso.Api.Tests/DedupKeyStoreTests.cs`

**Interfaces (produces):**
- `DeduplicateStep`: `const ModeSimulated = "simulated", ModeReal = "real", ScopeBatch = "current-batch", ScopeAcrossRuns = "across-runs"`; `static string Mode(JsonElement config)`; `static string? Canonical(JsonElement value)` (null when not text/number/bool); `static string Hash(string canonical)`; `static TimeSpan Retention(string key)` (default 30 d).
- `IDedupKeys`: `Task<bool> ClaimAsync(DedupClaim claim, CancellationToken ct)` (true = Unique); `Task ReleaseAsync(Guid executionId, bool batchOnly, CancellationToken ct)`; `Task<int> CleanupAsync(DateTimeOffset now, CancellationToken ct)`.
- `record DedupClaim(Guid WorkflowId, string KeyPath, string KeyHash, Guid? BatchExecutionId, Guid ExecutionId, string NodeId, int Iteration, DateTimeOffset Now, DateTimeOffset ExpiresAt)`.

- [ ] **Step 1:** unit tests: canonical text of `"INV-1"`, `100`, `100.50`, `true`, `[1]` (null), `{}` (null); hash is 64 lower hex and differs for `"1"` vs `1`; `Mode({})` = simulated; `Retention("7d")` = 7 days. Store tests: first claim true; second (other execution) false; same execution+node+iteration true; same execution other iteration false; batch claim of run A doesn't block run B; expired row (ExpiresAt < Now) counts as free; 2 parallel claims → exactly one true; `ReleaseAsync(exec, batchOnly:false)` frees; `batchOnly:true` keeps across-run rows; `CleanupAsync` removes expired rows, rows of Rejected/Failed runs and batch rows of finished runs.
- [ ] **Step 2:** run both test classes — FAIL (types missing).
- [ ] **Step 3:** implement; migration via `dotnet tool run dotnet-ef migrations add DedupKeys ...`; apply to the test DB through the fixture (it migrates).
- [ ] **Step 4:** run — PASS. **Step 5:** commit `Deduplicate: key fingerprint, DedupKeys table and store`.

### Task 2: Catalog schema and design-time rules

**Files:** Modify `NodeCatalog.cs` (Node(Deduplicate…)), `GraphValidator.cs`; Test `GraphValidatorTests.cs`.

- Schema: `mode` (enum simulated/real, labels "Simulated" / "For real", `default` "simulated", title "Check"); `preview` gets `x-showWhen` mode equals simulated and leaves `required`; outputs add optional `failed`; description no longer says simulated-only; retention description drops "No deduplication store exists". Default config adds `"mode": "simulated"`.
- Validator: `mode = real`, scope current-batch, node not in any `ExecutionPlan.Loops` body → Warning `dedup.batch_outside_loop` on field `scope`; simulated with no preview → error on `preview`.
- [ ] Tests (theory): real without preview valid; simulated without preview → error `preview`; no `mode` with preview valid; real current-batch outside loop → warning; inside loop → none. Run FAIL → implement → PASS → commit `Deduplicate: mode setting and its checks`.

### Task 3: Engine claims, releases and restores

**Files:** Modify `ExecutionEngine.cs` (constructor `IDedupKeys dedup`; dispatch; `DeduplicateAsync`; `Rejects` + end-of-path case `(Deduplicate, "failed")` → `data.dedup_key_invalid`; release after `RunAsync`'s walk re-reading status; `RestoreAsync` branch; restore catch list), the 3 `new ExecutionEngine(` call sites in tests (pass the real store from DI), `ExecutionTestKit` (`dedupConfig`, `dedupAt` "after-validate" | "in-loop", `dedupDuplicateToPdf`); Test `tests/Verso.Api.Tests/DeduplicateExecutionTests.cs`.

- Result: `{ mode = "real", scope, outcome }`.
- [ ] Tests: first run Unique + Succeeded, second run same key Duplicate (unconnected: Succeeded there, no PDF); different key Unique; Rejected run (e.g. Validate fails after dedup? place dedup before a step that rejects: use data that passes dedup and fails Generate PDF) releases → next run Unique; missing key → Rejected `data.dedup_key_invalid`; current batch in loop with two equal line keys → second item Duplicate, keys gone after the run; across runs is per workflow (other workflow same key Unique); simulated step unchanged; resume after approval keeps Unique; resume after key taken by another run → Failed `dedup.restore`; result never contains the key. FAIL → implement → PASS (plus Lookup/Query/Fetch execution tests) → commit `Deduplicate: real claims in runs (ADR 0033)`.

### Task 4: Clean-up, audit, docs

**Files:** Create `src/Verso.Worker/DedupRetentionService.cs` (hourly, like `UploadRetentionService`), register in `Program.cs`; Modify `WorkflowService.cs` (`deduplications`: nodeId, key, scope, retention for real steps), `LeastPrivilegeTests.cs` (API can't DELETE ingestion.DedupKeys; the whole-flow test runs a real dedup under the Worker role), `docs/adr/0033-deduplicate.md`, `CLAUDE.md`, `docs/api.md`.
- [ ] Audit test FAIL → implement → PASS; full `Verso.UnitTests`, `Verso.Api.Tests`, frontend typecheck + vitest → commit `Deduplicate: clean-up, publish audit, ADR 0033, docs`.
