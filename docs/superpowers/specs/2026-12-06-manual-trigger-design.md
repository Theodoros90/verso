# Manual trigger: a Run button (design)

Date: 2026-12-06. Part of the owner's request the same day to make the remaining simulated steps real (order: Manual trigger first).
No new integration, package or migration; one API contract change (the workflow list says which workflows start manually).

## Intent

The Manual trigger says "someone starts a run from Verso", but Verso has no Run button: runs can only be submitted through
`POST /api/v1/workflows/{key}/executions`. Operators should start such a workflow from the workflow list, typing the one value the
step asks for (such as an invoice number).

## Decisions (Claude's calls, under the owner's "make them real" request)

- **Where:** a **Run…** item on the workflow card's ⋯ menu, like **Upload file…**, shown to people who may start runs (Operators and
  Admins, the existing `Operate` policy) for an active workflow whose latest published version starts with a Manual trigger.
- **What is sent:** the dialog calls the existing submit endpoint (same checks, rate limit, idempotency key, audit). With **Ask for**
  set, the person types one value, sent as text under the step's new **Value field** (a data path, default `input`), e.g.
  `{ "invoice": { "number": "INV-1" } }` for `invoice.number`. Without **Ask for**, the run starts with `{}` after a confirmation.
- **Who:** Verso's roles decide (Operators and Admins). The old **Who can start it** choices (template leads, credit control,
  workspace) name teams Verso does not know; the setting stays, optional, as information ("Team"), so saved steps still validate.
- **Contract:** `WorkflowSummaryDto` gains `manualRun: { ask, field } | null` (null unless active and starting with a Manual
  trigger). OpenAPI snapshot, generated types and docs/api.md updated in the same change.

## Approaches

- **Run button over the existing submit endpoint (chosen).** All the submit checks already exist; only the list needs to know what
  to ask.
- A new manual-run endpoint: duplicates the submit endpoint for no added protection (anyone who may run can already submit).
- A frontend reading the published definition: the list does not load definitions, and the rule "starts with a Manual trigger"
  belongs on the server, like `acceptsUpload`.

## Limitations

- One value, always text. Workflows that need more data are still submitted as JSON through the API.
- Any workflow can still be submitted through the API; the Run button is a convenience, not a restriction.

## Tasks

1. `ManualRunStep.Read(definition)` (Application/Workflows): the `{ ask, field }` of a Manual trigger start step, or null. Unit tests.
   Catalog: real description, `field` setting (data path, optional), `who` optional and retitled. Summary DTO + list query.
   API test: the list's `manualRun` for manual, inactive and other workflows. OpenAPI snapshot, `npm run gen:api`.
2. Frontend: `RunWorkflowDialog` (value input or confirmation, nested data from the field path, submit with an idempotency key,
   link to the run) and the card menu item. Vitest tests. docs/api.md, CLAUDE.md.
