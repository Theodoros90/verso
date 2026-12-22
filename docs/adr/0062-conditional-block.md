# ADR 0062: Show when on any template element, and the Conditional block

- Status: accepted (implemented 2026-12-22, awaiting acceptance)
- Requested by the product owner on 2026-12-22. The prototype (v14) has a "Conditional block" in the template palette, and the owner asked whether it was needed. Claude proposed a text block with one rule, and the owner replied "build it". The owner then asked for "any logic and multiple". Claude proposed nested all / any groups, comparison with another field and a rule on every element, with a workflow JavaScript field for anything beyond. The owner replied "build both".

## Context

Bank documents carry parts that apply to some recipients only. Examples are an overdue notice when an invoice is more than 14 days late and not fully paid, an exemption paragraph for some customers, a "PAID" stamp in the footer, and a payment QR code only for retail customers. Without a way to leave parts out based on the data, an author has two choices: keep one template per variant, or print everything in every document.

Templates are structured layout JSON. The renderer evaluates no expressions (CLAUDE.md, "no eval") and may have no dependencies (`RendererPurityTests`). It runs in the API (previews) as well as in the Worker, while JavaScript (Jint, ADR 0048) is approved for the Worker only.

## Decision

1. **`showWhen` on every element.** Any header, footer or body element (text, field, table, fixed table, image, barcode, divider, box, signature) may have `showWhen` next to its `id` and `type`. The element appears only when the rule holds for the data. There is no container element: the layout stays flat, the designer needs no nesting, and one condition on several elements is written on each of them. The canvas outline makes that visible.
2. **Rules and groups, never an expression.**
   - A rule is `{ path, op, value? | field? }`. `op` is `filled` or `empty`, which take no `value` and no `field`. Or it is one of `equals`, `not-equals`, `greater`, `greater-or-equal`, `less` and `less-or-equal`, which take exactly one of `value` (a typed string of 1–200 characters) or `field` (another data path whose value is compared, so `paidAmount less than total` works).
   - A group is `{ match: all | any, rules }` with 1–20 rules or groups. Groups nest up to 3 levels, and a `showWhen` has at most 30 rules in all.
   - A group reads its rules in order and stops once decided (all: at the first that fails; any: at the first that holds). A later rule's missing field is then neither read nor reported.
3. **Comparison.**
   - Numbers are compared as numbers when both sides read as plain invariant numbers (a sign, digits, a point, an exponent; no thousands separators). So `21` and `"21.0"` are equal, and `21 < 100`.
   - Otherwise, dates are compared as dates when both sides are ISO `yyyy-mm-dd` (optionally with a time; no zone means UTC).
   - Otherwise, `equals` / `not-equals` compare the text, ignoring capitals and surrounding spaces. `true` / `false` are compared as text.
   - `greater` / `less` on anything that isn't two numbers or two dates don't hold, and give the warning `condition.not_comparable`.
   - `filled` means the value is present, not `null`, not blank text and not an empty list or group. `0` and `false` count as filled. `empty` is the opposite of `filled`.
4. **Missing values.** A comparison with a missing value (on either side) gives the warning `condition.missing`, and a list or group gives the warning `condition.not_scalar`. In both cases the value equals nothing: only `not-equals` holds. These are warnings, never errors, so a rule on optional data never rejects a run. The data model's required fields are where completeness is enforced. Messages name the paths, never a value.
5. **Leaving an element out.**
   - In HTML and PDF it is not written: a body block loses its `spaceBeforeMm` too, and a header or footer element leaves its box empty.
   - In Word there is no paragraph, table or picture.
   - The element's own values are not read, so a hidden table whose list is missing, or a hidden text whose field only exists when the rule holds, reports nothing.
   - The preview follows the data like the document does. One evaluator decides for all of them (`Verso.Rendering.Layout.ShowConditions`).
6. **Any other logic is computed in the workflow, not the template.** A Transform data "Run JavaScript" rule (ADR 0048, Worker only, sandboxed, audited) before Generate document computes a field such as `flags.showOverdue`, and the element's rule checks it (`equals true`). Arbitrary logic then drives any template without an expression language in the renderer and without JavaScript in the API. The designer's help text says so.
7. **Designer.**
   - Every element's properties have a "Show when" section. It reads "Always shown" with "Add a rule" at first. Then it holds one rule (field, comparison, then "the value" or "the field" with an input or a field list) or a group ("Show when all / any of these hold", with "and" / "or" between rules, "+ Rule", "+ Group" up to the depth limit, remove buttons, and "Always show" to drop every rule).
   - "Has a value" / "is empty" offer lists and groups among the fields. Comparisons offer single values only.
   - The palette's "Conditional block" adds a text element with an empty rule ready to fill in.
   - On the canvas, an element with a rule has a dashed magenta outline and an "if …" tag with the rule written out. With sample data on, one the sample wouldn't show is faded, not removed, so it can still be selected. The designer's sample check (`model/condition.ts`) mirrors the server's rules and is tested against the same cases.
   - The rules' fields are checked against the data model like any binding (`binding.unmapped` on Show when), and their structure like the server's parser (`condition.invalid`).
8. **No migration, no endpoint change, no package, no change to the OpenAPI snapshot** (the layout is JSON). Existing templates have no `showWhen` and render as before. Published versions are immutable as before.

## Verification

- .NET unit tests (`ConditionalBlockTests`, 69 cases):
  - Parsing: rules, field comparisons, nested groups, every error (unknown op, bad path, value and field together or both missing, an empty or non-string value, a value on `filled`, unknown properties, a non-object, a bad match, an empty group, depth and count limits), a rule on table, barcode, divider, signature, header and footer elements, and no rule on the existing invoice fixture.
  - Rules: `filled` / `empty`, `equals` across case, spaces, numbers as text, booleans and dates, ordering by number (21 < 100) and by date, missing and list values, and comparison with another field.
  - Groups: all, any and nesting.
  - HTML: shown with its space, hidden with its space and its unresolved values (text and a table), warnings that name the path and never the value, an any-group that stops before a missing field, and footer elements with page numbers, one shown and one left out.
  - Word: the body and the header follow their rules.
- Frontend tests: `conditional.test.ts` (adding with a rule, setting and removing it, bindings, validation, descriptions, editing the tree, and the server's rule cases) and `ShowWhenEditor.test.tsx` (adding a rule, changing a comparison, switching to another field, a rule becoming a group, "or" between rules, a nested group, removing a rule, read-only).

## Limitations

- No arithmetic or functions in a rule (no "total minus paid", no "today"; rendering stays deterministic): compute such a field in the workflow (decision 6).
- A rule is per element, not per row of a repeating table (a table's rows can't be filtered by a rule).
- The designer canvas evaluates rules against the sample data only. The server preview and the document decide.
