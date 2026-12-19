# ADR 0054: Several named files of shared JavaScript functions

- Status: accepted and implemented (2026-12-19); awaiting acceptance.
- Requested by the product owner on 2026-12-19, on the JavaScript functions tab: "should be able to add multiple". Built without questions (the owner prefers building to design Q&A). The owner can change any decision below at acceptance.
- Extends [ADR 0051](0051-shared-javascript-functions.md), which chose "one library, not a list". New package: none. No new endpoint: `GET` / `PUT /api/v1/script-library` now carry `files` instead of `script`. Migration `ScriptLibraryFiles`.

## Context

ADR 0051 kept the shared functions as one text box. Once there are a few groups of functions (risk bands, IBAN checks, code-to-label tables), one long box is hard to read and to change safely. The owner asked to add several.

## Decision

1. **Several named files, all for every rule.** The shared functions are a list of 0..20 files, each a name (1..60 characters, no `'` or control characters, unique ignoring case) and JavaScript. Every Run JavaScript rule can call the functions of all of them. A rule doesn't choose files (that's what a per-workflow choice, like format sets in ADR 0053, would add; nothing asked for it). Together the files hold at most 50,000 characters, the ADR 0051 limit, because they all run before every rule.
2. **Run in order, in the rule's engine.** The Worker runs the files one after the other in their order, then the rule, in the same fresh Jint engine (ADR 0048 / 0051 sandbox and limits). Their top-level declarations are shared like separate `<script>` tags in a page: a later file can use an earlier file's constants and functions, and the same name declared in two files is a syntax error of the second.
3. **Still one revision.** The list is saved as a whole (`PUT { files, revision }`, a file left out is removed) and each save is the next revision of the library, so freezing, the outdated count, republish, the 409 on a stale revision and the audit of ADR 0051 are unchanged. The row keeps the files as JSON (`workflows.ScriptLibrary.Files`). A version frozen from now on holds `{ revision, files: [{ name, script }] }`; one frozen before (`{ revision, script }`) is read as one file named "Shared functions".
4. **Migration.** `ScriptLibraryFiles` adds `Files` and copies the text saved under ADR 0051 into one file "Shared functions" with the same revision, so no workflow becomes outdated. The old `Script` column is kept as it was and no longer read (nothing dropped).
5. **Errors name the file.** "the script stopped with a TypeError at line 3 of the shared functions 'IBAN checks'", `transform.script_library_syntax` "the shared functions 'Broken' have a syntax error at line 1". File names are an administrator's, never run data; as before, an error's own text is never shown.
6. **Audit.** `ScriptLibraryChanged` records the old and new files (names and text) with the SHA-256 of the list; the publish audit's `scriptLibrary` adds the file names: `{ revision, files, sha256 }`.
7. **JavaScript functions tab.** A list of files on the left (name and number of functions) with Add file; on the right the selected file's name, Remove, its code box, its functions and the characters used by all files together. One Save functions saves every file. A refused name is shown next to that file. Read-only for everyone but administrators. The workflow designer lists the functions of every file under a Run JavaScript rule.

## Consequences

- Functions can be grouped and found by file; a change to one file is still a new revision of all of them, and republish works as before.
- Two administrators editing different files at the same time still conflict (409, reload and save again): the list is one revision.
- The order of the files matters only when a file uses another's top-level constants as it runs; a function calling another file's function works in any order.

## Limitations

- No per-workflow or per-rule choice of files.
- No syntax check on save (the parser is in the Worker only, ADR 0051); a Test run tries the files.
- Files can't be reordered in the tab except by removing and adding them again.
- Export / import still doesn't carry the shared functions.
