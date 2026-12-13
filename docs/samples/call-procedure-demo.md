# Sample: account summary from a stored procedure (Call stored procedure step)

A system submits only an account number. The workflow calls a stored procedure to read the account's details, makes an "Account summary" PDF from them, calls a second procedure to record that the letter was produced, and archives the PDF. Synthetic data only; the database, procedure and account names are invented. Uses the Call stored procedure step ([ADR 0039](../adr/0039-call-stored-procedure-step.md)).

Loader: [tools/samples/load-call-procedure-demo.ps1](../../tools/samples/load-call-procedure-demo.ps1). Template: [tests/fixtures/call-procedure](../../tests/fixtures/call-procedure).

## The workflow

```
API submission ─ Call stored procedure ── found ─ Generate PDF ─ Call stored procedure ── done ─ Archive
  { account,      "Get account summary"            "Account     "Record the letter"
    letter }      reads: bank.GetAccountSummary     summary"     changes: bank.RecordLetterSent
                  └─ not-found: the run ends here (no PDF, nothing recorded)
```

| Step | Setting | Value |
|---|---|---|
| Get account summary | Connection | `sample-bank` |
| | Procedure | `bank.GetAccountSummary` |
| | What it does | Only reads data |
| | Parameters | `accountNo = account.number` |
| | Result name | `summary` (one row becomes the object `summary`) |
| Account summary PDF | Template | Account summary (procedure demo), latest published |
| Record the letter | Connection | `sample-bank` |
| | Procedure | `bank.RecordLetterSent` |
| | What it does | Changes data |
| | Parameters | `accountNo = account.number` and `letterType = letter.type` (one per line) |
| Archive | Folder | `account-summaries/{{account.number}}` |

The template binds the procedure's columns as `{{summary.holder_name}}`, `{{summary.balance|money}}`, `{{summary.opened_on|date}}` and so on.

The submitted data:

```json
{ "account": { "number": "ACC-1001" }, "letter": { "type": "Year-end summary 2026" } }
```

## What the loader does

1. On the SQL Server named by `-Server` (default `localhost`; it must allow SQL logins), it creates or updates the database `VersoSample_Bank` with:
   - `bank.accounts`, three synthetic accounts (`ACC-1001`, `ACC-1002`, `ACC-1003`);
   - `bank.letter_log`;
   - the procedures `bank.GetAccountSummary @accountNo` and `bank.RecordLetterSent @accountNo, @letterType`;
   - a login `verso_sp_demo` with **EXECUTE on those two procedures and nothing else** (no rights on the tables; the procedures reach them through ownership chaining).
2. It creates (or, on a later run, updates) the Database connection `sample-bank`, with "Allow workflows to call stored procedures" and "Allow workflows to change data" both switched on. "Allow workflows to change data" is needed because `RecordLetterSent` changes data. The login's password is new on every run; it is sent once to the API, which stores it encrypted, and is never printed.
3. It publishes the template and the workflow.
4. It submits `-AccountNo` (default `ACC-1001`) as `dev.operator`, waits for the run, and shows its steps and the `bank.letter_log` rows for that account.

```powershell
powershell -ExecutionPolicy Bypass -File tools/samples/load-call-procedure-demo.ps1
powershell -ExecutionPolicy Bypass -File tools/samples/load-call-procedure-demo.ps1 -AccountNo ACC-9999   # takes "Not found"
```

Before you run it:

- The API and Worker must be this branch's build, with the `DatabaseConnectionAllowProcedures` migration applied.
- A master key (`Secrets:MasterKey`) must be set, or the API refuses to store the password.
- `(localdb)\...` is not accepted as a connection's server name, so use a real instance such as `localhost` or `localhost\SQLEXPRESS`.

## What you should see

- **`ACC-1001`:** every step Succeeded. Get account summary leaves by `found` and Record the letter by `done`, and `bank.letter_log` has one row. The PDF shows the holder, account type, balance, opening date, branch and status, all of them read from the procedure; the submitted data held only the account number.
- **`ACC-9999`:** Get account summary leaves by `not-found`. Because that output is not connected, the run ends there: the PDF, Record the letter and Archive steps are Skipped, and nothing is recorded.
- **Run history:** only counts, column names, the time, the connection key and the procedure's name, never the values. Each call to `RecordLetterSent` adds an audit entry `StoredProcedureExecuted`.

## Things to know

- **"Only reads data" is rolled back.** The call runs in a transaction that is always rolled back. A procedure that wrote something by mistake would leave nothing behind inside the database, but the rollback can't undo what a procedure does outside it. Grant EXECUTE only on procedures that really only read.
- **"Changes data" is never retried or repeated.** If a run fails with `procedure.outcome_unknown` or "the outcome is unknown", check `bank.letter_log` before retrying. `RecordLetterSent` is idempotent (`WHERE NOT EXISTS`), so a retry after a call that did go through adds nothing.
- **Change the switches to see the refusals.** With "Allow workflows to call stored procedures" off, both calls fail with `db.procedures_not_allowed`. With "Allow workflows to change data" off, Record the letter fails with `db.writes_not_allowed`.
- **Names are checked.** Names like `sp_executesql`, `xp_cmdshell` or `sys.*` are refused in the designer and again in the Worker.
- **Cleaning up.** Remove the sample from the SQL Server with `DROP DATABASE VersoSample_Bank; DROP LOGIN verso_sp_demo;`, and switch off or delete the `sample-bank` connection in Configuration, Connections.
