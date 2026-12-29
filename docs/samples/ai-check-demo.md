# Sample: find problems in an invoice (Check data with AI step)

An invoice arrives as data with three planted errors. Verso's exact rules find two: the due date is before the invoice date, and the net total doesn't match the lines. The third, electricity measured in "months", is for the AI model, which may or may not find it. A person sees every finding, corrects the due date and approves. Synthetic data only. Uses Check data with AI ([ADR 0091](../adr/0091-check-data-with-ai-step.md)) and Human review ([ADR 0029](../adr/0029-human-review-step.md)).

```
API submission ─ Check data with AI ─┬─ clean ─── If / else (outcome = clean)
                                     ├─ issues ── Human review (invoice) ─ approved ─ If / else (due date corrected)
                                     └─ failed ── (the run ends Rejected)
```

## On a developer machine with Ollama

1. Install Ollama and pull a model, and check that the Worker uses it: steps 1 to 3 of [extract-fields-demo.md](extract-fields-demo.md).
2. With the API and the Worker running: `powershell -ExecutionPolicy Bypass -File tools/samples/load-ai-check-demo.ps1 -Approve`

Without `-Approve` the run waits for you under Jobs. With `-Good` the invoice has no planted errors, which shows whether the model raises a false alarm. Expect some: small models such as `qwen2.5:3b` reported values as missing that were there (see the first runs in ADR 0091). The two findings of the exact rules are always the same.

## The step's settings

| Setting | Value |
|---|---|
| Data to check | `invoice`, `lines`, `totals` |
| Exact rules | `required invoice.number`, `invoice.dueDate >= invoice.date`, `totals.net = sum lines.amount within 0.01`, `totals.gross = totals.net + totals.vat within 0.01` (one per line) |
| AI looks for | Missing values, contradictions, values that don't make sense |
| Notes for the model | `An invoice for electricity. Purchase order numbers are optional.` |
| Result name | `check` |

The customer's IBAN is in the data too, but it isn't in the data to check, so the model never gets it.
