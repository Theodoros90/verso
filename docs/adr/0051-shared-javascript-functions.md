# ADR 0051: Shared JavaScript functions for Run JavaScript rules, frozen when a workflow is published

- Status: accepted and implemented (2026-12-15); awaiting acceptance. Decision 1 ("one library, not a list") superseded by [ADR 0054](0054-javascript-function-files.md) on 2026-12-19: the functions are now several named files, still one revision.
- Requested by the product owner on 2026-12-15: "need global javascript functions". No questions asked (the owner prefers building to design Q&A); the design follows the owner's choices for ADR 0049 and ADR 0050 the same day (an administrator setting in the Configuration drawer, frozen when a version is published, with a one-click republish). The owner can change any decision below at acceptance.
- New package: none (Jint, ADR 0048, already runs the rules). New endpoints: `GET` / `PUT /api/v1/script-library`, `POST /api/v1/script-library/republish`. Migration `ScriptLibrary`.
- Extends the ADR 0048 exception to "no author-written code": the shared functions are JavaScript an **administrator** writes, run only as part of a Run JavaScript rule, in the same sandbox and limits.

## Context

ADR 0048 gave Transform data a Run JavaScript rule, each rule self-contained ("No shared helper library", ADR 0048, Limitations). Authors then copy the same code (a risk band, a code-to-label table, an IBAN check) into every rule and every workflow, and a fix has to be made everywhere.

## Decision

1. **One library**, not a list of named functions: `workflows.ScriptLibrary` (one row, id 1) holds JavaScript text of at most 50,000 characters and a revision number (1, 2, 3… one per save). Its top-level declarations (`function riskBand(amount) { … }`, `const BANDS = { … }`) are what rules can call. One text keeps it simple: no per-function names to validate, rename or delete, and functions can share constants and call each other.
2. **Run with every rule, in the rule's engine.** The Worker's runner executes the library, then the rule, in the same fresh Jint engine (ADR 0048 §2): same strict mode, no .NET access, no `eval` / `new Function`, and the rule's limits (2 s, 32 MB, call depth 100) cover both. Nothing carries over between rules (a counter in the library starts again each rule).
3. **Frozen at publish.** Publishing a workflow whose definition has at least one Run JavaScript rule copies `{ revision, script }` onto `WorkflowVersion.Scripts`; a version without such a rule, and every version published before, has none. Runs of a published version use its copy; a test run (ADR 0047) uses the current text. Published versions stay immutable: a change to the library never changes what a published version does. `Scripts` is not part of `ContentHash`, like `Formats` (ADR 0049).
4. **Republish.** The tab counts the workflows whose latest published version has a Run JavaScript rule and froze another revision (or none), and an administrator can publish them all again with the current text (`POST /api/v1/script-library/republish`): each becomes the next version number with the same definition, content hash and formats; drafts are untouched; new runs use the new version. Each is audited as `WorkflowPublished` with the revision.
5. **Administrators only** save or republish (Administration policy); every signed-in role reads. A save names the revision it replaces; another revision (someone saved first) is 409 `script_library.changed`, so an edit is never silently lost. Saving the same text again does nothing.
6. **Audit with the code.** `ScriptLibraryChanged` records the old and new text with the revision and SHA-256 (code an administrator wrote, never run data), so a reviewer can read every revision a published version may have frozen. The publish audit records `scriptLibrary { revision, sha256 }`.
7. **Errors say where, never what.** A failure inside the library reads "the script stopped with a TypeError at line 9 of the shared functions"; a syntax error in it is `transform.script_library_syntax` ("the shared functions have a syntax error at line 2"); a library over the limit `transform.script_library_too_long`. As in ADR 0048, an error's own text (which can hold data) is never shown, stored or logged. Like every rule failure, it takes the step's `failed` port (unconnected: Rejected `data.untransformable`).
8. **Configuration drawer, JavaScript functions tab**: a code box with a character count and the declared functions, the revision and who saved it, the count of workflows on another revision with "Publish N workflows with these functions" (after a confirmation), Save for administrators, read-only for everyone else. Under a Run JavaScript rule the workflow designer lists the functions it can call.

## Consequences

- A fix to a shared function reaches every workflow by one save and one republish, with a new version per workflow (visible in its history and audit).
- A syntax error in the library fails every Run JavaScript rule of the versions that froze it. The API has no JavaScript parser (Jint is Worker-only, ADR 0048), so nothing checks the text when it is saved; a Test run in the designer uses the current text and shows the error before anything is published or republished.
- The library runs once per rule, so a large library with heavy top-level code adds to every rule's 2 seconds.
- The workflows schema denies DELETE, so the row is never removed; an empty text means no functions.

## Limitations and open questions

- No syntax check on save (see above). A check would need the parser in the API, which ADR 0048 keeps out.
- No per-workflow choice of revision: a republish moves every outdated workflow at once (the owner can still publish workflows one by one instead).
- Export / import (ADR 0010) does not carry the library; it has to be set in each environment, and imported workflows freeze that environment's text when published there.
- Only Transform data's Run JavaScript rules can call the functions (Map fields, Switch, If / else and Validate run no scripts, ADR 0048).
