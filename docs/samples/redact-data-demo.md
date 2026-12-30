# Sample: mask a complaint before it is used further (Redact data step)

A customer's complaint holds names, an address, an account number, a phone number and an email address. Verso's exact rules hide what has a fixed form and what the data already knows. A model on the bank's own server then looks for the names the rules can't see, and a person checks the copy. Synthetic data only. Uses Redact data ([ADR 0094](../adr/0094-redact-data-step.md)) and Human review ([ADR 0029](../adr/0029-human-review-step.md)).

```
API submission ─ Redact data ─┬─ done ──────────┬─ Human review (redacted) ─ approved ─ If / else (copy ready)
                              ├─ needs-review ──┘
                              └─ failed ── (the run ends Rejected)
```

## Without a model

With the API and the Worker running: `powershell -ExecutionPolicy Bypass -File tools/samples/load-redact-data-demo.ps1 -RulesOnly`

The run ends by itself. The brother's name stays readable, because no rule knows it.

## With Ollama on a developer machine

1. Install Ollama and pull a model, and check that the Worker uses it: steps 1 to 3 of [extract-fields-demo.md](extract-fields-demo.md).
2. Run `powershell -ExecutionPolicy Bypass -File tools/samples/load-redact-data-demo.ps1`

The run waits for you under Jobs. Read the copy, hide what was missed and approve. A small model misses names, more of them in Greek: that is what the review is for.

## The step's settings

| Setting | Value |
|---|---|
| Values to mask | `text = complaint.text` |
| Known values to hide | `customer.name`, `customer.address` |
| The bank's own numbers | `customer number = C-######` |
| Rules | IBANs, card numbers, email addresses, long numbers |
| What replaces a hidden value | A label and the last 4 characters of numbers |
| Result name | `redacted` |

Later steps use `redacted.text`. The original stays in `complaint.text`, so check which of the two a later step names.
