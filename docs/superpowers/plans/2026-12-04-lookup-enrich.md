# Lookup / enrich data: real lookups Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** The Lookup / enrich data step looks a record up for real, in a Database connection (Verso writes the SELECT) or through an API connection (one GET), chosen per step; `none` stays simulated.

**Architecture:** A small pure helper `LookupEnrichStep` (identifiers, SQL text, nested set) in `Verso.Application/Executions`. The engine's `lookup-enrich` handler dispatches on `source` and reuses the existing `IDatabaseQuery` (ADR 0019) and `IApiFetch` (ADR 0021) services through the engine's existing `RunQueryAsync` / `RunFetchAsync` error mapping. Catalog schema + `GraphValidator` carry the per-source rules; the designer needs no code (SchemaForm, `x-showWhen`, existing connection widgets).

**Tech Stack:** .NET 10, xUnit, LocalDB integration tests, React SchemaForm (no change).

**Spec:** docs/superpowers/specs/2026-12-04-lookup-enrich-design.md

## Global Constraints

- No new package, no migration, no endpoint change.
- `source` absent or `none` ⇒ exactly today's simulated behaviour (outcome `found`, result `{ simulated = true, lookedUp = false, conn, key, destination }`).
- Identifier pattern `^[A-Za-z_][A-Za-z0-9_]{0,127}$`; `table` may be `schema.name` (two identifiers); not quoted.
- Generated SQL exactly: `SELECT {c1}, {c2} FROM {table} WHERE {matchColumn} = @key`; `maxRows` 2; timeout 15 s.
- API: `ApiFetchRequest(apiConnection, resolvedPath, [], 64 * 1024, 15 s)`.
- Step results hold counts, HTTP status, duration, connection key only: never a key value, row value, path or answer.
- Reject codes: `data.lookup_not_found` (unconnected `missing`), `data.lookup_invalid` (unconnected `failed`).

## Review Focus

- Key value is a list/object or missing → `failed`, nothing sent (test in Task 3).
- Two rows for one key → `failed` with `lookup.not_unique`, data unchanged (Task 3).
- No match, `missing = continue`, Not found unconnected → destination set to null, `found` (Task 3).
- A workflow saved before this change (no `source`) still validates and runs simulated (Tasks 2 and 3).
- Destination nested under a scalar (`customer` is text) → replaced by an object, as Map fields does (Task 1).

---

### Task 1: `LookupEnrichStep` helper

**Files:**
- Create: `src/Verso.Application/Executions/LookupEnrichStep.cs`
- Test: `tests/Verso.UnitTests/Executions/LookupEnrichStepTests.cs`

**Interfaces:**
- Produces:
  - `public const string SourceNone = "none", SourceDatabase = "database", SourceApi = "api";`
  - `public const int MaxColumns = 50;`
  - `public static string Source(JsonElement config)` → `none` when absent/unknown.
  - `public static string? ValidateTable(string table)` → problem text or null.
  - `public static string? ValidateColumn(string column)`.
  - `public static (IReadOnlyList<string> Columns, string? Problem) ParseColumns(string? text)` — comma or newline separated, trimmed, 1..50, each valid, no duplicates (case-insensitive).
  - `public static string BuildSql(string table, string matchColumn, IReadOnlyList<string> columns)`.
  - `public static JsonElement WithValue(JsonElement data, string path, JsonNode? value)` — sets a dotted path, creating/replacing objects on the way (same rule as `FieldMapper.Set`); throws `StepException("lookup.data_not_object", …)` when the root isn't an object.

- [ ] **Step 1: Write failing tests**: `BuildSql("dbo.Customers","CustomerId",["Name","Email"]) == "SELECT Name, Email FROM dbo.Customers WHERE CustomerId = @key"`; `ValidateTable` accepts `Customers`, `dbo.Customers`, rejects `dbo.x.y`, `Cust omers`, `[x]`, `x;drop`, `""`, 129-char name; `ParseColumns("Name, Email\nSegment")` → 3; rejects empty, duplicate `name, Name`, 51 columns, `a-b`; `Source` of `{}` and `{"source":"x"}` is `none`; `WithValue` on `{"customer":"text"}` at `customer.profile` → `{"customer":{"profile":…}}`; on `[]` throws code `lookup.data_not_object`.
- [ ] **Step 2: Run** `dotnet test tests/Verso.UnitTests --filter LookupEnrichStepTests` — FAIL (type missing).
- [ ] **Step 3: Implement** with a `[GeneratedRegex]` for the identifier.
- [ ] **Step 4: Run** the same command — PASS.
- [ ] **Step 5: Commit** `Lookup / enrich: identifier, SQL and nested-set helper`.

### Task 2: Catalog schema and design-time rules

**Files:**
- Modify: `src/Verso.Application/Workflows/NodeCatalog.cs` (Node(LookupEnrich…), ~line 604)
- Modify: `src/Verso.Application/Workflows/GraphValidator.cs` (new `case NodeCatalog.LookupEnrich:` beside `FetchApi`)
- Test: `tests/Verso.UnitTests/Workflows/GraphValidatorTests.cs` (keep `LookupEnrich_NeedsAConnectionTwoFieldsAndAMissChoice` passing)

**Interfaces:**
- Consumes: Task 1 helpers, `ApiPathTemplate.Validate`.
- Produces config keys: `source` (enum none/database/api, labels "None (simulated)", "Database table", "API"), `conn` (`x-showWhen` source equals none), `databaseConnection` (`x-widget` database-connection, key pattern as Query database), `table`, `matchColumn`, `columns` (multiline), all `x-showWhen` source equals database; `apiConnection` (`x-widget` api-connection), `path` (mono) `x-showWhen` source equals api; `key`, `destination`, `missing` unchanged. Schema `required`: `key`, `destination`, `missing` only. Description drops "Simulated", says None stays simulated. Default config adds `"source": "none"`.

- [ ] **Step 1: Write failing tests** `LookupEnrich_SourceRules` (theory): none + blank conn → error field `conn`; database missing connection / bad table / bad matchColumn / bad columns → error on that field; database all valid → no error; api missing connection or path `customers` (no leading /) → error field `path`; api valid → none; a definition without `source` and with `conn` → valid.
- [ ] **Step 2: Run** `dotnet test tests/Verso.UnitTests --filter GraphValidatorTests` — FAIL.
- [ ] **Step 3: Implement** the schema and the validator case (messages name the field; `config.invalid`).
- [ ] **Step 4: Run** the GraphValidator and NodeCatalog tests — PASS.
- [ ] **Step 5: Commit** `Lookup / enrich: source setting and its checks`.

### Task 3: Engine runs the real lookup

**Files:**
- Modify: `src/Verso.Application/Executions/ExecutionEngine.cs` (dispatch line 560; refactor `RunQueryAsync` to take a `DatabaseQueryRequest`; new `LookupEnrichAsync`; two cases in the end-of-path switch near line 2184)
- Modify: `tests/Verso.Api.Tests/ExecutionTestKit.cs` (`lookupConfig` parameter on `PublishInvoiceWorkflowAsync`, node id `lookup` before the PDF step, `lookupMissingToPdf`/`lookupFailedToPdf` flags like the query ones)
- Test: `tests/Verso.Api.Tests/LookupEnrichExecutionTests.cs` (uses `FakeDatabaseQuery` and the fake `IApiFetch` used by `FetchApiExecutionTests`)

**Interfaces:**
- Consumes: Task 1, `DataPath.TryResolve`, `ApiPathTemplate.Resolve`, `RunFetchAsync`, `HasAnswer`, `run.Plan.Next(node.Id, "missing")`.
- Produces: `private async Task<Outcome> LookupEnrichAsync(Run run, WorkflowNode node, CancellationToken ct)`; `private async Task<DatabaseQueryResult> RunQueryAsync(DatabaseQueryRequest request, CancellationToken ct)` (Query database builds its request then calls it).

Behaviour: key unresolvable or not text/number/bool → `failed` `{ issues: [{ code: "lookup.key_missing" | "lookup.key_invalid", field: keyPath }] }`, nothing sent. Database: 2 rows → `failed` `{ issues: [{ code: "lookup.not_unique" }], rows: 2, connection }`; 1 row → destination = row object, `found`, result `{ rows, columns, durationMs, connection }`. API: answer → destination = body, `found`, result `{ status, durationMs, responseBytes, connection }`. No match: `missing` connected → `missing`, data unchanged; else `continue` → destination null, `found`; else `missing` → end-of-path Reject `data.lookup_not_found`. Unconnected `failed` → Reject `data.lookup_invalid`.

- [ ] **Step 1: Write failing tests**: `Database_found_merges_the_row_under_the_destination` (asserts SQL text, `@key` parameter = submitted id, MaxRows 2, PDF shows the row's marker, result keys exactly `rows, columns, durationMs, connection`, marker absent from execution JSON apart from archive metadata); `Database_two_rows_fail_not_unique_and_reject`; `Missing_key_rejects_and_sends_nothing`; `No_row_continue_sets_null_and_succeeds`; `No_row_fail_rejects_lookup_not_found`; `No_row_with_missing_connected_takes_it`; `Api_found_merges_the_answer` (path resolved, encoded); `Api_404_with_fail_rejects`; `Api_503_is_retried_like_fetch`; `Without_source_stays_simulated`.
- [ ] **Step 2: Run** `dotnet test tests/Verso.Api.Tests --filter LookupEnrichExecutionTests` — FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** it plus `QueryDatabaseExecutionTests` and `FetchApiExecutionTests` — PASS.
- [ ] **Step 5: Commit** `Lookup / enrich: real database and API lookups (ADR 0032)`.

### Task 4: Publish audit, docs, frontend fixture, full check

**Files:**
- Modify: `src/Verso.Application/Workflows/WorkflowService.cs` (`lookups` beside `apiFetches`: nodeId, source, connection, table, matchColumn, columns or path; only non-`none` steps)
- Create: `docs/adr/0032-lookup-enrich.md`
- Modify: `CLAUDE.md` (post-MVP line; architecture "simulated" list; integrations list), `docs/api.md` line 508 (node description), `src/verso-web/src/features/workflows/designer/WorkflowDesignerPage.test.tsx` only if its fixture expectations break
- Test: the publish audit test file that asserts `apiFetches` (add `lookups` case)

- [ ] **Step 1: Write failing test** publishing a database lookup and an api lookup records `lookups` with those fields and no key path.
- [ ] **Step 2: Run** it — FAIL. **Step 3: Implement. Step 4: Run** — PASS.
- [ ] **Step 5: Verify**: `dotnet build Verso.slnx`; `dotnet test Verso.slnx -m:1` (UnitTests and Api.Tests at least); in PowerShell `cd src/verso-web; npm run typecheck; npx vitest run src/features/workflows`. All PASS.
- [ ] **Step 6: Commit** `Lookup / enrich: publish audit, ADR 0032, docs`.
