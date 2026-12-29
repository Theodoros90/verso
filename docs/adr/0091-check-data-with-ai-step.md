# ADR 0091: Check data with AI step: exact rules first, then a model points out what looks wrong

- Status: **accepted** (2026-12-29: the owner said "yes proceed" to question 1 and to building it with the defaults of questions 2 and 3); implemented the same day; the owner accepted the build on 2026-12-29. The [quality check](#tests) is still open: do it before real use. See [Implementation notes](#implementation-notes).
- Requested by the product owner on 2026-12-29: "the app support AI Validation: Identify missing, inconsistent or incorrect data?", then "yes, write the ADR for the AI validation step".
- Uses the AI connections of ADR 0087 and ADR 0088 and the Human review of ADR 0029. Follows the prompt rules of ADR 0089.
- New package: none. Migration: one column. New endpoints: none; the AI connection endpoints gain one field.

## Context

Verso can already find some problems in a run's data:

| Problem | Today | Gap |
|---|---|---|
| A required field is missing, or has the wrong format | Validate data | Human review doesn't mark the fields that failed |
| Totals don't match the lines, or dates are in the wrong order | A Run JavaScript rule in Transform data | The author has to write code |
| A value has the right format but makes no sense, such as an "Electricity supply" line measured in "months" | Run AI prompt | The author has to write the prompt and the answer fields, and a missing field makes the step fail before the model is asked |

A model can help with the last row. It brings three problems of its own:

1. **It misses problems.** "Nothing found" doesn't mean the data is right.
2. **It reports problems that aren't there.** Too many false alarms, and reviewers stop reading them.
3. **It is unreliable at arithmetic.** Sums and check digits need exact rules.

## Decision

### 1. The step

A new step `ai-check` ("Check data with AI"), in the AI assistance group. **It only reports. It never changes the data, and never approves or rejects a record.**

| Setting | Rule |
|---|---|
| `connection`, `model`, `timeoutSeconds` | As in the other AI steps |
| `data` | Required. 1 to 20 data paths to check, such as `invoice` or `totals`. Lists and groups are taken whole |
| `rules` | Optional. Exact rules that Verso checks itself, one per line (section 2) |
| `lookMissing`, `lookInconsistent`, `lookImplausible` | What the model looks for. All three by default, at least one |
| `instructions` | Optional, up to 2,000 characters: what is normal for this data, and what not to report. Fixed text, without `{{ }}` pieces |
| `resultName` | Where the outcome goes in the run's data, default `check` |

| Port | When |
|---|---|
| `clean` (required) | Every rule passed, and the model gave a complete answer without findings |
| `issues` (required) | At least one finding, from a rule or from the model |
| `failed` | None of the paths has a value, or the data is too long, or the provider filtered or refused the request. Unconnected: Rejected `data.check_invalid` |

**`clean` is given only for a complete, valid answer.** A timeout, a cut-off answer or one Verso can't read fails the run, as in the other AI steps.

### 2. Exact rules

Verso checks these before it asks the model:

```
required invoice.number
iban payment.iban
invoice.dueDate >= invoice.date
totals.gross = totals.net + totals.vat
totals.net = sum lines.amount within 0.01
```

- **`required` and the types** (`number`, `date`, `email`, `eu-vat`, `iban`) work exactly as in Validate data and use the same code.
- **Comparisons** are `=`, `<`, `<=`, `>` and `>=`. The left side is one field. The right side is one field, fields joined by `+` or `-`, or `sum list.field`.
- `within` allows a rounding difference. Numbers are compared as exact decimals, dates as `yyyy-mm-dd`.
- A comparison that can't be made, because a value is missing or isn't a number or date, is a finding too. It is never skipped silently.
- Up to 30 rules and 4,000 characters, checked at publish. No other functions: anything else stays in a Run JavaScript rule.

The model is asked even when a rule has failed, so the reviewer sees all the findings at once.

### 3. What the model gets

One request, with no tools, no history and temperature 0 where the model accepts it.

- **System message:** Verso's fixed instructions, the chosen checks and the author's instructions.
- **User message:** the values at the chosen paths, as marked data, in the form ADR 0089 uses. A path without a value is sent as "no value", because missing data is what the step looks for.
- **Findings from the rules**, by field and rule, so the model doesn't repeat them.
- At most 30,000 characters. More takes `failed`: checking half a list could wrongly give `clean`.

The fixed instructions also say:

- Report only what this data shows. Don't assume facts from outside it.
- Don't calculate; Verso has checked the sums.
- Name the fields, and don't repeat their values.
- Don't judge a person, such as their creditworthiness or honesty.

### 4. The findings

The answer schema is a list of findings:

| Part | Rule |
|---|---|
| `field` | A path in the checked data, such as `lines[2].unit` |
| `otherField` | Optional: the field it conflicts with |
| `kind` | `missing`, `inconsistent` or `implausible` |
| `explanation` | Plain text, up to 300 characters |

- Verso checks the kind and that each field exists. **A finding with an unknown field is kept and marked**, not dropped, so a real problem isn't hidden.
- At most 50 findings are kept. More are counted and reported (`check.more_findings`).
- Each finding says whether it came from a rule or from the model.
- **No severity and no confidence.** The model's own estimate isn't a reliable reason to skip or rank a finding.

**The run's data gets only `{ outcome, count }`** under `resultName`. The explanations stay in the step result, so no later step can put unread model text into a document or an email.

### 5. A person decides about every finding

- **`issues` must lead straight to a Human review** (`check.review_required` at publish).
- That review's `field` must be a group the step checked, such as `invoice`, or `resultName` when the reviewer only has to decide and not correct.
- **Human review shows the findings above the values** and marks the fields they name. Rule findings come first. Model findings are labelled "Suggested by AI: may be wrong".
- The reviewer corrects and approves, or declines, as today.
- **`clean` may go on without a person.** The step only adds a check: without it, the same record would have gone on as well. The step's description and the run page say "No problems found", never "valid" or "approved".
- The designer warns when `rules` is empty (`check.no_rules`): the model is then the only check in this step.

Corrected values aren't checked again. Put a Validate data step after the review where that matters.

### 6. Permission

**One permission is new: "Allow Check data with AI" (`allowChecks`) on each AI connection**, next to the workflow list.

- **Off for cloud connections**, including existing ones. This step typically sends whole records, which earlier approvals didn't cover.
- On for the bank's own servers, where the data stays in the bank.
- Switching it on for a cloud connection shows what may leave the bank, asks for confirmation and is audited. Without it the run fails with `ai.use_not_allowed`, before the secret is decrypted.

Values are not masked, as in the other workflow steps.

### 7. Runs, results and audit

- **Step result:** connection, provider, model, tokens, duration, the paths checked, the number of rules and the findings. It is kept, so a resumed run doesn't ask again.
- **Explanations may still quote a value**, although the model is told not to. Like other AI results, they are visible to anyone who may open the run.
- **Never stored or logged:** the values as sent and the raw answer.
- **Audit:** the cloud request entries of ADR 0087. The publish audit adds `aiChecks` with the connection, provider, model, paths, rules, checks and instructions.
- **Retries, test runs and For each** work as in Run AI prompt, including the warning about time and cost inside a loop.

### 8. Code

- `AiCheckStep` holds the pure parts: messages, schema and the check of the answer. `DataRules` holds the rules and calls `ValidationRules` for the types.
- The call goes through `AiModelClient` as a new use, so every provider works without its own code.
- The waiting Human review gets the findings from the step before it, as it does today for `fromPicture` (ADR 0090).
- Migration `AiConnectionChecks` adds `AllowChecks` to `connections.AiConnections`.

## Example

```
API submission → Check data with AI (invoice, customer, lines, totals, payment)
  ├─ clean ───────────────────────────→ Generate PDF
  └─ issues → Human review (invoice) ─→ Generate PDF
```

## Alternatives considered

- **Only a ready-made prompt for Run AI prompt.** No build, and enough for one or two workflows. But missing fields stop it, findings aren't shown at their fields, and sums are left to the model or to code.
- **Add AI to Validate data.** That step is exact and free of outside calls. A step that sometimes asks a model would blur what "valid" means.
- **Let the model correct the values.** A plausible wrong correction is harder to notice than a flagged field.
- **Let findings reject the run.** A false alarm would then stop a correct record, and a rejected run can't be retried.
- **Statistical checks against earlier runs**, such as "this amount is ten times the usual". Useful, but it needs a store of past values and its own decision on keeping them.

## Consequences

- Authors get exact checks without code, and one place where a person sees every problem.
- **People may trust `clean` too much.** It means "nothing found". The bank shouldn't make this step its only control.
- **Every false alarm costs a reviewer's time.** `instructions` can reduce them. How many there are depends on the model and is not known yet.
- Human review shows one group of plain values and lists of rows. For a record with several groups, the reviewer sees all the findings but can correct only the chosen group. A group that holds another group can't be reviewed, as today.
- The rule in `CLAUDE.md` about what a model may receive gets one more case: the data an author chose to have checked.
- **Checks on data about people may have legal limits.** The bank should confirm this before using the step for decisions about customers.
- **Not included:** comparing data with the uploaded document (question 3), checks against earlier runs or outside sources, automatic correction, and checking again after a review.

## Tests

- **Rules:** each form, missing and wrong types, rounding, empty lists, large numbers and every publish error.
- **Request:** missing paths, too much data, and data that looks like an instruction stays in the user message.
- **Answer:** no findings, unknown fields, too many findings, and cut-off or invalid answers, which must never give `clean`.
- **Review:** both publish rules, the findings and marks in Human review, and no explanation in the run's data.
- **Permission:** refused with nothing sent, and off for existing cloud connections after the migration.
- **Runs:** resume without a second request, retries, test runs and For each.
- **Compatibility:** the existing AI steps send exactly the same requests as before.

**Quality check, before real use:** at least 100 made-up records, half of them with one planted error of a known kind, checked by the model the bank plans to use. Report the errors found, the errors missed and the false alarms, separately for rules and model. Automated tests with scripted answers can't show this.

Documents to update with the build: ADR 0029 (a note pointing here), `docs/api.md`, `docs/runbook.md`, the OpenAPI snapshot and generated types, `CLAUDE.md` (its AI rule and list of approved integrations), and a sample in `docs/samples`.

## Implementation notes

Where the build differs from the text above, or fills a gap in it:

- **What the model looks for is three switches**, not one list setting. The form shows them as check boxes.
- **A fourth kind of finding, `invalid`**, comes only from the rules: a wrong format, or a comparison that can't be made.
- **`=` also compares two texts**, such as `payment.reference = invoice.number`. A date against a number is a finding.
- **`within` works with `=`, `<=` and `>=` on numbers only.**
- **A comparison needs a field on both sides.** A fixed value, such as `totals.gross > 0`, isn't possible yet.
- **For a sum, only the first bad row is reported.**
- **`resultName` can't be a group the step checks**, because the outcome would replace it.
- **An answer Verso can't read fails the run** with `ai.bad_answer`, also when only one finding in it is unreadable.
- **Checking a group that holds the password made by Protect PDF is warned about** (`protect.password_used_elsewhere`).
- A list's rows count from 0 in the stored findings, and from 1 on the screen.

### First runs with a real model (2026-12-29)

A local Ollama on a developer machine, through the Development setting (not through an AI connection), with the synthetic invoice of [the sample](../samples/ai-check-demo.md). One run each, so this is an impression, not a measurement:

| Model | Invoice with three planted errors | Correct invoice |
|---|---|---|
| `qwen2.5:3b` | The rules found their two. The model missed the third ("18,450 months" of electricity), and reported a due date that was there as missing | One false alarm: the invoice number, which was there, "missing" |
| `qwen2.5:1.5b` | No answer within 120 s; Verso tried again | Four false alarms |

The step itself worked: the run waited for the review, the corrected due date reached the next step, and no value or explanation was in the logs or the audit. **These two models are too small for the model part of this step.** A bank needs a larger one, checked with the 100 records of the [quality check](#tests). The exact rules don't depend on a model.

The migration was also tried on a database that already had connections: `allowChecks` was on for `ollama` and `custom-rest`, off for `azure-openai` and `anthropic`.

## Open questions for the owner (answered 2026-12-29: yes to 1, the defaults for 2 and 3)

1. **May this step send the data an author chooses, including whole records, to the model?** For cloud providers only with the new permission in section 6. This is the approval the build needs, so there is no default.
2. **May a record go on without a person when nothing was found?** Default: yes, as in section 5. If not, `clean` must also lead to a Human review.
3. **Should the step also compare the data with the uploaded document?** Default: later. Extract fields already checks that its text values occur in the document, and scanned documents would add false alarms from misread text.
