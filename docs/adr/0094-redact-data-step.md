# ADR 0094: Redact data step: exact rules first, then a model inside the bank finds the names they miss

- Status: accepted (stage 1 implemented and accepted by the owner on 2026-12-30). The owner's answers are at the [end](#owner-decisions), and what the build added is under [Implementation notes](#implementation-notes).
- **Open before real use:** the [quality check](#tests).
- Requested by the product owner on 2026-12-29: "dose the app support AI Data Redaction: Identify and mask sensitive information?", then "yes, write the ADR for the Redact data step" and "yes, build the Redact data step with the defaults".
- Uses the AI connections of ADR 0087 and the Human review of ADR 0029. Follows the request rules of ADR 0089 and ADR 0091.
- New package: none. Migration: none. New endpoints: none.
- This is stage 1: values and text in a run's data. Removing content from PDFs and pictures is stage 2 and needs its own ADR.

## Context

Workflows often pass on more personal data than the receiver needs. A complaint sent to an outside partner, or to a cloud model for a summary, may contain a name, an address and an account number that play no part in the task.

| Today | Limit |
|---|---|
| The Assistant masks run data before sending it (`PersonalDataMasker`, ADR 0045) | Not available to workflows. It uses fixed rules and English field names, so it misses a name in free text |
| A Run JavaScript rule in Transform data | The author writes the code, and only for values they already expect |
| AI steps, API deliveries, emails and files | Send values as they are |

Exact rules are good at things with a fixed form, such as an IBAN. They can't recognise a name or address in a sentence. A model can, but it brings its own problems:

1. **It misses things, and nobody sees that it did.** A masked text looks safe even when one name is left in it.
2. **It must read the unmasked text to do its work.** Sending that text to a cloud model would defeat the purpose.
3. **It may change the text** if it is asked to rewrite it.

## Decision

### 1. The step

A new step `redact-data` ("Redact data"), in the AI assistance group. It makes a **masked copy** of the values the author names. The original values stay in the run's data.

| Setting | Rule |
|---|---|
| `values` | Required. 1 to 20 lines `name = data.path`, such as `text = complaint.text`. Lists and groups are taken whole |
| `findIban`, `findCard`, `findEmail`, `findNumbers` | What the rules look for (section 2). All on when left out |
| `known` | Optional. Up to 20 data paths whose values must be hidden wherever they appear, such as `customer.name` |
| `patterns` | Optional. Up to 10 lines `label = pattern`, for the bank's own numbers |
| `useModel` | Also ask a model (section 3). Off by default |
| `connection`, `model`, `timeoutSeconds` | As in the other AI steps. Shown only with `useModel` |
| `instructions` | Optional, up to 1,000 characters: what else to hide, and what to leave. Fixed text, without `{{ }}` pieces |
| `style` | `label` (default) or `last-4` (section 4) |
| `review` | `always` (default) or `when-unsure` (section 5). Shown only with `useModel` |
| `resultName` | Where the masked copy goes, default `redacted`. It can't be the start of a path in `values` or `known` |

| Port | When |
|---|---|
| `done` (required) | The masked copy is ready |
| `needs-review` (required with `useModel`) | The model named something Verso couldn't find in the text |
| `failed` | A path in `values` has no value, there is too much data, or the model refused. Unconnected: Rejected `data.redact_invalid` |

**An incomplete result is never passed on.** If the model times out, or its answer is cut off or unreadable, the run fails. It doesn't continue with only the rules applied.

### 2. Exact rules

Verso applies these itself, with or without a model:

| Rule | What it hides |
|---|---|
| Known values | The value at each `known` path, wherever it appears as whole words. Capitals and accents don't matter |
| IBAN | Anything shaped like an IBAN, with or without spaces, even when its check digits are wrong |
| Card number | 13 to 19 digits with a valid check digit |
| Email | Email addresses |
| Phone and long numbers | 8 or more digits, also with spaces or dashes, or a leading `+`. Dates are left alone |
| The author's patterns | `#` is a digit, `@` a letter, and anything else is itself, such as `customer number = C-######` |

- **When in doubt, a rule hides.** A hidden invoice number is easier to notice and fix than a leaked account number. The author can switch off a rule that hides too much.
- Known values shorter than 3 characters are skipped and reported, because hiding "Al" everywhere would ruin the text.
- A `known` path without a value is reported in the step result. It doesn't stop the run.
- A JSON number that matches becomes the mask as text. Field names, true / false and empty values don't change.
- To hide a whole field, name it in both `values` and `known`, or leave it out of `values`.

**Known values are the strongest protection for names**, because a bank record usually already holds the customer's name and address. They don't catch other forms of a name, such as a Greek name in another case ("Παπαδόπουλος", "Παπαδοπούλου").

### 3. What the model does

The model looks for what the rules can't see: names of people, addresses, and other details that point to a person, such as an ID number written in words.

- **The rules run first.** The model gets the text with their masks already in place.
- **The model only points.** It returns a list of `{ text, kind }`, where `text` is copied exactly from what it read, and `kind` is `name`, `address`, `id` or `other`.
- **Verso does the hiding.** It looks for each text in all the values and hides every place it appears as whole words. The model can't change a word.
- **Parts of a person's name are hidden too.** After "Petros Ioannou", Verso also hides "Petros" and "Ioannou" on their own (added during the build).
- **A text Verso can't find** is counted, and the run takes `needs-review`. The model saw something that is still in the copy.
- A returned text shorter than 2 characters is treated the same way.
- At most 200 findings. More takes `failed` (`redact.too_many`), as does more than 30,000 characters to read. Without a model the limit is that of a run's data.
- One request, with no tools and no history. The values are marked data in the user message, never instructions.

**Only a model inside the bank can be used.** The step accepts the self-hosted providers of ADR 0087 (`self-hosted`, `ollama`, `vllm`, `custom-rest`) and refuses every cloud provider with `redact.cloud_not_allowed`. The Worker checks this before it decrypts the secret, whatever the connection allows. The designer doesn't offer cloud connections here.

This is why no new permission is needed: the text never leaves the bank, and the connection's workflow list still applies.

### 4. What the masked copy looks like

| Style | Example |
|---|---|
| `label` | `[name] asked us to refund [iban].` |
| `last-4` | `[name] asked us to refund [iban ending 0123].` |

- `last-4` applies only to IBANs, cards, and phone and long numbers. Everything else gets the label.
- For the author's patterns, the label is the one the author typed.
- Labels are in English, also in Greek text.

The copy goes under `resultName`, one entry per line of `values`, such as `{{redacted.text}}`. Later steps use it like any other data.

### 5. A person checks what the model did

A missed name can't be detected by software, so:

- **With `review` set to `always`, `done` and `needs-review` must both lead straight to a Human review** of `resultName` (`redact.review_required` at publish).
- With `when-unsure`, only `needs-review` must. `done` goes on alone, and the designer warns that nobody will see a missed name (`redact.not_reviewed`).
- **Without a model, no review is required.** The rules do the same thing every time, so the author can judge them in a test run.
- The reviewer sees the masked copy, hides what was missed, and approves or declines.

Human review accepts corrected texts of up to 1,000 characters today, which is too short for a complaint letter. For a review straight after this step the limit becomes 30,000. Human review shows plain values and lists of rows, so a `values` line that names a group can't be reviewed. The author names its fields instead.

### 6. The originals are still there

This step protects what is **sent on**, not what Verso stores. The run's input keeps the original values, visible to Auditors and Admins as today.

The author must therefore use the copy in later steps. The designer warns (`redact.original_used`) when an AI step after this one:

- names a path from `values` or `known`, or a group that holds it, or
- reads the run's uploaded file or email attachment, which isn't masked.

Other steps get no warning, because an archive or a letter to the customer normally needs the real values. A delivery that sends all of the run's data also sends the originals. The step's description says so.

### 7. Runs, results and audit

- **Step result:** how many items each rule and each kind of finding hid, the texts not found (as a number), the `known` paths without a usable value, and the connection, model, tokens and duration.
- **The masked copy is kept in the step result**, so a resumed run uses the same copy and doesn't ask again. The API leaves it out of what it returns, because it may still hold a missed name and step results are visible to everyone who may open the run.
- After a Human review, that step's result holds the reviewed copy, and it is visible as it is for every review today.
- **Never stored or logged:** the model's findings, because they are the personal data itself, the values as sent and the raw answer.
- **Audit:** the publish audit adds `redactions` with the paths, rules, patterns, style, review setting, connection, model and instructions.
- **Test runs** do the real masking and really call the model. **For each** works per item, with the usual warning about time.
- **Retries** follow the other AI steps: timeouts, an unreachable server, 5xx and 429.

### 8. Code

- `RedactDataStep` holds the pure parts: settings, rules, messages, schema and hiding. It has its own, stricter IBAN and email patterns. `PersonalDataMasker` and the Assistant's masking don't change.
- The call goes through `AiModelClient` as a new use, which is allowed for self-hosted providers only.
- Overlapping matches are joined before hiding, so no part of a longer match is left over.

## Example

```
API submission → Redact data (text = complaint.text, known: customer.name, customer.address)
  ├─ done ─────────┬→ Human review (redacted) → Run AI prompt with {{redacted.text}} → …
  └─ needs-review ─┘
```

Here a cloud model can write a summary without getting the customer's name, address or account number, as far as the rules, the model and the reviewer found them.

## Alternatives considered

- **Let the model return the masked text.** Simpler, but it could drop or change a sentence, and nobody would notice.
- **Let the model return positions.** Models count characters badly. An exact quote can be checked.
- **Allow a cloud model.** It would get exactly the text the step is meant to protect.
- **Mask automatically in every AI step.** Extract fields must read names and account numbers to do its work. The author knows which steps need the real values.
- **A named-entity library instead of a language model.** It is faster and gives the same answer every time, but it needs a new package and a trained Greek model. Worth another look if the quality check below goes badly.
- **Replace the original values in the run's data.** Later steps couldn't use them by mistake. But most workflows need both versions, and the run's input would still hold the originals.

## Consequences

- Authors can pass on text with much less personal data, without writing code.
- **Masked is not anonymous.** A name can be missed, and "the mayor's brother, who lives by the harbour" identifies someone without a name. The step, the run page and the documentation say "masked", never "anonymous". The bank should treat the copy as personal data.
- **A model server inside the bank is needed for names in free text.** Without one, the step has rules and known values only.
- Reviewing every text costs time. `when-unsure` saves it, at the risk described in section 5.
- Rules can hide too much, such as a long invoice number.
- The rule in `CLAUDE.md` about what a model may receive gets one more case: the values an author chose to have masked, only to a model inside the bank.
- **Not included:** PDFs, pictures and file names, putting the original values back later, keeping two people apart (`[name 1]`, `[name 2]`), masking stored runs or archives, and hiding dates or amounts by rule.

## Tests

- **Rules:** each rule with spaces, dashes, capitals and Greek accents. Dates stay. Overlapping matches, numbers stored as JSON numbers, lists and groups.
- **Known values:** whole words only, several places, too short, and missing.
- **Answer:** a text in several places, a text not found, too many findings, and cut-off or invalid answers, which must never give `done`.
- **Request:** the rules' masks are already in it, and text that looks like an instruction stays in the user message.
- **Cloud:** every cloud provider is refused with nothing sent, also when the connection allows the workflow.
- **Privacy:** no original value or finding in the logs, events, audit or step result, and no masked copy in the API's answer for this step.
- **Review:** the publish rules, both warnings and long corrected texts.
- **Runs:** resume without a second request, retries, test runs and For each.

**Quality check, before real use:** at least 100 made-up texts, half in Greek, with a known list of names, addresses and numbers in each, masked by the model the bank plans to use. Report how many items were missed and how many were hidden wrongly, separately for rules and model and for English and Greek. The small local model tried for ADR 0093 (`qwen2.5:3b`) wrote unusable Greek, so expect to need a larger one.

Documents to update with the build: ADR 0029 and ADR 0045 (notes pointing here), `docs/runbook.md`, `CLAUDE.md` (its AI rule and list of approved integrations), and a sample in `docs/samples`. `docs/api.md` too, for the masked copy the API leaves out.

## Implementation notes

What the build added or changed compared with the text above:

- **A known group** such as `customer.address` hides each of its texts on its own. The label is the last part of the path the author typed, here `[address]`. Numbers inside a group are skipped, because hiding a house number "12" everywhere would ruin the text.
- **JSON numbers with decimals** are left alone by the number rules. They are amounts.
- **Parts of names:** the capitalised words of a found name of two to four words are hidden on their own too, from 3 letters. A family name that is also an ordinary word, such as "Rose", is then hidden there as well.
- **A quote that is only found inside a longer word** counts as not found, so the run takes `needs-review`.
- **The author's patterns** need at least 3 `#` or `@` characters, so a pattern can't match almost everything.
- **A warning about a generated PDF password** (`protect.password_used_elsewhere`) also covers this step, because no rule hides a password.
- **The request has one example** in its fixed instructions. Without it, the small test model found nothing in the English text.

**First tries** on 2026-12-29 with a local Ollama and `qwen2.5:3b`, one made-up complaint per language, using the step's own code from a script. One try each shows a direction, not a measurement:

| Text | Result |
|---|---|
| English | The brother's full name and the address were hidden. His first name alone was missed, which led to the rule about parts of names |
| Greek | The address and one form of the name were hidden. The same name in another grammatical case stayed readable, and an amount was hidden wrongly |

On 2026-12-30 the sample ran live through the API and the Worker, with the same model through the Development setting. The rules hid all they should. The model found nothing, so the brother's full name stayed in the copy and the run took `done`.

In all of these, the model reported nothing unusual, so nothing sent the run to `needs-review`. Only a reader of the copy would have noticed. This supports the default review, and a larger model is needed.

## Owner decisions

Given on 2026-12-29 with "yes, build the Redact data step with the defaults":

1. **The unmasked values an author chooses may go to a model on the bank's own servers**, never to a cloud provider.
2. **A person checks every text the model masked.** An author can choose `when-unsure` for a workflow, with a warning.
3. **The mask shows a label** such as `[iban]`, with the last 4 characters as an option.
