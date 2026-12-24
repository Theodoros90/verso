# ADR 0074: Generate JSON step (a JSON document of the author's design or the run's data as it is, with an optional JSON Schema check)

- Status: accepted (2026-12-24) and implemented the same day, awaiting acceptance. The owner answered "proceed" without answering the open questions, so the defaults below stand and the open questions stay open. The deviations made while building are under "Implementation notes".
- Requested by the product owner on 2026-12-24. The owner asked whether the app supports JSON as structured data output for system integrations. Claude answered that it does only in part:
  - Write metadata file (ADR 0046 addendum 1) writes one JSON file of a fixed shape, beside the run's document.
  - Deliver via API (ADR 0041) POSTs the run's data as JSON.
  - Neither makes a JSON file that is the run's **document**, and neither can repeat a part of the file for each item of a list or check the file against a schema.
  The owner then asked for this ADR.
- New package: **none** (System.Text.Json is part of .NET; the JSON Schema check is a subset written for Verso, section 6; a package instead is open question 2). Migration: none. Endpoint change: none (the document download lists `application/json` among its content types, outside the OpenAPI snapshot, as ADR 0073 did for XML). OpenAPI snapshot unchanged.

## Context

Many systems take a bank's data as JSON files: document-management and archive imports, CRM and core-banking batch loads, data-warehouse drops, and partner exchanges where a JSON file is placed on SFTP instead of being posted to an API. A run can already gather the data (Query database, Run command, Fetch from API, Parse, Transform data, For each). Verso can't yet turn that data into such a file:

- **Write metadata file** (ADR 0046 addendum 1) writes one JSON file per step execution from a template. A piece standing as a value can write a whole list as its JSON, but the template can't give each item a different shape. The file goes straight to SFTP or a local folder and is never a document of the run (no Archive, email, ZIP pack or Deliver via API `document`). Its limits are 32 KB of template and 256 KB of file.
- **Deliver via API** `body: data` sends the data as it is, in one POST only. It can't write a file, and it can't change field names.
- **Generate XML** (ADR 0073) solved the same problem for XML. This ADR follows it as closely as JSON allows, so the two steps work the same way for authors and reviewers.

## Decision (proposed)

### 1. A new step, `generate-json`

Palette name **Generate JSON**, Document group, ports `success` / `failed`, like Generate XML and Generate Excel. It builds one JSON file from the run's data and stores it as the run's **current document** (content type `application/json`, extension `.json`, a new `Document.JsonContentType`).

- **These steps take it:** Folder output, Upload to SFTP, Send email (as an attachment), Deliver via API (`document` body, sent as `application/json`), Archive (stored, Download only), and Assemble document pack `zip`. Write metadata file's `verso.document.*` values describe it, so a control file can follow it.
- **These steps refuse or skip it, through their existing content-type checks:** Print queue, Request e-signature, Protect PDF, Combine PDFs, and Assemble document pack `pdf` (counted as skipped).

Inside a For each the step makes one document per item. On For each's "After all items" output (ADR 0061) it makes one file for the whole list. It runs for real in test runs (the document is stored, never archived), like the other document steps.

Write metadata file and Deliver via API are **not changed**.

### 2. Settings

| Setting | Rule |
|---|---|
| `mode` | `template` (the default): the author's template (section 3). `data`: the data at `dataPath` written as it is (section 4) |
| `json` | The template (`mode` `template`), at most 64 KB |
| `dataPath` | `mode` `data`: a data path, empty = the whole run data |
| `fileName` | A file-name pattern, as for the other Generate steps, always ending `.json`; empty gives `document.json` |
| `indent` | `true` (the default): two spaces. `false`: no whitespace |
| `schema` | Optional. A JSON Schema the author pastes (section 6), at most 200,000 characters (the same bound as ADR 0073's XSD, set by the 500,000-character workflow definition) |

The form is built from the schema with `x-showWhen`, so only the fields of the chosen mode show. The template and schema boxes are monospaced.

### 3. The template (`mode` `template`)

The author types the whole file. Pieces follow **ADR 0046 addendum 1's JSON rules unchanged**, and the same code is used:

- A piece standing as a value (`"amount": {{p.amount}}`) is written as JSON: text quoted, a number or true/false as in the data, a group of fields or a list as its JSON.
- A piece inside a string (`"ref": "INV-{{p.ref}}"`) is escaped, and only plain values are allowed there.
- A piece is never allowed in a property name.
- A missing value is a data fault (`json.value_missing`). A `null` in the data written by a whole-value piece is written `null`, because JSON has null.

Two directives are added. They are written as **objects with reserved `v:` keys**, so the template stays JSON that any editor can format once its pieces are filled:

```json
{
  "batchId": "{{batch.id}}",
  "createdAt": "{{verso.startedAt}}",
  "payments": [
    {
      "v:each": "payments",
      "v:as": "p",
      "v:item": {
        "position": {{verso.position}},
        "reference": "{{p.reference}}",
        "amount": {{p.amount}},
        "currency": "{{p.currency}}",
        "remittance": { "v:if": "p.remittance", "v:value": "{{p.remittance}}" }
      }
    }
  ]
}
```

- **`v:each`** stands as an **element of an array**. It writes `v:item` once per item of the list at `v:each`, in the list's order, in place of the directive object. Other elements of the array are kept, so fixed elements can come before or after the repeated ones.
  - **`v:as`** (default `item`, letters and digits, starting with a letter, never `verso`) names the item. Inside `v:item`, `{{p.x}}` reads from the item, and every other path still reads from the run's data.
  - `{{verso.position}}` is the item's 1-based number in the innermost `v:each`.
  - An empty list writes nothing, and that is not a fault. A missing path, or a value that isn't a list, is a data fault (`json.list_invalid`). `{{p}}` alone writes a plain item, so a list of plain values works.
- **`v:if`** stands as a **property value** or an **array element**. It writes `v:value` only when the value at `v:if` is present and not null, empty text or an empty list. Otherwise the property, or the array element, is left out. As in ADR 0073, only "filled" is tested (comparisons: open question 4).
- A directive object holds only its own keys (`v:each` / `v:as` / `v:item`, or `v:if` / `v:value`). Any other `v:` key, or a directive in the wrong place (`v:each` as a property value or as the root), is a design-time error (`json.directive_invalid`). `v:each` nests at most **3 deep**, with at most **20** directives per template (`json.each_invalid`). A property name the author really needs to start with `v:` is open question 6.

Totals and value formats are **not computed by the step**, as in ADR 0073 (a Transform data step before it, or a Run JavaScript rule, does that; open question 3).

### 4. The data as it is (`mode` `data`)

The JSON value at `dataPath` (the whole run data when empty) is written exactly as it is in the run, with the `indent` setting applied. This is for internal exports where the receiver takes Verso's own field names. A missing path is a data fault (`json.value_missing`). A Transform data step before it renames, removes or reshapes fields. This is cheap for JSON, unlike XML (where it is ADR 0073's open question 7), because the data already is JSON.

### 5. Building the file and failures

- At design time and at publish, the template is checked as Write metadata file checks it (pieces replaced by markers, then parsed). The same code runs in the designer's validator and in the Worker (`JsonDocumentTemplate` in `Verso.Application/Executions`, using `MetadataFileStep`'s JSON piece rules). Then the directives are checked.
- In the Worker the file is written with `Utf8JsonWriter` into a size-capped buffer (UTF-8, no byte-order mark, LF). Numbers from the data keep their exact text (no change to `1.10` or to large integers). The result is parsed again before it is stored.
- **Limits:** at most **100,000** repeated items in all (`json.too_many_items`), a finished file of at most **25 MB** (`json.too_large`), and a nesting depth of at most 64 (`json.too_deep`, the System.Text.Json default). The counts are kept while writing, so an over-large file stops early.
- **`failed` output:** only for what the **data** can't make: `json.value_missing`, `json.value_not_scalar` (a group or list inside a string), `json.list_invalid`, `json.too_many_items`, `json.too_large`, `json.too_deep`, and `json.schema_invalid` (section 6). Unconnected, the run ends Rejected with `document.data_incomplete`, as for Generate XML and Generate Excel. Messages name the template line, the JSON path of the output (such as `$.payments[2].amount`) and the data path, **never a value**.
- Storage failures are technical and retried. The step changes nothing outside Verso, so it does not join `NodeCatalog.ChangesOutsideWorld`: a resumed run makes the same bytes again, and the "one document per (execution, step, iteration)" rule keeps one.
- **Design-time errors:** `json.template_invalid` (with line and position), `json.token_not_allowed` (a piece in a property name), `json.directive_invalid`, `json.each_invalid`, `json.reserved_unknown` (`verso.document.*` is refused, since this step makes the document), and for the schema `json.schema_unreadable` / `json.schema_keyword_unsupported` / `json.schema_reference_not_allowed`.

### 6. The optional JSON Schema check

When `schema` is filled, the finished file is validated before it is stored. A file that fails is never stored and takes `failed` with `json.schema_invalid`.

.NET has no JSON Schema validator (System.Text.Json only *exports* schemas). Verso writes **its own validator for a fixed subset of JSON Schema 2020-12** (`JsonSchemaCheck`, no package):

- **Checked:** `type` (one or a list), `enum`, `const`, `properties`, `required`, `additionalProperties` (true / false / a schema), `items`, `minItems`, `maxItems`, `uniqueItems`, `minLength`, `maxLength`, `pattern`, `minimum`, `maximum`, `exclusiveMinimum`, `exclusiveMaximum`, `multipleOf`, `format` (`date`, `date-time`, `uuid` checked, any other format ignored as the standard allows), `allOf`, `anyOf`, `oneOf`, `not`, and `$ref` to `#/$defs/...` in the same schema.
- **Ignored (annotations):** `$schema`, `$id`, `$comment`, `title`, `description`, `default`, `examples`, `deprecated`, `readOnly`, `writeOnly`.
- **Refused at design time:** any other keyword (`json.schema_keyword_unsupported`, naming it), so an author never believes a rule is checked when it isn't. `$ref` to anything but a local `#/$defs/` (`json.schema_reference_not_allowed`): nothing is ever fetched.
- **Patterns:** `pattern` is compiled by Verso as a .NET regular expression **with a 1-second match timeout** (`RegexOptions.ECMAScript` is not used because it rejects common patterns; the difference from ECMA-262 is documented in the runbook). A timeout fails the run (`json.schema_timeout`, not retried). The whole check stops after 60 seconds, as in ADR 0073.
- **Checked at design time and at publish:** the schema is parsed and its keywords checked in the API (plain .NET code).
- **Messages:** each issue names the JSON path of the output, the schema keyword that failed and the schema path (such as `$.payments[2].amount: minimum (#/properties/payments/items/properties/amount)`). There are at most 20 issues, then `more_issues`. No message holds a value, including `const` and `enum` values.

### 7. What is kept, logged and audited

- The document holds run data by design, like a PDF or a workbook. It follows the existing retention, access and `DocumentDownloaded` rules.
- The step result holds `{ fileName, sizeBytes, sha256, items, schemaChecked, mode }`, never a value. Logs hold codes, counts and sizes only.
- The publish audit adds `jsonDocuments`: for each step, the mode, the template text or the data path, the file-name pattern and, when a schema is set, its SHA-256 and size (not its text, as for ADR 0073's XSD).

### 8. Designer

- A palette entry under Document (Generate JSON).
- The schema-driven form shows the mode, the template or the data path, the file name, Indent and the schema box.
- The validator shows the design-time errors under the box with their line, and below the template box it lists the `v:each` / `v:if` syntax, the `v:as` names and the reserved `verso.` values.
- A Test run shows the made document through the existing download. No inline JSON preview is built.

### 9. Layering

- `JsonDocumentTemplate` and `JsonSchemaCheck` in `Verso.Application/Executions`, using System.Text.Json and System.Text.RegularExpressions only. `GenerateJsonStep` / `GenerateJsonAsync` in the engine, storing through `IDocumentStore`.
- No new project or package, no migration (`Document.ContentType` is free text), no endpoint change.

### 10. Tests

- `GenerateJsonTests`:
  - Template: a value that tries to close a string or object, a piece in a property name, a whole-value piece writing a group, a list and null.
  - `v:each`: an empty list, a missing list, nested 3 deep and the 4th level refused, `v:as` shadowing, `{{verso.position}}`, fixed array elements around a `v:each`.
  - `v:if`: as a property and as an array element, with a missing, null, empty or filled value.
  - Errors: unknown `v:` keys, a directive in the wrong place.
  - Limits: items, size, depth.
  - Output: exact number text (`1.10`, a 20-digit integer), `indent` both ways, `mode` `data` with and without a path.
  - In every case, no message repeats a value.
- `JsonSchemaCheckTests`:
  - Every supported keyword, valid and invalid, and local `$ref` with `$defs`.
  - Refused keywords and external `$ref`.
  - A `pattern` that times out.
  - The 20-issue cap.
  - No value in a message, `const` and `enum` included.
- `GenerateJsonExecutionTests`: a real run through Folder output and Archive, inside a For each and on "After all items", a schema accepted and refused, the `failed` port and Rejected when unconnected, a run made again giving the same bytes once, a test run, the publish audit.
- Not verifiable here: acceptance of a produced file by a real receiver. The schema check stands in for that.

## Alternatives considered

- **Repeat items in Write metadata file's JSON.** That file is still not a document of the run and is capped at 256 KB. A shared template engine lets the metadata step get `v:each` later (open question 5).
- **Text block markers (`{{#each}} … {{/each}}`).** Rejected for the reason given in ADR 0073: the structure is checked as text, and a repeated unit may not be one whole value (a stray comma breaks the file).
- **A JSON transform language (JSONata, JMESPath, Liquid).** Each is a scripting language with its own engine and package, and the rule against scripting engines has been relaxed only for Jint (ADR 0048). A Transform data Run JavaScript rule before `mode` `data` already gives full logic for anyone who needs it.
- **A JSON Schema package** (such as JsonSchema.Net or NJsonSchema) instead of a subset. It gives every keyword and draft, but it adds a dependency that needs approval and a licence review, and it doesn't control what its messages hold (they may repeat values). That is open question 2.
- **A JSON template in the template designer.** The template designer is for page layout. A JSON file is data, so it is a step setting, as for Generate XML and Generate Excel.

## Consequences

- Verso can produce a receiver's JSON file, shaped or as-is, as a document that every output step handles, and can check it against a schema before it leaves.
- Generate XML and Generate JSON share one model (document step, directives, limits, codes, audit), so authors learn it once.
- The schema subset doesn't cover every JSON Schema. A receiver's schema using `if` / `then` / `else`, `patternProperties`, `dependentRequired` or `unevaluatedProperties` is refused at design time, not silently half-checked.
- Totals and formats come from earlier steps, as for XML.
- Files of up to 25 MB are built in memory in the Worker, one at a time per step execution.

## Open questions for the owner

1. **Accept the shape?** A new Generate JSON document step with `template` and `data` modes, `v:each` / `v:if` directive objects, and Write metadata file unchanged.
2. **Schema subset or a package?** The subset needs no approval. A package covers every keyword but needs your approval and a licence review. The subset can be extended keyword by keyword (`if` / `then` / `else`, `patternProperties` and `dependentRequired` are the likeliest next).
3. **Formatting and totals in the step?** For example `{{p.amount | decimals:2}}`, the ADR 0049 date filters, `{{count payments}}`, `{{sum payments.amount}}`. This is the same question as ADR 0073's open question 2, and one answer should serve both steps.
4. **Conditions beyond "filled"?** The ADR 0062 comparisons in `v:if`, for both XML and JSON.
5. **`v:each` / `v:if` in Write metadata file's JSON (and XML) too?**
6. **Escaping `v:` property names?** A receiver whose own field names start with `v:` can't be written today. The proposed fix is `"v:v:name"` written as `"v:name"`, added only if a real format needs it.
7. **JSON Lines (`.jsonl`, one object per line)?** Some warehouse and log loaders want it. It would be a third mode writing one line per item of a list.
8. **Do you have a target format?** A real receiver's file or schema would confirm the limits and the schema subset.

## Implementation notes (2026-12-24)

Built as decided, with no package, no migration and no endpoint change. The OpenAPI snapshot is unchanged (checked by its test): the document download's extra content types are outside the snapshot, and `application/json` was added there and to the browser's download `Accept` header. The step is `generate-json` (`GenerateJsonStep`, `JsonDocumentTemplate` and `JsonSchemaCheck` in `Verso.Application/Executions/GenerateJsonStep.cs`; `GenerateJsonAsync` in the engine; a `FileBraces` icon in the designer). Deviations from the text above:

- **Issues name the template's JSON path, not its line.** System.Text.Json gives no line for a parsed value, so design-time problems name the place in the template (`At $.payments[0].v:item: …`) and run-time issues the JSON path of the output. A template that isn't valid JSON still gives its line.
- **A new design-time code, `json.data_path_invalid`,** for a data path that isn't one (`mode` `data`), on the `dataPath` field.
- **`json.token_not_allowed` and `json.reserved_unknown` are the only piece codes.** The piece rules of Write metadata file are not shared code: that step's JSON writer builds text, this one writes through `Utf8JsonWriter`. The same rules hold (a piece as a value or inside a string, never a name), and `verso.document.*` is refused (`json.reserved_unknown`).
- **A `v:each` / `v:if` path is a data path in quotes, never a piece and never `verso.…`** (`json.each_invalid`). A `v:item` can't itself be a `v:each` (it would flatten lists into the outer one), but it can be a `v:if`, which leaves the item out.
- **`v:if` also leaves the value out for JSON null**, as well as for a missing value, empty text or an empty list. A whole-value piece writes null for a null in the data, as the ADR says; a piece inside quotes takes a null as missing (`json.value_missing`).
- **Text is written with the relaxed encoder** (`JavaScriptEncoder.UnsafeRelaxedJsonEscaping`): `<`, `>`, `&` and letters outside ASCII (Greek) are written as they are, not as `\u` escapes. Quotes, backslashes and control characters are always escaped. The file is not HTML, so this is safe; a receiver that embeds it in a web page must encode it.
- **Numbers keep their own digits** (`150.50`, a 30-digit integer, `1E+3`), whether they come from the data or the template. Values in the data are written through `JsonElement.WriteTo`, so indentation applies to them too.
- **Duplicate property names in a template are refused** (`json.template_invalid`): JSON allows them, but the receiver's reading of them is undefined.
- **Schema subset as written in section 6,** plus: `$defs` is read only at the top of the schema (`json.schema_keyword_unsupported` elsewhere); a definition that reaches itself through `$ref`, `allOf`, `anyOf`, `oneOf` or `not` without going into a property or item is refused (`json.schema_unreadable`), so a check can't loop; `items` as a list (an older draft) is refused. Issues are reported in the order of the schema's keywords. `anyOf`, `oneOf` and `not` report one issue for the whole keyword, not the issues of their branches. Schema issues carry `path`, `keyword` and `schemaPath`.
- **Result** `{ documentId, fileName, sizeBytes, sha256, mode, items, schemaChecked, warnings }` (`items` counts repeated items).
- **Tests.** `GenerateJsonTests` (92 unit tests: pieces, directives, data mode, limits, design-time codes, every schema keyword, refused schemas, a slow pattern) and `GenerateJsonExecutionTests` (9 engine tests: a real run through Folder output and Archive, the data mode, a schema accepted and refused, a missing value, a run made again, the publish audit, a refused template and schema, a test run). Only hand-written schemas were tried, no receiver's real schema or file. Print queue, Protect PDF and Combine PDFs refuse a JSON document through their existing content-type checks; no new test covers that.
