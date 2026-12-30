# Sample: ERP connector settings (ADR 0096)

Example settings for each system. Addresses and names are synthetic, and none of these was tried against a live ERP: check the path and field names in your system's own API documentation.

First, an administrator adds an API connection (Configuration, Connections, New connection, HTTP API) with a login that can only read, tests it, and switches on **Allow workflows to read records on a schedule**.

| | Dynamics 365 Business Central | SAP S/4HANA | Oracle NetSuite | Another system |
|---|---|---|---|---|
| Base address | `https://api.businesscentral.dynamics.com/v2.0/<tenant>/production/api/v2.0` | `https://sap.bank.example/sap/opu/odata/sap` | `https://<account>.suitetalk.api.netsuite.com` | `https://erp.bank.example/api` |
| Credentials | OAuth 2.0 client credentials | Basic, or OAuth | OAuth 2.0 with a certificate, scope `rest_webservices` | as the system asks |
| Path | `/companies(<id>)/salesInvoices` | `/API_BILLING_DOCUMENT_SRV/A_BillingDocument` | `/services/rest/record/v1/invoice` | `/invoices` |
| Filter | `status eq 'Open' and postingDate ge {{today-7}}` | `CreationDate ge datetime'{{today-7}}T00:00:00'` | `dateCreated ON_OR_AFTER "{{today-7 \| M/d/yyyy}}"` | (in the query lines) |
| More query values | `$expand = salesInvoiceLines` | `sap-client = 100` and `$format = json` | | `since = {{today-7}}` |
| Key fields | `id` | `BillingDocument` | always `id` | `id` |

Each new record starts a run with:

```json
{ "record": { "id": "…", "number": "INV-1001", "customerName": "Synthetic Customer Ltd", "salesInvoiceLines": [ { "description": "Service", "quantity": 1 } ] } }
```

Use `record.…` in the next steps, or a **Map fields** step to give the values the names your template expects. For a Test run, paste a record like this one.
