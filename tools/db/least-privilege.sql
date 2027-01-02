/*
  Verso: least-privilege database roles for the two application identities (plan §7, M9).

  Run as a DBA (or the deploy identity) after every `dotnet ef database update`; it is idempotent.
  It creates two database roles and their permissions. It does NOT create logins or users: the DBA maps the
  service accounts, for example:

      CREATE USER [CORP\svc-verso-api]    FOR LOGIN [CORP\svc-verso-api];
      CREATE USER [CORP\svc-verso-worker] FOR LOGIN [CORP\svc-verso-worker];
      ALTER ROLE verso_api    ADD MEMBER [CORP\svc-verso-api];
      ALTER ROLE verso_worker ADD MEMBER [CORP\svc-verso-worker];

  Neither role may change the schema: migrations run under a separate deploy identity, never the applications.

  Write-once data (enforced here, in addition to the application):
    - audit.AuditEntries      INSERT/SELECT only, for both roles
    - documents.ArchiveRecords INSERT/SELECT only (Worker); SELECT only (API)
  Nothing is ever deleted from templates, workflows, executions or documents by the applications, except a deactivated
  workflow that never ran and a template nothing used, and only through the procedures workflows.DeleteNeverRunWorkflow and
  templates.DeleteUnusedTemplate (ADR 0057, 0058): the DENY below stays, ownership chaining lets the procedures delete, so
  every schema and the procedures must keep one owner (dbo).
  Verified by tests/Verso.Api.Tests/LeastPrivilegeTests.cs, which runs the whole flow under these roles.
*/
SET NOCOUNT ON;

IF DATABASE_PRINCIPAL_ID(N'verso_api') IS NULL CREATE ROLE verso_api;
IF DATABASE_PRINCIPAL_ID(N'verso_worker') IS NULL CREATE ROLE verso_worker;

-- Both: read the migrations history (health checks report pending migrations).
GRANT SELECT ON OBJECT::dbo.__EFMigrationsHistory TO verso_api, verso_worker;

-- ----- API: authoring, submissions, reads; never writes documents -----
GRANT SELECT, INSERT, UPDATE ON SCHEMA::templates  TO verso_api;  -- drafts, publishing, PDF preview requests
GRANT SELECT, INSERT, UPDATE ON SCHEMA::workflows  TO verso_api;
GRANT SELECT, INSERT, UPDATE ON SCHEMA::executions TO verso_api;  -- submit, retry, events
GRANT SELECT                 ON SCHEMA::documents  TO verso_api;  -- archive search, downloads
GRANT SELECT, INSERT, UPDATE ON SCHEMA::mail       TO verso_api;  -- email relays managed in Configuration (ADR 0015)
GRANT SELECT, INSERT, UPDATE ON SCHEMA::connections TO verso_api;  -- database connections managed in Configuration (ADR 0016)
GRANT SELECT, INSERT, UPDATE ON SCHEMA::assistant  TO verso_api;  -- Assistant: records questions, marks one it could not queue, reads answers (ADR 0045)
GRANT SELECT, INSERT         ON SCHEMA::audit      TO verso_api;
GRANT SELECT, INSERT, UPDATE, DELETE ON SCHEMA::hangfire TO verso_api;  -- the Hangfire client queues jobs
GRANT SELECT                 ON SCHEMA::ingestion  TO verso_api;  -- approved locations, folder status (reported by the Worker)
GRANT INSERT, UPDATE         ON OBJECT::ingestion.FolderAccessTests TO verso_api;  -- "Test access" requests
GRANT INSERT, UPDATE         ON OBJECT::ingestion.TypedFolderPaths       TO verso_api;  -- paths typed into Folder input steps (recorded when a workflow is published)
GRANT INSERT, UPDATE, DELETE ON OBJECT::ingestion.Uploads                TO verso_api;  -- File upload: stage the file, link its run, drop it when the run can't start or it expired (ADR 0023); form files (ADR 0070)
GRANT UPDATE                 ON OBJECT::ingestion.EventWaits             TO verso_api;  -- Wait for event: an arriving event resolves the waits it matches (ADR 0036)
GRANT UPDATE                 ON OBJECT::ingestion.FormRequests           TO verso_api;  -- Customer forms: the customer's answers use the link (ADR 0071); the Worker creates and expires links
GRANT EXECUTE                ON OBJECT::workflows.DeleteNeverRunWorkflow TO verso_api;  -- the one way to delete a workflow: deactivated and never run (ADR 0057)
GRANT EXECUTE                ON OBJECT::templates.DeleteUnusedTemplate   TO verso_api;  -- the one way to delete a template: no workflow names it, no run or document used it (ADR 0058)

-- ----- Worker: runs executions and previews; never authors templates or workflows -----
GRANT SELECT                 ON SCHEMA::templates  TO verso_worker;
GRANT UPDATE, DELETE         ON OBJECT::templates.PdfPreviews TO verso_worker;  -- render result; 24 h cleanup
GRANT UPDATE, DELETE         ON OBJECT::templates.TextRequests TO verso_worker;  -- Write with AI: runs the model call and records the text; 24 h cleanup (ADR 0093)
GRANT SELECT                 ON SCHEMA::workflows  TO verso_worker;
GRANT SELECT                 ON SCHEMA::mail       TO verso_worker;  -- reads relays and their encrypted passwords; never changes them
GRANT SELECT                 ON SCHEMA::connections TO verso_worker;  -- reads connections and their encrypted passwords; never changes them
GRANT SELECT, UPDATE, DELETE ON SCHEMA::assistant  TO verso_worker;  -- Assistant: asks the model, records the answer; 24 h cleanup (ADR 0045)
GRANT SELECT, INSERT, UPDATE ON SCHEMA::executions TO verso_worker;
GRANT SELECT, INSERT, UPDATE ON OBJECT::documents.Documents      TO verso_worker;
GRANT SELECT, INSERT         ON OBJECT::documents.ArchiveRecords TO verso_worker;
GRANT SELECT, INSERT         ON SCHEMA::audit      TO verso_worker;
GRANT SELECT, INSERT, UPDATE, DELETE ON SCHEMA::hangfire TO verso_worker;  -- the Hangfire server
GRANT SELECT, INSERT, UPDATE ON SCHEMA::ingestion  TO verso_worker;  -- folder input: locations, scans, files, access tests
GRANT DELETE                 ON OBJECT::ingestion.FolderFiles       TO verso_worker;  -- releasing a claim on a file still being written
GRANT DELETE                 ON OBJECT::ingestion.FolderAccessTests TO verso_worker;  -- 24 h cleanup
GRANT DELETE                 ON OBJECT::ingestion.Uploads           TO verso_worker;  -- retention removes uploads no run took (ADR 0023)
GRANT DELETE                 ON OBJECT::ingestion.DedupKeys         TO verso_worker;  -- Deduplicate: released and expired keys (ADR 0033)
GRANT DELETE                 ON OBJECT::ingestion.EventWaits        TO verso_worker;  -- Wait for event: resolved waits removed after 7 days (ADR 0036)
GRANT DELETE                 ON OBJECT::ingestion.SignatureRequests TO verso_worker;  -- Request e-signature: resolved requests removed after 7 days (ADR 0042)
GRANT DELETE                 ON OBJECT::ingestion.PrintJobs         TO verso_worker;  -- Print document: finished jobs removed after 7 days (ADR 0084)
GRANT UPDATE, DELETE         ON OBJECT::mail.EmailRelayTests        TO verso_worker;  -- runs the test and records the result; 24 h cleanup
GRANT UPDATE, DELETE         ON OBJECT::connections.DatabaseConnectionTests TO verso_worker;  -- runs the test and records the result; 24 h cleanup
GRANT UPDATE, DELETE         ON OBJECT::connections.ApiConnectionTests      TO verso_worker;  -- runs the test and records the result; 24 h cleanup
GRANT UPDATE, DELETE         ON OBJECT::connections.SmsConnectionTests      TO verso_worker;  -- runs the test and records the result; 24 h cleanup
GRANT UPDATE, DELETE         ON OBJECT::connections.MailboxConnectionTests  TO verso_worker;  -- runs the test and records the result; 24 h cleanup
GRANT UPDATE, DELETE         ON OBJECT::connections.SftpConnectionTests     TO verso_worker;  -- runs the test and records the result; 24 h cleanup (ADR 0040)
GRANT UPDATE, DELETE         ON OBJECT::connections.FtpsConnectionTests     TO verso_worker;  -- runs the test and records the result; 24 h cleanup (ADR 0064)
GRANT UPDATE, DELETE         ON OBJECT::connections.SharePointConnectionTests TO verso_worker;  -- runs the test and records the result; 24 h cleanup (ADR 0097)
GRANT UPDATE, DELETE         ON OBJECT::connections.AzureBlobConnectionTests TO verso_worker;  -- runs the test and records the result; 24 h cleanup (ADR 0098)
GRANT UPDATE, DELETE         ON OBJECT::connections.S3ConnectionTests TO verso_worker;  -- runs the test and records the result; 24 h cleanup (ADR 0099)
GRANT UPDATE, DELETE         ON OBJECT::connections.PrinterConnectionTests  TO verso_worker;  -- runs the test and records the result; 24 h cleanup (ADR 0084)
GRANT UPDATE ON OBJECT::connections.PrinterConnections (Capabilities) TO verso_worker;  -- what the printer offered at the last test, never what an administrator set
GRANT UPDATE, DELETE         ON OBJECT::connections.SignatureConnectionTests TO verso_worker;  -- runs the test and records the result; 24 h cleanup (ADR 0042)
GRANT INSERT, UPDATE, DELETE ON OBJECT::connections.WebhookDeliveries       TO verso_worker;  -- event webhooks: written with the run, sent, removed after 30 days (ADR 0083)
GRANT UPDATE ON OBJECT::connections.Webhooks (FailuresInRow, LastCode, LastDeliveredAt, PausedUntil, LockId, LockedUntil) TO verso_worker;  -- sending state only, never what an administrator set
GRANT UPDATE, DELETE         ON OBJECT::connections.AiConnectionTests       TO verso_worker;  -- runs the test and records the result; 24 h cleanup (ADR 0087)
GRANT UPDATE, DELETE         ON OBJECT::connections.MappingSuggestions      TO verso_worker;  -- Suggest mappings: runs the model call and records the result; 24 h cleanup (ADR 0031)

-- ----- Write-once and no-delete rules (DENY wins over any GRANT, including future ones) -----
DENY UPDATE, DELETE ON OBJECT::audit.AuditEntries        TO verso_api, verso_worker;
DENY UPDATE, DELETE ON OBJECT::documents.ArchiveRecords  TO verso_api, verso_worker;
DENY DELETE         ON OBJECT::documents.Documents       TO verso_api, verso_worker;
DENY DELETE         ON SCHEMA::executions                TO verso_api, verso_worker;
DENY DELETE         ON SCHEMA::workflows                 TO verso_api, verso_worker;
DENY UPDATE         ON OBJECT::workflows.ExcelTemplateRevisions TO verso_api, verso_worker;  -- a file once uploaded never changes (ADR 0078)
DENY DELETE         ON OBJECT::templates.Templates       TO verso_api, verso_worker;
DENY DELETE         ON OBJECT::templates.TemplateVersions TO verso_api, verso_worker;
DENY DELETE         ON OBJECT::templates.DocumentCategories TO verso_api, verso_worker;  -- categories are deactivated, never deleted
DENY DELETE         ON OBJECT::templates.FormatSettings  TO verso_api, verso_worker;  -- sets are deactivated, never deleted: published versions copied them (ADR 0049, 0053)
DENY DELETE         ON OBJECT::templates.TextRequests    TO verso_api;                  -- only the Worker cleans up Write with AI requests (ADR 0093)
DENY INSERT         ON OBJECT::templates.TextRequests    TO verso_worker;               -- only the API records a request
DENY DELETE         ON OBJECT::templates.SharedImages    TO verso_api, verso_worker;  -- never deleted: published versions point at them (ADR 0050)
DENY UPDATE, DELETE ON OBJECT::templates.SharedImageRevisions TO verso_api, verso_worker;  -- a picture once uploaded never changes (ADR 0050)
DENY DELETE         ON OBJECT::mail.EmailRelays          TO verso_api, verso_worker;  -- relays are deactivated, never deleted
DENY DELETE         ON OBJECT::mail.EmailRelayTests      TO verso_api;                 -- only the Worker cleans up tests
DENY INSERT         ON OBJECT::mail.EmailRelayTests      TO verso_worker;              -- only the API requests a test
DENY DELETE         ON OBJECT::connections.DatabaseConnections     TO verso_api, verso_worker;  -- connections are deactivated, never deleted
DENY UPDATE         ON OBJECT::connections.DatabaseConnections     TO verso_worker;               -- only the API changes a connection
DENY DELETE         ON OBJECT::connections.DatabaseConnectionTests TO verso_api;                  -- only the Worker cleans up tests
DENY INSERT         ON OBJECT::connections.DatabaseConnectionTests TO verso_worker;               -- only the API requests a test
DENY DELETE         ON OBJECT::connections.ApiConnections          TO verso_api, verso_worker;  -- connections are deactivated, never deleted
DENY UPDATE         ON OBJECT::connections.ApiConnections          TO verso_worker;               -- only the API changes a connection
DENY DELETE         ON OBJECT::connections.ApiConnectionTests      TO verso_api;                  -- only the Worker cleans up tests
DENY INSERT         ON OBJECT::connections.ApiConnectionTests      TO verso_worker;               -- only the API requests a test
DENY DELETE         ON OBJECT::connections.SmsConnections          TO verso_api, verso_worker;  -- connections are deactivated, never deleted
DENY UPDATE         ON OBJECT::connections.SmsConnections          TO verso_worker;               -- only the API changes a connection
DENY DELETE         ON OBJECT::connections.SmsConnectionTests      TO verso_api;                  -- only the Worker cleans up tests
DENY INSERT         ON OBJECT::connections.SmsConnectionTests      TO verso_worker;               -- only the API requests a test
DENY DELETE         ON OBJECT::connections.MailboxConnections      TO verso_api, verso_worker;  -- connections are deactivated, never deleted
DENY UPDATE         ON OBJECT::connections.MailboxConnections      TO verso_worker;               -- only the API changes a connection
DENY DELETE         ON OBJECT::connections.MailboxConnectionTests  TO verso_api;                  -- only the Worker cleans up tests
DENY INSERT         ON OBJECT::connections.MailboxConnectionTests  TO verso_worker;               -- only the API requests a test
DENY DELETE         ON OBJECT::connections.SftpConnections         TO verso_api, verso_worker;  -- connections are deactivated, never deleted (ADR 0040)
DENY UPDATE         ON OBJECT::connections.SftpConnections         TO verso_worker;               -- only the API changes a connection
DENY DELETE         ON OBJECT::connections.SftpConnectionTests     TO verso_api;                  -- only the Worker cleans up tests
DENY INSERT         ON OBJECT::connections.SftpConnectionTests     TO verso_worker;               -- only the API requests a test
DENY DELETE         ON OBJECT::connections.FtpsConnections         TO verso_api, verso_worker;  -- connections are deactivated, never deleted (ADR 0064)
DENY UPDATE         ON OBJECT::connections.FtpsConnections         TO verso_worker;               -- only the API changes a connection
DENY DELETE         ON OBJECT::connections.FtpsConnectionTests     TO verso_api;                  -- only the Worker cleans up tests
DENY INSERT         ON OBJECT::connections.FtpsConnectionTests     TO verso_worker;               -- only the API requests a test
DENY DELETE         ON OBJECT::connections.SharePointConnections   TO verso_api, verso_worker;  -- connections are deactivated, never deleted (ADR 0097)
DENY DELETE         ON OBJECT::connections.AzureBlobConnections   TO verso_api, verso_worker;  -- connections are deactivated, never deleted (ADR 0098)
DENY DELETE         ON OBJECT::connections.S3Connections   TO verso_api, verso_worker;  -- connections are deactivated, never deleted (ADR 0099)
DENY UPDATE         ON OBJECT::connections.SharePointConnections   TO verso_worker;               -- only the API changes a connection
DENY UPDATE         ON OBJECT::connections.AzureBlobConnections   TO verso_worker;               -- only the API changes a connection
DENY UPDATE         ON OBJECT::connections.S3Connections   TO verso_worker;               -- only the API changes a connection
DENY DELETE         ON OBJECT::connections.SharePointConnectionTests TO verso_api;                -- only the Worker cleans up tests
DENY DELETE         ON OBJECT::connections.AzureBlobConnectionTests TO verso_api;                -- only the Worker cleans up tests
DENY DELETE         ON OBJECT::connections.S3ConnectionTests TO verso_api;                -- only the Worker cleans up tests
DENY INSERT         ON OBJECT::connections.SharePointConnectionTests TO verso_worker;             -- only the API requests a test
DENY INSERT         ON OBJECT::connections.AzureBlobConnectionTests TO verso_worker;             -- only the API requests a test
DENY INSERT         ON OBJECT::connections.S3ConnectionTests TO verso_worker;             -- only the API requests a test
DENY DELETE         ON OBJECT::ingestion.SharePointItems           TO verso_api, verso_worker;  -- without its row a file would start a second run (ADR 0097)
DENY DELETE         ON OBJECT::ingestion.AzureBlobItems           TO verso_api, verso_worker;  -- without its row a file would start a second run (ADR 0098)
DENY DELETE         ON OBJECT::ingestion.S3Items           TO verso_api, verso_worker;  -- without its row a file would start a second run (ADR 0099)
DENY DELETE         ON OBJECT::connections.PrinterConnections      TO verso_api, verso_worker;  -- connections are deactivated, never deleted (ADR 0084)
DENY DELETE         ON OBJECT::connections.PrinterConnectionTests  TO verso_api;                  -- only the Worker cleans up tests
DENY INSERT         ON OBJECT::connections.PrinterConnectionTests  TO verso_worker;               -- only the API requests a test
DENY DELETE         ON OBJECT::connections.SignatureConnections    TO verso_api, verso_worker;  -- connections are deactivated, never deleted (ADR 0042)
DENY UPDATE         ON OBJECT::connections.SignatureConnections    TO verso_worker;               -- only the API changes a connection
DENY DELETE         ON OBJECT::connections.SignatureConnectionTests TO verso_api;                 -- only the Worker cleans up tests
DENY INSERT         ON OBJECT::connections.SignatureConnectionTests TO verso_worker;              -- only the API requests a test
DENY DELETE         ON OBJECT::connections.Webhooks                TO verso_api, verso_worker;  -- webhooks are switched off, never deleted (ADR 0083)
DENY INSERT         ON OBJECT::connections.Webhooks                TO verso_worker;               -- only the API creates one
DENY DELETE         ON OBJECT::connections.WebhookDeliveries       TO verso_api;                  -- only the Worker cleans up messages
DENY DELETE         ON OBJECT::connections.AiConnections           TO verso_api, verso_worker;  -- connections are deactivated, never deleted (ADR 0087)
DENY UPDATE         ON OBJECT::connections.AiConnections           TO verso_worker;               -- only the API changes a connection
DENY DELETE         ON OBJECT::connections.AiConnectionTests       TO verso_api;                  -- only the Worker cleans up tests
DENY INSERT         ON OBJECT::connections.AiConnectionTests       TO verso_worker;               -- only the API requests a test
DENY DELETE         ON OBJECT::connections.MappingSuggestions      TO verso_api;                  -- only the Worker cleans up suggestion requests
DENY INSERT         ON OBJECT::connections.MappingSuggestions      TO verso_worker;               -- only the API records a request
DENY DELETE         ON SCHEMA::assistant                    TO verso_api;                  -- only the Worker cleans up Assistant messages (ADR 0045)
DENY INSERT         ON SCHEMA::assistant                    TO verso_worker;               -- only the API records a question
DENY DELETE         ON OBJECT::ingestion.FolderLocations  TO verso_api, verso_worker;  -- withdrawn locations are disabled, never deleted
DENY UPDATE         ON OBJECT::ingestion.FolderFiles      TO verso_api;               -- only the Worker changes ingestion records

DENY DELETE         ON OBJECT::ingestion.TypedFolderPaths       TO verso_api, verso_worker;  -- published workflows and ingestion records refer to them
DENY INSERT, UPDATE ON OBJECT::ingestion.TypedFolderPaths       TO verso_worker;               -- the Worker only reads them
