# Protect PDF Step Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A `protect-pdf` workflow step that encrypts the run's PDF with AES-256 under a generated or data-built password, so a later step can send the file and a second message (SMS or email) can carry the password.

**Architecture:** A pure contract `IPdfProtector` in `Verso.Rendering`, implemented with PDFsharp in `Verso.Rendering.PdfCombine` (Worker only). A generated password is *derived* from `Secrets:MasterKey` (HKDF, then HMAC over execution, node and iteration) through `IPdfPasswords` (Application contract, Infrastructure implementation). Nothing is stored, and a resumed run rebuilds the same password. The engine handler writes the encrypted copy as a new document, makes it the run's current document, and merges `{ password }` into the run data. GraphValidator blocks the password and the file going in the same email.

**Tech Stack:** .NET 10, PDFsharp 6.2.4 (`PdfSharp.Pdf.Security`), EF Core 10 (no migration), xUnit, React 19 + Vitest (icon only).

**Spec:** [docs/adr/0056-protect-pdf.md](../../adr/0056-protect-pdf.md)

## Global Constraints

- No new package, no migration, no new endpoint. The OpenAPI snapshot and `generated.ts` must stay unchanged (the `OpenApiDocument` test proves it).
- Encryption is AES-256 only: `document.SecurityHandler.SetEncryptionToV5(encryptMetadata: true)`.
- The password (generated or data-built) MUST NOT appear in step results, logs, events, audit, exception messages or DTOs. Messages name paths, never values.
- Generated password alphabet: `ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789` (57 characters). Length 8..32, default 12. HKDF info `verso-pdf-password-v1`. HMAC input `{executionId:N}|{nodeId}|{iteration}`.
- Data-built password: resolved length 4..128, no control characters, the template must hold at least one `{{field}}`.
- Source PDF limit 50 MB (`ProtectPdfStep.MaxBytes = 50 * 1024 * 1024`).
- `resultName` default `protection`, pattern `^[A-Za-z][A-Za-z0-9_]{0,63}$`.
- Owner password: 32 random characters from `RandomNumberGenerator`, never kept.
- Error codes, exactly: `protect.no_document`, `protect.not_pdf`, `protect.invalid_pdf`, `protect.too_large`, `protect.no_master_key`, `protect.restore`, `protect.password_missing`, `protect.password_length`, `protect.password_invalid`, `protect.fixed_password`, `protect.password_with_document`, `protect.password_used_elsewhere`, `protect.archive_after`, `protect.pack_after`, `protect.password_in_file_name`, `data.protect_invalid`.
- Commands are run from PowerShell (memory: Git Bash breaks Vitest). Per CLAUDE.md, report the commands and their actual results.

## Review Focus

1. **The password leaks into a persisted string.** A `StepException` message, a step result, a log line or a `pattern.Missing` warning must never hold the value. Task 4 asserts that the password text is absent from the serialized execution (steps, events, failure message) and from the audit rows.
2. **A resumed run after an Approval between Protect PDF and Send SMS.** The data must again hold the same password, or the SMS would carry nothing. Task 4: run, park on an Approval, resume, and assert that the SMS fake received the identical password both times.
3. **Run Protect PDF twice on the same path, or on an already-protected PDF.** PDFsharp can't open an encrypted PDF without its password, so the step must give `protect.invalid_pdf` rather than an unhandled exception. Task 1 pins this.
4. **The current document is a DOCX, an HTML email or a ZIP pack.** Expect `protect.not_pdf`, not a PDFsharp crash. Task 4 pins this.
5. **For each loop.** Each item must get its own password, because the iteration is in the HMAC input, and the protected document must be found per iteration. Task 2 pins that iterations differ. Task 4 pins two items, each with its own document.

---

### Task 1: `IPdfProtector` contract and PDFsharp implementation

**Files:**
- Create: `src/Verso.Rendering/IPdfProtector.cs`
- Create: `src/Verso.Rendering.PdfCombine/PdfSharpProtector.cs`
- Test: `tests/Verso.UnitTests/PdfCombine/PdfProtectTests.cs`

**Interfaces:**
- Produces:
  - `public interface IPdfProtector { byte[] Protect(byte[] pdf, PdfProtection options); }`
  - `public sealed record PdfProtection(string UserPassword, bool AllowPrint, bool AllowCopy);`
  - `public sealed class PdfProtectException(string message) : Exception(message);`: the message never holds the password.
  - `public sealed class PdfSharpProtector : IPdfProtector`

- [ ] **Step 1: Write the failing tests.** Make the input PDF the way `PdfCombineTests` does, a one-page document saved with PDFsharp, and read the output back with `PdfReader.Open(stream, password, PdfDocumentOpenMode.Import)`:
  - `Protected_pdf_opens_with_the_password_and_keeps_its_pages`: page count equal to the input's; `doc.SecuritySettings.IsEncrypted` is true.
  - `Protected_pdf_does_not_open_without_the_password`: `PdfReader.Open(stream, PdfDocumentOpenMode.Import)` throws (`PdfReaderException` or `InvalidOperationException`; assert `Assert.ThrowsAny<Exception>`).
  - `Permissions_follow_the_options`: with `AllowPrint: true, AllowCopy: false`, when reopened with the **owner** password unknown and the user password given, `SecuritySettings.PermitPrint` is true and `PermitExtractContent` is false. If PDFsharp does not report permissions after opening with the user password, assert on the `/P` value of the trailer's `/Encrypt` dictionary instead (print bit 3 set, copy bit 5 clear).
  - `Uses_aes_256`: the `/Encrypt` dictionary has `/V 5` and `/R 6`.
  - `An_encrypted_pdf_is_refused`: protecting the output again throws `PdfProtectException`.
  - `Not_a_pdf_is_refused`: `"hello"u8.ToArray()` throws `PdfProtectException`.
  - `Exception_message_never_holds_the_password`: with password `"S3cret-Value"`, the caught exception's message does not contain it.

- [ ] **Step 2: Run them and see them fail.** Run: `dotnet test tests/Verso.UnitTests --filter PdfProtectTests`. Expected: build failure (the types don't exist).

- [ ] **Step 3: Implement `PdfSharpProtector.Protect`.**
  - Open the PDF with `PdfReader.Open(new MemoryStream(pdf, writable: false), PdfDocumentOpenMode.Modify)`. Catch the same exception set `PdfSharpCombiner` catches and throw `PdfProtectException("The document can't be read as a PDF, or it is already protected.")`.
  - Set `SecuritySettings.UserPassword`, and set `OwnerPassword` to 32 characters from `RandomNumberGenerator.GetString(alphabet, 32)`.
  - Set `PermitPrint` and `PermitFullQualityPrint` to `AllowPrint`, and `PermitExtractContent` to `AllowCopy`. Set `PermitModifyDocument`, `PermitAnnotations`, `PermitAssembleDocument` and `PermitFormsFill` to false.
  - Call `SecurityHandler.SetEncryptionToV5(true)`, then save to a `MemoryStream`.

- [ ] **Step 4: Run the tests and see them pass.** Run: `dotnet test tests/Verso.UnitTests --filter PdfProtectTests`. Expected: 7 passed.

- [ ] **Step 5: Commit.** `git commit -m "Protect PDF: AES-256 PDF protector (ADR 0056)"`

---

### Task 2: Derived passwords (`IPdfPasswords`)

**Files:**
- Create: `src/Verso.Application/Executions/ProtectPdfStep.cs` (the derivation part. Task 3 adds the settings helpers to the same static class.)
- Create: `src/Verso.Infrastructure/Security/MasterKeyPdfPasswords.cs`
- Modify: `src/Verso.Infrastructure/DependencyInjection.cs:39` (register it next to `ISecretProtector`)
- Test: `tests/Verso.UnitTests/Executions/ProtectPdfPasswordTests.cs`

**Interfaces:**
- Produces:
  - `public interface IPdfPasswords { bool IsConfigured { get; } string Derive(Guid executionId, string nodeId, int iteration, int length); string KeyId { get; } }` in `Verso.Application.Executions`.
  - `public static class ProtectPdfStep` with `public const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";` and `public static string DerivePassword(ReadOnlySpan<byte> subkey, Guid executionId, string nodeId, int iteration, int length)` and `public static string KeyIdOf(ReadOnlySpan<byte> subkey)`. These are pure, so the unit tests reach them without Infrastructure.
  - `MasterKeyPdfPasswords(string? masterKeyBase64) : IPdfPasswords`. The subkey is `HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, 32, salt: [], info: "verso-pdf-password-v1"u8)`. It reads the master key the same way `AesGcmSecretProtector` does (base64, 32 bytes). `IsConfigured` is false otherwise, and `Derive` then throws `InvalidOperationException`.

- [ ] **Step 1: Write the failing tests.**
  - `Same_input_gives_the_same_password`
  - `Iteration_node_and_execution_each_change_the_password`: three comparisons.
  - `Password_has_the_asked_length_and_only_alphabet_characters`: for lengths 8, 12 and 32.
  - `Different_subkeys_give_different_passwords_and_key_ids`
  - `Key_id_is_16_lowercase_hex_and_stable`
  - `Distribution_uses_the_whole_alphabet`: across 2,000 derived 12-character passwords, every one of the 57 characters appears.

- [ ] **Step 2: Run them and see them fail.** Run: `dotnet test tests/Verso.UnitTests --filter ProtectPdfPasswordTests`. Expected: build failure.

- [ ] **Step 3: Implement `DerivePassword` and `KeyIdOf`.** HMAC-SHA256 over the UTF-8 bytes of `$"{executionId:N}|{nodeId}|{iteration}"`, then `|{counter}` for counter 1, 2, … when more bytes are needed. Take each byte `b < 228` as `Alphabet[b % 57]` and skip the others. `KeyIdOf` is the first 16 lowercase hex characters of `HMACSHA256(subkey, "verso-pdf-password-key-id"u8)`. Then implement `MasterKeyPdfPasswords` and register it in Infrastructure DI as `services.AddSingleton<Application.Executions.IPdfPasswords>(new Security.MasterKeyPdfPasswords(configuration["Secrets:MasterKey"]));`.

- [ ] **Step 4: Run the tests and see them pass.** Run: `dotnet test tests/Verso.UnitTests --filter ProtectPdfPasswordTests`. Expected: 6 passed.

- [ ] **Step 5: Commit.** `git commit -m "Protect PDF: passwords derived from the master key (ADR 0056)"`

---

### Task 3: Node catalog entry, settings helpers and GraphValidator checks

**Files:**
- Modify: `src/Verso.Application/Workflows/NodeCatalog.cs`
  - add `public const string ProtectPdf = "protect-pdf";` next to `CombinePdfs` (line 66);
  - add it to `ProducesDocument` (line 102);
  - add `PdfPasswordModes` (`generated` → "Generated by Verso", `data` → "Built from the run's data");
  - add a `Node(ProtectPdf, "Protect PDF", "doc", …)` entry after Combine PDFs (line 1084);
  - update the class summary's type list.
- Modify: `src/Verso.Application/Executions/ProtectPdfStep.cs`: add the settings helpers.
- Modify: `src/Verso.Application/Workflows/GraphValidator.cs`
  - the port message near line 447;
  - a `case NodeCatalog.ProtectPdf:` in the per-node switch near line 845;
  - three graph-level checks next to `DraftReviewProblem` (line 328).
- Test: `tests/Verso.UnitTests/Workflows/ProtectPdfNodeTests.cs`

**Interfaces:**
- Consumes: `ProtectPdfStep.Alphabet` (Task 2).
- Produces, on `ProtectPdfStep`:
  - `const string Generated = "generated", FromData = "data", DefaultResultName = "protection", Success = "success", Failed = "failed"`
  - `const int MinLength = 8, MaxLength = 32, DefaultLength = 12, MinDataLength = 4, MaxDataLength = 128, MaxBytes = 50 * 1024 * 1024`
  - `static string Mode(JsonElement config)`: `generated` when missing or unknown.
  - `static int Length(JsonElement config)`: clamped to 8..32, default 12.
  - `static string ResultName(JsonElement config)`: default `protection`.
  - `static bool AllowPrint(JsonElement config)`: default true.
  - `static bool AllowCopy(JsonElement config)`: default false.
  - `static string Text(JsonElement config, string name)`
  - `static string? ValidateTemplate(string template)`: null when the template holds a `{{field}}`, otherwise the `protect.fixed_password` message.
  - `static (string? Password, string? Code, string? Message) ResolveDataPassword(JsonElement config, JsonElement data, FormatOptions formats)`: uses `PatternText.Resolve`. `pattern.Missing` gives `protect.password_missing` (the message lists the paths), a length outside 4..128 gives `protect.password_length`, and `char.IsControl` gives `protect.password_invalid`.

Schema of the node (ports `success` "Success" required, `failed` "Failed" optional). Default config: `{ "password": "generated", "length": 12, "resultName": "protection", "allowPrint": true, "allowCopy": false, "fileName": "" }`.

| Property | Schema |
|---|---|
| `password` | enum of `PdfPasswordModes` |
| `length` | integer 8..32, `x-showWhen { field: password, equals: generated }` |
| `passwordTemplate` | string, `x-widget: pattern`, maxLength 200, `x-showWhen` equals `data` |
| `resultName` | string with the pattern from Global Constraints, `x-showWhen` equals `generated` |
| `allowPrint`, `allowCopy` | boolean |
| `fileName` | string, maxLength 200, `x-widget: pattern` |

Node description (copy): "Locks the run's PDF with a password (AES-256); the locked copy is what later steps send or archive. Generated: Verso makes a password for each document and puts it in the data as {{protection.password}} for a Send SMS or a second Send email (SMS is safer: anyone who can read the mailbox gets both emails). From the data: a value the customer already knows, such as a date of birth. Print and copy restrictions are honoured by most PDF readers but can't be enforced."

- [ ] **Step 1: Write the failing tests** (follow `MetadataFileStepTests` / `SendSmsNodeTests` for building a definition and calling the validator):
  - `Catalog_has_protect_pdf_with_success_and_failed_ports_and_produces_a_document`
  - `Data_mode_without_a_field_is_an_error_fixed_password`: template `"Secret123"` gives an error with code `protect.fixed_password` on field `passwordTemplate`.
  - `Data_mode_with_a_field_is_valid`
  - `Send_email_attaching_the_document_with_the_password_in_its_body_is_an_error`: Protect PDF → Send email `{ attach: "document", body: "Your password {{protection.password}}" }` gives an error `protect.password_with_document` on the Send email node.
  - `Second_send_email_without_attachment_carrying_the_password_is_valid`
  - `Custom_result_name_is_followed`: `resultName: "lock"` with `{{lock.password}}` in an attaching email is an error.
  - `Password_in_write_database_is_a_warning_password_used_elsewhere`
  - `Archive_after_protect_is_a_warning_archive_after`, and `Archive_before_protect_is_not`.
  - `Unconnected_failed_port_message_mentions_the_password`
  - `ResolveDataPassword_missing_value_names_the_path_not_a_value`
  - `ResolveDataPassword_too_short_is_password_length`
  - `ResolveDataPassword_control_character_is_password_invalid`

- [ ] **Step 2: Run them and see them fail.** Run: `dotnet test tests/Verso.UnitTests --filter ProtectPdfNodeTests`. Expected: build failure or assertion failures.

- [ ] **Step 3: Implement.**
  - The password-path checks look for the substring `"{resultName}.password"` in the raw JSON text of a node's config (`node.Config.GetRawText()`). Send email nodes are checked on `subject` and `body` only.
  - `protect.archive_after` needs the nodes reachable from the Protect PDF node: a BFS over `definition.Edges` by source and target. Reuse an existing reachability helper in `GraphValidator` if there is one.
  - Severity: `protect.password_with_document` and `protect.fixed_password` are errors; the other two are warnings.

- [ ] **Step 4: Run the tests and see them pass.** Run: `dotnet test tests/Verso.UnitTests --filter "ProtectPdfNodeTests|GraphValidatorTests"`. Expected: all pass (the existing GraphValidator tests unchanged).

- [ ] **Step 5: Commit.** `git commit -m "Protect PDF: node catalog entry and design-time checks (ADR 0056)"`

---

### Task 4: Engine handler, restore and Worker wiring

**Files:**
- Modify: `src/Verso.Application/Executions/ExecutionEngine.cs`
  - constructor (line 37): add `IPdfProtector protector, IPdfPasswords passwords`;
  - the dispatch (line 838): `NodeCatalog.ProtectPdf => ProtectPdfAsync(run, node, ct)`;
  - the unconnected-`failed` rejection list (lines 603 and 3580): the code `data.protect_invalid`;
  - `RestoreAsync` (line 3175): after `ProducesDocument` sets `run.Document`, a ProtectPdf node in `generated` mode re-merges the password.
- Modify: `src/Verso.Worker/Program.cs:38`: `builder.Services.AddSingleton<IPdfProtector, PdfSharpProtector>();`
- Modify: `tests/Verso.Api.Tests/ExecutionTestKit.cs`
  - `RunEngineAsync` gets optional `IPdfProtector? protector = null, IPdfPasswords? passwords = null`;
  - new fakes `FakePdfProtector` (returns the input bytes with `"%PROTECTED"` appended and records every `PdfProtection` it got; a settable `Refuse` flag makes it throw `PdfProtectException`) and `FakePdfPasswords` (deterministic `"Pw-" + iteration + "-" + nodeId`, `KeyId` settable).
- Modify: `tests/Verso.Api.Tests/ExecutionWorkerEndToEndTests.cs:49` and `tests/Verso.Api.Tests/QueryDatabaseWiringTests.cs:48,309`: register `FakePdfProtector` and `FakePdfPasswords`.
- Test: `tests/Verso.Api.Tests/ProtectPdfExecutionTests.cs` (modelled on `ExecutionCombineTests.cs`).

**Interfaces:**
- Consumes:
  - `IPdfProtector`, `PdfProtection`, `PdfProtectException` (Task 1);
  - `IPdfPasswords` (Task 2);
  - `ProtectPdfStep.*` (Task 3).
- Produces: `private async Task<Outcome> ProtectPdfAsync(Run run, Workflows.WorkflowNode node, CancellationToken ct)`. Result object fields exactly: `documentId, fileName, sizeBytes, sha256, sourceDocumentId, password (mode), encryption ("AES-256"), allowPrint, allowCopy, keyId (generated only, else null), warnings`.

Handler order:
1. `FindDocumentAsync(execution.Id, node.Id, run.Iteration)`. If one exists, reuse it, set `run.Document`, re-derive and merge (generated mode), and return `success`.
2. Check `run.Document`:
   - null gives `protect.no_document`;
   - `ContentType != Document.PdfContentType` gives `protect.not_pdf`;
   - `SizeBytes > MaxBytes` gives `protect.too_large`.
   All three are `StepException` with `retryable: false`.
3. Find the password.
   - **Data mode:** `ResolveDataPassword`. A failure gives `Outcome("failed", new { issues = [{ code, message }] })`.
   - **Generated mode:** `!passwords.IsConfigured` gives `protect.no_master_key` (not retryable). Otherwise `Derive(execution.Id, node.Id, run.Iteration, Length)`.
4. Read the source from `store` and check its SHA-256, exactly as in `SendEmailAsync` (`storage.missing` / `storage.integrity`, retryable).
5. Call `protector.Protect`. A `PdfProtectException` gives `protect.invalid_pdf`, not retryable.
6. Write the result to `DocumentKeys.Staging(execution.Id, node.Id, run.Iteration, DocumentNames.Pdf)`. Call `Document.Generate(… templateVersionId: null, fileName …, contentType: Document.PdfContentType)`. The file name comes from `PatternText.Resolve(fileName)`; when it is empty, use the source's `FileName`. Then `db.Documents.Add` and `run.Document = document`.
7. Generated mode: `run.Data = WithResult(run.Data, ResultName, new JsonObject { ["password"] = pw }, "protect.data_not_object")`.

Restore (generated mode):
- If the saved result's `keyId` differs from `passwords.KeyId`, or `!passwords.IsConfigured`, throw `StepException("protect.restore", $"Step '{node.Title}' locked the document before, but the master key has changed since, so its password can't be given again.", retryable: false)`.
- Otherwise derive the password and merge it.

- [ ] **Step 1: Write the failing tests:**
  - `Generated_password_protects_the_pdf_and_reaches_the_sms_text`: Generate PDF → Protect PDF → Send SMS `text: "Pw {{protection.password}}"`. The SMS fake's text equals `"Pw " + FakePdfPasswords` value. A second document exists with `NodeId` = the protect node, it is the one an attaching Send email sent, and the protector received that password with `AllowPrint` true and `AllowCopy` false.
  - `Password_never_persisted`: after the run, the serialized `GET /api/v1/executions/{id}`, `/events` and every `AuditEntries` row's details do not contain the password string.
  - `Data_password_from_the_run_data`: `passwordTemplate: "{{customer.dob}}"` with `dob: "19800101"`. The protector got `"19800101"`, and the data has no `protection` field (a later Send SMS with `{{protection.password}}` gets a missing-value warning).
  - `Data_password_missing_value_takes_failed_and_unconnected_ends_rejected_data_protect_invalid`
  - `No_document_fails_protect_no_document`
  - `Docx_document_fails_protect_not_pdf`
  - `Protector_refusal_fails_protect_invalid_pdf_not_retried`
  - `No_master_key_fails_protect_no_master_key`
  - `Resume_after_approval_rebuilds_the_same_password`: Generate → Protect → Approval → Send SMS. Approve via the API, run the engine again, and the SMS text has the same password.
  - `Resume_with_a_changed_master_key_fails_protect_restore`: change the fake's `KeyId` before the second engine run.
  - `For_each_items_get_their_own_document_and_password`
  - `Test_run_protects_for_real_and_simulates_the_sms`: via `POST /api/v1/workflows/{id}/test-runs`.

- [ ] **Step 2: Run them and see them fail.** Run: `dotnet test tests/Verso.Api.Tests --filter ProtectPdfExecutionTests`. Expected: build failure.

- [ ] **Step 3: Implement** the constructor change, the handler, the restore branch, the rejected-code mappings and the Worker registration.

- [ ] **Step 4: Run the tests and see them pass.** Run: `dotnet test tests/Verso.Api.Tests --filter "ProtectPdfExecutionTests|ExecutionCombineTests|ExecutionWorkerEndToEndTests|QueryDatabaseWiringTests|TestRun"`. Expected: all pass.

- [ ] **Step 5: Commit.** `git commit -m "Protect PDF: engine step, restore and Worker wiring (ADR 0056)"`

---

### Task 5: Publish audit `pdfProtections`

**Files:**
- Modify: `src/Verso.Application/Workflows/WorkflowService.cs`: build the list next to `metadataFiles` (line 572) and add `details["pdfProtections"]` next to line 725.
- Test: `tests/Verso.Api.Tests/WorkflowApiTests.cs` (one new test next to the metadata-file publish-audit test).

**Interfaces:**
- Consumes: `ProtectPdfStep.Mode/Length/Text/AllowPrint/AllowCopy` (Task 3).
- Produces: the audit details entry `pdfProtections: [{ nodeId, password, length, passwordTemplate, allowPrint, allowCopy }]`. `length` is null in data mode and `passwordTemplate` is null in generated mode.

- [ ] **Step 1: Write the failing test** `Publish_audit_records_pdf_protections_without_values`. Publish a workflow with a data-mode step `{{customer.dob}}`. The `WorkflowPublished` audit details hold `pdfProtections[0].passwordTemplate == "{{customer.dob}}"` and `password == "data"`.
- [ ] **Step 2: Run it and see it fail.** Run: `dotnet test tests/Verso.Api.Tests --filter Publish_audit_records_pdf_protections`. Expected: FAIL (the key is missing).
- [ ] **Step 3: Implement** it, following the `metadataFiles` block.
- [ ] **Step 4: Run it and see it pass.** Same command. Expected: PASS.
- [ ] **Step 5: Commit.** `git commit -m "Protect PDF: publish audit (ADR 0056)"`

---

### Task 6: Designer icon, docs and status

**Files:**
- Modify: `src/verso-web/src/features/workflows/designer/NodeCard.tsx:2,61`: import `FileLock` from `lucide-react` and add `'protect-pdf': FileLock,`.
- Test: `src/verso-web/src/features/workflows/designer/WorkflowDesignerPage.test.tsx`
  - add a `protect-pdf` entry to the test catalog (near line 266);
  - one test: adding it from the palette and choosing "Built from the run's data" shows the Password field and hides Length (`x-showWhen`).
- Create: `docs/samples/protect-pdf-demo.md`. A workflow Generate PDF → Archive → Protect PDF → Send email (attach) → Send SMS with `{{protection.password}}`, plus the data-mode variant. Synthetic data only.
- Modify: `docs/runbook.md`: Generated passwords come from `Secrets:MasterKey`; rotating it fails runs waiting between Protect PDF and their message with `protect.restore`.
- Modify: `CLAUDE.md`
  - a new "Post-MVP" entry for ADR 0056 (implemented; awaiting acceptance);
  - in the Stack line for PDFsharp, add "also encrypts PDFs for the Protect PDF step (ADR 0056)".
- Modify: `docs/adr/0056-protect-pdf.md`: set Status to "accepted and implemented (date); awaiting acceptance" once built.

- [ ] **Step 1: Write the failing frontend test** `protect pdf shows the password field only for data passwords`.
- [ ] **Step 2: Run it and see it fail.** Run (PowerShell): `cd src/verso-web; npx vitest run src/features/workflows/designer/WorkflowDesignerPage.test.tsx -t "protect pdf"`. Expected: FAIL.
- [ ] **Step 3: Implement** the icon, then write the docs.
- [ ] **Step 4: Run it and see it pass.** Run (PowerShell): `cd src/verso-web; npm run typecheck; npx vitest run src/features/workflows/designer/WorkflowDesignerPage.test.tsx`. Expected: typecheck clean, all pass.
- [ ] **Step 5: Commit.** `git commit -m "Protect PDF: designer icon, sample and docs (ADR 0056)"`

---

### Task 7: Full verification

- [ ] **Step 1:** Run (PowerShell): `$env:VERSO_UPDATE_OPENAPI = $null; dotnet test tests/Verso.Api.Tests --filter OpenApiDocument`. Expected: PASS with no snapshot change (`git status` shows `docs/openapi/v1.json` untouched).
- [ ] **Step 2:** Run (PowerShell): `powershell -ExecutionPolicy Bypass -File tools/ci.ps1 -NoInstall`. Expected: build, frontend, every test project including E2E, and the vulnerable-packages check all pass. Report the totals.
- [ ] **Step 3 (manual):** Start the API and Worker against the dev database with `Secrets__MasterKey` set. Submit the sample from `docs/samples/protect-pdf-demo.md`. Download the protected document from the run page and confirm:
  - a PDF reader asks for a password;
  - the password from the SMS connection's simulated test-run note, or from a Send email to a local SMTP sink, opens it;
  - printing works and copying text is refused.
  Report what was and wasn't checked.
- [ ] **Step 4:** Write the milestone close-out (what was built, commands and results, acceptance against ADR 0056, limitations: advisory permissions, no "show password again", AES-256 only).
