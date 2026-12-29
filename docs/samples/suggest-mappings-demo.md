# Sample: suggest mappings for a database step and a CSV file

The author has a step with names that differ from the run's data. An AI model proposes the pairs, and the author decides. Only field names go to the model. Synthetic data only. See [ADR 0092](../adr/0092-suggest-mappings-for-other-steps.md).

You need an AI connection that allows Suggest mappings, or in Development the local model of [extract-fields-demo.md](extract-fields-demo.md) (steps 1 to 3).

Start a workflow with an **API submission** step and give it this sample payload:

```json
{
  "invoice": { "number": "INV-1001", "date": "2026-12-01" },
  "customer": { "name": "Example Trading Ltd" },
  "totals": { "net": 100.00, "gross": 119.00 },
  "lines": [ { "description": "Service fee", "amount": 100.00 } ]
}
```

## A database step

1. Add **Write to database** after it, with this SQL:

   ```sql
   INSERT INTO dbo.Invoices (InvoiceNo, CustomerName, GrossAmount) VALUES (@invNo, @custName, @gross)
   ```

2. Under **Parameters**, choose **Suggest mappings**, then a connection and a model, then **Suggest**.
3. The suggestions start unticked, because this step writes data. Check each one, and look closely at net and gross. Tick the right ones and add them. Expected:

   ```
   invNo = invoice.number
   custName = customer.name
   gross = totals.gross
   ```

## A CSV file

1. Add **Generate CSV** with the list `lines`.
2. Under **Columns**, choose **Suggest mappings** and paste the receiver's header line: `Text;Amount EUR;Cost centre`.
3. `Cost centre` has no match in the data. Choose a field for it or **Leave out**; the columns can't be added before that.

A test run simulates Write to database, so it doesn't show a wrong pair there.
