# Sample: a fixed-width standing-order file (ADR 0069)

A synthetic flat file of the kind core banking systems send: one header record, detail records and a trailer with a count and control totals. It is in [tests/fixtures/uploads/standing-orders.dat](../../tests/fixtures/uploads/standing-orders.dat):

```
H20261224SYNB
DCY0000000000010000000001500C
DCY0000000000020000000002500D
DCY0000000000030000000012075C
T00000003000000000016075000000000013575
```

## Try it

1. Create a workflow: **File upload** (Accepted file types `DAT`) → **Parse** → any next step (a **For each** on `rows` to handle each detail record, or **Generate Excel** with the list `rows`).
2. Set the Parse step:
   - **Format**: Fixed-width. **Encoding**: UTF-8 (the sample is plain ASCII; a legacy file would be Windows-1253 or an EBCDIC code page).
   - **Record code position**: `1`.
   - **Layout**:

     ```
     [H = header]
     fileDate = 2-9   | date yyyyMMdd
     bank     = 10-13
     [D = rows[]]
     account  = 2-15
     amount   = 16-28 | number 2
     type     = 29
     [T = trailer]
     count    = 2-9   | number
     total    = 10-24 | number 2
     credits  = 25-39 | number 2
     ```

   - **Control totals**:

     ```
     trailer.count = count rows
     trailer.total = sum rows.amount
     trailer.credits = sum rows.amount where type = C
     ```

3. Publish, sign in as **Omar Operator**, choose **Upload file…** on the workflow's card and upload `standing-orders.dat`.

The run's data after Parse is `{ "header": { "fileDate": "2026-12-24", "bank": "SYNB" }, "rows": [ { "account": "CY000000000001", "amount": 15.00, "type": "C" }, … ], "trailer": { "count": 3, "total": 160.75, "credits": 135.75 } }`, and the Parse step's result shows `sections: { header: 1, rows: 3, trailer: 1 }`.

Change one digit of an amount and upload it again: the run ends **Rejected** with `parse.check_failed`, "Check line 2: The sum of 'rows.amount' doesn't match 'trailer.total'", before any document is made. The message never shows the amounts.

The same file dropped in a Folder input's folder, or read by an SFTP or FTPS folder input, starts a run the same way.
