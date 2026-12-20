# ADR 0050: Shared images (a logo kept once, used by many templates), frozen when a template is published

- Status: accepted and implemented (2026-12-15); awaiting acceptance.
- Requested by the product owner on 2026-12-15: "in global variables i can have logo and add it to each template, when a logo changes to change to each template?". Offered two behaviours (frozen at publish with a one-click republish, or live); the owner chose **frozen at publish** the same day.
- New package: none. New endpoints: `GET` / `POST /api/v1/shared-images`, `GET` / `PUT /api/v1/shared-images/{key}`, `POST /api/v1/shared-images/{key}/republish`. `TemplateVersionDto` gains `images`. Migration `SharedImages`.

## Context

An Image element holds its picture inside the template's layout (a `data:` URI of up to ~500 KB). Twenty templates with the bank's logo hold twenty copies, and a new logo means editing and publishing every template. Global variables are a frontend-only mock-up (nothing is stored, no image type), so they can't carry it. Published template versions are immutable and runs record the exact versions they used, so a version must never start printing a different picture because someone uploaded a new one.

## Decision

1. **Shared images** (`templates.SharedImages`): a key (`^[a-z][a-z0-9-]{0,47}$`, unique, never changes), a name, and the current revision. Each picture uploaded is a new **revision** (`templates.SharedImageRevisions`: number, `image/png` or `image/jpeg`, bytes, size, SHA-256), never changed or deleted. Shared images are never deleted either: published versions keep pointing at their revisions.
2. **Pictures are checked** like the Image element's: a PNG or JPEG `data:` URI of at most 700,000 characters (~500 KB) whose first bytes really are PNG or JPEG. Uploading the same picture again (same SHA-256) is not a new revision.
3. **Layouts name them by key.** An image element has either its own `src` or `shared: "<key>"`, never both; at most 20 different shared images in one layout. The layout holds no picture for a shared image, so the template stays small.
4. **Frozen at publish.** `TemplateVersion.Images` (nullable JSON, key → revision id) is set when a version is published, including by the configuration import, from the current revision of each key its layout names. Publishing a layout that names a key with no shared image is refused (409 `template.shared_image_unknown`); the import keeps such a template as a draft and says why. `Images` is not part of `ContentHash`, as for `Formats` (ADR 0049).
5. **Who sees which picture.** A run's document (PDF and Word) uses the revisions frozen on its template version. Drafts, the HTML and PDF previews and the designer canvas use the current picture; the designer shows a published version with its frozen pictures. A key with no picture renders as an empty frame and the error `image.shared_missing` (a run's document step takes `failed`, a preview lists it).
6. **Republish.** `POST /api/v1/shared-images/{key}/republish` publishes again every template whose **latest** published version froze an older revision of this image: a new version with the same content, formats and other images, this image's current revision, and the next version number. Drafts are left as they are. Workflows whose document step uses the latest published version get the new picture from their next run; a workflow pinned to a version number keeps that version's picture (that is what pinning means). One transaction: if another publish takes a version number at the same moment, nothing is saved (409 `shared_image.republish_conflict`).
7. **Administrators only** create, replace, rename and republish (Administration policy); every signed-in role reads (the designer needs the list and the pictures). Audit: `SharedImageCreated`, `SharedImageReplaced` (revision numbers, size, SHA-256, never the picture), `SharedImageRenamed`, `SharedImageTemplatesRepublished`, and a `TemplatePublished` per republished template with `sharedImage` and `revision`. Ordinary publishing audits the frozen `sharedImages` too.
8. **Screens.** Configuration drawer, new **Shared images** tab (next to Global variables, which stays simulated): list with thumbnail, key, picture number, size, "used by N templates" and "N templates on an older picture"; administrators add (a file, or pasted base64: the bare base64 of a PNG / JPEG or a whole `data:image/...;base64,` value, its type read from its first bytes), replace the picture (a file, or "Paste base64…"), rename, and "Publish N templates with the new picture" after a confirmation. Template designer, Image element: "Picture: Upload a picture for this template / Use a shared image" and a dropdown of the shared images.

## Consequences

- "Used by" counts templates whose latest published version uses the image; drafts that name it are not counted.
- The configuration export carries the key, not the picture: the other environment needs a shared image with the same key before such a template can be published there.
- The least-privilege script denies DELETE on both tables and UPDATE on revisions.
- No delete, no per-environment variants, no SVG; images inside fixed-table cells are not possible (no image in cells at all).

## Addendum 1 (2026-12-19): several pictures at once

Owner request the same day on the Shared images tab: "should be multiple too". The tab always kept many images, one per Add image; the add form now also takes several files at once (frontend only, no API change): each file becomes its own shared image through the existing `POST /api/v1/shared-images`, one after the other, keyed and named after its file name (`Company Logo.png` → key `company-logo`, name "Company Logo"; a key that doesn't start with a letter gets `image-`, accents are dropped, a key already used gets `-2`, `-3`…). The page says how many were added and names each file it couldn't add with the reason (for example a picture over 500 KB). With one file, an empty key or name is filled in from the file name when it is chosen and can still be changed. Pasted base64 stays one picture at a time.
