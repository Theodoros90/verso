# ADR 0052: Shared database commands (a query or stored procedure set up once, used by any workflow)

- Status: accepted and implemented (2026-12-16); awaiting acceptance.
- Requested by the product owner on 2026-12-16: a command in the global configuration "that can make a query call SP". Owner decisions the same day: it is global and can be used in any workflow; it only reads. Everything else below is a design choice the owner can change at acceptance.
- New package: none. New endpoints: `/api/v1/database-commands` (list, create, update, deactivate, activate, republish). Migration `DatabaseCommands`. New workflow step `run-command`.
- Builds on ADR 0019 (Query database), ADR 0039 (Call stored procedure, reads) and ADR 0051 (shared, frozen when published).

## Context

The Query database and Call stored procedure steps hold their SQL or procedure name in each workflow. The same customer lookup is copied into many workflows, every copy has to be corrected by hand, and every workflow author has to know SQL and the database.

## Decision

1. **A command** is kept by an administrator in Configuration, Database commands (`workflows.DatabaseCommands`): a key (`^[a-z][a-z0-9-]{0,47}$`, never changes), a name, an optional description, a Database connection, and either one `SELECT` or the name of one stored procedure, with the most rows to read (1 to 100) and a time limit (1 to 60 s). A query's parameters are the `@names` in its text; a procedure's are typed.
2. **A new step, Run command**, uses one in any workflow: the author picks the command, says which field of the run's data each value comes from, and names the result. The step holds no SQL, procedure name or connection. Outputs `found`, `not-found`, `failed`, as Query database. The existing steps are unchanged.
3. **Reads only.** The Worker runs a command through the same read-only service as the existing steps: `SqlGuard` or the procedure name check (when saved and again before each run), values bound as parameters, a transaction that is always rolled back, the connection's "Allow workflows to call stored procedures" switch, the row, time and size limits. A command never needs, and never uses, "Allow writes". As for the existing steps, the connection's login is the real protection: it should be read-only, and a procedure's effects outside the database are not undone.
4. **Frozen at publish.** Publishing a workflow copies the commands it uses onto `WorkflowVersion.Commands` (by key: revision, connection, kind, text, parameters, limits; not part of `ContentHash`), so editing a command never changes what a published version does. Test runs (ADR 0047) use the current command, and really run it, because it only reads. The connection itself is not frozen: its server, login and switches apply as they are when the run happens.
5. **Republish.** Each command shows how many workflows use it and how many have an older copy; an administrator can publish those again with the current one. Only that command moves on; the definition, formats, shared functions and other commands stay as frozen, and drafts are untouched. A workflow whose step doesn't give exactly the values the command needs now is skipped and named, because every run of it would fail. A new name or description alone makes no copy old.
6. **Deactivated, never deleted.** A deactivated command is not offered and can't be published (`command.inactive`); versions already published keep running it. To stop it at once, deactivate the connection.
7. **Administrators only** change commands; every signed-in role reads them, SQL text included, as they can read it in workflow definitions. A save names the revision it replaces (409 `database_command.changed`).
8. **Failures** follow Query database: a value that is missing, a list or a group takes `failed` (unconnected: Rejected `data.command_invalid`, the database is not called); a database failure fails the run or is retried. Rows are never stored, so a resumed run runs the command again (`command.restore` when that fails).
9. **Audit.** `DatabaseCommandCreated` / `DatabaseCommandChanged` (old and new content), `DatabaseCommandDeactivated` / `DatabaseCommandActivated`, `DatabaseCommandWorkflowsRepublished`; a publish records `databaseCommands` (key, revision, connection, kind, text). Never a value or a data path. The step result holds the command's key and revision, the connection key, counts and column names; never a value or the SQL.

## Consequences

- A correction reaches every workflow with one save and one republish.
- Workflow authors can use a query without writing SQL; the Query database step remains for one-off queries.
- If an administrator adds a parameter, each workflow's author has to fill it in before that workflow can move to the new revision.

## Limitations

- No INSERT, UPDATE, DELETE or procedure that changes data (owner decision). Those stay in the Write to database and Call stored procedure steps.
- Stored procedures on SQL Server and MySQL / MariaDB only, without output parameters, first result only (ADR 0039). Every parameter listed for a command has to be given; leave one out of the list to use the procedure's default.
- No button to try a command in Configuration: use Test run in a workflow.
- Commands are used by the Run command step only, not by triggers, templates or JavaScript rules.
- Export / import (ADR 0010) does not carry commands. An imported workflow stays a draft and can be published once commands with the same keys exist in that environment.
