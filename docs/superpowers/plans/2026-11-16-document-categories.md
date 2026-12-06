# Document Categories Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Let template authors maintain a list of document categories and optionally assign one to a template, at creation and later.

**Architecture:** `DocumentCategory` is a small entity in the Templates module (schema `templates`). `Template` gets a nullable `CategoryId` (same schema, so no cross-schema FK). The category belongs to the template, not to its versions, so published-version immutability is untouched and workflows are unaffected. Categories are never deleted (the API login has no DELETE on the schema); they are deactivated, like workflows (ADR 0008). They are managed in a new tab of the Configuration drawer and chosen in the New template dialog and the designer.

**Tech Stack:** .NET 10 / EF Core 10 / SQL Server, xUnit + LocalDB, React 19 + Vitest. No new package.

**Spec:** conversation of 2026-11-16 (decisions below); ADR 0013 is written in Task 6. Pattern to copy: [ADR 0008](../../adr/0008-deactivate-workflows.md) (flag instead of delete, audit, idempotent actions).

## Decisions

- One flat list. No nesting, no key, no numbering or template-key dependency.
- Category = `Name` (1–100 chars, unique case-insensitively), `IsActive`, `CreatedAt`, `CreatedBy`.
- **Optional** on a template. A template can be uncategorized.
- **Never deleted, only deactivated.** A deactivated category can't be chosen for new assignments, but templates that already have it keep it and display it.
- Roles: read = everyone with `Policies.Read`; create / rename / deactivate / activate / assign = `Policies.TemplateAuthoring`.
- Export / import packages (ADR 0010) do **not** carry categories in this change (stated limitation).
- Frontend only shows what the API returns; no frontend-only simulation.

## Global Constraints

- Migrations via `dotnet ef`, never at startup; additive only (new table, nullable column). Existing templates stay uncategorized.
- Module rule: category table in schema `templates` (`Schemas.Templates`); FK `Templates.CategoryId → DocumentCategories.Id`, `OnDelete(Restrict)`.
- Every change is audited in the same save (`entityType` `DocumentCategory` / `Template`), like `TemplateService`.
- API change ⇒ update in the same change: `docs/openapi/v1.json` (`VERSO_UPDATE_OPENAPI=1`), `npm run gen:api`, `docs/api.md`.
- Synthetic data only. Add tests for new behavior; never weaken existing ones.
- `tools/db/least-privilege.sql` already grants SELECT/INSERT/UPDATE on `templates` to `verso_api` and SELECT to `verso_worker`; no change needed. Confirm with `LeastPrivilegeTests`.

## Review Focus

- Assigning a **deactivated** category to a template → 400 `categoryId`, nothing changed; a template that already has it keeps it and still lists it.
- **Unknown `categoryId`** (random GUID) on create/assign → 400 validation error, not 500.
- **Duplicate name** differing only by case or surrounding spaces → 409 `category.name_taken`.
- **Clearing** a category (`categoryId: null`) works and is audited; assigning the same category again is a no-op with no second audit entry.
- **Filter "Uncategorized"** (`categoryId=none`) returns only templates without a category; list pagination and filter combine correctly.
- A **reader** (no TemplateAuthoring) can list categories but gets 403 on every write.
- A category name containing `<script>` renders as text everywhere (React escapes; test it once).

## File Structure

| File | Responsibility |
|---|---|
| Create `src/Verso.Domain/Templates/DocumentCategory.cs` | Entity and its rules (`Create`, `Rename`, `Deactivate`, `Activate`) |
| Modify `src/Verso.Domain/Templates/Template.cs` | `CategoryId` + `SetCategory(Guid?)` |
| Modify `src/Verso.Infrastructure/Persistence/Configurations/TemplateConfigurations.cs` | Table, unique name index, FK |
| Modify `src/Verso.Infrastructure/Persistence/VersoDbContext.cs`, `src/Verso.Application/Abstractions.cs` | `DbSet<DocumentCategory> DocumentCategories` |
| Create `src/Verso.Application/Templates/DocumentCategoryService.cs`, `DocumentCategoryModels.cs` | Use cases, DTOs |
| Modify `src/Verso.Application/Templates/TemplateModels.cs`, `TemplateService.cs`, `TemplateValidation.cs` | Category on create, DTOs, assign, list filter |
| Create `src/Verso.Api/Templates/DocumentCategoryEndpoints.cs`; modify `TemplateEndpoints.cs`, `Program.cs`, DI registration | Routes |
| Create `src/verso-web/src/lib/api/documentCategories.ts`; modify `templates.ts` | Client |
| Create `src/verso-web/src/features/categories/CategoriesPanel.tsx` (+ test); modify `ConfigurationDrawer.tsx` | Management tab |
| Modify `TemplateListPage.tsx`, `designer/TemplateDesignerPage.tsx` (+ tests) | Pick, show, filter |
| Create `docs/adr/0013-document-categories.md`; modify `docs/api.md`, plan §, `CLAUDE.md` | Docs |

---

### Task 1: Domain, persistence, migration

**Files:**
- Create: `src/Verso.Domain/Templates/DocumentCategory.cs`
- Modify: `src/Verso.Domain/Templates/Template.cs`, `TemplateConfigurations.cs`, `VersoDbContext.cs`, `Abstractions.cs`
- Create: migration `AddDocumentCategories` (command in CLAUDE.md)
- Test: `tests/Verso.UnitTests/Templates/DocumentCategoryTests.cs`

**Interfaces:**
- Produces: `DocumentCategory { Guid Id; string Name; bool IsActive; DateTimeOffset CreatedAt; string CreatedBy; static Create(string name, string actor, DateTimeOffset now); Rename(string name); Deactivate(); Activate(); }`
- Produces: `Template.CategoryId` (`Guid?`), `Template.SetCategory(Guid? categoryId)`; `IVersoDbContext.DocumentCategories`.

- [ ] **Step 1: Write failing unit tests** in `DocumentCategoryTests`: `Create_StartsActive_WithTrimmedName`, `Deactivate_ThenActivate_TogglesIsActive`, `Template_SetCategory_StoresAndClears` (assign a Guid, then `null`).
- [ ] **Step 2: Run** `dotnet test tests/Verso.UnitTests --filter DocumentCategory -m:1`. Expected: build FAIL (types missing).
- [ ] **Step 3: Implement** the entity and `Template.SetCategory`. Name rules are enforced in the service (Task 2); the entity only trims.
- [ ] **Step 4: Persistence.** `DocumentCategoryConfiguration`: `ToTable("DocumentCategories", Schemas.Templates)`, `Name` `HasMaxLength(100).IsRequired()` with unique index `UX_DocumentCategories_Name`, `CreatedBy` max 200. In `TemplateConfiguration`: `HasOne<DocumentCategory>().WithMany().HasForeignKey(t => t.CategoryId).OnDelete(DeleteBehavior.Restrict)` and index on `CategoryId`. Add the `DbSet` and interface member.
- [ ] **Step 5: Migration** `dotnet tool run dotnet-ef migrations add AddDocumentCategories --project src/Verso.Infrastructure --startup-project src/Verso.Api --output-dir Persistence/Migrations`. Read the generated `Up`: only a new table, a nullable column, an index and an FK. Nothing dropped.
- [ ] **Step 6: Run** the unit tests plus `dotnet test tests/Verso.Api.Tests --filter "MigratedDatabase|LeastPrivilege" -m:1`. Expected: PASS.
- [ ] **Step 7: Commit** `feat(templates): document category entity and migration`.

### Task 2: Category service and endpoints

**Files:**
- Create: `DocumentCategoryService.cs`, `DocumentCategoryModels.cs`, `DocumentCategoryEndpoints.cs`
- Modify: DI registration and `Program.cs` (mirror how `TemplateService` / `MapTemplateEndpoints` are wired)
- Test: `tests/Verso.Api.Tests/DocumentCategoryApiTests.cs`

**Interfaces:**
- Produces records: `CreateCategoryRequest(string? Name)`, `RenameCategoryRequest(string? Name)`, `DocumentCategoryDto(Guid Id, string Name, bool IsActive, int TemplateCount)`.
- Produces service: `CreateAsync(CreateCategoryRequest, ct) → Result<DocumentCategoryDto>`, `ListAsync(bool includeInactive, ct) → IReadOnlyList<DocumentCategoryDto>` (by name), `RenameAsync(Guid, RenameCategoryRequest, ct)`, `DeactivateAsync(Guid, ct)`, `ActivateAsync(Guid, ct)`.
- Routes under `/api/v1/document-categories`: `GET /` (`?includeInactive=true`, Read), `POST /`, `PUT /{id}`, `POST /{id}/deactivate`, `POST /{id}/activate` (TemplateAuthoring). Operation names `ListDocumentCategories`, `CreateDocumentCategory`, `RenameDocumentCategory`, `DeactivateDocumentCategory`, `ActivateDocumentCategory`.
- Errors: 400 validation key `name`; 409 `category.name_taken`; 404 `category.not_found`. Audit actions `CategoryCreated`, `CategoryRenamed`, `CategoryDeactivated`, `CategoryActivated`; repeating deactivate/activate is a no-op (200, no audit row).

- [ ] **Step 1: Write failing API tests** (style of `TemplateApiTests`): `Create_ThenList_ReturnsItSortedByName`, `Create_DuplicateNameDifferentCase_Returns409NameTaken`, `Create_BlankOrOver100Chars_Returns400Name`, `Rename_ToExistingName_Returns409`, `Deactivate_HidesFromDefaultList_ShownWithIncludeInactive`, `Deactivate_Twice_WritesOneAuditEntry`, `Writes_AsReader_Return403_ListAllowed`, `Rename_UnknownId_Returns404`. `TemplateCount` is asserted in Task 3.
- [ ] **Step 2: Run** `dotnet test tests/Verso.Api.Tests --filter DocumentCategoryApi -m:1`. Expected: FAIL (404 on the routes).
- [ ] **Step 3: Implement** service and endpoints, copying the structure of `TemplateService` (`Result<T>`, `AppError`, private `Audit(...)`). Name check compares trimmed names case-insensitively; the unique index is the backstop (map the DB violation to the same 409 as `TemplateService` does for keys).
- [ ] **Step 4: Run** the filter again. Expected: PASS.
- [ ] **Step 5: Commit** `feat(api): document category endpoints`.

### Task 3: Categories on templates

**Files:**
- Modify: `TemplateModels.cs`, `TemplateService.cs`, `TemplateValidation.cs`, `TemplateEndpoints.cs`
- Modify: `RoleMatrixTests.cs` (add the new routes), `TemplateApiTests.cs` or new `TemplateCategoryApiTests.cs`
- Regenerate: `docs/openapi/v1.json`, `src/verso-web/src/lib/api/generated.ts`

**Interfaces:**
- `CreateTemplateRequest` gains `Guid? CategoryId` (last parameter, optional).
- `TemplateSummaryDto` and `TemplateDto` gain `Guid? CategoryId, string? CategoryName`.
- New: `SetTemplateCategoryRequest(Guid? CategoryId)`; `PUT /api/v1/templates/{id}/category` (TemplateAuthoring) → `TemplateDto`; operation `SetTemplateCategory`; audit `TemplateCategoryChanged` with `{ from, to }`.
- `ListAsync(int page, int pageSize, string? categoryId, CancellationToken ct)`: `GET /templates?categoryId=<guid>` or `categoryId=none`. A malformed value → 400.
- `DocumentCategoryDto.TemplateCount` is filled by counting templates per category.
- Validation errors: key `categoryId` with "Unknown category." or "This category is deactivated."

- [ ] **Step 1: Write failing tests:** `Create_WithCategory_ReturnsCategoryInDtoAndList`, `Create_WithoutCategory_StaysNull`, `Create_UnknownCategory_Returns400CategoryId`, `Create_DeactivatedCategory_Returns400CategoryId`, `SetCategory_ChangesClearsAndIsIdempotent` (clear with null; same value twice → one audit entry), `SetCategory_DeactivatedCategoryOnTemplateThatAlreadyHasIt_ListStillShowsName`, `List_FilterByCategory_AndNone`, `List_FilterMalformed_Returns400`, `CategoryTemplateCount_CountsAssignedTemplates`, `SetCategory_AsReader_Returns403`.
- [ ] **Step 2: Run** `dotnet test tests/Verso.Api.Tests --filter "TemplateCategory|RoleMatrix" -m:1`. Expected: FAIL.
- [ ] **Step 3: Implement.** Assigning the template's *current* category is allowed even if that category is deactivated (no change); assigning any other deactivated category is not. Join to the category for `CategoryName` in the summary projection (single query, no N+1).
- [ ] **Step 4: Update the contract:** `$env:VERSO_UPDATE_OPENAPI = "1"; dotnet test --filter OpenApiDocument`, review the `v1.json` diff (only the new/changed shapes), then `cd src/verso-web; npm run gen:api`.
- [ ] **Step 5: Run** `dotnet build Verso.slnx` and `dotnet test tests/Verso.Api.Tests -m:1`. Expected: PASS, including `ContractTests` and the generated-types test.
- [ ] **Step 6: Commit** `feat(templates): optional category on templates`.

### Task 4: Categories tab in the Configuration drawer

**Files:**
- Create: `src/verso-web/src/lib/api/documentCategories.ts`, `src/verso-web/src/features/categories/CategoriesPanel.tsx`, `CategoriesPanel.test.tsx`
- Modify: `ConfigurationDrawer.tsx` (+ its test), `templates.ts` (`setCategory(id, categoryId)`, `list` accepts `categoryId`)

**Interfaces:**
- `documentCategoriesApi = { list(includeInactive?, signal?), create(name), rename(id, name), deactivate(id), activate(id) }` using generated types.
- `ConfigurationTab` gains `'categories'`, label "Document categories". Place it **first** and make it the default tab, because it is the only real (server-backed) tab; Connections and Global variables are simulated.
- Panel: list with name, template count, Inactive pill; Add (inline form), Rename, Deactivate (confirm) / Activate; "Show inactive" toggle. Write controls hidden unless `usePermissions().templateAuthoring`. Server errors (`category.name_taken`) shown on the field.

- [ ] **Step 1: Write failing tests** (mock the API as `TemplateListPage.test.tsx` does): `lists categories with template counts`, `adds a category and shows it`, `shows the name-taken error under the field`, `deactivate asks first, then moves it to the inactive list`, `hides write controls without template authoring`, `renders a name with <script> as text`; drawer test: `has a Document categories tab and opens on it`.
- [ ] **Step 2: Run** `cd src/verso-web; npm test -- CategoriesPanel ConfigurationDrawer`. Expected: FAIL.
- [ ] **Step 3: Implement** reusing `Dialog`, `Field`, `Input` from the template list page's patterns.
- [ ] **Step 4: Run** the same tests plus `npm run typecheck`. Expected: PASS.
- [ ] **Step 5: Commit** `feat(web): manage document categories in the configuration drawer`.

### Task 5: Choosing and showing the category on templates

**Files:**
- Modify: `TemplateListPage.tsx` (`NewTemplateDialog`, card, filter) and its test; `designer/TemplateDesignerPage.tsx` and its test

**Interfaces:**
- Consumes: `documentCategoriesApi.list`, `templatesApi.create({ …, categoryId })`, `templatesApi.setCategory`.

- [ ] **Step 1: Write failing tests:** list page: `new template dialog has an optional Category select defaulting to None`, `creates with the chosen category`, `shows a category chip on the card`, `filter by category and Uncategorized`, `deactivated categories are not offered`; designer: `shows the current category and changes it`, `a template with a deactivated category still shows it`.
- [ ] **Step 2: Run** `npm test -- TemplateListPage TemplateDesignerPage`. Expected: FAIL.
- [ ] **Step 3: Implement.** Select lists active categories only (plus the template's current one in the designer even if inactive). Filter state lives in the URL query (`?category=`), as other list filters do if present; otherwise in component state. Match the v14 prototype look for chips.
- [ ] **Step 4: Run** `npm run typecheck; npm test; npm run build`. Expected: all PASS.
- [ ] **Step 5: Commit** `feat(web): pick and filter templates by category`.

### Task 6: Docs, close-out and full verification

**Files:**
- Create: `docs/adr/0013-document-categories.md` (Context, Decision, Consequences, as ADR 0008)
- Modify: `docs/api.md` (new routes, `categoryId` fields, errors), `docs/plan/2026-11-09-verso-mvp-plan.md` (entity + endpoint table rows), `CLAUDE.md` (add "Document categories (2026-11-16, ADR 0013 …) implemented; awaiting acceptance" to the Post-MVP line)

- [ ] **Step 1: Write the docs**, including the limitations: no delete, not carried by export/import, one category per template, flat list.
- [ ] **Step 2: Run** `powershell -ExecutionPolicy Bypass -File tools/ci.ps1 -NoInstall`. Expected: build, frontend, all test projects (incl. browser E2E) and vulnerable-package check PASS.
- [ ] **Step 3: Manual check** in the app: create two categories, create a template with one, change and clear it in the designer, deactivate the category and confirm the template still shows it.
- [ ] **Step 4: Commit** `docs: ADR 0013 document categories`.
- [ ] **Step 5: Report** (CLAUDE.md close-out): what was built, commands run with real results, acceptance mapping, limitations.

---

## Self-review notes

- Coverage: manage list (T2, T4), optional at creation (T3, T5), change later (T3, T5), filter (T3, T5), audit, roles, contract/docs (T3, T6), migration safety (T1).
- Types are consistent across tasks: `CategoryId`/`CategoryName`, `DocumentCategoryDto`, `SetTemplateCategory`, `DocumentCategories`.
- Deliberately out of scope (YAGNI): nesting, per-category permissions, categories in export/import, reporting by category, categories on workflows or executions.
