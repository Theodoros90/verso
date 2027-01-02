using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Verso.Application;
using Verso.Application.Executions;
using Verso.Application.Ingestion;
using Verso.Infrastructure.Ingestion;
using Verso.Infrastructure.Persistence;

namespace Verso.Infrastructure;

public static class DependencyInjection
{
    public const string ConnectionStringName = "Verso";

    /// <summary>SQL Server 2022 (approved target). Keeps EF from generating SQL newer servers only understand.</summary>
    private const int SqlServerCompatibilityLevel = 160;

    public static IServiceCollection AddVersoPersistence(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString(ConnectionStringName);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                $"Connection string '{ConnectionStringName}' is not configured. " +
                "Set it in appsettings.Development.json, user secrets, or the environment variable ConnectionStrings__Verso. See docs/setup.md.");
        }

        services.AddDbContext<VersoDbContext>(options => options.UseSqlServer(
            connectionString,
            sql => sql.UseCompatibilityLevel(SqlServerCompatibilityLevel)));
        services.AddScoped<IVersoDbContext>(sp => sp.GetRequiredService<VersoDbContext>());
        services.AddScoped<Application.Executions.IDedupKeys, DedupKeyStore>(); // Deduplicate keys in Verso's own database (ADR 0033); used by the Worker's engine

        // Encrypts the passwords Verso stores (ADR 0015). The master key comes from the environment or a secret store, never from the database.
        services.AddSingleton<Application.Mail.ISecretProtector>(new Security.AesGcmSecretProtector(configuration["Secrets:MasterKey"]));
        services.AddSingleton<Application.Executions.IPdfPasswords>(new Security.MasterKeyPdfPasswords(configuration["Secrets:MasterKey"]));
        services.AddSingleton<Application.Forms.IFormLinkKeys>(new Security.MasterKeyFormLinks(configuration["Secrets:MasterKey"])); // ADR 0071
        services.AddSingleton(Options.Create(PublicFormOptionsFrom(configuration))); // ADR 0071

        services.AddSingleton(Options.Create(UploadOptionsFrom(configuration)));

        return services;
    }

    /// <summary>Worker only: the print queues (<c>Print:Queues:{key}:Path</c>) of the Print queue step. The API never writes to them.</summary>
    public static IServiceCollection AddVersoPrintSpooler(this IServiceCollection services, IConfiguration configuration)
    {
        var options = new Print.PrintOptions();
        foreach (var child in configuration.GetSection(Print.PrintOptions.Section).GetSection(nameof(Print.PrintOptions.Queues)).GetChildren())
        {
            options.Queues[child.Key] = new Print.PrintQueueOptions
            {
                Name = child[nameof(Print.PrintQueueOptions.Name)] ?? "",
                Path = child[nameof(Print.PrintQueueOptions.Path)] ?? "",
            };
        }

        services.AddSingleton(Options.Create(options));
        services.AddSingleton<IPrintSpooler, Print.FolderPrintSpooler>();
        return services;
    }

    /// <summary>Worker only: the seals (<c>Sealing:Seals:{key}</c>) of the Seal PDF step (ADR 0085). The API never touches a certificate.</summary>
    public static IServiceCollection AddVersoSealing(this IServiceCollection services, IConfiguration configuration)
    {
        var options = new Sealing.SealingOptions();
        foreach (var child in configuration.GetSection(Sealing.SealingOptions.Section).GetSection(nameof(Sealing.SealingOptions.Seals)).GetChildren())
        {
            var location = child[nameof(Sealing.SealOptions.StoreLocation)];
            options.Seals[child.Key] = new Sealing.SealOptions
            {
                Thumbprint = child[nameof(Sealing.SealOptions.Thumbprint)] ?? "",
                StoreLocation = string.IsNullOrEmpty(location) || location == "LocalMachine" ? System.Security.Cryptography.X509Certificates.StoreLocation.LocalMachine
                    : location == "CurrentUser" ? System.Security.Cryptography.X509Certificates.StoreLocation.CurrentUser
                    : throw new InvalidOperationException($"Sealing:Seals:{child.Key}:StoreLocation must be LocalMachine or CurrentUser."),
                TimestampUrl = child[nameof(Sealing.SealOptions.TimestampUrl)] ?? "",
                Workflows = [.. child.GetSection(nameof(Sealing.SealOptions.Workflows)).GetChildren().Select(c => c.Value ?? "").Where(v => v.Length > 0)],
            };
        }

        services.AddSingleton(Options.Create(options));
        services.AddSingleton<Sealing.ISealCertificates, Sealing.WindowsSealCertificates>();
        services.AddSingleton<Sealing.ITimestampClient, Sealing.HttpTimestampClient>();
        services.AddSingleton<Sealing.CertificatePdfSeals>();
        services.AddSingleton<Application.Sealing.IPdfSeals>(sp => sp.GetRequiredService<Sealing.CertificatePdfSeals>());
        return services;
    }

    /// <summary>Worker only: the local locations (<c>FileOutput:Locations:{key}:Path</c>) of the Write metadata file step (ADR 0046). The API never writes to them.</summary>
    public static IServiceCollection AddVersoFileOutput(this IServiceCollection services, IConfiguration configuration)
    {
        var options = new Ingestion.FileOutputOptions();
        foreach (var child in configuration.GetSection(Ingestion.FileOutputOptions.Section).GetSection(nameof(Ingestion.FileOutputOptions.Locations)).GetChildren())
        {
            options.Locations[child.Key] = new Ingestion.FileOutputLocation
            {
                Name = child[nameof(Ingestion.FileOutputLocation.Name)] ?? "",
                Path = child[nameof(Ingestion.FileOutputLocation.Path)] ?? "",
            };
        }

        services.AddSingleton(Options.Create(options));
        services.AddSingleton<IMetadataFolderWriter, Ingestion.LocalMetadataFolderWriter>();
        return services;
    }

    /// <summary>Worker only: the SMTP relay of the Send email step (<c>Email</c> section). The API never sends mail.</summary>
    public static IServiceCollection AddVersoEmail(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(Email.EmailOptions.Section);
        var options = ReadEmailRelay(section);
        foreach (var child in section.GetSection(nameof(Email.EmailOptions.Relays)).GetChildren())
        {
            options.Relays[child.Key] = ReadEmailRelay(child);
        }

        services.AddSingleton(Options.Create(options));
        services.AddSingleton<Application.Mail.IEmailRelayStore, Email.EmailRelayStore>();
        services.AddSingleton<IEmailSender, Email.SmtpEmailSender>();
        return services;
    }

    /// <summary>One relay's settings: the top-level <c>Email</c> section is the relay <c>default</c>, each <c>Email:Relays:{key}</c> another (ADR 0006 addendum 1).</summary>
    /// <summary>Worker only: connects to administrator-created SQL Server connections for "Test connection" (ADR 0016). Optional <c>DatabaseConnections:AllowedServers</c> limits the hosts.</summary>
    public static IServiceCollection AddVersoDatabaseConnections(this IServiceCollection services, IConfiguration configuration)
    {
        var options = new Application.Connections.DatabaseConnectionOptions
        {
            AllowedServers = [.. configuration.GetSection(Application.Connections.DatabaseConnectionOptions.Section).GetSection(nameof(Application.Connections.DatabaseConnectionOptions.AllowedServers)).GetChildren().Select(c => c.Value ?? "").Where(v => v.Length > 0)],
        };
        services.AddSingleton(options);
        services.AddSingleton<Application.Connections.IProviderProbe, Connections.SqlServerProbe>(); // SQL Server; the other providers come from Verso.Databases
        services.AddSingleton<Application.Connections.IDatabaseProbe, Connections.DatabaseProbeRouter>();
        services.AddSingleton<Application.Connections.IProviderQueryRunner, Connections.SqlServerQueryRunner>(); // Query database step; the other providers come from Verso.Databases
        services.AddScoped<Application.Connections.IDatabaseQuery, Application.Connections.DatabaseQueryService>(); // scoped: it reads the database through the scoped context
        services.AddSingleton<Application.Connections.IProviderWriteRunner, Connections.SqlServerWriteRunner>(); // Write to database step; the other providers come from Verso.Databases
        services.AddScoped<Application.Connections.DatabaseConnectionResolver>(); // scoped: the scoped context
        services.AddScoped<Application.Connections.IDatabaseWrite, Application.Connections.DatabaseWriteService>();

        // The Database query input's scheduled poll (ADR 0025, section DatabaseInput): retry interval after a failed poll and the poll lease.
        var inputSection = configuration.GetSection(Application.Ingestion.DatabaseInputOptions.Section);
        var input = new Application.Ingestion.DatabaseInputOptions();
        if (TimeSpan.TryParse(inputSection[nameof(input.RetryInterval)], CultureInfo.InvariantCulture, out var retry) && retry > TimeSpan.Zero)
        {
            input.RetryInterval = retry;
        }

        if (TimeSpan.TryParse(inputSection[nameof(input.Lease)], CultureInfo.InvariantCulture, out var lease) && lease > TimeSpan.Zero)
        {
            input.Lease = lease;
        }

        services.AddSingleton(input);
        services.AddScoped<Application.Ingestion.DatabasePolling>();

        // The ERP connector's scheduled poll (ADR 0096, section ErpInput): retry interval after a failed poll and the poll lease.
        var erpSection = configuration.GetSection(Application.Ingestion.ErpInputOptions.Section);
        var erp = new Application.Ingestion.ErpInputOptions();
        if (TimeSpan.TryParse(erpSection[nameof(erp.RetryInterval)], CultureInfo.InvariantCulture, out var erpRetry) && erpRetry > TimeSpan.Zero)
        {
            erp.RetryInterval = erpRetry;
        }

        if (TimeSpan.TryParse(erpSection[nameof(erp.Lease)], CultureInfo.InvariantCulture, out var erpLease) && erpLease > TimeSpan.Zero)
        {
            erp.Lease = erpLease;
        }

        services.AddSingleton(erp);
        services.AddScoped<Application.Ingestion.ErpPolling>();

        // The Scheduled trigger (ADR 0026, section ScheduledTrigger): retry interval after a run could not be started, and the lease.
        var scheduleSection = configuration.GetSection(Application.Ingestion.ScheduledTriggerOptions.Section);
        var schedule = new Application.Ingestion.ScheduledTriggerOptions();
        if (TimeSpan.TryParse(scheduleSection[nameof(schedule.RetryInterval)], CultureInfo.InvariantCulture, out var scheduleRetry) && scheduleRetry > TimeSpan.Zero)
        {
            schedule.RetryInterval = scheduleRetry;
        }

        if (TimeSpan.TryParse(scheduleSection[nameof(schedule.Lease)], CultureInfo.InvariantCulture, out var scheduleLease) && scheduleLease > TimeSpan.Zero)
        {
            schedule.Lease = scheduleLease;
        }

        services.AddSingleton(schedule);
        services.AddScoped<Application.Ingestion.ScheduledTriggerPolling>();
        return services;
    }

    /// <summary>Worker only: the optional <c>MailboxConnections:AllowedServers</c> limit on the IMAP / POP3 hosts the Worker may connect to (ADR 0024). The readers come from Verso.Mailboxes.</summary>
    public static IServiceCollection AddVersoMailboxConnections(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(new Application.Mailboxes.MailboxConnectionOptions
        {
            AllowedServers = [.. configuration.GetSection(Application.Mailboxes.MailboxConnectionOptions.Section).GetSection(nameof(Application.Mailboxes.MailboxConnectionOptions.AllowedServers)).GetChildren().Select(c => c.Value ?? "").Where(v => v.Length > 0)],
        });

        // The Email inbox poll (section Mailbox): interval, per-poll limits, the largest message and how long staged attachments are kept.
        var section = configuration.GetSection(Application.Mailboxes.MailboxPollingOptions.Section);
        var polling = new Application.Mailboxes.MailboxPollingOptions();
        if (TimeSpan.TryParse(section[nameof(polling.PollInterval)], CultureInfo.InvariantCulture, out var interval) && interval > TimeSpan.Zero)
        {
            polling.PollInterval = interval;
        }

        if (TimeSpan.TryParse(section[nameof(polling.Retention)], CultureInfo.InvariantCulture, out var retention) && retention > TimeSpan.Zero)
        {
            polling.Retention = retention;
        }

        if (int.TryParse(section[nameof(polling.MaxMessagesPerPoll)], CultureInfo.InvariantCulture, out var perPoll) && perPoll > 0)
        {
            polling.MaxMessagesPerPoll = perPoll;
        }

        if (int.TryParse(section[nameof(polling.MaxAttachmentsPerEmail)], CultureInfo.InvariantCulture, out var perEmail) && perEmail > 0)
        {
            polling.MaxAttachmentsPerEmail = perEmail;
        }

        if (long.TryParse(section[nameof(polling.MaxMessageBytes)], CultureInfo.InvariantCulture, out var maxMessage) && maxMessage > 0)
        {
            polling.MaxMessageBytes = maxMessage;
        }

        services.AddSingleton(polling);
        services.AddScoped<Application.Mailboxes.MailboxPolling>();
        return services;
    }

    /// <summary>Worker only: calls the HTTP APIs an administrator creates in Configuration: "Test connection" (ADR 0017), the GET of the Fetch from API step, the POST of the Deliver via API step (ADR 0041) and the model call of the Extract fields step (ADR 0027). Optional <c>ApiConnections:AllowedHosts</c> limits the hosts.</summary>
    public static IServiceCollection AddVersoApiConnections(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(new Application.Connections.ApiConnectionOptions
        {
            AllowedHosts = [.. configuration.GetSection(Application.Connections.ApiConnectionOptions.Section).GetSection(nameof(Application.Connections.ApiConnectionOptions.AllowedHosts)).GetChildren().Select(c => c.Value ?? "").Where(v => v.Length > 0)],
        });
        services.AddSingleton<Application.Connections.IApiProbe>(new Connections.HttpApiProbe());
        // The Fetch from API step (one GET per run step); the service is scoped because it reads the connection through the scoped db context.
        services.AddSingleton<Application.Connections.IApiFetchSender>(new Connections.HttpApiFetchSender());
        services.AddScoped<Application.Connections.IApiFetch, Application.Connections.ApiFetchService>();
        // The Deliver via API step (ADR 0041): one POST per run step, only through connections that allow sending, never retried.
        services.AddSingleton<Application.Connections.IApiDeliverySender>(new Connections.HttpApiDeliverySender());
        services.AddScoped<Application.Connections.IApiDelivery, Application.Connections.ApiDeliveryService>();
        // The Call SOAP service step (ADR 0082): one POST per attempt, only through connections that allow sending.
        services.AddSingleton<Application.Connections.ISoapSender>(new Connections.HttpSoapSender());
        services.AddScoped<Application.Connections.ISoapCall, Application.Connections.SoapCallService>();
        // Event webhooks (ADR 0083): the messages about finished and waiting runs, only through connections that allow sending.
        services.AddSingleton<Application.Webhooks.IWebhookSender>(new Connections.HttpWebhookSender());
        services.AddScoped<Application.Webhooks.WebhookSending>();
        // The Extract fields step (ADR 0027): one chat-completions POST to a model server behind an API connection. The service also needs an IPdfTextReader,
        // which the Worker registers (PdfPig, Verso.Rendering.PdfCombine).
        var ai = configuration.GetSection(Application.Connections.AiConnectionOptions.Section);
        services.AddSingleton(Application.Connections.AiConnectionOptions.Create(
            ai[nameof(Application.Connections.AiConnectionOptions.CloudEnabled)],
            ai.GetSection(nameof(Application.Connections.AiConnectionOptions.InternalNetworks)).GetChildren().Select(c => c.Value ?? ""),
            ai.GetSection(nameof(Application.Connections.AiConnectionOptions.CloudProviders)).GetChildren().Select(c => c.Value ?? "")));
        var chat = new Connections.HttpAiChatSender();
        services.AddSingleton<Application.Connections.IGuardedAiChatSender>(chat);
        services.AddSingleton<Application.Connections.IAiChatSender>(chat);
        services.AddScoped<Application.Connections.IAiExtract, Application.Connections.AiExtractService>();
        return services;
    }

    /// <summary>
    /// Worker only, Development only (ADR 0027 addendum 1): when <c>AiExtract:DevModelUrl</c> is set, the Extract fields step sends its request to that local
    /// model server (loopback only) instead of the step's API connection. Outside Development a set value is an error: the Worker must not start.
    /// Returns the address in use (for a startup warning), or null when the setting is empty.
    /// </summary>
    public static string? AddVersoAiExtractDevModel(this IServiceCollection services, IConfiguration configuration, bool isDevelopment)
    {
        var url = configuration.GetSection(Application.Connections.AiExtractDevModel.Section)[Application.Connections.AiExtractDevModel.Key];
        var (model, problem) = Application.Connections.AiExtractDevModel.Create(url, isDevelopment);
        if (problem is not null)
        {
            throw new InvalidOperationException(problem);
        }

        if (model is null)
        {
            return null;
        }

        services.AddSingleton(model);
        services.AddSingleton<Application.Connections.IAiChatSender>(new Connections.LocalDevChatSender()); // replaces the guarded sender for this one step
        return model.ToString();
    }

    /// <summary>Worker only: sends the one real SMS of "Test connection" and of the Send SMS step through the SMS connections an administrator creates in Configuration (ADR 0018). Optional <c>SmsConnections:AllowedHosts</c> limits the hosts.</summary>
    public static IServiceCollection AddVersoSmsConnections(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(new Application.Connections.SmsConnectionOptions
        {
            AllowedHosts = [.. configuration.GetSection(Application.Connections.SmsConnectionOptions.Section).GetSection(nameof(Application.Connections.SmsConnectionOptions.AllowedHosts)).GetChildren().Select(c => c.Value ?? "").Where(v => v.Length > 0)],
        });
        services.AddSingleton<Application.Connections.ISmsProbe>(new Connections.BrevoSmsProbe());
        // The Send SMS step (one SMS per run step, never retried); the service is scoped because it reads the connection through the scoped db context.
        services.AddSingleton<Application.Connections.ISmsSender>(new Connections.HttpSmsSender());
        services.AddScoped<Application.Connections.ISmsSend, Application.Connections.SmsSendService>();
        return services;
    }

    /// <summary>
    /// Worker only: the optional <c>SftpConnections:AllowedServers</c> limit, Test connection and the Upload to SFTP step (ADR 0040). The SSH.NET client
    /// (<see cref="Application.Sftp.ISftpClient"/>) comes from Verso.Sftp.
    /// </summary>
    public static IServiceCollection AddVersoSftpConnections(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(new Application.Sftp.SftpConnectionOptions
        {
            AllowedServers = [.. configuration.GetSection(Application.Sftp.SftpConnectionOptions.Section).GetSection(nameof(Application.Sftp.SftpConnectionOptions.AllowedServers)).GetChildren().Select(c => c.Value ?? "").Where(v => v.Length > 0)],
        });
        services.AddScoped<Application.Sftp.SftpConnectionTestRunner>();
        // The Upload to SFTP step (one file per run step, never repeated once renamed); scoped because it reads the connection through the scoped db context.
        services.AddScoped<Application.Sftp.ISftpUpload, Application.Sftp.SftpUploadService>();

        // The SFTP folder input (ADR 0044, section SftpInput): per-poll limits, the largest file, how old a file must be, and the lease.
        var inputSection = configuration.GetSection(Application.Sftp.SftpInputOptions.Section);
        var input = new Application.Sftp.SftpInputOptions();
        if (int.TryParse(inputSection[nameof(input.MaxFilesPerPoll)], CultureInfo.InvariantCulture, out var perPoll) && perPoll > 0)
        {
            input.MaxFilesPerPoll = perPoll;
        }

        if (int.TryParse(inputSection[nameof(input.MaxListedPerPoll)], CultureInfo.InvariantCulture, out var listed) && listed > 0)
        {
            input.MaxListedPerPoll = listed;
        }

        if (long.TryParse(inputSection[nameof(input.MaxFileBytes)], CultureInfo.InvariantCulture, out var maxFile) && maxFile > 0)
        {
            input.MaxFileBytes = maxFile;
        }

        if (TimeSpan.TryParse(inputSection[nameof(input.MinFileAge)], CultureInfo.InvariantCulture, out var age) && age >= TimeSpan.Zero)
        {
            input.MinFileAge = age;
        }

        if (TimeSpan.TryParse(inputSection[nameof(input.Lease)], CultureInfo.InvariantCulture, out var lease) && lease > TimeSpan.Zero)
        {
            input.Lease = lease;
        }

        services.AddSingleton(input);
        services.AddScoped<Application.Sftp.SftpFolderPolling>();
        return services;
    }

    /// <summary>
    /// Worker only: the optional <c>FtpsConnections:AllowedServers</c> limit, Test connection and the FTPS folder input (ADR 0064, section <c>FtpsInput</c>
    /// with the limits of the SFTP folder input). The FluentFTP client (<see cref="Application.Ftps.IFtpsClient"/>) comes from Verso.Ftp.
    /// </summary>
    public static IServiceCollection AddVersoFtpsConnections(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(new Application.Ftps.FtpsConnectionOptions
        {
            AllowedServers = [.. configuration.GetSection(Application.Ftps.FtpsConnectionOptions.Section).GetSection(nameof(Application.Ftps.FtpsConnectionOptions.AllowedServers)).GetChildren().Select(c => c.Value ?? "").Where(v => v.Length > 0)],
        });
        services.AddScoped<Application.Ftps.FtpsConnectionTestRunner>();
        services.AddScoped<Application.Ftps.IFtpsUpload, Application.Ftps.FtpsUploadService>(); // Upload to FTPS step (ADR 0080)

        var inputSection = configuration.GetSection(Application.Ftps.FtpsInputOptions.Section);
        var input = new Application.Ftps.FtpsInputOptions();
        if (int.TryParse(inputSection[nameof(input.MaxFilesPerPoll)], CultureInfo.InvariantCulture, out var perPoll) && perPoll > 0)
        {
            input.MaxFilesPerPoll = perPoll;
        }

        if (int.TryParse(inputSection[nameof(input.MaxListedPerPoll)], CultureInfo.InvariantCulture, out var listed) && listed > 0)
        {
            input.MaxListedPerPoll = listed;
        }

        if (long.TryParse(inputSection[nameof(input.MaxFileBytes)], CultureInfo.InvariantCulture, out var maxFile) && maxFile > 0)
        {
            input.MaxFileBytes = maxFile;
        }

        if (TimeSpan.TryParse(inputSection[nameof(input.MinFileAge)], CultureInfo.InvariantCulture, out var age) && age >= TimeSpan.Zero)
        {
            input.MinFileAge = age;
        }

        if (TimeSpan.TryParse(inputSection[nameof(input.Lease)], CultureInfo.InvariantCulture, out var lease) && lease > TimeSpan.Zero)
        {
            input.Lease = lease;
        }

        services.AddSingleton(input);
        services.AddScoped<Application.Ftps.FtpsFolderPolling>();
        return services;
    }

    /// <summary>
    /// Worker only: Test connection of Azure Blob connections, the Azure Blob input and the Get Azure Blob file step (ADR 0098, section <c>AzureBlobInput</c>), through Azure's REST API
    /// with <c>HttpClient</c>.
    /// </summary>
    public static IServiceCollection AddVersoAzureBlob(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(Application.AzureBlob.AzureBlobInputOptions.Section);
        var input = new Application.AzureBlob.AzureBlobInputOptions();
        if (int.TryParse(section[nameof(input.MaxFilesPerPoll)], CultureInfo.InvariantCulture, out var perPoll) && perPoll > 0)
        {
            input.MaxFilesPerPoll = perPoll;
        }

        if (TimeSpan.TryParse(section[nameof(input.Lease)], CultureInfo.InvariantCulture, out var lease) && lease > TimeSpan.Zero)
        {
            input.Lease = lease;
        }

        services.AddSingleton(input);
        services.AddSingleton<Application.AzureBlob.IAzureBlobClient>(_ => new AzureBlob.AzureBlobClient());
        services.AddScoped<Application.AzureBlob.AzureBlobConnectionTestRunner>();
        services.AddScoped<Application.AzureBlob.AzureBlobFolderPolling>();
        services.AddScoped<Application.AzureBlob.IAzureBlobFileFetch, Application.AzureBlob.AzureBlobFileFetch>(); // Get Azure Blob file step
        return services;
    }

    /// <summary>
    /// Worker only: Test connection of Amazon S3 connections, the Amazon S3 input and the Get S3 file step (ADR 0099, section <c>S3Input</c>), through S3's REST API with <c>HttpClient</c>.
    /// </summary>
    public static IServiceCollection AddVersoS3(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(Application.S3.S3InputOptions.Section);
        var input = new Application.S3.S3InputOptions();
        if (int.TryParse(section[nameof(input.MaxFilesPerPoll)], CultureInfo.InvariantCulture, out var perPoll) && perPoll > 0)
        {
            input.MaxFilesPerPoll = perPoll;
        }

        if (TimeSpan.TryParse(section[nameof(input.Lease)], CultureInfo.InvariantCulture, out var lease) && lease > TimeSpan.Zero)
        {
            input.Lease = lease;
        }

        services.AddSingleton(input);
        services.AddSingleton<Application.S3.IS3Client>(_ => new S3.S3Client());
        services.AddScoped<Application.S3.S3ConnectionTestRunner>();
        services.AddScoped<Application.S3.S3FolderPolling>();
        services.AddScoped<Application.S3.IS3FileFetch, Application.S3.S3FileFetch>(); // Get S3 file step
        return services;
    }

    /// <summary>
    /// Worker only: Test connection of SharePoint connections, the SharePoint folder and list inputs, and the steps that read SharePoint (ADR 0097, section <c>SharePointInput</c>), through
    /// Microsoft Graph with <c>HttpClient</c>.
    /// </summary>
    public static IServiceCollection AddVersoSharePoint(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(Application.SharePoint.SharePointInputOptions.Section);
        var input = new Application.SharePoint.SharePointInputOptions();
        if (int.TryParse(section[nameof(input.MaxFilesPerPoll)], CultureInfo.InvariantCulture, out var perPoll) && perPoll > 0)
        {
            input.MaxFilesPerPoll = perPoll;
        }

        if (TimeSpan.TryParse(section[nameof(input.Lease)], CultureInfo.InvariantCulture, out var lease) && lease > TimeSpan.Zero)
        {
            input.Lease = lease;
        }

        services.AddSingleton(input);
        services.AddSingleton<Application.SharePoint.ISharePointClient>(_ => new SharePoint.GraphSharePointClient());
        services.AddScoped<Application.SharePoint.SharePointConnectionTestRunner>();
        services.AddScoped<Application.SharePoint.SharePointFolderPolling>();
        services.AddScoped<Application.SharePoint.SharePointListPolling>();
        services.AddScoped<Application.SharePoint.ISharePointLookup, Application.SharePoint.SharePointLookup>(); // Lookup / enrich data, source SharePoint list
        services.AddScoped<Application.SharePoint.ISharePointFileFetch, Application.SharePoint.SharePointFileFetch>(); // Get SharePoint file step
        return services;
    }

    /// <summary>
    /// Worker only: the optional <c>PrinterConnections:AllowedServers</c> limit, Test connection, the Print document step and the follow-up of its jobs (ADR 0084).
    /// </summary>
    public static IServiceCollection AddVersoPrinters(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(new Application.Printing.PrinterConnectionOptions
        {
            AllowedServers = [.. configuration.GetSection(Application.Printing.PrinterConnectionOptions.Section).GetSection(nameof(Application.Printing.PrinterConnectionOptions.AllowedServers)).GetChildren().Select(c => c.Value ?? "").Where(v => v.Length > 0)],
        });
        services.AddSingleton<Application.Printing.IPrinterClient>(new Printing.HttpPrinterClient());
        services.AddScoped<Application.Printing.PrinterConnectionTestRunner>();
        services.AddScoped<Application.Printing.PrintDocumentService>();
        services.AddScoped<Application.Printing.IPrintDocuments>(sp => sp.GetRequiredService<Application.Printing.PrintDocumentService>());
        services.AddScoped<Application.Printing.PrintJobPolling>();
        return services;
    }

    /// <summary>
    /// Worker only: the DocuSign client, Test connection, the Request e-signature step and the polling of sent envelopes (ADR 0042, section
    /// <c>ESignature</c>: <c>PollInterval</c>, at least 15 minutes).
    /// </summary>
    public static IServiceCollection AddVersoSignatureConnections(this IServiceCollection services, IConfiguration configuration)
    {
        var options = new Application.Signatures.SignaturePollingOptions();
        if (TimeSpan.TryParse(configuration.GetSection(Application.Signatures.SignaturePollingOptions.Section)[nameof(options.PollInterval)], CultureInfo.InvariantCulture, out var interval))
        {
            options.PollInterval = interval; // raised to 15 minutes when shorter (DocuSign's rule)
        }

        services.AddSingleton(options);
        services.AddSingleton<Application.Signatures.IDocuSignClient>(new Connections.HttpDocuSignClient());
        services.AddScoped<Application.Signatures.SignatureConnectionTestRunner>();
        // The Request e-signature step (one envelope per run step, never repeated) and the follow-up; scoped because they read through the scoped db context.
        services.AddScoped<Application.Signatures.SignatureService>();
        services.AddScoped<Application.Signatures.ISignatureSend>(sp => sp.GetRequiredService<Application.Signatures.SignatureService>());
        services.AddScoped<Application.Signatures.SignaturePolling>();
        return services;
    }

    private static Email.EmailOptions ReadEmailRelay(IConfiguration section)
    {
        var defaults = new Email.EmailOptions();
        return new Email.EmailOptions
        {
            Host = section[nameof(Email.EmailOptions.Host)] ?? "",
            Port = int.TryParse(section[nameof(Email.EmailOptions.Port)], CultureInfo.InvariantCulture, out var port) ? port : defaults.Port,
            EnableSsl = !bool.TryParse(section[nameof(Email.EmailOptions.EnableSsl)], out var ssl) || ssl,
            UserName = section[nameof(Email.EmailOptions.UserName)] ?? "",
            Password = section[nameof(Email.EmailOptions.Password)] ?? "",
            From = section[nameof(Email.EmailOptions.From)] ?? "",
            FromName = section[nameof(Email.EmailOptions.FromName)] ?? defaults.FromName,
            AllowedRecipientDomains = [.. section.GetSection(nameof(Email.EmailOptions.AllowedRecipientDomains)).GetChildren().Select(c => c.Value ?? "").Where(d => d.Length > 0)],
            Timeout = TimeSpan.TryParse(section[nameof(Email.EmailOptions.Timeout)], CultureInfo.InvariantCulture, out var timeout) ? timeout : defaults.Timeout,
        };
    }

    /// <summary>
    /// Worker only: approved folders (<c>FolderInput:Locations</c>) and folder-input settings (<c>FolderInput</c>).
    /// The API never touches folders; it only reads what the Worker reported.
    /// </summary>
    public static IServiceCollection AddVersoFolderAccess(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(FolderIngestionOptions.Section);
        var locations = new FolderAccessOptions();
        foreach (var child in section.GetSection(nameof(FolderAccessOptions.Locations)).GetChildren())
        {
            locations.Locations[child.Key] = new FolderLocationOptions
            {
                Name = child[nameof(FolderLocationOptions.Name)] ?? "",
                Path = child[nameof(FolderLocationOptions.Path)] ?? "",
                Input = bool.TryParse(child[nameof(FolderLocationOptions.Input)], out var input) && input,
                Output = bool.TryParse(child[nameof(FolderLocationOptions.Output)], out var output) && output,
            };
        }

        locations.AllowedRoots = [.. section.GetSection(nameof(FolderAccessOptions.AllowedRoots)).GetChildren().Select(c => c.Value ?? "")];

        var ingestion = new FolderIngestionOptions();
        if (TimeSpan.TryParse(section[nameof(FolderIngestionOptions.PollInterval)], CultureInfo.InvariantCulture, out var poll) && poll > TimeSpan.Zero)
        {
            ingestion.PollInterval = poll;
        }

        if (TimeSpan.TryParse(section[nameof(FolderIngestionOptions.SettleTime)], CultureInfo.InvariantCulture, out var settle) && settle >= TimeSpan.Zero)
        {
            ingestion.SettleTime = settle;
        }

        if (long.TryParse(section[nameof(FolderIngestionOptions.MaxFileBytes)], CultureInfo.InvariantCulture, out var max) && max > 0)
        {
            ingestion.MaxFileBytes = max;
        }

        services.AddSingleton(ingestion);
        services.AddSingleton<IFolderAccess>(new LocalFolderAccess(Options.Create(locations)));
        return services;
    }

    /// <summary>The shortest and longest <c>Uploads:Retention</c> a process starts with.</summary>
    public static readonly TimeSpan MinUploadRetention = TimeSpan.FromMinutes(1);

    /// <inheritdoc cref="MinUploadRetention"/>
    public static readonly TimeSpan MaxUploadRetention = TimeSpan.FromDays(7);

    /// <summary>
    /// File upload settings (ADR 0023): the ceiling from <c>Limits:MaxUploadBytes</c>, the retention from <c>Uploads:Retention</c>;
    /// defaults otherwise. A retention outside 1 minute to 7 days refuses to start: <c>24:00:00</c> is 24 days to
    /// <see cref="TimeSpan"/>, not 24 hours (24 hours is <c>1.00:00:00</c>), so a typo must not keep uploaded files for weeks.
    /// </summary>
    public static Application.Uploads.UploadOptions UploadOptionsFrom(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var options = new Application.Uploads.UploadOptions();
        if (long.TryParse(configuration["Limits:MaxUploadBytes"], CultureInfo.InvariantCulture, out var ceiling) && ceiling > 0)
        {
            options.CeilingBytes = ceiling;
        }

        const string retentionKey = $"{Application.Uploads.UploadOptions.Section}:{nameof(Application.Uploads.UploadOptions.Retention)}";
        if (TimeSpan.TryParse(configuration[retentionKey], CultureInfo.InvariantCulture, out var retention))
        {
            if (retention < MinUploadRetention || retention > MaxUploadRetention)
            {
                throw new InvalidOperationException(
                    $"{retentionKey} is {retention:c}, outside 1 minute to 7 days. Write 24 hours as 1.00:00:00 (24:00:00 means 24 days). See docs/runbook.md B10.");
            }

            options.Retention = retention;
        }

        return options;
    }

    /// <summary>
    /// Customer form settings (ADR 0071), section <c>PublicForms</c>. Out-of-range limits are refused at start rather than weakened silently.
    /// </summary>
    public static Application.Forms.PublicFormOptions PublicFormOptionsFrom(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(Application.Forms.PublicFormOptions.Section);
        var options = new Application.Forms.PublicFormOptions
        {
            Enabled = bool.TryParse(section["Enabled"], out var enabled) && enabled,
            BaseUrl = section["BaseUrl"]?.Trim() ?? "",
        };

        int Number(string name, int fallback, int min, int max)
        {
            if (section[name] is not { } text)
            {
                return fallback;
            }

            if (!int.TryParse(text, CultureInfo.InvariantCulture, out var value) || value < min || value > max)
            {
                throw new InvalidOperationException($"{Application.Forms.PublicFormOptions.Section}:{name} must be a number from {min} to {max}.");
            }

            return value;
        }

        options.PerAddressPerMinute = Number(nameof(options.PerAddressPerMinute), options.PerAddressPerMinute, 1, 600);
        options.ProofOfWorkBits = Number(nameof(options.ProofOfWorkBits), options.ProofOfWorkBits, 8, 24);
        options.DailyCapPerWorkflow = Number(nameof(options.DailyCapPerWorkflow), options.DailyCapPerWorkflow, 1, 100_000);
        if (options.BaseUrl.Length > 0 && Application.Forms.FormLinks.Url(options.BaseUrl, "x") is null)
        {
            throw new InvalidOperationException($"{Application.Forms.PublicFormOptions.Section}:BaseUrl must be an absolute https address without a query, such as https://forms.bank.example.");
        }

        return options;
    }

    public static IHealthChecksBuilder AddVersoDatabaseCheck(this IHealthChecksBuilder builder) =>
        builder.AddCheck<DatabaseHealthCheck>("database", HealthStatus.Unhealthy, tags: ["ready"], timeout: TimeSpan.FromSeconds(5));
}
