# ADR 0100: Read EDI files (EDIFACT and X12) in the Parse step

- Status: **approved** (2027-01-02). The EDIFACT part is built and was accepted on 2027-01-02 (see [EDIFACT as built](#edifact-as-built)). X12 is not built.
- Requested by the product owner on 2027-01-02: "dose the app support EDI Process structured business transactions?", then "yes, write the ADR for reading EDIFACT and X12", then "yes, build the EDIFACT part with the proposed defaults".
- Builds on [ADR 0069](0069-fixed-width-files.md) (fixed-width files: a typed layout, all or nothing, no values in messages) and [ADR 0063](0063-excel-workbooks.md) (every record as a list).
- New package: none. New outside connection: none. **One condition:** the X12 part needs the licence question in [section 8](#8-x12-licence) answered first.

## Context

Companies exchange orders, invoices, despatch advices and payment messages as EDI files. There are two main standards:

- **UN/EDIFACT**, used mostly in Europe: messages such as `ORDERS`, `INVOIC`, `DESADV`.
- **ANSI X12**, used mostly in North America: transaction sets such as `850` (order), `810` (invoice), `856` (ship notice).

Both are text. A file (an *interchange*) is a series of *segments*. Each segment has a tag and *elements*, and an element can have *components*. The characters that separate them can differ per file. Messages sit in envelopes whose trailers repeat a reference and a count, so the receiver can tell that nothing is missing:

| Envelope | EDIFACT | X12 |
|---|---|---|
| Interchange | `UNB` … `UNZ` | `ISA` … `IEA` |
| Group | `UNG` … `UNE` (optional) | `GS` … `GE` |
| Message | `UNH` … `UNT` | `ST` … `SE` |

What Verso does today:

- **Parse** reads JSON, XML, CSV and fixed-width files. Fixed-width positions don't help, because EDI elements have no fixed positions.
- **The inputs** refuse `.edi` and `.x12` files.
- A partner could send `.txt`, and a Run JavaScript rule could split it. Every author would then have to write the separators, escapes, counts and groups again.

## Decision

### 1. A new Parse format, `edi` ("EDI (EDIFACT / X12)")

Verso recognises the standard from the start of the file: `UNA` or `UNB` is EDIFACT, `ISA` is X12. Anything else fails with `parse.edi_not_edi`. Auto-detect never chooses `edi`, because it needs a layout.

New settings, shown only for `edi`:

| Setting | Meaning |
|---|---|
| `ediMessage` | The one message type the step reads, such as `INVOIC` or `810`. Required. |
| `ediVersions` | Optional list of accepted versions, such as `D:96A, D:01B` or `004010`. Empty accepts any. |
| `ediLayout` | Which elements become which fields ([section 3](#3-the-layout)). Required, at most 20,000 characters. |
| `ediEncoding` | `from-file` (default) or one of the step's code pages ([section 6](#6-character-sets)). |
| `ediTest` | `refuse` (default) or `accept` files the sender marked as a test. |

`records` and `listField` work as they do today. Encoding, Record path and "Read plain numbers" don't apply to `edi` and are hidden for it.

### 2. Reading the file

**EDIFACT**
- The separators come from `UNA` when the file has one, otherwise the usual ones apply: `:` `+` `?` `'`.
- The release character `?` is honoured, so `?'` is an apostrophe and not the end of a segment.
- The repetition separator is used only for syntax version 4.

**X12**
- The separators come from their fixed places in `ISA`.
- Sources disagree on the version from which `ISA11` holds the repetition separator (00402 or 00403). Verso therefore looks at the character itself: a letter, digit or space isn't a separator.

**Both**
- Line breaks after a segment are ignored. Two separators that are the same character are refused (`parse.edi_separators`).
- **One interchange per file.** A second one fails with `parse.edi_several_interchanges`.
- **Not read:** interactive EDIFACT (`UIB`), and segments that carry binary data (`UNO` in EDIFACT, `BIN` and `BDS` in X12). They fail with `parse.edi_unsupported`.

**Envelope checks** always run and can't be switched off:
- every header has its trailer, in the right order;
- the reference in each trailer equals the one in its header;
- the counts of segments, messages and groups are right.

A failure is `parse.edi_envelope` and names the segment, such as "Segment 17 (UNT): the segment count doesn't match".

### 3. The layout

Verso ships **no message dictionary**. The author types the fields the workflow needs, from the partner's guideline.

One line per field: `name = TAG element.component | type`. Elements and components count from 1, as in the guidelines. Without a component, the first one is read. Blank lines and lines starting with `#` are ignored.

- **A condition** picks one of several segments with the same tag: `DTM(1.1=137) 1.2` is the date whose qualifier is `137`. Several conditions are separated by commas.
- **A section** is a group of segments that starts with a given one:
  - `[NAD(1=BY) = buyer]`: at most one, written as an object;
  - `[LIN = lines[]]`: any number, written as a list;
  - `[ALC = lines.charges[]]`: a group inside another, at most 3 levels deep.
- **`required`** at the end of a field or heading makes it mandatory.

Example, using this made-up invoice:

```
UNA:+.? '
UNB+UNOC:3+SUPPLIER1:ZZZ+BUYER1:ZZZ+270102:0930+000123'
UNH+1+INVOIC:D:96A:UN'
BGM+380+INV-1001+9'
DTM+137:20270102:102'
NAD+BY+B-100::92++Example Buyer Ltd'
NAD+SU+S-200::92++Example Supplier Ltd'
CUX+2:EUR:4'
LIN+1++ITEM-1:SA'
IMD+F++:::Paper A4'
QTY+47:10'
MOA+203:50.00'
LIN+2++ITEM-2:SA'
IMD+F++:::Toner'
QTY+47:2'
MOA+203:120.00'
UNS+S'
MOA+77:202.30'
UNT+17+1'
UNZ+1+000123'
```

the layout is:

```
number   = BGM 2              | text required
date     = DTM(1.1=137) 1.2   | date by-code
currency = CUX(1.1=2) 1.2
total    = MOA(1.1=77) 1.2    | number required

[NAD(1=BY) = buyer required until CUX]
id   = NAD 2.1
name = NAD 4.1

[NAD(1=SU) = supplier until CUX]
id   = NAD 2.1
name = NAD 4.1

[LIN = lines[] required until UNS]
item        = LIN 3.1
description = IMD 3.4
quantity    = QTY(1.1=47) 1.2   | number
amount      = MOA(1.1=203) 1.2  | number
```

**Where a section ends.** Without a dictionary, Verso can't know which segments belong to a group. A section therefore ends at the first of these:

- a segment whose tag starts a section at the same level or an outer one;
- a tag listed after `until`;
- the end of the section around it, or of the message.

In the example, `until UNS` keeps the invoice total out of the last line. A party the layout doesn't name, such as `NAD+DP`, starts a group that is skipped, so its details never end up in the previous party.

**No silent guesses:**
- A field that matches more than one segment, or an element that repeats, fails with `parse.edi_ambiguous`. `name[] = FTX 4.1` reads all of them as a list instead.
- A single section that occurs twice, or a required one that is missing, fails with `parse.edi_count`.
- A missing field is `null`. A missing required one fails with `parse.edi_required`.
- The step result lists the **tags** of segments no line read, with counts. An author can then see in a test run that something was left out.

The layout is checked when the workflow is published and again when the step runs (`parse.layout`, with the line number). Limits: 20 sections, 100 fields per section.

### 4. Types

| Type | Reads |
|---|---|
| `text` (default) | The text, with spaces at both ends removed. |
| `number` | An optional leading `-`, digits and one decimal mark. EDIFACT allows `.` or `,`; X12 only `.`. |
| `number N` | N implied decimals, as many X12 amounts have: `TDS*20230` with `number 2` is 202.30. |
| `date P` | The date patterns of ADR 0069, giving `yyyy-mm-dd`. |
| `date by-code` | EDIFACT only: the pattern comes from the code in the component after the date, `101`, `102`, `203` or `204`. Those with a time keep it. |

A value its type can't read fails the whole file with `parse.edi_value`. The message names the segment number, tag and field, and never the value.

### 5. What the run gets

With `records` = `one`, the file must hold exactly one message:

```json
{
  "interchange": {
    "standard": "edifact", "sender": "SUPPLIER1", "senderQualifier": "ZZZ",
    "receiver": "BUYER1", "receiverQualifier": "ZZZ", "createdAt": "2027-01-02T09:30",
    "reference": "000123", "test": false, "ackRequested": false,
    "key": "edifact|SUPPLIER1|BUYER1|000123"
  },
  "message": { "type": "INVOIC", "version": "D:96A", "reference": "1" },
  "number": "INV-1001", "date": "2027-01-02", "currency": "EUR", "total": 202.30,
  "buyer": { "id": "B-100", "name": "Example Buyer Ltd" },
  "supplier": { "id": "S-200", "name": "Example Supplier Ltd" },
  "lines": [
    { "item": "ITEM-1", "description": "Paper A4", "quantity": 10, "amount": 50.00 },
    { "item": "ITEM-2", "description": "Toner", "quantity": 2, "amount": 120.00 }
  ]
}
```

With `records` = `all`, `interchange` stays at the top and every message becomes one item of `listField`, for a For each step. `interchange` and `message` are reserved names in the layout.

- **Another message type or version** in the file fails with `parse.edi_message`. Messages are never skipped. Different types need different workflows.
- **A test file** fails with `parse.edi_test` unless the step accepts them.
- **The same interchange sent twice** isn't caught by Parse. `interchange.key` is made for the existing Deduplicate step (ADR 0033), set to For real and Across runs.
- **Limits:** 10,000 messages and 100,000 segments per file. The file and the parsed data must each fit the run data limit of 1,000,000 characters (`parse.too_large`).

Failures leave by the `failed` port, or end the run Rejected, as every Parse problem does today. Parse only reads, so a resumed run simply reads the same text again.

### 6. Character sets

With `from-file`:
- **EDIFACT** states its character set in `UNB`. Verso reads `UNOA` / `UNOB` (ASCII), `UNOC` (ISO 8859-1), `UNOF` (ISO 8859-7, Greek) and `UNOY` (UTF-8). Any other fails with `parse.encoding` and asks for a choice.
- **X12** doesn't state one. Verso reads UTF-8, which includes ASCII. A file that isn't valid UTF-8 needs a choice.

Some senders state one set and use another. Bytes the stated set can't hold fail with `parse.encoding`, never with replacement characters, and the author can then choose the real code page. ISO 8859-7 is added to the step's code pages.

### 7. Inputs accept `.edi` and `.x12`

These files are treated exactly like `.txt` and `.dat` in ADR 0069: passed on untrimmed as `content` with the `contentEncoding` marker.

- **Folder, SFTP folder and FTPS folder inputs** read both extensions, also inside archives.
- **File upload, SharePoint, Azure Blob and Amazon S3** get an accepted type `EDI`, which covers both. An EDI file must start with `UNA`, `UNB` or `ISA`.
- **Email inbox** can accept the type, but Parse still can't read the file: email runs carry references to attachments, not their content. This is already so for CSV, and it matters because partners do email EDI files. See open question 4.
- A partner who sends `.txt` or `.dat` needs no change. Files with no extension or another one stay refused.

### 8. X12 licence

The UN publishes the EDIFACT directories openly. X12 is different: its [IP policy](https://x12.org/products/ip-use) says an active licence agreement is needed to incorporate or use the X12 standard in or in connection with a software product.

This design ships no X12 names, code lists or message definitions. That reduces what is used, but it doesn't settle whether a licence is needed. **The bank's legal team should answer that before the X12 part is built or used.** The EDIFACT part doesn't depend on it.

### 9. What does not change

No package, migration or endpoint, and the OpenAPI snapshot stays the same. Steps saved before behave as they do now. Logs, results and audit never hold a value from the file. The settings form is built from the step's schema, so no new editor is needed.

## Build order

1. **EDIFACT:** the reader, the layout, the envelope checks, the inputs, and a sample in `docs/samples`.
2. **X12:** the `ISA` reader on the same layout and checks, once section 8 is answered.

Not part of this ADR: writing EDI files, acknowledgements (`CONTRL`, `997`, `999`), AS2, checks against a partner's guideline, and SWIFT MT files such as MT940, which are a different format.

## Consequences

- A partner's order or invoice can drive the steps Verso already has, such as Generate PDF, Write to database or Human review.
- An incomplete or damaged file is rejected before anything is made from it.
- The author needs the partner's guideline and some EDI knowledge. Each message type and partner variant may need its own layout.
- **A wrong layout can still give wrong data.** A forgotten `until` can put a segment in the wrong group. `required`, the ambiguity check and the list of unread tags make that easier to notice, but they don't rule it out. Each layout should be tried with the partner's real test files.
- Verso sends no acknowledgement. A partner who expects one will treat the file as not received.
- One bad message rejects the whole file, including its good messages.
- A For each can't sit inside another. A workflow can loop over messages or over the lines of a single message, not both. Tables in templates can still show each message's lines.
- The designer doesn't suggest field names from the layout, as for fixed-width files today; authors type the paths.
- X12 levels (`HL`, used in ship notices) come out as a flat list with their own and parent numbers, not as a tree.

## Alternatives considered

- **Ship message dictionaries.** Authors would get names instead of positions, and groups would be found automatically. But there are many versions, partners deviate from them, and X12's are licensed.
- **Use an EDI library.** It would bring dictionaries and validation. It also needs approval and a licence review, and authors would still have to map the result. Worth another look if many message types are needed.
- **Give the raw segments as lists.** This needs no layout, but Verso's data paths have no list positions, so every workflow would need JavaScript.
- **A separate Parse EDI step.** It would repeat Parse's source, record and failure handling.
- **Let an integration platform translate EDI first.** If the bank already has one, this may be the better choice: it also handles acknowledgements and AS2, and Verso can read its JSON or XML today.

## Open questions for the owner

1. Which partners, messages and versions come first? Can they give test files with made-up data?
2. Does the bank already have an EDI translator or integration platform?
3. Who answers the X12 licence question, and is X12 needed at all?
4. Do partners send EDI by email? Then letting Parse read an email attachment should be planned with this, in its own ADR.
5. Do partners expect acknowledgements from the start? Then writing EDI must follow before real use.
6. Can one file hold several interchanges or different message types? The proposal refuses both.

**Proposed defaults** if you have no preference: build EDIFACT only, refuse test files, one interchange and one message type per file, all or nothing.

## Verification (planned)

- **Reader:** separators with and without `UNA`, the release character, repetition, line breaks, every envelope fault, unsupported segments, random damaged input.
- **Layout:** each rule and limit with its line number, conditions, nested sections, `until`, unnamed parties, ambiguity, `required`, unread tags.
- **Values:** every type, each character set, wrongly stated sets, and messages that never hold a value.
- **Inputs:** `.edi` and `.x12` through each input that reads them.
- **Engine:** the invoice above through to a PDF, a file with two messages in a For each, a damaged file ending Rejected, and the same interchange stopped by Deduplicate.
- Only made-up files can be tested here. Before real use, each layout needs the partner's own test files.

## EDIFACT as built

Built on 2027-01-02 with the proposed defaults: `RecordParser.Edi.cs`, the step's settings, the publish check, the `EDI` file type and the sample [edifact-invoice.md](../samples/edifact-invoice.md). The open questions above are still open.

What differs from the text above, or was settled while building:

- The format is shown as "EDI (EDIFACT)". An X12 file fails with `parse.edi_unsupported`, which says so.
- **The inputs accept `.edi` only, and an uploaded file must start with `UNA` or `UNB`.** `.x12` files and `ISA` come with the X12 part, because until then they could only fail.
- A file with control characters as separators (the original level B set) needs a `UNA` header (`parse.edi_separators`).
- EDIFACT security segments (`USH` and others) outside a message aren't read (`parse.edi_unsupported`).
- A line break inside a segment fails the file (`parse.edi_invalid`), so files wrapped at a fixed width are refused.
- `UNOC` and `UNOF` files with bytes those sets have no letter for, such as a euro sign from Windows-1253, fail with `parse.encoding`. A wrongly stated set whose bytes are all valid in it can't be noticed.
- The layout check also refuses a field that could never be read: its segment starts or ends the section it is written in. So a `NAD` can be read as a plain field only when no section beside it starts with `NAD`.
- Of sections that start with the same segment, the first whose conditions match takes it. `[NAD = others[]]` written last takes the parties left over.
- A section inside another wins: with `[NAD = lines.parties[]]` a `NAD` after `LIN` belongs to the line. Without it, that `NAD` ends the line.
- The step result is `{ format, standard, messages, segments, unread }`, with at most 50 unread tags.

Tests: `RecordParserEdiTests` (including 3,000 randomly damaged files), `ParseEdiNodeTests`, `UploadRulesTests`, `FlatTextFileInputTests`, `FolderInputTests` and `EdiExecutionTests`. The SharePoint, Azure Blob, S3, FTPS and archive inputs take `.edi` through the same shared code and have no EDI test of their own. Only hand-written files were tried: no partner's file, and nothing was checked against the full text of ISO 9735.

## Sources

- EDIFACT separators and character sets: [GS1 EANCOM syntax 3](https://gs1.org/sites/gs1/files/docs/eancom/ean02s3/part1/part1_05.htm), [GS1 EANCOM syntax 4](https://gs1.org/sites/gs1/files/docs/eancom/ean02s4/part1/part1_05.htm)
- `ISA11`: [IBM](https://www.ibm.com/support/pages/node/771387), [ECGrid](https://ecgrid.freshdesk.com/support/solutions/articles/6000280688-error-code-1106-interchange-invalid-isa11-)
- X12 licence: [X12 IP use](https://x12.org/products/ip-use), [X12 licensing](https://x12.org/licensing)

These were read as search summaries, not in full. Other details of both standards, such as the places in `ISA` and the trailer counts, are from general knowledge and must be checked against the standards while building.
