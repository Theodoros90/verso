# ADR 0096: ERP connector (read new records of an ERP system on a schedule)

- Status: implemented and accepted by the owner (2026-12-30).
- Requested by the product owner on 2026-12-30 ("Implement ERP Connector"). It ends the deferral of 2026-12-06. Decided by the owner the same day: **all four kinds of system** (Dynamics 365, SAP S/4HANA, Oracle NetSuite, another ERP with a REST API), which approves scheduled read-only GET requests to them, and **a switch on the API connection, off by default**. The other design calls below are mine and open to correction.
- Builds on [ADR 0017](0017-api-connections.md) (API connections), [ADR 0021](0021-fetch-api-step.md) (one guarded GET), [ADR 0025](0025-database-query-input.md) (a scheduled read, one run per new record) and [ADR 0095](0095-several-inputs-of-one-kind.md) (several inputs of a kind).
- New package: none. New endpoint: none. Migration: `ErpConnector`. Contract change: point 8.

## Context

`erp-connector` was the last step in the palette that could not be added: it only described an ERP. All four kinds of system can list records as JSON over https, so a connector for each vendor isn't needed. What differs is how the list is asked for, where it is in the answer, and how the caller signs in.

## Decision

1. **The step reads, and only reads.** At the times of its cron schedule the Worker sends one GET for a list of records through the step's API connection, and starts one run for each record that has none yet. Nothing in the ERP is changed or marked. Without a connection the step stays simulated, as every step saved before is.

2. **What each system needs.**

   | System | Verso adds | The list is at | Key |
   |---|---|---|---|
   | Dynamics 365, SAP S/4HANA (OData) | `$filter` from Filter, `$top=200` | `value`, `d.results` or `d` | Key fields |
   | Oracle NetSuite (SuiteTalk REST) | `q` from Filter, `limit=1000` | `items`, ids only | always `id` |
   | Another system | nothing | Where the list is (empty: the answer itself) | Key fields |

   NetSuite's list has only ids, so each **new** record is read with one more GET. Up to 15 extra query lines (`name = value`) cover the rest, such as `sap-client`, `$expand` or another system's own filter. Next pages are not followed.

3. **Dates in Filter and query lines:** `{{today}}`, `{{today-7}}`, `{{today-7 | M/d/yyyy}}` (five forms), in the step's time zone. There is no run data yet, so nothing else can be put in.

4. **One record, one run.** Run key `erp:` and 32 hex digits of a SHA-256 over the connection, path, key fields and key values. One to five key fields, because some SAP records need several. A record that changes later does not run again. The run is started by `verso.erp-connector`.

5. **Run data:** `{ "record": { … } }`. Left out: OData annotations, `__metadata`, `__deferred` and NetSuite's `links`. SAP's `/Date(…)/` becomes an ISO date and an expanded `{ results: […] }` a plain list. Numbers keep their digits. Another system's record is taken as it is.

6. **Schedule and limits** as in ADR 0025: checked every 15 seconds, one Worker per step (`ingestion.ErpWatches`), a time missed by more than five minutes is skipped. At most 100 runs per poll, 4 MB per answer, 60 seconds per request. A poll starts no more records after half its lease (`ErpInput:Lease`, 10 minutes); the rest wait for the next time.

7. **The switch.** API connections get **Allow workflows to read records on a schedule** (`allowReading`), off by default and for every existing connection, audited `ApiConnectionReadingChanged`. Without it a poll fails with `api.reading_not_allowed` before the secret is decrypted. Fetch from API steps are not affected.

8. **Sign-in.** Dynamics 365 and SAP use the existing kinds (OAuth client credentials, basic). NetSuite asks a server for a statement signed with a certificate's key, so API connections get a new kind, **OAuth 2.0 with a certificate** (`OAuthCertificate`): PS256, `kid` = the new field `certificateId`, five minutes. The RSA key (3072 bits or more, PEM without a password) is write-only and encrypted like every secret. Every user of API connections can use this kind. One access token serves all requests of one poll and is kept in memory only.
   Contract: `ApiConnection` and its request gain `certificateId` and `allowReading`, `ApiConnectionOption` gains `allowsReading`.

9. **When something is wrong.** A failed poll is retried after `ErpInput:RetryInterval` (5 minutes) or at the next scheduled time, whichever is first, and audited `ErpPollFailed` once per outage. Own codes: `erpinput.path_not_found`, `erpinput.list_not_found`, `erpinput.key_fields_missing` (no record has them), `erpinput.workflow_unavailable`, `erpinput.run_not_started`, `erpinput.poll_failed`; otherwise the `api.*` codes. A single record is skipped, and audited by count and reason, when its key can't be used (`record.key_unusable`), it was deleted meanwhile (`record.not_found`) or it can't be run data (`record.value_unsupported`).

10. **What is recorded.** `ErpRecordsReceived` and `ErpRecordsSkipped` hold counts only, never a key or value. Publishing records `erpPolls`: system, connection, path, filter, query, key fields and schedule.

11. **Test runs** use the JSON the author types, as for every input. The ERP is not asked.

## Alternatives

- **One connector per vendor, with its SDK:** four packages to approve and maintain for what one GET does.
- **The ERP posts to Verso:** already possible with an API submission step. Many ERPs can't, or not without work on their side.
- **Remembering the last change time:** needs a dependable change field per record type and a stored position. The run key makes overlapping filters harmless, so a filter like "the last 7 days" is enough.

## Consequences

- **The ERP login is the protection.** Whoever can publish a workflow can read whatever that login can read. Give it read access to the needed record types only.
- **The filter must return records that may still need a run.** If it keeps returning more than 200 records (1,000 from NetSuite), later ones may never be seen. `ingestion.ErpWatches.LastTruncated` shows it.
- A NetSuite record that can never be read (for example over 4 MB) stops each poll at that record, and the records after it wait. Exclude it in the filter.
- Run data holds ERP records and is kept like any other run data.

## Checked and not checked

**Nothing was tried against a real ERP.** All tests use synthetic answers; the signed statement is verified with a synthetic key.

- Found in the vendors' documentation: NetSuite's token address, form fields, PS256 and `kid`, list form, `q` and `limit`; Business Central's `value` list and `$filter`; OData v2's `d.results`, `__metadata`, `__deferred` and dates.
- Not confirmed there: NetSuite's `expandSubResources` with these records, whether the date form in `q` follows account preferences, and whether `scope` in the signed statement must be a list (its text and its example differ; Verso sends a list). For Business Central `$top`; for Finance and Operations everything specific to it, such as `cross-company`; for SAP the behaviour of each gateway service.

## Not built

Writing to an ERP (Deliver via API and Call SOAP service exist for that), SOAP or IDoc sources, following next pages, running a record again when it changes, and a "Test query" button in the designer.
