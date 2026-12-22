# ADR 0061: For each "After all items" output, and a pack of the whole run

- Status: accepted and implemented (2026-12-21), awaiting acceptance. Owner request the same day ("the application can handle zip, for example generate multiple PDFs and send it to the zip folder"; then, offered three options, "go ahead with the done port for For each").
- New package: none. Migration: none. Endpoint change: none (ports and settings come from the node catalog; the OpenAPI snapshot is unchanged).

## Context

Assemble document pack (ADR 0035) packs the documents of the current loop item, and Folder output (ADR 0059) saves the run's current document, so several PDFs of one run can already become one ZIP in a folder. A For each could not do it for a whole batch: every step after it ran once per item and the run ended with the last item, so a batch of three invoices gave three ZIPs.

## Decision

1. **A third output on For each**, `done` ("After all items", renamable with `doneLabel`, optional, never a warning when unconnected). When the last item has finished, the steps connected to it run **once**, as iteration 0, with the data as it was **before** the loop (the same data an empty list leaves with) and no current document. A workflow without a connected `done` ends with the last item as before; no step saved earlier changes.
2. **`done` is not taken for an empty list**: that has its own `empty` output.
3. **The loop's steps and the `done` steps stay separate.** A step reached from both is the existing error `loop.shared_step`. A step on the `empty` or `done` path that connects back into the For each is no longer a loop-back candidate, so it is the error `graph.cycle`.
4. **Assemble document pack gets `scope`**: `item` (the default and every step saved before: this loop item's documents) or `run` (every document of the run, all items, in the order they were made, own pack excluded). A whole-run pack holds up to 200 files (the most items a For each has); the 50 MB limit is unchanged; repeated names are numbered as before. A whole-run pack inside the loop is the warning `pack.run_scope_in_loop` (each item would pack everything made so far).
5. **Folder output, Send email, Archive and the others** after the pack work unchanged: the pack is the run's current document on the `done` path.
6. **Resume.** The `done` steps have ordinary iteration 0 rows. A resumed run skips finished items by their rows, then continues down `done`; a finished pack is found again by its document row.
7. **Designer.** The For each card shows the third output; the settings panel gets "When every item is done" for its name; the pack's "Documents to pack" shows only for real packs.

## Consequences

- Only the Assemble document pack step knows `scope`. Combine PDFs still joins the current loop item's PDFs.
- A pack of 200 large PDFs is read into memory once (at most 50 MB).
- Nested loops stay unsupported, so there is one level of "after all items".
- Not built: running `done` when the list is empty, a `done` path that carries data collected from the items (the data after the loop is the data before it), several packs per item.
