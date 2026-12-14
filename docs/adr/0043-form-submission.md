# ADR 0043: Form submission step shows a real form to signed-in staff

- Status: accepted (implemented 2026-12-14, awaiting acceptance).
- Requested by the product owner on 2026-12-14 ("fix Form submission"). The decision it needs was taken on 2026-12-06: "Form submission: signed-in Operators/Admins only, no public form". No external integration, no new package, no migration; one API contract change (`WorkflowSummary.form`).
- Follows ADR 0034 (Manual trigger), which brought the Run… button. This step is the same idea with several questions instead of one.

## Context

The Form submission step said "starts a run from data entered in a form", but there was no form. Runs came only as JSON through `POST /api/v1/workflows/{key}/executions`. The step's settings were a form name, an access choice (signed-in staff or portal customers) and a sample submission that nothing used. PR #12 proposed hiding the step as "not built yet". This ADR makes it real instead.

## Decision

1. **The author lists the form's fields** in the step: `fields`, up to 20 rows of
   - `label` (≤ 100 characters),
   - `path` (a data path),
   - `type`: `text`, `number`, `date`, `yes-no` or `choice`; a choice's `options` are a comma-separated list of 1..20 different values of ≤ 100 characters,
   - `required`.

   The validator refuses:
   - an invalid path,
   - two fields with the same path,
   - paths where one sits inside the other (`a` and `a.b`),
   - the names `__proto__`, `constructor` and `prototype`,
   - a choice without choices.
2. **Signed-in staff only, no public form.** A step with fields and access `portal-customers` is an error: `form.portal_not_supported` (the option is now labelled "Portal customers (not supported)").
3. **Fill in form…** on the workflow card's menu works like Run… (ADR 0034):
   - **Who:** people who may submit runs (Operators and Admins, the existing `Operate` policy).
   - **Where:** active workflows whose latest published version starts with a Form submission step for staff that has fields.
   - **Contract:** the server decides which workflows get the form. `WorkflowSummary.form` is `{ name, fields: [{ label, path, type, required, options }] }` for those workflows, and null otherwise.
4. **What the dialog sends.** It submits through the **existing submit endpoint**, so the same checks, rate limit and audit apply. Each answer goes under its field's path:
   - numbers as JSON numbers,
   - dates as `yyyy-MM-dd`,
   - yes / no as `true` / `false` (always sent),
   - choices and text as trimmed text.

   Empty answers are left out. The dialog sends an `Idempotency-Key` that stays the same while the answers stay the same, so sending again after a failure never starts a second run.
5. **The step checks the data against the form.** A run can also come from the API, so the check happens in the step as well as in the dialog. The step:
   - finds every required answer present and not blank (`form.answer_missing`),
   - finds every answer of its type (`form.answer_invalid`): text ≤ 1,000 characters, a number, a real `yyyy-MM-dd` date, true / false, or exactly one of the choices.

   Problems take the new optional `failed` output. If that output is unconnected, the run ends **Rejected** with `data.form_invalid`. Issues name the field's label and path, **never the value**. The result is `{ fields }` (the count), plus `issues` on failure.
6. **Steps saved before stay as they were.** A step without fields passes the data on unchecked and never takes `failed`; the validator gives no warning for its unconnected `failed` output. Such a step still needs its sample submission, now an error from the validator (field `fields`: "Add the form's fields, or a sample submission") rather than from the schema. The sample is shown only while the form has no fields; the designer's `x-showWhen filled` now treats an empty list as empty.

## Consequences

- A workflow that starts with a form can be run by an operator without writing JSON, and the data the run gets always matches the form.
- Any published workflow can still be submitted through the API. A submission that does not answer the form is Rejected, not silently passed on.
- No file questions, no conditional questions, no multi-page forms, no default answers. A workflow that needs a file uses the File upload step (ADR 0023).
- No public or customer-facing form: Verso never publishes a page outside sign-in.
- PR #12 (hide the step as a placeholder) is superseded.
