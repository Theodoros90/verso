# ADR 0098: Read files from Azure Blob Storage

- Status: **approved** (2026-12-31). Stage 1 is built and was accepted the same day (see [Stage 1 as built](#stage-1-as-built)). Stage 2 is built and was accepted the same day (see [Stage 2 as built](#stage-2-as-built)).
- Requested by the product owner on 2026-12-31: "dose the app support Azure Blob Storage Retrieve files from Azure?", then "yes, write the ADR for Azure Blob Storage", then "yes proceed" to reading from Azure Blob Storage with the defaults below and building stage 1, then "build stage 2, Get Azure Blob file".
- Builds on [ADR 0017](0017-api-connections.md) (network rules), [ADR 0023](0023-file-upload-step.md) (a file that starts a run), [ADR 0095](0095-several-inputs-of-one-kind.md) (poll state per step) and [ADR 0097](0097-sharepoint-files-and-lists.md) (files that stay where they are), whose rules apply wherever this ADR doesn't say otherwise.
- New package: none. New approval, given on 2026-12-31: reading from Azure Blob Storage with GET requests only.

## Context

Verso can't take a file from Azure Blob Storage. The existing steps don't cover it:

- **Fetch from API** (ADR 0021) accepts only JSON up to 256 KB. Blob Storage answers a listing in XML and a download with the file itself.
- **SFTP folder input** (ADR 0044) might work with an account that has SFTP switched on. It reads data files only, not PDFs or images, and needs write permission to move them.

Blob Storage differs from SharePoint in ways that matter here:

- A file has no id of its own. **Its name is its identity**, and names are case-sensitive.
- Folders are usually only part of the name (`inbound/loans/a.pdf`). Accounts with a hierarchical namespace have real ones.
- Containers are often filled by programs and never emptied, so they can grow large.

## Decision

Verso **reads** files from Azure Blob Storage through its REST API, in the Worker only. It never writes, moves, deletes, tags or changes the tier of anything there.

### 1. Azure Blob connections

Administrators add them in Configuration, Connections, authentication "Azure Blob Storage" (`connections.AzureBlobConnections`):

- key, name, tenant id, client id, and a client secret that is write-only and encrypted with `Secrets__MasterKey`;
- **storage account**: its name only (3 to 24 lowercase letters and digits). Verso builds the address, so nobody types a host;
- **containers**: 1 to 20 names. A step can choose only from this list;
- **"Allow workflows to read"** (`allowReading`), off by default, audited `AzureBlobConnectionReadingChanged`.

Connections are deactivated, never deleted. **Test connection** signs in and asks each container for a listing of one entry, which it discards. It reads no file.

**The role in Azure is the real protection.** The bank should give the Entra application **Storage Blob Data Reader** on each listed container, not on the whole account.

Account keys and shared access signatures (SAS) are not supported. An account key gives full access to the account, and a SAS is a password inside an address.

### 2. Network rules

- Sign-in goes only to `login.microsoftonline.com`, and data requests only to `<account>.blob.core.windows.net`. National clouds and Azure DNS zone addresses (`*.blob.storage.azure.net`) are not supported.
- https with TLS 1.2 or 1.3 only, and no redirect is followed.
- Loopback and link-local addresses are refused. Private addresses are allowed, so an account behind a private endpoint works when the Worker can resolve and reach it.
- The XML answers are read with DTDs refused and a size limit.
- After 429 or 503 Verso waits at least as long as a `Retry-After` header says, if there is one.

### 3. Azure Blob input (`azure-blob-folder`)

It starts one run per new file in a folder of a container.

- **Settings:** connection, container, folder (empty = the top), include sub-folders (off by default), file pattern, accepted types, largest file (1, 10 or 25 MB), and how often to check, as for SharePoint. The pattern is compared with the last part of the name.
- **File checks** are those of File upload: type by extension and leading bytes, size, not empty. ZIP, 7z and RAR files are refused.
- **Files stay where they are.** Verso remembers each file it has dealt with in `ingestion.AzureBlobItems`, as a fingerprint without the name.
- **Files already there** (`existing`): `skip` (default) or `run`.
- **A file replaced later** (`changed`): `ignore` (default) or `run-again`. Because the name is the identity, a file deleted and uploaded again under the same name counts as a changed file. **A sender that reuses one name, such as `daily.csv`, needs `run-again`.**
- **What counts as changed:** a different size or MD5. When Azure holds no MD5 for the file, its ETag is used, which can also change when only the file's metadata changes.
- **Waiting:** a new or changed file must be unchanged for one minute. A sender that writes slowly in several steps should write under another name and rename when done.
- **Reading:** the download asks for exactly the version that was listed (`If-Match`). If it has changed since, Verso leaves it for the next check. When Azure sends an MD5, the bytes are checked against it.
- **Only block blobs** are read. Append and page blobs are refused (`azureblob.kind_unsupported`). Folder entries are ignored.
- **Archived files** are refused (`azureblob.archived`), and tried again once someone has brought them back to an online tier. Verso never does that itself.
- **The run** gets the same data as an uploaded file, plus `azureBlob { account, container, folder, name, modifiedAt }`. The bytes are staged as a new kind of upload, so Extract fields, Classify document and Human review can use the file. Started by `verso.azure-blob-folder`.
- **Limits:** 25 new files per check and 20,000 entries in the folder, sub-folders included when they are read. That is higher than SharePoint's 5,000 because containers are seldom emptied and Azure lists 5,000 per page. A larger folder fails with `azureblob.folder_too_large`, so files are never missed silently. The bank should let an Azure lifecycle rule remove old files.

### 4. Get Azure Blob file (`get-azure-blob-file`)

It fetches one file during a run. Ports `found`, `not-found` and `failed`.

It works as Get SharePoint file does (ADR 0097, point 4 and "Stage 2 as built"): a path with `{{data.path}}` pieces that can't add a folder, accepted types, largest file and a result name. The file is copied into the document store with its SHA-256, a PDF becomes the run's document, text files give `content`, and a resumed run uses the stored copy. Differences:

- capitals in the path matter;
- an archived file or one that isn't a block blob takes `failed`;
- unconnected, `failed` ends the run Rejected `data.azureblob_invalid`.

Extract fields, Classify document and Run AI prompt get the document source **"File from Azure Blob"**, and Human review shows that file.

### 5. Malware

Verso doesn't scan files, and by default nothing tells it whether Azure did.

Microsoft Defender for Storage can write its result as index tags on the file, but Storage Blob Data Reader can't read tags. The built-in role Microsoft names for that is Storage Blob Data Owner, which can also write and delete. Checking the result would need a custom role with only the extra permission `blobs/tags/read`. Microsoft also says people who may change tags can change the result.

The first version leaves this out. If the bank uses Defender for Storage, a connection switch "Only files marked clean" can follow as an addendum (question 5).

### 6. What is recorded

- Publish audit `azureBlobReads`: connection, container, folder or path template, and pattern.
- `AzureBlobFilesReceived` and `AzureBlobFileRejected` hold counts and reasons only. `AzureBlobPollFailed` is written once per outage.
- `AzureBlobFileFetched` holds the run, connection, size and SHA-256.
- File names, contents and access tokens never go to logs or audit.

Test runs use the author's sample data for the input. Get Azure Blob file really reads.

## Stages

Each stage can be used and accepted on its own.

1. **Connections and the Azure Blob input** (points 1 to 3).
2. **Get Azure Blob file** (point 4).

Stage 1 adds the tables `connections.AzureBlobConnections`, `ingestion.AzureBlobWatches` and `ingestion.AzureBlobItems`, their grants, administrator endpoints under `/api/v1/azure-blob-connections`, and `/api/v1/azure-blob-connection-options` for authors. The migration only adds; deleting a workflow that never ran (ADR 0057) must remove the new watch row too. The client goes in `Verso.Infrastructure`, registered by the Worker only. Stage 2 should need no migration.

## Alternatives

- **The Azure SDK** (`Azure.Storage.Blobs`, `Azure.Identity`): well maintained, but several packages to approve for a sign-in and two kinds of GET request.
- **Managed identity instead of a client secret:** no secret to renew, but it needs the Worker to run in Azure or on a server joined to Azure Arc. Worth adding if the bank hosts it that way.
- **Azure Event Grid** instead of listing: finds files sooner and suits huge containers, but needs an address Azure can reach, or a queue to read and empty.
- **Moving files after a run starts:** needs write permission, and in Blob Storage a move is usually a copy and a delete.
- **AzCopy with the Folder input:** possible today without new code, but a separate job to run and watch.

## Consequences

- Whoever can publish a workflow can read whatever the connection's login can read in the listed containers. Files come into Verso and are kept like any other run data.
- Files come from outside Verso's control, without malware scanning (point 5).
- The client secret expires and must be renewed. An expired one shows as a failed check and an `AzureBlobPollFailed` audit entry.
- Azure charges for requests, and for reading files in the cooler tiers. Every check lists the whole folder.
- `ingestion.AzureBlobItems` grows by one small row per file and can't be cleaned while the step exists.

## Checked and not checked

Read in Microsoft's documentation on 2026-12-31 ([List Blobs](https://learn.microsoft.com/en-us/rest/api/storageservices/list-blobs), [Get Blob](https://learn.microsoft.com/en-us/rest/api/storageservices/get-blob), [Entra sign-in](https://learn.microsoft.com/en-us/rest/api/storageservices/authorize-with-azure-active-directory), [tags](https://learn.microsoft.com/en-us/rest/api/storageservices/get-blob-tags), [accounts](https://learn.microsoft.com/en-us/azure/storage/common/storage-account-overview), [roles](https://learn.microsoft.com/en-us/azure/storage/blobs/assign-azure-role-data-access), [malware scanning](https://learn.microsoft.com/en-us/azure/defender-for-cloud/introduction-malware-scanning)):

- a listing takes a prefix and a delimiter, and gives at most 5,000 entries per page with a marker for the next. A page can hold fewer, so only an empty marker means the end;
- the MD5 is listed only when the file has one, and is sent with a full download;
- Storage Blob Data Reader is enough to download, and can be given on one container;
- a download of an archived file fails;
- reading tags needs its own permission;
- Azure DNS zone addresses are a preview that Microsoft plans to retire in March 2027.

**Not confirmed there. Check these in a test account before production use:**

- the sign-in scope `https://storage.azure.com/.default`. The page names `https://storage.azure.com/` as the resource;
- the answer when `If-Match` no longer holds (412 is expected);
- whether throttling answers carry `Retry-After`;
- how the listing marks archived files, and folders in accounts with a hierarchical namespace;
- how an account's firewall refuses the Worker, so that the message can tell it apart from a missing role;
- access through a private endpoint.

## Tests

Fake-handler tests for sign-in, paging (including short pages), XML limits, throttling, size limits, `If-Match`, MD5 mismatch and the refused redirect; poll tests with a fake client for "existing", "changed", sub-folders, a reused name, refused and archived files, two Workers and restarts; graph rules; endpoint and least-privilege tests; frontend tests for the connection form and step settings.

**None of these prove it works with Azure.** Microsoft's Azurite emulator could check listing and downloading, but would be a new tool to approve. A test account with synthetic files is still needed.

## Not built

Writing to Blob Storage (saving documents there would be its own ADR), Azure Files, archives, older versions and snapshots, national clouds, sign-in with a certificate or managed identity, account keys and SAS.

## Stage 1 as built

Points 1 to 3, 5 and 6 were built on 2026-12-31 as decided, with these details:

- **Names that can't go in an address are refused** (`azureblob.name_unsupported`): a name with an empty, `.` or `..` part. In an address such a part can lead to another file, or to another container the step may not read.
- **`azureBlob.folder`** in the run data is the folder the file itself is in, so runs from sub-folders can be told apart.
- **A missing folder can't be detected.** Azure answers with an empty listing, so the step waits quietly. The runbook says so.
- **`azureblob.access_denied`** covers both a missing role and the account's firewall. Its message names both.
- **A file Verso already knows that is later archived** isn't treated as changed.
- **A file that changes or disappears between the listing and the download** isn't an error. It is looked at again at the next check.
- **A file that can't be read** (no access, wrong checksum) doesn't stop the others. The check records its code and tries it again. Since 2027-01-02 such files go behind the files not tried yet (see [Addendum 1](#addendum-1-unreadable-files-dont-block-a-folder)).
- **Test connection results** are kept for 24 hours in `connections.AzureBlobConnectionTests`, a table the stages above don't name.

Migration `AzureBlobConnections`; it must be applied with the API and every Worker stopped. No package.

## Stage 2 as built

Point 4 was built on 2026-12-31 with no migration, endpoint or package. What isn't mentioned here works as in ADR 0097, "Stage 2 as built". The two steps share the code for the path, the stored copy, resuming, the AI steps and the review.

- **Finding the file:** Verso asks for a listing of the names that start with the path and takes only the one that is exactly the same. The listing gives the kind, tier, size and checksum, so a refused file is never downloaded.
- **The path** is the file's whole name, at most 400 characters. A value can't hold `/`, `\` or a control character. Azure allows other characters that SharePoint refuses, such as `?` and `*`.
- **"Not found"** is a missing file or folder, a path that is a folder, or different capitals. A missing container fails the run.
- **A file replaced or damaged while it was read** is asked for again as a retry.
- **A file archived between the listing and the download** takes `failed`, like one archived before.
- **AI steps** get the source "File from Azure Blob" (`azure-blob`), with the step's result name in `azureBlobFile`.

Checked with fake HTTP handlers and a fake client only. **To check in a test account as well:** that the listing puts the exact name before longer names that start with it, also with a hierarchical namespace. If it doesn't, an existing file could take "Not found".

## Addendum 1: unreadable files don't block a folder

On 2027-01-02 the owner asked for the Amazon S3 input's fix (ADR 0099, point 3) in the Azure Blob input too. It was built and accepted the same day. Before it, the input always took the oldest files first, so 25 files it couldn't read blocked the folder.

- **Files that can't be read** are remembered in `ingestion.AzureBlobItems` with the state `Unread`. They are tried again after the files not tried yet, the ones tried longest ago first. Nobody has to change them once access is given.
- **`azureblob.file_unreadable`** is new: any other refusal of a single file (a 4xx answer), for example a file encrypted with a key of its own. It concerns that file only. Before, it was `azureblob.unavailable` and ended the whole check, so a single such file could block the folder.
- **Get Azure Blob file** fails the run with `azureblob.file_unreadable` at once, as Get S3 file does. Before, it retried first.

No migration, endpoint or package. Checked with fakes only. **To check in a test account as well:** which answer Azure gives for a file encrypted with a customer-provided key.

## Decisions

The owner accepted every proposal on 2026-12-31.

| # | Question | Decided |
|---|---|---|
| 1 | May the Worker read files from the bank's Azure Blob Storage, with GET requests only, through connections an administrator switched on? | Yes |
| 2 | Is sign-in with an Entra application and a client secret acceptable, with no account keys or SAS? | Yes |
| 3 | Should files stay where they are after a run starts? | Yes, Verso remembers them |
| 4 | Should a file replaced under the same name be left alone unless the step says otherwise? | Yes, `run-again` is a setting |
| 5 | Does the bank use Microsoft Defender for Storage, and must Verso wait for its result? | Not in the first version |
| 6 | Which stage comes first? | Stage 1 |
