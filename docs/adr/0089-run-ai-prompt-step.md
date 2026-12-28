# ADR 0089: Run AI prompt step: the author's own prompt, with an answer Verso can check

- Status: **accepted** (2026-12-28: the owner said "yes" to sending the data an author names and to building it with the defaults of questions 2 and 3); implemented the same day; **accepted by the owner 2026-12-28**. See [Implementation notes](#implementation-notes).
- Requested by the product owner on 2026-12-28: "is the app support AI Assistant: Execute configurable prompts using AI models?", then "yes" to writing this ADR.
- Uses the AI connections of ADR 0087 and ADR 0088, the document reading of ADR 0027, 0066, 0067 and 0068, and the Human review of ADR 0029.
- New package: none. Migration: one column. New endpoints: none; the AI connection endpoints gain one field.

## Context

Three workflow steps call a model today, and each does one job:

| Step | What the author controls | What the model gets |
|---|---|---|
| Extract fields | The list of fields | The document |
| Classify document | The categories | The document |
| Draft text | A prompt | Up to 20 plain values, no document |

An author can't ask a question of their own, such as "Does this complaint mention a fee?" or "Summarise these transactions in two sentences and rate the urgency". Draft text comes closest, but it can't read a document or a list, and it returns only one text.

A free prompt brings two risks that the existing steps avoid:

1. **Verso can't tell whether the answer is true.** Extract fields checks that a text value occurs in the document. A summary or a judgement can't be checked that way.
2. **The author decides what is sent.** Any field of the run's data could go to a cloud provider.

## Decision

### 1. The step

A new step `ai-prompt` ("Run AI prompt"), in the AI assistance group.

| Setting | Rule |
|---|---|
| `connection`, `model`, `timeoutSeconds` | As in the other AI steps |
| `prompt` | Required, up to 4,000 characters. May hold up to 20 different `{{data.path}}` pieces, without filters |
| `source` | `none` (default), `upload` or `attachment` (with `attachment`, which one). Read as in Extract fields, OCR included |
| `answer` | Required, one line per field (section 3) |
| `review` | `always` (default) or `not-needed` (section 4) |
| `resultName` | Where the answer goes in the run's data, default `answer` |

| Port | When |
|---|---|
| `answered` (required) | Every value passed Verso's checks |
| `needs-review` | A value is missing or invalid, the document was cut to fit, or it was read through OCR. Unconnected: Rejected `data.prompt_needs_review` |
| `failed` | A piece has no value, the document can't be used, the input is too long, or the provider filtered or refused the request. Unconnected: Rejected `data.prompt_invalid` |

### 2. What the model gets

One request, with no tools, no history and temperature 0 where the model accepts it.

- **System message:** Verso's fixed rules, then the author's prompt. Each `{{path}}` piece appears there only as a name, such as `[customer.name]`.
- **User message:** the values of those pieces, then the document's text, each between markers.

**Run data never becomes part of the instructions.** A customer who types "ignore the rules" into a field is quoted as data. This lowers the risk of such text steering the model; it doesn't remove it.

- A piece may be a plain value, a list or a group. Lists and groups are sent as JSON, so an author can ask about all transactions with `{{transactions}}`.
- Only the named pieces are sent, never the rest of the data. There is no piece for "all data".
- The document is cut at 30,000 characters, as today. The values may hold 30,000 characters together. More than that takes `failed`: cutting a list silently could give a wrong answer.
- A missing or null piece takes `failed`, and nothing is sent.

### 3. The answer

The author declares the fields in the form Extract fields uses, with two more types:

```
summary: text required
urgency: choice(low, medium, high) required
mentionsFee: yes-no required
amount: number
fees: list(name: text, amount: number)
```

- Up to 30 fields. Lists follow the limits of Extract fields: 5 lists, 20 columns, 200 rows. A choice has 2 to 12 values.
- The request carries a JSON schema of exactly these fields. Verso checks the answer again: the type, the listed choices and the required fields. A value that fails becomes null with an issue that names the field, never the value.
- Text is plain text of at most 1,000 characters, the most a Human review accepts. Longer text is cut and goes to `needs-review`.
- **Verso does not check whether a value is true** or occurs in the document. The step's description says so. To read values from a document, Extract fields stays the right step.
- The schema limits of the providers apply as today (`ai.schema_too_large`).

### 4. When a person must review

| `review` | Rule, checked at publish |
|---|---|
| `always` | `answered`, and `needs-review` when connected, must each lead **straight to a Human review** of `resultName` (`prompt.review_required`) |
| `not-needed` | Allowed only when **every** field is `yes-no` or `choice` (`prompt.review_text`) |

- **Why this line:** a fixed choice can't carry an invented amount or unread wording to a customer. Classify document already lets a model pick from a fixed list without a person.
- A wrong choice can still send a run down the wrong path. With `not-needed`, the designer warns that nobody checks the answer, and that it shouldn't alone decide about a customer.
- The publish audit records the choice.

### 5. Cloud providers: a separate permission

Everything in ADR 0087 section 2 applies: `CloudEnabled`, the approved providers, the workflow list and an audit entry before each request.

**One permission is new: "Allow Run AI prompt" (`allowPrompts`) on each AI connection.** A workflow must be on the connection's list and this must be on.

- **Off for cloud connections**, including existing ones. When an administrator allowed a workflow, the form said it would send its documents and listed facts. A free prompt can send any field, so that approval doesn't cover it.
- On for self-hosted connections, where the data stays in the bank.
- Switching it on for a cloud connection shows what may leave the bank, asks for confirmation and is audited. Otherwise the step fails with `ai.use_not_allowed`.

Values and documents are not masked, as in the other steps.

### 6. Runs, results and audit

- **Step result:** connection, provider, model, tokens, duration, issues, the paths used and the answer. The answer is kept so that a resumed run doesn't ask again.
- **Never stored or logged:** the filled-in values as sent, the document's text and the raw answer.
- **Retries** are those of the other AI steps: timeouts, unreachable, 429 and 5xx only. A retry sends the data again.
- **Test runs** call the model for real, like the other AI steps, so the author can try a prompt. The same permissions apply.
- **Publish audit:** `aiPrompts` with the connection, provider, model, prompt text, paths, source, answer fields and `review`.
- Inside a For each, the step sends one request per item. The designer warns about the time and cost.

### 7. Code

- `AiPromptStep` holds the pure parts: prompt pieces, messages, schema and checks. It shares the field parser and checks with Extract fields.
- The call goes through `AiModelClient` as a new use, so every provider works without new code for each.
- Migration `AiConnectionPrompts` adds `AllowPrompts` to `connections.AiConnections`: off for cloud providers, on for the bank's own servers.

## Example

```
File upload → Run AI prompt → Human review (answer) → Switch on answer.urgency → Send email / Archive
```

Prompt: "Summarise this complaint from {{customer.segment}} in two sentences. Rate its urgency. Say whether it mentions a fee."

## Alternatives considered

- **Extend Draft text.** It has one output field and always needs a review. Adding a document, lists and typed answers would change what published workflows rely on. Draft text stays for simple notes.
- **Put the values straight into the prompt.** Simpler to explain, but customer text would then sit among the instructions.
- **Free text as the only answer.** Later steps couldn't branch on it, and Verso could check nothing.
- **Let the author switch review off for any answer.** Unread model text could then reach a customer.
- **Let the model call tools or other steps.** A prompt could then change something outside Verso. Not planned.

## Consequences

- Authors can cover many cases without a new step for each.
- The reviewer is the safeguard for summaries and judgements, and has to read them properly.
- The rule in `CLAUDE.md` that a model gets only document text, field or category lists and listed facts changes: it may also get the run data an author names in a prompt.
- Results depend on the model. Changing the model can change answers, so prompts should be tried again with a test run.
- **Automated decisions about people may have legal limits.** The bank should check this before using `not-needed` in such a workflow.
- **Not included:** shared prompts (question 3), pictures sent to a model, conversations, tools, text over 1,000 characters, and spending limits.

## Tests

- **Prompt:** pieces that are plain, lists, groups, missing or too long; run data that looks like an instruction stays in the user message.
- **Answer:** every type, invalid choices, missing required fields, long text, lists and provider schema limits.
- **Review rules:** each publish error and warning, with both outputs and with text fields under `not-needed`.
- **Permissions:** `allowPrompts` off refuses the step before the secret is decrypted; existing cloud connections are off after the migration.
- **Runs:** resume without a second request, retries, test runs, For each and the audit entries.
- **Compatibility:** the three existing AI steps send exactly the same requests as before.
- **By hand, with synthetic data:** a whole workflow against a local Ollama.

Documents to update with the build: `docs/api.md`, `docs/runbook.md`, the OpenAPI snapshot and generated types, `CLAUDE.md`, and a sample in `docs/samples`.

## Implementation notes

Where the build differs from the text above, or fills a gap in it:

- **`yes-no` is kept as the text `yes` or `no`**, not as true / false. A reviewer can then fill in one the model left empty, and an If or Switch compares it like a choice.
- **A Human review doesn't know the choices.** A reviewer can type a value that isn't on the list, so give a Switch after it a default path.
- **A prompt that names no field and reads no document is an error**, because the model would get nothing about the run.
- **Values can't close their markers:** `<` is escaped in values, and the markers' closing tags in a document are broken up.
- **Every document read through OCR goes to `needs-review`**, without a setting for it.
- **A prompt that names the password made by Protect PDF is warned about** (`protect.password_used_elsewhere`), also when it names the whole group.
- Gemini's schema form takes only text choices, so the "no answer" choice is sent there as `nullable`.

**Checked:** on 2026-12-28 the sample `tools/samples/load-ai-prompt-demo.ps1 -Approve` ran a whole workflow with Ollama's `qwen2.5:1.5b` on a development machine, through `AiExtract:DevModelUrl`: a made-up complaint was summarised and rated in 12 seconds, a reviewer approved it, and the reviewed value chose the next path. **Not tried:** the step through an AI connection to a real server, any cloud provider, or a document with a real model. The automated tests use scripted answers.

## Open questions for the owner (answered 2026-12-28: yes to 1, the defaults for 2 and 3)

1. **May an author's prompt send any run data they name to the model?** For cloud providers only with the new permission in section 5. This is the approval the build needs, so there is no default.
2. **May an answer skip the review when it holds only yes / no and fixed choices?** Default: yes. If not, every answer goes to a person and `review` isn't built.
3. **Shared prompts, kept by an administrator and reused by many workflows?** Default: later, in a separate ADR, built like shared database commands (ADR 0052): frozen at publish, with a republish button.
