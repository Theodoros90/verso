using System.Text.Json;
using System.Text.Json.Nodes;

namespace Verso.Application.Workflows;

public sealed record PortDto(string Id, string Label, bool Required);

/// <summary>
/// One node type. <see cref="ConfigSchema"/> is a JSON Schema subset (see <see cref="ConfigSchemaValidator"/>);
/// <c>x-widget</c> and <c>x-enumLabels</c> are hints for the designer's generated settings panel.
/// </summary>
public sealed record NodeTypeDto(
    string Type,
    string Label,
    string Category,
    string Description,
    IReadOnlyList<PortDto> Inputs,
    IReadOnlyList<PortDto> Outputs,
    JsonElement ConfigSchema,
    JsonElement Defaults);

/// <summary>
/// The node catalog is code, not data (plan §4). Types: ftps-folder (real: reads an FTPS server through an FTPS connection, ADR 0064), api-trigger, erp-connector (real with an API connection: starts one run per new record on a schedule, ADR 0096), file-upload, sftp-folder, email-inbox, database-query and scheduled-trigger (simulated), form-submission (real with fields: a form signed-in Operators and Admins fill in, checked by the step, ADR 0043), manual-trigger (real: a Run… button submits the typed value, ADR 0034),
/// folder-input (real: the Worker reads approved folders, see Ingestion), parse (real: JSON/XML/CSV text in a field of the data), map-fields (real: copies and transforms fields), transform (real: calculates and reshapes values with fixed rules), lookup-enrich (simulated: configures a keyed lookup, nothing is looked up), deduplicate (simulated: the outcome is the one chosen in the step, nothing is stored), merge-data (real: joins the data with a lookup table typed into the step), query-database (real: one SELECT typed into the step, run by the Worker on a Database connection, ADR 0019), run-command (real: runs one shared database command kept in Configuration, reads only, ADR 0052), call-procedure (real: calls one stored procedure by name on a Database connection that allows procedures, reads or changes data, ADR 0039), if-else (real: sends the run down a yes or no path by comparing one field), switch (real: routes the run by a field's value into one of several branches), for-each (real: repeats the steps after it once per item of a list), parallel-branches (real: runs two paths one after the other, ADR 0009), wait-branches (real: the join of the two paths, ADR 0009), wait-event (simulated, or real: pauses the run until an event with the same key is posted to the API, ADR 0036), approval (real: pauses the run until a person approves or declines, ADR 0002), validate, generate-pdf, generate-docx (real, ADR 0003), generate-email (real: an HTML email body built from the step's own text, ADR 0004; never sent), combine-pdfs (real: joins the PDFs the run generated into one, ADR 0005), protect-pdf (real: locks the run's PDF with a password, AES-256, ADR 0056), seal-pdf (real: signs the run's PDF with a certificate of the bank on the Worker server, ADR 0085), send-email (real: SMTP through the relay in the Worker's configuration, ADR 0006), print-queue (real: PDF and job file into a configured spool folder, ADR 0007), ai-extract (real: a model on the bank's model server reads named values from the run's document, Verso checks them, ADR 0027), ai-classify (real: the same model sorts the run's document into one of the author's categories, one output per category, ADR 0028), human-review (real: pauses the run until a person corrects and approves the values under one field, next to the run's document, ADR 0029), ai-draft (real: the model drafts a short text from facts picked from the run data; its output must lead straight to a Human review, ADR 0030), request-signature (simulated, or real: sends one DocuSign envelope through a signature connection and waits for the signers, ADR 0042), return-document (real: the run's document becomes the answer to the system that submitted the run, ADR 0086), assemble-pack (real with mode real: the run's documents in one ZIP or combined PDF, ADR 0035; simulated otherwise), archive.
/// Adding a type here (with a handler in M7) needs no schema change.
/// </summary>
public static class NodeCatalog
{
    public const string ApiTrigger = "api-trigger";
    public const string ErpConnector = "erp-connector";
    public const string FileUpload = "file-upload";
    public const string SftpFolder = "sftp-folder";
    public const string FtpsFolder = "ftps-folder";
    public const string SharePointFolder = "sharepoint-folder";
    public const string AzureBlobFolder = "azure-blob-folder";
    public const string S3Folder = "s3-folder";
    public const string GetSharePointFile = "get-sharepoint-file";
    public const string GetAzureBlobFile = "get-azure-blob-file";
    public const string GetS3File = "get-s3-file";
    public const string SharePointList = "sharepoint-list";
    public const string EmailInbox = "email-inbox";
    public const string DatabaseQuery = "database-query";
    public const string FormSubmission = "form-submission";
    public const string ScheduledTrigger = "scheduled-trigger";
    public const string ManualTrigger = "manual-trigger";
    public const string FolderInput = "folder-input";
    public const string ParseContent = "parse";
    public const string MapFields = "map-fields";
    public const string TransformData = "transform";
    public const string MergeData = "merge-data";
    public const string QueryDatabase = "query-database";
    public const string WriteDatabase = "write-database";
    public const string CallProcedure = "call-procedure";
    public const string RunCommand = "run-command";
    public const string CreateFormLink = "request-form";
    public const string FetchApi = "fetch-api";
    public const string CallSoap = "call-soap";
    public const string SendSms = "send-sms";
    public const string AiExtract = "ai-extract";
    public const string AiClassify = "ai-classify";
    public const string HumanReviewStep = "human-review";
    public const string AiDraft = "ai-draft";
    public const string AiPrompt = "ai-prompt";
    public const string AiCheck = "ai-check";
    public const string RedactData = "redact-data";
    public const string LookupEnrich = "lookup-enrich";
    public const string Deduplicate = "deduplicate";
    public const string IfElse = "if-else";
    public const string SwitchRoute = "switch";
    public const string ForEach = "for-each";
    public const string ParallelBranches = "parallel-branches";
    public const string WaitBranches = "wait-branches";
    public const string WaitEvent = "wait-event";
    public const string ApprovalStep = "approval";
    public const string Validate = "validate";
    public const string GeneratePdf = "generate-pdf";
    public const string GenerateDocx = "generate-docx";
    public const string GenerateEmail = "generate-email";
    public const string CombinePdfs = "combine-pdfs";
    public const string ProtectPdf = "protect-pdf";
    public const string SealPdf = "seal-pdf";
    public const string ReturnDocument = "return-document";
    public const string GenerateExcel = "generate-excel";
    public const string GenerateXml = "generate-xml";
    public const string GenerateJson = "generate-json";
    public const string GenerateCsv = "generate-csv";
    public const string GenerateText = "generate-text";
    public const string AppendExcel = "append-excel";
    public const string AssemblePack = "assemble-pack";
    public const string SendEmail = "send-email";
    public const string PrintQueue = "print-queue";
    public const string PrintDocument = "print-document";
    public const string UploadSftp = "upload-sftp";
    public const string UploadFtps = "upload-ftps";
    public const string FolderOutput = "folder-output";
    public const string WriteMetadata = "write-metadata";
    public const string DeliverApi = "deliver-api";
    public const string RequestSignature = "request-signature";
    public const string Archive = "archive";

    public const string LatestPublished = "latest-published";

    /// <summary>The inputs that start a run with one staged file, "the uploaded file" to later steps: File upload, SharePoint folder (ADR 0097), Azure Blob Storage (ADR 0098) and Amazon S3 (ADR 0099).</summary>
    public static bool GivesUploadedFile(string type) => type is FileUpload or SharePointFolder or AzureBlobFolder or S3Folder;

    /// <summary>The steps that fetch one file during a run and keep a copy: Get SharePoint file (ADR 0097), Get Azure Blob file (ADR 0098) and Get S3 file (ADR 0099).</summary>
    public static bool FetchesFile(string type) => type is GetSharePointFile or GetAzureBlobFile or GetS3File;

    /// <summary>The steps that render a template version into a document (PDF or Word).</summary>
    public static bool IsDocumentStep(string type) => type is GeneratePdf or GenerateDocx;

    /// <summary>Whether the step renders a template version: a document step, or a Generate HTML email step set to an email template (ADR 0079).</summary>
    public static bool UsesTemplate(WorkflowNode node) => IsDocumentStep(node.Type) || (node.Type == GenerateEmail && Executions.GenerateEmailStep.FromTemplate(node.Config));

    /// <summary>Send email's 'Subject from' choices (ADR 0079).</summary>
    public const string SubjectFromStep = "step";
    public const string SubjectFromHtmlEmail = "html-email";

    /// <summary>
    /// The steps that change something outside Verso that can't be taken back (a database write, a sent SMS). The engine never retries them automatically and
    /// never runs them twice by itself: a step found Running fails the run with an unknown outcome, a shutdown mid-step leaves it Running, the run's time limit is
    /// a final failure, a succeeded one is only replayed on resume, and a For each containing one checks that its list is unchanged before resuming (ADR 0020).
    /// (A step may still ask for a retry with a retryable <c>StepException</c> when it knows nothing has changed yet, as Upload to SFTP does before its rename.)
    /// </summary>
    public static bool ChangesOutsideWorld(string type) => type is WriteDatabase or SendSms or WriteMetadata or FolderOutput or AppendExcel or UploadFtps or PrintDocument;

    /// <summary>
    /// <see cref="ChangesOutsideWorld(string)"/> for one node: also a Call stored procedure step whose effect is "Changes data" (ADR 0039) and an Upload to SFTP
    /// step with a connection (ADR 0040), which follow the same rules. A procedure that only reads is an ordinary step (retried like a query, called again on
    /// resume); a simulated upload changes nothing.
    /// </summary>
    public static bool ChangesOutsideWorld(string type, JsonElement config) =>
        ChangesOutsideWorld(type)
        || (type == CallProcedure && Executions.StoredProcedureStep.ChangesData(config))
        || (type == UploadSftp && Executions.UploadSftpStep.IsReal(config))
        || (type == DeliverApi && Executions.DeliverApiStep.IsReal(config))
        || (type == CallSoap && Executions.CallSoapStep.ChangesData(config))
        || (type == RequestSignature && Executions.RequestSignatureStep.IsReal(config));

    /// <summary>Every step that leaves a document for a later Archive step: the template steps and the HTML email (which needs no template).</summary>
    public static bool ProducesDocument(string type) => IsDocumentStep(type) || type is GenerateEmail or GenerateExcel or GenerateXml or GenerateJson or GenerateCsv or GenerateText or CombinePdfs or ProtectPdf or SealPdf;

    /// <summary>Send email's 'Attach' choice that sends the path's latest HTML email as the message with its latest other document attached (ADR 0077).</summary>
    public const string AttachHtmlAndDocument = "html-and-document";

    /// <summary>What a Send email step attaches: nothing, the run's current document, or an HTML email with a document.</summary>
    public static readonly IReadOnlyDictionary<string, string> EmailAttach = new Dictionary<string, string>
    {
        ["none"] = "Nothing",
        ["document"] = "The generated document",
        [AttachHtmlAndDocument] = "HTML email as the message, with the document attached",
    };

    /// <summary>Page order of a Combine PDFs step: stored keys and labels.</summary>
    public static readonly IReadOnlyDictionary<string, string> CombineOrders = new Dictionary<string, string>
    {
        ["generated"] = "In the order generated",
        ["reverse"] = "Last generated first",
    };

    /// <summary>Where a Protect PDF step gets its password (ADR 0056): stored keys and labels.</summary>
    public static readonly IReadOnlyDictionary<string, string> PdfPasswordModes = new Dictionary<string, string>
    {
        [Executions.ProtectPdfStep.Generated] = "Generated by Verso",
        [Executions.ProtectPdfStep.FromData] = "Built from the run's data",
    };

    /// <summary>Presets of the Generate HTML email step: stored keys and their labels.</summary>
    public static readonly IReadOnlyDictionary<string, string> EmailLayouts = new Dictionary<string, string>
    {
        ["invoice"] = "Invoice email",
        ["statement"] = "Statement ready",
        ["reminder"] = "Payment reminder",
    };

    /// <summary>Word's editing restriction for a Generate DOCX step (advisory: no password). Keys are stored in the workflow; labels as in the prototype.</summary>
    public static readonly IReadOnlyDictionary<string, string> DocxEditing = new Dictionary<string, string>
    {
        ["allow"] = "Allow edits",
        ["trackedChanges"] = "Tracked changes only",
        ["readOnly"] = "Read only",
    };

    /// <summary>Field types the Validate node can check (labels as in the prototype).</summary>
    public static readonly IReadOnlyDictionary<string, string> FieldTypes = new Dictionary<string, string>
    {
        ["text"] = "Text",
        ["number"] = "Number",
        ["date"] = "Date (YYYY-MM-DD)",
        ["email"] = "Email address",
        ["eu-vat"] = "EU VAT number",
        ["iban"] = "IBAN",
    };

    /// <summary>How callers of the (mock) webhook authenticate. Descriptive only: nothing listens at the mock path.</summary>
    public static readonly IReadOnlyDictionary<string, string> AuthMethods = new Dictionary<string, string>
    {
        ["none"] = "None",
        ["api-key"] = "API key in header",
        ["hmac-sha256"] = "HMAC SHA-256 signature",
        ["oauth2"] = "OAuth 2.0 bearer token",
        ["mtls"] = "Mutual TLS",
    };

    /// <summary>The systems an ERP connector reads from (ADR 0096); they decide how the list is asked for and read.</summary>
    public static readonly IReadOnlyDictionary<string, string> ErpSystems = new Dictionary<string, string>
    {
        ["dynamics-365"] = "Microsoft Dynamics 365",
        ["sap-s4hana"] = "SAP S/4HANA",
        ["oracle-netsuite"] = "Oracle NetSuite",
        ["other"] = "Another system with a JSON API",
    };

    public static readonly IReadOnlyDictionary<string, string> UploadSizes = new Dictionary<string, string>
    {
        ["1mb"] = "1 MB",
        ["10mb"] = "10 MB",
        ["25mb"] = "25 MB",
    };

    public static readonly IReadOnlyDictionary<string, string> Uploaders = new Dictionary<string, string>
    {
        ["staff"] = "Signed-in staff",
    };

    /// <summary>Assemble document pack step: the format of the pack and the extension its file name must end in.</summary>
    public static readonly IReadOnlyDictionary<string, string> PackFormats = new Dictionary<string, string>
    {
        ["zip"] = "ZIP package",
        ["pdf"] = "Combined PDF",
    };

    /// <summary>Assemble document pack step (ADR 0061): which documents a real pack gathers.</summary>
    public static readonly IReadOnlyDictionary<string, string> PackScopes = new Dictionary<string, string>
    {
        [Executions.AssemblePackStep.ScopeItem] = "This item's documents (the default)",
        [Executions.AssemblePackStep.ScopeRun] = "Every document of the run, all items",
    };

    /// <summary>Assemble document pack step (ADR 0035): simulated (the default, every step saved before) or for real.</summary>
    public static readonly IReadOnlyDictionary<string, string> PackModes = new Dictionary<string, string>
    {
        [Executions.AssemblePackStep.ModeSimulated] = "Simulated",
        [Executions.AssemblePackStep.ModeReal] = "For real",
    };

    /// <summary>Most files a pack may list.</summary>
    public const int MaxPackFiles = Executions.AssemblePackStep.MaxParts;

    /// <summary>Whether a document reference or output name is a plain file name (no path).</summary>
    public static bool IsPlainFileName(string name) => System.Text.RegularExpressions.Regex.IsMatch(name, DocumentRefPattern);

    /// <summary>Request e-signature step: the order signers would sign in.</summary>
    public static readonly IReadOnlyDictionary<string, string> SignOrders = new Dictionary<string, string>
    {
        ["sequential"] = "Sequential",
        ["any"] = "Any order",
    };

    /// <summary>Request e-signature step: how long a request would stay open.</summary>
    public static readonly IReadOnlyDictionary<string, string> SignExpiries = new Dictionary<string, string>
    {
        ["3d"] = "3 days",
        ["7d"] = "7 days",
        ["30d"] = "30 days",
    };

    /// <summary>Wait for event step: the longest it would wait.</summary>
    public static readonly IReadOnlyDictionary<string, string> EventWaits = new Dictionary<string, string>
    {
        ["1h"] = "1 hour",
        ["24h"] = "24 hours",
        ["7d"] = "7 days",
        ["30d"] = "30 days",
    };

    /// <summary>Wait for event step (ADR 0036): simulated (the default, every step saved before) or for real.</summary>
    public static readonly IReadOnlyDictionary<string, string> EventModes = new Dictionary<string, string>
    {
        [Executions.WaitEventStep.ModeSimulated] = "Simulated",
        [Executions.WaitEventStep.ModeReal] = "For real",
    };

    /// <summary>Wait for event step: the outcome the simulated step produces.</summary>
    public static readonly IReadOnlyDictionary<string, string> EventOutcomes = new Dictionary<string, string>
    {
        ["received"] = "Received",
        ["timeout"] = "Timed out",
    };

    /// <summary>Deduplicate step: how far duplicates are looked for.</summary>
    public static readonly IReadOnlyDictionary<string, string> DedupScopes = new Dictionary<string, string>
    {
        ["current-batch"] = "Current batch",
        ["across-runs"] = "Across runs",
    };

    /// <summary>Deduplicate step: how long an Across runs step remembers keys.</summary>
    public static readonly IReadOnlyDictionary<string, string> DedupRetentions = new Dictionary<string, string>
    {
        ["1d"] = "1 day",
        ["7d"] = "7 days",
        ["30d"] = "30 days",
        ["90d"] = "90 days",
    };

    /// <summary>Deduplicate step: whether it checks for real (ADR 0033); a step saved before has no mode and is simulated.</summary>
    public static readonly IReadOnlyDictionary<string, string> DedupModes = new Dictionary<string, string>
    {
        [Executions.DeduplicateStep.ModeSimulated] = "Simulated",
        [Executions.DeduplicateStep.ModeReal] = "For real",
    };

    /// <summary>Deduplicate step: the outcome the simulated step produces.</summary>
    public static readonly IReadOnlyDictionary<string, string> DedupOutcomes = new Dictionary<string, string>
    {
        ["unique"] = "Unique",
        ["duplicate"] = "Duplicate",
    };

    /// <summary>What a Lookup / enrich step does when nothing matches.</summary>
    public static readonly IReadOnlyDictionary<string, string> LookupMissing = new Dictionary<string, string>
    {
        ["continue"] = "Continue with empty result",
        ["fail"] = "Fail the run",
    };

    /// <summary>Where a Lookup / enrich step looks a record up (ADR 0032).</summary>
    public static readonly IReadOnlyDictionary<string, string> LookupSources = new Dictionary<string, string>
    {
        [Executions.LookupEnrichStep.SourceNone] = "None (simulated)",
        [Executions.LookupEnrichStep.SourceDatabase] = "Database table",
        [Executions.LookupEnrichStep.SourceApi] = "API",
        [Executions.LookupEnrichStep.SourceSharePoint] = "SharePoint list",
    };

    /// <summary>Who may fill in a Form submission step's form.</summary>
    public static readonly IReadOnlyDictionary<string, string> FormAccess = new Dictionary<string, string>
    {
        ["staff"] = "Signed-in staff",
        ["portal-customers"] = "Customers (personal link)",
    };

    /// <summary>Check intervals of the SFTP and FTPS folder inputs: the Folder input's choices (<see cref="FolderScanIntervals"/>), the custom one in <c>pollMs</c>.</summary>
    /// <summary>ADR 0072: the ZIP settings of the Folder, SFTP folder and FTPS folder inputs (properties of the schema, ending with a comma).</summary>
    private const string ZipProperties = """
                "zip": { "type": "string", "title": "ZIP files", "enum": ["refuse", "unpack"], "x-enumLabels": ["Refuse them (moved to the failed folder)", "Unpack them: one run per file inside"], "default": "refuse",
                  "description": "Unpack: each file inside a .zip starts its own run, as if it had arrived alone (the same types and size limit; folders inside are ignored, ZIPs inside a ZIP and password-protected ZIPs refused; at most 100 files and 100 MB unpacked). The ZIP is moved once all its runs have started. The file pattern must match .zip files." },
                "zipBadEntries": { "type": "string", "title": "Files in a ZIP Verso can't take", "enum": ["refuse-zip", "skip"], "x-enumLabels": ["Refuse the whole ZIP (nothing runs)", "Skip them and run the rest"], "default": "refuse-zip",
                  "x-showWhen": { "field": "zip", "equals": "unpack" } },
                "archiveFormats": { "type": "string", "title": "Archive formats", "enum": ["zip", "zip-7z-rar"], "x-enumLabels": ["ZIP only", "ZIP, 7z and RAR"], "default": "zip",
                  "description": "7z and RAR archives are unpacked by the same rules as a ZIP; password-protected archives and RAR archives split into several files are refused. The file pattern must match them too.",
                  "x-showWhen": { "field": "zip", "equals": "unpack" } },
    """;

    public static readonly IReadOnlyDictionary<string, string> RemotePolls = new Dictionary<string, string>
    {
        ["every-minute"] = "Every minute",
        ["every-5-minutes"] = "Every 5 minutes",
        ["every-15-minutes"] = "Every 15 minutes",
        ["hourly"] = "Hourly",
        [Ingestion.FolderPaths.CustomInterval] = "Custom (milliseconds)",
    };

    /// <summary>How often a SharePoint folder, Azure Blob or Amazon S3 input checks: every check reads the whole folder, so not every minute (ADR 0097, ADR 0098, ADR 0099).</summary>
    public static readonly IReadOnlyDictionary<string, string> SharePointPolls = RemotePolls.Where(p => p.Key != "every-minute").ToDictionary(p => p.Key, p => p.Value);

    private const string HostPattern = @"^[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?$";

    /// <summary>An https address: a host, an optional port and path. No user name or password, no query string or fragment.</summary>
    private const string ApiUrlPattern = @"^https://[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?(:[0-9]{1,5})?(/[A-Za-z0-9._~/%-]*)?$";

    private const string FolderPattern =@"^/[A-Za-z0-9._~/ -]*$";

    private const string FilePatternPattern = @"^[A-Za-z0-9._*?-]*$";

    /// <summary>A plain mailbox address: no display name, no spaces.</summary>
    /// <summary>An event name such as signature.completed.</summary>
    /// <summary>A document reference such as agreement.pdf: a plain name, no path.</summary>
    private const string DocumentRefPattern = @"^[A-Za-z0-9][A-Za-z0-9._ -]*$";

    public const string EventNamePattern = @"^[A-Za-z][A-Za-z0-9._-]*$";

    private const string MailboxPattern = @"^[^@\s<>,;]+@[^@\s<>,;]+\.[^@\s<>,;]+$";

    /// <summary>A mail folder name such as Inbox or Accounts/Invoices.</summary>
    private const string MailFolderPattern = @"^[A-Za-z0-9][A-Za-z0-9 ._/-]*$";

    public static readonly IReadOnlyDictionary<string, string> TimeZones = new Dictionary<string, string>
    {
        ["Europe/Nicosia"] = "Europe/Nicosia",
        ["UTC"] = "UTC",
        ["Europe/Luxembourg"] = "Europe/Luxembourg",
    };

    /// <summary>Five space-separated cron fields (minute hour day-of-month month day-of-week).</summary>
    private const string CronPattern = @"^[0-9A-Za-z*/,?#-]+( [0-9A-Za-z*/,?#-]+){4}$";

    /// <summary>Who may start a manual run (descriptive only: the step records the intent, nothing enforces it yet).</summary>
    public static readonly IReadOnlyDictionary<string, string> ManualStarters = new Dictionary<string, string>
    {
        ["template-leads"] = "Template leads",
        ["credit-control"] = "Credit control team",
        ["workspace"] = "Anyone in the workspace",
    };

    /// <summary>Scan intervals of the folder-input trigger (values in <see cref="Ingestion.FolderPaths.Intervals"/>).</summary>
    public static readonly IReadOnlyDictionary<string, string> FolderScanIntervals = new Dictionary<string, string>
    {
        ["every-minute"] = "Every minute",
        ["every-5-minutes"] = "Every 5 minutes",
        ["every-15-minutes"] = "Every 15 minutes",
        ["hourly"] = "Hourly",
        [Ingestion.FolderPaths.CustomInterval] = "Custom (milliseconds)",
    };

    public static readonly IReadOnlyDictionary<string, string> ErpModes = new Dictionary<string, string>
    {
        ["on-post"] = "When a record is posted",
        ["every-15-minutes"] = "Every 15 minutes",
        ["nightly"] = "Nightly batch",
    };

    private const string TodayExample = "{{today}}";
    private const string DatePieceExample = "{{today-7 | M/d/yyyy}}";
    private const string PhonePieceExample = "{{customer.mobile}}";
    private const string NamePieceExample = "{{customer.name}}";
    private const string SignerEmailExample = "{{customer.email}}";
    private const string FileNameExample = "{{invoice.number}}"; // likewise
    private static readonly string MetadataXmlExample = Escape("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<document>\n  <id>{{invoice.number}}</id>\n  <file name=\"{{verso.document.fileName}}\" sha256=\"{{verso.document.sha256}}\"/>\n</document>");
    private static readonly string MetadataJsonExample = Escape("{\n  \"id\": \"{{invoice.number}}\",\n  \"file\": { \"name\": \"{{verso.document.fileName}}\", \"bytes\": {{verso.document.sizeBytes}}, \"sha256\": \"{{verso.document.sha256}}\" }\n}");
    private static readonly string MetadataCsvExample = Escape("id,file,sha256\n{{invoice.number}},{{verso.document.fileName}},{{verso.document.sha256}}");
    private static readonly string MetadataTextExample = Escape("{{invoice.number}}|{{verso.document.fileName}}|{{verso.document.sha256}}");
    private const string JsonValuePieceExample = "\\\"amount\\\": {{invoice.total}}"; // a piece standing as a JSON value, as it reads inside a schema description
    private const string JsonStringPieceExample = "\\\"ref\\\": \\\"INV-{{invoice.number}}\\\"";
    private const string CsvQuotedPieceExample = "\\\"INV {{invoice.number}}\\\"";
    private static readonly string DeliverJsonExample = Escape("{\n  \"reference\": \"{{invoice.number}}\",\n  \"fileName\": \"{{verso.document.fileName}}\",\n  \"file\": \"{{verso.document.content}}\"\n}");
    private static readonly string SoapBodyExample = Escape("<GetCustomer xmlns=\"http://example.com/customers\">\n  <customerId>{{customer.id}}</customerId>\n</GetCustomer>");
    private const string RequestIdPiece = "{{verso.requestId}}";
    private const string DocumentContentPiece = "{{verso.document.content}}";
    private const string PathPieceExample = "{{customer.number}}";// kept out of the raw schema text, where {{ }} means interpolation
    private const string DataPathPattern =@"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*$";

    private const string OptionalDataPathPattern = @"^([A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*)?$";

    /// <summary>A number or a data path (or empty, for settings an operation doesn't use).</summary>
    private const string OperandPattern = @"^(-?[0-9]+(\.[0-9]+)?|[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*)?$";

    private const string EndpointPathPattern = @"^/[A-Za-z0-9._~/-]*$";

    /// <summary>The invoice shape the templates and the Validate step use (tests/fixtures/invoice/sample.json).</summary>
    private const string DefaultExpectedSchema = """
        {
          "type": "object",
          "required": ["invoice", "customer", "lines", "totals"],
          "properties": {
            "invoice": {
              "type": "object",
              "required": ["number", "date"],
              "properties": { "number": { "type": "string" }, "date": { "type": "string" }, "dueDate": { "type": "string" }, "currency": { "type": "string" } }
            },
            "customer": {
              "type": "object",
              "required": ["name"],
              "properties": { "name": { "type": "string" }, "email": { "type": "string" }, "vatNumber": { "type": "string" } }
            },
            "lines": { "type": "array" },
            "totals": {
              "type": "object",
              "required": ["gross"],
              "properties": { "net": { "type": "number" }, "vat": { "type": "number" }, "gross": { "type": "number" } }
            }
          }
        }
        """;

    /// <summary>Synthetic sample (fictional company, .example domain).</summary>
    private const string DefaultSamplePayload = """
        {
          "invoice": { "number": "INV-2026-003901", "date": "2026-11-02", "dueDate": "2026-12-02", "currency": "EUR" },
          "customer": { "name": "Kestrel Logistics Ltd", "email": "ap@kestrel-logistics.example", "vatNumber": "CY99887766K" },
          "lines": [ { "description": "Electricity supply, October 2026", "qty": 18450, "unit": "kWh", "unitPrice": 0.2185, "vatRate": 19, "amount": 4031.33 } ],
          "totals": { "net": 4031.33, "vat": 765.95, "gross": 4797.28 }
        }
        """;

    private static readonly PortDto In = new("in", "In", true);

    public static IReadOnlyList<NodeTypeDto> All { get; } =
    [
        Node(ApiTrigger, "API submission", "input",
            "Starts a run when a system or person submits JSON to the Verso API.",
            [], [new PortDto("out", "Out", true)],
            $$"""
            { "type": "object",
              "properties": {
                "path": { "type": "string", "title": "Path", "minLength": 1, "maxLength": 200, "pattern": "{{Escape(EndpointPathPattern)}}", "x-widget": "endpoint-path",
                  "description": "Mock endpoint for testing. Real runs are submitted to POST /api/v1/workflows/{key}/executions." },
                "auth": { "type": "string", "title": "Authentication method", "enum": {{JsonSerializer.Serialize(AuthMethods.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(AuthMethods.Values)}} },
                "expectedSchema": { "type": "string", "title": "Expected JSON schema", "maxLength": 20000, "x-widget": "json" },
                "samplePayload": { "type": "string", "title": "Sample JSON payload", "maxLength": 20000, "x-widget": "json" } },
              "required": ["path", "auth"] }
            """,
            new JsonObject
            {
                ["path"] = "/hooks/invoices",
                ["auth"] = "hmac-sha256",
                ["expectedSchema"] = DefaultExpectedSchema,
                ["samplePayload"] = DefaultSamplePayload,
            }.ToJsonString()),

        Node(ErpConnector, "ERP connector", "input",
            "Starts one run for each new record of an ERP system (ADR 0096): at the times of the cron schedule the Worker asks Dynamics 365, SAP S/4HANA, Oracle NetSuite or another system with a JSON API for a list of records, with GET requests through an API connection that allows reading, and starts a run with { record: { ... } } for every record whose key has no run yet. Nothing is changed in the ERP. Without a connection the step is simulated and runs are submitted to POST /api/v1/workflows/{key}/executions.",
            [], [new PortDto("out", "Out", true)],
            $$"""
            { "type": "object",
              "properties": {
                "system": { "type": "string", "title": "System", "enum": {{JsonSerializer.Serialize(ErpSystems.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(ErpSystems.Values)}} },
                "connection": { "type": "string", "title": "API connection", "maxLength": 64, "pattern": "{{Escape("^$|" + Connections.DatabaseServers.KeyPattern)}}", "x-widget": "api-connection", "x-allow-none": true, "x-requires-reading": true,
                  "description": "The ERP's address and sign-in, created once in Configuration, Connections (authentication HTTP API). Give it a login that can only read. None keeps the step simulated." },
                "path": { "type": "string", "title": "Path of the records", "maxLength": 500, "x-widget": "mono", "x-showWhen": { "field": "connection", "filled": true },
                  "description": "After the connection's base address, starting with /. Dynamics 365: /companies(<id>)/salesInvoices. SAP: /API_BILLING_DOCUMENT_SRV/A_BillingDocument. NetSuite: /services/rest/record/v1/invoice." },
                "filter": { "type": "string", "title": "Filter", "maxLength": 1000, "x-widget": "multiline", "x-showWhen": [ { "field": "connection", "filled": true }, { "field": "system", "notEquals": "{{Ingestion.ErpInputSettings.Other}}" } ],
                  "description": "Which records, in the system's own words. Dynamics 365 and SAP (OData): status eq 'Open'. NetSuite: dateCreated ON_OR_AFTER \"{{DatePieceExample}}\". Dates: {{TodayExample}} or a few days before it. Return only records that may still need a run: at most {{Ingestion.ErpPolling.ODataPage}} are read at a time ({{Ingestion.ErpPolling.NetSuitePage}} from NetSuite)." },
                "query": { "type": "string", "title": "More query values (one per line)", "maxLength": 2000, "x-widget": "multiline", "x-showWhen": { "field": "connection", "filled": true },
                  "description": "One line per value, as name = value, such as sap-client = 100, $expand = salesInvoiceLines or $orderby = number desc. Dates can be used as in the filter. For another system, put its filter and page size here." },
                "listPath": { "type": "string", "title": "Where the list is", "maxLength": 200, "x-widget": "mono", "x-showWhen": [ { "field": "connection", "filled": true }, { "field": "system", "equals": "{{Ingestion.ErpInputSettings.Other}}" } ],
                  "description": "The path of the list in the JSON answer, such as data.invoices. Empty when the answer is the list itself." },
                "keyFields": { "type": "string", "title": "Key fields", "maxLength": 300, "x-widget": "mono", "x-showWhen": [ { "field": "connection", "filled": true }, { "field": "system", "notEquals": "{{Ingestion.ErpInputSettings.NetSuite}}" } ],
                  "description": "The field that identifies a record, such as id. Several, separated by commas, when only together they do: CompanyCode, AccountingDocument, FiscalYear. A record whose key already started a run never starts another." },
                "includeLines": { "type": "boolean", "title": "Include lines and addresses", "x-showWhen": [ { "field": "connection", "filled": true }, { "field": "system", "equals": "{{Ingestion.ErpInputSettings.NetSuite}}" } ],
                  "description": "Ask NetSuite for the record's sublists and subrecords too (expandSubResources)." },
                "cron": { "type": "string", "title": "Schedule (cron)", "maxLength": 100, "pattern": "{{Escape("^$|" + CronPattern)}}", "x-widget": "mono", "x-showWhen": { "field": "connection", "filled": true },
                  "description": "Five fields: minute, hour, day of month, month, day of week. For example */15 7-18 * * 1-5 runs every 15 minutes on weekdays from 07:00 to 18:45." },
                "tz": { "type": "string", "title": "Time zone", "enum": {{JsonSerializer.Serialize(TimeZones.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(TimeZones.Values)}}, "x-showWhen": { "field": "connection", "filled": true } },
                "maxRecords": { "type": "integer", "title": "Most runs per scheduled time", "minimum": 1, "maximum": {{Ingestion.ErpInputSettings.DefaultMaxRecords}}, "x-showWhen": { "field": "connection", "filled": true },
                  "description": "The rest of the new records wait for the next time." },
                "timeoutSeconds": { "type": "integer", "title": "Time limit per request (seconds)", "minimum": 1, "maximum": 60, "x-showWhen": { "field": "connection", "filled": true } },
                "entity": { "type": "string", "title": "Record type (simulated)", "maxLength": 100, "x-showWhen": { "field": "connection", "filled": false },
                  "description": "Descriptive only: nothing is read while no connection is chosen." },
                "mode": { "type": "string", "title": "Start a run (simulated)", "enum": {{JsonSerializer.Serialize(ErpModes.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(ErpModes.Values)}}, "x-showWhen": { "field": "connection", "filled": false } } },
              "required": ["system"] }
            """,
            """{ "system": "dynamics-365", "connection": "", "path": "", "filter": "", "query": "", "listPath": "", "keyFields": "id", "includeLines": true, "cron": "*/15 * * * *", "tz": "Europe/Nicosia", "maxRecords": 100, "timeoutSeconds": 30, "entity": "Invoices", "mode": "every-15-minutes" }"""),

        Node(FileUpload, "File upload", "input",
            "A signed-in operator uploads one file in Verso. Checked, then a run starts with a reference to the file. With ZIP, 7Z or RAR accepted, each file inside an archive starts its own run.",
            [], [new PortDto("out", "Out", true)],
            $$"""
            { "type": "object",
              "properties": {
                "accept": { "type": "string", "title": "Accepted file types", "minLength": 1, "maxLength": 200,
                  "description": "Comma-separated: PDF, XML, CSV, JSON, TXT, DAT, EDI, PNG, JPG, TIFF, XLSX, ZIP, 7Z, RAR. With ZIP, 7Z or RAR, also list the types allowed inside (such as ZIP, PDF): each file inside starts its own run, as if uploaded alone. Password-protected archives are refused." },
                "maxSize": { "type": "string", "title": "Largest file", "enum": {{JsonSerializer.Serialize(UploadSizes.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(UploadSizes.Values)}} },
                "who": { "type": "string", "title": "Who can upload", "enum": {{JsonSerializer.Serialize(Uploaders.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Uploaders.Values)}} },
                "zipBadEntries": { "type": "string", "title": "Files in a ZIP Verso can't take", "enum": ["refuse-zip", "skip"], "x-enumLabels": ["Refuse the whole ZIP (nothing runs)", "Skip them and run the rest"], "default": "refuse-zip",
                  "description": "Only for an uploaded ZIP, 7z or RAR archive: a file inside of a type not listed, or whose content doesn't match its name." } },
              "required": ["accept", "maxSize", "who"] }
            """,
            """{ "accept": "PDF, XML, CSV", "maxSize": "25mb", "who": "staff" }"""),

        Node(SftpFolder, "SFTP folder", "input",
            "Starts one run for each new file in a folder on an SFTP server, through an SFTP connection an administrator created and allowed workflows to read (ADR 0044). A JSON file is the run's data; an XML or CSV file is passed as text for a Parse step, an Excel workbook (.xlsx) as the CSV text of its first sheet, and a .txt, .dat or .edi file (such as a fixed-width or EDIFACT file) as its text untrimmed. Each file is then moved to the processed folder, or to the failed folder when it can't start a run. With 'None (simulated)' nothing connects to a server and runs are submitted to POST /api/v1/workflows/{key}/executions.",
            [], [new PortDto("out", "Out", true)],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "SFTP connection", "maxLength": 64, "pattern": "{{Escape("^$|" + Sftp.SftpRules.KeyPattern)}}", "x-widget": "sftp-connection", "x-allow-none": true, "x-requires-reading": true,
                  "description": "Which SFTP connection to read through. Connections are created once in Configuration, Connections (authentication SFTP). None keeps the step simulated." },
                "host": { "type": "string", "title": "Host (simulated)", "maxLength": 253, "pattern": "{{Escape("^$|" + HostPattern)}}", "x-widget": "mono", "x-showWhen": { "field": "connection", "filled": false },
                  "description": "A host name such as sftp.example.com. No user name, password or URL. Nothing is read." },
                "folder": { "type": "string", "title": "Folder", "minLength": 1, "maxLength": 300, "pattern": "{{Escape(FolderPattern)}}", "x-widget": "mono",
                  "description": "The folder on the server, starting with /, such as /inbound." },
                "pattern": { "type": "string", "title": "File pattern", "maxLength": 100, "pattern": "{{Escape(FilePatternPattern)}}", "x-widget": "mono",
                  "description": "For example *.xml. Leave empty for every file. With a connection only .json, .xml, .csv, .xlsx, .txt, .dat and .edi files can start a run." },
                "poll": { "type": "string", "title": "Check for files", "enum": {{JsonSerializer.Serialize(RemotePolls.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(RemotePolls.Values)}} },
                "pollMs": { "type": "integer", "title": "Custom check interval (milliseconds)", "minimum": {{Sftp.SftpInputSettings.MinCustomPollMs}}, "maximum": {{Ingestion.FolderPaths.MaxCustomIntervalMs}},
                  "x-showWhen": { "field": "poll", "equals": "{{Ingestion.FolderPaths.CustomInterval}}" },
                  "description": "Time between checks, for example 30000 for every 30 seconds; at least 15000 (the Worker looks for due checks every 15 seconds). Each check signs in to the server, so a short interval means more load on it." },
            {{ZipProperties}}
                "processedFolder": { "type": "string", "title": "Move processed files to", "maxLength": 300, "pattern": "{{Escape("^$|" + FolderPattern)}}", "x-widget": "mono", "x-showWhen": { "field": "connection", "filled": true },
                  "description": "A folder on the server, such as /inbound/processed. It must exist and differ from the folder that is read." },
                "failedFolder": { "type": "string", "title": "Move files that can't start a run to", "maxLength": 300, "pattern": "{{Escape("^$|" + FolderPattern)}}", "x-widget": "mono", "x-showWhen": { "field": "connection", "filled": true },
                  "description": "A folder on the server, such as /inbound/failed: files too large, of another type or not a JSON object." } },
              "required": ["folder", "poll"] }
            """,
            """{ "connection": "", "host": "", "folder": "/inbound", "pattern": "*.xml", "poll": "every-5-minutes", "processedFolder": "/inbound/processed", "failedFolder": "/inbound/failed" }"""),

        Node(FtpsFolder, "FTPS folder", "input",
            "Starts one run for each new file in a folder on an FTP server reached over TLS (FTPS; plain FTP is never used), through an FTPS connection an administrator created and allowed workflows to read (ADR 0064). A JSON file is the run's data; an XML or CSV file is passed as text for a Parse step, an Excel workbook (.xlsx) as the CSV text of its first sheet, and a .txt, .dat or .edi file (such as a fixed-width or EDIFACT file) as its text untrimmed. Each file is then moved to the processed folder, or to the failed folder when it can't start a run.",
            [], [new PortDto("out", "Out", true)],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "FTPS connection", "minLength": 1, "maxLength": 64, "pattern": "{{Escape(Ftps.FtpsRules.KeyPattern)}}", "x-widget": "ftps-connection",
                  "description": "Which FTPS connection to read through. Connections are created once in Configuration, Connections (authentication FTPS)." },
                "folder": { "type": "string", "title": "Folder", "minLength": 1, "maxLength": 300, "pattern": "{{Escape(FolderPattern)}}", "x-widget": "mono",
                  "description": "The folder on the server, starting with /, such as /inbound." },
                "pattern": { "type": "string", "title": "File pattern", "maxLength": 100, "pattern": "{{Escape(FilePatternPattern)}}", "x-widget": "mono",
                  "description": "For example *.xml. Leave empty for every file. Only .json, .xml, .csv, .xlsx, .txt, .dat and .edi files can start a run." },
                "poll": { "type": "string", "title": "Check for files", "enum": {{JsonSerializer.Serialize(RemotePolls.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(RemotePolls.Values)}} },
                "pollMs": { "type": "integer", "title": "Custom check interval (milliseconds)", "minimum": {{Sftp.SftpInputSettings.MinCustomPollMs}}, "maximum": {{Ingestion.FolderPaths.MaxCustomIntervalMs}},
                  "x-showWhen": { "field": "poll", "equals": "{{Ingestion.FolderPaths.CustomInterval}}" },
                  "description": "Time between checks, for example 30000 for every 30 seconds; at least 15000 (the Worker looks for due checks every 15 seconds). Each check signs in to the server, so a short interval means more load on it." },
            {{ZipProperties}}
                "processedFolder": { "type": "string", "title": "Move processed files to", "minLength": 1, "maxLength": 300, "pattern": "{{Escape(FolderPattern)}}", "x-widget": "mono",
                  "description": "A folder on the server, such as /inbound/processed. It must exist and differ from the folder that is read." },
                "failedFolder": { "type": "string", "title": "Move files that can't start a run to", "minLength": 1, "maxLength": 300, "pattern": "{{Escape(FolderPattern)}}", "x-widget": "mono",
                  "description": "A folder on the server, such as /inbound/failed: files too large, of another type or not a JSON object." } },
              "required": ["connection", "folder", "poll", "processedFolder", "failedFolder"] }
            """,
            """{ "connection": "", "folder": "/inbound", "pattern": "*.xml", "poll": "every-5-minutes", "processedFolder": "/inbound/processed", "failedFolder": "/inbound/failed" }"""),

        Node(SharePointFolder, "SharePoint folder", "input",
            "Starts one run for each new file in a folder of a SharePoint Online document library, through a SharePoint connection an administrator created and allowed workflows to read (ADR 0097). The run gets the file as if it had been uploaded: later steps can use it as the uploaded file. Verso only reads: the files stay where they are, and it remembers the ones it has dealt with.",
            [], [new PortDto("out", "Out", true)],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "SharePoint connection", "minLength": 1, "maxLength": 64, "pattern": "{{Escape(SharePoint.SharePointRules.KeyPattern)}}", "x-widget": "sharepoint-connection",
                  "description": "Which SharePoint connection to read through. Connections are created once in Configuration, Connections (authentication SharePoint Online)." },
                "site": { "type": "string", "title": "Site", "minLength": 1, "maxLength": {{SharePoint.SharePointRules.MaxSiteLength}}, "x-widget": "sharepoint-site",
                  "description": "One of the sites the administrator listed on the connection." },
                "library": { "type": "string", "title": "Document library", "minLength": 1, "maxLength": {{SharePoint.SharePointRules.MaxNameLength}},
                  "description": "The library's name as SharePoint shows it, such as Documents." },
                "folder": { "type": "string", "title": "Folder", "maxLength": {{SharePoint.SharePointRules.MaxFolderLength}},
                  "description": "A folder inside the library, such as Inbound/Loans. Leave empty for the top of the library. Sub-folders are not read." },
                "pattern": { "type": "string", "title": "File pattern", "maxLength": 100, "x-widget": "mono",
                  "description": "For example *.pdf. Leave empty for every file." },
                "accept": { "type": "string", "title": "Accepted file types", "minLength": 1, "maxLength": 200,
                  "description": "Comma-separated: PDF, XML, CSV, JSON, TXT, DAT, EDI, PNG, JPG, TIFF, XLSX. A file of another type, or whose content doesn't match its name, starts no run." },
                "maxSize": { "type": "string", "title": "Largest file", "enum": {{JsonSerializer.Serialize(UploadSizes.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(UploadSizes.Values)}} },
                "poll": { "type": "string", "title": "Check for files", "enum": {{JsonSerializer.Serialize(SharePointPolls.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(SharePointPolls.Values)}} },
                "pollMs": { "type": "integer", "title": "Custom check interval (milliseconds)", "minimum": {{SharePoint.SharePointInputSettings.MinCustomPollMs}}, "maximum": {{Ingestion.FolderPaths.MaxCustomIntervalMs}},
                  "x-showWhen": { "field": "poll", "equals": "{{Ingestion.FolderPaths.CustomInterval}}" },
                  "description": "Time between checks, at least 60000 (one minute). Each check reads the whole folder." },
                "existing": { "type": "string", "title": "Files already in the folder", "enum": ["skip", "{{SharePoint.SharePointInputSettings.ExistingRun}}"], "x-enumLabels": ["Leave them alone", "Start a run for each"], "default": "skip",
                  "description": "What to do with the files the first check finds, and again when the site, library or folder is changed." },
                "changed": { "type": "string", "title": "When a file changes later", "enum": ["ignore", "{{SharePoint.SharePointInputSettings.ChangedRunAgain}}"], "x-enumLabels": ["Do nothing", "Start another run"], "default": "ignore",
                  "description": "Another run starts only after the file has been left unchanged for 10 minutes, because Office saves often while someone edits." } },
              "required": ["connection", "site", "library", "accept", "maxSize", "poll"] }
            """,
            """{ "connection": "", "site": "", "library": "Documents", "folder": "", "pattern": "", "accept": "PDF", "maxSize": "25mb", "poll": "every-5-minutes", "existing": "skip", "changed": "ignore" }"""),

        Node(AzureBlobFolder, "Azure Blob Storage", "input",
            "Starts one run for each new file in a container of Azure Blob Storage, through an Azure Blob connection an administrator created and allowed workflows to read (ADR 0098). The run gets the file as if it had been uploaded: later steps can use it as the uploaded file. Verso only reads: the files stay where they are, and it remembers the ones it has dealt with by their names.",
            [], [new PortDto("out", "Out", true)],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "Azure Blob connection", "minLength": 1, "maxLength": 64, "pattern": "{{Escape(AzureBlob.AzureBlobRules.KeyPattern)}}", "x-widget": "azure-blob-connection",
                  "description": "Which Azure Blob connection to read through. Connections are created once in Configuration, Connections (authentication Azure Blob Storage)." },
                "container": { "type": "string", "title": "Container", "minLength": 1, "maxLength": {{AzureBlob.AzureBlobRules.MaxContainerLength}}, "x-widget": "azure-blob-container",
                  "description": "One of the containers the administrator listed on the connection." },
                "folder": { "type": "string", "title": "Folder", "maxLength": {{AzureBlob.AzureBlobRules.MaxFolderLength}},
                  "description": "A folder inside the container, such as inbound/loans. Leave empty for the top of the container. Capitals matter, and Azure doesn't say when a folder is missing: check the spelling." },
                "subfolders": { "type": "boolean", "title": "Read sub-folders too", "default": false },
                "pattern": { "type": "string", "title": "File pattern", "maxLength": 100, "x-widget": "mono",
                  "description": "For example *.pdf, compared with the file's name without its folder. Leave empty for every file." },
                "accept": { "type": "string", "title": "Accepted file types", "minLength": 1, "maxLength": 200,
                  "description": "Comma-separated: PDF, XML, CSV, JSON, TXT, DAT, EDI, PNG, JPG, TIFF, XLSX. A file of another type, or whose content doesn't match its name, starts no run." },
                "maxSize": { "type": "string", "title": "Largest file", "enum": {{JsonSerializer.Serialize(UploadSizes.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(UploadSizes.Values)}} },
                "poll": { "type": "string", "title": "Check for files", "enum": {{JsonSerializer.Serialize(SharePointPolls.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(SharePointPolls.Values)}} },
                "pollMs": { "type": "integer", "title": "Custom check interval (milliseconds)", "minimum": {{AzureBlob.AzureBlobInputSettings.MinCustomPollMs}}, "maximum": {{Ingestion.FolderPaths.MaxCustomIntervalMs}},
                  "x-showWhen": { "field": "poll", "equals": "{{Ingestion.FolderPaths.CustomInterval}}" },
                  "description": "Time between checks, at least 60000 (one minute). Each check lists the whole folder." },
                "existing": { "type": "string", "title": "Files already in the folder", "enum": ["skip", "{{AzureBlob.AzureBlobInputSettings.ExistingRun}}"], "x-enumLabels": ["Leave them alone", "Start a run for each"], "default": "skip",
                  "description": "What to do with the files the first check finds, and again when the storage account, container, folder or sub-folder setting is changed." },
                "changed": { "type": "string", "title": "When a file is replaced later", "enum": ["ignore", "{{AzureBlob.AzureBlobInputSettings.ChangedRunAgain}}"], "x-enumLabels": ["Do nothing", "Start another run"], "default": "ignore",
                  "description": "Choose Start another run when a sender uses the same name each time, such as daily.csv: otherwise only the first file runs. A file deleted and uploaded again under its old name counts as replaced." } },
              "required": ["connection", "container", "accept", "maxSize", "poll"] }
            """,
            """{ "connection": "", "container": "", "folder": "", "subfolders": false, "pattern": "", "accept": "PDF", "maxSize": "25mb", "poll": "every-5-minutes", "existing": "skip", "changed": "ignore" }"""),

        Node(S3Folder, "Amazon S3", "input",
            "Starts one run for each new file in a bucket of Amazon S3, through an Amazon S3 connection an administrator created and allowed workflows to read (ADR 0099). The run gets the file as if it had been uploaded: later steps can use it as the uploaded file. Verso only reads: the files stay where they are, and it remembers the ones it has dealt with by their names.",
            [], [new PortDto("out", "Out", true)],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "Amazon S3 connection", "minLength": 1, "maxLength": 64, "pattern": "{{Escape(S3.S3Rules.KeyPattern)}}", "x-widget": "s3-connection",
                  "description": "Which Amazon S3 connection to read through. Connections are created once in Configuration, Connections (authentication Amazon S3)." },
                "bucket": { "type": "string", "title": "Bucket", "minLength": 1, "maxLength": {{S3.S3Rules.MaxBucketLength}}, "x-widget": "s3-bucket",
                  "description": "One of the buckets the administrator listed on the connection." },
                "folder": { "type": "string", "title": "Folder", "maxLength": {{S3.S3Rules.MaxFolderLength}},
                  "description": "A folder inside the bucket, such as inbound/loans. Leave empty for the top of the bucket. Capitals matter, and AWS doesn't say when a folder is missing: check the spelling." },
                "subfolders": { "type": "boolean", "title": "Read sub-folders too", "default": false },
                "pattern": { "type": "string", "title": "File pattern", "maxLength": 100, "x-widget": "mono",
                  "description": "For example *.pdf, compared with the file's name without its folder. Leave empty for every file." },
                "accept": { "type": "string", "title": "Accepted file types", "minLength": 1, "maxLength": 200,
                  "description": "Comma-separated: PDF, XML, CSV, JSON, TXT, DAT, EDI, PNG, JPG, TIFF, XLSX. A file of another type, or whose content doesn't match its name, starts no run." },
                "maxSize": { "type": "string", "title": "Largest file", "enum": {{JsonSerializer.Serialize(UploadSizes.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(UploadSizes.Values)}} },
                "poll": { "type": "string", "title": "Check for files", "enum": {{JsonSerializer.Serialize(SharePointPolls.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(SharePointPolls.Values)}} },
                "pollMs": { "type": "integer", "title": "Custom check interval (milliseconds)", "minimum": {{S3.S3InputSettings.MinCustomPollMs}}, "maximum": {{Ingestion.FolderPaths.MaxCustomIntervalMs}},
                  "x-showWhen": { "field": "poll", "equals": "{{Ingestion.FolderPaths.CustomInterval}}" },
                  "description": "Time between checks, at least 60000 (one minute). Each check lists the whole folder." },
                "existing": { "type": "string", "title": "Files already in the folder", "enum": ["skip", "{{S3.S3InputSettings.ExistingRun}}"], "x-enumLabels": ["Leave them alone", "Start a run for each"], "default": "skip",
                  "description": "What to do with the files the first check finds, and again when the bucket, folder or sub-folder setting is changed." },
                "changed": { "type": "string", "title": "When a file is replaced later", "enum": ["ignore", "{{S3.S3InputSettings.ChangedRunAgain}}"], "x-enumLabels": ["Do nothing", "Start another run"], "default": "ignore",
                  "description": "Choose Start another run when a sender uses the same name each time, such as daily.csv: otherwise only the first file runs. A file deleted and uploaded again under its old name counts as replaced. The same file uploaded again can count as replaced too, when it was sent in several parts or is encrypted with a KMS key." } },
              "required": ["connection", "bucket", "accept", "maxSize", "poll"] }
            """,
            """{ "connection": "", "bucket": "", "folder": "", "subfolders": false, "pattern": "", "accept": "PDF", "maxSize": "25mb", "poll": "every-5-minutes", "existing": "skip", "changed": "ignore" }"""),

        Node(SharePointList, "SharePoint list", "input",
            "Starts one run for each new item of a SharePoint Online list (ADR 0097): at the times of the cron schedule the Worker reads the items that match the filter, through a SharePoint connection an administrator created and allowed workflows to read, and starts a run with { item: { id, createdAt, fields } } for every item it hasn't dealt with. An item runs once, also when it changes later. Verso only reads: nothing in SharePoint changes.",
            [], [new PortDto("out", "Out", true)],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "SharePoint connection", "minLength": 1, "maxLength": 64, "pattern": "{{Escape(SharePoint.SharePointRules.KeyPattern)}}", "x-widget": "sharepoint-connection",
                  "description": "Which SharePoint connection to read through. Connections are created once in Configuration, Connections (authentication SharePoint Online)." },
                "site": { "type": "string", "title": "Site", "minLength": 1, "maxLength": {{SharePoint.SharePointRules.MaxSiteLength}}, "x-widget": "sharepoint-site",
                  "description": "One of the sites the administrator listed on the connection." },
                "list": { "type": "string", "title": "List", "minLength": 1, "maxLength": {{SharePoint.SharePointRules.MaxNameLength}},
                  "description": "The list's name as SharePoint shows it, such as Loan requests." },
                "columns": { "type": "string", "title": "Columns to bring back", "minLength": 1, "maxLength": {{SharePoint.SharePointListRules.MaxColumnsText}}, "x-widget": "multiline",
                  "description": "Internal column names, separated by commas or lines, such as Title, Amount, Loan_x0020_Number. The internal name stands at the end of the address (Field=…) of the column's page in the list settings. Up to {{SharePoint.SharePointListRules.MaxColumns}}." },
                "filter": { "type": "array", "title": "Only items where", "maxItems": {{SharePoint.SharePointListRules.MaxConditions}},
                  "description": "All conditions must hold. Give the columns an index in SharePoint: without one SharePoint can refuse the filter. Changing the filter later counts as a new list: see Items already in the list.",
                  "items": { "type": "object", "required": ["column", "comparison", "type", "value"],
                    "properties": {
                      "column": { "type": "string", "title": "Column (internal name)", "minLength": 1, "maxLength": {{SharePoint.SharePointListRules.MaxColumnLength}}, "x-widget": "mono" },
                      "comparison": { "type": "string", "title": "Comparison", "enum": {{JsonSerializer.Serialize(SharePoint.SharePointListRules.Comparisons.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(SharePoint.SharePointListRules.Comparisons.Values)}} },
                      "type": { "type": "string", "title": "The column holds", "enum": {{JsonSerializer.Serialize(SharePoint.SharePointListRules.ValueTypes.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(SharePoint.SharePointListRules.ValueTypes.Values)}} },
                      "value": { "type": "string", "title": "Value", "minLength": 1, "maxLength": {{SharePoint.SharePointListRules.MaxValueLength}},
                        "description": "Such as Approved, 1000 or 2026-12-31." } } } },
                "existing": { "type": "string", "title": "Items already in the list", "enum": ["skip", "{{SharePoint.SharePointInputSettings.ExistingRun}}"], "x-enumLabels": ["Leave them alone", "Start a run for each"], "default": "skip",
                  "description": "What to do with the matching items the first check finds, and again when the site, list or filter is changed." },
                "cron": { "type": "string", "title": "Schedule (cron)", "minLength": 1, "maxLength": 100, "pattern": "{{Escape(CronPattern)}}", "x-widget": "mono",
                  "description": "Five fields: minute, hour, day of month, month, day of week. For example */15 7-18 * * 1-5 runs every 15 minutes on weekdays from 07:00 to 18:45. At most {{SharePoint.SharePointListPolling.MaxRunsPerPoll}} runs start each time; the rest wait for the next." },
                "tz": { "type": "string", "title": "Time zone", "enum": {{JsonSerializer.Serialize(TimeZones.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(TimeZones.Values)}} } },
              "required": ["connection", "site", "list", "columns", "cron", "tz"] }
            """,
            """{ "connection": "", "site": "", "list": "", "columns": "Title", "filter": [], "existing": "skip", "cron": "*/15 * * * *", "tz": "Europe/Nicosia" }"""),

        Node(EmailInbox, "Email inbox", "input",
            "Starts one run for each new email in a mailbox an administrator connected and allowed workflows to read (ADR 0024): the Worker reads the folder, checks the attachments and starts a run with the sender, subject, text and attachment references, then marks the email processed. Without a mailbox connection the step is simulated and runs are submitted to POST /api/v1/workflows/{key}/executions.",
            [], [new PortDto("out", "Out", true), new PortDto("failed", "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "Mailbox connection", "maxLength": 64, "pattern": "{{Escape("^$|" + Connections.DatabaseServers.KeyPattern)}}", "x-widget": "mailbox-connection",
                  "description": "Which mailbox the Worker reads. Only connections an administrator switched reading on for are read. None keeps the step simulated." },
                "mailbox": { "type": "string", "title": "Mailbox (simulated steps only)", "maxLength": 254, "pattern": "{{Escape("^$|" + MailboxPattern)}}", "x-widget": "mono",
                  "description": "Only shown for steps without a connection; the connection names the real mailbox." },
                "folder": { "type": "string", "title": "Folder", "minLength": 1, "maxLength": 100, "pattern": "{{Escape(MailFolderPattern)}}",
                  "description": "The folder (Gmail: the label) to read, such as Inbox. POP3 always reads the inbox." },
                "attachments": { "type": "boolean", "title": "Include attachments" },
                "accept": { "type": "string", "title": "Accepted attachment types", "maxLength": 200,
                  "description": "Comma-separated: PDF, XML, CSV, JSON, TXT, DAT, EDI, PNG, JPG, TIFF, XLSX, ZIP, 7Z, RAR. Other attachments are listed as rejected and not kept. With ZIP, 7Z or RAR, also list the types allowed inside: an archive is replaced by the files inside it, each checked as an attachment." },
                "maxSize": { "type": "string", "title": "Largest attachment", "enum": {{JsonSerializer.Serialize(UploadSizes.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(UploadSizes.Values)}} },
                "requireAttachment": { "type": "boolean", "title": "Require an attachment",
                  "description": "An email without an accepted attachment ends its run as Rejected (or takes the Failed path)." },
                "senders": { "type": "string", "title": "Only from these senders", "maxLength": 1000, "x-widget": "mono",
                  "description": "Optional. Addresses or @domains, separated by commas. Other emails are left unread." },
                "subjectContains": { "type": "string", "title": "Subject contains", "maxLength": 200,
                  "description": "Optional. Emails whose subject does not contain this text are left unread." },
                "afterProcessing": { "type": "string", "title": "After the run starts", "enum": ["move", "read", "delete"], "x-enumLabels": ["Move to the processed folder", "Mark as read", "Delete (POP3 only)"] },
                "processedFolder": { "type": "string", "title": "Processed folder", "maxLength": 100, "pattern": "{{Escape("^$|" + MailFolderPattern)}}",
                  "description": "Created when missing. Default: Processed." } },
              "required": ["folder"] }
            """,
            """{ "connection": "", "folder": "Inbox", "attachments": true, "accept": "PDF, XML, CSV", "maxSize": "25mb", "requireAttachment": false, "afterProcessing": "move", "processedFolder": "Processed" }"""),

        Node(DatabaseQuery, "Database query", "input",
            "Starts one run for each new row a scheduled SELECT returns (ADR 0025): at the times of the cron schedule the Worker runs the query read-only on a database connection and starts a run with { row: { ... } } for every row whose key value has no run yet. The query should return only rows that still need a run. Without a database connection the step is simulated and runs are submitted to POST /api/v1/workflows/{key}/executions.",
            [], [new PortDto("out", "Out", true)],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "Database connection", "maxLength": 64, "pattern": "{{Escape("^$|" + Connections.DatabaseServers.KeyPattern)}}", "x-widget": "database-connection", "x-allow-none": true,
                  "description": "Which database the Worker reads on the schedule. Use a read-only login. None keeps the step simulated." },
                "sql": { "type": "string", "title": "SQL (one SELECT)", "maxLength": {{Executions.SqlGuard.MaxLength}}, "x-widget": "sql", "x-no-parameters": true, "x-showWhen": { "field": "connection", "filled": true },
                  "description": "One SELECT (or WITH ... SELECT) without @parameters. Return only rows that still need a run, for example WHERE status = 'NEW'; a row already handled is skipped by its key." },
                "keyColumn": { "type": "string", "title": "Key column", "maxLength": {{Ingestion.DatabaseInputSettings.MaxKeyColumnLength}}, "x-widget": "mono", "x-showWhen": { "field": "connection", "filled": true },
                  "description": "The column whose value identifies a row, such as id. A row whose key already started a run never starts another." },
                "cron": { "type": "string", "title": "Schedule (cron)", "maxLength": 100, "pattern": "{{Escape("^$|" + CronPattern)}}", "x-widget": "mono", "x-showWhen": { "field": "connection", "filled": true },
                  "description": "Five fields: minute, hour, day of month, month, day of week. For example */15 7-18 * * 1-5 runs every 15 minutes on weekdays from 07:00 to 18:45." },
                "tz": { "type": "string", "title": "Time zone", "enum": {{JsonSerializer.Serialize(TimeZones.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(TimeZones.Values)}}, "x-showWhen": { "field": "connection", "filled": true } },
                "maxRows": { "type": "integer", "title": "Most rows per run of the query", "minimum": 1, "maximum": 100, "x-showWhen": { "field": "connection", "filled": true },
                  "description": "At most this many runs start per scheduled time; the rest wait for the next one." },
                "timeoutSeconds": { "type": "integer", "title": "Time limit (seconds)", "minimum": 1, "maximum": 60, "x-showWhen": { "field": "connection", "filled": true } },
                "conn": { "type": "string", "title": "Connection name (simulated)", "maxLength": 100, "x-showWhen": { "field": "connection", "filled": false },
                  "description": "The name of a shared connection, such as Core banking. Descriptive only: nothing is queried." },
                "query": { "type": "string", "title": "Read-only query (simulated)", "maxLength": 4000, "x-widget": "multiline", "x-showWhen": { "field": "connection", "filled": false },
                  "description": "Must start with SELECT. Nothing is executed while no database connection is chosen." },
                "params": { "type": "string", "title": "Parameters (JSON, simulated)", "maxLength": 4000, "x-widget": "json", "x-showWhen": { "field": "connection", "filled": false } } },
              "required": [] }
            """,
            """{ "connection": "", "conn": "Core banking", "query": "SELECT * FROM customers WHERE customer_id = :customerId", "params": "{\"customerId\":\"C-001\"}", "sql": "SELECT id, name, email FROM customers WHERE status = 'NEW' ORDER BY id", "keyColumn": "id", "cron": "*/15 * * * *", "tz": "Europe/Nicosia", "maxRows": 100, "timeoutSeconds": 30 }"""),

        Node(FormSubmission, "Form submission", "input",
            "Starts a run from a form. Signed-in staff: Operators and Admins fill it in from the workflow list (Fill in form…). Customers (personal link): a Create form link step makes a one-use link for one customer (ADR 0071). Each answer goes under its field's data path, and the step checks the data against the form.",
            [], [new PortDto("out", "Out", true), new PortDto(Executions.FormSubmissionStep.Failed, "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "name": { "type": "string", "title": "Form name", "minLength": 1, "maxLength": 100 },
                "access": { "type": "string", "title": "Access", "enum": {{JsonSerializer.Serialize(FormAccess.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(FormAccess.Values)}} },
                "fields": { "type": "array", "title": "Form fields", "maxItems": {{Executions.FormSubmissionStep.MaxFields}},
                  "description": "The questions of the form. Each answer goes into the run data under its data path. A repeating section's answers are a list: a field whose Section is that section's data path is asked in each item, its data path inside the item. Show when: ask the field only when an earlier field's answer matches.",
                  "items": { "type": "object", "required": ["label", "path", "type"],
                    "properties": {
                      "label": { "type": "string", "title": "Label", "maxLength": {{Executions.FormSubmissionStep.MaxLabelLength}} },
                      "path": { "type": "string", "title": "Data path", "maxLength": 200, "x-widget": "mono" },
                      "type": { "type": "string", "title": "Type", "enum": {{JsonSerializer.Serialize(Executions.FormSubmissionStep.Types.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.FormSubmissionStep.Types.Values)}} },
                      "options": { "type": "string", "title": "Choices (separated by commas)", "maxLength": {{Executions.FormSubmissionStep.MaxOptionsText}}, "x-showWhen": { "field": "type", "equals": "{{Executions.FormSubmissionStep.Choice}}" } },
                      "min": { "type": "integer", "title": "Fewest items", "minimum": 0, "maximum": {{Executions.FormSubmissionStep.MaxItems}}, "x-showWhen": { "field": "type", "equals": "{{Executions.FormSubmissionStep.List}}" } },
                      "max": { "type": "integer", "title": "Most items", "minimum": 1, "maximum": {{Executions.FormSubmissionStep.MaxItems}}, "x-showWhen": { "field": "type", "equals": "{{Executions.FormSubmissionStep.List}}" } },
                      "accept": { "type": "string", "title": "Accepted file types (empty: PDF)", "maxLength": 200, "x-showWhen": { "field": "type", "equals": "{{Executions.FormSubmissionStep.File}}" } },
                      "maxSize": { "type": "string", "title": "Largest file", "enum": {{JsonSerializer.Serialize(UploadSizes.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(UploadSizes.Values)}}, "x-showWhen": { "field": "type", "equals": "{{Executions.FormSubmissionStep.File}}" } },
                      "required": { "type": "boolean", "title": "Required" },
                      "section": { "type": "string", "title": "Section (data path of a repeating section above; empty: none)", "maxLength": 200, "x-widget": "mono", "x-showWhen": { "field": "type", "notEquals": "{{Executions.FormSubmissionStep.List}}" } },
                      "showField": { "type": "string", "title": "Show when field (data path of an earlier field; empty: always)", "maxLength": 200, "x-widget": "mono" },
                      "showOp": { "type": "string", "title": "Show when it", "enum": {{JsonSerializer.Serialize(Executions.FormSubmissionStep.ShowOps.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.FormSubmissionStep.ShowOps.Values)}}, "x-showWhen": { "field": "showField", "filled": true } },
                      "showValue": { "type": "string", "title": "Show when value (yes / no: true or false)", "maxLength": {{Executions.FormSubmissionStep.MaxShowValueLength}}, "x-showWhen": { "field": "showField", "filled": true } } } } },
                "sample": { "type": "string", "title": "Sample submission (JSON, simulated)", "maxLength": 4000, "x-widget": "json", "x-showWhen": { "field": "fields", "filled": false } } },
              "required": ["name", "access"] }
            """,
            """
            { "name": "Agreement request", "access": "staff",
              "fields": [
                { "label": "Customer ID", "path": "customerId", "type": "text", "options": "", "required": true },
                { "label": "Document type", "path": "documentType", "type": "choice", "options": "Agreement, Statement, Letter", "required": true } ] }
            """),

        Node(ScheduledTrigger, "Scheduled trigger", "input",
            "Runs at fixed times. When switched on, the Worker starts one run at each scheduled time (ADR 0026); missed times are not caught up. Switched off, it is simulated and runs are submitted to POST /api/v1/workflows/{key}/executions.",
            [], [new PortDto("out", "Out", true)],
            $$"""
            { "type": "object",
              "properties": {
                "cron": { "type": "string", "title": "Cron expression", "minLength": 1, "maxLength": 100, "pattern": "{{Escape(CronPattern)}}", "x-widget": "mono",
                  "description": "Five fields: minute, hour, day of month, month, day of week. For example 0 1 * * * runs every night at 01:00." },
                "tz": { "type": "string", "title": "Time zone", "enum": {{JsonSerializer.Serialize(TimeZones.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(TimeZones.Values)}} },
                "enabled": { "type": "boolean", "title": "Start runs on this schedule",
                  "description": "Off: nothing fires and runs are submitted to the API. On: the Worker starts one run at each scheduled time, with the time it fired in data.schedule." },
                "data": { "type": "string", "title": "Starting data (JSON, optional)", "maxLength": {{Ingestion.ScheduledTriggerSettings.MaxDataChars}}, "x-widget": "json",
                  "description": "Fixed values copied into every run, such as {\"reportType\":\"monthly\"}. A JSON object; never put secrets here." } },
              "required": ["cron", "tz"] }
            """,
            """{ "cron": "0 1 * * *", "tz": "Europe/Nicosia", "enabled": true }"""),

        Node(ManualTrigger, "Manual trigger", "input",
            "Someone starts a run from Verso: Operators and Admins choose Run… on the workflow's card, type the value the step asks for, and the run starts with it.",
            [], [new PortDto("out", "Out", true)],
            $$"""
            { "type": "object",
              "properties": {
                "ask": { "type": "string", "title": "Ask for", "maxLength": 100,
                  "description": "What the person is asked to enter when they start a run, such as an invoice number. Leave empty to start the run without asking." },
                "field": { "type": "string", "title": "Value field", "maxLength": 200, "pattern": "{{Escape(OptionalDataPathPattern)}}", "x-widget": "mono",
                  "description": "Where the typed value goes in the run data, as text, such as invoice.number. Empty: input." },
                "who": { "type": "string", "title": "Team (for information)", "enum": {{JsonSerializer.Serialize(ManualStarters.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(ManualStarters.Values)}},
                  "description": "Shown on the step only. Verso lets Operators and Admins start runs." } } }
            """,
            """{ "ask": "Invoice number", "field": "invoice.number" }"""),

        Node(FolderInput, "Folder input", "input",
            "Picks up files from a folder on the Worker's server or a network share (type its path), starts a run for each, and moves the file to the processed or failed folder. JSON files only in this version.",
            [], [new PortDto("out", "Out", true)],
            $$"""
            { "type": "object",
              "properties": {
                "sourcePath": { "type": "string", "title": "Source folder", "maxLength": {{Ingestion.FolderPaths.MaxPathLength}}, "x-widget": "folder-path",
                  "description": "Absolute path as the Worker's server sees it, such as D:\\Invoices\\in, \\\\fileserver\\share\\in or /mnt/verso/in. The Worker's service account needs Modify access." },
                "pattern": { "type": "string", "title": "File pattern", "minLength": 1, "maxLength": 100, "pattern": "{{Escape(Ingestion.FolderPaths.FilePatternPattern)}}", "x-widget": "mono",
                  "description": "For example *.json or *.xml (XML, CSV, .txt, .dat and .edi files reach a Parse step as text, an Excel workbook (*.xlsx) as the CSV text of its first sheet). Senders write under a temporary name (such as .tmp) and rename when the file is complete." },
                "includeSubfolders": { "type": "boolean", "title": "Include subfolders" },
                "interval": { "type": "string", "title": "Scan interval", "enum": {{JsonSerializer.Serialize(FolderScanIntervals.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(FolderScanIntervals.Values)}} },
                "intervalMs": { "type": "integer", "title": "Custom scan interval (milliseconds)", "minimum": {{Ingestion.FolderPaths.MinCustomIntervalMs}}, "maximum": {{Ingestion.FolderPaths.MaxCustomIntervalMs}},
                  "x-showWhen": { "field": "interval", "equals": "{{Ingestion.FolderPaths.CustomInterval}}" },
                  "description": "Time between scans, for example 5000 for every 5 seconds. The Worker checks for due scans at least this often, so a short interval means more load on the folder and the database." },
                "processedPath": { "type": "string", "title": "Processed files go to", "maxLength": {{Ingestion.FolderPaths.MaxPathLength}}, "x-widget": "folder-path",
                  "description": "Must not be inside the source folder when subfolders are included, or the files would be picked up again." },
                "failedPath": { "type": "string", "title": "Failed files go to", "maxLength": {{Ingestion.FolderPaths.MaxPathLength}}, "x-widget": "folder-path",
                  "description": "An error file (name.error.json) explains each failure." },
                "duplicates": { "type": "string", "title": "If the same file arrives again", "enum": ["skip", "run-again"], "x-enumLabels": ["Skip it (never run the same content twice)", "Run it again (a new run each time)"], "default": "skip",
                  "description": "Skip (the default): a file with exactly the same content as one already picked up is sent to the failed folder as file.duplicate. Run again: every file starts a new run, so dropping the same file again makes the document again; pair it with Overwrite in the output step to replace the old file." },
            {{ZipProperties}}
                "sourceLocation": { "type": "string", "maxLength": 64, "pattern": "{{Escape(Ingestion.FolderPaths.LocationKeyPattern)}}", "x-widget": "legacy" },
                "sourceSubfolder": { "type": "string", "maxLength": {{Ingestion.FolderPaths.MaxSubfolderLength}}, "pattern": "{{Escape(Ingestion.FolderPaths.SubfolderPattern)}}", "x-widget": "legacy" },
                "processedLocation": { "type": "string", "maxLength": 64, "pattern": "{{Escape(Ingestion.FolderPaths.LocationKeyPattern)}}", "x-widget": "legacy" },
                "processedSubfolder": { "type": "string", "maxLength": {{Ingestion.FolderPaths.MaxSubfolderLength}}, "pattern": "{{Escape(Ingestion.FolderPaths.SubfolderPattern)}}", "x-widget": "legacy" },
                "failedLocation": { "type": "string", "maxLength": 64, "pattern": "{{Escape(Ingestion.FolderPaths.LocationKeyPattern)}}", "x-widget": "legacy" },
                "failedSubfolder": { "type": "string", "maxLength": {{Ingestion.FolderPaths.MaxSubfolderLength}}, "pattern": "{{Escape(Ingestion.FolderPaths.SubfolderPattern)}}", "x-widget": "legacy" } },
              "required": ["pattern", "includeSubfolders", "interval"] }
            """,
            """
            { "sourcePath": "", "pattern": "*.json", "includeSubfolders": false, "interval": "every-minute", "processedPath": "", "failedPath": "" }
            """),

        Node(ParseContent, "Parse JSON / XML / CSV", "process",
            "Turns raw file content into structured data: reads the text in one field of the submitted data (an Excel workbook arrives as CSV text; a fixed-width or EDIFACT file is read by the layout you type) and replaces the run's data with that one record, or with every record as a list for a For each step.",
            [In], [new PortDto("success", "Success", true), new PortDto("failed", "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "source": { "type": "string", "title": "Content field", "minLength": 1, "maxLength": 200, "pattern": "{{Escape(DataPathPattern)}}", "x-widget": "mono",
                  "description": "The field of the submitted data that holds the file's content, such as content." },
                "format": { "type": "string", "title": "Format", "enum": {{JsonSerializer.Serialize(Executions.RecordParser.Formats.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.RecordParser.Formats.Values)}} },
                "encoding": { "type": "string", "title": "Encoding", "enum": {{JsonSerializer.Serialize(Executions.RecordParser.Encodings.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.RecordParser.Encodings.Values)}},
                  "x-showWhen": { "field": "format", "notEquals": "{{Executions.RecordParser.Edi}}" },
                  "description": "The file's character set. UTF-8: the field holds the text itself. The others: the field holds the file's bytes as base64 (a .txt or .dat file from a Verso input is converted either way)." },
                "recordPath": { "type": "string", "title": "Record path (optional)", "maxLength": 200, "pattern": "{{Escape(OptionalDataPathPattern)}}", "x-widget": "mono",
                  "x-showWhen": { "field": "format", "notEquals": "{{Executions.RecordParser.Edi}}" },
                  "description": "Dotted names down to the record, such as invoices.invoice. XML keeps its root element's name. Leave empty to use the whole content." },
                "layout": { "type": "string", "title": "Layout", "maxLength": {{Executions.RecordParser.MaxLayoutLength}}, "x-widget": "multiline",
                  "x-showWhen": { "field": "format", "equals": "{{Executions.RecordParser.Fixed}}" },
                  "description": "One field per line: name = start-end | type, positions from 1. Types: text (trimmed), text keep, number, number 2 (2 implied decimals: 000001234 reads 12.34), zoned 2 (COBOL signed), date yyyyMMdd (also ddMMyyyy, MMddyyyy, yyMMdd, ddMMyy, yyyy-MM-dd, dd/MM/yyyy, dd.MM.yyyy). For record types, start each with a heading: [H = header] for one record, [D = rows[]] for a list." },
                "recordTypeAt": { "type": "string", "title": "Record code position (with sections)", "maxLength": 9, "pattern": "^([1-9][0-9]{0,3}(-[1-9][0-9]{0,3})?)?$", "x-widget": "mono",
                  "x-showWhen": { "field": "format", "equals": "{{Executions.RecordParser.Fixed}}" },
                  "description": "Where the code that tells header, detail and trailer records apart sits, such as 1 or 1-2. Leave empty without sections." },
                "recordLength": { "type": "string", "title": "Record length (optional)", "maxLength": 4, "pattern": "^([1-9][0-9]{0,3})?$", "x-widget": "mono",
                  "x-showWhen": { "field": "format", "equals": "{{Executions.RecordParser.Fixed}}" },
                  "description": "For a file without line breaks, where every record is exactly this many characters. Leave empty when every record is a line." },
                "checks": { "type": "string", "title": "Control totals (optional)", "maxLength": {{Executions.RecordParser.MaxChecksLength}}, "x-widget": "multiline",
                  "x-showWhen": { "field": "format", "equals": "{{Executions.RecordParser.Fixed}}" },
                  "description": "One check per line, such as trailer.count = count rows, trailer.total = sum rows.amount, or trailer.credits = sum rows.amount where type = C. A file whose totals don't match is not read." },
                "numbers": { "type": "boolean", "title": "Read plain numbers in XML and CSV as numbers",
                  "x-showWhen": { "field": "format", "notEquals": "{{Executions.RecordParser.Edi}}" } },
                "ediMessage": { "type": "string", "title": "Message", "maxLength": 20, "x-widget": "mono",
                  "x-showWhen": { "field": "format", "equals": "{{Executions.RecordParser.Edi}}" },
                  "description": "The one message type this step reads, such as INVOIC or ORDERS. A file with another type is refused." },
                "ediVersions": { "type": "string", "title": "Accepted versions (optional)", "maxLength": 200, "x-widget": "mono",
                  "x-showWhen": { "field": "format", "equals": "{{Executions.RecordParser.Edi}}" },
                  "description": "Separated by commas, such as D:96A, D:01B. Leave empty to accept any." },
                "ediLayout": { "type": "string", "title": "Layout", "maxLength": {{Executions.RecordParser.MaxLayoutLength}}, "x-widget": "multiline",
                  "x-showWhen": { "field": "format", "equals": "{{Executions.RecordParser.Edi}}" },
                  "description": "From the partner's guideline, one field per line: name = SEGMENT element.component | type, such as total = MOA(1.1=77) 1.2 | number required. Write name[] to read every match. Types: text, number, number 2 (2 implied decimals), date by-code (the code after the date names its format), date yyyyMMdd. Groups: [LIN = lines[] until UNS] for a list, [NAD(1=BY) = buyer until CUX] for one, [ALC = lines.charges[]] inside another. A group runs until its segment, or another group's beside or around it, comes again, or a segment after until." },
                "ediEncoding": { "type": "string", "title": "Encoding", "default": "{{Executions.RecordParser.EdiFromFile}}", "enum": {{JsonSerializer.Serialize(Executions.RecordParser.EdiEncodings.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.RecordParser.EdiEncodings.Values)}},
                  "x-showWhen": { "field": "format", "equals": "{{Executions.RecordParser.Edi}}" },
                  "description": "Choose one only when the sender states the wrong character set." },
                "ediTest": { "type": "string", "title": "Files marked as a test", "default": "{{Executions.RecordParser.EdiRefuseTest}}", "enum": {{JsonSerializer.Serialize(Executions.RecordParser.EdiTestModes.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.RecordParser.EdiTestModes.Values)}},
                  "x-showWhen": { "field": "format", "equals": "{{Executions.RecordParser.Edi}}" } },
                "records": { "type": "string", "title": "Records", "enum": {{JsonSerializer.Serialize(Executions.RecordParser.RecordModes.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.RecordParser.RecordModes.Values)}},
                  "description": "One record: the content must hold exactly one, and it becomes the run's data. Every record: the run's data becomes a list (each CSV or Excel row, or EDI message, is one record) for a For each step." },
                "listField": { "type": "string", "title": "List field", "maxLength": 64, "pattern": "{{Escape(Executions.RecordParser.ListFieldPattern)}}", "x-widget": "mono",
                  "x-showWhen": { "field": "records", "equals": "{{Executions.RecordParser.AllRecords}}" },
                  "description": "The name the list gets in the run's data, such as rows. A For each step then loops over rows." } },
              "required": ["source", "format", "encoding"] }
            """,
            """{ "source": "content", "format": "auto", "encoding": "utf-8", "recordPath": "", "numbers": true, "records": "one", "listField": "rows", "layout": "", "recordTypeAt": "", "recordLength": "", "checks": "", "ediMessage": "", "ediVersions": "", "ediLayout": "", "ediEncoding": "from-file", "ediTest": "refuse" }"""),

        Node(MapFields, "Map fields", "process",
            "Turns source data into the template's data model: each row copies a field to a new name, optionally transformed. Fields no row mentions stay as they are.",
            [In], [new PortDto("success", "Success", true), new PortDto("failed", "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "rows": { "type": "array", "title": "Mappings", "maxItems": 100,
                  "items": { "type": "object", "required": ["from", "to", "transform"],
                    "properties": {
                      "from": { "type": "string", "title": "Source field", "minLength": 1, "maxLength": 200, "pattern": "{{Escape(DataPathPattern)}}", "x-widget": "mono" },
                      "to": { "type": "string", "title": "Destination field", "minLength": 1, "maxLength": 200, "pattern": "{{Escape(DataPathPattern)}}", "x-widget": "data-path" },
                      "transform": { "type": "string", "title": "Transform", "enum": {{JsonSerializer.Serialize(Executions.FieldMapper.Transforms.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.FieldMapper.Transforms.Values)}} } } } } },
              "required": ["rows"] }
            """,
            """{ "rows": [] }"""),

        Node(TransformData, "Transform data", "process",
            "Calculates, reformats or reshapes values with an ordered list of rules: each rule writes a result to a target field, and a rule sees what the rules above it wrote. A Run JavaScript rule handles any other logic.",
            [In], [new PortDto("success", "Success", true), new PortDto("failed", "Failed", false)],
            $$$"""
            { "type": "object",
              "properties": {
                "rules": { "type": "array", "title": "Rules", "maxItems": {{{Executions.DataTransformer.MaxRules}}},
                  "items": { "type": "object", "required": ["target", "operation"],
                    "properties": {
                      "target": { "type": "string", "title": "Target field", "minLength": 1, "maxLength": 200, "pattern": "{{{Escape(DataPathPattern)}}}", "x-widget": "data-path",
                        "description": "Where the result is written, such as totals.gross." },
                      "operation": { "type": "string", "title": "Operation", "enum": {{{JsonSerializer.Serialize(Executions.DataTransformer.Operations.Keys)}}}, "x-enumLabels": {{{JsonSerializer.Serialize(Executions.DataTransformer.Operations.Values)}}} },
                      "a": { "type": "string", "title": "A: field or number", "maxLength": 200, "pattern": "{{{Escape(OperandPattern)}}}", "x-widget": "mono",
                        "x-showWhen": { "field": "operation", "notEquals": "{{{Executions.DataTransformer.Script}}}" },
                        "description": "The field to read, or a number. Not used by Build text and Remove." },
                      "b": { "type": "string", "title": "B: field or number", "maxLength": 200, "pattern": "{{{Escape(OperandPattern)}}}", "x-widget": "mono",
                        "x-showWhen": { "field": "operation", "notEquals": "{{{Executions.DataTransformer.Script}}}" },
                        "description": "The second value of Add, Subtract, Multiply and Divide; the decimals of Round (default 2)." },
                      "text": { "type": "string", "title": "Text", "maxLength": 500, "x-widget": "pattern",
                        "x-showWhen": { "field": "operation", "notEquals": "{{{Executions.DataTransformer.Script}}}" },
                        "description": "Build text: use fields such as {{customer.name}} ({{invoice.number}}). Fallback: the value to use when A is missing or empty." },
                      "script": { "type": "string", "title": "JavaScript", "maxLength": {{{Executions.ScriptLimits.MaxLength}}}, "x-widget": "script",
                        "x-showWhen": { "field": "operation", "equals": "{{{Executions.DataTransformer.Script}}}" },
                        "description": "The body of a function of data: return the value to write to the target, such as return data.amount > 1000 ? 'High' : 'Low';. Runs in the Worker only, with no access to files, the network or other runs, for at most 2 seconds." } } } } },
              "required": ["rules"] }
            """,
            """{ "rules": [] }"""),

        Node(LookupEnrich, "Lookup / enrich data", "process",
            "Looks one record up by a key in the data and adds it to the data under the result field: in a database table (Verso writes the SELECT, read-only), through an API (one GET) or in a SharePoint list (reading only, ADR 0097). With 'None (simulated)' no connection is used and nothing is looked up.",
            [In], [new PortDto("found", "Found", true), new PortDto("missing", "Not found", false), new PortDto("failed", "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "source": { "type": "string", "title": "Look up in", "enum": {{JsonSerializer.Serialize(LookupSources.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(LookupSources.Values)}}, "default": "{{Executions.LookupEnrichStep.SourceNone}}" },
                "conn": { "type": "string", "title": "Connection name (simulated)", "maxLength": 100, "x-showWhen": { "field": "source", "equals": "{{Executions.LookupEnrichStep.SourceNone}}" },
                  "description": "The name of a shared connection, such as Microsoft Dynamics 365. Nothing is looked up." },
                "databaseConnection": { "type": "string", "title": "Database connection", "maxLength": 64, "pattern": "{{Escape("^$|" + Connections.DatabaseServers.KeyPattern)}}", "x-widget": "database-connection", "x-showWhen": { "field": "source", "equals": "{{Executions.LookupEnrichStep.SourceDatabase}}" },
                  "description": "Which database connection to read from. The connection's login should itself be read-only." },
                "table": { "type": "string", "title": "Table or view", "maxLength": 257, "x-widget": "mono", "x-showWhen": { "field": "source", "equals": "{{Executions.LookupEnrichStep.SourceDatabase}}" },
                  "description": "name or schema.name, such as dbo.Customers. Letters, digits and _ only." },
                "matchColumn": { "type": "string", "title": "Match column", "maxLength": 128, "x-widget": "mono", "x-showWhen": { "field": "source", "equals": "{{Executions.LookupEnrichStep.SourceDatabase}}" },
                  "description": "The column that must equal the lookup key, such as CustomerId." },
                "columns": { "type": "string", "title": "Columns to bring back", "maxLength": {{Executions.LookupEnrichStep.MaxColumnsText}}, "x-widget": "multiline", "x-showWhen": { "field": "source", "equals": "{{Executions.LookupEnrichStep.SourceDatabase}}" },
                  "description": "Separated by commas or lines, such as Name, Email, Segment. Up to {{Executions.LookupEnrichStep.MaxColumns}}." },
                "apiConnection": { "type": "string", "title": "API connection", "maxLength": 64, "pattern": "{{Escape("^$|" + Connections.DatabaseServers.KeyPattern)}}", "x-widget": "api-connection", "x-showWhen": { "field": "source", "equals": "{{Executions.LookupEnrichStep.SourceApi}}" },
                  "description": "Which API connection to read from (one GET)." },
                "path": { "type": "string", "title": "Path", "maxLength": {{Executions.ApiPathTemplate.MaxLength}}, "x-widget": "mono", "x-showWhen": { "field": "source", "equals": "{{Executions.LookupEnrichStep.SourceApi}}" },
                  "description": "The path after the connection's base address, with the key from the data, such as /customers/{{PathPieceExample}}. A 404 means not found." },
                "sharePointConnection": { "type": "string", "title": "SharePoint connection", "maxLength": 64, "pattern": "{{Escape("^$|" + Connections.DatabaseServers.KeyPattern)}}", "x-widget": "sharepoint-connection", "x-showWhen": { "field": "source", "equals": "{{Executions.LookupEnrichStep.SourceSharePoint}}" },
                  "description": "Which SharePoint connection to read through. Connections are created once in Configuration, Connections (authentication SharePoint Online)." },
                "site": { "type": "string", "title": "Site", "maxLength": {{SharePoint.SharePointRules.MaxSiteLength}}, "x-widget": "sharepoint-site", "x-connection-field": "sharePointConnection", "x-showWhen": { "field": "source", "equals": "{{Executions.LookupEnrichStep.SourceSharePoint}}" },
                  "description": "One of the sites the administrator listed on the connection." },
                "list": { "type": "string", "title": "List", "maxLength": {{SharePoint.SharePointRules.MaxNameLength}}, "x-showWhen": { "field": "source", "equals": "{{Executions.LookupEnrichStep.SourceSharePoint}}" },
                  "description": "The list's name as SharePoint shows it, such as Customers." },
                "listColumn": { "type": "string", "title": "Match column", "maxLength": {{SharePoint.SharePointListRules.MaxColumnLength}}, "x-widget": "mono", "x-showWhen": { "field": "source", "equals": "{{Executions.LookupEnrichStep.SourceSharePoint}}" },
                  "description": "The internal name of the column that must equal the lookup key, such as CustomerNumber. Give the column an index in SharePoint: without one SharePoint can refuse the search." },
                "listColumnType": { "type": "string", "title": "The match column holds", "enum": ["{{SharePoint.SharePointListRules.TypeText}}", "{{SharePoint.SharePointListRules.TypeNumber}}"], "x-enumLabels": ["Text", "Numbers"], "default": "{{SharePoint.SharePointListRules.TypeText}}", "x-showWhen": { "field": "source", "equals": "{{Executions.LookupEnrichStep.SourceSharePoint}}" } },
                "listColumns": { "type": "string", "title": "Columns to bring back", "maxLength": {{SharePoint.SharePointListRules.MaxColumnsText}}, "x-widget": "multiline", "x-showWhen": { "field": "source", "equals": "{{Executions.LookupEnrichStep.SourceSharePoint}}" },
                  "description": "Internal column names, separated by commas or lines, such as Title, Email, Loan_x0020_Number. Up to {{SharePoint.SharePointListRules.MaxColumns}}." },
                "key": { "type": "string", "title": "Lookup key field", "minLength": 1, "maxLength": 200, "pattern": "{{Escape(DataPathPattern)}}", "x-widget": "data-path" },
                "destination": { "type": "string", "title": "Result field", "minLength": 1, "maxLength": 200, "pattern": "{{Escape(DataPathPattern)}}", "x-widget": "data-path" },
                "missing": { "type": "string", "title": "If no match", "enum": {{JsonSerializer.Serialize(LookupMissing.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(LookupMissing.Values)}},
                  "description": "Used when 'Not found' isn't connected: continue with an empty result field, or end the run as Rejected." } },
              "required": ["key", "destination", "missing"] }
            """,
            """{ "source": "none", "conn": "Microsoft Dynamics 365", "key": "customer.id", "destination": "customer.profile", "missing": "continue" }"""),

        Node(Deduplicate, "Deduplicate", "process",
            "Detects duplicate records by a business key and routes them. For real (ADR 0033), Verso remembers a fingerprint of each key (never the value) per workflow and key field: a key already seen takes Duplicate, and a run that ends Rejected or Failed gives its keys back. Simulated: nothing is stored or compared, so the step takes the path chosen in 'Preview outcome'.",
            [In], [new PortDto("unique", "Unique", true), new PortDto("duplicate", "Duplicate", false), new PortDto("failed", "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "mode": { "type": "string", "title": "Check", "enum": {{JsonSerializer.Serialize(DedupModes.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(DedupModes.Values)}}, "default": "{{Executions.DeduplicateStep.ModeSimulated}}",
                  "description": "For real compares the key with the keys seen before. A missing key, a list or a group takes Failed, which ends the run as Rejected when not connected." },
                "key": { "type": "string", "title": "Business key field", "minLength": 1, "maxLength": 200, "pattern": "{{Escape(DataPathPattern)}}", "x-widget": "data-path" },
                "scope": { "type": "string", "title": "Scope", "enum": {{JsonSerializer.Serialize(DedupScopes.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(DedupScopes.Values)}},
                  "description": "Current batch: the items of one run's For each loop. Across runs: every run of this workflow." },
                "retention": { "type": "string", "title": "Across-run retention", "enum": {{JsonSerializer.Serialize(DedupRetentions.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(DedupRetentions.Values)}},
                  "description": "Applies only to Across runs: how long a key is remembered." },
                "preview": { "type": "string", "title": "Preview outcome", "enum": {{JsonSerializer.Serialize(DedupOutcomes.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(DedupOutcomes.Values)}},
                  "x-showWhen": { "field": "mode", "equals": "{{Executions.DeduplicateStep.ModeSimulated}}" },
                  "description": "The path every run takes while this step is simulated." } },
              "required": ["key", "scope", "retention"] }
            """,
            """{ "mode": "simulated", "key": "invoice.number", "scope": "current-batch", "retention": "30d", "preview": "unique" }"""),

        Node(MergeData, "Merge data", "process",
            "Joins the data with a lookup table on a key: each record gets the fields of the lookup row whose key equals the record's. The lookup table is typed into the step (one list of records).",
            [In], [new PortDto("success", "Success", true), new PortDto("failed", "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "key": { "type": "string", "title": "Match on", "minLength": 1, "maxLength": 200, "pattern": "{{Escape(DataPathPattern)}}", "x-widget": "mono",
                  "description": "The field of the data to look up, such as customer.id." },
                "lookupKey": { "type": "string", "title": "Lookup field", "minLength": 1, "maxLength": 200, "pattern": "{{Escape(DataPathPattern)}}", "x-widget": "mono",
                  "description": "The field of each lookup record that holds the key, such as id. Each key may appear once." },
                "lookup": { "type": "string", "title": "Lookup table (JSON list)", "minLength": 1, "maxLength": {{Executions.DataMerger.MaxLookupText}}, "x-widget": "json",
                  "description": "A JSON list of records, such as [{ \"id\": \"C-1001\", \"name\": \"Kestrel Logistics Ltd\" }]. Reference data only, no real customer data." },
                "source": { "type": "string", "title": "List to enrich (optional)", "maxLength": 200, "pattern": "{{Escape(OptionalDataPathPattern)}}", "x-widget": "mono",
                  "description": "A list in the data, such as lines: each entry is matched on its own, and 'Match on' is read from the entry. Leave empty to match the data itself." },
                "into": { "type": "string", "title": "Write matches into (optional)", "maxLength": 200, "pattern": "{{Escape(OptionalDataPathPattern)}}", "x-widget": "data-path",
                  "description": "Where the lookup record's fields are written, such as customer. Leave empty to write them at the top level of the record." },
                "overwrite": { "type": "boolean", "title": "Replace values the data already has",
                  "description": "Off: the lookup only fills in what's missing." },
                "strategy": { "type": "string", "title": "When there's no match", "enum": {{JsonSerializer.Serialize(Executions.DataMerger.Strategies.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.DataMerger.Strategies.Values)}},
                  "description": "Dropping applies to a list; a single record with no match fails the step." } },
              "required": ["key", "lookupKey", "lookup", "strategy"] }
            """,
            """{ "key": "", "lookupKey": "", "lookup": "[]", "source": "", "into": "", "overwrite": false, "strategy": "keep" }"""),

        Node(QueryDatabase, "Query database", "process",
            "Reads data from a database connection during the run: one SELECT you type, with values passed as @parameters taken from the run's data, and the row(s) found added to the data under the result name. Reads only; the connection's login should itself be read-only.",
            [In], [new PortDto("found", "Found", true), new PortDto("not-found", "Not found", false), new PortDto("failed", "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "Database connection", "minLength": 2, "maxLength": 64, "pattern": "{{Escape(Connections.DatabaseServers.KeyPattern)}}", "x-widget": "database-connection",
                  "description": "Which database connection to read from. Connections are created once in Configuration, Connections (authentication Database login)." },
                "sql": { "type": "string", "title": "SQL (one SELECT)", "minLength": 1, "maxLength": {{Executions.SqlGuard.MaxLength}}, "x-widget": "sql",
                  "description": "One SELECT (or WITH ... SELECT). Write values as @name placeholders and list them below; never paste values into the text." },
                "parameters": { "type": "string", "title": "Parameters (one per line)", "maxLength": 2000, "x-widget": "multiline",
                  "description": "One line per @placeholder, as name = data.path, such as id = customer.id (without the @). Up to {{Executions.DatabaseQueryStep.MaxParameters}}." },
                "resultName": { "type": "string", "title": "Result name", "minLength": 1, "maxLength": 30, "pattern": "{{Escape(Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono",
                  "description": "The field of the data the result is stored in, such as db. One row becomes an object, several rows a list." },
                "maxRows": { "type": "integer", "title": "Most rows to read", "minimum": 1, "maximum": 100,
                  "description": "Rows beyond this are not read." },
                "timeoutSeconds": { "type": "integer", "title": "Time limit (seconds)", "minimum": 1, "maximum": 60 } },
              "required": ["connection", "sql", "resultName"] }
            """,
            """{ "connection": "", "sql": "SELECT name, status FROM customers WHERE id = @id", "parameters": "id = customer.id", "resultName": "db", "maxRows": 1, "timeoutSeconds": 15 }"""),

        Node(RunCommand, "Run command", "process",
            "Runs a shared database command: a query or a stored procedure an administrator set up once in Configuration, for use in any workflow. You choose the command and where its values come from; the row(s) found are added to the data under the result name. Reads only. A published workflow keeps the command as it was when published.",
            [In], [new PortDto(Executions.RunCommandStep.Found, "Found", true), new PortDto(Executions.RunCommandStep.NotFound, "Not found", false), new PortDto(Executions.RunCommandStep.Failed, "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "command": { "type": "string", "title": "Command", "minLength": 1, "maxLength": 48, "pattern": "{{Escape(DatabaseCommandService.KeyPattern)}}", "x-widget": "database-command",
                  "description": "Commands are kept by administrators in Configuration, Database commands." },
                "parameters": { "type": "string", "title": "Values for the command", "maxLength": 2000, "x-widget": "command-parameters",
                  "description": "The field of the run's data each value comes from, such as customer.id." },
                "resultName": { "type": "string", "title": "Result name", "minLength": 1, "maxLength": 30, "pattern": "{{Escape(Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono",
                  "description": "The field of the data the result is stored in, such as customer. One row becomes an object, several rows a list." } },
              "required": ["command", "resultName"] }
            """,
            """{ "command": "", "parameters": "", "resultName": "result" }"""),

        Node(CreateFormLink, "Create form link", "process",
            "Makes a personal link for one customer to a customer form (ADR 0071): the link works once and expires after the days you choose. The link is added to the data under the result name (url, expiresAt) for a following Send email or Send SMS step, such as {{formLink.url}}. The customer's answers start a run of the form's workflow, with the carried values under formRequest.",
            [In], [new PortDto(Forms.CreateFormLinkStep.Created, "Created", true), new PortDto(Forms.CreateFormLinkStep.Failed, "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "workflow": { "type": "string", "title": "Form workflow (key)", "minLength": 1, "maxLength": 100, "x-widget": "mono",
                  "description": "The key of the workflow that starts with a Form submission step for Customers (personal link)." },
                "expiresDays": { "type": "integer", "title": "Link works for (days)", "minimum": 1, "maximum": {{Forms.CreateFormLinkStep.MaxExpiresDays}} },
                "carry": { "type": "string", "title": "Values carried into the form's run", "maxLength": 2000, "x-widget": "multiline",
                  "description": "One name = data.path per line, such as customerId = customer.id. The form's run gets them under formRequest; the customer never sees them." },
                "resultName": { "type": "string", "title": "Result name", "minLength": 1, "maxLength": 30, "pattern": "{{Escape(Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono" } },
              "required": ["workflow", "resultName"] }
            """,
            """{ "workflow": "", "expiresDays": 7, "carry": "customerId = customer.id", "resultName": "formLink" }"""),

        Node(CallProcedure, "Call stored procedure", "process",
            "Calls one stored procedure on a database connection by its name, with parameters taken from the run's data (ADR 0039). One that only reads runs in a transaction that is always rolled back, and its first result is added to the data under the result name. One that changes data needs writes switched on too, is committed, never retried automatically and never repeated on resume. The connection must have stored procedures switched on by an administrator. SQL Server and MySQL / MariaDB only.",
            [In], [new PortDto(Executions.StoredProcedureStep.Found, "Found", true), new PortDto(Executions.StoredProcedureStep.NotFound, "Not found", false), new PortDto(Executions.StoredProcedureStep.Failed, "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "Database connection", "minLength": 2, "maxLength": 64, "pattern": "{{Escape(Connections.DatabaseServers.KeyPattern)}}", "x-widget": "database-connection", "x-requires-procedures": true,
                  "description": "Only connections an administrator has switched stored procedures on for can be used." },
                "procedure": { "type": "string", "title": "Procedure", "minLength": 1, "maxLength": {{Executions.StoredProcedureStep.MaxNameLength}}, "x-widget": "mono",
                  "description": "Its name, as name or schema.name, such as dbo.GetAccountSummary. The database's system procedures (sp_, xp_) can't be called." },
                "effect": { "type": "string", "title": "What it does", "enum": {{JsonSerializer.Serialize(Executions.StoredProcedureStep.Effects.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.StoredProcedureStep.Effects.Values)}},
                  "description": "Changes data needs writes switched on for the connection too; such a call is never retried or repeated. Only reads is undone after the call, but not what the procedure does outside the database." },
                "parameters": { "type": "string", "title": "Parameters (one per line)", "maxLength": 2000, "x-widget": "multiline",
                  "description": "One line per procedure parameter, as name = data.path, such as accountNo = account.number (without the @). Up to {{Executions.DatabaseQueryStep.MaxParameters}}. A parameter left out gets its default." },
                "resultName": { "type": "string", "title": "Result name", "maxLength": 30, "pattern": "{{Escape("^$|" + Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono", "x-showWhen": { "field": "effect", "equals": "{{Executions.StoredProcedureStep.Reads}}" },
                  "description": "The field of the data the first result is stored in, such as account. One row becomes an object, several rows a list." },
                "maxRows": { "type": "integer", "title": "Most rows to read", "minimum": 1, "maximum": 100, "x-showWhen": { "field": "effect", "equals": "{{Executions.StoredProcedureStep.Reads}}" },
                  "description": "Rows beyond this are not read." },
                "timeoutSeconds": { "type": "integer", "title": "Time limit (seconds)", "minimum": 1, "maximum": 60 } },
              "required": ["connection", "procedure", "effect"] }
            """,
            """{ "connection": "", "procedure": "dbo.GetAccountSummary", "effect": "reads", "parameters": "accountNo = account.number", "resultName": "account", "maxRows": 1, "timeoutSeconds": 15 }"""),

        Node(FetchApi, "Fetch from API", "process",
            "Reads JSON from an API with one GET request, through an API connection an administrator created. The answer is merged into the run's data under the result name. It never changes anything on the other side by design (a badly designed API could still).",
            [In], [new PortDto("found", "Found", true), new PortDto("not-found", "Not found", false), new PortDto("failed", "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "API connection", "minLength": 2, "maxLength": 64, "pattern": "{{Escape(Connections.DatabaseServers.KeyPattern)}}", "x-widget": "api-connection",
                  "description": "Which API connection to read from. Connections are created once in Configuration, Connections (authentication HTTP API)." },
                "path": { "type": "string", "title": "Path", "minLength": 1, "maxLength": {{Executions.ApiPathTemplate.MaxLength}}, "x-widget": "mono",
                  "description": "The path after the connection's base address, starting with /, such as /v1/latest. Put run data in with {{PathPieceExample}}, as in /customers/{{PathPieceExample}}/rate; values are URL-encoded." },
                "query": { "type": "string", "title": "Query values (one per line)", "maxLength": 2000, "x-widget": "multiline",
                  "description": "One line per query value, as name = data.path, such as base = invoice.currency. Up to {{Executions.ApiFetchStep.MaxQueryValues}}. Names and values are URL-encoded." },
                "resultName": { "type": "string", "title": "Result name", "minLength": 1, "maxLength": 30, "pattern": "{{Escape(Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono",
                  "description": "The field of the data the answer is stored in, such as api." },
                "maxResponseKB": { "type": "integer", "title": "Largest answer (KB)", "minimum": 1, "maximum": 256,
                  "description": "A larger answer fails the step." },
                "timeoutSeconds": { "type": "integer", "title": "Time limit (seconds)", "minimum": 1, "maximum": 60 } },
              "required": ["connection", "path", "resultName"] }
            """,
            """{ "connection": "", "path": "/v1/latest", "query": "base = invoice.currency", "resultName": "api", "maxResponseKB": 64, "timeoutSeconds": 15 }"""),

        Node(GetSharePointFile, "Get SharePoint file", "process",
            "Fetches one file from a SharePoint Online document library during the run, through a SharePoint connection an administrator created and allowed workflows to read (ADR 0097). A PDF becomes the run's document, so later steps can combine, protect, send or archive it; a text file's content is added to the data. Verso only reads: nothing in SharePoint changes.",
            [In],
            [
                new PortDto(Executions.FetchFileStep.Found, "Found", true), new PortDto(Executions.FetchFileStep.NotFound, "Not found", false),
                new PortDto(Executions.FetchFileStep.Failed, "Failed", false),
            ],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "SharePoint connection", "minLength": 1, "maxLength": 64, "pattern": "{{Escape(SharePoint.SharePointRules.KeyPattern)}}", "x-widget": "sharepoint-connection",
                  "description": "Which SharePoint connection to read through. Connections are created once in Configuration, Connections (authentication SharePoint Online)." },
                "site": { "type": "string", "title": "Site", "minLength": 1, "maxLength": {{SharePoint.SharePointRules.MaxSiteLength}}, "x-widget": "sharepoint-site",
                  "description": "One of the sites the administrator listed on the connection." },
                "library": { "type": "string", "title": "Document library", "minLength": 1, "maxLength": {{SharePoint.SharePointRules.MaxNameLength}},
                  "description": "The library's name as SharePoint shows it, such as Documents." },
                "path": { "type": "string", "title": "File path", "minLength": 1, "maxLength": {{Executions.FilePathTemplate.MaxLength}}, "x-widget": "mono",
                  "description": "The folders and the file name inside the library, such as Contracts/{{PathPieceExample}}.pdf. Put run data in with {{PathPieceExample}}; a value can't add a folder." },
                "accept": { "type": "string", "title": "Accepted file types", "minLength": 1, "maxLength": 200,
                  "description": "Comma-separated: PDF, XML, CSV, JSON, TXT, DAT, EDI, PNG, JPG, TIFF, XLSX. A file of another type, or whose content doesn't match its name, takes Failed." },
                "maxSize": { "type": "string", "title": "Largest file", "enum": {{JsonSerializer.Serialize(UploadSizes.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(UploadSizes.Values)}} },
                "resultName": { "type": "string", "title": "Result name", "minLength": 1, "maxLength": 30, "pattern": "{{Escape(Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono",
                  "description": "The field of the data the file's name, size, type and time are stored in, such as contract. A text file's content is there too, for a Parse step: contract.content." } },
              "required": ["connection", "site", "library", "path", "accept", "maxSize", "resultName"] }
            """,
            """{ "connection": "", "site": "", "library": "Documents", "path": "", "accept": "PDF", "maxSize": "25mb", "resultName": "file" }"""),

        Node(GetAzureBlobFile, "Get Azure Blob file", "process",
            "Fetches one file from a container of Azure Blob Storage during the run, through an Azure Blob connection an administrator created and allowed workflows to read (ADR 0098). A PDF becomes the run's document, so later steps can combine, protect, send or archive it; a text file's content is added to the data. Verso only reads: nothing in Azure changes.",
            [In],
            [
                new PortDto(Executions.FetchFileStep.Found, "Found", true), new PortDto(Executions.FetchFileStep.NotFound, "Not found", false),
                new PortDto(Executions.FetchFileStep.Failed, "Failed", false),
            ],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "Azure Blob connection", "minLength": 1, "maxLength": 64, "pattern": "{{Escape(AzureBlob.AzureBlobRules.KeyPattern)}}", "x-widget": "azure-blob-connection",
                  "description": "Which Azure Blob connection to read through. Connections are created once in Configuration, Connections (authentication Azure Blob Storage)." },
                "container": { "type": "string", "title": "Container", "minLength": 1, "maxLength": {{AzureBlob.AzureBlobRules.MaxContainerLength}}, "x-widget": "azure-blob-container",
                  "description": "One of the containers the administrator listed on the connection." },
                "path": { "type": "string", "title": "File path", "minLength": 1, "maxLength": {{Executions.FilePathTemplate.MaxLength}}, "x-widget": "mono",
                  "description": "The folders and the file name inside the container, such as contracts/{{PathPieceExample}}.pdf. Capitals matter. Put run data in with {{PathPieceExample}}; a value can't add a folder." },
                "accept": { "type": "string", "title": "Accepted file types", "minLength": 1, "maxLength": 200,
                  "description": "Comma-separated: PDF, XML, CSV, JSON, TXT, DAT, EDI, PNG, JPG, TIFF, XLSX. A file of another type, or whose content doesn't match its name, takes Failed." },
                "maxSize": { "type": "string", "title": "Largest file", "enum": {{JsonSerializer.Serialize(UploadSizes.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(UploadSizes.Values)}} },
                "resultName": { "type": "string", "title": "Result name", "minLength": 1, "maxLength": 30, "pattern": "{{Escape(Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono",
                  "description": "The field of the data the file's name, size, type and time are stored in, such as contract. A text file's content is there too, for a Parse step: contract.content." } },
              "required": ["connection", "container", "path", "accept", "maxSize", "resultName"] }
            """,
            """{ "connection": "", "container": "", "path": "", "accept": "PDF", "maxSize": "25mb", "resultName": "file" }"""),

        Node(GetS3File, "Get S3 file", "process",
            "Fetches one file from a bucket of Amazon S3 during the run, through an Amazon S3 connection an administrator created and allowed workflows to read (ADR 0099). A PDF becomes the run's document, so later steps can combine, protect, send or archive it; a text file's content is added to the data. Verso only reads: nothing in AWS changes.",
            [In],
            [
                new PortDto(Executions.FetchFileStep.Found, "Found", true), new PortDto(Executions.FetchFileStep.NotFound, "Not found", false),
                new PortDto(Executions.FetchFileStep.Failed, "Failed", false),
            ],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "Amazon S3 connection", "minLength": 1, "maxLength": 64, "pattern": "{{Escape(S3.S3Rules.KeyPattern)}}", "x-widget": "s3-connection",
                  "description": "Which Amazon S3 connection to read through. Connections are created once in Configuration, Connections (authentication Amazon S3)." },
                "bucket": { "type": "string", "title": "Bucket", "minLength": 1, "maxLength": {{S3.S3Rules.MaxBucketLength}}, "x-widget": "s3-bucket",
                  "description": "One of the buckets the administrator listed on the connection." },
                "path": { "type": "string", "title": "File path", "minLength": 1, "maxLength": {{Executions.FilePathTemplate.MaxLength}}, "x-widget": "mono",
                  "description": "The folders and the file name inside the bucket, such as contracts/{{PathPieceExample}}.pdf. Capitals matter. Put run data in with {{PathPieceExample}}; a value can't add a folder." },
                "accept": { "type": "string", "title": "Accepted file types", "minLength": 1, "maxLength": 200,
                  "description": "Comma-separated: PDF, XML, CSV, JSON, TXT, DAT, EDI, PNG, JPG, TIFF, XLSX. A file of another type, or whose content doesn't match its name, takes Failed." },
                "maxSize": { "type": "string", "title": "Largest file", "enum": {{JsonSerializer.Serialize(UploadSizes.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(UploadSizes.Values)}} },
                "resultName": { "type": "string", "title": "Result name", "minLength": 1, "maxLength": 30, "pattern": "{{Escape(Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono",
                  "description": "The field of the data the file's name, size, type and time are stored in, such as contract. A text file's content is there too, for a Parse step: contract.content." } },
              "required": ["connection", "bucket", "path", "accept", "maxSize", "resultName"] }
            """,
            """{ "connection": "", "bucket": "", "path": "", "accept": "PDF", "maxSize": "25mb", "resultName": "file" }"""),

        Node(CallSoap, "Call SOAP service", "process",
            "Calls one operation of a SOAP service with one request, through an API connection an administrator created and allowed workflows to send through (ADR 0082). You type the XML inside the SOAP body; Verso writes the envelope. The answer is added to the data under the result name. A SOAP fault leaves by its own output. A call that changes data is never retried automatically and never repeated on resume.",
            [In], [new PortDto(Executions.CallSoapStep.Done, "Done", true), new PortDto(Executions.CallSoapStep.Fault, "Fault", false), new PortDto(Executions.CallSoapStep.Failed, "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "API connection", "minLength": 2, "maxLength": 64, "pattern": "{{Escape(Connections.DatabaseServers.KeyPattern)}}", "x-widget": "api-connection", "x-requires-sending": true,
                  "description": "Which API connection the service is reached through. An administrator must switch 'Allow workflows to send' on, for a call that only reads too." },
                "path": { "type": "string", "title": "Path", "minLength": 1, "maxLength": {{Executions.ApiPathTemplate.MaxLength}}, "x-widget": "mono",
                  "description": "The service's path after the connection's base address, starting with /, such as /CustomerService.svc." },
                "version": { "type": "string", "title": "SOAP version", "enum": {{JsonSerializer.Serialize(Executions.CallSoapStep.Versions.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.CallSoapStep.Versions.Values)}}, "default": "{{Connections.SoapEnvelope.Version11}}" },
                "action": { "type": "string", "title": "SOAP action (optional)", "maxLength": {{Executions.CallSoapStep.MaxActionLength}}, "x-widget": "mono",
                  "description": "From the service's documentation (soapAction in its WSDL), without quotes. Fixed text." },
                "effect": { "type": "string", "title": "What it does", "enum": {{JsonSerializer.Serialize(Executions.StoredProcedureStep.Effects.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.StoredProcedureStep.Effects.Values)}},
                  "description": "Only reads data: retried after a network problem, and really called in a test run. Changes data: never retried or repeated. Verso can't check which it is." },
                "body": { "type": "string", "title": "XML inside the SOAP body", "minLength": 1, "maxLength": {{Executions.GenerateXmlStep.MaxTemplateLength}}, "x-widget": "multiline",
                  "description": "One element with its namespace, without Envelope or Body. Fields such as {{PathPieceExample}}, v:each and v:if work as in Generate XML. {{DocumentContentPiece}} is the document in base64; {{RequestIdPiece}} is the same on every attempt of this request." },
                "header": { "type": "string", "title": "XML inside the SOAP header (optional)", "maxLength": {{Executions.CallSoapStep.MaxHeaderLength}}, "x-widget": "multiline",
                  "description": "Only if the service asks for header elements. Never type a password here: sign-in comes from the connection." },
                "values": { "type": "string", "title": "Values to keep (optional)", "maxLength": {{Executions.CallSoapStep.MaxValuesLength}}, "x-widget": "multiline",
                  "description": "One name = path per line, such as name = GetCustomerResponse.customer.fullName. End a path with [] to always get a list, such as accounts = GetCustomerResponse.accounts.account[]. Empty keeps the whole answer. Values are kept as text." },
                "resultName": { "type": "string", "title": "Result name", "minLength": 1, "maxLength": 30, "pattern": "{{Escape(Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono",
                  "description": "The field of the data the answer is stored in, such as soap. After a fault it holds code, subcode, reason, side and detail." },
                "maxResponseKB": { "type": "integer", "title": "Largest answer (KB)", "minimum": 1, "maximum": 1024 },
                "timeoutSeconds": { "type": "integer", "title": "Time limit (seconds)", "minimum": 1, "maximum": 60 } },
              "required": ["connection", "path", "effect", "body", "resultName"] }
            """,
            $$"""{ "connection": "", "path": "/CustomerService.svc", "version": "1.1", "action": "", "effect": "", "body": "{{SoapBodyExample}}", "header": "", "values": "", "resultName": "soap", "maxResponseKB": 256, "timeoutSeconds": 30 }"""),

        Node(WriteDatabase, "Write to database", "output",
            "Changes data in a database with one INSERT, UPDATE or DELETE. The connection must have writes switched on by an administrator. The step is never retried automatically and never repeated on resume. A failed run may have partly happened (earlier writes stay, and a write whose outcome is unknown may have been applied): check the database before running it again.",
            [In], [new PortDto("written", "Written", true), new PortDto("failed", "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "Database connection", "minLength": 2, "maxLength": 64, "pattern": "{{Escape(Connections.DatabaseServers.KeyPattern)}}", "x-widget": "database-connection", "x-requires-writes": true,
                  "description": "Which database connection to write to. Only connections an administrator has switched writes on for can be used." },
                "sql": { "type": "string", "title": "SQL (one INSERT, UPDATE or DELETE)", "minLength": 1, "maxLength": {{Executions.SqlGuard.MaxLength}}, "x-widget": "sql",
                  "description": "One INSERT, UPDATE or DELETE (an UPDATE or DELETE needs a WHERE). Write values as @name placeholders and list them below; never paste values into the text." },
                "parameters": { "type": "string", "title": "Parameters (one per line)", "maxLength": 2000, "x-widget": "multiline",
                  "description": "One line per @placeholder, as name = data.path, such as id = customer.id (without the @). Up to {{Executions.DatabaseQueryStep.MaxParameters}}." },
                "maxRows": { "type": "integer", "title": "Most rows to change", "minimum": 1, "maximum": 1000,
                  "description": "The most rows the statement may change. If it would change more, nothing is changed and the step fails." },
                "timeoutSeconds": { "type": "integer", "title": "Time limit (seconds)", "minimum": 1, "maximum": 60 } },
              "required": ["connection", "sql"] }
            """,
            """{ "connection": "", "sql": "UPDATE customers SET status = @status WHERE id = @id", "parameters": "status = customer.status\nid = customer.id", "maxRows": 1, "timeoutSeconds": 15 }"""),

        Node(SendSms, "Send SMS", "output",
            "Sends ONE real SMS through an SMS connection an administrator switched on for workflows, to a number and text taken from the run's data, within the countries the administrator allowed. A sent message cannot be recalled. The step is never retried automatically and never repeated on resume.",
            [In], [new PortDto("sent", "Sent", true), new PortDto("failed", "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "SMS connection", "minLength": 2, "maxLength": 64, "pattern": "{{Escape(Connections.DatabaseServers.KeyPattern)}}", "x-widget": "sms-connection", "x-requires-sending": true,
                  "description": "Which SMS connection to send through. Only connections an administrator has switched sending on for can be used." },
                "to": { "type": "string", "title": "Recipient's number", "minLength": 1, "maxLength": {{Executions.SmsTemplates.MaxToLength}}, "x-widget": "mono",
                  "description": "The recipient's number in international format, usually a field such as {{PhonePieceExample}}. The number must start with a country the administrator allowed for the connection." },
                "text": { "type": "string", "title": "Message", "minLength": 1, "maxLength": {{Connections.SmsRules.MaxTextLength}}, "x-widget": "multiline",
                  "description": "The message. Fields are written as {{NamePieceExample}}. At most 480 characters (three messages). Plain text only." } },
              "required": ["connection", "to", "text"] }
            """,
            """{ "connection": "", "to": "{{customer.mobile}}", "text": "Dear {{customer.name}}, your statement is ready." }"""),

        Node(IfElse, "If / else", "logic",
            "Sends the run down the Yes path when its conditions are met, otherwise the No path. The data is not changed.",
            [In], [new PortDto("yes", "Yes", false), new PortDto("no", "No", false)],
            $$"""
            { "type": "object",
              "properties": {
                "conditions": { "type": "array", "title": "Conditions", "maxItems": {{Executions.IfElse.MaxConditions}}, "x-widget": "conditions",
                  "description": "Rows are joined by AND or OR; AND is applied first. Text ignores case; number comparisons need numbers.",
                  "items": { "type": "object", "required": ["field", "op"],
                    "properties": {
                      "join": { "type": "string", "title": "Joined to the row above by", "enum": {{JsonSerializer.Serialize(Executions.IfElse.Joins.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.IfElse.Joins.Values)}} },
                      "field": { "type": "string", "title": "Field", "minLength": 1, "maxLength": 200, "pattern": "{{Escape(DataPathPattern)}}", "x-widget": "data-path" },
                      "op": { "type": "string", "title": "Operator", "enum": {{JsonSerializer.Serialize(Executions.IfElse.Operators.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.IfElse.Operators.Values)}} },
                      "compare": { "type": "string", "title": "Compare with", "enum": {{JsonSerializer.Serialize(Executions.IfElse.Compares.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.IfElse.Compares.Values)}} },
                      "value": { "type": "string", "title": "Value or field", "maxLength": 200,
                        "description": "A value such as 10000, or (when comparing with a field) a field path such as totals.net." } } } },
                "yesLabel": { "type": "string", "title": "Name of the Yes path", "maxLength": 40, "description": "Shown on the step. Optional." },
                "noLabel": { "type": "string", "title": "Name of the No path", "maxLength": 40, "description": "Shown on the step. Optional." } },
              "required": ["conditions"] }
            """,
            """{ "conditions": [ { "join": "and", "field": "", "op": "equals", "compare": "value", "value": "" } ], "yesLabel": "Yes", "noLabel": "No" }"""),

        Node(SwitchRoute, "Switch", "logic",
            "Routes the run by the value of one field: the first branch whose value matches decides the path, and 'Other' catches the rest. The outputs are the branches (listed in the settings). The data is not changed.",
            [In], [],
            $$"""
            { "type": "object",
              "properties": {
                "field": { "type": "string", "title": "Field", "minLength": 1, "maxLength": 200, "pattern": "{{Escape(DataPathPattern)}}", "x-widget": "data-path",
                  "description": "The field of the data to route by, such as customer.deliveryPreference." },
                "op": { "type": "string", "title": "Operator", "enum": {{JsonSerializer.Serialize(Executions.Switch.Operators.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.Switch.Operators.Values)}},
                  "description": "Each branch compares the field with its own value. Text ignores case; number comparisons need numbers." },
                "branches": { "type": "array", "title": "Branches", "maxItems": {{Executions.Switch.MaxBranches}}, "x-widget": "branches",
                  "items": { "type": "object", "required": ["id", "label"],
                    "properties": {
                      "id": { "type": "string", "title": "Output id", "minLength": 1, "maxLength": 30, "pattern": "{{Escape(Executions.Switch.IdPattern)}}" },
                      "label": { "type": "string", "title": "Branch name", "minLength": 1, "maxLength": 40 },
                      "compare": { "type": "string", "title": "Compare with", "enum": {{JsonSerializer.Serialize(Executions.IfElse.Compares.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.IfElse.Compares.Values)}} },
                      "value": { "type": "string", "title": "Value or field", "maxLength": 200 } } } },
                "other": { "type": "boolean", "title": "Add an 'Other' path for values that match no branch" } },
              "required": ["field", "op", "branches"] }
            """,
            """
            { "field": "", "op": "equals", "other": true,
              "branches": [ { "id": "branch-1", "label": "Branch 1", "compare": "value", "value": "" }, { "id": "branch-2", "label": "Branch 2", "compare": "value", "value": "" } ] }
            """),

        Node(ParallelBranches, "Parallel branches", "logic",
            "Fans out to two independent paths, Branch A and Branch B. They run one after the other (A first), each from the same data; a step that rejects or fails in either path ends the run. The paths can meet again at a Wait for branches step.",
            [In], [new PortDto(Executions.Fanout.A, "Branch A", true), new PortDto(Executions.Fanout.B, "Branch B", true)],
            """
            { "type": "object",
              "properties": {
                "name": { "type": "string", "title": "Branch group name", "minLength": 1, "maxLength": 100,
                  "description": "Both paths run, one after the other. A step that rejects or fails ends the whole run." } },
              "required": ["name"] }
            """,
            """{ "name": "Independent tasks" }"""),

        Node(WaitBranches, "Wait for branches", "logic",
            "Joins the two paths of a Parallel branches step. Connect the end of Branch A to its 'Branch A' input and the end of Branch B to 'Branch B'; the steps after it run once both paths have arrived. With 'Both paths' data' they see what both paths added (a value both paths changed differently fails the run); with 'Branch B's data only' they see the data as Branch B left it. The document is the one a path generated (Branch B's when both did).",
            [new PortDto(Executions.Fanout.A, "Branch A", true), new PortDto(Executions.Fanout.B, "Branch B", true)], [new PortDto("out", "Continue", true)],
            $$"""
            { "type": "object",
              "properties": {
                "name": { "type": "string", "title": "Join name", "maxLength": 100,
                  "description": "Optional. A path that ends before it reaches the join stops there, and the join does not run." },
                "data": { "type": "string", "title": "Data after the join", "enum": {{JsonSerializer.Serialize(Executions.BranchMerge.Modes.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.BranchMerge.Modes.Values)}}, "default": "{{Executions.BranchMerge.BranchB}}",
                  "description": "Both paths' data keeps what each path added or changed. If both paths change the same value differently, the run fails: give their steps different result names." } },
              "required": [] }
            """,
            $$"""{ "name": "Both paths done", "data": "{{Executions.BranchMerge.Merge}}" }"""),

        Node(WaitEvent, "Wait for event", "logic",
            "Waits for an event from another system, matched by a key in the data. For real (ADR 0036), the run pauses until another system posts the event with the same key to Verso (POST /api/v1/events), then continues down Received with the event's data, or down Timed out after the maximum wait. Simulated: nothing is awaited and no listener or timer exists, so the step takes the path chosen in 'Preview outcome'.",
            [In], [new PortDto(Executions.WaitEventStep.Received, "Received", true), new PortDto(Executions.WaitEventStep.TimedOut, "Timed out", false), new PortDto(Executions.WaitEventStep.Failed, "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "mode": { "type": "string", "title": "Wait", "enum": {{JsonSerializer.Serialize(EventModes.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(EventModes.Values)}}, "default": "{{Executions.WaitEventStep.ModeSimulated}}",
                  "description": "For real pauses the run until the event arrives. A missing key, a list or a group takes Failed, which ends the run as Rejected when not connected." },
                "event": { "type": "string", "title": "Event name", "minLength": 1, "maxLength": 100, "pattern": "{{Escape(EventNamePattern)}}", "x-widget": "mono",
                  "description": "For example signature.completed." },
                "correlation": { "type": "string", "title": "Correlation key field", "minLength": 1, "maxLength": 200, "pattern": "{{Escape(DataPathPattern)}}", "x-widget": "data-path",
                  "description": "The event must carry the same value as its key: text, a number or true/false, matched exactly." },
                "timeout": { "type": "string", "title": "Maximum wait", "enum": {{JsonSerializer.Serialize(EventWaits.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(EventWaits.Values)}} },
                "resultName": { "type": "string", "title": "Result name", "maxLength": 30, "pattern": "^$|{{Escape(Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono",
                  "x-showWhen": { "field": "mode", "equals": "{{Executions.WaitEventStep.ModeReal}}" },
                  "description": "Where the event's data goes in the run data. Empty: event." },
                "preview": { "type": "string", "title": "Preview outcome", "enum": {{JsonSerializer.Serialize(EventOutcomes.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(EventOutcomes.Values)}},
                  "x-showWhen": { "field": "mode", "equals": "{{Executions.WaitEventStep.ModeSimulated}}" },
                  "description": "The path every run takes while this step is simulated." } },
              "required": ["event", "correlation", "timeout"] }
            """,
            """{ "mode": "real", "event": "signature.completed", "correlation": "document.id", "timeout": "7d", "resultName": "event" }"""),

        Node(ForEach, "For each", "logic",
            "Repeats the steps after it for every item of a list in the data. Mode 'each' keeps the whole record and adds the current item; mode 'split' makes each item its own record. One step of the loop may connect back into this step to finish an item. An empty list leaves by 'No items'. Steps connected to 'After all items' run once when every item is done.",
            [In], [new PortDto(Executions.ForEach.Each, Executions.ForEach.DefaultEachLabel, true), new PortDto(Executions.ForEach.Empty, Executions.ForEach.DefaultEmptyLabel, false), new PortDto(Executions.ForEach.Done, Executions.ForEach.DefaultDoneLabel, false)],
            $$"""
            { "type": "object",
              "properties": {
                "field": { "type": "string", "title": "List field", "minLength": 1, "maxLength": 200, "pattern": "{{Escape(DataPathPattern)}}", "x-widget": "data-path",
                  "description": "A field that holds a list, such as invoice.lines." },
                "mode": { "type": "string", "title": "Loop behaviour", "enum": {{JsonSerializer.Serialize(Executions.ForEach.Modes.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.ForEach.Modes.Values)}} },
                "item": { "type": "string", "title": "Item name", "minLength": 1, "maxLength": 40, "pattern": "{{Escape(Executions.ForEach.ItemNamePattern)}}",
                  "description": "Later steps refer to each item by this name, such as item.description. A field of the record with the same name is replaced while the item runs." },
                "eachLabel": { "type": "string", "title": "Name of the loop path", "maxLength": 40, "description": "Shown on the step. Optional." },
                "emptyLabel": { "type": "string", "title": "Name of the empty-list path", "maxLength": 40, "description": "Shown on the step. Optional." },
                "doneLabel": { "type": "string", "title": "Name of the after-all-items path", "maxLength": 40, "description": "Shown on the step. Optional." } },
              "required": ["field", "mode", "item"] }
            """,
            $$"""{ "field": "", "mode": "each", "item": "{{Executions.ForEach.DefaultItemName}}", "eachLabel": "{{Executions.ForEach.DefaultEachLabel}}", "emptyLabel": "{{Executions.ForEach.DefaultEmptyLabel}}" }"""),

        Node(ApprovalStep, "Approval", "logic",
            "Pauses the run until someone holding the chosen role approves or declines. Approved continues down the Approved path; declined takes the Declined path, or ends the run as Rejected when that isn't connected.",
            [In], [new PortDto(Executions.Approval.Approved, "Approved", true), new PortDto(Executions.Approval.Rejected, "Declined", false)],
            $$"""
            { "type": "object",
              "properties": {
                "approver": { "type": "string", "title": "Approver", "enum": {{JsonSerializer.Serialize(Executions.Approval.Approvers.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.Approval.ApproverLabels)}},
                  "description": "Anyone with this role can decide (administrators always can)." },
                "escalateAfter": { "type": "string", "title": "Escalate after", "enum": {{JsonSerializer.Serialize(Executions.Approval.Escalations.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.Approval.EscalationLabels)}},
                  "description": "After this long the request is shown as overdue. Nothing is sent or reassigned automatically." } },
              "required": ["approver", "escalateAfter"] }
            """,
            $$"""{ "approver": "{{Executions.Approval.DefaultApprover}}", "escalateAfter": "{{Executions.Approval.DefaultEscalation}}" }"""),

        Node(Validate, "Validate data", "process",
            "Checks required fields and value types. Records that pass leave by 'valid', the others by 'invalid'.",
            [In], [new PortDto("valid", "Valid", true), new PortDto("invalid", "Invalid", false)],
            $$"""
            { "type": "object",
              "properties": {
                "required": { "type": "array", "title": "Required fields", "maxItems": 100,
                  "items": { "type": "string", "title": "Field", "pattern": "{{Escape(DataPathPattern)}}", "maxLength": 200, "x-widget": "data-path" } },
                "types": { "type": "array", "title": "Field type checks", "maxItems": 100,
                  "items": { "type": "object", "required": ["field", "type"],
                    "properties": {
                      "field": { "type": "string", "title": "Field", "pattern": "{{Escape(DataPathPattern)}}", "maxLength": 200, "x-widget": "data-path" },
                      "type": { "type": "string", "title": "Expected type", "enum": {{JsonSerializer.Serialize(FieldTypes.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(FieldTypes.Values)}} } } } } },
              "required": ["required", "types"] }
            """,
            """{ "required": [], "types": [] }"""),

        Node(GeneratePdf, "Generate PDF", "doc",
            "Renders a published template version as PDF with the run's data.",
            [In], [new PortDto("success", "Success", true), new PortDto("failed", "Failed", false)],
            $$$"""
            { "type": "object",
              "properties": {
                "templateId": { "type": "string", "title": "Template", "format": "uuid", "x-widget": "template" },
                "templateVersion": { "type": "string", "title": "Template version", "pattern": "^({{{LatestPublished}}}|[1-9][0-9]{0,5})$", "x-widget": "template-version",
                  "description": "'latest-published' is resolved to a specific version when a run is submitted." },
                "fileName": { "type": "string", "title": "Output filename pattern", "minLength": 1, "maxLength": 200, "x-widget": "pattern",
                  "description": "Use fields such as {{invoice.number}}." } },
              "required": ["templateId", "templateVersion", "fileName"] }
            """,
            """{ "templateId": "", "templateVersion": "latest-published", "fileName": "{{invoice.number}}.pdf" }"""),

        Node(GenerateDocx, "Generate DOCX", "doc",
            "Renders a published template version as an editable Word document with the run's data.",
            [In], [new PortDto("success", "Success", true), new PortDto("failed", "Failed", false)],
            $$$"""
            { "type": "object",
              "properties": {
                "templateId": { "type": "string", "title": "Template", "format": "uuid", "x-widget": "template" },
                "templateVersion": { "type": "string", "title": "Template version", "pattern": "^({{{LatestPublished}}}|[1-9][0-9]{0,5})$", "x-widget": "template-version",
                  "description": "'latest-published' is resolved to a specific version when a run is submitted." },
                "fileName": { "type": "string", "title": "Output filename pattern", "minLength": 1, "maxLength": 200, "x-widget": "pattern",
                  "description": "Use fields such as {{invoice.number}}." },
                "protect": { "type": "string", "title": "Editing", "enum": {{{JsonSerializer.Serialize(DocxEditing.Keys)}}}, "x-enumLabels": {{{JsonSerializer.Serialize(DocxEditing.Values)}}},
                  "description": "Word's editing restriction. It has no password, so a person can lift it in Word." } },
              "required": ["templateId", "templateVersion", "fileName", "protect"] }
            """,
            """{ "templateId": "", "templateVersion": "latest-published", "fileName": "{{invoice.number}}.docx", "protect": "allow" }"""),

        Node(GenerateEmail, "Generate HTML email", "doc",
            "Builds a responsive HTML email body from an email template or from text typed into the step, with the run's data. Nothing is sent.",
            [In], [new PortDto("success", "Success", true), new PortDto("failed", "Failed", false)],
            $$$"""
            { "type": "object",
              "properties": {
                "source": { "type": "string", "title": "Make the email from", "enum": ["typed", "template"], "x-enumLabels": ["Text typed in this step", "An email template"], "default": "typed" },
                "templateId": { "type": "string", "title": "Email template", "format": "uuid", "x-widget": "template", "x-templateKind": "email", "x-showWhen": { "field": "source", "equals": "template" } },
                "templateVersion": { "type": "string", "title": "Template version", "pattern": "^({{{LatestPublished}}}|[1-9][0-9]{0,5})$", "x-widget": "template-version", "x-showWhen": { "field": "source", "equals": "template" },
                  "description": "'latest-published' is resolved to a specific version when a run is submitted, so a newly published version is used from the next run." },
                "layout": { "type": "string", "title": "Email layout", "x-showWhen": { "field": "source", "equals": "typed" }, "enum": {{{JsonSerializer.Serialize(EmailLayouts.Keys)}}}, "x-enumLabels": {{{JsonSerializer.Serialize(EmailLayouts.Values)}}},
                  "description": "Changes the heading label and accent colour, not the content." },
                "subject": { "type": "string", "title": "Subject", "minLength": 1, "maxLength": 200, "x-widget": "pattern", "x-showWhen": { "field": "source", "equals": "typed" },
                  "description": "One line. Use fields such as {{invoice.number}}." },
                "preheader": { "type": "string", "title": "Preview text", "x-showWhen": { "field": "source", "equals": "typed" }, "maxLength": 200, "x-widget": "pattern",
                  "description": "The short line mail apps show next to the subject." },
                "body": { "type": "string", "title": "Body", "x-showWhen": { "field": "source", "equals": "typed" }, "minLength": 1, "maxLength": 5000, "x-widget": "multiline",
                  "description": "Leave a blank line between paragraphs. Fields are written as {{customer.name}}." },
                "buttonLabel": { "type": "string", "title": "Button label", "x-showWhen": { "field": "source", "equals": "typed" }, "maxLength": 80, "x-widget": "pattern" },
                "buttonUrl": { "type": "string", "title": "Button link", "x-showWhen": { "field": "source", "equals": "typed" }, "maxLength": 500, "x-widget": "pattern",
                  "description": "A full http, https or mailto address. The button shows only when both the label and the link are set." },
                "footer": { "type": "string", "title": "Footer", "x-showWhen": { "field": "source", "equals": "typed" }, "maxLength": 1000, "x-widget": "multiline" },
                "fileName": { "type": "string", "title": "Output filename pattern", "minLength": 1, "maxLength": 200, "x-widget": "pattern" },
                "darkMode": { "type": "boolean", "title": "Support dark mode", "x-showWhen": { "field": "source", "equals": "typed" },
                  "description": "Adds dark colours for mail apps that use them." } },
              "required": ["fileName"] }
            """,
            """{ "source": "typed", "templateId": "", "templateVersion": "latest-published", "layout": "invoice", "subject": "Invoice {{invoice.number}}", "preheader": "", "body": "Dear {{customer.name}},\n\nYour invoice {{invoice.number}} is ready.", "buttonLabel": "", "buttonUrl": "", "footer": "", "fileName": "{{invoice.number}}.html", "darkMode": true }"""),

        Node(GenerateExcel, "Generate Excel", "doc",
            "Makes a new Excel workbook (.xlsx) from a list in the run's data (ADR 0065): one row per item, one column per line of 'Columns', a bold header row. Or fills a workbook an administrator designed in Excel, with its logo, formats, charts and sheets (ADR 0078). The workbook becomes the run's document, so Folder output, Upload to SFTP, Send email and Archive take it. Put it after the step that fetches the list (Query database, Fetch from API, Parse to a list of rows).",
            [In], [new PortDto(Executions.GenerateExcelStep.Success, "Success", true), new PortDto(Executions.GenerateExcelStep.Failed, "Failed", false)],
            $$$"""
            { "type": "object",
              "properties": {
                "source": { "type": "string", "title": "Make the workbook from", "enum": ["columns", "template"], "x-enumLabels": ["A list with columns", "An Excel template"], "default": "columns" },
                "template": { "type": "string", "title": "Excel template", "maxLength": 48, "pattern": "^[a-z][a-z0-9-]{0,47}$", "x-widget": "excel-template", "x-showWhen": { "field": "source", "equals": "template" },
                  "description": "Templates are kept by administrators in Configuration, Excel templates. Their cells say which fields of the data they show." },
                "list": { "type": "string", "title": "List in the data", "minLength": 1, "maxLength": 200, "x-widget": "mono", "x-showWhen": { "field": "source", "equals": "columns" },
                  "description": "The data path of the list, such as rows or account.entries. Each item must be an object with fields." },
                "columns": { "type": "string", "title": "Columns (one per line)", "minLength": 1, "maxLength": 4000, "x-widget": "multiline", "x-showWhen": { "field": "source", "equals": "columns" },
                  "description": "Header = field in each item, such as 'Customer = name' or 'Amount = amount | number'. A type after | makes the cell text, number or date (yyyy-mm-dd); without one the value keeps the kind it has in the data. Up to 50 columns." },
                "sheetName": { "type": "string", "title": "Sheet name", "maxLength": 31, "x-showWhen": { "field": "source", "equals": "columns" },
                  "description": "Up to 31 characters, none of [ ] : * ? / \\. Empty uses 'Data'." },
                "fileName": { "type": "string", "title": "Output filename pattern", "minLength": 1, "maxLength": 200, "x-widget": "pattern",
                  "description": "Use fields such as {{customer.id}}-statement.xlsx." } },
              "required": ["fileName"] }
            """,
            """{ "source": "columns", "template": "", "list": "rows", "columns": "Name = name\nAmount = amount | number", "sheetName": "Data", "fileName": "report.xlsx" }"""),

        Node(GenerateXml, "Generate XML", "doc",
            "Makes an XML file of your own design from the run's data (ADR 0073), such as a payment, statement or import file. An element with v:each=\"payments\" is repeated for each item of the list, one with v:if=\"field\" is left out when the field is empty; declare xmlns:v=\"urn:verso:xml-template\" on the root. The file becomes the run's document, so Folder output, Upload to SFTP, Send email, Deliver via API and Archive take it. With a schema (XSD) the file is checked before it is stored.",
            [In], [new PortDto(Executions.GenerateXmlStep.Success, "Success", true), new PortDto(Executions.GenerateXmlStep.Failed, "Failed", false)],
            $$$"""
            { "type": "object",
              "properties": {
                "xml": { "type": "string", "title": "XML template", "minLength": 1, "maxLength": {{{Executions.GenerateXmlStep.MaxTemplateLength}}}, "x-widget": "multiline",
                  "description": "The whole XML document, with fields such as {{invoice.number}} in text and attribute values only; values are encoded for XML and a missing value stops the step. v:each=\"list\" repeats an element per item (v:as=\"p\" names the item, read as {{p.amount}}; nested up to {{{Executions.XmlDocumentTemplate.MaxNesting}}} deep), v:if=\"field\" keeps it only when the field has a value. Values Verso fills in: {{{string.Join(", ", Executions.XmlDocumentTemplate.ReservedNames)}}} (the item's number, inside v:each). UTF-8 only." },
                "fileName": { "type": "string", "title": "Output filename pattern", "maxLength": 200, "x-widget": "pattern",
                  "description": "Use fields such as {{batch.id}}-payments.xml. Empty gives document.xml." },
                "indent": { "type": "boolean", "title": "Indent the file", "default": true,
                  "description": "Writes one element per line, indented. Off writes no space between elements." },
                "schema": { "type": "string", "title": "Schema (XSD, optional)", "maxLength": {{{Executions.GenerateXmlStep.MaxSchemaLength}}}, "x-widget": "multiline",
                  "description": "Paste one self-contained XSD (no xs:include or xs:import of another file). The file is checked against it before it is stored; a file that doesn't match takes the Failed output." } },
              "required": ["xml"] }
            """,
            """{ "xml": "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<Payments xmlns:v=\"urn:verso:xml-template\">\n  <Batch>{{batch.id}}</Batch>\n  <Payment v:each=\"payments\" v:as=\"p\">\n    <Number>{{verso.position}}</Number>\n    <Reference>{{p.reference}}</Reference>\n    <Amount currency=\"{{p.currency}}\">{{p.amount}}</Amount>\n  </Payment>\n</Payments>", "fileName": "{{batch.id}}-payments.xml", "indent": true, "schema": "" }"""),

        Node(GenerateCsv, "Generate CSV", "doc",
            "Makes a CSV file from a list in the run's data (ADR 0075): one row per item, one column per line of 'Columns' (the same lines as Generate Excel), in the separator, decimal mark, date form and encoding the receiver needs. The file becomes the run's document, so Folder output, Upload to SFTP, Send email, Deliver via API and Archive take it. Put it after the step that fetches the list (Query database, Fetch from API, Parse to a list of rows).",
            [In], [new PortDto(Executions.GenerateCsvStep.Success, "Success", true), new PortDto(Executions.GenerateCsvStep.Failed, "Failed", false)],
            $$$"""
            { "type": "object",
              "properties": {
                "list": { "type": "string", "title": "List in the data", "minLength": 1, "maxLength": 200, "x-widget": "mono",
                  "description": "The data path of the list, such as rows or account.entries. Each item must be an object with fields." },
                "columns": { "type": "string", "title": "Columns (one per line)", "minLength": 1, "maxLength": 4000, "x-widget": "multiline",
                  "description": "Header = field in each item, such as 'Customer = name' or 'Amount = amount | number'. A type after | makes the field text, a number or a date (read as yyyy-mm-dd, written in the date form below); without one the value is written as it is in the data. Numbers keep their own digits. An empty or missing value gives an empty field. Up to 50 columns." },
                "header": { "type": "boolean", "title": "Header row", "default": true,
                  "description": "Writes the column headers as the first row." },
                "separator": { "type": "string", "title": "Separator", "enum": {{{JsonSerializer.Serialize(Executions.GenerateCsvStep.Separators.Keys)}}}, "x-enumLabels": {{{JsonSerializer.Serialize(Executions.GenerateCsvStep.Separators.Values)}}}, "default": "," },
                "decimal": { "type": "string", "title": "Decimal mark", "enum": {{{JsonSerializer.Serialize(Executions.GenerateCsvStep.Decimals.Keys)}}}, "x-enumLabels": {{{JsonSerializer.Serialize(Executions.GenerateCsvStep.Decimals.Values)}}}, "default": ".",
                  "description": "A comma needs a separator other than a comma." },
                "dateFormat": { "type": "string", "title": "Date form", "enum": {{{JsonSerializer.Serialize(Executions.GenerateCsvStep.DateFormats.Keys)}}}, "default": "{{{Executions.GenerateCsvStep.DefaultDateFormat}}}",
                  "description": "For date columns. A value with a time adds it as HH:mm or HH:mm:ss, as it was given." },
                "quote": { "type": "string", "title": "Quote fields", "enum": {{{JsonSerializer.Serialize(Executions.GenerateCsvStep.Quotes.Keys)}}}, "x-enumLabels": {{{JsonSerializer.Serialize(Executions.GenerateCsvStep.Quotes.Values)}}}, "default": "{{{Executions.GenerateCsvStep.QuoteNeeded}}}",
                  "description": "Only when needed quotes a field that holds the separator, a quote or a line break (RFC 4180); quotes inside are doubled." },
                "lineEnd": { "type": "string", "title": "Line ends", "enum": {{{JsonSerializer.Serialize(Executions.GenerateCsvStep.LineEnds.Keys)}}}, "x-enumLabels": {{{JsonSerializer.Serialize(Executions.GenerateCsvStep.LineEnds.Values)}}}, "default": "{{{Executions.GenerateCsvStep.LineEndCrlf}}}" },
                "encoding": { "type": "string", "title": "Encoding", "enum": {{{JsonSerializer.Serialize(Executions.GenerateCsvStep.Encodings.Keys)}}}, "x-enumLabels": {{{JsonSerializer.Serialize(Executions.GenerateCsvStep.Encodings.Values)}}}, "default": "{{{Executions.GenerateCsvStep.EncodingUtf8}}}",
                  "description": "Excel shows Greek letters in a UTF-8 file only with the byte-order mark. A character the encoding can't hold stops the step; it is never replaced." },
                "formulas": { "type": "string", "title": "Values that look like formulas", "enum": {{{JsonSerializer.Serialize(Executions.GenerateCsvStep.FormulaOptions.Keys)}}}, "x-enumLabels": {{{JsonSerializer.Serialize(Executions.GenerateCsvStep.FormulaOptions.Values)}}}, "default": "{{{Executions.GenerateCsvStep.FormulasKeep}}}",
                  "description": "A spreadsheet runs a field starting with = + - or @ as a formula. Keep writes the data exactly (for files a system reads); Neutralise puts ' before such text (for files people open). Numbers are never changed." },
                "fileName": { "type": "string", "title": "Output filename pattern", "maxLength": 200, "x-widget": "pattern",
                  "description": "Use fields such as {{batch.id}}-payments.csv. Empty gives document.csv." } },
              "required": ["list", "columns"] }
            """,
            """{ "list": "rows", "columns": "Name = name\nAmount = amount | number", "header": true, "separator": ",", "decimal": ".", "dateFormat": "yyyy-mm-dd", "quote": "needed", "lineEnd": "crlf", "encoding": "utf-8", "formulas": "keep", "fileName": "export.csv" }"""),

        Node(GenerateText, "Generate text", "doc",
            "Makes a plain text file from a template of your own (ADR 0076): a report, a print or mailing file, or a fixed-width file for a legacy system. Lines between {{#each payments as p}} and {{/each}} repeat for each item; lines between {{#if field}} and {{/if}} are written only when the field has a value. Filters such as {{p.amount | implied:2 | zeros:12}} or {{p.name | left:30}} place values at a fixed width. The file becomes the run's document, so Folder output, Upload to SFTP, Send email, Deliver via API and Archive take it.",
            [In], [new PortDto(Executions.GenerateTextStep.Success, "Success", true), new PortDto(Executions.GenerateTextStep.Failed, "Failed", false)],
            $$$"""
            { "type": "object",
              "properties": {
                "text": { "type": "string", "title": "Text template", "minLength": 1, "maxLength": {{{Executions.GenerateTextStep.MaxTemplateLength}}}, "x-widget": "multiline",
                  "description": "The file as it should look, with fields such as {{invoice.number}}. Block lines, each alone on its line and never written: {{#each list as p}} … {{/each}} (nested up to {{{Executions.TextDocumentTemplate.MaxNesting}}} deep), {{#if field}} … {{else}} … {{/if}}. Filters after |: {{{string.Join(", ", Verso.Rendering.Binding.Filters.Names)}}} (in the workflow's format set), and {{{string.Join(", ", Executions.TextDocumentTemplate.FixedFilters)}}} (FORM is one of {{{string.Join(", ", Executions.TextDocumentTemplate.DateForms.Keys)}}}; decimals and implied never round). Values Verso fills in: {{{string.Join(", ", Executions.TextDocumentTemplate.ReservedNames)}}} (the item's number, inside each). A value with a line break stops the step." },
                "lineEnd": { "type": "string", "title": "Line ends", "enum": {{{JsonSerializer.Serialize(Executions.GenerateTextStep.LineEnds.Keys)}}}, "x-enumLabels": {{{JsonSerializer.Serialize(Executions.GenerateTextStep.LineEnds.Values)}}}, "default": "{{{Executions.GenerateTextStep.LineEndCrlf}}}" },
                "recordLength": { "type": "string", "title": "Record length (optional)", "maxLength": 4, "pattern": "^([1-9][0-9]{0,3})?$", "x-widget": "mono",
                  "description": "For a fixed-width file: every line must be exactly this many characters, or the step stops. Needed when there are no line ends." },
                "encoding": { "type": "string", "title": "Encoding", "enum": {{{JsonSerializer.Serialize(Executions.GenerateTextStep.Encodings.Keys)}}}, "x-enumLabels": {{{JsonSerializer.Serialize(Executions.GenerateTextStep.Encodings.Values)}}}, "default": "{{{Executions.GenerateTextStep.EncodingUtf8}}}",
                  "description": "A character the encoding can't hold stops the step; it is never replaced." },
                "overflow": { "type": "string", "title": "A value longer than its width", "enum": {{{JsonSerializer.Serialize(Executions.GenerateTextStep.Overflows.Keys)}}}, "x-enumLabels": {{{JsonSerializer.Serialize(Executions.GenerateTextStep.Overflows.Values)}}}, "default": "{{{Executions.GenerateTextStep.OverflowRefuse}}}" },
                "fileName": { "type": "string", "title": "Output filename pattern", "maxLength": 200, "x-widget": "pattern",
                  "description": "Use fields such as {{batch.id}}-payments.txt. It ends in {{{string.Join(", ", Executions.GenerateTextStep.Extensions)}}} (.txt when it has none of them). Empty gives document.txt." } },
              "required": ["text"] }
            """,
            """{ "text": "PAYMENTS {{batch.id}}\n{{#each payments as p}}\n{{verso.position | zeros:4}} {{p.reference | left:16}} {{p.amount | decimals:2 | right:12}}\n{{/each}}\nTOTAL {{payments | count}} {{payments | sum:amount | decimals:2}}", "lineEnd": "crlf", "recordLength": "", "encoding": "utf-8", "overflow": "refuse", "fileName": "{{batch.id}}-payments.txt" }"""),

        Node(GenerateJson, "Generate JSON", "doc",
            "Makes a JSON file from the run's data (ADR 0074): a template of your own, or the data at a path as it is. In a template, { \"v:each\": \"payments\", \"v:as\": \"p\", \"v:item\": { … } } inside [ ] repeats the item for each element of the list, and { \"v:if\": \"field\", \"v:value\": … } leaves a value out when the field is empty. The file becomes the run's document, so Folder output, Upload to SFTP, Send email, Deliver via API and Archive take it. With a JSON Schema the file is checked before it is stored.",
            [In], [new PortDto(Executions.GenerateJsonStep.Success, "Success", true), new PortDto(Executions.GenerateJsonStep.Failed, "Failed", false)],
            $$$"""
            { "type": "object",
              "properties": {
                "mode": { "type": "string", "title": "Write", "enum": {{{JsonSerializer.Serialize(Executions.GenerateJsonStep.Modes.Keys)}}}, "x-enumLabels": {{{JsonSerializer.Serialize(Executions.GenerateJsonStep.Modes.Values)}}}, "default": "{{{Executions.GenerateJsonStep.ModeTemplate}}}",
                  "description": "A template of my own: you type the file. The data as it is: the run's data at a path, with Verso's own field names (reshape it first with Transform data)." },
                "json": { "type": "string", "title": "JSON template", "maxLength": {{{Executions.GenerateJsonStep.MaxTemplateLength}}}, "x-widget": "multiline", "x-showWhen": { "field": "mode", "equals": "{{{Executions.GenerateJsonStep.ModeTemplate}}}" },
                  "description": "A JSON object or list. A field standing as a whole value, such as \"amount\": {{p.amount}}, is written as JSON (text in quotes, numbers exactly as in the data, a group or a list as its JSON, null as null); a field inside quotes, such as \"ref\": \"INV-{{p.ref}}\", is written as text. Fields can't be property names. Inside [ ], { \"v:each\": \"list\", \"v:as\": \"p\", \"v:item\": … } repeats the item per element (nested up to {{{Executions.JsonDocumentTemplate.MaxNesting}}} deep); { \"v:if\": \"field\", \"v:value\": … } is left out when the field is empty. Values Verso fills in: {{{string.Join(", ", Executions.JsonDocumentTemplate.ReservedNames)}}} (the item's number, inside v:each)." },
                "dataPath": { "type": "string", "title": "Data path", "maxLength": 200, "x-widget": "mono", "x-showWhen": { "field": "mode", "equals": "{{{Executions.GenerateJsonStep.ModeData}}}" },
                  "description": "Which part of the run's data to write, such as invoice or batch.payments. Leave empty for all of it." },
                "fileName": { "type": "string", "title": "Output filename pattern", "maxLength": 200, "x-widget": "pattern",
                  "description": "Use fields such as {{batch.id}}-payments.json. Empty gives document.json." },
                "indent": { "type": "boolean", "title": "Indent the file", "default": true,
                  "description": "Writes one value per line, indented by two spaces. Off writes no spaces at all." },
                "schema": { "type": "string", "title": "JSON Schema (optional)", "maxLength": {{{Executions.GenerateJsonStep.MaxSchemaLength}}}, "x-widget": "multiline",
                  "description": "Paste a JSON Schema. The file is checked against it before it is stored; a file that doesn't match takes the Failed output. Verso checks {{{string.Join(", ", Executions.JsonSchemaCheck.Keywords)}}} (formats {{{string.Join(", ", Executions.JsonSchemaCheck.CheckedFormats)}}}); any other keyword is refused, and $ref only points at #/$defs/… of the same schema." } } }
            """,
            """{ "mode": "template", "json": "{\n  \"batch\": \"{{batch.id}}\",\n  \"payments\": [\n    {\n      \"v:each\": \"payments\",\n      \"v:as\": \"p\",\n      \"v:item\": {\n        \"number\": {{verso.position}},\n        \"reference\": \"{{p.reference}}\",\n        \"amount\": {{p.amount}},\n        \"currency\": \"{{p.currency}}\"\n      }\n    }\n  ]\n}", "dataPath": "", "fileName": "{{batch.id}}-payments.json", "indent": true, "schema": "" }"""),

        Node(CombinePdfs, "Combine PDFs", "doc",
            "Joins the PDFs this run has already generated into one PDF, with optional bookmarks. Documents made by Generate PDF steps earlier on the path (and, in a For each loop, for the same item) are used.",
            [In], [new PortDto("success", "Success", true), new PortDto("failed", "Failed", false)],
            $$$"""
            { "type": "object",
              "properties": {
                "order": { "type": "string", "title": "Page order", "enum": {{{JsonSerializer.Serialize(CombineOrders.Keys)}}}, "x-enumLabels": {{{JsonSerializer.Serialize(CombineOrders.Values)}}} },
                "bookmarks": { "type": "boolean", "title": "Add bookmarks",
                  "description": "One bookmark per combined document, named after its file." },
                "fileName": { "type": "string", "title": "Output filename pattern", "minLength": 1, "maxLength": 200, "x-widget": "pattern",
                  "description": "Use fields such as {{invoice.number}}." } },
              "required": ["order", "bookmarks", "fileName"] }
            """,
            """{ "order": "generated", "bookmarks": true, "fileName": "{{invoice.number}}-pack.pdf" }"""),

        Node(ProtectPdf, "Protect PDF", "doc",
            "Locks the run's PDF with a password (AES-256); the locked copy is what later steps send or archive. Generated: Verso makes a password for each document and puts it in the data as {{protection.password}} for a Send SMS or a second Send email (SMS is safer: anyone who can read the mailbox gets both emails). From the data: a value the customer already knows, such as a date of birth. Print and copy restrictions are honoured by most PDF readers but can't be enforced.",
            [In], [new PortDto(Executions.ProtectPdfStep.Success, "Success", true), new PortDto(Executions.ProtectPdfStep.Failed, "Failed", false)],
            $$$"""
            { "type": "object",
              "properties": {
                "password": { "type": "string", "title": "Password", "enum": {{{JsonSerializer.Serialize(PdfPasswordModes.Keys)}}}, "x-enumLabels": {{{JsonSerializer.Serialize(PdfPasswordModes.Values)}}} },
                "length": { "type": "integer", "title": "Password length", "minimum": 8, "maximum": 32, "x-showWhen": { "field": "password", "equals": "generated" } },
                "passwordTemplate": { "type": "string", "title": "Password from the data", "maxLength": 200, "x-widget": "pattern", "x-showWhen": { "field": "password", "equals": "data" },
                  "description": "Build it from fields, such as {{customer.birthDate}}. It must hold at least one field; the result is 4 to 128 characters." },
                "resultName": { "type": "string", "title": "Result name", "pattern": "^[A-Za-z][A-Za-z0-9_]{0,63}$", "x-showWhen": { "field": "password", "equals": "generated" },
                  "description": "The generated password is put in the data as {{protection.password}} (with this name instead of 'protection'). Use it in a Send SMS or a second Send email, never in the email that carries the document." },
                "allowPrint": { "type": "boolean", "title": "Allow printing" },
                "allowCopy": { "type": "boolean", "title": "Allow copying text" },
                "fileName": { "type": "string", "title": "Output filename pattern (optional)", "maxLength": 200, "x-widget": "pattern",
                  "description": "Leave empty to keep the document's own file name." } },
              "required": ["password"] }
            """,
            """{ "password": "generated", "length": 12, "resultName": "protection", "allowPrint": true, "allowCopy": false, "fileName": "" }"""),

        Node(SealPdf, "Seal PDF", "doc",
            "Seals the run's PDF with a certificate of the bank (ADR 0085), so a PDF reader can show who issued it and whether it changed; the sealed copy is what later steps send or archive. An administrator sets up the seal and lists the workflows that may use it. The seal is not visible on the page. Seal last: locking, combining or changing a sealed PDF breaks the seal, and a document someone already signed can't be sealed.",
            [In], [new PortDto(Executions.SealPdfStep.Success, "Success", true)],
            $$"""
            { "type": "object",
              "properties": {
                "seal": { "type": "string", "title": "Seal", "minLength": 2, "maxLength": 64, "pattern": "{{Escape(Executions.FolderOutputStep.LocationKeyPattern)}}", "x-widget": "mono",
                  "description": "The seal's key as the administrator configured it (Sealing:Seals), such as bank. Lower-case letters, digits and hyphens." },
                "reason": { "type": "string", "title": "Reason (optional)", "maxLength": {{Executions.SealPdfStep.MaxReasonLength}},
                  "description": "Fixed text shown in the signature's details, such as Issued by the bank." },
                "fileName": { "type": "string", "title": "Output filename pattern (optional)", "maxLength": 200, "x-widget": "pattern",
                  "description": "Leave empty to keep the document's own file name." } },
              "required": ["seal"] }
            """,
            """{ "seal": "", "reason": "", "fileName": "" }"""),

        Node(AssemblePack, "Assemble document pack", "doc",
            "Puts the documents this run made into one ZIP package or combined PDF. For real (ADR 0035): the documents generated earlier in this run (also on another branch, and earlier packs or combined PDFs), in the order they were made, plus the file the run started with when asked; the pack becomes the document the next steps archive or send. Simulated: the file names are examples, nothing is assembled and no file is made, so the step takes the 'Success' path and its result says so.",
            [In], [new PortDto("success", "Success", true), new PortDto("failed", "Failed", false)],
            $$$"""
            { "type": "object",
              "properties": {
                "mode": { "type": "string", "title": "Assemble", "enum": {{{JsonSerializer.Serialize(PackModes.Keys)}}}, "x-enumLabels": {{{JsonSerializer.Serialize(PackModes.Values)}}}, "default": "{{{Executions.AssemblePackStep.ModeSimulated}}}",
                  "description": "For real makes the file. No document to pack, more than 20 files or more than 50 MB takes Failed, which ends the run as Rejected when not connected." },
                "name": { "type": "string", "title": "Pack name", "minLength": 1, "maxLength": 100 },
                "files": { "type": "string", "title": "Files in order (one per line)", "minLength": 1, "maxLength": 2000, "x-widget": "multiline",
                  "x-showWhen": { "field": "mode", "equals": "{{{Executions.AssemblePackStep.ModeSimulated}}}" },
                  "description": "Plain file names, such as agreement.pdf; up to 20. They are examples: a simulated step assembles nothing." },
                "received": { "type": "boolean", "title": "Include the run's received file",
                  "x-showWhen": { "field": "mode", "equals": "{{{Executions.AssemblePackStep.ModeReal}}}" },
                  "description": "Adds the file the run started with after the generated documents: the File upload's file, or every accepted Email inbox attachment." },
                "scope": { "type": "string", "title": "Documents to pack", "enum": {{{JsonSerializer.Serialize(PackScopes.Keys)}}}, "x-enumLabels": {{{JsonSerializer.Serialize(PackScopes.Values)}}}, "default": "{{{Executions.AssemblePackStep.ScopeItem}}}",
                  "x-showWhen": { "field": "mode", "equals": "{{{Executions.AssemblePackStep.ModeReal}}}" },
                  "description": "Every document of the run gathers what all items of a For each made: connect this step to the For each's 'After all items' output, up to 200 files." },
                "format": { "type": "string", "title": "Output format", "enum": {{{JsonSerializer.Serialize(PackFormats.Keys)}}}, "x-enumLabels": {{{JsonSerializer.Serialize(PackFormats.Values)}}},
                  "description": "ZIP holds every file as it is. Combined PDF joins the PDFs only, one bookmark each; other files are left out." },
                "filename": { "type": "string", "title": "Output file name", "minLength": 1, "maxLength": 200, "x-widget": "pattern",
                  "description": "Ends in .zip for a ZIP package and .pdf for a combined PDF. Use fields such as {{invoice.number}}-pack.zip." } },
              "required": ["name", "format", "filename"] }
            """,
            """{ "mode": "real", "name": "Agreement pack", "received": false, "format": "zip", "filename": "{{invoice.number}}-pack.zip" }"""),

        Node(SendEmail, "Send email", "output",
            "Emails a message to the recipients through the bank's SMTP relay (set up by the administrator, ADR 0006), optionally with the generated document attached. A generated HTML email becomes the message body.",
            [In], [new PortDto("sent", "Sent", true), new PortDto("failed", "Failed", false)],
            $$$"""
            { "type": "object",
              "properties": {
                "to": { "type": "string", "title": "To", "minLength": 1, "maxLength": 500, "x-widget": "pattern",
                  "description": "Up to 10 addresses separated by commas, or a field such as {{customer.email}}. The administrator may limit which domains can receive mail." },
                "subjectFrom": { "type": "string", "title": "Subject from", "enum": ["step", "html-email"], "x-enumLabels": ["This step", "The HTML email"], "default": "step",
                  "description": "The HTML email's own subject can be used when an HTML email is the message." },
                "subject": { "type": "string", "title": "Subject", "minLength": 1, "maxLength": 200, "x-widget": "pattern", "x-showWhen": { "field": "subjectFrom", "equals": "step" },
                  "description": "One line. Use fields such as {{invoice.number}}." },
                "body": { "type": "string", "title": "Message", "maxLength": 5000, "x-widget": "multiline",
                  "description": "Plain text; fields are written as {{customer.name}}. When an HTML email is the message this is its plain-text alternative." },
                "attach": { "type": "string", "title": "Attach", "enum": {{{JsonSerializer.Serialize(EmailAttach.Keys)}}}, "x-enumLabels": {{{JsonSerializer.Serialize(EmailAttach.Values)}}},
                  "description": "The document made by the Generate step before this one (up to 10 MB). To send a designed message with a file, make both before this step (Generate PDF and Generate HTML email, in any order) and choose the HTML email with the document attached." },
                "relay": { "type": "string", "title": "Email connection", "maxLength": 64, "pattern": "^$|{{{Escape(Executions.EmailRelays.KeyPattern)}}}", "x-widget": "email-relay",
                  "description": "Which email connection sends the message. Connections are created once in Configuration, Connections (authentication SMTP credentials). Default uses the relay the administrator set up for the Worker." } },
              "required": ["to", "attach"] }
            """,
            """{ "to": "{{customer.email}}", "subjectFrom": "step", "subject": "Invoice {{invoice.number}}", "body": "Dear {{customer.name}},\n\nPlease find your invoice {{invoice.number}} attached.", "attach": "document" }"""),

        Node(PrintQueue, "Print queue", "output",
            "Sends the generated PDF for printing and posting: the Worker writes it, with a small job file, into the spool folder of a print queue the administrator set up (ADR 0007). Nothing is sent to a printer directly; Print document does that.",
            [In], [new PortDto("queued", "Queued", true)],
            $$"""
            { "type": "object",
              "properties": {
                "queue": { "type": "string", "title": "Print queue", "minLength": 2, "maxLength": 64, "pattern": "{{Escape(Executions.PrintQueues.KeyPattern)}}", "x-widget": "mono",
                  "description": "The queue's key as the administrator configured it (Print:Queues), such as cyprus-print-nightly. Lower-case letters, digits and hyphens." },
                "envelope": { "type": "string", "title": "Envelope", "enum": {{JsonSerializer.Serialize(Executions.PrintQueues.Envelopes.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.PrintQueues.Envelopes.Values)}} },
                "duplex": { "type": "boolean", "title": "Print double-sided" } },
              "required": ["queue", "envelope"] }
            """,
            $$"""{ "queue": "", "envelope": "{{Executions.PrintQueues.DefaultEnvelope}}", "duplex": true }"""),

        Node(PrintDocument, "Print document", "output",
            "Prints the generated PDF on a network printer (IPP over TLS), through a printer connection an administrator created and allowed printing for (ADR 0084). The job is sent once and never again automatically. The printer must accept PDF.",
            [In], [new PortDto(Executions.PrintDocumentStep.Success, "Success", true), new PortDto(Executions.PrintDocumentStep.Failed, "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "Printer", "minLength": 1, "maxLength": 64, "pattern": "{{Escape(Printing.PrinterRules.KeyPattern)}}", "x-widget": "printer-connection",
                  "description": "Which printer to use. Printers are added once in Configuration, Connections (authentication Printer (IPP))." },
                "copies": { "type": "integer", "title": "Copies", "minimum": 1, "maximum": {{Executions.PrintDocumentStep.MaxCopies}}, "default": 1 },
                "sides": { "type": "string", "title": "Sides", "enum": {{JsonSerializer.Serialize(Executions.PrintDocumentStep.Sides.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.PrintDocumentStep.Sides.Values)}}, "default": "{{Executions.PrintDocumentStep.LongEdge}}" },
                "paper": { "type": "string", "title": "Paper", "enum": {{JsonSerializer.Serialize(Executions.PrintDocumentStep.Papers.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.PrintDocumentStep.Papers.Values)}}, "default": "{{Executions.PrintDocumentStep.PrinterDefault}}" },
                "tray": { "type": "string", "title": "Tray (optional)", "maxLength": {{Executions.PrintDocumentStep.MaxTrayLength}}, "pattern": "{{Escape(Executions.PrintDocumentStep.TrayPattern)}}", "x-widget": "printer-tray",
                  "description": "The tray by the printer's own name, such as tray-2. Leave empty to let the printer choose." },
                "color": { "type": "string", "title": "Colour", "enum": {{JsonSerializer.Serialize(Executions.PrintDocumentStep.Colors.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.PrintDocumentStep.Colors.Values)}}, "default": "{{Executions.PrintDocumentStep.PrinterDefault}}" },
                "waitFor": { "type": "string", "title": "The step is done when", "enum": {{JsonSerializer.Serialize(Executions.PrintDocumentStep.Waits.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.PrintDocumentStep.Waits.Values)}}, "default": "{{Executions.PrintDocumentStep.WaitAccepted}}",
                  "description": "Finished: the run waits until the printer reports the end of the job, and takes Failed when it was cancelled, given up or not finished in time." },
                "giveUpAfterHours": { "type": "integer", "title": "Stop waiting after (hours)", "minimum": 1, "maximum": {{Executions.PrintDocumentStep.MaxHours}}, "default": {{Executions.PrintDocumentStep.DefaultHours}}, "x-showWhen": { "field": "waitFor", "equals": "{{Executions.PrintDocumentStep.WaitCompleted}}" },
                  "description": "Verso does not cancel the job at the printer." } },
              "required": ["connection"] }
            """,
            """{ "connection": "", "copies": 1, "sides": "long-edge", "paper": "printer-default", "tray": "", "color": "printer-default", "waitFor": "accepted", "giveUpAfterHours": 24 }"""),

        Node(FolderOutput, "Folder output", "output",
            "Saves the generated document (PDF, Word or HTML email) as a file in a folder on the Verso server or a share it can reach, one an administrator set up (ADR 0059). The file is written under a temporary name and renamed when complete; once renamed it is never saved again automatically. Put it after the step that makes the PDF.",
            [In], [new PortDto(Executions.FolderOutputStep.Saved, "Saved", true), new PortDto(Executions.FolderOutputStep.Failed, "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "location": { "type": "string", "title": "Folder location", "minLength": 2, "maxLength": 64, "pattern": "{{Escape(Executions.FolderOutputStep.LocationKeyPattern)}}", "x-widget": "mono",
                  "description": "The location's key as the administrator configured it (FileOutput:Locations), such as customer-letters. Lower-case letters, digits and hyphens. You never type a path." },
                "folder": { "type": "string", "title": "Sub-folder (optional)", "maxLength": 300, "x-widget": "mono",
                  "description": "A folder inside the location, such as invoices/2026. It must already exist: Verso never creates folders. Leave empty to save in the location itself." },
                "fileName": { "type": "string", "title": "File name (optional)", "maxLength": {{Executions.UploadSftpStep.MaxFileNameTemplateLength}}, "x-widget": "pattern",
                  "description": "Use fields such as INV-{{FileNameExample}}.pdf. Letters, digits, spaces, '.', '-' and '_' only. Leave empty to use the document's own file name." },
                "ifExists": { "type": "string", "title": "If the file is already there", "enum": {{JsonSerializer.Serialize(Executions.UploadSftpStep.IfExists.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.UploadSftpStep.IfExists.Values)}}, "default": "{{Executions.UploadSftpStep.IfExistsFail}}",
                  "description": "Fail takes the Failed output (the run ends Rejected when it isn't connected) and leaves the old file as it is." } },
              "required": ["location"] }
            """,
            """{ "location": "", "folder": "", "fileName": "", "ifExists": "fail" }"""),

        Node(AppendExcel, "Add rows to Excel", "output",
            "Adds rows from a list in the run's data below the last row of an existing Excel workbook (.xlsx), or creates the workbook when it isn't there (ADR 0065). The file is in a folder on the Verso server or a share it can reach, one an administrator set up. It is rewritten under a temporary name and renamed when complete; once renamed it is never changed again automatically. Everything else in the file is kept, but a table (Format as Table) isn't stretched and no formula is calculated. Close the file in Excel first: a file someone has open can't be replaced.",
            [In], [new PortDto(Executions.AppendExcelStep.Saved, "Saved", true), new PortDto(Executions.AppendExcelStep.Failed, "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "location": { "type": "string", "title": "Folder location", "minLength": 2, "maxLength": 64, "pattern": "{{Escape(Executions.FolderOutputStep.LocationKeyPattern)}}", "x-widget": "mono",
                  "description": "The location's key as the administrator configured it (FileOutput:Locations), such as ledgers. Lower-case letters, digits and hyphens. You never type a path." },
                "folder": { "type": "string", "title": "Sub-folder (optional)", "maxLength": 300, "x-widget": "mono",
                  "description": "A folder inside the location, such as ledgers/2026. It must already exist: Verso never creates folders." },
                "fileName": { "type": "string", "title": "Workbook file name", "minLength": 5, "maxLength": {{Executions.UploadSftpStep.MaxFileNameTemplateLength}}, "x-widget": "pattern",
                  "description": "Must end in .xlsx, such as ledger.xlsx or account-{{FileNameExample}}.xlsx. Letters, digits, spaces, '.', '-' and '_' only." },
                "ifMissing": { "type": "string", "title": "If the file isn't there", "enum": {{JsonSerializer.Serialize(Executions.AppendExcelStep.IfMissing.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.AppendExcelStep.IfMissing.Values)}}, "default": "{{Executions.AppendExcelStep.IfMissingCreate}}",
                  "description": "Create makes a new workbook with a header row. Fail ends the run Failed, so someone can put the file in place and retry." },
                "list": { "type": "string", "title": "List in the data", "minLength": 1, "maxLength": 200, "x-widget": "mono",
                  "description": "The data path of the list, such as rows or account.entries. Each item must be an object with fields. Nothing is added when the list is empty." },
                "columns": { "type": "string", "title": "Columns (one per line)", "minLength": 1, "maxLength": 4000, "x-widget": "multiline",
                  "description": "Header = field in each item, such as 'Customer = name' or 'Amount = amount | number'. Values go into columns A, B, C... in this order, whatever the file's headers say. The headers are written only when the file is created or its sheet is empty." },
                "sheetName": { "type": "string", "title": "Sheet name (new file)", "maxLength": 31,
                  "description": "The sheet of a file that is created. An existing file's first visible sheet is used. Empty uses 'Data'." } },
              "required": ["location", "fileName", "list", "columns"] }
            """,
            """{ "location": "", "folder": "", "fileName": "ledger.xlsx", "ifMissing": "create", "list": "rows", "columns": "Name = name\nAmount = amount | number", "sheetName": "Data" }"""),

        Node(UploadSftp, "Upload to SFTP", "output",
            "Puts the generated document in a folder on an SFTP server, through an SFTP connection an administrator created and allowed uploads for (ADR 0040). The file is written under a temporary name and renamed when complete; once renamed it is never uploaded again automatically. With 'None (simulated)' nothing connects to a server and the step uploads nothing.",
            [In], [new PortDto(Executions.UploadSftpStep.Success, "Success", true), new PortDto(Executions.UploadSftpStep.Failed, "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "SFTP connection", "maxLength": 64, "pattern": "{{Escape("^$|" + Sftp.SftpRules.KeyPattern)}}", "x-widget": "sftp-connection", "x-allow-none": true,
                  "description": "Which SFTP connection to upload through. Connections are created once in Configuration, Connections (authentication SFTP). None keeps the step simulated." },
                "host": { "type": "string", "title": "Host (simulated)", "maxLength": 253, "pattern": "{{Escape("^$|" + HostPattern)}}", "x-widget": "mono", "x-showWhen": { "field": "connection", "filled": false },
                  "description": "A host name such as sftp.example.com. No user name, password or URL. Nothing is uploaded." },
                "folder": { "type": "string", "title": "Folder", "minLength": 1, "maxLength": 300, "pattern": "{{Escape(FolderPattern)}}", "x-widget": "mono",
                  "description": "The folder on the server, starting with /, such as /in. It must already exist: Verso never creates folders." },
                "fileName": { "type": "string", "title": "File name (optional)", "maxLength": {{Executions.UploadSftpStep.MaxFileNameTemplateLength}}, "x-widget": "pattern", "x-showWhen": { "field": "connection", "filled": true },
                  "description": "Use fields such as INV-{{FileNameExample}}.pdf. Letters, digits, spaces, '.', '-' and '_' only. Leave empty to use the document's own file name." },
                "ifExists": { "type": "string", "title": "If the file is already there", "enum": {{JsonSerializer.Serialize(Executions.UploadSftpStep.IfExists.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.UploadSftpStep.IfExists.Values)}}, "default": "{{Executions.UploadSftpStep.IfExistsFail}}", "x-showWhen": { "field": "connection", "filled": true },
                  "description": "Fail takes the Failed output (the run ends Rejected when it isn't connected) and leaves the old file as it is." } },
              "required": ["folder"] }
            """,
            """{ "connection": "", "host": "", "folder": "/in", "fileName": "", "ifExists": "fail" }"""),

        Node(UploadFtps, "Upload to FTPS", "output",
            "Puts the generated document in a folder on an FTP server reached over TLS (FTPS; plain FTP is never used), through an FTPS connection an administrator created and allowed uploads for (ADR 0080). The file is written under a temporary name and renamed when complete; once renamed it is never uploaded again automatically.",
            [In], [new PortDto(Executions.UploadSftpStep.Success, "Success", true), new PortDto(Executions.UploadSftpStep.Failed, "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "FTPS connection", "minLength": 1, "maxLength": 64, "pattern": "{{Escape(Ftps.FtpsRules.KeyPattern)}}", "x-widget": "ftps-connection", "x-requires-uploads": true,
                  "description": "Which FTPS connection to upload through. Connections are created once in Configuration, Connections (authentication FTPS)." },
                "folder": { "type": "string", "title": "Folder", "minLength": 1, "maxLength": 300, "pattern": "{{Escape(FolderPattern)}}", "x-widget": "mono",
                  "description": "The folder on the server, starting with /, such as /in. It must already exist: Verso never creates folders." },
                "fileName": { "type": "string", "title": "File name (optional)", "maxLength": {{Executions.UploadSftpStep.MaxFileNameTemplateLength}}, "x-widget": "pattern",
                  "description": "Use fields such as INV-{{FileNameExample}}.pdf. Letters, digits, spaces, '.', '-' and '_' only. Leave empty to use the document's own file name." },
                "ifExists": { "type": "string", "title": "If the file is already there", "enum": {{JsonSerializer.Serialize(Executions.UploadSftpStep.IfExists.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.UploadSftpStep.IfExists.Values)}}, "default": "{{Executions.UploadSftpStep.IfExistsFail}}",
                  "description": "Fail takes the Failed output (the run ends Rejected when it isn't connected) and leaves the old file as it is." } },
              "required": ["connection", "folder"] }
            """,
            """{ "connection": "", "folder": "/in", "fileName": "", "ifExists": "fail" }"""),

        Node(WriteMetadata, "Write metadata file", "output",
            "Writes one file of your own design (a control or metadata file in XML, JSON, CSV or plain text) to an SFTP server or a local folder an administrator set up (ADR 0046). Put it after the step that sends the document, so a receiver that polls the folder sees the document first. The file is written under a temporary name and renamed when complete; once renamed it is never written again automatically. It contains the run data you put in it, exactly as it is.",
            [In], [new PortDto(Executions.MetadataFileStep.Written, "Written", true), new PortDto(Executions.MetadataFileStep.Failed, "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "target": { "type": "string", "title": "Write to", "enum": {{JsonSerializer.Serialize(Executions.MetadataFileStep.Targets.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.MetadataFileStep.Targets.Values)}}, "default": "{{Executions.MetadataFileStep.TargetSftp}}" },
                "connection": { "type": "string", "title": "SFTP connection", "maxLength": 64, "pattern": "{{Escape("^$|" + Sftp.SftpRules.KeyPattern)}}", "x-widget": "sftp-connection", "x-showWhen": { "field": "target", "equals": "{{Executions.MetadataFileStep.TargetSftp}}" },
                  "description": "Which SFTP connection to write through. It must allow workflows to upload (Configuration, Connections)." },
                "location": { "type": "string", "title": "Local location", "maxLength": 64, "pattern": "{{Escape("^$|" + Executions.MetadataFileStep.LocationKeyPattern)}}", "x-widget": "mono", "x-showWhen": { "field": "target", "equals": "{{Executions.MetadataFileStep.TargetFolder}}" },
                  "description": "The location's key as the administrator configured it (FileOutput:Locations), such as dms-inbox. Lower-case letters, digits and hyphens." },
                "folder": { "type": "string", "title": "Folder", "maxLength": 300, "x-widget": "mono",
                  "description": "SFTP: the folder on the server, starting with /, such as /in. Local folder: an optional sub-folder of the location, such as invoices/2026. It must already exist: Verso never creates folders." },
                "fileName": { "type": "string", "title": "File name (optional)", "maxLength": {{Executions.UploadSftpStep.MaxFileNameTemplateLength}}, "x-widget": "pattern",
                  "description": "Use fields such as {{FileNameExample}}.xml. Letters, digits, spaces, '.', '-' and '_' only, ending as the format says: .xml, .json, .csv, or for plain text {{string.Join(", ", Executions.MetadataFileStep.TextExtensions)}}. Leave empty to use the document's own file name with .xml, .json, .csv or .txt." },
                "ifExists": { "type": "string", "title": "If the file is already there", "enum": {{JsonSerializer.Serialize(Executions.UploadSftpStep.IfExists.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.UploadSftpStep.IfExists.Values)}}, "default": "{{Executions.UploadSftpStep.IfExistsFail}}",
                  "description": "Fail takes the Failed output (the run ends Rejected when it isn't connected) and leaves the old file as it is." },
                "format": { "type": "string", "title": "File format", "enum": {{JsonSerializer.Serialize(Executions.MetadataFileStep.Formats.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.MetadataFileStep.Formats.Values)}}, "default": "{{Executions.MetadataFileStep.FormatXml}}",
                  "description": "Every format is written as UTF-8. Values are written exactly as they are in the data (nothing is masked); a missing value stops the step. Values Verso fills in: {{string.Join(", ", Executions.MetadataFileStep.ReservedNames)}}." },
                "xml": { "type": "string", "title": "XML of the file", "maxLength": {{Executions.MetadataFileStep.MaxXmlTemplateLength}}, "x-widget": "multiline", "x-showWhen": { "field": "format", "equals": "{{Executions.MetadataFileStep.FormatXml}}" },
                  "description": "The whole XML document, with fields such as {{FileNameExample}} in text and attribute values only. Values are encoded for XML." },
                "json": { "type": "string", "title": "JSON of the file", "maxLength": {{Executions.MetadataFileStep.MaxTemplateLength}}, "x-widget": "multiline", "x-showWhen": { "field": "format", "equals": "{{Executions.MetadataFileStep.FormatJson}}" },
                  "description": "A JSON object or list. A field standing as a whole value, such as {{JsonValuePieceExample}}, is written as JSON: text in quotes, numbers and true/false as they are, a group of fields or a list as its JSON. A field inside quotes, such as {{JsonStringPieceExample}}, is escaped. Fields can't be property names." },
                "csv": { "type": "string", "title": "CSV rows of the file", "maxLength": {{Executions.MetadataFileStep.MaxTemplateLength}}, "x-widget": "multiline", "x-showWhen": { "field": "format", "equals": "{{Executions.MetadataFileStep.FormatCsv}}" },
                  "description": "Usually a header row and one row of fields. A field such as {{FileNameExample}} is a whole column (put in quotes when the value needs it) or sits inside a quoted column such as {{CsvQuotedPieceExample}}. Rows end in CR LF. Values are not changed: one starting with =, +, - or @ could be taken as a formula by a spreadsheet program." },
                "separator": { "type": "string", "title": "Separator", "enum": {{JsonSerializer.Serialize(Executions.MetadataFileStep.Separators.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.MetadataFileStep.Separators.Values)}}, "default": ",", "x-showWhen": { "field": "format", "equals": "{{Executions.MetadataFileStep.FormatCsv}}" } },
                "text": { "type": "string", "title": "Text of the file", "maxLength": {{Executions.MetadataFileStep.MaxTemplateLength}}, "x-widget": "multiline", "x-showWhen": { "field": "format", "equals": "{{Executions.MetadataFileStep.FormatText}}" },
                  "description": "Written exactly as typed, with fields such as {{FileNameExample}} replaced by their values. A value with a line break stops the step. Leave empty for an empty trigger file (such as a .ok file)." } },
              "required": ["target"] }
            """,
            $$"""{ "target": "sftp", "connection": "", "location": "", "folder": "/in", "fileName": "", "ifExists": "fail", "format": "xml", "xml": "{{MetadataXmlExample}}", "json": "{{MetadataJsonExample}}", "csv": "{{MetadataCsvExample}}", "separator": ",", "text": "{{MetadataTextExample}}" }"""),

        Node(DeliverApi, "Deliver via API", "output",
            "Sends the generated document, data as JSON, JSON of your own or a form upload to another system's API with one POST, PUT, PATCH or DELETE, through an API connection an administrator created and allowed workflows to send through (ADR 0041, ADR 0081). It is never retried automatically and never repeated on resume: when the outcome is unknown, check with the receiving system before running it again. With 'None (simulated)' nothing is sent.",
            [In], [new PortDto(Executions.DeliverApiStep.Delivered, "Delivered", true), new PortDto(Executions.DeliverApiStep.Failed, "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "API connection", "maxLength": 64, "pattern": "{{Escape("^$|" + Connections.DatabaseServers.KeyPattern)}}", "x-widget": "api-connection", "x-allow-none": true, "x-requires-sending": true,
                  "description": "Which API connection to send through. Connections are created once in Configuration, Connections (authentication HTTP API), and an administrator must switch 'Allow workflows to send' on. None keeps the step simulated." },
                "url": { "type": "string", "title": "Endpoint URL (simulated)", "maxLength": 300, "pattern": "{{Escape("^$|" + ApiUrlPattern)}}", "x-widget": "mono", "x-showWhen": { "field": "connection", "filled": false },
                  "description": "An https address such as https://api.partner.com/documents. No user name, password or query string. Nothing is sent." },
                "path": { "type": "string", "title": "Path", "maxLength": {{Executions.ApiPathTemplate.MaxLength}}, "x-widget": "mono", "x-showWhen": { "field": "connection", "filled": true },
                  "description": "The path after the connection's base address, starting with /, such as /documents. Put run data in with {{PathPieceExample}}, as in /customers/{{PathPieceExample}}/documents; values are URL-encoded." },
                "method": { "type": "string", "title": "Method", "enum": {{JsonSerializer.Serialize(Executions.DeliverApiStep.Methods.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.DeliverApiStep.Methods.Values)}}, "default": "{{Executions.DeliverApiStep.MethodPost}}", "x-showWhen": { "field": "connection", "filled": true },
                  "description": "POST adds something at the other system. PUT, PATCH and DELETE replace, change or remove it, and need the connection's 'Allow workflows to replace, change and delete' switch too." },
                "body": { "type": "string", "title": "What to send", "enum": {{JsonSerializer.Serialize(Executions.DeliverApiStep.Bodies.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.DeliverApiStep.Bodies.Values)}}, "default": "{{Executions.DeliverApiStep.BodyDocument}}", "x-showWhen": { "field": "method", "notEquals": "{{Executions.DeliverApiStep.MethodDelete}}" },
                  "description": "The document goes as it is, with its content type and file name. Data as JSON sends the run data (or the part at the data path). Document and data sends one JSON with the document in base64 and the data. JSON of my own is a body you type. Form upload sends the document as a file, as a web page does, with fields next to it." },
                "json": { "type": "string", "title": "JSON to send", "maxLength": {{Executions.GenerateJsonStep.MaxTemplateLength}}, "x-widget": "multiline", "x-showWhen": { "field": "body", "equals": "{{Executions.DeliverApiStep.BodyJson}}" },
                  "description": "A JSON object or list with fields such as {{PathPieceExample}}, written as in Generate JSON (v:each and v:if too). {{DocumentContentPiece}} in quotes is the document in base64; also {{string.Join(", ", Executions.JsonDocumentTemplate.DocumentNames.Where(n => n != Executions.JsonDocumentTemplate.DocumentContent))}}." },
                "filePart": { "type": "string", "title": "Name of the file part", "maxLength": 64, "pattern": "{{Escape("^$|" + Executions.DeliverApiStep.PartNamePattern)}}", "x-widget": "mono", "x-showWhen": { "field": "body", "equals": "{{Executions.DeliverApiStep.BodyForm}}" },
                  "description": "The form field the API expects the document in, such as file. Empty means file." },
                "formFields": { "type": "string", "title": "Form fields (optional)", "maxLength": {{Executions.DeliverApiStep.MaxFormTextLength}}, "x-widget": "multiline", "x-showWhen": { "field": "body", "equals": "{{Executions.DeliverApiStep.BodyForm}}" },
                  "description": "One name = text per line, sent next to the document, such as customer = {{PathPieceExample}} or type = INVOICE. At most {{Executions.DeliverApiStep.MaxFormFields}}." },
                "dataPath": { "type": "string", "title": "Data path (optional)", "maxLength": 200, "x-widget": "mono", "x-showWhen": { "field": "connection", "filled": true },
                  "description": "Which part of the run data to send, such as invoice. Empty sends all of it. Used only by Data as JSON and Document and data as JSON." },
                "resultName": { "type": "string", "title": "Result name (optional)", "maxLength": 30, "pattern": "{{Escape("^$|" + Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono", "x-showWhen": { "field": "connection", "filled": true },
                  "description": "The field of the data a JSON answer of the API is stored in, such as delivery. Empty keeps no answer." },
                "maxResponseKB": { "type": "integer", "title": "Largest answer kept (KB)", "minimum": 1, "maximum": 256, "x-showWhen": { "field": "connection", "filled": true },
                  "description": "A larger answer is not kept; the delivery still counts as done." },
                "timeoutSeconds": { "type": "integer", "title": "Time limit (seconds)", "minimum": 1, "maximum": 60, "x-showWhen": { "field": "connection", "filled": true },
                  "description": "When the API does not answer in time the outcome is unknown and the run fails without retrying." } } }
            """,
            $$"""{ "connection": "", "url": "", "path": "/documents", "method": "POST", "body": "document", "json": "{{DeliverJsonExample}}", "filePart": "file", "formFields": "", "dataPath": "", "resultName": "", "maxResponseKB": 64, "timeoutSeconds": 30 }"""),

        Node(RequestSignature, "Request e-signature", "output",
            "Sends the generated document to DocuSign for signature, through an e-signature connection an administrator created and allowed sending for (ADR 0042), and waits until the signers have signed, declined or the request expired. The signed PDF then becomes the run's document. It is never sent twice automatically. With 'None (simulated)' nothing is sent and the step takes 'Submitted'.",
            [In], [new PortDto(Executions.RequestSignatureStep.Submitted, "Submitted", true), new PortDto(Executions.RequestSignatureStep.Failed, "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "E-signature connection", "maxLength": 64, "pattern": "{{Escape("^$|" + Signatures.SignatureRules.KeyPattern)}}", "x-widget": "signature-connection", "x-allow-none": true,
                  "description": "Which DocuSign connection sends the envelope. Connections are created once in Configuration, Connections (authentication E-signature), and an administrator must switch 'Allow workflows to send for signature' on. None keeps the step simulated." },
                "conn": { "type": "string", "title": "Signing provider (simulated)", "maxLength": 100, "x-showWhen": { "field": "connection", "filled": false },
                  "description": "The name of a shared connection, such as Qualified e-signature. No connection string or password. Nothing is sent." },
                "document": { "type": "string", "title": "Document reference (simulated)", "maxLength": 200, "pattern": "{{Escape("^$|" + DocumentRefPattern)}}", "x-widget": "mono", "x-showWhen": { "field": "connection", "filled": false },
                  "description": "A file name such as agreement.pdf. Nothing is sent." },
                "signers": { "type": "string", "title": "Signer emails (simulated)", "maxLength": 500, "x-showWhen": { "field": "connection", "filled": false },
                  "description": "Up to 10 addresses separated by commas." },
                "recipients": { "type": "string", "title": "Signers (one per line)", "maxLength": {{Executions.RequestSignatureStep.MaxRecipientsText}}, "x-widget": "multiline", "x-showWhen": { "field": "connection", "filled": true },
                  "description": "One signer per line, as Name <email>, with values from the data such as {{NamePieceExample}} <{{SignerEmailExample}}>. A line that is empty once filled in is left out. Up to {{Executions.RequestSignatureStep.MaxSigners}}." },
                "subject": { "type": "string", "title": "Email subject", "maxLength": {{Executions.RequestSignatureStep.MaxSubjectTemplateLength}}, "x-widget": "pattern", "x-showWhen": { "field": "connection", "filled": true },
                  "description": "The subject of the email DocuSign sends, such as Please sign {{FileNameExample}}. At most {{Executions.RequestSignatureStep.MaxSubjectLength}} characters once filled in." },
                "message": { "type": "string", "title": "Email message (optional)", "maxLength": {{Executions.RequestSignatureStep.MaxMessageLength}}, "x-widget": "multiline", "x-showWhen": { "field": "connection", "filled": true },
                  "description": "Plain text shown in DocuSign's email, with values such as {{NamePieceExample}}." },
                "anchor": { "type": "string", "title": "Signature text in the document (optional)", "maxLength": {{Executions.RequestSignatureStep.MaxAnchorLength}}, "x-widget": "mono", "x-showWhen": { "field": "connection", "filled": true },
                  "description": "Text printed in the document where each signer signs, with {n} for the signer's number, such as /sn{n}/ (write it in white in the template). Empty: signers place their signature themselves." },
                "order": { "type": "string", "title": "Signing order", "enum": {{JsonSerializer.Serialize(SignOrders.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(SignOrders.Values)}},
                  "description": "Sequential: each signer gets the document after the one before has signed." },
                "expires": { "type": "string", "title": "Expires after", "enum": {{JsonSerializer.Serialize(SignExpiries.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(SignExpiries.Values)}},
                  "description": "After this the request can no longer be signed and the step takes 'Not signed'." } },
              "required": ["order", "expires"] }
            """,
            """{ "connection": "", "conn": "Qualified e-signature", "document": "agreement.pdf", "signers": "customer@example.com", "recipients": "{{customer.name}} <{{customer.email}}>", "subject": "Please sign {{invoice.number}}", "message": "", "anchor": "", "order": "sequential", "expires": "7d" }"""),

        Node(ReturnDocument, "Return document", "output",
            "Returns the run's document to the system that submitted the run (ADR 0086): in the answer to its request when it asked to wait (Prefer: wait=20) and the run ended in time, otherwise when it asks for it within a day. Only that system gets it, and only when the whole run succeeds. A run returns one document; put several in a document pack. Archive ends a path, so put this step before it.",
            [In], [new PortDto(Executions.ReturnDocumentStep.Success, "Success", false)],
            """{ "type": "object", "properties": {} }""",
            "{}"),

        Node(Archive, "Archive", "output",
            "Stores the document in the Verso archive with metadata and a retention period.",
            [In], [],
            $$"""
            { "type": "object",
              "properties": {
                "folderPattern": { "type": "string", "title": "Folder pattern", "minLength": 1, "maxLength": 300, "x-widget": "pattern",
                  "description": "Filters: |year, |month, |day." },
                "retention": { "type": "string", "title": "Keep for", "x-widget": "retention", "pattern": "^(permanent|[1-9][0-9]{0,3}[dmy])$",
                  "description": "An amount of days, months or years (for example 6 months), or permanently." },
                "metadata": { "type": "array", "title": "Metadata", "maxItems": 20,
                  "items": { "type": "object", "required": ["key", "value"],
                    "properties": {
                      "key": { "type": "string", "title": "Key", "pattern": "^[A-Za-z][A-Za-z0-9]{0,63}$" },
                      "value": { "type": "string", "title": "Value", "maxLength": 300, "x-widget": "pattern" },
                      "match": { "type": "boolean", "title": "Replace when this matches",
                        "description": "When every row ticked here has the same value as an earlier archived document of this workflow, that document is replaced by this one. It stays in the audit trail." } } } } },
              "required": ["folderPattern", "retention", "metadata"] }
            """,
            """
            { "folderPattern": "invoices/{{invoice.date|year}}/{{invoice.date|month}}", "retention": "7y",
              "metadata": [ { "key": "InvoiceNumber", "value": "{{invoice.number}}" }, { "key": "Customer", "value": "{{customer.name}}" } ] }
            """),

        Node(AiExtract, "Extract fields", "ai",
            "Reads values from the run's PDF or text file with an AI model on the bank's server or at an approved cloud provider. Verso checks every value: text must appear in the document, numbers and dates must be valid. Anything missing or doubtful goes to 'Needs review'. Scanned PDFs and PNG / JPG images are read through OCR on the Worker and go to 'Needs review' by default.",
            [In], [new PortDto("extracted", "Extracted", true), new PortDto("needs-review", "Needs review", false), new PortDto("failed", "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "AI connection", "minLength": 2, "maxLength": 64, "pattern": "{{Escape(Connections.DatabaseServers.KeyPattern)}}", "x-widget": "ai-connection",
                  "description": "The model server or AI provider, set up by an administrator in Configuration, Connections. A cloud provider receives the text outside the bank." },
                "model": { "type": "string", "title": "Model", "minLength": 1, "maxLength": 100, "pattern": "{{Escape(Executions.ExtractFieldsStep.ModelPattern)}}", "x-widget": "ai-model",
                  "description": "One of the connection's approved models." },
                "source": { "type": "string", "title": "Document", "enum": {{JsonSerializer.Serialize(Executions.ExtractFieldsStep.Sources.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.ExtractFieldsStep.Sources.Values)}},
                  "description": "The uploaded file needs a File upload trigger; an email attachment needs an Email inbox trigger. A file from SharePoint, Azure Blob or Amazon S3 needs a Get SharePoint file, Get Azure Blob file or Get S3 file step before this one. PDF (scanned pages are read through OCR), PNG, JPG or TIFF image (OCR; every page of a TIFF), TXT, CSV, XML or JSON." },
                "attachment": { "type": "integer", "title": "Which attachment", "minimum": 1, "maximum": {{Executions.ExtractFieldsStep.MaxAttachment}}, "x-showWhen": { "field": "source", "equals": "attachment" },
                  "description": "1 is the email's first accepted attachment." },
                "{{Executions.ExtractFieldsStep.SharePointFileSetting}}": { "type": "string", "title": "SharePoint file", "maxLength": 30, "pattern": "{{Escape("^$|" + Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono", "x-showWhen": { "field": "source", "equals": "{{Executions.ExtractFieldsStep.SourceSharePoint}}" },
                  "description": "The result name of the Get SharePoint file step before this one, such as contract." },
                "{{Executions.ExtractFieldsStep.AzureBlobFileSetting}}": { "type": "string", "title": "Azure Blob file", "maxLength": 30, "pattern": "{{Escape("^$|" + Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono", "x-showWhen": { "field": "source", "equals": "{{Executions.ExtractFieldsStep.SourceAzureBlob}}" },
                  "description": "The result name of the Get Azure Blob file step before this one, such as contract." },
                "{{Executions.ExtractFieldsStep.S3FileSetting}}": { "type": "string", "title": "Amazon S3 file", "maxLength": 30, "pattern": "{{Escape("^$|" + Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono", "x-showWhen": { "field": "source", "equals": "{{Executions.ExtractFieldsStep.SourceS3}}" },
                  "description": "The result name of the Get S3 file step before this one, such as contract." },
                "fields": { "type": "string", "title": "Fields (one per line)", "minLength": 1, "maxLength": {{Executions.ExtractFieldsStep.MaxFieldsText}}, "x-widget": "multiline",
                  "description": "One line per field, as name: type, adding required when the run can't go on without it, such as invoiceNumber: text required. Types: text, number, date. Up to {{Executions.ExtractFieldsStep.MaxFields}}. For a table's rows, a list: lines: list(description: text required, amount: number) (up to {{Executions.ExtractFieldsStep.MaxColumns}} columns, {{Executions.ExtractFieldsStep.MaxListRows}} rows kept)." },
                "reading": { "type": "string", "title": "Scanned pages", "enum": {{JsonSerializer.Serialize(Executions.ExtractFieldsStep.Readings.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.ExtractFieldsStep.Readings.Values)}}, "default": "text",
                  "description": "Printed text is read on the Worker, and the model gets only text. Printed and handwritten also sends pictures of up to {{Executions.ExtractFieldsStep.MaxPictures}} scanned pages, with any signatures and photos on them, to a model that reads pictures. A person must then review every such document: connect Needs review to a Human review of the result name." },
                "ocrReview": { "type": "string", "title": "When the document was scanned", "x-showWhen": { "field": "reading", "notEquals": "pictures" }, "enum": {{JsonSerializer.Serialize(Executions.ExtractFieldsStep.OcrReviews.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.ExtractFieldsStep.OcrReviews.Values)}},
                  "description": "Text read through OCR can be misread, and Verso's check compares values with what OCR read, not with the paper. Always (recommended) sends every scanned document to Needs review." },
                "resultName": { "type": "string", "title": "Result name", "minLength": 1, "maxLength": 30, "pattern": "{{Escape(Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono",
                  "description": "The field of the data the values are stored in, such as extracted." },
                "timeoutSeconds": { "type": "integer", "title": "Time limit (seconds)", "minimum": {{Executions.ExtractFieldsStep.MinTimeoutSeconds}}, "maximum": {{Executions.ExtractFieldsStep.MaxTimeoutSeconds}} } },
              "required": ["connection", "model", "source", "fields", "resultName"] }
            """,
            """{ "connection": "", "model": "", "source": "upload", "attachment": 1, "fields": "invoiceNumber: text required\ninvoiceDate: date required\ntotal: number required", "resultName": "extracted", "timeoutSeconds": 60, "reading": "text", "ocrReview": "always" }"""),
        Node(AiClassify, "Classify document", "ai",
            "Sorts the run's PDF or text file into one of the categories you list, with an AI model on the bank's server or at an approved cloud provider. The run continues down the output of that category; 'Unsure' when the model can't tell or names something not on the list. Scanned PDFs and PNG / JPG images are read through OCR on the Worker; 'Unsure' when OCR was unsure of the text.",
            [In], [],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "AI connection", "minLength": 2, "maxLength": 64, "pattern": "{{Escape(Connections.DatabaseServers.KeyPattern)}}", "x-widget": "ai-connection",
                  "description": "The model server or AI provider, set up by an administrator in Configuration, Connections. A cloud provider receives the text outside the bank." },
                "model": { "type": "string", "title": "Model", "minLength": 1, "maxLength": 100, "pattern": "{{Escape(Executions.ExtractFieldsStep.ModelPattern)}}", "x-widget": "ai-model",
                  "description": "One of the connection's approved models." },
                "source": { "type": "string", "title": "Document", "enum": {{JsonSerializer.Serialize(Executions.ExtractFieldsStep.Sources.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.ExtractFieldsStep.Sources.Values)}},
                  "description": "The uploaded file needs a File upload trigger; an email attachment needs an Email inbox trigger. A file from SharePoint, Azure Blob or Amazon S3 needs a Get SharePoint file, Get Azure Blob file or Get S3 file step before this one. PDF (scanned pages are read through OCR), PNG, JPG or TIFF image (OCR; every page of a TIFF), TXT, CSV, XML or JSON." },
                "attachment": { "type": "integer", "title": "Which attachment", "minimum": 1, "maximum": {{Executions.ExtractFieldsStep.MaxAttachment}}, "x-showWhen": { "field": "source", "equals": "attachment" },
                  "description": "1 is the email's first accepted attachment." },
                "{{Executions.ExtractFieldsStep.SharePointFileSetting}}": { "type": "string", "title": "SharePoint file", "maxLength": 30, "pattern": "{{Escape("^$|" + Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono", "x-showWhen": { "field": "source", "equals": "{{Executions.ExtractFieldsStep.SourceSharePoint}}" },
                  "description": "The result name of the Get SharePoint file step before this one, such as contract." },
                "{{Executions.ExtractFieldsStep.AzureBlobFileSetting}}": { "type": "string", "title": "Azure Blob file", "maxLength": 30, "pattern": "{{Escape("^$|" + Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono", "x-showWhen": { "field": "source", "equals": "{{Executions.ExtractFieldsStep.SourceAzureBlob}}" },
                  "description": "The result name of the Get Azure Blob file step before this one, such as contract." },
                "{{Executions.ExtractFieldsStep.S3FileSetting}}": { "type": "string", "title": "Amazon S3 file", "maxLength": 30, "pattern": "{{Escape("^$|" + Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono", "x-showWhen": { "field": "source", "equals": "{{Executions.ExtractFieldsStep.SourceS3}}" },
                  "description": "The result name of the Get S3 file step before this one, such as contract." },
                "categories": { "type": "string", "title": "Categories (one per line)", "minLength": 1, "maxLength": {{Executions.ClassifyDocumentStep.MaxCategoriesText}}, "x-widget": "multiline",
                  "description": "One line per category, as name: what it looks like, such as invoice: a supplier invoice asking for payment. Names are lower-case letters, digits and -; each becomes an output. {{Executions.ClassifyDocumentStep.MinCategories}} to {{Executions.ClassifyDocumentStep.MaxCategories}}." },
                "resultName": { "type": "string", "title": "Result name", "minLength": 1, "maxLength": 30, "pattern": "{{Escape(Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono",
                  "description": "The field of the data the chosen category is stored in, as { category }, such as classification." },
                "timeoutSeconds": { "type": "integer", "title": "Time limit (seconds)", "minimum": {{Executions.ExtractFieldsStep.MinTimeoutSeconds}}, "maximum": {{Executions.ExtractFieldsStep.MaxTimeoutSeconds}} } },
              "required": ["connection", "model", "source", "categories", "resultName"] }
            """,
            """{ "connection": "", "model": "", "source": "upload", "attachment": 1, "categories": "invoice: a supplier invoice asking for payment\nstatement: an account statement listing transactions\nother: anything else", "resultName": "classification", "timeoutSeconds": 60 }"""),
        Node(HumanReviewStep, "Human review", "ai",
            "Pauses the run until someone holding the chosen role checks the values under one field of the data (such as what Extract fields read), next to the run's document, corrects them if needed and approves, or declines. Approved continues with the corrected values; declined takes the Declined path, or ends the run as Rejected when that isn't connected.",
            [In], [new PortDto(Executions.HumanReview.Approved, "Approved", true), new PortDto(Executions.HumanReview.Rejected, "Declined", false)],
            $$"""
            { "type": "object",
              "properties": {
                "field": { "type": "string", "title": "Values to review", "minLength": 1, "maxLength": 30, "pattern": "{{Escape(Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono",
                  "description": "The field of the data whose values the person checks, such as extracted (the result name of an Extract fields step). It must hold plain values: text, numbers, yes / no." },
                "reviewer": { "type": "string", "title": "Reviewer", "enum": {{JsonSerializer.Serialize(Executions.Approval.Approvers.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.Approval.ApproverLabels)}},
                  "description": "Anyone with this role can review (administrators always can)." },
                "escalateAfter": { "type": "string", "title": "Escalate after", "enum": {{JsonSerializer.Serialize(Executions.Approval.Escalations.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.Approval.EscalationLabels)}},
                  "description": "After this long the review is shown as overdue. Nothing is sent or reassigned automatically." },
                "instructions": { "type": "string", "title": "Instructions for the reviewer (optional)", "maxLength": {{Executions.HumanReview.MaxInstructionsLength}}, "x-widget": "multiline",
                  "description": "Shown above the values, such as: compare the total with the PDF." },
                "attachment": { "type": "integer", "title": "Which email attachment to show", "minimum": 1, "maximum": {{Executions.ExtractFieldsStep.MaxAttachment}},
                  "description": "Only for a workflow that starts with an Email inbox step: 1 is the email's first accepted attachment. A File upload workflow shows the uploaded file. Values read from a file a Get SharePoint file step fetched are always shown with that file." } },
              "required": ["field", "reviewer", "escalateAfter"] }
            """,
            $$"""{ "field": "extracted", "reviewer": "{{Executions.Approval.DefaultApprover}}", "escalateAfter": "{{Executions.Approval.DefaultEscalation}}", "instructions": "", "attachment": 1 }"""),
        Node(AiDraft, "Draft text", "ai",
            "Drafts a short plain text (such as a cover note) with an AI model on the bank's server or at an approved cloud provider, from facts you pick from the run's data. The draft always goes to a person first: 'Drafted' must connect straight to a Human review of it.",
            [In], [new PortDto(Executions.DraftTextStep.Drafted, "Drafted", true), new PortDto(Executions.DraftTextStep.Failed, "Failed", false)],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "AI connection", "minLength": 2, "maxLength": 64, "pattern": "{{Escape(Connections.DatabaseServers.KeyPattern)}}", "x-widget": "ai-connection",
                  "description": "The model server or AI provider, set up by an administrator in Configuration, Connections. A cloud provider receives the text outside the bank." },
                "model": { "type": "string", "title": "Model", "minLength": 1, "maxLength": 100, "pattern": "{{Escape(Executions.ExtractFieldsStep.ModelPattern)}}", "x-widget": "ai-model",
                  "description": "One of the connection's approved models." },
                "instructions": { "type": "string", "title": "What to write", "minLength": 1, "maxLength": {{Executions.DraftTextStep.MaxInstructionsLength}}, "x-widget": "multiline",
                  "description": "Tell the model what to write, such as: a polite two-sentence cover note telling the customer their invoice is attached and when it is due." },
                "facts": { "type": "string", "title": "Facts it may use (one per line)", "minLength": 1, "maxLength": 2000, "x-widget": "multiline",
                  "description": "One line per fact, as name = data.path, such as customer = customer.name. Only these values are sent to the model, never the rest of the data. Up to {{Executions.DraftTextStep.MaxFacts}}." },
                "maxWords": { "type": "integer", "title": "Most words", "minimum": {{Executions.DraftTextStep.MinWords}}, "maximum": {{Executions.DraftTextStep.MaxWords}},
                  "description": "A longer draft is cut at this many words." },
                "resultName": { "type": "string", "title": "Result name", "minLength": 1, "maxLength": 30, "pattern": "{{Escape(Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono",
                  "description": "The field of the data the draft is stored in, as { text }, such as draft. The Human review after this step reviews this field." },
                "timeoutSeconds": { "type": "integer", "title": "Time limit (seconds)", "minimum": {{Executions.ExtractFieldsStep.MinTimeoutSeconds}}, "maximum": {{Executions.ExtractFieldsStep.MaxTimeoutSeconds}} } },
              "required": ["connection", "model", "instructions", "facts", "resultName"] }
            """,
            $$"""{ "connection": "", "model": "", "instructions": "A polite two-sentence note telling the customer their invoice is attached and when it is due.", "facts": "customer = customer.name\ninvoice = invoice.number\ndue = invoice.dueDate", "maxWords": {{Executions.DraftTextStep.DefaultWords}}, "resultName": "draft", "timeoutSeconds": 60 }"""),
        Node(AiPrompt, "Run AI prompt", "ai",
            "Asks an AI model your own question about the run's data or document and gets the answer in the fields you list. Verso checks the types and choices, not whether the answer is true, so a person reviews it first. Only yes-no and choice answers may go on without a review. To read values from a document, use Extract fields.",
            [In],
            [
                new PortDto(Executions.AiPromptStep.Answered, "Answered", true), new PortDto(Executions.AiPromptStep.NeedsReview, "Needs review", false),
                new PortDto(Executions.AiPromptStep.Failed, "Failed", false),
            ],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "AI connection", "minLength": 2, "maxLength": 64, "pattern": "{{Escape(Connections.DatabaseServers.KeyPattern)}}", "x-widget": "ai-connection", "x-for-prompts": true,
                  "description": "The model server or AI provider, set up by an administrator in Configuration, Connections. A cloud provider receives the data outside the bank." },
                "model": { "type": "string", "title": "Model", "minLength": 1, "maxLength": 100, "pattern": "{{Escape(Executions.ExtractFieldsStep.ModelPattern)}}", "x-widget": "ai-model",
                  "description": "One of the connection's approved models." },
                "prompt": { "type": "string", "title": "Prompt", "minLength": 1, "maxLength": {{Executions.AiPromptStep.MaxPromptLength}}, "x-widget": "multiline",
                  "description": "What the model should do. Name the data it needs as {{"{{customer.name}}"}} or a whole list as {{"{{transactions}}"}} (up to {{Executions.AiPromptStep.MaxPieces}} fields). Only the fields you name are sent, as they are." },
                "source": { "type": "string", "title": "Document", "enum": {{JsonSerializer.Serialize(Executions.AiPromptStep.Sources.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.AiPromptStep.Sources.Values)}},
                  "description": "Also send the document's text. The uploaded file needs a File upload trigger; an email attachment needs an Email inbox trigger. A file from SharePoint, Azure Blob or Amazon S3 needs a Get SharePoint file, Get Azure Blob file or Get S3 file step before this one. A scanned document always goes to Needs review." },
                "attachment": { "type": "integer", "title": "Which attachment", "minimum": 1, "maximum": {{Executions.ExtractFieldsStep.MaxAttachment}}, "x-showWhen": { "field": "source", "equals": "attachment" },
                  "description": "1 is the email's first accepted attachment." },
                "{{Executions.ExtractFieldsStep.SharePointFileSetting}}": { "type": "string", "title": "SharePoint file", "maxLength": 30, "pattern": "{{Escape("^$|" + Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono", "x-showWhen": { "field": "source", "equals": "{{Executions.ExtractFieldsStep.SourceSharePoint}}" },
                  "description": "The result name of the Get SharePoint file step before this one, such as contract." },
                "{{Executions.ExtractFieldsStep.AzureBlobFileSetting}}": { "type": "string", "title": "Azure Blob file", "maxLength": 30, "pattern": "{{Escape("^$|" + Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono", "x-showWhen": { "field": "source", "equals": "{{Executions.ExtractFieldsStep.SourceAzureBlob}}" },
                  "description": "The result name of the Get Azure Blob file step before this one, such as contract." },
                "{{Executions.ExtractFieldsStep.S3FileSetting}}": { "type": "string", "title": "Amazon S3 file", "maxLength": 30, "pattern": "{{Escape("^$|" + Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono", "x-showWhen": { "field": "source", "equals": "{{Executions.ExtractFieldsStep.SourceS3}}" },
                  "description": "The result name of the Get S3 file step before this one, such as contract." },
                "answer": { "type": "string", "title": "Answer fields (one per line)", "minLength": 1, "maxLength": {{Executions.ExtractFieldsStep.MaxFieldsText}}, "x-widget": "multiline",
                  "description": "One line per field, as name: type, adding required when the run can't go on without it. Types: text, number, date, yes-no, choice(low, medium, high), list(name: text, amount: number). Up to {{Executions.ExtractFieldsStep.MaxFields}}." },
                "review": { "type": "string", "title": "Review of the answer", "enum": {{JsonSerializer.Serialize(Executions.AiPromptStep.Reviews.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.AiPromptStep.Reviews.Values)}},
                  "description": "With a review, connect Answered (and Needs review) straight to a Human review of the result name below." },
                "resultName": { "type": "string", "title": "Result name", "minLength": 1, "maxLength": 30, "pattern": "{{Escape(Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono",
                  "description": "The field of the data the answer is stored in, such as answer." },
                "timeoutSeconds": { "type": "integer", "title": "Time limit (seconds)", "minimum": {{Executions.ExtractFieldsStep.MinTimeoutSeconds}}, "maximum": {{Executions.ExtractFieldsStep.MaxTimeoutSeconds}} } },
              "required": ["connection", "model", "prompt", "source", "answer", "review", "resultName"] }
            """,
            """{ "connection": "", "model": "", "prompt": "Summarise the message from {{customer.name}} in two sentences and say how urgent it is.\n\n{{message}}", "source": "none", "attachment": 1, "answer": "summary: text required\nurgency: choice(low, medium, high) required", "review": "always", "resultName": "answer", "timeoutSeconds": 60 }"""),
        Node(AiCheck, "Check data with AI", "ai",
            "Looks for missing, inconsistent or incorrect data. Verso checks your exact rules first, then an AI model points out what else looks wrong. It only reports: it never changes the data, and a person decides about every problem. 'No problems found' doesn't prove that the data is right.",
            [In],
            [
                new PortDto(Executions.AiCheckStep.Clean, "No problems found", true), new PortDto(Executions.AiCheckStep.Issues, "Problems found", true),
                new PortDto(Executions.AiCheckStep.Failed, "Failed", false),
            ],
            $$"""
            { "type": "object",
              "properties": {
                "connection": { "type": "string", "title": "AI connection", "minLength": 2, "maxLength": 64, "pattern": "{{Escape(Connections.DatabaseServers.KeyPattern)}}", "x-widget": "ai-connection", "x-for-checks": true,
                  "description": "The model server or AI provider, set up by an administrator in Configuration, Connections. A cloud provider receives the data outside the bank." },
                "model": { "type": "string", "title": "Model", "minLength": 1, "maxLength": 100, "pattern": "{{Escape(Executions.ExtractFieldsStep.ModelPattern)}}", "x-widget": "ai-model",
                  "description": "One of the connection's approved models." },
                "data": { "type": "array", "title": "Data to check", "minItems": 1, "maxItems": {{Executions.AiCheckStep.MaxPaths}}, "description": "Fields, or whole groups and lists such as invoice or lines. Only these are sent, as they are.",
                  "items": { "type": "string", "title": "Field or group", "pattern": "{{Escape(DataPathPattern)}}", "maxLength": 200, "x-widget": "data-path" } },
                "rules": { "type": "string", "title": "Exact rules (one per line, optional)", "maxLength": {{Executions.DataRules.MaxLength}}, "x-widget": "multiline",
                  "description": "Verso checks these itself, so use them for sums, dates and account numbers. Such as: required invoice.number / iban payment.iban / invoice.dueDate >= invoice.date / totals.gross = totals.net + totals.vat / totals.net = sum lines.amount within 0.01. Types: text, number, date, email, eu-vat, iban. Up to {{Executions.DataRules.MaxRules}}." },
                "lookMissing": { "type": "boolean", "title": "AI looks for missing values" },
                "lookInconsistent": { "type": "boolean", "title": "AI looks for values that contradict each other" },
                "lookImplausible": { "type": "boolean", "title": "AI looks for values that don't make sense" },
                "instructions": { "type": "string", "title": "Notes for the model (optional)", "maxLength": {{Executions.AiCheckStep.MaxInstructionsLength}}, "x-widget": "multiline",
                  "description": "What is normal for this data, and what not to report. This helps against false alarms." },
                "resultName": { "type": "string", "title": "Result name", "minLength": 1, "maxLength": 30, "pattern": "{{Escape(Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono",
                  "description": "The field of the data that gets the outcome and the number of problems, such as check. The model's wording stays in the step's result." },
                "timeoutSeconds": { "type": "integer", "title": "Time limit (seconds)", "minimum": {{Executions.ExtractFieldsStep.MinTimeoutSeconds}}, "maximum": {{Executions.ExtractFieldsStep.MaxTimeoutSeconds}} } },
              "required": ["connection", "model", "data", "resultName"] }
            """,
            """{ "connection": "", "model": "", "data": ["invoice", "customer", "lines", "totals"], "rules": "required invoice.number\ninvoice.dueDate >= invoice.date\ntotals.net = sum lines.amount within 0.01", "lookMissing": true, "lookInconsistent": true, "lookImplausible": true, "instructions": "", "resultName": "check", "timeoutSeconds": 60 }"""),
        Node(RedactData, "Redact data", "ai",
            "Makes a masked copy of the values you name: account numbers, emails, long numbers and known names are hidden by exact rules, and a model on the bank's own servers can point out other names and addresses. The original values stay in the data, so use the copy in later steps. Masked is not anonymous: something can be missed.",
            [In],
            [
                new PortDto(Executions.RedactDataStep.Done, "Masked", true), new PortDto(Executions.RedactDataStep.NeedsReview, "Needs review", false),
                new PortDto(Executions.RedactDataStep.Failed, "Failed", false),
            ],
            $$"""
            { "type": "object",
              "properties": {
                "values": { "type": "string", "title": "Values to mask (one per line)", "minLength": 1, "maxLength": {{Executions.RedactDataStep.MaxValuesText}}, "x-widget": "multiline",
                  "description": "One line per value, as name = data.path, such as text = complaint.text. Groups and lists are taken whole. Up to {{Executions.RedactDataStep.MaxValues}}." },
                "known": { "type": "array", "title": "Known values to hide", "maxItems": {{Executions.RedactDataStep.MaxKnown}}, "description": "Fields such as customer.name. Their values are hidden wherever they appear in the text, whatever the capitals and accents. The best protection for names the data already holds.",
                  "items": { "type": "string", "title": "Field or group", "pattern": "{{Escape(DataPathPattern)}}", "maxLength": 200, "x-widget": "data-path" } },
                "findIban": { "type": "boolean", "title": "Hide IBANs" },
                "findCard": { "type": "boolean", "title": "Hide card numbers" },
                "findEmail": { "type": "boolean", "title": "Hide email addresses" },
                "findNumbers": { "type": "boolean", "title": "Hide phone and other long numbers (8 digits or more)" },
                "patterns": { "type": "string", "title": "The bank's own numbers (one per line, optional)", "maxLength": {{Executions.RedactDataStep.MaxPatternsText}}, "x-widget": "multiline",
                  "description": "As label = pattern: # is a digit, @ a letter, anything else is itself. Such as customer number = C-######. Up to {{Executions.RedactDataStep.MaxPatterns}}." },
                "useModel": { "type": "boolean", "title": "Also ask an AI model for names and addresses",
                  "description": "The model reads the values after the rules have masked them, and only points at text. Only a model on the bank's own servers can be used." },
                "connection": { "type": "string", "title": "AI connection", "maxLength": 64, "pattern": "{{Escape("^$|" + Connections.DatabaseServers.KeyPattern)}}", "x-widget": "ai-connection", "x-local-only": true, "x-showWhen": { "field": "useModel", "equals": true },
                  "description": "A model server inside the bank, set up by an administrator in Configuration, Connections." },
                "model": { "type": "string", "title": "Model", "maxLength": 100, "pattern": "{{Escape("^$|" + Executions.ExtractFieldsStep.ModelPattern)}}", "x-widget": "ai-model", "x-showWhen": { "field": "useModel", "equals": true },
                  "description": "One of the connection's approved models." },
                "instructions": { "type": "string", "title": "Notes for the model (optional)", "maxLength": {{Executions.RedactDataStep.MaxInstructionsLength}}, "x-widget": "multiline", "x-showWhen": { "field": "useModel", "equals": true },
                  "description": "What else to hide, and what to leave, such as: leave the names of our branches." },
                "review": { "type": "string", "title": "Review of the copy", "enum": {{JsonSerializer.Serialize(Executions.RedactDataStep.Reviews.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.RedactDataStep.Reviews.Values)}}, "x-showWhen": { "field": "useModel", "equals": true },
                  "description": "A model can miss a name, and only a person notices. Connect the outputs that need it straight to a Human review of the result name below." },
                "style": { "type": "string", "title": "What replaces a hidden value", "enum": {{JsonSerializer.Serialize(Executions.RedactDataStep.Styles.Keys)}}, "x-enumLabels": {{JsonSerializer.Serialize(Executions.RedactDataStep.Styles.Values)}} },
                "resultName": { "type": "string", "title": "Result name", "minLength": 1, "maxLength": 30, "pattern": "{{Escape(Executions.DatabaseQueryStep.ResultNamePattern)}}", "x-widget": "mono",
                  "description": "The field of the data that gets the masked copy, such as redacted. Later steps use redacted.text." },
                "timeoutSeconds": { "type": "integer", "title": "Time limit (seconds)", "minimum": {{Executions.ExtractFieldsStep.MinTimeoutSeconds}}, "maximum": {{Executions.ExtractFieldsStep.MaxTimeoutSeconds}}, "x-showWhen": { "field": "useModel", "equals": true } } },
              "required": ["values", "style", "resultName"] }
            """,
            """{ "values": "text = message", "known": [], "findIban": true, "findCard": true, "findEmail": true, "findNumbers": true, "patterns": "", "useModel": false, "connection": "", "model": "", "instructions": "", "review": "always", "style": "label", "resultName": "redacted", "timeoutSeconds": 60 }"""),
    ];

    public static NodeTypeDto? Find(string type) => All.FirstOrDefault(t => t.Type == type);

    /// <summary>
    /// The outputs of one node. For most types that is the catalog's list; a Switch has one per branch of its settings
    /// (its catalog list is empty).
    /// </summary>
    public static IReadOnlyList<PortDto> OutputsOf(NodeTypeDto type, System.Text.Json.JsonElement config) => type.Type switch
    {
        SwitchRoute => Executions.Switch.Ports(config),
        ForEach => Executions.ForEach.Ports(config),
        AiClassify => Executions.ClassifyDocumentStep.Ports(config),
        CallProcedure => Executions.StoredProcedureStep.Ports(config),
        RequestSignature => Executions.RequestSignatureStep.Ports(config),
        _ => type.Outputs,
    };

    private static NodeTypeDto Node(string type, string label, string category, string description,
        IReadOnlyList<PortDto> inputs, IReadOnlyList<PortDto> outputs, string schema, string defaults) =>
        new(type, label, category, description, inputs, outputs, Parse(schema), Parse(defaults));

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static string Escape(string pattern) => JsonValue.Create(pattern)!.ToJsonString()[1..^1];
}
