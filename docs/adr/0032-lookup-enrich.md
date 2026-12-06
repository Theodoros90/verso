# ADR 0032: Lookup / enrich data looks records up for real (database table or API)

- Status: accepted (implemented 2026-12-04, awaiting acceptance).
- Requested by the product owner on 2026-12-04 ("fix Making Lookup"), who chose that the author picks, per step, a database table or an API. It reuses two approved integrations and adds none: reading rows with a read-only SELECT through a Database connection ([ADR 0019](0019-query-database-step.md)) and one GET through an API connection ([ADR 0021](0021-fetch-from-api-step.md)). No new package, no migration, no endpoint change.
- Design: docs/superpowers/specs/2026-12-04-lookup-enrich-design.md. CLAUDE.md is amended in the same change (the simulated-steps list and the approved-integrations list).

## Context

Lookup / enrich data has been a simulated step since 2026-11-13: it names a connection and a key and always takes `found` without reading anything. Query database and Fetch from API can do the same job, but the first asks the author to type SQL and the second to name a result at the top level. The common case, "find the record with this key and add it here", should not need SQL.

## Decision

1. **Source.** A new setting `source`: `none` ("None (simulated)", the default), `database` ("Database table") or `api` ("API"). A step without `source` (every workflow saved before this change, all published versions) is `none` and behaves exactly as before. The designer shows only the chosen source's settings (`x-showWhen`).
2. **Database.** Settings `databaseConnection` (a Database connection key, dropdown), `table` (`name` or `schema.name`), `matchColumn`, `columns` (1..50 names, by commas or lines). Names are letters, digits and `_`, not starting with a digit, at most 128 each; they are written **unquoted**. Verso writes `SELECT <columns> FROM <table> WHERE <matchColumn> = @key` and runs it through the ADR 0019 query service (SqlGuard, transaction always rolled back, read-only where the database has it), with the key as the parameter `@key`, at most **2 rows** and a 15 s limit. The connection's login must itself be read-only, as for Query database.
3. **API.** Settings `apiConnection` (an API connection key, dropdown) and `path` (a template with `{{data.path}}` pieces, checked and URL-encoded as Fetch from API's). One GET through the ADR 0021 fetch service, no query values, at most 64 KB and 15 s.
4. **Key.** The value at `key` must be text, a number or true/false. Missing or null: `lookup.key_missing`; a list or group: `lookup.key_invalid`. Nothing is sent.
5. **Outcomes.** One row (or an answer) is stored at `destination`, a dotted path (objects on the way are created; a value in the way is replaced, as Map fields does), output `found`. No row, a 404, an empty answer or JSON null: output `missing` when it is connected (data unchanged); otherwise **If no match** decides: `continue` sets `destination` to null and takes `found`; `fail` takes `missing`, and the run ends **Rejected `data.lookup_not_found`**. Two rows (`lookup.not_unique`), a key problem, or a path the data can't fill: output `failed`; unconnected, the run ends **Rejected `data.lookup_invalid`**. Connection, SQL and HTTP failures fail or retry the run exactly as Query database and Fetch from API (retries only for timeouts, unreachable, 5xx and 429 on the API side).
6. **Result and history.** The step result is `{ source, matched, rows, columns, durationMs, connection }` (database) or `{ source, matched, status, durationMs, responseBytes, connection }` (API), or `{ issues }` on `failed`: never the key, a row value, the path or the answer.
7. **Resume.** The record is not stored, so a resumed run (after an Approval, a retry, a restart) looks it up again; a step that matched nothing and continued only empties its field again. A record that is gone or a lookup that fails now ends the run Failed `lookup.restore` (retryable when the failure was), the step staying Succeeded, as `query.restore` and `fetch.restore`.
8. **Audit.** `WorkflowPublished` carries `lookups: [ { nodeId, source, connection, sql } | { nodeId, source, connection, path } ]` for steps with a source; never the key's data path.
9. **Design-time checks** (`config.invalid`): the chosen source's connection, table, match column, columns or path; a name that is one of SqlGuard's command words (such as `Open`, `Lock`, `Set`), which the guard would refuse unquoted, is reported at publish; names and the path are trimmed both when checked and when run. A simulated step still needs its connection name. The designer shows a step saved without `source` as None (simulated) (the schema's `default`).
10. **Loops and parallel paths.** Inside a For each loop or a Parallel branches path, an unconnected `failed` or `missing` ends the run Rejected exactly as on the main path; a connected one continues down it.

## Consequences

- **Unquoted names.** Mixed-case PostgreSQL or Oracle names created with quotes, and columns named like SQL keywords (`Order`, `Group`), cannot be looked up: use Query database for those.
- **The record can change between a run and its resume**: later steps then see the newer record, as with Query database and Fetch from API.
- **Only fake-database and fake-API tests** cover the step; SQL Server is the only provider verifiable live.
- Deduplicate stays simulated.
