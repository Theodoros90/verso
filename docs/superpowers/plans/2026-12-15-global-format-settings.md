# Global format settings Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** An administrator sets default formats for dates, times, numbers and currency once; each template and workflow version freezes them when published, and documents and workflow text use them.

**Architecture:** A `FormatOptions` record in `Verso.Rendering` (defaults = today's output) is passed into the renderer, DOCX resolver, email renderer and `PatternText`. The global value lives in one row of `templates.FormatSettings`; publishing copies it as JSON onto `TemplateVersion.Formats` / `WorkflowVersion.Formats`. Null (every version published before) = defaults.

**Tech Stack:** .NET 10, EF Core 10, ASP.NET minimal APIs, React 19 + TypeScript, Vitest, xUnit.

**Spec:** docs/superpowers/specs/2026-12-15-global-format-settings-design.md (becomes ADR 0049)

## Global Constraints

- No new package. Renderer stays dependency-free and culture-independent (InvariantCulture only).
- `FormatOptions.Default` must reproduce today's output exactly: date `dd MMM yyyy`, money `€1,234.56` / `-€12.00`, number `#,##0.##########` with `,` and `.`. Golden files must not change.
- Published versions never change: `Formats` is set only in `MarkPublished`.
- Migration via `dotnet ef`; least-privilege script updated (DENY DELETE on the new table).
- OpenAPI snapshot, generated types, docs/api.md, ADR, CLAUDE.md updated in the same change.

## Deviations from the approved design (decided while reading the code)

1. **Transform data's `date` rule keeps writing ISO `yyyy-MM-dd`.** The renderer's date filters only read ISO dates, so a Transform writing `15 Dec 2026` would break every `{{x|date}}` after it. Display formatting is applied where text is produced (documents, file names, email text); data stays ISO.
2. **Content hash unchanged.** Formats are a separate frozen column, not part of `ContentHash`: the configuration import compares hashes of authored content, and mixing formats in would mark every import "updated".
3. **No ETag on the setting.** One admin-only row; last write wins and every change is audited with old and new values.
4. **Test runs and previews use the current global setting** (read when the Worker runs them).

## Review Focus

- A pattern with `/` used in an Archive folder pattern makes subfolders: documented in the ADR and the settings screen note.
- A value that isn't a date / time / number keeps today's behaviour (raw value + `filter.invalid_input` warning).
- `time` of a date-only value and `datetime` of a date-only value: `time` fails (warning), `datetime` shows midnight.
- An ISO date-time with an offset or `Z` shows the clock time as written, never shifted.
- Corrupt or unknown JSON in a version's `Formats` falls back to defaults rather than failing the run.

---

### Task 1: FormatOptions and filters (Rendering)

**Files:**
- Create: `src/Verso.Rendering/Binding/FormatOptions.cs`
- Modify: `src/Verso.Rendering/Binding/Filters.cs`, `PatternText.cs`, `Html/HtmlRenderer.cs` (RenderContext gets `Formats`), `Docx/DocumentResolver.cs`, `Email/EmailRenderer.cs`
- Test: `tests/Verso.UnitTests/Rendering/FormatOptionsTests.cs`, `FiltersTests` additions

**Interfaces:**
- Produces: `sealed record FormatOptions(string DatePattern, string TimePattern, string DateTimePattern, string DecimalSeparator, string ThousandsSeparator, string CurrencySymbol, string CurrencyPosition, bool CurrencySpaced)`; `FormatOptions.Default`; `static IReadOnlyDictionary<string,string[]>? Validate(FormatOptions)`; `string ToJson()`; `static FormatOptions? FromJson(string?)` (null or invalid → null); `static FormatOptions OrDefault(string? json)`.
- `Filters.TryApply(string filter, JsonElement value, out string result, FormatOptions? formats = null)`; `Filters.Names` adds `time`, `datetime`.
- `HtmlRenderer.Render(..., string title, FormatOptions? formats = null)`, `DocumentResolver.Resolve(..., string title, FormatOptions? formats = null)`, `EmailRenderer.Render(EmailSpec, JsonElement, FormatOptions? formats = null)`, `PatternText.Resolve(string, JsonElement, FormatOptions? formats = null)`.

Rules: date pattern tokens `dd MM MMM MMMM yyyy yy`; time tokens `HH hh mm ss tt`; date-time both; literals `/ - . : , ` and space; at least one token; ≤ 40 chars. Decimal separator `.` or `,`; thousands `,` `.` space `'` or empty; they differ. Currency symbol 1–5 chars, no control chars or `<>&"`. Position `before` / `after`. Validated patterns go to `ToString(pattern, InvariantCulture)`.

- [ ] Tests: defaults reproduce `€1,234.56`, `-€12.00`, `02 Nov 2026`, `1,234.5`; `dd/MM/yyyy` → `02/11/2026`; `,` + `.` → `1.234,56 €` with after+spaced; `time` of `2026-11-02T14:05:00+02:00` → `14:05`; `datetime` of `2026-11-02` → `02 Nov 2026 00:00`; `time` of `2026-11-02` fails; Validate rejects `yyyy-QQ`, `HH` in a date pattern, same separators, `<b>` symbol; FromJson of garbage → null.
- [ ] Implement; run `dotnet test tests/Verso.UnitTests --filter "Filters|FormatOptions|Golden"`; golden unchanged.

### Task 2: Persistence, publish freezing, migration

**Files:** `src/Verso.Domain/Templates/FormatSettings.cs` (entity: `Id` int = 1, `Value` JSON, `UpdatedAt`, `UpdatedBy`), `TemplateVersion.Formats`, `WorkflowVersion.Formats` (string?, set in `MarkPublished(..., string? formats)`), `Template.Publish`/`Workflow.Publish` gain `string? formats = null`; EF configs, `IVersoDbContext.FormatSettings`; migration `FormatSettings`; `tools/db/least-privilege.sql`.

- [ ] Tests: publishing stores formats; a published version's formats can't change; TemplateService/WorkflowService/ConfigurationService import publish stamp the current setting (integration).
- [ ] Migration reviewed: one new table, two nullable columns, nothing dropped.

### Task 3: Settings service and API

**Files:** `src/Verso.Application/Configuration/FormatSettingsService.cs` (`GetAsync`, `UpdateAsync`, `static Task<FormatOptions> CurrentAsync(IVersoDbContext, CancellationToken)`), `src/Verso.Api/Configuration/FormatSettingsEndpoints.cs`: `GET /api/v1/format-settings` (Read) → `FormatSettingsDto`, `PUT` (Administration) `UpdateFormatSettingsRequest` → 200 / 400; audit `FormatSettingsChanged` `{ from, to }`, no row when nothing changed.

- [ ] API tests: GET defaults; PUT valid; PUT invalid → 400 with field names; non-admin PUT → 403; audit row.
- [ ] OpenAPI snapshot + `npm run gen:api`.

### Task 4: Use the frozen formats

- Template publish + import stamp `CurrentAsync`; Generate PDF / DOCX use `FormatOptions.OrDefault(version.Formats)`; HTML preview and PDF preview use `CurrentAsync`.
- `Run.Formats`: test run → `CurrentAsync`; otherwise `OrDefault(WorkflowVersion.Formats)`; every `PatternText.Resolve` in `ExecutionEngine`, `EmailRenderer.Render` and `DataTransformer.Apply(..., formats)` (text rule only) get it.
- [ ] Tests: a run of a version published with `dd/MM/yyyy` names its file with that date; a version published before (null) keeps `02 Nov 2026`.

### Task 5: Frontend

- `lib/api/formatSettings.ts`; `features/configuration/FormatsPanel.tsx` ("Formats" tab): fields, live examples, note "Applies to templates and workflows published after you save. A `/` in a date used in an Archive folder makes subfolders.", Save for administrators only (`usePermissions().administer`), read-only otherwise.
- `FILTERS` adds `time`, `datetime`; `formatValue` handles them.
- [ ] Tests: panel loads, shows examples, saves, shows field errors, read-only for non-admins; `formatValue` time/datetime.
- [ ] `npm run typecheck; npm test; npm run build`.

### Task 6: Docs

ADR 0049, docs/api.md, docs/layout-model.md (formatting paragraph, new filters), CLAUDE.md status line.
