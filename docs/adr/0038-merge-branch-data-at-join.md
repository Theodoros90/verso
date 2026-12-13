# ADR 0038: Wait for branches merges the data of both paths

- Status: accepted (implemented 2026-12-12, awaiting acceptance). The owner decided the open questions the same day: a conflict ends the run **Failed**, and drafts keep the setting they have (no `data` means Branch B's data only).
- Requested by the product owner on 2026-12-12: fetch extra values from different sources (Query database, Fetch from API, Lookup / enrich) on the two paths of a Parallel branches step and use all of them in one document after the join.
- Changes ADR 0009 addendum point 4 ("the join doesn't merge data"). Points 1 to 3 of that addendum and the whole of ADR 0009 stay as they are. No new package, no migration, no endpoint change.

## Context

A Parallel branches step runs its two paths one after the other. Each path starts from the data and the document as they were at the fork (ADR 0009, point 2). Wait for branches runs the steps after it from the state **Branch B** left (`ExecutionEngine.RunBranchesAsync`: "the join and what follows it run from the state the second path left"). Whatever Branch A added to the data is lost at the join.

This makes the obvious design fail without warning. Example:

```
Trigger ─► Parallel branches ─┬─ A: Query database  (result: account)  ─┐
                              └─ B: Fetch from API  (result: rates)    ─┴─► Wait for branches ─► Generate PDF
```

The PDF gets `rates` but not `account`. Today the only workaround is to put the two fetches in a row, which is what the product owner was told on 2026-12-12. It works, but the designer offers a fork-and-join shape that quietly throws data away.

## Decision

1. **New setting on Wait for branches, `data` ("Data after the join").** It has two values:
   - `merge` ("Both paths' data"): the default for **new** palette steps.
   - `branch-b` ("Branch B's data only"): today's behaviour. Every step saved before this change has no `data` setting and is read as `branch-b`, so published versions behave as they did.

2. **How the merge works.** This is a three-way merge of JSON values. The engine keeps three things:
   - `base`: the data at the fork;
   - `a`: the data as Branch A arrived at the join;
   - `b`: the data as Branch B arrived at the join.

   For each property name that appears in any of the three, the result is:
   - If `a` didn't change the value from `base`, take `b`'s value.
   - If `b` didn't change it, take `a`'s value.
   - If both changed it to the same value, take that value.
   - If both changed it, and all three are objects (a missing `base` counts as an empty object), merge the property recursively in the same way.
   - Otherwise it is a **conflict**.

   Comparison is JSON equality: a property is the same when it has the same type and value, objects are compared by their properties, and lists by their items in order. A property that one path removed counts as a change, so a removal by one path survives when the other path left that property alone. Lists and scalar values are merged whole, never item by item.

   Example: Branch A adds `account` and Branch B adds `rates`, so the result has both. Branch A sets `customer.segment` and Branch B sets `customer.fullName` (for example with Map fields), so the result has both inside `customer`.

3. **A conflict ends the run.** If any property conflicts, the join step fails with `join.data_conflict` and the run ends **Failed**, not retryable. The merge is deterministic, so a retry would conflict again. The message names the conflicting property paths, at most 10 of them, never their values. It tells the author to give the two paths different result names, or to set the join to "Branch B's data only".

   No "prefer A" or "prefer B" rule is offered. Picking one silently is the same data loss this ADR removes. The `branch-b` setting stays available for an author who really wants Branch B to win.

4. **Validator warning `join.same_result`.** At design time, the validator collects the result names of the data-producing steps on each path:
   - Query database, Fetch from API, Lookup / enrich `destination`, Extract fields, Classify document, Draft text, Wait for event;
   - the target paths of Map fields rows.

   If the same name appears on both paths and the join is `merge`, the validator warns. It is a warning, not an error. Two paths writing the same value is allowed, and only a different value conflicts at run time.

5. **The document.** The engine has one "current document", which Archive, Send email and similar steps use. It is not merged.
   - If only one path generated a document, that document continues after the join.
   - If neither path did, the fork's document continues.
   - If both paths did, Branch B's document continues, as it does today. The validator warns with `join.two_documents` when both paths contain a document step (Generate PDF / DOCX / HTML email, Combine PDFs). Both documents are still archived or sent wherever their own path archived or sent them. Only the one carried past the join is fixed to B.

6. **Resume.** Nothing new is stored. On resume the engine walks both paths again as it does today, so a path's state at the join is rebuilt from the step rows it restores (ADR 0009, point 4). The engine keeps Branch A's arrival state in memory before it walks Branch B, and merges when it reaches the join. A Wait for branches step that already succeeded is restored by doing the same merge again. Most restored values are the same values, so the result is the same. A step that reads again on resume (Query database, Fetch from API, Lookup / enrich) can bring different values. If the merge now conflicts, the run fails with `join.restore`, not retryable.

7. **Step result.** The join's result has these fields, and never any values:
   - `branches`: 2, as today;
   - `data`: `merge` or `branch-b`;
   - `fromA`: the property paths taken from Branch A, at most 50;
   - `document`: `a`, `b` or `fork`.

   The run page shows this as "Merged N value(s) from Branch A". With `branch-b` it shows "Continued with Branch B's data". A failed merge shows its conflicting paths.

8. **Size.** The merged data is checked against the same limit as submitted run data. Over the limit, the run ends Failed with `join.data_too_large`, not retryable.

## Consequences

- The fork-and-join shape now does what it looks like it does: values fetched on both paths reach the steps after the join.
- Published versions are unchanged. They have no `data` setting, so they behave as `branch-b`. An author must open the join and choose "Both paths' data", or add a new join, to get the merge. That step is a new workflow version and is published as usual.
- The paths still run one after the other. Fetching from two sources on two paths takes as long as doing it in a row. The merge is about data, not speed.
- Two paths that update the same value differently stop the run instead of choosing one. This is deliberate. The validator warning catches most cases before publishing.
- Lists are never merged item by item. If both paths append to the same list, that is a conflict. Give the paths separate result names.
- The document is not merged. Combining two documents is the Combine PDFs step's job.

- A conflict can depend on the data: two lookups may return the same value for one record and different values for another. Such a run still ends Failed (owner decision, 2026-12-12), because the fix is in the workflow (separate result names).

## Implementation notes

- `Verso.Application/Executions/BranchMerge.cs` holds the merge and the setting. `ExecutionEngine.RunBranchesAsync` keeps each path's arrival state, joins them (`JoinBranches`), and the Wait for branches step reports the outcome or throws the failure.
- The setting's schema default is `branch-b`, so a join without `data` reads as before. The palette's new-step default is `merge`, the same pattern Wait for event uses for `mode`.
- The size limit is `ExecutionService.MaxDataChars`, the limit on submitted run data.
- Tests: `BranchMergeTests` (the merge), `GraphValidatorTests` (the warnings and the setting), `ExecutionParallelBranchesTests` (merge, Branch B only, a step saved before, conflict, which document continues, resume after the join), and the run page test.
