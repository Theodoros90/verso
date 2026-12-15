# ADR 0049: Format settings for dates, times, numbers and money, frozen when a version is published

- Status: accepted and implemented (2026-12-15); awaiting acceptance.
- Requested by the product owner on 2026-12-15: "add a global setting for convert so by default it will convert to these dates, time, numbers etc.". Offered three behaviours (a live default, frozen at publish, live with a per-template override); the owner chose **frozen at publish** the same day and approved the design (docs/superpowers/specs/2026-12-15-global-format-settings-design.md).
- New package: none. New endpoints: `GET` / `PUT /api/v1/format-settings`. Migration `FormatSettings`.

## Context

Until now the `date`, `money` and `number` filters wrote fixed English / EUR output (`02 Nov 2026`, `€1,234.56`), and there was no time filter. A bank in another country needs `02/11/2026`, `1.234,56 €` or a 24-hour time, and wants to set it once, not on every field. Published template and workflow versions are immutable and runs record the exact versions they used, so the same version must never start writing different text because a setting changed.

## Decision

1. **One setting** (`templates.FormatSettings`, one row, id 1): date pattern, time pattern, date-and-time pattern, decimal separator, thousands separator, currency symbol, currency position (`before` / `after`) and a space between amount and symbol. No row means the defaults, which are exactly the old output (`dd MMM yyyy`, `HH:mm`, `dd MMM yyyy HH:mm`, `.`, `,`, `€`, before, no space).
2. **Checked values only.** Patterns use the tokens `dd MM MMM MMMM yy yyyy` (dates), `HH hh mm ss tt` (times) and both for date-and-time, separated by `/ - . : ,` or a space, 1–40 characters. The decimal separator is `.` or `,`; the thousands separator `,` `.` space `'` or none, and different from the decimal one; the symbol 1–5 characters without `< > & " { }`. A checked pattern is given to .NET with the invariant culture, so the server's culture never matters.
3. **Frozen at publish.** `TemplateVersion.Formats` and `WorkflowVersion.Formats` (nullable JSON) are set from the current setting when a version is published, including by the configuration import. Versions published before have none and keep the old output. `Formats` is not part of `ContentHash`: the import compares hashes of authored content, and mixing formats in would mark every import "updated".
4. **Who uses which.** A generated PDF or Word document uses the formats of its **template version**. Text a run builds (document file names, Generate HTML email, Send email to / subject / body, archive folder and metadata, Build text from fields in Transform data) uses the formats of its **workflow version**. Drafts, the HTML and PDF previews and designer test runs (ADR 0047) use the setting in force now.
5. **New filters** `time` (an ISO date-time or `HH:mm[:ss]`) and `datetime` (an ISO date-time, or a date at midnight). The clock time is used as written, never shifted to another time zone.
6. **Administrators only** change the setting (`PUT`, Administration policy); every signed-in role reads it. Each change is audited `FormatSettingsChanged` with the old and new values; saving the same values again records nothing. No ETag: one row, last write wins.
7. **Configuration drawer, Formats tab**: the fields, live examples, Save for administrators, read-only for everyone else.

## Deviation from the approved design

The design said Transform data's `date` rule would write the frozen date pattern. It keeps writing ISO `yyyy-MM-dd`: the date filters read only ISO dates, so a Transform writing `15 Dec 2026` would break every `{{x|date}}` after it. Data stays ISO; formatting happens where text is produced.

## Consequences

- A `/` in a date pattern used in an Archive folder pattern makes subfolders; in a file name it becomes `_`. The Formats tab says so.
- The designer canvas's sample view still shows the defaults (it is an approximation); the HTML preview shows the current setting.
- No per-template locale and no per-field format override; both stay open (plan §10).
- The least-privilege script denies DELETE on `templates.FormatSettings`.
