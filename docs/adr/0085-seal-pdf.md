# ADR 0085: Seal PDF: sign the bank's own PDFs with the bank's certificate

- Status: **accepted** (2026-12-27: the owner said "proceed with the best approach", taken as a yes to question 1 and the defaults of 2 to 4); implemented the same day, awaiting acceptance. **Not tried with a real certificate, a hardware module, a real timestamp server, a PDF reader or a PAdES validator.**
- Requested by the product owner on 2026-12-27: customers sign documents, **and** the bank seals its own.
- Customer signing stays as ADR 0042 has it (Request e-signature, DocuSign). This ADR adds only the bank's seal.
- New package: none. Migration: none. New endpoint: none.

## Context

A PDF that leaves Verso carries nothing that proves it came from the bank or that it hasn't been changed. Verso records a SHA-256, but a recipient can't check that.

A digital seal solves this. The bank's certificate signs the PDF, and a PDF reader can show who sealed it and whether it changed afterwards. The common European format is PAdES (ETSI EN 319 142-1). Its first two levels are:

- **B-B:** the signature and the signing certificate.
- **B-T:** the same, plus a trusted timestamp that proves when the seal existed.

Under eIDAS, a **qualified** seal needs a qualified certificate and a key kept on a qualified device (QSCD). The software alone can't make a seal qualified. An **advanced** seal doesn't need either.

### What was tried

A throwaway program with PDFsharp 6.2.4 (already approved, ADR 0005) and a synthetic self-signed certificate showed:

| Question | Result |
|---|---|
| Can it add a signature made by our own code? | Yes, visible or invisible |
| Is the result PAdES? | Not by itself: it always writes the older name `adbe.pkcs7.detached` |
| Can that be corrected? | Yes. Saving with an empty signature, changing the name to `ETSI.CAdES.detached` (same length) and then signing gives a file whose signature verifies. Changing one byte makes the check fail |
| Can it sign a PDF that is already signed? | No. It rewrites the whole file, which breaks the earlier signature |

The check used .NET's own CMS code. **No PDF reader or independent PAdES validator has been tried.**

## Decision

### 1. The step

A new step `seal-pdf` ("Seal PDF"), in the Document group, with one port, `success`:

| Setting | Rule |
|---|---|
| `seal` | Key of a seal the administrator configured. Required |
| `reason` | Optional fixed text shown in the signature details, at most 100 characters. No `{{fields}}` |
| `fileName` | Output name pattern ending in `.pdf`. Empty keeps the document's name |

It takes the run's current PDF (at most 25 MB, SHA-256 checked) and stores a sealed copy as a new document. That copy becomes the run's current document, so Archive, Send email and the other steps use it.

The seal is **invisible on the page**; PDF readers show it in their signature panel. A template can print a line such as "This document is digitally sealed".

There is no `failed` port: the run's data can't cause a fault here.

### 2. The certificate stays outside Verso

Seals are set in the **Worker's configuration**, as file locations are (`FileOutput:Locations`):

```json
"Sealing": {
  "Seals": {
    "bank": {
      "Thumbprint": "<SHA-256 of the certificate>",
      "TimestampUrl": "",
      "Workflows": [ "monthly-statements", "invoices" ]
    }
  }
}
```

- The certificate and its private key are in the Windows certificate store (`LocalMachine\My`) of the Worker server. The key should be non-exportable, or on a hardware module that Windows can use through its key storage provider. Verso never sees, stores or logs a private key.
- **`Workflows` lists who may use the seal, and an empty list allows none.** Without this, any workflow author could issue documents under the bank's name.
- RSA keys of at least 3072 bits, or ECDSA P-256 or P-384. SHA-256 or stronger.
- The Worker checks that the certificate is within its dates, has a private key it can use and allows digital signatures.

### 3. Making the seal

1. PDFsharp adds an empty signature and saves the file.
2. Verso writes the PAdES name, hashes the file without the signature and builds the signature with `SignedCms`, including the signing-certificate attribute PAdES requires.
3. With a `TimestampUrl`, Verso asks that server (RFC 3161) for a timestamp and checks the answer. It sends **only a hash of the signature**, never the document.
4. Verso reads the finished file again and verifies the seal before storing it.

Without a timestamp the seal is B-B, with one it is B-T.

### 4. Order of steps

Changing a sealed PDF breaks its seal, so the designer and the Worker both check the order:

| Combination | Rule |
|---|---|
| Protect PDF **before** Seal PDF | Error: a locked PDF can't be sealed |
| Protect PDF or Combine PDFs **after** Seal PDF | Error: it would break the seal. Combine first, seal last |
| Document pack after Seal PDF | ZIP is fine; a combined PDF is an error |
| A PDF that already has a signature, such as one returned by DocuSign | Refused with `seal.already_signed`, so a customer's signature is never broken |
| Seal PDF before Request e-signature | Warning: whether DocuSign keeps an existing seal has not been checked |

So in this version the bank's seal and a customer's signature go on **different documents**. A document can't be both sealed and locked with a password.

### 5. Faults

| Code | Meaning | Retried |
|---|---|---|
| `seal.no_document`, `seal.not_pdf`, `seal.protected_pdf`, `seal.already_signed`, `seal.too_large` | The document can't be sealed | No |
| `seal.not_configured`, `seal.workflow_not_allowed` | The seal is unknown, or this workflow may not use it | No |
| `seal.certificate_missing`, `seal.certificate_expired`, `seal.certificate_unsuitable`, `seal.key_unavailable` | The certificate or its key can't be used | No |
| `seal.timestamp_failed` | The timestamp server didn't give a valid answer | Yes |
| `seal.verification_failed` | The finished file didn't verify; it is not stored | No |

Verso never falls back to an unsealed document, or to a seal without the configured timestamp. The step changes nothing outside Verso, so a resumed run reuses the sealed document it already made.

### 6. Test runs

A designer's test run **doesn't seal**: the step is simulated and the open document goes on. Otherwise an unapproved draft could produce a document that looks officially issued.

### 7. Audit

- `DocumentSealed`: document, source document, seal key, certificate thumbprint, level and timestamp time.
- The publish audit gains `pdfSeals` (seal key and reason).
- The step result holds the same facts and the certificate's expiry date. The run page shows them.
- The Worker logs a warning from 60 days before a certificate expires.

### 8. Where it lives

`IPdfSealer` in `Verso.Rendering`, implemented in `Verso.Rendering.PdfCombine`. The certificate lookup and the timestamp request go in Infrastructure, registered in the Worker only.

## Example

```
Generate PDF → Parallel branches
  Branch A: Seal PDF (bank) → Send email → Archive        (the statement, sealed by the bank)
  Branch B: Generate PDF (contract) → Request e-signature → Archive   (the contract, signed by the customer)
```

## Alternatives considered

- **Upload the certificate and key in Configuration,** encrypted with `Secrets__MasterKey`. Easier to set up, but the key to the bank's name would sit in the application database.
- **Add the seal at the end of the file (an incremental update).** This keeps earlier signatures, so the bank could seal a contract the customer signed. PDFsharp can't do it, so Verso would need its own PDF writer. It is the natural next stage if one document must carry both.
- **A remote sealing service from a trust provider.** The usual way to a qualified seal without a device in the bank. It needs a named provider and its own ADR.
- **Another PDF library.** iText is AGPL or commercial. Not needed for this scope.

## Consequences

- Recipients can check where a document came from and that it wasn't changed. Whether their reader shows the seal as **trusted** depends on the certificate: a self-signed or internal one is shown as unknown outside the bank.
- Verso can't promise that a seal is qualified. That depends on the certificate, the key's device and the provider, and the bank's legal team must confirm it.
- **Long-term proof is not covered.** B-LT and B-LTA store what is needed to check a seal years later. Documents kept for 7 or 10 years may need them.
- Every Worker server needs the certificate, or access to the same hardware module.
- **Not included:** visible seals, several seals on one document, sealing Word or XML files, and checking signatures on incoming documents.

## Tests

- **Sealer:** valid seals with RSA and ECDSA, one changed byte, already signed, locked and oversized files, and PDFs made by our own Chromium, Combine and Pack steps.
- **Certificates and timestamps:** missing, expired and unsuitable certificates; a scripted timestamp server with wrong, late and damaged answers.
- **Engine and designer:** allowed workflows, the order rules, resume, For each, test runs and the audit.
- **By hand, before acceptance:** open a sealed file in Adobe Acrobat Reader, and check a synthetic one with the European Commission's DSS validator.

## Implementation notes (2026-12-27)

- **Where the code is:** `Verso.Rendering` must stay free of cryptography, so `IPdfSealer` only places a signature in a PDF. The certificate, the signature and the timestamp are in `Verso.Infrastructure/Sealing` behind `IPdfSeals` (Application), registered in the Worker only.
- **`StoreLocation`** (`LocalMachine` by default, or `CurrentUser`) was added to a seal's settings.
- **`seal.invalid_pdf`** was added for a document that can't be read.
- **A timestamp** must match the hash and nonce, be within 10 minutes of the Worker's clock, and come from a certificate Windows trusts for timestamping. `http` addresses are allowed because the answer itself is signed.
- **The order rules** follow the document until a step makes another one. Combine PDFs and combined-PDF packs are an error anywhere after the seal, because they take every PDF of the run.
- **After a Wait for branches** the designer can't know which document goes on, so the Worker decides (`seal.already_signed`, `seal.protected_pdf`, and `seal.changed_after` when Protect PDF gets a sealed copy).
- **A ZIP pack** after the seal holds both the sealed copy and the open original.
- **On parallel branches**, a Combine PDFs step on another branch still takes every PDF of the run, so it can include the sealed copy's pages next to the original's. Put Combine PDFs before the branches.
- **Checked independently** with OpenSSL: the signature verifies over the sealed file's bytes, and fails with one byte changed.

## Open questions for the owner (answered 2026-12-27: 1 yes, 2 to 4 the defaults)

1. **May Verso seal documents with a bank certificate installed on the Worker servers?** This approval is needed. There is no default.
2. **Is a timestamp server allowed, and which one?** It is an external call that sends only a hash. Default: build the option and leave it off until a server is approved.
3. **Which level does the bank need, advanced or qualified?** Default: advanced. For qualified, legal and the trust provider must confirm the certificate and device.
4. **Must one document carry both the customer's signature and the bank's seal?** Default: no. If yes, the incremental update moves into this work.
