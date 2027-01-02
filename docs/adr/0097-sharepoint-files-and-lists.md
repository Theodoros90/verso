# ADR 0097: Read documents and list data from SharePoint Online

- Status: **accepted as a design; stages 1 and 2 are implemented** (2026-12-30), and stage 3 too (2026-12-31). **The owner accepted all three on 2026-12-31.** Nothing was tried against a real SharePoint tenant.
- Requested by the product owner on 2026-12-30: "dose the app support SharePoint Retrieve documents and list data?", then "yes" to writing this ADR. The owner approved the reading and stage 1 with the proposed defaults the same day ("yes procced"), then asked for stage 2 ("build stage 2, Get SharePoint file") and stage 3 ("build stage 3, SharePoint list data"); see [Decisions](#decisions).
- Builds on [ADR 0023](0023-file-upload-step.md) (a file that starts a run), [ADR 0024](0024-email-inbox-step.md) (Microsoft Graph with a fixed host), [ADR 0032](0032-lookup-enrich.md) (look one record up), [ADR 0044](0044-sftp-folder-input.md) (a polled folder), [ADR 0095](0095-several-inputs-of-one-kind.md) (poll state per step) and [ADR 0096](0096-erp-connector.md) (one run per new record).
- New package: none. New approval, given on 2026-12-30: reading from SharePoint Online with GET requests only.

## Context

Verso can't take a document from SharePoint. The "SharePoint Online" card on the Connections page is a simulated example (it stays one; real connections are separate cards).

The existing steps don't cover it:

- **Fetch from API** (ADR 0021) accepts only JSON up to 256 KB and never follows a redirect. Graph answers a file download with a redirect. Its query names can't hold `$`, which Graph asks callers to use (`$expand`, `$filter`).
- **ERP connector** with "another system" could probably read a list through Graph, but was never tried with one. It doesn't follow next pages, and its API connection isn't limited to chosen sites.

## Decision

Verso **reads** files and list items from SharePoint Online through Microsoft Graph, in the Worker only. It never writes, moves, renames or deletes anything there.

### 1. SharePoint connections

Administrators add them in Configuration, Connections, authentication "SharePoint Online" (`connections.SharePointConnections`):

- key, name, tenant id, client id, and a client secret that is write-only and encrypted with `Secrets__MasterKey`;
- **sites**: 1 to 20 addresses such as `https://bank.sharepoint.com/sites/Loans`. The host must be directly under `.sharepoint.com`. A step can choose only from this list;
- **"Allow workflows to read"** (`allowReading`), off by default, audited `SharePointConnectionReadingChanged`.

Connections are deactivated, never deleted. **Test connection** signs in and, for each site, reads its name and counts its libraries and lists. It reads no file or item.

**The Entra application's permission is the real protection.** The bank should grant `Sites.Selected` with the `read` role on each listed site. `Sites.Read.All` lets the login read every site; then only Verso's own list limits it.

### 2. Network rules

- Sign-in goes only to `login.microsoftonline.com` and data requests only to `graph.microsoft.com`, both fixed in code. National clouds are not supported.
- https with TLS 1.2 or 1.3 only. Loopback and link-local addresses are refused, as in ADR 0017.
- **One redirect is followed, and only for a file download**: to an https address under `.sharepoint.com`, without the access token. Any other target is `sharepoint.redirect_refused`. The address works without a sign-in while it is valid, so it is treated as a secret: never logged, stored or shown.
- A next-page address is followed only when it is on `graph.microsoft.com`.
- After 429 or 503 Verso waits at least as long as `Retry-After` says before it asks again.

### 3. SharePoint folder input (`sharepoint-folder`)

It starts one run per new file in a folder of a document library.

- **Settings:** connection, site, library, folder (empty = the top of the library), file pattern, accepted types, largest file (1, 10 or 25 MB), and how often to check: every 5 minutes (default), every 15 minutes, hourly or custom (at least one minute). Sub-folders are not read.
- **File checks** are those of File upload: type by extension and leading bytes, size, not empty. A file SharePoint marks as malware is refused (`file.malware`). ZIP, 7z and RAR files are refused in the first version.
- **Files stay where they are.** Libraries are where people work, and moving files would need write permission. Verso remembers each file it has dealt with in `ingestion.SharePointItems`, as a fingerprint without the name.
- **Files already there** (`existing`): `skip` (default) remembers what the first check finds and starts nothing for it; `run` starts runs for those files too.
- **A file that changes later** (`changed`): `ignore` (default) means one run per file, ever; `run-again` starts a run for each new version Verso sees. Office files save often while someone edits them, so `run-again` also waits until the file has been unchanged for 10 minutes. New files wait one minute.
- **The run** gets the same data as an uploaded file, plus `sharepoint { site, library, folder, name, modifiedAt }`. The bytes are staged in the database as a new kind of upload, so Extract fields, Classify document and Human review can use the file. Started by `verso.sharepoint-folder`.
- **Limits:** 25 new files per check, and 5,000 entries in the folder. Every page of the listing is read each time. A larger folder fails with `sharepoint.folder_too_large`, so files are never missed silently.

### 4. Get SharePoint file (`get-sharepoint-file`)

It fetches one file during a run. Ports `found`, `not-found` and `failed`.

- **Settings:** connection, site, library, a path with `{{data.path}}` pieces (each encoded on its own, `.` and `..` refused), accepted types, largest file, and a result name.
- The file is copied into the document store with its SHA-256. The data gets `{ name, size, contentType, modifiedAt }`, plus `content` for text files within the data limit.
- **A PDF becomes the run's current document**, so Combine PDFs, Protect PDF, Send email, Folder output and Archive can use it. Other types don't.
- Extract fields, Classify document and Run AI prompt get a new document source, **"File from SharePoint"**, which names the step's result.
- `failed` is only for a path the data can't make, or a file of the wrong type or size. Unconnected, the run ends Rejected `data.sharepoint_invalid`.
- A read is safe to repeat, so timeouts, 429 and 5xx are retried. A resumed run uses the stored copy and doesn't fetch again.

### 5. SharePoint list input (`sharepoint-list`)

It starts one run per new list item, on a cron schedule as in ADR 0025.

- **Settings:** connection, site, list, columns to bring back (1 to 50 internal names), an optional filter of up to 5 conditions (column, comparison, value) from which Verso writes `$filter`, and `existing` as in point 3.
- **Data:** `{ "item": { "id": …, "createdAt": …, "fields": { … } } }`, with only the chosen columns.
- **One run per item.** An item that changes later doesn't run again.
- **Limits:** 100 runs per check and 5,000 matching items (`sharepoint.list_too_large`, nothing skipped silently). Next pages are followed.

### 6. Look up a list item during a run

Lookup / enrich data gets a fourth source, `sharepoint`: connection, site, list, match column, whether that column holds text or a number, and the columns to bring back. Its other rules don't change: no match takes `missing`, two matches take `failed`. The value is escaped and never becomes part of the filter's syntax.

The author should match on an indexed column. Verso doesn't ask SharePoint to filter a large list on a column without an index (it never sends the header that allows it).

### 7. Choosing sites, libraries and lists

Authors choose the site from the connection's list and type the library's or list's name. The Worker finds its id at run time. The API never calls SharePoint, so the designer can't offer the names; that would need a request through the Worker and is left for later.

### 8. What is recorded

- Publish audit `sharePointReads`: connection, site, library or list, folder or path template, columns and filter.
- `SharePointFilesReceived`, `SharePointItemsReceived`, `SharePointFileRejected` and `SharePointItemRejected` hold counts and reasons only. `SharePointPollFailed` is written once per outage.
- `SharePointFileFetched` holds the run, connection, size and SHA-256.
- File names, contents, item values and access tokens never go to logs or audit.

Test runs use the author's sample data for the inputs. Get SharePoint file and the lookup really read, as other reading steps do.

## Stages

Each stage can be used and accepted on its own.

1. **Connections and the SharePoint folder input** (points 1 to 3).
2. **Get SharePoint file** (point 4).
3. **List data**: the input and the lookup (points 5 and 6).

Stage 1 adds the tables `connections.SharePointConnections`, `ingestion.SharePointWatches` and `ingestion.SharePointItems`, administrator endpoints under `/api/v1/sharepoint-connections`, and `/api/v1/sharepoint-connection-options` for authors. The migration only adds. The SharePoint client is `GraphSharePointClient` in `Verso.Infrastructure`, registered by the Worker only (see [Stage 1 as built](#stage-1-as-built)).

## Alternatives

- **Open up Fetch from API** (binary answers, redirects, `$` names): weakens the rules of every API connection for one system, and still gives no folder input.
- **The Microsoft Graph SDK:** several packages to approve and maintain for a handful of GET requests.
- **Graph delta queries** instead of listing: Microsoft calls delta the most efficient way to scan. Its documented addresses start at the top of a library, so Verso would read changes to the whole library to watch one folder. Worth adding if the 5,000-entry limit becomes a problem.
- **Graph change notifications:** need an address Microsoft can reach from the internet, and polling as a fallback anyway.
- **Moving files to a processed folder**, as the SFTP input does: needs write permission and moves documents people are using.
- **A synced folder with the Folder input:** depends on a signed-in OneDrive client on a server, and moves the files.

## Consequences

- Whoever can publish a workflow can read whatever the connection's login can read in the listed sites. Documents and items come into Verso and are kept like any other run data.
- SharePoint permissions of individual people are not applied: Verso reads as one application.
- Files come from people outside Verso's control. There is no malware scanning beyond SharePoint's own mark, as in ADR 0023.
- The client secret expires and must be renewed by the bank. An expired one shows as a failed check and a `SharePointPollFailed` audit entry.
- `ingestion.SharePointItems` grows by one small row per file and can't be cleaned while the step exists, or old files would run again.

## Checked and not checked

Read in Microsoft's documentation on 2026-12-30:

- a download answers 302 with a pre-authenticated, short-lived address that needs no `Authorization` header;
- a folder can be listed by path, 200 entries per page, with a next-page address;
- list items take `expand=fields` and a `$filter` on fields, best on indexed columns;
- `cTag` changes only with the content; there is no SHA-256 from SharePoint, so Verso computes its own;
- `Sites.Selected` gives no access until a site is granted to the application, and has a `read` role;
- 429 and 503 come with `Retry-After`;
- Graph accepts a client secret for application sign-in in general.

**Not confirmed there. Check these in a test tenant before production use (the owner accepted the stages on 2026-12-31 with these points still open):**

- that finding a site by its address, listing its libraries, downloading and reading list items all work with only `Sites.Selected` and `read`. The pages for the site, folder and list calls don't name that permission;
- that downloads from SharePoint always redirect to `*.sharepoint.com`. The documentation's example shows a OneDrive host. If others are used, the rule in point 2 needs a fixed list;
- what a filter on a column without an index does in a large list.

## Tests

Fake-handler tests for sign-in, paging, the one redirect (allowed host, other host, no token sent), throttling and size limits; poll tests with a fake client for "existing", "changed", refused files, two Workers and restarts; graph rules; endpoint and least-privilege tests; frontend tests for the connection form and step settings. **None of these prove it works with SharePoint**: that needs a test tenant with synthetic files.

## Not built

Writing to SharePoint (saving documents there would be its own ADR), SharePoint Server on the bank's own servers, national clouds, sign-in with a certificate, sub-folders, archives, list attachments, older file versions, converting Word files to PDF, and running a list item again when it changes.

## Stage 1 as built

Points 1 to 3 are built. These details differ from the text above or were left open by it:

- **Client:** in `Verso.Infrastructure`, not in a project of its own. It needs only `HttpClient`, as the API connections do. The API never registers it.
- **What Verso remembers:** one row per file and step, with fingerprints of the file and of the content it last dealt with, not one row per version.
- **First check:** the first successful check records *every* file in the folder as already there, whatever its type or name. That includes a file that arrived between publishing and that check. Changing the site, library or folder starts again with a new first check; changing the pattern doesn't.
- **Refused files** (wrong type, too large, empty, marked as malware) start no run, are audited, and are looked at again only when their content changes and has been unchanged for 10 minutes. Changing the accepted types doesn't bring them back.
- **One file that can't be read** (`sharepoint.access_denied` or `sharepoint.redirect_refused` on the download) doesn't stop the others. It is tried again at the next check.
- **Throttling:** the wait SharePoint asks for is stored on the watch row (at most 24 hours), so another Worker or a restart respects it too.
- **Order of checks:** connection active, reading switch, site in the list; only then is the secret decrypted.
- **Site addresses** are the root site or `/sites/…` / `/teams/…`. OneDrive (`-my`) and other hosts are refused. Changes to the site list are audited with the addresses.
- **Test connection** works while reading is off, shows the result of each site, and fails when any site fails.
- **Library:** the name SharePoint shows, typed by the author.
- **Two steps on the same folder** each keep their own rows, so each runs every file once (ADR 0095).
- **Worker settings:** section `SharePointInput` with `MaxFilesPerPoll` (25) and `Lease` (10 minutes).

Checked on 2026-12-30 with fake HTTP handlers, a fake client and LocalDB; the unit, API, PDF, browser and frontend test suites passed. The points under "Not confirmed there" are still open, and so is the exact form of SharePoint's malware mark on a file.

## Stage 2 as built

Point 4 is built, with no migration, endpoint or package. These details differ from the text above or were left open by it:

- **The path** is typed as SharePoint shows it, spaces and Greek letters included. A value fills part of one name: a value with `/` or another character SharePoint refuses in names takes `failed`, so data can't add a folder. The finished path is at most 400 characters. The issue names the data path, never the value.
- **"Not found"** is a missing file, a missing folder on the way to it, or a path that is a folder. Unconnected, the run ends there as Succeeded, as for Fetch from API. A missing site or library is a mistake in the settings and fails the run.
- **Files Microsoft marks as malware** take `failed` (`file.malware`). They and files of the wrong type or size aren't downloaded. ZIP, 7Z and RAR can't be chosen.
- **`content`** follows the rules of File upload: the first sheet of an `.xlsx` as CSV, and `contentEncoding` for `.txt` / `.dat`. A Parse step reads it from `<result name>.content` and finds `contentEncoding` next to it. The text is left out when the data would grow over its limit.
- **Waiting:** a retry waits at least as long as SharePoint asked, at most 24 hours. Three attempts, as for every step.
- **The step result** keeps the file name, type, size, SHA-256, time and connection. The run page shows the name and size.
- **Resuming:** when the stored copy is gone or changed, the run fails with `sharepoint.restore` instead of fetching a file that may be different.
- **AI steps** name the file by the step's result name (`sharePointFile`). Publishing checks that such a step leads to the AI step through its "Found" output. The latest file fetched under that name is read, for the current item of a loop or from before the loop.
- **Human review (added):** when the reviewed values were read from a fetched file, the reviewer sees that file. Without this they would have compared the values with the file that started the run.
- **Checks on the run's document** count the step as one that makes a document only when it accepts PDF. The checks after Protect PDF and Seal PDF assume the earlier document may still be the current one, because the step may find nothing. A workflow that fetches and then locks a second PDF on the same path can therefore be refused; use another path.

Checked with fake HTTP handlers and a fake client only.

## Stage 3 as built

Points 5 and 6 are built, with no new endpoint, table or package. The migration `SharePointListInput` adds two empty columns (`Schedule`, `NextDueAt`) to `ingestion.SharePointWatches`. These details differ from the text above or were left open by it:

**Both**

- **Column names** are SharePoint's internal ones, such as `Loan_x0020_Number`, not the names on the page. An empty column arrives as null. When an answer lacks a column, Verso asks for the list's column names: one that doesn't exist is `sharepoint.column_not_found`, not an empty value.
- **A person or lookup column** gives only an id, under its name followed by `LookupId`, unless the column itself is named.
- **A filter SharePoint refuses** is `sharepoint.query_refused`. The usual cause is a column without an index in a large list, or a value of the wrong type.

**The list input**

- **Conditions** compare a column with a typed value: text, a number, or a fixed date or UTC time. All of them must hold. Yes/No columns aren't offered, because Microsoft's pages don't show how their value is written in a filter. Microsoft says only one *indexed* column can be filtered at a time, so one condition is the safe choice for a large list.
- **Order of reading:** each check asks only for the ids of the matching items. The columns are read one item at a time, just before its run starts.
- **First check:** it waits for the first scheduled time and records the matching items as already there, unless the step runs existing items. Changing the site, the list or the filter starts again with a new first check; changing the columns or the schedule doesn't.
- **An item that matches the filter only later** (for example when its status becomes Approved) runs then, once.
- **Missed times** aren't caught up. The items are found at the next one. After a failed check Verso tries again after 5 minutes, or later when SharePoint asks for that.
- **An item with too much data for a run** starts none, is audited `SharePointItemRejected` and isn't tried again.
- **Folders** inside a list, and attachments, are ignored. Verso doesn't refuse the name of a document library: each file would then count as an item, with its columns but not its content. Use the SharePoint folder input for files.
- **Two steps on the same list** each run every item once (ADR 0095).

**The lookup**

- Verso compares the item SharePoint returns with the key again. An item without that key fails the run with `sharepoint.answer_mismatch`, so another customer's record is never used. SharePoint is taken to ignore capitals and spaces at the end of text.
- A key that is empty, over 255 characters or, for a number column, not a number takes `failed` without asking SharePoint.
- A resumed run looks the item up again, as the other sources do (`lookup.restore`).

Read in Microsoft's documentation on 2026-12-31: the filter operators, the `fields/` form, the internal column names and the advice to filter on indexed columns. **Not confirmed there; check in a test tenant:**

- that reading list items works with only `Sites.Selected` and `read`. Lists with content approval may need more;
- the written form of text and date values in a filter, and several conditions together;
- whether an empty column is left out of the answer or sent as null (Verso handles both);
- what SharePoint answers to a filter on a column without an index.

Checked with fake HTTP handlers, a fake client and LocalDB only.

## Decisions

The owner accepted every proposal on 2026-12-30.

| # | Question | Decided |
|---|---|---|
| 1 | May the Worker read files and list items from the bank's SharePoint Online, with GET requests only, through connections an administrator switched on? | Yes |
| 2 | Is SharePoint Online enough, without SharePoint Server on the bank's own servers? | Yes |
| 3 | Should files stay where they are after a run starts? | Yes, Verso remembers them |
| 4 | Should files already in the folder be left alone when a workflow is first published? | Yes, with a setting to include them |
| 5 | Is a client secret acceptable, or does the bank require a certificate? | Client secret first |
| 6 | Which stage comes first? | Stage 1 |
