using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Verso.Application.Audit;
using Verso.Application.Documents;
using Verso.Application.Executions;
using Verso.Application.Ingestion;
using Verso.Application.Templates;
using Verso.Application.Workflows;

namespace Verso.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddVersoApplication(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(new Assistant.AssistantOptions()); // the API registers the configured one first (ADR 0045)
        services.AddScoped<TemplateService>();
        services.AddScoped<DocumentCategoryService>();
        services.AddScoped<Configuration.FormatSettingsService>();
        services.AddScoped<Templates.SharedImageService>();
        services.AddScoped<Workflows.ScriptLibraryService>();
        services.AddScoped<Workflows.DatabaseCommandService>();
        services.AddScoped<Workflows.ExcelTemplateService>();
        services.AddScoped<Mail.EmailRelayService>();
        services.AddScoped<Mail.EmailRelayTests>();
        services.AddScoped<Connections.DatabaseConnectionService>();
        services.AddScoped<Connections.DatabaseConnectionTests>();
        services.AddScoped<Connections.ApiConnectionService>();
        services.AddScoped<Connections.ApiConnectionTests>();
        services.AddScoped<Webhooks.WebhookService>(); // ADR 0083
        services.AddScoped<Connections.SmsConnectionService>();
        services.AddScoped<Connections.SmsConnectionTests>();
        services.AddScoped<Mailboxes.MailboxConnectionService>();
        services.AddScoped<Mailboxes.MailboxConnectionTests>();
        services.AddScoped<Sftp.SftpConnectionService>();
        services.AddScoped<Sftp.SftpConnectionTests>();
        services.AddScoped<Ftps.FtpsConnectionService>();
        services.AddScoped<Ftps.FtpsConnectionTests>();
        services.AddScoped<SharePoint.SharePointConnectionService>();
        services.AddScoped<SharePoint.SharePointConnectionTests>();
        services.AddScoped<AzureBlob.AzureBlobConnectionService>();
        services.AddScoped<AzureBlob.AzureBlobConnectionTests>();
        services.AddScoped<S3.S3ConnectionService>();
        services.AddScoped<S3.S3ConnectionTests>();
        services.AddScoped<Printing.PrinterConnectionService>();
        services.AddScoped<Printing.PrinterConnectionTests>();
        services.AddScoped<Signatures.SignatureConnectionService>();
        services.AddScoped<Signatures.SignatureConnectionTests>();
        services.AddScoped<TemplatePreview>();
        services.AddScoped<PdfPreviews>();
        services.AddScoped<WorkflowService>();
        services.AddScoped<Connections.AiConnectionService>(); // ADR 0087
        services.AddScoped<Connections.AiConnectionTests>();
        services.AddScoped<Connections.MappingSuggestionService>();
        services.AddScoped<TemplateTextService>(); // ADR 0093
        services.AddScoped<Assistant.AssistantContextBuilder>();
        services.AddScoped<Assistant.AssistantService>(); // needs AssistantOptions, registered by the API from Assistant:Connection / Assistant:Model (ADR 0045)
        services.AddScoped<Configuration.ConfigurationService>();
        services.AddScoped<ExecutionService>();
        services.AddScoped<EventService>(); // events for Wait for event steps (ADR 0036)
        services.AddScoped<Uploads.UploadService>();
        services.AddScoped<Uploads.FormFileService>();
        services.AddSingleton<Forms.FormLinkSettings>(); // ADR 0071
        services.AddScoped<Forms.PublicFormService>();
        services.AddScoped<Forms.FormRequestRetention>();
        services.AddScoped<ExecutionQueries>();
        services.AddScoped<DocumentService>();
        services.AddScoped<Executions.ReviewDocumentService>(); // the run's document for a Human review (ADR 0029)
        services.AddScoped<AuditQueries>();
        services.AddScoped<FolderInputQueries>();
        services.AddScoped<FolderAccessTests>();
        return services;
    }

    /// <summary>Use cases that run in the Worker (they need the PDF printer or the folders, which only the Worker has).</summary>
    public static IServiceCollection AddVersoWorkerUseCases(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<PdfPreviewRunner>();
        services.AddScoped<PdfPreviewCleanup>();
        services.AddScoped<ExecutionEngine>();
        services.AddScoped<ExecutionDispatcher>();

        // Folder input: the Worker submits runs itself, as its own identity.
        services.TryAddScoped<ICurrentUser, WorkerUser>();
        services.TryAddScoped<ExecutionService>();
        services.TryAddScoped<EventService>(); // the Wait for event timeout (ADR 0036)
        services.TryAddSingleton(new FolderIngestionOptions());
        services.AddScoped<FolderIngestion>();
        services.AddScoped<FolderAccessTestRunner>();
        services.AddScoped<Uploads.UploadRetention>();
        services.TryAddSingleton<Forms.FormLinkSettings>(); // the Create form link step makes links in the Worker (ADR 0071)
        services.TryAddScoped<Forms.FormRequestRetention>(); // the hourly expiry of form links (ADR 0071)
        services.AddScoped<Mail.EmailRelayTestRunner>();
        services.AddScoped<Connections.DatabaseConnectionTestRunner>();
        services.AddScoped<Connections.ApiConnectionTestRunner>();
        services.AddScoped<Connections.AiModelClient>(); // Test connection of AI connections (ADR 0087); the other features make their own from the same parts
        services.AddScoped<Connections.AiConnectionTestRunner>();
        services.AddScoped<Connections.MappingSuggestionRunner>(); // Suggest mappings (ADR 0031); its IAiChatSender is registered only in the Worker
        services.AddScoped<TemplateTextRunner>(); // Write with AI (ADR 0093)
        services.AddScoped<Assistant.AssistantRunner>(); // the Assistant's model call (ADR 0045); Worker only, like the above
        services.AddScoped<Connections.SmsConnectionTestRunner>();
        services.AddScoped<Mailboxes.MailboxConnectionTestRunner>();
        return services;
    }
}
