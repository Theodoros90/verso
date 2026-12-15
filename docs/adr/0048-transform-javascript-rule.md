# ADR 0048: A "Run JavaScript" rule in the Transform data step (Jint, in the Worker only)

- Status: accepted and implemented (2026-12-15); awaiting acceptance.
- Requested by the product owner on 2026-12-15: "add a conditional value rule to Transform data, we should handle any logic, maybe with JavaScript?". Three options were offered the same day: a structured "Choose a value" rule (recommended, no package), a formula language written in Verso (no package), or JavaScript run by Jint. The owner chose **JavaScript (Jint)**, which approves the package and the exception to the safety rule below.
- New package: **Jint 4.18.2** (BSD-2-Clause; Acornima 1.9.1, BSD-3-Clause, comes with it), in the new Worker-only project `Verso.Scripting`. Needs the bank's licence review like every package.
- No new endpoint, no endpoint change, no migration. The OpenAPI snapshot is unchanged (step settings are served as JSON schema text).
- Deviation from a CLAUDE.md safety rule, approved by the owner's choice: "Don't execute arbitrary user-authored code (… no `eval`, scripting engines …)". The rule now has a fourth exception: the JavaScript of a Transform data "Run JavaScript" rule, run by the Worker in the sandbox described below. ADR 0019 / 0020 / 0039 remain the only exceptions for SQL.

## Context

Transform data (M6 onward) is an ordered list of rules from a fixed set of operations: copy, build text, the four sums, round, trim, upper / lower case, date format, fallback and remove. The prototype's step took a JSONata or JavaScript expression; Verso left that out because it never ran author-written code.

Authors now need values that depend on other values: a risk band from an amount, a label from a code, text that depends on the customer type. Today that takes a Switch or If / else with a Map fields step on each path, joined again before the document. That is clumsy for one value, and impossible for a code list of twenty entries.

## Decision

### 1. A new operation, `script` ("Run JavaScript")

A rule `{ target, operation: "script", script }` runs `script` as the **body of a function of `data`** and writes the value it returns to `target`, like any rule. The rule sees what the rules above it wrote. Its own changes to `data` are not kept: it gets a copy, and only the returned value is written.

```js
const bands = { SAV: 'Savings', CUR: 'Current' };
if (data.totals.gross > 10000 && data.customer.vip) return 'Premium';
return bands[data.account.type] ?? 'Standard';
```

The value may be any JSON value: text, number, true / false, null, a list or an object. A script that returns nothing (`undefined`, a function) fails the rule.

### 2. The sandbox (`Verso.Scripting.JintScriptRunner`)

- **The Worker only.** `IScriptRunner` is in `Verso.Application`; its only implementation is in `Verso.Scripting`, referenced by `Verso.Worker` alone (as `Verso.Sftp`). The API neither references Jint nor registers a runner. A test checks both. When the API meets a script rule, it fails it (`transform.script_unavailable`), but nothing in the API runs Transform data.
- **A new engine for every rule run.** Nothing is shared between rules, runs or workflows (no globals carried over).
- **Nothing but the data.** No CLR interop (`AllowClr` is never called; the only host value is the data as a JSON string), so no .NET types, files, network, processes, environment or reflection. No `require`, modules, `fetch`, timers or `console`. `eval` and `new Function` are switched off (`DisableStringCompilation`). Strict mode.
- **Plain values across the boundary.** The data goes in as JSON text and is parsed inside the engine; the result comes out through `JSON.stringify` and is parsed by Verso. No engine object reaches the run data.
- **Limits** (`ScriptLimits`): a script of at most 10,000 characters; 2 seconds of wall-clock time per rule (Jint's timeout plus a cancellation token across both calls); 32 MB of allocations; call depth 100; arrays of at most 100,000 items; a returned value of at most 256 KB as JSON. Over a limit, the rule fails.
- **Invariant culture, UTC time zone**, so a script reads numbers and dates the same on every server.

### 3. Failures are data problems, and messages never echo values

A rule that fails takes the step's `failed` port, like every other Transform data rule: unconnected, the run ends Rejected `data.untransformable`. Codes: `transform.script_empty`, `script_too_long`, `script_syntax`, `script_error`, `script_no_value`, `script_result_too_large`, `script_timeout`, `script_memory`, `script_recursion` and `script_unavailable`.

A message names the kind of error and the author's line number, never the error's text: "Rule 2: the script stopped with a TypeError at line 3. (Run JavaScript)". A script can put data into an error (`throw new Error(data.iban)`); that text is never shown, stored, logged or audited.

### 4. Design time

The designer shows a code box for the script (monospace, count of characters) only on a Run JavaScript rule, and hides A, B and Text there (`x-showWhen` gains `notEquals` and works inside list rows). Publishing checks that the script is there and within 10,000 characters. **It does not check the syntax**: the parser is in the Worker only. A syntax error shows on the first run; the designer's Test run (ADR 0047) runs scripts for real, so an author tries the script there.

### 5. Audit and resume

The publish audit gains `scripts`: for each script rule its step id, rule number, target and **the script text**, so a reviewer can read every script a published version runs. Values are never recorded.

A resumed run rebuilds the data by running the rules again, as before (`transform.restore` if that now fails). A script that reads the clock or `Math.random` can give another value on resume; authors should keep scripts deterministic.

## Consequences

- Any logic an author can write in JavaScript can now shape the data a document prints, without a Switch per value.
- Verso now runs author-written code. The protection is the sandbox and its limits, the Worker-only placement, and the publish audit showing every script. Only workflow authors (WorkflowAuthoring) can write one, and only a publisher can make it run outside a test.
- A new package (Jint) is in the Worker and must be kept up to date. A Jint vulnerability is a sandbox escape risk.

## Limitations and open questions

- No syntax check before the first run (the API has no parser); Test run is the way to try a script.
- The memory limit counts allocations on the Worker thread (Jint's `LimitMemory`), not a hard process quota. A script can still use up to 2 s of one Worker thread per rule, and up to 100 rules per step.
- No shared helper library or reusable functions across rules or workflows; each rule is self-contained. (Superseded by ADR 0051: administrators keep shared functions every rule can call, frozen on a workflow version when it is published.)
- Map fields, Switch, If / else and Validate do not run scripts. Only Transform data does.
- The bank's security review should accept the sandbox (an in-process interpreter, not an isolated process). If it does not, the fallback is the structured "Choose a value" rule offered on 2026-12-15.
