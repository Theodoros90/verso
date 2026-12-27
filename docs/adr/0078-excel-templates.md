# ADR 0078: Excel templates: Generate Excel fills a workbook designed in Excel

- Status: **accepted** (2026-12-27, "yes, build it with the defaults") and **implemented the same day; implementation accepted by the owner 2026-12-27**. What was built differently is under [Implementation notes](#implementation-notes).
- Requested by the product owner on 2026-12-27, after asking whether the app supports Excel for reports and spreadsheets. Claude answered that Verso writes data tables but not formatted reports, and the owner asked for this ADR.
- Extends ADR 0065 (Generate Excel). Follows ADR 0050 (shared images) for keeping, freezing and republishing.
- New package: none. Migration: `ExcelTemplates` (adds two tables and one nullable column). New endpoints: `/api/v1/excel-templates`. The OpenAPI snapshot and generated types change.

## Context

Generate Excel makes one sheet: a bold header row and the rows below it. It has no title, logo, number formats, column widths, totals, charts or second sheet. That suits a data file, but not a report for a manager or a customer.

Adding each of these as a step setting would mean building a small spreadsheet designer inside Verso. Staff already have one: Excel. It is simpler to let them design the workbook there and have Verso add only the data.

The hard part is rows. When a list grows, everything below it has to move, and Excel keeps cell positions in many places: formulas on every sheet, merged cells, tables, charts, conditional formats and named ranges. A mistake there gives a report with wrong totals and no error. This ADR avoids moving anything (decision 3).

## Decision

### 1. A setting on Generate Excel, not a new step

Generate Excel gets a `source` setting:

| Value | Label | Meaning |
|---|---|---|
| `columns` | A list with columns | As today. The default, and what every saved step uses |
| `template` | An Excel template | **New.** Fills the workbook chosen in `template` (a dropdown) |

`list`, `columns` and `sheetName` show only for `columns`. `fileName` and the ports `success` / `failed` stay the same. The result is still the run's current document, so email, folder, SFTP, API, archive and ZIP pack work as they do now. Add rows to Excel doesn't change.

### 2. Placeholders in cells

The designer types placeholders into ordinary text cells:

| In the cell | Result |
|---|---|
| `{{customer.name}}` | The value from the run's data |
| `{{lines[].amount}}` | The row is repeated, once per item of `lines` |
| `{{lines[].date \| date}}` | The value as an Excel date |
| `Statement for {{customer.name}}` | Text with the value inside it |

- **A placeholder alone in its cell** gives a typed value, with ADR 0065's rules and types (`text`, `number`, `date`, `auto`). The cell keeps the number format, colour and border it has in the template.
- **A placeholder inside other text** gives text. It can use the format filters that file names and emails use, with the workflow's formats (ADR 0053).
- **Data is never a formula.** Values are written as text, number, date or yes/no cells. A placeholder inside a formula is refused at upload.
- A cell with a placeholder has one text style. Mixed formatting within it is not kept.

**Missing values.** In a repeated row, a missing or null value gives an empty cell, as today. Elsewhere, null gives an empty cell, but a missing value takes `failed`, because a report without its date or account number is wrong. A missing list also takes `failed`.

### 3. One repeating row per sheet, with nothing below it

A sheet can have one repeating row, for one list. It must be the **last used row** of its sheet. Several sheets can each have their own.

Nothing ever moves, so no formula is rewritten to point somewhere else. Totals go **above** the rows or on another sheet, such as a Summary sheet.

When the row is repeated, Verso extends these if they end at that row:

- the Excel table (Format as Table) around it, so `=SUM(Lines[Amount])` covers every row;
- chart series, named ranges, conditional formats and data validation.

An ordinary range in a formula, such as `=SUM(C6:C6)`, is not extended. The upload refuses a formula that points at the repeating row this way, and the message says to use a table.

A formula **inside** the repeating row may use the table's own columns (`=[@Quantity]*[@Price]`) or fixed cells (`$B$2`). A relative reference such as `=B6*C6` is refused, because every copy would need rewriting.

An empty list leaves one blank row, because an Excel table needs at least one.

### 4. Formulas are calculated by Excel, not by Verso

Verso removes the saved results of formulas and charts and marks the workbook to be recalculated when it opens. Old results would show the template's sample figures.

**Until something recalculates the file, totals are empty.** This affects **Excel's Protected View**, which is how emailed files usually open: checked in Excel 16 on 2026-12-27, totals are blank there until the reader chooses Enable Editing, while values from the data show. Mail and phone previews and programs that read the file are likely to show the same.

For a figure that must always show, calculate it in the workflow and use a placeholder such as `{{total}}`.

### 5. Where templates are kept

Administrators keep them in the Configuration drawer, in a new **Excel templates** tab. As with shared images:

- `workflows.ExcelTemplates`: key (`^[a-z][a-z0-9-]{0,47}$`, never changes), name, active, current revision.
- `workflows.ExcelTemplateRevisions`: number, file, size, SHA-256 and the placeholders found. A revision is never changed or deleted.
- Templates are deactivated, never deleted.

Every role can list them; only administrators can add, replace, rename, deactivate, download or republish. A file is at most **1 MB**, which fits the API's current request limit.

After an upload the tab lists the sheets, lists and placeholders found, and any hidden sheets or comments, because those go out in every file made from the template.

### 6. Frozen when a workflow is published

Publishing copies key → revision onto `WorkflowVersion.ExcelTemplates`, which is not part of `ContentHash`. A published workflow keeps its workbook when an administrator uploads a new one. Test runs use the current one.

`POST /api/v1/excel-templates/{key}/republish` publishes again the workflows that froze an older revision, with the same definition and the next version number. Drafts are untouched.

Publishing with an unknown or inactive template is a validation error (`excel.template_unknown` / `excel.template_inactive`).

Configuration export carries the key, not the file, so each environment needs its own copy.

### 7. What an upload may contain

The upload is checked in the API with the code that already reads workbooks (size limits while unpacking, DTDs refused). Only known kinds of content are accepted, and anything else is refused with its name.

| Accepted | Refused |
|---|---|
| Sheets, styles, tables, named ranges | Macros (`.xlsm`), ActiveX, embedded files |
| Pictures and charts | Links to other workbooks, data connections, queries |
| Conditional formats, data validation, comments | Pivot tables and slicers (they hold a copy of the sample data) |
| Web and email links typed by the designer | Formulas that fetch or start something (`WEBSERVICE`, `RTD`, DDE) |
| Print settings, page headers and footers | `.xls`, password-protected files, the 1904 date system |

Also refused: merged cells in the repeating row, a picture or chart that starts below it, two lists on one sheet, and a `| date` placeholder in a cell without a date format. Each message names the sheet and cell.

The author and company names in the file's properties are removed from generated workbooks.

### 8. Limits and faults

At most 20 sheets, 500 placeholders, 100,000 rows in total over all sheets, and 25 MB for the finished file.

Faults in the data use ADR 0065's `excel.*` codes and take `failed` (unconnected: Rejected `document.data_incomplete`). They name the sheet, cell, item and data path, never a value. A frozen file that is missing or doesn't match its SHA-256 fails the run (`excel.template_unavailable`).

### 9. Audit

- `ExcelTemplateCreated`, `ExcelTemplateReplaced`, `ExcelTemplateRenamed`, `ExcelTemplateDeactivated`, `ExcelTemplateActivated` and `ExcelTemplateWorkflowsRepublished`, with revision, size and SHA-256, never the file.
- The publish audit `excelSheets` adds the template's key, revision and SHA-256.
- The step result adds the key, the revision and the number of rows per sheet.

## Example

A **Statement** sheet has the logo, `Statement for {{customer.name}}`, a total `=SUM(Lines[Amount])`, and below them a table named `Lines` with one row:

| Date | Description | Amount |
|---|---|---|
| `{{lines[].date \| date}}` | `{{lines[].description}}` | `{{lines[].amount}}` |

A second sheet holds a chart over the same table. With 40 lines, the table and the chart cover 40 rows, and Excel calculates the total when the file opens.

## Alternatives considered

- **Totals below the rows, with everything moved down.** This is the layout many people expect, but Verso would have to rewrite references in every formula, chart and format of the workbook. It can be added later without changing existing templates.
- **More settings on the current step** (widths, formats, a totals row). Cheaper, but there is always one more setting, and no logo, chart or second sheet. Rejected.
- **A spreadsheet designer in Verso.** Much more work, and worse than Excel. Rejected.
- **A package such as ClosedXML or EPPlus.** Neither is approved. EPPlus needs a commercial licence. A library that loads and saves the whole workbook can also drop content it doesn't know, while editing only the affected parts leaves the rest as Excel saved it. Not proposed.
- **The Open XML SDK**, already approved for Word. It gives typed access to the same XML but doesn't extend tables or charts, so the difficult work stays. It would also have to run in the API to check uploads. Not proposed; it stays the independent validator in tests.
- **A template uploaded in each workflow.** The file would sit in the definition and be copied into every version. Rejected.

## Consequences

- A designer who knows Excel can make a report without a developer, and one new file updates every workflow that uses it.
- Totals must sit above the rows or on another sheet. This is the main limit people will notice.
- Verso stores files that administrators upload and sends their content to recipients, so the upload checks matter as much as the filling.
- The database grows by up to 1 MB per revision, kept permanently.

## Tests

- **Filling:** every value type and format kept; text that looks like a formula; several sheets; an empty list; 100,000 rows; the table, chart, named range and conditional format extended; no old results or author names left.
- **Upload:** one test for each refusal in section 7, and files that unpack to a huge size.
- **Workflow:** frozen revision used after a replacement, republish, test run, unknown and inactive templates, missing data.
- **API:** roles, revisions, audit, limits.
- **Independent check:** every generated workbook passes the Open XML SDK validator.
- **By hand, before acceptance:** templates saved by real Excel, with the results opened in Excel, in Protected View and in a mail preview. ADR 0065 was never tried with real Excel, and this feature depends on it.

Documents to update with the build: `docs/api.md`, `docs/runbook.md`, an addendum in ADR 0065, `tools/db/least-privilege.sql`, a sample under `docs/samples/`, and `CLAUDE.md`.

## Implementation notes

**Refused as well as the list in section 7:** comment threads (use notes), newer chart types such as waterfall and map, pictures placed in cells, form controls, XML maps, Strict Open XML, `.xltx`, the functions `HYPERLINK`, `IMAGE`, `STOCKHISTORY`, `CUBE…`, `PY`, `COPILOT` and `TRANSLATE`, placeholders outside cells (chart titles, text boxes, notes, page headers, sheet names), and links, sparklines, array formulas or shared formulas in the repeating row.

**References to the repeating row.** Any formula reference that ends at or below it is refused, except whole columns such as `B:B`.

**Left out of the finished file:** all file properties, sensitivity labels, custom XML, printer settings and the names of note authors. Manual calculation is switched to automatic.

**Values:**

- `text`, `number`, `date` and `auto` set the type of a placeholder alone in its cell. Any other filter, such as `| upper` or `| money`, makes text.
- In the repeating row, only a field of the item may be missing. A placeholder there for a field outside the list, such as `{{customer.name}}`, still needs its value.

**Extra limits:** 16 MB unpacked, and 3,000,000 filled cells.

**Found with real Excel:** Excel saves a charted row's text inside the chart, so the first version of the upload check refused every chart with labels from the repeating row. The check now ignores what charts and linked text boxes saved from cells; filling the workbook removes it.

**API details:** an update names the `revision` it changes (409 `excel_template.changed`), and uploading the same file again is not a new revision. The database denies UPDATE on the revisions table as well as DELETE.

## Verification

- `ExcelTemplateTests`, `GenerateExcelNodeTests` (unit) and `ExcelTemplateApiTests` (API and engine). Filled workbooks pass the Open XML SDK validator.
- **Real Excel 16** (2026-12-27, by script): two templates built and saved by Excel were uploaded through the same check, filled and opened again without a repair. They held a table with a calculated column, totals, a chart, a named range, a conditional format, data validation, print titles, a picture, a note, a linked text box, a link, frozen panes, a hidden sheet, and a page header and footer. With 40 rows the totals, table, chart, named range and conditional format were right; an empty list was tried too.
- **Not tried:** a template from the bank's own reports, mail and phone previews, LibreOffice, Google Sheets.

## Open questions for the owner

The build uses the defaults.


1. **Totals position.** Are totals above the rows, or on a Summary sheet, acceptable for the first version? Default: yes.
2. **Who manages templates.** Administrators only, or workflow authors too? Default: administrators only.
3. **Pivot tables.** Does any report need one? Default: refused.
4. **A real report.** Can the owner provide one workbook with synthetic data to build and test against? Default: Claude makes a sample, but a file saved by the bank's own Excel is a better test.
