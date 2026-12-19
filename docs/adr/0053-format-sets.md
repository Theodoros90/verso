# ADR 0053: Several named format sets, one default, chosen per template and workflow

- Status: accepted and implemented (2026-12-16); awaiting acceptance.
- Requested by the product owner on 2026-12-16: "in formats i should add multiple formats like we do with the DB". Chosen the same day: one default plus a per-item choice (over a choice with no default, or a preset per field).
- Extends [ADR 0049](0049-format-settings.md). New package: none. New endpoints: `/api/v1/format-sets`, `PUT /api/v1/templates/{id}/format`, `PUT /api/v1/workflows/{id}/format`. Migration `FormatSets`.

## Decision

1. **Named sets.** `templates.FormatSettings` holds many rows: `Key` (`^[a-z][a-z0-9-]{0,47}$`, unique, never changes), `Name`, the JSON of ADR 0049 values, `IsDefault` (exactly one, unique filtered index), `IsActive`. Sets are deactivated, never deleted. The row that existed before becomes the set `default` (the migration adds columns and drops the singleton check; nothing is lost). The default can't be deactivated; only an active set can become the default.
2. **A choice per item.** `Template.FormatKey` and `Workflow.FormatKey` (null = the default set), changed with `PUT …/format { formatKey }` (authoring policies), audited `TemplateFormatChanged` / `WorkflowFormatChanged`. An unknown or deactivated set can't be chosen (a deactivated one stays valid for an item already using it). The choice belongs to the item, not its draft, and is not carried by export / import.
3. **Frozen at publish, as before.** Publishing resolves the item's set (falling back to the default) and freezes its options on the version (`Formats`). Published versions never change. Drafts, previews and designer test runs use the item's set as it is now. The configuration import freezes the set of an existing template, or the default for a new one. Republish (shared images) keeps the version's formats.
4. **API.** `GET /api/v1/format-sets` (any role), `POST` (create), `PUT /{key}`, `POST /{key}/default`, `/deactivate`, `/activate` (Admin). `GET` / `PUT /api/v1/format-settings` stay and read / change the default set. Audit: `FormatSetCreated`, `FormatSettingsChanged` (old and new values and name), `FormatSetDefaultChanged`, `FormatSetDeactivated`, `FormatSetActivated`.
5. **UI.** Configuration, Formats: a list (name, key, default / inactive, an example) with New format / Edit dialogs, Make default, Deactivate. A Format dropdown in the template and workflow designer toolbars ("Default format (name)" or a set).

## Consequences

- Changing the default affects only items without a choice, and only versions published afterwards. Changing a set affects only versions of items that chose it, published afterwards.
- Ids of new sets are max + 1 (a rare race fails on the unique key, not silently).
- No per-field preset and no per-template locale; still open.
