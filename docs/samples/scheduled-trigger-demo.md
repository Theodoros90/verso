# Sample: Scheduled trigger demo (ADR 0026)

A workflow that nobody submits: the Worker starts a run at each time of a cron, generates a "Scheduled report" PDF and archives it.

```
Scheduled trigger (*/2 * * * *, Europe/Nicosia, switched on) -> Generate PDF "Scheduled report" -> Archive
```

All data is synthetic. Files: `tests/fixtures/scheduled-trigger/` (workflow, layout, sample data) and `tools/samples/load-scheduled-trigger-demo.ps1`.

## Run it

Prerequisites: the `ScheduledTrigger` migration applied, and the API and Worker running in Development (the script signs in as the synthetic `dev.admin`).

```powershell
powershell -ExecutionPolicy Bypass -File tools/samples/load-scheduled-trigger-demo.ps1            # every 2 minutes, waits up to 3 minutes for the first run
powershell -ExecutionPolicy Bypass -File tools/samples/load-scheduled-trigger-demo.ps1 -Cron '0 * * * *' -WaitMinutes 0   # hourly, don't wait
```

The script publishes a template `SCHED-<suffix>` and a workflow `scheduled-demo-<suffix>`, then (by default) waits for the first run and prints it.

## What to check

- **Executions:** a run every two minutes, started by `verso.scheduled-trigger`, with run key `sched:<yyyyMMddHHmm in UTC>`.
- **Run input:** `{ "schedule": { "scheduledFor": "...Z", "cron": "*/2 * * * *", "tz": "Europe/Nicosia" }, "reportType": "daily-heartbeat", "branch": "Nicosia HQ (synthetic)" }`. `scheduledFor` is the scheduled time, not the moment the Worker noticed it.
- **Archive:** folder `scheduled-trigger-demo`, metadata `ScheduledFor` and `ReportType`; Preview shows the PDF.
- **Database:** `SELECT * FROM ingestion.ScheduleWatches` shows `NextDueAt` moving forward after each fire.
- **No catch-up:** stop the Worker past a scheduled time and start it again: the missed time is skipped, the next one fires.

## Stop it

Deactivate the workflow on the Workflows page; the schedule stops with it. Or open it in the designer, switch off "Start runs on this schedule" and publish again.
