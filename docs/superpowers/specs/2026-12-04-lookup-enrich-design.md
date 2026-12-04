# Lookup / enrich data: real lookups (design)

Date: 2026-12-04. Approved by the owner the same day. Becomes ADR 0032.

## Intent

The Lookup / enrich data step is simulated today: nothing is looked up. The owner wants it real. It is the easy version of
Query database and Fetch from API for the common case "find this record by its key and add it to the data", without the
author typing SQL.

## Approaches

- **Author picks Database or API in the step (chosen by the owner).** Reuses both approved integrations; most flexible.
- Database only: smaller, but no API lookups.
- API only: mostly duplicates Fetch from API.

## Design

- New setting `source`: `none` (simulated, the default) | `database` | `api`. Every existing workflow keeps the
  simulated behaviour; published versions are immutable anyway.
- **Database**: `databaseConnection` (Database connection key), `table` (`name` or `schema.name`), `matchColumn`, `columns`
  (comma-separated list), plus the existing `key` (data path) and `destination`. Verso writes
  `SELECT c1, c2 FROM table WHERE matchColumn = @key`. Identifiers must match `^[A-Za-z_][A-Za-z0-9_]{0,127}$` (table may
  have one `schema.` part); they are not quoted. The statement goes through the ADR 0019 read-only query service (SqlGuard,
  rolled-back transaction, time and size caps), max 2 rows so a non-unique key is detected.
- **API**: `apiConnection` (API connection key; separate setting names because the designer shows one dropdown per source) and `path` (template with `{{data.path}}` pieces, as Fetch from API). One GET
  through the ADR 0021 fetch service; limits as Fetch from API's defaults.
- Outcomes: one row / an answer: `found`, the row (object) or JSON answer merged at `destination`. No row, 404, empty or
  null answer: `missing` when connected; otherwise `missing = continue` sets `destination` to null and takes `found`,
  `missing = fail` ends the run Rejected `data.lookup_not_found`. Key missing or not a scalar, or two rows: `failed`
  (unconnected: Rejected `data.lookup_invalid`, nothing sent for a missing key). Connection, SQL and HTTP failures fail or
  retry the run exactly as Query database / Fetch from API do.
- Step result: counts, status and connection key only, never values. Publish audit records connection and table/columns
  or path template (`lookups`).
- Designer: the "Look up in" dropdown shows only the settings of the chosen source (`x-showWhen`).

## Limitations

- Unquoted identifiers: mixed-case PostgreSQL / Oracle names and reserved-word columns do not work.
- Only fake-query and fake-handler tests; SQL Server the only provider verifiable live.

## Not changed

No package, no migration, no endpoint (only node catalog schema; OpenAPI snapshot only if the catalog is part of it).
