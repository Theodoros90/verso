using Hangfire;
using Verso.Archives;
using Verso.Application;
using Verso.Infrastructure;
using Verso.Infrastructure.Documents;
using Verso.Infrastructure.Jobs;
using Verso.Rendering;
using Verso.Rendering.Docx;
using Verso.Rendering.PdfCombine;
using Verso.Rendering.Pdf;
using Verso.Databases;
using Verso.Mailboxes;
using Verso.Scripting;
using Verso.Sftp;
using Verso.Ftp;
using Verso.Ocr;
using Verso.Worker;

var builder = Host.CreateApplicationBuilder(args);

// Runs as a Windows service on servers (docs/runbook.md); from a console (dotnet run, tests) this does nothing.
// As a service, warnings and errors also go to the Windows Event Log (source "Verso.Worker"), and the content root is the exe folder.
builder.Services.AddWindowsService(options => options.ServiceName = "Verso Worker");

// The Assistant's model call (ADR 0045): Assistant:TimeoutSeconds, how long the Worker waits for the model.
builder.Services.AddSingleton(builder.Configuration.GetSection(Verso.Application.Assistant.AssistantOptions.Section).Get<Verso.Application.Assistant.AssistantOptions>() ?? new Verso.Application.Assistant.AssistantOptions());
builder.Services.AddVersoPersistence(builder.Configuration);
builder.Services.AddVersoWorkerUseCases();

// PDF printing with Chromium: only this process ever starts a browser (the API never does).
builder.Services.Configure<PdfPrinterOptions>(builder.Configuration.GetSection(PdfPrinterOptions.Section));
builder.Services.AddSingleton<ChromiumPdfPrinter>();
// Header/footer page rules (first page only, last page only…) are applied around Chromium, which can only repeat a band on every page.
builder.Services.AddSingleton<IPdfPrinter>(sp => new PageRulePdfPrinter(sp.GetRequiredService<ChromiumPdfPrinter>(), sp.GetRequiredService<IPdfCombiner>()));
builder.Services.AddHostedService<PdfPrinterWarmUp>();

// Word output: plain text blocks → .docx (Open XML SDK; no browser, no scripting).
builder.Services.AddSingleton<IDocxWriter, DocxWriter>();

// Combine PDFs: joins PDFs Verso generated itself (PDFsharp; no browser, no scripting).
builder.Services.AddSingleton<IPdfCombiner, PdfSharpCombiner>();

// Protect PDF: AES-256 encryption of a PDF the run made (PDFsharp; ADR 0056). Its passwords come from IPdfPasswords (Infrastructure).
builder.Services.AddSingleton<IPdfProtector, PdfSharpProtector>();

// Seal PDF: signs a PDF with a certificate in the Windows store, named in Sealing:Seals (ADR 0085); authors only name a seal key.
builder.Services.AddSingleton<IPdfSealer, PdfSharpSealer>();
builder.Services.AddVersoSealing(builder.Configuration);

// Extract fields: reads the text layer and form field values of uploaded or emailed PDFs (PdfPig; nothing in the PDF runs; ADR 0027, ADR 0066).
builder.Services.AddSingleton<IPdfTextReader, PdfPigTextReader>();

// OCR of scanned PDF pages and PNG / JPEG images for Extract fields and Classify document (Tesseract; ADR 0068). Language data from Ocr:TessdataPath (a
// relative path is under the content root); without it scanned documents fail ocr.not_configured, digital ones are unaffected.
var ocrOptions = builder.Configuration.GetSection(OcrOptions.Section).Get<OcrOptions>() ?? new OcrOptions();
if (ocrOptions.TessdataPath.Length > 0 && !Path.IsPathRooted(ocrOptions.TessdataPath))
{
    ocrOptions = ocrOptions with { TessdataPath = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, ocrOptions.TessdataPath)) };
}

builder.Services.AddSingleton<IOcrReader>(new TesseractOcrReader(ocrOptions));

// Send email: the bank's SMTP relay from the Email section (ADR 0006); credentials only from the environment or a secret store.
builder.Services.AddVersoEmail(builder.Configuration);
builder.Services.AddVersoDatabaseConnections(builder.Configuration);
builder.Services.AddVersoApiConnections(builder.Configuration);
// Development only: Extract fields may use a model server on this machine (AiExtract:DevModelUrl, ADR 0027 addendum 1); set outside Development, the Worker stops here.
var devModelUrl = builder.Services.AddVersoAiExtractDevModel(builder.Configuration, builder.Environment.IsDevelopment());
builder.Services.AddVersoSmsConnections(builder.Configuration);
builder.Services.AddVersoDatabaseDrivers(); // PostgreSQL, MySQL / MariaDB, Oracle probes (Verso.Databases)
builder.Services.AddVersoMailboxConnections(builder.Configuration); // MailboxConnections:AllowedServers
builder.Services.AddVersoMailboxReaders(); // Microsoft 365, Gmail, IMAP, POP3 readers (Verso.Mailboxes, ADR 0024)
builder.Services.AddVersoSftpConnections(builder.Configuration); // SftpConnections:AllowedServers, Test connection and Upload to SFTP (ADR 0040)
builder.Services.AddVersoSftpClient(); // the SSH.NET client (Verso.Sftp)
builder.Services.AddVersoFtpsConnections(builder.Configuration); // FtpsConnections:AllowedServers, Test connection and the FTPS folder input (ADR 0064)
builder.Services.AddVersoFtpsClient(); // the FluentFTP client (Verso.Ftp)
builder.Services.AddVersoSharePoint(builder.Configuration); // SharePoint Online through Microsoft Graph: Test connection and the SharePoint folder input (ADR 0097)
builder.Services.AddVersoAzureBlob(builder.Configuration); // Azure Blob Storage: Test connection and the Azure Blob input (ADR 0098)
builder.Services.AddVersoS3(builder.Configuration); // Amazon S3: Test connection, the Amazon S3 input and Get S3 file (ADR 0099)
builder.Services.AddVersoPrinters(builder.Configuration); // PrinterConnections:AllowedServers, Test connection and Print document over IPP (ADR 0084)
builder.Services.AddVersoScripting(); // the Jint engine of Transform data JavaScript rules (Verso.Scripting, ADR 0048)
builder.Services.AddVersoArchives(); // the 7z and RAR reader of the inputs that unpack archives (Verso.Archives, ADR 0072 addendum 1)
builder.Services.AddVersoSignatureConnections(builder.Configuration); // DocuSign: Test connection, Request e-signature and the envelope follow-up (ADR 0042)

// Print queue: PDFs and job files go to the spool folders in Print:Queues (ADR 0007); authors only name a queue key.
builder.Services.AddVersoPrintSpooler(builder.Configuration);
// Write metadata file: local locations in FileOutput:Locations (ADR 0046); authors only name a location key.
builder.Services.AddVersoFileOutput(builder.Configuration);

// Archived documents (local file system in the MVP; Documents:RootPath). Only the Worker writes.
builder.Services.AddVersoDocumentStore(builder.Configuration);

// Hangfire server: runs PDF previews, executions, and the recurring cleanup and execution-dispatch jobs.
builder.Services.AddVersoJobServer(builder.Configuration);
builder.Services.AddHostedService<WorkerHeartbeat>();
builder.Services.AddHostedService<RecurringJobsRegistration>();

// Folder input: approved folders from FolderInput:Locations, read as this service's identity (no stored passwords).
builder.Services.AddVersoFolderAccess(builder.Configuration);
builder.Services.AddHostedService<FolderInputService>();

// File upload retention (ADR 0023): hourly, expires or removes staged uploads no run took within Uploads:Retention (options come from AddVersoPersistence).
builder.Services.AddHostedService<UploadRetentionService>();
// Deduplicate keys (ADR 0033): hourly, removes expired keys and the keys runs gave back but could not delete.
builder.Services.AddHostedService<DedupRetentionService>();
builder.Services.AddHostedService<EventTimeoutService>(); // Wait for event: times out due waits every 30 seconds, removes old resolved ones (ADR 0036)
builder.Services.AddHostedService<WebhookDeliveryService>(); // Event webhooks: sends the messages about finished and waiting runs every 5 seconds (ADR 0083)
builder.Services.AddHostedService<SignaturePollingService>(); // Request e-signature: follows sent envelopes, at most once per 15 minutes each (ADR 0042)
builder.Services.AddHostedService<PrintJobPollingService>(); // Print document: follows the jobs runs wait for, once a minute each (ADR 0084)
builder.Services.AddHostedService<MailboxPollingService>(); // Email inbox: reads the mailboxes of Email inbox steps (ADR 0024)
builder.Services.AddHostedService<SftpPollingService>(); // SFTP folder input: reads the folders of SFTP folder inputs with a connection (ADR 0044)
builder.Services.AddHostedService<FtpsPollingService>(); // FTPS folder input: reads the folders of FTPS folder inputs (ADR 0064)
builder.Services.AddHostedService<SharePointListPollingService>(); // SharePoint list input: reads new items on the schedule of SharePoint list inputs (ADR 0097)
builder.Services.AddHostedService<SharePointPollingService>(); // SharePoint folder input: reads new files of SharePoint folder inputs (ADR 0097)
builder.Services.AddHostedService<AzureBlobPollingService>(); // Azure Blob input: reads new files of Azure Blob inputs (ADR 0098)
builder.Services.AddHostedService<S3PollingService>(); // Amazon S3 input: reads new files of Amazon S3 inputs (ADR 0099)
builder.Services.AddHostedService<ScheduledTriggerService>(); // Scheduled trigger: starts a run at the times of an enabled trigger's cron (ADR 0026)
builder.Services.AddHostedService<DatabasePollingService>(); // Database query input: runs the scheduled SELECT of Database query inputs (ADR 0025)
builder.Services.AddHostedService<ErpPollingService>(); // ERP connector: reads new records on the schedule of ERP connectors with a connection (ADR 0096)

var host = builder.Build();
if (TesseractOcrReader.SetupProblem(ocrOptions) is { } ocrProblem)
{
    OcrLog.NotSetUp(host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Verso.Worker.Ocr"), ocrProblem);
}

host.Services.GetRequiredService<Verso.Infrastructure.Sealing.CertificatePdfSeals>().LogSetup(); // a missing, expired or soon-ending certificate shows at start-up

if (devModelUrl is not null)
{
    AiExtractDevModelLog.UsingLocalModel(host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Verso.Worker.AiExtract"), devModelUrl);
}

host.Run();
