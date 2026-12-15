# Global format settings (dates, times, numbers, currency): design

Status: draft for owner approval, 2026-12-15. Becomes ADR 0049 once approved.
Origin: owner request 2026-12-15 ("add a global setting for convert so by default it will convert dates, time, numbers etc.").

## Intent and why
Today every date, money and number shown in a document is formatted by hard-coded English/EUR rules (`Filters.cs`), there is no time format, and Transform data's `date` rule always writes `yyyy-MM-dd`. The owner wants one place where an administrator says how dates, times, numbers and currency look by default, so authors do not set it field by field.

## Goals
- One global setting, edited by administrators in the Configuration drawer.
- Documents (HTML, PDF, DOCX, HTML email) and the Transform data `date` rule use it by default.
- **Frozen at publish (owner decision):** a template version and a workflow version copy the setting when published. Later changes affect only versions published afterwards. Published output never changes.
- New `time` and `datetime` filters.

## Non-goals
- No time-zone conversion: times display as written in the data (as dates do today).
- No per-template locale, no per-field format override (v1; the existing filters stay argument-free).
- No change to how input is read: filters still accept ISO `yyyy-MM-dd` and ISO date-times; the setting only controls output.
- Existing published versions are not re-stamped.

## Anti-goals
- Published output must never change after the fact.
- The renderer must stay dependency-free and independent of the server culture (RendererPurityTests).
- Existing golden outputs must not move when no setting is given.

## Approaches
1. **Copy onto the version at publish, renderer takes it as an input (chosen).** Matches the owner's decision; keeps the renderer pure; old versions (no copy) behave as today.
2. Write the formats into the layout JSON at publish. Rejected: mutates authored content and muddies the content hash.
3. Look the setting up at render time with a per-template pin. Rejected: it is the "live default" the owner declined.

## Design
**Setting** (`FormatSettings`, one row, schema `configuration`): `datePattern` (default `dd MMM yyyy`), `timePattern` (`HH:mm`), `dateTimePattern` (`dd MMM yyyy HH:mm`), `decimalSeparator` (`.`), `thousandsSeparator` (`,`), `currencySymbol` (`€`), `currencyPosition` before / after (`before`), `currencySpaced` (false). Patterns are validated against a small allow-list of tokens (`dd MM MMM MMMM yyyy yy HH hh mm ss tt`, plus literal `/ - . : space ,`); separators are one character, different from each other. No row = the defaults above, which reproduce today's output exactly.

**Freezing:** `TemplateVersion.Formats` and `WorkflowVersion.Formats` (nullable JSON, set in `MarkPublished` from the current setting or defaults). Null on every version published before this change = today's behaviour. The template content hash includes the formats only when non-null, so existing hashes stay valid. Executions use the formats of the exact version they run; a designer test run (ADR 0047) uses the draft's current formats.

**Renderer:** `FormatOptions` record in `Verso.Rendering` (defaults = today's output) passed to `HtmlRenderer`, `EmailRenderer`, the DOCX resolver and `PatternText` through the render options. `Filters.TryApply` gets the options; `time` and `datetime` filters added (and listed in `Filters.Names`, the designer's filter menu and the validator). Drafts and previews use the current global setting.

**Workflow:** the Transform data `date` rule formats with the version's `datePattern` instead of the fixed `yyyy-MM-dd`. Risk to flag in the ADR: later steps that expect ISO dates would break if an administrator chooses another pattern; the rule's result stays ISO unless the pattern is changed, and the setting screen says so.

**API:** `GET /api/v1/settings/formats` (any signed-in role), `PUT /api/v1/settings/formats` (administrators, ETag), audit `FormatSettingsChanged` with old and new values. OpenAPI snapshot and generated types updated.

**UI:** a "Formats" section in the Configuration drawer: fields, live preview of sample date, time, number and amount, a note that changes apply to versions published afterwards.

**Migration:** `FormatSettings` (new table, nullable `Formats` columns on both version tables). No data change.

## Constraints
Modular monolith rules, no new package, migrations via `dotnet ef`, tests for every new behaviour (filters, freezing, hash stability, API, UI), OpenAPI and ADR updated in the same change.

## Left to the builder
Exact token parsing helper, UI layout, test fixtures.

## Calls I made (please check)
- No per-field override in v1.
- The Transform `date` rule follows the frozen date pattern (risk noted above).
- Only administrators change the setting; everyone signed in can read it.
