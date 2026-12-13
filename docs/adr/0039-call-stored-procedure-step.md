# ADR 0039: Call stored procedure step

- Status: accepted and implemented (2026-12-13); awaiting acceptance. Owner decisions the same day are below.
- Requested by the product owner on 2026-12-12: fetch values for a document by calling a stored procedure, not only with a SELECT.
- Approved by the owner on 2026-12-13 as a new external integration (CLAUDE.md, "External integrations stay simulated until explicitly approved"). No new package. One migration, for a switch on Database connections.

## Context

Query database (ADR 0019) runs one SELECT that a workflow author types, and Write to database (ADR 0020) runs one INSERT, UPDATE or DELETE. Both refuse `EXEC`, `EXECUTE` and `CALL` anywhere in the text (`SqlGuard.ForbiddenWords`), so a stored procedure can't be called. Many bank systems expose their data only through procedures, such as `GetAccountSummary @accountNo`. Their tables aren't readable directly, and the procedure is the supported interface.

A procedure differs from the SQL those steps run in three ways:

- **Its body is hidden from Verso.** SqlGuard checks the text it is given. A procedure call has no text to check: the procedure can read, write, call other procedures or run dynamic SQL.
- **It runs with its owner's rights.** In SQL Server, EXECUTE on a procedure lets the caller use the tables it touches through ownership chaining, even without SELECT or UPDATE on those tables. Oracle definer's-rights and MySQL `SQL SECURITY DEFINER` procedures behave the same way. So the protection ADR 0019 relies on, a read-only login, no longer limits what the call can do. What limits it is **which procedures the login may execute**.
- **The databases differ.** SQL Server and MySQL / MariaDB procedures return result sets directly. PostgreSQL procedures (`CALL`) can't return a result set: rows come from a set-returning function instead. Oracle procedures return rows through a `SYS_REFCURSOR` output parameter, or through implicit results (12c and later).

The obvious shortcut, allowing `EXEC` in the Query database text, is rejected. The author would type SQL again, and `EXEC` can run text (`EXEC('...')`, `sp_executesql`), which is the very thing the guard exists to stop.

## Decision

1. **A new step, `call-procedure` ("Call stored procedure", category `process`).**
   - Input `in`. Outputs `found` and `not-found` (optional to connect) for a procedure that reads, `done` for one that changes data, and `failed` (optional to connect).
   - Settings:
     - `connection`: an active Database connection, from the existing dropdown;
     - `procedure`: the procedure's name, `name` or `schema.name`;
     - `effect`: `reads` ("Only reads data") or `changes` ("Changes data");
     - `parameters`: lines `name = data.path`, the same format and parser as Query database;
     - `resultName`, `maxRows` (1..100, default 1) and `timeoutSeconds` (1..60, default 15), as in Query database.
   - The step sends **no SQL text**. The Worker calls the procedure by name as a stored-procedure command (`CommandType.StoredProcedure`). The name is checked against a pattern that leaves nothing to quote, and values are bound as driver parameters, never concatenated.

2. **The procedure name.**
   - It must match one or two parts of letters, digits and `_`, each up to 128 characters, not starting with a digit. Three- and four-part names (another database, a linked server) are refused: `procedure.bad_name`.
   - Refused, because they run text or change the server: the system schemas (`sys`, `INFORMATION_SCHEMA`, and for MySQL also `mysql` and `performance_schema`) and names starting with `sp_` or `xp_`. This covers `sp_executesql`, which would run any SQL passed as a parameter, and `xp_cmdshell`. Code: `procedure.system_not_allowed`.
   - This list is defence in depth, as SqlGuard is. A bank procedure that builds and runs SQL from its own parameters is the bank's to review.
   - The name is checked at design time (validator and publish) and again at run time, before any connection is opened.

3. **A new "Allow stored procedures" switch on each Database connection.**
   - It is off by default, only administrators change it, and a change is audited as `DatabaseConnectionProceduresChanged`. Migration `DatabaseConnectionAllowProcedures`.
   - With the switch off, the call is refused with `db.procedures_not_allowed` in the Worker, before the password is decrypted.
   - A `changes` procedure also needs "Allow writes" (ADR 0020) on: `db.writes_not_allowed`.
   - Why a switch, when Query database has none: a procedure carries its owner's rights (Context), so the login's own grants no longer describe what a call can do. The administrator who turns the switch on accepts that, for that connection.
   - The protection is the login: grant it EXECUTE only on the procedures the workflows need, and only on procedures known to read when the step says `reads`. `docs/setup.md` will show how, per provider.

4. **`reads`: behaves like Query database.**
   - The call runs inside a transaction that is always rolled back, read-only where the database has one (ADR 0019, point 4).
   - Only the **first result set** is read, with the same row cap, 256 KB cap and cancel-on-cap. Any further result sets are not read.
   - The rows are merged at `resultName`: one row becomes an object, several an array, none takes `not-found`.
   - Retries follow ADR 0019 point 8. A resumed run calls the procedure again (`procedure.restore` if that fails), like a resumed query.
   - Be honest about what this is: the rollback undoes what a procedure writes inside the transaction, but not what it does outside it. That includes linked-server calls, sequences, its own autonomous transaction, files, mail and anything else outside the database. `reads` is the author's claim about the procedure, and the login's grants have to make it true.

5. **`changes`: behaves like Write to database.**
   - The call is committed. There is no row cap, because the counts a procedure reports are unreliable (`SET NOCOUNT ON` is the norm).
   - It is **never retried automatically and never repeated**: the step joins `NodeCatalog.ChangesOutsideWorld`, so the ADR 0020 rules apply as they are:
     - a step found Running fails with `procedure.outcome_unknown`;
     - a step that succeeded is not called again on resume;
     - a For each containing one is fingerprinted (`loop.items_changed`).
   - Known and unknown failures follow ADR 0020, point 6.
   - The run data is not changed: any result set is not read, and the step leaves by `done`.
   - Each committed call is audited as `StoredProcedureExecuted`, with the connection key and procedure name, never values.

6. **Parameters.**
   - Input parameters only, bound by name. In SQL Server they are bound as `@name`; for MySQL, MySqlConnector reads the procedure's parameter list itself.
   - Values are text, number or true / false, taken from the run data. A missing, null, object or list value takes `failed`; unconnected, the run ends Rejected with `data.procedure_invalid` and nothing is called.
   - Output parameters and the return value are not read.
   - A procedure parameter left out of the step gets its default, or fails as a known failure when it has none.

7. **Which databases.**
   - **SQL Server**: built and verified against LocalDB.
   - **MySQL / MariaDB**: built and verified structurally only, as the other drivers were in ADR 0019.
   - **PostgreSQL**: not this step. A PostgreSQL procedure can't return rows. Its set-returning functions can already be read with Query database: `SELECT * FROM schema.fn(@x)` passes SqlGuard. The designer explains this for a PostgreSQL connection (`procedure.provider_unsupported`).
   - **Oracle**: not in this version, because reading a ref cursor or an implicit result needs a live server to verify. Code `procedure.provider_unsupported`, a later addendum.

8. **Who sees what.**
   - Publishing audits what will run: `WorkflowPublished` carries `storedProcedures: [{ nodeId, connection, procedure, effect }]`, never values or data paths.
   - The step result holds `rows`, `columns`, `truncated`, `durationMs`, `connection` and `procedure`, never the rows or a value (ADR 0019, point 7).
   - Runs only in the Worker: the API never connects.

## Consequences

- A workflow can read a bank system's data through the procedures that system offers, without reading its tables, and use the values in a document.
- The ADR 0019 guarantee, that a read-only login means a read-only step, doesn't hold for procedures. The guarantee becomes: the call runs only what the login may execute, on a connection an administrator opened for procedures. `reads` adds a rollback, not a proof.
- Authors may call any procedure the login can execute, apart from the system ones. There is no list of approved procedures in Verso, consistent with ADR 0019's decision that workflow authors write their own SQL. An administrator who wants a list keeps it in the database, as the login's EXECUTE grants.
- Only the first result set is read, and output parameters are not.
- No Lookup / enrich source for procedures. An author uses this step and then Map fields.

## Owner decisions (2026-12-13)

1. **Switch, no list.** An administrator switches procedures on per connection; the login's EXECUTE grants are the list.
2. **No data from a `changes` call.** Its result sets are not read and nothing is stored in the step result.
3. **No output parameters.** Output parameters and the return value are not read.
4. **Oracle waits for a live server.** Not answered; the proposal (wait) applies. Oracle and PostgreSQL connections get `procedure.provider_unsupported`.

## Implementation notes

- `StoredProcedureStep` (Application, Executions) holds the effect, the ports and `CheckName`. The validator, the query service and the write service all call `CheckName`; the services call it before opening any connection.
- `DatabaseConnectionResolver.ResolveAsync(key, requireWrites, requireProcedures, ct)` returns `db.procedures_not_allowed` before the writes check and before the password is decrypted.
- `DatabaseQueryRequest` and `DatabaseWriteRequest` gained `Procedure`. The runners set `CommandType.StoredProcedure`; a `reads` call still runs in the always-rolled-back transaction of ADR 0019. A `reads` procedure that returns no result set takes `not-found`. A `changes` call has no row cap (a count of -1 under `SET NOCOUNT ON` is 0).
- Failures are worded for procedures (`DatabaseQueryMessages.ForProcedure`); an unknown outcome keeps the ADR 0020 warning.
- `NodeCatalog.ChangesOutsideWorld(type, config)` is true for a `changes` call, so the ADR 0020 rules apply unchanged: a step found Running fails `procedure.outcome_unknown`, a succeeded call is not repeated, a For each around one is fingerprinted.
- The outputs come from the effect (`found` / `not-found` / `failed`, or `done` / `failed`), in the server (`NodeCatalog.OutputsOf`) and in the designer (`procedurePorts`); changing the effect drops the connections of outputs that go away.
- API: `allowProcedures` on the connection DTO and the save request (null keeps the saved value), `allowsProcedures` on the connection options. OpenAPI snapshot and generated types updated.
- Designer: the connection form has an "Allow workflows to call stored procedures" switch with a confirmation, not shown for PostgreSQL and Oracle (turning the type to one of them turns it off). The API itself does not refuse the switch on those connections; the Worker refuses the call. The connection dropdown marks connections with "procedures off" (and "writes off" for a `changes` call) or "procedures not supported".
- Tests: unit (`CallProcedureNodeTests`), engine with fake databases (`CallProcedureExecutionTests`), the services and SQL Server runners against LocalDB with a login that has EXECUTE only (`DatabaseProcedureTests`), connection API (`DatabaseConnectionApiTests`), frontend (connection form, dropdown, ports). MySQL / MariaDB is not verified against a live server.