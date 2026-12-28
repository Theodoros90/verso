# Sample: summarise and rate a complaint (Run AI prompt step)

A complaint arrives as data. A model writes a one-sentence summary, rates the urgency and says whether it is about a fee. A person checks the answer, and urgent complaints take their own path. Synthetic data only. Uses the Run AI prompt step ([ADR 0089](../adr/0089-run-ai-prompt-step.md)) and Human review ([ADR 0029](../adr/0029-human-review-step.md)).

```
API submission ─ Run AI prompt ─┬─ answered ─────┬─ Human review (answer) ─ approved ─ If / else (urgency = high)
                                ├─ needs-review ─┘
                                └─ failed ─ (the run ends Rejected)
```

## On a developer machine with Ollama

1. Install Ollama and pull a model, and check that the Worker uses it: steps 1 to 3 of [extract-fields-demo.md](extract-fields-demo.md).
2. With the API and the Worker running: `powershell -ExecutionPolicy Bypass -File tools/samples/load-ai-prompt-demo.ps1 -Approve`

Without `-Approve` the run waits for you under Jobs.

## The step's settings

| Setting | Value |
|---|---|
| Prompt | `Summarise the complaint {{message}} from {{customer.name}} in one sentence. Rate how urgent it is. Say whether it is about a fee. …` |
| Document | No document |
| Answer fields | `summary: text required`, `urgency: choice(low, medium, high) required`, `aboutFee: yes-no required` (one per line) |
| Review of the answer | A person always reviews it |
| Result name | `answer` |

Only `message`, `customer.name` and `fees` are sent. The customer's IBAN is in the data too, but the prompt doesn't name it, so the model never gets it.
