# ADR 0073: Generate XML step (an XML document of the author's design, with repeating elements and an optional XSD check)

- Status: accepted (2026-12-24) and implemented the same day, awaiting acceptance. The owner answered "proceed" without answering the open questions, so the defaults below stand and the open questions stay open. The deviations made while building are under "Implementation notes".
- Requested by the product owner on 2026-12-24. The owner asked whether the app supports XML as a structured data export output. Claude answered that it does only in part: Write metadata file (ADR 0046) writes one XML file of a fixed shape. It can't repeat elements for a list, its file isn't the run's document, and nothing checks it against a schema. The owner then asked for this ADR.
- New package: none (System.Xml and System.Xml.Schema are part of .NET). Migration: none. Endpoint change: none. The step is a catalog entry, and the designer form is built from its schema, as for Generate Excel. OpenAPI snapshot unchanged.

## Context

Banks exchange most structured data as XML: payment and statement files (ISO 20022, such as `pain.001` credit transfers and `camt.053` statements), regulatory reports, and the import files of document-management, core-banking and print systems. A run can already gather the data: Query database, Run command, Fetch from API, Parse to a list of rows, Transform data and For each. But Verso can't turn that data into such a file:

- **Write metadata file** (ADR 0046) writes one XML file per step execution from a template the author types. The template has a fixed shape (no repeating elements, open question 4 of that ADR). The file goes straight to SFTP or a local folder and is never a document of the run. Its limits are 32 KB of template and 256 KB of file.
- **Generate Excel** (ADR 0065) makes a list into a document, but as a spreadsheet.
- **Deliver via API** sends data as JSON only.

So a file with one `<CdtTrfTxInf>` per payment, or one `<Line>` per invoice line, can't be made, can't be archived, emailed or uploaded as a document, and can't be checked against the receiver's XSD before it leaves.

## Decision (proposed)

### 1. A new step, `generate-xml`

Palette name **Generate XML**, Document group, ports `success` / `failed`, like Generate Excel. It builds one XML file from the run's data and stores it as the run's **current document** (content type `application/xml`, extension `.xml`). The steps that take a document take it as they take a workbook:

- **Take it:** Folder output, Upload to SFTP, Send email (as an attachment), Deliver via API (`document` body, sent as `application/xml`), Archive (stored, Download only), Assemble document pack `zip`. Write metadata file's `verso.document.*` values describe it, so a control file can follow it.
- **Refuse or skip it:** Print queue (PDF only), Request e-signature (PDF or Word), Protect PDF and Combine PDFs (PDF only), Assemble document pack `pdf` (counted as skipped).

Inside a For each it makes one document per item. With For each's "After all items" output (ADR 0061) it makes one file for the whole list. It runs for real in test runs (the document is stored, never archived), like the other document steps.

Write metadata file is **not changed**. It stays the step for small control files written straight to a receiver. Whether it should also get the repeating elements of section 3 is open question 5.

### 2. Settings

| Setting | Rule |
|---|---|
| `xml` | The XML template (section 3), at most 64 KB |
| `fileName` | A file-name pattern, as for the other Generate steps, ending in `.xml` (added when missing). Empty gives `document.xml` |
| `indent` | `true` (the default): the file is written indented with two spaces. `false`: no whitespace between elements |
| `schema` | Optional. An XSD the author pastes (section 6), at most 512 KB |

The template and the schema are typed into a monospaced field, like the XML field of Write metadata file.

### 3. The template

The author types the whole document, root element and namespaces included. Value pieces follow **every rule of ADR 0046 section 3**. They are allowed only in text and attribute values, and every value is XML-encoded, so a value can never add or close an element. A missing value, a group of fields or a list in a piece is a data fault, and Verso never writes an empty element in its place. Characters XML can't carry are a data fault, not silently removed. Numbers are written in invariant form, and DTDs are refused. The reserved `verso.` values are kept, except `verso.document.*`, because the step is making the document.

Two things are added, written as **attributes in a Verso namespace** so the template is always well-formed XML that any XML editor can open:

```xml
<?xml version="1.0" encoding="UTF-8"?>
<Document xmlns="urn:iso:std:iso:20022:tech:xsd:pain.001.001.09"
          xmlns:v="urn:verso:xml-template">
  <CstmrCdtTrfInitn>
    <GrpHdr>
      <MsgId>{{batch.id}}</MsgId>
      <CreDtTm>{{verso.startedAt}}</CreDtTm>
      <NbOfTxs>{{batch.count}}</NbOfTxs>
      <CtrlSum>{{batch.total}}</CtrlSum>
    </GrpHdr>
    <PmtInf>
      <CdtTrfTxInf v:each="payments" v:as="p">
        <PmtId><EndToEndId>{{p.reference}}</EndToEndId></PmtId>
        <Amt><InstdAmt Ccy="{{p.currency}}">{{p.amount}}</InstdAmt></Amt>
        <RmtInf v:if="p.remittance"><Ustrd>{{p.remittance}}</Ustrd></RmtInf>
      </CdtTrfTxInf>
    </PmtInf>
  </CstmrCdtTrfInitn>
</Document>
```

(Shortened: a real `pain.001` has more required elements.)

- **`v:each="path"`** repeats the element once per item of the list at `path`, in the list's order. **`v:as="name"`** (default `item`, letters and digits, starting with a letter) names the item. Inside the element, `{{p.amount}}` reads from the item, and every other path still reads from the run's data. `{{verso.position}}` is the item's 1-based number in the innermost `v:each`. An empty list writes no element, and that is not a fault. A missing path, or one that isn't a list, is a data fault (`xml.list_invalid`). An item that isn't an object is fine when only `{{p}}` is used, so a list of plain values can be written.
- **`v:if="path"`** keeps the element only when the value at `path` is present and not null or empty text. Otherwise the element and everything inside it are left out. This is the way to leave out an optional element, which ADR 0046 can't do. Only "filled" is tested. Comparisons are open question 3. `v:if` and `v:each` may sit on the same element: `v:if` is tested once, before the repetition.
- `v:each` may be nested **3 deep** (lines of payments of batches), with at most **20** `v:each` / `v:if` attributes per template. `v:as` names must not repeat along one nesting path and must not be `verso`.
- The Verso namespace declaration and every `v:` attribute are **removed from the output**. Any other attribute in the Verso namespace is a design-time error (`xml.directive_unknown`). The author's own namespaces and prefixes are written as typed.
- `v:each` and `v:if` are not allowed on the root element (`xml.directive_on_root`), so the file always has exactly one root.

**Why attributes and not `{{#each}}` text markers.** Block markers in text can open in one element and close in another (`{{#each}}<a>{{/each}}</a>`). Then the template is checked as text, not as XML, and a reviewer can't see the structure. With attributes the parser does the structure check, and the repeated unit is always a whole element.

**Totals are not calculated by Verso.** Fields such as `NbOfTxs` and `CtrlSum` come from the data, usually from a Transform data step before this one (a Run JavaScript rule can count and sum, ADR 0048). A sum written by Verso would need a decision on rounding and decimals that belongs to the receiver's rules (open question 2).

**Values are written as they are in the data.** A JSON number `100` is written `100`, not `100.00`, and dates are the text in the data. Formatting is done before the step (Transform data), and the XSD check (section 6) catches a value in the wrong form before the file leaves (open question 2).

### 4. Building the file

- At design time and at publish, the template is parsed by `XmlReader` with DTDs prohibited and no resolver. Then every piece and directive is checked, with the same code in the designer's validator and in the Worker (`XmlDocumentTemplate` in `Verso.Application/Executions`, sharing the piece rules with `MetadataXml`).
- In the Worker the file is written with `XmlWriter` (UTF-8 without a byte-order mark, the declaration `<?xml version="1.0" encoding="UTF-8"?>` always written) into a size-capped buffer. Template whitespace between elements is dropped, `indent` decides the layout, and text inside an element is kept exactly as typed.
- **Limits:** at most **100,000** repeated elements in all (`xml.too_many_items`) and a finished file of at most **25 MB** (`xml.too_large`, the Deliver via API body limit). Both are counted while writing, so an over-large file stops early.
- **Encoding:** UTF-8 only. A declaration in the template that names another encoding is a design-time error (`xml.encoding_not_supported`, open question 4).

### 5. Failures

- The `failed` output is only for what the **data** can't make: a missing or non-scalar value (`xml.value_missing`, `xml.value_not_scalar`), a list that isn't one (`xml.list_invalid`), a character XML can't carry (`xml.character_invalid`), too many items or too large (`xml.too_many_items`, `xml.too_large`), a file name the data can't make (`xml.file_name_invalid`), and a file the schema refuses (`xml.schema_invalid`, section 6). Unconnected, the run ends Rejected with `document.data_incomplete`, as for Generate Excel.
- Messages name the template line, the element path (such as `/Document/CstmrCdtTrfInitn/PmtInf/CdtTrfTxInf[3]/Amt/InstdAmt`) and the data path, **never a value**.
- Storage failures are technical and retried, as for the other Generate steps. The step changes nothing outside Verso, so it does **not** join `NodeCatalog.ChangesOutsideWorld`: a resumed or retried run makes the document again (the same data gives the same bytes), and the existing "one document per (execution, step, iteration)" rule keeps one.
- Design-time errors: `xml.template_invalid` (with line and position), `xml.token_not_allowed`, `xml.dtd_not_allowed`, `xml.directive_unknown`, `xml.directive_on_root`, `xml.each_invalid` (a bad `v:as`, a repeated name, nesting deeper than 3, more than 20 directives), `xml.encoding_not_supported`, `xml.reserved_unknown`, and for the schema `xml.schema_unreadable` / `xml.schema_reference_not_allowed`.

### 6. The optional XSD check

When `schema` is filled, the finished file is validated against it before it is stored. A file that fails is never stored and takes `failed` with `xml.schema_invalid`.

- **One self-contained XSD 1.0 file.** System.Xml.Schema supports XSD 1.0 only. ISO 20022 schemas are XSD 1.0 and self-contained. `xs:include`, `xs:import` and `xs:redefine` with a `schemaLocation` are refused (`xml.schema_reference_not_allowed`), the schema is read with DTDs prohibited and **no resolver**, so nothing is ever fetched from the network or the disk. A schema that needs a second file is open question 6.
- **Checked at design time and at publish.** The schema is compiled (`XmlSchemaSet`) at design time and at publish, in the API (it is BCL code, no Chromium, no package). The root element of the template must be declared by it (`xml.schema_unreadable` names what is wrong).
- **Messages.** .NET's validation messages often repeat the value that failed (such as "The value 'abc' is invalid according to its datatype"). Verso **does not pass them on**. Each issue is reported as the element path, the line and position in the finished file, and a kind (`missing element`, `unexpected element`, `invalid value`, `invalid attribute`), at most 20 issues, then `more_issues`.
- **Pattern facets.** XSD `pattern` facets run as .NET regular expressions. A schema written to be slow could hold the Worker on one file. The implementation must check whether System.Xml honours a regular-expression match timeout (`REGEX_DEFAULT_MATCH_TIMEOUT`). If it doesn't, the Worker stops validating at the run time limit, and this risk is recorded as accepted: the schema comes from a workflow author and is in the publish audit.
- The schema is part of the workflow version like any setting, so a published version keeps its schema. A shared schema kept once in Configuration, like database commands (ADR 0052), is open question 6.

### 7. What is kept, logged and audited

- The document holds run data by design, like a PDF or a workbook. It is kept in the document store under the existing retention and access rules, and `DocumentDownloaded` audits each download.
- The step result holds `{ fileName, sizeBytes, sha256, elements, schemaChecked, durationMs }`, where `elements` counts the repeated elements. It never holds a value.
- Logs hold codes, counts and sizes only.
- The publish audit adds `xmlDocuments`: for each step, the template text, the file-name pattern and, when a schema is set, its SHA-256 and size, so a reviewer can see the structure and the data paths a workflow writes. It holds no values. The schema text itself is not copied into the audit, because it is a public standard or the receiver's own file.

### 8. Designer

- A palette entry under Document (Generate XML), with a code icon.
- The form is built from the schema: the template box (monospaced), file name, Indent, and the schema box.
- The validator shows the design-time errors under the template box with their line. Below the box it lists the reserved `verso.` values, the `v:each` / `v:if` syntax and the names the `v:as` attributes bring in.
- **Preview** (Test run, ADR 0047) shows the made document through the existing download. An inline XML preview in the Archive and the run page is not built (PDF only today).

### 9. Layering

- `XmlDocumentTemplate` (parse, check, write) and `XmlSchemaCheck` in `Verso.Application/Executions`, with no dependency beyond `System.Xml`. The piece rules move into a shared helper used by `MetadataXml` too, without changing its behaviour.
- `GenerateXmlStep` in the engine, stored through `IDocumentStore`, with a new `Document.XmlContentType` = `application/xml`.
- No new project or package, no migration (`Document.ContentType` is already free text), no endpoint change.

### 10. Tests

- `XmlDocumentTemplateTests`: value encoding (a value that tries to close an element or add an attribute), pieces refused in names / comments / CDATA / processing instructions, DTD refused, `v:each` with an empty list, a missing list, nested 3 deep, the 4th level refused, `v:as` shadowing, `{{verso.position}}`, `v:if` with missing / null / empty / filled values, `v:if` with `v:each`, directives removed from the output and the author's namespaces kept, a directive on the root, an unknown `v:` attribute, an invalid character, the item and size limits, numbers under a non-English culture, `indent` both ways, a non-UTF-8 declaration. No message repeats a value.
- `XmlSchemaCheckTests`: a valid and an invalid file against a small XSD and against the real `pain.001.001.09` XSD (public, kept in `tests/fixtures`), `xs:import` / `xs:include` refused, DTD in a schema refused, no network or file access (a schema that points at a URL), messages without values, the 20-issue cap.
- Engine tests (`GenerateXmlExecutionTests`): a real run, inside a For each and on "After all items", the `failed` port and Rejected when unconnected, a retry making the same bytes once, a test run, Send email / Folder output / Archive taking the document, Print queue and Protect PDF refusing it.
- Not verifiable here: acceptance of a produced file by a real bank, payment system or partner. Only the XSD check stands in for that.

## Alternatives considered

- **Repeating elements in Write metadata file.** This would close ADR 0046's open question 4, but the file still wouldn't be a document of the run (no archive, email or pack), and that step's 256 KB limit and "written straight to the receiver" model don't suit payment files. A separate document step keeps both simple. The template engine is shared, so the metadata step can get the same `v:each` later (open question 5).
- **Text block markers (`{{#each}} … {{/each}}`).** Rejected in section 3: structure checked as text, and a repeated unit that may not be a whole element.
- **XSLT over the run's data as XML.** XSLT is a programming language (`document()`, extension objects, scripts) and needs the data first turned into XML. It falls under the rule against scripting engines and raw templates, which the owner has relaxed only for Jint (ADR 0048).
- **Automatic JSON-to-XML conversion** (every field becomes an element). No control over element names, order, attributes or namespaces, so it can't meet a receiver's schema. It could be a later option for internal exports (open question 7).
- **An XML template in the template designer.** The template designer is for page layout (docs/layout-model.md). An XML file is data, like a workbook, so it is a step setting, as Generate Excel is.

## Consequences

- Verso can produce the receiver's XML file (payments, statements, regulatory and import files) from the run's data, as a document that every output step handles.
- The author must know the target format. Verso helps with the XSD check, but it has no built-in ISO 20022 or other layouts, and a file the schema accepts can still be refused by a receiver's business rules.
- Totals, counts and value formats come from earlier steps. A wrong `CtrlSum` is not caught unless the receiver's schema or system catches it.
- Large files (up to 25 MB, 100,000 elements) are built in memory in the Worker, one at a time per step execution.
- A pasted XSD is a second piece of author-supplied structure run by the Worker (System.Xml's validator, not a script engine), bounded by the size limit, no external references and the run time limit.

## Open questions for the owner

1. **Accept the shape?** A new Generate XML document step, with `v:each` / `v:if` attributes in the template, a separate step from Write metadata file.
2. **Value formatting in the step?** Should pieces take a few filters, such as `{{p.amount | decimals:2}}` and the ADR 0049 `date` / `datetime` filters, so no Transform data step is needed for common formats? And should Verso count and sum lists (`{{count payments}}`, `{{sum payments.amount}}`)? Both are small, but rounding rules must be decided.
3. **Conditions beyond "filled"?** For example `v:if` with the ADR 0062 comparisons (equals, greater, …). Today the author would add a field with Transform data.
4. **Other encodings?** UTF-8 only, or also ISO-8859-1 / Windows-1253 for older receivers (the ADR 0069 code pages)?
5. **`v:each` in Write metadata file too?** That closes ADR 0046's open question 4 with the same syntax.
6. **Schemas kept once in Configuration?** A shared schema library (several files, so `xs:include` / `xs:import` between them work), frozen when a workflow is published like database commands (ADR 0052). It needs a migration and an administrator screen.
7. **An automatic mode?** "Write the data at this path as XML" without a template, for internal exports where the layout doesn't matter.
8. **Do you have a target format?** A real layout (a `pain.001` profile of the bank, a DMS import file) would confirm the limits and show whether namespaces with generated prefixes, CDATA output or `xsi:nil` elements are needed. None of them are offered today.

## Implementation notes (2026-12-24)

Built as decided, with no package, no migration and no endpoint change. The OpenAPI snapshot is unchanged: the document download already lists its content types outside the snapshot, and `application/xml` was added there. The step is `generate-xml` (`GenerateXmlStep`, `XmlDocumentTemplate` and `XmlSchemaCheck` in `Verso.Application/Executions/GenerateXmlStep.cs`; `GenerateXmlAsync` in the engine). Deviations from the text above:

- **Schema size: 200,000 characters, not 512 KB.** A workflow definition is at most 500,000 characters (`WorkflowDefinition.MaxDefinitionChars`), so a 512 KB schema could never be saved.
- **Schema issues have no kind.** .NET's validation messages are the only place the kind (missing element, invalid value, …) is stated, and they can repeat the value, so they are not used. Each issue gives the element path (with `[n]` from the second sibling of a name on), the line and the position in the finished file.
- **Slow patterns.** Checking a file stops after 60 seconds (`xml.schema_timeout`, the run fails, not retried). The check is made between nodes: one `pattern` facet that is very slow on one value can't be interrupted (System.Xml takes no match timeout of its own, and setting the process-wide default would change every regular expression in the Worker). The risk is accepted as section 6 says: the schema comes from a workflow author and its SHA-256 is in the publish audit.
- **`v:if` also leaves the element out for an empty list**, not only for a missing value, null or empty text.
- **`verso.document.*` is refused in the template** (`xml.reserved_unknown`), since the step is making the document.
- **No `xml.file_name_invalid` and no `durationMs`.** The file name is cleaned like the other Generate steps' (`DocumentNames.FileName`, always ending `.xml`), and the result holds what the other document steps' results hold, plus `elements` and `schemaChecked`.
- **The piece rules are not moved into a shared helper.** `MetadataFileStep` is left untouched. The new template reuses its invalid-character check and the scalar formatting of Fetch from API, so a value is written the same way in both steps.
- **Layout.** Whitespace-only text between elements is dropped and text inside an element is written as typed. The declaration is always `<?xml version="1.0" encoding="utf-8"?>` (XmlWriter writes the encoding name in lower case). Line ends are LF.
- **Tests.** `GenerateXmlTests` (53 unit tests: template, directives, limits, design-time codes, schema check) and `GenerateXmlExecutionTests` (8 engine tests: a real run through Folder output and Archive, a schema accepted and refused, a missing value, a run made again, the publish audit, a refused template, a test run). The schema tests use a hand-written payment XSD in the shape of ISO 20022, **not the real `pain.001.001.09` XSD**. No file was tried with a bank, a payment system or a partner. Print queue, Protect PDF and Combine PDFs refuse an XML document through their existing content-type checks; no new test covers that.
