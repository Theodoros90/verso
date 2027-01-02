# Sample: an EDIFACT invoice (ADR 0100)

A made-up `INVOIC` message with two lines. It is in [tests/fixtures/uploads/invoice.edi](../../tests/fixtures/uploads/invoice.edi):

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

## Try it

1. Create a workflow: **File upload** (Accepted file types `EDI`) → **Parse** → any next step, such as **Validate data** or **Generate Excel** with the list `lines`.
2. Set the Parse step: **Format** EDI (EDIFACT), **Message** `INVOIC`, **Accepted versions** `D:96A`, and this **Layout**:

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

3. Publish, sign in as **Omar Operator**, choose **Upload file…** on the workflow's card and upload `invoice.edi`.

The run's data after Parse has `interchange`, `message`, `number` `INV-1001`, `date` `2027-01-02`, `total` 202.30, `buyer`, `supplier` and two `lines`. The Parse step's result shows `"unread": { "UNS": 1 }`: the one segment no layout line read.

Delete one `QTY` segment and upload the file again: the run ends **Rejected** with `parse.edi_envelope`, "Segment 17 (UNT): the segment count doesn't match".

## Writing a layout

- `TAG element.component` counts as the partner's guideline does, from 1. `DTM+137:20270102:102'` has one element with three components, so the date is `DTM 1.2`.
- A condition picks one of several segments: `DTM(1.1=137) 1.2` is the document date.
- **Check where each group ends.** A group runs until its own segment, or that of a group beside or around it, comes again, or a tag after `until`. Without `until UNS` above, the invoice total would count as part of the last line.
- **Write every group whose segment you use in two places.** If a partner sends `NAD` inside a line, add `[NAD = lines.parties[]]`. Otherwise that `NAD` ends the line.
- Mark what must be there as `required`, and look at `unread` in a test run with the partner's own test files.
- To stop the same file from being handled twice, add **Deduplicate** with Check "For real", Key `interchange.key` and Across runs.
