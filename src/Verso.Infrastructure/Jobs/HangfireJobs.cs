using Hangfire;
using Hangfire.SqlServer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Verso.Application.Executions;
using Verso.Application.Ingestion;
using Verso.Application.Templates;
using Verso.Infrastructure.Persistence;

namespace Verso.Infrastructure.Jobs;

/// <summary>
/// Hangfire with SQL Server storage in the <c>hangfire</c> schema. The schema is created by our EF migrations
/// (AddPdfPreviews), never by Hangfire at startup, in line with "migrations are applied with dotnet ef".
/// The API only enqueues; the Worker also runs the server.
/// </summary>
public static class HangfireJobs
{
    public const string PreviewCleanupJobId = "pdf-preview-cleanup";

    public static IServiceCollection AddVersoJobClient(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString(DependencyInjection.ConnectionStringName)
                               ?? throw new InvalidOperationException($"Connection string '{DependencyInjection.ConnectionStringName}' is not configured.");

        services.AddHangfire(config => config
            .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
            .UseSimpleAssemblyNameTypeSerializer()
            .UseRecommendedSerializerSettings()
            .UseSqlServerStorage(connectionString, new SqlServerStorageOptions
            {
                SchemaName = Schemas.Jobs,
                PrepareSchemaIfNecessary = false,
                QueuePollInterval = TimeSpan.FromSeconds(1), // previews are interactive
            }));
        services.AddScoped<IPreviewJobs, HangfirePreviewJobs>();
        services.AddScoped<IExecutionJobs, HangfireExecutionJobs>();
        services.AddScoped<IFolderAccessJobs, HangfireFolderAccessJobs>();
        services.AddScoped<Verso.Application.Mail.IEmailRelayTestJobs, HangfireEmailRelayTestJobs>();
        services.AddScoped<Verso.Application.Connections.IDatabaseConnectionTestJobs, HangfireDatabaseConnectionTestJobs>();
        services.AddScoped<Verso.Application.Connections.IApiConnectionTestJobs, HangfireApiConnectionTestJobs>();
        services.AddScoped<Verso.Application.Connections.ISmsConnectionTestJobs, HangfireSmsConnectionTestJobs>();
        services.AddScoped<Verso.Application.Mailboxes.IMailboxConnectionTestJobs, HangfireMailboxConnectionTestJobs>();
        services.AddScoped<Verso.Application.Connections.IAiConnectionTestJobs, HangfireAiConnectionTestJobs>();
        services.AddScoped<Verso.Application.Connections.IMappingSuggestionJobs, HangfireMappingSuggestionJobs>();
        services.AddScoped<Verso.Application.Templates.ITemplateTextJobs, HangfireTemplateTextJobs>();
        services.AddScoped<Verso.Application.Assistant.IAssistantJobs, HangfireAssistantJobs>();
        services.AddScoped<Verso.Application.Sftp.ISftpConnectionTestJobs, HangfireSftpConnectionTestJobs>();
        services.AddScoped<Verso.Application.Ftps.IFtpsConnectionTestJobs, HangfireFtpsConnectionTestJobs>();
        services.AddScoped<Verso.Application.SharePoint.ISharePointConnectionTestJobs, HangfireSharePointConnectionTestJobs>();
        services.AddScoped<Verso.Application.AzureBlob.IAzureBlobConnectionTestJobs, HangfireAzureBlobConnectionTestJobs>();
        services.AddScoped<Verso.Application.S3.IS3ConnectionTestJobs, HangfireS3ConnectionTestJobs>();
        services.AddScoped<Verso.Application.Printing.IPrinterConnectionTestJobs, HangfirePrinterConnectionTestJobs>();
        services.AddScoped<Verso.Application.Signatures.ISignatureConnectionTestJobs, HangfireSignatureConnectionTestJobs>();
        return services;
    }

    /// <summary>Worker only: processes jobs.</summary>
    public static IServiceCollection AddVersoJobServer(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddVersoJobClient(configuration);
        services.AddHangfireServer(options =>
        {
            options.WorkerCount = int.TryParse(configuration["Worker:JobWorkers"], out var workers) && workers > 0 ? workers : 4;
            options.ServerName = $"verso-worker:{Environment.MachineName}:{Environment.ProcessId}";
        });
        services.AddScoped<PdfPreviewJob>();
        services.AddScoped<PdfPreviewCleanupJob>();
        services.AddScoped<ExecutionJob>();
        services.AddScoped<ExecutionDispatchJob>();
        services.AddScoped<FolderAccessTestJob>();
        services.AddScoped<EmailRelayTestJob>();
        services.AddScoped<EmailRelayTestCleanupJob>();
        services.AddScoped<DatabaseConnectionTestJob>();
        services.AddScoped<DatabaseConnectionTestCleanupJob>();
        services.AddScoped<ApiConnectionTestJob>();
        services.AddScoped<ApiConnectionTestCleanupJob>();
        services.AddScoped<SmsConnectionTestJob>();
        services.AddScoped<SmsConnectionTestCleanupJob>();
        services.AddScoped<MailboxConnectionTestJob>();
        services.AddScoped<MailboxConnectionTestCleanupJob>();
        services.AddScoped<AiConnectionTestJob>();
        services.AddScoped<AiConnectionTestCleanupJob>();
        services.AddScoped<MappingSuggestionJob>();
        services.AddScoped<MappingSuggestionCleanupJob>();
        services.AddScoped<TemplateTextJob>();
        services.AddScoped<TemplateTextCleanupJob>();
        services.AddScoped<AssistantJob>();
        services.AddScoped<AssistantCleanupJob>();
        services.AddScoped<SftpConnectionTestJob>();
        services.AddScoped<SftpConnectionTestCleanupJob>();
        services.AddScoped<FtpsConnectionTestJob>();
        services.AddScoped<FtpsConnectionTestCleanupJob>();
        services.AddScoped<SharePointConnectionTestJob>();
        services.AddScoped<SharePointConnectionTestCleanupJob>();
        services.AddScoped<AzureBlobConnectionTestJob>();
        services.AddScoped<AzureBlobConnectionTestCleanupJob>();
        services.AddScoped<S3ConnectionTestJob>();
        services.AddScoped<S3ConnectionTestCleanupJob>();
        services.AddScoped<PrinterConnectionTestJob>();
        services.AddScoped<PrinterConnectionTestCleanupJob>();
        services.AddScoped<SignatureConnectionTestJob>();
        services.AddScoped<SignatureConnectionTestCleanupJob>();
        return services;
    }

    /// <summary>Registers the recurring jobs (idempotent; called at Worker startup).</summary>
    public static void RegisterRecurringJobs(IRecurringJobManager recurring)
    {
        ArgumentNullException.ThrowIfNull(recurring);
        recurring.AddOrUpdate<PdfPreviewCleanupJob>(PreviewCleanupJobId, j => j.RunAsync(CancellationToken.None), Cron.Hourly());
        recurring.AddOrUpdate<EmailRelayTestCleanupJob>(EmailRelayTestCleanupJobId, j => j.RunAsync(CancellationToken.None), Cron.Hourly());
        recurring.AddOrUpdate<DatabaseConnectionTestCleanupJob>(DatabaseConnectionTestCleanupJobId, j => j.RunAsync(CancellationToken.None), Cron.Hourly());
        recurring.AddOrUpdate<ApiConnectionTestCleanupJob>(ApiConnectionTestCleanupJobId, j => j.RunAsync(CancellationToken.None), Cron.Hourly());
        recurring.AddOrUpdate<SmsConnectionTestCleanupJob>(SmsConnectionTestCleanupJobId, j => j.RunAsync(CancellationToken.None), Cron.Hourly());
        recurring.AddOrUpdate<MailboxConnectionTestCleanupJob>(MailboxConnectionTestCleanupJobId, j => j.RunAsync(CancellationToken.None), Cron.Hourly());
        recurring.AddOrUpdate<AiConnectionTestCleanupJob>(AiConnectionTestCleanupJobId, j => j.RunAsync(CancellationToken.None), Cron.Hourly());
        recurring.AddOrUpdate<MappingSuggestionCleanupJob>(MappingSuggestionCleanupJobId, j => j.RunAsync(CancellationToken.None), Cron.Hourly());
        recurring.AddOrUpdate<TemplateTextCleanupJob>(TemplateTextCleanupJobId, j => j.RunAsync(CancellationToken.None), Cron.Hourly());
        recurring.AddOrUpdate<AssistantCleanupJob>(AssistantCleanupJobId, j => j.RunAsync(CancellationToken.None), Cron.Hourly());
        recurring.AddOrUpdate<SftpConnectionTestCleanupJob>(SftpConnectionTestCleanupJobId, j => j.RunAsync(CancellationToken.None), Cron.Hourly());
        recurring.AddOrUpdate<FtpsConnectionTestCleanupJob>(FtpsConnectionTestCleanupJobId, j => j.RunAsync(CancellationToken.None), Cron.Hourly());
        recurring.AddOrUpdate<SharePointConnectionTestCleanupJob>(SharePointConnectionTestCleanupJobId, j => j.RunAsync(CancellationToken.None), Cron.Hourly());
        recurring.AddOrUpdate<AzureBlobConnectionTestCleanupJob>(AzureBlobConnectionTestCleanupJobId, j => j.RunAsync(CancellationToken.None), Cron.Hourly());
        recurring.AddOrUpdate<S3ConnectionTestCleanupJob>(S3ConnectionTestCleanupJobId, j => j.RunAsync(CancellationToken.None), Cron.Hourly());
        recurring.AddOrUpdate<PrinterConnectionTestCleanupJob>(PrinterConnectionTestCleanupJobId, j => j.RunAsync(CancellationToken.None), Cron.Hourly());
        recurring.AddOrUpdate<SignatureConnectionTestCleanupJob>(SignatureConnectionTestCleanupJobId, j => j.RunAsync(CancellationToken.None), Cron.Hourly());
        recurring.AddOrUpdate<ExecutionDispatchJob>(ExecutionDispatchJobId, j => j.RunAsync(CancellationToken.None), Cron.Minutely());
    }

    public const string ExecutionDispatchJobId = "execution-dispatch";
    public const string EmailRelayTestCleanupJobId = "email-relay-test-cleanup";
    public const string DatabaseConnectionTestCleanupJobId = "database-connection-test-cleanup";
    public const string ApiConnectionTestCleanupJobId = "api-connection-test-cleanup";
    public const string SmsConnectionTestCleanupJobId = "sms-connection-test-cleanup";
    public const string MailboxConnectionTestCleanupJobId = "mailbox-connection-test-cleanup";
    public const string AiConnectionTestCleanupJobId = "ai-connection-test-cleanup";
    public const string MappingSuggestionCleanupJobId = "mapping-suggestion-cleanup";
    public const string TemplateTextCleanupJobId = "template-text-cleanup";
    public const string AssistantCleanupJobId = "assistant-cleanup";
    public const string SftpConnectionTestCleanupJobId = "sftp-connection-test-cleanup";
    public const string FtpsConnectionTestCleanupJobId = "ftps-connection-test-cleanup";
    public const string SharePointConnectionTestCleanupJobId = "sharepoint-connection-test-cleanup";
    public const string AzureBlobConnectionTestCleanupJobId = "azure-blob-connection-test-cleanup";
    public const string S3ConnectionTestCleanupJobId = "s3-connection-test-cleanup";
    public const string PrinterConnectionTestCleanupJobId = "printer-connection-test-cleanup";
    public const string SignatureConnectionTestCleanupJobId = "signature-connection-test-cleanup";

    /// <summary>The SQL that creates the Hangfire schema; used by the migration so the schema is versioned with ours.</summary>
    internal static string InstallScript() => SqlServerObjectsInstaller.GetInstallScript(Schemas.Jobs, enableHeavyMigrations: false);
}

internal sealed class HangfirePreviewJobs(IBackgroundJobClient client) : IPreviewJobs
{
    public void EnqueuePdfPreview(Guid previewId) => client.Enqueue<PdfPreviewJob>(j => j.RunAsync(previewId, CancellationToken.None));
}

/// <summary>Hangfire entry point for a PDF preview. Retries technical failures; the runner marks the last attempt failed.</summary>
public sealed class PdfPreviewJob(PdfPreviewRunner runner)
{
    [AutomaticRetry(Attempts = PdfPreviewRunner.MaxAttempts - 1, DelaysInSeconds = [2, 5], OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public Task RunAsync(Guid previewId, CancellationToken cancellationToken) => runner.RunAsync(previewId, cancellationToken);
}

public sealed class PdfPreviewCleanupJob(PdfPreviewCleanup cleanup)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(CancellationToken cancellationToken) => cleanup.RunAsync(cancellationToken);
}

internal sealed class HangfireExecutionJobs(IBackgroundJobClient client) : IExecutionJobs
{
    public void Enqueue(Guid executionId) => client.Enqueue<ExecutionJob>(j => j.RunAsync(executionId, CancellationToken.None));

    public void Schedule(Guid executionId, TimeSpan delay) => client.Schedule<ExecutionJob>(j => j.RunAsync(executionId, CancellationToken.None), delay);
}

/// <summary>
/// Hangfire entry point for an execution. Hangfire's automatic retry is off: the engine records step failures and
/// schedules its own retries (plan §6.3). If the job itself dies (e.g. the database is unreachable), the run's
/// lock expires and <see cref="ExecutionDispatcher"/> queues it again.
/// </summary>
public sealed class ExecutionJob(ExecutionEngine engine)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(Guid executionId, CancellationToken cancellationToken) => engine.RunAsync(executionId, cancellationToken);
}

internal sealed class HangfireFolderAccessJobs(IBackgroundJobClient client) : IFolderAccessJobs
{
    public void Enqueue(Guid testId) => client.Enqueue<FolderAccessTestJob>(j => j.RunAsync(testId, CancellationToken.None));
}

/// <summary>Hangfire entry point for "Test access": checks folders as the Worker's service identity. Not retried (the user can test again).</summary>
public sealed class FolderAccessTestJob(FolderAccessTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(Guid testId, CancellationToken cancellationToken) => runner.RunAsync(testId, cancellationToken);
}

internal sealed class HangfireEmailRelayTestJobs(IBackgroundJobClient client) : Verso.Application.Mail.IEmailRelayTestJobs
{
    public void Enqueue(Guid testId) => client.Enqueue<EmailRelayTestJob>(j => j.RunAsync(testId, CancellationToken.None));
}

/// <summary>Hangfire entry point for "Test connection" of an email relay: sends one test message as the Worker. Not retried (the user can test again).</summary>
public sealed class EmailRelayTestJob(Verso.Application.Mail.EmailRelayTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(Guid testId, CancellationToken cancellationToken) => runner.RunAsync(testId, cancellationToken);
}

/// <summary>Hourly: deletes email relay tests older than 24 hours.</summary>
public sealed class EmailRelayTestCleanupJob(Verso.Application.Mail.EmailRelayTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(CancellationToken cancellationToken) => runner.CleanupAsync(cancellationToken);
}

internal sealed class HangfireDatabaseConnectionTestJobs(IBackgroundJobClient client) : Verso.Application.Connections.IDatabaseConnectionTestJobs
{
    public void Enqueue(Guid testId) => client.Enqueue<DatabaseConnectionTestJob>(j => j.RunAsync(testId, CancellationToken.None));
}

/// <summary>Hangfire entry point for "Test connection" of a database connection: connects as the Worker and runs SELECT 1. Not retried (the user can test again).</summary>
public sealed class DatabaseConnectionTestJob(Verso.Application.Connections.DatabaseConnectionTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(Guid testId, CancellationToken cancellationToken) => runner.RunAsync(testId, cancellationToken);
}

/// <summary>Hourly: deletes database connection tests older than 24 hours.</summary>
public sealed class DatabaseConnectionTestCleanupJob(Verso.Application.Connections.DatabaseConnectionTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(CancellationToken cancellationToken) => runner.CleanupAsync(cancellationToken);
}

internal sealed class HangfireAiConnectionTestJobs(IBackgroundJobClient client) : Verso.Application.Connections.IAiConnectionTestJobs
{
    public void Enqueue(Guid testId) => client.Enqueue<AiConnectionTestJob>(j => j.RunAsync(testId, CancellationToken.None));
}

/// <summary>Hangfire entry point for "Test connection" of an AI connection (ADR 0087): one request with made-up text. Not retried (the user can test again).</summary>
public sealed class AiConnectionTestJob(Verso.Application.Connections.AiConnectionTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(Guid testId, CancellationToken cancellationToken) => runner.RunAsync(testId, cancellationToken);
}

/// <summary>Hourly: deletes AI connection tests older than 24 hours.</summary>
public sealed class AiConnectionTestCleanupJob(Verso.Application.Connections.AiConnectionTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(CancellationToken cancellationToken) => runner.CleanupAsync(cancellationToken);
}

internal sealed class HangfireApiConnectionTestJobs(IBackgroundJobClient client) : Verso.Application.Connections.IApiConnectionTestJobs
{
    public void Enqueue(Guid testId) => client.Enqueue<ApiConnectionTestJob>(j => j.RunAsync(testId, CancellationToken.None));
}

/// <summary>Hangfire entry point for "Test connection" of an API connection: sends the one GET as the Worker. Not retried (the user can test again).</summary>
public sealed class ApiConnectionTestJob(Verso.Application.Connections.ApiConnectionTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(Guid testId, CancellationToken cancellationToken) => runner.RunAsync(testId, cancellationToken);
}

/// <summary>Hourly: deletes API connection tests older than 24 hours.</summary>
public sealed class ApiConnectionTestCleanupJob(Verso.Application.Connections.ApiConnectionTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(CancellationToken cancellationToken) => runner.CleanupAsync(cancellationToken);
}

/// <summary>Every minute: re-queues executions whose job went missing (transactional outbox sweeper).</summary>
public sealed class ExecutionDispatchJob(ExecutionDispatcher dispatcher)
{
    [AutomaticRetry(Attempts = 0)]
    [DisableConcurrentExecution(timeoutInSeconds: 50)]
    public Task RunAsync(CancellationToken cancellationToken) => dispatcher.RunOnceAsync(cancellationToken);
}

internal sealed class HangfireSmsConnectionTestJobs(IBackgroundJobClient client) : Verso.Application.Connections.ISmsConnectionTestJobs
{
    public void Enqueue(Guid testId) => client.Enqueue<SmsConnectionTestJob>(j => j.RunAsync(testId, CancellationToken.None));
}

/// <summary>Hangfire entry point for "Test connection" of an SMS connection: sends the one real SMS as the Worker. Never retried: a retry could send a second message.</summary>
public sealed class SmsConnectionTestJob(Verso.Application.Connections.SmsConnectionTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(Guid testId, CancellationToken cancellationToken) => runner.RunAsync(testId, cancellationToken);
}

/// <summary>Hourly: deletes SMS connection tests older than 24 hours.</summary>
public sealed class SmsConnectionTestCleanupJob(Verso.Application.Connections.SmsConnectionTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(CancellationToken cancellationToken) => runner.CleanupAsync(cancellationToken);
}

internal sealed class HangfireMailboxConnectionTestJobs(IBackgroundJobClient client) : Verso.Application.Mailboxes.IMailboxConnectionTestJobs
{
    public void Enqueue(Guid testId) => client.Enqueue<MailboxConnectionTestJob>(j => j.RunAsync(testId, CancellationToken.None));
}

/// <summary>Hangfire entry point for "Test connection" of a mailbox connection: signs in as the Worker and lists the folders only. Not retried (the user can test again).</summary>
public sealed class MailboxConnectionTestJob(Verso.Application.Mailboxes.MailboxConnectionTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(Guid testId, CancellationToken cancellationToken) => runner.RunAsync(testId, cancellationToken);
}

/// <summary>Hourly: deletes mailbox connection tests older than 24 hours.</summary>
public sealed class MailboxConnectionTestCleanupJob(Verso.Application.Mailboxes.MailboxConnectionTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(CancellationToken cancellationToken) => runner.CleanupAsync(cancellationToken);
}

internal sealed class HangfireSftpConnectionTestJobs(IBackgroundJobClient client) : Verso.Application.Sftp.ISftpConnectionTestJobs
{
    public void Enqueue(Guid testId) => client.Enqueue<SftpConnectionTestJob>(j => j.RunAsync(testId, CancellationToken.None));
}

/// <summary>Hangfire entry point for "Test connection" of an SFTP connection (ADR 0040): checks the host key, signs in and counts the root entries. Not retried (the user can test again).</summary>
public sealed class SftpConnectionTestJob(Verso.Application.Sftp.SftpConnectionTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(Guid testId, CancellationToken cancellationToken) => runner.RunAsync(testId, cancellationToken);
}

/// <summary>Hourly: deletes SFTP connection tests older than 24 hours.</summary>
public sealed class SftpConnectionTestCleanupJob(Verso.Application.Sftp.SftpConnectionTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(CancellationToken cancellationToken) => runner.CleanupAsync(cancellationToken);
}

internal sealed class HangfireSignatureConnectionTestJobs(IBackgroundJobClient client) : Verso.Application.Signatures.ISignatureConnectionTestJobs
{
    public void Enqueue(Guid testId) => client.Enqueue<SignatureConnectionTestJob>(j => j.RunAsync(testId, CancellationToken.None));
}

/// <summary>Hangfire entry point for "Test connection" of an e-signature connection (ADR 0042): signs in to DocuSign and reads the account. Not retried (the user can test again).</summary>
public sealed class SignatureConnectionTestJob(Verso.Application.Signatures.SignatureConnectionTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(Guid testId, CancellationToken cancellationToken) => runner.RunAsync(testId, cancellationToken);
}

/// <summary>Hourly: deletes e-signature connection tests older than 24 hours.</summary>
public sealed class SignatureConnectionTestCleanupJob(Verso.Application.Signatures.SignatureConnectionTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(CancellationToken cancellationToken) => runner.CleanupAsync(cancellationToken);
}

internal sealed class HangfireMappingSuggestionJobs(IBackgroundJobClient client) : Verso.Application.Connections.IMappingSuggestionJobs
{
    public void Enqueue(Guid suggestionId) => client.Enqueue<MappingSuggestionJob>(j => j.RunAsync(suggestionId, CancellationToken.None));
}

/// <summary>Hangfire entry point for Suggest mappings (ADR 0031): one model call as the Worker. Not retried (the author can ask again).</summary>
public sealed class MappingSuggestionJob(Verso.Application.Connections.MappingSuggestionRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(Guid suggestionId, CancellationToken cancellationToken) => runner.RunAsync(suggestionId, cancellationToken);
}

/// <summary>Hourly: deletes mapping suggestion requests older than 24 hours.</summary>
public sealed class MappingSuggestionCleanupJob(Verso.Application.Connections.MappingSuggestionRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(CancellationToken cancellationToken) => runner.CleanupAsync(cancellationToken);
}

internal sealed class HangfireTemplateTextJobs(IBackgroundJobClient client) : Verso.Application.Templates.ITemplateTextJobs
{
    public void Enqueue(Guid requestId) => client.Enqueue<TemplateTextJob>(j => j.RunAsync(requestId, CancellationToken.None));
}

/// <summary>Hangfire entry point for Write with AI (ADR 0093): one model call as the Worker. Not retried (the author can ask again).</summary>
public sealed class TemplateTextJob(Verso.Application.Templates.TemplateTextRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(Guid requestId, CancellationToken cancellationToken) => runner.RunAsync(requestId, cancellationToken);
}

/// <summary>Hourly: deletes Write with AI requests older than 24 hours.</summary>
public sealed class TemplateTextCleanupJob(Verso.Application.Templates.TemplateTextRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(CancellationToken cancellationToken) => runner.CleanupAsync(cancellationToken);
}

internal sealed class HangfireAssistantJobs(IBackgroundJobClient client) : Verso.Application.Assistant.IAssistantJobs
{
    public void Enqueue(Guid messageId) => client.Enqueue<AssistantJob>(j => j.RunAsync(messageId, CancellationToken.None));
}

/// <summary>Hangfire entry point for the Assistant (ADR 0045): one model call as the Worker. Not retried (the person can ask again).</summary>
public sealed class AssistantJob(Verso.Application.Assistant.AssistantRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(Guid messageId, CancellationToken cancellationToken) => runner.RunAsync(messageId, cancellationToken);
}

/// <summary>Hourly: deletes Assistant questions and answers older than 24 hours.</summary>
public sealed class AssistantCleanupJob(Verso.Application.Assistant.AssistantRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(CancellationToken cancellationToken) => runner.CleanupAsync(cancellationToken);
}

internal sealed class HangfirePrinterConnectionTestJobs(IBackgroundJobClient client) : Verso.Application.Printing.IPrinterConnectionTestJobs
{
    public void Enqueue(Guid testId) => client.Enqueue<PrinterConnectionTestJob>(j => j.RunAsync(testId, CancellationToken.None));
}

/// <summary>Hangfire entry point for "Test connection" of a printer (ADR 0084): asks what it offers, prints nothing. Not retried (the user can test again).</summary>
public sealed class PrinterConnectionTestJob(Verso.Application.Printing.PrinterConnectionTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(Guid testId, CancellationToken cancellationToken) => runner.RunAsync(testId, cancellationToken);
}

/// <summary>Hourly: deletes printer connection tests older than 24 hours.</summary>
public sealed class PrinterConnectionTestCleanupJob(Verso.Application.Printing.PrinterConnectionTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(CancellationToken cancellationToken) => runner.CleanupAsync(cancellationToken);
}

internal sealed class HangfireSharePointConnectionTestJobs(IBackgroundJobClient client) : Verso.Application.SharePoint.ISharePointConnectionTestJobs
{
    public void Enqueue(Guid testId) => client.Enqueue<SharePointConnectionTestJob>(j => j.RunAsync(testId, CancellationToken.None));
}

/// <summary>Hangfire entry point for "Test connection" of a SharePoint connection (ADR 0097): signs in and looks at the allowed sites. Not retried (the user can test again).</summary>
public sealed class SharePointConnectionTestJob(Verso.Application.SharePoint.SharePointConnectionTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(Guid testId, CancellationToken cancellationToken) => runner.RunAsync(testId, cancellationToken);
}

/// <summary>Hourly: deletes SharePoint connection tests older than 24 hours.</summary>
public sealed class SharePointConnectionTestCleanupJob(Verso.Application.SharePoint.SharePointConnectionTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(CancellationToken cancellationToken) => runner.CleanupAsync(cancellationToken);
}

internal sealed class HangfireAzureBlobConnectionTestJobs(IBackgroundJobClient client) : Verso.Application.AzureBlob.IAzureBlobConnectionTestJobs
{
    public void Enqueue(Guid testId) => client.Enqueue<AzureBlobConnectionTestJob>(j => j.RunAsync(testId, CancellationToken.None));
}

/// <summary>Hangfire entry point for "Test connection" of an Azure Blob connection (ADR 0098): signs in and lists one entry of each allowed container. Not retried (the user can test again).</summary>
public sealed class AzureBlobConnectionTestJob(Verso.Application.AzureBlob.AzureBlobConnectionTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(Guid testId, CancellationToken cancellationToken) => runner.RunAsync(testId, cancellationToken);
}

/// <summary>Hourly: deletes Azure Blob connection tests older than 24 hours.</summary>
public sealed class AzureBlobConnectionTestCleanupJob(Verso.Application.AzureBlob.AzureBlobConnectionTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(CancellationToken cancellationToken) => runner.CleanupAsync(cancellationToken);
}

internal sealed class HangfireS3ConnectionTestJobs(IBackgroundJobClient client) : Verso.Application.S3.IS3ConnectionTestJobs
{
    public void Enqueue(Guid testId) => client.Enqueue<S3ConnectionTestJob>(j => j.RunAsync(testId, CancellationToken.None));
}

/// <summary>Hangfire entry point for "Test connection" of an Amazon S3 connection (ADR 0099): lists one entry of each allowed bucket. Not retried (the user can test again).</summary>
public sealed class S3ConnectionTestJob(Verso.Application.S3.S3ConnectionTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(Guid testId, CancellationToken cancellationToken) => runner.RunAsync(testId, cancellationToken);
}

/// <summary>Hourly: deletes Amazon S3 connection tests older than 24 hours.</summary>
public sealed class S3ConnectionTestCleanupJob(Verso.Application.S3.S3ConnectionTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(CancellationToken cancellationToken) => runner.CleanupAsync(cancellationToken);
}

internal sealed class HangfireFtpsConnectionTestJobs(IBackgroundJobClient client) : Verso.Application.Ftps.IFtpsConnectionTestJobs
{
    public void Enqueue(Guid testId) => client.Enqueue<FtpsConnectionTestJob>(j => j.RunAsync(testId, CancellationToken.None));
}

/// <summary>Hangfire entry point for "Test connection" of an FTPS connection (ADR 0064): checks the certificate, signs in and counts the entries. Not retried (the user can test again).</summary>
public sealed class FtpsConnectionTestJob(Verso.Application.Ftps.FtpsConnectionTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(Guid testId, CancellationToken cancellationToken) => runner.RunAsync(testId, cancellationToken);
}

/// <summary>Hourly: deletes FTPS connection tests older than 24 hours.</summary>
public sealed class FtpsConnectionTestCleanupJob(Verso.Application.Ftps.FtpsConnectionTestRunner runner)
{
    [AutomaticRetry(Attempts = 0)]
    public Task RunAsync(CancellationToken cancellationToken) => runner.CleanupAsync(cancellationToken);
}
