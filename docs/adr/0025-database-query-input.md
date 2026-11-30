# ADR 0025: Database query input (a scheduled SELECT starts one run per new row)

- Status: **accepted 2026-11-29** (implemented 2026-11-29, awaiting acceptance). The product owner decided on 2026-11-29: **(1) the query runs on a schedule (cron)**, **(2) one run per new row**, and **(3) write this ADR, then build**. The owner's go-ahead is the explicit approval that CLAUDE.md requires for a new real integration.
- Today the `database-query` input step is simulated ([NodeCatalog](../../src/Verso.Application/Workflows/NodeCatalog.cs), [docs/api.md](../api.md)). It stores a free-text connection name, a SELECT and a JSON parameter sample, queries nothing, and runs are submitted to `POST /api/v1/workflows/{key}/executions`. This ADR makes it real when the step names a Database connection.
- Builds on [ADR 0016](0016-database-connections.md) (Database connections, encrypted password, `DatabaseConnections:AllowedServers`, Worker-only drivers), [ADR 0019](0019-query-database-step.md) (SqlGuard, the read-only, rolled-back query service with row, time and size caps, and the rule that the login must be read-only) and [ADR 0024](0024-email-inbox-step.md) (the Worker's poll pattern: a watch row per workflow, a conditional-update lock, one run per item with a run key, `…PollFailed` audited once per outage).

## Context

Some work begins as rows in a bank system: new accounts to welcome, loans due for a statement, cases waiting for a letter. The simulated step cannot see them. The Query database step (ADR 0019) can read a database, but only inside a run that something else started. What is missing is a start step that looks at a table on a schedule and starts a run for each row that needs one.

Facts in the current code that shape the design:

1. **Only the Worker talks to the outside world.** The Worker runs the query; the API never connects to a Database connection.
2. **`IDatabaseQuery` already exists** (Worker only). It re-checks the SQL with SqlGuard, refuses connections that are switched off or on a server that isn't allowed, decrypts the password in memory, runs the SELECT in a transaction that is always rolled back, and caps rows (1–100), time (1–60 s) and size (256 KB). The input reuses it unchanged.
3. **A run key is unique per workflow** (`Executions` index on workflow and idempotency key). That index already prevents a second run for the same key, so no extra "rows seen" table is needed.
4. **The input runs before any run data exists**, so its SQL has no values to bind.

## Decision

1. **The step stays `database-query`**, category input, port `out`. New settings, used when `connection` is set:
   - `connection`: a Database connection key, chosen from the dropdown fed by `/api/v1/database-connection-options`. **None keeps the step simulated** (the old settings `conn`, `query`, `params` stay valid and are shown only then).
   - `sql`: one SELECT (or WITH … SELECT), checked by SqlGuard at design time, at publish time and again before every poll. **No `@parameters`**: there is no run data when the query runs (a placeholder is a design error).
   - `keyColumn`: the column whose value identifies a row. It must be among the columns the query returns.
   - `cron` and `tz`: five-field cron (minute, hour, day of month, month, day of week) and a time zone from the same list as the Scheduled trigger.
   - `maxRows` (1–100, default 100) and `timeoutSeconds` (1–60, default 30): the query service's own limits.

   Existing simulated drafts keep validating and stay simulated until a connection is chosen.

2. **Schedule.** Verso's own small cron evaluator (`CronSchedule`, no package): numbers, `*`, ranges `a-b`, steps `*/n` and `a-b/n`, lists, month names `JAN`–`DEC` and day names `SUN`–`SAT` (0 and 7 are both Sunday), `?` read as `*`. When both day of month and day of week are limited, either matching is enough (the classic cron rule). `L`, `W` and `#` are refused at design time. Times are evaluated in the step's time zone. A local time skipped by a clock change does not fire; a repeated local time fires once.

3. **Polling.** A Worker background service (`DatabasePollingService`) checks every 15 seconds for workflows whose poll is due. A poll is due when the published, active workflow's start step is a Database query input with a connection and `now ≥ NextDueAt`. One Worker polls a workflow at a time (a conditional update of `LockedUntil` on `ingestion.DatabaseWatches`, as for mailboxes). When a workflow is first seen, or its schedule changes in a new published version, `NextDueAt` becomes the next scheduled time after now. **Past times are not caught up**: a Worker that was stopped for a day runs once at the next scheduled time, not once per missed time.

4. **One new row, one run.** Each row whose key column holds a usable value starts exactly one run through the same path as `POST …/executions`. The run key is `dbrow:` plus the first 32 hex characters of SHA-256(connection, key column, key value), so the same row never starts a second run of that workflow, even after the query, schedule or version changes. Rows whose run already exists are skipped (no audit). A key value must be text, a whole or decimal number, a GUID or a date/time. A null key, another type or a value longer than 200 characters means the row is **skipped**: it is counted and audited once per poll as `DatabaseRowsSkipped` (count and reason code, no value).

5. **What the run receives.** `{ "row": { "<column>": <value>, … } }`, the row's columns as the Query database step would merge them (binary as base64, dates in ISO 8601). A row that cannot be serialised is skipped with reason `row.value_unsupported`.

6. **Rows must disappear from the result once they are handled.** Verso does not write to the source table. The query should return only rows that still need a run, for example `WHERE status = 'NEW'` with a later Write to database step (ADR 0020) that marks the row done, or `WHERE created_at > DATEADD(day, -1, SYSUTCDATETIME())`. Because the run key stops a second run, a row returned again is harmless. But a query that keeps returning more than `maxRows` already-handled rows would hide new ones. The step description and the docs say this, and each poll records `truncated` on the watch so the problem is visible.

7. **Failures.**
   - The connection is missing or switched off, the server isn't allowed, the password can't be read, the SQL is refused, the query fails, the result is too large, or the key column is not in the result: **the poll fails**. Verso logs the workflow key and code only, and writes a `DatabasePollFailed` audit entry once per outage (not per poll). It retries after `DatabaseInput:RetryInterval` (default 5 minutes), but never later than the next scheduled time.
   - Starting a run fails (database): the rows not yet started are tried at the next poll, and the run key prevents duplicates.
   - The workflow is deactivated or its latest version no longer has the input: polling stops (the watch row stays and is ignored).

8. **Safety rules**, enforced in code and tested:
   - It is **read-only** through the ADR 0019 service: SqlGuard plus a rolled-back transaction, and read-only transactions where the database has them. **The connection's login MUST be read-only**, limited to the tables the flows need. It is the protection; the guard and rollback are defence in depth (as ADR 0019).
   - Row values never appear in logs, events, audit or step results. They live only in the run's input and data, like the data of any submitted run. Audit records counts, the workflow key, the connection key and codes.
   - The publish audit records what will run: `databasePolls: [{ nodeId, connection, sql, keyColumn, cron, tz }]`.
   - At most `maxRows` (≤ 100) runs per poll.
   - Runs are recorded as started by the identity `verso.database-input` ("Database query input").
   - Audit: `DatabaseRowsReceived` (one per poll that started runs: count), `DatabaseRowsSkipped`, `DatabasePollFailed`.

9. **Data.** One migration `DatabaseInput` with `ingestion.DatabaseWatches` (workflow id, workflow key, connection key, schedule, next due, last poll, lock, last code, failing since, last started, last truncated). No secret, value or SQL is stored there. The Worker's existing schema-level grants on `ingestion` cover it, and the API needs no access beyond its existing `SELECT ON SCHEMA::ingestion`.

10. **No new package**, no new project, no API endpoint change. The engine step itself stays a pass-through: the row arrived with the submission.

## Alternatives considered

- **Poll every N minutes** instead of cron: simpler, but the owner chose cron, so statements can be run at business times.
- **One run with all rows** (`{ rows: [...] }`): the owner chose one run per row, so a failure stays with one record.
- **A high-water mark** (`WHERE id > @lastKey`): needs a typed parameter and an initial value per database. Left out; the run key makes repeats harmless and item 6 documents the filter. It can be added later as an optional `@lastKey`.
- **Marking rows in the source table** from the input: that would be a write without an Allow writes switch. Rejected; a Write to database step later in the flow does it, under ADR 0020's rules.
- **Hangfire recurring jobs per workflow**: would need registering and removing jobs as workflows are published and deactivated. The watch table is the one source of truth, as for mailboxes.

## Consequences

- Workflow authors can now make the Worker read a database on a timetable with no person involved. The read-only login is what keeps that safe.
- Latency is the schedule. Missed times are not caught up.
- As in ADR 0019, **only SQL Server can be verified against a live server** (LocalDB). The poll logic is tested with a fake query service.
- The Database query input leaves the simulated list in CLAUDE.md and `docs/api.md` in this change.

## Open questions for the owner

1. **Catch-up**: should a Worker that was down run once at start-up for a missed time (proposed: no)?
2. **Optional `@lastKey` high-water mark**: needed for tables where a status filter isn't possible?
3. **Rows per poll**: is 100 enough, or do some sources need batches over several polls in a row?
