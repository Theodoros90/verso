# ADR 0092: Suggest mappings for other steps: database parameters, columns, form fields, JSON and XML

- Status: **accepted** (2026-12-29: the owner said "yes proceed" to the three defaults and to building stage 1). **Stage 1 is implemented** and was accepted by the owner the same day. The [quality check](#tests) is still open: do it before real use; stages 2 and 3 (JSON and XML) are not built. See [Implementation notes](#implementation-notes).
- Requested by the product owner on 2026-12-29: "does the app support AI Data Mapping: Automatically suggest mappings between data structures?", then "yes, write the ADR for mapping suggestions to other targets".
- Extends ADR 0031 (Suggest mappings). Uses the AI connections of ADR 0087 and ADR 0088.
- New package: none. Migration: one column. New endpoints: one; the mapping suggestion endpoint gains one field.

## Context

Suggest mappings proposes which source field fills which **template** field, in the Map fields step only. Authors map names by hand in many other steps:

| Step | Setting | What the author types |
|---|---|---|
| Query database, Write to database, Call stored procedure, Run command | `parameters` | `customerId = customer.id`, up to 20 |
| Generate CSV, Generate Excel, Add rows to Excel | `columns` | `Customer = name \| text`, up to 50, read from the items of one list |
| Deliver via API, form upload | `formFields` | `customer = {{customer.id}}`, up to 30 |
| Generate JSON, Deliver via API with its own JSON | `json` | A template with `{{path}}` pieces and `v:each` for lists |
| Generate XML, Call SOAP service | `xml`, `body` | The same idea, in XML |

The first three rows are flat lists of names, much like Map fields. The last two are different: the target is a tree, it can hold lists, and the setting is a whole document.

Three things make this riskier than Map fields:

1. **A wrong pair can leave the bank or change a database.** In Map fields it shows up in the document.
2. **A test run doesn't show it.** Test runs simulate the steps that write or send (ADR 0047).
3. **Samples hold values.** A partner's sample file may contain real names and account numbers.

## Decision

### 1. The same button in more steps

**Suggest mappings** appears next to the settings in the table above. As today:

- It works at design time only, never in a run.
- Only field names are sent to the model, never values.
- The model only picks from two lists of names, and Verso checks each pair again.
- The author ticks what to use. Nothing is saved until the author saves the workflow.

**The model never writes SQL, JSON or XML.** It returns pairs of names, and Verso's own code writes the setting from them.

### 2. Where the target names come from

| Target | Names |
|---|---|
| SQL parameters | The `@names` in the step's SQL, read by `SqlGuard`. The SQL itself isn't sent to the model |
| Run command | The parameters of the chosen shared command |
| Stored procedure | Typed or pasted by the author. Verso doesn't ask the database |
| Columns | A header line pasted by the author, such as the first line of the receiver's CSV file |
| Form fields | Typed or pasted by the author |
| JSON | A sample pasted by the author, or the step's JSON Schema |
| XML and SOAP | A sample pasted by the author |

**Pasted samples stay in the browser.** Verso takes the names from them there. The sample isn't sent to the API, stored or logged.

One thing Verso can't detect is a pasted header or key that is itself data, such as a customer number used as a JSON key. The dialog lists the exact names before they are sent, as it does now.

### 3. Flat targets: parameters, columns and form fields

Accepted pairs are written as lines in the setting's own form:

- A line that already has a source is never changed. Only names without one are sent as targets.
- **Columns:** the author first chooses `list`. The source names are then the fields of that list's items. Column types aren't suggested, because names are a weak guide to them.
- **Header order is kept.** Add rows to Excel writes values by position, so Verso writes the lines in the order of the pasted headers. A header without a source stops the lines from being added until the author picks a field for it or removes it on purpose.
- **Transforms aren't offered.** These settings have none; a value that needs one still goes through Map fields or Transform data.

### 4. JSON and XML targets

1. The author pastes a sample. Verso reads its structure.
2. **For each list in the sample, the author chooses the matching list in the run's data.** The model doesn't choose lists: a wrong list would make every field in it wrong.
3. The model suggests pairs, first for the fields outside lists, then for the fields of each list. A list item's field may also use a field from outside the list.
4. Verso builds the template: `{{path}}` pieces, and `v:each` for lists.
5. The author sees the result, and it replaces the setting only after a confirmation if the setting isn't empty.

**A field without a match is never left empty or filled from the sample silently.** Verso writes `{{?}}` in its place. That isn't a valid path, so the workflow can't be published until the author deals with it. For each such field the review offers three choices: pick a field, remove it, or keep the sample's value as fixed text (for constants such as `"version": "1.0"`).

Limits:

- Up to 100 fields per request, as today. For a larger structure the author chooses one part at a time.
- Lists up to 3 deep and 20 in total, which are the templates' own limits.
- XML keeps its namespaces, attributes and element order. A DOCTYPE is refused.
- Call SOAP service: only the contents of `body`. `header` is left to the author.
- A JSON Schema is read only as far as Generate JSON supports it. Where it offers alternatives (`oneOf`, `anyOf`), the author pastes a sample instead.

### 5. Extra care where a pair changes something outside Verso

This covers Write to database, Call stored procedure when it changes data, Add rows to Excel, Deliver via API, and Call SOAP service when it changes data.

- **Suggestions start unticked.** In the other steps they start ticked, as in Map fields.
- The dialog says that a test run won't show a wrong pair, because the step is simulated there.

### 6. The source names

The designer lists the fields it knows at that step, and the author can edit the list or paste a JSON sample. Today it knows little beyond the API submission sample, Map fields, Transform data and Merge data. It doesn't know what a database query, an API answer or Extract fields adds.

This ADR adds two things:

- **Fields inside lists**, from the API sample or a pasted one. Columns and list targets need them.
- **Extract fields and Run AI prompt results**, because their field names are in the step's own settings.

For a query or an API answer the author still pastes a sample.

### 7. The request to the model

- Map fields sends exactly the same request as today.
- For the other targets, the system message says what the target is, such as "parameters of a database command". It never says which command, table, server or partner.
- Headers may hold spaces and Greek letters, so both lists are sent as JSON strings, marked as data. A name is 1 to 200 characters, without control characters.
- The answer is `{ from, to }`, both from fixed lists of the names sent. Verso drops and counts pairs with an unknown name, a target used twice, or a source from the wrong list.
- A structure with lists takes one request per list. They run one after the other, each audited, and at most 10 per use of the button.

### 8. Permission and audit

- **No new permission.** "Allow Suggest mappings" on the AI connection covers this, because it still allows field names only. Its explanation in the form will name the new kinds: database parameters, column headers and partner field names. See question 1.
- The same roles as today: workflow authors and administrators.
- `MappingSuggestionRequested` adds the kind of target. It still holds counts, never names.

### 9. API and code

- `POST /api/v1/mapping-suggestions` gains `target`: `map-fields` (the default), `parameters`, `columns`, `form-fields`, `json` or `xml`. For the new kinds `transform` in the answer is always `as-is`.
- New: `POST /api/v1/mapping-targets/sql` with `{ sql }` returns the parameter names. The browser has no SQL reader, and a second one could disagree with `SqlGuard`. Workflow authors only; nothing is stored or logged.
- `MappingSuggest` gets the prompt and checks per kind. The Worker still calls `AiModelClient`, so every provider works.
- In the frontend, one module per target turns pairs into the setting's text. They are plain functions, tested without a model. `SuggestMappingsDialog` is shared.
- Migration `MappingSuggestionTarget` adds `Target` to `connections.MappingSuggestions`, with `map-fields` for existing rows.

### 10. Build order

| Stage | Contents |
|---|---|
| 1 | Parameters, columns and form fields, with the source names of section 6 |
| 2 | JSON for Generate JSON and Deliver via API |
| 3 | XML for Generate XML and Call SOAP service |

Each stage is useful alone. Stage 1 covers the most steps with the least new code.

## Example

The author writes this in a Write to database step:

```sql
INSERT INTO dbo.Invoices (InvoiceNo, CustomerName, GrossAmount) VALUES (@invNo, @custName, @gross)
```

Sent to the model: the targets `invNo`, `custName`, `gross`, and the source names such as `invoice.number`, `customer.name`, `totals.gross`, `totals.net`. The SQL and the table name aren't sent. After the author ticks all three:

```
invNo = invoice.number
custName = customer.name
gross = totals.gross
```

## Alternatives considered

- **Let the model write the whole template or SQL.** Quicker for the author, but the result could contain anything, and a small mistake is hard to see in a long document.
- **One new "AI mapping" step for any structure.** It would map again at every run, so the same data could be mapped differently on different days. A mapping should be fixed and reviewed once.
- **Use Map fields for everything:** map to the target's names first, then write them out. It works today without a build, but the author still types the second half by hand.
- **Send sample values too.** Matches would be better, but it would send data to the model for a convenience.
- **Match names with plain rules, without a model.** Finds `invoice_no` and `invoiceNo`, but not `cust_nm` and `customer.name`, or Greek and English names.
- **Read table columns from the database, or a WSDL.** Useful, but each needs its own decision about access and size.

## Consequences

- Authors type less in the steps where names differ most: databases and partner systems.
- **A plausible wrong pair is still possible**, such as `totals.net` for `gross`. The author's check is the only protection, and in the steps of section 5 the first real run is where a mistake would show.
- More kinds of names reach the model: parameter names, column headers and partner field names. With a cloud connection they leave the bank.
- `{{?}}` gives an ordinary "isn't a valid data path" message at publish. The build should make it say that a field still needs a source.
- **Not included:** column types, transforms, formulas, reading database tables, XSD or WSDL import, Generate text, Excel templates, Write metadata file, and mapping at run time.

## Tests

- **Compatibility:** Map fields sends exactly the same request as before.
- **Privacy:** no value from a pasted sample, and no SQL, reaches the API request for suggestions, the database, the logs or the model.
- **Names:** Greek, spaces, `=` and `|` in a header, very long names, and names that look like instructions. A header the columns setting can't hold is refused with a clear message.
- **Writers:** the result of each target passes that step's own publish checks. Existing lines aren't changed, and column order is kept.
- **JSON and XML:** nested lists, namespaces, attributes, `{{?}}` refused at publish, and the limits.
- **Care:** suggestions start unticked in the steps of section 5.
- **Access:** roles, the connection's permission, one request at a time, and only the author sees a request.

**Quality check, before real use:** at least 10 made-up structures with about 200 fields in total, some with Greek names and some with fields that have no match. Report right, wrong and missing pairs for the model the bank plans to use. ADR 0031 was tried with one model and six fields only.

Documents to update with the build: ADR 0031 (a note pointing here), `docs/api.md`, `docs/runbook.md`, the OpenAPI snapshot and generated types, `CLAUDE.md` and a sample in `docs/samples`.

## Implementation notes

Stage 1: parameters, columns and form fields. Where the build differs from the text above, or fills a gap in it:

- **`target` takes only `map-fields`, `parameters`, `columns` and `form-fields`** until stages 2 and 3 are built.
- **`POST /api/v1/mapping-targets/sql` also takes `writes`**, because the check for a SELECT refuses an INSERT, UPDATE or DELETE, and the reverse.
- **Pasted headers:** when the first line has a tab, `;`, `,` or `|`, only that line is used, so data rows pasted with it are never sent. A header holding `=` is refused, because the setting's lines are `Header = path`.
- **Columns are decided one by one.** Every pasted header is listed in its order, with the suggestion, a field to choose, or "Leave out". Columns already in the setting but not in the pasted headers stay after them, and the dialog names them.
- **Lines that have a source are never sent or changed.** A started line without a source is filled in.
- **Fields of a list's items** are known from the API sample, from Extract fields and Run AI prompt lists, and when Map fields copies the list. Elsewhere the author pastes a sample.
- **The Extract fields and Run AI prompt fields are now offered in If / else and Switch too**, because they use the same list of known fields.
- The button sits under the setting it fills and is hidden with it, for example when Generate Excel uses a template.

### First try with a real model (2026-12-29)

The three new requests, sent once each from a script to a local Ollama with `qwen2.5:3b` and made-up names (not through Verso's API and Worker):

| Target | Result |
|---|---|
| Parameters (`invNo`, `custName`, `gross`) | One right, **two wrong**: `invoice.date` for `custName`, and `totals.net` for `gross` |
| Columns (one in Greek, one without a match) | Both matches right, and "Cost centre" correctly left out |
| Form fields | All three right |

**This model is too small to rely on for parameters.** It made exactly the net and gross mistake described under [Consequences](#consequences), so starting unticked matters. One try each is an impression, not a measurement; the quality check is still open.

## Open questions for the owner (answered 2026-12-29: the defaults, stage 1 first)

1. **May the new kinds of names be sent under the existing "Allow Suggest mappings" permission?** They are database parameter names, column headers and partner field names, never values. A cloud connection that already allows Suggest mappings would then allow them too. Default: yes. The alternative is a separate permission, off for cloud connections.
2. **Which stages should be built?** Default: stage 1 first, then stages 2 and 3 after you have tried it.
3. **Should suggestions start unticked in steps that write or send?** Default: yes.
