# ADR 0034: Manual trigger starts runs from a Run button

- Status: accepted (implemented 2026-12-06, awaiting acceptance).
- Requested by the product owner on 2026-12-06 ("make the other simulated steps real too"; build order Manual trigger first). No external integration, no new package, no migration; one API contract change (`WorkflowSummary.manualRun`).
- Design: docs/superpowers/specs/2026-12-06-manual-trigger-design.md.

## Context

The Manual trigger says "someone starts a run from Verso", but Verso had no Run button: runs could only be submitted as JSON through `POST /api/v1/workflows/{key}/executions`, and the step's "Who can start it" groups (template leads, credit control, workspace) named teams Verso does not know.

## Decision

1. **Run…** on the workflow card's menu, for people who may submit runs (Operators and Admins, the existing `Operate` policy), on active workflows whose latest published version starts with a Manual trigger. The server decides which: `WorkflowSummary.manualRun` is `{ ask, field }` for those, null otherwise.
2. The dialog submits through the **existing submit endpoint** (same checks, rate limit, audit). With **Ask for** set, the person types one value, sent as **text** under the new **Value field** (a data path, default `input`; `invoice.number` gives `{ "invoice": { "number": "…" } }`). Without it, the run starts with `{}` after a confirmation.
3. The dialog sends an `Idempotency-Key` that is kept while the value stays the same, so trying again after a failure never starts a second run; a changed value gets a new key.
4. **Who** becomes optional and is shown "for information" only: Verso's roles decide who may start runs. Saved steps still validate.

## Consequences

- One value, always text. Workflows that need more data are still submitted as JSON through the API.
- Any published workflow can still be submitted through the API; Run… is a convenience, not a restriction.
- No new endpoint: anyone who may press Run… could already submit.
