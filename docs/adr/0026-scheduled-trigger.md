# ADR 0026: Scheduled trigger (the Worker starts a run at the times of a cron)

- Status: **accepted 2026-12-01** (implemented 2026-12-01, awaiting acceptance). The product owner asked on 2026-12-01 to make the Scheduled trigger real and chose the run data: **the time it fired plus an optional fixed JSON "starting data"** (option B). Everything else below is the builder's call and can be corrected.
- Today the `scheduled-trigger` input step is simulated: its cron is stored and checked but nothing fires it, and runs are submitted to `POST /api/v1/workflows/{key}/executions`.
- Builds on [ADR 0025](0025-database-query-input.md): the same Worker pattern (a watch row per workflow, a conditional-update lock, Verso's own `CronSchedule`, missed times not caught up, a failure audited once per outage), the same path that starts a run (`ExecutionService.SubmitAsync`) and the same run-key idea.

## Context

Some bank jobs have no event to react to: a nightly statement run, a month-end report, a daily reconciliation. They need a start step that fires at fixed times with nobody submitting data. It runs no query and touches no outside system, so it needs no connection and no new package.

## Decision

1. **The step stays `scheduled-trigger`**, category input, port `out`. Settings:
   - `cron` and `tz` as before (five fields, the same time-zone list).
   - `enabled` (boolean, **absent means off**): "Start runs on this schedule". Off keeps the step simulated, so **a workflow published before this change does not suddenly start firing**; its author ticks the switch and publishes again. A step added from the designer has it on.
   - `data` (optional text, a JSON object, at most 4,000 characters, `x-widget` json): fixed "starting data" copied into every run. The key `schedule` is reserved (the validator refuses it).

2. **Schedule.** The Worker's `ScheduledTriggerService` (every 15 seconds) finds workflows whose latest published version starts with an enabled Scheduled trigger and that are active. Verso's `CronSchedule` and the step's time zone give `NextDueAt`. One Worker fires a workflow at a time (a conditional update of `LockedUntil` on `ingestion.ScheduleWatches`). When a workflow is first seen, or its schedule changes in a new published version, `NextDueAt` becomes the next scheduled time after now. **Missed times are not caught up**: a due time older than five minutes found when no Worker holds it is skipped and the next scheduled time is used.

3. **One fire, one run.** The run key is `sched:` + the scheduled time in UTC as `yyyyMMddHHmm`, so two Workers, or a retry, never start a second run for the same time (the unique index on workflow and run key). The run is started by `verso.scheduled-trigger` ("Scheduled trigger") through the same path as `POST …/executions`.

4. **What the run receives:** `{ "schedule": { "scheduledFor": "<ISO 8601 UTC>", "cron": "…", "tz": "…" }, …the starting data }`. `scheduledFor` is the scheduled time, not the moment the Worker noticed it (up to 15 seconds later).

5. **Failures.** Starting the run fails (database down, the workflow deactivated or no longer published, data over the limit): the same scheduled time is retried after `ScheduledTrigger:RetryInterval` (default 1 minute, never below 10 seconds) until the next scheduled time arrives; then it is given up. `ScheduledRunFailed` is audited once per outage (code only). Stopping or deactivating the workflow stops the schedule.

6. **Safety.** It runs nothing but the workflow's own steps, as any submitted run would. The starting data is author-typed constants and may be seen in the run input, so it must not hold secrets (the designer says so). Audit: `ScheduledRunStarted` (workflow key, scheduled time; no data), `ScheduledRunFailed`. The publish audit records `scheduledRuns: [{ nodeId, cron, tz }]` (not the data's values).

7. **Data.** One migration `ScheduledTrigger` with `ingestion.ScheduleWatches` (workflow id, workflow key, schedule text, next due, retry-of time, last fired, lock, last code, failing since). The Worker's existing schema-level grants on `ingestion` cover it.

8. **No new package, no new project, no API endpoint change** (only the node catalog's settings schema, so the OpenAPI snapshot may change if it lists it).

## Alternatives considered

- **Reuse `DatabaseWatches`** for the state: it requires a connection key and carries poll-only columns. A small own table is clearer than loosening that one.
- **Hangfire recurring jobs**: would need registering and removing jobs as workflows are published and deactivated; the watch table is the single source of truth, as for mailboxes and databases.
- **Catch up missed times**: not chosen, as in ADR 0025. A Worker that was down runs once at the next scheduled time.
- **Turn every existing scheduled step on automatically**: not chosen, a bank should not have workflows start by themselves after an upgrade.

## Consequences

- Workflow authors can now make Verso start runs on a timetable with no person involved. Latency after the scheduled time is at most one tick (15 seconds) plus the queue.
- The Scheduled trigger leaves the simulated list in CLAUDE.md and `docs/api.md`. SFTP, ERP, Form submission, Manual trigger and the others stay as they are.
- The scheduled time is the only thing the run knows about the clock; a Worker running behind its clock fires later, never twice.
- Verified with fake clocks only; the real timing across a clock change follows `CronSchedule` (ADR 0025).

## Open questions for the owner

1. Should a missed time be caught up once at Worker start (proposed: no)?
2. Should an administrator see the next scheduled time and last result on the workflow card (not built)?
