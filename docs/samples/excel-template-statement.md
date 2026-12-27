# Sample: a customer statement from an Excel template

A statement is designed in Excel, with a total and a chart. Verso fills it with a customer's payments ([ADR 0078](../adr/0078-excel-templates.md)). Synthetic data only.

## 1. Design the workbook

In Excel, on a sheet named **Statement**:

| | A | B | C | D |
|---|---|---|---|---|
| 1 | `Statement for {{customer.name}}` | | | |
| 2 | | `Total` | `=SUM(Lines[Amount])` | |
| 5 | `Date` | `Description` | `Amount` | `VAT` |
| 6 | `{{lines[].date \| date}}` | `{{lines[].description}}` | `{{lines[].amount}}` | `=[@Amount]*0.19` |

1. Select A5:D6, choose **Format as Table** (with headers), and name the table `Lines` (Table Design, Table Name). Type the formulas after this, because they use the table's name.
2. Give A6 a date format, and C6 and D6 a number format. Every row gets them.
3. Leave everything below row 6 empty. Row 6 repeats once per payment.
4. On a second sheet named **Summary**, insert a chart over B5:C6 of the Statement sheet.
5. Save as an ordinary **Excel Workbook (.xlsx)**, at most 1 MB.

## 2. Add it to Verso

As an administrator: **Configuration**, **Excel templates**, **New Excel template**. Name it *Monthly statement*, choose the file and save. Verso lists the sheets and fields it found, or says which cell to change.

## 3. Build the workflow

**API submission** → **Generate Excel** → **Archive**.

In Generate Excel, set *Make the workbook from* to **An Excel template**, choose *Monthly statement*, and use the file name `statement-{{customer.id}}.xlsx`.

## 4. Try it

Use **Test run** with:

```json
{
  "customer": { "id": "C-1001", "name": "Ana Demo" },
  "lines": [
    { "date": "2026-12-01", "description": "Opening balance", "amount": 1000.50 },
    { "date": "2026-12-02", "description": "Card payment", "amount": -20 },
    { "date": "2026-12-03", "description": "Transfer in", "amount": 75 }
  ]
}
```

Download the workbook and open it in Excel. The table and chart cover three rows, and the total is 1,055.50.

## Good to know

- **Totals are blank in Protected View.** Excel opens emailed and downloaded files that way, and calculates only after **Enable Editing**. If a figure must always show, put it in the data and use a placeholder such as `{{total}}` instead of a formula.
- Without `customer.name` the run is **Rejected** and the step names cell A1. A payment without a description just gets an empty cell.
- After you upload a new workbook, published workflows keep the old one. **Publish … with the current** in the same tab brings it to them.
