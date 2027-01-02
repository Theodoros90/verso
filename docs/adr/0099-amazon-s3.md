# ADR 0099: Read files from Amazon S3

- Status: **approved** (2026-12-31). Stages 1 and 2 are built and were accepted on 2027-01-02 (see [Stage 1 as built](#stage-1-as-built) and [Stage 2 as built](#stage-2-as-built)).
- Requested by the product owner on 2026-12-31: "dose the app support Amazon S3 Retrieve files from AWS?", then "yes, write the ADR for Amazon S3", then "yes, build stage 1 with the proposed defaults", then "build stage 2, Get S3 file" (2027-01-02).
- Builds on [ADR 0098](0098-azure-blob-storage.md) (Azure Blob Storage), whose rules apply wherever this ADR doesn't say otherwise, and on [ADR 0088](0088-more-cloud-ai-providers.md) (AWS request signing).
- New package: none. New approval, given on 2026-12-31: reading from Amazon S3 with GET requests only.

## Context

Verso can't take a file from Amazon S3. The "Long-term archive" card on the Connections page mentions S3, but it is a simulated example and stays one. The only real AWS link is Bedrock, for AI models.

AWS Transfer Family can put SFTP or FTPS in front of a bucket, which Verso's folder inputs might read today. That is another AWS service to run. Those inputs also read data files only, not PDFs or images, and need write permission to move them.

S3 is close to Azure Blob Storage: a file's name is its identity, capitals matter, and folders are only part of the name. It differs in ways that matter here:

- **There is no sign-in call.** Every request is signed with an access key.
- **A single file can be refused** while its neighbours can be read, for example by a bucket policy or an encryption key.
- **The listing doesn't always show that a file is archived.**
- **A listing page holds 1,000 entries**, not 5,000.

## Decision

Verso **reads** files from Amazon S3 through its REST API, in the Worker only. It never writes, moves, deletes, tags or restores anything there.

### 1. Amazon S3 connections

Administrators add them in Configuration, Connections, authentication "Amazon S3" (`connections.S3Connections`):

- key, name, access key id, and a secret access key that is write-only and encrypted with `Secrets__MasterKey`;
- **region**, such as `eu-central-1`. Buckets in another region need another connection;
- **buckets**: 1 to 20 names. A step can choose only from this list;
- **"Allow workflows to read"** (`allowReading`), off by default, audited `S3ConnectionReadingChanged`.

Connections are deactivated, never deleted. **Test connection** asks each bucket for a listing of one entry, which it discards. It reads no file, so it can't show that downloads are allowed.

Only long-term access keys (`AKIA…`) are taken. The key should belong to an IAM user made for Verso, not the one used for Bedrock.

**The IAM policy is the real protection.** The user should have only this, for each listed bucket:

```json
{ "Version": "2012-10-17", "Statement": [
  { "Effect": "Allow", "Action": "s3:ListBucket", "Resource": "arn:aws:s3:::<bucket>" },
  { "Effect": "Allow", "Action": "s3:GetObject", "Resource": "arn:aws:s3:::<bucket>/*" } ] }
```

- Files encrypted with the bank's own KMS key also need permission on that key. AWS names `kms:Decrypt` and `kms:GenerateDataKey`.
- `s3:GetObject` can be limited to a folder. A policy that also limits the *listing* to a folder makes Test connection fail, because it lists the top of the bucket.

### 2. Network rules

- Requests go only to `<bucket>.s3.<region>.amazonaws.com`, which Verso builds. Nobody types a host.
- **Buckets with a dot in their name are not supported.** AWS's certificate doesn't cover them at this address. The other form of address puts the bucket in the path, where a file name containing `..` could lead to another bucket.
- China and the AWS European Sovereign Cloud are not supported, and neither are servers that only imitate S3, such as MinIO (decision 6).
- https with TLS 1.2 or 1.3 only. **No redirect is followed.** S3 can answer with one when the region is wrong, so the message says to check the region (`s3.wrong_region`).
- Loopback and link-local addresses are refused. Private addresses are allowed, so an AWS PrivateLink endpoint works when the ordinary S3 name resolves to it on the Worker. Endpoint-specific names (`*.vpce.amazonaws.com`) are not supported.
- XML answers are read with DTDs refused and a size limit. From an error answer only the code is used, never the message, which can name buckets and files.
- When AWS asks to slow down, Verso waits as in ADR 0098.

**Signing:** the Bedrock signing code (`AwsSignature`) is extended. S3 also requires the header `x-amz-content-sha256`, and the query must be signed. A signature depends on the time, so a Worker with a wrong clock is refused. That gets its own message (`s3.clock_wrong`).

### 3. Amazon S3 input (`s3-folder`)

It starts one run per new file in a folder of a bucket. Settings, file checks, `existing`, `changed`, the one-minute wait, limits (25 new files per check, 20,000 entries) and staging are those of the Azure Blob input. ZIP, 7z and RAR files are refused. **Files stay where they are**, remembered as fingerprints in `ingestion.S3Items`.

What is different:

- **What counts as changed:** a different size or ETag. In S3 the ETag doesn't change when only a file's metadata does. For files sent in several parts, or encrypted with a KMS key, it isn't a checksum of the content, so **the same file uploaded again may count as changed**. That matters only with `run-again`.
- **Reading:** the download asks for exactly the version that was listed (`If-Match`). If it has changed since, Verso leaves it for the next check.
- **Checksum:** Verso asks S3 for the file's checksum and checks the bytes when S3 sends a CRC-64/NVME or SHA-256 of the whole file. Files with another kind of checksum are checked by length only. CRC-64/NVME needs a small piece of our own code, tested against published values.
- **Archived files** are refused (`s3.archived`), and tried again once someone has restored them. Verso asks for the restore state in the listing. For the archive tiers of Intelligent-Tiering the listing may not tell, so there the download's answer decides.
- **A file Verso isn't allowed to read** doesn't stop the others. The check records `s3.access_denied` and tries again later. **Such files must not use up the 25 places per check.** The Azure input always takes the oldest files first, so 25 refused ones would block the folder. Here a refused file goes behind the files not tried yet.
- **Folder markers** (names ending in `/`) are ignored.
- **Names with an empty, `.` or `..` part** are refused (`s3.name_unsupported`), as for Azure.
- **Versioned buckets:** only the current version is read.
- **The run** gets the same data as an uploaded file, plus `s3 { bucket, folder, name, modifiedAt }`. Started by `verso.s3-folder`.

### 4. Get S3 file (`get-s3-file`)

It fetches one file during a run, exactly as Get Azure Blob file does and with the same shared code. Ports `found`, `not-found` and `failed`. An archived file takes `failed`; unconnected, that ends the run Rejected `data.s3_invalid`.

S3 says "not found" only to a login that may list the bucket; otherwise it says "access denied". Verso looks the file up through the listing, so without that permission the run fails with a clear message and never takes `not-found`.

Extract fields, Classify document and Run AI prompt get the document source **"File from Amazon S3"**, and Human review shows that file.

### 5. Malware

Verso doesn't scan files. If the bank uses **GuardDuty Malware Protection for S3** with tagging on, AWS can enforce the result without any change in Verso: a bucket policy refuses downloads until the file is tagged `NO_THREATS_FOUND`. AWS documents such a policy. Verso then sees "access denied" and tries again later, which is why point 3 keeps refused files from blocking the others.

This is better than a switch in Verso, because it protects every reader of the bucket and Verso needs no permission to read tags. The drawback is that infected files stay "access denied", so the step keeps showing a problem until someone removes them.

### 6. What is recorded

As in ADR 0098: publish audit `s3Reads`; `S3FilesReceived`, `S3FileRejected` and `S3PollFailed` with counts and codes only; `S3FileFetched` with run, connection, size and SHA-256. File names, contents, keys and signatures never go to logs or audit.

Test runs use the author's sample data for the input. Get S3 file really reads.

## Stages

Each stage can be used and accepted on its own.

1. **Connections and the Amazon S3 input** (points 1 to 3).
2. **Get S3 file** (point 4), which should need no migration.

Stage 1 adds the tables `connections.S3Connections`, `connections.S3ConnectionTests`, `ingestion.S3Watches` and `ingestion.S3Items`, their grants, administrator endpoints under `/api/v1/s3-connections`, and `/api/v1/s3-connection-options` for authors. The migration only adds. Deleting a workflow that never ran (ADR 0057) must remove the new watch row too. The client goes in `Verso.Infrastructure`, registered by the Worker only.

SharePoint and Azure Blob each have their own polling code. Stage 1 should share what is the same with the Azure input instead of making a third copy, without changing how the Azure input behaves.

## Alternatives

- **The AWS SDK** (`AWSSDK.S3`): well maintained and signs requests itself, but a package to approve for two kinds of GET request, when Verso already has the signing.
- **IAM Roles Anywhere:** short-lived logins from a certificate, so no long-lived secret. It needs a certificate authority set up in AWS, a second signing method and one more AWS service to call. The best next step if the bank forbids long-lived access keys.
- **Taking on a role** (AWS STS): useful when the bucket is in another AWS account, but it still starts from an access key. A bucket policy can also let the IAM user in from another account.
- **S3 event notifications** through a queue: finds files sooner and suits huge buckets, but Verso would have to read and empty a queue.
- **Moving files after a run starts:** needs write permission, and in S3 a move is a copy and a delete.

## Consequences

- Whoever can publish a workflow can read whatever the key can read in the listed buckets. Files come into Verso and are kept like any other run data.
- **An access key doesn't expire by itself.** The bank must replace it regularly. AWS lets a user have two keys, so it can be done without a break.
- AWS charges for requests, and usually for data leaving AWS. Every check lists the whole folder: 20,000 entries are at least 20 requests. The bank should let a lifecycle rule remove old files.
- `ingestion.S3Items` grows by one small row per file and can't be cleaned while the step exists.

## Checked and not checked

Read in AWS's documentation on 2026-12-31 ([ListObjectsV2](https://docs.aws.amazon.com/AmazonS3/latest/API/API_ListObjectsV2.html), [GetObject](https://docs.aws.amazon.com/AmazonS3/latest/API/API_GetObject.html), [ETag](https://docs.aws.amazon.com/AmazonS3/latest/API/API_Object.html), [checksums](https://docs.aws.amazon.com/AmazonS3/latest/userguide/checking-object-integrity-upload.html), [file names](https://docs.aws.amazon.com/AmazonS3/latest/userguide/object-keys.html), [bucket addresses](https://docs.aws.amazon.com/AmazonS3/latest/userguide/VirtualHosting.html), [PrivateLink](https://docs.aws.amazon.com/AmazonS3/latest/userguide/privatelink-interface-endpoints.html), [signing](https://docs.aws.amazon.com/IAM/latest/UserGuide/reference_sigv-create-signed-request.html), [GuardDuty policy](https://docs.aws.amazon.com/guardduty/latest/ug/tag-based-access-s3-malware-protection.html)):

- a page holds at most 1,000 entries, can hold fewer, and says whether more follow;
- names come in alphabetical order in ordinary buckets, so the exact name comes before longer ones. Directory buckets don't promise this, and aren't supported;
- the restore state is listed only when asked for with a header;
- when the ETag is a checksum and when it isn't, and that metadata doesn't change it;
- a changed file answers 412 to `If-Match`, and an archived one answers `InvalidObjectState`;
- the checksum comes back only when asked for, and S3 adds a CRC-64/NVME of its own to uploads sent without one. For uploads in one piece the page is less clear;
- `x-amz-content-sha256` is required.

**Not confirmed there. Check these in a test account before production use:**

- how S3 expects unusual names to be encoded in the signature. The current code encodes the path twice for Bedrock, and S3 is expected to want it once. AWS's own S3 signing page could not be read;
- the HTTP status and code for a wrong region, a wrong clock, a wrong key and throttling, and whether throttling carries `Retry-After`. The page with S3's error codes could not be read;
- the status that comes with `InvalidObjectState` (403 is expected);
- how the listing shows files in the archive tiers of Intelligent-Tiering;
- whether downloading a KMS file really needs `kms:GenerateDataKey`;
- access through PrivateLink from the bank's network.

## Tests

- **Signing:** AWS's published S3 examples, if they can be found, including a name with spaces and Greek letters.
- **Client, with fake HTTP handlers:** paging, XML limits, each error code, `If-Match`, checksums, archived files and the refused redirect.
- **Input, with a fake client:** as for Azure, plus more than 25 refused files with a readable one behind them.
- Graph rules, endpoint and least-privilege tests, and frontend tests for the connection form and step settings.

**None of these prove it works with AWS.** A test account with synthetic files is needed.

## Not built

Writing to S3 (saving documents there, or the archive of plan decision D6, would be its own ADR), archives, older versions, restoring archived files, directory buckets, access points, buckets where the reader pays, temporary keys, and S3-compatible servers.

## Stage 1 as built

Points 1 to 3, 5 and 6 were built between 2026-12-31 and 2027-01-02 as decided, with these details:

- **Shared code:** the Azure Blob and Amazon S3 inputs now use one polling class (`CloudFolderPolling`). The Azure input's own tests pass without a changed expectation.
- **Files that can't be read** are remembered with the state `Unread` and go behind files not tried yet. This is switched on for S3 only. **The Azure input still takes the oldest files first**, so 25 files it can't read can still block a folder there.
- **`s3.file_unreadable`**: any other refusal of a single file (a 4xx answer) concerns that file only and doesn't stop the check.
- **A wrong key or clock** ends Test connection at the first bucket, because every other bucket would give the same answer. Otherwise each bucket has its own result.
- **Bucket names** with the prefixes or endings AWS reserves for access points, directory buckets and table buckets are refused, as are names with dots.
- **`s3.folder`** in the run data is the folder the file itself is in, so runs from sub-folders can be told apart.
- **A missing folder can't be detected.** AWS answers with an empty listing, so the step waits quietly.
- **Listings are read without `encoding-type=url`**, because how AWS then writes a space or a plus sign could not be confirmed. A name with control characters is still read.
- **Downloads** get at least two minutes, whatever the connection's timeout.

**Signing** gives the signatures AWS published for two S3 examples (a download and a listing), and the CRC-64/NVME code gives its published check value. That settles most of the first point under "Not confirmed"; names with spaces, `+` and Greek letters still need a real bucket.

## Stage 2 as built

Point 4 was built on 2027-01-02 as decided, with these details:

- **No migration, endpoint, setting or package.** It uses the connections, switch and bucket list of stage 1.
- **The file is looked up with a listing of one entry**, whose prefix is the whole name. In ordinary buckets the exact name comes first. Nothing is downloaded when the file is archived, too large or of a type the step doesn't accept.
- **A missing bucket or permission fails the run** (`s3.bucket_not_found`, `s3.access_denied`). Neither ever takes `not-found`.
- **A single file AWS refuses** (a bucket policy, a KMS key, a malware rule) also fails the run with `s3.access_denied`, without an automatic retry. An operator can retry the run once the file is allowed.
- **Retried automatically:** throttling, timeouts, an unreachable or failing service, and a file that changed or arrived damaged. Verso waits at least as long as AWS asked.
- **Capitals matter** in the path, and a value from the data can't hold `/` or `\`.
- **Shared code:** Get Azure Blob file and Get S3 file now use one method in the engine. The Azure step's own tests pass unchanged.

## Decisions

The owner accepted every proposal on 2026-12-31.

| # | Question | Decision |
|---|---|---|
| 1 | May the Worker read files from the bank's Amazon S3 buckets, with GET requests only, through connections an administrator switched on? | Yes |
| 2 | Is a long-lived access key of a read-only IAM user acceptable to the bank? If not, IAM Roles Anywhere must be designed first. | Yes, replaced regularly |
| 3 | Should files stay where they are after a run starts? | Yes, Verso remembers them |
| 4 | Should a file replaced under the same name be left alone unless the step says otherwise? | Yes, `run-again` is a setting |
| 5 | Is it enough that AWS blocks unscanned files by bucket policy, with no malware switch in Verso? | Yes |
| 6 | Is this only for Amazon's own S3, not for S3-compatible servers in the bank? | Yes |
| 7 | Which stage comes first? | Stage 1 |
